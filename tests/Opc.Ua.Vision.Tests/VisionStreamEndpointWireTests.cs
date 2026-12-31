// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Tests;
using Opc.Ua.Vision.Client;
using Opc.Ua.Vision.Perception;
using Opc.Ua.Vision.Server;
using Opc.Ua.Vision.Server.Builders;
using static Opc.Ua.Vision.Tests.VisionSignedWireFixture;

namespace Opc.Ua.Vision.Tests
{
    /// <summary>
    /// Exercises the hosted media dispatcher. The provider supplies leases, not
    /// preferred IDs: those are read back from the server on the signed session.
    /// </summary>
    [TestFixture]
    [Category("Vision")]
    [Category("Integration")]
    [NonParallelizable]
    public sealed class VisionStreamEndpointWireTests
    {
        [Test]
        public Task SignedSelectionControlsTheNextLease()
        {
            return WithMediaAsync(async wire =>
        {
            await wire.SelectAsync(wire.Second, NodeId.Null, (wire.Second, wire.Clip)).ConfigureAwait(false);
            await wire.CheckDefaultLeaseAsync(wire.Second, "detail", k_detailUri).ConfigureAwait(false);
            await wire.SelectAsync(NodeId.Null, wire.SecondClip, (wire.Second, wire.SecondClip)).ConfigureAwait(false);
            await wire.SelectAsync(wire.First, wire.Clip, wire.Initial).ConfigureAwait(false);
            await wire.CheckDefaultLeaseAsync(wire.First, "overview", k_overviewUri).ConfigureAwait(false);
        });
        }

        [Test]
        public Task SignedSelectionRefusalPreservesBothPointers()
        {
            return WithMediaAsync(async wire =>
        {
            var missing = new NodeId("not-registered", wire.First.NamespaceIndex);
            ReadResponse probe = await wire.Session.ReadAsync(null, 0, TimestampsToReturn.Neither,
                [new ReadValueId { NodeId = missing, AttributeId = Attributes.NodeClass }], wire.Token)
                .ConfigureAwait(false);
            Assert.That(probe.ResponseHeader!.ServiceResult, Is.EqualTo(StatusCodes.Good));
            Assert.That(probe.Results, Has.Count.EqualTo(1));
            Assert.That(probe.Results[0].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));

            CallResponse unknown = await wire.RefuseAsync(missing, NodeId.Null, StatusCodes.BadNotFound)
                .ConfigureAwait(false);
            await wire.RefuseAsync(wire.Clip, NodeId.Null, StatusCodes.BadTypeMismatch).ConfigureAwait(false);
            await wire.RefuseAsync(wire.Second, missing, StatusCodes.BadNotFound).ConfigureAwait(false);
            CallResponse foreign = await wire.RefuseAsync(wire.Foreign, NodeId.Null, StatusCodes.BadNotFound)
                .ConfigureAwait(false);
            // Diagnostic indices are meaningful only together with their response's string table.
            TestContext.Out.WriteLine("Unknown / foreign: operation diagnostics " +
                $"{unknown.DiagnosticInfos.Count}/{foreign.DiagnosticInfos.Count}, argument diagnostics " +
                $"{unknown.Results[0].InputArgumentDiagnosticInfos.Count}/" +
                $"{foreign.Results[0].InputArgumentDiagnosticInfos.Count}, strings " +
                $"{unknown.ResponseHeader!.StringTable.Count}/{foreign.ResponseHeader!.StringTable.Count}.");
            Assert.Multiple(() =>
            {
                Assert.That(foreign.ResponseHeader.StringTable, Is.EqualTo(unknown.ResponseHeader.StringTable));
                Assert.That(foreign.ResponseHeader.ServiceDiagnostics,
                    Is.EqualTo(unknown.ResponseHeader.ServiceDiagnostics));
                Assert.That(foreign.DiagnosticInfos, Is.EqualTo(unknown.DiagnosticInfos));
                Assert.That(foreign.Results[0].InputArgumentResults,
                    Is.EqualTo(unknown.Results[0].InputArgumentResults));
                Assert.That(foreign.Results[0].InputArgumentDiagnosticInfos,
                    Is.EqualTo(unknown.Results[0].InputArgumentDiagnosticInfos));
            });

            await wire.RefuseAsync(NodeId.Null, missing, StatusCodes.BadNotFound).ConfigureAwait(false);
            await wire.RefuseAsync(missing, wire.SecondClip, StatusCodes.BadNotFound).ConfigureAwait(false);
            await wire.RefuseAsync(wire.Second, wire.First, StatusCodes.BadTypeMismatch).ConfigureAwait(false);
            await wire.RefuseAsync(wire.Clip, wire.SecondClip, StatusCodes.BadTypeMismatch).ConfigureAwait(false);
            await wire.ChangeBothAndRestoreAsync().ConfigureAwait(false);
        });
        }

