// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.AI.Client;

namespace Opc.Ua.AI.Tests
{
    [TestFixture]
    [Category("AI")]
    [Category("Client")]
    public sealed class AIDeploymentClientTests
    {
        [Test]
        public void ConstructorWithNullClientThrowsArgumentNullException()
        {
            Assert.Throws<ArgumentNullException>(
                () => new AIDeploymentClient((AIClient)null!, new NodeId(1u)));
        }

        [Test]
        public void ConstructorWithNullNodeIdThrowsArgumentException()
        {
            var harness = new AISessionHarness();
            Assert.Throws<ArgumentException>(
                () => new AIDeploymentClient(harness.Client, NodeId.Null));
        }

        [Test]
        public void DeploymentNodeIdIsExposed()
        {
            var harness = new AISessionHarness();
            AIDeploymentClient client = harness.Client.Deployment(harness.DeploymentNodeId);

            Assert.That(client.DeploymentNodeId, Is.EqualTo(harness.DeploymentNodeId));
        }

        [Test]
        public async Task ReadAsyncReturnsDeploymentSnapshotAsync()
        {
            var harness = new AISessionHarness();
            NodeId deploymentId = harness.DeploymentNodeId;
            harness.AddValueChild(deploymentId, BrowseNames.DeploymentId, new NodeId(3001u, 3), "dep-1");
            harness.AddValueChild(
                deploymentId,
                BrowseNames.InferenceLocation,
                new NodeId(3002u, 3),
                (int)InferenceLocationEnum.Cloud);
            harness.AddValueChild(
                deploymentId,
                BrowseNames.State,
                new NodeId(3003u, 3),
                (int)DeploymentStateEnum.Degraded);
            harness.AddValueChild(deploymentId, BrowseNames.DataJurisdiction, new NodeId(3004u, 3), "EU");
            harness.AddValueChild(deploymentId, BrowseNames.EgressPermitted, new NodeId(3005u, 3), true);
            harness.AddValueChild(deploymentId, BrowseNames.MaxInlinePayloadSize, new NodeId(3006u, 3), 1024u);
            harness.AddValueChild(deploymentId, BrowseNames.EndpointUri, new NodeId(3007u, 3), "https://example.com");

            AIDeploymentSnapshot snapshot = await harness.Client.Deployment(deploymentId).ReadAsync()
                .ConfigureAwait(false);

            Assert.Multiple(
                () =>
                {
                    Assert.That(snapshot.NodeId, Is.EqualTo(deploymentId));
                    Assert.That(snapshot.DeploymentId, Is.EqualTo("dep-1"));
                    Assert.That(snapshot.InferenceLocation, Is.EqualTo(InferenceLocationEnum.Cloud));
                    Assert.That(snapshot.State, Is.EqualTo(DeploymentStateEnum.Degraded));
                    Assert.That(snapshot.DataJurisdiction, Is.EqualTo("EU"));
                    Assert.That(snapshot.EgressPermitted, Is.True);
                    Assert.That(snapshot.MaxInlinePayloadSize, Is.EqualTo(1024ul));
                    Assert.That(snapshot.EndpointUri, Is.EqualTo("https://example.com"));
                });
        }

        [TestCase(0u)]
        [TestCase(1u)]
        [TestCase(uint.MaxValue)]
        public async Task PublishedUInt32InlineLimitIsReadWithoutNarrowingOrDefault(uint maximum)
        {
            var harness = new AISessionHarness();
            harness.AddValueChild(
                harness.DeploymentNodeId,
                BrowseNames.MaxInlinePayloadSize,
                new NodeId(3006u, 3),
                Variant.From(maximum));

            AIDeploymentSnapshot snapshot = await harness.Client.Deployment(harness.DeploymentNodeId).ReadAsync()
                .ConfigureAwait(false);

            Assert.That(snapshot.MaxInlinePayloadSize, Is.EqualTo((ulong)maximum));
        }

