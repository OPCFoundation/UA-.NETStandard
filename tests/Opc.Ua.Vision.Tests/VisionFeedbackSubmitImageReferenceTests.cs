// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Opc.Ua.Vision.Perception;
using Opc.Ua.Vision.Server;

namespace Opc.Ua.Vision.Tests
{
    /// <summary>
    /// Verifies the image-reference feedback dispatch contract.
    /// </summary>
    [TestFixture]
    public sealed class VisionFeedbackSubmitImageReferenceTests
    {
        [Test]
        public async Task SubmitImageReferenceWhenFeedbackSinkIsNullReturnsBadNotSupported()
        {
            var harness = new InspectionAndImageRefHarness(
                pipelineId: 811,
                feedbackSink: null);

            SubmitImageReferenceMethodStateResult result = await harness.InvokeSubmitImageReference(
                purpose: VisionFeedbackPurposeEnum.Reconciliation,
                image: new VisionImageReferenceDataType(),
                resultId: "img-1").ConfigureAwait(false);

            Assert.That(result.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.BadNotSupported));
        }

        [Test]
        public async Task SubmitImageReferenceForwardsRequestArgumentsToSink()
        {
            var sink = new Mock<IVisionFeedbackSink>(MockBehavior.Strict);
            VisionSubmitImageReferenceRequest? captured = null;
            sink.Setup(s => s.SubmitImageReferenceAsync(
                    It.IsAny<VisionSubmitImageReferenceRequest>(), It.IsAny<CancellationToken>()))
                .Returns<VisionSubmitImageReferenceRequest, CancellationToken>((req, _) =>
                {
                    captured = req;
                    return new ValueTask<ServiceResult>(ServiceResult.Good);
                });
            var harness = new InspectionAndImageRefHarness(
                pipelineId: 812,
                feedbackSink: sink.Object);
            var image = new VisionImageReferenceDataType { Uri = "opc.tcp://cam/frame/99" };

            SubmitImageReferenceMethodStateResult result = await harness.InvokeSubmitImageReference(
                purpose: VisionFeedbackPurposeEnum.Overlay,
                image: image,
                resultId: "img-42").ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ServiceResult.IsGood(result.ServiceResult), Is.True,
                    "A Good ServiceResult from the sink must be forwarded to the caller unchanged.");
                Assert.That(captured, Is.Not.Null);
                Assert.That(captured!.Pipeline, Is.EqualTo(harness.PipelineNodeId),
                    "The pipeline NodeId the delegate was wired for must be forwarded to the sink.");
                Assert.That(captured!.Purpose, Is.EqualTo(VisionFeedbackPurposeEnum.Overlay),
                    "The caller-supplied Purpose must be forwarded to the sink verbatim.");
                Assert.That(captured!.Image.Uri, Is.EqualTo(image.Uri),
                    "The caller-supplied image reference must be forwarded to the sink verbatim.");
                Assert.That(captured!.ResultId, Is.EqualTo("img-42"),
                    "The caller-supplied ResultId must be forwarded to the sink verbatim.");
            });
        }

        [Test]
        public async Task SubmitImageReferenceReturnsSinkFailureCodeVerbatim()
        {
            var sink = new Mock<IVisionFeedbackSink>(MockBehavior.Strict);
            sink.Setup(s => s.SubmitImageReferenceAsync(
                    It.IsAny<VisionSubmitImageReferenceRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ServiceResult(StatusCodes.BadInvalidArgument));
            var harness = new InspectionAndImageRefHarness(
                pipelineId: 813,
                feedbackSink: sink.Object);

            SubmitImageReferenceMethodStateResult result = await harness.InvokeSubmitImageReference(
                purpose: VisionFeedbackPurposeEnum.Reconciliation,
                image: new VisionImageReferenceDataType(),
                resultId: "r-1").ConfigureAwait(false);

            Assert.That(result.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument));
        }

        [Test]
        public async Task SubmitImageReferenceWhenSinkThrowsGeneralExceptionReturnsBadInternalError()
        {
            var sink = new Mock<IVisionFeedbackSink>(MockBehavior.Strict);
            sink.Setup(s => s.SubmitImageReferenceAsync(
                    It.IsAny<VisionSubmitImageReferenceRequest>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("sink failure"));
            var harness = new InspectionAndImageRefHarness(
                pipelineId: 814,
                feedbackSink: sink.Object);

            SubmitImageReferenceMethodStateResult result = await harness.InvokeSubmitImageReference(
                purpose: VisionFeedbackPurposeEnum.Reconciliation,
                image: new VisionImageReferenceDataType(),
                resultId: "r-1").ConfigureAwait(false);

            Assert.That(result.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.BadInternalError));
        }

        [Test]
        public void SubmitImageReferencePropagatesOperationCanceledExceptionFromSink()
        {
            var sink = new Mock<IVisionFeedbackSink>(MockBehavior.Strict);
            sink.Setup(s => s.SubmitImageReferenceAsync(
                    It.IsAny<VisionSubmitImageReferenceRequest>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new OperationCanceledException());
            var harness = new InspectionAndImageRefHarness(
                pipelineId: 815,
                feedbackSink: sink.Object);

            Assert.That(async () => await harness.InvokeSubmitImageReference(
                    purpose: VisionFeedbackPurposeEnum.Reconciliation,
                    image: new VisionImageReferenceDataType(),
                    resultId: "r-1").ConfigureAwait(false),
                Throws.InstanceOf<OperationCanceledException>());
        }

        private sealed class InspectionAndImageRefHarness
        {
            public InspectionAndImageRefHarness(
                uint pipelineId,
                IVisionFeedbackSink? feedbackSink)
            {
                PipelineNodeId = new NodeId(pipelineId, 4);
                var pipeline = new InferencePipelineState(null);
                var feedback = new VisionFeedbackState(null)
                {
                    SubmitDetections = new SubmitDetectionsMethodState(null),
                    SubmitCorrection = new SubmitCorrectionMethodState(null),

                    SubmitImageReference = new SubmitImageReferenceMethodState(null)
                };
                var registration = new PipelineRegistration(
                    "pipe",
                    PipelineNodeId,
                    pipeline,
                    new HashSet<string>(StringComparer.Ordinal))
                {
                    FeedbackSink = feedbackSink
                };
                var registry = new VisionRegistry();
                registry.AddPipeline(registration);
                var dispatcher = new VisionMethodDispatcher(registry, NullLogger.Instance);
                dispatcher.AttachFeedbackMethods(PipelineNodeId, feedback);
                m_submitImageReference = feedback.SubmitImageReference!.OnCall;
                Assert.That(m_submitImageReference, Is.Not.Null);
            }

            public NodeId PipelineNodeId { get; }

            public async Task<SubmitImageReferenceMethodStateResult> InvokeSubmitImageReference(
                VisionFeedbackPurposeEnum purpose,
                VisionImageReferenceDataType image,
                string resultId)
            {
                return await m_submitImageReference!(
                    TestCallContext.Create(),
                    null!,
                    PipelineNodeId,
                    purpose,
                    image,
                    resultId).ConfigureAwait(false);
            }

            private readonly SubmitImageReferenceMethodStateMethodCallHandler? m_submitImageReference;
        }
    }
}
