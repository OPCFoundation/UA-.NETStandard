// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Opc.Ua.AI.Client;
using Opc.Ua.AI.Inference;
using Opc.Ua.AI.Server;
using Opc.Ua.Client;
using Opc.Ua.Server.TestFramework;
using IServerContext = Opc.Ua.Server.IServerContext;
using IServerInternal = Opc.Ua.Server.IServerInternal;

namespace Opc.Ua.AI.Tests
{
    public sealed partial class AiTransferLiveTests
    {
        /// <summary>
        /// A generated Invoke uses the original typed input and returns only the alternate's exact retained identity.
        /// </summary>
        [Test]
        public Task InlineFallbackReturnsActualRetainedAnswerAsync()
        {
            return WithFallbackAsync(async (session, _, fixture, source, alternate, ct) =>
            {
                AIDeploymentSnapshot primary = await fixture.PrimaryClient.ReadAsync(ct).ConfigureAwait(false);
                AIDeploymentSnapshot target = await fixture.TargetClient.ReadAsync(ct).ConfigureAwait(false);
                Assert.That(primary.FallbackDeploymentId, Is.EqualTo(target.NodeId));
                Assert.That(target.FallbackDeploymentId.IsNull, Is.True);
                foreach (AIDeploymentSnapshot snapshot in new[] { primary, target })
                {
                    Assert.That(snapshot.InferenceLocation, Is.EqualTo(InferenceLocationEnum.OnServer));
                    Assert.That(snapshot.EgressPermitted, Is.False);
                    Assert.That(snapshot.DataJurisdiction, Is.EqualTo(k_fallbackJurisdiction));
                    NodeId retention = await fixture.Client.Operations.ResolveChildAsync(snapshot.NodeId,
                        BrowseNames.RetainsInput, ct).ConfigureAwait(false);
                    DataValue value = await session.ReadValueAsync(retention, ct).ConfigureAwait(false);
                    Assert.That(value.StatusCode, Is.EqualTo(StatusCodes.Good));
                    Assert.That(value.WrappedValue.GetBoolean(), Is.False);
                }

                ArrayOf<KeyValuePair> parameters = HoldLastParameters();
                source.OnAttempt = (request, _) =>
                {
                    Assert.That(request.ConfiguredModelId, Is.EqualTo(primary.ModelId));
                    request.Parameters[0].Value = Variant.From(99);
                    return ValueTask.CompletedTask;
                };
                alternate.OnDispatch = request =>
                {
                    Assert.That(request.Original.ConfiguredModelId, Is.EqualTo(primary.ModelId));
                    Assert.That(request.Original.DeploymentId, Is.EqualTo(primary.NodeId));
                    Assert.That(request.Original.ModelName, Is.EqualTo("configured"));
                    Assert.That(request.Original.Timeout, Is.EqualTo(9_000));
                    Assert.That(request.Dispatch.ConfiguredModelId, Is.EqualTo(target.ModelId));
                    Assert.That(request.Dispatch.DeploymentId, Is.EqualTo(target.NodeId));
                    Assert.That(request.Dispatch.ModelName, Is.EqualTo("alternate-configured"));
                    Assert.That(request.Dispatch.SessionId, Is.EqualTo(session.SessionId));
                    Assert.That(request.Dispatch.Timeout, Is.GreaterThan(0).And.LessThanOrEqualTo(9_000));
                    Assert.That(request.Dispatch.MaxInlineResponseBytes, Is.EqualTo(64));
                    Assert.That(request.Dispatch.Payload, Is.EqualTo(s_holdLastBody));
                    Assert.That(request.Dispatch.ContentType, Is.EqualTo(k_holdLastMedia));
                    Assert.That(request.Dispatch.Parameters, Is.EqualTo(parameters));
                    Assert.That(request.Original.Parameters, Is.EqualTo(parameters));
                };

                AIInvokeResult result = await fixture.PrimaryClient.InvokeAsync(s_holdLastBody, k_holdLastMedia,
                    parameters, 9_000, cancellationToken: ct).ConfigureAwait(false);
                Assert.That(result.ResponsePayload, Is.EqualTo(ByteString.From(0x71)));
                Assert.That(result.FinishReason, Is.EqualTo(FinishReasonEnum.Stop));
                Assert.That(result.ResultIsHeld, Is.False);
                Assert.That(result.ModelUsed, Is.Not.EqualTo(primary.ModelId).And.Not.EqualTo(target.ModelId));
                InferenceModelIdentity actual = alternate.Target.CopyIdentity();
                Assert.That(result.ModelUsedIdentity!.ModelId, Is.EqualTo(actual.ModelId));
                Assert.That(result.ModelUsedIdentity.Version, Is.EqualTo(actual.Version));
                Assert.That(result.ModelUsedIdentity.Digest, Is.EqualTo(actual.Digest));
                Assert.That(result.ModelUsedIdentity.DigestProvenance, Is.EqualTo(actual.DigestProvenance));
                Assert.That(fixture.Manager.TryGetRetainedInferenceModel(result.ModelUsed,
                    out RetainedInferenceModel? retained), Is.True);
                Assert.That(retained!.DeploymentNodeId, Is.EqualTo(target.NodeId));
                Assert.That(retained.CopyIdentity().Digest, Is.EqualTo(actual.Digest));
                NodeId digestId = await fixture.Client.Operations.ResolveChildAsync(result.ModelUsed,
                    BrowseNames.Digest, ct).ConfigureAwait(false);
                DataValue digest = await session.ReadValueAsync(digestId, ct).ConfigureAwait(false);
                Assert.That(digest.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(digest.WrappedValue.GetByteString(), Is.EqualTo(actual.Digest));
                Assert.That((await fixture.PrimaryClient.ReadAsync(ct).ConfigureAwait(false)).ModelId,
                    Is.EqualTo(primary.ModelId));
                Assert.That((await fixture.TargetClient.ReadAsync(ct).ConfigureAwait(false)).ModelId,
                    Is.EqualTo(target.ModelId));
                Assert.That(source.Attempts, Is.EqualTo(1));
                Assert.That(alternate.Validations, Is.EqualTo(1));
                Assert.That(alternate.Attempts, Is.EqualTo(1));
            });
        }

        /// <summary>
        /// Effective identity, both deployment permissions and both methods are rechecked after the primary awaits.
        /// </summary>
        [Test]
        public Task InlineFallbackDeniesChangedCurrentAuthorityAsync()
        {
            return WithFallbackAsync(async (session, server, fixture, source, alternate, ct) =>
            {
                var serverSession = ((IServerInternal)server).SessionManager.GetSessions()
                    .Single(candidate => candidate.Id == session.SessionId);
                IUserIdentity original = serverSession.EffectiveIdentity;
                await RefuseAsync(() => TestSessions.RefreshEffectiveIdentity(serverSession, new UserIdentity()),
                    () => TestSessions.RefreshEffectiveIdentity(serverSession, original)).ConfigureAwait(false);

                foreach (DeploymentState node in new[] { fixture.Primary, fixture.Target })
                {
                    ArrayOf<RolePermissionType> permissions = node.RolePermissions;
                    await RefuseAsync(() => node.RolePermissions =
                        [new RolePermissionType { RoleId = Ua.ObjectIds.WellKnownRole_Anonymous, Permissions = 0 }],
                        () => node.RolePermissions = permissions).ConfigureAwait(false);
                }
                foreach (MethodState method in new MethodState[] { fixture.Primary.Invoke!, fixture.Target.Invoke! })
                {
                    NodeAttributeEventHandler<bool>? previous = method.OnReadUserExecutable;
                    await RefuseAsync(() => method.OnReadUserExecutable =
                        (ISystemContext _, NodeState _, ref bool value) =>
                        {
                            value = false;
                            return ServiceResult.Good;
                        }, () => method.OnReadUserExecutable = previous).ConfigureAwait(false);
                }
                Assert.That(source.Attempts, Is.EqualTo(5));

                async Task RefuseAsync(Action change, Action restore)
                {
                    source.OnAttempt = (_, _) =>
                    {
                        change();
                        return ValueTask.CompletedTask;
                    };
                    try
                    {
                        AssertHoldLastFailure(await fixture.CallAsync(session, ct).ConfigureAwait(false), "authority");
                        AssertNoAlternate(alternate);
                    }
                    finally
                    {
                        restore();
                    }
                }
            });
        }

        /// <summary>
        /// A change to a declaration or the single exact link forbids any alternate provider work.
        /// </summary>
        [Test]
        public Task InlineFallbackDeniesChangedResidencyOrReferenceAsync()
        {
            return WithFallbackAsync(async (session, _, fixture, source, alternate, ct) =>
            {
                await RefuseAsync(fixture.Target.EgressPermitted!, true).ConfigureAwait(false);
                await RefuseAsync(fixture.Target.InferenceLocation!, InferenceLocationEnum.Cloud)
                    .ConfigureAwait(false);
                await RefuseAsync(fixture.Target.RetainsInput!, true).ConfigureAwait(false);
                await RefuseAsync(fixture.Target.DataJurisdiction!, "other").ConfigureAwait(false);
                await RefuseAsync(fixture.Target.DataJurisdiction!, "unknown").ConfigureAwait(false);
                await RefuseAsync(fixture.Target.DataJurisdiction!, string.Empty).ConfigureAwait(false);
                NodeId link = ExpandedNodeId.ToNodeId(ReferenceTypeIds.FallsBackTo, session.NamespaceUris);
                source.OnAttempt = (_, _) =>
                {
                    Assert.That(fixture.Primary.RemoveReference(link, false, fixture.Target.NodeId), Is.True);
                    fixture.Primary.AddReference(link, false, fixture.Primary.NodeId);
                    return ValueTask.CompletedTask;
                };
                AssertHoldLastFailure(await fixture.CallAsync(session, ct).ConfigureAwait(false), "changed link");
                AssertNoAlternate(alternate);
                Assert.That(source.Attempts, Is.EqualTo(7));

                async Task RefuseAsync<T>(PropertyState<T> property, T incompatible)
                {
                    T previous = property.Value;
                    source.OnAttempt = (_, _) =>
                    {
                        property.Value = incompatible;
                        return ValueTask.CompletedTask;
                    };
                    try
                    {
                        AssertHoldLastFailure(await fixture.CallAsync(session, ct).ConfigureAwait(false),
                            property.BrowseName.Name!);
                        AssertNoAlternate(alternate);
                    }
                    finally
                    {
                        property.Value = previous;
                    }
                }
            });
        }

        /// <summary>
        /// A legacy fallback link and a capable pair alone do not enable exact fallback.
        /// </summary>
        [Test]
        public Task InlineFallbackDoesNotDispatchWithoutExplicitOptInAsync()
        {
            return WithFallbackAsync(async (session, _, fixture, source, alternate, ct) =>
            {
                CallMethodResult result = await fixture.CallAsync(
                    session, ct, expected: StatusCodes.BadNotSupported).ConfigureAwait(false);
                Assert.That(result.OutputArguments, Is.Empty);
                Assert.That(source.Attempts, Is.Zero);
                AssertNoAlternate(alternate);
            }, optIn: false);
        }

        /// <summary>
        /// Generic failure, filtering, cancellation and the expired method budget do not permit handoff.
        /// </summary>
        [Test]
        public Task InlineFallbackDeniesNoneligibleOutcomeAndExpiredDeadlineAsync()
        {
            return WithFallbackAsync(async (session, _, fixture, source, alternate, ct) =>
            {
                foreach (FinishReasonEnum reason in new[]
                {
                    FinishReasonEnum.Error, FinishReasonEnum.Cancelled, FinishReasonEnum.Filtered
                })
                {
                    source.Outcome = InlineFallbackPrimaryOutcome.Completed(CreateFallbackAnswer(reason, null));
                    AssertHoldLastFailure(await fixture.CallAsync(session, ct).ConfigureAwait(false),
                        "outcome", reason);
                    AssertNoAlternate(alternate);
                }
                source.Outcome = InlineFallbackPrimaryOutcome.Unavailable;
                source.OnAttempt = (_, _) =>
                {
                    source.Clock.Advance(10_000);
                    return ValueTask.CompletedTask;
                };
                AssertHoldLastFailure(await fixture.CallAsync(session, ct, timeout: 1_000).ConfigureAwait(false),
                    "expired budget");
                AssertNoAlternate(alternate);
                Assert.That(source.Attempts, Is.EqualTo(4));
            });
        }

        /// <summary>
        /// A real Cancel request prevents dispatch even if the primary subsequently reports unavailability.
        /// </summary>
        [Test]
        public Task InlineFallbackDeniesNativeCancellationAsync()
        {
            return WithFallbackAsync(async (session, _, fixture, source, alternate, ct) =>
            {
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                source.OnAttempt = async (_, _) =>
                {
                    entered.SetResult();
                    await release.Task.WaitAsync(ct).ConfigureAwait(false);
                };
                const uint handle = 619;
                Task<CallResponse> pending = session.CallAsync(new RequestHeader { RequestHandle = handle },
                    [fixture.Request(9_000)], ct).AsTask();
                try
                {
                    await entered.Task.WaitAsync(ct).ConfigureAwait(false);
                    CancelResponse cancelled = await session.CancelAsync(null, handle, ct).ConfigureAwait(false);
                    Assert.That(cancelled.CancelCount, Is.EqualTo(1));
                }
                finally
                {
                    release.TrySetResult();
                }
                CallResponse response = await pending.ConfigureAwait(false);
                Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
                Assert.That(response.Results.Count, Is.EqualTo(1));
                Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.BadRequestCancelledByClient));
                Assert.That(response.Results[0].OutputArguments, Is.Empty);
                AssertNoAlternate(alternate);
            });
        }

