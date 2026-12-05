// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#if NET8_0_OR_GREATER
using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server;
using Opc.Ua.Tests;
using Opc.Ua.WotCon.Server.Materialization;

namespace Opc.Ua.WotCon.Tests.Materialization
{
    /// <summary>
    /// Contains tests for WoT event modes live.
    /// </summary>
    public sealed partial class WotEventModesLiveTests
    {
        /// <summary>
        /// Verifies original provenance while an admitted action holds a retiring generation,
        /// and rejects its evidence after physical reclamation.
        /// </summary>
        [TestCase("local-re-emission")]
        [TestCase("transparent-forwarding")]
        public async Task NativeRetainedProvenanceKeepsItsPublishedGenerationAsync(string mode)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            CancellationToken ct = timeout.Token;
            await using var source = new NativeEndpoint();
            await using var destination = new NativeEndpoint();
            await source.StartAsync(false, ct).ConfigureAwait(false);
            await destination.StartAsync(false, ct).ConfigureAwait(false);
            destination.Session.Factory.Builder.AddOpcUaWotCon().Commit();
            var calls = Channel.CreateBounded<NativeConditionCall>(8);
            var actionEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseAction = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            NodeId methodId = await InstallActionSourceAsync(source, calls.Writer, ct,
                beforeReturn: async token =>
                {
                    actionEntered.TrySetResult(true);
                    await releaseAction.Task.WaitAsync(token).ConfigureAwait(false);
                }).ConfigureAwait(false);
            await source.RefreshNamespaceTableAsync(ct).ConfigureAwait(false);
            string method = NodeId.ToExpandedNodeId(methodId, source.Session.NamespaceUris).ToString();
            WotProjectionDocument document = ActionProjection(mode, source.EndpointUrl, method);
            Task retirement = Task.CompletedTask;
            INodeManagerLifecycle lifecycle = ObserveRetirement(destination.Server.NodeManagerLifecycle,
                result => retirement = result.Retired);
            var host = new LifecycleWotProjectionHost(lifecycle,
                new WotProjectionBindingRuntimeFactory(new NativeChannels(source.Session)));
            WotProjectionHandle active = await host.AddAsync(document, ct).ConfigureAwait(false);
            NativeConditionEvents? retained = null;
            Task<CallMethodResult>? inFlightAction = null;
            try
            {
                uint producingGeneration = checked((uint)active.Generation);
                await destination.RefreshNamespaceTableAsync(ct).ConfigureAwait(false);
                NodeId owner = ExpandedNodeId.Parse(
                    "nsu=" + LocalNamespace + ";s=Owner", destination.Session.NamespaceUris);
                retained = await NativeConditionEvents.OpenAsync(destination.Session, ct, owner).ConfigureAwait(false);
                ByteString originalId = ByteString.From(new byte[] { 0xD3, 0xF1, 0x01, 0x01 });
                await ReportConditionAsync(source, "ConditionA", "PumpA", true, true, originalId, ct)
                    .ConfigureAwait(false);
                ArrayOf<Variant> fields = await retained.ReadAsync(ct).ConfigureAwait(false);
                Assert.That(fields[0].TryGetValue(out ByteString eventId), Is.True);
                ushort metadata = checked((ushort)destination.Session.NamespaceUris.GetIndex(Namespaces.WotCon));
                NodeId folder = await FindNativeChildAsync(destination.Session, owner,
                    new QualifiedName("EventBindings", metadata), ct).ConfigureAwait(false);
                NodeId descriptor = await FindNativeChildAsync(destination.Session, folder,
                    new QualifiedName("condition", metadata), ct).ConfigureAwait(false);
                var client = new WoTEventBindingTypeClient(
                    destination.Session, descriptor, NUnitTelemetryContext.Create());
                WoTEventOriginDataType before = await client.GetEventProvenanceAsync(eventId, ct)
                    .ConfigureAwait(false);
                NodeId action = ExpandedNodeId.Parse(
                    "nsu=" + LocalNamespace + ";s=Ack", destination.Session.NamespaceUris);
                inFlightAction = InvokeNativeActionAsync(destination.Session, owner, action, eventId,
                    new LocalizedText("Hold original generation provenance"), ct);
                await actionEntered.Task.WaitAsync(ct).ConfigureAwait(false);
                NativeConditionCall call = await calls.Reader.ReadAsync(ct).ConfigureAwait(false);
                Assert.That(call.EventId, Is.EqualTo(originalId));
                Assert.That(call.SessionId, Is.EqualTo(source.Session.SessionId));
                active = await host.ShadowReloadAsync(active, document, ct).ConfigureAwait(false);
                Assert.That(active.Generation, Is.GreaterThan(producingGeneration));
                Assert.That(inFlightAction.IsCompleted, Is.False);
                Assert.That(retirement.IsCompleted, Is.False);
                WoTEventOriginDataType after = await client.GetEventProvenanceAsync(eventId, ct)
                    .ConfigureAwait(false);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(before.Generation, Is.EqualTo(producingGeneration));
                    Assert.That(after.Generation, Is.EqualTo(producingGeneration));
                    Assert.That(after.SourceEventId, Is.EqualTo(originalId));
                    Assert.That(after.SourceConditionId, Is.EqualTo(new ExpandedNodeId("ConditionA", SourceNamespace)));
                    Assert.That(after.SourceBranchId, Is.EqualTo(new ExpandedNodeId("Retained", SourceNamespace)));
                    Assert.That(after.ReceiveTime, Is.EqualTo(before.ReceiveTime));
                    Assert.That(after.EncodingMask, Is.EqualTo(0xFFU));
                }
                releaseAction.TrySetResult(true);
                CallMethodResult result = await inFlightAction.ConfigureAwait(false);
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
                await retirement.WaitAsync(ct).ConfigureAwait(false);
                ServiceResultException? reclaimed = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                {
                    _ = await client.GetEventProvenanceAsync(eventId, ct).ConfigureAwait(false);
                });
                Assert.That(reclaimed!.StatusCode, Is.EqualTo(StatusCodes.BadNoData));

