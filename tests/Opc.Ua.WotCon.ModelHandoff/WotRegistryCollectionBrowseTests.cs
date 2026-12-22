// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.WotCon.Client;
using Opc.Ua.XRegistry;
using Ua = Opc.Ua;

namespace Opc.Ua.WotCon.ModelHandoff
{
    /// <summary>
    /// Exercises the production resolver and Browser with the staged model and a local Browse service double.
    /// </summary>
    [TestFixture]
    [Category("WoT-C3")]
    public sealed class WotRegistryCollectionBrowseTests
    {
        /// <summary>
        /// The namespace index of the BrowseName is independent of the NodeId namespace.
        /// </summary>
        [Test]
        public async Task FindsQualifiedGroupOnLastPage()
        {
            var peer = new BrowsePeer();
            peer.AddGroups();
            peer.AddPaged(peer.TdGroups,
                [peer.Link(peer.Id(90), "catalog", peer.Wot, ObjectTypeIds.ThingDescriptionGroupType)],
                [],
                [peer.Link(peer.TdGroup, "catalog", peer.Cloud, ObjectTypeIds.ThingDescriptionGroupType)]);
            var entry = await WotConBrowsePathResolver.ResolveGroupAsync(
                peer.Session, peer.Registry, "catalog", default, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(entry, Is.EqualTo((peer.TdGroup, "catalog", WoTDocumentKindEnum.ThingDescription)));
            Assert.That(peer.NextCalls, Is.EqualTo(2));
        }

        /// <summary>
        /// A local name alone is not unique across distinct typed collections.
        /// </summary>
        [Test]
        public async Task RejectsCrossCollectionAmbiguityAndHonorsKnownKind()
        {
            var peer = new BrowsePeer();
            peer.AddGroups();
            peer.Add(peer.TdGroups, [peer.Link(peer.TdGroup, "shared", peer.Cloud,
                ObjectTypeIds.ThingDescriptionGroupType)]);
            peer.Add(peer.TmGroups, [peer.Link(peer.TmGroup, "shared", peer.Cloud, ObjectTypeIds.ThingModelGroupType)]);
            await AssertStatusAsync(StatusCodes.BadBrowseNameDuplicated, async () =>
                _ = await WotConBrowsePathResolver.ResolveGroupAsync(
                    peer.Session, peer.Registry, "shared", default, null, CancellationToken.None)
                    .ConfigureAwait(false)).ConfigureAwait(false);
            var entry = await WotConBrowsePathResolver.ResolveGroupAsync(
                peer.Session, peer.Registry, "shared", peer.TmGroup, WoTDocumentKindEnum.ThingModel,
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(entry, Is.EqualTo((peer.TmGroup, "shared", WoTDocumentKindEnum.ThingModel)));
        }

        /// <summary>
        /// Flat owner entries and same-name entries in the wrong namespace cannot be used as fallbacks.
        /// </summary>
        [Test]
        public async Task IgnoresFlatResourceAndWrongNamespace()
        {
            var peer = new BrowsePeer();
            peer.Add(peer.TdGroup,
            [
                peer.Link(peer.Collection, BrowseNames.ThingDescriptions, peer.Wot),
                peer.Link(peer.Resource, "logical", peer.Cloud, ObjectTypeIds.ThingDescriptionFileType)
            ]);
            peer.Add(peer.Collection, [peer.Link(peer.Resource, "logical", peer.Wot,
                ObjectTypeIds.ThingDescriptionFileType)]);
            await AssertStatusAsync(StatusCodes.BadNoMatch, async () =>
                _ = await peer.ResolveResourceAsync(WoTDocumentKindEnum.ThingDescription).ConfigureAwait(false))
                .ConfigureAwait(false);
        }

        /// <summary>
        /// A qualified name does not authorize an entry of the other collection's type.
        /// </summary>
        [Test]
        public async Task RejectsWrongTypeForQualifiedGroup()
        {
            var peer = new BrowsePeer();
            peer.AddGroups();
            peer.Add(peer.TdGroups, [peer.Link(peer.TdGroup, "catalog", peer.Cloud,
                ObjectTypeIds.ThingModelGroupType)]);
            await AssertStatusAsync(StatusCodes.BadTypeMismatch, async () =>
                _ = await WotConBrowsePathResolver.ResolveGroupAsync(
                    peer.Session, peer.Registry, "catalog", default, WoTDocumentKindEnum.ThingDescription,
                    CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
        }

        /// <summary>
        /// A known namespace URI does not make an ExpandedNodeId on another server local.
        /// </summary>
        [Test]
        public async Task RejectsRemoteEntryEvenWithKnownNamespaceUri()
        {
            var peer = new BrowsePeer();
            peer.AddResourceCollection(WoTDocumentKindEnum.ThingDescription);
            ReferenceDescription remote = peer.Link(peer.Resource, "logical", peer.Cloud,
                ObjectTypeIds.ThingDescriptionFileType);
            remote.NodeId = new ExpandedNodeId(peer.Resource, "urn:fixture:instance", 1);
            peer.Add(peer.Collection, [remote]);
            await AssertStatusAsync(StatusCodes.BadNodeIdUnknown, async () =>
                _ = await peer.ResolveResourceAsync(WoTDocumentKindEnum.ThingDescription).ConfigureAwait(false))
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Rejects a duplicate even when the first matching node was on an earlier page.
        /// </summary>
        [Test]
        public async Task RejectsDuplicateLogicalResourceOnContinuation()
        {
            var peer = new BrowsePeer();
            peer.AddResourceCollection(WoTDocumentKindEnum.ThingDescription);
            peer.AddPaged(peer.Collection,
                [peer.Link(peer.Resource, "logical", peer.Cloud, ObjectTypeIds.ThingDescriptionFileType)],
                [peer.Link(peer.Id(90), "logical", peer.Cloud, ObjectTypeIds.ThingDescriptionFileType)]);
            await AssertStatusAsync(StatusCodes.BadBrowseNameDuplicated, async () =>
                _ = await peer.ResolveResourceAsync(WoTDocumentKindEnum.ThingDescription).ConfigureAwait(false))
                .ConfigureAwait(false);
            Assert.That(peer.NextCalls, Is.EqualTo(1));
        }

        /// <summary>
        /// A partial browse followed by an operation error must not be interpreted as a complete result.
        /// </summary>
        [Test]
        public async Task RejectsLateBrowseFailureInsteadOfReturningPartialResource()
        {
            var peer = new BrowsePeer();
            peer.AddResourceCollection(WoTDocumentKindEnum.ThingDescription);
            peer.AddPaged(peer.Collection,
                [peer.Link(peer.Resource, "logical", peer.Cloud, ObjectTypeIds.ThingDescriptionFileType)],
                [], lastStatus: StatusCodes.BadContinuationPointInvalid);
            await AssertStatusAsync(StatusCodes.BadContinuationPointInvalid, async () =>
                _ = await peer.ResolveResourceAsync(WoTDocumentKindEnum.ThingDescription).ConfigureAwait(false))
                .ConfigureAwait(false);
            Assert.That(peer.NextCalls, Is.EqualTo(1));
        }

        /// <summary>
        /// Resolves the resource identity of the requested exact Version, not its name or another Version.
        /// </summary>
        [TestCase(WoTDocumentKindEnum.ThingDescription)]
        [TestCase(WoTDocumentKindEnum.ThingModel)]
        public async Task ReturnsLogicalOwnerOfExactVersion(WoTDocumentKindEnum kind)
        {
            var peer = new BrowsePeer();
            peer.AddVersionGraph(kind, peer.Resource, peer.Version);
            var owner = await peer.ResolveOwnerAsync(kind).ConfigureAwait(false);

            Assert.That(owner, Is.EqualTo((peer.Resource, "logical")));
            Assert.That(peer.NextCalls, Is.EqualTo(1));
        }

        /// <summary>
        /// Requires the inverse owner to be the same node that the caller's Group organizes.
        /// </summary>
        [Test]
        public async Task RejectsVersionOwnedByAnotherGroup()
        {
            var peer = new BrowsePeer();
            peer.AddVersionGraph(WoTDocumentKindEnum.ThingDescription, peer.Id(90), peer.Version);
            await AssertStatusAsync(StatusCodes.BadNoMatch, async () =>
                _ = await peer.ResolveOwnerAsync(WoTDocumentKindEnum.ThingDescription).ConfigureAwait(false))
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Rejects a method result whose returned node does not have the assigned Version identity.
        /// </summary>
        [Test]
        public async Task RejectsVersionIdThatPointsAtDifferentVersion()
        {
            var peer = new BrowsePeer();
            peer.AddVersionGraph(WoTDocumentKindEnum.ThingDescription, peer.Resource, peer.Id(90));
            await AssertStatusAsync(StatusCodes.BadNoMatch, async () =>
                _ = await peer.ResolveOwnerAsync(WoTDocumentKindEnum.ThingDescription).ConfigureAwait(false))
                .ConfigureAwait(false);
        }

        /// <summary>
        /// A client must not guess or append a missing server namespace.
        /// </summary>
        [Test]
        public async Task RejectsMissingServerNamespaceWithoutAppendingIt()
        {
            var peer = new BrowsePeer(advertiseCloud: false);
            await AssertStatusAsync(StatusCodes.BadNodeIdUnknown, async () =>
                _ = await peer.ResolveResourceAsync(WoTDocumentKindEnum.ThingDescription).ConfigureAwait(false))
                .ConfigureAwait(false);
            Assert.That(peer.Session.NamespaceUris.GetIndex(XRegistryWellKnown.XRegistryNamespaceUri), Is.Negative);
        }

        private static async Task AssertStatusAsync(StatusCode status, Func<Task> act)
        {
            ServiceResultException ex = (await Assert.ThrowsAsync<ServiceResultException>(act))!;
            Assert.That(ex.StatusCode, Is.EqualTo(status));
        }

        private sealed class BrowsePeer
        {
            public BrowsePeer(bool advertiseCloud = true)
            {
                ServiceMessageContext context = ServiceMessageContext.Create(new ProbeTelemetry());
                context.NamespaceUris.Append("urn:fixture:instance");
                context.NamespaceUris.Append("urn:fixture:other");
                Wot = context.NamespaceUris.GetIndexOrAppend(Namespaces.WotCon);
                Cloud = advertiseCloud
                    ? context.NamespaceUris.GetIndexOrAppend(XRegistryWellKnown.XRegistryNamespaceUri)
                    : (ushort)0;
                var mock = new Mock<ISession>(MockBehavior.Strict);
                mock.SetupGet(s => s.MessageContext).Returns(context);
                mock.SetupGet(s => s.NamespaceUris).Returns(context.NamespaceUris);
                mock.SetupGet(s => s.OperationLimits).Returns(new OperationLimits());
                mock.SetupGet(s => s.ServerCapabilities).Returns(new ServerCapabilities());
                mock.SetupGet(s => s.ContinuationPointPolicy).Returns(ContinuationPointPolicy.Default);
                mock.SetupGet(s => s.TypeTree).Returns(Mock.Of<ITypeTable>());
                mock.Setup(s => s.BrowseAsync(null, null, It.IsAny<uint>(), It.IsAny<ArrayOf<BrowseDescription>>(),
                        It.IsAny<CancellationToken>()))
                    .Returns<RequestHeader?, ViewDescription?, uint, ArrayOf<BrowseDescription>, CancellationToken>(
                        (_, _, _, request, _) =>
                        {
                            Assert.That(request.Count, Is.EqualTo(1));
                            BrowseDescription item = request[0];
                            Assert.That(item.IncludeSubtypes, Is.False);
                            Assert.That(item.NodeClassMask, Is.EqualTo((uint)NodeClass.Object));
                            Assert.That(item.ResultMask, Is.EqualTo((uint)BrowseResultMask.All));
                            return new ValueTask<BrowseResponse>(new BrowseResponse
                            {
                                Results = [m_browses[(item.NodeId, item.ReferenceTypeId, item.BrowseDirection)]]
                            });
                        });
                mock.Setup(s => s.BrowseNextAsync(null, false, It.IsAny<ArrayOf<ByteString>>(),
                        It.IsAny<CancellationToken>()))
                    .Returns<RequestHeader?, bool, ArrayOf<ByteString>, CancellationToken>((_, _, points, _) =>
                    {
                        Assert.That(points.Count, Is.EqualTo(1));
                        NextCalls++;
                        return new ValueTask<BrowseNextResponse>(new BrowseNextResponse
                        {
                            Results = [m_pages[points[0]]]
                        });
                    });
                Session = mock.Object;
            }

            public ISession Session { get; }
            public ushort Wot { get; }
            public ushort Cloud { get; }
            public NodeId Registry => Id(1);
            public NodeId TdGroups => Id(2);
            public NodeId TmGroups => Id(3);
            public NodeId TdGroup => Id(4);
            public NodeId TmGroup => Id(5);
            public NodeId Collection => Id(6);
            public NodeId Resource => Id(7);
            public NodeId Versions => Id(8);
            public NodeId Version => Id(9);
            public int NextCalls { get; private set; }

            public NodeId Id(uint id)
            {
                return new NodeId(id, 1);
            }

            public void AddGroups()
            {
                Add(Registry,
                [
                    Link(TdGroups, BrowseNames.ThingDescriptionGroups, Wot),
                    Link(TmGroups, BrowseNames.ThingModelGroups, Wot),
                    Link(Id(90), "catalog", Cloud, ObjectTypeIds.ThingDescriptionGroupType)
                ]);
                Add(TmGroups, []);
            }

            public void AddResourceCollection(WoTDocumentKindEnum kind)
            {
                bool model = kind == WoTDocumentKindEnum.ThingModel;
                Add(model ? TmGroup : TdGroup,
                    [Link(Collection, model ? BrowseNames.ThingModels : BrowseNames.ThingDescriptions, Wot)]);
            }

            public void AddVersionGraph(WoTDocumentKindEnum kind, NodeId collectionResource, NodeId exactMatch)
            {
                bool model = kind == WoTDocumentKindEnum.ThingModel;
                ExpandedNodeId type = model ? ObjectTypeIds.ThingModelFileType :
                    ObjectTypeIds.ThingDescriptionFileType;
                ExpandedNodeId versionsType = model ? ObjectTypeIds.ThingModelVersionsType :
                    ObjectTypeIds.ThingDescriptionVersionsType;
                AddResourceCollection(kind);
                Add(Collection, [Link(collectionResource, "logical", Cloud, type)]);
                Add(Version, [Link(Versions, XRegistry.BrowseNames.Versions, Cloud, versionsType, inverse: true)],
                    BrowseDirection.Inverse);
                Add(Versions, [Link(Resource, "logical", Cloud, type, Ua.ReferenceTypeIds.HasComponent, inverse: true)],
                    BrowseDirection.Inverse, Ua.ReferenceTypeIds.HasComponent);
                AddPaged(Versions, [Link(Id(91), "default", Cloud, type)],
                    [Link(exactMatch, "chosen", Cloud, type)]);
            }

            public void Add(
                NodeId parent,
                ArrayOf<ReferenceDescription> entries,
                BrowseDirection direction = BrowseDirection.Forward,
                NodeId referenceType = default)
            {
                m_browses[(parent, ReferenceType(referenceType), direction)] =
                    new BrowseResult { References = entries };
            }

            public void AddPaged(
                NodeId parent, ArrayOf<ReferenceDescription> first, ArrayOf<ReferenceDescription> last,
                StatusCode lastStatus = default)
            {
                AddPaged(parent, first, last, default, lastStatus);
            }

            public void AddPaged(
                NodeId parent, ArrayOf<ReferenceDescription> first, ArrayOf<ReferenceDescription> middle,
                ArrayOf<ReferenceDescription> last)
            {
                AddPaged(parent, first, middle, last, StatusCodes.Good);
            }

            public ReferenceDescription Link(
                NodeId node, string name, ushort ns, ExpandedNodeId type = default, NodeId reference = default,
                bool inverse = false)
            {
                return new ReferenceDescription
                {
                    NodeId = node,
                    BrowseName = new QualifiedName(name, ns),
                    NodeClass = NodeClass.Object,
                    ReferenceTypeId = ReferenceType(reference),
                    IsForward = !inverse,
                    TypeDefinition = type
                };
            }

            public ValueTask<NodeId> ResolveResourceAsync(WoTDocumentKindEnum kind)
            {
                return WotConBrowsePathResolver.ResolveLogicalResourceAsync(
                    Session, kind == WoTDocumentKindEnum.ThingModel ? TmGroup : TdGroup, kind, "logical",
                    CancellationToken.None);
            }

            public ValueTask<(NodeId NodeId, string ResourceId)> ResolveOwnerAsync(WoTDocumentKindEnum kind)
            {
                return WotConBrowsePathResolver.ResolveVersionOwnerAsync(
                    Session, kind == WoTDocumentKindEnum.ThingModel ? TmGroup : TdGroup, kind, Version, "chosen",
                    CancellationToken.None);
            }

            private void AddPaged(
                NodeId parent, ArrayOf<ReferenceDescription> first, ArrayOf<ReferenceDescription> next,
                ArrayOf<ReferenceDescription> last, StatusCode lastStatus)
            {
                ByteString firstPoint = NewPoint();
                m_browses[(parent, Ua.ReferenceTypeIds.Organizes, BrowseDirection.Forward)] =
                    new BrowseResult { References = first, ContinuationPoint = firstPoint };
                ByteString lastPoint = last.IsNull ? default : NewPoint();
                m_pages[firstPoint] = new BrowseResult
                {
                    References = next,
                    ContinuationPoint = lastPoint,
                    StatusCode = last.IsNull ? lastStatus : StatusCodes.Good
                };
                if (!last.IsNull)
                {
                    m_pages[lastPoint] = new BrowseResult { References = last, StatusCode = lastStatus };
                }
            }

            private ByteString NewPoint()
            {
                return ByteString.From(new[] { ++m_point });
            }

            private static NodeId ReferenceType(NodeId reference)
            {
                return reference.IsNull ? Ua.ReferenceTypeIds.Organizes : reference;
            }

            private readonly Dictionary<(NodeId Node, NodeId RefType, BrowseDirection Direction), BrowseResult>
                m_browses = [];
            private readonly Dictionary<ByteString, BrowseResult> m_pages = [];
            private byte m_point;
        }

        private sealed class ProbeTelemetry() : TelemetryContextBase(NullLoggerFactory.Instance);
    }
}