        /// <summary>
        /// Contract refusal and later permission changes prevent dispatch or disclosure at the relevant boundary.
        /// </summary>
        [Test]
        public Task InlineFallbackRechecksAuthorityAfterContractAndExecutionAsync()
        {
            return WithFallbackAsync(async (session, _, fixture, source, alternate, ct) =>
            {
                alternate.Validation = () => StatusCodes.BadNotSupported;
                AssertHoldLastFailure(await fixture.CallAsync(session, ct).ConfigureAwait(false), "payload contract");
                Assert.That(alternate.Attempts, Is.Zero);

                alternate.Validation = () =>
                {
                    fixture.Target.Invoke!.Executable = false;
                    return ServiceResult.Good;
                };
                AssertHoldLastFailure(await fixture.CallAsync(session, ct).ConfigureAwait(false), "late permission");
                Assert.That(alternate.Attempts, Is.Zero);

                fixture.Target.Invoke!.Executable = true;
                alternate.Validation = null;
                alternate.OnDispatch = _ => fixture.Target.Invoke.Executable = false;
                CallMethodResult denied = await fixture.CallAsync(
                    session, ct, expected: StatusCodes.BadUserAccessDenied).ConfigureAwait(false);
                Assert.That(denied.OutputArguments, Is.Empty);
                Assert.That(source.Attempts, Is.EqualTo(3));
                Assert.That(alternate.Validations, Is.EqualTo(3));
                Assert.That(alternate.Attempts, Is.EqualTo(1));
            });
        }