                await retained.DisposeAsync().ConfigureAwait(false);
                retained = null;
                await using NativeConditionEvents current = await NativeConditionEvents.OpenAsync(
                    destination.Session, ct, owner).ConfigureAwait(false);
                folder = await FindNativeChildAsync(destination.Session, owner,
                    new QualifiedName("EventBindings", metadata), ct).ConfigureAwait(false);
                NodeId currentDescriptor = await FindNativeChildAsync(destination.Session, folder,
                    new QualifiedName("condition", metadata), ct).ConfigureAwait(false);
                Assert.That(currentDescriptor, Is.Not.EqualTo(descriptor));
                var currentClient = new WoTEventBindingTypeClient(
                    destination.Session, currentDescriptor, NUnitTelemetryContext.Create());
                ByteString currentSourceId = ByteString.From(new byte[] { 0xD3, 0xF1, 0x01, 0x02 });
                await ReportConditionAsync(source, "ConditionA", "PumpA", false, true, currentSourceId, ct)
                    .ConfigureAwait(false);
                ArrayOf<Variant> currentFields = await current.ReadAsync(ct).ConfigureAwait(false);
                Assert.That(currentFields[0].TryGetValue(out ByteString currentEventId), Is.True);
                WoTEventOriginDataType currentOrigin = await currentClient.GetEventProvenanceAsync(currentEventId, ct)
                    .ConfigureAwait(false);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(currentOrigin.Generation, Is.EqualTo(checked((uint)active.Generation)));
                    Assert.That(currentOrigin.SourceEventId, Is.EqualTo(currentSourceId));
                }
                ServiceResultException? inherited = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                {
                    _ = await client.GetEventProvenanceAsync(currentEventId, ct).ConfigureAwait(false);
                });
                Assert.That(inherited!.StatusCode, Is.EqualTo(StatusCodes.BadNoData));
            }
            finally
            {
                releaseAction.TrySetResult(true);
                try
                {
                    if (inFlightAction is not null)
                    {
                        await inFlightAction.ConfigureAwait(false);
                    }
                }
                finally
                {
                    try
                    {
                        if (retained is not null)
                        {
                            await retained.DisposeAsync().ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                        await host.RemoveAsync(active, cleanup.Token).ConfigureAwait(false);
                        calls.Writer.TryComplete();
                    }
                }
            }
        }

        /// <summary>
        /// Observes real committed retirement tasks without replacing preparation, publication, or disposal.
        /// </summary>
        private static INodeManagerLifecycle ObserveRetirement(
            INodeManagerLifecycle lifecycle,
            Action<LifecycleResult> committed)
        {
            var observed = new Mock<INodeManagerCallbackLifecycle>(MockBehavior.Strict);
            observed.SetupGet(owner => owner.Revision).Returns(() => lifecycle.Revision);
            observed.SetupGet(owner => owner.Slots).Returns(() => lifecycle.Slots);
            observed.SetupGet(owner => owner.Registrations).Returns(() => lifecycle.Registrations);
            observed.SetupGet(owner => owner.IsShuttingDown).Returns(() => lifecycle.IsShuttingDown);
            var callbacks = (INodeManagerCallbackLifecycle)lifecycle;
            observed.Setup(owner => owner.CaptureFromReadiness(It.IsAny<NodeManagerReadinessContext>()))
                .Returns((NodeManagerReadinessContext readiness) =>
                    ObservePublicationCapture(callbacks.CaptureFromReadiness(readiness), committed));
            observed.Setup(owner => owner.PrepareFromDecisionAsync(
                It.IsAny<ArrayOf<LifecycleChange>>(), It.IsAny<NodeManagerDecisionContext>(),
                It.IsAny<CancellationToken>()))
                .Returns(async (ArrayOf<LifecycleChange> changes, NodeManagerDecisionContext decision,
                    CancellationToken token) => ObservePreparedBatch(
                        await callbacks.PrepareFromDecisionAsync(changes, decision, token).ConfigureAwait(false),
                        committed));
            observed.Setup(owner => owner.PrepareFromCallbackAsync(
                It.IsAny<ArrayOf<LifecycleChange>>(), It.IsAny<OperationContext>(), It.IsAny<CancellationToken>()))
                .Returns(async (ArrayOf<LifecycleChange> changes, OperationContext context,
                    CancellationToken token) => ObservePreparedBatch(
                        await callbacks.PrepareFromCallbackAsync(changes, context, token).ConfigureAwait(false),
                        committed));
            observed.Setup(owner => owner.CaptureChanges())
                .Returns(() => ObservePublicationCapture(lifecycle.CaptureChanges(), committed));
            observed.Setup(owner => owner.PrepareAsync(
                It.IsAny<ArrayOf<LifecycleChange>>(), It.IsAny<CancellationToken>()))
                .Returns(async (ArrayOf<LifecycleChange> changes, CancellationToken token) =>
                {
                    IPreparedChanges prepared = await lifecycle.PrepareAsync(changes, token)
                        .ConfigureAwait(false);
                    return ObservePreparedBatch(prepared, committed);
                });
            return observed.Object;
        }

        /// <summary>
        /// Observes the captured-publication path used by slot-based lifecycle callers.
        /// </summary>
        private static ILifecycleCapture ObservePublicationCapture(
            ILifecycleCapture capture,
            Action<LifecycleResult> committed)
        {
            var observed = new Mock<ILifecycleCapture>(MockBehavior.Strict);
            observed.Setup(owner => owner.BeginAsync(It.IsAny<CancellationToken>()))
                .Returns(async (CancellationToken cancellationToken) =>
                {
                    ILifecycleWriter publication =
                        await capture.BeginAsync(cancellationToken).ConfigureAwait(false);
                    return ObservePublication(publication, committed);
                });
            return observed.Object;
        }

        /// <summary>
        /// Observes prepared units created through captured publication evidence.
        /// </summary>
        private static ILifecycleWriter ObservePublication(
            ILifecycleWriter publication,
            Action<LifecycleResult> committed)
        {
            var observed = new Mock<ILifecycleWriter>(MockBehavior.Strict);
            observed.SetupGet(owner => owner.IsCurrent).Returns(() => publication.IsCurrent);
            observed.Setup(owner => owner.PrepareAsync(
                It.IsAny<ArrayOf<LifecycleChange>>(), It.IsAny<CancellationToken>()))
                .Returns(async (ArrayOf<LifecycleChange> changes, CancellationToken cancellationToken) =>
                {
                    IPreparedChanges prepared = await publication.PrepareAsync(changes, cancellationToken)
                        .ConfigureAwait(false);
                    return ObservePreparedBatch(prepared, committed);
                });
            observed.Setup(owner => owner.DisposeAsync()).Returns(() => publication.DisposeAsync());
            return observed.Object;
        }

        /// <summary>
        /// Records the real retirement task while preserving prepared ownership and publication.
        /// </summary>
        private static IPreparedChanges ObservePreparedBatch(
            IPreparedChanges prepared,
            Action<LifecycleResult> committed)
        {
            var observed = new Mock<IInternalPreparedChanges>(MockBehavior.Strict);
            observed.SetupGet(owner => owner.Slots).Returns(() => prepared.Slots);
            observed.SetupGet(owner => owner.Registrations).Returns(() => prepared.Registrations);
            observed.SetupGet(owner => owner.IsCommitted).Returns(() => prepared.IsCommitted);
            observed.Setup(owner => owner.SetMetadata(It.IsAny<INodeManagerReadImage>()))
                .Callback<INodeManagerReadImage>(prepared.SetMetadata);
            observed.Setup(owner => owner.SetMetadata(
                It.IsAny<NodeManagerSlot>(), It.IsAny<INodeManagerReadImage>()))
                .Callback<NodeManagerSlot, INodeManagerReadImage>(prepared.SetMetadata);
            observed.Setup(owner => owner.CommitAsync(
                It.IsAny<Func<CancellationToken, ValueTask>>(), It.IsAny<CancellationToken>()))
                .Returns((Func<CancellationToken, ValueTask> decide, CancellationToken cancellation) =>
                    ObserveCommitAsync(prepared.CommitAsync(decide, cancellation), committed));
            observed.Setup(owner => owner.CommitAsync(
                It.IsAny<Func<CancellationToken, ValueTask>>(), It.IsAny<Action>(),
                It.IsAny<CancellationToken>()))
                .Returns((Func<CancellationToken, ValueTask> decide, Action publish,
                    CancellationToken cancellation) =>
                    ObserveCommitAsync(prepared.CommitAsync(decide, publish, cancellation), committed));
            observed.Setup(owner => owner.CommitWithDecisionAsync(
                It.IsAny<Func<NodeManagerDecisionContext, CancellationToken, ValueTask>>(),
                It.IsAny<Action?>(), It.IsAny<CancellationToken>()))
                .Returns((Func<NodeManagerDecisionContext, CancellationToken, ValueTask> decide,
                    Action? publish, CancellationToken cancellation) =>
                    ObserveCommitAsync(prepared.CommitWithDecisionAsync(decide, publish, cancellation), committed));
            observed.Setup(owner => owner.DisposeAsync()).Returns(() => prepared.DisposeAsync());
            return observed.Object;
        }

        /// <summary>
        /// Returns the actual commit result after recording its physical retirement task.
        /// </summary>
        private static async ValueTask<LifecycleResult> ObserveCommitAsync(
            ValueTask<LifecycleResult> commit,
            Action<LifecycleResult> committed)
        {
            LifecycleResult result = await commit.ConfigureAwait(false);
            committed(result);
            return result;
        }
    }
}
#endif
