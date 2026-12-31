// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Vision.Perception;
using Opc.Ua.Vision.Server;
using static Opc.Ua.Vision.Tests.VisionSignedWireFixture;

namespace Opc.Ua.Vision.Tests
{
    /// <summary>
    /// Verifies the configured Vision pose publication boundary on a signed session.
    /// </summary>
    [TestFixture]
    [Category("Vision")]
    [Category("Integration")]
    [NonParallelizable]
    public sealed class VisionPosePublicationWireTests
    {
        [TestCase(false, "nonunit")]
        [TestCase(true, "nonunit")]
        [TestCase(false, "outside-tolerance")]
        [TestCase(true, "outside-tolerance")]
        [TestCase(false, "nonfinite")]
        [TestCase(true, "nonfinite")]
        [TestCase(false, "short-orientation")]
        [TestCase(true, "short-orientation")]
        [TestCase(false, "short-covariance")]
        [TestCase(true, "short-covariance")]
        [TestCase(false, "long-covariance")]
        [TestCase(true, "long-covariance")]
        public Task MalformedPoseIsRefusedBeforeFrameOrSensorPublication(bool extrinsic, string fault)
        {
            return WithSessionAsync(ConfigureFixture, async (session, nodes, ct) =>
            {
                var invalid = VisionCoordinateFrameMath.Identity("parent");
                switch (fault)
                {
                    case "nonunit":
                        invalid.Orientation = [0, 0, 0, 2];
                        break;
                    case "outside-tolerance":
                        invalid.Orientation = [0, 0, 0, 1.000002];
                        break;
                    case "nonfinite":
                        invalid.Orientation = [0, double.NaN, 0, 1];
                        break;
                    case "short-orientation":
                        invalid.Orientation = [0, 0, 1];
                        break;
                    case "short-covariance":
                        invalid.Covariance = new double[35];
                        break;
                    case "long-covariance":
                        invalid.Covariance = new double[37];
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(fault));
                }

                ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                    await nodes.Manager.ConfigureVisionAsync(context =>
                        AddPose(context, extrinsic, invalid), ct).ConfigureAwait(false)).ConfigureAwait(false);
                Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadConfigurationError));

