// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using Opc.Ua.PubSub.Configuration;
using Opc.Ua.PubSub.Encoding;
using Opc.Ua.PubSub.MetaData;

namespace Opc.Ua.OpenUsd.Server.PubSub
{
    /// <summary>
    /// Checks the native declaration of a single directly selected scalar JSON-Minimal cyclic field.
    /// </summary>
    internal static class OpenUsdCyclicNativeDeclaration
    {
        /// <summary>
        /// Matches a writer in the selected local connection to the Variable resolved from the
        /// authoritative Binding. The caller supplies both in the same server context. This is
        /// only a native declaration check; it does not admit a Descriptor or authorize emission.
        /// </summary>
        internal static Field Select(
            PubSubConfigurationSnapshot configuration,
            string connectionName,
            DataSetMetaDataKey writer,
            uint minorVersion,
            Uuid fieldId,
            OpenUsdLiveBindingState binding,
            BaseVariableState variable,
            ISystemContext context)
        {
            if (configuration is null)
            {
                throw new ArgumentNullException(nameof(configuration));
            }
            if (variable is null)
            {
                throw new ArgumentNullException(nameof(variable));
            }
            if (binding is null)
            {
                throw new ArgumentNullException(nameof(binding));
            }
            if (context is null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            NamespaceTable namespaceUris = context.NamespaceUris;
            CheckBinding(binding, variable.NodeId, context);

            var groupKey = new WriterGroupKey(connectionName, writer.WriterGroupId);
            var writerKey = new DataSetWriterKey(connectionName, writer.WriterGroupId, writer.DataSetWriterId);
            if (string.IsNullOrEmpty(connectionName) ||
                writer.DataSetWriterId is 0 or > 32767 ||
                !configuration.ConnectionsByName.TryGetValue(
                    connectionName, out PubSubConnectionDataType? connection) ||
                writer.PublisherId.IsNull ||
                PublisherId.From(connection.PublisherId) != writer.PublisherId ||
                !configuration.WriterGroupsById.TryGetValue(groupKey, out WriterGroupDataType? group) ||
                !configuration.DataSetWritersById.TryGetValue(writerKey, out DataSetWriterDataType? selected) ||
                string.IsNullOrEmpty(selected.DataSetName) ||
                !configuration.PublishedDataSetsByName.TryGetValue(
                    selected.DataSetName, out PublishedDataSetDataType? dataSet))
            {
                throw new InvalidOperationException(
                    "The selected connection does not identify the exact native writer.");
            }

            if (connection.TransportProfileUri != Profiles.PubSubMqttJsonTransport ||
                !group.MessageSettings.TryGetValue(out JsonWriterGroupMessageDataType? groupMessage) ||
                groupMessage.NetworkMessageContentMask !=
                    (uint)JsonNetworkMessageContentMask.SingleDataSetMessage ||
                !selected.MessageSettings.TryGetValue(out JsonDataSetWriterMessageDataType? writerMessage) ||
                writerMessage.DataSetMessageContentMask != (uint)JsonDataSetMessageContentMask.FieldEncoding2 ||
                selected.DataSetFieldContentMask != (uint)DataSetFieldContentMask.RawData ||
                !dataSet.DataSetSource.TryGetValue(out PublishedDataItemsDataType? items))
            {
                throw new InvalidOperationException("The writer is not a native JSON-Minimal cyclic writer.");
            }

            DataSetMetaDataType? metadata = dataSet.DataSetMetaData;
            ConfigurationVersionDataType? version = metadata?.ConfigurationVersion;
            if (metadata is null ||
                version is null ||
                writer.MajorVersion == 0 ||
                metadata.DataSetClassId != writer.DataSetClassId ||
                version.MajorVersion != writer.MajorVersion ||
                version.MinorVersion != minorVersion)
            {
                throw new InvalidOperationException("The published data set is from another metadata generation.");
            }
            if (items.PublishedData.Count != 1 ||
                metadata.Fields.Count != 1 ||
                metadata.Fields[0] is not { } field ||
                items.PublishedData[0] is not { } item ||
                fieldId == Uuid.Empty ||
                field.DataSetFieldId != fieldId ||
                string.IsNullOrEmpty(field.Name))
            {
                throw new InvalidOperationException(
                    "The data set must identify one exact field at native ordinal zero.");
            }

            if (variable.NodeId.IsNull ||
                variable.NodeClass != NodeClass.Variable ||
                item.PublishedVariable != variable.NodeId ||
                item.AttributeId != Attributes.Value ||
                !string.IsNullOrEmpty(item.IndexRange) ||
                !item.SubstituteValue.IsNull)
            {
                throw new InvalidOperationException(
                    "The published item must read the resolved Variable's whole Value.");
            }
            if ((variable.AccessLevel & (AccessLevels.CurrentRead | AccessLevels.CurrentWrite)) !=
                AccessLevels.CurrentRead)
            {
                throw new InvalidOperationException("The selected Variable must expose a read-only Value.");
            }
            if (namespaceUris.GetString(variable.NodeId.NamespaceIndex) is not { Length: > 0 })
            {
                throw new InvalidOperationException("The resolved Variable has no namespace in the selected context.");
            }
            BuiltInType type = TypeInfo.GetBuiltInType(variable.DataType);
            if (variable.ValueRank != ValueRanks.Scalar ||
                field.ValueRank != ValueRanks.Scalar ||
                !variable.ArrayDimensions.IsEmpty ||
                !field.ArrayDimensions.IsEmpty ||
                field.DataType != variable.DataType ||
                field.BuiltInType != (byte)type ||
                type is < BuiltInType.Boolean or > BuiltInType.String)
            {
                throw new InvalidOperationException(
                    "The metadata does not match the Variable's supported scalar type.");
            }

            return new Field(writer, minorVersion, fieldId, field.Name, NodeId.ToExpandedNodeId(variable.NodeId,
                namespaceUris), field.DataType, type);
        }

        /// <summary>
        /// Checks the locally resolved direct selector and excludes unsupported OpenUSD predicates.
        /// </summary>
        private static void CheckBinding(OpenUsdLiveBindingState binding, NodeId variable, ISystemContext context)
        {
            int openUsd = context.NamespaceUris.GetIndex(Namespaces.OpenUSD);
            if (openUsd < 0 ||
                binding.TypeDefinitionId != new NodeId(ObjectTypes.OpenUsdValueChangeBindingType, (ushort)openUsd) ||
                binding.Enabled?.Value != true ||
                (binding.SourceNodeId?.Value ?? NodeId.Null) != variable ||
                !RelativePath.IsEmpty(binding.SourceBrowsePath?.Value))
            {
                throw new InvalidOperationException("An enabled value-change Binding must select the exact Variable.");
            }
            if (binding.BadQualityAction is { } quality && quality.Value != OpenUsdBadQualityActionEnum.Skip)
            {
                throw new InvalidOperationException("The cyclic Binding only supports the Skip quality action.");
            }

            var children = new List<BaseInstanceState>();
            binding.GetChildren(context, children);
            foreach (BaseInstanceState child in children)
            {
                if (child.BrowseName.NamespaceIndex == openUsd &&
                    child.BrowseName.Name is "SourceFrame" or "SourceFrameInTargetParent" or "FrameMappingRevision")
                {
                    throw new InvalidOperationException("The cyclic Binding cannot contain OpenUSD frame predicates.");
                }
            }
        }

        /// <summary>
        /// Frozen native facts for ordinal zero and the whole Value Attribute, not a processing
        /// interpretation. Schema alternatives must come from the selected WoT interpretation.
        /// </summary>
        /// <param name="Writer">Exact native publisher, writer and metadata identity.</param>
        /// <param name="MinorVersion">Exact metadata minor version.</param>
        /// <param name="Id">Native DataSet field GUID.</param>
        /// <param name="Name">Native case-sensitive key in the payload.</param>
        /// <param name="Variable">Namespace-qualified source Variable.</param>
        /// <param name="DataType">Declared namespace-zero scalar DataType.</param>
        /// <param name="BuiltInType">Built-in type carried by the metadata.</param>
        internal readonly record struct Field(
            DataSetMetaDataKey Writer,
            uint MinorVersion,
            Uuid Id,
            string Name,
            ExpandedNodeId Variable,
            NodeId DataType,
            BuiltInType BuiltInType);
    }
}
