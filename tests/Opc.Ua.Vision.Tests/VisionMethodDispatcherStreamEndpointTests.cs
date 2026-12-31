// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server;
using Opc.Ua.Vision.Perception;
using Opc.Ua.Vision.Server;

namespace Opc.Ua.Vision.Tests
{
    /// <summary>
    /// Closes the coverage gap on the stream-endpoint side of
    /// <see cref="VisionMethodDispatcher"/>: <c>GetStreamEndpoint</c>,
    /// <c>ReleaseStreamEndpoint</c>, <c>ConfigureStreamEndpoint</c> and
    /// <c>SelectEndpoint</c> — every branch (missing provider, provider throws
    /// <c>OperationCanceledException</c>, provider throws general exception,
    /// good result forwarding, and the <c>SelectEndpoint</c> side effect of
    /// updating the preferred-endpoint properties) is asserted.
    /// </summary>
    [TestFixture]
    public sealed class VisionMethodDispatcherStreamEndpointTests
    {
        [Test]
        public async Task GetStreamEndpointReturnsBadNotSupportedWhenNoMediaProviderIsRegistered()
        {
            var harness = new StreamHarness(mediaProvider: null);

            GetStreamEndpointMethodStateResult result = await harness.InvokeGetStreamEndpoint(
                harness.EndpointNodeId,
                "default",
                VisionStreamProtocolEnum.Rtsp).ConfigureAwait(false);

            Assert.That(result.ServiceResult.StatusCode,
                Is.EqualTo(StatusCodes.BadNotSupported));
        }

        [Test]
        public async Task GetStreamEndpointForwardsLeaseFromProviderOnSuccess()
        {
            var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var expiry = DateTimeUtc.From(clock.GetUtcNow().AddTicks(1));
            var lease = new VisionStreamLease(
                ServiceResult.Good,
                new VisionStreamSessionDataType
                {
                    SessionToken = new ByteString("\t\t"u8.ToArray()),
                    Uri = "rtsp://cam.local/main",
                    Protocol = VisionStreamProtocolEnum.Rtsp,
                    ExpiresAt = expiry
                },
                NodeId.Null);
            var mediaProvider = new Mock<IVisionMediaProvider>();
            mediaProvider
                .Setup(p => p.GetStreamAsync(
                    It.IsAny<VisionStreamRequest>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(lease);
            var harness = new StreamHarness(mediaProvider.Object, clock);

            GetStreamEndpointMethodStateResult result = await harness.InvokeGetStreamEndpoint(
                harness.EndpointNodeId,
                "high",
                VisionStreamProtocolEnum.Rtsp).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ServiceResult.IsGood(result.ServiceResult), Is.True);
                Assert.That(result.Session, Is.Not.Null);
                Assert.That(result.Session.Uri, Is.EqualTo("rtsp://cam.local/main"));
                Assert.That(result.Session.ExpiresAt, Is.EqualTo(expiry));
                Assert.That(result.SelectedEndpoint, Is.EqualTo(harness.EndpointNodeId));
            });
            mediaProvider.Verify(p => p.GetStreamAsync(
                It.Is<VisionStreamRequest>(r =>
                    r.Endpoint == harness.EndpointNodeId &&
                    r.ProfileName == "high" &&
                    r.PreferredProtocol == VisionStreamProtocolEnum.Rtsp),
                It.IsAny<CancellationToken>()), Times.Once);
        }

