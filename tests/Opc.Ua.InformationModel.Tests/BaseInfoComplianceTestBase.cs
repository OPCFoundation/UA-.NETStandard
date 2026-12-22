// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client.TestFramework;
using ISession = Opc.Ua.Client.ISession;

namespace Opc.Ua.InformationModel.Tests
{
    /// <summary>
    /// Shared helpers for the Base Info compliance fixtures of test suite 3335
    /// (raw service calls, browse with continuation points, admin and plain user
    /// sessions).
    /// </summary>
    public abstract class BaseInfoComplianceTestBase : TestFixture
    {
        /// <summary>
        /// User name of the seeded user that has no administrator role.
        /// </summary>
        protected const string PlainUserName = "user1";

        /// <summary>
        /// Reads one attribute of one node.
        /// </summary>
        protected async Task<DataValue> ReadAsync(
            NodeId nodeId,
            uint attributeId = Attributes.Value,
            ISession? session = null)
        {
            session ??= Session;
            ReadResponse response = await session.ReadAsync(
                null,
                0,
                TimestampsToReturn.Both,
                new ReadValueId[] { new() { NodeId = nodeId, AttributeId = attributeId } }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(response.Results.Count, Is.EqualTo(1));
            return response.Results[0];
        }

        /// <summary>
        /// Reads the values of several nodes in one Read call.
        /// </summary>
        protected async Task<ArrayOf<DataValue>> ReadValuesAsync(
            IList<NodeId> nodeIds,
            ISession? session = null)
        {
            session ??= Session;
            var nodes = new ReadValueId[nodeIds.Count];
            for (int i = 0; i < nodes.Length; i++)
            {
                nodes[i] = new ReadValueId { NodeId = nodeIds[i], AttributeId = Attributes.Value };
            }
            ReadResponse response = await session.ReadAsync(
                null,
                0,
                TimestampsToReturn.Both,
                nodes.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(response.Results.Count, Is.EqualTo(nodes.Length));
            return response.Results;
        }

        /// <summary>
        /// Reads a UInt32 capability value and returns 0 if it is not readable.
        /// </summary>
        protected async Task<uint> ReadUInt32CapabilityAsync(NodeId nodeId)
        {
            DataValue dv = await ReadAsync(nodeId).ConfigureAwait(false);
            if (StatusCode.IsBad(dv.StatusCode))
            {
                return 0;
            }
            if (dv.WrappedValue.TryGetValue(out uint value))
            {
                return value;
            }
            return dv.WrappedValue.TryGetValue(out ushort shortValue) ? shortValue : 0u;
        }

        /// <summary>
        /// Browses one node and follows all continuation points.
        /// </summary>
        protected async Task<List<ReferenceDescription>> BrowseAllAsync(
            NodeId nodeId,
            BrowseDirection direction = BrowseDirection.Forward,
            NodeId? referenceTypeId = null,
            bool includeSubtypes = true,
            uint nodeClassMask = 0,
            ISession? session = null)
        {
            session ??= Session;
            var description = new BrowseDescription
            {
                NodeId = nodeId,
                BrowseDirection = direction,
                ReferenceTypeId = referenceTypeId ?? ReferenceTypeIds.HierarchicalReferences,
                IncludeSubtypes = includeSubtypes,
                NodeClassMask = nodeClassMask,
                ResultMask = (uint)BrowseResultMask.All
            };
            Dictionary<NodeId, List<ReferenceDescription>> results = await BrowseManyAsync(
                [description], session).ConfigureAwait(false);
            return results[nodeId];
        }

        /// <summary>
        /// Browses many nodes with the same browse options in batches and follows
        /// all continuation points. Returns the references keyed by source node.
        /// </summary>
        protected async Task<Dictionary<NodeId, List<ReferenceDescription>>> BrowseManyAsync(
            IList<BrowseDescription> descriptions,
            ISession? session = null)
        {
            session ??= Session;
            var results = new Dictionary<NodeId, List<ReferenceDescription>>();
            const int batchSize = 500;
            for (int offset = 0; offset < descriptions.Count; offset += batchSize)
            {
                int count = Math.Min(batchSize, descriptions.Count - offset);
                var batch = new BrowseDescription[count];
                for (int i = 0; i < count; i++)
                {
                    batch[i] = descriptions[offset + i];
                    if (!results.ContainsKey(batch[i].NodeId))
                    {
                        results[batch[i].NodeId] = [];
                    }
                }

                BrowseResponse response = await session.BrowseAsync(
                    null,
                    null,
                    0,
                    batch.ToArrayOf(),
                    CancellationToken.None).ConfigureAwait(false);
                Assert.That(response.Results.Count, Is.EqualTo(count));

                var continuationPoints = new List<(NodeId Node, ByteString Cp)>();
                for (int i = 0; i < count; i++)
                {
                    BrowseResult result = response.Results[i];
                    Assert.That(StatusCode.IsGood(result.StatusCode), Is.True,
                        $"Browse of {batch[i].NodeId} failed: {result.StatusCode}");
                    results[batch[i].NodeId].AddRange(result.References);
                    if (!result.ContinuationPoint.IsEmpty)
                    {
                        continuationPoints.Add((batch[i].NodeId, result.ContinuationPoint));
                    }
                }

                while (continuationPoints.Count > 0)
                {
                    var cps = new ByteString[continuationPoints.Count];
                    for (int i = 0; i < cps.Length; i++)
                    {
                        cps[i] = continuationPoints[i].Cp;
                    }
                    BrowseNextResponse next = await session.BrowseNextAsync(
                        null,
                        false,
                        cps.ToArrayOf(),
                        CancellationToken.None).ConfigureAwait(false);
                    var remaining = new List<(NodeId Node, ByteString Cp)>();
                    for (int i = 0; i < cps.Length; i++)
                    {
                        BrowseResult result = next.Results[i];
                        Assert.That(StatusCode.IsGood(result.StatusCode), Is.True,
                            $"BrowseNext failed: {result.StatusCode}");
                        results[continuationPoints[i].Node].AddRange(result.References);
                        if (!result.ContinuationPoint.IsEmpty)
                        {
                            remaining.Add((continuationPoints[i].Node, result.ContinuationPoint));
                        }
                    }
                    continuationPoints = remaining;
                }
            }
            return results;
        }

        /// <summary>
        /// Finds the NodeId of a forward hierarchical child by BrowseName.
        /// Returns a null NodeId if the child does not exist.
        /// </summary>
        protected async Task<NodeId> FindChildAsync(
            NodeId parentId,
            string browseName,
            ISession? session = null)
        {
            session ??= Session;
            foreach (ReferenceDescription rd in await BrowseAllAsync(parentId, session: session)
                .ConfigureAwait(false))
            {
                if (string.Equals(rd.BrowseName.Name, browseName, StringComparison.Ordinal))
                {
                    return ExpandedNodeId.ToNodeId(rd.NodeId, session.NamespaceUris);
                }
            }
            return NodeId.Null;
        }

        /// <summary>
        /// Calls one method and returns its result.
        /// </summary>
        protected static async Task<CallMethodResult> CallAsync(
            ISession session,
            NodeId objectId,
            NodeId methodId,
            params Variant[] inputArguments)
        {
            CallResponse response = await session.CallAsync(
                null,
                new CallMethodRequest[]
                {
                    new()
                    {
                        ObjectId = objectId,
                        MethodId = methodId,
                        InputArguments = inputArguments.ToArrayOf()
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(response.ResponseHeader.ServiceResult), Is.True,
                $"Call service result: {response.ResponseHeader.ServiceResult}");
            Assert.That(response.Results.Count, Is.EqualTo(1));
            return response.Results[0];
        }

        /// <summary>
        /// Connects as the seeded SecurityAdmin user over the most secure
        /// endpoint with a UserName token. Ignores the test if there is none.
        /// </summary>
        protected async Task<ISession> ConnectAsAdminAsync()
        {
            ISession admin = await ConnectAsSysAdminAsync().ConfigureAwait(false);
            if (admin == null)
            {
                Assert.Ignore("The server has no endpoint with a UserName token for the administrator.");
            }
            return admin!;
        }

        /// <summary>
        /// Connects as the seeded user without administrator rights over the
        /// same kind of endpoint as <see cref="ConnectAsAdminAsync"/>.
        /// </summary>
        protected async Task<ISession> ConnectAsPlainUserAsync()
        {
            ISession admin = await ConnectAsAdminAsync().ConfigureAwait(false);
            string policy = admin.Endpoint.SecurityPolicyUri!;
            await CloseAsync(admin).ConfigureAwait(false);
            return await ClientFixture.ConnectAsync(
                ServerUrl,
                policy,
                userIdentity: new UserIdentity(PlainUserName, "password"u8)).ConfigureAwait(false);
        }

        /// <summary>
        /// Closes and disposes a session, ignoring errors.
        /// </summary>
        protected static async Task CloseAsync(ISession? session)
        {
            if (session == null)
            {
                return;
            }
            try
            {
                await session.CloseAsync(5000, true).ConfigureAwait(false);
            }
            catch (ServiceResultException)
            {
                // best effort
            }
            session.Dispose();
        }
    }
}
