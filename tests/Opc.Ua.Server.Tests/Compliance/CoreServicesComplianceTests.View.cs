// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;

#pragma warning disable CA1861 // literal arrays in assertions are clearer than shared fields

namespace Opc.Ua.Server.Tests.Compliance
{
    /// <summary>
    /// View Service Set test cases.
    /// </summary>
    public partial class CoreServicesComplianceTests
    {
        private ViewDescription View(uint version = 0, DateTimeUtc timestamp = default)
        {
            return new ViewDescription
            {
                ViewId = N("Views_Operations"),
                ViewVersion = version,
                Timestamp = timestamp
            };
        }

        private async Task<uint> ReadUIntAsync(NodeId nodeId)
        {
            DataValue value = await m_session.ReadValueAsync(nodeId).ConfigureAwait(false);
            if (value.WrappedValue.TryGetValue(out ushort small))
            {
                return small;
            }
            Assert.That(value.WrappedValue.TryGetValue(out uint result), Is.True, nodeId.ToString());
            return result;
        }

        /// <summary>
        /// The NodeIds the view contains, from a Browse of the View node.
        /// </summary>
        private async Task<HashSet<NodeId>> ViewContentAsync()
        {
            BrowseResponse response = await m_session.BrowseAsync(0, null, new BrowseDescription
            {
                NodeId = N("Views_Operations"),
                BrowseDirection = BrowseDirection.Forward,
                ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                IncludeSubtypes = true,
                ResultMask = (uint)BrowseResultMask.All
            }).ConfigureAwait(false);
            return response.Results[0].References.ToArray()!
                .Select(r => ExpandedNodeId.ToNodeId(r.NodeId, m_server.CurrentInstance.NamespaceUris))
                .ToHashSet();
        }

        /// <summary>
        /// A Browse in a View with the current version returns the references of the View. The
        /// reference server keeps no View history: a timestamp, or a version it does not have,
        /// is answered with BadViewTimestampInvalid or BadViewVersionInvalid (OPC 10000-4 §7.45).
        /// </summary>
        [Test]
        [Property("Compliance", "View Basic | 021")]
        [Property("Compliance", "View Basic | 024")]
        [Property("Compliance", "View Basic | Err-012")]
        public async Task BrowseWithViewVersionAndTimestampAsync()
        {
            HashSet<NodeId> content = await ViewContentAsync().ConfigureAwait(false);
            Assert.That(content, Is.Not.Empty);
            NodeId member = content.First();

            BrowseResponse current = await m_session.BrowseAsync(0, View(), ComplianceSession.Forward(member))
                .ConfigureAwait(false);
            Assert.That(current.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));

            StatusCode now = await BrowseStatusAsync(View(timestamp: DateTimeUtc.Now), member).ConfigureAwait(false);
            Assert.That(now, Is.EqualTo(StatusCodes.BadViewTimestampInvalid));
            StatusCode version = await BrowseStatusAsync(View(uint.MaxValue), member).ConfigureAwait(false);
            Assert.That(version, Is.EqualTo(StatusCodes.BadViewVersionInvalid));
        }

