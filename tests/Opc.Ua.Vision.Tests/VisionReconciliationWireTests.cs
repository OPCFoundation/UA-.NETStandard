// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Server;
using Opc.Ua.Server.Hosting;
using Opc.Ua.Tests;
using Opc.Ua.Vision.Perception;
using Opc.Ua.Vision.Server;

namespace Opc.Ua.Vision.Tests
{
    /// <summary>
    /// Verifies pipeline-scoped reconciliation and retention through signed OPC UA calls.
    /// </summary>
    [TestFixture]
    [Category("Vision")]
    [Category("Integration")]
    [NonParallelizable]
    public sealed class VisionReconciliationWireTests
    {
        [TestCase("detections")]
        [TestCase("correction")]
        [TestCase("image")]
        public async Task PurposeTakingFeedbackMethodsRefuseReconciliationWithoutCallingTheSink(string method)
        {
            var sink = new Mock<IVisionFeedbackSink>(MockBehavior.Strict);
            await VisionSignedWireFixture.WithSessionAsync(context =>
                AddPipeline(context, "Main", sink.Object).Feedback!, async (session, nodes, ct) =>
            {
                var feedback = new VisionFeedbackTypeClient(session, nodes.NodeId, NUnitTelemetryContext.Create());
                var frame = new VisionImageReferenceDataType { Uri = "https://example.test/inspection" };
                const VisionFeedbackPurposeEnum purpose = VisionFeedbackPurposeEnum.Reconciliation;
                ServiceResultException? refusal = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                {
                    switch (method)
                    {
                        case "detections":
                            await feedback.SubmitDetectionsAsync(purpose, [], frame, default, true, ct)
                                .ConfigureAwait(false);
                            break;
                        case "correction":
                            await feedback.SubmitCorrectionAsync("result", purpose, [],
                                [new VisionCharacteristicDataType { CharacteristicId = "diameter" }],
                                default, default, false, ct).ConfigureAwait(false);
                            break;
                        case "image":
                            await feedback.SubmitImageReferenceAsync(purpose, frame, "result", ct)
                                .ConfigureAwait(false);
                            break;
                        default:
                            throw new ArgumentOutOfRangeException(nameof(method));
                    }
                }).ConfigureAwait(false);
                Assert.That(refusal!.StatusCode, Is.EqualTo(StatusCodes.BadNotSupported));
            }, anonymousAccess: AnonymousAccess.Unrestricted).ConfigureAwait(false);
            sink.VerifyNoOtherCalls();
        }

