// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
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
        /// An abandoned exchange expires even if no new transfer is opened.
        /// A later admission reclaims its buffers.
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
                if (requestSize > m_options.MaxTransferSize || m_transfers.Count >= m_options.MaxConcurrentTransfers)
                {
                    return new BeginTransferMethodStateResult
                    {
                        ServiceResult = ServiceResult.Good,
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
                Child<PropertyState<NodeId>>(node, BrowseNames.SubmittingSessionId).Value = owner.SessionId;

                var entry = new TransferEntry
                {
                    Node = node,
                    DeploymentId = deployment.NodeId,
                    InvocationMethodId = invocationMethod.NodeId,
                    Owner = owner,
                    ContentType = contentType,
                    Parameters = parameters ?? new Dictionary<string, string>()
                };

                SetTransferDeadline(entry, Context.TimeProvider.GetUtcNow().UtcDateTime);
                WireTransfer(entry);

                // Generated instances can already contain result members. Apply the live
                // declarations before publishing, even if Child did not have to create them.
                BaseVariableState[] results =
                [
                    Child<PropertyState<string>>(node, BrowseNames.ResponseContentType),
                    Child<PropertyState<NodeId>>(node, BrowseNames.ModelUsed),
                    Child<PropertyState<ModelIdentitySnapshotDataType>>(node, BrowseNames.ModelUsedIdentity),
                    Child<PropertyState<bool>>(node, BrowseNames.ResultIsHeld),
                    Child<PropertyState<DateTimeUtc>>(node, BrowseNames.ResultTimestamp),
                    Child<PropertyState<UsageDataType>>(node, BrowseNames.Usage),
                    Child<PropertyState<FinishReasonEnum>>(node, BrowseNames.FinishReason),
                    Child<PropertyState<ArrayOf<SafetyAssessmentDataType>>>(node, BrowseNames.SafetyAssessment),
                    Child<PropertyState<StatusCode>>(node, BrowseNames.FailureStatusCode),
                    Child<PropertyState<FailureCategoryEnum>>(node, BrowseNames.FailureCategory),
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
                entry.ExpiryTimer = Context.TimeProvider.CreateTimer(
                    _ => CheckTransferDeadline(entry), null, m_options.TransferExpiry, Timeout.InfiniteTimeSpan);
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

            m_files.Attach(request, entry.Request, writable: true, context => IsOwner(context, entry.Owner), () =>
            {
                lock (m_sync)
                {
                    if (m_transfers.TryGetValue(entry.Node.NodeId, out TransferEntry? live) &&
                        ReferenceEquals(live, entry) &&
                        !ExpireIdleTransfer(entry, Context.TimeProvider.GetUtcNow().UtcDateTime) &&
                        entry.Node.State!.Value == TransferStateEnum.Building)
                    {
                        m_files.Seal(request);
                        SetTransferState(entry, TransferStateEnum.Ready);
                    }
                }
            });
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

                DateTime now = Context.TimeProvider.GetUtcNow().UtcDateTime;
                if (ExpireIdleTransfer(entry, now) || entry.Node.State!.Value != TransferStateEnum.Ready)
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

                SetTransferDeadline(entry, now);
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
            catch (Exception ex) when (ex is ArgumentException or JsonException or InvalidOperationException or
                TimeoutException or OperationCanceledException or IOException or HttpRequestException or
                ServiceResultException)
            {
                lock (m_sync)
                {
                    if (m_transfers.TryGetValue(objectId, out TransferEntry? live) &&
                        ReferenceEquals(live, entry))
                    {
                        (StatusCode code, FailureCategoryEnum category) = ex switch
                        {
                            TimeoutException or OperationCanceledException =>
                                (StatusCodes.BadTimeout, FailureCategoryEnum.TimedOut),
                            HttpRequestException =>
                                (StatusCodes.BadCommunicationError, FailureCategoryEnum.ConnectionFailed),
                            EndOfStreamException =>
                                (StatusCodes.BadUnexpectedError, FailureCategoryEnum.TransferTruncated),
                            IOException => (StatusCodes.BadUnexpectedError, FailureCategoryEnum.ReadFailed),
                            ServiceResultException failure when
                                failure.StatusCode == StatusCodes.BadResourceUnavailable =>
                                (StatusCodes.BadResourceUnavailable, FailureCategoryEnum.StorageUnavailable),
                            ServiceResultException failure when
                                failure.StatusCode == StatusCodes.BadSecurityChecksFailed =>
                                (StatusCodes.BadSecurityChecksFailed, FailureCategoryEnum.PolicyRejected),
                            _ => (StatusCodes.BadUnexpectedError, FailureCategoryEnum.ExecutionFailed)
                        };
                        FailTransfer(entry, code, category);
                    }
                }

                return new ExecuteMethodStateResult
                {
                    ServiceResult = ServiceResult.Good,
                    Accepted = true
                };
            }

            lock (m_sync)
            {
                // The manager may have shut down while the backend was running.
                if (!m_transfers.TryGetValue(objectId, out TransferEntry? live) ||
                    !ReferenceEquals(live, entry))
                {
                    return new ExecuteMethodStateResult
                    {
                        ServiceResult = StatusCodes.BadInvalidState,
                        Accepted = false
                    };
                }

                RetainedInferenceModel? answeringModel = outcome.ModelUsed.IsNull
                    ? null : RetainConfiguredAnswer(outcome);
                if (!outcome.Result.Ok || answeringModel == null)
                {
                    bool denied = outcome.ModelUsed.IsNull;
                    FailTransfer(entry, denied ? StatusCodes.BadSecurityChecksFailed : StatusCodes.BadUnexpectedError,
                        denied ? FailureCategoryEnum.PolicyRejected : FailureCategoryEnum.ExecutionFailed,
                        answeringModel, ToUsage(outcome.Result));
                }
                else if ((ulong)outcome.Result.Payload.Length > m_options.MaxTransferSize)
                {
                    FailTransfer(entry, StatusCodes.BadResourceUnavailable, FailureCategoryEnum.StorageUnavailable,
                        answeringModel, ToUsage(outcome.Result));
                }
                else
                {
                    m_files.Replace(entry.Node.Response!, outcome.Result.Payload.Span);
                    entry.Node.ResponseContentType!.Value = outcome.Result.ContentType;
                    SetTransferOutcome(entry, answeringModel, ToUsage(outcome.Result),
                        ToFinishReason(outcome.Result.Finish));
                    SetTransferState(entry, TransferStateEnum.Completed);
                }
            }

            return new ExecuteMethodStateResult
            {
                ServiceResult = ServiceResult.Good,
                Accepted = true
            };
        }

        private void FailTransfer(
            TransferEntry entry,
            StatusCode code,
            FailureCategoryEnum category,
            RetainedInferenceModel? model = null,
            UsageDataType? usage = null)
        {
            entry.Node.FailureStatusCode!.Value = code;
            entry.Node.FailureCategory!.Value = category;
            entry.Node.LastError!.Value = new LocalizedText($"Inference transfer failed: {category}.");
            entry.Node.ResponseContentType!.Value = string.Empty;
            SetTransferOutcome(entry, model, usage ?? new UsageDataType(), FinishReasonEnum.Error);
            SetTransferState(entry, TransferStateEnum.Failed);
        }

        private void SetTransferOutcome(
            TransferEntry entry,
            RetainedInferenceModel? model,
            UsageDataType usage,
            FinishReasonEnum reason)
        {
            entry.Node.ModelUsed!.Value = model?.ModelNodeId ?? NodeId.Null;
            entry.Node.ModelUsedIdentity!.Value = SnapshotIdentity(model);
            entry.Node.Usage!.Value = usage;
            entry.Node.FinishReason!.Value = reason;
            entry.Node.SafetyAssessment!.Value = [];
            entry.Node.ResultIsHeld!.Value = false;
            entry.Node.ResultTimestamp!.Value = Context.TimeProvider.GetUtcNow().UtcDateTime;
        }

        private void SetTransferState(TransferEntry entry, TransferStateEnum state)
        {
            if (state is TransferStateEnum.Cancelled or TransferStateEnum.Completed or
                TransferStateEnum.Failed or TransferStateEnum.Expired)
            {
                entry.ExpiryTimer?.Dispose();
                entry.ExpiryTimer = null;
                if (state != TransferStateEnum.Expired)
                {
                    SetTransferDeadline(entry, Context.TimeProvider.GetUtcNow().UtcDateTime);
                }
            }
            PropertyState<TransferStateEnum> node = Child<PropertyState<TransferStateEnum>>(entry.Node, BrowseNames.State);
            node.Value = state;
            entry.Node.ClearChangeMasks(SystemContext, true);
        }

        /// <summary>
        /// Keeps the published expiry and the reclamation deadline identical.
        /// </summary>
        private void SetTransferDeadline(TransferEntry entry, DateTime now)
        {
            entry.ExpiresAt = now.Add(m_options.TransferExpiry);
            Child<PropertyState<DateTimeUtc>>(entry.Node, BrowseNames.ExpiresAt).Value = entry.ExpiresAt;
        }

        private void CheckTransferDeadline(TransferEntry entry)
        {
            lock (m_sync)
            {
                if (entry.ExpiryTimer == null ||
                    !m_transfers.TryGetValue(entry.Node.NodeId, out TransferEntry? live) ||
                    !ReferenceEquals(live, entry))
                {
                    return;
                }
                DateTime now = Context.TimeProvider.GetUtcNow().UtcDateTime;
                if (ExpireIdleTransfer(entry, now))
                {
                    return;
                }
                if (entry.Node.State!.Value == TransferStateEnum.Executing)
                {
                    SetTransferDeadline(entry, now);
                    entry.Node.ClearChangeMasks(SystemContext, true);
                }
                entry.ExpiryTimer.Change(entry.ExpiresAt - now, Timeout.InfiniteTimeSpan);
            }
        }

        private bool ExpireIdleTransfer(TransferEntry entry, DateTime now)
        {
            if (entry.ExpiresAt > now ||
                entry.Node.State!.Value is not (TransferStateEnum.Building or TransferStateEnum.Ready))
            {
                return false;
            }
            m_files.Seal(entry.Node.Request!);
            SetTransferState(entry, TransferStateEnum.Expired);
            return true;
        }

        private ValueTask<AbortMethodStateResult> AbortTransferAsync(
            ISystemContext context,
            NodeId transferId,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            lock (m_sync)
            {
                if (!m_transfers.TryGetValue(transferId, out TransferEntry? entry))
                {
                    return ValueTask.FromResult(new AbortMethodStateResult { ServiceResult = ServiceResult.Good });
                }
                if (!IsOwner(context, entry.Owner))
                {
                    return ValueTask.FromResult(new AbortMethodStateResult
                    {
                        ServiceResult = StatusCodes.BadUserAccessDenied
                    });
                }
                ExpireIdleTransfer(entry, Context.TimeProvider.GetUtcNow().UtcDateTime);
                if (entry.Node.State!.Value == TransferStateEnum.Executing)
                {
                    return ValueTask.FromResult(new AbortMethodStateResult
                    {
                        ServiceResult = StatusCodes.BadNotSupported
                    });
                }
                bool accepted = entry.Node.State.Value is TransferStateEnum.Building or TransferStateEnum.Ready;
                if (accepted)
                {
                    m_files.Seal(entry.Node.Request!);
                    SetTransferState(entry, TransferStateEnum.Cancelled);
                }
                return ValueTask.FromResult(new AbortMethodStateResult
                {
                    ServiceResult = ServiceResult.Good,
                    Accepted = accepted
                });
            }
        }

        /// <summary>
        /// Drops transfers nobody came back for.
        /// </summary>
        /// <remarks>
        /// Idle exchanges expire independently. Reclaim terminal nodes only on admission pressure.
        /// </remarks>
        private async ValueTask ExpireTransfersAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            DateTime now = Context.TimeProvider.GetUtcNow().UtcDateTime;
            List<TransferEntry>? expired = null;

            lock (m_sync)
            {
                foreach (KeyValuePair<NodeId, TransferEntry> pair in m_transfers)
                {
                    if (pair.Value.ExpiresAt <= now && pair.Value.Node.State!.Value != TransferStateEnum.Executing)
                    {
                        ExpireIdleTransfer(pair.Value, now);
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
                    m_root!.Jobs!.RemoveChild(entry.Node);
                    m_files.Detach(entry.Node);
                    entry.Dispose();
                }
            }

            foreach (TransferEntry entry in expired)
            {
                await AddressSpace.RemoveNodeAsync(entry.Node.NodeId, CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
    }
}