        [Test]
        public Task SignedSelectionRejectsEmptyUrisInEitherSlot()
        {
            return WithMediaAsync(async wire =>
        {
            await wire.RefuseAsync(wire.EmptyStream, NodeId.Null, StatusCodes.BadNotSupported).ConfigureAwait(false);
            await wire.RefuseAsync(NodeId.Null, wire.EmptyClip, StatusCodes.BadNotSupported).ConfigureAwait(false);
            await wire.RefuseAsync(wire.EmptyStream, wire.SecondClip, StatusCodes.BadNotSupported)
                .ConfigureAwait(false);
            await wire.RefuseAsync(wire.Second, wire.EmptyClip, StatusCodes.BadNotSupported).ConfigureAwait(false);
            await wire.ChangeBothAndRestoreAsync().ConfigureAwait(false);
        });
        }

        [Test]
        public Task SignedProviderRefusalDoesNotCommitEitherPreference()
        {
            return WithMediaAsync(async wire =>
        {
            wire.Provider.Setup(p => p.SelectEndpointAsync(wire.Second, wire.SecondClip,
                It.IsAny<CancellationToken>())).ReturnsAsync(StatusCodes.BadInvalidState);
            await wire.SelectWithProviderRefusalAsync().ConfigureAwait(false);
            // A different valid request must still be processed normally.
            await wire.SelectAsync(wire.Second, NodeId.Null, (wire.Second, wire.Clip)).ConfigureAwait(false);
            await wire.SelectAsync(wire.First, wire.Clip, wire.Initial).ConfigureAwait(false);
        });
        }

        [Test]
        public Task SignedLeaseRejectsNonLocalAndIncompatibleEndpoints()
        {
            return WithMediaAsync(async wire =>
        {
            await wire.RefuseLeaseAsync(wire.Foreign, VisionStreamProtocolEnum.Rtsp, StatusCodes.BadNotFound)
                .ConfigureAwait(false);
            await wire.RefuseLeaseAsync(wire.Clip, VisionStreamProtocolEnum.Rtsp, StatusCodes.BadNotFound)
                .ConfigureAwait(false);
            await wire.RefuseLeaseAsync(wire.First, VisionStreamProtocolEnum.Hls, StatusCodes.BadNotSupported)
                .ConfigureAwait(false);
            await wire.CheckDefaultLeaseAsync(wire.First, "overview", k_overviewUri).ConfigureAwait(false);
        });
        }

