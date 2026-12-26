// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Vision.Client;
using Opc.Ua.Vision.Perception;

namespace Opc.Ua.Vision.Tests
{
    /// <summary>
    /// Tests for <see cref="VisionMediaClient"/> — enumerations, clip and
    /// stream endpoint calls, ReadLatestClip §6.4 status classification.
    /// </summary>
    [TestFixture]
    [Category("Vision")]
    public sealed class VisionMediaClientTests
    {
        [Test]
        public async Task EnumerateClipEndpointsYieldsFromClipEndpointsFolder()
        {
            var harness = new VisionSessionHarness();
            harness.AddChild(harness.MediaNodeId, Perception.BrowseNames.ClipEndpoints,
                harness.ClipEndpointsFolderId);
            harness.AddBrowse(harness.ClipEndpointsFolderId,
                [harness.Ref(harness.ClipEndpointNodeId, "ClipA",
                    Perception.ObjectTypes.ClipEndpointType)]);

            VisionMediaClient media = harness.Client.Media(harness.MediaNodeId);
            var entries = new List<VisionNodeEntry>();
            await foreach (VisionNodeEntry entry in media.EnumerateClipEndpointsAsync())
            {
                entries.Add(entry);
            }

            Assert.That(entries.Count, Is.EqualTo(1));
            Assert.That(entries[0].NodeId, Is.EqualTo(harness.ClipEndpointNodeId));
        }

        [Test]
        public async Task EnumerateStreamEndpointsYieldsFromStreamEndpointsFolder()
        {
            var harness = new VisionSessionHarness();
            harness.AddChild(harness.MediaNodeId, Perception.BrowseNames.StreamEndpoints,
                harness.StreamEndpointsFolderId);
            harness.AddBrowse(harness.StreamEndpointsFolderId,
                [harness.Ref(harness.StreamEndpointNodeId, "StreamA",
                    Perception.ObjectTypes.StreamEndpointType)]);

            VisionMediaClient media = harness.Client.Media(harness.MediaNodeId);
            var entries = new List<VisionNodeEntry>();
            await foreach (VisionNodeEntry entry in media.EnumerateStreamEndpointsAsync())
            {
                entries.Add(entry);
            }

            Assert.That(entries.Count, Is.EqualTo(1));
            Assert.That(entries[0].NodeId, Is.EqualTo(harness.StreamEndpointNodeId));
        }

        [Test]
        public async Task EnumerateClipEndpointsYieldsNothingWhenFolderAbsent()
        {
            var harness = new VisionSessionHarness();

            VisionMediaClient media = harness.Client.Media(harness.MediaNodeId);
            var entries = new List<VisionNodeEntry>();
            await foreach (VisionNodeEntry entry in media.EnumerateClipEndpointsAsync())
            {
                entries.Add(entry);
            }

            Assert.That(entries.Count, Is.EqualTo(0));
        }