        /// <summary>
        /// Unsupported exact configurations are refused before any provider sees input.
        /// </summary>
        [Test]
        public void InlineFallbackRefusesIncompatibleConfiguration()
        {
            var source = new FallbackPrimaryActor();
            var alternate = new FallbackTargetActor();
            var pair = new InferenceBackends(source, alternate);
            var primaryOptions = new InferenceBackendOptions();
            ConfigureFallbackOptions(primaryOptions, "configured");
            foreach ((string jurisdiction, Action<InferenceBackendOptions> configure) in
                new (string, Action<InferenceBackendOptions>)[]
                {
                    (k_fallbackJurisdiction, options => options.EgressPermitted = true),
                    (k_fallbackJurisdiction, options => options.RetainsInput = true),
                    (k_fallbackJurisdiction, options => options.DataJurisdiction = "other"),
                    (k_fallbackJurisdiction, options => options.DataJurisdiction = string.Empty),
                    (k_fallbackJurisdiction, options => options.MaxInlinePayloadSize = 63),
                    ("unknown", options => options.DataJurisdiction = "unknown"),
                    ("on-premises", options => options.DataJurisdiction = "on-premises")
                })
            {
                var targetOptions = new InferenceBackendOptions();
                ConfigureFallbackOptions(targetOptions, "alternate-configured");
                primaryOptions.DataJurisdiction = jurisdiction;
                configure(targetOptions);
                Assert.That(() => new AIServiceDefinition(pair,
                    new AIOptions { ExactInlineFallbackJurisdiction = jurisdiction }, primaryOptions, targetOptions),
                    Throws.TypeOf<ServiceResultException>().With.Property("StatusCode")
                        .EqualTo(StatusCodes.BadConfigurationError));
            }
            Assert.That(source.Attempts, Is.Zero);
            AssertNoAlternate(alternate);
        }

