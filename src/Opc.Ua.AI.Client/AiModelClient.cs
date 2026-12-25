// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.AI.Client
{
    public sealed class AIModelClient
    {
        public AIModelClient(AIClient client, NodeId modelNodeId)
            : this(client?.Operations ?? throw new ArgumentNullException(nameof(client)), modelNodeId)
        {
        }

        internal AIModelClient(AIClientOperations operations, NodeId modelNodeId)
        {
            m_operations = operations ?? throw new ArgumentNullException(nameof(operations));
            if (modelNodeId.IsNull)
            {
                throw new ArgumentException("Model NodeId must not be null.", nameof(modelNodeId));
            }
            ModelNodeId = modelNodeId;
            m_proxy = new ModelTypeClient(m_operations.Session, modelNodeId, m_operations.Telemetry);
        }

        public NodeId ModelNodeId { get; }

        public async ValueTask<AIModelSnapshot> ReadAsync(
            CancellationToken cancellationToken = default)
        {
            string[] members =
            [
                BrowseNames.ModelId,
                BrowseNames.Name,
                BrowseNames.Version,
                BrowseNames.Framework,
                BrowseNames.Format,
                BrowseNames.License,
                BrowseNames.Digest,
                BrowseNames.DigestAlgorithm,
                BrowseNames.CreatedAt,
                BrowseNames.LastModifiedAt,
                BrowseNames.Publisher
            ];
            ArrayOf<NodeId> nodes = await m_operations.ResolveChildrenAsync(
                ModelNodeId, members, cancellationToken).ConfigureAwait(false);
            ArrayOf<DataValue> values = await ReadPresentValuesAsync(nodes, cancellationToken)
                .ConfigureAwait(false);
            int cursor = 0;
            string? modelId = ReadString(nodes, values, ref cursor, 0);
            DataValue nameValue = nodes[1].IsNull ? DataValue.Null : values[cursor++];
            string? name = nameValue.WrappedValue.TryGetValue(out LocalizedText displayName)
                ? displayName.Text
                : AIClientOperations.ReadString(nameValue);
            string? version = ReadString(nodes, values, ref cursor, 2);
            string? framework = ReadString(nodes, values, ref cursor, 3);
            string? format = ReadString(nodes, values, ref cursor, 4);
            string? license = ReadString(nodes, values, ref cursor, 5);
            ByteString digest = ReadByteString(nodes, values, ref cursor, 6);
            string? digestAlgorithm = ReadString(nodes, values, ref cursor, 7);
            DateTimeUtc createdAt = ReadDateTime(nodes, values, ref cursor, 8);
            DateTimeUtc lastModifiedAt = ReadDateTime(nodes, values, ref cursor, 9);
            DataValue publisher = nodes[10].IsNull ? DataValue.Null : values[cursor];
            ModelCardTypeClient? card = await m_proxy.GetCardAsync(
                m_operations.Telemetry, cancellationToken).ConfigureAwait(false);
            (NodeId importedVersion, NodeId source) = await ReadImportAsync(cancellationToken).ConfigureAwait(false);
            return new AIModelSnapshot
            {
                NodeId = ModelNodeId,
                ModelId = modelId,
                Name = name,
                Version = version,
                Framework = framework,
                Format = format,
                License = license,
                Digest = digest,
                DigestAlgorithm = digestAlgorithm,
                CreatedAt = createdAt,
                LastModifiedAt = lastModifiedAt,
                CardId = card?.ObjectId ?? NodeId.Null,
                Publisher = AIClientOperations.ReadString(publisher),
                ImportedVersionId = importedVersion,
                LegacyPublisherId = AIClientOperations.TryReadNodeId(publisher, out NodeId id) ? id : NodeId.Null,
                LegacySourceId = source
            };
        }

        public async ValueTask<AIModelCardSnapshot> ReadCardAsync(
            CancellationToken cancellationToken = default)
        {
            ModelCardTypeClient? card = await m_proxy.GetCardAsync(
                m_operations.Telemetry, cancellationToken).ConfigureAwait(false);
            if (card is null || card.ObjectId.IsNull)
            {
                return new AIModelCardSnapshot();
            }
            return await ReadCardAsync(card.ObjectId, cancellationToken).ConfigureAwait(false);
        }

        public async IAsyncEnumerable<AINodeEntry> EnumerateResourcesAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            ArrayOf<ReferenceDescription> references = await m_operations
                .BrowseHierarchicalObjectsAsync(ModelNodeId, cancellationToken).ConfigureAwait(false);
            NodeId resourceType = m_operations.AINamespaceType(ObjectTypes.ModelResourceType);
            for (int ii = 0; ii < references.Count; ii++)
            {
                ReferenceDescription reference = references[ii];
                NodeId typeDef = ExpandedNodeId.ToNodeId(
                    reference.TypeDefinition, m_operations.Session.NamespaceUris);
                NodeId nodeId = ExpandedNodeId.ToNodeId(
                    reference.NodeId, m_operations.Session.NamespaceUris);
                if (typeDef.IsNull || nodeId.IsNull)
                {
                    continue;
                }
                if (typeDef == resourceType ||
                    await m_operations.Session.NodeCache.IsTypeOfAsync(
                        typeDef, resourceType, cancellationToken).ConfigureAwait(false))
                {
                    yield return new AINodeEntry(
                        nodeId, reference.BrowseName, reference.DisplayName, typeDef);
                }
            }
        }

        public async ValueTask<AIModelResourceSnapshot> ReadResourceAsync(
            NodeId resourceNodeId,
            CancellationToken cancellationToken = default)
        {
            ValidateNodeId(resourceNodeId, nameof(resourceNodeId));
            string[] members =
            [
                BrowseNames.ArtifactUri,
                BrowseNames.ContentType,
                BrowseNames.SizeBytes,
                BrowseNames.Digest,
                BrowseNames.DigestAlgorithm
            ];
            ArrayOf<NodeId> nodes = await m_operations.ResolveChildrenAsync(
                resourceNodeId, members, cancellationToken).ConfigureAwait(false);
            ArrayOf<DataValue> values = await ReadPresentValuesAsync(nodes, cancellationToken)
                .ConfigureAwait(false);
            int cursor = 0;
            return new AIModelResourceSnapshot
            {
                NodeId = resourceNodeId,
                ArtifactUri = ReadString(nodes, values, ref cursor, 0),
                ContentType = ReadString(nodes, values, ref cursor, 1),
                SizeBytes = ReadUInt64(nodes, values, ref cursor, 2),
                Digest = ReadByteString(nodes, values, ref cursor, 3),
                DigestAlgorithm = ReadString(nodes, values, ref cursor, 4)
            };
        }

        /// <summary>
        /// Opens a legacy discovery endpoint only when the model links directly to a ModelSource.
        /// </summary>
        [Obsolete("Use AIClient.EnumerateSourcesAsync for endpoints. ImportedFrom now identifies a catalog Version.")]
        public async ValueTask<AIModelSourceClient?> OpenSourceAsync(
            CancellationToken cancellationToken = default)
        {
            (_, NodeId source) = await ReadImportAsync(cancellationToken).ConfigureAwait(false);
            return source.IsNull ? null : new AIModelSourceClient(m_operations, source);
        }

        private async ValueTask<(NodeId Version, NodeId Source)> ReadImportAsync(CancellationToken ct)
        {
            NodeId link = m_operations.AINamespaceType(ReferenceTypes.ImportedFrom);
            if (link.IsNull)
            {
                return default;
            }
            ArrayOf<ReferenceDescription> targets = await m_operations.BrowseAsync(
                ModelNodeId, link, BrowseDirection.Forward, (uint)NodeClass.Object, ct).ConfigureAwait(false);
            if (targets.Count != 1 || targets[0].NodeId.ServerIndex != 0)
            {
                return default;
            }
            ReferenceDescription reference = targets[0];
            NodeId target = ExpandedNodeId.ToNodeId(reference.NodeId, m_operations.Session.NamespaceUris);
            NodeId type = ExpandedNodeId.ToNodeId(reference.TypeDefinition, m_operations.Session.NamespaceUris);
            if (target.IsNull || type.IsNull)
            {
                return default;
            }
            NodeId resource = m_operations.AINamespaceType(ObjectTypes.ModelResourceType);
            NodeId endpoint = m_operations.AINamespaceType(ObjectTypes.ModelSourceType);
            if (type == endpoint)
            {
                return (NodeId.Null, target);
            }
            if (type == resource ||
                await m_operations.Session.NodeCache.IsTypeOfAsync(type, resource, ct).ConfigureAwait(false))
            {
                return (target, NodeId.Null);
            }
            return await m_operations.Session.NodeCache.IsTypeOfAsync(type, endpoint, ct).ConfigureAwait(false)
                ? (NodeId.Null, target)
                : default;
        }

        private async ValueTask<AIModelCardSnapshot> ReadCardAsync(
            NodeId cardNodeId,
            CancellationToken cancellationToken)
        {
            string[] members =
            [
                BrowseNames.IntendedUse,
                BrowseNames.OutOfScopeUse,
                BrowseNames.Limitations,
                BrowseNames.EthicalConsiderations,
                BrowseNames.TrainingDataCutoff,
                BrowseNames.DataJurisdiction,
                BrowseNames.SafetyAssessment
            ];
            ArrayOf<NodeId> nodes = await m_operations.ResolveChildrenAsync(
                cardNodeId, members, cancellationToken).ConfigureAwait(false);
            ArrayOf<DataValue> values = await ReadPresentValuesAsync(nodes, cancellationToken)
                .ConfigureAwait(false);
            int cursor = 0;
            return new AIModelCardSnapshot
            {
                NodeId = cardNodeId,
                IntendedUse = ReadString(nodes, values, ref cursor, 0),
                OutOfScopeUse = ReadString(nodes, values, ref cursor, 1),
                Limitations = ReadString(nodes, values, ref cursor, 2),
                EthicalConsiderations = ReadString(nodes, values, ref cursor, 3),
                TrainingDataCutoff = ReadString(nodes, values, ref cursor, 4),
                DataJurisdiction = ReadString(nodes, values, ref cursor, 5),
                SafetyAssessment = ReadStructureArray<SafetyAssessmentDataType>(
                    nodes, values, m_operations.Session.MessageContext, ref cursor, 6)
            };
        }

        private ValueTask<ArrayOf<DataValue>> ReadPresentValuesAsync(
            ArrayOf<NodeId> nodes,
            CancellationToken cancellationToken)
        {
            return m_operations.ReadValuesAsync(nodes, cancellationToken);
        }

        private static string? ReadString(ArrayOf<NodeId> nodes, ArrayOf<DataValue> values, ref int cursor, int index)
        {
            return nodes[index].IsNull ? null : AIClientOperations.ReadString(values[cursor++]);
        }

        private static ByteString ReadByteString(
            ArrayOf<NodeId> nodes, ArrayOf<DataValue> values, ref int cursor, int index)
        {
            return nodes[index].IsNull ? ByteString.Empty : AIClientOperations.ReadByteString(values[cursor++]);
        }

        private static DateTimeUtc ReadDateTime(
            ArrayOf<NodeId> nodes, ArrayOf<DataValue> values, ref int cursor, int index)
        {
            return nodes[index].IsNull ? default : AIClientOperations.ReadDateTime(values[cursor++]);
        }

        private static ulong ReadUInt64(ArrayOf<NodeId> nodes, ArrayOf<DataValue> values, ref int cursor, int index)
        {
            return nodes[index].IsNull ? 0 : AIClientOperations.ReadUInt64(values[cursor++]);
        }

        private static ArrayOf<T> ReadStructureArray<T>(
            ArrayOf<NodeId> nodes,
            ArrayOf<DataValue> values,
            IServiceMessageContext messageContext,
            ref int cursor,
            int index)
            where T : class, IEncodeable
        {
            if (nodes[index].IsNull)
            {
                return ArrayOf<T>.Empty;
            }
            return values[cursor++].WrappedValue.TryGetValue(
                    out ArrayOf<T> array, messageContext)
                ? array
                : ArrayOf<T>.Empty;
        }

        private static void ValidateNodeId(NodeId nodeId, string paramName)
        {
            if (nodeId.IsNull)
            {
                throw new ArgumentException("NodeId must not be null.", paramName);
            }
        }

        private readonly AIClientOperations m_operations;
        private readonly ModelTypeClient m_proxy;
    }
}
