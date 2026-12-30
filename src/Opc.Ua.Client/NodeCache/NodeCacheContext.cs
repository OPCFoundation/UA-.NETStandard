// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Client
{
    /// <summary>
    /// Node cache context provides
    /// </summary>
    public sealed class NodeCacheContext : INodeCacheContext
    {
        /// <summary>
        /// Create node cache context
        /// </summary>
        /// <param name="session"></param>
        public NodeCacheContext(ISessionClient session)
        {
            m_session = session;
        }

        /// <inheritdoc/>
        public NamespaceTable NamespaceUris => m_session.MessageContext.NamespaceUris;

        /// <inheritdoc/>
        public StringTable ServerUris => m_session.MessageContext.ServerUris;

        /// <summary>
        /// Gets the client that owns the metadata used for node reads.
        /// </summary>
        internal ISessionClient Session => m_session;

        /// <summary>
        /// Prevents lazy discovery from treating an inaccessible definition as a legacy server.
        /// </summary>
        internal bool CheckDataTypeDefinitionStatus { get; init; }

        /// <inheritdoc/>
        public async ValueTask<ArrayOf<ReferenceDescription>> FetchReferencesAsync(
            RequestHeader? requestHeader,
            NodeId nodeId,
            CancellationToken ct = default)
        {
            var browser = new Browser(m_session, new BrowserOptions
            {
                RequestHeader = requestHeader,
                BrowseDirection = BrowseDirection.Both,
                ReferenceTypeId = NodeId.Null,
                IncludeSubtypes = true,
                NodeClassMask = 0
            });
            ResultSet<ArrayOf<ReferenceDescription>> results =
                await browser.BrowseAsync([nodeId], ct).ConfigureAwait(false);
            // Surface the browse error. Returning the empty result set would
            // make the node cache store "this node has no references" for a
            // node the server merely refused to browse (BadUserAccessDenied,
            // BadNodeIdUnknown), and every type-hierarchy query answered from
            // that entry would be silently wrong until the entry expires.
            ServiceResult error = results.Errors[0];
            if (ServiceResult.IsBad(error))
            {
                throw new ServiceResultException(error);
            }
            return results.Results[0];
        }

        /// <inheritdoc/>
        public ValueTask<ResultSet<ArrayOf<ReferenceDescription>>> FetchReferencesAsync(
            RequestHeader? requestHeader,
            ArrayOf<NodeId> nodeIds,
            CancellationToken ct = default)
        {
            if (nodeIds.Count == 0)
            {
                return new ValueTask<ResultSet<ArrayOf<ReferenceDescription>>>(
                    ResultSet<ArrayOf<ReferenceDescription>>.Empty);
            }
            var browser = new Browser(m_session, new BrowserOptions
            {
                RequestHeader = requestHeader,
                BrowseDirection = BrowseDirection.Both,
                ReferenceTypeId = NodeId.Null,
                IncludeSubtypes = true,
                NodeClassMask = 0
            });
            return browser.BrowseAsync(nodeIds, ct);
        }

        /// <inheritdoc/>
        public async ValueTask<ResultSet<Node>> FetchNodesAsync(
            RequestHeader? requestHeader,
            ArrayOf<NodeId> nodeIds,
            bool skipOptionalAttributes = false,
            CancellationToken ct = default)
        {
            if (nodeIds.Count == 0)
            {
                return ResultSet<Node>.Empty;
            }

            var nodeCollection = new List<Node>(nodeIds.Count);

            // first read only nodeclasses for nodes from server.
            ArrayOf<ReadValueId> itemsToRead = nodeIds
                .ConvertAll(nodeId => new ReadValueId
                {
                    NodeId = nodeId,
                    AttributeId = Attributes.NodeClass
                });

            ReadResponse readResponse = await m_session.ReadAsync(
                requestHeader,
                0,
                TimestampsToReturn.Neither,
                itemsToRead,
                ct)
                .ConfigureAwait(false);

            ArrayOf<DataValue> nodeClassValues = readResponse.Results;
            ArrayOf<DiagnosticInfo> diagnosticInfos = readResponse.DiagnosticInfos;

            ClientBase.ValidateResponse(nodeClassValues, itemsToRead);
            ClientBase.ValidateDiagnosticInfos(diagnosticInfos, itemsToRead);

            // second determine attributes to read per nodeclass
            var attributesPerNodeId = new List<IDictionary<uint, DataValue>?>(nodeIds.Count);
            var serviceResults = new List<ServiceResult>(nodeIds.Count);
            var attributesToRead = new List<ReadValueId>();

            CreateAttributesReadNodesRequest(
                readResponse.ResponseHeader,
                itemsToRead,
                nodeClassValues,
                diagnosticInfos,
                attributesToRead,
                attributesPerNodeId,
                nodeCollection,
                serviceResults,
                skipOptionalAttributes);

            if (attributesToRead.Count > 0)
            {
                itemsToRead = attributesToRead.ToArrayOf();
                readResponse = await m_session.ReadAsync(
                    requestHeader,
                    0,
                    TimestampsToReturn.Neither,
                    itemsToRead,
                    ct)
                    .ConfigureAwait(false);

                ArrayOf<DataValue> values = readResponse.Results;
                diagnosticInfos = readResponse.DiagnosticInfos;

                ValidateAttributeResults(readResponse, itemsToRead);

                ProcessAttributesReadNodesResponse(
                    readResponse.ResponseHeader,
                    itemsToRead,
                    attributesPerNodeId,
                    values,
                    diagnosticInfos,
                    nodeCollection,
                    serviceResults);
            }

            return ResultSet.From(nodeCollection, serviceResults);
        }

        /// <inheritdoc/>
        public async ValueTask<ResultSet<Node>> FetchNodesAsync(
            RequestHeader? requestHeader,
            ArrayOf<NodeId> nodeIds,
            NodeClass nodeClass,
            bool skipOptionalAttributes = false,
            CancellationToken ct = default)
        {
            if (nodeIds.Count == 0)
            {
                return ResultSet<Node>.Empty;
            }

            if (nodeClass == NodeClass.Unspecified)
            {
                return await FetchNodesAsync(
                    requestHeader,
                    nodeIds,
                    skipOptionalAttributes, ct).ConfigureAwait(false);
            }

            var nodeCollection = new List<Node>(nodeIds.Count);
            // determine attributes to read for nodeclass
            var attributesPerNodeId = new List<IDictionary<uint, DataValue>?>(nodeIds.Count);
            var attributesToRead = new List<ReadValueId>();

            CreateNodeClassAttributesReadNodesRequest(
                nodeIds,
                nodeClass,
                attributesToRead,
                attributesPerNodeId,
                nodeCollection,
                skipOptionalAttributes);

            var itemsToRead = attributesToRead.ToArrayOf();
            ReadResponse readResponse = await m_session.ReadAsync(
                requestHeader,
                0,
                TimestampsToReturn.Neither,
                itemsToRead,
                ct)
                .ConfigureAwait(false);

            ArrayOf<DataValue> values = readResponse.Results;
            ArrayOf<DiagnosticInfo> diagnosticInfos = readResponse.DiagnosticInfos;

            ValidateAttributeResults(readResponse, itemsToRead);

            List<ServiceResult> serviceResults = new ServiceResult[nodeIds.Count].ToList();
            ProcessAttributesReadNodesResponse(
                readResponse.ResponseHeader,
                itemsToRead,
                attributesPerNodeId,
                values,
                diagnosticInfos,
                nodeCollection,
                serviceResults);

            return ResultSet.From(nodeCollection, serviceResults);
        }

        /// <inheritdoc/>
        public async ValueTask<Node> FetchNodeAsync(
            RequestHeader? requestHeader,
            NodeId nodeId,
            NodeClass nodeClass = NodeClass.Unspecified,
            bool skipOptionalAttributes = false,
            CancellationToken ct = default)
        {
            // build list of attributes.
            IDictionary<uint, DataValue> attributes = CreateAttributes(
                nodeClass,
                skipOptionalAttributes);

            // build list of values to read.
            var itemsToRead = attributes.Keys
                .Select(attributeId => new ReadValueId
                {
                    NodeId = nodeId,
                    AttributeId = attributeId
                }).ToArrayOf();

            // read from server.
            ReadResponse readResponse = await m_session.ReadAsync(
                requestHeader,
                0,
                TimestampsToReturn.Neither,
                itemsToRead,
                ct)
                .ConfigureAwait(false);

            ArrayOf<DataValue> values = readResponse.Results;
            ArrayOf<DiagnosticInfo> diagnosticInfos = readResponse.DiagnosticInfos;

            ValidateAttributeResults(readResponse, itemsToRead);

            return ProcessReadResponse(
                readResponse.ResponseHeader,
                attributes,
                itemsToRead,
                values,
                diagnosticInfos);
        }

        /// <inheritdoc/>
        public async ValueTask<DataValue> FetchValueAsync(
            RequestHeader? requestHeader,
            NodeId nodeId,
            CancellationToken ct = default)
        {
            ArrayOf<ReadValueId> itemsToRead =
            [
                new ReadValueId
                {
                    NodeId = nodeId,
                    AttributeId = Attributes.Value
                }
            ];

            // read from server.
            ReadResponse readResponse = await m_session.ReadAsync(
                requestHeader,
                0,
                TimestampsToReturn.Both,
                itemsToRead,
                ct)
                .ConfigureAwait(false);

            ArrayOf<DataValue> values = readResponse.Results;
            ArrayOf<DiagnosticInfo> diagnosticInfos = readResponse.DiagnosticInfos;

            ClientBase.ValidateResponse(values, itemsToRead);
            ClientBase.ValidateDiagnosticInfos(diagnosticInfos, itemsToRead);

            if (StatusCode.IsBad(values[0].StatusCode))
            {
                ServiceResult result = ClientBase.GetResult(
                    values[0].StatusCode,
                    0,
                    diagnosticInfos,
                    readResponse.ResponseHeader);
                throw new ServiceResultException(result);
            }

            return values[0];
        }

        /// <inheritdoc/>
        public async ValueTask<ResultSet<DataValue>> FetchValuesAsync(
            RequestHeader? requestHeader,
            ArrayOf<NodeId> nodeIds,
            CancellationToken ct = default)
        {
            if (nodeIds.Count == 0)
            {
                return ResultSet<DataValue>.Empty;
            }

            // read all values from server.
            ArrayOf<ReadValueId> itemsToRead = nodeIds
                .ConvertAll(nodeId => new ReadValueId
                {
                    NodeId = nodeId,
                    AttributeId = Attributes.Value
                });

            // read from server.
            var errors = new ServiceResult[itemsToRead.Count];

            ReadResponse readResponse = await m_session.ReadAsync(
                requestHeader,
                0,
                TimestampsToReturn.Both,
                itemsToRead,
                ct)
                .ConfigureAwait(false);

            ArrayOf<DataValue> values = readResponse.Results;
            ArrayOf<DiagnosticInfo> diagnosticInfos = readResponse.DiagnosticInfos;

            ClientBase.ValidateResponse(values, itemsToRead);
            ClientBase.ValidateDiagnosticInfos(diagnosticInfos, itemsToRead);

            for (int ii = 0; ii < values.Count; ii++)
            {
                ServiceResult result = ServiceResult.Good;
                if (StatusCode.IsBad(values[ii].StatusCode))
                {
                    result = ClientBase.GetResult(
                        values[ii].StatusCode,
                        ii,
                        diagnosticInfos,
                        readResponse.ResponseHeader);
                }
                errors[ii] = result;
            }

            return ResultSet.From(values, errors);
        }

        /// <summary>
        /// Creates a read request with attributes determined by the NodeClass.
        /// </summary>
        private static void CreateAttributesReadNodesRequest(
            ResponseHeader responseHeader,
            ArrayOf<ReadValueId> itemsToRead,
            ArrayOf<DataValue> nodeClassValues,
            ArrayOf<DiagnosticInfo> diagnosticInfos,
            List<ReadValueId> attributesToRead,
            List<IDictionary<uint, DataValue>?> attributesPerNodeId,
            List<Node> nodeCollection,
            List<ServiceResult> errors,
            bool skipOptionalAttributes)
        {
            for (int ii = 0; ii < itemsToRead.Count; ii++)
            {
                var node = new Node { NodeId = itemsToRead[ii].NodeId };
                if (!nodeClassValues[ii].IsGood)
                {
                    nodeCollection.Add(node);
                    errors.Add(
                        new ServiceResult(
                            nodeClassValues[ii].StatusCode,
                            ii,
                            diagnosticInfos,
                            responseHeader.StringTable));
                    attributesPerNodeId.Add(null);
                    continue;
                }

                // check for valid node class.
                if (!nodeClassValues[ii].WrappedValue.TryGetValue(out NodeClass nodeClass))
                {
                    if (nodeClassValues[ii].WrappedValue.TryGetValue(out int nc))
                    {
                        nodeClass = (NodeClass)nc;
                    }
                    else
                    {
                        nodeCollection.Add(node);
                        errors.Add(
                            ServiceResult.Create(
                                StatusCodes.BadUnexpectedError,
                                "Node does not have a valid value for NodeClass: {0}.",
                                nodeClassValues[ii].WrappedValue));
                        attributesPerNodeId.Add(null);
                        continue;
                    }
                }

                node.NodeClass = nodeClass;
                Dictionary<uint, DataValue> attributes;
                try
                {
                    attributes = CreateAttributes(
                        node.NodeClass,
                        skipOptionalAttributes);
                }
                catch (ServiceResultException sre)
                {
                    // An undefined NodeClass value fails this node only, not
                    // every other node of the batch.
                    nodeCollection.Add(node);
                    errors.Add(sre.Result);
                    attributesPerNodeId.Add(null);
                    continue;
                }
                foreach (uint attributeId in attributes.Keys)
                {
                    var itemToRead = new ReadValueId
                    {
                        NodeId = node.NodeId,
                        AttributeId = attributeId
                    };
                    attributesToRead.Add(itemToRead);
                }

                nodeCollection.Add(node);
                errors.Add(ServiceResult.Good);
                attributesPerNodeId.Add(attributes);
            }
        }

        private void ValidateAttributeResults(ReadResponse response, ArrayOf<ReadValueId> items)
        {
            ClientBase.ValidateResponse(response.Results, items);
            ClientBase.ValidateDiagnosticInfos(response.DiagnosticInfos, items);
            if (!CheckDataTypeDefinitionStatus)
            {
                return;
            }

            // The general node cache tolerates optional attribute errors. For discovery,
            // preserve failures before the cache can replace them with a placeholder node.
            for (int i = 0; i < items.Count; i++)
            {
                if (items[i].AttributeId != Attributes.DataTypeDefinition)
                {
                    continue;
                }
                DataValue value = response.Results[i];
                if (!value.IsGood)
                {
                    if (value.StatusCode != StatusCodes.BadAttributeIdInvalid &&
                        value.StatusCode != StatusCodes.BadNotSupported)
                    {
                        throw ServiceResultException.Create(value.StatusCode, i, response.DiagnosticInfos,
                            response.ResponseHeader.StringTable);
                    }
                }
                else if (!value.WrappedValue.IsNull && !value.WrappedValue.TryGetValue(out ExtensionObject _))
                {
                    throw new ServiceResultException(StatusCodes.BadTypeMismatch,
                        "DataTypeDefinition is not an ExtensionObject.");
                }
            }
        }

        /// <summary>
        /// Builds the node collection results based on the attribute values of the read response.
        /// </summary>
        /// <param name="responseHeader">The response requestHeader of the read request.</param>
        /// <param name="attributesToRead">The collection of all attributes to read passed in the read request.</param>
        /// <param name="attributesPerNodeId">The attributes requested per NodeId</param>
        /// <param name="values">The attribute values returned by the read request.</param>
        /// <param name="diagnosticInfos">The diagnostic info returned by the read request.</param>
        /// <param name="nodeCollection">The node collection which holds the results.</param>
        /// <param name="errors">The service results for each node.</param>
        private static void ProcessAttributesReadNodesResponse(
            ResponseHeader responseHeader,
            ArrayOf<ReadValueId> attributesToRead,
            List<IDictionary<uint, DataValue>?> attributesPerNodeId,
            ArrayOf<DataValue> values,
            ArrayOf<DiagnosticInfo> diagnosticInfos,
            List<Node> nodeCollection,
            List<ServiceResult> errors)
        {
            int readIndex = 0;
            for (int ii = 0; ii < nodeCollection.Count; ii++)
            {
                IDictionary<uint, DataValue>? attributes = attributesPerNodeId[ii];
                if (attributes == null)
                {
                    continue;
                }

                int readCount = attributes.Count;
                ArrayOf<ReadValueId> subRangeAttributes = attributesToRead.Slice(readIndex, readCount);
                ArrayOf<DataValue> subRangeValues = values.Slice(readIndex, readCount);
                ArrayOf<DiagnosticInfo> subRangeDiagnostics =
                    diagnosticInfos.Count > 0
                        ? diagnosticInfos.Slice(readIndex, readCount)
                        : diagnosticInfos;
                try
                {
                    nodeCollection[ii] = ProcessReadResponse(
                        responseHeader,
                        attributes,
                        subRangeAttributes,
                        subRangeValues,
                        subRangeDiagnostics);
                    errors[ii] = ServiceResult.Good;
                }
                catch (ServiceResultException sre)
                {
                    errors[ii] = sre.Result;
                }
                readIndex += readCount;
            }
        }

        /// <summary>
        /// Returns a read attribute. The attribute set was built for the
        /// NodeClass the caller expected; when the server reports another
        /// NodeClass the attributes that class needs were never read.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private static DataValue GetAttribute(
            IDictionary<uint, DataValue> attributes,
            uint attributeId)
        {
            if (!attributes.TryGetValue(attributeId, out DataValue value))
            {
                throw new ServiceResultException(
                    StatusCodes.BadNodeClassInvalid,
                    "The NodeClass of the node does not match the requested NodeClass.");
            }
            return value;
        }

        /// <summary>
        /// Creates a Node based on the read response.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private static Node ProcessReadResponse(
            ResponseHeader responseHeader,
            IDictionary<uint, DataValue> attributes,
            ArrayOf<ReadValueId> itemsToRead,
            ArrayOf<DataValue> values,
            ArrayOf<DiagnosticInfo> diagnosticInfos)
        {
            // process results.
            NodeClass nodeClass = default;

            for (int ii = 0; ii < itemsToRead.Count; ii++)
            {
                uint attributeId = itemsToRead[ii].AttributeId;

                // the node probably does not exist if the node class is not found.
                if (attributeId == Attributes.NodeClass)
                {
                    if (!values[ii].IsGood)
                    {
                        throw ServiceResultException.Create(
                            values[ii].StatusCode,
                            ii,
                            diagnosticInfos,
                            responseHeader.StringTable);
                    }

                    // check for valid node class.
                    if (!values[ii].WrappedValue.TryGetValue(out nodeClass))
                    {
                        throw ServiceResultException.Unexpected(
                            "Node does not have a valid value for NodeClass: {0}.",
                            values[ii]);
                    }
                }
                else if (!values[ii].IsGood)
                {
                    // check for unsupported attributes.
                    if (values[ii].StatusCode == StatusCodes.BadAttributeIdInvalid)
                    {
                        continue;
                    }

                    // ignore errors on optional attributes
                    if (StatusCode.IsBad(values[ii].StatusCode) &&
                        attributeId
                            is Attributes.AccessRestrictions
                                or Attributes.Description
                                or Attributes.RolePermissions
                                or Attributes.UserRolePermissions
                                or Attributes.UserWriteMask
                                or Attributes.WriteMask
                                or Attributes.AccessLevelEx
                                or Attributes.ArrayDimensions
                                or Attributes.DataTypeDefinition
                                or Attributes.InverseName
                                or Attributes.MinimumSamplingInterval)
                    {
                        continue;
                    }

                    // all supported attributes must be readable.
                    if (attributeId != Attributes.Value)
                    {
                        throw ServiceResultException.Create(
                            values[ii].StatusCode,
                            ii,
                            diagnosticInfos,
                            responseHeader.StringTable);
                    }
                }

                attributes[attributeId] = values[ii];
            }

            Node node;
            DataValue value;
            switch (nodeClass)
            {
                case NodeClass.Object:
                    var objectNode = new ObjectNode();

                    value = GetAttribute(attributes, Attributes.EventNotifier);
                    if (value.IsNull)
                    {
                        throw ServiceResultException.Unexpected(
                            "Object does not support the EventNotifier attribute.");
                    }

                    objectNode.EventNotifier = value.WrappedValue.GetByte();
                    node = objectNode;
                    break;
                case NodeClass.ObjectType:
                    var objectTypeNode = new ObjectTypeNode();

                    value = GetAttribute(attributes, Attributes.IsAbstract);
                    if (value.IsNull)
                    {
                        throw ServiceResultException.Unexpected(
                            "ObjectType does not support the IsAbstract attribute.");
                    }

                    objectTypeNode.IsAbstract = value.WrappedValue.GetBoolean();
                    node = objectTypeNode;
                    break;
                case NodeClass.Variable:
                    var variableNode = new VariableNode();

                    // DataType Attribute
                    value = GetAttribute(attributes, Attributes.DataType);
                    if (value.IsNull)
                    {
                        throw ServiceResultException.Unexpected(
                            "Variable does not support the DataType attribute.");
                    }

                    variableNode.DataType = value.WrappedValue.GetNodeId();

                    // ValueRank Attribute
                    value = GetAttribute(attributes, Attributes.ValueRank);
                    if (value.IsNull)
                    {
                        throw ServiceResultException.Unexpected(
                            "Variable does not support the ValueRank attribute.");
                    }

                    variableNode.ValueRank = value.WrappedValue.GetInt32();

                    // ArrayDimensions Attribute
                    value = GetAttribute(attributes, Attributes.ArrayDimensions);

                    if (!value.IsNull)
                    {
                        if (!value.WrappedValue.TryGetValue(out ArrayOf<uint> arrayDimensions1))
                        {
                            variableNode.ArrayDimensions = [];
                        }
                        else
                        {
                            variableNode.ArrayDimensions = arrayDimensions1;
                        }
                    }

                    // AccessLevel Attribute
                    value = GetAttribute(attributes, Attributes.AccessLevel);
                    if (value.IsNull)
                    {
                        throw ServiceResultException.Unexpected(
                            "Variable does not support the AccessLevel attribute.");
                    }

                    variableNode.AccessLevel = value.WrappedValue.GetByte();

                    // UserAccessLevel Attribute
                    value = GetAttribute(attributes, Attributes.UserAccessLevel);
                    if (value.IsNull)
                    {
                        throw ServiceResultException.Unexpected(
                            "Variable does not support the UserAccessLevel attribute.");
                    }

                    variableNode.UserAccessLevel = value.WrappedValue.GetByte();

                    // Historizing Attribute
                    value = GetAttribute(attributes, Attributes.Historizing);
                    if (value.IsNull)
                    {
                        throw ServiceResultException.Unexpected(
                            "Variable does not support the Historizing attribute.");
                    }

                    variableNode.Historizing = value.WrappedValue.GetBoolean();

                    // MinimumSamplingInterval Attribute
                    value = GetAttribute(attributes, Attributes.MinimumSamplingInterval);
                    if (!value.IsNull)
                    {
                        variableNode.MinimumSamplingInterval =
                            (double)value.WrappedValue.ConvertToDouble();
                    }

                    // AccessLevelEx Attribute
                    value = GetAttribute(attributes, Attributes.AccessLevelEx);
                    if (!value.IsNull)
                    {
                        variableNode.AccessLevelEx = value.WrappedValue.GetUInt32();
                    }

                    node = variableNode;
                    break;
                case NodeClass.VariableType:
                    var variableTypeNode = new VariableTypeNode();

                    // IsAbstract Attribute
                    value = GetAttribute(attributes, Attributes.IsAbstract);
                    if (value.IsNull)
                    {
                        throw ServiceResultException.Unexpected(
                            "VariableType does not support the IsAbstract attribute.");
                    }

                    variableTypeNode.IsAbstract = value.WrappedValue.GetBoolean();

                    // DataType Attribute
                    value = GetAttribute(attributes, Attributes.DataType);
                    if (value.IsNull)
                    {
                        throw ServiceResultException.Unexpected(
                            "VariableType does not support the DataType attribute.");
                    }

                    variableTypeNode.DataType = value.WrappedValue.GetNodeId();

                    // ValueRank Attribute
                    value = GetAttribute(attributes, Attributes.ValueRank);
                    if (value.IsNull)
                    {
                        throw ServiceResultException.Unexpected(
                            "VariableType does not support the ValueRank attribute.");
                    }

                    variableTypeNode.ValueRank = value.WrappedValue.GetInt32();

                    // ArrayDimensions Attribute
                    value = GetAttribute(attributes, Attributes.ArrayDimensions);

                    if (!value.IsNull &&
                        value.WrappedValue.TryGetValue(out ArrayOf<uint> arrayDimensions2))
                    {
                        variableTypeNode.ArrayDimensions = arrayDimensions2;
                    }

                    node = variableTypeNode;
                    break;
                case NodeClass.Method:
                    var methodNode = new MethodNode();

                    // Executable Attribute
                    value = GetAttribute(attributes, Attributes.Executable);
                    if (value.IsNull)
                    {
                        throw ServiceResultException.Unexpected(
                            "Method does not support the Executable attribute.");
                    }

                    methodNode.Executable = value.WrappedValue.GetBoolean();

                    // UserExecutable Attribute
                    value = GetAttribute(attributes, Attributes.UserExecutable);
                    if (value.IsNull)
                    {
                        throw ServiceResultException.Unexpected(
                            "Method does not support the UserExecutable attribute.");
                    }

                    methodNode.UserExecutable = value.WrappedValue.GetBoolean();

                    node = methodNode;
                    break;
                case NodeClass.DataType:
                    var dataTypeNode = new DataTypeNode();

                    // IsAbstract Attribute
                    value = GetAttribute(attributes, Attributes.IsAbstract);
                    if (value.IsNull)
                    {
                        throw ServiceResultException.Unexpected(
                            "DataType does not support the IsAbstract attribute.");
                    }

                    dataTypeNode.IsAbstract = value.WrappedValue.GetBoolean();

                    // DataTypeDefinition Attribute
                    value = GetAttribute(attributes, Attributes.DataTypeDefinition);

                    if (!value.IsNull && value.WrappedValue.TryGetValue(out ExtensionObject definition))
                    {
                        dataTypeNode.DataTypeDefinition = ReadDataTypeDefinition(definition);
                    }

                    node = dataTypeNode;
                    break;
                case NodeClass.ReferenceType:
                    var referenceTypeNode = new ReferenceTypeNode();

                    // IsAbstract Attribute
                    value = GetAttribute(attributes, Attributes.IsAbstract);
                    if (value.IsNull)
                    {
                        throw ServiceResultException.Unexpected(
                            "ReferenceType does not support the IsAbstract attribute.");
                    }

                    referenceTypeNode.IsAbstract = value.WrappedValue.GetBoolean();

                    // Symmetric Attribute
                    value = GetAttribute(attributes, Attributes.Symmetric);
                    if (value.IsNull)
                    {
                        throw ServiceResultException.Unexpected(
                            "ReferenceType does not support the Symmetric attribute.");
                    }

                    referenceTypeNode.Symmetric = value.WrappedValue.GetBoolean();

                    // InverseName Attribute
                    value = GetAttribute(attributes, Attributes.InverseName);

                    if (!value.IsNull &&
                        value.WrappedValue.TryGetValue(out LocalizedText inverseName))
                    {
                        referenceTypeNode.InverseName = inverseName;
                    }

                    node = referenceTypeNode;
                    break;
                case NodeClass.View:
                    var viewNode = new ViewNode();

                    // EventNotifier Attribute
                    value = GetAttribute(attributes, Attributes.EventNotifier);
                    if (value.IsNull)
                    {
                        throw ServiceResultException.Unexpected(
                            "View does not support the EventNotifier attribute.");
                    }

                    viewNode.EventNotifier = value.WrappedValue.GetByte();

                    // ContainsNoLoops Attribute
                    value = GetAttribute(attributes, Attributes.ContainsNoLoops);
                    if (value.IsNull)
                    {
                        throw ServiceResultException.Unexpected(
                            "View does not support the ContainsNoLoops attribute.");
                    }

                    viewNode.ContainsNoLoops = value.WrappedValue.GetBoolean();

                    node = viewNode;
                    break;
                case NodeClass.Unspecified:
                    throw ServiceResultException.Unexpected(
                        "Node does not have a valid value for NodeClass: {0}.",
                        nodeClass);
                default:
                    throw ServiceResultException.Unexpected(
                        $"Unexpected NodeClass: {nodeClass}.");
            }

            // NodeId Attribute
            value = GetAttribute(attributes, Attributes.NodeId);
            if (value.IsNull)
            {
                throw ServiceResultException.Unexpected(
                    "Node does not support the NodeId attribute.");
            }

            node.NodeId = value.WrappedValue.GetNodeId();
            node.NodeClass = nodeClass;

            // BrowseName Attribute
            value = GetAttribute(attributes, Attributes.BrowseName);
            if (value.IsNull)
            {
                throw ServiceResultException.Unexpected(
                    "Node does not support the BrowseName attribute.");
            }

            node.BrowseName = value.WrappedValue.GetQualifiedName();

            // DisplayName Attribute
            value = GetAttribute(attributes, Attributes.DisplayName);
            if (value.IsNull)
            {
                throw ServiceResultException.Unexpected(
                    "Node does not support the DisplayName attribute.");
            }

            node.DisplayName = value.WrappedValue.GetLocalizedText();

            // all optional attributes follow

            // Description Attribute
            if (attributes.TryGetValue(Attributes.Description, out value) &&
                !value.IsNull &&
                !value.WrappedValue.IsNull)
            {
                node.Description = value.WrappedValue.GetLocalizedText();
            }

            // WriteMask Attribute
            if (attributes.TryGetValue(Attributes.WriteMask, out value) &&
                !value.IsNull)
            {
                node.WriteMask = value.WrappedValue.GetUInt32();
            }

            // UserWriteMask Attribute
            if (attributes.TryGetValue(Attributes.UserWriteMask, out value) &&
                !value.IsNull)
            {
                node.UserWriteMask = value.WrappedValue.GetUInt32();
            }

            // RolePermissions Attribute
            if (attributes.TryGetValue(Attributes.RolePermissions, out value) &&
                !value.IsNull &&
                value.WrappedValue.TryGetValue(out ArrayOf<ExtensionObject> rolePermissions))
            {
                node.RolePermissions = rolePermissions.ConvertAll(ReadRolePermission);
            }

            // UserRolePermissions Attribute
            if (attributes.TryGetValue(Attributes.UserRolePermissions, out value) &&
                !value.IsNull &&
                value.WrappedValue.TryGetValue(out ArrayOf<ExtensionObject> userRolePermissions))
            {
                node.UserRolePermissions = userRolePermissions.ConvertAll(ReadRolePermission);
            }

            // AccessRestrictions Attribute
            if (attributes.TryGetValue(Attributes.AccessRestrictions, out value) &&
                !value.IsNull)
            {
                node.AccessRestrictions = value.WrappedValue.GetUInt16();
            }

            return node;
        }

        private static RolePermissionType ReadRolePermission(ExtensionObject body)
        {
            if (body.CapturePolicy != null &&
                body.TypeId != DataTypeIds.RolePermissionType &&
                body.TypeId != ObjectIds.RolePermissionType_Encoding_DefaultBinary &&
                body.TypeId != ObjectIds.RolePermissionType_Encoding_DefaultXml)
            {
                throw new ServiceResultException(StatusCodes.BadNotSupported,
                    "Expected a standard RolePermissionType in the role permissions attribute.");
            }
            // Preserve null entries for untyped legacy values, but never for a failed retained decode.
            return body.TryGetOrDecodeRegisteredValue(out RolePermissionType? permission) ? permission : null!;
        }

        private static ExtensionObject ReadDataTypeDefinition(ExtensionObject body)
        {
            // A vendor-defined subtype remains an application value. Only replay standard metadata.
            if (body.CapturePolicy != null &&
                (body.TypeId == DataTypeIds.StructureDefinition ||
                    body.TypeId == ObjectIds.StructureDefinition_Encoding_DefaultBinary ||
                    body.TypeId == ObjectIds.StructureDefinition_Encoding_DefaultXml ||
                    body.TypeId == DataTypeIds.EnumDefinition ||
                    body.TypeId == ObjectIds.EnumDefinition_Encoding_DefaultBinary ||
                    body.TypeId == ObjectIds.EnumDefinition_Encoding_DefaultXml) &&
                body.TryGetOrDecodeRegisteredValue(out DataTypeDefinition? definition))
            {
                return new ExtensionObject(body.TypeId, definition);
            }
            return body;
        }

        /// <summary>
        /// Create a dictionary of attributes to read for a nodeclass.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private static Dictionary<uint, DataValue> CreateAttributes(
            NodeClass nodeClass,
            bool skipOptionalAttributes)
        {
            // Attributes to read for all types of nodes
            var attributes = new Dictionary<uint, DataValue>(Attributes.MaxAttributes)
            {
                { Attributes.NodeId, default },
                { Attributes.NodeClass, default },
                { Attributes.BrowseName, default },
                { Attributes.DisplayName, default }
            };

            switch (nodeClass)
            {
                case NodeClass.Object:
                    attributes.Add(Attributes.EventNotifier, default);
                    break;
                case NodeClass.Variable:
                    attributes.Add(Attributes.DataType, default);
                    attributes.Add(Attributes.ValueRank, default);
                    attributes.Add(Attributes.ArrayDimensions, default);
                    attributes.Add(Attributes.AccessLevel, default);
                    attributes.Add(Attributes.UserAccessLevel, default);
                    attributes.Add(Attributes.Historizing, default);
                    attributes.Add(Attributes.MinimumSamplingInterval, default);
                    attributes.Add(Attributes.AccessLevelEx, default);
                    break;
                case NodeClass.Method:
                    attributes.Add(Attributes.Executable, default);
                    attributes.Add(Attributes.UserExecutable, default);
                    break;
                case NodeClass.ObjectType:
                    attributes.Add(Attributes.IsAbstract, default);
                    break;
                case NodeClass.VariableType:
                    attributes.Add(Attributes.IsAbstract, default);
                    attributes.Add(Attributes.DataType, default);
                    attributes.Add(Attributes.ValueRank, default);
                    attributes.Add(Attributes.ArrayDimensions, default);
                    break;
                case NodeClass.ReferenceType:
                    attributes.Add(Attributes.IsAbstract, default);
                    attributes.Add(Attributes.Symmetric, default);
                    attributes.Add(Attributes.InverseName, default);
                    break;
                case NodeClass.DataType:
                    attributes.Add(Attributes.IsAbstract, default);
                    attributes.Add(Attributes.DataTypeDefinition, default);
                    break;
                case NodeClass.View:
                    attributes.Add(Attributes.EventNotifier, default);
                    attributes.Add(Attributes.ContainsNoLoops, default);
                    break;
                case NodeClass.Unspecified:
                    // build complete list of attributes.
                    attributes.Add(Attributes.DataType, default);
                    attributes.Add(Attributes.ValueRank, default);
                    attributes.Add(Attributes.ArrayDimensions, default);
                    attributes.Add(Attributes.AccessLevel, default);
                    attributes.Add(Attributes.UserAccessLevel, default);
                    attributes.Add(Attributes.MinimumSamplingInterval, default);
                    attributes.Add(Attributes.Historizing, default);
                    attributes.Add(Attributes.EventNotifier, default);
                    attributes.Add(Attributes.Executable, default);
                    attributes.Add(Attributes.UserExecutable, default);
                    attributes.Add(Attributes.IsAbstract, default);
                    attributes.Add(Attributes.InverseName, default);
                    attributes.Add(Attributes.Symmetric, default);
                    attributes.Add(Attributes.ContainsNoLoops, default);
                    attributes.Add(Attributes.DataTypeDefinition, default);
                    attributes.Add(Attributes.AccessLevelEx, default);
                    break;
                default:
                    throw ServiceResultException.Unexpected(
                        $"Unexpected NodeClass: {nodeClass}.");
            }

            if (!skipOptionalAttributes)
            {
                attributes.Add(Attributes.Description, default);
                attributes.Add(Attributes.WriteMask, default);
                attributes.Add(Attributes.UserWriteMask, default);
                attributes.Add(Attributes.RolePermissions, default);
                attributes.Add(Attributes.UserRolePermissions, default);
                attributes.Add(Attributes.AccessRestrictions, default);
            }

            return attributes;
        }

        /// <summary>
        /// Creates a read request with attributes determined by the NodeClass.
        /// </summary>
        private static void CreateNodeClassAttributesReadNodesRequest(
            ArrayOf<NodeId> nodeIds,
            NodeClass nodeClass,
            List<ReadValueId> attributesToRead,
            List<IDictionary<uint, DataValue>?> attributesPerNodeId,
            List<Node> nodeCollection,
            bool skipOptionalAttributes)
        {
            for (int ii = 0; ii < nodeIds.Count; ii++)
            {
                var node = new Node { NodeId = nodeIds[ii], NodeClass = nodeClass };

                Dictionary<uint, DataValue> attributes = CreateAttributes(
                    node.NodeClass,
                    skipOptionalAttributes);
                foreach (uint attributeId in attributes.Keys)
                {
                    var itemToRead = new ReadValueId
                    {
                        NodeId = node.NodeId,
                        AttributeId = attributeId
                    };
                    attributesToRead.Add(itemToRead);
                }

                nodeCollection.Add(node);
                attributesPerNodeId.Add(attributes);
            }
        }

        private readonly ISessionClient m_session;
    }
}
