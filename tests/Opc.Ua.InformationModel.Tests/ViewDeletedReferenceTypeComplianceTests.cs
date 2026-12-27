// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Server;
using ISession = Opc.Ua.Client.ISession;

namespace Opc.Ua.InformationModel.Tests
{
    /// <summary>
    /// Compliance test for a BrowseNext whose ReferenceType was deleted after the Browse that
    /// returned the continuation point (OPC 10000-4 5.9.3.4: Bad_ReferenceTypeIdInvalid).
    /// </summary>
    [TestFixture]
    [Category("Conformance")]
    [Category("ViewServices")]
    [NonParallelizable]
    public class ViewDeletedReferenceTypeComplianceTests : BaseInfoComplianceTestBase
    {
        /// <summary>
        /// The reference server does not create ReferenceTypes for AddNodes, so the type is
        /// added on the server; the references and the deletion use the NodeManagement Services.
        /// </summary>
        [Test]
        [Property("Compliance", "View Minimum Continuation Point 01 | Err-005")]
        public async Task BrowseNextAfterTheReferenceTypeWasDeletedAsync()
        {
            ISession admin = await ConnectAsAdminAsync().ConfigureAwait(false);
            NodeId source = ToNodeId(Constants.ScalarStaticInt32);
            NodeId[] targets =
            [
                ToNodeId(Constants.ScalarStaticDouble),
                ToNodeId(Constants.ScalarStaticString),
                ToNodeId(Constants.ScalarStaticFloat)
            ];
            string name = "ComplianceReferenceType_" + Guid.NewGuid().ToString("N");
            var referenceTypeId = new NodeId(name, source.NamespaceIndex);
            IAddressSpaceEditor editor = GetEditor(source);
            await editor.AddNodeAsync(new ReferenceTypeState
            {
                NodeId = referenceTypeId,
                BrowseName = new QualifiedName(name, source.NamespaceIndex),
                DisplayName = new LocalizedText(name),
                InverseName = new LocalizedText(name + "Inverse"),
                SuperTypeId = ReferenceTypeIds.NonHierarchicalReferences
            }).ConfigureAwait(false);
            try
            {
                await AddReferencesAsync(admin, source, referenceTypeId, targets).ConfigureAwait(false);

                // the continuation points work while the type exists.
                ByteString control = await BrowseFirstAsync(admin, source, referenceTypeId).ConfigureAwait(false);
                BrowseResult next = await BrowseNextAsync(admin, control).ConfigureAwait(false);
                Assert.That(next.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(next.References.Count, Is.EqualTo(1));
                Assert.That(next.ContinuationPoint.IsEmpty, Is.False);

                ByteString other = await BrowseFirstAsync(admin, source, NodeId.Null).ConfigureAwait(false);
                ByteString point = await BrowseFirstAsync(admin, source, referenceTypeId).ConfigureAwait(false);
                DeleteNodesResponse deleted = await admin.DeleteNodesAsync(
                    null,
                    [new DeleteNodesItem { NodeId = referenceTypeId, DeleteTargetReferences = true }],
                    CancellationToken.None).ConfigureAwait(false);
                Assert.That(deleted.Results[0], Is.EqualTo(StatusCodes.Good), "DeleteNodes");

                BrowseResult result = await BrowseNextAsync(admin, point).ConfigureAwait(false);
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadReferenceTypeIdInvalid));
                Assert.That(result.References.Count, Is.Zero);
                Assert.That(result.ContinuationPoint.IsEmpty, Is.True);

                // the failed point is released, a Browse of all References continues.
                BrowseResult again = await BrowseNextAsync(admin, point).ConfigureAwait(false);
                Assert.That(again.StatusCode, Is.EqualTo(StatusCodes.BadContinuationPointInvalid));
                BrowseResult unaffected = await BrowseNextAsync(admin, other).ConfigureAwait(false);
                Assert.That(unaffected.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(unaffected.References.Count, Is.EqualTo(1));
            }
            finally
            {
                foreach (NodeId target in targets)
                {
                    await editor.RemoveReferenceAsync(source, referenceTypeId, false, target).ConfigureAwait(false);
                }
                await editor.RemoveNodeAsync(referenceTypeId).ConfigureAwait(false);
                await CloseAsync(admin).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// The address space editor of the node manager that owns the node.
        /// </summary>
        private IAddressSpaceEditor GetEditor(NodeId nodeId)
        {
            foreach (IAddressSpaceEditorProvider provider in ReferenceServer.CurrentInstance.NodeManager
                .AsyncNodeManagers.OfType<IAddressSpaceEditorProvider>())
            {
                if (provider.AddressSpace.Find(nodeId) != null)
                {
                    return provider.AddressSpace;
                }
            }
            throw new InvalidOperationException($"No editable node manager owns {nodeId}.");
        }

        private static async Task AddReferencesAsync(
            ISession session,
            NodeId source,
            NodeId referenceTypeId,
            NodeId[] targets)
        {
            AddReferencesResponse added = await session.AddReferencesAsync(
                null,
                targets
                    .Select(target => new AddReferencesItem
                    {
                        SourceNodeId = source,
                        ReferenceTypeId = referenceTypeId,
                        IsForward = true,
                        TargetNodeId = target,
                        TargetNodeClass = NodeClass.Variable
                    })
                    .ToArray()
                    .ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(added.Results.ToArray(), Is.All.EqualTo((StatusCode)StatusCodes.Good), "AddReferences");
        }

        /// <summary>
        /// Browses one reference and returns the continuation point for the others.
        /// </summary>
        private static async Task<ByteString> BrowseFirstAsync(
            ISession session,
            NodeId source,
            NodeId referenceTypeId)
        {
            BrowseResponse response = await session.BrowseAsync(
                null,
                null,
                1,
                [
                    new BrowseDescription
                    {
                        NodeId = source,
                        BrowseDirection = BrowseDirection.Forward,
                        ReferenceTypeId = referenceTypeId,
                        IncludeSubtypes = true,
                        ResultMask = (uint)BrowseResultMask.All
                    }
                ],
                CancellationToken.None).ConfigureAwait(false);
            BrowseResult result = response.Results[0];
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good), "Browse");
            Assert.That(result.References.Count, Is.EqualTo(1));
            Assert.That(result.ContinuationPoint.IsEmpty, Is.False);
            return result.ContinuationPoint;
        }

        private static async Task<BrowseResult> BrowseNextAsync(ISession session, ByteString continuationPoint)
        {
            BrowseNextResponse response = await session.BrowseNextAsync(
                null, false, [continuationPoint], CancellationToken.None).ConfigureAwait(false);
            Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
            Assert.That(response.Results.Count, Is.EqualTo(1));
            return response.Results[0];
        }
    }
}
