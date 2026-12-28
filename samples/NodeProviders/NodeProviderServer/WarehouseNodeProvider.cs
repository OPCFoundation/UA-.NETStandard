// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua;
using Opc.Ua.Server;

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
    /// <see cref="GetMetadataAsync"/> and <see cref="GetReferencesAsync"/>, and answers every
    /// attribute but the value from the metadata. It also samples the monitored items with
    /// <see cref="ReadAsync"/>; a store that reports its changes would implement
    /// <see cref="IMonitoringNodeProvider"/> to push them.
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
            m_logger = context.Telemetry.CreateLogger<WarehouseNodeProvider>();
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
        public ValueTask<IReadOnlyList<ProviderReference>> GetReferencesAsync(
            OperationContext? context,
            NodeHandle handle,
            CancellationToken cancellationToken)
        {
            if (!TryFind(handle, out Node node, out _))
            {
                return new ValueTask<IReadOnlyList<ProviderReference>>([]);
            }

            var references = new List<ProviderReference>();
            NodeId typeDefinition = GetTypeDefinition(node.Kind);
            if (!typeDefinition.IsNull)
            {
                references.Add(new ProviderReference(ReferenceTypeIds.HasTypeDefinition, false, typeDefinition));
            }

            switch (node.Kind)
            {
                case NodeKind.Warehouse:
                    references.Add(new ProviderReference(ReferenceTypeIds.Organizes, true, ObjectIds.ObjectsFolder));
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
            return new ValueTask<IReadOnlyList<ProviderReference>>(references);

            void AddChild(NodeId referenceTypeId, Node child)
            {
                references.Add(new ProviderReference(referenceTypeId, false, ToNodeId(child)));
            }

            void AddParent(NodeId referenceTypeId, Node parent)
            {
                references.Add(new ProviderReference(referenceTypeId, true, ToNodeId(parent)));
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
                ReadValueId request = operation.Request;
                if (request.AttributeId != Attributes.Value)
                {
                    // the host answers from the metadata.
                    continue;
                }
                if (!TryFind(operation.Handle, out Node node, out Article? article))
                {
                    operation.SetError(StatusCodes.BadNodeIdUnknown);
                    continue;
                }

                Variant value = GetValue(node.Kind, article);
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

                DateTimeUtc now = m_context.TimeProvider.GetUtcNow().UtcDateTime;
                operation.SetResult(new DataValue(value, StatusCodes.Good, now, now));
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
            ServerSystemContext? auditContext = null;
            foreach (CallOperation operation in operations.Span)
            {
                CallMethodResult result = Withdraw(operation);
                // the host audits the calls it refuses, the provider the ones it runs: only the
                // provider knows whether an argument is secret. The quantity is not.
                if (m_context!.Auditing)
                {
                    m_context.ReportAuditUpdateMethodEvent(
                        auditContext ??= m_context.DefaultSystemContext.Copy(context),
                        operation.Request.ObjectId,
                        operation.Request.MethodId,
                        operation.Request.InputArguments,
                        "Method/Call",
                        result.StatusCode,
                        m_logger!);
                }
                operation.SetResult(result, result.StatusCode);
                if (operation.Error?.StatusCode == StatusCodes.BadResponseTooLarge)
                {
                    // the whole request fails: do not withdraw more.
                    break;
                }
            }
            return default;
        }

        private ServiceResult Write(WriteOperation operation)
        {
            if (!TryFind(operation.Handle, out Node node, out Article? article))
            {
                return StatusCodes.BadNodeIdUnknown;
            }
            // the host checked the permissions and the access level.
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
        /// What the host needs to know about a node: it answers every attribute but the value
        /// from here and refuses what the access level does not allow.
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
                if (node.Kind is NodeKind.InputArguments or NodeKind.OutputArguments)
                {
                    metadata.ValueRank = ValueRanks.OneDimension;
                    // both argument properties have one element.
                    metadata.ArrayDimensions = s_argumentDimensions;
                }
                else
                {
                    metadata.ValueRank = ValueRanks.Scalar;
                }
            }
            return metadata;
        }

        private static Variant GetValue(NodeKind kind, Article? article)
        {
            return kind switch
            {
                NodeKind.Price => Variant.From(article!.Price),
                NodeKind.Stock => Variant.From(article!.Stock),
                NodeKind.InputArguments => Variant.FromStructure(s_inputArguments),
                _ => Variant.FromStructure(s_outputArguments)
            };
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
        private ILogger? m_logger;
        private ushort m_namespaceIndex;
    }
}
