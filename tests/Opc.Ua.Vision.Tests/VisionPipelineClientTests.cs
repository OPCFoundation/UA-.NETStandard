// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Vision.Client;
using Opc.Ua.Vision.Perception;

namespace Opc.Ua.Vision.Tests
{
    /// <summary>
    /// Tests for <see cref="VisionPipelineClient"/> and
    /// <see cref="VisionFeedbackClient"/> through the harness.
    /// </summary>
    [TestFixture]
    [Category("Vision")]
    public sealed class VisionPipelineClientTests
    {
        [Test]
        public async Task ReadReturnsSnapshotWithPipelineIdAndState()
        {
            var harness = new VisionSessionHarness();
            harness.ConfigureVisionFolders();
            harness.AddPipeline();
            harness.AddValueChild(harness.PipelineNodeId, Perception.BrowseNames.PipelineId,
                new(3010u, 3), "pipeline-1");
            harness.AddValueChild(harness.PipelineNodeId, Perception.BrowseNames.State,
                new(3011u, 3), (int)VisionEndpointStateEnum.Active);
            harness.AddValueChild(harness.PipelineNodeId, Perception.BrowseNames.Continuous,
                new(3012u, 3), true);
            harness.AddValueChild(harness.PipelineNodeId, Perception.BrowseNames.Sensor,
                new(3013u, 3), harness.SensorNodeId);

            VisionPipelineClient pipeline = harness.Client.Pipeline(harness.PipelineNodeId);
            VisionPipelineSnapshot snapshot = await pipeline.ReadAsync()
                .ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(snapshot.PipelineId, Is.EqualTo("pipeline-1"));
                Assert.That(snapshot.State, Is.EqualTo(VisionEndpointStateEnum.Active));
                Assert.That(snapshot.Continuous, Is.True);
                Assert.That(snapshot.SensorId, Is.EqualTo(harness.SensorNodeId));
                Assert.That(snapshot.NodeId, Is.EqualTo(harness.PipelineNodeId));
            });
        }

        [Test]
        public async Task ReadStateReturnsCurrentState()
        {
            var harness = new VisionSessionHarness();
            harness.ConfigureVisionFolders();
            harness.AddPipeline();
            harness.AddValueChild(harness.PipelineNodeId, Perception.BrowseNames.State,
                new(3020u, 3), (int)VisionEndpointStateEnum.Ready);

            VisionPipelineClient pipeline = harness.Client.Pipeline(harness.PipelineNodeId);
            VisionEndpointStateEnum state = await pipeline.ReadStateAsync()
                .ConfigureAwait(false);

            Assert.That(state, Is.EqualTo(VisionEndpointStateEnum.Ready));
        }

        [Test]
        public async Task ReadStateReturnsDefaultWhenStateNodeAbsent()
        {
            var harness = new VisionSessionHarness();
            harness.ConfigureVisionFolders();
            harness.AddPipeline();

            VisionPipelineClient pipeline = harness.Client.Pipeline(harness.PipelineNodeId);
            VisionEndpointStateEnum state = await pipeline.ReadStateAsync()
                .ConfigureAwait(false);

            Assert.That(state, Is.EqualTo(default(VisionEndpointStateEnum)));
        }

        [Test]
        public async Task RunInferenceReturnsServerResultId()
        {
            var harness = new VisionSessionHarness();
            harness.ConfigureVisionFolders();
            harness.AddPipeline();
            harness.ConfigureCall(StatusCodes.Good, new Variant("result-42"));

            VisionPipelineClient pipeline = harness.Client.Pipeline(harness.PipelineNodeId);
            string resultId = await pipeline.RunInferenceAsync().ConfigureAwait(false);

            Assert.That(resultId, Is.EqualTo("result-42"));
        }

        [Test]
        public async Task StartContinuousDoesNotThrowOnGoodCall()
        {
            var harness = new VisionSessionHarness();
            harness.ConfigureVisionFolders();
            harness.AddPipeline();
            harness.ConfigureCall(StatusCodes.Good);

            VisionPipelineClient pipeline = harness.Client.Pipeline(harness.PipelineNodeId);

            await Assert.DoesNotThrowAsync(async () =>
                await pipeline.StartContinuousAsync().ConfigureAwait(false));
        }

        [Test]
        public async Task StopDoesNotThrowOnGoodCall()
        {
            var harness = new VisionSessionHarness();
            harness.ConfigureVisionFolders();
            harness.AddPipeline();
            harness.ConfigureCall(StatusCodes.Good);

            VisionPipelineClient pipeline = harness.Client.Pipeline(harness.PipelineNodeId);

            await Assert.DoesNotThrowAsync(async () =>
                await pipeline.StopAsync().ConfigureAwait(false));
        }

        [Test]
        public async Task EnumerateResultsYieldsInferenceResultsFromFolder()
        {
            var harness = new VisionSessionHarness();
            harness.ConfigureVisionFolders();
            harness.AddPipeline();
            harness.AddChild(harness.PipelineNodeId, Perception.BrowseNames.Results,
                harness.ResultsFolderId);
            harness.AddBrowse(harness.ResultsFolderId,
                [harness.Ref(harness.InferenceResultNodeId, "R1",
                    Perception.ObjectTypes.DetectionResultType)]);

            var entries = new List<VisionNodeEntry>();
            VisionPipelineClient pipeline = harness.Client.Pipeline(harness.PipelineNodeId);
            await foreach (VisionNodeEntry entry in pipeline.EnumerateResultsAsync())
            {
                entries.Add(entry);
            }

            Assert.That(entries.Count, Is.EqualTo(1));
            Assert.That(entries[0].NodeId, Is.EqualTo(harness.InferenceResultNodeId));
        }

        [Test]
        public async Task EnumerateResultsYieldsNothingWhenResultsFolderAbsent()
        {
            var harness = new VisionSessionHarness();
            harness.ConfigureVisionFolders();
            harness.AddPipeline();

            var entries = new List<VisionNodeEntry>();
            VisionPipelineClient pipeline = harness.Client.Pipeline(harness.PipelineNodeId);
            await foreach (VisionNodeEntry entry in pipeline.EnumerateResultsAsync())
            {
                entries.Add(entry);
            }

            Assert.That(entries.Count, Is.EqualTo(0));
        }

        [Test]
        public async Task OpenFeedbackReturnsNullWhenNoFeedbackObject()
        {
            var harness = new VisionSessionHarness();
            harness.ConfigureVisionFolders();
            harness.AddPipeline();

            VisionPipelineClient pipeline = harness.Client.Pipeline(harness.PipelineNodeId);
            VisionFeedbackClient? feedback = await pipeline.OpenFeedbackAsync()
                .ConfigureAwait(false);

            Assert.That(feedback, Is.Null);
        }

        [Test]
        public async Task OpenFeedbackReturnsClientWhenFeedbackObjectPresent()
        {
            var harness = new VisionSessionHarness();
            harness.ConfigureVisionFolders();
            harness.AddPipeline();
            harness.AddChild(harness.PipelineNodeId, Perception.BrowseNames.Feedback,
                harness.FeedbackNodeId);

            VisionPipelineClient pipeline = harness.Client.Pipeline(harness.PipelineNodeId);
            VisionFeedbackClient? feedback = await pipeline.OpenFeedbackAsync()
                .ConfigureAwait(false);

            Assert.That(feedback, Is.Not.Null);
            Assert.That(feedback!.FeedbackNodeId, Is.EqualTo(harness.FeedbackNodeId));
        }

        [Test]
        public void ConstructorRejectsNullPipelineNodeId()
        {
            var harness = new VisionSessionHarness();

            Assert.Throws<ArgumentException>(() =>
                harness.Client.Pipeline(NodeId.Null));
        }
    }

    /// <summary>
    /// Tests for <see cref="VisionFeedbackClient"/> pre-flight argument
    /// validation. Post-flight validation (server refusal) is covered by the
    /// dispatcher-level tests.
    /// </summary>
    [TestFixture]
    [Category("Vision")]
    public sealed class VisionFeedbackClientTests
    {
        [Test]
        public async Task SubmitDetectionsRejectsEmptyDetections()
        {
            VisionFeedbackClient feedback = await BuildFeedbackAsync().ConfigureAwait(false);

            // Part 9.5 pairs the array with the flag: an empty array without
            // SceneIsEmpty is a lost payload rather than an observation, so the
            // wrapper refuses it before the call leaves the client.
            ArgumentException? ex = await Assert.ThrowsAsync<ArgumentException>(async () =>
                await feedback.SubmitDetectionsAsync(
                    VisionFeedbackPurposeEnum.Overlay,
                    [],
                    null,
                    ByteString.Empty).ConfigureAwait(false));

            Assert.That(ex!.ParamName, Is.EqualTo("detections"));
        }

        [Test]
        public async Task SubmitDetectionsRejectsSceneIsEmptyWithDetectionsAttached()
        {
            VisionFeedbackClient feedback = await BuildFeedbackAsync().ConfigureAwait(false);

            ArgumentException? ex = await Assert.ThrowsAsync<ArgumentException>(async () =>
                await feedback.SubmitDetectionsAsync(
                    VisionFeedbackPurposeEnum.GroundTruthLabel,
                    new[] { new VisionDetectionDataType { ClassLabel = "Part" } }.ToArrayOf(),
                    null,
                    ByteString.Empty,
                    sceneIsEmpty: true).ConfigureAwait(false));

            Assert.That(ex!.ParamName, Is.EqualTo("detections"));
        }

        [Test]
        public async Task SubmitCorrectionRejectsRetractAllWithAReplacementAttached()
        {
            VisionFeedbackClient feedback = await BuildFeedbackAsync().ConfigureAwait(false);

            ArgumentException? ex = await Assert.ThrowsAsync<ArgumentException>(async () =>
                await feedback.SubmitCorrectionAsync(
                    "r-1",
                    VisionFeedbackPurposeEnum.GroundTruthLabel,
                    new[] { new VisionDetectionDataType { ClassLabel = "Part" } }.ToArrayOf(),
                    [],
                    default,
                    ByteString.Empty,
                    retractAll: true).ConfigureAwait(false));

            Assert.That(ex!.ParamName, Is.EqualTo("correctedDetections"));
        }

        [Test]
        public async Task SubmitInspectionResultRejectsEmptyResultId()
        {
            VisionFeedbackClient feedback = await BuildFeedbackAsync().ConfigureAwait(false);
            var characteristics = new List<VisionCharacteristicDataType> { new() }.ToArrayOf();

            ArgumentException? ex = await Assert.ThrowsAsync<ArgumentException>(async () =>
                await feedback.SubmitInspectionResultAsync(
                    string.Empty,
                    VisionResultEvaluationEnum.Ok,
                    characteristics).ConfigureAwait(false));

            Assert.That(ex!.ParamName, Is.EqualTo("resultId"));
        }

        [Test]
        public async Task SubmitInspectionResultRejectsEmptyCharacteristics()
        {
            VisionFeedbackClient feedback = await BuildFeedbackAsync().ConfigureAwait(false);

            ArgumentException? ex = await Assert.ThrowsAsync<ArgumentException>(async () =>
                await feedback.SubmitInspectionResultAsync(
                    "r-1",
                    VisionResultEvaluationEnum.Ok,
                    []).ConfigureAwait(false));

            Assert.That(ex!.ParamName, Is.EqualTo("characteristics"));
        }

        /// <summary>
        /// CTT-VIS-Feedback-16 response shape: a successful remote call returns a reconciliation NodeId.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public async Task SubmitInspectionResultRequiresAReconciliationNodeId(bool hasRecord)
        {
            var harness = new VisionSessionHarness();
            harness.ConfigureVisionFolders();
            harness.AddPipeline();
            harness.AddChild(harness.PipelineNodeId, Perception.BrowseNames.Feedback, harness.FeedbackNodeId);
            var record = new NodeId("reconciliation-17", harness.FeedbackNodeId.NamespaceIndex);
            harness.ConfigureCall(StatusCodes.Good, Variant.From(hasRecord ? record : NodeId.Null));
            VisionFeedbackClient? feedback = await harness.Client.Pipeline(harness.PipelineNodeId)
                .OpenFeedbackAsync().ConfigureAwait(false);
            ArrayOf<VisionCharacteristicDataType> observations =
                [new() { CharacteristicId = "fixture/12", Name = new LocalizedText("fr-CA", "Diametre") }];
            if (hasRecord)
            {
                Assert.That(await feedback!.SubmitInspectionResultAsync(
                    "result-1", VisionResultEvaluationEnum.Ok, observations).ConfigureAwait(false), Is.EqualTo(record));
            }
            else
            {
                ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                    await feedback!.SubmitInspectionResultAsync(
                        "result-1", VisionResultEvaluationEnum.Ok, observations).ConfigureAwait(false));
                Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadDecodingError));
            }
        }

        [Test]
        public async Task SubmitCorrectionRejectsEmptyResultId()
        {
            VisionFeedbackClient feedback = await BuildFeedbackAsync().ConfigureAwait(false);
            var detections = new List<VisionDetectionDataType> { new() }.ToArrayOf();

            ArgumentException? ex = await Assert.ThrowsAsync<ArgumentException>(async () =>
                await feedback.SubmitCorrectionAsync(
                    string.Empty,
                    VisionFeedbackPurposeEnum.GroundTruthLabel,
                    detections,
                    [],
                    LocalizedText.Null,
                    ByteString.Empty).ConfigureAwait(false));

            Assert.That(ex!.ParamName, Is.EqualTo("resultId"));
        }

        [Test]
        public async Task SubmitCorrectionRejectsBothDetectionsAndCharacteristicsSupplied()
        {
            VisionFeedbackClient feedback = await BuildFeedbackAsync().ConfigureAwait(false);
            var detections = new List<VisionDetectionDataType> { new() }.ToArrayOf();
            var characteristics = new List<VisionCharacteristicDataType> { new() }.ToArrayOf();

            await Assert.ThrowsAsync<ArgumentException>(async () =>
                await feedback.SubmitCorrectionAsync(
                    "r-1",
                    VisionFeedbackPurposeEnum.GroundTruthLabel,
                    detections,
                    characteristics,
                    LocalizedText.Null,
                    ByteString.Empty).ConfigureAwait(false));
        }

        [Test]
        public async Task SubmitCorrectionRejectsBothDetectionsAndCharacteristicsEmpty()
        {
            VisionFeedbackClient feedback = await BuildFeedbackAsync().ConfigureAwait(false);

            await Assert.ThrowsAsync<ArgumentException>(async () =>
                await feedback.SubmitCorrectionAsync(
                    "r-1",
                    VisionFeedbackPurposeEnum.GroundTruthLabel,
                    [],
                    [],
                    LocalizedText.Null,
                    ByteString.Empty).ConfigureAwait(false));
        }

        [Test]
        public async Task SubmitImageReferenceRejectsNullImage()
        {
            VisionFeedbackClient feedback = await BuildFeedbackAsync().ConfigureAwait(false);

            ArgumentNullException? ex = await Assert.ThrowsAsync<ArgumentNullException>(async () =>
                await feedback.SubmitImageReferenceAsync(
                    VisionFeedbackPurposeEnum.GroundTruthLabel,
                    null!,
                    "r-1").ConfigureAwait(false));

            Assert.That(ex!.ParamName, Is.EqualTo("image"));
        }

        [Test]
        public async Task SubmitDetectionsSuccessfulForwardsCallToServer()
        {
            var harness = new VisionSessionHarness();
            harness.ConfigureVisionFolders();
            harness.AddPipeline();
            harness.AddChild(harness.PipelineNodeId, Perception.BrowseNames.Feedback,
                harness.FeedbackNodeId);
            harness.ConfigureCall(StatusCodes.Good);

            VisionPipelineClient pipeline = harness.Client.Pipeline(harness.PipelineNodeId);
            VisionFeedbackClient? feedback = await pipeline.OpenFeedbackAsync()
                .ConfigureAwait(false);
            Assert.That(feedback, Is.Not.Null);
            var detections = new List<VisionDetectionDataType> { new() }.ToArrayOf();

            await Assert.DoesNotThrowAsync(async () =>
                await feedback!.SubmitDetectionsAsync(
                    VisionFeedbackPurposeEnum.Overlay,
                    detections,
                    null,
                    ByteString.Empty).ConfigureAwait(false));
        }

        private static async Task<VisionFeedbackClient> BuildFeedbackAsync()
        {
            var harness = new VisionSessionHarness();
            harness.ConfigureVisionFolders();
            harness.AddPipeline();
            harness.AddChild(harness.PipelineNodeId, Perception.BrowseNames.Feedback,
                harness.FeedbackNodeId);
            VisionPipelineClient pipeline = harness.Client.Pipeline(harness.PipelineNodeId);
            VisionFeedbackClient? feedback = await pipeline.OpenFeedbackAsync()
                .ConfigureAwait(false);
            return feedback!;
        }
    }
}
