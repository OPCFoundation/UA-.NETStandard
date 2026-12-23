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
using Moq;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Server;
using Opc.Ua.Server.Hosting;
using Opc.Ua.Vision.Client;
using Opc.Ua.Vision.Perception;
using Opc.Ua.Vision.Server;
using Opc.Ua.Vision.Server.Builders;
using Opc.Ua.Vision.Server.Hosting;

namespace Opc.Ua.Vision.Tests
{
    /// <summary>
    /// Verifies baseline claims through the same conformance catalog used by hosted servers.
    /// </summary>
    [TestFixture]
    [Category("Vision")]
    public sealed class VisionFacetDiscoveryTests
    {
        /// <summary>
        /// CTT-VIS-Base-05/-06 advertisement: the direct path adds and withdraws exactly the qualified claims.
        /// </summary>
        [Test]
        public async Task DirectCompositionPublishesAndWithdrawsOnlyTheQualifiedBaseline()
        {
            await using var fixture = new VisionServerFixture();
            await fixture.StartAsync().ConfigureAwait(false);
            var server = (IConformanceUnitsManagerProvider)fixture.Server.CurrentInstance;
            ConformanceUnitsManager catalog = server.ConformanceUnitsManager!;
            catalog.Register(fixture.Manager);
            ServerCapabilitiesState capabilities = fixture.Server.CurrentInstance.ServerObject.ServerCapabilities!;
            string[] original = ReadProfiles(capabilities.ServerProfileArray!.Value);
            try
            {
                var provider = QualifiedProvider();
                await fixture.Manager.ConfigureVisionAsync(context =>
                {
                    AddCamera(context, "A", "A", provider.Object);
                    AddCamera(context, "B", "B", provider.Object);
                }).ConfigureAwait(false);

                Assert.That(VisionProfiles(ReadProfiles(capabilities.ServerProfileArray.Value)),
                    Is.EquivalentTo(s_baseline));
                Assert.That(ReadProfiles(capabilities.ServerProfileArray.Value), Is.SupersetOf(original));

                await fixture.Manager.ConfigureVisionAsync(context =>
                    AddCamera(context, "C", "C", provider: null)).ConfigureAwait(false);

                Assert.That(VisionProfiles(ReadProfiles(capabilities.ServerProfileArray.Value)), Is.Empty);
                Assert.That(ReadProfiles(capabilities.ServerProfileArray.Value), Is.EquivalentTo(original));
            }
            finally
            {
                catalog.Unregister(fixture.Manager);
            }
        }

        /// <summary>
        /// CTT-VIS-Base-03/-04/-06 and CTT-VIS-Media-Rtsp-02: each listed sensor must independently qualify.
        /// </summary>
        [TestCase("unqualified")]
        [TestCase("rtsp2")]
        [TestCase("missing-uri")]
        [TestCase("empty-id")]
        [TestCase("inactive")]
        [TestCase("faulted")]
        [TestCase("duplicate-id")]
        [TestCase("duplicate-endpoint-id")]
        [TestCase("split-capabilities")]
        public async Task IneligibleSensorsSuppressEveryVisionClaim(string scenario)
        {
            await using var fixture = new VisionServerFixture();
            await fixture.StartAsync().ConfigureAwait(false);
            var provider = QualifiedProvider();
            if (scenario == "split-capabilities")
            {
                provider.Setup(p => p.IsRtsp10Available("B", "stream")).Returns(false);
                provider.Setup(p => p.IsJpegAvailable("A", "clip")).Returns(false);
            }
            if (scenario == "duplicate-endpoint-id")
            {
                provider.Setup(p => p.IsJpegAvailable("A", "stream")).Returns(true);
            }
            VisionEndpointStateEnum endpointState = scenario switch
            {
                "inactive" => VisionEndpointStateEnum.Inactive,
                "faulted" => VisionEndpointStateEnum.Faulted,
                _ => VisionEndpointStateEnum.Ready
            };
            await fixture.Manager.ConfigureVisionAsync(context =>
            {
                AddCamera(context, "A", scenario == "empty-id" ? string.Empty : "A", scenario == "unqualified"
                    ? new Mock<IVisionMediaProvider>().Object
                    : provider.Object,
                    rtspVersion: scenario == "rtsp2" ? "2.0" : "1.0",
                    clipUri: scenario == "missing-uri" ? string.Empty : k_clipUri,
                    endpointState: endpointState,
                    clipEndpointId: scenario == "duplicate-endpoint-id" ? "stream" : "clip");
                if (scenario is "duplicate-id" or "split-capabilities")
                {
                    AddCamera(context, "B", scenario == "duplicate-id" ? "A" : "B", provider.Object);
                }
            }).ConfigureAwait(false);

            Assert.That(fixture.Manager.ServerProfiles.Count, Is.Zero);
        }