        /// <summary>
        /// A Browse in a View returns the references whose target is in the View and leaves out
        /// the others: the inverse references to the parent outside the View and the type
        /// definition. Paging with BrowseNext returns the same references.
        /// </summary>
        [Test]
        [Property("Compliance", "View Basic | 011")]
        public async Task BrowseInAViewReturnsOnlyReferencesInTheViewAsync()
        {
            NodeId member = N("Scalar_Static_Mass");
            NodeId view = N("Views_Operations");
            ReferenceDescription[] all = await BrowseReferencesAsync(null, member).ConfigureAwait(false);
            ReferenceDescription[] inView = await BrowseReferencesAsync(View(), member).ConfigureAwait(false);

            NodeId[] expected = all
                .Where(r => r.ReferenceTypeId != ReferenceTypeIds.HasTypeDefinition &&
                    (r.IsForward || LocalId(r) == view))
                .Select(LocalId)
                .ToArray();
            Assert.That(expected, Has.Length.GreaterThan(1));
            Assert.That(expected, Has.Length.LessThan(all.Length));
            Assert.That(inView.Select(LocalId), Is.EquivalentTo(expected));

            // the children of the member are in the View too.
            BrowseResponse child = await m_session.BrowseAsync(
                0, View(), ComplianceSession.Forward(N("Scalar_Static_Mass_Boolean"))).ConfigureAwait(false);
            Assert.That(child.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            ReferenceDescription[] children = child.Results[0].References.ToArray()!;
            Assert.That(children.Select(LocalId), Does.Contain(member));
            Assert.That(children.Select(r => r.ReferenceTypeId), Has.None.EqualTo(ReferenceTypeIds.HasTypeDefinition));
        }

        /// <summary>
        /// A node in the View whose references all lead out of the View returns no references.
        /// </summary>
        [Test]
        [Property("Compliance", "View Basic | 012")]
        public async Task BrowseInAViewOfANodeWithoutReferencesInTheViewAsync()
        {
            NodeId leaf = N("Scalar_Static_Mass_Boolean_Boolean_00");
            var browse = new BrowseDescription
            {
                NodeId = leaf,
                BrowseDirection = BrowseDirection.Forward,
                ReferenceTypeId = ReferenceTypeIds.References,
                IncludeSubtypes = true,
                ResultMask = (uint)BrowseResultMask.All
            };
            BrowseResponse all = await m_session.BrowseAsync(0, null, browse).ConfigureAwait(false);
            Assert.That(all.Results[0].References.IsEmpty, Is.False);

            BrowseResponse inView = await m_session.BrowseAsync(0, View(), browse).ConfigureAwait(false);
            Assert.That(inView.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(inView.Results[0].References.IsEmpty, Is.True);
            Assert.That(inView.Results[0].ContinuationPoint.IsEmpty, Is.True);
        }

        /// <summary>
        /// Browsing a node outside the View fails with BadNodeNotInView, whichever node manager
        /// owns the node. The View node itself is in the View.
        /// </summary>
        [Test]
        [Property("Compliance", "View Basic | Err-007")]
        public async Task BrowseOfANodeThatIsNotInTheViewAsync()
        {
            NodeId[] outside =
            [
                N("CTT"),
                N("Scalar_Static"),
                ObjectIds.Server,
                ObjectIds.ObjectsFolder,
                ObjectIds.ViewsFolder,
                VariableTypeIds.BaseDataVariableType
            ];
            BrowseResponse response = await m_session.BrowseAsync(
                0, View(), outside.Select(ComplianceSession.Forward).ToArray()).ConfigureAwait(false);
            for (int ii = 0; ii < outside.Length; ii++)
            {
                Assert.That(response.Results[ii].StatusCode, Is.EqualTo(StatusCodes.BadNodeNotInView),
                    outside[ii].ToString());
                Assert.That(response.Results[ii].References.IsEmpty, Is.True, outside[ii].ToString());
            }

            StatusCode view = await BrowseStatusAsync(View(), N("Views_Operations")).ConfigureAwait(false);
            Assert.That(view, Is.EqualTo(StatusCodes.Good));
        }

        /// <summary>
        /// A View that organizes a node of another node manager contains the node and its
        /// children, although the node has no inverse reference to the View.
        /// </summary>
        [Test]
        public async Task BrowseInAViewThatOrganizesANodeOfAnotherNodeManagerAsync()
        {
            NodeId viewId = N("Views_Maintenance");
            var description = new ViewDescription { ViewId = viewId };
            NodeState? view = await m_server.CurrentInstance.NodeManager.FindNodeInAddressSpaceAsync(viewId)
                .ConfigureAwait(false);
            Assert.That(view, Is.Not.Null);
            NodeId member = ObjectIds.Server_ServerCapabilities;
            NodeId child = VariableIds.Server_ServerCapabilities_LocaleIdArray;

            Assert.That(await BrowseStatusAsync(description, child).ConfigureAwait(false),
                Is.EqualTo(StatusCodes.BadNodeNotInView));
            view!.AddReference(ReferenceTypeIds.Organizes, false, member);
            try
            {
                Assert.That(await BrowseStatusAsync(description, member).ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.Good));
                Assert.That(await BrowseStatusAsync(description, child).ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.Good));
                Assert.That(await BrowseStatusAsync(description, ObjectIds.Server).ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.BadNodeNotInView));
            }
            finally
            {
                view.RemoveReference(ReferenceTypeIds.Organizes, false, member);
            }
        }

        private NodeId LocalId(ReferenceDescription reference)
        {
            return ExpandedNodeId.ToNodeId(reference.NodeId, m_server.CurrentInstance.NamespaceUris);
        }

        /// <summary>
        /// Browses all references of a node, two at a time.
        /// </summary>
        private async Task<ReferenceDescription[]> BrowseReferencesAsync(ViewDescription? view, NodeId nodeId)
        {
            var references = new List<ReferenceDescription>();
            BrowseResponse response = await m_session.BrowseAsync(2, view, ComplianceSession.Forward(nodeId))
                .ConfigureAwait(false);
            BrowseResult result = response.Results[0];
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
            references.AddRange(result.References.ToArray()!);
            while (!result.ContinuationPoint.IsEmpty)
            {
                BrowseNextResponse next = await m_session.BrowseNextAsync(false, result.ContinuationPoint)
                    .ConfigureAwait(false);
                result = next.Results[0];
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
                references.AddRange(result.References.ToArray()!);
            }
            return [.. references];
        }

        private async Task<StatusCode> BrowseStatusAsync(ViewDescription view, NodeId nodeId)
        {
            try
            {
                BrowseResponse response = await m_session.BrowseAsync(0, view, ComplianceSession.Forward(nodeId))
                    .ConfigureAwait(false);
                return response.Results[0].StatusCode;
            }
            catch (ServiceResultException e)
            {
                return e.StatusCode;
            }
        }

        /// <summary>
        /// RequestedMaxReferencesPerNode = 1 pages through the references of a node in a View
        /// with BrowseNext.
        /// </summary>
        [Test]
        [Property("Compliance", "View Basic | 013")]
        [Property("Compliance", "View Minimum Continuation Point 01 | 008")]
        public async Task BrowseInAViewOneReferenceAtATimeAsync()
        {
            HashSet<NodeId> content = await ViewContentAsync().ConfigureAwait(false);
            NodeId member = content.First();

            BrowseResponse inView = await m_session.BrowseAsync(0, View(), ComplianceSession.Forward(member))
                .ConfigureAwait(false);
            Assert.That(inView.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(inView.Results[0].References.Count, Is.GreaterThanOrEqualTo(2));

            var collected = new List<ReferenceDescription>();
            BrowseResponse first = await m_session.BrowseAsync(1, View(), ComplianceSession.Forward(member))
                .ConfigureAwait(false);
            Assert.That(first.Results[0].References.Count, Is.EqualTo(1));
            collected.AddRange(first.Results[0].References.ToArray()!);
            ByteString cp = first.Results[0].ContinuationPoint;
            while (!cp.IsEmpty)
            {
                BrowseNextResponse next = await m_session.BrowseNextAsync(false, cp).ConfigureAwait(false);
                Assert.That(next.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(next.Results[0].References.Count, Is.LessThanOrEqualTo(1));
                collected.AddRange(next.Results[0].References.ToArray()!);
                cp = next.Results[0].ContinuationPoint;
            }
            Assert.That(collected, Has.Count.EqualTo(inView.Results[0].References.Count));
        }

        /// <summary>
        /// A folder with thousands of children is browsed completely, in one response or with
        /// continuation points.
        /// </summary>
        [Test]
        [Property("Compliance", "View Basic | 029")]
        public async Task BrowseAFolderWithThousandsOfNodesAsync()
        {
            const int kChildren = 3000;
            ComplianceSession admin = await OpenAsync("MassFolderAdmin", UserToken(AdminUser, AdminPassword))
                .ConfigureAwait(false);
            NodeId folder = NodeId.Null;
            var children = new List<NodeId>();
            uint limit = await ReadUIntAsync(
                VariableIds.Server_ServerCapabilities_OperationLimits_MaxNodesPerNodeManagement).ConfigureAwait(false);
            int batch = limit == 0 ? 500 : (int)Math.Min(limit, 500u);
            try
            {
                folder = await AddFolderAsync(admin, N("CTT"), "MassFolder").ConfigureAwait(false);
                while (children.Count < kChildren)
                {
                    AddNodesItem[] items = Enumerable.Range(children.Count, Math.Min(batch, kChildren - children.Count))
                        .Select(ii => new AddNodesItem
                        {
                            ParentNodeId = folder,
                            ReferenceTypeId = ReferenceTypeIds.Organizes,
                            BrowseName = new QualifiedName("Child" + ii.ToString(CultureInfo.InvariantCulture), m_ns),
                            NodeClass = NodeClass.Object,
                            TypeDefinition = ObjectTypeIds.FolderType,
                            NodeAttributes = new ExtensionObject(new ObjectAttributes())
                        })
                        .ToArray();
                    AddNodesResponse added = await m_server.AddNodesAsync(
                        admin.Channel, admin.H(), items.ToArrayOf(), RequestLifetime.None).ConfigureAwait(false);
                    Assert.That(added.Results.ToArray()!.Select(r => r.StatusCode), Is.All.EqualTo(StatusCodes.Good));
                    children.AddRange(added.Results.ToArray()!.Select(r => r.AddedNodeId));
                }

                var browse = new BrowseDescription
                {
                    NodeId = folder,
                    BrowseDirection = BrowseDirection.Forward,
                    ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                    IncludeSubtypes = true,
                    ResultMask = (uint)BrowseResultMask.All
                };
                foreach (uint maxReferences in new uint[] { 0, 700 })
                {
                    var browsed = new List<NodeId>();
                    BrowseResponse response = await m_session.BrowseAsync(maxReferences, null, browse).ConfigureAwait(false);
                    BrowseResult result = response.Results[0];
                    while (true)
                    {
                        Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
                        browsed.AddRange(result.References.ToArray()!.Select(r =>
                            ExpandedNodeId.ToNodeId(r.NodeId, m_server.CurrentInstance.NamespaceUris)));
                        if (result.ContinuationPoint.IsEmpty)
                        {
                            break;
                        }
                        BrowseNextResponse next = await m_session.BrowseNextAsync(false, result.ContinuationPoint)
                            .ConfigureAwait(false);
                        result = next.Results[0];
                    }
                    Assert.That(browsed, Has.Count.EqualTo(kChildren));
                    Assert.That(new HashSet<NodeId>(browsed).SetEquals(children), Is.True, "every child once");
                }
            }
            finally
            {
                for (int ii = 0; ii < children.Count; ii += batch)
                {
                    await m_server.DeleteNodesAsync(
                        admin.Channel, admin.H(),
                        children.Skip(ii).Take(batch)
                            .Select(c => new DeleteNodesItem { NodeId = c, DeleteTargetReferences = true })
                            .ToArray().ToArrayOf(),
                        RequestLifetime.None).ConfigureAwait(false);
                }
                if (!folder.IsNull)
                {
                    await DeleteNodeAsync(admin, folder).ConfigureAwait(false);
                }
                await admin.CloseAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Continuation points that are not released are freed with the session; another
        /// session browses normally afterwards.
        /// </summary>
        [Test]
        [Property("Compliance", "View Minimum Continuation Point 01 | 002")]
        public async Task CloseSessionWithOpenContinuationPointsAsync()
        {
            ComplianceSession other = await OpenAsync("ContinuationPointOwner").ConfigureAwait(false);
            BrowseResponse response = await other.BrowseAsync(1, null, ComplianceSession.Forward(ObjectIds.Server))
                .ConfigureAwait(false);
            Assert.That(response.Results[0].ContinuationPoint.IsEmpty, Is.False);
            CloseSessionResponse closed = await m_server.CloseSessionAsync(
                other.Channel, other.H(), true, RequestLifetime.None).ConfigureAwait(false);
            other.MarkClosed();
            Assert.That(closed.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));

            BrowseResponse after = await m_session.BrowseAsync(1, null, ComplianceSession.Forward(ObjectIds.Server))
                .ConfigureAwait(false);
            Assert.That(after.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            await m_session.BrowseNextAsync(true, after.Results[0].ContinuationPoint).ConfigureAwait(false);
        }

        /// <summary>
        /// The continuation point limit is per session: while one session holds
        /// MaxBrowseContinuationPoints continuation points, a second session still gets its own,
        /// and the points of both sessions work with BrowseNext.
        /// </summary>
        [Test]
        [Property("Compliance", "View Minimum Continuation Point 10 | 001")]
        [Property("Compliance", "View Minimum Continuation Point 50 | 001")]
        public async Task ContinuationPointsArePerSessionAsync()
        {
            uint max = await ReadUIntAsync(VariableIds.Server_ServerCapabilities_MaxBrowseContinuationPoints)
                .ConfigureAwait(false);
            Assert.That(max, Is.GreaterThanOrEqualTo((uint)MinBrowseContinuationPoints), "MaxBrowseContinuationPoints");

            var points = new List<ByteString>();
            for (int ii = 0; ii < (int)max; ii++)
            {
                BrowseResponse response = await m_session.BrowseAsync(1, null, ComplianceSession.Forward(ObjectIds.RootFolder))
                    .ConfigureAwait(false);
                Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(response.Results[0].ContinuationPoint.IsEmpty, Is.False);
                points.Add(response.Results[0].ContinuationPoint);
            }

            ComplianceSession second = await OpenAsync("SecondContinuationPointSession").ConfigureAwait(false);
            try
            {
                BrowseResponse response = await second.BrowseAsync(1, null, ComplianceSession.Forward(ObjectIds.RootFolder))
                    .ConfigureAwait(false);
                Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(response.Results[0].ContinuationPoint.IsEmpty, Is.False);
                BrowseNextResponse next = await second.BrowseNextAsync(true, response.Results[0].ContinuationPoint)
                    .ConfigureAwait(false);
                Assert.That(next.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            }
            finally
            {
                await second.CloseAsync().ConfigureAwait(false);
            }

            BrowseNextResponse released = await m_session.BrowseNextAsync(true, points.ToArray()).ConfigureAwait(false);
            Assert.That(released.Results.ToArray()!.Select(r => r.StatusCode), Is.All.EqualTo(StatusCodes.Good));
        }

        /// <summary>
        /// Browse calls of MaxNodesPerBrowse nodes with RequestedMaxReferencesPerNode = 1 hand
        /// out continuation points until MaxBrowseContinuationPoints is reached; the remaining
        /// nodes of the call get BadNoContinuationPoints.
        /// </summary>
        [Test]
        [Property("Compliance", "View Minimum Continuation Point 01 | 004")]
        [Property("Compliance", "View Minimum Continuation Point 05 | 002")]
        [Property("Compliance", "View Minimum Continuation Point 10 | 002")]
        [Property("Compliance", "View Minimum Continuation Point 50 | 002")]
        public async Task BrowseOfManyNodesExhaustsContinuationPointsAsync()
        {
            uint max = await ReadUIntAsync(VariableIds.Server_ServerCapabilities_MaxBrowseContinuationPoints)
                .ConfigureAwait(false);
            Assert.That(max, Is.GreaterThanOrEqualTo((uint)MinBrowseContinuationPoints), "MaxBrowseContinuationPoints");
            uint y = await ReadUIntAsync(VariableIds.Server_ServerCapabilities_OperationLimits_MaxNodesPerBrowse)
                .ConfigureAwait(false);
            int perCall = (int)Math.Min(y == 0 ? 100 : y, max + 5);
            BrowseDescription[] nodes = Enumerable.Range(0, perCall)
                .Select(_ => ComplianceSession.Forward(ObjectIds.Server))
                .ToArray();

            BrowseResponse response = await m_session.BrowseAsync(1, null, nodes).ConfigureAwait(false);
            BrowseResult[] results = response.Results.ToArray()!;
            int good = results.Count(r => r.StatusCode == StatusCodes.Good && !r.ContinuationPoint.IsEmpty);
            int none = results.Count(r => r.StatusCode == StatusCodes.BadNoContinuationPoints);
            Assert.That(good, Is.EqualTo((int)max));
            Assert.That(none, Is.EqualTo(perCall - (int)max));

            await m_session.BrowseNextAsync(true, results
                .Where(r => !r.ContinuationPoint.IsEmpty)
                .Select(r => r.ContinuationPoint)
                .ToArray()).ConfigureAwait(false);
        }

        /// <summary>
        /// References removed while a continuation point is open do not break BrowseNext; a
        /// node deleted while browsing is reported for the continuation point or skipped.
        /// </summary>
        [Test]
        [Property("Compliance", "View Minimum Continuation Point 01 | Err-007")]
        [Property("Compliance", "View Minimum Continuation Point 01 | Err-004")]
        public async Task BrowseNextAfterTheAddressSpaceChangedAsync()
        {
            ComplianceSession admin = await OpenAsync("BrowseChangeAdmin", UserToken(AdminUser, AdminPassword))
                .ConfigureAwait(false);
            try
            {
                NodeId folder = await AddFolderAsync(admin, N("CTT"), "BrowseChange").ConfigureAwait(false);
                var children = new List<NodeId>();
                for (int ii = 0; ii < 3; ii++)
                {
                    children.Add(await AddFolderAsync(admin, folder, "Child" +
                        ii.ToString(System.Globalization.CultureInfo.InvariantCulture)).ConfigureAwait(false));
                }

                NodeId extra = await AddFolderAsync(admin, N("CTT"), "BrowseChangeExtra").ConfigureAwait(false);
                children.Add(extra);
                await AddOrganizesAsync(admin, folder, extra).ConfigureAwait(false);
                var browse = new BrowseDescription
                {
                    NodeId = folder,
                    BrowseDirection = BrowseDirection.Forward,
                    ReferenceTypeId = ReferenceTypeIds.Organizes,
                    IncludeSubtypes = true,
                    ResultMask = (uint)BrowseResultMask.All
                };
                BrowseResponse first = await admin.BrowseAsync(1, null, browse).ConfigureAwait(false);
                Assert.That(first.Results[0].ContinuationPoint.IsEmpty, Is.False);

                // Err-007: remove a reference of the browsed node.
                DeleteReferencesResponse deleted = await m_server.DeleteReferencesAsync(
                    admin.Channel, admin.H(),
                    [
                        new DeleteReferencesItem
                        {
                            SourceNodeId = folder,
                            ReferenceTypeId = ReferenceTypeIds.Organizes,
                            IsForward = true,
                            TargetNodeId = extra,
                            DeleteBidirectional = true
                        }
                    ],
                    RequestLifetime.None).ConfigureAwait(false);
                Assert.That(deleted.Results[0], Is.EqualTo(StatusCodes.Good));
                BrowseNextResponse next = await admin.BrowseNextAsync(false, first.Results[0].ContinuationPoint)
                    .ConfigureAwait(false);
                Assert.That(next.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                if (!next.Results[0].ContinuationPoint.IsEmpty)
                {
                    await admin.BrowseNextAsync(true, next.Results[0].ContinuationPoint).ConfigureAwait(false);
                }

                // Err-004: delete the browsed node itself.
                BrowseResponse again = await admin.BrowseAsync(1, null, browse).ConfigureAwait(false);
                Assert.That(again.Results[0].ContinuationPoint.IsEmpty, Is.False);
                await DeleteNodeAsync(admin, folder).ConfigureAwait(false);
                BrowseNextResponse afterDelete = await admin.BrowseNextAsync(false, again.Results[0].ContinuationPoint)
                    .ConfigureAwait(false);
                Assert.That(afterDelete.Results[0].StatusCode,
                    Is.AnyOf(StatusCodes.Good, StatusCodes.BadNodeIdUnknown, StatusCodes.BadContinuationPointInvalid));
                foreach (NodeId child in children)
                {
                    await DeleteNodeAsync(admin, child).ConfigureAwait(false);
                }
            }
            finally
            {
                await admin.CloseAsync().ConfigureAwait(false);
            }
        }

        internal async Task<NodeId> AddFolderAsync(ComplianceSession admin, NodeId parent, string name)
        {
            AddNodesResponse added = await m_server.AddNodesAsync(
                admin.Channel, admin.H(),
                [
                    new AddNodesItem
                    {
                        ParentNodeId = parent,
                        ReferenceTypeId = ReferenceTypeIds.Organizes,
                        BrowseName = new QualifiedName(name, m_ns),
                        NodeClass = NodeClass.Object,
                        TypeDefinition = ObjectTypeIds.FolderType,
                        NodeAttributes = new ExtensionObject(new ObjectAttributes
                        {
                            DisplayName = new LocalizedText(name),
                            SpecifiedAttributes = (uint)NodeAttributesMask.DisplayName
                        })
                    }
                ],
                RequestLifetime.None).ConfigureAwait(false);
            Assert.That(added.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good), name);
            return added.Results[0].AddedNodeId;
        }

        internal async Task DeleteNodeAsync(ComplianceSession admin, NodeId nodeId)
        {
            await m_server.DeleteNodesAsync(
                admin.Channel, admin.H(),
                [new DeleteNodesItem { NodeId = nodeId, DeleteTargetReferences = true }],
                RequestLifetime.None).ConfigureAwait(false);
        }

        /// <summary>
        /// A ReferenceTypeId that is not a ReferenceType (a NodeId of another NodeClass, one that
        /// does not exist, or one of a namespace the server does not have) is rejected.
        /// </summary>
        [Test]
        [Property("Compliance", "View Basic | Err-005")]
        public async Task BrowseWithAnInvalidReferenceTypeIdAsync()
        {
            NodeId[] invalid = [ObjectIds.Server, new NodeId("NoSuchReferenceType", m_ns), new NodeId(1u, 250)];
            foreach (NodeId referenceTypeId in invalid)
            {
                BrowseResponse response = await m_session.BrowseAsync(0, null, new BrowseDescription
                {
                    NodeId = ObjectIds.Server,
                    BrowseDirection = BrowseDirection.Forward,
                    ReferenceTypeId = referenceTypeId,
                    IncludeSubtypes = true,
                    ResultMask = (uint)BrowseResultMask.All
                }).ConfigureAwait(false);
                Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.BadReferenceTypeIdInvalid),
                    referenceTypeId.ToString());
            }
        }

        /// <summary>
        /// RegisterNodes accepts NodeIds of every IdentifierType that do not exist, register and
        /// unregister work in a loop and over new sessions, and too many NodeIds are rejected.
        /// </summary>
        [Test]
        [Property("Compliance", "View RegisterNodes | 008")]
        [Property("Compliance", "View RegisterNodes | 019")]
        [Property("Compliance", "View RegisterNodes | 020")]
        [Property("Compliance", "View RegisterNodes | Err-010")]
        public async Task RegisterNodesAsync()
        {
            NodeId[] unknown =
            [
                new NodeId(4711u, m_ns),
                new NodeId("DoesNotExist", m_ns),
                new NodeId(Guid.NewGuid(), m_ns),
                new NodeId(new byte[] { 1, 2, 3 }.ToByteString(), m_ns),
                new NodeId("DoesNotExist", 250)
            ];
            RegisterNodesResponse registered = await m_server.RegisterNodesAsync(
                m_session.Channel, m_session.H(), unknown.ToArrayOf(), RequestLifetime.None).ConfigureAwait(false);
            Assert.That(registered.RegisteredNodeIds.Count, Is.EqualTo(unknown.Length));

            for (int ii = 0; ii < 10; ii++)
            {
                RegisterNodesResponse loop = await m_server.RegisterNodesAsync(
                    m_session.Channel, m_session.H(), [N("Scalar_Static_Int32")], RequestLifetime.None)
                    .ConfigureAwait(false);
                await m_server.UnregisterNodesAsync(
                    m_session.Channel, m_session.H(), loop.RegisteredNodeIds, RequestLifetime.None).ConfigureAwait(false);
            }

            for (int ii = 0; ii < 3; ii++)
            {
                ComplianceSession session = await OpenAsync("RegisterLoop").ConfigureAwait(false);
                RegisterNodesResponse loop = await m_server.RegisterNodesAsync(
                    session.Channel, session.H(), [N("Scalar_Static_Int32")], RequestLifetime.None)
                    .ConfigureAwait(false);
                Assert.That(loop.RegisteredNodeIds.Count, Is.EqualTo(1));
                await session.CloseAsync().ConfigureAwait(false);
            }

            uint max = await ReadUIntAsync(VariableIds.Server_ServerCapabilities_OperationLimits_MaxNodesPerRegisterNodes)
                .ConfigureAwait(false);
            Assert.That(max, Is.GreaterThan(0u));
            NodeId[] tooMany = Enumerable.Range(0, (int)max + 1).Select(_ => N("Scalar_Static_Int32")).ToArray();
            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await m_server.UnregisterNodesAsync(
                    m_session.Channel, m_session.H(), tooMany.ToArrayOf(), RequestLifetime.None).ConfigureAwait(false));
            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadTooManyOperations));
        }

        /// <summary>
        /// TranslateBrowsePathsToNodeIds returns every target when the last or the first element
        /// of a path matches several nodes, and stays robust for very long paths, huge NodeIds
        /// and more paths than MaxNodesPerTranslateBrowsePathsToNodeIds.
        /// </summary>
        [Test]
        [Property("Compliance", "View TranslateBrowsePath | 006")]
        [Property("Compliance", "View TranslateBrowsePath | 007")]
        [Property("Compliance", "View TranslateBrowsePath | 008")]
        [Property("Compliance", "View TranslateBrowsePath | Err-009")]
        [Property("Compliance", "View TranslateBrowsePath | Err-010")]
        [Property("Compliance", "View TranslateBrowsePath | Err-017")]
        [Property("Compliance", "View TranslateBrowsePath | Err-021")]
        public async Task TranslateBrowsePathsAsync()
        {
            ComplianceSession admin = await OpenAsync("TranslateAdmin", UserToken(AdminUser, AdminPassword))
                .ConfigureAwait(false);
            var created = new List<NodeId>();
            try
            {
                // root -> 2 x "Branch" -> each "Leaf"; root also organizes 10 nodes named "Dup".
                NodeId root = await AddFolderAsync(admin, N("CTT"), "TranslateRoot").ConfigureAwait(false);
                created.Add(root);
                for (int ii = 0; ii < 2; ii++)
                {
                    NodeId holder = await AddFolderAsync(admin, N("CTT"), "TranslateHolder" +
                        ii.ToString(System.Globalization.CultureInfo.InvariantCulture)).ConfigureAwait(false);
                    created.Add(holder);
                    NodeId branch = await AddFolderAsync(admin, holder, "Branch").ConfigureAwait(false);
                    created.Add(branch);
                    created.Add(await AddFolderAsync(admin, branch, "Leaf").ConfigureAwait(false));
                    await AddOrganizesAsync(admin, root, branch).ConfigureAwait(false);
                }
                for (int ii = 0; ii < 10; ii++)
                {
                    NodeId holder = await AddFolderAsync(admin, N("CTT"), "DupHolder" +
                        ii.ToString(System.Globalization.CultureInfo.InvariantCulture)).ConfigureAwait(false);
                    created.Add(holder);
                    NodeId dup = await AddFolderAsync(admin, holder, "Dup").ConfigureAwait(false);
                    created.Add(dup);
                    await AddOrganizesAsync(admin, root, dup).ConfigureAwait(false);
                }

                BrowsePath Path(NodeId start, params string[] names)
                {
                    return new BrowsePath
                    {
                        StartingNode = start,
                        RelativePath = new RelativePath
                        {
                            Elements = names.Select(n => new RelativePathElement
                            {
                                ReferenceTypeId = ReferenceTypeIds.Organizes,
                                IncludeSubtypes = true,
                                TargetName = new QualifiedName(n, m_ns)
                            }).ToArray().ToArrayOf()
                        }
                    };
                }

                TranslateBrowsePathsToNodeIdsResponse response = await m_server.TranslateBrowsePathsToNodeIdsAsync(
                    admin.Channel, admin.H(),
                    [Path(root, "Branch"), Path(root, "Dup"), Path(root, "Branch", "Leaf")],
                    RequestLifetime.None).ConfigureAwait(false);
                Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(response.Results[0].Targets.Count, Is.EqualTo(2), "006");
                Assert.That(response.Results[1].Targets.Count, Is.EqualTo(10), "007");
                Assert.That(response.Results[2].Targets.Count, Is.EqualTo(2), "008");

                // Err-017: 100 elements going forward to the Server object and back.
                var elements = new List<RelativePathElement>();
                for (int ii = 0; ii < 50; ii++)
                {
                    elements.Add(new RelativePathElement
                    {
                        ReferenceTypeId = ReferenceTypeIds.Organizes,
                        IncludeSubtypes = true,
                        TargetName = new QualifiedName(BrowseNames.Server)
                    });
                    elements.Add(new RelativePathElement
                    {
                        ReferenceTypeId = ReferenceTypeIds.Organizes,
                        IncludeSubtypes = true,
                        IsInverse = true,
                        TargetName = new QualifiedName(BrowseNames.ObjectsFolder)
                    });
                }
                TranslateBrowsePathsToNodeIdsResponse complex = await m_server.TranslateBrowsePathsToNodeIdsAsync(
                    admin.Channel, admin.H(),
                    [
                        new BrowsePath
                        {
                            StartingNode = ObjectIds.ObjectsFolder,
                            RelativePath = new RelativePath { Elements = elements.ToArray().ToArrayOf() }
                        }
                    ],
                    RequestLifetime.None).ConfigureAwait(false);
                Assert.That(complex.Results[0].StatusCode,
                    Is.AnyOf(StatusCodes.Good, StatusCodes.BadQueryTooComplex, StatusCodes.BadTooManyOperations));
                if (complex.Results[0].StatusCode == StatusCodes.Good)
                {
                    Assert.That(complex.Results[0].Targets.ToArray()!.Select(t => t.TargetId),
                        Has.Member(new ExpandedNodeId(ObjectIds.ObjectsFolder)));
                }

                // Err-009 / Err-010: huge and empty identifiers.
                TranslateBrowsePathsToNodeIdsResponse invalid = await m_server.TranslateBrowsePathsToNodeIdsAsync(
                    admin.Channel, admin.H(),
                    [
                        Path(new NodeId(new string('x', 4 * 1024 * 1024), m_ns), "Branch"),
                        Path(new NodeId(new byte[4 * 1024 * 1024].ToByteString(), m_ns), "Branch"),
                        Path(new NodeId(string.Empty, m_ns), "Branch")
                    ],
                    RequestLifetime.None).ConfigureAwait(false);
                foreach (BrowsePathResult result in invalid.Results)
                {
                    Assert.That(result.StatusCode, Is.AnyOf(StatusCodes.BadNodeIdUnknown, StatusCodes.BadNodeIdInvalid));
                }

                // Err-021: one path more than the server takes.
                uint max = await ReadUIntAsync(
                    VariableIds.Server_ServerCapabilities_OperationLimits_MaxNodesPerTranslateBrowsePathsToNodeIds)
                    .ConfigureAwait(false);
                Assert.That(max, Is.GreaterThan(0u));
                BrowsePath[] tooMany = Enumerable.Range(0, (int)max + 1).Select(_ => Path(root, "Branch")).ToArray();
                ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                    await m_server.TranslateBrowsePathsToNodeIdsAsync(
                        admin.Channel, admin.H(), tooMany.ToArrayOf(), RequestLifetime.None).ConfigureAwait(false));
                Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadTooManyOperations));
            }
            finally
            {
                foreach (NodeId nodeId in Enumerable.Reverse(created))
                {
                    await DeleteNodeAsync(admin, nodeId).ConfigureAwait(false);
                }
                await admin.CloseAsync().ConfigureAwait(false);
            }
        }

        private async Task AddOrganizesAsync(ComplianceSession admin, NodeId source, NodeId target)
        {
            AddReferencesResponse response = await m_server.AddReferencesAsync(
                admin.Channel, admin.H(),
                [
                    new AddReferencesItem
                    {
                        SourceNodeId = source,
                        ReferenceTypeId = ReferenceTypeIds.Organizes,
                        IsForward = true,
                        TargetNodeId = target,
                        TargetNodeClass = NodeClass.Object
                    }
                ],
                RequestLifetime.None).ConfigureAwait(false);
            Assert.That(response.Results[0], Is.EqualTo(StatusCodes.Good));
        }
    }
}
