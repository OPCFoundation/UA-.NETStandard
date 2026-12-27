// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua;
using Opc.Ua.Server;
// Opc.Ua has a NodeReference of its own.
using NodeReference = Opc.Ua.Server.NodeReference;

namespace NodeProviderServer
{
    /// <summary>
    /// The raw tier: shows a <see cref="WarehouseStore"/> as nodes without creating a
    /// <see cref="NodeState"/> for any of them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A NodeId is a string that says which record and which part of it is meant
    /// (<c>Warehouse.A-100.Stock</c>), so every answer is computed from the NodeId and the
    /// store. Nothing has to be kept in step with the store, and its size does not matter.
    /// </para>
    /// <para>
    /// The host derives Browse, BrowseNext and TranslateBrowsePathsToNodeIds from
    /// <see cref="GetMetadataAsync"/> and <see cref="GetReferencesAsync"/>. The provider
    /// does not implement <see cref="IMonitoringNodeProvider"/>: data change monitored
    /// items on its nodes answer <c>Bad_NotSupported</c>, clients poll with Read.
    /// </para>
    /// </remarks>
    internal sealed class WarehouseNodeProvider : IWritableNodeProvider, ICallableNodeProvider
    {
        /// <summary>
        /// The namespace of the warehouse nodes.
        /// </summary>
        public const string NamespaceUri = "urn:opcfoundation.org:samples:Warehouse";

        /// <summary>
        /// Creates a provider for the store.
        /// </summary>
        public WarehouseNodeProvider(WarehouseStore store)
        {
            m_store = store;
        }

        /// <inheritdoc/>
        public IReadOnlyList<string> NamespaceUris => [NamespaceUri];

        /// <inheritdoc/>
        public ValueTask StartAsync(
            INodeProviderContext context,
            ExternalReferences references,
            CancellationToken cancellationToken)
        {
            m_context = context;
            m_namespaceIndex = (ushort)context.NamespaceUris.GetIndexOrAppend(NamespaceUri);
            // the Objects folder belongs to another provider: declare the reference to our root.
            references.Add(
                ObjectIds.ObjectsFolder,
                ReferenceTypeIds.Organizes,
                false,
                ToNodeId(new Node(NodeKind.Warehouse)));
            return default;
        }

        /// <inheritdoc/>
        public ValueTask StopAsync(CancellationToken cancellationToken)
        {
            return default;
        }

        /// <summary>
        /// Checks the form of the NodeId only: whether the article exists would be a query
        /// of the backend, which <see cref="GetMetadataAsync"/> makes when it is needed.
        /// </summary>
        public ValueTask<NodeHandle?> ResolveAsync(NodeId nodeId, CancellationToken cancellationToken)
        {
            return new ValueTask<NodeHandle?>(
                TryParse(nodeId, out Node node)
                    ? new NodeHandle { NodeId = nodeId, Validated = node.Kind == NodeKind.Warehouse }
                    : null);
        }

        /// <inheritdoc/>
        public ValueTask<NodeMetadata?> GetMetadataAsync(
            OperationContext? context,
            NodeHandle handle,
            CancellationToken cancellationToken)
        {
            return new ValueTask<NodeMetadata?>(
                TryFind(handle, out Node node, out _) ? Describe(handle, node) : null);
        }

        /// <inheritdoc/>
        public ValueTask<IReadOnlyList<NodeReference>> GetReferencesAsync(
            OperationContext? context,
            NodeHandle handle,
            CancellationToken cancellationToken)
        {
            if (!TryFind(handle, out Node node, out _))
            {
                return new ValueTask<IReadOnlyList<NodeReference>>([]);
            }

            var references = new List<NodeReference>();
            NodeId typeDefinition = GetTypeDefinition(node.Kind);
            if (!typeDefinition.IsNull)
            {
                references.Add(new NodeReference(ReferenceTypeIds.HasTypeDefinition, false, typeDefinition));
            }

            switch (node.Kind)
            {
                case NodeKind.Warehouse:
                    references.Add(new NodeReference(ReferenceTypeIds.Organizes, true, ObjectIds.ObjectsFolder));
                    foreach (string number in m_store.GetNumbers())
                    {
                        AddChild(ReferenceTypeIds.Organizes, new Node(NodeKind.Article, number));
                    }
                    break;
                case NodeKind.Article:
                    AddParent(ReferenceTypeIds.Organizes, new Node(NodeKind.Warehouse));
                    AddChild(ReferenceTypeIds.HasComponent, node with { Kind = NodeKind.Price });
                    AddChild(ReferenceTypeIds.HasComponent, node with { Kind = NodeKind.Stock });
                    AddChild(ReferenceTypeIds.HasComponent, node with { Kind = NodeKind.Withdraw });
                    break;
                case NodeKind.Withdraw:
                    AddParent(ReferenceTypeIds.HasComponent, node with { Kind = NodeKind.Article });
                    AddChild(ReferenceTypeIds.HasProperty, node with { Kind = NodeKind.InputArguments });
                    AddChild(ReferenceTypeIds.HasProperty, node with { Kind = NodeKind.OutputArguments });
                    break;
                case NodeKind.InputArguments:
                case NodeKind.OutputArguments:
                    AddParent(ReferenceTypeIds.HasProperty, node with { Kind = NodeKind.Withdraw });
                    break;
                default:
                    AddParent(ReferenceTypeIds.HasComponent, node with { Kind = NodeKind.Article });
                    break;
            }
            return new ValueTask<IReadOnlyList<NodeReference>>(references);

            void AddChild(NodeId referenceTypeId, Node child)
            {
                references.Add(new NodeReference(referenceTypeId, false, ToNodeId(child)));
            }

            void AddParent(NodeId referenceTypeId, Node parent)
            {
                references.Add(new NodeReference(referenceTypeId, true, ToNodeId(parent)));
            }
        }

