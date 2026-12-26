// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using UaBrowseNames = Opc.Ua.BrowseNames;

namespace Opc.Ua.AI.Client
{
    public sealed class AILearningJobClient
    {
        public AILearningJobClient(AIClient client, NodeId jobNodeId)
            : this(client?.Operations ?? throw new ArgumentNullException(nameof(client)), jobNodeId)
        {
        }

        internal AILearningJobClient(AIClientOperations operations, NodeId jobNodeId)
        {
            m_operations = operations ?? throw new ArgumentNullException(nameof(operations));
            if (jobNodeId.IsNull)
            {
                throw new ArgumentException("Learning job NodeId must not be null.", nameof(jobNodeId));
            }
            JobNodeId = jobNodeId;
            m_proxy = new LearningJobTypeClient(m_operations.Session, jobNodeId, m_operations.Telemetry);
        }

        public NodeId JobNodeId { get; }

        public async ValueTask<AILearningJobSnapshot> ReadAsync(
            CancellationToken cancellationToken = default)
        {
            ArrayOf<NodeId> jobMembers = await m_operations.ResolveChildrenAsync(
                JobNodeId,
                [BrowseNames.JobId, BrowseNames.Progress, BrowseNames.CandidateModel],
                cancellationToken).ConfigureAwait(false);
            LearningStateMachineTypeClient? learningState = await m_proxy.GetLearningStateAsync(
                m_operations.Telemetry, cancellationToken).ConfigureAwait(false);
            NodeId currentState = await m_operations.ResolveChildAsync(
                learningState?.ObjectId ?? NodeId.Null, UaBrowseNames.CurrentState, 0, cancellationToken)
                .ConfigureAwait(false);
            NodeId currentStateId = await m_operations.ResolveChildAsync(
                currentState, UaBrowseNames.Id, 0, cancellationToken).ConfigureAwait(false);
            ArrayOf<NodeId> nodes = [jobMembers[0], jobMembers[1], jobMembers[2], currentState, currentStateId];
            ArrayOf<DataValue> values = await m_operations.ReadValuesAsync(nodes, cancellationToken)
                .ConfigureAwait(false);
            int cursor = 0;
            return new AILearningJobSnapshot
            {
                NodeId = JobNodeId,
                JobId = ReadString(nodes, values, ref cursor, 0),
                Progress = ReadDouble(nodes, values, ref cursor, 1),
                CandidateModelId = ReadNodeId(nodes, values, ref cursor, 2),
                LearningState = ReadLearningState(nodes, values, ref cursor, 3),
                LearningStateId = ReadNodeId(nodes, values, ref cursor, 4)
            };
        }

        public ValueTask StartCollectionAsync(CancellationToken cancellationToken = default)
        {
            return m_proxy.StartCollectionAsync(cancellationToken);
        }

        public ValueTask StopCollectionAsync(CancellationToken cancellationToken = default)
        {
            return m_proxy.StopCollectionAsync(cancellationToken);
        }

        public ValueTask<bool> TriggerTrainingAsync(CancellationToken cancellationToken = default)
        {
            return m_proxy.TriggerTrainingAsync(cancellationToken);
        }

        public ValueTask<NodeId> PromoteModelAsync(
            NodeId deployment,
            CancellationToken cancellationToken = default)
        {
            return m_proxy.PromoteModelAsync(deployment, cancellationToken);
        }

        private static string? ReadString(ArrayOf<NodeId> nodes, ArrayOf<DataValue> values, ref int cursor, int index)
        {
            return nodes[index].IsNull ? null : AIClientOperations.ReadString(values[cursor++]);
        }

        private static double ReadDouble(ArrayOf<NodeId> nodes, ArrayOf<DataValue> values, ref int cursor, int index)
        {
            return nodes[index].IsNull ? 0 : AIClientOperations.ReadDouble(values[cursor++]);
        }

        private static NodeId ReadNodeId(ArrayOf<NodeId> nodes, ArrayOf<DataValue> values, ref int cursor, int index)
        {
            if (nodes[index].IsNull)
            {
                return NodeId.Null;
            }
            DataValue value = values[cursor++];
            return StatusCode.IsGood(value.StatusCode) && AIClientOperations.TryReadNodeId(value, out NodeId nodeId)
                ? nodeId
                : NodeId.Null;
        }

        private static LocalizedText ReadLearningState(
            ArrayOf<NodeId> nodes,
            ArrayOf<DataValue> values,
            ref int cursor,
            int index)
        {
            if (nodes[index].IsNull)
            {
                return LocalizedText.Null;
            }
            DataValue value = values[cursor++];
            return StatusCode.IsGood(value.StatusCode) && value.WrappedValue.TryGetValue(out LocalizedText state)
                ? state
                : LocalizedText.Null;
        }

        private readonly AIClientOperations m_operations;
        private readonly LearningJobTypeClient m_proxy;
    }
}
