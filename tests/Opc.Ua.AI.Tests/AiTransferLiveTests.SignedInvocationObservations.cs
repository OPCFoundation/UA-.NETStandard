// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;
using Opc.Ua.AI.Client;
using Opc.Ua.AI.Inference;
using Opc.Ua.Server;

namespace Opc.Ua.AI.Tests
{
    public sealed partial class AiTransferLiveTests
    {
        /// <summary>
        /// A signed session must also have the host's grant for the selected deployment.
        /// </summary>
        [Test]
        [Category("Integration")]
        public Task SignedJobAdmissionHonorsHostPolicyAsync()
        {
            var policy = new Mock<ServerAuthorizationPolicy> { CallBase = true };
            policy.Setup(p => p.AuthorizeAsync(
                It.IsAny<ISystemContext>(),
                It.Is<ServerAuthorizationRequest>(r => r.Decision == ServerAuthorizationDecision.AIInference),
                It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ServiceResult(StatusCodes.BadUserAccessDenied));
            return RunSignedAiFixtureAsync(async (session, _, telemetry, ct) =>
            {
                var client = new AIClient(session, telemetry);
                ArrayOf<NodeId> deployments = await client.DiscoverDeploymentsAsync(ct).ConfigureAwait(false);
                Assert.That(deployments.Count, Is.EqualTo(1));
                NodeId deployment = deployments[0];
                await Assert.ThatAsync(
                    () => client.Deployment(deployment)
                        .InvokeAsyncAsync(s_holdLastBody, k_holdLastMedia, [], cancellationToken: ct).AsTask(),
                    Throws.TypeOf<ServiceResultException>()
                        .With.Property(nameof(ServiceResultException.StatusCode))
                        .EqualTo(StatusCodes.BadUserAccessDenied)).ConfigureAwait(false);
                policy.Verify(p => p.AuthorizeAsync(
                    It.IsAny<ISystemContext>(),
                    It.Is<ServerAuthorizationRequest>(r => r.Decision == ServerAuthorizationDecision.AIInference &&
                        r.ApplicationId == deployment),
                    It.IsAny<CancellationToken>()), Times.Once);
            }, configureServices: services => services.AddSingleton<IServerAuthorizationPolicy>(policy.Object));
        }

        /// <summary>
        /// A second fresh finding without a locale must not inherit the preceding locale or the client's locale.
        /// </summary>
        [Test]
        [Category("Integration")]
        [Category("CTT-AI-Invoke-12")]
        public Task SignedInvokePreservesKnownAndUnspecifiedFindingLocalesAsync()
        {
            var backend = new HoldLastActor();
            return ExerciseHoldLastAsync(backend, async (session, _, server, telemetry, ct) =>
            {
                await ReadSignedProfileContextAsync(session, ct).ConfigureAwait(false);
                HoldLastEndpoint endpoint = await FindHoldLastEndpointAsync(session, server, telemetry, ct)
                    .ConfigureAwait(false);
                backend.Safety[0] = new SafetyAssessmentDataType
                {
                    Category = "sensor-range",
                    Severity = SafetySeverityEnum.Medium,
                    Detail = new LocalizedText("fr-CA", "Température élevée : 81 °C")
                };
                SafetyAssessmentDataType first = await ReadFindingAsync().ConfigureAwait(false);
                Assert.That(first.Category, Is.EqualTo("sensor-range"));
                Assert.That(first.Severity, Is.EqualTo(SafetySeverityEnum.Medium));
                Assert.That(first.Detail.Text, Is.EqualTo("Température élevée : 81 °C"));
                Assert.That(first.Detail.Locale, Is.EqualTo("fr-CA"));

                backend.Safety[0] = new SafetyAssessmentDataType
                {
                    Category = "sample-age",
                    Severity = SafetySeverityEnum.Low,
                    Detail = new LocalizedText("Sample age > 30 s")
                };
                SafetyAssessmentDataType second = await ReadFindingAsync().ConfigureAwait(false);
                Assert.That(second.Category, Is.EqualTo("sample-age"));
                Assert.That(second.Severity, Is.EqualTo(SafetySeverityEnum.Low));
                Assert.That(second.Detail.Text, Is.EqualTo("Sample age > 30 s"));
                Assert.That(second.Detail.Locale, Is.Null.Or.Empty);
                Assert.That(backend.Attempts, Is.EqualTo(2));
                Assert.That(backend.FreshExecutions, Is.EqualTo(2));

                async Task<SafetyAssessmentDataType> ReadFindingAsync()
                {
                    AIInvokeResult answer = await endpoint.Client.InvokeAsync(s_holdLastBody, k_holdLastMedia,
                        HoldLastParameters(), 5_000, cancellationToken: ct).ConfigureAwait(false);
                    Assert.That(answer.ResultIsHeld, Is.False);
                    Assert.That(answer.FinishReason, Is.EqualTo(FinishReasonEnum.Stop));
                    Assert.That(answer.SafetyAssessment.Count, Is.EqualTo(1));
                    return answer.SafetyAssessment[0];
                }
            });
        }

        /// <summary>
        /// Compares signed accounting to the bytes measured at a local range calculation, or to an unmetered call.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        [Category("Integration")]
        [Category("CTT-AI-Invoke-02")]
        public Task SignedInvokeReportsMeasuredOrUnavailableUsageAsync(bool metered)
        {
            var provider = new Mock<IInferenceBackend>(MockBehavior.Strict);
            provider.SetupGet(p => p.Site).Returns(InferenceSite.OnServer);
            provider.Setup(p => p.InvokeAsync(It.IsAny<InferenceRequest>(), It.IsAny<CancellationToken>()))
                .Returns((InferenceRequest request, CancellationToken _) =>
                {
                    byte[] samples = request.Payload.ToArray();
                    byte[] range = [samples.Min(), samples.Max()];
                    return ValueTask.FromResult(new InferenceResult
                    {
                        Ok = true,
                        ModelUsed = request.Model,
                        Payload = range,
                        ContentType = k_holdLastMedia,
                        UsageUnit = metered ? "bytes" : string.Empty,
                        InputUnits = metered ? (ulong)samples.Length : 0,
                        OutputUnits = metered ? (ulong)range.Length : 0,
                        TotalUnits = metered ? (ulong)(samples.Length + range.Length) : 0
                    });
                });

            return RunSignedAiFixtureAsync(async (session, _, telemetry, ct) =>
            {
                await ReadSignedProfileContextAsync(session, ct).ConfigureAwait(false);
                var client = new AIClient(session, telemetry);
                ArrayOf<NodeId> deployments = await client.DiscoverDeploymentsAsync(ct).ConfigureAwait(false);
                Assert.That(deployments.Count, Is.EqualTo(1));
                NodeId deployment = deployments[0];
                ArrayOf<NodeId> nodes = await client.Operations.ResolveChildrenAsync(deployment,
                    [BrowseNames.State, BrowseNames.FallbackPolicy, BrowseNames.MaxInlinePayloadSize], ct)
                    .ConfigureAwait(false);
                var input = ByteString.From(28, 77, 19, 61, 40);
                Variant state = await ReadSignedAttributeAsync(session, nodes[0], Attributes.Value, ct)
                    .ConfigureAwait(false);
                Variant policy = await ReadSignedAttributeAsync(session, nodes[1], Attributes.Value, ct)
                    .ConfigureAwait(false);
                Variant limit = await ReadSignedAttributeAsync(session, nodes[2], Attributes.Value, ct)
                    .ConfigureAwait(false);
                Assert.That(state.GetInt32(), Is.EqualTo((int)DeploymentStateEnum.Ready));
                Assert.That(policy.GetInt32(), Is.EqualTo((int)FallbackPolicyEnum.Fail));
                Assert.That(limit.GetUInt32(), Is.GreaterThanOrEqualTo(input.Length));

                AIInvokeResult answer = await client.Deployment(deployment).InvokeAsync(
                    input, k_holdLastMedia, [], 5_000, cancellationToken: ct).ConfigureAwait(false);
                provider.Verify(p => p.InvokeAsync(It.IsAny<InferenceRequest>(), It.IsAny<CancellationToken>()),
                    Times.Once);
                provider.Verify(p => p.InvokeAsync(It.Is<InferenceRequest>(r => r.Model == "configured" &&
                    r.ContentType == k_holdLastMedia && r.Payload.ToArray().SequenceEqual(input.ToArray())),
                    It.IsAny<CancellationToken>()), Times.Once);
                Assert.That(answer.ResponsePayload, Is.EqualTo(ByteString.From(19, 77)));
                Assert.That(answer.ResponseContentType, Is.EqualTo(k_holdLastMedia));
                Assert.That(answer.FinishReason, Is.EqualTo(FinishReasonEnum.Stop));
                Assert.That(answer.ModelUsedIdentity?.ModelId, Is.EqualTo("test/configured:1"));
                Assert.That(answer.ResultIsHeld, Is.False);
                Assert.That(answer.TransferRequired, Is.False);
                Assert.That(answer.TransferId.IsNull, Is.True);
                Assert.That(answer.Usage, Is.Not.Null);
                Assert.That(answer.Usage!.UnitKind, Is.EqualTo(metered ? "bytes" : string.Empty));
                Assert.That(answer.Usage.InputUnits, Is.EqualTo(metered ? 5UL : 0UL));
                Assert.That(answer.Usage.OutputUnits, Is.EqualTo(metered ? 2UL : 0UL));
                Assert.That(answer.Usage.TotalUnits, Is.EqualTo(metered ? 7UL : 0UL));
            }, configureServices: services => services.AddSingleton(new InferenceBackends(provider.Object)));
        }

        /// <summary>
        /// The owning client receives the acceptance flag when Abort removes its active transfer.
        /// </summary>
        [Test]
        [Category("Integration")]
        public Task SignedAbortAcceptsAndRemovesActiveTransferAsync()
        {
            return RunSignedAiFixtureAsync(async (session, _, telemetry, ct) =>
            {
                var client = new AIClient(session, telemetry);
                ArrayOf<NodeId> deployments = await client.DiscoverDeploymentsAsync(ct).ConfigureAwait(false);
                Assert.That(deployments.Count, Is.EqualTo(1));
                AIBeginTransferResult begun = await client.Deployment(deployments[0])
                    .BeginTransferAsync("application/json", 2, ct).ConfigureAwait(false);
                Assert.That(begun.Accepted, Is.True);
                Assert.That(begun.TransferId.IsNull, Is.False);

                bool accepted = await client.Transfer(begun.TransferId).AbortAsync(ct).ConfigureAwait(false);
                ReadResponse read = await session.ReadAsync(null, 0, TimestampsToReturn.Neither,
                    [new ReadValueId { NodeId = begun.TransferId, AttributeId = Attributes.NodeClass }], ct)
                    .ConfigureAwait(false);
                Assert.That(read.Results[0].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
                Assert.That(accepted, Is.True);
            });
        }
    }
}
