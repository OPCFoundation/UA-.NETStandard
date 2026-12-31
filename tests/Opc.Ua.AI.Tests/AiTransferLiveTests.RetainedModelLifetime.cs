// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Opc.Ua.AI.Client;
using Opc.Ua.AI.Inference;
using Opc.Ua.AI.Server;
using Opc.Ua.Client;
using Opc.Ua.Server;
using Opc.Ua.Server.Hosting;
using Opc.Ua.Tests;
using ISession = Opc.Ua.Client.ISession;

namespace Opc.Ua.AI.Tests
{
    public sealed partial class AiTransferLiveTests
    {
        /// <summary>
        /// A required output in the same or a later operation can invalidate the entire Call.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [Category("Integration")]
        public Task InlineFallbackRetainedModelCallOverflowAbortsAdoptionAsync(bool later)
        {
            var consumer = new RecordingRetainedModelConsumer();
            var backend = new Mock<IInlineInferenceBackend>();
            backend.SetupGet(p => p.Site).Returns(InferenceSite.OnServer);
            backend.Setup(p => p.ValidateInlineRequest(It.IsAny<InlineInferenceRequest>()))
                .Returns(ServiceResult.Good);
            int calls = 0;
            InferenceAnsweringTarget target = HoldLastActor.CreateTarget("primary", 1);
            backend.Setup(p => p.InvokeInlineAsync(It.IsAny<InlineInferenceRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() =>
                {
                    calls++;
                    return new InlineInferenceExecution(new InvokeMethodStateResult
                    {
                        ServiceResult = ServiceResult.Good,
                        ResponsePayload = !later || calls == 2
                            ? ByteString.From(new byte[16 * 1024]) : ByteString.Empty,
                        ResponseContentType = "application/octet-stream",
                        ResultTimestamp = DateTime.UtcNow,
                        Usage = new UsageDataType(),
                        FinishReason = FinishReasonEnum.Stop,
                        SafetyAssessment = []
                    }, target);
                });
            return WithOwnedAiSessionsAsync(async (session, _, server, telemetry, ct) =>
            {
                var client = new AIClient(session, telemetry);
                NodeId id = (await client.DiscoverDeploymentsAsync(ct).ConfigureAwait(false))[0];
                IAsyncNodeManager? manager = (await ((IServerInternal)server).NodeManager
                    .GetManagerHandleAsync(id, ct).ConfigureAwait(false)).nodeManager;
                var producer = (AINodeManager)manager!;
                DeploymentState deployment = producer.FindPredefinedNode<DeploymentState>(id);
                var fixture = new HoldLastEndpoint(deployment, deployment.Invoke!, default, client.Deployment(id));
                CallMethodRequest request = fixture.Request(
                    s_holdLastBody, k_holdLastMedia, HoldLastParameters(), 9_000);
                ArrayOf<CallMethodRequest> requests = later ? [request, request] : [request];
                var context = (ServiceMessageContext)server.MessageContext;
                int previous = context.MaxMessageSize;
                try
                {
                    context.MaxMessageSize = 8192;
                    ServiceResultException error = await Assert.ThrowsAsync<ServiceResultException>(
                        async () => await session.CallAsync(null, requests, ct).ConfigureAwait(false));
                    Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadResponseTooLarge));
                }
                finally
                {
                    context.MaxMessageSize = previous;
                }
                Assert.That(calls, Is.EqualTo(requests.Count));
                Assert.That(consumer.Outcomes.Single(), Is.False);
                Assert.That(await producer.AddressSpace.RemoveNodeAsync(consumer.Invocation!.Model.ModelNodeId, ct)
                    .ConfigureAwait(false), Is.True);
            }, services =>
            {
                services.AddSingleton(new InferenceBackends(backend.Object));
                services.AddSingleton<IRetainedInferenceModelConsumer>(consumer);
            });
        }

        /// <summary>
        /// A consumer can decline an already acquired hold without rejecting the inference result.
        /// </summary>
        [Test]
        [Category("Integration")]
        public Task InlineFallbackRetainedModelConsumerDisposalDeclinesAdoptionAsync()
        {
            var consumer = new RecordingRetainedModelConsumer();
            consumer.AfterAcquisition = () => consumer.Invocation!.Dispose();
            return ExerciseHostedInlineFallbackAsync(consumer, async (session, _, fixture, _, _, ct) =>
            {
                CallMethodResult result = await fixture.CallAsync(session, ct).ConfigureAwait(false);
                Assert.That(result.OutputArguments, Has.Count.EqualTo(12));
                Assert.That(consumer.Outcomes.Single(), Is.False);
                NodeId id = result.OutputArguments[2].GetNodeId();
                await fixture.Manager.AddressSpace.RemoveNodeAsync(id, ct).ConfigureAwait(false);
                await AssertUnknownModelAsync(session, id, ct).ConfigureAwait(false);
            });
        }