        [Test]
        public async Task GetClipReturnsPopulatedResultOnGoodCall()
        {
            var harness = new VisionSessionHarness();
            var descriptor = new VisionImageReferenceDataType
            {
                Uri = "opc.ua://server/clips/latest"
            };
            harness.ConfigureCall(StatusCodes.Good,
                Variant.FromStructure(descriptor),
                new Variant(harness.ClipEndpointNodeId),
                new Variant(ByteString.Empty));

            VisionMediaClient media = harness.Client.Media(harness.MediaNodeId);
            VisionClipResult result = await media.GetClipAsync(
                harness.ClipEndpointNodeId,
                "res-1",
                default,
                VisionClipFormatEnum.Jpeg,
                requestInline: false).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(result.EndpointNodeId, Is.EqualTo(harness.ClipEndpointNodeId));
                Assert.That(result.Image, Is.Not.Null);
                Assert.That(result.Image.Uri, Is.EqualTo("opc.ua://server/clips/latest"));
            });
        }

        [Test]
        public async Task ConfigureStreamEndpointRejectsNullEndpointNodeId()
        {
            var harness = new VisionSessionHarness();
            VisionMediaClient media = harness.Client.Media(harness.MediaNodeId);

            ArgumentException? ex = await Assert.ThrowsAsync<ArgumentException>(async () =>
                await media.ConfigureStreamEndpointAsync(
                    NodeId.Null,
                    VisionVideoCodecEnum.H264,
                    1920, 1080, 30.0, 8_000_000).ConfigureAwait(false));

            Assert.That(ex!.ParamName, Is.EqualTo("streamEndpointNodeId"));
        }

        [Test]
        public async Task GetStreamEndpointRejectsNullProfileName()
        {
            var harness = new VisionSessionHarness();
            VisionMediaClient media = harness.Client.Media(harness.MediaNodeId);

            ArgumentNullException? ex = await Assert.ThrowsAsync<ArgumentNullException>(async () =>
                await media.GetStreamEndpointAsync(
                    harness.StreamEndpointNodeId,
                    null!,
                    VisionStreamProtocolEnum.Rtsp).ConfigureAwait(false));

            Assert.That(ex!.ParamName, Is.EqualTo("profileName"));
        }

        [Test]
        public async Task ConfigureStreamEndpointDoesNotThrowOnGoodCall()
        {
            var harness = new VisionSessionHarness();
            harness.ConfigureCall(StatusCodes.Good);

            VisionMediaClient media = harness.Client.Media(harness.MediaNodeId);

            await Assert.DoesNotThrowAsync(async () =>
                await media.ConfigureStreamEndpointAsync(
                    harness.StreamEndpointNodeId,
                    VisionVideoCodecEnum.H264,
                    1920, 1080, 30.0, 8_000_000).ConfigureAwait(false));
            await Task.CompletedTask.ConfigureAwait(false);
        }

        [Test]
        public async Task ReleaseStreamEndpointDoesNotThrowOnGoodCall()
        {
            var harness = new VisionSessionHarness();
            harness.ConfigureCall(StatusCodes.Good);

            VisionMediaClient media = harness.Client.Media(harness.MediaNodeId);

            await Assert.DoesNotThrowAsync(async () =>
                await media.ReleaseStreamEndpointAsync(
                    ByteString.Empty).ConfigureAwait(false));
            await Task.CompletedTask.ConfigureAwait(false);
        }

        [Test]
        public async Task SelectEndpointDoesNotThrowOnGoodCall()
        {
            var harness = new VisionSessionHarness();
            harness.ConfigureCall(StatusCodes.Good);

            VisionMediaClient media = harness.Client.Media(harness.MediaNodeId);

            await Assert.DoesNotThrowAsync(async () =>
                await media.SelectEndpointAsync(
                    harness.StreamEndpointNodeId,
                    harness.ClipEndpointNodeId).ConfigureAwait(false));
            await Task.CompletedTask.ConfigureAwait(false);
        }

        [Test]
        public async Task ReadLatestClipRejectsNullEndpointNodeId()
        {
            var harness = new VisionSessionHarness();
            VisionMediaClient media = harness.Client.Media(harness.MediaNodeId);

            ArgumentException? ex = await Assert.ThrowsAsync<ArgumentException>(async () =>
                await media.ReadLatestClipAsync(NodeId.Null).ConfigureAwait(false));

            Assert.That(ex!.ParamName, Is.EqualTo("clipEndpointNodeId"));
        }

        [Test]
        public async Task ReadLatestClipReturnsAvailableWhenStatusGood()
        {
            var harness = new VisionSessionHarness();
            harness.AddValueChild(harness.ClipEndpointNodeId, Perception.BrowseNames.LatestClip,
                new(2400u, 3), new Variant(new ByteString(new byte[] { 1, 2, 3 })));

            VisionMediaClient media = harness.Client.Media(harness.MediaNodeId);
            VisionInlineClipReading reading = await media.ReadLatestClipAsync(
                harness.ClipEndpointNodeId).ConfigureAwait(false);

            Assert.That(reading.State, Is.EqualTo(VisionInlineClipState.Available));
        }

        [TestCase("missing")]
        [TestCase("wrong-type")]
        [TestCase("empty")]
        public async Task ReadLatestClipDoesNotReportMissingOrMalformedBytesAsAvailable(string mode)
        {
            var harness = new VisionSessionHarness();
            if (mode != "missing")
            {
                Variant body = mode == "wrong-type" ? Variant.From("not an image") : Variant.From(ByteString.Empty);
                harness.AddValueChild(harness.ClipEndpointNodeId, Perception.BrowseNames.LatestClip,
                    new(2400u, 3), body);
            }

            VisionInlineClipReading reading = await harness.Client.Media(harness.MediaNodeId)
                .ReadLatestClipAsync(harness.ClipEndpointNodeId).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(reading.Bytes.IsEmpty, Is.True);
                Assert.That(reading.State, Is.EqualTo(mode switch
                {
                    "missing" => VisionInlineClipState.InlineDisabled,
                    "wrong-type" => VisionInlineClipState.Faulted,
                    _ => VisionInlineClipState.NotYetAvailable
                }));
                Assert.That(reading.StatusCode, Is.EqualTo(mode switch
                {
                    "missing" => StatusCodes.BadNotSupported,
                    "wrong-type" => StatusCodes.BadTypeMismatch,
                    _ => StatusCodes.BadNoDataAvailable
                }));
            });
        }

        [TestCase("valid")]
        [TestCase("digest-algorithm")]
        [TestCase("digest")]
        [TestCase("size")]
        [TestCase("time")]
        public async Task ReadLatestClipEnvelopeRejectsInconsistentGoodData(string mode)
        {
            var harness = new VisionSessionHarness();
            var node = new NodeId(2450u, 3);
            harness.AddChild(harness.ClipEndpointNodeId, Perception.BrowseNames.LatestClipEnvelope, node);
            DateTimeUtc acquisition = new DateTime(2026, 8, 31, 12, 0, 0, DateTimeKind.Utc);
            var envelope = new VisionClipEnvelopeDataType
            {
                Image = new VisionImageReferenceDataType
                {
                    AcquisitionId = "fixture",
                    DigestAlgorithm = mode == "digest-algorithm" ? "unrecognized" : "SHA-256",
                    Digest = mode == "digest" ? ByteString.From([42]) :
                        ByteString.From(Convert.FromBase64String("A5BYxvLAy0ksUzsKTRTvd8wPeKvMztUofYShogEc+4E=")),
                    SizeBytes = mode == "size" ? 4u : 3u,
                    Timestamp = acquisition
                },
                Bytes = ByteString.From([1, 2, 3])
            };
            DateTimeUtc timestamp = mode == "time" ? DateTimeUtc.MinValue : acquisition;
            harness.Session.Setup(s => s.ReadAsync(
                    It.IsAny<RequestHeader>(), 0, TimestampsToReturn.Both,
                    It.Is<ArrayOf<ReadValueId>>(nodes => nodes.Count == 1 && nodes[0].NodeId == node),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ReadResponse
                {
                    ResponseHeader = new ResponseHeader(),
                    Results = [new DataValue(Variant.FromStructure(envelope), StatusCodes.Good, timestamp, acquisition)]
                });

            VisionClipEnvelopeReading reading = await harness.Client.Media(harness.MediaNodeId)
                .ReadLatestClipEnvelopeAsync(harness.ClipEndpointNodeId).ConfigureAwait(false);

            if (mode == "valid")
            {
                Assert.Multiple(() =>
                {
                    Assert.That(reading.State, Is.EqualTo(VisionInlineClipState.Available));
                    Assert.That(reading.Envelope?.Image.AcquisitionId, Is.EqualTo("fixture"));
                    Assert.That(reading.Envelope?.Bytes, Is.EqualTo(envelope.Bytes));
                });
            }
            else
            {
                Assert.Multiple(() =>
                {
                    Assert.That(reading.State, Is.EqualTo(VisionInlineClipState.Faulted));
                    Assert.That(reading.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));
                    Assert.That(reading.Envelope, Is.Null);
                });
            }
        }

        [Test]
        public async Task ReadLatestClipReturnsNotYetAvailableForBadNoDataAvailable()
        {
            var harness = new VisionSessionHarness();
            harness.AddChild(harness.ClipEndpointNodeId, Perception.BrowseNames.LatestClip,
                new NodeId(2400u, 3));
            harness.AddValueStatus(new NodeId(2400u, 3),
                StatusCodes.BadNoDataAvailable);

            VisionMediaClient media = harness.Client.Media(harness.MediaNodeId);
            VisionInlineClipReading reading = await media.ReadLatestClipAsync(
                harness.ClipEndpointNodeId).ConfigureAwait(false);

            Assert.That(reading.State, Is.EqualTo(VisionInlineClipState.NotYetAvailable));
        }

        [Test]
        public async Task ReadLatestClipReturnsInlineDisabledForBadNotSupported()
        {
            var harness = new VisionSessionHarness();
            harness.AddChild(harness.ClipEndpointNodeId, Perception.BrowseNames.LatestClip,
                new NodeId(2400u, 3));
            harness.AddValueStatus(new NodeId(2400u, 3),
                StatusCodes.BadNotSupported);

            VisionMediaClient media = harness.Client.Media(harness.MediaNodeId);
            VisionInlineClipReading reading = await media.ReadLatestClipAsync(
                harness.ClipEndpointNodeId).ConfigureAwait(false);

            Assert.That(reading.State, Is.EqualTo(VisionInlineClipState.InlineDisabled));
        }

        [Test]
        public async Task ReadLatestClipReturnsOverflowForBadEncodingLimitsExceeded()
        {
            var harness = new VisionSessionHarness();
            harness.AddChild(harness.ClipEndpointNodeId, Perception.BrowseNames.LatestClip,
                new NodeId(2400u, 3));
            harness.AddValueStatus(new NodeId(2400u, 3),
                StatusCodes.BadEncodingLimitsExceeded);

            VisionMediaClient media = harness.Client.Media(harness.MediaNodeId);
            VisionInlineClipReading reading = await media.ReadLatestClipAsync(
                harness.ClipEndpointNodeId).ConfigureAwait(false);

            Assert.That(reading.State, Is.EqualTo(VisionInlineClipState.Overflow));
        }

        [Test]
        public async Task ReadLatestClipReturnsFaultedForOtherBadStatuses()
        {
            var harness = new VisionSessionHarness();
            harness.AddChild(harness.ClipEndpointNodeId, Perception.BrowseNames.LatestClip,
                new NodeId(2400u, 3));
            harness.AddValueStatus(new NodeId(2400u, 3),
                StatusCodes.BadDeviceFailure);

            VisionMediaClient media = harness.Client.Media(harness.MediaNodeId);
            VisionInlineClipReading reading = await media.ReadLatestClipAsync(
                harness.ClipEndpointNodeId).ConfigureAwait(false);

            Assert.That(reading.State, Is.EqualTo(VisionInlineClipState.Faulted));
        }

        [Test]
        public async Task ReadLatestClipMetadataRejectsNullEndpointNodeId()
        {
            var harness = new VisionSessionHarness();
            VisionMediaClient media = harness.Client.Media(harness.MediaNodeId);

            ArgumentException? ex = await Assert.ThrowsAsync<ArgumentException>(async () =>
                await media.ReadLatestClipMetadataAsync(NodeId.Null)
                    .ConfigureAwait(false));

            Assert.That(ex!.ParamName, Is.EqualTo("clipEndpointNodeId"));
        }

        [Test]
        public void ConstructorRejectsNullMediaNodeId()
        {
            var harness = new VisionSessionHarness();

            Assert.Throws<ArgumentException>(() =>
                harness.Client.Media(NodeId.Null));
        }
    }
}