        /// <inheritdoc/>
        public ValueTask ReadAsync(
            OperationContext context,
            double maxAge,
            ReadOnlyMemory<ReadOperation> operations,
            CancellationToken cancellationToken)
        {
            // a provider for a database would collect the articles of all operations here and
            // read them with one query.
            foreach (ReadOperation operation in operations.Span)
            {
                if (!TryFind(operation.Handle, out Node node, out Article? article))
                {
                    operation.SetError(StatusCodes.BadNodeIdUnknown);
                    continue;
                }

                ReadValueId request = operation.Request;
                if (!TryReadAttribute(Describe(operation.Handle!, node), article, node.Kind, request.AttributeId, out Variant value))
                {
                    operation.SetError(StatusCodes.BadAttributeIdInvalid);
                    continue;
                }

                if (request.AttributeId == Attributes.Value)
                {
                    ServiceResult error = BaseVariableState.ApplyIndexRangeAndDataEncoding(
                        m_context!.DefaultSystemContext,
                        operation.IndexRange,
                        request.DataEncoding,
                        ref value);
                    if (ServiceResult.IsBad(error))
                    {
                        operation.SetError(error);
                        continue;
                    }
                }

                // only the value has a source timestamp.
                DateTimeUtc now = m_context!.TimeProvider.GetUtcNow().UtcDateTime;
                DateTimeUtc sourceTimestamp = request.AttributeId == Attributes.Value ? now : DateTimeUtc.MinValue;
                operation.SetResult(new DataValue(value, StatusCodes.Good, sourceTimestamp, now));
            }
            return default;
        }

        /// <inheritdoc/>
        public ValueTask WriteAsync(
            OperationContext context,
            ReadOnlyMemory<WriteOperation> operations,
            CancellationToken cancellationToken)
        {
            foreach (WriteOperation operation in operations.Span)
            {
                operation.SetError(Write(operation));
            }
            return default;
        }

        /// <inheritdoc/>
        public ValueTask CallAsync(
            OperationContext context,
            ReadOnlyMemory<CallOperation> operations,
            CancellationToken cancellationToken)
        {
            foreach (CallOperation operation in operations.Span)
            {
                CallMethodResult result = Withdraw(operation);
                operation.SetResult(result, result.StatusCode);
            }
            return default;
        }

        private ServiceResult Write(WriteOperation operation)
        {
            if (!TryFind(operation.Handle, out Node node, out Article? article))
            {
                return StatusCodes.BadNodeIdUnknown;
            }
            // the host checked the permissions, the access level is up to the provider.
            if (operation.Request.AttributeId != Attributes.Value || node.Kind != NodeKind.Stock)
            {
                return StatusCodes.BadNotWritable;
            }
            if (!operation.IndexRange.IsNull)
            {
                return StatusCodes.BadIndexRangeInvalid;
            }

            DataValue value = operation.Request.Value;
            if (value.StatusCode != StatusCodes.Good ||
                value.SourceTimestamp != DateTimeUtc.MinValue ||
                value.ServerTimestamp != DateTimeUtc.MinValue)
            {
                return StatusCodes.BadWriteNotSupported;
            }
            if (!value.WrappedValue.TryGetValue(out uint stock))
            {
                return StatusCodes.BadTypeMismatch;
            }
            return m_store.TrySetStock(article!.Number, stock)
                ? ServiceResult.Good
                : StatusCodes.BadNodeIdUnknown;
        }