        /// <summary>
        /// Recheck policy after the provider and consumer callbacks for a held answer.
        /// </summary>
        [Test]
        [Category("Integration")]
        public Task InlineFallbackRetainedModelHoldLastPolicyChangeAbortsAdoptionAsync()
        {
            var backend = new HoldLastActor();
            var consumer = new RecordingRetainedModelConsumer { Decline = true };
            return WithOwnedAiSessionsAsync(async (session, _, server, telemetry, ct) =>
            {
                HoldLastEndpoint fixture = await FindHoldLastEndpointAsync(session, server, telemetry, ct)
                    .ConfigureAwait(false);
                await SeedHoldLastAsync(fixture, session, backend, ct).ConfigureAwait(false);
                consumer.Decline = false;
                consumer.AfterAcquisition = () => fixture.Deployment.FallbackPolicy!.Value = FallbackPolicyEnum.Fail;
                AssertHoldLastFailure(await fixture.CallAsync(session, ct).ConfigureAwait(false),
                    "HoldLast disabled during adoption");
                Assert.That(consumer.Outcomes.Single(), Is.False);
            }, services =>
            {
                services.AddSingleton(new InferenceBackends(backend));
                services.AddSingleton<TimeProvider>(backend.Clock);
                services.AddSingleton<IRetainedInferenceModelConsumer>(consumer);
            });
        }

        /// <summary>
        /// The Invoke timeout also bounds the consumer on the ordinary Fail policy.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [Category("Integration")]
        public async Task InlineFallbackRetainedModelPlainInvokeTimeoutAbortsAdoptionAsync(bool throwOnAbort)
        {
            var clock = new HoldLastClock();
            using var logs = new RecordingLoggerProvider(LogLevel.Warning);
            using ILoggerFactory loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(logs));
            var consumer = new RecordingRetainedModelConsumer
            {
                AfterAcquisition = () => clock.Advance(5_000),
                ThrowOnAbort = throwOnAbort
            };
            var backend = new Mock<IInlineInferenceBackend>();
            backend.SetupGet(p => p.Site).Returns(InferenceSite.OnServer);
            backend.Setup(p => p.ValidateInlineRequest(It.IsAny<InlineInferenceRequest>()))
                .Returns(ServiceResult.Good);
            backend.Setup(p => p.InvokeInlineAsync(It.IsAny<InlineInferenceRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateFallbackAnswer(FinishReasonEnum.Stop, HoldLastActor.CreateTarget("primary", 1)));
            await WithOwnedAiSessionsAsync(async (session, _, server, telemetry, ct) =>
            {
                var client = new AIClient(session, telemetry);
                NodeId id = (await client.DiscoverDeploymentsAsync(ct).ConfigureAwait(false))[0];
                IAsyncNodeManager? manager = (await ((IServerInternal)server).NodeManager
                    .GetManagerHandleAsync(id, ct).ConfigureAwait(false)).nodeManager;
                var producer = (AINodeManager)manager!;
                DeploymentState deployment = producer.FindPredefinedNode<DeploymentState>(id);
                Assert.That(deployment.FallbackPolicy!.Value, Is.EqualTo(FallbackPolicyEnum.Fail));
                var fixture = new HoldLastEndpoint(deployment, deployment.Invoke!, default, client.Deployment(id));
                CallMethodResult denied = await fixture.CallAsync(session, ct, expected: StatusCodes.BadTimeout)
                    .ConfigureAwait(false);
                Assert.That(denied.OutputArguments, Is.Empty);
                Assert.That(consumer.Outcomes.Single(), Is.False);
                Assert.That(await producer.AddressSpace.RemoveNodeAsync(consumer.Invocation!.Model.ModelNodeId, ct)
                    .ConfigureAwait(false), Is.True);
            }, services =>
            {
                services.AddSingleton(new InferenceBackends(backend.Object));
                services.AddSingleton<TimeProvider>(clock);
                services.AddSingleton<IRetainedInferenceModelConsumer>(consumer);
                services.AddSingleton(loggerFactory.CreateLogger<AINodeManager>());
            }).ConfigureAwait(false);
            Assert.That(logs.Records.Count(record =>
                record.EventId.Name == "RetainedModelAbortFailed" &&
                record.Exception is InvalidOperationException), Is.EqualTo(throwOnAbort ? 1 : 0));
        }