        /// <summary>
        /// A qualified and registered pipeline exposes only the facet for its configured inference location.
        /// </summary>
        [TestCase(true, "VIS-Inference-OnServer")]
        [TestCase(false, "VIS-Inference-OffServer")]
        public async Task QualifiedInferencePipelinePublishesItsLocationFacet(
            bool onServer,
            string expectedFacet)
        {
            await using var fixture = new VisionServerFixture();
            await fixture.StartAsync().ConfigureAwait(false);
            Mock<IVisionBaselineMediaProvider> mediaProvider = QualifiedProvider();
            var inferenceProvider = new Mock<IVisionInferenceProvider>();
            var feedbackSink = new Mock<IVisionFeedbackSink>();

            await fixture.Manager.ConfigureVisionAsync(context =>
            {
                AddCamera(context, "A", "A", mediaProvider.Object);
                var children = new List<BaseInstanceState>();
                context.Root.Sensors!.GetChildren(context.Context, children);
                ImageSensorState sensor = children.OfType<ImageSensorState>().Single();
                context.Nodes.AddPipeline("Qualified", pipeline =>
                {
                    pipeline
                        .WithPipelineId("qualified")
                        .WithSensor(sensor.NodeId)
                        .UseInferenceProvider(inferenceProvider.Object, onServer);
                    if (!onServer)
                    {
                        pipeline.UseFeedbackSink(feedbackSink.Object);
                    }
                });
            }).ConfigureAwait(false);

            string[] profiles = VisionProfiles(fixture.Manager.ServerProfiles.ToArray() ?? []);
            Assert.Multiple(() =>
            {
                Assert.That(profiles, Does.Contain(
                    "http://opcfoundation.org/UA/Vision/Facet/" + expectedFacet));
                Assert.That(profiles, Is.Not.Contains(
                    "http://opcfoundation.org/UA/Vision/Facet/" +
                    (onServer ? "VIS-Inference-OffServer" : "VIS-Inference-OnServer")));
            });
        }

        /// <summary>
        /// Exercises the advertised baseline and bound media methods through a real OPC UA Session with either binding.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [Category("Integration")]
        [NonParallelizable]
        public async Task HostedFluentAndNamedDiExposeIdenticalFacetsAndCallableMedia(bool useNamedDi)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            CancellationToken ct = timeout.Token;
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            string url = FormattableString.Invariant($"opc.tcp://localhost:{port}/VisionFacets");
            string pki = Path.Combine(Path.GetTempPath(), "VisionFacets", Guid.NewGuid().ToString("N"));
            HostApplicationBuilder hostBuilder = Host.CreateApplicationBuilder();
            hostBuilder.Logging.ClearProviders();
            Mock<IVisionBaselineMediaProvider> provider = QualifiedProvider();
            VisionRootState? root = null;
            IOpcUaServerBuilder builder = hostBuilder.Services.AddOpcUa().AddServer(options =>
            {
                options.ApplicationName = "VisionFacetServer";
                options.ApplicationUri = "urn:opcfoundation:tests:vision-facets:server";
                options.PkiRoot = Path.Combine(pki, "server");
                options.AutoAcceptUntrustedCertificates = true;
                options.AnonymousAccess = AnonymousAccess.Unrestricted;
                options.IncludeUnsecurePolicyNone = true;
                options.EndpointUrls.Add(url);
            }).AddVision();
            if (useNamedDi)
            {
                builder.AddVisionMediaProvider("A", provider.Object);
            }
            builder.ConfigureVision(context =>
            {
                root = context.Root;
                AddCamera(context, "A", "A", useNamedDi ? null : provider.Object, rtspVersion: string.Empty);
                context.Nodes.AddPipeline("NotQualified", pipeline => pipeline
                    .WithPipelineId("not-qualified")
                    .WithDeployment(new NodeId("generated-deployment", context.InstanceNamespaceIndex))
                    .WithLearningJob(new NodeId("generated-learning-job", context.InstanceNamespaceIndex))
                    .UseInferenceProvider(new Mock<IVisionInferenceProvider>().Object)
                    .UseFeedbackSink(new Mock<IVisionFeedbackSink>().Object));
            });

