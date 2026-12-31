// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua;
using Opc.Ua.AI;
using Opc.Ua.AI.Inference;
using Opc.Ua.AI.Server;

namespace Opc.Ua.AI.Tests
{
    /// <summary>
    /// Verifies the chunked path for payloads too large to pass inline.
    /// </summary>
    /// <remarks>
    /// The property worth protecting is that nothing a caller is entitled to
    /// changes because the bytes arrived in chunks. A large payload is a transport
    /// concern; if the transfer path dropped <c>ModelUsed</c> the audit trail would
    /// have a hole exactly where the largest requests are.
    /// </remarks>
    [TestFixture]
    [Category("AIModelManagement")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    public sealed class TransferTests
    {
        [Test]
        public async Task AnOversizePayloadIsRefusedWithoutOpeningATransferAsync()
        {
            using AINodeManager nm = await CreateAsync().ConfigureAwait(false);

            DeploymentState deployment = nm.FindPredefinedNode<DeploymentState>(nm.PrimaryDeploymentId);
            byte[] oversize = new byte[InlineLimit + 1];

            InvokeMethodStateResult result = await deployment.Invoke!.OnCall!(
                new NodeCallbackContext(nm.SystemContext, CancellationToken.None),
                deployment.Invoke,
                nm.PrimaryDeploymentId,
                ByteString.From(oversize),
                string.Empty,
                "application/octet-stream",
                ArrayOf<Opc.Ua.KeyValuePair>.Empty,
                5000).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(result.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument));
                Assert.That(result.TransferRequired, Is.False);
                Assert.That(result.Transfer.IsNull, Is.True);
            });
        }

        [Test]
        public async Task AnExplicitTransferDoesNotInheritRejectedInvokeParametersAsync()
        {
            var backend = new FakeInferenceBackend("primary");
            using AINodeManager nm = await AIServerTestHarness
                .CreateAsync(
                    new InferenceBackends(backend),
                    new AIOptions { EnableFallback = false },
                    new InferenceBackendOptions { MaxInlinePayloadSize = InlineLimit })
                .ConfigureAwait(false);
            DeploymentState deployment = nm.FindPredefinedNode<DeploymentState>(nm.PrimaryDeploymentId);
            ArrayOf<Opc.Ua.KeyValuePair> parameters =
            [
                new Opc.Ua.KeyValuePair
                {
                    Key = new QualifiedName("max_tokens"),
                    Value = Variant.From(64)
                }
            ];

            InvokeMethodStateResult invoked = await deployment.Invoke!.OnCall!(
                new NodeCallbackContext(nm.SystemContext, CancellationToken.None),
                deployment.Invoke,
                nm.PrimaryDeploymentId,
                ByteString.From(new byte[InlineLimit + 1]),
                string.Empty,
                "application/json",
                parameters,
                5000).ConfigureAwait(false);
            Assert.That(invoked.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument));
            Assert.That(invoked.Transfer.IsNull, Is.True);
            Assert.That(backend.Requests, Is.Empty);
            BeginTransferMethodStateResult begun = await deployment.BeginTransfer!.OnCall!(
                new NodeCallbackContext(nm.SystemContext, CancellationToken.None),
                deployment.BeginTransfer, deployment.NodeId, "application/json", 0).ConfigureAwait(false);
            Assert.That(begun.Accepted, Is.True);
            InferenceTransferState transfer = nm.FindPredefinedNode<InferenceTransferState>(begun.Transfer);

            WriteRequest(nm, transfer, "{}");
            await transfer.Execute!.OnCall!(
                new NodeCallbackContext(nm.SystemContext, CancellationToken.None),
                transfer.Execute,
                transfer.NodeId).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(invoked.TransferRequired, Is.False);
                Assert.That(backend.Requests, Has.Count.EqualTo(1));
                Assert.That(backend.Requests[0].Parameters, Is.Empty);
            });
        }

        [Test]
        public async Task ATransferWithInvalidBackendParametersFailsExplicitlyAsync()
        {
            using AINodeManager nm = await AIServerTestHarness
                .CreateAsync(
                    new InferenceBackends(new InvalidParameterBackend()),
                    new AIOptions { EnableFallback = false },
                    new InferenceBackendOptions { MaxInlinePayloadSize = InlineLimit })
                .ConfigureAwait(false);
            DeploymentState deployment = nm.FindPredefinedNode<DeploymentState>(nm.PrimaryDeploymentId);

            BeginTransferMethodStateResult begun = await deployment.BeginTransfer!.OnCall!(
                new NodeCallbackContext(nm.SystemContext, CancellationToken.None),
                deployment.BeginTransfer,
                nm.PrimaryDeploymentId,
                "application/json",
                2).ConfigureAwait(false);
            InferenceTransferState transfer = nm.FindPredefinedNode<InferenceTransferState>(begun.Transfer);

            WriteRequest(nm, transfer, "{}");
            ExecuteMethodStateResult executed = await transfer.Execute!.OnCall!(
                new NodeCallbackContext(nm.SystemContext, CancellationToken.None),
                transfer.Execute,
                transfer.NodeId).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(executed.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(executed.Accepted, Is.True);
                Assert.That(transfer.State!.Value, Is.EqualTo(TransferStateEnum.Failed));
                Assert.That(transfer.FailureStatusCode!.Value, Is.EqualTo(StatusCodes.BadUnexpectedError));
                Assert.That(transfer.FailureCategory!.Value, Is.EqualTo(FailureCategoryEnum.ExecutionFailed));
                Assert.That(transfer.LastError!.Value.Text, Is.Not.Null.And.Not.Empty);
                Assert.That(transfer.FinishReason!.Value, Is.EqualTo(FinishReasonEnum.Error));
                Assert.That(transfer.ResultTimestamp!.Value.IsNull, Is.False);
                Assert.That(transfer.ResultIsHeld!.Value, Is.False);
                Assert.That(transfer.ModelUsed!.Value.IsNull, Is.True);
                Assert.That(transfer.ModelUsedIdentity!.Value!.DigestProvenance,
                    Is.EqualTo(DigestProvenanceEnum.NotAvailable));
                Assert.That(transfer.ResponseContentType!.Value, Is.Empty);
                Assert.That(transfer.Response!.Size!.Value, Is.Zero);
                Assert.That(transfer.Usage!.Value!.TotalUnits, Is.Zero);
                Assert.That(transfer.SafetyAssessment!.Value.IsEmpty, Is.True);
            });
        }

        [Test]
        public async Task ATransferCarriesThePayloadAndReportsTheModelUsedAsync()
        {
            using AINodeManager nm = await CreateAsync().ConfigureAwait(false);

            DeploymentState deployment = nm.FindPredefinedNode<DeploymentState>(nm.PrimaryDeploymentId);

            BeginTransferMethodStateResult begun = await deployment.BeginTransfer!.OnCall!(
                new NodeCallbackContext(nm.SystemContext, CancellationToken.None),
                deployment.BeginTransfer,
                nm.PrimaryDeploymentId,
                "application/json",
                1024).ConfigureAwait(false);

            Assert.That(begun.Accepted, Is.True);

            InferenceTransferState transfer = nm.FindPredefinedNode<InferenceTransferState>(begun.Transfer);

            WriteRequest(nm, transfer, "{\"prompt\":\"hello\"}");

            ExecuteMethodStateResult executed = await transfer.Execute!.OnCall!(
                new NodeCallbackContext(nm.SystemContext, CancellationToken.None),
                transfer.Execute,
                transfer.NodeId).ConfigureAwait(false);

            AbortMethodStateResult aborted = await transfer.Abort!.OnCall!(
                new NodeCallbackContext(nm.SystemContext), transfer.Abort, transfer.NodeId).ConfigureAwait(false);
            Assert.Multiple(() =>
            {
                Assert.That(executed.Accepted, Is.True);
                Assert.That(aborted.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(aborted.Accepted, Is.False);
                Assert.That(nm.IndexedNode(transfer.NodeId), Is.SameAs(transfer));
                Assert.That(transfer.State!.Value, Is.EqualTo(TransferStateEnum.Completed));

                // The same output an inline call would have produced.
                Assert.That(transfer.ModelUsed!.Value, Is.Not.EqualTo(NodeId.Null));
                Assert.That(transfer.ModelUsedIdentity!.Value!.ModelId, Is.Not.Null.And.Not.Empty);
                Assert.That(transfer.ResultTimestamp!.Value.IsNull, Is.False);
                Assert.That(transfer.ResponseContentType!.Value, Is.EqualTo("application/json"));
                Assert.That(ReadResponse(nm, transfer), Does.Contain("primary"));
            });
        }

        [Test]
        public async Task TransferSizeIsAnEstimateAndOnlyWrittenBytesCountAsync()
        {
            using AINodeManager nm = await CreateAsync(
                new AIOptions { MaxTransferSize = 4096, MaxConcurrentTransfers = 1 })
                .ConfigureAwait(false);

            DeploymentState deployment = nm.FindPredefinedNode<DeploymentState>(nm.PrimaryDeploymentId);

            BeginTransferMethodStateResult begun = await deployment.BeginTransfer!.OnCall!(
                new NodeCallbackContext(nm.SystemContext, CancellationToken.None),
                deployment.BeginTransfer,
                nm.PrimaryDeploymentId,
                "application/json",
                4097).ConfigureAwait(false);

            Assert.That(begun.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(begun.Accepted, Is.True);
            var transfer = nm.FindPredefinedNode<InferenceTransferState>(begun.Transfer);
            FileState request = transfer.Request!;
            uint handle = 0;
            Assert.That(FileMethodCalls.Invoke(request.Open!, nm.SystemContext, request.Open!,
                request.NodeId, 2, ref handle).StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(FileMethodCalls.Invoke(request.Write!, nm.SystemContext, request.Write!,
                request.NodeId, handle, ByteString.From(new byte[4095])).StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(request.Size!.Value, Is.EqualTo(4095));
            Assert.That(FileMethodCalls.Invoke(request.Write!, nm.SystemContext, request.Write!,
                request.NodeId, handle, ByteString.From(1)).StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(request.Size.Value, Is.EqualTo(4096));
            Assert.That(FileMethodCalls.Invoke(request.Write!, nm.SystemContext, request.Write!,
                request.NodeId, handle, ByteString.From(2)).StatusCode, Is.EqualTo(StatusCodes.BadOutOfMemory));
            Assert.That(request.Size.Value, Is.EqualTo(4096));
            Assert.That(FileMethodCalls.Invoke(request.SetPosition!, nm.SystemContext, request.SetPosition!,
                request.NodeId, handle, 0).StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(FileMethodCalls.Invoke(request.Write!, nm.SystemContext, request.Write!,
                request.NodeId, handle, ByteString.From(3)).StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(request.Size.Value, Is.EqualTo(4096));
            Assert.That(FileMethodCalls.Invoke(request.Close!, nm.SystemContext, request.Close!,
                request.NodeId, handle).StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(transfer.State!.Value, Is.EqualTo(TransferStateEnum.Ready));
            BeginTransferMethodStateResult full = await deployment.BeginTransfer.OnCall!(
                new NodeCallbackContext(nm.SystemContext, CancellationToken.None),
                deployment.BeginTransfer, deployment.NodeId, "application/json", 1).ConfigureAwait(false);
            Assert.That(full.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(full.Accepted, Is.False);
            Assert.That(full.Transfer.IsNull, Is.True);
            Assert.That(nm.IndexedNode(begun.Transfer), Is.SameAs(transfer));
        }

        [Test]
        public async Task TheResponseFileIsNotWritableAsync()
        {
            using AINodeManager nm = await CreateAsync().ConfigureAwait(false);

            DeploymentState deployment = nm.FindPredefinedNode<DeploymentState>(nm.PrimaryDeploymentId);

            BeginTransferMethodStateResult begun = await deployment.BeginTransfer!.OnCall!(
                new NodeCallbackContext(nm.SystemContext, CancellationToken.None),
                deployment.BeginTransfer,
                nm.PrimaryDeploymentId,
                "application/json",
                16).ConfigureAwait(false);

            InferenceTransferState transfer = nm.FindPredefinedNode<InferenceTransferState>(begun.Transfer);

            uint handle = 0;
            const byte writeEraseExisting = 6;

            ServiceResult opened = FileMethodCalls.Invoke(transfer.Response!.Open!,
                nm.SystemContext,
                transfer.Response.Open,
                transfer.Response.NodeId,
                writeEraseExisting,
                ref handle);

            // A client that could overwrite a model's answer could forge one.
            Assert.That(ServiceResult.IsGood(opened), Is.False);
        }

        [Test]
        public async Task NonCancellableTransferFinishesAfterAbortIsRefusedAsync()
        {
            var backend = new BlockingFakeBackend();

            using AINodeManager nm = await AIServerTestHarness
                .CreateAsync(
                    new InferenceBackends(backend),
                    new AIOptions { EnableFallback = false },
                    new InferenceBackendOptions { MaxInlinePayloadSize = InlineLimit })
                .ConfigureAwait(false);

            DeploymentState deployment = nm.FindPredefinedNode<DeploymentState>(nm.PrimaryDeploymentId);

            BeginTransferMethodStateResult begun = await deployment.BeginTransfer!.OnCall!(
                new NodeCallbackContext(nm.SystemContext, CancellationToken.None),
                deployment.BeginTransfer,
                nm.PrimaryDeploymentId,
                "application/json",
                64).ConfigureAwait(false);

            InferenceTransferState transfer = nm.FindPredefinedNode<InferenceTransferState>(begun.Transfer);
            WriteRequest(nm, transfer, "{}");

            // Execute starts and blocks inside the backend.
            Task<ExecuteMethodStateResult> executing = transfer.Execute!.OnCall!(
                new NodeCallbackContext(nm.SystemContext, CancellationToken.None),
                transfer.Execute,
                transfer.NodeId).AsTask();

            await backend.Entered.ConfigureAwait(false);

            AbortMethodState abort = transfer.Abort!;
            try
            {
                AbortMethodStateResult refused = await abort.OnCall!(
                    new NodeCallbackContext(nm.SystemContext), abort, transfer.NodeId)
                    .AsTask().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                Assert.That(refused.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.BadNotSupported));
                Assert.That(refused.Accepted, Is.False);
                Assert.That(transfer.State!.Value, Is.EqualTo(TransferStateEnum.Executing));
            }
            finally
            {
                backend.Release();
            }

            ExecuteMethodStateResult result = await executing.ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(result.Accepted, Is.True);
                Assert.That(result.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(transfer.State!.Value, Is.EqualTo(TransferStateEnum.Completed));
                Assert.That(backend.Calls, Is.EqualTo(1));
            });
        }

        /// <summary>
        /// Concurrent and completed retries leave the original execution and its result intact.
        /// </summary>
        [Test]
        public async Task TransferDispatchesOnlyOnceAsync()
        {
            var backend = new BlockingFakeBackend();
            using AINodeManager manager = await AIServerTestHarness.CreateAsync(
                new InferenceBackends(backend), new AIOptions { EnableFallback = false })
                .ConfigureAwait(false);
            var deployment = manager.FindPredefinedNode<DeploymentState>(manager.PrimaryDeploymentId);
            var context = new NodeCallbackContext(manager.SystemContext, CancellationToken.None);
            BeginTransferMethodStateResult begun = await deployment.BeginTransfer!.OnCall!(
                context, deployment.BeginTransfer, deployment.NodeId, "application/json", 2).ConfigureAwait(false);
            var transfer = manager.FindPredefinedNode<InferenceTransferState>(begun.Transfer);
            WriteRequest(manager, transfer, "{}");
            Task<ExecuteMethodStateResult> original = ExecuteAsync();
            try
            {
                await backend.Entered.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                Task<ExecuteMethodStateResult> retry = ExecuteAsync();
                Assert.That(backend.Calls, Is.EqualTo(1));
                ExecuteMethodStateResult duplicate = await retry.WaitAsync(TimeSpan.FromSeconds(10))
                    .ConfigureAwait(false);
                Assert.That(duplicate.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(duplicate.Accepted, Is.False);
                Assert.That(transfer.State!.Value, Is.EqualTo(TransferStateEnum.Executing));
            }
            finally
            {
                backend.Release();
            }
            Assert.That((await original.ConfigureAwait(false)).Accepted, Is.True);
            ExecuteMethodStateResult completed = await ExecuteAsync().ConfigureAwait(false);
            Assert.That(completed.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(completed.Accepted, Is.False);
            Assert.That(transfer.State!.Value, Is.EqualTo(TransferStateEnum.Completed));
            Assert.That(backend.Calls, Is.EqualTo(1));

            Task<ExecuteMethodStateResult> ExecuteAsync()
            {
                return transfer.Execute!.OnCall!(context, transfer.Execute, transfer.NodeId).AsTask();
            }
        }

        /// <summary>
        /// A backend that lets a test hold an inference open.
        /// </summary>
        private sealed class BlockingFakeBackend : IInferenceBackend
        {
            private int m_calls;

            public int Calls => Volatile.Read(ref m_calls);

            private readonly TaskCompletionSource m_entered =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            private readonly TaskCompletionSource m_release =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Task Entered => m_entered.Task;

            public void Release()
            {
                m_release.TrySetResult();
            }

            public InferenceSite Site => InferenceSite.OnServer;

            public ValueTask<IReadOnlyList<BackendModel>> ListModelsAsync(
                string? filter, uint maxResults, CancellationToken ct)
            {
                return ValueTask.FromResult<IReadOnlyList<BackendModel>>([]);
            }

            public async ValueTask<InferenceResult> InvokeAsync(
                InferenceRequest request, CancellationToken ct)
            {
                Interlocked.Increment(ref m_calls);
                m_entered.TrySetResult();
                await m_release.Task.ConfigureAwait(false);

                return new InferenceResult
                {
                    Ok = true,
                    ModelUsed = request.Model,
                    Payload = Encoding.UTF8.GetBytes("{\"ok\":true}"),
                    ContentType = "application/json"
                };
            }

            public ValueTask<BackendProbe> ProbeAsync(CancellationToken ct)
            {
                return ValueTask.FromResult(new BackendProbe { Reachable = true });
            }
        }

        private sealed class InvalidParameterBackend : IInferenceBackend
        {
            public InferenceSite Site => InferenceSite.OnServer;

            public ValueTask<IReadOnlyList<BackendModel>> ListModelsAsync(
                string? filter,
                uint maxResults,
                CancellationToken ct)
            {
                return ValueTask.FromResult<IReadOnlyList<BackendModel>>([]);
            }

            public ValueTask<InferenceResult> InvokeAsync(
                InferenceRequest request,
                CancellationToken ct)
            {
                throw new ArgumentException("The parameter is invalid.", nameof(request));
            }

            public ValueTask<BackendProbe> ProbeAsync(CancellationToken ct)
            {
                return ValueTask.FromResult(new BackendProbe { Reachable = true });
            }
        }

        private const uint InlineLimit = 512;

        private static Task<AINodeManager> CreateAsync(
            AIOptions? options = null)
        {
            return AIServerTestHarness.CreateAsync(
                new InferenceBackends(new FakeInferenceBackend("primary")),
                options ?? new AIOptions { EnableFallback = false },
                new InferenceBackendOptions { MaxInlinePayloadSize = InlineLimit });
        }

        private static void WriteRequest(
            AINodeManager nm,
            InferenceTransferState transfer,
            string body)
        {
            uint handle = 0;
            const byte writeEraseExisting = 6;

            ServiceResult opened = FileMethodCalls.Invoke(transfer.Request!.Open!,
                nm.SystemContext,
                transfer.Request.Open,
                transfer.Request.NodeId,
                writeEraseExisting,
                ref handle);

            Assert.That(ServiceResult.IsGood(opened), Is.True);

            ServiceResult written = FileMethodCalls.Invoke(transfer.Request!.Write!,
                nm.SystemContext,
                transfer.Request.Write,
                transfer.Request.NodeId,
                handle,
                ByteString.From(Encoding.UTF8.GetBytes(body)));

            Assert.That(ServiceResult.IsGood(written), Is.True);

            _ = FileMethodCalls.Invoke(transfer.Request.Close!,
                nm.SystemContext,
                transfer.Request.Close,
                transfer.Request.NodeId,
                handle);
        }

        private static string ReadResponse(
            AINodeManager nm,
            InferenceTransferState transfer)
        {
            uint handle = 0;
            const byte read = 1;

            _ = FileMethodCalls.Invoke(transfer.Response!.Open!,
                nm.SystemContext,
                transfer.Response.Open,
                transfer.Response.NodeId,
                read,
                ref handle);

            ByteString data = default;

            _ = FileMethodCalls.Invoke(transfer.Response.Read!,
                nm.SystemContext,
                transfer.Response.Read,
                transfer.Response.NodeId,
                handle,
                4096,
                ref data);

            _ = FileMethodCalls.Invoke(transfer.Response.Close!,
                nm.SystemContext,
                transfer.Response.Close,
                transfer.Response.NodeId,
                handle);

            return Encoding.UTF8.GetString(data.Span);
        }
    }
}