        [Test]
        public Task SignedReservedProtocolDoesNotCreateALease()
        {
            return WithMediaAsync(async wire =>
        {
            NodeId type = ExpandedNodeId.ToNodeId(Perception.DataTypeIds.VisionStreamProtocolEnum,
                wire.Session.NamespaceUris);
            ReadResponse response = await wire.Session.ReadAsync(null, 0, TimestampsToReturn.Neither,
                [new ReadValueId { NodeId = type, AttributeId = Attributes.DataTypeDefinition }], wire.Token)
                .ConfigureAwait(false);
            Assert.That(response.ResponseHeader!.ServiceResult, Is.EqualTo(StatusCodes.Good));
            Assert.That(response.Results, Has.Count.EqualTo(1));
            Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(response.Results[0].WrappedValue.TryGetStructure<EnumDefinition>(
                out EnumDefinition? definition), Is.True);
            long literal = definition!.Fields.ToArray()!.Single(f => f.Name == "DataChannel").Value;
            Assert.That(literal, Is.EqualTo((long)VisionStreamProtocolEnum.DataChannel));

            uint[] before = await wire.ReadSessionCountsAsync().ConfigureAwait(false);
            Assert.That(before, Is.EqualTo(new uint[3]));
            await wire.RefuseLeaseAsync(NodeId.Null, (VisionStreamProtocolEnum)literal, StatusCodes.BadNotSupported)
                .ConfigureAwait(false);
            Assert.That(await wire.ReadSessionCountsAsync().ConfigureAwait(false), Is.EqualTo(before));
            await wire.CheckDefaultLeaseAsync(wire.First, "overview", k_overviewUri).ConfigureAwait(false);
        }, publishCounts: true);
        }

        [Test]
        public Task SignedReaderCannotSelectConfigureOrLease()
        {
            return WithMediaAsync(async wire =>
        {
            await wire.RefuseAsync(wire.Second, wire.SecondClip, StatusCodes.BadUserAccessDenied)
                .ConfigureAwait(false);
            await wire.ConfigureAsync(VisionVideoCodecEnum.H264, 1280, 720, 30, 4_000_000,
                StatusCodes.BadUserAccessDenied).ConfigureAwait(false);
            await wire.CheckInitialSettingsAsync().ConfigureAwait(false);
            Assert.That(await wire.ReadPreferencesAsync().ConfigureAwait(false), Is.EqualTo(wire.Initial));
            wire.Provider.VerifyNoOtherCalls();
            await wire.RefuseLeaseAsync(wire.First, VisionStreamProtocolEnum.Rtsp, StatusCodes.BadUserAccessDenied)
                .ConfigureAwait(false);
        }, readOnly: true);
        }

        [TestCase(VisionVideoCodecEnum.H264, 1280u, 720u, 30.0, 4_000_000u)]
        [TestCase(VisionVideoCodecEnum.H265, 0u, 0u, 0.0, 0u)]
        public Task SignedConfigureForwardsAllSixInputs(
            VisionVideoCodecEnum codec, uint width, uint height, double rate, uint bitrate)
        {
            return WithMediaAsync(async wire =>
            {
                await wire.ConfigureAsync(codec, width, height, rate, bitrate, StatusCodes.Good).ConfigureAwait(false);
                var expected = new VisionStreamConfigurationRequest(wire.First, codec, width, height, rate, bitrate);
                wire.Provider.Verify(p => p.ConfigureStreamAsync(expected, It.IsAny<CancellationToken>()), Times.Once);
                wire.Provider.VerifyNoOtherCalls();
                Assert.That(await wire.ReadPreferencesAsync().ConfigureAwait(false), Is.EqualTo(wire.Initial));
            });
        }

        private static Task WithMediaAsync(Func<Wire, Task> test, bool readOnly = false, bool publishCounts = false)
        {
            return WithSessionAsync(
                context => Configure(context, readOnly, publishCounts),
                async (session, provider, ct) =>
                {
                    var wire = new Wire(session, provider, ct);
                    await wire.DiscoverAsync(readOnly).ConfigureAwait(false);
                    await test(wire).ConfigureAwait(false);
                });
        }

