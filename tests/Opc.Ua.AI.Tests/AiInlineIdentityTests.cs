// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.AI.Inference;
using Opc.Ua.AI.Server;
using Opc.Ua.Server;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.AI.Tests
{
    /// <summary>
    /// Exercises producer-owned provenance through the generated local Invoke method.
    /// </summary>
    [TestFixture]
    public sealed class AIInlineIdentityTests
    {
        [TestCase(true)]
        [TestCase(false)]
        public async Task InFlightAnswerRetainsTheOriginalModelHandleAfterRebindAsync(bool withDigest)
        {
            byte[] digest = withDigest ? new byte[32] : [];
            if (withDigest)
            {
                digest[0] = 0xa1;
            }
            var expectedDigest = ByteString.From(digest.AsSpan());
            string version = withDigest ? "v1" : string.Empty;
            var actor = new InlineActor { Target = CreateTarget("primary", version, digest) };
            using AINodeManager manager = await CreateAsync(actor).ConfigureAwait(false);
            (ServiceResult status, List<Variant> outputs) = await InvokeAsync(manager).ConfigureAwait(false);
            RetainedInferenceModel original = GetRetainedModel(manager, status, outputs);

            var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            InferenceAnsweringTarget oldTarget = actor.Target!;
            actor.AfterCapture = async (target, ct) =>
            {
                if (ReferenceEquals(target, oldTarget))
                {
                    captured.SetResult();
                    await release.Task.WaitAsync(ct).ConfigureAwait(false);
                }
            };

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            Task<(ServiceResult Status, List<Variant> Outputs)> pending = InvokeAsync(manager, ct: timeout.Token);
            try
            {
                await captured.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                actor.Target = CreateTarget("primary", "v2", new byte[32]);
                Array.Clear(digest);
                (status, outputs) = await InvokeAsync(manager, ct: timeout.Token).ConfigureAwait(false);
                RetainedInferenceModel replacement = GetRetainedModel(manager, status, outputs);
                var deployment = manager.FindPredefinedNode<DeploymentState>(manager.PrimaryDeploymentId);
                var configured = manager.FindPredefinedNode<ModelState>(actor.ConfiguredModelId);
                NodeId usesModel = ExpandedNodeId.ToNodeId(
                    ReferenceTypeIds.UsesModel, manager.SystemContext.NamespaceUris);
                Assert.That(deployment.RemoveReference(usesModel, false, configured.NodeId), Is.True);
                Assert.That(configured.RemoveReference(usesModel, true, deployment.NodeId), Is.True);
                var updated = manager.FindPredefinedNode<ModelState>(replacement.ModelNodeId);
                deployment.AddReference(usesModel, false, updated.NodeId);
                updated.AddReference(usesModel, true, deployment.NodeId);
                configured.ModelId!.Value = "edited-metadata";
                configured.Version!.Value = "edited-version";
                configured.Digest!.Value = ByteString.From([0xff]);

                Assert.That(manager.TryGetRetainedInferenceModel(configured.NodeId, out _), Is.False);
                Assert.That(replacement.ModelNodeId, Is.Not.EqualTo(original.ModelNodeId));
                Assert.That(replacement.CopyIdentity().Version, Is.EqualTo("v2"));
                Assert.That(outputs[0].GetByteString(), Is.EqualTo(ByteString.From([2])));
                Assert.That(oldTarget.CopyIdentity().Digest, Is.EqualTo(expectedDigest));
                Assert.That(deployment.State!.Value, Is.EqualTo(DeploymentStateEnum.Ready));
            }
            finally
            {
                release.TrySetResult();
                (status, outputs) = await pending.ConfigureAwait(false);
            }

            RetainedInferenceModel retained = GetRetainedModel(manager, status, outputs);
            InferenceModelIdentity identity = retained.CopyIdentity();
            ModelIdentitySnapshotDataType wireIdentity = ReadIdentity(manager, outputs);
            var node = manager.FindPredefinedNode<ModelState>(original.ModelNodeId);
            var current = manager.FindPredefinedNode<DeploymentState>(manager.PrimaryDeploymentId);
            ServiceResult write = node.Version!.WriteAttribute(manager.SystemContext, Attributes.Value,
                NumericRange.Null, new DataValue(Variant.From("rewritten")));

            Assert.Multiple(() =>
            {
                Assert.That(retained, Is.SameAs(original));
                Assert.That(retained.DeploymentNodeId, Is.EqualTo(manager.PrimaryDeploymentId));
                Assert.That(retained.DeploymentId, Is.EqualTo("primary"));
                Assert.That(current.State!.Value, Is.EqualTo(DeploymentStateEnum.Ready));
                Assert.That(outputs[0].GetByteString(), Is.EqualTo(ByteString.From([1])));
                Assert.That(write.StatusCode, Is.EqualTo(StatusCodes.BadNotWritable));
                Assert.That(identity.ModelId, Is.EqualTo("urn:fixture:answer"));
                Assert.That(identity.Version, Is.EqualTo(version));
                Assert.That(identity.Digest, Is.EqualTo(expectedDigest));
                Assert.That(identity.DigestAlgorithm, Is.EqualTo(withDigest ? "SHA-256" : string.Empty));
                Assert.That(identity.DigestProvenance, Is.EqualTo(withDigest
                    ? DigestProvenanceEnum.DeclaredBySource : DigestProvenanceEnum.NotAvailable));
                Assert.That(wireIdentity.ModelId, Is.EqualTo(identity.ModelId));
                Assert.That(wireIdentity.Version, Is.EqualTo(identity.Version));
                Assert.That(wireIdentity.Digest.IsNull, Is.False);
                Assert.That(wireIdentity.Digest, Is.EqualTo(identity.Digest));
                Assert.That(wireIdentity.DigestAlgorithm, Is.EqualTo(identity.DigestAlgorithm));
                Assert.That(wireIdentity.DigestProvenance, Is.EqualTo(identity.DigestProvenance));
                Assert.That(outputs[4].GetBoolean(), Is.False);
                Assert.That(outputs[5].TryGetValue(out DateTimeUtc finalization), Is.True);
                Assert.That(finalization, Is.EqualTo(InlineActor.FinalizedAt));
                Assert.That(node.ModelId!.Value, Is.EqualTo(identity.ModelId));
                Assert.That(node.Version!.Value, Is.EqualTo(identity.Version));
                Assert.That(node.Digest!.Value, Is.EqualTo(identity.Digest));
                Assert.That(node.DigestAlgorithm!.Value, Is.EqualTo(identity.DigestAlgorithm));
                Assert.That(node.DigestProvenance!.Value, Is.EqualTo(identity.DigestProvenance));
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task MetadataOnlyInvocationRepublishesStaleAnsweringModelAsync(bool replace)
        {
            var actor = new InlineActor { Target = CreateTarget("primary", "v1", []) };
            using AINodeManager manager = await CreateAsync(actor).ConfigureAwait(false);
            (ServiceResult status, List<Variant> outputs) = await InvokeAsync(manager).ConfigureAwait(false);
            RetainedInferenceModel first = GetRetainedModel(manager, status, outputs);
            var original = manager.FindPredefinedNode<ModelState>(first.ModelNodeId);
            var models = manager.FindPredefinedNode<AiRootState>(manager.RootId).Models!;
            ModelState? replacement = null;
            if (replace)
            {
                replacement = (ModelState)original.Clone();
                await manager.AddressSpace.ReplaceInstanceAsync(original, replacement).ConfigureAwait(false);
            }
            else
            {
                Assert.That(await manager.AddressSpace.RemoveNodeAsync(first.ModelNodeId).ConfigureAwait(false),
                    Is.True);
            }

            (status, outputs) = await InvokeAsync(manager).ConfigureAwait(false);
            RetainedInferenceModel fresh = GetRetainedModel(manager, status, outputs);
            Assert.That(fresh.ModelNodeId, Is.Not.EqualTo(first.ModelNodeId));
            Assert.That(fresh.CopyIdentity(), Is.EqualTo(first.CopyIdentity()));
            Assert.That(manager.TryGetRetainedInferenceModel(first.ModelNodeId, out _), Is.False);
            Assert.That(manager.IndexedNode(first.ModelNodeId), Is.SameAs(replacement));
            var node = manager.FindPredefinedNode<ModelState>(fresh.ModelNodeId);
            Assert.That(node.BrowseName, Is.Not.EqualTo(original.BrowseName));
            Assert.That(models.FindChild(manager.SystemContext, node.BrowseName), Is.SameAs(node));

            (status, outputs) = await InvokeAsync(manager).ConfigureAwait(false);
            Assert.That(GetRetainedModel(manager, status, outputs), Is.SameAs(fresh));
        }

        [Test]
        public async Task RejectedAnswerDuringModelsDeletionLeavesNoChildAsync()
        {
            var actor = new InlineActor { Target = CreateTarget("primary", "v1", []) };
            using AINodeManager manager = await CreateAsync(actor).ConfigureAwait(false);
            var root = manager.FindPredefinedNode<AiRootState>(manager.RootId);
            FolderState models = root.Models!;
            var before = new List<BaseInstanceState>();
            models.GetChildren(manager.SystemContext, before);
            var during = new List<BaseInstanceState>();
            // The root's deletion callback runs while Models is reserved but still indexed.
            root.OnStateChangedAsync = async (_, _, changes, ct) =>
            {
                if ((changes & NodeStateChangeMasks.Deleted) != 0)
                {
                    Assert.That(manager.IndexedNode(models.NodeId), Is.SameAs(models));
                    (ServiceResult status, List<Variant> outputs) = await InvokeAsync(manager, ct: ct)
                        .ConfigureAwait(false);
                    Assert.That(status.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
                    Assert.That(outputs, Is.Empty);
                    models.GetChildren(manager.SystemContext, during);
                }
            };

            Assert.That(await manager.AddressSpace.RemoveNodeAsync(root.NodeId).ConfigureAwait(false), Is.True);
            Assert.That(during, Is.EqualTo(before));
            var remaining = new List<BaseInstanceState>();
            models.GetChildren(manager.SystemContext, remaining);
            Assert.That(remaining, Is.Empty);
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task UnattributedSuccessDoesNotPublishAnAnswerAsync(bool foreign)
        {
            var actor = new InlineActor { Target = foreign ? CreateTarget("foreign", "v1", []) : null };
            using AINodeManager manager = await CreateAsync(actor).ConfigureAwait(false);
            int before = manager.CountIndexed<ModelState>();
            (ServiceResult status, List<Variant> outputs) = await InvokeAsync(manager).ConfigureAwait(false);

            Assert.That(status.StatusCode, Is.EqualTo(StatusCodes.BadUnexpectedError));
            Assert.That(outputs, Is.Empty);
            Assert.That(manager.CountIndexed<ModelState>(), Is.EqualTo(before));
        }

        [Test]
        public async Task AcceptedFailureWithoutExecutionDoesNotClaimAModelAsync()
        {
            var actor = new InlineActor { Fail = true };
            using AINodeManager manager = await CreateAsync(actor).ConfigureAwait(false);
            int before = manager.CountIndexed<ModelState>();
            (ServiceResult status, List<Variant> outputs) = await InvokeAsync(manager).ConfigureAwait(false);

            Assert.That(status.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(outputs, Has.Count.EqualTo(12));
            Assert.That(outputs[0].GetByteString(), Is.EqualTo(ByteString.Empty));
            Assert.That(outputs[2].GetNodeId().IsNull, Is.True);
            ModelIdentitySnapshotDataType identity = ReadIdentity(manager, outputs);
            Assert.That(identity.ModelId, Is.Empty);
            Assert.That(identity.Version, Is.Empty);
            Assert.That(identity.Digest, Is.EqualTo(ByteString.Empty));
            Assert.That(identity.DigestAlgorithm, Is.Empty);
            Assert.That(identity.DigestProvenance, Is.EqualTo(DigestProvenanceEnum.NotAvailable));
            Assert.That(outputs[4].GetBoolean(), Is.False);
            Assert.That(outputs[5].TryGetValue(out DateTimeUtc finalization), Is.True);
            Assert.That(finalization, Is.EqualTo(InlineActor.FinalizedAt));
            Assert.That(outputs[7].TryGetValue(out FinishReasonEnum finish), Is.True);
            Assert.That(finish, Is.EqualTo(FinishReasonEnum.Error));
            Assert.That(manager.CountIndexed<ModelState>(), Is.EqualTo(before));
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task IncompleteFreshResultIsNotPublishedAsync(bool missingTimestamp)
        {
            var actor = new InlineActor
            {
                Target = CreateTarget("primary", "v1", []),
                MissingTimestamp = missingTimestamp,
                Held = !missingTimestamp
            };
            using AINodeManager manager = await CreateAsync(actor).ConfigureAwait(false);
            int before = manager.CountIndexed<ModelState>();
            (ServiceResult status, List<Variant> outputs) = await InvokeAsync(manager).ConfigureAwait(false);

            Assert.That(status.StatusCode, Is.EqualTo(StatusCodes.BadUnexpectedError));
            Assert.That(outputs, Is.Empty);
            Assert.That(manager.CountIndexed<ModelState>(), Is.EqualTo(before));
        }

        [Test]
        public async Task CancelledCallDoesNotPublishLateProviderEvidenceAsync()
        {
            using var cancelled = new CancellationTokenSource();
            var actor = new InlineActor
            {
                Target = CreateTarget("primary", "v1", []),
                AfterCapture = (_, _) =>
                {
                    cancelled.Cancel();
                    return Task.CompletedTask;
                }
            };
            using AINodeManager manager = await CreateAsync(actor).ConfigureAwait(false);
            int before = manager.CountIndexed<ModelState>();
            (ServiceResult status, List<Variant> outputs) = await InvokeAsync(manager, ct: cancelled.Token)
                .ConfigureAwait(false);

            Assert.That(ServiceResult.IsBad(status), Is.True);
            Assert.That(outputs, Is.Empty);
            Assert.That(manager.CountIndexed<ModelState>(), Is.EqualTo(before));
        }

        [Test]
        public async Task RevokedMethodDoesNotPublishLateProviderEvidenceAsync()
        {
            var actor = new InlineActor { Target = CreateTarget("primary", "v1", []) };
            using AINodeManager manager = await CreateAsync(actor).ConfigureAwait(false);
            InvokeMethodState method = manager.FindPredefinedNode<DeploymentState>(manager.PrimaryDeploymentId).Invoke!;
            var identity = new UserIdentity("inline-caller", []);
            var session = new Mock<ISession>();
            session.SetupGet(value => value.Id).Returns(new NodeId(42));
            session.SetupGet(value => value.EffectiveIdentity).Returns(
                new RoleBasedIdentity(identity, [Role.AuthenticatedUser], manager.SystemContext.NamespaceUris));
            session.SetupGet(value => value.PreferredLocales).Returns([]);
            var channel = new SecureChannelContext(
                "local-test",
                new EndpointDescription
                {
                    SecurityMode = MessageSecurityMode.SignAndEncrypt,
                    SecurityPolicyUri = SecurityPolicies.Basic256Sha256,
                    TransportProfileUri = Profiles.UaTcpTransport
                },
                RequestEncoding.Binary);
            using var operation = new OperationContext(
                new RequestHeader(), channel, RequestType.Call, RequestLifetime.None, session.Object);
            var context = new ServerSystemContext(manager.SystemContext.Server, operation);
            bool revoked = false;
            actor.AfterCapture = (_, _) =>
            {
                revoked = true;
                method.UserExecutable = false;
                return Task.CompletedTask;
            };

            int before = manager.CountIndexed<ModelState>();
            (ServiceResult status, List<Variant> outputs) = await InvokeAsync(manager, context: context)
                .ConfigureAwait(false);

            Assert.That(revoked, Is.True, "The provider must execute before permission changes.");
            Assert.That(status.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
            Assert.That(outputs, Is.Empty);
            Assert.That(manager.CountIndexed<ModelState>(), Is.EqualTo(before));
        }

        /// <summary>
        /// A rejected dependent must retire while the provisional hold still protects the original node.
        /// </summary>
        [Test]
        public async Task RejectedAdoptionRetiresBeforeReleasingItsHoldAsync()
        {
            var actor = new InlineActor { Target = CreateTarget("primary", "v1", []) };
            using AINodeManager manager = await CreateAsync(actor).ConfigureAwait(false);
            (ServiceResult status, List<Variant> outputs) = await InvokeAsync(manager).ConfigureAwait(false);
            RetainedInferenceModel model = GetRetainedModel(manager, status, outputs);
            var events = new List<string>();
            using var invocation = new RetainedInferenceModelInvocation(model, () => () => events.Add("released"));
            Assert.That(invocation.TryAcquireHold(accepted => events.Add(accepted ? "accepted" : "retired"),
                out IRetainedInferenceModelHold? hold), Is.True);
            invocation.Seal();
            Assert.That(events, Is.Empty);
            invocation.Dispose();
            hold!.Dispose();
            Assert.That(events, Has.Count.EqualTo(2));
            Assert.That(events[0], Is.EqualTo("retired"));
            Assert.That(events[1], Is.EqualTo("released"));
        }

        /// <summary>
        /// Ordinary inference remains available when the caller or custom host cannot adopt a dependency.
        /// </summary>
        [TestCase(MessageSecurityMode.None)]
        [TestCase(MessageSecurityMode.Sign)]
        [TestCase(MessageSecurityMode.SignAndEncrypt)]
        public async Task ConsumerPreservesMetadataWithoutHostOrInvocationIdentityAsync(MessageSecurityMode mode)
        {
            var consumer = new Mock<IRetainedInferenceModelConsumer>(MockBehavior.Strict);
            var actor = new InlineActor { Target = CreateTarget("primary", "v1", []) };
            var options = new InferenceBackendOptions { Site = InferenceSite.OnServer, MaxInlinePayloadSize = 8 };
            AIServerTestHarness.AddTestModel(options);
            using AINodeManager manager = await AIServerTestHarness.CreateAsync(new AIServiceDefinition(
                new InferenceBackends(actor), new AIOptions(), options, null, consumer.Object)).ConfigureAwait(false);
            // Isolate caller eligibility from the custom-master fallback. Only the eligible
            // SignAndEncrypt session runs against the harness's custom IMasterNodeManager.
            var server = Mock.Get(manager.SystemContext.Server);
            server.Setup(value => value.MainNodeManagerFactory.CreateServerNodeManager())
                .Returns(Mock.Of<IServerNodeManager>());
            await using MasterNodeManager? master = mode == MessageSecurityMode.SignAndEncrypt
                ? null
                : new MasterNodeManager(server.Object,
                    new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() });
            if (master is not null)
            {
                server.Setup(value => value.NodeManager).Returns(master);
            }
            var identity = new UserIdentity("inline-caller", []);
            var effective = new RoleBasedIdentity(
                identity, [Role.AuthenticatedUser], manager.SystemContext.NamespaceUris);
            var endpoint = new EndpointDescription
            {
                SecurityMode = mode,
                SecurityPolicyUri = SecurityPolicies.Basic256Sha256,
                TransportProfileUri = Profiles.UaTcpTransport
            };
            Session session = TestSessions.Create(manager.SystemContext.Server, identity, effective,
                new NodeId(42, manager.NamespaceIndex), endpoint, secureChannelId: "inline");
            var channel = new SecureChannelContext("inline", endpoint, RequestEncoding.Binary);
            using var operation = new OperationContext(
                new RequestHeader(), channel, RequestType.Call, RequestLifetime.None, session);
            ISystemContext context = mode == MessageSecurityMode.None
                ? manager.SystemContext
                : new ServerSystemContext(manager.SystemContext.Server, operation);
            (ServiceResult status, List<Variant> outputs) = await InvokeAsync(manager, context).ConfigureAwait(false);
            RetainedInferenceModel model = GetRetainedModel(manager, status, outputs);
            Assert.That(model.CopyIdentity().Version, Is.EqualTo("v1"));
            await manager.PrepareForShutdownAsync().ConfigureAwait(false);
            consumer.VerifyNoOtherCalls();
        }

        private static Task<AINodeManager> CreateAsync(InlineActor actor)
        {
            return AIServerTestHarness.CreateAsync(new InferenceBackends(actor),
                new AIOptions { EnableFallback = false },
                new InferenceBackendOptions { Site = InferenceSite.OnServer, MaxInlinePayloadSize = 8 });
        }

        private static async Task<(ServiceResult Status, List<Variant> Outputs)> InvokeAsync(
            AINodeManager manager, ISystemContext? context = null, CancellationToken ct = default)
        {
            var deployment = manager.FindPredefinedNode<DeploymentState>(manager.PrimaryDeploymentId);
            var outputs = new List<Variant>();
            var inputResults = new List<ServiceResult>();
            ServiceResult status = await deployment.Invoke!.CallAsync(
                context ?? manager.SystemContext, deployment.NodeId,
                [
                    Variant.From(ByteString.Empty),
                    Variant.From(string.Empty),
                    Variant.From("application/octet-stream"),
                    Variant.FromStructure(ArrayOf<KeyValuePair>.Empty), Variant.From(0d)
                ],
                inputResults, outputs, ct).ConfigureAwait(false);
            for (int i = 0; i < inputResults.Count; i++)
            {
                Assert.That(inputResults[i].StatusCode, Is.EqualTo(StatusCodes.Good), $"Input argument {i}");
            }
            return (status, outputs);
        }

        private static RetainedInferenceModel GetRetainedModel(
            AINodeManager manager, ServiceResult status, List<Variant> outputs)
        {
            Assert.That(status.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(outputs, Has.Count.EqualTo(12));
            Assert.That(manager.TryGetRetainedInferenceModel(outputs[2].GetNodeId(), out RetainedInferenceModel? model),
                Is.True);
            return model!;
        }

        private static ModelIdentitySnapshotDataType ReadIdentity(AINodeManager manager, List<Variant> outputs)
        {
            Assert.That(outputs[3].TryGetValue<ModelIdentitySnapshotDataType>(
                out ModelIdentitySnapshotDataType? identity, manager.SystemContext.AsMessageContext()), Is.True);
            return identity!;
        }

        private static InferenceAnsweringTarget CreateTarget(string deployment, string version, byte[] digest)
        {
            return new InferenceAnsweringTarget(deployment, "urn:fixture:answer", new BackendModel
            {
                Name = "answer",
                Publisher = "fixture",
                Version = version,
                Digest = digest,
                DigestAlgorithm = digest.Length == 0 ? string.Empty : "SHA-256"
            }, digest.Length == 0 ? DigestProvenanceEnum.NotAvailable : DigestProvenanceEnum.DeclaredBySource);
        }

        private sealed class InlineActor : IInlineInferenceBackend
        {
            public static DateTimeUtc FinalizedAt { get; } = new DateTime(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);
            public InferenceSite Site => InferenceSite.OnServer;
            public bool Fail { get; init; }
            public bool MissingTimestamp { get; init; }
            public bool Held { get; init; }
            public InferenceAnsweringTarget? Target { get; set; }
            public NodeId ConfiguredModelId { get; private set; }
            public Func<InferenceAnsweringTarget?, CancellationToken, Task>? AfterCapture { get; set; }

            public ServiceResult ValidateInlineRequest(InlineInferenceRequest request)
            {
                return ServiceResult.Good;
            }

            public async ValueTask<InlineInferenceExecution> InvokeInlineAsync(
                InlineInferenceRequest request, CancellationToken cancellationToken)
            {
                ConfiguredModelId = request.ConfiguredModelId;
                InferenceAnsweringTarget? target = Target;
                if (AfterCapture is { } afterCapture)
                {
                    await afterCapture(target, cancellationToken).ConfigureAwait(false);
                }

                byte response = target?.CopyIdentity().Version == "v2" ? (byte)2 : (byte)1;
                return new InlineInferenceExecution(new InvokeMethodStateResult
                {
                    ServiceResult = ServiceResult.Good,
                    ResponsePayload = Fail ? ByteString.Empty : ByteString.From([response]),
                    ResponseContentType = Fail ? string.Empty : "application/octet-stream",
                    ModelUsed = request.ConfiguredModelId,
                    ModelUsedIdentity = new ModelIdentitySnapshotDataType { ModelId = "ignored-provider-output" },
                    ResultIsHeld = Held,
                    ResultTimestamp = MissingTimestamp ? default : FinalizedAt,
                    Usage = new UsageDataType(),
                    FinishReason = Fail ? FinishReasonEnum.Error : FinishReasonEnum.Stop,
                    SafetyAssessment = []
                }, target);
            }

            public ValueTask<InferenceResult> InvokeAsync(InferenceRequest request, CancellationToken ct)
            {
                throw new AssertionException("Exact inline invocation must not dispatch through the legacy port.");
            }

            public ValueTask<IReadOnlyList<BackendModel>> ListModelsAsync(
                string? filter, uint maxResults, CancellationToken ct)
            {
                return ValueTask.FromResult<IReadOnlyList<BackendModel>>([]);
            }

            public ValueTask<BackendProbe> ProbeAsync(CancellationToken ct)
            {
                return ValueTask.FromResult(new BackendProbe { Reachable = true });
            }
        }
    }
}