        private static Task WithFallbackAsync(
            Func<ISession, IServerContext, FallbackFixture, FallbackPrimaryActor, FallbackTargetActor,
                CancellationToken, Task> run, bool optIn = true)
        {
            return WithFallbackAsync(
                (session, _, server, fixture, source, alternate, ct) =>
                    run(session, server, fixture, source, alternate, ct),
                optIn,
                configureServices: null);
        }

        private static Task WithFallbackAsync(
            Func<ISession, ISession, IServerContext, FallbackFixture, FallbackPrimaryActor, FallbackTargetActor,
                CancellationToken, Task> run,
            bool optIn,
            Action<IServiceCollection>? configureServices)
        {
            var source = new FallbackPrimaryActor();
            var alternate = new FallbackTargetActor();
            return WithOwnedAiSessionsAsync(async (session, foreign, server, telemetry, ct) =>
            {
                var client = new AIClient(session, telemetry);
                ArrayOf<NodeId> deployments = await client.DiscoverDeploymentsAsync(ct).ConfigureAwait(false);
                Assert.That(deployments.Count, Is.EqualTo(2));
                (_, Opc.Ua.Server.IAsyncNodeManager? manager) = await ((IServerInternal)server).NodeManager
                    .GetManagerHandleAsync(deployments[0], ct).ConfigureAwait(false);
                var producer = (AINodeManager)manager!;
                var nodes = new Dictionary<FallbackPolicyEnum, DeploymentState>();
                for (int i = 0; i < deployments.Count; i++)
                {
                    NodeId deployment = deployments[i];
                    NodeId property = await client.Operations.ResolveChildAsync(deployment, BrowseNames.FallbackPolicy,
                        ct).ConfigureAwait(false);
                    DataValue policy = await session.ReadValueAsync(property, ct).ConfigureAwait(false);
                    Assert.That(policy.StatusCode, Is.EqualTo(StatusCodes.Good));
                    nodes.Add((FallbackPolicyEnum)policy.WrappedValue.GetInt32(),
                        producer.FindPredefinedNode<DeploymentState>(deployment)!);
                }
                await run(session, foreign, server, new FallbackFixture(
                    client, producer, nodes[FallbackPolicyEnum.FallBackTo], nodes[FallbackPolicyEnum.Fail]),
                    source, alternate, ct).ConfigureAwait(false);
            }, services =>
            {
                services.AddSingleton(new InferenceBackends(source, alternate));
                services.AddSingleton<TimeProvider>(source.Clock);
                services.Configure<AIOptions>(options =>
                {
                    options.EnableFallback = true;
                    options.ExactInlineFallbackJurisdiction = optIn ? k_fallbackJurisdiction : null;
                });
                services.Configure<InferenceBackendOptions>(options => ConfigureFallbackOptions(options, "configured"));
                services.Configure<InferenceBackendOptions>(AINodeManagerFactory.FallbackOptionsName,
                    options => ConfigureFallbackOptions(options, "alternate-configured"));
                configureServices?.Invoke(services);
            });
        }