        private static Mock<IVisionMediaProvider> Configure(
            IVisionBuildContext context, bool readOnly, bool publishCounts)
        {
            var provider = new Mock<IVisionMediaProvider>(MockBehavior.Strict);
            provider.Setup(p => p.SelectEndpointAsync(It.IsAny<NodeId>(), It.IsAny<NodeId>(),
                It.IsAny<CancellationToken>())).ReturnsAsync(ServiceResult.Good);
            provider.Setup(p => p.ConfigureStreamAsync(It.IsAny<VisionStreamConfigurationRequest>(),
                It.IsAny<CancellationToken>())).ReturnsAsync(ServiceResult.Good);

            context.Nodes.AddImageSensor("Left", sensor => sensor.WithSensorId("left")
                .AddStreamEndpoint("Overview", ep => Stream(ep, "overview", k_overviewUri))
                .AddStreamEndpoint("Zoom", ep => Stream(ep, "detail", k_detailUri))
                .AddStreamEndpoint("Offline", ep => Stream(ep, "offline", string.Empty))
                .AddClipEndpoint("Still", ep => Clip(ep, "still", "https://left.test/still"))
                .AddClipEndpoint("Crop", ep => Clip(ep, "crop", "https://left.test/crop"))
                .AddClipEndpoint("Unavailable", ep => Clip(ep, "unavailable", string.Empty))
                .UseMediaProvider(provider.Object))
                .AddImageSensor("Right", sensor => sensor.WithSensorId("right")
                    .AddStreamEndpoint("Overview", ep => Stream(ep, "right", "rtsp://right.test/overview")));

            var sensors = new List<BaseInstanceState>();
            context.Root.Sensors!.GetChildren(context.Context, sensors);
            VisionMediaManagementState media = sensors.OfType<ImageSensorState>()
                .Single(s => s.BrowseName.Name == "Left").Media!;
            media.CreateOrReplacePreferredStreamEndpoint(context.Context, null).Value =
                ChildId(media.StreamEndpoints!, "Overview", context.Context);
            media.CreateOrReplacePreferredClipEndpoint(context.Context, null).Value =
                ChildId(media.ClipEndpoints!, "Still", context.Context);
            if (publishCounts)
            {
                var streams = new List<BaseInstanceState>();
                media.StreamEndpoints!.GetChildren(context.Context, streams);
                foreach (StreamEndpointState stream in streams.OfType<StreamEndpointState>())
                {
                    stream.CreateOrReplaceActiveSessions(context.Context, null).Value = 0;
                }
            }

            // The signed fixture connects anonymously. Keep the namespace read-only
            // and grant Call on just this object and these four method instances.
            NodeState[] targets = [media, media.SelectEndpoint!, media.ConfigureStreamEndpoint!,
                media.GetStreamEndpoint!, media.ReleaseStreamEndpoint!];
            foreach (NodeState node in targets)
            {
                node.RolePermissions =
                [
                    new RolePermissionType
                    {
                        RoleId = Ua.ObjectIds.WellKnownRole_Anonymous,
                        Permissions = (uint)(PermissionType.Browse |
                            PermissionType.Read |
                            PermissionType.ReadRolePermissions |
                            (readOnly ? 0 : PermissionType.Call))
                    }
                ];
            }
            return provider;

            static void Stream(IVisionStreamEndpointBuilder ep, string name, string uri) =>
                ep.WithEndpointId(name).WithEndpointUri(uri).WithProtocol(VisionStreamProtocolEnum.Rtsp)
                    .WithProtocolVersion("1.0").WithDefaultProfileName(name).WithState(VisionEndpointStateEnum.Ready)
                    .WithCodec(VisionVideoCodecEnum.H264).WithResolution(1280, 720).WithFrameRate(25)
                    .WithBitrate(4_000_000);

            static void Clip(IVisionClipEndpointBuilder ep, string name, string uri) =>
                ep.WithEndpointId(name).WithEndpointUri(uri).WithClipFormat(VisionClipFormatEnum.Jpeg)
                    .WithState(VisionEndpointStateEnum.Ready);
        }

        private sealed class Wire(ManagedSession session, Mock<IVisionMediaProvider> provider, CancellationToken ct)
        {
            public ManagedSession Session { get; } = session;
            public Mock<IVisionMediaProvider> Provider { get; } = provider;
            public CancellationToken Token { get; } = ct;
            public NodeId First { get; private set; }
            public NodeId Second { get; private set; }
            public NodeId Foreign { get; private set; }
            public NodeId Clip { get; private set; }
            public NodeId SecondClip { get; private set; }
            public NodeId EmptyStream { get; private set; }
            public NodeId EmptyClip { get; private set; }
            public (NodeId Stream, NodeId Clip) Initial => (First, Clip);