            using IHost host = hostBuilder.Build();
            try
            {
                await host.StartAsync(ct).ConfigureAwait(false);
                var services = new ServiceCollection();
                services.AddOpcUa().AddClient(options =>
                {
                    options.ApplicationName = "VisionFacetClient";
                    options.ApplicationUri = "urn:opcfoundation:tests:vision-facets:client";
                    options.PkiRoot = Path.Combine(pki, "client");
                    options.AutoAcceptUntrustedCertificates = true;
                    options.Session = new ManagedSessionOptions
                    {
                        SessionName = "VisionFacetClient",
                        Endpoint = new ConfiguredEndpoint(null, new EndpointDescription
                        {
                            EndpointUrl = url,
                            SecurityMode = MessageSecurityMode.None,
                            SecurityPolicyUri = SecurityPolicies.None
                        }, null)
                    };
                }).AddVisionClient();
                await using ServiceProvider clientServices = services.BuildServiceProvider();
                VisionClient client = await clientServices.GetRequiredService<Func<CancellationToken, Task<VisionClient>>>()
                    (ct).ConfigureAwait(false);
                await using var session = (ManagedSession)client.Session;
                DataValue profiles = await session.ReadValueAsync(
                    VariableIds.Server_ServerCapabilities_ServerProfileArray, ct).ConfigureAwait(false);
                Assert.That(VisionProfiles(ReadProfiles(profiles.WrappedValue)), Is.EquivalentTo(s_baseline));
                Assert.That(root!.BrowseName.NamespaceIndex,
                    Is.EqualTo(session.NamespaceUris.GetIndex(Perception.Namespaces.Vision)));

                VisionNodeEntry? camera = null;
                await foreach (VisionNodeEntry sensor in client.EnumerateSensorsAsync(cancellationToken: ct)
                    .ConfigureAwait(false))
                {
                    Assert.That(camera, Is.Null);
                    camera = sensor;
                }
                Assert.That(camera, Is.Not.Null);
                VisionMediaClient? media = await client.Sensor(camera!.NodeId).OpenMediaAsync(ct).ConfigureAwait(false);
                Assert.That(media, Is.Not.Null);
                provider.Setup(p => p.GetClipAsync(It.IsAny<VisionClipRequest>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync((VisionClipRequest request, CancellationToken _) => new Server.VisionClipResult(
                        ServiceResult.Good, new VisionImageReferenceDataType { Uri = k_clipUri }, request.Endpoint,
                        default));
                Client.VisionClipResult clip = await media!.GetClipAsync(
                    NodeId.Null, "retained-result", default, VisionClipFormatEnum.Jpeg, false, ct).ConfigureAwait(false);
                Assert.That(clip.Image.Uri, Is.EqualTo(k_clipUri));
                provider.Verify(p => p.GetClipAsync(
                    It.Is<VisionClipRequest>(request => request.ResultId == "retained-result"),
                    It.IsAny<CancellationToken>()), Times.Once);

                ByteString token = ByteString.From(new byte[] { 1, 2, 3 });
                provider.Setup(p => p.GetStreamAsync(It.IsAny<VisionStreamRequest>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync((VisionStreamRequest request, CancellationToken _) => new VisionStreamLease(
                        ServiceResult.Good,
                        new VisionStreamSessionDataType
                        {
                            Uri = k_streamUri,
                            Protocol = VisionStreamProtocolEnum.Rtsp,
                            SessionToken = token
                        },
                        request.Endpoint));
                provider.Setup(p => p.ReleaseStreamAsync(token, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(ServiceResult.Good);
                VisionStreamSessionDataType lease = await media.GetStreamEndpointAsync(
                    NodeId.Null, string.Empty, VisionStreamProtocolEnum.Rtsp, ct).ConfigureAwait(false);
                Assert.That(lease.Uri, Is.EqualTo(k_streamUri));
                Assert.That(lease.SessionToken, Is.EqualTo(token));
                await media.ReleaseStreamEndpointAsync(lease.SessionToken, ct).ConfigureAwait(false);
                provider.Verify(p => p.ReleaseStreamAsync(token, It.IsAny<CancellationToken>()), Times.Once);
            }
            finally
            {
                await host.StopAsync(CancellationToken.None).ConfigureAwait(false);
                if (Directory.Exists(pki))
                {
                    Directory.Delete(pki, true);
                }
            }
        }

        private static void AddCamera(
            IVisionBuildContext context,
            string browseName,
            string sensorId,
            IVisionMediaProvider? provider,
            string rtspVersion = "1.0",
            string clipUri = k_clipUri,
            VisionEndpointStateEnum endpointState = VisionEndpointStateEnum.Ready,
            string clipEndpointId = "clip")
        {
            context.Nodes.AddImageSensor(browseName, sensor =>
            {
                sensor.WithSensorId(sensorId)
                    .WithRealityKind(VisionRealityKindEnum.Physical)
                    .WithModality(VisionSensorModalityEnum.Area2D)
                    .AddStreamEndpoint("Stream", stream => stream
                        .WithEndpointId("stream")
                        .WithEndpointUri(k_streamUri)
                        .WithState(endpointState)
                        .WithProtocol(VisionStreamProtocolEnum.Rtsp)
                        .WithProtocolVersion(rtspVersion))
                    .AddClipEndpoint("Clip", clip => clip
                        .WithEndpointId(clipEndpointId)
                        .WithEndpointUri(clipUri)
                        .WithState(endpointState)
                        .WithClipFormat(VisionClipFormatEnum.Jpeg));
                if (provider != null)
                {
                    sensor.UseMediaProvider(provider);
                }
            });
        }

        private static Mock<IVisionBaselineMediaProvider> QualifiedProvider()
        {
            var provider = new Mock<IVisionBaselineMediaProvider>(MockBehavior.Strict);
            provider.Setup(p => p.IsRtsp10Available(It.Is<string>(id => id == "A" || id == "B"), "stream"))
                .Returns(true);
            provider.Setup(p => p.IsJpegAvailable(It.Is<string>(id => id == "A" || id == "B"), "clip"))
                .Returns(true);
            return provider;
        }

        private static string[] ReadProfiles(Variant value)
        {
            Assert.That(value.TryGetValue(out ArrayOf<string> profiles), Is.True);
            return profiles.ToArray() ?? [];
        }

        private static string[] VisionProfiles(string[] profiles) =>
        [
            .. profiles.Where(uri =>
                uri.StartsWith("http://opcfoundation.org/UA/Vision/Facet/", StringComparison.Ordinal) ||
                uri.StartsWith("http://opcfoundation.org/UA-Profile/Vision/", StringComparison.Ordinal))
        ];

        private const string k_clipUri = "https://example.test/clip.jpg";
        private const string k_streamUri = "rtsp://example.test/stream";
        private static readonly string[] s_baseline =
        [
            "http://opcfoundation.org/UA/Vision/Facet/VIS-Base",
            "http://opcfoundation.org/UA/Vision/Facet/VIS-Media-Rtsp",
            "http://opcfoundation.org/UA/Vision/Facet/VIS-Media-Jpeg"
        ];
    }
}
