// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Server;
using Opc.Ua.Server.Hosting;
using Opc.Ua.Vision.Client;
using Opc.Ua.Vision.Perception;
using Opc.Ua.Vision.Server;
using Opc.Ua.Vision.Server.Hosting;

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
        public Task StaticTransformIsAScalarVisionPoseOnTheWire() =>
            WithSignedSessionAsync(async (session, nodes, ct) =>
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
                NodeId transformId = ExpandedNodeId.ToNodeId(transform.NodeId, session.NamespaceUris);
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

        [TestCase(false)]
        [TestCase(true)]
        public Task MountedSensorHasOneReciprocalFrameReference(bool explicitMount) =>
            WithSignedSessionAsync(async (session, nodes, ct) =>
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
                Assert.That(await nodes.Manager.DeleteNodeAsync(nodes.Manager.SystemContext, deleted, ct)
                    .ConfigureAwait(false), Is.True);
                browser.BrowseDirection = explicitMount ? BrowseDirection.Forward : BrowseDirection.Inverse;
                ArrayOf<ReferenceDescription> afterDeletion = await browser.BrowseAsync(remaining, ct)
                    .ConfigureAwait(false);
                Assert.That(afterDeletion.Count, Is.Zero);
            });

        private static async Task WithSignedSessionAsync(
            Func<ManagedSession, ConfiguredNodes, CancellationToken, Task> observe)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            CancellationToken ct = timeout.Token;
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            string url = FormattableString.Invariant($"opc.tcp://localhost:{port}/VisionFrameMount");
            string pki = Path.Combine(Path.GetTempPath(), "VisionMount", Guid.NewGuid().ToString("N"));
            HostApplicationBuilder hostBuilder = Host.CreateApplicationBuilder();
            hostBuilder.Logging.ClearProviders();
            ConfiguredNodes? nodes = null;
            hostBuilder.Services.AddOpcUa().AddServer(options =>
            {
                options.ApplicationName = "VisionFrameMountServer";
                options.ApplicationUri = "urn:localhost:OPCFoundation:VisionFrameMountServer";
                options.PkiRoot = Path.Combine(pki, "server");
                options.AutoAcceptUntrustedCertificates = true;
                options.AnonymousAccess = AnonymousAccess.ReadOnly;
                options.IncludeUnsecurePolicyNone = false;
                options.EndpointUrls.Add(url);
            }).AddVision().ConfigureVision(context => nodes = ConfigureNodes(context));

            using IHost host = hostBuilder.Build();
            try
            {
                await host.StartAsync(ct).ConfigureAwait(false);
                var services = new ServiceCollection();
                services.AddOpcUa().AddClient(options =>
                {
                    options.ApplicationName = "VisionFrameMountClient";
                    options.ApplicationUri = "urn:localhost:OPCFoundation:VisionFrameMountClient";
                    options.PkiRoot = Path.Combine(pki, "client");
                    options.AutoAcceptUntrustedCertificates = true;
                    options.Session = new ManagedSessionOptions { SessionName = "VisionFrameMount" };
                }).AddDiscoveryAndConnect(options =>
                {
                    options.DiscoveryUrl = url;
                    options.SecurityMode = MessageSecurityMode.SignAndEncrypt;
                    options.SecurityPolicyUri = SecurityPolicies.Basic256Sha256;
                }).AddVisionClient();
                await using ServiceProvider clientServices = services.BuildServiceProvider();
                var createClient = clientServices.GetRequiredService<Func<CancellationToken, Task<VisionClient>>>();
                VisionClient client = await createClient(ct).ConfigureAwait(false);
                await using var session = (ManagedSession)client.Session;
                Assert.That(session.ConfiguredEndpoint.Description.SecurityMode,
                    Is.EqualTo(MessageSecurityMode.SignAndEncrypt));
                Assert.That(nodes, Is.Not.Null);
                await observe(session, nodes!, ct).ConfigureAwait(false);
            }
            finally
            {
                await host.StopAsync(CancellationToken.None).ConfigureAwait(false);
                if (Directory.Exists(pki))
                {
                    Directory.Delete(pki, recursive: true);
                }
            }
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

        private static NodeId ChildId(NodeState parent, string name, ISystemContext context)
        {
            var children = new List<BaseInstanceState>();
            parent.GetChildren(context, children);
            return children.Single(child => child.BrowseName.Name == name).NodeId;
        }

        private static ushort VisionNamespaceIndex(ManagedSession session)
        {
            int index = session.NamespaceUris.GetIndex("http://opcfoundation.org/UA/Vision/");
            Assert.That(index, Is.GreaterThan(0));
            return checked((ushort)index);
        }

        private sealed record ConfiguredNodes(
            AsyncCustomNodeManager Manager, NodeId MountA, NodeId MountB, NodeId InferredSensor, NodeId ExplicitSensor);
    }
}
