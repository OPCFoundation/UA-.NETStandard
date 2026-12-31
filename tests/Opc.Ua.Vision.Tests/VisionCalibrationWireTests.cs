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
    /// Verifies configured calibration membership and validity on a signed Vision session.
    /// </summary>
    [TestFixture]
    [Category("Vision")]
    [Category("Integration")]
    [NonParallelizable]
    public sealed class VisionCalibrationWireTests
    {
        [TestCase(true)]
        [TestCase(false)]
        public Task DuplicateCurrentCalibrationIsRefusedWithoutPublishingTheSensor(bool intrinsic)
        {
            return WithSessionAsync(context => new ConfiguredServer(
                (VisionNodeManager)context.Manager, context.Root.Sensors!.NodeId), async (session, nodes, ct) =>
            {
                var browser = new Browser(session)
                {
                    BrowseDirection = BrowseDirection.Forward,
                    ReferenceTypeId = ReferenceTypeIds.Organizes,
                    ContinueUntilDone = true
                };
                Assert.That((await browser.BrowseAsync(nodes.Sensors, ct).ConfigureAwait(false)).Count, Is.Zero);

                ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                    await nodes.Manager.ConfigureVisionAsync(context =>
                        context.Nodes.AddImageSensor("Rejected", sensor =>
                        {
                            sensor.WithSensorId("rejected");
                            if (intrinsic)
                            {
                                sensor.AddIntrinsicCalibration("First",
                                        calibration => calibration.WithCalibrationId("1"))
                                    .AddIntrinsicCalibration("Second",
                                        calibration => calibration.WithCalibrationId("2"));
                            }
                            else
                            {
                                sensor.AddExtrinsicCalibration("First",
                                        calibration => calibration.WithCalibrationId("1"))
                                    .AddExtrinsicCalibration("Second",
                                        calibration => calibration.WithCalibrationId("2"));
                            }
                        }), ct).ConfigureAwait(false));

                Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadConfigurationError));
                Assert.That((await browser.BrowseAsync(nodes.Sensors, ct).ConfigureAwait(false)).Count, Is.Zero);
            });
        }

        [Test]
        public Task SignedCalibrationsPreserveOneCurrentEntryPerBranch()
        {
            return WithSessionAsync(ConfigureCalibrations, async (session, nodes, ct) =>
            {
                ushort vision = VisionNamespaceIndex(session);
                var browser = new Browser(session)
                {
                    BrowseDirection = BrowseDirection.Forward,
                    ReferenceTypeId = Opc.Ua.ReferenceTypeIds.Organizes,
                    ContinueUntilDone = true
                };
                ArrayOf<ReferenceDescription> sensors = await browser.BrowseAsync(nodes.Sensors, ct)
                    .ConfigureAwait(false);
                Assert.That(sensors.Count, Is.EqualTo(1));
                var sensorId = ExpandedNodeId.ToNodeId(sensors[0].NodeId, session.NamespaceUris);
                Assert.That(sensorId, Is.EqualTo(nodes.Sensor));

                browser.ReferenceTypeId = new NodeId(47u, vision);
                ArrayOf<ReferenceDescription> calibrations = await browser.BrowseAsync(sensorId, ct)
                    .ConfigureAwait(false);
                Assert.That(calibrations.Count, Is.EqualTo(4));

                var expected = new Dictionary<string, ExpectedCalibration>(StringComparer.Ordinal)
                {
                    ["intrinsic-current"] = new(123u, true, 640u),
                    ["intrinsic-prior"] = new(123u, false, 320u),
                    ["extrinsic-current"] = new(125u, true, 0u),
                    ["extrinsic-prior"] = new(125u, false, 0u)
                };
                var currentBranches = new List<NodeId>();
                for (int ii = 0; ii < calibrations.Count; ii++)
                {
                    ReferenceDescription calibration = calibrations[ii];
                    var calibrationId = ExpandedNodeId.ToNodeId(calibration.NodeId, session.NamespaceUris);
                    var typeDefinition = ExpandedNodeId.ToNodeId(calibration.TypeDefinition, session.NamespaceUris);
                    NodeId branch = await FindCalibrationBranchAsync(session, typeDefinition, vision, ct)
                        .ConfigureAwait(false);
                    bool intrinsic = branch == new NodeId(123u, vision);
                    string[] members = intrinsic
                        ? ["CalibrationId", "PerformedAt", "Valid", "Intrinsics"]
                        : ["CalibrationId", "PerformedAt", "Valid", "Mount", "SourceFrame", "TargetFrame", "Transform"];
                    ArrayOf<DataValue> values = await ReadMembersAsync(session, calibrationId, vision, members, ct)
                        .ConfigureAwait(false);
                    Assert.That(values[0].WrappedValue.TryGetValue(out string? id), Is.True);
                    Assert.That(values[1].WrappedValue.TryGetValue(out DateTimeUtc performedAt), Is.True);
                    Assert.That(performedAt, Is.EqualTo(DateTimeUtc.MinValue));
                    Assert.That(values[2].WrappedValue.TryGetValue(out bool valid), Is.True);
                    Assert.That(expected.TryGetValue(id!, out ExpectedCalibration item), Is.True, id);
                    Assert.That(branch, Is.EqualTo(new NodeId(item.Branch, vision)), id);
                    Assert.That(valid, Is.EqualTo(item.Valid), id);
                    Assert.That(expected.Remove(id!), Is.True);
                    if (valid)
                    {
                        currentBranches.Add(branch);
                    }

                    if (intrinsic)
                    {
                        Assert.That(values[3].WrappedValue.TryGetStructure<VisionIntrinsicsDataType>(
                            out VisionIntrinsicsDataType? intrinsics), Is.True);
                        Assert.That(intrinsics!.Width, Is.EqualTo(item.Width));
                    }
                    else
                    {
                        Assert.That(values[3].WrappedValue.TryGetValue(out int mount), Is.True);
                        Assert.That(mount, Is.EqualTo((int)VisionCalibrationMountEnum.EyeInHand));
                        Assert.That(values[4].WrappedValue.TryGetValue(out NodeId source), Is.True);
                        Assert.That(values[5].WrappedValue.TryGetValue(out NodeId target), Is.True);
                        Assert.That(source, Is.EqualTo(nodes.Source));
                        Assert.That(target, Is.EqualTo(nodes.Target));
                        Assert.That(values[6].WrappedValue.TryGetStructure<VisionPose3DDataType>(
                            out VisionPose3DDataType? transform), Is.True);
                        Assert.That(transform!.FrameId, Is.EqualTo("camera"));
                    }
                }
                Assert.That(expected, Is.Empty);
                Assert.That(currentBranches,
                    Is.EquivalentTo(new[] { new NodeId(123u, vision), new NodeId(125u, vision) }));
            });
        }

        private static ConfiguredCalibrations ConfigureCalibrations(IVisionBuildContext context)
        {
            context.Nodes
                .AddFrame("Tool", frame => frame.WithFrameId("tool").WithRole(VisionFrameRoleEnum.Tool))
                .AddFrame("Camera", frame => frame.WithFrameId("camera").WithRole(VisionFrameRoleEnum.Camera))
                .AddImageSensor("ObservingSensor", sensor => sensor.WithSensorId("observing-sensor")
                    .AddIntrinsicCalibration("CurrentIntrinsics", calibration => calibration
                        .WithCalibrationId("intrinsic-current").WithIntrinsics(CreateIntrinsics(640)))
                    .AddIntrinsicCalibration("PriorIntrinsics", calibration => calibration
                        .WithCalibrationId("intrinsic-prior").WithValid(false).WithIntrinsics(CreateIntrinsics(320)))
                    .AddExtrinsicCalibration("PriorExtrinsics", calibration => calibration
                        .WithCalibrationId("extrinsic-prior").WithValid(false)
                        .WithMount(VisionCalibrationMountEnum.EyeInHand).WithFrames("tool", "camera")
                        .WithTransform(VisionCoordinateFrameMath.Identity("camera")))
                    .AddExtrinsicCalibration("CurrentExtrinsics", calibration => calibration
                        .WithCalibrationId("extrinsic-current")
                        .WithMount(VisionCalibrationMountEnum.EyeInHand).WithFrames("tool", "camera")
                        .WithTransform(VisionCoordinateFrameMath.Identity("camera"))));
            FolderState sensors = context.Root.Sensors!;
            return new ConfiguredCalibrations(
                sensors.NodeId,
                ChildId(sensors, "ObservingSensor", context.Context),
                ChildId(context.Root.Frames!, "Tool", context.Context),
                ChildId(context.Root.Frames!, "Camera", context.Context));
        }

        private static VisionIntrinsicsDataType CreateIntrinsics(uint width)
        {
            return new()
            {
                Width = width,
                Height = 480,
                Fx = 600,
                Fy = 600,
                DistortionModel = VisionDistortionModelEnum.None,
                DistortionCoefficients = []
            };
        }

        private static async Task<NodeId> FindCalibrationBranchAsync(
            ManagedSession session, NodeId type, ushort vision, CancellationToken ct)
        {
            var browser = new Browser(session)
            {
                BrowseDirection = BrowseDirection.Inverse,
                ReferenceTypeId = ReferenceTypeIds.HasSubtype,
                ContinueUntilDone = true
            };
            var visited = new HashSet<NodeId>();
            var root = new NodeId(117u, vision);
            while (visited.Add(type))
            {
                ArrayOf<ReferenceDescription> supertypes = await browser.BrowseAsync(type, ct)
                    .ConfigureAwait(false);
                Assert.That(supertypes.Count, Is.EqualTo(1), type.ToString());
                var supertype = ExpandedNodeId.ToNodeId(supertypes[0].NodeId, session.NamespaceUris);
                if (supertype == root)
                {
                    return type;
                }
                type = supertype;
            }
            throw new AssertionException("The calibration type hierarchy contains a cycle.");
        }

        private static async Task<ArrayOf<DataValue>> ReadMembersAsync(
            ManagedSession session, NodeId nodeId, ushort vision, string[] names, CancellationToken ct)
        {
            var browser = new Browser(session)
            {
                BrowseDirection = BrowseDirection.Forward,
                ReferenceTypeId = ReferenceTypeIds.HasChild,
                IncludeSubtypes = true,
                ContinueUntilDone = true
            };
            ReferenceDescription[] members = (await browser.BrowseAsync(nodeId, ct).ConfigureAwait(false)).ToArray()!;
            var reads = new ReadValueId[names.Length];
            for (int ii = 0; ii < names.Length; ii++)
            {
                var browseName = new QualifiedName(names[ii], vision);
                ReferenceDescription member = members.Single(reference => reference.BrowseName == browseName);
                reads[ii] = new ReadValueId
                {
                    NodeId = ExpandedNodeId.ToNodeId(member.NodeId, session.NamespaceUris),
                    AttributeId = Attributes.Value
                };
            }
            ReadResponse response = await session.ReadAsync(null, 0, TimestampsToReturn.Neither, reads, ct)
                .ConfigureAwait(false);
            Assert.That(response.Results.Count, Is.EqualTo(names.Length));
            for (int ii = 0; ii < names.Length; ii++)
            {
                Assert.That(StatusCode.IsGood(response.Results[ii].StatusCode), Is.True, names[ii]);
            }
            return response.Results;
        }

        private sealed record ConfiguredServer(VisionNodeManager Manager, NodeId Sensors);
        private sealed record ConfiguredCalibrations(NodeId Sensors, NodeId Sensor, NodeId Source, NodeId Target);
        private readonly record struct ExpectedCalibration(uint Branch, bool Valid, uint Width);
    }
}