        [TestCase(VisionStreamProtocolEnum.Rtsp, false)]
        [TestCase(VisionStreamProtocolEnum.WebRtc, true)]
        public async Task GetStreamEndpointChoosesTheRequestedProtocolBeforeThePreferredFallback(
            VisionStreamProtocolEnum protocol, bool fallback)
        {
            var provider = new Mock<IVisionMediaProvider>(MockBehavior.Strict);
            var harness = new StreamHarness(provider.Object);
            NodeId preferred = harness.AddStream(803u, VisionStreamProtocolEnum.Hls);
            harness.Media.PreferredStreamEndpoint!.Value = preferred;
            NodeId expected = fallback ? preferred : harness.EndpointNodeId;
            VisionStreamProtocolEnum selectedProtocol = fallback
                ? VisionStreamProtocolEnum.Hls
                : VisionStreamProtocolEnum.Rtsp;
            provider.Setup(p => p.GetStreamAsync(It.IsAny<VisionStreamRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((VisionStreamRequest request, CancellationToken _) => new VisionStreamLease(
                    ServiceResult.Good,
                    new VisionStreamSessionDataType
                    {
                        Protocol = request.PreferredProtocol,
                        Uri = "urn:test:stream",
                        ExpiresAt = DateTimeUtc.MaxValue
                    },
                    request.Endpoint));

            GetStreamEndpointMethodStateResult result = await harness.InvokeGetStreamEndpoint(
                NodeId.Null, string.Empty, protocol).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(result.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(result.SelectedEndpoint, Is.EqualTo(expected));
                Assert.That(result.Session.Protocol, Is.EqualTo(selectedProtocol));
            });
            provider.Verify(p => p.GetStreamAsync(
                It.Is<VisionStreamRequest>(r => r.Endpoint == expected && r.PreferredProtocol == selectedProtocol),
                It.IsAny<CancellationToken>()), Times.Once);
        }

        [TestCase("", "main", "main")]
        [TestCase("high", "main", "high")]
        [TestCase("", null, "")]
        public async Task GetStreamEndpointResolvesTheProfileOfTheSelectedEndpoint(
            string requestedProfile, string? defaultProfile, string expectedProfile)
        {
            var provider = new Mock<IVisionMediaProvider>(MockBehavior.Strict);
            var harness = new StreamHarness(provider.Object);
            NodeId hls = harness.AddStream(803u, VisionStreamProtocolEnum.Hls, defaultProfile);
            harness.Media.PreferredStreamEndpoint!.Value = hls;
            provider.Setup(p => p.GetStreamAsync(It.IsAny<VisionStreamRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((VisionStreamRequest request, CancellationToken _) => new VisionStreamLease(
                    ServiceResult.Good,
                    new VisionStreamSessionDataType
                    {
                        Protocol = request.PreferredProtocol,
                        Uri = "https://example.test/stream",
                        ExpiresAt = DateTimeUtc.MaxValue
                    },
                    request.Endpoint));

            GetStreamEndpointMethodStateResult result = await harness.InvokeGetStreamEndpoint(
                NodeId.Null, requestedProfile, VisionStreamProtocolEnum.WebRtc).ConfigureAwait(false);

            Assert.That(result.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(result.SelectedEndpoint, Is.EqualTo(hls));
            provider.Verify(p => p.GetStreamAsync(
                It.Is<VisionStreamRequest>(r => r.Endpoint == hls && r.ProfileName == expectedProfile),
                It.IsAny<CancellationToken>()), Times.Once);
        }

        [TestCase(true, VisionStreamProtocolEnum.DataChannel, true)]
        [TestCase(false, VisionStreamProtocolEnum.Rtsp, false)]
        [TestCase(true, VisionStreamProtocolEnum.Hls, true)]
        public async Task GetStreamEndpointRefusesReservedOrIneligibleRequestsWithoutALease(
            bool knownEndpoint, VisionStreamProtocolEnum protocol, bool unsupported)
        {
            var provider = new Mock<IVisionMediaProvider>(MockBehavior.Strict);
            var harness = new StreamHarness(provider.Object);
            NodeId endpoint = knownEndpoint ? harness.EndpointNodeId : new NodeId(9999u, 4);

            GetStreamEndpointMethodStateResult result = await harness.InvokeGetStreamEndpoint(
                endpoint, string.Empty, protocol).ConfigureAwait(false);

            Assert.That(result.ServiceResult.StatusCode,
                Is.EqualTo(unsupported ? StatusCodes.BadNotSupported : StatusCodes.BadNotFound));
            provider.Verify(p => p.GetStreamAsync(It.IsAny<VisionStreamRequest>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task GetStreamEndpointReleasesAnInconsistentProviderLease(bool wrongEndpoint)
        {
            var provider = new Mock<IVisionMediaProvider>(MockBehavior.Strict);
            var harness = new StreamHarness(provider.Object);
            var token = ByteString.From([42]);
            provider.Setup(p => p.GetStreamAsync(It.IsAny<VisionStreamRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new VisionStreamLease(ServiceResult.Good, new VisionStreamSessionDataType
                {
                    Protocol = wrongEndpoint ? VisionStreamProtocolEnum.Rtsp : VisionStreamProtocolEnum.Hls,
                    SessionToken = token,
                    Uri = "urn:test:wrong-stream",
                    ExpiresAt = DateTimeUtc.MaxValue
                }, wrongEndpoint ? new NodeId(9999u, 4) : harness.EndpointNodeId));
            provider.Setup(p => p.ReleaseStreamAsync(token, It.IsAny<CancellationToken>()))
                .ReturnsAsync(ServiceResult.Good);

            GetStreamEndpointMethodStateResult result = await harness.InvokeGetStreamEndpoint(
                harness.EndpointNodeId, string.Empty, VisionStreamProtocolEnum.Rtsp).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(result.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.BadInternalError));
                Assert.That(result.SelectedEndpoint.IsNull, Is.True);
            });
            provider.Verify(p => p.ReleaseStreamAsync(token, It.IsAny<CancellationToken>()), Times.Once);
        }

        [TestCase(null)]
        [TestCase(-1)]
        [TestCase(0)]
        public async Task GetStreamEndpointDoesNotReturnALeaseWithoutAFutureExpiry(int? expiryOffset)
        {
            var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var provider = new Mock<IVisionMediaProvider>(MockBehavior.Strict);
            var harness = new StreamHarness(provider.Object, clock);
            var token = ByteString.From([42]);
            provider.Setup(p => p.GetStreamAsync(It.IsAny<VisionStreamRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new VisionStreamLease(ServiceResult.Good, new VisionStreamSessionDataType
                {
                    Protocol = VisionStreamProtocolEnum.Rtsp,
                    SessionToken = token,
                    Uri = "rtsp://example.test/stream",
                    ExpiresAt = expiryOffset is int ticks
                        ? DateTimeUtc.From(clock.GetUtcNow().AddTicks(ticks)) : default
                }, harness.EndpointNodeId));
            provider.Setup(p => p.ReleaseStreamAsync(token, It.IsAny<CancellationToken>()))
                .ReturnsAsync(ServiceResult.Good);

            GetStreamEndpointMethodStateResult result = await harness.InvokeGetStreamEndpoint(
                harness.EndpointNodeId, string.Empty, VisionStreamProtocolEnum.Rtsp).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(result.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.BadInternalError));
                Assert.That(result.SelectedEndpoint.IsNull, Is.True);
            });
            provider.Verify(p => p.ReleaseStreamAsync(token, It.IsAny<CancellationToken>()), Times.Once);
        }

        [Test]
        public async Task GetStreamEndpointReturnsBadInternalErrorWhenProviderThrowsUnexpected()
        {
            var mediaProvider = new Mock<IVisionMediaProvider>();
            mediaProvider
                .Setup(p => p.GetStreamAsync(
                    It.IsAny<VisionStreamRequest>(),
                    It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("provider blew up"));
            var harness = new StreamHarness(mediaProvider.Object);

            GetStreamEndpointMethodStateResult result = await harness.InvokeGetStreamEndpoint(
                harness.EndpointNodeId,
                "default",
                VisionStreamProtocolEnum.Rtsp).ConfigureAwait(false);

            Assert.That(result.ServiceResult.StatusCode,
                Is.EqualTo(StatusCodes.BadInternalError));
        }

        [Test]
        public void GetStreamEndpointPropagatesOperationCanceled()
        {
            var mediaProvider = new Mock<IVisionMediaProvider>();
            mediaProvider
                .Setup(p => p.GetStreamAsync(
                    It.IsAny<VisionStreamRequest>(),
                    It.IsAny<CancellationToken>()))
                .ThrowsAsync(new OperationCanceledException());
            var harness = new StreamHarness(mediaProvider.Object);

            Assert.That(
                async () => await harness.InvokeGetStreamEndpoint(
                    harness.EndpointNodeId,
                    "default",
                    VisionStreamProtocolEnum.Rtsp).ConfigureAwait(false),
                Throws.InstanceOf<OperationCanceledException>(),
                "OperationCanceled must propagate — a caller who cancelled the call must " +
                "not receive a fabricated status code");
        }

        [Test]
        public async Task ReleaseStreamEndpointReturnsBadNotSupportedWhenNoMediaProviderIsRegistered()
        {
            var harness = new StreamHarness(mediaProvider: null);

            ReleaseStreamEndpointMethodStateResult result = await harness.InvokeReleaseStreamEndpoint(
                new ByteString(new byte[] { 1, 2, 3 })).ConfigureAwait(false);

            Assert.That(result.ServiceResult.StatusCode,
                Is.EqualTo(StatusCodes.BadNotSupported));
        }

        [Test]
        public async Task ReleaseStreamEndpointForwardsGoodResultFromProvider()
        {
            var mediaProvider = new Mock<IVisionMediaProvider>();
            mediaProvider
                .Setup(p => p.ReleaseStreamAsync(
                    It.IsAny<ByteString>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(ServiceResult.Good);
            var harness = new StreamHarness(mediaProvider.Object);

            ReleaseStreamEndpointMethodStateResult result = await harness.InvokeReleaseStreamEndpoint(
                new ByteString(new byte[] { 1 })).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(result.ServiceResult), Is.True);
            mediaProvider.Verify(p => p.ReleaseStreamAsync(
                It.IsAny<ByteString>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [Test]
        public async Task ReleaseStreamEndpointReturnsBadInternalErrorWhenProviderThrowsUnexpected()
        {
            var mediaProvider = new Mock<IVisionMediaProvider>();
            mediaProvider
                .Setup(p => p.ReleaseStreamAsync(
                    It.IsAny<ByteString>(),
                    It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("boom"));
            var harness = new StreamHarness(mediaProvider.Object);

            ReleaseStreamEndpointMethodStateResult result = await harness.InvokeReleaseStreamEndpoint(
                ByteString.Empty).ConfigureAwait(false);

            Assert.That(result.ServiceResult.StatusCode,
                Is.EqualTo(StatusCodes.BadInternalError));
        }

        [Test]
        public void ReleaseStreamEndpointPropagatesOperationCanceled()
        {
            var mediaProvider = new Mock<IVisionMediaProvider>();
            mediaProvider
                .Setup(p => p.ReleaseStreamAsync(
                    It.IsAny<ByteString>(),
                    It.IsAny<CancellationToken>()))
                .ThrowsAsync(new OperationCanceledException());
            var harness = new StreamHarness(mediaProvider.Object);

            Assert.That(
                async () => await harness.InvokeReleaseStreamEndpoint(
                    ByteString.Empty).ConfigureAwait(false),
                Throws.InstanceOf<OperationCanceledException>());
        }

        [Test]
        public async Task ConfigureStreamEndpointReturnsBadNotSupportedWhenNoMediaProviderIsRegistered()
        {
            var harness = new StreamHarness(mediaProvider: null);

            ConfigureStreamEndpointMethodStateResult result = await harness.InvokeConfigureStreamEndpoint(
                harness.EndpointNodeId,
                VisionVideoCodecEnum.H264,
                1920, 1080, 30.0, 8_000_000).ConfigureAwait(false);

            Assert.That(result.ServiceResult.StatusCode,
                Is.EqualTo(StatusCodes.BadNotSupported));
        }

        [Test]
        public async Task ConfigureStreamEndpointForwardsConfigurationRequestToProvider()
        {
            var mediaProvider = new Mock<IVisionMediaProvider>();
            mediaProvider
                .Setup(p => p.ConfigureStreamAsync(
                    It.IsAny<VisionStreamConfigurationRequest>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(ServiceResult.Good);
            var harness = new StreamHarness(mediaProvider.Object);

            ConfigureStreamEndpointMethodStateResult result = await harness.InvokeConfigureStreamEndpoint(
                harness.EndpointNodeId,
                VisionVideoCodecEnum.H264,
                1920, 1080, 30.0, 8_000_000).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(result.ServiceResult), Is.True);
            mediaProvider.Verify(p => p.ConfigureStreamAsync(
                It.Is<VisionStreamConfigurationRequest>(r =>
                    r.Endpoint == harness.EndpointNodeId &&
                    r.Codec == VisionVideoCodecEnum.H264 &&
                    r.Width == 1920 &&
                    r.Height == 1080 &&
                    r.FrameRate == 30.0 &&
                    r.Bitrate == 8_000_000),
                It.IsAny<CancellationToken>()), Times.Once);
        }

        [Test]
        public async Task ConfigureStreamEndpointReturnsBadInternalErrorWhenProviderThrowsUnexpected()
        {
            var mediaProvider = new Mock<IVisionMediaProvider>();
            mediaProvider
                .Setup(p => p.ConfigureStreamAsync(
                    It.IsAny<VisionStreamConfigurationRequest>(),
                    It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("boom"));
            var harness = new StreamHarness(mediaProvider.Object);

            ConfigureStreamEndpointMethodStateResult result = await harness.InvokeConfigureStreamEndpoint(
                harness.EndpointNodeId,
                VisionVideoCodecEnum.H265,
                1280, 720, 25.0, 4_000_000).ConfigureAwait(false);

            Assert.That(result.ServiceResult.StatusCode,
                Is.EqualTo(StatusCodes.BadInternalError));
        }

        [Test]
        public void ConfigureStreamEndpointPropagatesOperationCanceled()
        {
            var mediaProvider = new Mock<IVisionMediaProvider>();
            mediaProvider
                .Setup(p => p.ConfigureStreamAsync(
                    It.IsAny<VisionStreamConfigurationRequest>(),
                    It.IsAny<CancellationToken>()))
                .ThrowsAsync(new OperationCanceledException());
            var harness = new StreamHarness(mediaProvider.Object);

            Assert.That(
                async () => await harness.InvokeConfigureStreamEndpoint(
                    harness.EndpointNodeId,
                    VisionVideoCodecEnum.H264,
                    1920, 1080, 30.0, 8_000_000).ConfigureAwait(false),
                Throws.InstanceOf<OperationCanceledException>());
        }

        [Test]
        public async Task SelectEndpointReturnsBadNotSupportedWhenNoMediaProviderIsRegistered()
        {
            var harness = new StreamHarness(mediaProvider: null);

            SelectEndpointMethodStateResult result = await harness.InvokeSelectEndpoint(
                harness.EndpointNodeId, harness.ClipEndpointNodeId).ConfigureAwait(false);

            Assert.That(result.ServiceResult.StatusCode,
                Is.EqualTo(StatusCodes.BadNotSupported));
        }

        [Test]
        public async Task SelectEndpointUpdatesPreferredEndpointsWhenGoodResult()
        {
            var mediaProvider = new Mock<IVisionMediaProvider>();
            mediaProvider
                .Setup(p => p.SelectEndpointAsync(
                    It.IsAny<NodeId>(),
                    It.IsAny<NodeId>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(ServiceResult.Good);
            var harness = new StreamHarness(mediaProvider.Object);

            SelectEndpointMethodStateResult result = await harness.InvokeSelectEndpoint(
                harness.EndpointNodeId, harness.ClipEndpointNodeId).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ServiceResult.IsGood(result.ServiceResult), Is.True);
                Assert.That(harness.Media.PreferredStreamEndpoint!.Value,
                    Is.EqualTo(harness.EndpointNodeId),
                    "a good SelectEndpoint must have written the new preferred stream endpoint");
                Assert.That(harness.Media.PreferredClipEndpoint!.Value,
                    Is.EqualTo(harness.ClipEndpointNodeId),
                    "a good SelectEndpoint must have written the new preferred clip endpoint");
            });
        }

        [TestCase("unknown")]
        [TestCase("wrong-kind")]
        [TestCase("empty-uri")]
        public async Task SelectEndpointRefusesEitherInvalidArgumentWithoutChangingPreferences(string scenario)
        {
            var provider = new Mock<IVisionMediaProvider>(MockBehavior.Strict);
            var harness = new StreamHarness(provider.Object);
            NodeId newStream = harness.AddStream(822u, VisionStreamProtocolEnum.Rtsp);
            NodeId unavailableClip = harness.AddClip(823u, string.Empty);
            harness.Media.PreferredStreamEndpoint!.Value = harness.EndpointNodeId;
            harness.Media.PreferredClipEndpoint!.Value = harness.ClipEndpointNodeId;
            (NodeId invalid, StatusCode expected) = scenario switch
            {
                "unknown" => (new NodeId(9999u, 4), StatusCodes.BadNotFound),
                "wrong-kind" => (harness.EndpointNodeId, StatusCodes.BadTypeMismatch),
                "empty-uri" => (unavailableClip, StatusCodes.BadNotSupported),
                _ => throw new ArgumentOutOfRangeException(nameof(scenario))
            };

            SelectEndpointMethodStateResult result = await harness.InvokeSelectEndpoint(newStream, invalid)
                .ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(result.ServiceResult.StatusCode, Is.EqualTo(expected));
                Assert.That(harness.Media.PreferredStreamEndpoint!.Value, Is.EqualTo(harness.EndpointNodeId));
                Assert.That(harness.Media.PreferredClipEndpoint!.Value, Is.EqualTo(harness.ClipEndpointNodeId));
            });
            provider.Verify(p => p.SelectEndpointAsync(It.IsAny<NodeId>(), It.IsAny<NodeId>(),
                It.IsAny<CancellationToken>()), Times.Never);
        }

        [Test]
        public async Task SelectEndpointReturnsBadInternalErrorWhenProviderThrowsUnexpected()
        {
            var mediaProvider = new Mock<IVisionMediaProvider>();
            mediaProvider
                .Setup(p => p.SelectEndpointAsync(
                    It.IsAny<NodeId>(),
                    It.IsAny<NodeId>(),
                    It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("boom"));
            var harness = new StreamHarness(mediaProvider.Object);

            SelectEndpointMethodStateResult result = await harness.InvokeSelectEndpoint(
                harness.EndpointNodeId, harness.ClipEndpointNodeId).ConfigureAwait(false);

            Assert.That(result.ServiceResult.StatusCode,
                Is.EqualTo(StatusCodes.BadInternalError));
        }

        [Test]
        public void SelectEndpointPropagatesOperationCanceled()
        {
            var mediaProvider = new Mock<IVisionMediaProvider>();
            mediaProvider
                .Setup(p => p.SelectEndpointAsync(
                    It.IsAny<NodeId>(),
                    It.IsAny<NodeId>(),
                    It.IsAny<CancellationToken>()))
                .ThrowsAsync(new OperationCanceledException());
            var harness = new StreamHarness(mediaProvider.Object);

            Assert.That(
                async () => await harness.InvokeSelectEndpoint(
                    harness.EndpointNodeId, harness.ClipEndpointNodeId).ConfigureAwait(false),
                Throws.InstanceOf<OperationCanceledException>());
        }

        private sealed class StreamHarness
        {
            public StreamHarness(IVisionMediaProvider? mediaProvider, TimeProvider? clock = null)
            {
                var server = new Mock<IServerInternal>();
                server.SetupGet(s => s.NamespaceUris).Returns(s_namespaces);
                server.As<ITimeProviderProvider>().SetupGet(s => s.TimeProvider).Returns(clock ?? TimeProvider.System);
                m_context = new NodeCallbackContext(new ServerSystemContext(server.Object));
                SensorNodeId = new NodeId(701u, 4);
                EndpointNodeId = new NodeId(801u, 4);
                ClipEndpointNodeId = new NodeId(802u, 4);
                var sensor = new VisionSensorState(null);
                Media = new VisionMediaManagementState(null)
                {
                    GetStreamEndpoint = new GetStreamEndpointMethodState(null),
                    ReleaseStreamEndpoint = new ReleaseStreamEndpointMethodState(null),
                    ConfigureStreamEndpoint = new ConfigureStreamEndpointMethodState(null),
                    SelectEndpoint = new SelectEndpointMethodState(null),
                    PreferredStreamEndpoint = PropertyState<NodeId>.With<VariantBuilder>(
                        null!, NodeId.Null),
                    PreferredClipEndpoint = PropertyState<NodeId>.With<VariantBuilder>(
                        null!, NodeId.Null)
                };
                sensor.Media = Media;
                m_registration = new SensorRegistration(
                    "cam",
                    SensorNodeId,
                    sensor,
                    VisionSensorModalityEnum.Area2D,
                    VisionRealityKindEnum.Physical,

                    mediaProvider);
                m_registry = new VisionRegistry();
                m_registry.AddSensor(m_registration);
                AddStream(801u, VisionStreamProtocolEnum.Rtsp);
                AddClip(802u, "urn:test:clip");
                var dispatcher = new VisionMethodDispatcher(m_registry, NullLogger.Instance);
                dispatcher.AttachMediaMethods(SensorNodeId, Media);
                m_getStream = Media.GetStreamEndpoint.OnCall;
                m_releaseStream = Media.ReleaseStreamEndpoint.OnCall;
                m_configureStream = Media.ConfigureStreamEndpoint.OnCall;
                m_selectEndpoint = Media.SelectEndpoint.OnCall;
                Assert.Multiple(() =>
                {
                    Assert.That(m_getStream, Is.Not.Null,
                        "AttachMediaMethods must wire a GetStreamEndpoint handler");
                    Assert.That(m_releaseStream, Is.Not.Null);
                    Assert.That(m_configureStream, Is.Not.Null);
                    Assert.That(m_selectEndpoint, Is.Not.Null);
                });
            }

            public NodeId SensorNodeId { get; }

            public NodeId EndpointNodeId { get; }

            public NodeId ClipEndpointNodeId { get; }

            public VisionMediaManagementState Media { get; }

            public NodeId AddStream(uint id, VisionStreamProtocolEnum protocol, string? defaultProfile = null)
            {
                var endpoint = new StreamEndpointState(null)
                {
                    NodeId = new NodeId(id, 4),
                    BrowseName = new QualifiedName("Stream", 4),
                    EndpointUri = PropertyState<string>.With<VariantBuilder>(null!, "urn:test:stream"),
                    StreamProtocol = PropertyState<VisionStreamProtocolEnum>
                        .With<EnumerationBuilder<VisionStreamProtocolEnum>>(null!, protocol)
                };
                if (defaultProfile != null)
                {
                    endpoint.DefaultProfileName = PropertyState<string>.With<VariantBuilder>(null!, defaultProfile);
                }
                m_registration.StreamEndpoints.Add(endpoint);
                return endpoint.NodeId;
            }

            public NodeId AddClip(uint id, string uri)
            {
                var endpoint = new ClipEndpointState(null)
                {
                    NodeId = new NodeId(id, 4),
                    EndpointUri = PropertyState<string>.With<VariantBuilder>(null!, uri)
                };
                m_registration.ClipEndpoints.Add(endpoint);
                return endpoint.NodeId;
            }

            public async Task<GetStreamEndpointMethodStateResult> InvokeGetStreamEndpoint(
                NodeId endpoint, string profileName, VisionStreamProtocolEnum protocol)
            {
                return await m_getStream!(
                    m_context,
                    Media.GetStreamEndpoint!,
                    SensorNodeId,
                    endpoint,
                    profileName,
                    protocol).ConfigureAwait(false);
            }

            public async Task<ReleaseStreamEndpointMethodStateResult> InvokeReleaseStreamEndpoint(
                ByteString sessionToken)
            {
                return await m_releaseStream!(
                    TestCallContext.Create(),
                    Media.ReleaseStreamEndpoint!,
                    SensorNodeId,
                    sessionToken).ConfigureAwait(false);
            }

            public async Task<ConfigureStreamEndpointMethodStateResult> InvokeConfigureStreamEndpoint(
                NodeId endpoint, VisionVideoCodecEnum codec,
                uint width, uint height, double frameRate, uint bitrate)
            {
                return await m_configureStream!(
                    TestCallContext.Create(),
                    Media.ConfigureStreamEndpoint!,
                    SensorNodeId,
                    endpoint,
                    codec,
                    width,
                    height,
                    frameRate,
                    bitrate).ConfigureAwait(false);
            }

            public async Task<SelectEndpointMethodStateResult> InvokeSelectEndpoint(
                NodeId streamEndpoint, NodeId clipEndpoint)
            {
                return await m_selectEndpoint!(
                    TestCallContext.Create(),
                    Media.SelectEndpoint!,
                    SensorNodeId,
                    streamEndpoint,
                    clipEndpoint).ConfigureAwait(false);
            }

            private readonly VisionRegistry m_registry;
            private readonly NodeCallbackContext m_context;
            private readonly SensorRegistration m_registration;

            private static readonly NamespaceTable s_namespaces =
                new([Namespaces.OpcUa, "urn:test:1", "urn:test:2", "urn:test:3", "urn:test:4"]);

            private readonly GetStreamEndpointMethodStateMethodCallHandler? m_getStream;
            private readonly ReleaseStreamEndpointMethodStateMethodCallHandler? m_releaseStream;
            private readonly ConfigureStreamEndpointMethodStateMethodCallHandler? m_configureStream;
            private readonly SelectEndpointMethodStateMethodCallHandler? m_selectEndpoint;
        }
    }
}