            public async Task DiscoverAsync(bool readOnly)
            {
                Assert.That(Session.Identity.TokenType, Is.EqualTo(UserTokenType.Anonymous));
                Assert.That(Session.SessionId.IsNull, Is.False);
                DataValue claims = await Session.ReadValueAsync(
                    Ua.VariableIds.Server_ServerCapabilities_ServerProfileArray, Token).ConfigureAwait(false);
                Assert.That(claims.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(claims.WrappedValue.TryGetValue(out ArrayOf<string> profiles), Is.True);
                // A plain media provider is not a qualified facet implementation.
                Assert.That(profiles.ToArray(), Does.Not.Contain(VisionConformanceUris.Facets.EndpointConfig));
                Assert.That(profiles.ToArray(), Does.Not.Contain(VisionConformanceUris.Facets.MediaRtsp));

                ushort instance = checked((ushort)Session.NamespaceUris.GetIndex(
                    VisionServerOptions.DefaultInstanceNamespaceUri));
                NodeId folder = await m_client.GetSensorsFolderIdAsync(Token).ConfigureAwait(false);
                ArrayOf<NodeId> sensors = await ResolveAsync(folder, ["Left", "Right"], instance)
                    .ConfigureAwait(false);
                m_media = await m_client.Sensor(sensors[0]).OpenMediaAsync(Token).ConfigureAwait(false)
                    ?? throw new AssertionException("Left sensor has no media object.");
                VisionMediaClient right = await m_client.Sensor(sensors[1]).OpenMediaAsync(Token).ConfigureAwait(false)
                    ?? throw new AssertionException("Right sensor has no media object.");
                Assert.That(right.MediaNodeId, Is.Not.EqualTo(m_media.MediaNodeId));
                ushort vision = VisionNamespaceIndex(Session);
                ArrayOf<NodeId> members = await ResolveAsync(m_media.MediaNodeId,
                    ["StreamEndpoints", "ClipEndpoints", "PreferredStreamEndpoint", "PreferredClipEndpoint",
                        "SelectEndpoint", "ConfigureStreamEndpoint", "GetStreamEndpoint", "ReleaseStreamEndpoint"],
                    vision).ConfigureAwait(false);
                m_preferences = [members[2], members[3]];
                m_select = members[4];
                m_configure = members[5];
                m_get = members[6];
                await CheckGrantsAsync([m_media.MediaNodeId, m_select, m_configure, m_get, members[7]], readOnly)
                    .ConfigureAwait(false);

                ArrayOf<NodeId> streams = await ResolveAsync(members[0], ["Overview", "Zoom", "Offline"], instance)
                    .ConfigureAwait(false);
                ArrayOf<NodeId> clips = await ResolveAsync(members[1], ["Still", "Crop", "Unavailable"], instance)
                    .ConfigureAwait(false);
                (First, Second, EmptyStream) = (streams[0], streams[1], streams[2]);
                (Clip, SecondClip, EmptyClip) = (clips[0], clips[1], clips[2]);
                NodeId other = (await ResolveAsync(right.MediaNodeId, ["StreamEndpoints"], vision)
                    .ConfigureAwait(false))[0];
                Foreign = (await ResolveAsync(other, ["Overview"], instance).ConfigureAwait(false))[0];
                Assert.That(new[] { First, Second, EmptyStream, Clip, SecondClip, EmptyClip, Foreign }, Is.Unique);
                await CheckStreamAsync(First, k_overviewUri, "overview").ConfigureAwait(false);
                await CheckStreamAsync(Second, k_detailUri, "detail").ConfigureAwait(false);
                await CheckStreamAsync(Foreign, "rtsp://right.test/overview", "right").ConfigureAwait(false);
                await CheckStreamAsync(EmptyStream, string.Empty, "offline").ConfigureAwait(false);
                await CheckClipAsync(Clip, "https://left.test/still").ConfigureAwait(false);
                await CheckClipAsync(SecondClip, "https://left.test/crop").ConfigureAwait(false);
                await CheckClipAsync(EmptyClip, string.Empty).ConfigureAwait(false);
                await CheckInitialSettingsAsync().ConfigureAwait(false);
                Assert.That(await ReadPreferencesAsync().ConfigureAwait(false), Is.EqualTo(Initial));
                Provider.VerifyNoOtherCalls();
            }

            public async Task<(NodeId Stream, NodeId Clip)> ReadPreferencesAsync()
            {
                ArrayOf<DataValue> pair = await ReadAsync(m_preferences).ConfigureAwait(false);
                Assert.That(pair[0].WrappedValue.TryGetValue(out NodeId stream), Is.True);
                Assert.That(pair[1].WrappedValue.TryGetValue(out NodeId clip), Is.True);
                return (stream, clip);
            }

            public async Task<uint[]> ReadSessionCountsAsync()
            {
                var counts = new List<uint>();
                foreach (NodeId id in new[] { First, Second, EmptyStream })
                {
                    NodeId counter = await m_client.Operations.ResolveChildAsync(id, "ActiveSessions", Token)
                        .ConfigureAwait(false);
                    if (!counter.IsNull)
                    {
                        ArrayOf<DataValue> values = await ReadAsync([counter]).ConfigureAwait(false);
                        Assert.That(values[0].WrappedValue.TryGetValue(out uint count), Is.True);
                        counts.Add(count);
                    }
                }
                return counts.ToArray();
            }

            public async Task SelectAsync(NodeId stream, NodeId clip, (NodeId, NodeId) expected)
            {
                await CallAsync(m_select, StatusCodes.Good, Variant.From(stream), Variant.From(clip))
                    .ConfigureAwait(false);
                Assert.That(await ReadPreferencesAsync().ConfigureAwait(false), Is.EqualTo(expected));
                Provider.Verify(p => p.SelectEndpointAsync(stream, clip, It.IsAny<CancellationToken>()), Times.Once);
                Provider.VerifyNoOtherCalls();
            }

            public async Task ChangeBothAndRestoreAsync()
            {
                await SelectAsync(Second, SecondClip, (Second, SecondClip)).ConfigureAwait(false);
                await SelectAsync(First, Clip, Initial).ConfigureAwait(false);
            }

            public async Task SelectWithProviderRefusalAsync()
            {
                await CallAsync(m_select, StatusCodes.BadInvalidState, Variant.From(Second), Variant.From(SecondClip))
                    .ConfigureAwait(false);
                Provider.Verify(p => p.SelectEndpointAsync(Second, SecondClip, It.IsAny<CancellationToken>()),
                    Times.Once);
                Provider.VerifyNoOtherCalls();
                Assert.That(await ReadPreferencesAsync().ConfigureAwait(false), Is.EqualTo(Initial));
            }

            public async Task<CallResponse> RefuseAsync(NodeId stream, NodeId clip, StatusCode status)
            {
                (NodeId, NodeId) before = await ReadPreferencesAsync().ConfigureAwait(false);
                Assert.That(before, Is.EqualTo(Initial));
                CallResponse response = await CallAsync(m_select, status, Variant.From(stream), Variant.From(clip))
                    .ConfigureAwait(false);
                Assert.That(await ReadPreferencesAsync().ConfigureAwait(false), Is.EqualTo(before));
                Provider.VerifyNoOtherCalls();
                return response;
            }

            public Task<CallResponse> ConfigureAsync(
                VisionVideoCodecEnum codec, uint width, uint height, double rate, uint bitrate, StatusCode status)
            {
                return CallAsync(
                    m_configure, status, Variant.From(First), Variant.From((int)codec), Variant.From(width),
                    Variant.From(height), Variant.From(rate), Variant.From(bitrate));
            }

            public async Task RefuseLeaseAsync(NodeId endpoint, VisionStreamProtocolEnum protocol, StatusCode status)
            {
                await CallAsync(m_get, status, Variant.From(endpoint), Variant.From(string.Empty),
                    Variant.From((int)protocol)).ConfigureAwait(false);
                Assert.That(await ReadPreferencesAsync().ConfigureAwait(false), Is.EqualTo(Initial));
                Provider.VerifyNoOtherCalls();
            }

            public async Task CheckDefaultLeaseAsync(NodeId expected, string profile, string uri)
            {
                var active = new ConcurrentDictionary<ByteString, NodeId>();
                var expiry = DateTimeUtc.From(new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero));
                Provider.Setup(p => p.GetStreamAsync(It.IsAny<VisionStreamRequest>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync((VisionStreamRequest request, CancellationToken _) =>
                    {
                        var token = ByteString.From(Guid.NewGuid().ToByteArray());
                        active[token] = request.Endpoint;
                        return new VisionStreamLease(ServiceResult.Good, new VisionStreamSessionDataType
                        {
                            SessionToken = token,
                            Uri = request.Endpoint == First ? k_overviewUri : k_detailUri,
                            Protocol = VisionStreamProtocolEnum.Rtsp,
                            ExpiresAt = expiry
                        }, request.Endpoint);
                    });
                Provider.Setup(p => p.ReleaseStreamAsync(It.IsAny<ByteString>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync((ByteString token, CancellationToken cancellation) =>
                    {
                        active.TryRemove(token, out _);
                        return ServiceResult.Good;
                    });
                VisionStreamLeaseResult lease = await m_media.GetStreamLeaseAsync(
                    NodeId.Null, string.Empty, VisionStreamProtocolEnum.Rtsp, Token).ConfigureAwait(false);
                try
                {
                    Assert.That(lease.EndpointNodeId, Is.EqualTo(expected));
                    Assert.That(lease.Session.Protocol, Is.EqualTo(VisionStreamProtocolEnum.Rtsp));
                    Assert.That(lease.Session.Uri, Is.EqualTo(uri));
                    Assert.That(lease.Session.ExpiresAt, Is.EqualTo(expiry));
                    Assert.That(lease.Session.SessionToken.IsEmpty, Is.False);
                    Assert.That(active.Single(), Is.EqualTo(new KeyValuePair<ByteString, NodeId>(
                        lease.Session.SessionToken, expected)));
                    var request = new VisionStreamRequest(expected, profile, VisionStreamProtocolEnum.Rtsp);
                    Provider.Verify(p => p.GetStreamAsync(request, It.IsAny<CancellationToken>()), Times.Once);
                }
                finally
                {
                    await m_media.ReleaseStreamEndpointAsync(lease.Session.SessionToken, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                Assert.That(active, Is.Empty);
                Provider.Verify(p => p.ReleaseStreamAsync(lease.Session.SessionToken, It.IsAny<CancellationToken>()),
                    Times.Once);
                Provider.VerifyNoOtherCalls();
                Assert.That(await ReadPreferencesAsync().ConfigureAwait(false), Is.EqualTo((expected, Clip)));
            }

            public Task CheckInitialSettingsAsync()
            {
                return CheckValuesAsync(First,
                ["Codec", "Width", "Height", "FrameRate", "Bitrate", "State"],
                [Variant.From((int)VisionVideoCodecEnum.H264), Variant.From(1280u), Variant.From(720u),
                    Variant.From(25.0), Variant.From(4_000_000u), Variant.From((int)VisionEndpointStateEnum.Ready)]);
            }

            private Task CheckStreamAsync(NodeId id, string uri, string profile)
            {
                return CheckValuesAsync(id,
                ["EndpointUri", "StreamProtocol", "DefaultProfileName", "State"],
                [Variant.From(uri), Variant.From((int)VisionStreamProtocolEnum.Rtsp), Variant.From(profile),
                    Variant.From((int)VisionEndpointStateEnum.Ready)]);
            }

            private Task CheckClipAsync(NodeId id, string uri)
            {
                return CheckValuesAsync(id,
                ["EndpointUri", "ClipFormat"],
                [Variant.From(uri), Variant.From((int)VisionClipFormatEnum.Jpeg)]);
            }

            private async Task CheckValuesAsync(NodeId parent, ArrayOf<string> names, Variant[] expected)
            {
                ArrayOf<NodeId> nodes = await ResolveAsync(parent, names, VisionNamespaceIndex(Session))
                    .ConfigureAwait(false);
                ArrayOf<DataValue> values = await ReadAsync(nodes).ConfigureAwait(false);
                for (int i = 0; i < names.Count; i++)
                {
                    Assert.That(values[i].WrappedValue, Is.EqualTo(expected[i]), names[i]);
                }
            }

            private async Task<ArrayOf<NodeId>> ResolveAsync(NodeId parent, ArrayOf<string> names, ushort ns)
            {
                ArrayOf<NodeId> ids = await m_client.Operations.ResolveChildrenAsync(parent, names, ns, Token)
                    .ConfigureAwait(false);
                for (int i = 0; i < names.Count; i++)
                {
                    Assert.That(ids[i].IsNull, Is.False, names[i]);
                }
                Assert.That(ids.ToArray(), Is.Unique);
                return ids;
            }

            private async Task<ArrayOf<DataValue>> ReadAsync(ArrayOf<NodeId> nodes)
            {
                ArrayOf<DataValue> values = await m_client.Operations.ReadValuesAsync(nodes, Token)
                    .ConfigureAwait(false);
                Assert.That(values, Has.Count.EqualTo(nodes.Count));
                for (int i = 0; i < nodes.Count; i++)
                {
                    Assert.That(values[i].StatusCode, Is.EqualTo(StatusCodes.Good), nodes[i].ToString());
                }
                return values;
            }

            private async Task CheckGrantsAsync(NodeId[] nodes, bool readOnly)
            {
                ReadResponse response = await Session.ReadAsync(null, 0, TimestampsToReturn.Neither,
                    nodes.Select(id => new ReadValueId { NodeId = id, AttributeId = Attributes.RolePermissions })
                        .ToArrayOf(), Token).ConfigureAwait(false);
                Assert.That(response.ResponseHeader!.ServiceResult, Is.EqualTo(StatusCodes.Good));
                Assert.That(response.Results, Has.Count.EqualTo(nodes.Length));
                foreach (DataValue value in response.Results)
                {
                    Assert.That(value.StatusCode, Is.EqualTo(StatusCodes.Good));
                    Assert.That(value.WrappedValue.TryGetStructure(out ArrayOf<RolePermissionType> roles), Is.True);
                    Assert.That(roles, Has.Count.EqualTo(1));
                    RolePermissionType role = roles[0];
                    Assert.That(role.RoleId, Is.EqualTo(Ua.ObjectIds.WellKnownRole_Anonymous));
                    bool callable = ((PermissionType)role.Permissions).HasFlag(PermissionType.Call);
                    Assert.That(callable, Is.EqualTo(!readOnly));
                }
            }

            private async Task<CallResponse> CallAsync(NodeId method, StatusCode status, params Variant[] inputs)
            {
                var call = new CallMethodRequest
                {
                    ObjectId = m_media.MediaNodeId,
                    MethodId = method,
                    InputArguments = inputs
                };
                var header = new RequestHeader { ReturnDiagnostics = (uint)DiagnosticsMasks.All };
                CallResponse response = await Session.CallAsync(header, [call], Token).ConfigureAwait(false);
                Assert.That(response.ResponseHeader!.ServiceResult, Is.EqualTo(StatusCodes.Good));
                Assert.That(response.Results, Has.Count.EqualTo(1));
                Assert.That(response.Results[0].StatusCode, Is.EqualTo(status), method.ToString());
                Assert.That(response.Results[0].OutputArguments, Is.Empty);
                return response;
            }

            private readonly VisionClient m_client = new(session, NUnitTelemetryContext.Create());
            private VisionMediaClient m_media = null!;
            private ArrayOf<NodeId> m_preferences;
            private NodeId m_select;
            private NodeId m_configure;
            private NodeId m_get;
        }

        private const string k_overviewUri = "rtsp://left.test/overview";
        private const string k_detailUri = "rtsp://left.test/detail";
    }
}