                var browser = new Browser(session)
                {
                    BrowseDirection = BrowseDirection.Forward,
                    ReferenceTypeId = Opc.Ua.ReferenceTypeIds.Organizes,
                    ContinueUntilDone = true
                };
                NodeId folder = extrinsic ? nodes.Sensors : nodes.Frames;
                ArrayOf<ReferenceDescription> children = await browser.BrowseAsync(folder, ct).ConfigureAwait(false);
                Assert.That(children.ToArray()!.Select(child => child.BrowseName.Name),
                    Does.Not.Contain("PublishedPose"));
            });
        }

        [TestCase(false, true)]
        [TestCase(true, true)]
        [TestCase(false, false)]
        [TestCase(true, false)]
        public Task SignedPoseKeepsAdmittedValuesAfterCallerMutatesBuffers(bool extrinsic, bool hasCovariance)
        {
            return WithSessionAsync(ConfigureFixture, async (session, nodes, ct) =>
            {
                double[] position = [0.125, -0.5, 0.75];
                double orientationY = hasCovariance ? 0.6 : 0.6000003;
                double orientationW = hasCovariance ? 0.8 : 0.8000004;
                double[] orientation = [0, orientationY, 0, orientationW];
                double[] covariance = hasCovariance ? new double[36] : [];
                if (hasCovariance)
                {
                    for (int ii = 0; ii < 6; ii++)
                    {
                        covariance[ii * 7] = ii + 1;
                    }
                    covariance[3] = 0.25;
                    covariance[18] = 0.25;
                }
                var authored = new VisionPose3DDataType
                {
                    FrameId = "parent",
                    Position = position,
                    Orientation = orientation,
                    Covariance = covariance
                };
                NodeId owner = NodeId.Null;
                await nodes.Manager.ConfigureVisionAsync(context => owner = AddPose(context, extrinsic, authored), ct)
                    .ConfigureAwait(false);

                position[0] = 9;
                orientation[1] = 1;
                if (hasCovariance)
                {
                    covariance[3] = 99;
                }

                VisionPose3DDataType read = await ReadPoseAsync(session, owner, ct).ConfigureAwait(false);
                Assert.Multiple(() =>
                {
                    Assert.That(read.FrameId, Is.EqualTo("parent"));
                    Assert.That(read.Position.ToArray(), Is.EqualTo(new[] { 0.125, -0.5, 0.75 }));
                    Assert.That(read.Orientation.ToArray(), Is.EqualTo(new[] { 0, orientationY, 0, orientationW }));
                    Assert.That(read.Covariance.Count, Is.EqualTo(hasCovariance ? 36 : 0));
                    if (hasCovariance)
                    {
                        Assert.That(read.Covariance[3], Is.EqualTo(0.25));
                        Assert.That(read.Covariance[18], Is.EqualTo(0.25));
                    }
                });
            });
        }

        private static ConfiguredServer ConfigureFixture(IVisionBuildContext context)
        {
            context.Nodes
                .AddFrame("Parent", frame => frame.WithFrameId("parent").WithRole(VisionFrameRoleEnum.World))
                .AddFrame("Source", frame => frame.WithFrameId("source").WithParent("parent"));
            return new ConfiguredServer(
                (VisionNodeManager)context.Manager, context.Root.Frames!.NodeId, context.Root.Sensors!.NodeId);
        }

        private static NodeId AddPose(IVisionBuildContext context, bool extrinsic, VisionPose3DDataType pose)
        {
            if (!extrinsic)
            {
                context.Nodes.AddFrame("PublishedPose", frame => frame.WithFrameId("child").WithParent("parent")
                    .WithTransform(pose));
                return ChildId(context.Root.Frames!, "PublishedPose", context.Context);
            }

            context.Nodes.AddImageSensor("PublishedPose", sensor => sensor.WithSensorId("pose-camera")
                .AddExtrinsicCalibration("Calibration", calibration => calibration.WithCalibrationId("extrinsic")
                    .WithMount(VisionCalibrationMountEnum.EyeInHand).WithFrames("source", "parent")
                    .WithTransform(pose)));
            var sensors = new List<BaseInstanceState>();
            context.Root.Sensors!.GetChildren(context.Context, sensors);
            ImageSensorState camera = sensors.OfType<ImageSensorState>()
                .Single(sensor => sensor.BrowseName.Name == "PublishedPose");
            return ChildId(camera.Calibrations!, "Calibration", context.Context);
        }

        private static async Task<VisionPose3DDataType> ReadPoseAsync(
            ManagedSession session, NodeId owner, CancellationToken ct)
        {
            var browser = new Browser(session)
            {
                BrowseDirection = BrowseDirection.Forward,
                ReferenceTypeId = Opc.Ua.ReferenceTypeIds.HasComponent,
                ContinueUntilDone = true
            };
            ArrayOf<ReferenceDescription> children = await browser.BrowseAsync(owner, ct).ConfigureAwait(false);
            var name = new QualifiedName("Transform", VisionNamespaceIndex(session));
            ReferenceDescription transform = children.ToArray()!.Single(reference => reference.BrowseName == name);
            var transformId = ExpandedNodeId.ToNodeId(transform.NodeId, session.NamespaceUris);
            DataValue value = await session.ReadValueAsync(transformId, ct).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(value.StatusCode), Is.True);
            Assert.That(value.WrappedValue.TryGetStructure<VisionPose3DDataType>(out VisionPose3DDataType? pose),
                Is.True);
            return pose!;
        }

        private sealed record ConfiguredServer(VisionNodeManager Manager, NodeId Frames, NodeId Sensors);
    }
}