        [TestCase("bad")]
        [TestCase("uncertain")]
        [TestCase("wrong-type")]
        [TestCase("status-code")]
        public async Task InlineLimitQualityAndTypeFailuresAreNotReportedAsZero(string fault)
        {
            var harness = new AISessionHarness();
            var node = new NodeId(3006u, 3);
            harness.AddValueChild(harness.DeploymentNodeId, BrowseNames.MaxInlinePayloadSize, node, 1024u);
            StatusCode status = fault switch
            {
                "bad" => StatusCodes.BadUserAccessDenied,
                "uncertain" => StatusCodes.Uncertain,
                _ => StatusCodes.Good
            };
            Variant payload = fault switch
            {
                "wrong-type" => Variant.From(1024ul),
                "status-code" => Variant.From(StatusCodes.BadNotFound),
                _ => Variant.From(1024u)
            };
            harness.Session.Setup(
                session => session.ReadAsync(
                    It.IsAny<RequestHeader?>(),
                    It.IsAny<double>(),
                    It.IsAny<TimestampsToReturn>(),
                    It.IsAny<ArrayOf<ReadValueId>>(),
                    It.IsAny<CancellationToken>()))
                .Returns(
                    (
                        RequestHeader? _,
                        double _,
                        TimestampsToReturn _,
                        ArrayOf<ReadValueId> reads,
                        CancellationToken _) =>
                    {
                        Assert.That(reads.Count, Is.EqualTo(1));
                        Assert.That(reads[0].NodeId, Is.EqualTo(node));
                        return new ValueTask<ReadResponse>(
                            new ReadResponse
                            {
                                ResponseHeader = new ResponseHeader(),
                                Results = [new DataValue(payload).WithStatus(status)]
                            });
                    });

            await Assert.ThatAsync(
                () => harness.Client.Deployment(harness.DeploymentNodeId).ReadAsync().AsTask(),
                Throws.TypeOf<ServiceResultException>().With.Property("StatusCode")
                    .EqualTo(fault is "wrong-type" or "status-code" ? StatusCodes.BadTypeMismatch : status))
                .ConfigureAwait(false);
        }

        [Test]
        public async Task ReadAsyncWithMissingChildrenReturnsDefaultsAsync()
        {
            var harness = new AISessionHarness();

            AIDeploymentSnapshot snapshot = await harness.Client
                .Deployment(harness.DeploymentNodeId).ReadAsync()
                .ConfigureAwait(false);

            Assert.Multiple(
                () =>
                {
                    Assert.That(snapshot.DeploymentId, Is.Null);
                    Assert.That(snapshot.EndpointUri, Is.Null);
                    Assert.That(snapshot.EgressPermitted, Is.False);
                    Assert.That(snapshot.ModelId, Is.EqualTo(NodeId.Null));
                    Assert.That(snapshot.FallbackDeploymentId, Is.EqualTo(NodeId.Null));
                });
        }

        [Test]
        public async Task OpenModelAsyncReturnsNullWhenNoModelReferenceAsync()
        {
            var harness = new AISessionHarness();
            AIDeploymentClient client = harness.Client.Deployment(harness.DeploymentNodeId);

            AIModelClient? model = await client.OpenModelAsync().ConfigureAwait(false);

            Assert.That(model, Is.Null);
        }

        [Test]
        public async Task OpenFallbackAsyncReturnsNullWhenNoFallbackAsync()
        {
            var harness = new AISessionHarness();
            AIDeploymentClient client = harness.Client.Deployment(harness.DeploymentNodeId);

            AIDeploymentClient? fallback = await client.OpenFallbackAsync().ConfigureAwait(false);

            Assert.That(fallback, Is.Null);
        }