        private CallMethodResult Withdraw(CallOperation operation)
        {
            CallMethodRequest request = operation.Request;
            if (!TryFind(operation.Handle, out Node target, out Article? article))
            {
                return new CallMethodResult { StatusCode = StatusCodes.BadNodeIdUnknown };
            }
            // the host only checked that the method is a method of this provider.
            if (!TryParse(request.MethodId, out Node method) ||
                method != target with { Kind = NodeKind.Withdraw } ||
                target.Kind != NodeKind.Article)
            {
                return new CallMethodResult { StatusCode = StatusCodes.BadMethodInvalid };
            }
            if (request.InputArguments.Count != 1)
            {
                return new CallMethodResult
                {
                    StatusCode = request.InputArguments.Count == 0
                        ? StatusCodes.BadArgumentsMissing
                        : StatusCodes.BadTooManyArguments
                };
            }
            if (!request.InputArguments[0].TryGetValue(out uint quantity))
            {
                return InvalidQuantity(StatusCodes.BadTypeMismatch);
            }
            if (!m_store.TryWithdraw(article!.Number, quantity, out uint remaining))
            {
                return InvalidQuantity(StatusCodes.BadOutOfRange);
            }
            return new CallMethodResult
            {
                StatusCode = StatusCodes.Good,
                InputArgumentResults = [StatusCodes.Good],
                OutputArguments = [Variant.From(remaining)]
            };

            static CallMethodResult InvalidQuantity(StatusCode reason)
            {
                return new CallMethodResult
                {
                    StatusCode = StatusCodes.BadInvalidArgument,
                    InputArgumentResults = [reason]
                };
            }
        }

        /// <summary>
        /// What the host needs to know about a node, and what <see cref="ReadAsync"/> returns
        /// for every attribute but the value.
        /// </summary>
        private NodeMetadata Describe(NodeHandle handle, Node node)
        {
            string name = node.Kind == NodeKind.Article ? node.Number : node.Kind.ToString();
            var metadata = new NodeMetadata(handle, handle.NodeId)
            {
                NodeClass = node.Kind switch
                {
                    NodeKind.Warehouse or NodeKind.Article => NodeClass.Object,
                    NodeKind.Withdraw => NodeClass.Method,
                    _ => NodeClass.Variable
                },
                // the argument properties have the standard names of namespace 0.
                BrowseName = new QualifiedName(
                    name,
                    node.Kind is NodeKind.InputArguments or NodeKind.OutputArguments ? (ushort)0 : m_namespaceIndex),
                DisplayName = new LocalizedText(name),
                TypeDefinition = GetTypeDefinition(node.Kind),
                Executable = node.Kind == NodeKind.Withdraw
            };
            if (metadata.NodeClass == NodeClass.Variable)
            {
                metadata.AccessLevel = node.Kind == NodeKind.Stock
                    ? AccessLevels.CurrentReadOrWrite
                    : AccessLevels.CurrentRead;
                metadata.DataType = node.Kind switch
                {
                    NodeKind.Price => DataTypeIds.Double,
                    NodeKind.Stock => DataTypeIds.UInt32,
                    _ => DataTypeIds.Argument
                };
                metadata.ValueRank = node.Kind is NodeKind.InputArguments or NodeKind.OutputArguments
                    ? ValueRanks.OneDimension
                    : ValueRanks.Scalar;
            }
            return metadata;
        }

        private static bool TryReadAttribute(
            NodeMetadata metadata,
            Article? article,
            NodeKind kind,
            uint attributeId,
            out Variant value)
        {
            Variant? result = (metadata.NodeClass, attributeId) switch
            {
                (_, Attributes.NodeId) => Variant.From(metadata.NodeId),
                (_, Attributes.NodeClass) => Variant.From((int)metadata.NodeClass),
                (_, Attributes.BrowseName) => Variant.From(metadata.BrowseName),
                (_, Attributes.DisplayName) => Variant.From(metadata.DisplayName),
                (_, Attributes.WriteMask or Attributes.UserWriteMask) => Variant.From(0u),
                (NodeClass.Object, Attributes.EventNotifier) => Variant.From(EventNotifiers.None),
                (NodeClass.Method, Attributes.Executable or Attributes.UserExecutable) =>
                    Variant.From(metadata.Executable),
                (NodeClass.Variable, Attributes.DataType) => Variant.From(metadata.DataType),
                (NodeClass.Variable, Attributes.ValueRank) => Variant.From(metadata.ValueRank),
                // required for arrays; both argument properties have one element.
                (NodeClass.Variable, Attributes.ArrayDimensions) when metadata.ValueRank > 0 =>
                    Variant.From(s_argumentDimensions),
                (NodeClass.Variable, Attributes.AccessLevel or Attributes.UserAccessLevel) =>
                    Variant.From(metadata.AccessLevel),
                (NodeClass.Variable, Attributes.Historizing) => Variant.From(false),
                (NodeClass.Variable, Attributes.Value) => kind switch
                {
                    NodeKind.Price => Variant.From(article!.Price),
                    NodeKind.Stock => Variant.From(article!.Stock),
                    NodeKind.InputArguments => Variant.FromStructure(s_inputArguments),
                    _ => Variant.FromStructure(s_outputArguments)
                },
                _ => (Variant?)null
            };
            value = result ?? default;
            return result != null;
        }

