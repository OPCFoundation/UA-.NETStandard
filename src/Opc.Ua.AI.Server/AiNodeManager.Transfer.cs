// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Server;

namespace Opc.Ua.AI.Server
{
    public sealed partial class AINodeManager
    {
        /// <summary>
        /// Opens a chunked exchange for a payload too large to pass inline.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The transfer object is created up front and handed back by NodeId, so the
        /// caller writes into a thing that already exists rather than negotiating
        /// one. Request and Response are Part 5 <c>FileType</c> instances, which is
        /// what lets an existing client library move the bytes without learning
        /// anything new: the specification did not invent a transfer protocol,
        /// because OPC UA already has one.
        /// </para>
        /// <para>
        /// A transfer expires. A caller that opens one and abandons it would
        /// otherwise hold Server memory until restart, and inference payloads are
        /// exactly the size that makes that matter.
        /// </para>
        /// </remarks>
        private async ValueTask<BeginTransferMethodStateResult> BeginTransferAsync(
            ISystemContext context,
            MethodState invocationMethod,
            NodeId objectId,
            string contentType,
            ulong requestSize,
            IReadOnlyDictionary<string, string>? parameters,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            DeploymentState? deployment = FindDeployment(objectId);
            if (deployment is null)
            {
                return new BeginTransferMethodStateResult
                {
                    ServiceResult = StatusCodes.BadNodeIdUnknown,
                    Transfer = NodeId.Null,
                    Accepted = false
                };
            }

            if (requestSize > m_options.MaxTransferSize)
            {
                // Refused before a byte is accepted. A Server that takes the whole
                // payload and then declines has already paid the cost it was trying
                // to avoid.
                return new BeginTransferMethodStateResult
                {
                    ServiceResult = StatusCodes.BadRequestTooLarge,
                    Transfer = NodeId.Null,
                    Accepted = false
                };
            }

            ServiceResult access = await AuthorizeDeploymentAsync(context, deployment, invocationMethod.NodeId, ct)
                .ConfigureAwait(false);
            if (!ServiceResult.IsGood(access))
            {
                return new BeginTransferMethodStateResult { ServiceResult = access, Accepted = false };
            }

            InferenceOwner? owner = CaptureOwner(context, sessionBound: true);
            if (owner is null)
            {
                return new BeginTransferMethodStateResult
                {
                    ServiceResult = StatusCodes.BadUserAccessDenied,
                    Transfer = NodeId.Null,
                    Accepted = false
                };
            }

            await ExpireTransfersAsync(ct).ConfigureAwait(false);

            InferenceTransferState node;

            lock (m_sync)
            {
                if (m_transfers.Count >= m_options.MaxConcurrentTransfers)
                {
                    return new BeginTransferMethodStateResult
                    {
                        ServiceResult = StatusCodes.BadTooManyOperations,
                        Transfer = NodeId.Null,
                        Accepted = false
                    };
                }

                string transferId = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);

                node = new InferenceTransferState(null);
                SystemContext.CreateInstance(
                    node,
                    new QualifiedName("Transfer_" + transferId, NamespaceIndex),
                    new LocalizedText("Transfer " + transferId));

                Child<PropertyState<string>>(node, BrowseNames.TransferId).Value = transferId;
                Child<PropertyState<TransferStateEnum>>(node, BrowseNames.State).Value =
                    TransferStateEnum.Building;
                Child<PropertyState<string>>(node, BrowseNames.ContentType).Value = contentType;
                Child<PropertyState<DateTimeUtc>>(node, BrowseNames.ExpiresAt).Value =
                    DateTime.UtcNow.Add(m_options.TransferExpiry);

                var entry = new TransferEntry
                {
                    Node = node,
                    DeploymentId = deployment.NodeId,
                    InvocationMethodId = invocationMethod.NodeId,
                    Owner = owner,
                    ContentType = contentType,
                    Parameters = parameters ?? new Dictionary<string, string>(),
                    ExpiresAt = DateTime.UtcNow.Add(m_options.TransferExpiry)
                };

                WireTransfer(entry);

                // Generated instances can already contain result members. Apply the live
                // declarations before publishing, even if Child did not have to create them.
                BaseVariableState[] results =
                [
                    Child<PropertyState<string>>(node, BrowseNames.ResponseContentType),
                    Child<PropertyState<NodeId>>(node, BrowseNames.ModelUsed),
                    Child<PropertyState<UsageDataType>>(node, BrowseNames.Usage),
                    Child<PropertyState<FinishReasonEnum>>(node, BrowseNames.FinishReason),
                    Child<PropertyState<LocalizedText>>(node, BrowseNames.LastError)
                ];
                foreach (BaseVariableState result in results)
                {
                    if (FindChildDeclaration(node, result.BrowseName) is not BaseVariableState declaration)
                    {
                        throw new InvalidOperationException(
                            $"The transfer result {result.BrowseName} has no declaration.");
                    }
                    CopyDeclarationAttributes(result, declaration);
                }

                ProtectOwnedTree(node, owner);
                m_transfers[node.NodeId] = entry;
                Child<FolderState>(m_root!, BrowseNames.Jobs).AddChild(node);
                AddressSpace.AddNode(node, new AddNodeOptions { EmitModelChange = false });
            }