        /// <summary>
        /// Refusing teardown while a consumer holds the model must leave the published dataset readable.
        /// </summary>
        [Test]
        [Category("Integration")]
        public Task RetainedModelRejectedTeardownPreservesDatasetOwnerAsync()
        {
            byte[] bytes = Encoding.UTF8.GetBytes(k_datasetArtifact);
            AILocalDatasetPublication publication =
                DatasetPublication(ByteString.From(bytes), ByteString.From(ComputeFixtureSha256(bytes)));
            var consumer = new RecordingRetainedModelConsumer();
            return WithFallbackAsync(async (owner, _, _, fixture, _, _, ct) =>
            {
                NodeId folder = await fixture.Client.Operations.ResolveChildAsync(
                    fixture.Client.AIRootId, BrowseNames.Datasets, ct).ConfigureAwait(false);
                ArrayOf<ReferenceDescription> datasets = await BrowseLocalDatasetFolderAsync(owner, folder, ct)
                    .ConfigureAwait(false);
                Assert.That(datasets.Count, Is.EqualTo(1));
                var dataset = ExpandedNodeId.ToNodeId(datasets[0].NodeId, owner.NamespaceUris);
                NodeId version = await fixture.Client.Operations.ResolveChildAsync(dataset, BrowseNames.Version, ct)
                    .ConfigureAwait(false);
                Assert.That(await owner.ReadValueAsync<string>(version, ct).ConfigureAwait(false),
                    Is.EqualTo("run-01"));
                await fixture.PrimaryClient.InvokeAsync(s_holdLastBody, k_holdLastMedia,
                    HoldLastParameters(), 9_000, cancellationToken: ct).ConfigureAwait(false);
                using IRetainedInferenceModelHold? hold = consumer.Hold;
                Assert.That(hold, Is.Not.Null);
                ServiceResultException error = await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await fixture.Manager.DeleteAddressSpaceAsync(ct).ConfigureAwait(false));
                Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
                Assert.That(await owner.ReadValueAsync<string>(version, ct).ConfigureAwait(false),
                    Is.EqualTo("run-01"));
            }, optIn: true, services =>
            {
                services.AddSingleton(publication);
                services.AddSingleton<IRetainedInferenceModelConsumer>(consumer);
            });
        }

        /// <summary>
        /// An exact C5 invocation hold survives replacement refusal and route withdrawals until release.
        /// </summary>
        [Test]
        [Category("Integration")]
        public Task InlineFallbackRetainedModelHoldsExactRegisteredRouteUntilReleaseAsync()
        {
            var consumer = new RecordingRetainedModelConsumer();
            return ExerciseHostedInlineFallbackAsync(consumer,
                async (session, host, fixture, _, alternate, ct) =>
            {
                INodeManagerLifecycle lifecycle = host.Lifecycle;
                NodeManagerSlot slot = FindProducerSlot(lifecycle, fixture.Manager);
                long originalRevision = lifecycle.Revision;
                AIInvokeResult answer = await fixture.PrimaryClient.InvokeAsync(s_holdLastBody, k_holdLastMedia,
                    HoldLastParameters(), 9_000, cancellationToken: ct).ConfigureAwait(false);
                Assert.That(answer.FinishReason, Is.EqualTo(FinishReasonEnum.Stop));
                NodeId modelId = answer.ModelUsed;
                Assert.That(modelId.IsNull, Is.False);
                Assert.That(fixture.Manager.TryGetRetainedInferenceModel(modelId, out RetainedInferenceModel? model),
                    Is.True);
                Assert.That(model!.CopyIdentity(), Is.EqualTo(alternate.Target.CopyIdentity()));

                await AssertModelTypeAsync(session, modelId, ct).ConfigureAwait(false);
                CallMethodResult otherAnswer = await fixture.CallAsync(host.Foreign, ct).ConfigureAwait(false);
                Assert.That(otherAnswer.OutputArguments[2].GetNodeId(), Is.EqualTo(modelId));
                Assert.That(fixture.Manager.TryGetRetainedInferenceModel(otherAnswer.OutputArguments[2].GetNodeId(),
                    out RetainedInferenceModel? other), Is.True);
                Assert.That(other, Is.SameAs(model));
                IRetainedInferenceModelHold? hold = consumer.Hold;
                Assert.That(hold, Is.Not.Null);
                Assert.That(consumer.Invocation, Is.Not.Null);
                foreach (RetainedInferenceModelInvocation invocation in consumer.Invocations)
                {
                    Assert.That(invocation.TryAcquireHold(
                        _ => Assert.Fail("Cannot replay a sealed offer."),
                        out IRetainedInferenceModelHold? replayedHold),
                        Is.False);
                    Assert.That(replayedHold, Is.Null);
                }
                Assert.That(consumer.Calls, Is.EqualTo(2));
                Assert.That(consumer.Outcomes.Single(), Is.True);

                try
                {
                    await Assert.ThatAsync(async () =>
                    {
                        await using IPreparedChanges replacement = await lifecycle.PrepareAsync(
                            [LifecycleChange.Replace(slot, host.Factory)], ct).ConfigureAwait(false);
                    }, Throws.TypeOf<NotSupportedException>().With.Message.EqualTo(
                        "A replacement does not support safe reload.")).ConfigureAwait(false);
                    Assert.That(lifecycle.Revision, Is.EqualTo(originalRevision));
                    await AssertModelTypeAsync(session, modelId, ct).ConfigureAwait(false);

                    var master = (MasterNodeManager)((IServerInternal)host.Server).NodeManager;
                    await Assert.ThatAsync(async () =>
                        await master.UnregisterNamespaceManagerAsync(Namespaces.AI, fixture.Manager, ct),
                        Throws.TypeOf<ServiceResultException>().With.Property(
                            nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadResourceUnavailable));
                    Assert.That(lifecycle.Revision, Is.EqualTo(originalRevision));
                    await AssertModelTypeAsync(session, modelId, ct).ConfigureAwait(false);

                    await using (IPreparedChanges removal = await lifecycle.PrepareAsync(
                        [LifecycleChange.Remove(slot)], ct).ConfigureAwait(false))
                    {
                        AssertProducerSlot(lifecycle, slot, fixture.Manager);
                        await Assert.ThatAsync(async () =>
                            await removal.CommitAsync(cancellationToken: ct),
                            Throws.TypeOf<ServiceResultException>().With.Property(
                                nameof(ServiceResultException.StatusCode)).EqualTo(
                                    StatusCodes.BadResourceUnavailable));
                    }
                    Assert.That(lifecycle.Revision, Is.EqualTo(originalRevision));
                    AssertProducerSlot(lifecycle, slot, fixture.Manager);
                    await AssertModelTypeAsync(session, modelId, ct).ConfigureAwait(false);

                    hold!.Dispose();
                    hold.Dispose();
                    Assert.That(consumer.Invocation!.TryAcquireHold(_ => Assert.Fail("Cannot reuse a released offer."),
                        out IRetainedInferenceModelHold? releasedReplay), Is.False);
                    Assert.That(releasedReplay, Is.Null);
                    long releasedRevision = lifecycle.Revision;
                    await using (IPreparedChanges removal = await lifecycle.PrepareAsync(
                        [LifecycleChange.Remove(slot)], ct).ConfigureAwait(false))
                    {
                        Assert.That(lifecycle.Revision, Is.EqualTo(releasedRevision));
                        await AssertModelTypeAsync(session, modelId, ct).ConfigureAwait(false);
                        LifecycleResult removed =
                            await removal.CommitAsync(cancellationToken: ct).ConfigureAwait(false);
                        Assert.That(removed.Revision, Is.GreaterThan(releasedRevision));
                        Assert.That(lifecycle.Revision, Is.EqualTo(removed.Revision));
                        Assert.That(lifecycle.Slots.ToArray(), Does.Not.Contain(slot));
                        await AssertUnknownModelAsync(session, modelId, ct).ConfigureAwait(false);
                        await removed.Retired.WaitAsync(ct).ConfigureAwait(false);
                    }
                    AssertIdentity(model.CopyIdentity(), answer.ModelUsedIdentity);
                }
                finally
                {
                    hold?.Dispose();
                }
            });
        }

        /// <summary>
        /// A later method can return after cancellation while an earlier result still has a provisional hold.
        /// </summary>
        [Test]
        [Category("Integration")]
        public Task InlineFallbackRetainedModelCancelledBatchReleasesEarlierHoldAsync()
        {
            var consumer = new RecordingRetainedModelConsumer();
            return ExerciseHostedInlineFallbackAsync(consumer, async (session, _, fixture, source, _, ct) =>
            {
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                source.OnAttempt = async (_, _) =>
                {
                    if (source.Attempts == 2)
                    {
                        entered.TrySetResult();
                        await resume.Task.WaitAsync(ct).ConfigureAwait(false);
                    }
                };
                const uint handle = 625;
                Task<CallResponse> pending = session.CallAsync(new RequestHeader { RequestHandle = handle },
                    [fixture.Request(30_000), fixture.Request(30_000)], ct).AsTask();
                try
                {
                    await entered.Task.WaitAsync(ct).ConfigureAwait(false);
                    Assert.That(consumer.Hold, Is.Not.Null);
                    Assert.That(consumer.Outcomes, Is.Empty);
                    CancelResponse cancelled = await session.CancelAsync(null, handle, ct).ConfigureAwait(false);
                    Assert.That(cancelled.CancelCount, Is.EqualTo(1));
                }
                finally
                {
                    resume.TrySetResult();
                }
                ServiceResultException error = await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await pending.ConfigureAwait(false));
                Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadRequestCancelledByClient));
                Assert.That(consumer.Outcomes.Single(), Is.False);
                Assert.That(await fixture.Manager.AddressSpace.RemoveNodeAsync(
                    consumer.Invocation!.Model.ModelNodeId, ct).ConfigureAwait(false), Is.True);
            });
        }

        /// <summary>
        /// Held model nodes refuse replacement and deletion until their exact dependent releases the hold.
        /// </summary>
        [Test]
        [Category("Integration")]
        public Task InlineFallbackRetainedModelRefusesLocalNodeMutationUntilReleaseAsync()
        {
            var consumer = new RecordingRetainedModelConsumer();
            return ExerciseHostedInlineFallbackAsync(consumer, async (session, host, fixture, _, _, ct) =>
            {
                AINodeManager producer = fixture.Manager;
                NodeManagerSlot slot = FindProducerSlot(host.Lifecycle, producer);
                AIInvokeResult answer = await fixture.PrimaryClient.InvokeAsync(s_holdLastBody, k_holdLastMedia,
                    HoldLastParameters(), 9_000, cancellationToken: ct).ConfigureAwait(false);
                Assert.That(answer.FinishReason, Is.EqualTo(FinishReasonEnum.Stop));
                NodeId modelId = answer.ModelUsed;
                ModelState original = producer.FindPredefinedNode<ModelState>(modelId);
                Assert.That(original, Is.Not.Null);
                Assert.That(producer.TryGetRetainedInferenceModel(modelId, out RetainedInferenceModel? model), Is.True);
                await AssertModelTypeAsync(session, modelId, ct).ConfigureAwait(false);
                long revision = host.Lifecycle.Revision;
                IRetainedInferenceModelHold hold = consumer.Hold!;
                try
                {
                    var replacement = (ModelState)original.Clone();
                    replacement.DisplayName = new LocalizedText("LocalReplacement");
                    await Assert.ThatAsync(async () =>
                        await producer.AddressSpace.ReplaceInstanceAsync(
                            original, replacement, cancellationToken: ct),
                        Throws.TypeOf<ServiceResultException>().With.Property(
                            nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadInvalidState));
                    Assert.That(producer.FindPredefinedNode<NodeState>(modelId), Is.SameAs(original));
                    await AssertModelTypeAsync(session, modelId, ct).ConfigureAwait(false);
                    Assert.That(host.Lifecycle.Revision, Is.EqualTo(revision));
                    AssertProducerSlot(host.Lifecycle, slot, fixture.Manager);

                    await Assert.ThatAsync(async () =>
                        await producer.AddressSpace.RemoveNodeAsync(modelId, ct),
                        Throws.TypeOf<ServiceResultException>().With.Property(
                            nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadInvalidState));
                    await AssertModelTypeAsync(session, modelId, ct).ConfigureAwait(false);
                    NodeId modelsFolder = await fixture.Client.Operations.ResolveChildAsync(
                        producer.RootId, BrowseNames.Models, ct).ConfigureAwait(false);
                    await Assert.ThatAsync(async () =>
                        await producer.AddressSpace.RemoveNodeAsync(modelsFolder, ct),
                        Throws.TypeOf<ServiceResultException>().With.Property(
                            nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadInvalidState));
                    await AssertModelTypeAsync(session, modelId, ct).ConfigureAwait(false);
                    Assert.That(host.Lifecycle.Revision, Is.EqualTo(revision));
                    AssertProducerSlot(host.Lifecycle, slot, fixture.Manager);
                    Assert.That(producer.TryGetRetainedInferenceModel(
                        modelId, out RetainedInferenceModel? after), Is.True);
                    Assert.That(after, Is.SameAs(model));
                    AssertIdentity(after!.CopyIdentity(), answer.ModelUsedIdentity);

                    hold.Dispose();
                    await producer.AddressSpace.ReplaceInstanceAsync(original, replacement, cancellationToken: ct)
                        .ConfigureAwait(false);
                    Assert.That(producer.FindPredefinedNode<ModelState>(modelId), Is.SameAs(replacement));
                    await AssertModelTypeAsync(session, modelId, ct).ConfigureAwait(false);
                    Assert.That(producer.TryGetRetainedInferenceModel(modelId, out _), Is.False);
                    CallMethodResult stale = await fixture.CallAsync(session, ct, expected: StatusCodes.BadInvalidState)
                        .ConfigureAwait(false);
                    Assert.That(stale.OutputArguments, Is.Empty);
                    Assert.That(consumer.Calls, Is.EqualTo(1));

                    CallMethodResult recovered = await fixture.CallAsync(session, ct).ConfigureAwait(false);
                    NodeId freshId = recovered.OutputArguments[2].GetNodeId();
                    Assert.That(freshId, Is.Not.EqualTo(modelId));
                    Assert.That(producer.FindPredefinedNode<ModelState>(modelId), Is.SameAs(replacement));
                    Assert.That(producer.TryGetRetainedInferenceModel(freshId, out RetainedInferenceModel? fresh),
                        Is.True);
                    Assert.That(consumer.Calls, Is.EqualTo(2));
                    Assert.That(consumer.Invocations[1].Model, Is.SameAs(fresh));
                    AssertIdentity(fresh!.CopyIdentity(), answer.ModelUsedIdentity);
                    await AssertModelTypeAsync(session, freshId, ct).ConfigureAwait(false);
                }
                finally
                {
                    hold.Dispose();
                }
            });
        }

        /// <summary>
        /// A dependent that fails after acquisition cannot leak the route hold into a failed invocation.
        /// </summary>
        [Test]
        [Category("Integration")]
        public Task InlineFallbackRetainedModelAbortReleasesExactRouteHoldAsync()
        {
            var consumer = new AbortingRetainedModelConsumer();
            return ExerciseHostedInlineFallbackAsync(consumer, async (session, host, fixture, _, _, ct) =>
            {
                await Assert.ThatAsync(async () =>
                    await fixture.PrimaryClient.InvokeAsync(
                        s_holdLastBody, k_holdLastMedia, HoldLastParameters(), 9_000, cancellationToken: ct),
                    Throws.InstanceOf<ServiceResultException>()).ConfigureAwait(false);
                Assert.That(consumer.Calls, Is.EqualTo(1));
                Assert.That(consumer.Hold, Is.Not.Null);
                Assert.That(consumer.Aborted, Is.True);

                NodeManagerSlot slot = FindProducerSlot(host.Lifecycle, fixture.Manager);
                await using IPreparedChanges removal = await host.Lifecycle.PrepareAsync(
                    [LifecycleChange.Remove(slot)], ct).ConfigureAwait(false);
                LifecycleResult result = await removal.CommitAsync(cancellationToken: ct).ConfigureAwait(false);
                await result.Retired.WaitAsync(ct).ConfigureAwait(false);
                Assert.That(host.Lifecycle.Slots.ToArray(), Does.Not.Contain(slot));
            });
        }

        /// <summary>
        /// A retirement reservation excludes a dependency admission racing the exact invocation's callback.
        /// </summary>
        [Test]
        [Category("Integration")]
        public Task InlineFallbackRetainedModelRetirementReservationWinsAcquisitionRaceAsync()
        {
            var consumer = new RacingRetainedModelConsumer();
            return ExerciseHostedInlineFallbackAsync(consumer, async (session, host, fixture, _, _, ct) =>
            {
                Task<AIInvokeResult> invocation = fixture.PrimaryClient
                    .InvokeAsync(s_holdLastBody, k_holdLastMedia, HoldLastParameters(), 9_000,
                        cancellationToken: ct)
                    .AsTask();
                await consumer.Entered.Task.WaitAsync(ct).ConfigureAwait(false);

                NodeManagerSlot slot = FindProducerSlot(host.Lifecycle, fixture.Manager);
                await using IPreparedChanges removal = await host.Lifecycle.PrepareAsync(
                    [LifecycleChange.Remove(slot)], ct).ConfigureAwait(false);
                TaskCompletionSource<bool> decisionEntered =
                    new(TaskCreationOptions.RunContinuationsAsynchronously);
                TaskCompletionSource<bool> continueDecision =
                    new(TaskCreationOptions.RunContinuationsAsynchronously);
                Task<LifecycleResult> publication = removal.CommitAsync(async token =>
                {
                    decisionEntered.TrySetResult(true);
                    await continueDecision.Task.WaitAsync(token).ConfigureAwait(false);
                }, ct).AsTask();
                await decisionEntered.Task.WaitAsync(ct).ConfigureAwait(false);
                consumer.Continue.TrySetResult(true);
                try
                {
                    Assert.That(await consumer.Acquired.Task.WaitAsync(ct).ConfigureAwait(false), Is.False);
                    await Assert.ThatAsync(() => invocation,
                        Throws.InstanceOf<ServiceResultException>()).ConfigureAwait(false);
                }
                finally
                {
                    continueDecision.TrySetResult(true);
                }

                LifecycleResult removed = await publication.ConfigureAwait(false);
                await removed.Retired.WaitAsync(ct).ConfigureAwait(false);
                Assert.That(host.Lifecycle.Slots.ToArray(), Does.Not.Contain(slot));
            });
        }

        /// <summary>
        /// Server shutdown retires the current dependent before withdrawing the selected producer.
        /// </summary>
        [Test]
        [Category("Integration")]
        public async Task InlineFallbackRetainedModelShutdownRetiresDependentBeforeProducerAsync()
        {
            var consumer = new RecordingRetainedModelConsumer();
            await ExerciseHostedInlineFallbackAsync(consumer, async (_, _, fixture, _, _, ct) =>
            {
                AIInvokeResult answer = await fixture.PrimaryClient.InvokeAsync(s_holdLastBody, k_holdLastMedia,
                    HoldLastParameters(), 9_000, cancellationToken: ct).ConfigureAwait(false);
                Assert.That(answer.ModelUsed.IsNull, Is.False);
                Assert.That(consumer.Hold, Is.Not.Null);
            }).ConfigureAwait(false);
            Assert.That(consumer.RetireCalls, Is.EqualTo(1));
        }

        /// <summary>
        /// A callback is not the final authorization or Invoke budget boundary.
        /// </summary>
        [TestCase("primary")]
        [TestCase("answering")]
        [TestCase("timeout")]
        [Category("Integration")]
        public Task InlineFallbackRetainedModelRechecksAdoptionAsync(string change)
        {
            var consumer = new RecordingRetainedModelConsumer();
            return ExerciseHostedInlineFallbackAsync(consumer, async (session, _, fixture, source, _, ct) =>
            {
                consumer.AfterAcquisition = () =>
                {
                    if (change == "timeout")
                    {
                        source.Clock.Advance(1_000);
                    }
                    else
                    {
                        DeploymentState deployment = change == "primary" ? fixture.Primary : fixture.Target;
                        deployment.Invoke!.Executable = false;
                    }
                };
                StatusCode expected = change == "timeout" ? StatusCodes.BadTimeout : StatusCodes.BadUserAccessDenied;
                CallMethodResult denied = await fixture.CallAsync(session, ct, timeout: 1_000, expected: expected)
                    .ConfigureAwait(false);
                Assert.That(denied.OutputArguments, Is.Empty);
                Assert.That(consumer.Hold, Is.Not.Null);
                Assert.That(consumer.Outcomes.Single(), Is.False);
                NodeId id = consumer.Invocation!.Model.ModelNodeId;
                await fixture.Manager.AddressSpace.RemoveNodeAsync(id, ct).ConfigureAwait(false);
                await AssertUnknownModelAsync(session, id, ct).ConfigureAwait(false);
            });
        }

        /// <summary>
        /// The producer aborts an adopted result if its Invoke budget expires before storing a receipt.
        /// </summary>
        [Test]
        [Category("Integration")]
        public Task InlineFallbackRetainedModelHoldLastTimeoutAbortsAdoptionAsync()
        {
            var backend = new HoldLastActor { Mode = HoldLastMode.Fresh };
            var consumer = new RecordingRetainedModelConsumer { AfterAcquisition = () => backend.Clock.Advance(5_000) };
            return WithOwnedAiSessionsAsync(async (session, _, server, telemetry, ct) =>
            {
                HoldLastEndpoint fixture = await FindHoldLastEndpointAsync(session, server, telemetry, ct)
                    .ConfigureAwait(false);
                AssertHoldLastFailure(await fixture.CallAsync(session, ct, timeout: 5_000).ConfigureAwait(false),
                    "adoption exceeded the Invoke budget");
                Assert.That(consumer.Outcomes.Single(), Is.False);
                Assert.That(backend.ReceiptsIssued, Is.Zero);
                NodeId id = consumer.Invocation!.Model.ModelNodeId;
                IAsyncNodeManager? manager = (await ((IServerInternal)server).NodeManager
                    .GetManagerHandleAsync(id, ct).ConfigureAwait(false)).nodeManager;
                await ((AINodeManager)manager!).AddressSpace.RemoveNodeAsync(id, ct).ConfigureAwait(false);
                await AssertUnknownModelAsync(session, id, ct).ConfigureAwait(false);
            }, services =>
            {
                services.AddSingleton(new InferenceBackends(backend));
                services.AddSingleton<TimeProvider>(backend.Clock);
                services.AddSingleton<IRetainedInferenceModelConsumer>(consumer);
            });
        }

        /// <summary>
        /// Shutdown closes hold admission before waiting for an already running consumer.
        /// </summary>
        [Test]
        [Category("Integration")]
        public Task InlineFallbackRetainedModelShutdownDrainsAdoptionAsync()
        {
            var consumer = new RacingRetainedModelConsumer();
            return ExerciseHostedInlineFallbackAsync(consumer, async (_, _, fixture, _, _, ct) =>
            {
                Task<AIInvokeResult> invocation = fixture.PrimaryClient
                    .InvokeAsync(s_holdLastBody, k_holdLastMedia, HoldLastParameters(), 9_000, cancellationToken: ct)
                    .AsTask();
                await consumer.Entered.Task.WaitAsync(ct).ConfigureAwait(false);
                Task shutdown = fixture.Manager.PrepareForShutdownAsync().AsTask();
                bool retiredEarly = consumer.Retired || shutdown.IsCompleted;
                consumer.Continue.TrySetResult(true);
                await shutdown.WaitAsync(ct).ConfigureAwait(false);
                bool acquired = await consumer.Acquired.Task.WaitAsync(ct).ConfigureAwait(false);
                Assert.That(retiredEarly, Is.False);
                Assert.That(acquired, Is.False);
                Assert.That(consumer.Retired, Is.True);
                await Assert.ThatAsync(() => invocation, Throws.InstanceOf<ServiceResultException>())
                    .ConfigureAwait(false);
            });
        }

        private static async Task AssertModelTypeAsync(ISession session, NodeId modelId, CancellationToken ct)
        {
            await AssertNativeTypeDefinitionAsync(
                session, modelId, new NodeId(ObjectTypes.ModelType, modelId.NamespaceIndex), ct).ConfigureAwait(false);
        }

        private static async Task AssertNativeTypeDefinitionAsync(
            ISession session, NodeId modelId, NodeId expected, CancellationToken ct)
        {
            (ArrayOf<ArrayOf<ReferenceDescription>> references, ArrayOf<ServiceResult> errors) =
                await session.ManagedBrowseAsync(null, null, [modelId], 0, BrowseDirection.Forward,
                    Ua.ReferenceTypeIds.HasTypeDefinition, false, 0, ct).ConfigureAwait(false);
            Assert.That(errors[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(references[0].Count, Is.EqualTo(1));
            Assert.That(ExpandedNodeId.ToNodeId(references[0][0].NodeId, session.NamespaceUris),
                Is.EqualTo(expected));
        }

        private static async Task AssertUnknownModelAsync(ISession session, NodeId modelId, CancellationToken ct)
        {
            ReadResponse read = await session.ReadAsync(null, 0, TimestampsToReturn.Neither,
                [new ReadValueId { NodeId = modelId, AttributeId = Attributes.NodeClass }], ct).ConfigureAwait(false);
            Assert.That(read.Results[0].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
        }

        private sealed record InlineFallbackHost(
            IServerContext Server, ISession Foreign, INodeManagerLifecycle Lifecycle, AINodeManagerFactory Factory);

        /// <summary>
        /// Runs the exact opt-in fallback fixture with a registered dependent and the hosted lifecycle services.
        /// </summary>
        private static Task ExerciseHostedInlineFallbackAsync(
            IRetainedInferenceModelConsumer retainedModelConsumer,
            Func<ISession, InlineFallbackHost, FallbackFixture, FallbackPrimaryActor, FallbackTargetActor,
                CancellationToken, Task> verify)
        {
            var capture = new LifetimeHostCapture();
            return WithFallbackAsync(
                (session, foreign, server, fixture, source, alternate, ct) =>
                {
                    Assert.That(capture.Lifecycle, Is.Not.Null);
                    var host = new InlineFallbackHost(server, foreign, capture.Lifecycle!, capture.Factory!);
                    return verify(session, host, fixture, source, alternate, ct);
                },
                optIn: true,
                services =>
                {
                    services.AddSingleton(retainedModelConsumer);
                    services.AddSingleton<IServerStartupTask>(provider =>
                        capture.Bind(
                            provider.GetRequiredService<INodeManagerLifecycle>(),
                            provider.GetRequiredService<AINodeManagerFactory>()));
                });
        }

        private static NodeManagerSlot FindProducerSlot(INodeManagerLifecycle lifecycle, AINodeManager producer)
        {
            NodeManagerSlot[] slots = lifecycle.Slots.ToArray()!;
            return slots.Single(slot =>
                slot.TryGetCurrent(out NodeManagerSlotSnapshot current) &&
                ReferenceEquals(current.NodeManager, producer));
        }

        private static void AssertProducerSlot(
            INodeManagerLifecycle lifecycle, NodeManagerSlot slot, AINodeManager producer)
        {
            Assert.That(lifecycle.Slots.ToArray(), Does.Contain(slot));
            Assert.That(slot.TryGetCurrent(out NodeManagerSlotSnapshot current), Is.True);
            Assert.That(current.NodeManager, Is.SameAs(producer));
        }

        private static void AssertIdentity(InferenceModelIdentity actual, ModelIdentitySnapshotDataType? expected)
        {
            Assert.That(expected, Is.Not.Null);
            Assert.That(actual.ModelId, Is.EqualTo(expected!.ModelId));
            Assert.That(actual.Version, Is.EqualTo(expected.Version));
            Assert.That(actual.Digest, Is.EqualTo(expected.Digest));
            Assert.That(actual.DigestAlgorithm, Is.EqualTo(expected.DigestAlgorithm));
            Assert.That(actual.DigestProvenance, Is.EqualTo(expected.DigestProvenance));
        }

        /// <summary>
        /// Captures the hosted lifecycle services that the shared signed fixture does not surface.
        /// </summary>
        private sealed class LifetimeHostCapture : IServerStartupTask
        {
            public INodeManagerLifecycle? Lifecycle { get; private set; }

            public AINodeManagerFactory? Factory { get; private set; }

            public LifetimeHostCapture Bind(INodeManagerLifecycle lifecycle, AINodeManagerFactory factory)
            {
                Lifecycle = lifecycle;
                Factory = factory;
                return this;
            }

            public ValueTask OnServerStartedAsync(IServerContext server, CancellationToken cancellationToken = default)
            {
                return default;
            }
        }

        private sealed class RecordingRetainedModelConsumer : IRetainedInferenceModelConsumer
        {
            public ValueTask OnRetainedInferenceModelAsync(
                RetainedInferenceModelInvocation invocation,
                CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Calls++;
                Invocation ??= invocation;
                Invocations.Add(invocation);
                if (Decline || Hold is not null)
                {
                    return default;
                }
                if (!invocation.TryAcquireHold(Complete, out IRetainedInferenceModelHold? hold))
                {
                    throw new InvalidOperationException("The exact invocation could not retain its ModelType.");
                }
                Hold = hold;
                AfterAcquisition?.Invoke();
                return default;
            }

            public Action? AfterAcquisition { get; set; }

            public bool Decline { get; set; }

            public bool ThrowOnAbort { get; init; }

            public List<bool> Outcomes { get; } = [];

            public int Calls { get; private set; }

            public RetainedInferenceModelInvocation? Invocation { get; private set; }

            public IRetainedInferenceModelHold? Hold { get; private set; }

            public List<RetainedInferenceModelInvocation> Invocations { get; } = [];

            public ValueTask RetireRetainedInferenceModelsAsync()
            {
                RetireCalls++;
                Hold?.Dispose();
                return default;
            }

            public int RetireCalls { get; private set; }

            private void Complete(bool accepted)
            {
                Outcomes.Add(accepted);
                if (!accepted && ThrowOnAbort)
                {
                    throw new InvalidOperationException("Consumer rejected abort notification.");
                }
            }
        }

        private sealed class AbortingRetainedModelConsumer : IRetainedInferenceModelConsumer
        {
            public ValueTask OnRetainedInferenceModelAsync(
                RetainedInferenceModelInvocation invocation,
                CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Calls++;
                Assert.That(invocation.TryAcquireHold(accepted => Aborted = !accepted,
                    out IRetainedInferenceModelHold? hold), Is.True);
                Hold = hold;
                throw new InvalidOperationException("The dependent did not adopt the accepted result.");
            }

            public int Calls { get; private set; }

            public bool Aborted { get; private set; }

            public IRetainedInferenceModelHold? Hold { get; private set; }

            public ValueTask RetireRetainedInferenceModelsAsync()
            {
                Hold?.Dispose();
                return default;
            }
        }

        private sealed class RacingRetainedModelConsumer : IRetainedInferenceModelConsumer
        {
            public async ValueTask OnRetainedInferenceModelAsync(
                RetainedInferenceModelInvocation invocation,
                CancellationToken cancellationToken = default)
            {
                Entered.TrySetResult(true);
                await Continue.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                bool acquired = invocation.TryAcquireHold(
                    _ => Assert.Fail("A retired producer cannot adopt a result."),
                    out IRetainedInferenceModelHold? hold);
                Acquired.TrySetResult(acquired);
                hold?.Dispose();
                if (!acquired)
                {
                    throw new InvalidOperationException("The reserved route withdrawal won the admission race.");
                }
            }

            public TaskCompletionSource<bool> Entered { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public TaskCompletionSource<bool> Continue { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public TaskCompletionSource<bool> Acquired { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public bool Retired { get; private set; }

            public ValueTask RetireRetainedInferenceModelsAsync()
            {
                Retired = true;
                return default;
            }
        }
    }
}