        /// <summary>
        /// The generated proxy reports an incompatible usage output with the original result and calls Invoke once.
        /// </summary>
        [Test]
        public async Task GeneratedInvokePreservesCompletedResponseWhenUsageCannotBeProjectedAsync()
        {
            var harness = new AISessionHarness();
            var proxy = new DeploymentTypeClient(harness.Session.Object, harness.DeploymentNodeId, harness.Telemetry);
            CallMethodResult result = CreateIncompatibleUsageResult();
            result.StatusCode = StatusCodes.GoodResultsMayBeIncomplete;
            List<CallMethodRequest> calls = SetupCallResults(harness, result);
            MethodOutputException? error = await Assert.ThrowsAsync<MethodOutputException>(
                async () => await proxy.InvokeAsync(ByteString.Empty, string.Empty, "application/json", [], 5.0,
                    CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
            Assert.That(error!.Response.Results[0], Is.SameAs(result));
            Assert.That(error.Response.Results[0].StatusCode, Is.EqualTo(StatusCodes.GoodResultsMayBeIncomplete));
            Assert.That(calls, Has.Count.EqualTo(1));
        }

        /// <summary>
        /// After resolving the method ID, a usage conversion error exposes the completed call without replaying it.
        /// </summary>
        [Test]
        public async Task ResolvedInvokeRetainsIncompatibleUsageAndDoesNotReplayAsync()
        {
            var harness = new AISessionHarness();
            NodeId method = new(4100u, 3);
            harness.AddChild(harness.DeploymentNodeId, BrowseNames.Invoke, method);
            CallMethodResult completed = CreateIncompatibleUsageResult();
            List<CallMethodRequest> calls = SetupCallResults(
                harness, CallResult(StatusCodes.BadMethodInvalid), completed);
            await AssertInvokeProjectionFailsAsync(harness, completed).ConfigureAwait(false);
            AssertInvokeRouting(harness, calls, translations: 1, instanceMethodId: method);
        }

        [Test]
        public async Task GetCapabilitiesAsyncWhenTypeMethodIsRejectedUsesResolvedInstanceMethodAsync()
        {
            var harness = new AISessionHarness();
            NodeId instanceMethodId = new(4300u, 3);
            ArrayOf<CapabilityDataType> expected = [new CapabilityDataType()];
            SetupFirstResolutionMissingThenPresent(
                harness,
                instanceMethodId,
                harness.DeploymentNodeId,
                BrowseNames.GetCapabilities,
                harness.AINamespaceIndex);
            List<CallMethodRequest> calls = SetupCallResults(
                harness,
                CallResult(StatusCodes.BadMethodInvalid),
                CallResult(StatusCodes.Good, [Variant.FromStructure(expected)]));

            ArrayOf<CapabilityDataType> result = await harness.Client
                .Deployment(harness.DeploymentNodeId)
                .GetCapabilitiesAsync()
                .ConfigureAwait(false);

            Assert.Multiple(
                () =>
                {
                    Assert.That(calls, Has.Count.EqualTo(2));
                    Assert.That(calls[1].MethodId, Is.EqualTo(instanceMethodId));
                    Assert.That(result, Has.Count.EqualTo(1));
                });
        }

        [Test]
        public async Task GetCapabilitiesAsyncWhenFallbackReturnsNoOutputsReturnsEmptyAsync()
        {
            var harness = new AISessionHarness();
            SetupFirstResolutionMissingThenPresent(
                harness,
                new NodeId(4400u, 3),
                harness.DeploymentNodeId,
                BrowseNames.GetCapabilities,
                harness.AINamespaceIndex);
            List<CallMethodRequest> calls = SetupCallResults(
                harness,
                CallResult(StatusCodes.BadMethodInvalid),
                CallResult(StatusCodes.Good));

            ArrayOf<CapabilityDataType> result = await harness.Client
                .Deployment(harness.DeploymentNodeId)
                .GetCapabilitiesAsync()
                .ConfigureAwait(false);

            Assert.Multiple(
                () =>
                {
                    Assert.That(result, Is.Empty);
                    Assert.That(calls, Has.Count.EqualTo(2));
                });
        }

        [Test]
        public async Task BeginTransferAsyncWhenTypeMethodIsRejectedUsesResolvedInstanceMethodAsync()
        {
            var harness = new AISessionHarness();
            NodeId instanceMethodId = new(4500u, 3);
            NodeId transferId = new(4501u, 3);
            SetupFirstResolutionMissingThenPresent(
                harness,
                instanceMethodId,
                harness.DeploymentNodeId,
                BrowseNames.BeginTransfer,
                harness.AINamespaceIndex);
            List<CallMethodRequest> calls = SetupCallResults(
                harness,
                CallResult(StatusCodes.BadMethodInvalid),
                CallResult(
                    StatusCodes.Good,
                    [Variant.From(transferId), Variant.From(true)]));

            AIBeginTransferResult result = await harness.Client
                .Deployment(harness.DeploymentNodeId)
                .BeginTransferAsync(null!, 123)
                .ConfigureAwait(false);

            Assert.Multiple(
                () =>
                {
                    Assert.That(calls, Has.Count.EqualTo(2));
                    Assert.That(calls[1].MethodId, Is.EqualTo(instanceMethodId));
                    Assert.That(calls[1].InputArguments[0].GetString(), Is.EqualTo(string.Empty));
                    Assert.That(result.TransferId, Is.EqualTo(transferId));
                    Assert.That(result.Accepted, Is.True);
                });
        }

        [Test]
        public async Task InvokeAsyncAsyncWhenTypeMethodIsRejectedUsesResolvedInstanceMethodAsync()
        {
            var harness = new AISessionHarness();
            NodeId instanceMethodId = new(4600u, 3);
            NodeId jobId = new(4601u, 3);
            SetupFirstResolutionMissingThenPresent(
                harness,
                instanceMethodId,
                harness.DeploymentNodeId,
                BrowseNames.InvokeAsync,
                harness.AINamespaceIndex);
            List<CallMethodRequest> calls = SetupCallResults(
                harness,
                CallResult(StatusCodes.BadMethodInvalid),
                CallResult(StatusCodes.Good, [Variant.From(jobId)]));

            NodeId result = await harness.Client.Deployment(harness.DeploymentNodeId)
                .InvokeAsyncAsync(
                    ByteString.Empty,
                    null!,
                    [],
                    null!)
                .ConfigureAwait(false);

            Assert.Multiple(
                () =>
                {
                    Assert.That(calls, Has.Count.EqualTo(2));
                    Assert.That(calls[1].MethodId, Is.EqualTo(instanceMethodId));
                    Assert.That(calls[1].InputArguments[1].GetString(), Is.EqualTo(string.Empty));
                    Assert.That(calls[1].InputArguments[2].GetString(), Is.EqualTo(string.Empty));
                    Assert.That(result, Is.EqualTo(jobId));
                });
        }

        private static List<CallMethodRequest> SetupCallResults(
            AISessionHarness harness,
            params CallMethodResult[] results)
        {
            int index = 0;
            var calls = new List<CallMethodRequest>();
            harness.Session
                .Setup(
                    s => s.CallAsync(
                        It.IsAny<RequestHeader>(),
                        It.IsAny<ArrayOf<CallMethodRequest>>(),
                        It.IsAny<CancellationToken>()))
                .Returns<RequestHeader, ArrayOf<CallMethodRequest>, CancellationToken>(
                    (_, requests, _) =>
                    {
                        calls.Add(requests[0]);
                        CallMethodResult result = results[Math.Min(index++, results.Length - 1)];
                        return new ValueTask<CallResponse>(
                            new CallResponse
                            {
                                ResponseHeader = new ResponseHeader(),
                                Results = [result],
                                DiagnosticInfos = []
                            });
                    });
            return calls;
        }

        private static void SetupFirstResolutionMissingThenPresent(
            AISessionHarness harness,
            NodeId instanceMethodId,
            NodeId startingNode,
            string browseName,
            ushort namespaceIndex)
        {
            int callCount = 0;
            harness.Session
                .Setup(
                    s => s.TranslateBrowsePathsToNodeIdsAsync(
                        It.IsAny<RequestHeader>(),
                        It.IsAny<ArrayOf<BrowsePath>>(),
                        It.IsAny<CancellationToken>()))
                .Returns<RequestHeader, ArrayOf<BrowsePath>, CancellationToken>(
                    (_, paths, _) =>
                    {
                        Assert.That(paths, Has.Count.EqualTo(1));
                        BrowsePath path = paths[0];
                        Assert.That(path.StartingNode, Is.EqualTo(startingNode));
                        Assert.That(path.RelativePath.Elements, Has.Count.EqualTo(1));
                        RelativePathElement element = path.RelativePath.Elements[0];
                        Assert.That(
                            element.TargetName,
                            Is.EqualTo(
                                new QualifiedName(browseName, namespaceIndex)));
                        Assert.That(
                            element.ReferenceTypeId,
                            Is.EqualTo(
                                callCount == 0
                                    ? global::Opc.Ua.ReferenceTypeIds.HasComponent
                                    : global::Opc.Ua.ReferenceTypeIds.HierarchicalReferences));
                        bool found = callCount++ > 0;
                        return new ValueTask<TranslateBrowsePathsToNodeIdsResponse>(
                            new TranslateBrowsePathsToNodeIdsResponse
                            {
                                ResponseHeader = new ResponseHeader(),
                                Results =
                                [
                                    new BrowsePathResult
                                    {
                                        StatusCode = found
                                            ? StatusCodes.Good
                                            : StatusCodes.BadNoMatch,
                                        Targets = found
                                            ? [new BrowsePathTarget
                                            {
                                                TargetId = new ExpandedNodeId(instanceMethodId)
                                            }]
                                            : []
                                    }
                                ],
                                DiagnosticInfos = []
                            });
                    });
        }

        private static CallMethodResult CallResult(
            StatusCode statusCode,
            ArrayOf<Variant> outputs = default)
        {
            return new CallMethodResult
            {
                StatusCode = statusCode,
                OutputArguments = outputs
            };
        }

        [Test]
        public async Task InvokeAsyncTypeMethodReturnsC1ResultAsync()
        {
            var harness = new AISessionHarness();
            NodeId modelId = new(4501u, 3);
            NodeId transferId = new(4502u, 3);
            var identity = new ModelIdentitySnapshotDataType
            {
                ModelId = "vision-inspection",
                Version = "2.4.1",
                Digest = ByteString.From([0x24, 0x80, 0xBE, 0x19]),
                DigestAlgorithm = "SHA-256",
                DigestProvenance = DigestProvenanceEnum.DeclaredBySource
            };
            DateTimeUtc timestamp = DateTimeUtc.From(new DateTime(2026, 10, 5, 14, 23, 46, DateTimeKind.Utc));
            var usage = new UsageDataType { UnitKind = "tokens", InputUnits = 23, OutputUnits = 11, TotalUnits = 34 };
            var finding = new SafetyAssessmentDataType
            {
                Category = "content-policy",
                Severity = SafetySeverityEnum.High,
                Filtered = true,
                Detail = new LocalizedText("fr-FR", "Contenu filtré")
            };
            // Return the binary body so the generated proxy decodes the localized detail.
            harness.MessageContext.Factory.Builder
                .AddEncodeableType(finding.BinaryEncodingId, SafetyAssessmentDataTypeActivator.Instance)
                .Commit();
            using var encoder = new BinaryEncoder(harness.MessageContext);
            finding.Encode(encoder);
            var encodedFinding = new ExtensionObject(
                finding.BinaryEncodingId,
                ByteString.From(encoder.CloseAndReturnBuffer()!));
            List<CallMethodRequest> calls = SetupCallResults(
                harness,
                CallResult(
                    StatusCodes.Good,
                    [
                        Variant.From(ByteString.From([1, 2, 3])),
                        Variant.From("application/json"),
                        Variant.From(modelId),
                        Variant.FromStructure(identity),
                        Variant.From(false),
                        Variant.From(timestamp),
                        Variant.FromStructure(usage),
                        Variant.From((int)FinishReasonEnum.Filtered),
                        Variant.From(ArrayOf.Wrapped(encodedFinding)),
                        Variant.From(0.25),
                        Variant.From(true),
                        Variant.From(transferId)
                    ]));

            AIInvokeResult result = await harness.Client.Deployment(harness.DeploymentNodeId)
                .InvokeAsync(ByteString.Empty, "application/json", [], 5.0, "urn:fixture:invoke-payload")
                .ConfigureAwait(false);

            AssertInvokeRouting(harness, calls);
            AssertInvokeIdentity(result, identity, timestamp, held: false);
            ArrayOf<Variant> inputs = calls[0].InputArguments;
            Assert.That(inputs, Has.Count.EqualTo(5));
            Assert.That(result.SafetyAssessment, Has.Count.EqualTo(1));
            SafetyAssessmentDataType safety = result.SafetyAssessment[0];
            Assert.Multiple(
                () =>
                {
                    Assert.That(inputs[0].GetByteString(), Is.EqualTo(ByteString.Empty));
                    Assert.That(inputs[1].GetString(), Is.EqualTo("urn:fixture:invoke-payload"));
                    Assert.That(inputs[2].GetString(), Is.EqualTo("application/json"));
                    Assert.That(inputs[3].GetStructureArray<global::Opc.Ua.KeyValuePair>(), Is.Empty);
                    Assert.That(inputs[4].GetDouble(), Is.EqualTo(5.0));
                    Assert.That(result.ResponsePayload.Span.ToArray(), Is.EqualTo(new byte[] { 1, 2, 3 }));
                    Assert.That(result.ResponseContentType, Is.EqualTo("application/json"));
                    Assert.That(result.ModelUsed, Is.EqualTo(modelId));
                    Assert.That(result.Usage?.UnitKind, Is.EqualTo("tokens"));
                    Assert.That(result.Usage?.InputUnits, Is.EqualTo(23ul));
                    Assert.That(result.Usage?.OutputUnits, Is.EqualTo(11ul));
                    Assert.That(result.Usage?.TotalUnits, Is.EqualTo(34ul));
                    Assert.That(result.FinishReason, Is.EqualTo(FinishReasonEnum.Filtered));
                    Assert.That(safety.Category, Is.EqualTo("content-policy"));
                    Assert.That(safety.Severity, Is.EqualTo(SafetySeverityEnum.High));
                    Assert.That(safety.Filtered, Is.True);
                    Assert.That(safety.Detail.Locale, Is.EqualTo("fr-FR"));
                    Assert.That(safety.Detail.Text, Is.EqualTo("Contenu filtré"));
                    Assert.That(result.RetryAfter, Is.EqualTo(0.25));
                    Assert.That(result.TransferRequired, Is.True);
                    Assert.That(result.TransferId, Is.EqualTo(transferId));
                });
        }

        [Test]
        public async Task InvokeAsyncInstanceMethodReturnsHeldC1ResultAsync()
        {
            var harness = new AISessionHarness();
            NodeId instanceMethodId = new(4600u, 3);
            NodeId modelId = new(4601u, 3);
            harness.AddChild(harness.DeploymentNodeId, BrowseNames.Invoke, instanceMethodId);
            var identity = new ModelIdentitySnapshotDataType
            {
                ModelId = "quality-classifier",
                Version = "1.8.7",
                Digest = ByteString.From([0x59, 0x13, 0xAF, 0x72]),
                DigestAlgorithm = "SHA-512",
                DigestProvenance = DigestProvenanceEnum.VerifiedOnStage
            };
            DateTimeUtc timestamp = DateTimeUtc.From(new DateTime(2026, 9, 3, 8, 41, 12, DateTimeKind.Utc));
            var usage = new UsageDataType { UnitKind = "frames", InputUnits = 8, OutputUnits = 2, TotalUnits = 10 };
            var parameter = new global::Opc.Ua.KeyValuePair
            {
                Key = new QualifiedName("max_results"),
                Value = Variant.From(3)
            };
            ByteString payload = ByteString.From([7, 8]);
            List<CallMethodRequest> calls = SetupCallResults(
                harness,
                CallResult(StatusCodes.BadMethodInvalid),
                CallResult(
                    StatusCodes.Good,
                    [
                        Variant.From(ByteString.From([4, 5])),
                        Variant.From("application/octet-stream"),
                        Variant.From(modelId),
                        Variant.FromStructure(identity),
                        Variant.From(true),
                        Variant.From(timestamp),
                        Variant.FromStructure(usage),
                        Variant.From((int)FinishReasonEnum.ToolCall),
                        Variant.FromStructure(ArrayOf<SafetyAssessmentDataType>.Empty),
                        Variant.From(1.5),
                        Variant.From(false),
                        Variant.From(NodeId.Null)
                    ]));

            AIInvokeResult result = await harness.Client.Deployment(harness.DeploymentNodeId)
                .InvokeAsync(payload, null!, [parameter], 10.0, null!)
                .ConfigureAwait(false);

            AssertInvokeRouting(harness, calls, translations: 1, instanceMethodId: instanceMethodId);
            AssertInvokeIdentity(result, identity, timestamp, held: true);
            foreach (CallMethodRequest call in calls)
            {
                ArrayOf<Variant> inputs = call.InputArguments;
                Assert.That(inputs, Has.Count.EqualTo(5));
                var parameters = inputs[3].GetStructureArray<global::Opc.Ua.KeyValuePair>();
                Assert.That(parameters, Has.Count.EqualTo(1));
                Assert.Multiple(
                    () =>
                    {
                        Assert.That(inputs[0].GetByteString(), Is.EqualTo(payload));
                        Assert.That(inputs[1].GetString(), Is.EqualTo(string.Empty));
                        Assert.That(inputs[2].GetString(), Is.EqualTo(string.Empty));
                        Assert.That(parameters[0].Key, Is.EqualTo(parameter.Key));
                        Assert.That(parameters[0].Value, Is.EqualTo(parameter.Value));
                        Assert.That(inputs[4].GetDouble(), Is.EqualTo(10.0));
                    });
            }
            Assert.Multiple(
                () =>
                {
                    Assert.That(result.ResponsePayload.Span.ToArray(), Is.EqualTo(new byte[] { 4, 5 }));
                    Assert.That(result.ResponseContentType, Is.EqualTo("application/octet-stream"));
                    Assert.That(result.ModelUsed, Is.EqualTo(modelId));
                    Assert.That(result.Usage?.UnitKind, Is.EqualTo("frames"));
                    Assert.That(result.Usage?.InputUnits, Is.EqualTo(8ul));
                    Assert.That(result.Usage?.OutputUnits, Is.EqualTo(2ul));
                    Assert.That(result.Usage?.TotalUnits, Is.EqualTo(10ul));
                    Assert.That(result.FinishReason, Is.EqualTo(FinishReasonEnum.ToolCall));
                    Assert.That(result.SafetyAssessment, Is.Empty);
                    Assert.That(result.RetryAfter, Is.EqualTo(1.5));
                    Assert.That(result.TransferRequired, Is.False);
                    Assert.That(result.TransferId.IsNull, Is.True);
                });
        }

        [Test]
        public async Task InvokeAsyncEmptyInstanceOutputsThrowsBadUnexpectedErrorAsync()
        {
            var harness = new AISessionHarness();
            NodeId instanceMethodId = new(4700u, 3);
            harness.AddChild(harness.DeploymentNodeId, BrowseNames.Invoke, instanceMethodId);
            CallMethodResult completed = CallResult(StatusCodes.Good, []);
            List<CallMethodRequest> calls = SetupCallResults(
                harness,
                CallResult(StatusCodes.BadMethodInvalid),
                completed);

            await AssertInvokeProjectionFailsAsync(harness, completed).ConfigureAwait(false);

            AssertInvokeRouting(harness, calls, translations: 1, instanceMethodId: instanceMethodId);
        }

        [Test]
        public async Task InvokeAsyncLegacyNineOutputsThrowsBadUnexpectedErrorAsync()
        {
            var harness = new AISessionHarness();
            CallMethodResult completed = CallResult(
                StatusCodes.Good,
                [
                    Variant.From(ByteString.From([1, 2, 3])),
                    Variant.From("application/json"),
                    Variant.From(new NodeId(4501u, 3)),
                    Variant.FromStructure(new UsageDataType { InputUnits = 23, OutputUnits = 11, TotalUnits = 34 }),
                    Variant.From((int)FinishReasonEnum.Filtered),
                    Variant.FromStructure(ArrayOf<SafetyAssessmentDataType>.Empty),
                    Variant.From(0.25),
                    Variant.From(true),
                    Variant.From(new NodeId(4502u, 3))
                ]);
            List<CallMethodRequest> calls = SetupCallResults(harness, completed);

            await AssertInvokeProjectionFailsAsync(harness, completed).ConfigureAwait(false);

            AssertInvokeRouting(harness, calls);
        }

        [Test]
        public async Task InvokeAsyncAbsentModelUsedIdentityThrowsBadUnexpectedErrorAsync()
        {
            var harness = new AISessionHarness();
            DateTimeUtc timestamp = DateTimeUtc.From(new DateTime(2026, 10, 5, 14, 23, 46, DateTimeKind.Utc));
            List<CallMethodRequest> calls = SetupCallResults(
                harness,
                CreateInvokeCallResult(Variant.Null, timestamp));

            await AssertInvokeFailsAsync(harness, StatusCodes.BadUnexpectedError).ConfigureAwait(false);

            AssertInvokeRouting(harness, calls);
        }

        [Test]
        public async Task InvokeAsyncNullResultTimestampThrowsBadUnexpectedErrorAsync()
        {
            var harness = new AISessionHarness();
            var identity = new ModelIdentitySnapshotDataType
            {
                ModelId = "vision-inspection",
                Version = "2.4.1",
                Digest = ByteString.From([0x24, 0x80, 0xBE, 0x19]),
                DigestAlgorithm = "SHA-256",
                DigestProvenance = DigestProvenanceEnum.DeclaredBySource
            };
            List<CallMethodRequest> calls = SetupCallResults(
                harness,
                CreateInvokeCallResult(Variant.FromStructure(identity), DateTimeUtc.MinValue));

            await AssertInvokeFailsAsync(harness, StatusCodes.BadUnexpectedError).ConfigureAwait(false);

            AssertInvokeRouting(harness, calls);
        }

        [Test]
        public async Task InvokeAsyncUnresolvedInstanceMethodPreservesBadMethodInvalidAsync()
        {
            var harness = new AISessionHarness();
            List<CallMethodRequest> calls = SetupCallResults(harness, CallResult(StatusCodes.BadMethodInvalid));

            await AssertInvokeFailsAsync(harness, StatusCodes.BadMethodInvalid).ConfigureAwait(false);

            AssertInvokeRouting(harness, calls, translations: 1);
        }

        private static CallMethodResult CreateIncompatibleUsageResult()
        {
            return CreateInvokeCallResult(
                Variant.FromStructure(new ModelIdentitySnapshotDataType()),
                DateTimeUtc.From(new DateTime(2026, 10, 5, 14, 23, 46, DateTimeKind.Utc)),
                Variant.FromStructure(new BuildInfo()));
        }

        private static CallMethodResult CreateInvokeCallResult(
            Variant identity,
            DateTimeUtc timestamp,
            Variant usage = default)
        {
            return CallResult(
                StatusCodes.Good,
                [
                    Variant.From(ByteString.From([1, 2, 3])),
                    Variant.From("application/json"),
                    Variant.From(new NodeId(4501u, 3)),
                    identity,
                    Variant.From(false),
                    Variant.From(timestamp),
                    usage.IsNull
                        ? Variant.FromStructure(
                            new UsageDataType { InputUnits = 23, OutputUnits = 11, TotalUnits = 34 })
                        : usage,
                    Variant.From((int)FinishReasonEnum.Filtered),
                    Variant.FromStructure(ArrayOf<SafetyAssessmentDataType>.Empty),
                    Variant.From(0.25),
                    Variant.From(true),
                    Variant.From(new NodeId(4502u, 3))
                ]);
        }

        private static async Task AssertInvokeProjectionFailsAsync(AISessionHarness harness, CallMethodResult completed)
        {
            MethodOutputException? failure = await Assert.ThrowsAsync<MethodOutputException>(async () =>
                await harness.Client.Deployment(harness.DeploymentNodeId)
                    .InvokeAsync(ByteString.From([9]), "application/json", [], 5.0).ConfigureAwait(false))
                .ConfigureAwait(false);
            Assert.That(failure!.StatusCode, Is.EqualTo(StatusCodes.BadUnexpectedError));
            Assert.That(failure.Response.Results[0], Is.SameAs(completed));
        }

        private static async Task AssertInvokeFailsAsync(AISessionHarness harness, StatusCode status)
        {
            await Assert.ThatAsync(
                () => harness.Client.Deployment(harness.DeploymentNodeId)
                    .InvokeAsync(ByteString.From([9]), "application/json", [], 5.0).AsTask(),
                Throws.TypeOf<ServiceResultException>().With.Property(nameof(ServiceResultException.StatusCode))
                    .EqualTo(status))
                .ConfigureAwait(false);
        }

        private static void AssertInvokeIdentity(
            AIInvokeResult result,
            ModelIdentitySnapshotDataType expected,
            DateTimeUtc timestamp,
            bool held)
        {
            ModelIdentitySnapshotDataType? actual = result.ModelUsedIdentity;
            Assert.Multiple(
                () =>
                {
                    Assert.That(actual?.ModelId, Is.EqualTo(expected.ModelId));
                    Assert.That(actual?.Version, Is.EqualTo(expected.Version));
                    Assert.That(actual?.Digest.Span.ToArray(), Is.EqualTo(expected.Digest.Span.ToArray()));
                    Assert.That(actual?.DigestAlgorithm, Is.EqualTo(expected.DigestAlgorithm));
                    Assert.That(actual?.DigestProvenance, Is.EqualTo(expected.DigestProvenance));
                    Assert.That(result.ResultIsHeld, Is.EqualTo(held));
                    Assert.That(result.ResultTimestamp, Is.EqualTo(timestamp));
                });
        }

        private static void AssertInvokeRouting(
            AISessionHarness harness,
            List<CallMethodRequest> calls,
            int translations = 0,
            NodeId instanceMethodId = default)
        {
            int callCount = instanceMethodId.IsNull ? 1 : 2;
            Assert.That(calls, Has.Count.EqualTo(callCount));
            NodeId typeMethodId = ExpandedNodeId.ToNodeId(
                MethodIds.DeploymentType_Invoke,
                harness.MessageContext.NamespaceUris);
            Assert.Multiple(
                () =>
                {
                    Assert.That(calls[0].ObjectId, Is.EqualTo(harness.DeploymentNodeId));
                    Assert.That(calls[0].MethodId, Is.EqualTo(typeMethodId));
                    if (!instanceMethodId.IsNull)
                    {
                        Assert.That(calls[1].ObjectId, Is.EqualTo(harness.DeploymentNodeId));
                        Assert.That(calls[1].MethodId, Is.EqualTo(instanceMethodId));
                    }
                });
            harness.Session.Verify(
                session => session.CallAsync(
                    It.IsAny<RequestHeader>(),
                    It.Is<ArrayOf<CallMethodRequest>>(requests => requests.Count == 1),
                    It.IsAny<CancellationToken>()),
                Times.Exactly(callCount));
            harness.Session.Verify(
                session => session.TranslateBrowsePathsToNodeIdsAsync(
                    It.IsAny<RequestHeader>(),
                    It.IsAny<ArrayOf<BrowsePath>>(),
                    It.IsAny<CancellationToken>()),
                Times.Exactly(translations));
            if (translations != 0)
            {
                harness.Session.Verify(
                    session => session.TranslateBrowsePathsToNodeIdsAsync(
                        It.IsAny<RequestHeader>(),
                        It.Is<ArrayOf<BrowsePath>>(paths => IsInvokeBrowsePath(harness, paths)),
                        It.IsAny<CancellationToken>()),
                    Times.Once());
            }
        }

        private static bool IsInvokeBrowsePath(AISessionHarness harness, ArrayOf<BrowsePath> paths)
        {
            if (paths.Count != 1 ||
                paths[0].StartingNode != harness.DeploymentNodeId ||
                paths[0].RelativePath.Elements.Count != 1)
            {
                return false;
            }
            RelativePathElement element = paths[0].RelativePath.Elements[0];
            return element.ReferenceTypeId == global::Opc.Ua.ReferenceTypeIds.HasComponent &&
                !element.IsInverse &&
                element.IncludeSubtypes &&
                element.TargetName == new QualifiedName(BrowseNames.Invoke, harness.AINamespaceIndex);
        }
    }
}
