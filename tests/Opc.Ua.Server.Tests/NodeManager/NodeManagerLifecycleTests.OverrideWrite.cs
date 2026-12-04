// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using static Opc.Ua.Server.Tests.NodeManager.LifecycleInspection;

namespace Opc.Ua.Server.Tests.NodeManager
{
    public sealed partial class NodeManagerLifecycleTests
    {
        /// <summary>
        /// A Write that mixes a node overridden by another node manager with a node of the
        /// original manager writes the overridden node through the overriding manager only,
        /// and still lets the original manager process its own node in the same request.
        /// </summary>
        [Test]
        public async Task WriteRoutesOverriddenNodeToTheOverridingManagerAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var source = await AddContinuationOwnerAsync(kModelNamespaceUri, timeout.Token).ConfigureAwait(false);
            var targetId = new NodeId(kValueNodeId, source.NamespaceIndex);
            var rootId = new NodeId(kRootNodeId, source.NamespaceIndex);

            TrackingLifecycleNodeManager? overriding = null;
            LifecycleResult added = await CommitChangeAsync(
                m_server.NodeManagerLifecycle,
                LifecycleChange.Add(CreateTrackingNodeManagementFactory(
                    kGeneration2Value,
                    manager =>
                    {
                        manager.OverriddenNodeIds = [targetId];
                        overriding = manager;
                    })),
                timeout.Token).ConfigureAwait(false);
            Assert.That(added.CleanupFailure, Is.Null);
            var overridden = (BaseVariableState)RequireLifecycleValue(
                RequireLifecycleValue(overriding).Find(targetId));
            var original = (BaseVariableState)RequireLifecycleValue(source.Manager.Find(targetId));
            int originalValue = original.Value.GetInt32();
            foreach (BaseVariableState variable in new[] { overridden, original })
            {
                variable.AccessLevel = AccessLevels.CurrentReadOrWrite;
                variable.UserAccessLevel = AccessLevels.CurrentReadOrWrite;
            }

            const int written = 4711;
            ArrayOf<WriteValue> nodesToWrite =
            [
                new WriteValue
                {
                    NodeId = targetId,
                    AttributeId = Attributes.Value,
                    Value = new DataValue(written)
                },
                new WriteValue
                {
                    NodeId = rootId,
                    AttributeId = Attributes.DisplayName,
                    Value = new DataValue(new LocalizedText("Renamed"))
                }
            ];
            RequestHeader requestHeader = m_requestHeader;
            requestHeader.Timestamp = DateTimeUtc.Now;
            WriteResponse response = await m_server.WriteAsync(
                m_secureChannelContext,
                requestHeader,
                nodesToWrite,
                RequestLifetime.None).ConfigureAwait(false);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(response.Results.Count, Is.EqualTo(2));
                Assert.That(response.Results[0], Is.EqualTo(StatusCodes.Good));
                Assert.That(overridden.Value.GetInt32(), Is.EqualTo(written));
                Assert.That(original.Value.GetInt32(), Is.EqualTo(originalValue));
                // the original manager still processes the node it owns: the request does
                // not leave it unprocessed (BadNodeIdUnknown).
                Assert.That(response.Results[1], Is.Not.EqualTo(StatusCodes.BadNodeIdUnknown));
            }
        }

        /// <summary>
        /// A Write to a node whose override owner does not process it is not handed back to the
        /// manager that owns the node: the override hides the node from the ordinary dispatch, so
        /// the operation ends unprocessed and the original node keeps its value.
        /// </summary>
        [Test]
        public async Task WriteToADeclinedOverrideIsNotWrittenByTheOriginalManagerAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var source = await AddContinuationOwnerAsync(kModelNamespaceUri, timeout.Token).ConfigureAwait(false);
            // only the original manager has this node, so the overriding manager declines it.
            var targetId = new NodeId(9100u, source.NamespaceIndex);
            await source.Manager.AddBrowseDependencyTargetAsync(targetId, timeout.Token).ConfigureAwait(false);
            var original = (BaseVariableState)RequireLifecycleValue(source.Manager.Find(targetId));
            original.AccessLevel = AccessLevels.CurrentReadOrWrite;
            original.UserAccessLevel = AccessLevels.CurrentReadOrWrite;
            int originalValue = original.Value.GetInt32();

            LifecycleResult added = await CommitChangeAsync(
                m_server.NodeManagerLifecycle,
                LifecycleChange.Add(CreateTrackingNodeManagementFactory(
                    kGeneration2Value,
                    manager => manager.OverriddenNodeIds = [targetId])),
                timeout.Token).ConfigureAwait(false);
            Assert.That(added.CleanupFailure, Is.Null);

            ArrayOf<WriteValue> nodesToWrite =
            [
                new WriteValue
                {
                    NodeId = targetId,
                    AttributeId = Attributes.Value,
                    Value = new DataValue(4711)
                }
            ];
            RequestHeader requestHeader = m_requestHeader;
            requestHeader.Timestamp = DateTimeUtc.Now;
            WriteResponse response = await m_server.WriteAsync(
                m_secureChannelContext,
                requestHeader,
                nodesToWrite,
                RequestLifetime.None).ConfigureAwait(false);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(response.Results.Count, Is.EqualTo(1));
                Assert.That(response.Results[0], Is.EqualTo(StatusCodes.BadNodeIdUnknown));
                Assert.That(original.Value.GetInt32(), Is.EqualTo(originalValue));
            }
        }
    }
}
