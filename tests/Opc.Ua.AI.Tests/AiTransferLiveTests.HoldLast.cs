// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Opc.Ua.AI.Client;
using Opc.Ua.AI.Inference;
using Opc.Ua.AI.Server;
using Opc.Ua.Client;
using IServerContext = Opc.Ua.Server.IServerContext;
using IServerInternal = Opc.Ua.Server.IServerInternal;

namespace Opc.Ua.AI.Tests
{
    public sealed partial class AiTransferLiveTests
    {
        /// <summary>
        /// A native direct result survives provider mutation and a different accepted Invoke timeout.
        /// </summary>
        [Test]
        public Task InlineHoldLastPreservesOriginalEnvelopeAsync()
        {
            var backend = new HoldLastActor();
            return ExerciseHoldLastAsync(backend, async (owner, _, server, telemetry, ct) =>
            {
                HoldLastEndpoint fixture = await FindHoldLastEndpointAsync(owner, server, telemetry, ct)
                    .ConfigureAwait(false);
                ArrayOf<Variant> fresh = (await fixture.CallAsync(owner, ct).ConfigureAwait(false)).OutputArguments;
                Assert.That(fresh.Count, Is.EqualTo(12));
                Assert.That(fresh[0].GetByteString(), Is.EqualTo(ByteString.From(0x23, 0x47)));
                Assert.That(fresh[1].GetString(), Is.EqualTo("application/x-local-result"));
                Assert.That(fresh[2].GetNodeId().IsNull, Is.False);
                var identity = fresh[3].GetStructure<ModelIdentitySnapshotDataType>();
                Assert.That(identity, Is.Not.Null);
                InferenceModelIdentity expected = backend.Target!.CopyIdentity();
                Assert.That(identity!.ModelId, Is.EqualTo(expected.ModelId));
                Assert.That(identity.Version, Is.EqualTo(expected.Version));
                Assert.That(identity.Digest, Is.EqualTo(expected.Digest));
                Assert.That(identity.DigestAlgorithm, Is.EqualTo(expected.DigestAlgorithm));
                Assert.That(identity.DigestProvenance, Is.EqualTo(expected.DigestProvenance));
                Assert.That(fresh[4].GetBoolean(), Is.False);
                Assert.That(fresh[7].GetInt32(), Is.EqualTo((int)FinishReasonEnum.Stop));
                Assert.That(backend.ReceiptsIssued, Is.EqualTo(1));
                DataValue lastSuccess = await owner.ReadValueAsync(fixture.LastSuccessId, ct).ConfigureAwait(false);
                Assert.That(lastSuccess.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(lastSuccess.WrappedValue.GetDateTime().IsNull, Is.False);

                backend.ResponseBytes[0] = 0xff;
                backend.Usage.TotalUnits = 999;
                backend.Safety[0].Detail = new LocalizedText("mutated");
                backend.Mode = HoldLastMode.Unavailable;
                AIInvokeResult held = await fixture.Client.InvokeAsync(s_holdLastBody, k_holdLastMedia,
                    HoldLastParameters(), 9_000, cancellationToken: ct).ConfigureAwait(false);
                Assert.That(held.ResultIsHeld, Is.True);
                Assert.That(held.ResponsePayload, Is.EqualTo(fresh[0].GetByteString()));
                Assert.That(held.ResponseContentType, Is.EqualTo(fresh[1].GetString()));
                Assert.That(held.ModelUsed, Is.EqualTo(fresh[2].GetNodeId()));
                Assert.That(held.ModelUsedIdentity, Is.EqualTo(fresh[3].GetStructure<ModelIdentitySnapshotDataType>()));
                var client = new AIClient(owner, telemetry);
                NodeId modelId = await client.Operations.ResolveChildAsync(held.ModelUsed, BrowseNames.ModelId, ct)
                    .ConfigureAwait(false);
                DataValue model = await owner.ReadValueAsync(modelId, ct).ConfigureAwait(false);
                Assert.That(model.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(model.WrappedValue.GetString(), Is.EqualTo(held.ModelUsedIdentity!.ModelId));
                Assert.That(held.ResultTimestamp, Is.EqualTo(fresh[5].GetDateTime()));
                Assert.That(held.Usage, Is.EqualTo(fresh[6].GetStructure<UsageDataType>()));
                Assert.That(held.FinishReason, Is.EqualTo(FinishReasonEnum.Stop));
                Assert.That(held.SafetyAssessment, Is.EqualTo(fresh[8].GetStructureArray<SafetyAssessmentDataType>()));
                Assert.That(held.RetryAfter, Is.EqualTo(fresh[9].GetDouble()));
                Assert.That(held.TransferRequired, Is.False);
                Assert.That(held.TransferId.IsNull, Is.True);
                Assert.That(backend.LastTimeout, Is.EqualTo(9_000));
                Assert.That(backend.FreshExecutions, Is.EqualTo(1));
                Assert.That(backend.ReceiptsIssued, Is.EqualTo(1));
                Assert.That((await owner.ReadValueAsync(fixture.LastSuccessId, ct).ConfigureAwait(false)).WrappedValue,
                    Is.EqualTo(lastSuccess.WrappedValue));
            });
        }

        /// <summary>
        /// Every request and disclosure authority check is independent of the provider offering a receipt.
        /// </summary>
        [Test]
        public Task InlineHoldLastRejectsKeyAndAuthorityMismatchesAsync()
        {
            var backend = new HoldLastActor();
            return ExerciseHoldLastAsync(backend, async (owner, foreign, server, telemetry, ct) =>
            {
                HoldLastEndpoint fixture = await FindHoldLastEndpointAsync(owner, server, telemetry, ct)
                    .ConfigureAwait(false);
                await SeedHoldLastAsync(fixture, owner, backend, ct).ConfigureAwait(false);
                ArrayOf<KeyValuePair> parameters = HoldLastParameters();
                foreach ((string scenario, ByteString body, string media, ArrayOf<KeyValuePair> arguments) in
                    new (string, ByteString, string, ArrayOf<KeyValuePair>)[]
                    {
                        ("body", ByteString.From(0x42), k_holdLastMedia, parameters),
                        ("media", s_holdLastBody, "application/OCTET-STREAM", parameters),
                        ("order", s_holdLastBody, k_holdLastMedia, [parameters[1], parameters[0]]),
                        ("name", s_holdLastBody, k_holdLastMedia, HoldLastParameters(name: "different")),
                        ("value", s_holdLastBody, k_holdLastMedia, HoldLastParameters(number: Variant.From(2))),
                        ("type", s_holdLastBody, k_holdLastMedia, HoldLastParameters(number: Variant.From(1.0))),
                        ("rank", s_holdLastBody, k_holdLastMedia,
                            HoldLastParameters(matrix: Variant.From(s_holdLastVector))),
                        ("dimensions", s_holdLastBody, k_holdLastMedia, HoldLastParameters(rows: 1)),
                        ("unsupported type", s_holdLastBody, k_holdLastMedia,
                            HoldLastParameters(number: Variant.From("1")))
                    })
                {
                    AssertHoldLastFailure(await fixture.CallAsync(owner, ct, body, media, arguments)
                        .ConfigureAwait(false), scenario);
                }

                int executions = backend.Attempts;
                CallMethodResult duplicate = await fixture.CallAsync(owner, ct,
                    parameters: [parameters[0], parameters[0]], expected: StatusCodes.BadInvalidArgument)
                    .ConfigureAwait(false);
                Assert.That(duplicate.InputArgumentResults[3], Is.EqualTo(StatusCodes.BadInvalidArgument));
                Assert.That(duplicate.OutputArguments, Is.Empty);
                Assert.That(backend.Attempts, Is.EqualTo(executions));

                var foreignClient = new AIClient(foreign, telemetry);
                Assert.That(foreignClient.IsAINamespaceAvailable, Is.True);
                AssertHoldLastFailure(await fixture.CallAsync(foreign, ct).ConfigureAwait(false), "foreign caller");
                InferenceAnsweringTarget? original = backend.Target;
                backend.Target = HoldLastActor.CreateTarget("primary", 2);
                AssertHoldLastFailure(await fixture.CallAsync(owner, ct).ConfigureAwait(false), "different model");
                backend.Target = HoldLastActor.CreateTarget("another-deployment", 1);
                AssertHoldLastFailure(await fixture.CallAsync(owner, ct).ConfigureAwait(false),
                    "foreign deployment target");
                backend.Target = null;
                AssertHoldLastFailure(await fixture.CallAsync(owner, ct).ConfigureAwait(false),
                    "unknown current target");
                backend.Target = original;

                NodeAttributeEventHandler<bool>? originalExecutable = fixture.Method.OnReadUserExecutable;
                backend.BeforeUnavailable = _ =>
                {
                    fixture.Method.OnReadUserExecutable = (ISystemContext _, NodeState _, ref bool value) =>
                    {
                        value = false;
                        return ServiceResult.Good;
                    };
                    return ValueTask.CompletedTask;
                };
                try
                {
                    AssertHoldLastFailure(await fixture.CallAsync(owner, ct).ConfigureAwait(false),
                        "method authorization revoked after admission");
                }
                finally
                {
                    backend.BeforeUnavailable = null;
                    fixture.Method.OnReadUserExecutable = originalExecutable;
                }

                ArrayOf<RolePermissionType> originalPermissions = fixture.Deployment.RolePermissions;
                backend.BeforeUnavailable = _ =>
                {
                    fixture.Deployment.RolePermissions =
                    [
                        new RolePermissionType { RoleId = Ua.ObjectIds.WellKnownRole_Anonymous, Permissions = 0 }
                    ];
                    return ValueTask.CompletedTask;
                };
                try
                {
                    AssertHoldLastFailure(await fixture.CallAsync(owner, ct).ConfigureAwait(false),
                        "deployment Call permission revoked after admission");
                }
                finally
                {
                    backend.BeforeUnavailable = null;
                    fixture.Deployment.RolePermissions = originalPermissions;
                }
                Assert.That((await fixture.CallAsync(owner, ct).ConfigureAwait(false)).OutputArguments[4].GetBoolean(),
                    Is.True);
            });
        }

        /// <summary>
        /// Only a live, server-issued Good/Stop receipt survives admission and disclosure checks.
        /// </summary>
        [Test]
        public Task InlineHoldLastRejectsMissingStaleAndFailedOutcomesAsync()
        {
            var backend = new HoldLastActor();
            return ExerciseHoldLastAsync(backend, async (owner, _, server, telemetry, ct) =>
            {
                HoldLastEndpoint fixture = await FindHoldLastEndpointAsync(owner, server, telemetry, ct)
                    .ConfigureAwait(false);
                backend.Mode = HoldLastMode.Unavailable;
                AssertHoldLastFailure(await fixture.CallAsync(owner, ct).ConfigureAwait(false), "missing receipt");
                backend.Receipt = new UnissuedReceipt();
                AssertHoldLastFailure(await fixture.CallAsync(owner, ct).ConfigureAwait(false), "unissued receipt");
                backend.Receipt = null;
                backend.Mode = HoldLastMode.FalseHeldBit;
                CallMethodResult invalid = await fixture.CallAsync(owner, ct, expected: StatusCodes.BadUnexpectedError)
                    .ConfigureAwait(false);
                Assert.That(invalid.OutputArguments, Is.Empty);
                backend.Mode = HoldLastMode.BadStatusStop;
                CallMethodResult badStatus = await fixture
                    .CallAsync(owner, ct, expected: StatusCodes.BadUnexpectedError)
                    .ConfigureAwait(false);
                Assert.That(badStatus.OutputArguments, Is.Empty);
                backend.Mode = HoldLastMode.Length;
                Assert.That((await fixture.CallAsync(owner, ct).ConfigureAwait(false)).OutputArguments[7].GetInt32(),
                    Is.EqualTo((int)FinishReasonEnum.Length));
                backend.Mode = HoldLastMode.Fresh;
                InferenceAnsweringTarget? verified = backend.Target;
                backend.Target = HoldLastActor.CreateTarget("primary", 1, DigestProvenanceEnum.DeclaredBySource);
                Assert.That((await fixture.CallAsync(owner, ct).ConfigureAwait(false)).OutputArguments[7].GetInt32(),
                    Is.EqualTo((int)FinishReasonEnum.Stop));
                Assert.That(backend.Receipt, Is.Null);
                Assert.That(backend.ReceiptsIssued, Is.Zero);
                backend.Target = verified;

                await SeedHoldLastAsync(fixture, owner, backend, ct).ConfigureAwait(false);
                backend.Mode = HoldLastMode.Error;
                AssertHoldLastFailure(await fixture.CallAsync(owner, ct).ConfigureAwait(false), "generic error");
                backend.Mode = HoldLastMode.Cancelled;
                AssertHoldLastFailure(await fixture.CallAsync(owner, ct).ConfigureAwait(false),
                    "provider cancellation", FinishReasonEnum.Cancelled);
                backend.Mode = HoldLastMode.Unavailable;
                backend.BeforeCurrentTarget = () => backend.Clock.Advance(2_000);
                AssertHoldLastFailure(await fixture.CallAsync(owner, ct, timeout: 1_000).ConfigureAwait(false),
                    "method deadline expired at disclosure");
                backend.BeforeCurrentTarget = null;
                Assert.That((await fixture.CallAsync(owner, ct).ConfigureAwait(false)).OutputArguments[4].GetBoolean(),
                    Is.True);
                backend.Clock.Advance(30_000);
                AssertHoldLastFailure(await fixture.CallAsync(owner, ct).ConfigureAwait(false), "expired receipt");
                Assert.That(backend.ReceiptsIssued, Is.EqualTo(1));
            });
        }

        /// <summary>
        /// An actual Cancel request stops disclosure even when the provider still offers the valid receipt.
        /// </summary>
        [Test]
        public Task InlineHoldLastRejectsNativeCancellationAsync()
        {
            var backend = new HoldLastActor();
            return ExerciseHoldLastAsync(backend, async (owner, _, server, telemetry, ct) =>
            {
                HoldLastEndpoint fixture = await FindHoldLastEndpointAsync(owner, server, telemetry, ct)
                    .ConfigureAwait(false);
                await SeedHoldLastAsync(fixture, owner, backend, ct).ConfigureAwait(false);
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                backend.BeforeUnavailable = async _ =>
                {
                    entered.SetResult();
                    await release.Task.WaitAsync(ct).ConfigureAwait(false);
                };
                const uint handle = 617;
                Task<CallResponse> pending = owner.CallAsync(new RequestHeader { RequestHandle = handle },
                    [fixture.Request(s_holdLastBody, k_holdLastMedia, HoldLastParameters(), 9_000)], ct).AsTask();
                try
                {
                    await entered.Task.WaitAsync(ct).ConfigureAwait(false);
                    CancelResponse cancelled = await owner.CancelAsync(null, handle, ct).ConfigureAwait(false);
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
            });
        }

        /// <summary>
        /// A receipt retained by the same provider from an earlier manager is not portable.
        /// </summary>
        [Test]
        public async Task InlineHoldLastRejectsForeignManagerReceiptAsync()
        {
            var backend = new HoldLastActor();
            await ExerciseHoldLastAsync(backend, async (owner, _, server, telemetry, ct) =>
            {
                HoldLastEndpoint fixture = await FindHoldLastEndpointAsync(owner, server, telemetry, ct)
                    .ConfigureAwait(false);
                await SeedHoldLastAsync(fixture, owner, backend, ct).ConfigureAwait(false);
            }).ConfigureAwait(false);
            await ExerciseHoldLastAsync(backend, async (owner, _, server, telemetry, ct) =>
            {
                HoldLastEndpoint fixture = await FindHoldLastEndpointAsync(owner, server, telemetry, ct)
                    .ConfigureAwait(false);
                Assert.That(backend.Receipt, Is.Not.Null);
                AssertHoldLastFailure(await fixture.CallAsync(owner, ct).ConfigureAwait(false), "foreign manager");
                Assert.That(backend.ReceiptsIssued, Is.EqualTo(1));
            }).ConfigureAwait(false);
        }

        private static Task ExerciseHoldLastAsync(
            HoldLastActor backend,
            Func<ISession, ISession, IServerContext, ITelemetryContext, CancellationToken, Task> run)
        {
            TestContext.Out.WriteLine(RuntimeInformation.FrameworkDescription);
            return WithOwnedAiSessionsAsync(run, services =>
            {
                services.AddSingleton(new InferenceBackends(backend));
                services.AddSingleton<TimeProvider>(backend.Clock);
            });
        }

        private static async Task<HoldLastEndpoint> FindHoldLastEndpointAsync(
            ISession session, IServerContext server, ITelemetryContext telemetry, CancellationToken ct)
        {
            var client = new AIClient(session, telemetry);
            ArrayOf<NodeId> deployments = await client.DiscoverDeploymentsAsync(ct).ConfigureAwait(false);
            Assert.That(deployments.Count, Is.EqualTo(1));
            NodeId deployment = deployments[0];
            ArrayOf<NodeId> nodes = await client.Operations.ResolveChildrenAsync(deployment,
                [BrowseNames.Invoke, BrowseNames.FallbackPolicy, BrowseNames.LastSuccessAt], ct).ConfigureAwait(false);
            DataValue policy = await session.ReadValueAsync(nodes[1], ct).ConfigureAwait(false);
            Assert.That(policy.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(policy.WrappedValue.GetInt32(), Is.EqualTo((int)FallbackPolicyEnum.HoldLast));
            (_, Opc.Ua.Server.IAsyncNodeManager? manager) = await ((IServerInternal)server).NodeManager
                .GetManagerHandleAsync(deployment, ct).ConfigureAwait(false);
            var producer = (AINodeManager)manager!;
            var state = producer.FindPredefinedNode<DeploymentState>(deployment);
            var method = producer.FindPredefinedNode<InvokeMethodState>(nodes[0]);
            Assert.That(state, Is.Not.Null);
            Assert.That(method, Is.Not.Null);
            return new HoldLastEndpoint(state!, method!, nodes[2], client.Deployment(deployment));
        }

        private static async Task SeedHoldLastAsync(
            HoldLastEndpoint fixture, ISession owner, HoldLastActor backend, CancellationToken ct)
        {
            backend.Mode = HoldLastMode.Fresh;
            CallMethodResult fresh = await fixture.CallAsync(owner, ct).ConfigureAwait(false);
            Assert.That(fresh.OutputArguments[4].GetBoolean(), Is.False);
            Assert.That(fresh.OutputArguments[7].GetInt32(), Is.EqualTo((int)FinishReasonEnum.Stop));
            Assert.That(backend.Receipt, Is.Not.Null);
            backend.Mode = HoldLastMode.Unavailable;
        }

        private static ArrayOf<KeyValuePair> HoldLastParameters(
            string name = "count", Variant number = default, Variant matrix = default, int rows = 2)
        {
            return
            [
                new KeyValuePair { Key = new QualifiedName(name), Value = number.IsNull ? Variant.From(1) : number },
                new KeyValuePair
                {
                    Key = new QualifiedName("batch"),
                    Value = matrix.IsNull
                        ? Variant.From(s_holdLastVector.ToMatrix(rows, 4 / rows))
                        : matrix
                }
            ];
        }

        private static void AssertHoldLastFailure(
            CallMethodResult result, string scenario, FinishReasonEnum reason = FinishReasonEnum.Error)
        {
            ArrayOf<Variant> outputs = result.OutputArguments;
            Assert.That(outputs.Count, Is.EqualTo(12), scenario);
            Assert.That(outputs[0].GetByteString(), Is.EqualTo(ByteString.Empty), scenario);
            Assert.That(outputs[1].GetString(), Is.Empty, scenario);
            Assert.That(outputs[2].GetNodeId().IsNull, Is.True, scenario);
            var identity = outputs[3].GetStructure<ModelIdentitySnapshotDataType>();
            Assert.That(identity, Is.Not.Null, scenario);
            Assert.That(identity!.ModelId, Is.Empty, scenario);
            Assert.That(identity.Version, Is.Empty, scenario);
            Assert.That(identity.Digest, Is.EqualTo(ByteString.Empty), scenario);
            Assert.That(identity.DigestAlgorithm, Is.Empty, scenario);
            Assert.That(identity.DigestProvenance, Is.EqualTo(DigestProvenanceEnum.NotAvailable), scenario);
            Assert.That(outputs[4].GetBoolean(), Is.False, scenario);
            Assert.That(outputs[5].GetDateTime().IsNull, Is.False, scenario);
            Assert.That(outputs[7].GetInt32(), Is.EqualTo((int)reason), scenario);
        }

        private const string k_holdLastMedia = "application/octet-stream";
        private static readonly ByteString s_holdLastBody = ByteString.From(0x19, 0x32);
        private static readonly ArrayOf<int> s_holdLastVector = [1, 2, 3, 4];

        private sealed record HoldLastEndpoint(
            DeploymentState Deployment,
            InvokeMethodState Method,
            NodeId LastSuccessId,
            AIDeploymentClient Client)
        {
            public CallMethodRequest Request(
                ByteString body, string media, ArrayOf<KeyValuePair> parameters, double timeout)
            {
                return new CallMethodRequest
                {
                    ObjectId = Deployment.NodeId,
                    MethodId = Method.NodeId,
                    InputArguments =
                    [
                        Variant.From(body), Variant.From(string.Empty), Variant.From(media),
                        Variant.FromStructure(parameters), Variant.From(timeout)
                    ]
                };
            }

            public async Task<CallMethodResult> CallAsync(
                ISession session, CancellationToken ct, ByteString body = default, string media = k_holdLastMedia,
                ArrayOf<KeyValuePair> parameters = default, double timeout = 5_000, StatusCode expected = default)
            {
                CallMethodRequest request = Request(body.IsNull ? s_holdLastBody : body, media,
                    parameters.IsNull ? HoldLastParameters() : parameters, timeout);
                CallResponse response = await session.CallAsync(null, [request], ct).ConfigureAwait(false);
                Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
                Assert.That(response.Results.Count, Is.EqualTo(1));
                Assert.That(response.Results[0].StatusCode, Is.EqualTo(expected));
                return response.Results[0];
            }
        }

        private sealed class UnissuedReceipt : InlineHoldLastReceipt;

        private enum HoldLastMode
        {
            Fresh,
            Unavailable,
            Error,
            Cancelled,
            Length,
            FalseHeldBit,
            BadStatusStop
        }

        private sealed class HoldLastClock : TimeProvider
        {
            private long m_offset;

            public override long GetTimestamp()
            {
                return base.GetTimestamp() + Interlocked.Read(ref m_offset);
            }

            public void Advance(long milliseconds)
            {
                Interlocked.Add(ref m_offset, milliseconds * TimestampFrequency / 1000);
            }
        }

        private sealed class HoldLastActor : IHoldLastInlineInferenceBackend
        {
            public InferenceSite Site => InferenceSite.OnServer;
            public InferenceAnsweringTarget? Target { get; set; } = CreateTarget("primary", 1);
            public HoldLastClock Clock { get; } = new();
            public InlineHoldLastReceipt? Receipt { get; set; }
            public HoldLastMode Mode { get; set; }
            public int ReceiptsIssued { get; private set; }
            public int FreshExecutions { get; private set; }
            public int Attempts { get; private set; }
            public double LastTimeout { get; private set; }
            public Action? BeforeCurrentTarget { get; set; }
            public Func<CancellationToken, ValueTask>? BeforeUnavailable { get; set; }
            public byte[] ResponseBytes { get; } = [0x23, 0x47];

            public UsageDataType Usage { get; } = new()
            {
                UnitKind = "frames",
                InputUnits = 8,
                OutputUnits = 2,
                TotalUnits = 10
            };

            public SafetyAssessmentDataType[] Safety { get; } =
                [new SafetyAssessmentDataType { Category = "fixture", Detail = new LocalizedText("en-US", "checked") }];

            public static InferenceAnsweringTarget CreateTarget(
                string deployment,
                byte artifact,
                DigestProvenanceEnum provenance = DigestProvenanceEnum.ComputedByServer)
            {
                using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                sha256.AppendData([artifact]);
                return new InferenceAnsweringTarget(deployment, "urn:fixture:local-answer", new BackendModel
                {
                    Publisher = "test",
                    Name = "loopback",
                    Version = "1",
                    Digest = sha256.GetHashAndReset(),
                    DigestAlgorithm = "SHA-256"
                }, provenance);
            }

            public ServiceResult ValidateInlineRequest(InlineInferenceRequest request)
            {
                return ServiceResult.Good;
            }

            public async ValueTask<InlineHoldLastOutcome> InvokeWithHoldLastAsync(
                InlineInferenceRequest request, CancellationToken cancellationToken)
            {
                Attempts++;
                LastTimeout = request.Timeout;
                if (Mode == HoldLastMode.Unavailable)
                {
                    if (BeforeUnavailable is { } beforeUnavailable)
                    {
                        await beforeUnavailable(cancellationToken).ConfigureAwait(false);
                    }
                    return InlineHoldLastOutcome.Unavailable(Receipt);
                }

                FinishReasonEnum finish = Mode switch
                {
                    HoldLastMode.Error => FinishReasonEnum.Error,
                    HoldLastMode.Cancelled => FinishReasonEnum.Cancelled,
                    HoldLastMode.Length => FinishReasonEnum.Length,
                    _ => FinishReasonEnum.Stop
                };
                bool failed = finish is FinishReasonEnum.Error or FinishReasonEnum.Cancelled;
                if (Mode == HoldLastMode.Fresh)
                {
                    FreshExecutions++;
                }
                return InlineHoldLastOutcome.Executed(new InlineInferenceExecution(new InvokeMethodStateResult
                {
                    ServiceResult = Mode == HoldLastMode.BadStatusStop
                        ? StatusCodes.BadUnexpectedError
                        : ServiceResult.Good,
                    ResponsePayload = failed ? ByteString.Empty : ByteString.From(ResponseBytes),
                    ResponseContentType = failed ? string.Empty : "application/x-local-result",
                    ResultTimestamp = Clock.GetUtcNow().UtcDateTime,
                    Usage = Usage,
                    SafetyAssessment = Safety,
                    FinishReason = finish,
                    RetryAfter = failed ? 0 : 1.25,
                    ResultIsHeld = Mode == HoldLastMode.FalseHeldBit,
                    Transfer = NodeId.Null
                }, failed ? null : Target));
            }

            public InferenceAnsweringTarget? GetCurrentHoldLastTarget(NodeId deploymentId)
            {
                BeforeCurrentTarget?.Invoke();
                return Target;
            }

            public void StoreHoldLastReceipt(InlineHoldLastReceipt receipt)
            {
                Receipt = receipt;
                ReceiptsIssued++;
            }

            public ValueTask<InlineInferenceExecution> InvokeInlineAsync(
                InlineInferenceRequest request, CancellationToken cancellationToken)
            {
                throw new AssertionException("HoldLast must not use the plain inline port.");
            }

            public ValueTask<InferenceResult> InvokeAsync(InferenceRequest request, CancellationToken ct)
            {
                throw new AssertionException("HoldLast must not use the legacy port.");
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
