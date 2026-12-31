// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server;
using Opc.Ua.Vision.Perception;
using Opc.Ua.Vision.Server;

namespace Opc.Ua.Vision.Tests
{
    /// <summary>
    /// Integration tests over the fluent Vision node builder. These
    /// exercise the builder methods against a real
    /// <see cref="VisionNodeManager"/> so the resulting nodes end up
    /// in the address space rather than in a mocked context.
    /// </summary>
    [TestFixture]
    [Category("Vision")]
    public sealed class VisionBuilderIntegrationTests
    {
        [Test]
        public async Task ConfiguredSensorWithoutQualifiedMediaDoesNotAdvertiseVisionFacets()
        {
            await using var fixture = new VisionServerFixture();
            await fixture.StartAsync().ConfigureAwait(false);
            await fixture.Manager.ConfigureVisionAsync(context =>
                context.Nodes.AddImageSensor("UnqualifiedCamera", sensor =>
                    sensor.WithSensorId("unqualified-camera")
                        .WithModality(VisionSensorModalityEnum.Area2D))).ConfigureAwait(false);

            Assert.That(fixture.Manager.ServerProfiles.Count, Is.Zero);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task MediaInstancesDoNotExposeTypeDeclarationPlaceholders(bool addEndpoints)
        {
            var fixture = new VisionServerFixture();
            await using (fixture.ConfigureAwait(false))
            {
                await fixture.StartAsync().ConfigureAwait(false);
                IVisionBuildContext context = fixture.CreateBuildContext();
                context.Nodes.AddImageSensor(
                    "FixtureCamera",
                    sensor =>
                    {
                        sensor.WithSensorId("fixture-camera")
                            .WithRealityKind(VisionRealityKindEnum.Simulated)
                            .UseMediaProvider(new Mock<IVisionMediaProvider>().Object);
                        if (addEndpoints)
                        {
                            sensor.AddClipEndpoint("FixtureClip", endpoint => endpoint.WithEndpointId("clip-1"))
                                .AddStreamEndpoint("FixtureStream", endpoint => endpoint.WithEndpointId("stream-1"));
                        }
                    });
                var camera = FindChild(fixture.Manager.Root.Sensors!, "FixtureCamera") as ImageSensorState;
                Assert.That(camera, Is.Not.Null);
                Assert.That(camera!.Media, Is.Not.Null);
                FolderState[] folders = [camera.Media!.ClipEndpoints!, camera.Media.StreamEndpoints!];
                foreach (FolderState folder in folders)
                {
                    Assert.That(folder, Is.Not.Null);
                    var references = new List<IReference>();
                    folder.GetReferences(context.Context, references, Opc.Ua.ReferenceTypeIds.HasComponent, false);
                    Assert.That(
                        references,
                        Is.Empty,
                        "An instance folder must not link back to the model's uninstantiated endpoint declarations.");
                    var children = new List<BaseInstanceState>();
                    folder.GetChildren(context.Context, children);
                    Assert.That(children, Has.Count.EqualTo(addEndpoints ? 1 : 0));
                    if (addEndpoints)
                    {
                        var endpoint = children[0] as MediaEndpointState;
                        Assert.That(endpoint, Is.Not.Null);
                        Assert.That(
                            endpoint!.EndpointId!.Value,
                            Is.EqualTo(folder == folders[0] ? "clip-1" : "stream-1"));
                    }
                }
            }
        }

        [Test]
        public async Task AddImageSensorExercisesEveryFluentEntryPoint()
        {
            await using var fixture = new VisionServerFixture();
            await fixture.StartAsync().ConfigureAwait(false);
            IVisionBuildContext context = fixture.CreateBuildContext();
            IVisionMediaProvider mediaProvider = new Mock<IVisionMediaProvider>().Object;
            VisionPose3DDataType extrinsic = CreatePose();
            VisionIntrinsicsDataType intrinsics = CreateIntrinsics();

            context.Nodes.AddImageSensor(
                "Camera1",
                sensor => sensor
                    .WithSensorId("SN-CAM-1")
                    .WithRealityKind(VisionRealityKindEnum.Physical)
                    .WithModality(VisionSensorModalityEnum.Area2D)
                    .WithManufacturer("Contoso")
                    .WithModel("ContosoCam 4K")
                    .WithSerialNumber("SN-42")
                    .WithDeviceUri("opc.tcp://cam-1")
                    .WithFrameId("cam1")
                    .WithResolution(1920, 1080)
                    .WithPixelFormat("Mono8")
                    .WithIntrinsics(intrinsics)
                    .WithOptics(
                        o => o
                            .WithFocalLength(0.008)
                            .WithAperture(1.4)
                            .WithWorkingDistance(0.5)
                            .WithMagnification(2.0)
                            .WithMountType("C-Mount")
                            .WithLensType("Fixed"))
                    .WithIllumination(
                        i => i
                            .WithLampType(VisionLampTypeEnum.Led)
                            .WithWavelength(525)
                            .WithRelativeIntensity(0.8)
                            .WithLightingMode(VisionLightingModeEnum.Continuous))
                    .AddIntrinsicCalibration(
                        "Intr",
                        calib => calib
                            .WithCalibrationId("intrinsic-1")
                            .WithIntrinsics(intrinsics)
                            .WithResidualError(0.25)
                            .WithMethod("Zhang"))
                    .AddExtrinsicCalibration(
                        "Extr",
                        calib => calib
                            .WithCalibrationId("extrinsic-1")
                            .WithMount(VisionCalibrationMountEnum.EyeToHand)
                            .WithFrames("world", "cam1")
                            .WithTransform(extrinsic)
                            .WithResidualError(0.1))
                    .AddStreamEndpoint(
                        "Rtsp",
                        ep => ep
                            .WithEndpointId("stream-1")
                            .WithEndpointUri("rtsp://cam-1/stream")
                            .WithProtocol(VisionStreamProtocolEnum.Rtsp)
                            .WithCodec(VisionVideoCodecEnum.H264)
                            .WithResolution(1920, 1080)
                            .WithFrameRate(30.0)
                            .WithBitrate(8_000_000)
                            .WithDefaultProfileName("main"))
                    .AddClipEndpoint(
                        "Snap",
                        ep => ep
                            .WithEndpointId("clip-1")
                            .WithEndpointUri("clip://cam-1/snap")
                            .WithClipFormat(VisionClipFormatEnum.Jpeg)
                            .WithQuality(90)
                            .WithResolution(1920, 1080)
                            .WithInlineDelivery(true, 1_048_576)
                            .WithDefaultProfileName("thumb"))
                    .UseMediaProvider(mediaProvider));

            Assert.That(fixture.Manager.Root.Sensors, Is.Not.Null);
            Assert.That(
                FindChild(fixture.Manager.Root.Sensors!, "Camera1"),
                Is.Not.Null,
                "Camera1 must be added to the sensors folder.");
        }

        [Test]
        public async Task AddDepth3DSensorAppliesDepthSpecificMembers()
        {
            await using var fixture = new VisionServerFixture();
            await fixture.StartAsync().ConfigureAwait(false);
            IVisionBuildContext context = fixture.CreateBuildContext();

            context.Nodes.AddDepth3DSensor(
                "Depth1",
                sensor => sensor
                    .WithSensorId("SN-DEP-1")
                    .WithModality(VisionSensorModalityEnum.Depth3D)
                    .WithRealityKind(VisionRealityKindEnum.Simulated)
                    .WithDepthRange(0.2, 5.0)
                    .WithDepthScale(0.001)
                    .WithBaseline(0.075));

            NodeState? added = FindChild(fixture.Manager.Root.Sensors!, "Depth1");
            Assert.That(added, Is.Not.Null);
        }

        [Test]
        public async Task AddSensorGenericFluentSurfaceCovered()
        {
            await using var fixture = new VisionServerFixture();
            await fixture.StartAsync().ConfigureAwait(false);
            IVisionBuildContext context = fixture.CreateBuildContext();

            context.Nodes.AddSensor(
                "Thermal1",
                sensor => sensor
                    .WithSensorId("SN-TH-1")
                    .WithModality(VisionSensorModalityEnum.Thermal)
                    .WithRealityKind(VisionRealityKindEnum.Hybrid)
                    .HasScenePrim(new NodeId("scene:cam1", 1))
                    .MountedOn(new NodeId("mount:cam1", 1)));

            Assert.That(
                FindChild(fixture.Manager.Root.Sensors!, "Thermal1"),
                Is.Not.Null);
        }

        [Test]
        public async Task AddFrameCreatesParentedFramesUsingRegistryLookup()
        {
            await using var fixture = new VisionServerFixture();
            await fixture.StartAsync().ConfigureAwait(false);
            IVisionBuildContext context = fixture.CreateBuildContext();
            VisionPose3DDataType worldPose = CreatePose();
            VisionPose3DDataType camPose = CreatePose();

            context.Nodes
                .AddFrame(
                    "World",
                    f => f
                        .WithFrameId("world")
                        .WithRole(VisionFrameRoleEnum.World)
                        .WithTransform(worldPose))
                .AddFrame(
                    "Cam1",
                    f => f
                        .WithFrameId("cam1")
                        .WithRole(VisionFrameRoleEnum.Camera)
                        .WithParent("world")
                        .WithTransform(camPose));

            Assert.That(fixture.Manager.Root.Frames, Is.Not.Null);
            Assert.That(
                FindChild(fixture.Manager.Root.Frames!, "World"),
                Is.Not.Null);
            Assert.That(
                FindChild(fixture.Manager.Root.Frames!, "Cam1"),
                Is.Not.Null);
        }

        [Test]
        public async Task AddFrameAcceptsExplicitParentNodeId()
        {
            await using var fixture = new VisionServerFixture();
            await fixture.StartAsync().ConfigureAwait(false);
            IVisionBuildContext context = fixture.CreateBuildContext();

            context.Nodes.AddFrame(
                "World",
                f => f
                    .WithFrameId("world")
                    .WithRole(VisionFrameRoleEnum.World)
                    .WithTransform(CreatePose()));

            NodeState worldNode = FindChild(fixture.Manager.Root.Frames!, "World")!;
            context.Nodes.AddFrame(
                "Tool0",
                f => f
                    .WithFrameId("tool0")
                    .WithRole(VisionFrameRoleEnum.Tool)
                    .WithParent(worldNode.NodeId)
                    .WithTransform(CreatePose()));

            Assert.That(
                FindChild(fixture.Manager.Root.Frames!, "Tool0"),
                Is.Not.Null);
        }

        [Test]
        public async Task AddFrameWithEmptyFrameIdThrowsBadConfigurationError()
        {
            await using var fixture = new VisionServerFixture();
            await fixture.StartAsync().ConfigureAwait(false);
            IVisionBuildContext context = fixture.CreateBuildContext();

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () =>
                    context.Nodes.AddFrame(
                        "Nameless",
                        f => f
                            .WithRole(VisionFrameRoleEnum.World)))!;
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadConfigurationError));
        }

        [Test]
        public async Task AddPipelineExercisesEveryPipelineFluentEntryPoint()
        {
            await using var fixture = new VisionServerFixture();
            await fixture.StartAsync().ConfigureAwait(false);
            IVisionBuildContext context = fixture.CreateBuildContext();
            IVisionInferenceProvider inferenceProvider = new Mock<IVisionInferenceProvider>().Object;
            IVisionFeedbackSink feedbackSink = new Mock<IVisionFeedbackSink>().Object;

            context.Nodes.AddImageSensor(
                "Cam1",
                s => s
                    .WithSensorId("SN-CAM")
                    .WithModality(VisionSensorModalityEnum.Area2D));

            NodeState sensorNode = FindChild(fixture.Manager.Root.Sensors!, "Cam1")!;

            context.Nodes.AddPipeline(
                "Pipe1",
                p => p
                    .WithPipelineId("pipeline-1")
                    .WithSensor(sensorNode.NodeId)
                    .WithDeployment(new NodeId("deployment:pipeline-1", 1))
                    .ProducedBy(new NodeId("producer:workcell1", 1))
                    .UseInferenceProvider(inferenceProvider, onServer: true)
                    .UseFeedbackSink(feedbackSink));

            Assert.That(fixture.Manager.Root.Pipelines, Is.Not.Null);
            var pipeline = (InferencePipelineState)FindChild(fixture.Manager.Root.Pipelines!, "Pipe1")!;
            IServerInternal server = fixture.Server.CurrentInstance;
            uint advertisedLimit = server.ServerObject.ServerCapabilities!.MaxByteStringLength!.Value;
            uint encodingLimit = (uint)server.MessageContext.MaxByteStringLength;
            Assert.That(pipeline.Feedback?.MaxInlineFeedbackImageSize?.Value,
                Is.EqualTo(Math.Min(advertisedLimit, encodingLimit)));
        }

        [Test]
        public async Task OffServerProviderBindingDoesNotByItselfClaimInference()
        {
            await using var fixture = new VisionServerFixture();
            await fixture.StartAsync().ConfigureAwait(false);
            IVisionBuildContext context = fixture.CreateBuildContext();
            IVisionInferenceProvider inferenceProvider = new Mock<IVisionInferenceProvider>().Object;

            context.Nodes.AddPipeline(
                "Off",
                p => p
                    .WithPipelineId("off-server")
                    .UseInferenceProvider(inferenceProvider, onServer: false));

            Assert.That(
                FindChild(fixture.Manager.Root.Pipelines!, "Off"),
                Is.Not.Null);
            Assert.That(((VisionBuildContext)context).Registry.Pipelines["Off"].IsOnServer, Is.False);
            Assert.That(fixture.Manager.ServerProfiles.Count, Is.Zero);
        }

        [Test]
        public async Task AddImageSensorRejectsEmptyBrowseName()
        {
            await using var fixture = new VisionServerFixture();
            await fixture.StartAsync().ConfigureAwait(false);
            IVisionBuildContext context = fixture.CreateBuildContext();

            Assert.Throws<ArgumentException>(
                () =>
                    context.Nodes.AddImageSensor(string.Empty, _ => { }));
        }

        [Test]
        public async Task AddImageSensorRejectsNullConfigureDelegate()
        {
            await using var fixture = new VisionServerFixture();
            await fixture.StartAsync().ConfigureAwait(false);
            IVisionBuildContext context = fixture.CreateBuildContext();

            Assert.Throws<ArgumentNullException>(
                () =>
                    context.Nodes.AddImageSensor("Cam1", null!));
        }

        [Test]
        public async Task AddDepth3DSensorRejectsEmptyBrowseName()
        {
            await using var fixture = new VisionServerFixture();
            await fixture.StartAsync().ConfigureAwait(false);
            IVisionBuildContext context = fixture.CreateBuildContext();

            Assert.Throws<ArgumentException>(
                () =>
                    context.Nodes.AddDepth3DSensor(string.Empty, _ => { }));
        }

        [Test]
        public async Task AddDepth3DSensorRejectsNullConfigureDelegate()
        {
            await using var fixture = new VisionServerFixture();
            await fixture.StartAsync().ConfigureAwait(false);
            IVisionBuildContext context = fixture.CreateBuildContext();

            Assert.Throws<ArgumentNullException>(
                () =>
                    context.Nodes.AddDepth3DSensor("D1", null!));
        }

        [Test]
        public async Task AddSensorRejectsEmptyBrowseName()
        {
            await using var fixture = new VisionServerFixture();
            await fixture.StartAsync().ConfigureAwait(false);
            IVisionBuildContext context = fixture.CreateBuildContext();

            Assert.Throws<ArgumentException>(
                () =>
                    context.Nodes.AddSensor(string.Empty, _ => { }));
        }

        [Test]
        public async Task AddSensorRejectsNullConfigureDelegate()
        {
            await using var fixture = new VisionServerFixture();
            await fixture.StartAsync().ConfigureAwait(false);
            IVisionBuildContext context = fixture.CreateBuildContext();

            Assert.Throws<ArgumentNullException>(
                () =>
                    context.Nodes.AddSensor("S1", null!));
        }

        [Test]
        public async Task AddFrameRejectsEmptyBrowseName()
        {
            await using var fixture = new VisionServerFixture();
            await fixture.StartAsync().ConfigureAwait(false);
            IVisionBuildContext context = fixture.CreateBuildContext();

            Assert.Throws<ArgumentException>(
                () =>
                    context.Nodes.AddFrame(string.Empty, _ => { }));
        }

        [Test]
        public async Task AddFrameRejectsNullConfigureDelegate()
        {
            await using var fixture = new VisionServerFixture();
            await fixture.StartAsync().ConfigureAwait(false);
            IVisionBuildContext context = fixture.CreateBuildContext();

            Assert.Throws<ArgumentNullException>(
                () =>
                    context.Nodes.AddFrame("F1", null!));
        }

        [Test]
        public async Task AddPipelineRejectsEmptyBrowseName()
        {
            await using var fixture = new VisionServerFixture();
            await fixture.StartAsync().ConfigureAwait(false);
            IVisionBuildContext context = fixture.CreateBuildContext();

            Assert.Throws<ArgumentException>(
                () =>
                    context.Nodes.AddPipeline(string.Empty, _ => { }));
        }

        [Test]
        public async Task AddPipelineRejectsNullConfigureDelegate()
        {
            await using var fixture = new VisionServerFixture();
            await fixture.StartAsync().ConfigureAwait(false);
            IVisionBuildContext context = fixture.CreateBuildContext();

            Assert.Throws<ArgumentNullException>(
                () =>
                    context.Nodes.AddPipeline("P1", null!));
        }

        [Test]
        public async Task WithOpticsRejectsNullConfigureDelegate()
        {
            await using var fixture = new VisionServerFixture();
            await fixture.StartAsync().ConfigureAwait(false);
            IVisionBuildContext context = fixture.CreateBuildContext();

            Assert.Throws<ArgumentNullException>(
                () =>
                    context.Nodes.AddSensor("S1", s => s.WithOptics(null!)));
        }

        [Test]
        public async Task WithIlluminationRejectsNullConfigureDelegate()
        {
            await using var fixture = new VisionServerFixture();
            await fixture.StartAsync().ConfigureAwait(false);
            IVisionBuildContext context = fixture.CreateBuildContext();

            Assert.Throws<ArgumentNullException>(
                () =>
                    context.Nodes.AddSensor("S1", s => s.WithIllumination(null!)));
        }

        [Test]
        public async Task UseMediaProviderRejectsNullProvider()
        {
            await using var fixture = new VisionServerFixture();
            await fixture.StartAsync().ConfigureAwait(false);
            IVisionBuildContext context = fixture.CreateBuildContext();

            Assert.Throws<ArgumentNullException>(
                () =>
                    context.Nodes.AddSensor("S1", s => s.UseMediaProvider(null!)));
        }

        [Test]
        public async Task AddIntrinsicCalibrationRejectsEmptyBrowseName()
        {
            await using var fixture = new VisionServerFixture();
            await fixture.StartAsync().ConfigureAwait(false);
            IVisionBuildContext context = fixture.CreateBuildContext();

            Assert.Throws<ArgumentException>(
                () =>
                    context.Nodes.AddSensor(
                        "S1",
                        s =>
                            s.AddIntrinsicCalibration(string.Empty, _ => { })));
        }

        [Test]
        public async Task AddExtrinsicCalibrationRejectsEmptyBrowseName()
        {
            await using var fixture = new VisionServerFixture();
            await fixture.StartAsync().ConfigureAwait(false);
            IVisionBuildContext context = fixture.CreateBuildContext();

            Assert.Throws<ArgumentException>(
                () =>
                    context.Nodes.AddSensor(
                        "S1",
                        s =>
                            s.AddExtrinsicCalibration(string.Empty, _ => { })));
        }

        [Test]
        public async Task AddStreamEndpointRejectsEmptyBrowseName()
        {
            await using var fixture = new VisionServerFixture();
            await fixture.StartAsync().ConfigureAwait(false);
            IVisionBuildContext context = fixture.CreateBuildContext();

            Assert.Throws<ArgumentException>(
                () =>
                    context.Nodes.AddSensor(
                        "S1",
                        s =>
                            s.AddStreamEndpoint(string.Empty, _ => { })));
        }

        [Test]
        public async Task AddClipEndpointRejectsEmptyBrowseName()
        {
            await using var fixture = new VisionServerFixture();
            await fixture.StartAsync().ConfigureAwait(false);
            IVisionBuildContext context = fixture.CreateBuildContext();

            Assert.Throws<ArgumentException>(
                () =>
                    context.Nodes.AddSensor(
                        "S1",
                        s =>
                            s.AddClipEndpoint(string.Empty, _ => { })));
        }

        [Test]
        public async Task WithTransformRejectsNullTransform()
        {
            await using var fixture = new VisionServerFixture();
            await fixture.StartAsync().ConfigureAwait(false);
            IVisionBuildContext context = fixture.CreateBuildContext();

            Assert.Throws<ArgumentNullException>(
                () =>
                    context.Nodes.AddFrame(
                        "F1",
                        f => f
                            .WithFrameId("f1")
                            .WithTransform(null!)));
        }

        [Test]
        public async Task AddStreamEndpointWithMjpegAddsCorrectFacet()
        {
            await using var fixture = new VisionServerFixture();
            await fixture.StartAsync().ConfigureAwait(false);
            IVisionBuildContext context = fixture.CreateBuildContext();

            context.Nodes.AddSensor(
                "Cam1",
                s => s
                    .WithSensorId("SN-CAM")
                    .WithModality(VisionSensorModalityEnum.Area2D)
                    .AddStreamEndpoint(
                        "Mjpeg",
                        ep => ep
                            .WithEndpointId("mjpeg-1")
                            .WithEndpointUri("http://cam-1/mjpeg")
                            .WithProtocol(VisionStreamProtocolEnum.Mjpeg)
                            .WithCodec(VisionVideoCodecEnum.Mjpeg)));

            Assert.That(
                FindChild(fixture.Manager.Root.Sensors!, "Cam1"),
                Is.Not.Null);
        }

        [TestCase(true, false)]
        [TestCase(false, false)]
        [TestCase(true, true)]
        public async Task InlineClipMembersReportTheirInitialAvailabilityTogether(bool enabled, bool exceedServerCap)
        {
            await using var fixture = new VisionServerFixture();
            await fixture.StartAsync().ConfigureAwait(false);
            IVisionBuildContext context = fixture.CreateBuildContext();
            uint advertisedLimit = fixture.Server.CurrentInstance.ServerObject.ServerCapabilities!
                .MaxByteStringLength!.Value;
            Assert.That(advertisedLimit, Is.GreaterThanOrEqualTo(4096u));
            uint requestedLimit = exceedServerCap ? advertisedLimit + 1u : enabled ? 4096u : 0u;

            context.Nodes.AddSensor(
                "Cam1",
                s => s
                    .WithSensorId("SN-CAM")
                    .WithModality(VisionSensorModalityEnum.Area2D)
                    .AddClipEndpoint(
                        "Snap",
                        ep => ep
                            .WithEndpointId("snap-1")
                            .WithClipFormat(VisionClipFormatEnum.Png)
                            .WithInlineDelivery(enabled, requestedLimit)
                            .WithDefaultProfileName("noinline")));

            var camera = (VisionSensorState)FindChild(fixture.Manager.Root.Sensors!, "Cam1")!;
            var clip = (ClipEndpointState)FindChild(camera.Media!.ClipEndpoints!, "Snap")!;
            StatusCode status = enabled ? StatusCodes.BadNoDataAvailable : StatusCodes.BadNotSupported;
            Assert.Multiple(() =>
            {
                Assert.That(clip.InlineDeliveryEnabled!.Value, Is.EqualTo(enabled));
                Assert.That(clip.MaxInlineClipSize!.Value, Is.EqualTo(Math.Min(requestedLimit, advertisedLimit)));
                Assert.That(clip.LatestClip!.StatusCode, Is.EqualTo(status));
                Assert.That(clip.LatestClipMetadata!.StatusCode, Is.EqualTo(StatusCodes.BadNoDataAvailable));
                Assert.That(clip.LatestClipEnvelope?.StatusCode, Is.EqualTo(status));
                Assert.That(clip.LatestClip.OmitValueOnResponseOverflow, Is.True);
                Assert.That(clip.LatestClipEnvelope!.OmitValueOnResponseOverflow, Is.True);
                Assert.That(clip.LatestClipMetadata.OmitValueOnResponseOverflow, Is.False);
            });
        }

        [Test]
        public async Task AddImageSensorHasScenePrimAndMountedOnAreCovered()
        {
            await using var fixture = new VisionServerFixture();
            await fixture.StartAsync().ConfigureAwait(false);
            IVisionBuildContext context = fixture.CreateBuildContext();

            context.Nodes.AddImageSensor(
                "Cam1",
                s => s
                    .WithSensorId("SN-CAM")
                    .WithModality(VisionSensorModalityEnum.Area2D)
                    .HasScenePrim(new NodeId("scene:prim1", 1))
                    .MountedOn(new NodeId("mount:cam1", 1)));

            Assert.That(
                FindChild(fixture.Manager.Root.Sensors!, "Cam1"),
                Is.Not.Null);
        }

        [Test]
        public async Task AddImageSensorIgnoresNullScenePrimAndMount()
        {
            await using var fixture = new VisionServerFixture();
            await fixture.StartAsync().ConfigureAwait(false);
            IVisionBuildContext context = fixture.CreateBuildContext();

            context.Nodes.AddImageSensor(
                "Cam1",
                s => s
                    .WithSensorId("SN-CAM")
                    .HasScenePrim(NodeId.Null)
                    .MountedOn(NodeId.Null));

            Assert.That(
                FindChild(fixture.Manager.Root.Sensors!, "Cam1"),
                Is.Not.Null);
        }

        [Test]
        public async Task MandatoryPropertiesTheConfigurationLeavesUnsetHaveAValue()
        {
            await using var fixture = new VisionServerFixture();
            await fixture.StartAsync().ConfigureAwait(false);
            IVisionBuildContext context = fixture.CreateBuildContext();

            context.Nodes
                .AddFrame("Frame1", f => f.WithFrameId("frame1"))
                .AddImageSensor(
                    "Cam1",
                    s => s
                        .WithSensorId("SN-CAM")
                        .AddIntrinsicCalibration("Intr", _ => { })
                        .AddExtrinsicCalibration("Extr", _ => { })
                        .AddStreamEndpoint("Stream", _ => { })
                        .AddClipEndpoint("Clip", _ => { }))
                .AddPipeline("Pipe1", _ => { });

            var frame = (CoordinateFrameState)FindChild(fixture.Manager.Root.Frames!, "Frame1")!;
            var camera = (ImageSensorState)FindChild(fixture.Manager.Root.Sensors!, "Cam1")!;
            var intrinsic = (IntrinsicCalibrationState)FindChild(camera.Calibrations!, "Intr")!;
            var extrinsic = (ExtrinsicCalibrationState)FindChild(camera.Calibrations!, "Extr")!;
            var stream = (StreamEndpointState)FindChild(camera.Media!.StreamEndpoints!, "Stream")!;
            var clip = (ClipEndpointState)FindChild(camera.Media!.ClipEndpoints!, "Clip")!;
            var pipeline = (InferencePipelineState)FindChild(fixture.Manager.Root.Pipelines!, "Pipe1")!;
            BaseVariableState[] published =
            [
                frame.Role!,
                camera.RealityKind!,
                camera.Modality!,
                intrinsic.PerformedAt!,
                intrinsic.Valid!,
                extrinsic.PerformedAt!,
                extrinsic.Valid!,
                extrinsic.SourceFrame!,
                extrinsic.TargetFrame!,
                stream.State!,
                stream.Authentication!,
                stream.SecureTransport!,
                clip.State!,
                clip.Authentication!,
                clip.SecureTransport!,
                pipeline.State!,
                pipeline.Sensor!,
                pipeline.Deployment!
            ];

            Assert.Multiple(() =>
            {
                foreach (BaseVariableState variable in published)
                {
                    Assert.That(variable.WrappedValue.IsNull, Is.False, variable.BrowseName.Name);
                }
                Assert.That(frame.Role!.Value, Is.EqualTo(VisionFrameRoleEnum.Other));
                Assert.That(camera.RealityKind!.Value, Is.EqualTo(VisionRealityKindEnum.Physical));
                Assert.That(camera.Modality!.Value, Is.EqualTo(VisionSensorModalityEnum.Area2D));
                Assert.That(intrinsic.PerformedAt!.Value, Is.EqualTo(DateTimeUtc.MinValue));
                Assert.That(intrinsic.Valid!.Value, Is.True);
                Assert.That(extrinsic.Valid!.Value, Is.True);
                Assert.That(extrinsic.SourceFrame!.Value, Is.EqualTo(NodeId.Null));
                Assert.That(stream.State!.Value, Is.EqualTo(VisionEndpointStateEnum.Inactive));
                Assert.That(clip.Authentication!.Value, Is.EqualTo(VisionEndpointAuthenticationEnum.None));
                Assert.That(pipeline.State!.Value, Is.EqualTo(VisionEndpointStateEnum.Inactive));
                Assert.That(pipeline.Deployment!.Value, Is.EqualTo(NodeId.Null));
            });
        }

        [Test]
        public async Task BuildContextExposesVisionAndInstanceNamespaceIndexes()
        {
            await using var fixture = new VisionServerFixture();
            await fixture.StartAsync().ConfigureAwait(false);
            IVisionBuildContext context = fixture.CreateBuildContext();

            Assert.Multiple(
                () =>
                {
                    Assert.That(context.VisionNamespaceIndex, Is.GreaterThan((ushort)0));
                    Assert.That(context.InstanceNamespaceIndex, Is.GreaterThan((ushort)0));
                    Assert.That(context.Manager, Is.SameAs(fixture.Manager));
                    Assert.That(context.Root, Is.SameAs(fixture.Manager.Root));
                    Assert.That(context.Context, Is.Not.Null);
                    Assert.That(context.CancellationToken, Is.EqualTo(CancellationToken.None));
                });
        }

        [Test]
        public async Task GetRequiredServiceThrowsWhenNoServiceProviderConfigured()
        {
            await using var fixture = new VisionServerFixture();
            await fixture.StartAsync().ConfigureAwait(false);
            IVisionBuildContext context = fixture.CreateBuildContext();

            Assert.Throws<InvalidOperationException>(
                () =>
                    context.GetRequiredService<IVisionMediaProvider>());
        }

        private static VisionPose3DDataType CreatePose()
        {
            return new VisionPose3DDataType
            {
                FrameId = "world",
                Position = new[] { 0.0, 0.0, 0.0 },
                Orientation = new[] { 0.0, 0.0, 0.0, 1.0 },
                Covariance = []
            };
        }

        private static VisionIntrinsicsDataType CreateIntrinsics()
        {
            return new VisionIntrinsicsDataType
            {
                Fx = 1400.0,
                Fy = 1400.0,
                Cx = 960.0,
                Cy = 540.0,
                Skew = 0.0
            };
        }

        private static NodeState? FindChild(NodeState parent, string browseName)
        {
            var children = new System.Collections.Generic.List<BaseInstanceState>();
            parent.GetChildren(null!, children);
            for (int ii = 0; ii < children.Count; ii++)
            {
                if (children[ii].BrowseName.Name == browseName)
                {
                    return children[ii];
                }
            }
            return null;
        }
    }
}
