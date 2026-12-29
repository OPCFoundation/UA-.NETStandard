// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server;
using Opc.Ua.Vision.Perception;
using Opc.Ua.Vision.Server;

namespace Opc.Ua.Vision.Tests
{
    /// <summary>
    /// Verifies the different limits and status codes for GetClip and published clip values.
    /// </summary>
    [TestFixture]
    public sealed class VisionMediaGatingTests
    {
        [TestCase(true)]
        [TestCase(false)]
        public async Task GetClipRejectsBothOrNeitherSelectorBeforeCallingProvider(bool specifyBoth)
        {
            var provider = new Mock<IVisionMediaProvider>(MockBehavior.Strict);
            var harness = new MediaHarness(111, 511, true, 4096, provider.Object);

            GetClipMethodStateResult result = await harness.InvokeGetClip(
                harness.EndpointNodeId,
                specifyBoth ? "result-1" : string.Empty,
                requestInline: false,
                specifyBoth ? DateTimeUtc.Now : DateTimeUtc.MinValue).ConfigureAwait(false);

            Assert.That(result.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument));
            provider.Verify(p => p.GetClipAsync(It.IsAny<VisionClipRequest>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task GetClipPrefersAnEligibleEndpointThenUsesDeterministicOrder(bool preferEligible)
        {
            var provider = new Mock<IVisionMediaProvider>(MockBehavior.Strict);
            var harness = new MediaHarness(112, 512, true, 4096, provider.Object);
            ClipEndpointState first = harness.AddClip(510, "A", VisionClipFormatEnum.Png);
            ClipEndpointState foreignFormat = harness.AddClip(509, "A", VisionClipFormatEnum.Jpeg);
            harness.Media.PreferredClipEndpoint!.Value = preferEligible
                ? harness.EndpointNodeId
                : foreignFormat.NodeId;
            NodeId expected = preferEligible ? harness.EndpointNodeId : first.NodeId;
            provider.Setup(p => p.GetClipAsync(It.IsAny<VisionClipRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((VisionClipRequest request, CancellationToken _) => new VisionClipResult(
                    ServiceResult.Good, new VisionImageReferenceDataType { Uri = "urn:test:clip" },
                    request.Endpoint, default));

            GetClipMethodStateResult result = await harness.InvokeGetClip(
                NodeId.Null, "result-1", requestInline: false).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(result.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(result.SelectedEndpoint, Is.EqualTo(expected));
            });
            provider.Verify(p => p.GetClipAsync(
                It.Is<VisionClipRequest>(request => request.Endpoint == expected),
                It.IsAny<CancellationToken>()), Times.Once);
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task GetClipRejectsAnUnknownOrIncompatibleExplicitEndpoint(bool sameSensor)
        {
            var provider = new Mock<IVisionMediaProvider>(MockBehavior.Strict);
            var harness = new MediaHarness(113, 513, true, 4096, provider.Object);
            ClipEndpointState jpeg = harness.AddClip(514, "Jpeg", VisionClipFormatEnum.Jpeg);
            GetClipMethodStateResult result = await harness.InvokeGetClip(
                sameSensor ? jpeg.NodeId : new NodeId(515u, 4), "result-1", requestInline: false)
                .ConfigureAwait(false);

            Assert.That(result.ServiceResult.StatusCode,
                Is.EqualTo(sameSensor ? StatusCodes.BadNotSupported : StatusCodes.BadNotFound));
            provider.Verify(p => p.GetClipAsync(It.IsAny<VisionClipRequest>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }

        [Test]
        public async Task GetClipDoesNotReturnAnImageForADifferentProviderEndpoint()
        {
            var provider = new Mock<IVisionMediaProvider>(MockBehavior.Strict);
            var harness = new MediaHarness(114, 515, true, 4096, provider.Object);
            provider.Setup(p => p.GetClipAsync(It.IsAny<VisionClipRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new VisionClipResult(ServiceResult.Good,
                    new VisionImageReferenceDataType { Uri = "urn:test:different-clip" }, new NodeId(516u, 4), default));

            GetClipMethodStateResult result = await harness.InvokeGetClip(
                harness.EndpointNodeId, "result-1", requestInline: false).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(result.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.BadInternalError));
                Assert.That(result.SelectedEndpoint.IsNull, Is.True);
            });
        }

        [TestCase(0u, false)]
        [TestCase(4096u, true)]
        public async Task GetClipUsesTheSizeLimitEvenWhenInlinePublicationIsDisabled(uint limit, bool expectInline)
        {
            var mediaProvider = new Mock<IVisionMediaProvider>(MockBehavior.Strict);
            mediaProvider.Setup(p => p.GetClipAsync(It.IsAny<VisionClipRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new VisionClipResult(ServiceResult.Good,
                    new VisionImageReferenceDataType { Uri = "urn:test:clip", Timestamp = s_acquisition },
                    default, ByteString.From([1, 2, 3])));
            var harness = new MediaHarness(
                sensorId: 101, endpointId: 501, inlineDeliveryEnabled: false, maxInlineClipSize: limit,
                mediaProvider.Object);

            GetClipMethodStateResult result = await harness.InvokeGetClip(
                endpoint: harness.EndpointNodeId,
                resultId: "any",
                requestInline: true).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(result.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(result.InlineImage.IsEmpty, Is.EqualTo(!expectInline));
                Assert.That(result.Image.Uri, Is.EqualTo("urn:test:clip"));
                Assert.That(harness.Clip.LatestClip!.StatusCode, Is.EqualTo(StatusCodes.BadNotSupported));
                Assert.That(harness.Clip.LatestClipMetadata!.Value.Uri, Is.EqualTo("urn:test:clip"));
                Assert.That(harness.Clip.LatestClipMetadata.Timestamp, Is.EqualTo(s_acquisition));
            });
            mediaProvider.Verify(p => p.GetClipAsync(
                It.Is<VisionClipRequest>(request => request.RequestInline == expectInline),
                It.IsAny<CancellationToken>()), Times.Once);
        }

        [Test]
        public async Task GetClipWithRequestInlineFalseIsAllowedEvenWhenInlineDeliveryDisabled()
        {
            var mediaProvider = new Mock<IVisionMediaProvider>();
            mediaProvider
                .Setup(p => p.GetClipAsync(It.IsAny<VisionClipRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new VisionClipResult(
                    ServiceResult.Good,
                    new VisionImageReferenceDataType { Uri = "urn:test:clip" },
                    default,
                    default));
            var harness = new MediaHarness(
                sensorId: 102, endpointId: 502, inlineDeliveryEnabled: false, maxInlineClipSize: 4096,
                mediaProvider.Object);

            GetClipMethodStateResult result = await harness.InvokeGetClip(
                endpoint: harness.EndpointNodeId,
                resultId: "any",
                requestInline: false).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ServiceResult.IsGood(result.ServiceResult), Is.True);
                Assert.That(result.InlineImage.IsNull, Is.True,
                    "A caller that did not request inline delivery must not receive inline bytes on the way out.");
            });
        }

        [Test]
        public async Task GetClipWithInlineEnabledAndPayloadWithinLimitReturnsInlineBytes()
        {
            byte[] payload = new byte[512];
            var mediaProvider = new Mock<IVisionMediaProvider>();
            mediaProvider
                .Setup(p => p.GetClipAsync(It.IsAny<VisionClipRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new VisionClipResult(
                    ServiceResult.Good,
                    new VisionImageReferenceDataType { Uri = "urn:test:clip" },
                    default,
                    ByteString.From(payload)));
            var harness = new MediaHarness(
                sensorId: 103, endpointId: 503, inlineDeliveryEnabled: true, maxInlineClipSize: 4096,
                mediaProvider.Object);

            GetClipMethodStateResult result = await harness.InvokeGetClip(
                endpoint: harness.EndpointNodeId,
                resultId: "any",
                requestInline: true).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ServiceResult.IsGood(result.ServiceResult), Is.True);
                Assert.That(result.InlineImage.IsNull, Is.False);
                Assert.That(result.InlineImage.Length, Is.EqualTo(512));
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task OversizeClipKeepsAUsableReferenceAndMarksThePublishedInlineValueOverflow(bool useServerLimit)
        {
            byte[] payload = new byte[8192];
            var mediaProvider = new Mock<IVisionMediaProvider>();
            mediaProvider
                .Setup(p => p.GetClipAsync(It.IsAny<VisionClipRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new VisionClipResult(
                    ServiceResult.Good,
                    new VisionImageReferenceDataType
                    {
                        Uri = "urn:test:big-clip",
                        Timestamp = s_acquisition,
                        SizeBytes = (uint)payload.Length
                    },
                    default,
                    ByteString.From(payload)));
            var harness = new MediaHarness(
                sensorId: 104, endpointId: 504, inlineDeliveryEnabled: true,
                maxInlineClipSize: useServerLimit ? 16384u : 4096u, mediaProvider.Object,
                serverInlineLimit: useServerLimit ? 4096 : 0);

            GetClipMethodStateResult result = await harness.InvokeGetClip(
                endpoint: harness.EndpointNodeId,
                resultId: "any",
                requestInline: true).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(result.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(result.InlineImage.IsNull, Is.True,
                    "Overflow must null the inline image so a naive client does not read partial bytes.");
                Assert.That(result.Image.Uri, Is.EqualTo("urn:test:big-clip"));
                Assert.That(harness.Clip.LatestClip!.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
                Assert.That(harness.Clip.LatestClip.Value.IsEmpty, Is.True);
                Assert.That(harness.Clip.LatestClip.Timestamp, Is.EqualTo(s_acquisition));
                Assert.That(harness.Clip.LatestClipMetadata!.Value.Uri, Is.EqualTo("urn:test:big-clip"));
                Assert.That(harness.Clip.LatestClipMetadata.Timestamp, Is.EqualTo(s_acquisition));
            });
        }

        [Test]
        public async Task GetClipWithNoMediaProviderReturnsBadNotSupported()
        {
            var harness = new MediaHarness(
                sensorId: 105, endpointId: 505, inlineDeliveryEnabled: true, maxInlineClipSize: 4096,
                mediaProvider: null);

            GetClipMethodStateResult result = await harness.InvokeGetClip(
                endpoint: harness.EndpointNodeId,
                resultId: "any",
                requestInline: true).ConfigureAwait(false);

            Assert.That(result.ServiceResult.StatusCode,
                Is.EqualTo(StatusCodes.BadNotSupported));
        }

        [Test]
        public async Task GetClipWhenProviderThrowsUnexpectedExceptionReturnsBadInternalError()
        {
            var mediaProvider = new Mock<IVisionMediaProvider>();
            mediaProvider
                .Setup(p => p.GetClipAsync(It.IsAny<VisionClipRequest>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("boom"));
            var harness = new MediaHarness(
                sensorId: 106, endpointId: 506, inlineDeliveryEnabled: true, maxInlineClipSize: 4096,
                mediaProvider.Object);

            GetClipMethodStateResult result = await harness.InvokeGetClip(
                endpoint: harness.EndpointNodeId,
                resultId: "any",
                requestInline: true).ConfigureAwait(false);

            Assert.That(result.ServiceResult.StatusCode,
                Is.EqualTo(StatusCodes.BadInternalError));
        }

        [Test]
        public void GetClipWhenProviderThrowsOperationCanceledPropagates()
        {
            var mediaProvider = new Mock<IVisionMediaProvider>();
            mediaProvider
                .Setup(p => p.GetClipAsync(It.IsAny<VisionClipRequest>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new OperationCanceledException());
            var harness = new MediaHarness(
                sensorId: 107, endpointId: 507, inlineDeliveryEnabled: true, maxInlineClipSize: 4096,
                mediaProvider.Object);

            Assert.That(
                async () => await harness.InvokeGetClip(
                    endpoint: harness.EndpointNodeId,
                    resultId: "any",
                    requestInline: true).ConfigureAwait(false),
                Throws.InstanceOf<OperationCanceledException>());
        }

        [Test]
        public async Task GetClipPublishesTheEncodedFrameOnLatestClipAndItsDescriptorOnLatestClipMetadata()
        {
            byte[] payload = [1, 2, 3, 4, 5, 6, 7, 8];
            var descriptor = new VisionImageReferenceDataType
            {
                Uri = "opcua-inline://cell/frames/42",
                Width = 612u,
                Height = 512u
            };
            var mediaProvider = new Mock<IVisionMediaProvider>();
            mediaProvider
                .Setup(p => p.GetClipAsync(It.IsAny<VisionClipRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new VisionClipResult(
                    ServiceResult.Good, descriptor, default, ByteString.From(payload)));
            var harness = new MediaHarness(
                sensorId: 108, endpointId: 508, inlineDeliveryEnabled: true, maxInlineClipSize: 4096,
                mediaProvider.Object);

            Assert.That(harness.Clip.LatestClip!.StatusCode, Is.EqualTo(StatusCodes.Good),
                "Precondition: the harness starts with an unpublished LatestClip.");

            await harness.InvokeGetClip(
                endpoint: harness.EndpointNodeId,
                resultId: "42",
                requestInline: true).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(harness.Clip.LatestClip!.Value.IsNull, Is.False,
                    "A clip the Server has just encoded is by definition the latest one; leaving LatestClip " +
                    "unwritten makes a consumer that reads the published frame first wait forever.");
                Assert.That(harness.Clip.LatestClip!.Value.Length, Is.EqualTo(payload.Length));
                Assert.That(StatusCode.IsGood(harness.Clip.LatestClip!.StatusCode), Is.True);
                Assert.That(harness.Clip.LatestClipMetadata!.Value, Is.Not.Null);
                Assert.That(harness.Clip.LatestClipMetadata!.Value.Uri, Is.EqualTo("opcua-inline://cell/frames/42"),
                    "The descriptor beside the published frame is how a consumer learns which image the " +
                    "detections are expressed in.");
                Assert.That(harness.Clip.LatestClipMetadata!.Value.Width, Is.EqualTo(612u));
                Assert.That(StatusCode.IsGood(harness.Clip.LatestClipMetadata!.StatusCode), Is.True);
            });
        }

        [Test]
        public async Task HistoricalGetClipDoesNotReplaceTheLatestAcquisition()
        {
            var provider = new Mock<IVisionMediaProvider>(MockBehavior.Strict);
            var harness = new MediaHarness(115, 517, true, 4096, provider.Object);
            var newest = new VisionImageReferenceDataType
            {
                Uri = "urn:test:newest",
                AcquisitionId = "newest",
                Timestamp = s_acquisition
            };
            var historical = new VisionImageReferenceDataType
            {
                Uri = "urn:test:historical",
                AcquisitionId = "historical",
                Timestamp = new DateTime(2026, 8, 30, 12, 0, 0, DateTimeKind.Utc)
            };
            ByteString latestBytes = ByteString.From([4, 5, 6]);
            provider.SetupSequence(p => p.GetClipAsync(It.IsAny<VisionClipRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new VisionClipResult(ServiceResult.Good, newest, NodeId.Null, latestBytes))
                .ReturnsAsync(new VisionClipResult(ServiceResult.Good, historical, NodeId.Null, ByteString.From([1])));

            await harness.InvokeGetClip(harness.EndpointNodeId, "newest", requestInline: true).ConfigureAwait(false);
            GetClipMethodStateResult result = await harness.InvokeGetClip(
                harness.EndpointNodeId, "historical", requestInline: true).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(result.Image.AcquisitionId, Is.EqualTo("historical"));
                Assert.That(harness.Clip.LatestClipMetadata!.Value.AcquisitionId, Is.EqualTo("newest"));
                Assert.That(harness.Clip.LatestClip!.Value, Is.EqualTo(latestBytes));
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ClipEnvelopePairsIdenticalBytesWithTheCurrentAcquisition(bool corruptSecondDigest)
        {
            var provider = new Mock<IVisionMediaProvider>(MockBehavior.Strict);
            var harness = new MediaHarness(116, 518, true, 4096, provider.Object);
            ByteString bytes = ByteString.From([1, 2, 3]);
            ByteString digest = ByteString.From(Convert.FromBase64String("A5BYxvLAy0ksUzsKTRTvd8wPeKvMztUofYShogEc+4E="));
            var first = new VisionImageReferenceDataType
            {
                Uri = "urn:test:first",
                AcquisitionId = "first",
                DigestAlgorithm = "SHA-256",
                Digest = digest,
                Timestamp = s_acquisition,
                SizeBytes = (uint)bytes.Length
            };
            var second = new VisionImageReferenceDataType
            {
                Uri = "urn:test:second",
                AcquisitionId = "second",
                DigestAlgorithm = "SHA-256",
                Digest = corruptSecondDigest ? ByteString.From([42]) : digest,
                Timestamp = s_acquisition,
                SizeBytes = (uint)bytes.Length
            };
            provider.SetupSequence(p => p.GetClipAsync(It.IsAny<VisionClipRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new VisionClipResult(ServiceResult.Good, first, NodeId.Null, bytes))
                .ReturnsAsync(new VisionClipResult(ServiceResult.Good, second, NodeId.Null, bytes));

            await harness.InvokeGetClip(harness.EndpointNodeId, "first", requestInline: true).ConfigureAwait(false);
            VisionClipEnvelopeDataType? envelope = harness.Clip.LatestClipEnvelope!.Value;
            Assert.That(envelope, Is.Not.Null);
            Assert.That(envelope!.Image.AcquisitionId, Is.EqualTo("first"));

            await harness.InvokeGetClip(harness.EndpointNodeId, "second", requestInline: true).ConfigureAwait(false);
            BaseDataVariableState<VisionClipEnvelopeDataType> variable = harness.Clip.LatestClipEnvelope!;
            Assert.Multiple(() =>
            {
                Assert.That(variable.Timestamp, Is.EqualTo(s_acquisition));
                Assert.That(variable.StatusCode,
                    Is.EqualTo(corruptSecondDigest ? StatusCodes.BadSecurityChecksFailed : StatusCodes.Good));
                if (!corruptSecondDigest)
                {
                    Assert.That(variable.Value.Image.AcquisitionId, Is.EqualTo("second"));
                    Assert.That(variable.Value.Bytes, Is.EqualTo(bytes));
                    Assert.That(harness.Clip.LatestClipMetadata!.Value.AcquisitionId, Is.EqualTo("second"));
                }
                else
                {
                    Assert.That(variable.Value, Is.Null);
                }
            });
        }

        /// <summary>
        /// A reference-only caller cannot erase another subscriber's bytes for the same frame.
        /// </summary>
        [TestCase("first", true)]
        [TestCase("next", false)]
        public async Task ReferenceOnlyGetClipPreservesOnlyTheSameAcquisition(string nextId, bool same)
        {
            var provider = new Mock<IVisionMediaProvider>(MockBehavior.Strict);
            var harness = new MediaHarness(118, 520, true, 4096, provider.Object);
            ByteString bytes = ByteString.From([1, 2, 3]);
            var first = new VisionImageReferenceDataType
            {
                Uri = "urn:test:first",
                AcquisitionId = "first",
                Timestamp = s_acquisition,
                DigestAlgorithm = "SHA-256",
                Digest = ByteString.From(Convert.FromBase64String("A5BYxvLAy0ksUzsKTRTvd8wPeKvMztUofYShogEc+4E=")),
                SizeBytes = (uint)bytes.Length
            };
            var next = (VisionImageReferenceDataType)first.Clone();
            next.AcquisitionId = nextId;
            provider.SetupSequence(p => p.GetClipAsync(It.IsAny<VisionClipRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new VisionClipResult(ServiceResult.Good, first, NodeId.Null, bytes))
                .ReturnsAsync(new VisionClipResult(ServiceResult.Good, next, NodeId.Null, default));

            await harness.InvokeGetClip(harness.EndpointNodeId, "first", requestInline: true).ConfigureAwait(false);
            GetClipMethodStateResult result = await harness.InvokeGetClip(
                harness.EndpointNodeId, nextId, requestInline: false).ConfigureAwait(false);

            Assert.That(result.InlineImage.IsNull, Is.True);
            Assert.That(harness.Clip.LatestClipMetadata!.Value.AcquisitionId, Is.EqualTo(nextId));
            StatusCode expected = same ? StatusCodes.Good : StatusCodes.BadNoDataAvailable;
            Assert.That(harness.Clip.LatestClip!.StatusCode, Is.EqualTo(expected));
            Assert.That(harness.Clip.LatestClipEnvelope!.StatusCode, Is.EqualTo(expected));
            if (same)
            {
                Assert.That(harness.Clip.LatestClip.Value, Is.EqualTo(bytes));
                Assert.That(harness.Clip.LatestClipEnvelope.Value.Bytes, Is.EqualTo(bytes));
            }
            else
            {
                Assert.That(harness.Clip.LatestClip.Value.IsEmpty, Is.True);
                Assert.That(harness.Clip.LatestClipEnvelope.Value, Is.Null);
            }
        }

        [Test]
        public async Task ReusingProviderBuffersDoesNotChangeTheReturnedOrPublishedAcquisition()
        {
            byte[] pixels = [1, 2, 3];
            byte[] digest = Convert.FromBase64String("A5BYxvLAy0ksUzsKTRTvd8wPeKvMztUofYShogEc+4E=");
            ByteString expectedBytes = ByteString.From(pixels.AsSpan());
            ByteString expectedDigest = ByteString.From(digest.AsSpan());
            var descriptor = new VisionImageReferenceDataType
            {
                Uri = "urn:test:first",
                AcquisitionId = "first",
                DigestAlgorithm = "SHA-256",
                Digest = ByteString.From(digest),
                Timestamp = s_acquisition,
                SizeBytes = (uint)pixels.Length
            };
            var provider = new Mock<IVisionMediaProvider>(MockBehavior.Strict);
            provider.Setup(p => p.GetClipAsync(It.IsAny<VisionClipRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new VisionClipResult(
                    ServiceResult.Good, descriptor, NodeId.Null, ByteString.From(pixels)));
            var harness = new MediaHarness(117, 519, true, 4096, provider.Object);

            GetClipMethodStateResult result = await harness.InvokeGetClip(
                harness.EndpointNodeId, "first", requestInline: true).ConfigureAwait(false);
            descriptor.Uri = "urn:test:next";
            descriptor.AcquisitionId = "next";
            pixels[0] = 4;
            digest[0] ^= 0xff;

            Assert.Multiple(() =>
            {
                Assert.That(result.Image.Uri, Is.EqualTo("urn:test:first"));
                Assert.That(result.InlineImage, Is.EqualTo(expectedBytes));
                Assert.That(harness.Clip.LatestClip!.Value, Is.EqualTo(expectedBytes));
                Assert.That(harness.Clip.LatestClipMetadata!.Value.AcquisitionId, Is.EqualTo("first"));
                Assert.That(harness.Clip.LatestClipMetadata.Value.Digest, Is.EqualTo(expectedDigest));
                Assert.That(harness.Clip.LatestClipEnvelope!.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(harness.Clip.LatestClipEnvelope.Value.Image.AcquisitionId, Is.EqualTo("first"));
                Assert.That(harness.Clip.LatestClipEnvelope.Value.Bytes, Is.EqualTo(expectedBytes));
            });
        }

        [Test]
        public async Task GetClipDoesNotPublishLatestClipWhenThePayloadOverflowsTheInlineLimit()
        {
            byte[] payload = new byte[8192];
            var mediaProvider = new Mock<IVisionMediaProvider>();
            mediaProvider
                .Setup(p => p.GetClipAsync(It.IsAny<VisionClipRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new VisionClipResult(
                    ServiceResult.Good,
                    new VisionImageReferenceDataType { Uri = "urn:test:big-clip" },
                    default,
                    ByteString.From(payload)));
            var harness = new MediaHarness(
                sensorId: 109, endpointId: 509, inlineDeliveryEnabled: true, maxInlineClipSize: 4096,
                mediaProvider.Object);

            await harness.InvokeGetClip(
                endpoint: harness.EndpointNodeId,
                resultId: "any",
                requestInline: true).ConfigureAwait(false);

            Assert.That(harness.Clip.LatestClip!.Value.IsNull, Is.True,
                "A clip the Server refused to deliver must not be published as the latest one.");
        }

        [Test]
        public async Task GetClipDoesNotPublishLatestClipWhenInlineDeliveryIsDisabled()
        {
            var mediaProvider = new Mock<IVisionMediaProvider>();
            mediaProvider
                .Setup(p => p.GetClipAsync(It.IsAny<VisionClipRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new VisionClipResult(
                    ServiceResult.Good,
                    new VisionImageReferenceDataType { Uri = "urn:test:clip" },
                    default,
                    ByteString.From([1, 2, 3, 4])));
            var harness = new MediaHarness(
                sensorId: 110, endpointId: 510, inlineDeliveryEnabled: false, maxInlineClipSize: 4096,
                mediaProvider.Object);

            GetClipMethodStateResult result = await harness.InvokeGetClip(
                endpoint: harness.EndpointNodeId,
                resultId: "any",
                requestInline: false).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(result.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(result.InlineImage.IsEmpty, Is.True);
                Assert.That(result.Image.Uri, Is.EqualTo("urn:test:clip"));
                Assert.That(harness.Clip.LatestClip!.Value.IsNull, Is.True,
                    "LatestClip is the inline channel, so a Server with inline delivery off must leave it alone.");
            });
        }

        [Test]
        public void ClipEndpointExposesLatestClipMetadataAlongsideLatestClipInlineDeliveryEnabledAndMaxInlineSize()
        {
            var clip = new ClipEndpointState(null)
            {
                InlineDeliveryEnabled = PropertyState<bool>.With<VariantBuilder>(null!, false),
                MaxInlineClipSize = PropertyState<uint>.With<VariantBuilder>(null!, 1024u),
                LatestClip = BaseDataVariableState<ByteString>.With<VariantBuilder>(null!),
                LatestClipMetadata = BaseDataVariableState<VisionImageReferenceDataType>.With<StructureBuilder<VisionImageReferenceDataType>>(null!)
            };

            Assert.Multiple(() =>
            {
                Assert.That(clip.InlineDeliveryEnabled, Is.Not.Null);
                Assert.That(clip.MaxInlineClipSize, Is.Not.Null);
                Assert.That(clip.LatestClip, Is.Not.Null,
                    "The inline byte channel must remain present on the type surface even when it is administratively disabled.");
                Assert.That(clip.LatestClipMetadata, Is.Not.Null,
                    "The metadata channel is the fallback that clients read when inline delivery is off.");
            });
        }

        private static readonly DateTimeUtc s_acquisition = new DateTime(2026, 8, 31, 12, 0, 0, DateTimeKind.Utc);

        private sealed class MediaHarness
        {
            public MediaHarness(
                uint sensorId,
                uint endpointId,
                bool inlineDeliveryEnabled,
                uint maxInlineClipSize,
                IVisionMediaProvider? mediaProvider,
                int serverInlineLimit = 0)
            {
                m_context = CreateContext(serverInlineLimit);
                SensorNodeId = new NodeId(sensorId, 4);
                EndpointNodeId = new NodeId(endpointId, 4);
                var sensor = new VisionSensorState(null);
                var media = new VisionMediaManagementState(null)
                {
                    GetClip = new GetClipMethodState(null),
                    PreferredClipEndpoint = PropertyState<NodeId>.With<VariantBuilder>(null!)
                };
                var clip = new ClipEndpointState(null)
                {
                    NodeId = EndpointNodeId,
                    BrowseName = new QualifiedName("A", 4),
                    EndpointUri = PropertyState<string>.With<VariantBuilder>(null!, "urn:test:clip"),
                    ClipFormat = PropertyState<VisionClipFormatEnum>.With<EnumerationBuilder<VisionClipFormatEnum>>(
                        null!, VisionClipFormatEnum.Png),
                    InlineDeliveryEnabled = PropertyState<bool>.With<VariantBuilder>(null!, inlineDeliveryEnabled),
                    MaxInlineClipSize = PropertyState<uint>.With<VariantBuilder>(null!, maxInlineClipSize),
                    LatestClip = BaseDataVariableState<ByteString>.With<VariantBuilder>(null!),
                    LatestClipMetadata = BaseDataVariableState<VisionImageReferenceDataType>
                        .With<StructureBuilder<VisionImageReferenceDataType>>(null!),
                    LatestClipEnvelope = BaseDataVariableState<VisionClipEnvelopeDataType>
                        .With<StructureBuilder<VisionClipEnvelopeDataType>>(null!)
                };

                var registration = new SensorRegistration(
                    "cam",
                    SensorNodeId,
                    sensor,
                    VisionSensorModalityEnum.Area2D,
                    VisionRealityKindEnum.Physical,

                    mediaProvider);
                registration.ClipEndpoints.Add(clip);
                sensor.Media = media;
                Clip = clip;

                m_registry = new VisionRegistry();
                m_registry.AddSensor(registration);
                var dispatcher = new VisionMethodDispatcher(m_registry, NullLogger.Instance);
                dispatcher.AttachMediaMethods(SensorNodeId, media);
                m_getClip = media.GetClip.OnCall;
                Assert.That(m_getClip, Is.Not.Null,
                    "AttachMediaMethods must wire an OnCall handler onto GetClip.");
                Media = media;
            }

            public NodeId SensorNodeId { get; }

            public NodeId EndpointNodeId { get; }

            public VisionMediaManagementState Media { get; }

            public ClipEndpointState Clip { get; }

            public ClipEndpointState AddClip(uint id, string name, VisionClipFormatEnum format)
            {
                if (!m_registry.TryGetSensor(SensorNodeId, out SensorRegistration? registration) ||
                    registration == null)
                {
                    throw new InvalidOperationException("The fixture sensor is not registered.");
                }
                var clip = new ClipEndpointState(null)
                {
                    NodeId = new NodeId(id, 4),
                    BrowseName = new QualifiedName(name, 4),
                    EndpointUri = PropertyState<string>.With<VariantBuilder>(null!, "urn:test:clip"),
                    ClipFormat = PropertyState<VisionClipFormatEnum>.With<EnumerationBuilder<VisionClipFormatEnum>>(
                        null!, format)
                };
                registration.ClipEndpoints.Add(clip);
                return clip;
            }

            public async Task<GetClipMethodStateResult> InvokeGetClip(
                NodeId endpoint, string resultId, bool requestInline, DateTimeUtc timestamp = default)
            {
                return await m_getClip!(
                    new NodeCallbackContext(m_context),
                    Media.GetClip!,
                    SensorNodeId,
                    endpoint,
                    resultId,
                    timestamp,
                    VisionClipFormatEnum.Png,
                    requestInline).ConfigureAwait(false);
            }

            private static ISystemContext CreateContext(int serverInlineLimit)
            {
                if (serverInlineLimit == 0)
                {
                    return Mock.Of<ISystemContext>(context => context.NamespaceUris == s_namespaces);
                }
                ITelemetryContext telemetry = Opc.Ua.Tests.NUnitTelemetryContext.Create();
                ServiceMessageContext message = ServiceMessageContext.Create(telemetry);
                message.MaxByteStringLength = serverInlineLimit;
                var server = new Mock<IServerInternal>();
                server.SetupGet(s => s.Telemetry).Returns(telemetry);
                server.SetupGet(s => s.NamespaceUris).Returns(s_namespaces);
                server.SetupGet(s => s.ServerUris).Returns(message.ServerUris);
                server.SetupGet(s => s.TypeTree).Returns(new TypeTable(s_namespaces));
                server.SetupGet(s => s.Factory).Returns(message.Factory);
                server.SetupGet(s => s.MessageContext).Returns(message);
                return new ServerSystemContext(server.Object);
            }

            private readonly VisionRegistry m_registry;
            private readonly ISystemContext m_context;
            private readonly GetClipMethodStateMethodCallHandler? m_getClip;
            private static readonly NamespaceTable s_namespaces =
                new([Namespaces.OpcUa, "urn:test:1", "urn:test:2", "urn:test:3", "urn:test:4"]);
        }
    }
}
