// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Server;
using Opc.Ua.Vision.Perception;
using Opc.Ua.Vision.Server;
using static Opc.Ua.Vision.Tests.VisionSignedWireFixture;

namespace Opc.Ua.Vision.Tests
{
    /// <summary>
    /// Observes configured frame metadata and mounting references over a signed UA session.
    /// </summary>
    [TestFixture]
    [Category("Vision")]
    [Category("Integration")]
    [NonParallelizable]
    public sealed class VisionFrameMountWireTests
    {
        [Test]
        public Task StaticTransformIsAScalarVisionPoseOnTheWire()
        {
            return WithSessionAsync(ConfigureNodes, async (session, nodes, ct) =>
            {
                ushort vision = VisionNamespaceIndex(session);
                var browser = new Browser(session)
                {
                    BrowseDirection = BrowseDirection.Forward,
                    ReferenceTypeId = Opc.Ua.ReferenceTypeIds.HasComponent,
                    ContinueUntilDone = true
                };
                ArrayOf<ReferenceDescription> children = await browser.BrowseAsync(nodes.MountA, ct)
                    .ConfigureAwait(false);
                ReferenceDescription transform = children.ToArray()!.Single(reference =>
                    reference.BrowseName == new QualifiedName("Transform", vision));
                var transformId = ExpandedNodeId.ToNodeId(transform.NodeId, session.NamespaceUris);
                ReadResponse response = await session.ReadAsync(null, 0, TimestampsToReturn.Neither,
                    [
                        new ReadValueId { NodeId = transformId, AttributeId = Attributes.DataType },
                        new ReadValueId { NodeId = transformId, AttributeId = Attributes.ValueRank }
                    ], ct).ConfigureAwait(false);

                Assert.That(response.Results.Count, Is.EqualTo(2));
                Assert.That(StatusCode.IsGood(response.Results[0].StatusCode), Is.True);
                Assert.That(StatusCode.IsGood(response.Results[1].StatusCode), Is.True);
                Assert.That(response.Results[0].WrappedValue.TryGetValue(out NodeId dataType), Is.True);
                Assert.That(response.Results[1].WrappedValue.TryGetValue(out int rank), Is.True);
                Assert.Multiple(() =>
                {
                    Assert.That(dataType, Is.EqualTo(new NodeId(31u, vision)));
                    Assert.That(rank, Is.EqualTo(ValueRanks.Scalar));
                });
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public Task MountedSensorHasOneReciprocalFrameReference(bool explicitMount)
        {
            return WithSessionAsync(ConfigureNodes, async (session, nodes, ct) =>
            {
                NodeId sensor = explicitMount ? nodes.ExplicitSensor : nodes.InferredSensor;
                NodeId frame = explicitMount ? nodes.MountB : nodes.MountA;
                NodeId otherFrame = explicitMount ? nodes.MountA : nodes.MountB;
                var browser = new Browser(session)
                {
                    BrowseDirection = BrowseDirection.Forward,
                    ReferenceTypeId = new NodeId(48u, VisionNamespaceIndex(session)),
                    ContinueUntilDone = true
                };
                ArrayOf<ReferenceDescription> forward = await browser.BrowseAsync(sensor, ct).ConfigureAwait(false);
                Assert.That(forward.Count, Is.EqualTo(1));
                Assert.That(ExpandedNodeId.ToNodeId(forward[0].NodeId, session.NamespaceUris), Is.EqualTo(frame));
                Assert.That(ExpandedNodeId.ToNodeId(forward[0].TypeDefinition, session.NamespaceUris),
                    Is.EqualTo(ExpandedNodeId.ToNodeId(
                        Perception.ObjectTypeIds.CoordinateFrameType, session.NamespaceUris)));

                browser.BrowseDirection = BrowseDirection.Inverse;
                ArrayOf<ReferenceDescription> inverse = await browser.BrowseAsync(frame, ct).ConfigureAwait(false);
                Assert.That(inverse.Count, Is.EqualTo(1));
                Assert.That(ExpandedNodeId.ToNodeId(inverse[0].NodeId, session.NamespaceUris), Is.EqualTo(sensor));
                Assert.That(ExpandedNodeId.ToNodeId(inverse[0].TypeDefinition, session.NamespaceUris),
                    Is.EqualTo(ExpandedNodeId.ToNodeId(
                        Perception.ObjectTypeIds.ImageSensorType, session.NamespaceUris)));
                ArrayOf<ReferenceDescription> unrelated = await browser.BrowseAsync(otherFrame, ct)
                    .ConfigureAwait(false);
                Assert.That(unrelated.ToArray()!.Select(reference =>
                    ExpandedNodeId.ToNodeId(reference.NodeId, session.NamespaceUris)), Does.Not.Contain(sensor));

                NodeId deleted = explicitMount ? frame : sensor;
                NodeId remaining = explicitMount ? sensor : frame;
                Assert.That(await nodes.Manager.AddressSpace.RemoveNodeAsync(deleted, ct)
                    .ConfigureAwait(false), Is.True);
                browser.BrowseDirection = explicitMount ? BrowseDirection.Forward : BrowseDirection.Inverse;
                ArrayOf<ReferenceDescription> afterDeletion = await browser.BrowseAsync(remaining, ct)
                    .ConfigureAwait(false);
                Assert.That(afterDeletion.Count, Is.Zero);
            });
        }

        private static ConfiguredNodes ConfigureNodes(IVisionBuildContext context)
        {
            context.Nodes
                .AddFrame("World", frame => frame.WithFrameId("world").WithRole(VisionFrameRoleEnum.World))
                .AddFrame("MountA", frame => frame.WithFrameId("a").WithParent("world")
                    .WithTransform(VisionCoordinateFrameMath.Identity("world")))
                .AddFrame("MountB", frame => frame.WithFrameId("b").WithParent("world"));

            NodeId mountA = ChildId(context.Root.Frames!, "MountA", context.Context);
            NodeId mountB = ChildId(context.Root.Frames!, "MountB", context.Context);
            context.Nodes
                .AddImageSensor("Inferred", sensor => sensor.WithSensorId("inferred").WithFrameId("a"))
                .AddImageSensor("Explicit", sensor => sensor.WithSensorId("explicit").WithFrameId("a")
                    .MountedOn(mountB));
            return new ConfiguredNodes(context.Manager, mountA, mountB,
                ChildId(context.Root.Sensors!, "Inferred", context.Context),
                ChildId(context.Root.Sensors!, "Explicit", context.Context));
        }

        private sealed record ConfiguredNodes(
            AsyncCustomNodeManager Manager, NodeId MountA, NodeId MountB, NodeId InferredSensor, NodeId ExplicitSensor);
    }
}
