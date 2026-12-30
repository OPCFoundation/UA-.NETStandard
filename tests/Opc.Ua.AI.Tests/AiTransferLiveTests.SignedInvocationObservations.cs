// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;
using Opc.Ua.AI.Client;
using Opc.Ua.AI.Inference;
using Opc.Ua.AI.Server;
using Opc.Ua.Client;
using Opc.Ua.Server;

namespace Opc.Ua.AI.Tests
{
    public sealed partial class AiTransferLiveTests
    {
        /// <summary>
        /// A duplicate supported option is an argument error, not a job or an inference result.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [Category("Integration")]
        public Task SignedDuplicateParameterIdentifiesTheRejectedInputAsync(bool createJob)
        {
            var backend = new FakeInferenceBackend("options");
            return RunSignedAiFixtureAsync(async (session, _, telemetry, ct) =>
            {
                var client = new AIClient(session, telemetry);
                NodeId deployment = (await client.DiscoverDeploymentsAsync(ct).ConfigureAwait(false)).ToList().Single();
                string name = createJob ? BrowseNames.InvokeAsync : BrowseNames.Invoke;
                NodeId method = await client.Operations.ResolveChildAsync(deployment, name, ct).ConfigureAwait(false);
                var option = new KeyValuePair { Key = new QualifiedName("temperature"), Value = Variant.From(0.25) };
                var unsupported = new KeyValuePair
                {
                    Key = new QualifiedName("temperature", deployment.NamespaceIndex),
                    Value = Variant.From(0.25)
                };
                await CheckAcceptedAsync([]).ConfigureAwait(false);
                await CheckAcceptedAsync([option]).ConfigureAwait(false);
                Assert.That(backend.Requests, Has.Count.EqualTo(2));
                Assert.That(backend.Requests[0].Parameters, Is.Empty);
                Assert.That(backend.Requests[1].Parameters["temperature"], Is.EqualTo("0.25"));
                await CheckRejectedAsync([unsupported], StatusCodes.BadNotSupported).ConfigureAwait(false);
                await CheckRejectedAsync([option, unsupported], StatusCodes.BadNotSupported).ConfigureAwait(false);
                await CheckRejectedAsync([unsupported, unsupported], StatusCodes.BadInvalidArgument)
                    .ConfigureAwait(false);
                await CheckRejectedAsync([option, option], StatusCodes.BadInvalidArgument).ConfigureAwait(false);

                async Task CheckRejectedAsync(ArrayOf<KeyValuePair> parameters, StatusCode expected)
                {
                    ArrayOf<NodeId> before = await client.DiscoverInferenceJobsAsync(ct).ConfigureAwait(false);
                    Assert.That(before.Count, Is.EqualTo(createJob ? 2 : 0));
                    ArrayOf<Variant> arguments =
                    [
                        Variant.From(s_holdLastBody), Variant.From(string.Empty), Variant.From(k_holdLastMedia),
                        Variant.FromStructure(parameters)
                    ];
                    CallResponse response = await session.CallAsync(null,
                        [new CallMethodRequest
                        {
                            ObjectId = deployment,
                            MethodId = method,
                            InputArguments = createJob ? arguments : arguments.AddItem(Variant.From(5000.0))
                        }], ct).ConfigureAwait(false);
                    Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
                    CallMethodResult result = response.Results.ToList().Single();
                    Assert.That(result.StatusCode, Is.EqualTo(expected));
                    Assert.That(result.OutputArguments.Count, Is.Zero);
                    ArrayOf<NodeId> after = await client.DiscoverInferenceJobsAsync(ct).ConfigureAwait(false);
                    Assert.That(after.ToList(), Is.EquivalentTo(before.ToList()));
                    Assert.That(backend.Requests, Has.Count.EqualTo(2));
                    if (expected == StatusCodes.BadInvalidArgument)
                    {
                        Assert.That(result.InputArgumentResults.Count, Is.EqualTo(createJob ? 4 : 5));
                        Assert.That(result.InputArgumentResults[3], Is.EqualTo(StatusCodes.BadInvalidArgument));
                    }
                }

                async Task CheckAcceptedAsync(ArrayOf<KeyValuePair> parameters)
                {
                    if (createJob)
                    {
                        NodeId job = await client.Deployment(deployment).InvokeAsyncAsync(
                            s_holdLastBody, k_holdLastMedia, parameters, cancellationToken: ct).ConfigureAwait(false);
                        Assert.That(job.IsNull, Is.False);
                        using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        watchdog.CancelAfter(TimeSpan.FromSeconds(10));
                        AIInferenceJobClient reader = client.InferenceJob(job);
                        while ((await reader.ReadAsync(watchdog.Token).ConfigureAwait(false)).ResponsePayload.IsEmpty)
                        {
                            await Task.Delay(25, watchdog.Token).ConfigureAwait(false);
                        }
                        return;
                    }
                    AIInvokeResult accepted = await client.Deployment(deployment).InvokeAsync(
                        s_holdLastBody, k_holdLastMedia, parameters, 5000, cancellationToken: ct).ConfigureAwait(false);
                    Assert.That(accepted.FinishReason, Is.EqualTo(FinishReasonEnum.Stop));
                }
            }, configureServices: services =>
            {
                services.AddSingleton(new InferenceBackends(backend));
                services.Configure<AIOptions>(options => options.AsyncInferenceDelay = TimeSpan.Zero);
            });
        }