        private static void ConfigureFallbackOptions(InferenceBackendOptions options, string name)
        {
            options.Enabled = true;
            options.Site = InferenceSite.OnServer;
            options.EgressPermitted = false;
            options.RetainsInput = false;
            options.EndpointUri = string.Empty;
            options.DataJurisdiction = k_fallbackJurisdiction;
            options.MaxInlinePayloadSize = 64;
            options.Models.Clear();
            options.Models.Add(new BackendModel { Publisher = "test", Name = name, Version = "1" });
        }

        private static void AssertNoAlternate(FallbackTargetActor target)
        {
            Assert.That(target.Validations, Is.Zero);
            Assert.That(target.Attempts, Is.Zero);
        }

        private static InlineInferenceExecution CreateFallbackAnswer(
            FinishReasonEnum reason, InferenceAnsweringTarget? target)
        {
            return new InlineInferenceExecution(new InvokeMethodStateResult
            {
                ServiceResult = ServiceResult.Good,
                ResponsePayload = target is null ? ByteString.Empty : ByteString.From(0x71),
                ResponseContentType = target is null ? string.Empty : "application/x-alternate-result",
                ResultTimestamp = DateTime.UtcNow,
                Usage = new UsageDataType(),
                SafetyAssessment = [],
                FinishReason = reason,
                Transfer = NodeId.Null
            }, target);
        }

