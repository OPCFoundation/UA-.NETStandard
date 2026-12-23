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
                        request.ResultId == resultId && request.Timestamp == selectorTime && !request.RequestInline),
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

                ByteString token = ByteString.From(new byte[] { 1, 2, 3 });
                var streamEndpoints = new List<VisionNodeEntry>();
                await foreach (VisionNodeEntry endpoint in media.EnumerateStreamEndpointsAsync(ct).ConfigureAwait(false))
                {
                    streamEndpoints.Add(endpoint);
                }
                NodeId expectedStreamEndpoint = streamEndpoints.Single().NodeId;
                NodeId versionNode = await client.Operations.ResolveChildAsync(expectedStreamEndpoint, "ProtocolVersion",
                    root.BrowseName.NamespaceIndex, ct).ConfigureAwait(false);
                Assert.That(versionNode.IsNull, Is.False);
                string declared = await session.ReadValueAsync<string>(versionNode, ct).ConfigureAwait(false);
                ByteString invalidToken = ByteString.From([4, 5, 6]);
                DateTimeUtc expiry = DateTimeUtc.From(TimeProvider.System.GetUtcNow().AddMinutes(5));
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
                provider.Setup(p => p.ReleaseStreamAsync(token, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(ServiceResult.Good);
                VisionStreamLeaseResult result = await media.GetStreamLeaseAsync(
                    useNamedDi ? NodeId.Null : expectedStreamEndpoint, string.Empty, VisionStreamProtocolEnum.Rtsp, ct)
                    .ConfigureAwait(false);
                VisionStreamSessionDataType lease = result.Session;
                Assert.That(result.EndpointNodeId, Is.EqualTo(expectedStreamEndpoint));
                Assert.That(lease.Protocol, Is.EqualTo(VisionStreamProtocolEnum.Rtsp));
                Assert.That(lease.Uri, Is.EqualTo(streamUri.AbsoluteUri));
                Assert.That(lease.SessionToken, Is.EqualTo(token));
                Assert.That(lease.ExpiresAt, Is.EqualTo(expiry));
                string observedVersion = await ExchangeRtspOptionsAsync(streamListener, new Uri(lease.Uri), ct)
                    .ConfigureAwait(false);
                Assert.That(observedVersion, Is.EqualTo(string.IsNullOrEmpty(declared) ? "1.0" : declared));
                await media.ReleaseStreamEndpointAsync(lease.SessionToken, ct).ConfigureAwait(false);
                provider.Verify(p => p.ReleaseStreamAsync(token, It.IsAny<CancellationToken>()), Times.Once);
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

        private static async Task<string> ExchangeRtspOptionsAsync(
            TcpListener listener, Uri uri, CancellationToken cancellationToken)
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
            await WriteLoopbackAsync(request,
                Encoding.ASCII.GetBytes($"OPTIONS {uri.AbsoluteUri} RTSP/1.0\r\nCSeq: 1\r\n\r\n"), ct)
                .ConfigureAwait(false);
            Assert.That(await ReadHeaderLineAsync(reader, ct).ConfigureAwait(false),
                Is.EqualTo($"OPTIONS {uri.AbsoluteUri} RTSP/1.0"));
            Assert.That(await ReadHeaderLineAsync(reader, ct).ConfigureAwait(false), Is.EqualTo("CSeq: 1"));
            Assert.That(await ReadHeaderLineAsync(reader, ct).ConfigureAwait(false), Is.Empty);
            await WriteLoopbackAsync(response, Encoding.ASCII.GetBytes(
                "RTSP/1.0 200 OK\r\nCSeq: 1\r\nPublic: OPTIONS\r\n\r\n"), ct).ConfigureAwait(false);
            string? status = await ReadHeaderLineAsync(reply, ct).ConfigureAwait(false);
            Assert.That(status, Is.Not.Null.And.StartsWith("RTSP/").And.EndsWith(" 200 OK"));
            Assert.That(await ReadHeaderLineAsync(reply, ct).ConfigureAwait(false), Is.EqualTo("CSeq: 1"));
            int statusCodeOffset = status.AsSpan().IndexOf(' ');
            return status!.Substring("RTSP/".Length, statusCodeOffset - "RTSP/".Length);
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

        private static string[] VisionProfiles(string[] profiles) =>
        [
            .. profiles.Where(uri =>
                uri.StartsWith("http://opcfoundation.org/UA/Vision/Facet/", StringComparison.Ordinal) ||
                uri.StartsWith("http://opcfoundation.org/UA-Profile/Vision/", StringComparison.Ordinal))
        ];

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