            return new BeginTransferMethodStateResult
            {
                ServiceResult = ServiceResult.Good,
                Transfer = node.NodeId,
                Accepted = true
            };
        }

        /// <summary>
        /// Attaches the file handlers and the Execute and Abort methods to a transfer.
        /// </summary>
        private void WireTransfer(TransferEntry entry)
        {
            FileState request = Child<FileState>(entry.Node, BrowseNames.Request);
            FileState response = Child<FileState>(entry.Node, BrowseNames.Response);

            m_files.Attach(request, entry.Request, writable: true, context => IsOwner(context, entry.Owner));
            m_files.Attach(response, entry.Response, writable: false, context => IsOwner(context, entry.Owner));
            m_files.Own(entry.Node, request, response);

            Child<ExecuteMethodState>(entry.Node, BrowseNames.Execute).OnCall =
                (context, method, objectId) =>
                    ExecuteTransferAsync(context.SystemContext, objectId, context.CancellationToken);

            Child<AbortMethodState>(entry.Node, BrowseNames.Abort).OnCall =
                (context, method, objectId) =>
                    AbortTransferAsync(context.SystemContext, objectId, context.CancellationToken);
        }

        /// <summary>
        /// Runs the inference the transfer was opened for.
        /// </summary>
        /// <remarks>
        /// The transfer carries the same outputs the inline call returns, including
        /// <c>ModelUsed</c>. A large payload is a transport concern, so nothing
        /// about the result a caller is entitled to should change because the bytes
        /// arrived in chunks.
        /// </remarks>
        private async ValueTask<ExecuteMethodStateResult> ExecuteTransferAsync(
            ISystemContext context,
            NodeId objectId,
            CancellationToken ct)
        {
            TransferEntry? entry;
            DeploymentState? deployment;

            lock (m_sync)
            {
                if (!m_transfers.TryGetValue(objectId, out entry))
                {
                    return new ExecuteMethodStateResult
                    {
                        ServiceResult = StatusCodes.BadNodeIdUnknown,
                        Accepted = false
                    };
                }

                if (!IsOwner(context, entry.Owner))
                {
                    return new ExecuteMethodStateResult
                    {
                        ServiceResult = StatusCodes.BadUserAccessDenied,
                        Accepted = false
                    };
                }

                deployment = FindDeployment(entry.DeploymentId);

                if (deployment is null)
                {
                    return new ExecuteMethodStateResult
                    {
                        ServiceResult = StatusCodes.BadNodeIdUnknown,
                        Accepted = false
                    };
                }
            }

            ServiceResult authorized = await AuthorizeDeploymentAsync(
                context, deployment, entry.InvocationMethodId, ct).ConfigureAwait(false);
            if (ServiceResult.IsBad(authorized))
            {
                return new ExecuteMethodStateResult
                {
                    ServiceResult = authorized,
                    Accepted = false
                };
            }

            byte[] payload;
            lock (m_sync)
            {
                if (!m_transfers.TryGetValue(objectId, out TransferEntry? current) ||
                    !ReferenceEquals(current, entry))
                {
                    return new ExecuteMethodStateResult
                    {
                        ServiceResult = StatusCodes.BadInvalidState,
                        Accepted = false
                    };
                }

                if (!IsOwner(context, entry.Owner))
                {
                    return new ExecuteMethodStateResult
                    {
                        ServiceResult = StatusCodes.BadUserAccessDenied,
                        Accepted = false
                    };
                }

                if (Child<PropertyState<TransferStateEnum>>(entry.Node, BrowseNames.State).Value !=
                    TransferStateEnum.Building)
                {
                    return new ExecuteMethodStateResult
                    {
                        ServiceResult = ServiceResult.Good,
                        Accepted = false
                    };
                }

                // Snapshotted through the file manager, which is what actually
                // serialises against a concurrent Write. Reading the MemoryStream
                // directly under m_sync would look careful and guarantee nothing:
                // the two locks do not exclude one another.
                payload = m_files.Snapshot(Child<FileState>(entry.Node, BrowseNames.Request));

                SetTransferState(entry, TransferStateEnum.Executing);
            }

            InferenceOutcome outcome;
            try
            {
                outcome = await RunWithFallbackAsync(
                    context,
                    entry.InvocationMethodId,
                    deployment,
                    payload,
                    entry.ContentType,
                    entry.Parameters,
                    m_options.TransferInferenceTimeout.TotalMilliseconds,
                    ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is ArgumentException or JsonException)
            {
                lock (m_sync)
                {
                    if (m_transfers.TryGetValue(objectId, out TransferEntry? live) &&
                        ReferenceEquals(live, entry))
                    {
                        Child<PropertyState<LocalizedText>>(entry.Node, BrowseNames.LastError).Value =
                            new LocalizedText(ex.Message);
                        SetTransferState(entry, TransferStateEnum.Failed);
                    }
                }

                return new ExecuteMethodStateResult
                {
                    ServiceResult = StatusCodes.BadInvalidArgument,
                    Accepted = false
                };
            }

            lock (m_sync)
            {
                // The inference took a while, and Abort and expiry both remove the
                // entry and dispose its buffers. Writing the result into a transfer
                // that is no longer live would throw ObjectDisposedException out of
                // a Method call - so the answer is dropped instead, which is what a
                // caller that aborted was asking for.
                if (!m_transfers.TryGetValue(objectId, out TransferEntry? live) ||
                    !ReferenceEquals(live, entry))
                {
                    return new ExecuteMethodStateResult
                    {
                        ServiceResult = StatusCodes.BadInvalidState,
                        Accepted = false
                    };
                }

                if (!outcome.Result.Ok)
                {
                    Child<PropertyState<LocalizedText>>(entry.Node, BrowseNames.LastError)
                        .Value = new LocalizedText(outcome.Result.Message ?? "Inference failed.");
                    SetTransferState(entry, TransferStateEnum.Failed);

                    return new ExecuteMethodStateResult
                    {
                        ServiceResult = ServiceResult.Good,
                        Accepted = false
                    };
                }

                m_files.Replace(
                    Child<FileState>(entry.Node, BrowseNames.Response),
                    outcome.Result.Payload.Span);

                Child<PropertyState<string>>(entry.Node, BrowseNames.ResponseContentType)
                    .Value = outcome.Result.ContentType;
                Child<PropertyState<NodeId>>(entry.Node, BrowseNames.ModelUsed).Value =
                    outcome.ModelUsed;
                Child<PropertyState<UsageDataType>>(entry.Node, BrowseNames.Usage).Value =
                    ToUsage(outcome.Result);
                Child<PropertyState<FinishReasonEnum>>(entry.Node, BrowseNames.FinishReason)
                    .Value = ToFinishReason(outcome.Result.Finish);

                SetTransferState(entry, TransferStateEnum.Completed);
            }

            return new ExecuteMethodStateResult
            {
                ServiceResult = ServiceResult.Good,
                Accepted = true
            };
        }

        private void SetTransferState(TransferEntry entry, TransferStateEnum state)
        {
            PropertyState<TransferStateEnum> node = Child<PropertyState<TransferStateEnum>>(entry.Node, BrowseNames.State);
            node.Value = state;
            entry.Node.ClearChangeMasks(SystemContext, true);
        }

        /// <summary>
        /// Accepts cancellation only for the owner of an active transfer.
        /// </summary>
        /// <remarks>
        /// The dictionary entry goes under the lock and the node goes afterwards.
        /// Removing the entry first is what makes this safe to call twice: a second
        /// caller finds nothing and returns, rather than racing the first one to
        /// delete the same node.
        /// </remarks>
        private async ValueTask<AbortMethodStateResult> AbortTransferAsync(
            ISystemContext context,
            NodeId transferId,
            CancellationToken ct)
        {
            TransferEntry? entry;

            lock (m_sync)
            {
                if (!m_transfers.TryGetValue(transferId, out entry))
                {
                    return new AbortMethodStateResult { ServiceResult = ServiceResult.Good, Accepted = false };
                }
                if (!IsOwner(context, entry.Owner))
                {
                    return new AbortMethodStateResult { ServiceResult = StatusCodes.BadUserAccessDenied };
                }
                if (Child<PropertyState<TransferStateEnum>>(entry.Node, BrowseNames.State).Value is not
                    (TransferStateEnum.Building or TransferStateEnum.Ready or TransferStateEnum.Executing))
                {
                    return new AbortMethodStateResult { ServiceResult = ServiceResult.Good, Accepted = false };
                }

                m_transfers.Remove(transferId);
                m_files.Detach(entry.Node);
            }

            await AddressSpace.RemoveNodeAsync(transferId, ct).ConfigureAwait(false);
            entry.Dispose();
            return new AbortMethodStateResult { ServiceResult = ServiceResult.Good, Accepted = true };
        }

        /// <summary>
        /// Drops transfers nobody came back for.
        /// </summary>
        /// <remarks>
        /// Called when a new transfer is opened rather than on a timer. Reclaiming
        /// under the pressure that makes it necessary costs nothing when there is no
        /// pressure, and a timer that ran every minute forever would.
        /// </remarks>
        private async ValueTask ExpireTransfersAsync(CancellationToken ct)
        {
            DateTime now = DateTime.UtcNow;
            List<TransferEntry>? expired = null;

            lock (m_sync)
            {
                foreach (KeyValuePair<NodeId, TransferEntry> pair in m_transfers)
                {
                    if (pair.Value.ExpiresAt <= now)
                    {
                        (expired ??= []).Add(pair.Value);
                    }
                }

                if (expired is null)
                {
                    return;
                }

                foreach (TransferEntry entry in expired)
                {
                    m_transfers.Remove(entry.Node.NodeId);
                    m_files.Detach(entry.Node);
                }
            }

            foreach (TransferEntry entry in expired)
            {
                await AddressSpace.RemoveNodeAsync(entry.Node.NodeId, ct)
                    .ConfigureAwait(false);
                entry.Dispose();
            }
        }
    }
}
