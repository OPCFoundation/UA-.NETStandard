// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Configuration;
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
                Mock<IVisionBaselineMediaProvider> provider = QualifiedProvider();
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
            Mock<IVisionBaselineMediaProvider> provider = QualifiedProvider();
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
            var clipListener = new TcpListener(IPAddress.Loopback, 0);
            clipListener.Start();
            int clipPort = ((IPEndPoint)clipListener.LocalEndpoint).Port;
            var clipUri = new Uri(FormattableString.Invariant($"http://127.0.0.1:{clipPort}/clip.jpg"));
            var streamListener = new TcpListener(IPAddress.Loopback, 0);
            streamListener.Start();
            int streamPort = ((IPEndPoint)streamListener.LocalEndpoint).Port;
            var streamUri = new Uri(FormattableString.Invariant($"rtsp://127.0.0.1:{streamPort}/stream"));
            DateTimeUtc acquisition = new DateTime(2026, 8, 31, 12, 0, 0, DateTimeKind.Utc);
            string resultId = useNamedDi ? "retained-result" : string.Empty;
            DateTimeUtc selectorTime = useNamedDi ? DateTimeUtc.MinValue : acquisition;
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
                AddCamera(context, "A", "A", useNamedDi ? null : provider.Object,
                    rtspVersion: string.Empty, clipUri: clipUri.AbsoluteUri, streamUri: streamUri.AbsoluteUri,
                    maxInlineClipSize: (uint)s_clipJpeg.Length);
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
                VisionClient client = await clientServices
                    .GetRequiredService<Func<CancellationToken, Task<VisionClient>>>()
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
                var clipEndpoints = new List<VisionNodeEntry>();
                await foreach (VisionNodeEntry endpoint in media!.EnumerateClipEndpointsAsync(ct).ConfigureAwait(false))
                {
                    clipEndpoints.Add(endpoint);
                }
                NodeId expectedClipEndpoint = clipEndpoints.Single().NodeId;
                var image = new VisionImageReferenceDataType
                {
                    Uri = clipUri.AbsoluteUri,
                    DigestAlgorithm = "SHA-256",
                    Digest = Digest(s_clipJpeg),
                    Format = VisionClipFormatEnum.Jpeg,
                    Width = 2,
                    Height = 2,
                    SizeBytes = (uint)s_clipJpeg.Length,
                    Timestamp = acquisition,
                    AcquisitionId = "clip-1"
                };
                provider.Setup(p => p.GetClipAsync(It.IsAny<VisionClipRequest>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync((VisionClipRequest request, CancellationToken _) => new Server.VisionClipResult(
                        ServiceResult.Good, image, request.Endpoint,
                        request.RequestInline ? ByteString.From(s_clipJpeg) : default));
                ServiceResultException? ambiguous = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                    await media.GetClipAsync(
                        NodeId.Null, "retained-result", acquisition, VisionClipFormatEnum.Jpeg, false, ct)
                        .ConfigureAwait(false));
                Assert.That(ambiguous!.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument));
                ServiceResultException? missing = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                    await media.GetClipAsync(
                        NodeId.Null, string.Empty, DateTimeUtc.MinValue, VisionClipFormatEnum.Jpeg, false, ct)
                        .ConfigureAwait(false));
                Assert.That(missing!.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument));
                provider.Verify(p => p.GetClipAsync(It.IsAny<VisionClipRequest>(), It.IsAny<CancellationToken>()),
                    Times.Never);
                Client.VisionClipResult clip = await media.GetClipAsync(
                    NodeId.Null, resultId, selectorTime, VisionClipFormatEnum.Jpeg, false, ct).ConfigureAwait(false);
                Assert.That(clip.Image.Uri, Is.EqualTo(clipUri.AbsoluteUri));
                byte[] fetched = await FetchLoopbackClipAsync(clipListener, new Uri(clip.Image.Uri), ct)
                    .ConfigureAwait(false);
                Assert.Multiple(() =>
                {
                    Assert.That(clip.EndpointNodeId, Is.EqualTo(expectedClipEndpoint));
                    Assert.That(clip.InlineImage.IsEmpty, Is.True);
                    Assert.That(clip.Image.DigestAlgorithm, Is.EqualTo("SHA-256"));
                    Assert.That(Digest(fetched), Is.EqualTo(clip.Image.Digest));
                    Assert.That(fetched, Is.EqualTo(s_clipJpeg));
                    Assert.That(clip.Image.Timestamp, Is.EqualTo(acquisition));
                    Assert.That(clip.Image.AcquisitionId, Is.EqualTo("clip-1"));
                });
                provider.Verify(p => p.GetClipAsync(
                    It.Is<VisionClipRequest>(request => request.Endpoint == expectedClipEndpoint &&
                        request.ResultId == resultId &&
                        request.Timestamp == selectorTime &&
                        !request.RequestInline),
                    It.IsAny<CancellationToken>()), Times.Once);

                await media.GetClipAsync(expectedClipEndpoint, resultId, selectorTime, VisionClipFormatEnum.Jpeg,
                    requestInline: true, ct).ConfigureAwait(false);
                VisionClipEnvelopeReading reading = await media.ReadLatestClipEnvelopeAsync(expectedClipEndpoint, ct)
                    .ConfigureAwait(false);
                Assert.Multiple(() =>
                {
                    Assert.That(reading.State, Is.EqualTo(VisionInlineClipState.Available));
                    Assert.That(reading.Envelope?.Image.AcquisitionId, Is.EqualTo(image.AcquisitionId));
                    Assert.That(reading.Envelope?.Bytes, Is.EqualTo(ByteString.From(s_clipJpeg)));
                });

                var token = ByteString.From(new byte[] { 1, 2, 3 });
                var streamEndpoints = new List<VisionNodeEntry>();
                await foreach (VisionNodeEntry endpoint in
                    media.EnumerateStreamEndpointsAsync(ct).ConfigureAwait(false))
                {
                    streamEndpoints.Add(endpoint);
                }
                NodeId expectedStreamEndpoint = streamEndpoints.Single().NodeId;
                NodeId versionNode = await client.Operations.ResolveChildAsync(
                    expectedStreamEndpoint, "ProtocolVersion",
                    root.BrowseName.NamespaceIndex, ct).ConfigureAwait(false);
                Assert.That(versionNode.IsNull, Is.False);
                string declared = await session.ReadValueAsync<string>(versionNode, ct).ConfigureAwait(false);
                var invalidToken = ByteString.From([4, 5, 6]);
                var clock = new FakeTimeProvider(TimeProvider.System.GetUtcNow());
                var lifetime = TimeSpan.FromMinutes(5);
                var expiry = DateTimeUtc.From(clock.GetUtcNow().Add(lifetime));
                provider.SetupSequence(p =>
                        p.GetStreamAsync(It.IsAny<VisionStreamRequest>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new VisionStreamLease(ServiceResult.Good, new VisionStreamSessionDataType
                    {
                        Uri = streamUri.AbsoluteUri,
                        Protocol = VisionStreamProtocolEnum.Rtsp,
                        SessionToken = invalidToken
                    }, expectedStreamEndpoint))
                    .ReturnsAsync(new VisionStreamLease(ServiceResult.Good, new VisionStreamSessionDataType
                    {
                        Uri = streamUri.AbsoluteUri,
                        Protocol = VisionStreamProtocolEnum.Rtsp,
                        SessionToken = token,
                        ExpiresAt = expiry
                    }, expectedStreamEndpoint));
                provider.Setup(p => p.ReleaseStreamAsync(invalidToken, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(ServiceResult.Good);
                ServiceResultException? invalidLease = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                    await media.GetStreamLeaseAsync(
                        expectedStreamEndpoint, string.Empty, VisionStreamProtocolEnum.Rtsp, ct).ConfigureAwait(false));
                Assert.That(invalidLease!.StatusCode, Is.EqualTo(StatusCodes.BadInternalError));
                provider.Verify(p => p.ReleaseStreamAsync(invalidToken, It.IsAny<CancellationToken>()), Times.Once);
                VisionStreamLeaseResult result = await media.GetStreamLeaseAsync(
                    useNamedDi ? NodeId.Null : expectedStreamEndpoint, string.Empty, VisionStreamProtocolEnum.Rtsp, ct)
                    .ConfigureAwait(false);
                VisionStreamSessionDataType lease = result.Session;
                Assert.That(result.EndpointNodeId, Is.EqualTo(expectedStreamEndpoint));
                Assert.That(lease.Protocol, Is.EqualTo(VisionStreamProtocolEnum.Rtsp));
                Assert.That(lease.Uri, Is.EqualTo(streamUri.AbsoluteUri));
                Assert.That(lease.SessionToken, Is.EqualTo(token));
                Assert.That(lease.ExpiresAt, Is.EqualTo(expiry));
                string observedVersion = await ExchangeRtspStreamAsync(
                    streamListener, new Uri(lease.Uri), clock, lifetime, async (close, stop) =>
                    {
                        provider.Setup(p => p.ReleaseStreamAsync(token, It.IsAny<CancellationToken>()))
                            .ReturnsAsync(() =>
                            {
                                close();
                                return ServiceResult.Good;
                            });
                        if (useNamedDi)
                        {
                            await media.ReleaseStreamEndpointAsync(token, stop).ConfigureAwait(false);
                        }
                        else
                        {
                            clock.Advance(TimeSpan.FromTicks(1));
                        }
                    }, ct).ConfigureAwait(false);
                Assert.That(observedVersion, Is.EqualTo(string.IsNullOrEmpty(declared) ? "1.0" : declared));
                provider.Verify(p => p.ReleaseStreamAsync(token, It.IsAny<CancellationToken>()),
                    useNamedDi ? Times.Once() : Times.Never());
                await media.ReleaseStreamEndpointAsync(lease.SessionToken, ct).ConfigureAwait(false);
                provider.Verify(p => p.ReleaseStreamAsync(token, It.IsAny<CancellationToken>()),
                    useNamedDi ? Times.Exactly(2) : Times.Once());
            }
            finally
            {
                streamListener.Stop();
                clipListener.Stop();
                await host.StopAsync(CancellationToken.None).ConfigureAwait(false);
                if (Directory.Exists(pki))
                {
                    Directory.Delete(pki, true);
                }
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        [Category("Integration")]
        [NonParallelizable]
        public async Task HostedVisionUsesTheNegotiatedBudgetForCallReadAndPublish(bool validSecondReference)
        {
            const int clientLimit = 64 * 1024;
            // Two images fit the message limit, but not the payload of eight 8 KiB chunks.
            const int clipSize = (clientLimit / 2) - 64;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            CancellationToken ct = timeout.Token;
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            string url = FormattableString.Invariant($"opc.tcp://localhost:{port}/VisionClipBudget");
            string pki = Path.Combine(Path.GetTempPath(), "VisionClipBudget", Guid.NewGuid().ToString("N"));
            string clientPki = Path.Combine(pki, "client");
            byte[] data = new byte[clipSize];
            var image = new VisionImageReferenceDataType
            {
                Uri = k_clipUri,
                DigestAlgorithm = "SHA-256",
                Digest = Digest(data),
                Format = VisionClipFormatEnum.Jpeg,
                SizeBytes = clipSize
            };
            var provider = new Mock<IVisionMediaProvider>(MockBehavior.Strict);
            provider.Setup(p => p.GetClipAsync(It.IsAny<VisionClipRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((VisionClipRequest request, CancellationToken _) =>
                {
                    var reference = (VisionImageReferenceDataType)image.Clone();
                    if (request.ResultId == "unusable" || (request.ResultId == "second" && !validSecondReference))
                    {
                        reference.Uri = string.Empty;
                    }
                    return new Server.VisionClipResult(
                        ServiceResult.Good, reference, request.Endpoint, ByteString.From(data));
                });
            HostApplicationBuilder hostBuilder = Host.CreateApplicationBuilder();
            hostBuilder.Logging.ClearProviders();
            hostBuilder.Services.AddOpcUa().AddServer(options =>
            {
                options.ApplicationName = "VisionClipBudgetServer";
                options.ApplicationUri = "urn:opcfoundation:tests:vision-clip-budget:server";
                options.PkiRoot = Path.Combine(pki, "server");
                options.IncludeUnsecurePolicyNone = true;
                options.AnonymousAccess = AnonymousAccess.Unrestricted;
                options.MaxMessageSize = 256 * 1024;
                options.EndpointUrls.Add(url);
            }).AddVision().ConfigureVision(context => AddCamera(
                context, "Camera", "A", provider.Object, maxInlineClipSize: clipSize));
            using IHost host = hostBuilder.Build();
            try
            {
                await host.StartAsync(ct).ConfigureAwait(false);
                ITelemetryContext telemetry = DefaultTelemetry.Create(
                    builder => builder.SetMinimumLevel(LogLevel.Warning));
                await using var application = new ApplicationInstance(telemetry)
                {
                    ApplicationName = "ClipBudgetClient"
                };
                ApplicationConfiguration configuration = await application.Build(
                        "urn:opcfoundation:tests:vision-clip-budget:client",
                            "urn:opcfoundation:tests:vision-clip-budget")
                    .SetMaxMessageSize(clientLimit)
                    .SetMaxBufferSize(Bindings.TcpMessageLimits.MinBufferSize)
                    .SetMaxByteStringLength(clientLimit)
                    .AsClient()
                    .AddSecurityConfiguration(
                        ApplicationConfigurationBuilder.CreateDefaultApplicationCertificates(
                            "CN=ClipBudgetClient", CertificateStoreType.Directory, clientPki), clientPki)
                    .CreateAsync().ConfigureAwait(false);
                var services = new ServiceCollection();
                services.AddOpcUa().AddClient(options =>
                {
                    options.Configuration = configuration;
                    options.Session = new ManagedSessionOptions
                    {
                        SessionName = "ClipBudgetClient",
                        Endpoint = new ConfiguredEndpoint(null, new EndpointDescription
                        {
                            EndpointUrl = url,
                            SecurityMode = MessageSecurityMode.None,
                            SecurityPolicyUri = SecurityPolicies.None
                        }, EndpointConfiguration.Create(configuration))
                    };
                }).AddVisionClient();
                await using ServiceProvider clientServices = services.BuildServiceProvider();
                VisionClient client = await clientServices
                    .GetRequiredService<Func<CancellationToken, Task<VisionClient>>>()
                    (ct).ConfigureAwait(false);
                await using var session = (ManagedSession)client.Session;
                Assert.That(session.MessageContext.MaxMessageSize, Is.EqualTo(clientLimit));
                VisionNodeEntry camera = await FirstAsync(client.EnumerateSensorsAsync(cancellationToken: ct))
                    .ConfigureAwait(false);
                VisionMediaClient? media = await client.Sensor(camera.NodeId).OpenMediaAsync(ct).ConfigureAwait(false);
                Assert.That(media, Is.Not.Null);
                VisionNodeEntry endpoint = await FirstAsync(media!.EnumerateClipEndpointsAsync(ct))
                    .ConfigureAwait(false);
                ushort visionNamespace = (ushort)session.NamespaceUris.GetIndex(Perception.Namespaces.Vision);
                NodeId method = await client.Operations.ResolveChildAsync(
                    media.MediaNodeId, "GetClip", visionNamespace, ct).ConfigureAwait(false);
                Assert.That(method.IsNull, Is.False);
                ArrayOf<CallMethodRequest> calls = [CreateCall("first"), CreateCall("second")];
                CallResponse response = await session.CallAsync(null, calls, ct).ConfigureAwait(false);
                Assert.That(response.Results, Has.Count.EqualTo(2));
                Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(response.Results[1].StatusCode, Is.EqualTo(StatusCodes.Good));
                int compactIndex = validSecondReference ? 1 : 0;
                CallMethodResult complete = response.Results[1 - compactIndex];
                Assert.That(complete.OutputArguments[2].TryGetValue(out ByteString full), Is.True);
                Assert.That(full.Span.SequenceEqual(data), Is.True);
                CallMethodResult compact = response.Results[compactIndex];
                Assert.That(compact.OutputArguments, Has.Count.EqualTo(3));
                Assert.That(compact.OutputArguments[0].TryGetStructure<VisionImageReferenceDataType>(
                    session.MessageContext, out VisionImageReferenceDataType? reference), Is.True);
                Assert.That(reference!.Uri, Is.EqualTo(image.Uri));
                Assert.That(reference.Digest, Is.EqualTo(image.Digest));
                Assert.That(compact.OutputArguments[1].TryGetValue(out NodeId selected), Is.True);
                Assert.That(selected, Is.EqualTo(endpoint.NodeId));
                Assert.That(compact.OutputArguments[2].TryGetValue(out ByteString inline), Is.True);
                Assert.That(inline.IsNull, Is.True);
                if (validSecondReference)
                {
                    await VerifyInlineReadAndPublishAsync(client, endpoint.NodeId, visionNamespace, image, data, ct)
                        .ConfigureAwait(false);
                }
                else
                {
                    ArrayOf<CallMethodRequest> unusable = [CreateCall("unusable"), CreateCall("unusable")];
                    ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                        await session.CallAsync(null, unusable, ct).ConfigureAwait(false));
                    Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadResponseTooLarge));
                    provider.Verify(p => p.GetClipAsync(
                        It.Is<VisionClipRequest>(request => request.ResultId == "unusable"),
                        It.IsAny<CancellationToken>()), Times.Exactly(2));
                }
                provider.Verify(p => p.GetClipAsync(
                    It.Is<VisionClipRequest>(request => request.ResultId == "first"), It.IsAny<CancellationToken>()),
                    Times.Once);
                provider.Verify(p => p.GetClipAsync(
                    It.Is<VisionClipRequest>(request => request.ResultId == "second"), It.IsAny<CancellationToken>()),
                    Times.Once);

                CallMethodRequest CreateCall(string id) => new()
                {
                    ObjectId = media.MediaNodeId,
                    MethodId = method,
                    InputArguments =
                    [
                        Variant.From(endpoint.NodeId), Variant.From(id), Variant.From(DateTimeUtc.MinValue),
                        Variant.From((int)VisionClipFormatEnum.Jpeg), Variant.From(true)
                    ]
                };
            }
            finally
            {
                await host.StopAsync(CancellationToken.None).ConfigureAwait(false);
                if (Directory.Exists(pki))
                {
                    Directory.Delete(pki, true);
                }
            }

            static async Task<VisionNodeEntry> FirstAsync(IAsyncEnumerable<VisionNodeEntry> entries)
            {
                await foreach (VisionNodeEntry entry in entries.ConfigureAwait(false))
                {
                    return entry;
                }
                throw new AssertionException("The hosted fixture did not publish the expected Vision node.");
            }
        }

        private static async Task VerifyInlineReadAndPublishAsync(
            VisionClient client,
            NodeId endpoint,
            ushort visionNamespace,
            VisionImageReferenceDataType image,
            byte[] expectedBytes,
            CancellationToken ct)
        {
            Opc.Ua.Client.ISession session = client.Session;
            NodeId inline = await client.Operations.ResolveChildAsync(endpoint, "LatestClip", visionNamespace, ct)
                .ConfigureAwait(false);
            NodeId metadata = await client.Operations.ResolveChildAsync(
                endpoint, "LatestClipMetadata", visionNamespace, ct).ConfigureAwait(false);
            Assert.That(inline.IsNull || metadata.IsNull, Is.False);
            var readInline = new ReadValueId { NodeId = inline, AttributeId = Attributes.Value };
            var readMetadata = new ReadValueId { NodeId = metadata, AttributeId = Attributes.Value };
            ReadResponse read = await session.ReadAsync(null, 0, TimestampsToReturn.Both,
                [readInline, readInline, readMetadata], ct).ConfigureAwait(false);
            Assert.That(read.Results, Has.Count.EqualTo(3));
            AssertInline(read.Results[0]);
            AssertOmitted(read.Results[1]);
            AssertMetadata(read.Results[2]);

            CreateSubscriptionResponse subscription = await session.CreateSubscriptionAsync(
                null, 250, 30, 5, 0, true, 0, ct).ConfigureAwait(false);
            try
            {
                CreateMonitoredItemsResponse created = await session.CreateMonitoredItemsAsync(
                    null, subscription.SubscriptionId, TimestampsToReturn.Both,
                    [Monitor(readInline, 1), Monitor(readInline, 2), Monitor(readMetadata, 3)], ct)
                    .ConfigureAwait(false);
                Assert.That(created.Results.Count, Is.EqualTo(3));
                Assert.That(created.Results.ToList().All(result => StatusCode.IsGood(result.StatusCode)), Is.True);
                PublishResponse published;
                do
                {
                    published = await session.PublishAsync(null, [], ct).ConfigureAwait(false);
                }
                while (published.NotificationMessage.NotificationData.IsEmpty);
                Assert.That(published.SubscriptionId, Is.EqualTo(subscription.SubscriptionId));
                Assert.That(published.NotificationMessage.NotificationData.Count, Is.EqualTo(1));
                Assert.That(published.NotificationMessage.NotificationData[0].TryGetValue<DataChangeNotification>(
                    out DataChangeNotification? notification, session.MessageContext), Is.True);
                Assert.That(notification!.MonitoredItems.Count, Is.EqualTo(3));
                var delivered = notification.MonitoredItems.ToList().ToDictionary(item => item.ClientHandle);
                // The two monitored items can be queued in either order.
                uint kept = StatusCode.IsGood(delivered[1].Value.StatusCode) ? 1u : 2u;
                AssertInline(delivered[kept].Value);
                AssertOmitted(delivered[kept == 1 ? 2u : 1u].Value);
                AssertMetadata(delivered[3].Value);
            }
            finally
            {
                await session.DeleteSubscriptionsAsync(null, [subscription.SubscriptionId], ct).ConfigureAwait(false);
            }

            DataValue untouched = await session.ReadValueAsync(inline, ct).ConfigureAwait(false);
            AssertInline(untouched);

            var untrimmed = new ReadResponse { ResponseHeader = read.ResponseHeader, Results = [untouched, untouched] };
            int bodySize = BinaryEncoder.EncodeMessage(untrimmed, session.MessageContext).Length;
            const int chunkSize = Bindings.TcpMessageLimits.MinBufferSize;
            const int chunkPayload = chunkSize -
                Bindings.TcpMessageLimits.SymmetricHeaderSize -
                Bindings.TcpMessageLimits.SequenceHeaderSize;
            int limit = session.MessageContext.MaxMessageSize;
            Assert.That(bodySize, Is.GreaterThan(limit / chunkSize * chunkPayload).And.LessThanOrEqualTo(limit));
            ReadResponse chunkLimited = await session.ReadAsync(null, 0, TimestampsToReturn.Both,
                [readInline, readInline], ct).ConfigureAwait(false);
            Assert.That(chunkLimited.Results, Has.Count.EqualTo(2));
            AssertInline(chunkLimited.Results[0]);
            AssertOmitted(chunkLimited.Results[1]);

            static MonitoredItemCreateRequest Monitor(ReadValueId node, uint handle)
            {
                return new MonitoredItemCreateRequest
                {
                    ItemToMonitor = node,
                    MonitoringMode = MonitoringMode.Reporting,
                    RequestedParameters = new MonitoringParameters
                    {
                        ClientHandle = handle,
                        SamplingInterval = 0,
                        QueueSize = 1,
                        DiscardOldest = true
                    }
                };
            }

            void AssertInline(in DataValue value)
            {
                Assert.That(value.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(value.WrappedValue.TryGetValue(out ByteString bytes), Is.True);
                Assert.That(bytes.Span.SequenceEqual(expectedBytes), Is.True);
            }

            static void AssertOmitted(in DataValue value)
            {
                Assert.That(value.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
                Assert.That(value.WrappedValue.IsNull, Is.True);
            }

            void AssertMetadata(DataValue value)
            {
                Assert.That(value.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(value.WrappedValue.TryGetStructure<VisionImageReferenceDataType>(
                    session.MessageContext, out VisionImageReferenceDataType? reference), Is.True);
                Assert.That(reference!.Uri, Is.EqualTo(image.Uri));
                Assert.That(reference.Digest, Is.EqualTo(image.Digest));
            }
        }

        private static async Task<string> ExchangeRtspStreamAsync(
            TcpListener listener,
            Uri uri,
            FakeTimeProvider clock,
            TimeSpan lifetime,
            Func<Action, CancellationToken, Task> endLease,
            CancellationToken cancellationToken)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            CancellationToken ct = timeout.Token;
            using var client = new TcpClient();
#if NET8_0_OR_GREATER
            await client.ConnectAsync(IPAddress.Loopback, uri.Port, ct).ConfigureAwait(false);
#else
            await client.ConnectAsync(IPAddress.Loopback, uri.Port)
                .WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
#endif
            using TcpClient peer = await AcceptLoopbackAsync(listener, ct).ConfigureAwait(false);
            using NetworkStream request = client.GetStream();
            using NetworkStream response = peer.GetStream();
            using var reader = new StreamReader(response, Encoding.ASCII, false, 1024, true);
            using var reply = new StreamReader(request, Encoding.ASCII, false, 1024, true);
            int closed = 0;
            using ITimer expiry = clock.CreateTimer(static state => ((Action)state!).Invoke(),
                (Action)CloseTransport, lifetime, Timeout.InfiniteTimeSpan);
            string version = await ExchangeAsync("OPTIONS", 1, null, "Public: OPTIONS, SETUP, PLAY")
                .ConfigureAwait(false);
            const string transport = "Transport: RTP/AVP/TCP;unicast;interleaved=0-1";
            await ExchangeAsync("SETUP", 2, transport, transport + "\r\nSession: fixture-lease")
                .ConfigureAwait(false);
            await ExchangeAsync("PLAY", 3, "Session: fixture-lease", "Session: fixture-lease").ConfigureAwait(false);

            // One RTP packet interleaved on the negotiated RTSP data channel.
            clock.Advance(lifetime - TimeSpan.FromTicks(1));
            byte[] packet = [0x24, 0x00, 0x00, 0x0d, 0x80, 0x60, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0x2a];
            await WriteLoopbackAsync(response, packet, ct).ConfigureAwait(false);
            var received = new byte[packet.Length];
            int offset = 0;
            while (offset < received.Length)
            {
                int count = await ReadLoopbackAsync(request, received, offset, received.Length - offset, ct)
                    .ConfigureAwait(false);
                Assert.That(count, Is.Positive, "The active lease must still deliver media.");
                offset += count;
            }
            Assert.That(received, Is.EqualTo(packet));
            await endLease(CloseTransport, ct).ConfigureAwait(false);
            Assert.That(await ReadLoopbackAsync(request, received, 0, 1, ct).ConfigureAwait(false), Is.Zero,
                "The provider must close the playing connection when the lease ends.");
            return version;

            void CloseTransport()
            {
                if (Interlocked.Exchange(ref closed, 1) == 0)
                {
                    listener.Stop();
                    peer.Client.Shutdown(SocketShutdown.Both);
                    peer.Dispose();
                }
            }

            async Task<string> ExchangeAsync(string method, int sequence, string? header, string replyHeaders)
            {
                string line = FormattableString.Invariant($"{method} {uri.AbsoluteUri} RTSP/1.0");
                string sequenceHeader = FormattableString.Invariant($"CSeq: {sequence}");
                string extra = header is null ? string.Empty : header + "\r\n";
                await WriteLoopbackAsync(request, Encoding.ASCII.GetBytes(line +
                    "\r\n" +
                    sequenceHeader +
                    "\r\n" +
                    extra +
                    "\r\n"), ct).ConfigureAwait(false);
                Assert.That(await ReadHeaderLineAsync(reader, ct).ConfigureAwait(false), Is.EqualTo(line));
                Assert.That(await ReadHeaderLineAsync(reader, ct).ConfigureAwait(false), Is.EqualTo(sequenceHeader));
                if (header is not null)
                {
                    Assert.That(await ReadHeaderLineAsync(reader, ct).ConfigureAwait(false), Is.EqualTo(header));
                }
                Assert.That(await ReadHeaderLineAsync(reader, ct).ConfigureAwait(false), Is.Empty);
                await WriteLoopbackAsync(response, Encoding.ASCII.GetBytes(
                    "RTSP/1.0 200 OK\r\n" + sequenceHeader + "\r\n" + replyHeaders + "\r\n\r\n"), ct)
                    .ConfigureAwait(false);
                string? status = await ReadHeaderLineAsync(reply, ct).ConfigureAwait(false);
                Assert.That(status, Is.Not.Null.And.StartsWith("RTSP/").And.EndsWith(" 200 OK"));
                Assert.That(await ReadHeaderLineAsync(reply, ct).ConfigureAwait(false), Is.EqualTo(sequenceHeader));
                using var expectedHeaders = new StringReader(replyHeaders);
                while (expectedHeaders.ReadLine() is { } expected)
                {
                    Assert.That(await ReadHeaderLineAsync(reply, ct).ConfigureAwait(false), Is.EqualTo(expected));
                }
                Assert.That(await ReadHeaderLineAsync(reply, ct).ConfigureAwait(false), Is.Empty);
                return status!.Substring("RTSP/".Length, status.AsSpan().IndexOf(' ') - "RTSP/".Length);
            }
        }

        private static async Task<byte[]> FetchLoopbackClipAsync(
            TcpListener listener, Uri uri, CancellationToken cancellationToken)
        {
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            CancellationToken ct = timeout.Token;
            Task<HttpResponseMessage> fetch = http.GetAsync(uri, ct);
            try
            {
                using TcpClient peer = await AcceptLoopbackAsync(listener, ct).ConfigureAwait(false);
                using NetworkStream stream = peer.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true);
                string? request = await ReadHeaderLineAsync(reader, ct).ConfigureAwait(false);
                Assert.That(request, Is.EqualTo("GET /clip.jpg HTTP/1.1"));
                string? line;
                do
                {
                    line = await ReadHeaderLineAsync(reader, ct).ConfigureAwait(false);
                }
                while (!string.IsNullOrEmpty(line));
                Assert.That(line, Is.Not.Null, "The request must end its headers before closing.");
                byte[] header = Encoding.ASCII.GetBytes(FormattableString.Invariant(
                    $"HTTP/1.1 200 OK\r\nContent-Type: image/jpeg\r\nContent-Length: {s_clipJpeg.Length}\r\n\r\n"));
                await WriteLoopbackAsync(stream, header, ct).ConfigureAwait(false);
                await WriteLoopbackAsync(stream, s_clipJpeg, ct).ConfigureAwait(false);
                using HttpResponseMessage response = await fetch.ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                Assert.That(response.Content.Headers.ContentType?.MediaType, Is.EqualTo("image/jpeg"));
#if NET8_0_OR_GREATER
                return await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
#else
                return await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
#endif
            }
            finally
            {
                timeout.Cancel();
            }
        }

        private static async ValueTask<TcpClient> AcceptLoopbackAsync(TcpListener listener, CancellationToken ct)
        {
#if NET8_0_OR_GREATER
            return await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
#else
            return await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
#endif
        }

        private static async ValueTask WriteLoopbackAsync(NetworkStream stream, byte[] bytes, CancellationToken ct)
        {
#if NET8_0_OR_GREATER
            await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
#else
            await stream.WriteAsync(bytes, 0, bytes.Length, ct).ConfigureAwait(false);
#endif
        }

        private static async ValueTask<int> ReadLoopbackAsync(
            NetworkStream stream, byte[] bytes, int offset, int count, CancellationToken ct)
        {
#if NET8_0_OR_GREATER
            return await stream.ReadAsync(bytes.AsMemory(offset, count), ct).ConfigureAwait(false);
#else
            return await stream.ReadAsync(bytes, offset, count, ct).ConfigureAwait(false);
#endif
        }

        private static async ValueTask<string?> ReadHeaderLineAsync(StreamReader reader, CancellationToken ct)
        {
#if NET8_0_OR_GREATER
            return await reader.ReadLineAsync(ct).ConfigureAwait(false);
#else
            return await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
#endif
        }

        private static ByteString Digest(byte[] bytes)
        {
#if NET8_0_OR_GREATER
            return ByteString.From(SHA256.HashData(bytes));
#else
            using SHA256 sha = SHA256.Create();
            return ByteString.From(sha.ComputeHash(bytes));
#endif
        }

        private static void AddCamera(
            IVisionBuildContext context,
            string browseName,
            string sensorId,
            IVisionMediaProvider? provider,
            string rtspVersion = "1.0",
            string clipUri = k_clipUri,
            VisionEndpointStateEnum endpointState = VisionEndpointStateEnum.Ready,
            string clipEndpointId = "clip",
            string streamUri = k_streamUri,
            uint maxInlineClipSize = 0)
        {
            context.Nodes.AddImageSensor(browseName, sensor =>
            {
                sensor.WithSensorId(sensorId)
                    .WithRealityKind(VisionRealityKindEnum.Physical)
                    .WithModality(VisionSensorModalityEnum.Area2D)
                    .AddStreamEndpoint("Stream", stream => stream
                        .WithEndpointId("stream")
                        .WithEndpointUri(streamUri)
                        .WithState(endpointState)
                        .WithProtocol(VisionStreamProtocolEnum.Rtsp)
                        .WithProtocolVersion(rtspVersion))
                    .AddClipEndpoint("Clip", clip =>
                    {
                        clip.WithEndpointId(clipEndpointId)
                            .WithEndpointUri(clipUri)
                            .WithState(endpointState)
                            .WithClipFormat(VisionClipFormatEnum.Jpeg);
                        if (maxInlineClipSize > 0)
                        {
                            clip.WithInlineDelivery(true, maxInlineClipSize);
                        }
                    });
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

        private static string[] VisionProfiles(string[] profiles)
        {
            return [
            .. profiles.Where(uri =>
                uri.StartsWith("http://opcfoundation.org/UA/Vision/Facet/", StringComparison.Ordinal) ||
                uri.StartsWith("http://opcfoundation.org/UA-Profile/Vision/", StringComparison.Ordinal))
        ];
        }

        private const string k_clipUri = "https://example.test/clip.jpg";
        private const string k_streamUri = "rtsp://example.test/stream";

        private static readonly byte[] s_clipJpeg = Convert.FromBase64String(
            "/9j/4AAQSkZJRgABAQEAYABgAAD/2wBDAAMCAgMCAgMDAwMEAwMEBQgFBQQEBQoHBwYIDAoMDAsKCwsNDhIQDQ4RDgsLEBYQERMU" +
            "FRUVDA8XGBYUGBIUFRT/2wBDAQMEBAUEBQkFBQkUDQsNFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQU" +
            "FBQUFBQUFBT/wAARCAACAAIDASIAAhEBAxEB/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUF" +
            "BAQAAAF9AQIDAAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVW" +
            "V1hZWmNkZWZnaGlqc3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi" +
            "4+Tl5ufo6erx8vP09fb3+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoL/8QAtREAAgECBAQDBAcFBAQAAQJ3AAEC" +
            "AxEEBSExBhJBUQdhcRMiMoEIFEKRobHBCSMzUvAVYnLRChYkNOEl8RcYGRomJygpKjU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVm" +
            "Z2hpanN0dXZ3eHl6goOEhYaHiImKkpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq" +
            "8vP09fb3+Pn6/9oADAMBAAIRAxEAPwD41m8aeIIZXjj13U440YqqLeSAKB0AGaKKK/u2j/Dj6I/BsV/Hqer/ADP/2Q==");

        private static readonly string[] s_baseline =
        [
            "http://opcfoundation.org/UA/Vision/Facet/VIS-Base",
            "http://opcfoundation.org/UA/Vision/Facet/VIS-Media-Rtsp",
            "http://opcfoundation.org/UA/Vision/Facet/VIS-Media-Jpeg"
        ];
    }
}