        private const string k_fallbackJurisdiction = "fixture-local-jurisdiction";

        private sealed record FallbackFixture(
            AIClient Client, AINodeManager Manager, DeploymentState Primary, DeploymentState Target)
        {
            public AIDeploymentClient PrimaryClient => Client.Deployment(Primary.NodeId);
            public AIDeploymentClient TargetClient => Client.Deployment(Target.NodeId);

            public CallMethodRequest Request(double timeout)
            {
                return new CallMethodRequest
                {
                    ObjectId = Primary.NodeId,
                    MethodId = Primary.Invoke!.NodeId,
                    InputArguments =
                    [
                        Variant.From(s_holdLastBody), Variant.From(string.Empty), Variant.From(k_holdLastMedia),
                        Variant.FromStructure(HoldLastParameters()), Variant.From(timeout)
                    ]
                };
            }

            public async Task<CallMethodResult> CallAsync(
                ISession session, CancellationToken ct, double timeout = 9_000, StatusCode expected = default)
            {
                CallResponse response = await session.CallAsync(null, [Request(timeout)], ct).ConfigureAwait(false);
                Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
                Assert.That(response.Results.Count, Is.EqualTo(1));
                Assert.That(response.Results[0].StatusCode, Is.EqualTo(expected));
                return response.Results[0];
            }
        }

        private abstract class FallbackActor : IInlineInferenceBackend
        {
            public InferenceSite Site => InferenceSite.OnServer;
            public int Attempts { get; protected set; }

            public ServiceResult ValidateInlineRequest(InlineInferenceRequest request)
            {
                return ServiceResult.Good;
            }

            public ValueTask<InlineInferenceExecution> InvokeInlineAsync(
                InlineInferenceRequest request, CancellationToken cancellationToken)
            {
                throw new AssertionException("Exact fallback must not use the plain inline port.");
            }

            public ValueTask<InferenceResult> InvokeAsync(InferenceRequest request, CancellationToken ct)
            {
                throw new AssertionException("Exact fallback must not use the legacy port.");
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

        private sealed class FallbackPrimaryActor : FallbackActor, IInlineFallbackPrimary
        {
            public HoldLastClock Clock { get; } = new();
            public Func<InlineInferenceRequest, CancellationToken, ValueTask>? OnAttempt { get; set; }
            public InlineFallbackPrimaryOutcome Outcome { get; set; } = InlineFallbackPrimaryOutcome.Unavailable;

            public async ValueTask<InlineFallbackPrimaryOutcome> TryInvokeInlinePrimaryAsync(
                InlineInferenceRequest request, CancellationToken cancellationToken)
            {
                Attempts++;
                if (OnAttempt is { } before)
                {
                    await before(request, cancellationToken).ConfigureAwait(false);
                }
                return Outcome;
            }
        }

        private sealed class FallbackTargetActor : FallbackActor, IInlineFallbackTarget
        {
            public int Validations { get; private set; }
            public Func<ServiceResult>? Validation { get; set; }
            public Action<InlineFallbackRequest>? OnDispatch { get; set; }
            public InferenceAnsweringTarget Target { get; } = CreateTarget();

            public ServiceResult ValidateInlineFallbackRequest(InlineFallbackRequest request)
            {
                Validations++;
                return Validation?.Invoke() ?? ServiceResult.Good;
            }

            public ValueTask<InlineInferenceExecution> InvokeInlineFallbackAsync(
                InlineFallbackRequest request, CancellationToken cancellationToken)
            {
                Attempts++;
                OnDispatch?.Invoke(request);
                return ValueTask.FromResult(CreateFallbackAnswer(FinishReasonEnum.Stop, Target));
            }

            private static InferenceAnsweringTarget CreateTarget()
            {
                using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                sha256.AppendData([0x71, 0x04]);
                return new InferenceAnsweringTarget("fallback", "urn:fixture:alternate:actual",
                    new BackendModel
                    {
                        Publisher = "test",
                        Name = "fallback-actual",
                        Version = "4",
                        Digest = sha256.GetHashAndReset(),
                        DigestAlgorithm = "SHA-256"
                    }, DigestProvenanceEnum.ComputedByServer);
            }
        }
    }
}