        private static NodeId GetTypeDefinition(NodeKind kind)
        {
            return kind switch
            {
                NodeKind.Warehouse => ObjectTypeIds.FolderType,
                NodeKind.Article => ObjectTypeIds.BaseObjectType,
                NodeKind.Price or NodeKind.Stock => VariableTypeIds.BaseDataVariableType,
                NodeKind.Withdraw => NodeId.Null,
                _ => VariableTypeIds.PropertyType
            };
        }

        private bool TryFind(NodeHandle? handle, out Node node, out Article? article)
        {
            article = null;
            node = default;
            return handle != null &&
                TryParse(handle.NodeId, out node) &&
                (node.Kind == NodeKind.Warehouse || m_store.TryGet(node.Number, out article));
        }

        private NodeId ToNodeId(Node node)
        {
            string id = node.Kind switch
            {
                NodeKind.Warehouse => nameof(NodeKind.Warehouse),
                NodeKind.Article => $"{nameof(NodeKind.Warehouse)}.{node.Number}",
                NodeKind.InputArguments or NodeKind.OutputArguments =>
                    $"{nameof(NodeKind.Warehouse)}.{node.Number}.{nameof(NodeKind.Withdraw)}.{node.Kind}",
                _ => $"{nameof(NodeKind.Warehouse)}.{node.Number}.{node.Kind}"
            };
            return new NodeId(id, m_namespaceIndex);
        }

        private bool TryParse(NodeId nodeId, out Node node)
        {
            node = default;
            if (nodeId.NamespaceIndex != m_namespaceIndex || !nodeId.TryGetValue(out string id))
            {
                return false;
            }
            switch (id.Split('.'))
            {
                case [nameof(NodeKind.Warehouse)]:
                    node = new Node(NodeKind.Warehouse);
                    return true;
                case [nameof(NodeKind.Warehouse), string number]:
                    node = new Node(NodeKind.Article, number);
                    return true;
                case [nameof(NodeKind.Warehouse), string number, nameof(NodeKind.Price)]:
                    node = new Node(NodeKind.Price, number);
                    return true;
                case [nameof(NodeKind.Warehouse), string number, nameof(NodeKind.Stock)]:
                    node = new Node(NodeKind.Stock, number);
                    return true;
                case [nameof(NodeKind.Warehouse), string number, nameof(NodeKind.Withdraw)]:
                    node = new Node(NodeKind.Withdraw, number);
                    return true;
                case [nameof(NodeKind.Warehouse), string number, nameof(NodeKind.Withdraw), nameof(NodeKind.InputArguments)]:
                    node = new Node(NodeKind.InputArguments, number);
                    return true;
                case [nameof(NodeKind.Warehouse), string number, nameof(NodeKind.Withdraw), nameof(NodeKind.OutputArguments)]:
                    node = new Node(NodeKind.OutputArguments, number);
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// The nodes of an article, and the folder that holds the articles.
        /// </summary>
        private enum NodeKind
        {
            Warehouse,
            Article,
            Price,
            Stock,
            Withdraw,
            InputArguments,
            OutputArguments
        }

        /// <summary>
        /// A parsed NodeId.
        /// </summary>
        private readonly record struct Node(NodeKind Kind, string Number = "");

        private static readonly ArrayOf<Argument> s_inputArguments =
        [
            new Argument("Quantity", DataTypeIds.UInt32, ValueRanks.Scalar, "The number of pieces to take.")
        ];

        private static readonly ArrayOf<Argument> s_outputArguments =
        [
            new Argument("Remaining", DataTypeIds.UInt32, ValueRanks.Scalar, "The number of pieces left in stock.")
        ];

        private static readonly ArrayOf<uint> s_argumentDimensions = [1];

        private readonly WarehouseStore m_store;
        private INodeProviderContext? m_context;
        private ushort m_namespaceIndex;
    }
}