        [Test]
        public async Task AuthorizedInspectionCallsRetainDistinctReadOnlyRecordsWithinTheirPipeline()
        {
            int authorized = 0;
            var sink = new Mock<IVisionInspectionReconciliationSink>(MockBehavior.Strict);
            sink.SetupGet(s => s.MaxRetainedReconciliations).Returns(2u);
            sink.Setup(s => s.AuthorizeReconciliationAsync(It.IsAny<NodeCallbackContext>(), It.IsAny<NodeId>()))
                .ReturnsAsync(() => Volatile.Read(ref authorized) != 0
                    ? ServiceResult.Good
                    : new ServiceResult(StatusCodes.BadUserAccessDenied));

            await VisionSignedWireFixture.WithSessionAsync(context =>
            {
                InferencePipelineState main = AddPipeline(context, "Main", sink.Object);
                InspectionResultState result = VisionSignedWireFixture.AddRetainedInspectionResult(
                    context, main, "retained");
                InferencePipelineState other = AddPipeline(context, "Other", sink.Object);
                VisionSignedWireFixture.AddRetainedInspectionResult(context, other, "other-only");
                return new FixtureNodes(main.Feedback!, result, ((VisionBuildContext)context).Manager.AddressSpace);
            }, async (session, nodes, ct) =>
            {
                NodeId folder = nodes.Feedback.Reconciliations!.NodeId;
                DataValue limit = await session.ReadValueAsync(nodes.Feedback.MaxRetainedReconciliations!.NodeId, ct)
                    .ConfigureAwait(false);
                Assert.That(limit.WrappedValue.TryGetValue(out uint capacity), Is.True);
                Assert.That(capacity, Is.EqualTo(2));
                var feedback = new VisionFeedbackTypeClient(
                    session, nodes.Feedback.NodeId, NUnitTelemetryContext.Create());
                await AssertRefusedAsync(feedback, "retained", StatusCodes.BadUserAccessDenied, ct)
                    .ConfigureAwait(false);
                Volatile.Write(ref authorized, 1);
                await AssertRefusedAsync(feedback, string.Empty, StatusCodes.BadInvalidArgument, ct)
                    .ConfigureAwait(false);
                await AssertRefusedAsync(feedback, "other-only", StatusCodes.BadNotFound, ct)
                    .ConfigureAwait(false);
                Assert.That(await BrowseAsync(session, folder, ct).ConfigureAwait(false), Is.Empty);

                ArrayOf<VisionCharacteristicDataType> measurements =
                    [new() { CharacteristicId = "diameter", Actual = 5.2 }];
                NodeId first = await feedback.SubmitInspectionResultAsync(
                    "retained", VisionResultEvaluationEnum.NotOk, measurements, ct).ConfigureAwait(false);
                Assert.That(first.IsNull, Is.False);
                Assert.That(await BrowseAsync(session, folder, ct).ConfigureAwait(false), Is.EqualTo(new[] { first }));
                NodeId verdict = await ChildIdAsync(session, first, "Evaluation", ct).ConfigureAwait(false);
                NodeId resultId = await ChildIdAsync(session, first, "ResultId", ct).ConfigureAwait(false);
                NodeId characteristics = await ChildIdAsync(session, first, "Characteristics", ct)
                    .ConfigureAwait(false);
                NodeId submissionTime = await ChildIdAsync(session, first, "SubmissionTime", ct).ConfigureAwait(false);
                DataValue id = await session.ReadValueAsync(resultId, ct).ConfigureAwait(false);
                DataValue submitted = await session.ReadValueAsync(submissionTime, ct).ConfigureAwait(false);
                DataValue measured = await session.ReadValueAsync(characteristics, ct).ConfigureAwait(false);
                Assert.That(id.WrappedValue.TryGetValue(out string? idText), Is.True);
                Assert.That(idText, Is.EqualTo("retained"));
                Assert.That(submitted.WrappedValue.TryGetValue(out DateTimeUtc acceptedAt), Is.True);
                Assert.That(acceptedAt.IsNull, Is.False);
                Assert.That(measured.WrappedValue.TryGetValue(
                    out ArrayOf<VisionCharacteristicDataType> values, session.MessageContext), Is.True);
                Assert.That(values.Count, Is.EqualTo(1));
                Assert.That(values[0].CharacteristicId, Is.EqualTo("diameter"));
                Assert.That(values[0].Actual, Is.EqualTo(5.2));

                WriteResponse write = await session.WriteAsync(null,
                    [new WriteValue
                    {
                        NodeId = verdict,
                        AttributeId = Attributes.Value,
                        Value = new DataValue(Variant.From((int)VisionResultEvaluationEnum.Ok))
                    }], ct).ConfigureAwait(false);
                Assert.That(write.Results[0],
                    Is.EqualTo(StatusCodes.BadNotWritable).Or.EqualTo(StatusCodes.BadUserAccessDenied));
                Assert.That(await ReadVerdictAsync(session, verdict, ct).ConfigureAwait(false),
                    Is.EqualTo(VisionResultEvaluationEnum.NotOk));

                NodeId second = await feedback.SubmitInspectionResultAsync(
                    "retained", VisionResultEvaluationEnum.NotDecidable, [], ct).ConfigureAwait(false);
                Assert.That(second.IsNull, Is.False);
                Assert.That(second, Is.Not.EqualTo(first));
                Assert.That(await BrowseAsync(session, folder, ct).ConfigureAwait(false),
                    Is.EquivalentTo(new[] { first, second }));
                NodeId third = await feedback.SubmitInspectionResultAsync(
                    "retained", VisionResultEvaluationEnum.Ok, [], ct).ConfigureAwait(false);
                Assert.That(third.IsNull, Is.False);
                Assert.That(third, Is.Not.EqualTo(first).And.Not.EqualTo(second));
                Assert.That(await BrowseAsync(session, folder, ct).ConfigureAwait(false),
                    Is.EquivalentTo(new[] { second, third }));
                ReadResponse evicted = await session.ReadAsync(null, 0, TimestampsToReturn.Neither,
                    [new ReadValueId { NodeId = first, AttributeId = Attributes.NodeClass }], ct).ConfigureAwait(false);
                Assert.That(evicted.Results[0].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
                Assert.That(await ReadVerdictAsync(session, nodes.Result.Evaluation!.NodeId, ct).ConfigureAwait(false),
                    Is.EqualTo(VisionResultEvaluationEnum.Ok));
                Assert.That(await nodes.AddressSpace.RemoveNodeAsync(nodes.Result, cancellationToken: ct)
                    .ConfigureAwait(false), Is.True);
                await AssertRefusedAsync(feedback, "retained", StatusCodes.BadNotFound, ct)
                    .ConfigureAwait(false);
                Assert.That(await BrowseAsync(session, folder, ct).ConfigureAwait(false),
                    Is.EquivalentTo(new[] { second, third }));
            }, anonymousAccess: AnonymousAccess.Unrestricted).ConfigureAwait(false);
        }

        [Test]
        public async Task SignedFeedbackUsesOnlyRetainedResultsFromItsPipeline()
        {
            var sink = new Mock<IVisionInspectionReconciliationSink>(MockBehavior.Strict);
            sink.SetupGet(s => s.MaxRetainedReconciliations).Returns(1u);
            sink.Setup(s => s.SubmitCorrectionAsync(
                    It.IsAny<VisionSubmitCorrectionRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(ServiceResult.Good);
            sink.Setup(s => s.SubmitImageReferenceAsync(
                    It.IsAny<VisionSubmitImageReferenceRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(ServiceResult.Good);

            await VisionSignedWireFixture.WithSessionAsync(context =>
            {
                InferencePipelineState main = AddPipeline(context, "Main", sink.Object);
                InspectionResultState retained = VisionSignedWireFixture.AddRetainedInspectionResult(
                    context, main, "retained");
                InferencePipelineState other = AddPipeline(context, "Other", sink.Object);
                VisionSignedWireFixture.AddRetainedInspectionResult(context, other, "other-only");
                return new FixtureNodes(main.Feedback!, retained, ((VisionBuildContext)context).Manager.AddressSpace);
            }, async (session, nodes, ct) =>
            {
                sink.Invocations.Clear();
                var feedback = new VisionFeedbackTypeClient(
                    session, nodes.Feedback.NodeId, NUnitTelemetryContext.Create());
                var frame = new VisionImageReferenceDataType { Uri = "https://example.test/inspection" };
                const VisionFeedbackPurposeEnum label = VisionFeedbackPurposeEnum.GroundTruthLabel;
                const VisionFeedbackPurposeEnum trigger = VisionFeedbackPurposeEnum.Trigger;

                await RefuseResultAsync("other-only").ConfigureAwait(false);
                await feedback.SubmitCorrectionAsync("retained", label, [],
                    [new VisionCharacteristicDataType { CharacteristicId = "diameter" }],
                    default, default, false, ct).ConfigureAwait(false);
                await feedback.SubmitImageReferenceAsync(trigger, frame, "retained", ct).ConfigureAwait(false);
                await feedback.SubmitImageReferenceAsync(trigger, frame, string.Empty, ct).ConfigureAwait(false);

                Assert.That(await nodes.AddressSpace.RemoveNodeAsync(nodes.Result, cancellationToken: ct)
                    .ConfigureAwait(false), Is.True);
                await RefuseResultAsync("retained").ConfigureAwait(false);

                async Task RefuseResultAsync(string id)
                {
                    ServiceResultException? correction = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                        await feedback.SubmitCorrectionAsync(id, label, [],
                            [new VisionCharacteristicDataType { CharacteristicId = "diameter" }],
                            default, default, false, ct).ConfigureAwait(false)).ConfigureAwait(false);
                    ServiceResultException? image = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                        await feedback.SubmitImageReferenceAsync(trigger, frame, id, ct).ConfigureAwait(false))
                        .ConfigureAwait(false);
                    Assert.That(correction!.StatusCode, Is.EqualTo(StatusCodes.BadNotFound));
                    Assert.That(image!.StatusCode, Is.EqualTo(StatusCodes.BadNotFound));
                }
            }, anonymousAccess: AnonymousAccess.Unrestricted).ConfigureAwait(false);

            sink.Verify(s => s.SubmitCorrectionAsync(
                It.Is<VisionSubmitCorrectionRequest>(request => request.ResultId == "retained"),
                It.IsAny<CancellationToken>()), Times.Once);
            sink.Verify(s => s.SubmitImageReferenceAsync(
                It.Is<VisionSubmitImageReferenceRequest>(request => request.ResultId == "retained"),
                It.IsAny<CancellationToken>()), Times.Once);
            sink.Verify(s => s.SubmitImageReferenceAsync(
                It.Is<VisionSubmitImageReferenceRequest>(request => request.ResultId == string.Empty),
                It.IsAny<CancellationToken>()), Times.Once);
            sink.VerifyNoOtherCalls();
        }

        private static InferencePipelineState AddPipeline(
            IVisionBuildContext context, string name, IVisionFeedbackSink sink)
        {
            context.Nodes.AddPipeline(name, pipeline => pipeline.WithPipelineId(name).UseFeedbackSink(sink));
            var children = new List<BaseInstanceState>();
            context.Root.Pipelines!.GetChildren(context.Context, children);
            return children.OfType<InferencePipelineState>().Single(node => node.BrowseName.Name == name);
        }

        private static async Task AssertRefusedAsync(
            VisionFeedbackTypeClient feedback, string resultId, StatusCode expected, CancellationToken ct)
        {
            ServiceResultException? refusal = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await feedback.SubmitInspectionResultAsync(
                    resultId, VisionResultEvaluationEnum.NotDecidable, [], ct).ConfigureAwait(false))
                .ConfigureAwait(false);
            Assert.That(refusal!.StatusCode, Is.EqualTo(expected));
        }

        private static async Task<NodeId[]> BrowseAsync(ManagedSession session, NodeId parent, CancellationToken ct)
        {
            var browser = new Browser(session)
            {
                BrowseDirection = BrowseDirection.Forward,
                ReferenceTypeId = ReferenceTypeIds.Organizes,
                ContinueUntilDone = true
            };
            return (await browser.BrowseAsync(parent, ct).ConfigureAwait(false)).ToList()
                .Select(reference => ExpandedNodeId.ToNodeId(reference.NodeId, session.NamespaceUris)).ToArray();
        }

        private static async Task<NodeId> ChildIdAsync(
            ManagedSession session, NodeId parent, string name, CancellationToken ct)
        {
            var browser = new Browser(session)
            {
                BrowseDirection = BrowseDirection.Forward,
                ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                ContinueUntilDone = true
            };
            ReferenceDescription child = (await browser.BrowseAsync(parent, ct).ConfigureAwait(false)).ToList()
                .Single(reference => reference.BrowseName.Name == name);
            return ExpandedNodeId.ToNodeId(child.NodeId, session.NamespaceUris);
        }

        private static async Task<VisionResultEvaluationEnum> ReadVerdictAsync(
            ManagedSession session, NodeId evaluation, CancellationToken ct)
        {
            DataValue value = await session.ReadValueAsync(evaluation, ct).ConfigureAwait(false);
            Assert.That(value.WrappedValue.TryGetValue(out int verdict), Is.True);
            return (VisionResultEvaluationEnum)verdict;
        }

        private sealed record FixtureNodes(
            VisionFeedbackState Feedback, InspectionResultState Result, IAddressSpaceEditor AddressSpace);
    }
}