        /// <summary>
        /// An oversized input produces only an argument error, never an implicit exchange or job.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [Category("Integration")]
        public Task SignedInlineRequestBoundaryRejectsOnlyTheExcessAsync(bool createJob)
        {
            const int limit = 128;
            var backend = new FakeInferenceBackend("boundary");
            return RunSignedAiFixtureAsync(async (session, _, telemetry, ct) =>
            {
                var client = new AIClient(session, telemetry);
                NodeId deployment = (await client.DiscoverDeploymentsAsync(ct).ConfigureAwait(false)).ToList().Single();
                string name = createJob ? BrowseNames.InvokeAsync : BrowseNames.Invoke;
                NodeId method = await client.Operations.ResolveChildAsync(deployment, name, ct).ConfigureAwait(false);
                NodeId jobs = await client.GetJobsFolderIdAsync(ct).ConfigureAwait(false);
                ArrayOf<Variant> arguments =
                [
                    Variant.From(ByteString.From(new byte[limit + 1])), Variant.From(string.Empty),
                    Variant.From(k_holdLastMedia), Variant.FromStructure(ArrayOf<KeyValuePair>.Empty)
                ];
                CallResponse response = await session.CallAsync(null,
                    [new CallMethodRequest
                    {
                        ObjectId = deployment,
                        MethodId = method,
                        InputArguments = createJob ? arguments : arguments.AddItem(Variant.From(5000.0))
                    }], ct).ConfigureAwait(false);
                Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
                CallMethodResult result = response.Results.ToList().Single();
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument));
                Assert.That(result.OutputArguments.Count, Is.Zero);
                Assert.That((await BrowseDiscoveryReferencesAsync(session, jobs, Ua.ReferenceTypeIds.HasComponent, ct)
                    .ConfigureAwait(false)).IsEmpty, Is.True);
                Assert.That(backend.Requests, Is.Empty);
                Assert.That(result.InputArgumentResults.Count, Is.EqualTo(createJob ? 4 : 5));
                Assert.That(result.InputArgumentResults[0], Is.EqualTo(StatusCodes.BadOutOfRange));

                for (int size = limit - 1; size <= limit; size++)
                {
                    ByteString body = ByteString.From(new byte[size]);
                    if (createJob)
                    {
                        NodeId job = await client.Deployment(deployment).InvokeAsyncAsync(
                            body, k_holdLastMedia, [], cancellationToken: ct).ConfigureAwait(false);
                        Assert.That(job.IsNull, Is.False);
                    }
                    else
                    {
                        AIInvokeResult accepted = await client.Deployment(deployment).InvokeAsync(
                            body, k_holdLastMedia, [], 5000, cancellationToken: ct).ConfigureAwait(false);
                        Assert.That(accepted.FinishReason, Is.EqualTo(FinishReasonEnum.Stop));
                        Assert.That(backend.Requests[^1].Payload.Length, Is.EqualTo(size));
                    }
                }
            }, configureServices: services =>
            {
                services.AddSingleton(new InferenceBackends(backend));
                services.Configure<InferenceBackendOptions>(options => options.MaxInlinePayloadSize = limit);
            });
        }

        /// <summary>
        /// Unknown input retention on a remote provider must not imply that input is discarded.
        /// </summary>
        [Test]
        [Category("Integration")]
        [Category("CTT-AI-Residency-03")]
        public Task SignedUndeclaredRemoteRetentionIsReportedAsRetainedAsync()
        {
            var backend = new FakeInferenceBackend("unknown-retention") { Site = InferenceSite.Cloud };
            return RunSignedAiFixtureAsync(async (session, _, telemetry, ct) =>
            {
                var client = new AIClient(session, telemetry);
                NodeId deployment = (await client.DiscoverDeploymentsAsync(ct).ConfigureAwait(false)).ToList().Single();
                ArrayOf<NodeId> properties = await client.Operations.ResolveChildrenAsync(
                    deployment, [BrowseNames.InferenceLocation, BrowseNames.RetainsInput], ct).ConfigureAwait(false);
                ArrayOf<DataValue> values = await client.Operations.ReadValuesAsync(properties, ct)
                    .ConfigureAwait(false);
                DataValue site = values[0];
                Assert.That(site.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(site.WrappedValue.GetInt32(), Is.EqualTo((int)InferenceLocationEnum.Cloud));
                DataValue retained = values[1];
                Assert.That(retained.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(retained.WrappedValue.GetBoolean(), Is.True);
                Assert.That(backend.Requests, Is.Empty);
            }, configureServices: services =>
            {
                services.AddSingleton(new InferenceBackends(backend));
                services.Configure<InferenceBackendOptions>(options =>
                {
                    options.Site = InferenceSite.Cloud;
                    options.EgressPermitted = true;
                });
            });
        }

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
        /// Closing the writer commits a request once. Completed transfers cannot be executed again.
        /// </summary>
        [Test]
        [Category("Integration")]
        [Category("CTT-AI-Transfer-02")]
        [Category("CTT-AI-Transfer-03")]
        public Task SignedTransferCommitsTheRequestOnceAndPreservesTheResponseAsync()
        {
            var backend = new FakeInferenceBackend("transfer");
            return RunSignedAiFixtureAsync(async (session, _, telemetry, ct) =>
            {
                var client = new AIClient(session, telemetry);
                NodeId deployment = (await client.DiscoverDeploymentsAsync(ct).ConfigureAwait(false)).ToList().Single();
                ByteString body = ByteString.From("{\"prompt\":\"test\"}"u8);
                AIBeginTransferResult begun = await client.Deployment(deployment)
                    .BeginTransferAsync("application/json", (ulong)body.Length, ct).ConfigureAwait(false);
                Assert.That(begun.Accepted, Is.True);
                NodeId id = begun.TransferId;
                Assert.That(id.IsNull, Is.False);
                AIInferenceTransferClient transfer = client.Transfer(id);
                ArrayOf<ReferenceDescription> types = await BrowseDiscoveryReferencesAsync(
                    session, id, Ua.ReferenceTypeIds.HasTypeDefinition, ct).ConfigureAwait(false);
                Assert.That(LocalDiscoveryTarget(types.ToList().Single().NodeId, session), Is.EqualTo(
                    ExpandedNodeId.ToNodeId(ObjectTypeIds.InferenceTransferType, session.NamespaceUris)));
                ArrayOf<NodeId> nodes = await client.Operations.ResolveChildrenAsync(id,
                    [BrowseNames.State, BrowseNames.ExpiresAt, BrowseNames.SubmittingSessionId, BrowseNames.Request,
                        BrowseNames.Execute, BrowseNames.TransferId], ct).ConfigureAwait(false);
                ArrayOf<DataValue> fields = await client.Operations.ReadValuesAsync(
                    [nodes[0], nodes[1], nodes[2], nodes[5]], ct).ConfigureAwait(false);
                Assert.That(fields.Count, Is.EqualTo(4));
                Assert.That(fields.ToList().Select(field => field.StatusCode), Is.All.EqualTo(StatusCodes.Good));
                Assert.That(fields[0].WrappedValue.GetInt32(), Is.EqualTo((int)TransferStateEnum.Building));
                Assert.That(fields[1].WrappedValue.GetDateTime() > DateTimeUtc.Now, Is.True);
                Assert.That(fields[2].WrappedValue.GetNodeId(), Is.EqualTo(session.SessionId));
                Assert.That(fields[3].WrappedValue.GetString(), Is.Not.Empty);
                Assert.That(await transfer.ExecuteAsync(ct).ConfigureAwait(false), Is.False);
                Assert.That(backend.Requests, Is.Empty);
                var file = new FileTypeClient(session, nodes[3], telemetry);
                uint handle = await file.OpenAsync(2, ct).ConfigureAwait(false);
                try
                {
                    await file.WriteAsync(handle, body.Slice(0, 5), ct).ConfigureAwait(false);
                    await file.WriteAsync(handle, body.Slice(5), ct).ConfigureAwait(false);
                    Assert.That(await StateAsync().ConfigureAwait(false), Is.EqualTo(TransferStateEnum.Building));
                }
                finally
                {
                    await file.CloseAsync(handle, ct).ConfigureAwait(false);
                }
                Assert.That(await StateAsync().ConfigureAwait(false), Is.EqualTo(TransferStateEnum.Ready));
                Assert.That(await client.Operations.ReadFileAsync(nodes[3], 4, ct).ConfigureAwait(false),
                    Is.EqualTo(body));
                await Assert.ThatAsync(async () => await file.OpenAsync(2, ct).ConfigureAwait(false),
                    Throws.InstanceOf<ServiceResultException>()).ConfigureAwait(false);
                await Assert.ThatAsync(async () => await file.OpenAsync(6, ct).ConfigureAwait(false),
                    Throws.InstanceOf<ServiceResultException>()).ConfigureAwait(false);
                Assert.That(await client.Operations.ReadFileAsync(nodes[3], 4, ct).ConfigureAwait(false),
                    Is.EqualTo(body));
                Assert.That(await transfer.ExecuteAsync(ct).ConfigureAwait(false), Is.True);
                Assert.That(await StateAsync().ConfigureAwait(false), Is.EqualTo(TransferStateEnum.Completed));
                await AssertNoFailureFieldsAsync(client, id, ct).ConfigureAwait(false);
                Assert.That(await transfer.AbortAsync(ct).ConfigureAwait(false), Is.False);
                ByteString response = await transfer.ReadResponseAsync(5, ct).ConfigureAwait(false);
                Assert.That(response, Is.EqualTo(ByteString.From("{\"answeredBy\":\"transfer\"}"u8)));
                ArrayOf<DataValue> before = await client.Operations.ReadValuesAsync([nodes[0], nodes[1]], ct)
                    .ConfigureAwait(false);
                Assert.That(before[0].WrappedValue.GetInt32(), Is.EqualTo((int)TransferStateEnum.Completed));
                DateTimeUtc expires = before[1].WrappedValue.GetDateTime();
                Assert.That(expires > DateTimeUtc.Now, Is.True);
                CallResponse retry = await session.CallAsync(null,
                    [new CallMethodRequest { ObjectId = id, MethodId = nodes[4] }], ct).ConfigureAwait(false);
                Assert.That(expires > DateTimeUtc.Now, Is.True);
                Assert.That(retry.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(retry.Results[0].OutputArguments.ToList().Single().GetBoolean(), Is.False);
                Assert.That(await StateAsync().ConfigureAwait(false), Is.EqualTo(TransferStateEnum.Completed));
                Assert.That(await transfer.ReadResponseAsync(5, ct).ConfigureAwait(false), Is.EqualTo(response));
                Assert.That(backend.Requests.Single().Payload.Span.SequenceEqual(body.Span), Is.True);

                async Task<TransferStateEnum> StateAsync()
                {
                    Variant value = await ReadSignedAttributeAsync(session, nodes[0], Attributes.Value, ct)
                        .ConfigureAwait(false);
                    return (TransferStateEnum)value.GetInt32();
                }
            }, configureServices: services => services.AddSingleton(new InferenceBackends(backend)));
        }

        /// <summary>
        /// The request estimate does not identify an exchange or determine the committed length.
        /// </summary>
        [Test]
        [Category("Integration")]
        [Category("CTT-AI-Transfer-02")]
        public Task SignedTransferEstimatesDoNotChangeWrittenBytesOrExchangeIdentityAsync()
        {
            var backend = new FakeInferenceBackend("estimates");
            return RunSignedAiFixtureAsync(async (session, _, telemetry, ct) =>
            {
                var client = new AIClient(session, telemetry);
                NodeId deployment = (await client.DiscoverDeploymentsAsync(ct).ConfigureAwait(false)).ToList().Single();
                ByteString body = ByteString.From("{}"u8);
                var identifiers = new HashSet<string>(StringComparer.Ordinal);
                var exchanges = new HashSet<NodeId>();
                foreach (ulong estimate in new ulong[] { 0, 1, 2, 3 })
                {
                    AIBeginTransferResult begun = await client.Deployment(deployment)
                        .BeginTransferAsync("application/json", estimate, ct).ConfigureAwait(false);
                    Assert.That(begun.Accepted, Is.True);
                    Assert.That(exchanges.Add(begun.TransferId), Is.True);
                    AIInferenceTransferClient transfer = client.Transfer(begun.TransferId);
                    AITransferSnapshot initial = await transfer.ReadAsync(ct).ConfigureAwait(false);
                    Assert.That(initial.TransferId, Is.Not.Null.And.Not.Empty);
                    Assert.That(identifiers.Add(initial.TransferId!), Is.True);
                    await transfer.WriteRequestAsync(body, 1, ct).ConfigureAwait(false);
                    AITransferSnapshot ready = await transfer.ReadAsync(ct).ConfigureAwait(false);
                    Assert.That(ready.TransferId, Is.EqualTo(initial.TransferId));
                    Assert.That(ready.State, Is.EqualTo(TransferStateEnum.Ready));
                    NodeId request = await client.Operations.ResolveChildAsync(
                        begun.TransferId, BrowseNames.Request, ct).ConfigureAwait(false);
                    Assert.That(await client.Operations.ReadFileAsync(request, 1, ct).ConfigureAwait(false),
                        Is.EqualTo(body));
                    Assert.That(await transfer.ExecuteAsync(ct).ConfigureAwait(false), Is.True);
                    Assert.That(backend.Requests[^1].Payload.Span.SequenceEqual(body.Span), Is.True);
                }
                Assert.That(backend.Requests, Has.Count.EqualTo(4));
            }, configureServices: services => services.AddSingleton(new InferenceBackends(backend)));
        }

        /// <summary>
        /// A valid request at capacity is declined without creating another exchange.
        /// </summary>
        [Test]
        [Category("Integration")]
        [Category("CTT-AI-Transfer-04")]
        public Task SignedTransferAdmissionDeclinesAtCapacityWithoutCreatingAnExchangeAsync()
        {
            return RunSignedAiFixtureAsync(async (session, _, telemetry, ct) =>
            {
                var client = new AIClient(session, telemetry);
                NodeId deployment = (await client.DiscoverDeploymentsAsync(ct).ConfigureAwait(false)).ToList().Single();
                AIBeginTransferResult first = await client.Deployment(deployment)
                    .BeginTransferAsync("application/json", 2, ct).ConfigureAwait(false);
                Assert.That(first.Accepted, Is.True);
                NodeId jobs = await client.GetJobsFolderIdAsync(ct).ConfigureAwait(false);
                NodeId method = await client.Operations.ResolveChildAsync(deployment, BrowseNames.BeginTransfer, ct)
                    .ConfigureAwait(false);
                await CheckOnlyFirstAsync().ConfigureAwait(false);
                CallResponse response = await session.CallAsync(null,
                    [new CallMethodRequest
                    {
                        ObjectId = deployment,
                        MethodId = method,
                        InputArguments = [Variant.From("application/json"), Variant.From(2UL)]
                    }], ct).ConfigureAwait(false);
                Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(response.Results[0].OutputArguments.Count, Is.EqualTo(2));
                Assert.That(response.Results[0].OutputArguments[0].GetNodeId().IsNull, Is.True);
                Assert.That(response.Results[0].OutputArguments[1].GetBoolean(), Is.False);
                await CheckOnlyFirstAsync().ConfigureAwait(false);

                async Task CheckOnlyFirstAsync()
                {
                    ArrayOf<ReferenceDescription> members = await BrowseDiscoveryReferencesAsync(
                        session, jobs, Ua.ReferenceTypeIds.HasComponent, ct).ConfigureAwait(false);
                    Assert.That(LocalDiscoveryTarget(members.ToList().Single().NodeId, session),
                        Is.EqualTo(first.TransferId));
                }
            }, configureServices: services => services.Configure<AIOptions>(options =>
                options.MaxConcurrentTransfers = 1));
        }

        /// <summary>
        /// An idle request expires independently of later admissions and cannot start inference.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [Category("Integration")]
        [Category("CTT-AI-Transfer-09")]
        public Task SignedTransferExpiresBeforeLateExecutionAsync(bool ready)
        {
            var backend = new FakeInferenceBackend("idle");
            return RunSignedAiFixtureAsync(async (session, _, telemetry, ct) =>
            {
                var client = new AIClient(session, telemetry);
                NodeId deployment = (await client.DiscoverDeploymentsAsync(ct).ConfigureAwait(false)).ToList().Single();
                AIBeginTransferResult begun = await client.Deployment(deployment)
                    .BeginTransferAsync("application/json", 2, ct).ConfigureAwait(false);
                Assert.That(begun.Accepted, Is.True);
                AIInferenceTransferClient transfer = client.Transfer(begun.TransferId);
                if (ready)
                {
                    await transfer.WriteRequestAsync(ByteString.From("{}"u8), cancellationToken: ct)
                        .ConfigureAwait(false);
                }
                ArrayOf<NodeId> nodes = await client.Operations.ResolveChildrenAsync(
                    begun.TransferId, [BrowseNames.State, BrowseNames.ExpiresAt, BrowseNames.Execute], ct)
                    .ConfigureAwait(false);
                ArrayOf<DataValue> initial = await client.Operations.ReadValuesAsync([nodes[0], nodes[1]], ct)
                    .ConfigureAwait(false);
                Assert.That(initial[0].WrappedValue.GetInt32(),
                    Is.EqualTo((int)(ready ? TransferStateEnum.Ready : TransferStateEnum.Building)));
                DateTime deadline = initial[1].WrappedValue.GetDateTime().ToDateTime();
                TimeSpan remaining = deadline - DateTime.UtcNow;
                Assert.That(remaining, Is.GreaterThan(TimeSpan.Zero));
                await Task.Delay(remaining, ct).ConfigureAwait(false);
                using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(ct);
                watchdog.CancelAfter(TimeSpan.FromSeconds(10));
                while (true)
                {
                    DataValue state = await client.Operations.ReadValueAsync(nodes[0], watchdog.Token)
                        .ConfigureAwait(false);
                    Assert.That(state.StatusCode, Is.EqualTo(StatusCodes.Good));
                    if (state.WrappedValue.GetInt32() == (int)TransferStateEnum.Expired)
                    {
                        break;
                    }
                    await Task.Delay(25, watchdog.Token).ConfigureAwait(false);
                }
                Assert.That(DateTime.UtcNow, Is.GreaterThanOrEqualTo(deadline));
                CallResponse late = await session.CallAsync(null,
                    [new CallMethodRequest { ObjectId = begun.TransferId, MethodId = nodes[2] }], ct)
                    .ConfigureAwait(false);
                Assert.That(late.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(late.Results[0].OutputArguments.ToList().Single().GetBoolean(), Is.False);
                Assert.That(await transfer.AbortAsync(ct).ConfigureAwait(false), Is.False);
                Assert.That((await transfer.ReadAsync(ct).ConfigureAwait(false)).State,
                    Is.EqualTo(TransferStateEnum.Expired));
                Assert.That(backend.Requests, Is.Empty);
                AIBeginTransferResult replacement = await client.Deployment(deployment)
                    .BeginTransferAsync("application/json", 2, ct).ConfigureAwait(false);
                Assert.That(replacement.Accepted, Is.True);
                Assert.That(replacement.TransferId, Is.Not.EqualTo(begun.TransferId));
                ReadResponse after = await session.ReadAsync(null, 0, TimestampsToReturn.Neither,
                    [new ReadValueId { NodeId = nodes[0], AttributeId = Attributes.Value }], ct).ConfigureAwait(false);
                Assert.That(after.Results[0].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
                AIInferenceTransferClient control = client.Transfer(replacement.TransferId);
                await control.WriteRequestAsync(ByteString.From("{}"u8), cancellationToken: ct).ConfigureAwait(false);
                Assert.That(await control.ExecuteAsync(ct).ConfigureAwait(false), Is.True);
                Assert.That((await control.ReadAsync(ct).ConfigureAwait(false)).State,
                    Is.EqualTo(TransferStateEnum.Completed));
                Assert.That(backend.Requests, Has.Count.EqualTo(1));
            }, configureServices: services =>
            {
                services.AddSingleton(new InferenceBackends(backend));
                services.Configure<AIOptions>(options =>
                {
                    options.TransferExpiry = TimeSpan.FromSeconds(2);
                    options.MaxConcurrentTransfers = 1;
                });
            });
        }

        /// <summary>
        /// Cancellation retains the exchange and a repeated Abort leaves it terminal.
        /// </summary>
        [Test]
        [Category("Integration")]
        public Task SignedAbortRetainsCancelledTransferAsync()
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

                AIInferenceTransferClient transfer = client.Transfer(begun.TransferId);
                Assert.That(await transfer.AbortAsync(ct).ConfigureAwait(false), Is.True);
                Assert.That((await transfer.ReadAsync(ct).ConfigureAwait(false)).State,
                    Is.EqualTo(TransferStateEnum.Cancelled));
                await AssertNoFailureFieldsAsync(client, begun.TransferId, ct).ConfigureAwait(false);
                Assert.That(await transfer.AbortAsync(ct).ConfigureAwait(false), Is.False);
                Assert.That((await transfer.ReadAsync(ct).ConfigureAwait(false)).State,
                    Is.EqualTo(TransferStateEnum.Cancelled));
                AIBeginTransferResult second = await client.Deployment(deployments[0])
                    .BeginTransferAsync("application/json", 2, ct).ConfigureAwait(false);
                Assert.That(second.Accepted, Is.True);
                AIInferenceTransferClient ready = client.Transfer(second.TransferId);
                await ready.WriteRequestAsync(ByteString.From("{}"u8), cancellationToken: ct).ConfigureAwait(false);
                Assert.That((await ready.ReadAsync(ct).ConfigureAwait(false)).State,
                    Is.EqualTo(TransferStateEnum.Ready));
                Assert.That(await ready.AbortAsync(ct).ConfigureAwait(false), Is.True);
                Assert.That((await ready.ReadAsync(ct).ConfigureAwait(false)).State,
                    Is.EqualTo(TransferStateEnum.Cancelled));
                await AssertNoFailureFieldsAsync(client, second.TransferId, ct).ConfigureAwait(false);
                Assert.That(await ready.ExecuteAsync(ct).ConfigureAwait(false), Is.False);
            });
        }

        private static async Task AssertNoFailureFieldsAsync(AIClient client, NodeId id, CancellationToken ct)
        {
            ArrayOf<NodeId> failures = await client.Operations.ResolveChildrenAsync(
                id, [BrowseNames.FailureCategory, BrowseNames.FailureStatusCode], ct).ConfigureAwait(false);
            Assert.That(failures.Count, Is.EqualTo(2));
            Assert.That(failures[0].IsNull, Is.True);
            Assert.That(failures[1].IsNull, Is.True);
        }

        /// <summary>
        /// Execution-site failures are reported on the accepted exchange, not as a second admission decision.
        /// </summary>
        [TestCase(FailureCategoryEnum.ConnectionFailed)]
        [TestCase(FailureCategoryEnum.TimedOut)]
        [TestCase(FailureCategoryEnum.TransferTruncated)]
        [TestCase(FailureCategoryEnum.ReadFailed)]
        [TestCase(FailureCategoryEnum.StorageUnavailable)]
        [TestCase(FailureCategoryEnum.PolicyRejected)]
        [TestCase(FailureCategoryEnum.ExecutionFailed)]
        [Category("Integration")]
        [Category("CTT-AI-Transfer-11")]
        public Task SignedTransferReportsAcceptedFailureAsync(FailureCategoryEnum category)
        {
            (Exception Error, StatusCode Status) expected = category switch
            {
                FailureCategoryEnum.ConnectionFailed =>
                    (new HttpRequestException(), StatusCodes.BadCommunicationError),
                FailureCategoryEnum.TimedOut => (new TimeoutException(), StatusCodes.BadTimeout),
                FailureCategoryEnum.TransferTruncated => (new EndOfStreamException(), StatusCodes.BadUnexpectedError),
                FailureCategoryEnum.ReadFailed => (new IOException(), StatusCodes.BadUnexpectedError),
                FailureCategoryEnum.StorageUnavailable => (new ServiceResultException(
                    StatusCodes.BadResourceUnavailable), StatusCodes.BadResourceUnavailable),
                FailureCategoryEnum.PolicyRejected => (new ServiceResultException(StatusCodes.BadSecurityChecksFailed),
                    StatusCodes.BadSecurityChecksFailed),
                _ => (new InvalidOperationException(), StatusCodes.BadUnexpectedError)
            };
            var backend = new Mock<IInferenceBackend>(MockBehavior.Strict);
            backend.SetupGet(provider => provider.Site).Returns(InferenceSite.OnServer);
            backend.Setup(provider => provider.InvokeAsync(It.IsAny<InferenceRequest>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(expected.Error);
            return RunSignedAiFixtureAsync(async (session, _, telemetry, ct) =>
            {
                var client = new AIClient(session, telemetry);
                ArrayOf<NodeId> models = await client.DiscoverModelsAsync(ct).ConfigureAwait(false);
                NodeId deployment = (await client.DiscoverDeploymentsAsync(ct).ConfigureAwait(false)).ToList().Single();
                AIBeginTransferResult begun = await client.Deployment(deployment)
                    .BeginTransferAsync("application/json", 2, ct).ConfigureAwait(false);
                Assert.That(begun.Accepted, Is.True);
                AIInferenceTransferClient transfer = client.Transfer(begun.TransferId);
                await transfer.WriteRequestAsync(ByteString.From("{}"u8), cancellationToken: ct).ConfigureAwait(false);
                DateTimeUtc start = DateTimeUtc.Now;
                Assert.That(await transfer.ExecuteAsync(ct).ConfigureAwait(false), Is.True);
                ArrayOf<NodeId> nodes = await client.Operations.ResolveChildrenAsync(begun.TransferId,
                    [BrowseNames.State, BrowseNames.FailureStatusCode, BrowseNames.FailureCategory,
                        BrowseNames.LastError, BrowseNames.ResponseContentType, BrowseNames.ModelUsed,
                        BrowseNames.ModelUsedIdentity, BrowseNames.ResultIsHeld, BrowseNames.ResultTimestamp,
                        BrowseNames.Usage, BrowseNames.FinishReason, BrowseNames.SafetyAssessment], ct)
                    .ConfigureAwait(false);
                ArrayOf<DataValue> fields = await client.Operations.ReadValuesAsync(nodes, ct).ConfigureAwait(false);
                Assert.That(fields.Count, Is.EqualTo(12));
                Assert.That(fields.ToList().Select(value => value.StatusCode), Is.All.EqualTo(StatusCodes.Good));
                Assert.That(fields[0].WrappedValue.GetInt32(), Is.EqualTo((int)TransferStateEnum.Failed));
                Assert.That(fields[1].WrappedValue.GetStatusCode(), Is.EqualTo(expected.Status));
                Assert.That(fields[2].WrappedValue.GetInt32(), Is.EqualTo((int)category));
                Assert.That(fields[3].WrappedValue.GetLocalizedText().Text, Is.Not.Null.And.Not.Empty);
                Assert.That(fields[4].WrappedValue.GetString(), Is.Empty);
                Assert.That(fields[5].WrappedValue.GetNodeId().IsNull, Is.True);
                var identity = fields[6].WrappedValue.GetStructure<ModelIdentitySnapshotDataType>();
                Assert.That(identity!.ModelId, Is.Empty);
                Assert.That(identity.Version, Is.Empty);
                Assert.That(identity.Digest, Is.EqualTo(ByteString.Empty));
                Assert.That(identity.DigestAlgorithm, Is.Empty);
                Assert.That(identity.DigestProvenance, Is.EqualTo(DigestProvenanceEnum.NotAvailable));
                Assert.That(fields[7].WrappedValue.TryGetValue(out bool held), Is.True);
                Assert.That(held, Is.False);
                Assert.That(fields[8].WrappedValue.GetDateTime(), Is.InRange(start, DateTimeUtc.Now));
                var usage = fields[9].WrappedValue.GetStructure<UsageDataType>();
                Assert.That(usage!.TotalUnits, Is.Zero);
                Assert.That(fields[10].WrappedValue.GetInt32(), Is.EqualTo((int)FinishReasonEnum.Error));
                Assert.That(fields[11].WrappedValue.GetStructureArray<SafetyAssessmentDataType>().IsEmpty, Is.True);
                Assert.That((await transfer.ReadResponseAsync(cancellationToken: ct).ConfigureAwait(false)).IsEmpty,
                    Is.True);
                Assert.That(await transfer.AbortAsync(ct).ConfigureAwait(false), Is.False);
                Assert.That((await transfer.ReadAsync(ct).ConfigureAwait(false)).State,
                    Is.EqualTo(TransferStateEnum.Failed));
                Assert.That((await client.DiscoverModelsAsync(ct).ConfigureAwait(false)).ToList(),
                    Is.EquivalentTo(models.ToList()));
                backend.Verify(provider => provider.InvokeAsync(
                    It.IsAny<InferenceRequest>(), It.IsAny<CancellationToken>()), Times.Once);
            }, configureServices: services => services.AddSingleton(new InferenceBackends(backend.Object)));
        }
    }
}
