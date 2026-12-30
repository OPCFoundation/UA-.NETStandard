// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.Serialization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Types;

namespace Opc.Ua
{
    /// <summary>
    /// The base class for all variable nodes.
    /// </summary>
    [DataContract(Namespace = Namespaces.OpcUaXsd)]
    public abstract partial class BaseVariableState : BaseInstanceState
    {
        /// <summary>
        /// Initializes the instance with its default attribute values.
        /// </summary>
        /// <param name="parent">The parent node.</param>
        protected BaseVariableState(NodeState? parent)
            : base(NodeClass.Variable, parent)
        {
            m_value = Variant.Null;
            m_statusCode = StatusCodes.BadWaitingForInitialData;
            m_timestamp = DateTimeUtc.MinValue;
            m_dataType = DataTypeIds.BaseDataType;
            m_valueRank = ValueRanks.Any;
            m_arrayDimensions = default;
            m_accessLevel = m_userAccessLevel = AccessLevels.CurrentRead;
            m_minimumSamplingInterval = MinimumSamplingIntervals.Continuous;
            m_historizing = false;
            CopyPolicy = VariableCopyPolicy.CopyOnRead;
            m_valueTouched = false;
        }

        /// <summary>
        /// Consume the telemetry context
        /// </summary>
        protected override void Initialize(ITelemetryContext telemetry)
        {
            m_logger = telemetry.CreateLogger(typeof(BaseVariableState).FullName!);
            base.Initialize(telemetry);
        }

        /// <summary>
        /// Initializes the instance from another instance.
        /// </summary>
        /// <param name="context">The description how access the system containing the data.</param>
        /// <param name="source">A source node to be copied to this instance.</param>
        protected override void Initialize(ISystemContext context, NodeState source)
        {
            if (source is BaseVariableState instance)
            {
                m_value = instance.m_value;
                m_timestamp = instance.m_timestamp;
                // The status code has to travel with the value: copying
                // m_valueTouched without it left the copy reporting
                // BadWaitingForInitialData forever.
                m_statusCode = instance.m_statusCode;
                m_statusAssigned = instance.m_statusAssigned;
                m_dataType = instance.m_dataType;
                m_valueRank = instance.m_valueRank;
                m_arrayDimensions = instance.m_arrayDimensions;
                m_accessLevel = instance.m_accessLevel;
                m_userAccessLevel = instance.m_userAccessLevel;
                m_minimumSamplingInterval = instance.m_minimumSamplingInterval;
                m_historizing = instance.m_historizing;
                OmitValueOnResponseOverflow = instance.OmitValueOnResponseOverflow;
                m_valueTouched = instance.m_valueTouched;
                // after the copy, which takes no lock: a decode that read a version taken
                // before or during it no longer matches.
                Interlocked.Add(ref m_valueVersion, kValueAssigned);
            }

            base.Initialize(context, source);
        }

        /// <summary>
        /// Initialized data type and value rank
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="context"></param>
        protected virtual void Initialize<T>(ISystemContext context)
        {
            DataType = TypeInfo.GetDataTypeId(typeof(T), context.NamespaceUris);
            ValueRank = TypeInfo.GetValueRank(typeof(T));
        }

        /// <summary>
        /// If overridden returns the id of the default type definition node for the instance.
        /// </summary>
        /// <param name="namespaceUris">The namespace uris.</param>
        /// <returns>Returns the id of the default type definition or
        /// <see cref="VariableTypes.BaseVariableType"/></returns> if not overridden
        protected override NodeId GetDefaultTypeDefinitionId(NamespaceTable namespaceUris)
        {
            return VariableTypeIds.BaseVariableType;
        }

        /// <summary>
        /// If overridden returns the id of the default data type node for the instance.
        /// </summary>
        /// <param name="namespaceUris">The namespace uris.</param>
        /// <returns>
        /// The id <see cref="NodeId"/> of the default data type node for the instance
        /// or <see cref="DataTypes.BaseDataType"/> if not overridden.
        /// </returns>
        protected virtual NodeId GetDefaultDataTypeId(NamespaceTable namespaceUris)
        {
            return DataTypeIds.BaseDataType;
        }

        /// <summary>
        /// If overridden returns the id of the default value rank for the instance.
        /// </summary>
        /// <returns>
        /// The id of the default value rank or <see cref="ValueRanks.Any"/> if not overridden.
        /// </returns>
        protected virtual int GetDefaultValueRank()
        {
            return ValueRanks.Any;
        }

        /// <summary>
        /// Decodes the contents of an extension object.
        /// </summary>
        /// <param name="context">The context (uses MessageContextExtension.Current.MessageContext if null).</param>
        /// <param name="targetType">The type that the ExtensionObject must be converted to.</param>
        /// <param name="extension">The ExtensionObject to convert.</param>
        /// <param name="throwOnError">Whether to throw an exception on error.</param>
        /// <returns>The decoded instance. Null on error.</returns>
        /// <exception cref="ServiceResultException"></exception>
        public static object? DecodeExtensionObject(
            ISystemContext context,
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] Type targetType,
            ExtensionObject extension,
            bool throwOnError)
        {
            if (extension.TryGetValue(out IEncodeable? encodeable) &&
                targetType.IsInstanceOfType(encodeable))
            {
                return encodeable;
            }

            if (Activator.CreateInstance(targetType) is IEncodeable instance)
            {
                IDecoder? decoder = null;
                try
                {
                    IServiceMessageContext messageContext;
                    if (context != null)
                    {
                        messageContext = context.AsMessageContext();
                    }
                    else
                    {
                        messageContext = AmbientMessageContext.CurrentContext;
                    }

                    if (extension.Encoding == ExtensionObjectEncoding.Binary)
                    {
                        decoder = new BinaryDecoder(
                            extension.TryGetAsBinary(out ByteString b) ? b.ToArray() : [],
                            messageContext);
                    }
                    else if (extension.Encoding == ExtensionObjectEncoding.Xml)
                    {
                        decoder = new XmlDecoder(
                            extension.TryGetAsXml(out XmlElement xe) ? xe : default,
                            messageContext);
                    }

                    if (decoder != null)
                    {
                        try
                        {
                            instance.Decode(decoder);
                            return instance;
                        }
                        catch (Exception e)
                        {
                            if (throwOnError)
                            {
                                throw ServiceResultException.Create(
                                    StatusCodes.BadTypeMismatch,
                                    "Cannot convert ExtensionObject to {0}. Error = {1}",
                                    targetType.Name,
                                    e.Message);
                            }
                        }
                    }
                }
                finally
                {
                    decoder?.Dispose();
                }
            }

            if (throwOnError)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadTypeMismatch,
                    "Cannot convert ExtensionObject to {0}.",
                    targetType.Name);
            }

            return null;
        }

        /// <inheritdoc/>
        public override bool DeepEquals(NodeState node)
        {
            if (node is not BaseVariableState state)
            {
                return false;
            }
            return
                base.DeepEquals(state) &&
                state.Timestamp == Timestamp &&
                state.StatusCode == StatusCode &&
                state.Value == Value &&
                state.DataType == DataType &&
                state.ValueRank == ValueRank &&
                state.ArrayDimensions == ArrayDimensions &&
                state.AccessLevel == AccessLevel &&
                state.UserAccessLevel == UserAccessLevel &&
                state.MinimumSamplingInterval == MinimumSamplingInterval &&
                state.Historizing == Historizing
                ;
        }

        /// <inheritdoc/>
        public override int DeepGetHashCode()
        {
            var hash = new HashCode();
            hash.Add(base.DeepGetHashCode());
            hash.Add(Timestamp);
            hash.Add(StatusCode);
            hash.Add(Value);
            hash.Add(DataType);
            hash.Add(ValueRank);
            hash.Add(ArrayDimensions);
            hash.Add(AccessLevel);
            hash.Add(UserAccessLevel);
            hash.Add(MinimumSamplingInterval);
            hash.Add(Historizing);
            return hash.ToHashCode();
        }

        /// <inheritdoc/>
        protected override void CopyTo(NodeState target)
        {
            if (target is BaseVariableState state)
            {
                state.Value = Value.Copy();
                state.Timestamp = Timestamp;
                state.StatusCode = StatusCode;
                state.m_statusAssigned = m_statusAssigned;
                state.m_valueTouched = m_valueTouched;
                state.DataType = DataType;
                state.ValueRank = ValueRank;
                state.ArrayDimensions = ArrayDimensions;
                // AccessLevelEx carries AccessLevel in its low byte plus the extended bits.
                state.AccessLevelEx = AccessLevelEx;
                state.UserAccessLevel = UserAccessLevel;
                state.MinimumSamplingInterval = MinimumSamplingInterval;
                state.Historizing = Historizing;
                state.OmitValueOnResponseOverflow = OmitValueOnResponseOverflow;
            }
            base.CopyTo(target);
        }

        /// <summary>
        /// The value of the variable as a Variant.
        /// </summary>
        /// <value>The wrapped value as a Variant.</value>
        [DataMember(Name = "Value", Order = 0, IsRequired = false, EmitDefaultValue = false)]
        public Variant Value
        {
            get
            {
                lock (m_attributeLock)
                {
                    return m_value;
                }
            }
            set
            {
                lock (m_attributeLock)
                {
                    if (value != m_value)
                    {
                        ChangeMasks |= NodeStateChangeMasks.Value;
                    }

                    if (!m_valueTouched)
                    {
                        StatusCode = StatusCodes.Good;
                    }

                    m_value = value;
                    Interlocked.Add(ref m_valueVersion, kValueAssigned);

                    m_valueTouched = true;
                }
            }
        }

        /// <summary>
        /// Assigns the value unless it was assigned since the caller read it.
        /// </summary>
        /// <param name="value">The new value.</param>
        /// <param name="assignment">
        /// The <see cref="ValueAssignment"/> before the caller read the value. Set to that of the new
        /// value.
        /// </param>
        /// <returns><c>false</c> when another assignment came first; the value is unchanged.</returns>
        internal bool TryReplaceValue(in Variant value, ref int assignment)
        {
            lock (m_attributeLock)
            {
                if (ValueAssignment != assignment)
                {
                    return false;
                }
                Value = value;
                assignment = ValueAssignment;
                return true;
            }
        }

        /// <summary>
        /// A counter moved by every assignment of the value or its status code, including one
        /// equal to the current value, which sets no change mask. Read without a lock, it lets a
        /// cache of something derived from the value detect any later assignment.
        /// Read plainly where a 64-bit read is atomic: Interlocked.Read is a locked
        /// compare-exchange.
        /// </summary>
        internal long ValueVersion => IntPtr.Size == 8
            ? Volatile.Read(ref m_valueVersion)
            : Interlocked.Read(ref m_valueVersion);

        /// <summary>
        /// The part of <see cref="ValueVersion"/> that every assignment of the value moves, and one of
        /// the status code alone does not.
        /// </summary>
        internal int ValueAssignment => (int)(ValueVersion >> 32);

        /// <summary>
        /// The value of the variable as a Variant.
        /// </summary>
        /// <value>The wrapped value as a Variant.</value>
        public Variant WrappedValue
        {
            get => Value;
            set => Value = value;
        }

        /// <summary>
        /// The timestamp associated with the variable value.
        /// </summary>
        /// <value>The timestamp.</value>
        public DateTimeUtc Timestamp
        {
            get
            {
                lock (m_attributeLock)
                {
                    return m_timestamp;
                }
            }
            set
            {
                lock (m_attributeLock)
                {
                    if (m_timestamp != value)
                    {
                        ChangeMasks |= NodeStateChangeMasks.Value;
                    }

                    m_timestamp = value;
                }
            }
        }

        /// <summary>
        /// The status code associated with the variable value.
        /// </summary>
        /// <value>The status code.</value>
        public StatusCode StatusCode
        {
            get
            {
                lock (m_attributeLock)
                {
                    return m_statusCode;
                }
            }
            set
            {
                lock (m_attributeLock)
                {
                    if (m_statusCode != value)
                    {
                        ChangeMasks |= NodeStateChangeMasks.Value;
                    }

                    m_statusCode = value;
                    m_statusAssigned = true;
                    Interlocked.Increment(ref m_valueVersion);
                }
            }
        }

        /// <summary>
        /// Sets the status code to Good when nothing has assigned one yet, for a variable whose value comes from
        /// elsewhere from now on. A status code that was assigned stays, also
        /// <see cref="StatusCodes.BadWaitingForInitialData"/>, which a new variable has by itself.
        /// </summary>
        internal void ReplaceInitialStatusCode()
        {
            lock (m_attributeLock)
            {
                if (!m_statusAssigned && m_statusCode == StatusCodes.BadWaitingForInitialData)
                {
                    StatusCode = StatusCodes.Good;
                }
            }
        }

        /// <summary>
        /// Whether the status code was assigned although it is the one a new variable has by itself, so a
        /// saved variable has to say it.
        /// </summary>
        private bool IsInitialStatusCodeAssigned
        {
            get
            {
                lock (m_attributeLock)
                {
                    return m_statusAssigned && m_statusCode == StatusCodes.BadWaitingForInitialData;
                }
            }
        }

        /// <summary>
        /// Takes over the status code of a saved variable. One that a new variable has by itself counts as
        /// assigned only when the saved variable says so.
        /// </summary>
        private void LoadStatusCode(StatusCode statusCode, bool isAssigned)
        {
            lock (m_attributeLock)
            {
                StatusCode = statusCode;
                m_statusAssigned = isAssigned || statusCode != StatusCodes.BadWaitingForInitialData;
            }
        }

        /// <summary>
        /// The behavior to use when reading or writing all or part of the object.
        /// </summary>
        /// <value>The copy policy that specifies the policies to use when handling reads and write to value.</value>
        /// <remarks>
        /// Applies to the stored value and to values of a <see cref="ValueSource"/>, unless
        /// the source applied the index range of a read itself
        /// (<see cref="ValueReadResult.IndexRangeApplied"/>).
        /// </remarks>
        public VariableCopyPolicy CopyPolicy { get; set; }

        /// <summary>
        /// The data type for the variable value.
        /// </summary>
        /// <value>The type of the data <see cref="NodeId"/>.</value>
        [DataMember(Name = "DataType", Order = 1, IsRequired = false, EmitDefaultValue = false)]
        public NodeId DataType
        {
            get => m_dataType;
            set
            {
                if (m_dataType != value)
                {
                    ChangeMasks |= NodeStateChangeMasks.NonValue;
                }

                m_dataType = value;
            }
        }

        /// <summary>
        /// The number of array dimensions permitted for the variable value.
        /// </summary>
        /// <value>The value rank. </value>
        /// <remarks>Indicates whether the DataType is an array and how many dimensions the array has.</remarks>
        [DataMember(Name = "ValueRank", Order = 2, IsRequired = false, EmitDefaultValue = false)]
        public int ValueRank
        {
            get => m_valueRank;
            set
            {
                if (m_valueRank != value)
                {
                    ChangeMasks |= NodeStateChangeMasks.NonValue;
                }

                m_valueRank = value;
            }
        }

        /// <summary>
        /// The number of dimensions for an array values with one or more fixed dimensions.
        /// </summary>
        /// <value>The array dimensions.</value>
        /// <remarks>
        /// If the Value Rank does not identify an array of a specific dimension (i.e. ValueRank &lt;= 0)
        /// the Array Dimensions attribute can either be set to null or the attribute is missing. This behaviour is vendor-specific.
        /// If the Value Rank attribute specifies an array of a specific dimension (i.e. ValueRank &gt; 0) then the Array Dimensions
        /// attribute shall be specified in the table defining the Variable.
        /// </remarks>
        public ArrayOf<uint> ArrayDimensions
        {
            get => m_arrayDimensions;
            set
            {
                if (m_arrayDimensions != value)
                {
                    ChangeMasks |= NodeStateChangeMasks.NonValue;
                }

                m_arrayDimensions = value;
            }
        }

        /// <summary>
        /// The type of access available for the variable.
        /// </summary>
        /// <value>The access level.</value>
        [DataMember(Name = "AccessLevel", Order = 4, IsRequired = false, EmitDefaultValue = false)]
        public byte AccessLevel
        {
            get => (byte)(m_accessLevel & 0xFF);
            set
            {
                if (AccessLevel != value)
                {
                    ChangeMasks |= NodeStateChangeMasks.NonValue;
                }

                // set first 8 bits of AccessLevelEx
                m_accessLevel = (m_accessLevel & 0xFFFFFF00) | value;
            }
        }

        /// <summary>
        /// Whether an inline value may be omitted with BadEncodingLimitsExceeded when a response cannot fit it.
        /// </summary>
        /// <remarks>
        /// Set only for optional inline data whose metadata or reference is exposed separately.
        /// Set this before exposing the variable for monitoring. Built-in data change items
        /// capture the setting on creation, restoration or source rebind, not on each Publish.
        /// The stored value and other readers are not changed by omission from one response.
        /// </remarks>
        public bool OmitValueOnResponseOverflow { get; set; }

        /// <summary>
        /// The type of access granted to the current user.
        /// </summary>
        /// <value>The user access level.</value>
        [DataMember(
            Name = "UserAccessLevel",
            Order = 5,
            IsRequired = false,
            EmitDefaultValue = false)]
        public byte UserAccessLevel
        {
            get => m_userAccessLevel;
            set
            {
                if (m_userAccessLevel != value)
                {
                    ChangeMasks |= NodeStateChangeMasks.NonValue;
                }

                m_userAccessLevel = value;
            }
        }

        /// <summary>
        /// The minimum sampling interval supported by the variable.
        /// </summary>
        /// <value>The minimum sampling interval.</value>
        [DataMember(
            Name = "MinimumSamplingInterval",
            Order = 6,
            IsRequired = false,
            EmitDefaultValue = false)]
        public double MinimumSamplingInterval
        {
            get => m_minimumSamplingInterval;
            set
            {
                if (m_minimumSamplingInterval != value)
                {
                    ChangeMasks |= NodeStateChangeMasks.NonValue;
                }

                m_minimumSamplingInterval = value;
            }
        }

        /// <summary>
        /// Whether the server is archiving the value of the variable.
        /// </summary>
        /// <value><c>true</c> if historizing; otherwise, <c>false</c>.</value>
        [DataMember(Name = "Historizing", Order = 7, IsRequired = false, EmitDefaultValue = false)]
        public bool Historizing
        {
            get => m_historizing;
            set
            {
                if (m_historizing != value)
                {
                    ChangeMasks |= NodeStateChangeMasks.NonValue;
                }

                m_historizing = value;
            }
        }

        /// <summary>
        /// A bit mask specifying how the value may be accessed.
        /// </summary>
        /// <value>The extended access level.</value>
        [DataMember(
            Name = "AccessLevelEx",
            Order = 8,
            IsRequired = false,
            EmitDefaultValue = false)]
        public uint AccessLevelEx
        {
            get => m_accessLevel;
            set
            {
                if (m_accessLevel != value)
                {
                    ChangeMasks |= NodeStateChangeMasks.NonValue;
                }

                m_accessLevel = value;
            }
        }

        /// <summary>
        /// The one source of the Value attribute: <see cref="StoredValueSource"/> (the
        /// default, the in-memory <see cref="Value"/>), a <see cref="CallbackValueSource"/>
        /// or an <see cref="ExternalValueSource"/>.
        /// </summary>
        /// <remarks>
        /// Every Value read and write resolves the source once. Access levels, the status
        /// and timestamp write rules, the data type of written values and
        /// <see cref="ValidateValueWrite"/> apply to every source. Assign
        /// <see cref="VariableValueSource.Stored"/> to restore the stored value.
        /// </remarks>
        public VariableValueSource ValueSource
        {
            get => Volatile.Read(ref m_valueSource) ?? StoredValueSource.Instance;
            set => Volatile.Write(ref m_valueSource, value is StoredValueSource ? null : value);
        }

        /// <summary>
        /// Raised when the DataType attribute is read.
        /// </summary>
        public NodeAttributeEventHandler<NodeId>? OnReadDataType;

        /// <summary>
        /// Raised when the DataType attribute is written.
        /// </summary>
        public NodeAttributeEventHandler<NodeId>? OnWriteDataType;

        /// <summary>
        /// Raised when the ValueRank attribute is read.
        /// </summary>
        public NodeAttributeEventHandler<int>? OnReadValueRank;

        /// <summary>
        /// Raised when the ValueRank attribute is written.
        /// </summary>
        public NodeAttributeEventHandler<int>? OnWriteValueRank;

        /// <summary>
        /// Raised when the ArrayDimensions attribute is read.
        /// </summary>
        public NodeAttributeEventHandler<ArrayOf<uint>>? OnReadArrayDimensions;

        /// <summary>
        /// Raised when the ArrayDimensions attribute is written.
        /// </summary>
        public NodeAttributeEventHandler<ArrayOf<uint>>? OnWriteArrayDimensions;

        /// <summary>
        /// Raised when the AccessLevel attribute is read.
        /// </summary>
        public NodeAttributeEventHandler<byte>? OnReadAccessLevel;

        /// <summary>
        /// Raised when the AccessLevel attribute is written.
        /// </summary>
        public NodeAttributeEventHandler<byte>? OnWriteAccessLevel;

        /// <summary>
        /// Raised when the UserAccessLevel attribute is read.
        /// </summary>
        public NodeAttributeEventHandler<byte>? OnReadUserAccessLevel;

        /// <summary>
        /// Raised when the UserAccessLevel attribute is written.
        /// </summary>
        public NodeAttributeEventHandler<byte>? OnWriteUserAccessLevel;

        /// <summary>
        /// Raised when the MinimumSamplingInterval attribute is read.
        /// </summary>
        public NodeAttributeEventHandler<double>? OnReadMinimumSamplingInterval;

        /// <summary>
        /// Raised when the MinimumSamplingInterval attribute is written.
        /// </summary>
        public NodeAttributeEventHandler<double>? OnWriteMinimumSamplingInterval;

        /// <summary>
        /// Raised when the Historizing attribute is read.
        /// </summary>
        public NodeAttributeEventHandler<bool>? OnReadHistorizing;

        /// <summary>
        /// Raised when the Historizing attribute is written.
        /// </summary>
        public NodeAttributeEventHandler<bool>? OnWriteHistorizing;

        /// <summary>
        /// Raised when the AccessLevelEx attribute is read.
        /// </summary>
        public NodeAttributeEventHandler<uint>? OnReadAccessLevelEx;

        /// <summary>
        /// Raised when the AccessLevelEx attribute is written.
        /// </summary>
        public NodeAttributeEventHandler<uint>? OnWriteAccessLevelEx;

        /// <summary>
        /// Exports a copy of the node to a <paramref name="node"/> node provided the
        /// <paramref name="node"/> type is compatible with <see cref="VariableNode"/>.
        /// </summary>
        /// <param name="context">The context that describes how access the system
        /// containing the data.</param>
        /// <param name="node">The node to be a copy of this instance.</param>
        protected override void Export(ISystemContext context, Node node)
        {
            base.Export(context, node);

            if (node is VariableNode variableNode)
            {
                try
                {
                    variableNode.Value = Value.Copy();
                    variableNode.DataType = DataType;
                    variableNode.ValueRank = ValueRank;
                    variableNode.ArrayDimensions = ArrayDimensions;
                    variableNode.AccessLevel = AccessLevel;
                    variableNode.AccessLevelEx = AccessLevelEx;
                    variableNode.UserAccessLevel = UserAccessLevel;
                    variableNode.MinimumSamplingInterval = MinimumSamplingInterval;
                    variableNode.Historizing = Historizing;
                }
                catch (Exception e)
                {
                    m_logger.ExportNodeError(e);
                }
            }
        }

        /// <summary>
        /// Saves the attributes from this instance to the <paramref name="encoder"/>.
        /// </summary>
        /// <param name="context">The context for the system being accessed.</param>
        /// <param name="encoder">The encoder wrapping the stream to write.</param>
        public override void Save(ISystemContext context, XmlEncoder encoder)
        {
            base.Save(context, encoder);

            encoder.PushNamespace(Namespaces.OpcUaXsd);

            if (!Value.IsNull)
            {
                encoder.WriteVariant("Value", Value);
            }

            if (!StatusCode.Equals(StatusCodes.Good, StatusCodeComparison.AllBits))
            {
                encoder.WriteStatusCode("StatusCode", StatusCode);
                if (IsInitialStatusCodeAssigned)
                {
                    encoder.WriteBoolean("StatusCodeAssigned", true);
                }
            }

            if (!DataType.IsNull)
            {
                encoder.WriteNodeId("DataType", DataType);
            }

            if (ValueRank != ValueRanks.Any)
            {
                encoder.WriteInt32("ValueRank", ValueRank);
            }

            if (!ArrayDimensions.IsEmpty)
            {
                encoder.WriteString("ArrayDimensions", ArrayDimensionsToXml(ArrayDimensions));
            }

            if (AccessLevel != 0)
            {
                encoder.WriteByte("AccessLevel", AccessLevel);
            }

            if (UserAccessLevel != 0)
            {
                encoder.WriteByte("UserAccessLevel", UserAccessLevel);
            }

            if (MinimumSamplingInterval != 0)
            {
                encoder.WriteDouble("MinimumSamplingInterval", MinimumSamplingInterval);
            }

            if (Historizing)
            {
                encoder.WriteBoolean("Historizing", Historizing);
            }

            encoder.PopNamespace();
        }

        /// <summary>
        /// Updates the attributes from the <paramref name="decoder"/>.
        /// </summary>
        /// <param name="context">The context for the system being accessed.</param>
        /// <param name="decoder">The decoder wrapping the stream to read.</param>
        public override void Update(ISystemContext context, XmlDecoder decoder)
        {
            base.Update(context, decoder);

            decoder.PushNamespace(Namespaces.OpcUaXsd);

            if (decoder.Peek("Value"))
            {
                Value = decoder.ReadVariant("Value");
            }

            if (decoder.Peek("Timestamp"))
            {
                Timestamp = decoder.ReadDateTime("Timestamp");
            }

            if (decoder.Peek("StatusCode"))
            {
                StatusCode statusCode = decoder.ReadStatusCode("StatusCode");
                LoadStatusCode(
                    statusCode,
                    decoder.Peek("StatusCodeAssigned") && decoder.ReadBoolean("StatusCodeAssigned"));
            }
            else
            {
                StatusCode = StatusCodes.Good;
            }

            if (decoder.Peek("DataType"))
            {
                DataType = decoder.ReadNodeId("DataType");
            }

            if (decoder.Peek("ValueRank"))
            {
                ValueRank = decoder.ReadInt32("ValueRank");
            }

            if (decoder.Peek("ArrayDimensions"))
            {
                ArrayDimensions = ArrayDimensionsFromXml(decoder.ReadString("ArrayDimensions"));
            }

            if (decoder.Peek("AccessLevel"))
            {
                AccessLevel = decoder.ReadByte("AccessLevel");
            }

            if (decoder.Peek("UserAccessLevel"))
            {
                UserAccessLevel = decoder.ReadByte("UserAccessLevel");
            }

            if (decoder.Peek("MinimumSamplingInterval"))
            {
                MinimumSamplingInterval = decoder.ReadDouble("MinimumSamplingInterval");
            }

            if (decoder.Peek("Historizing"))
            {
                Historizing = decoder.ReadBoolean("Historizing");
            }

            decoder.PopNamespace();
        }

        /// <summary>
        /// Returns a mask which indicates which attributes have non-default value.
        /// </summary>
        /// <param name="context">The context for the system being accessed.</param>
        /// <returns>
        /// A mask that specifies the available attributes.
        /// </returns>
        public override AttributesToSave GetAttributesToSave(ISystemContext context)
        {
            AttributesToSave attributesToSave = base.GetAttributesToSave(context);

            if (!Value.IsNull)
            {
                attributesToSave |= AttributesToSave.Value;
            }

            if (!m_statusCode.Equals(StatusCodes.Good, StatusCodeComparison.AllBits))
            {
                attributesToSave |= AttributesToSave.StatusCode;
                if (IsInitialStatusCodeAssigned)
                {
                    attributesToSave |= AttributesToSave.StatusCodeAssigned;
                }
            }

            if (!m_dataType.IsNull)
            {
                attributesToSave |= AttributesToSave.DataType;
            }

            if (m_valueRank != ValueRanks.Any)
            {
                attributesToSave |= AttributesToSave.ValueRank;
            }

            if (!m_arrayDimensions.IsEmpty)
            {
                attributesToSave |= AttributesToSave.ArrayDimensions;
            }

            if (m_accessLevel != 0)
            {
                attributesToSave |= AttributesToSave.AccessLevel;
            }

            if (m_userAccessLevel != 0)
            {
                attributesToSave |= AttributesToSave.UserAccessLevel;
            }

            if (m_minimumSamplingInterval != 0)
            {
                attributesToSave |= AttributesToSave.MinimumSamplingInterval;
            }

            if (m_historizing)
            {
                attributesToSave |= AttributesToSave.Historizing;
            }

            return attributesToSave;
        }

        /// <summary>
        /// Saves object in an binary stream.
        /// </summary>
        /// <param name="context">The context that describes how access the system containing the data..</param>
        /// <param name="encoder">The encoder to write to.</param>
        /// <param name="attributesToSave">The masks indicating what attributes to write.</param>
        public override void Save(
            ISystemContext context,
            BinaryEncoder encoder,
            AttributesToSave attributesToSave)
        {
            base.Save(context, encoder, attributesToSave);

            if ((attributesToSave & AttributesToSave.Value) != 0)
            {
                encoder.WriteVariant(null, Value);
            }

            if ((attributesToSave & AttributesToSave.StatusCode) != 0)
            {
                encoder.WriteStatusCode(null, m_statusCode);
            }

            if ((attributesToSave & AttributesToSave.DataType) != 0)
            {
                encoder.WriteNodeId(null, m_dataType);
            }

            if ((attributesToSave & AttributesToSave.ValueRank) != 0)
            {
                encoder.WriteInt32(null, m_valueRank);
            }

            if ((attributesToSave & AttributesToSave.ArrayDimensions) != 0)
            {
                encoder.WriteUInt32Array(null, m_arrayDimensions.ToArray() ?? []);
            }

            if ((attributesToSave & AttributesToSave.AccessLevel) != 0)
            {
                encoder.WriteByte(null, AccessLevel);
            }

            if ((attributesToSave & AttributesToSave.UserAccessLevel) != 0)
            {
                encoder.WriteByte(null, m_userAccessLevel);
            }

            if ((attributesToSave & AttributesToSave.MinimumSamplingInterval) != 0)
            {
                encoder.WriteDouble(null, m_minimumSamplingInterval);
            }

            if ((attributesToSave & AttributesToSave.Historizing) != 0)
            {
                encoder.WriteBoolean(null, m_historizing);
            }
        }

        /// <summary>
        /// Updates the attributes of this instance from the <paramref name="decoder"/>.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="decoder">The decoder.</param>
        /// <param name="attributesToLoad">The attributes to load.</param>
        public override void Update(
            ISystemContext context,
            BinaryDecoder decoder,
            AttributesToSave attributesToLoad)
        {
            base.Update(context, decoder, attributesToLoad);

            if ((attributesToLoad & AttributesToSave.Value) != 0)
            {
                Value = decoder.ReadVariant(null);
            }

            if ((attributesToLoad & AttributesToSave.StatusCode) != 0)
            {
                LoadStatusCode(
                    decoder.ReadStatusCode(null),
                    (attributesToLoad & AttributesToSave.StatusCodeAssigned) != 0);
            }

            if ((attributesToLoad & AttributesToSave.DataType) != 0)
            {
                m_dataType = decoder.ReadNodeId(null);
            }

            if ((attributesToLoad & AttributesToSave.ValueRank) != 0)
            {
                m_valueRank = decoder.ReadInt32(null);
            }

            if ((attributesToLoad & AttributesToSave.ArrayDimensions) != 0)
            {
                m_arrayDimensions = decoder.ReadUInt32Array(null);
            }

            if ((attributesToLoad & AttributesToSave.AccessLevel) != 0)
            {
                AccessLevel = decoder.ReadByte(null);
            }

            if ((attributesToLoad & AttributesToSave.UserAccessLevel) != 0)
            {
                m_userAccessLevel = decoder.ReadByte(null);
            }

            if ((attributesToLoad & AttributesToSave.MinimumSamplingInterval) != 0)
            {
                m_minimumSamplingInterval = decoder.ReadDouble(null);
            }

            if ((attributesToLoad & AttributesToSave.Historizing) != 0)
            {
                m_historizing = decoder.ReadBoolean(null);
            }
        }

        /// <summary>
        /// Converts the array dimensions to an XML string.
        /// </summary>
        /// <param name="arrayDimensions">The array dimensions.</param>
        /// <returns>The XML string value.</returns>
        public static string? ArrayDimensionsToXml(ArrayOf<uint> arrayDimensions)
        {
            if (arrayDimensions.IsEmpty)
            {
                return null;
            }

            var buffer = new StringBuilder();

            for (int ii = 0; ii < arrayDimensions.Count; ii++)
            {
                if (buffer.Length > 0)
                {
                    buffer.Append(',');
                }

                buffer.Append(arrayDimensions[ii]);
            }

            return buffer.ToString();
        }

        /// <summary>
        /// Returns a list of the array dimensions.
        /// </summary>
        /// <param name="value">The XML string value.</param>
        /// <returns>The array dimensions list.</returns>
        public static ArrayOf<uint> ArrayDimensionsFromXml(string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return default;
            }

            string[] fields = value!.Split(s_commaSeparator, StringSplitOptions.RemoveEmptyEntries);

            if (fields == null || fields.Length == 0)
            {
                return default;
            }

            uint[] arrayDimensions = new uint[fields.Length];

            for (int ii = 0; ii < arrayDimensions.Length; ii++)
            {
                try
                {
                    arrayDimensions[ii] = Convert.ToUInt32(
                        fields[ii],
                        CultureInfo.InvariantCulture);
                }
                catch
                {
                    arrayDimensions[ii] = 0;
                }
            }

            return arrayDimensions.ToArrayOf();
        }

        /// <summary>
        /// Recursively sets the status code and timestamp for the node and all child variables.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="statusCode">The status code.</param>
        /// <param name="timestamp">The timestamp. Not updated if set to DateTime.Min</param>
        public override void SetStatusCode(
            ISystemContext context,
            StatusCode statusCode,
            DateTimeUtc timestamp)
        {
            base.SetStatusCode(context, statusCode, timestamp);

            StatusCode = statusCode;

            if (timestamp != DateTimeUtc.MinValue)
            {
                Timestamp = timestamp;
            }
        }

        /// <summary>
        /// Reads the value for any non-value attribute.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="attributeId">The attribute identifier <see cref="Attributes"/>.</param>
        /// <param name="value">The returned value.</param>
        /// <returns>
        /// An instance of the <see cref="ServiceResult"/> containing the status code and diagnostic info for the operation.
        /// ServiceResult.Good if successful. Detailed error information otherwise.
        /// </returns>
        protected override ServiceResult ReadNonValueAttribute(
            ISystemContext context,
            uint attributeId,
            ref Variant value)
        {
            ServiceResult result = ServiceResult.Good;

            switch (attributeId)
            {
                case Attributes.DataType:
                    NodeId dataType = m_dataType;

                    NodeAttributeEventHandler<NodeId>? onReadDataType = OnReadDataType;

                    if (onReadDataType != null)
                    {
                        result = onReadDataType(context, this, ref dataType);
                    }

                    if (ServiceResult.IsGood(result))
                    {
                        value = dataType;
                    }

                    return result;
                case Attributes.ValueRank:
                    int valueRank = m_valueRank;

                    NodeAttributeEventHandler<int>? onReadValueRank = OnReadValueRank;

                    if (onReadValueRank != null)
                    {
                        result = onReadValueRank(context, this, ref valueRank);
                    }

                    if (ServiceResult.IsGood(result))
                    {
                        value = valueRank;
                    }

                    return result;
                case Attributes.ArrayDimensions:
                    ArrayOf<uint> arrayDimensions = m_arrayDimensions;

                    NodeAttributeEventHandler<ArrayOf<uint>>? onReadArrayDimensions
                        = OnReadArrayDimensions;

                    if (onReadArrayDimensions != null)
                    {
                        result = onReadArrayDimensions(context, this, ref arrayDimensions);
                    }

                    if (ServiceResult.IsGood(result))
                    {
                        value = arrayDimensions;
                    }

                    return result;
                case Attributes.AccessLevel:
                    byte accessLevel = AccessLevel;

                    NodeAttributeEventHandler<byte>? onReadAccessLevel = OnReadAccessLevel;

                    if (onReadAccessLevel != null)
                    {
                        result = onReadAccessLevel(context, this, ref accessLevel);
                    }

                    if (ServiceResult.IsGood(result))
                    {
                        value = accessLevel;
                    }

                    return result;
                case Attributes.AccessLevelEx:
                    uint accessLevelEx = m_accessLevel;

                    NodeAttributeEventHandler<uint>? onReadAccessLevelEx = OnReadAccessLevelEx;

                    if (onReadAccessLevelEx != null)
                    {
                        result = onReadAccessLevelEx(context, this, ref accessLevelEx);
                    }

                    if (ServiceResult.IsGood(result))
                    {
                        value = accessLevelEx;
                    }

                    return result;
                case Attributes.UserAccessLevel:
                    byte userAccessLevel = m_userAccessLevel;

                    NodeAttributeEventHandler<byte>? onReadUserAccessLevel = OnReadUserAccessLevel;

                    if (onReadUserAccessLevel != null)
                    {
                        result = onReadUserAccessLevel(context, this, ref userAccessLevel);
                    }

                    if (ServiceResult.IsGood(result))
                    {
                        value = userAccessLevel;
                    }

                    return result;
                case Attributes.MinimumSamplingInterval:
                    double minimumSamplingInterval = m_minimumSamplingInterval;

                    NodeAttributeEventHandler<double>? onReadMinimumSamplingInterval
                        = OnReadMinimumSamplingInterval;

                    if (onReadMinimumSamplingInterval != null)
                    {
                        result = onReadMinimumSamplingInterval(
                            context,
                            this,
                            ref minimumSamplingInterval);
                    }

                    if (ServiceResult.IsGood(result))
                    {
                        value = minimumSamplingInterval;
                    }

                    return result;
                case Attributes.Historizing:
                    bool historizing = m_historizing;

                    NodeAttributeEventHandler<bool>? onReadHistorizing = OnReadHistorizing;

                    if (onReadHistorizing != null)
                    {
                        result = onReadHistorizing(context, this, ref historizing);
                    }

                    if (ServiceResult.IsGood(result))
                    {
                        value = historizing;
                    }

                    return result;
                default:
                    return base.ReadNonValueAttribute(context, attributeId, ref value);
            }
        }

        /// <summary>
        /// Reads the value for the value attribute.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="indexRange">The index range.</param>
        /// <param name="dataEncoding">The data encoding.</param>
        /// <param name="value">The value to be returned.</param>
        /// <param name="sourceTimestamp">The source timestamp.</param>
        /// <returns>
        /// An instance of the <see cref="ServiceResult"/> containing the status code and diagnostic info for the operation.
        /// ServiceResult.Good if successful. Detailed error information otherwise.
        /// </returns>
        protected sealed override ServiceResult ReadValueAttribute(
            ISystemContext context,
            NumericRange indexRange,
            QualifiedName dataEncoding,
            ref Variant value,
            ref DateTimeUtc sourceTimestamp)
        {
            ValueTask<(ServiceResult Result, DataValue Value)> pending = ReadValueAsync(
                context, indexRange, dataEncoding, new DataValue(), CancellationToken.None);
            if (!pending.IsCompleted)
            {
                Abandon(pending);
                return WouldBlock();
            }

            (ServiceResult result, DataValue read) = pending.Result;
            value = read.WrappedValue;
            sourceTimestamp = read.SourceTimestamp;
            return result;
        }

        /// <summary>
        /// Applies the index range and the data encoding to the value.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="indexRange">The index range.</param>
        /// <param name="dataEncoding">The data encoding.</param>
        /// <param name="value">The value.</param>
        public static ServiceResult ApplyIndexRangeAndDataEncoding(
            ISystemContext context,
            NumericRange indexRange,
            QualifiedName dataEncoding,
            ref Variant value)
        {
            ServiceResult result;

            // apply index range.
            if (!indexRange.IsNull)
            {
                result = indexRange.ApplyRange(ref value);

                if (ServiceResult.IsBad(result))
                {
                    return result;
                }
            }

            // apply data encoding.
            if (!dataEncoding.IsNull)
            {
                IServiceMessageContext messageContext = context.AsMessageContext();

                result = EncodeableObject.ApplyDataEncoding(
                    messageContext,
                    dataEncoding,
                    ref value);

                if (ServiceResult.IsBad(result))
                {
                    return result;
                }
            }

            return ServiceResult.Good;
        }

        /// <summary>
        /// Write the value for any non-value attribute.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="attributeId">The attribute id.</param>
        /// <param name="value">The value.</param>
        /// <returns>
        /// An instance of the <see cref="ServiceResult"/> containing the status code and diagnostic info for the operation.
        /// ServiceResult.Good if successful. Detailed error information otherwise.
        /// </returns>
        protected override ServiceResult WriteNonValueAttribute(
            ISystemContext context,
            uint attributeId,
            Variant value)
        {
            ServiceResult result = ServiceResult.Good;

            switch (attributeId)
            {
                case Attributes.DataType:
                    if (!value.TryGetValue(out NodeId dataType))
                    {
                        return StatusCodes.BadTypeMismatch;
                    }

                    if ((WriteMask & AttributeWriteMask.DataType) == 0)
                    {
                        return StatusCodes.BadNotWritable;
                    }

                    NodeAttributeEventHandler<NodeId>? onWriteDataType = OnWriteDataType;

                    if (onWriteDataType != null)
                    {
                        result = onWriteDataType(context, this, ref dataType);
                    }

                    if (ServiceResult.IsGood(result))
                    {
                        DataType = dataType;
                    }

                    return result;
                case Attributes.ValueRank:
                    if (!value.TryGetValue(out int valueRank))
                    {
                        return StatusCodes.BadTypeMismatch;
                    }

                    if ((WriteMask & AttributeWriteMask.ValueRank) == 0)
                    {
                        return StatusCodes.BadNotWritable;
                    }

                    NodeAttributeEventHandler<int>? onWriteValueRank = OnWriteValueRank;

                    if (onWriteValueRank != null)
                    {
                        result = onWriteValueRank(context, this, ref valueRank);
                    }

                    if (ServiceResult.IsGood(result))
                    {
                        ValueRank = valueRank;
                    }

                    return result;
                case Attributes.ArrayDimensions:
                    if (!value.TryGetValue(out ArrayOf<uint> arrayDimensions))
                    {
                        if (!value.IsNull)
                        {
                            return StatusCodes.BadTypeMismatch;
                        }
                        arrayDimensions = [];
                    }

                    if ((WriteMask & AttributeWriteMask.ArrayDimensions) == 0)
                    {
                        return StatusCodes.BadNotWritable;
                    }

                    NodeAttributeEventHandler<ArrayOf<uint>>? onWriteArrayDimensions
                        = OnWriteArrayDimensions;

                    if (onWriteArrayDimensions != null)
                    {
                        result = onWriteArrayDimensions(context, this, ref arrayDimensions);
                    }

                    if (ServiceResult.IsGood(result))
                    {
                        ArrayDimensions = arrayDimensions;
                    }

                    return result;
                case Attributes.AccessLevel:
                    if (!value.TryGetValue(out byte accessLevel))
                    {
                        return StatusCodes.BadTypeMismatch;
                    }

                    if ((WriteMask & AttributeWriteMask.AccessLevel) == 0)
                    {
                        return StatusCodes.BadNotWritable;
                    }

                    NodeAttributeEventHandler<byte>? onWriteAccessLevel = OnWriteAccessLevel;

                    if (onWriteAccessLevel != null)
                    {
                        result = onWriteAccessLevel(context, this, ref accessLevel);
                    }

                    if (ServiceResult.IsGood(result))
                    {
                        AccessLevel = accessLevel;
                    }

                    return result;
                case Attributes.AccessLevelEx:
                    if (!value.TryGetValue(out uint accessLevelEx))
                    {
                        return StatusCodes.BadTypeMismatch;
                    }

                    if ((WriteMask & AttributeWriteMask.AccessLevelEx) == 0)
                    {
                        return StatusCodes.BadNotWritable;
                    }

                    NodeAttributeEventHandler<uint>? onWriteAccessLevelEx = OnWriteAccessLevelEx;

                    if (onWriteAccessLevelEx != null)
                    {
                        result = onWriteAccessLevelEx(context, this, ref accessLevelEx);
                    }

                    if (ServiceResult.IsGood(result))
                    {
                        AccessLevelEx = accessLevelEx;
                    }

                    return result;
                case Attributes.UserAccessLevel:
                    if (!value.TryGetValue(out byte userAccessLevel))
                    {
                        return StatusCodes.BadTypeMismatch;
                    }

                    if ((WriteMask & AttributeWriteMask.UserAccessLevel) == 0)
                    {
                        return StatusCodes.BadNotWritable;
                    }

                    NodeAttributeEventHandler<byte>? onWriteUserAccessLevel = OnWriteUserAccessLevel;

                    if (onWriteUserAccessLevel != null)
                    {
                        result = onWriteUserAccessLevel(context, this, ref userAccessLevel);
                    }

                    if (ServiceResult.IsGood(result))
                    {
                        UserAccessLevel = userAccessLevel;
                    }

                    return result;
                case Attributes.MinimumSamplingInterval:
                    if (!value.TryGetValue(out double minimumSamplingInterval))
                    {
                        return StatusCodes.BadTypeMismatch;
                    }

                    if ((WriteMask & AttributeWriteMask.MinimumSamplingInterval) == 0)
                    {
                        return StatusCodes.BadNotWritable;
                    }

                    NodeAttributeEventHandler<double>? onWriteMinimumSamplingInterval
                        = OnWriteMinimumSamplingInterval;

                    if (onWriteMinimumSamplingInterval != null)
                    {
                        result = onWriteMinimumSamplingInterval(
                            context,
                            this,
                            ref minimumSamplingInterval);
                    }

                    if (ServiceResult.IsGood(result))
                    {
                        MinimumSamplingInterval = minimumSamplingInterval;
                    }

                    return result;
                case Attributes.Historizing:
                    if (!value.TryGetValue(out bool historizing))
                    {
                        return StatusCodes.BadTypeMismatch;
                    }

                    if ((WriteMask & AttributeWriteMask.Historizing) == 0)
                    {
                        return StatusCodes.BadNotWritable;
                    }

                    NodeAttributeEventHandler<bool>? onWriteHistorizing = OnWriteHistorizing;

                    if (onWriteHistorizing != null)
                    {
                        result = onWriteHistorizing(context, this, ref historizing);
                    }

                    if (ServiceResult.IsGood(result))
                    {
                        Historizing = historizing;
                    }

                    return result;
                default:
                    return base.WriteNonValueAttribute(context, attributeId, value);
            }
        }

        /// <summary>
        /// Writes the Value attribute synchronously through the same path as
        /// <see cref="NodeState.WriteAttributeAsync"/>. A <see cref="ValueSource"/> that does not
        /// complete synchronously fails the write with <see cref="StatusCodes.BadNotSupported"/>.
        /// Derived variables validate writes with <see cref="ValidateValueWrite"/>.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="indexRange">The index range.</param>
        /// <param name="value">The value.</param>
        /// <param name="statusCode">The status code.</param>
        /// <param name="sourceTimestamp">The source timestamp.</param>
        /// <returns>
        /// An instance of the <see cref="ServiceResult"/> containing the status code and diagnostic info for the operation.
        /// ServiceResult.Good if successful. Detailed error information otherwise.
        /// </returns>
        protected sealed override ServiceResult WriteValueAttribute(
            ISystemContext context,
            NumericRange indexRange,
            Variant value,
            StatusCode statusCode,
            DateTimeUtc sourceTimestamp)
        {
            ValueTask<AttributeWriteResult> pending = WriteValueAsync(
                context, indexRange, value, statusCode, sourceTimestamp, CancellationToken.None, synchronous: true);
            if (!pending.IsCompleted)
            {
                Abandon(pending);
                return WouldBlock();
            }
            return pending.Result.Result ?? ServiceResult.Good;
        }

        /// <summary>
        /// Enforces the StatusWrite and TimestampWrite bits of the AccessLevel (Part 3 8.57)
        /// for a Value written through the Write service: without StatusWrite only the
        /// StatusCode Good may be written, without TimestampWrite only a null SourceTimestamp.
        /// Anything else is rejected with Bad_WriteNotSupported (Part 4 5.11.4.2, Table 55),
        /// or with Bad_UserAccessDenied if the AccessLevel allows it but the effective
        /// UserAccessLevel of the caller does not (Part 3 5.6.2).
        /// </summary>
        /// <remarks>
        /// <para>
        /// "StatusCode Good" is identified by the code bits (bits 16-31) only: the low 16 bits
        /// are flags that "do not affect the meaning of the StatusCode" (Part 4 7.38.1), so
        /// Good with info bits (for example SemanticsChanged or LimitBits) is still Good.
        /// A Good-severity code with a non-zero SubCode (for example Good_Clamped) is not.
        /// </para>
        /// <para>
        /// Server-internal updates assign <see cref="Value"/>, <see cref="StatusCode"/> and
        /// <see cref="Timestamp"/> directly and are not affected.
        /// </para>
        /// </remarks>
        /// <param name="statusCode">The written status code.</param>
        /// <param name="sourceTimestamp">The written source timestamp.</param>
        /// <param name="userAccessLevel">The effective UserAccessLevel of the caller.</param>
        /// <returns><c>null</c> if the combination may be written; the error otherwise.</returns>
        private ServiceResult? CheckStatusAndTimestampWritable(
            StatusCode statusCode,
            DateTimeUtc sourceTimestamp,
            byte userAccessLevel)
        {
            uint accessLevel;
            lock (m_attributeLock)
            {
                accessLevel = m_accessLevel;
            }

            if (!statusCode.Equals(StatusCodes.Good, StatusCodeComparison.CodeBitsOnly))
            {
                if ((accessLevel & AccessLevels.StatusWrite) == 0)
                {
                    return ServiceResult.Create(
                        StatusCodes.BadWriteNotSupported,
                        "The AccessLevel of the Variable does not allow writing the StatusCode.");
                }

                if ((userAccessLevel & AccessLevels.StatusWrite) == 0)
                {
                    return ServiceResult.Create(
                        StatusCodes.BadUserAccessDenied,
                        "The UserAccessLevel of the Variable does not allow writing the StatusCode.");
                }
            }

            if (sourceTimestamp != DateTimeUtc.MinValue)
            {
                if ((accessLevel & AccessLevels.TimestampWrite) == 0)
                {
                    return ServiceResult.Create(
                        StatusCodes.BadWriteNotSupported,
                        "The AccessLevel of the Variable does not allow writing the SourceTimestamp.");
                }

                if ((userAccessLevel & AccessLevels.TimestampWrite) == 0)
                {
                    return ServiceResult.Create(
                        StatusCodes.BadUserAccessDenied,
                        "The UserAccessLevel of the Variable does not allow writing the SourceTimestamp.");
                }
            }

            return null;
        }

        /// <summary>
        /// Verifies that a value written through the Write service matches the DataType and
        /// ValueRank of the Variable (Bad_TypeMismatch, Part 4 5.11.4.2) and, for an
        /// Enumeration DataType known to the encodeable factory, that every written value
        /// is a defined enumeration value (Bad_OutOfRange, Part 4 Table 55).
        /// </summary>
        /// <param name="context">The context of the write.</param>
        /// <param name="value">The written value (the slice when an IndexRange is used).</param>
        /// <param name="indexRange">The IndexRange of the write, if any.</param>
        /// <returns><c>null</c> if the value is acceptable; the error otherwise.</returns>
        /// <remarks>
        /// A String value written to a TrimmedString Variable (or subtype) with leading or
        /// trailing white space is rejected with Bad_TypeMismatch (Part 5 12.43).
        /// </remarks>
        private ServiceResult? CheckValueType(
            ISystemContext context,
            Variant value,
            NumericRange indexRange)
        {
            NodeId dataType = m_dataType;

            var typeInfo = TypeInfo.IsInstanceOfDataType(
                value,
                dataType,
                m_valueRank,
                context.NamespaceUris,
                context.TypeTable);

            if (typeInfo.IsUnknown)
            {
                //if xml element data decoding error appeared : a value of type status code is received with the error code
                if (DataTypeIds.XmlElement == dataType)
                {
                    var statusCodeTypeInfo = TypeInfo.IsInstanceOfDataType(
                        value,
                        DataTypeIds.UInt32,
                        -1,
                        context.NamespaceUris,
                        context.TypeTable);
                    if (!statusCodeTypeInfo.IsUnknown)
                    {
                        //the error code
                        return new ServiceResult((StatusCode)(uint)value);
                    }
                }
                // test for special case Null type
                if (!(dataType.IsNull && value.IsNull))
                {
                    return StatusCodes.BadTypeMismatch;
                }

                return null;
            }

            if (!IsDefinedEnumerationValue(context, dataType, value))
            {
                return ServiceResult.Create(
                    StatusCodes.BadOutOfRange,
                    "The value is not a defined value of the Enumeration DataType.");
            }

            if (WritesWholeStringElements(indexRange, value))
            {
                if (HasUntrimmedTrimmedStringValue(context, dataType, value))
                {
                    return CreateUntrimmedResult();
                }
            }
            else if (IsTrimmedStringCharacterWrite(context, indexRange, value) &&
                m_valueSource is { HasWriter: true })
            {
                // a slice that addresses characters inside a string element only changes
                // part of it; a source owns the value the slice is merged into, so the result
                // cannot be validated here (Part 4 5.11.4.4: Bad_WriteNotSupported "is also
                // used if writing of IndexRanges is not supported for a Node"). Without a
                // writing source, the merged value is validated where it is committed.
                return ServiceResult.Create(
                    StatusCodes.BadWriteNotSupported,
                    "Character IndexRange writes to a TrimmedString value with a writing value source are not supported.");
            }

            return null;
        }

        /// <summary>
        /// Returns <c>true</c> if a String slice addresses characters inside the elements of a
        /// TrimmedString Variable (or subtype), so only the merged value can be trim-validated.
        /// </summary>
        private bool IsTrimmedStringCharacterWrite(
            ISystemContext context,
            NumericRange indexRange,
            in Variant value)
        {
            if (indexRange.IsNull ||
                !MayContainString(value) ||
                WritesWholeStringElements(indexRange, value))
            {
                return false;
            }

            NodeId dataType = m_dataType;
            return dataType == TrimmedStringDataTypeId ||
                (!dataType.IsNull &&
                    context.TypeTable != null &&
                    context.TypeTable.IsTypeOf(dataType, TrimmedStringDataTypeId));
        }

        private static ServiceResult CreateUntrimmedResult()
        {
            return ServiceResult.Create(
                StatusCodes.BadTypeMismatch,
                "A TrimmedString value must not have leading or trailing white space.");
        }

        /// <summary>
        /// The TrimmedString DataType (i=31918, Part 5 12.43).
        /// </summary>
        internal static readonly NodeId TrimmedStringDataTypeId = new(31918u);

        /// <summary>
        /// Returns <c>true</c> if <paramref name="dataType"/> is TrimmedString or a subtype
        /// of it and the String value (or one element of the String array or matrix, or
        /// one String element of a Variant array or matrix) has leading or trailing white
        /// space (Unicode White_Space, Part 5 12.43). Returns <c>false</c> for any value
        /// that cannot hold a String without consulting the type table.
        /// </summary>
        internal static bool HasUntrimmedTrimmedStringValue(
            ISystemContext context,
            NodeId dataType,
            in Variant value)
        {
            if (!MayContainString(value) ||
                dataType.IsNull ||
                dataType == DataTypeIds.String ||
                dataType == DataTypeIds.BaseDataType)
            {
                return false;
            }

            if (dataType != TrimmedStringDataTypeId &&
                (context.TypeTable == null ||
                    !context.TypeTable.IsTypeOf(dataType, TrimmedStringDataTypeId)))
            {
                return false;
            }

            return ContainsOuterWhiteSpace(value);
        }

        /// <summary>
        /// Returns <c>true</c> for a non-null String value and for a Variant array or
        /// matrix, whose elements are accepted for a String DataType when each one is a
        /// String.
        /// </summary>
        private static bool MayContainString(in Variant value)
        {
            if (value.IsNull)
            {
                return false;
            }

            BuiltInType builtInType = value.TypeInfo.BuiltInType;
            return builtInType == BuiltInType.String ||
                (builtInType == BuiltInType.Variant && !value.TypeInfo.IsScalar);
        }

        private static bool ContainsOuterWhiteSpace(in Variant value)
        {
            if (value.TypeInfo.BuiltInType == BuiltInType.Variant)
            {
                if (value.TypeInfo.IsArray && value.TryGetValue(out ArrayOf<Variant> variants))
                {
                    foreach (Variant element in variants)
                    {
                        if (MayContainString(element) && ContainsOuterWhiteSpace(element))
                        {
                            return true;
                        }
                    }
                }
                else if (value.TypeInfo.IsMatrix && value.TryGetValue(out MatrixOf<Variant> variantMatrix))
                {
                    foreach (Variant element in variantMatrix)
                    {
                        if (MayContainString(element) && ContainsOuterWhiteSpace(element))
                        {
                            return true;
                        }
                    }
                }

                return false;
            }

            if (value.TypeInfo.IsScalar)
            {
                return value.TryGetValue(out string scalar) && HasOuterWhiteSpace(scalar);
            }

            if (value.TypeInfo.IsArray && value.TryGetValue(out ArrayOf<string> array))
            {
                foreach (string element in array)
                {
                    if (HasOuterWhiteSpace(element))
                    {
                        return true;
                    }
                }
            }
            else if (value.TypeInfo.IsMatrix && value.TryGetValue(out MatrixOf<string> matrix))
            {
                foreach (string element in matrix)
                {
                    if (HasOuterWhiteSpace(element))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// Returns <c>true</c> if the written value replaces whole string elements: there
        /// is no IndexRange, or the IndexRange has no dimension beyond the rank of the
        /// written slice (a further dimension addresses characters inside a string).
        /// </summary>
        private static bool WritesWholeStringElements(NumericRange indexRange, in Variant value)
        {
            if (indexRange.IsNull)
            {
                return true;
            }

            int sliceRank = value.TypeInfo.IsScalar ? 0 : Math.Max(value.TypeInfo.ValueRank, 1);
            int rangeRank = indexRange.SubRanges?.Length ?? 1;
            return rangeRank <= sliceRank;
        }

        private static bool HasOuterWhiteSpace(string? value)
        {
            return !string.IsNullOrEmpty(value) &&
                (char.IsWhiteSpace(value![0]) || char.IsWhiteSpace(value[value.Length - 1]));
        }

        /// <summary>
        /// Returns <c>false</c> if <paramref name="dataType"/> is an Enumeration whose
        /// definition is registered with the encodeable factory and the Int32 value (or one
        /// element of the array or matrix) is not one of its defined values. Returns <c>true</c> in all
        /// other cases, including when the enumeration definition is unknown.
        /// </summary>
        internal static bool IsDefinedEnumerationValue(
            ISystemContext context,
            NodeId dataType,
            in Variant value)
        {
            if (value.IsNull ||
                dataType.IsNull ||
                value.TypeInfo.BuiltInType is not (BuiltInType.Int32 or BuiltInType.Enumeration) ||
                dataType == DataTypeIds.Enumeration ||
                dataType == DataTypeIds.Int32)
            {
                return true;
            }

            ITypeTable? typeTable = context.TypeTable;
            IEncodeableFactory? factory = context.EncodeableFactory;

            if (typeTable == null ||
                factory == null ||
                !typeTable.IsTypeOf(dataType, DataTypeIds.Enumeration) ||
                !factory.TryGetEnumeratedType(
                    NodeId.ToExpandedNodeId(dataType, context.NamespaceUris),
                    out IEnumeratedType? enumeratedType))
            {
                return true;
            }

            try
            {
                if (value.TypeInfo.IsScalar)
                {
                    return !value.TryGetValue(out EnumValue scalar) ||
                        enumeratedType.TryGetSymbol(scalar.Value, out _);
                }

                if (value.TypeInfo.IsArray && value.TryGetValue(out ArrayOf<EnumValue> array))
                {
                    foreach (EnumValue element in array)
                    {
                        if (!enumeratedType.TryGetSymbol(element.Value, out _))
                        {
                            return false;
                        }
                    }
                }
                else if (value.TypeInfo.IsMatrix &&
                    value.TryGetValue(out MatrixOf<EnumValue> matrix))
                {
                    foreach (EnumValue element in matrix)
                    {
                        if (!enumeratedType.TryGetSymbol(element.Value, out _))
                        {
                            return false;
                        }
                    }
                }
            }
            catch (ArgumentException)
            {
                // the registered type cannot map the value; treat the definition as unknown.
            }

            return true;
        }

        /// <summary>
        /// Returns the value to cache for a write: the written value, or, for an IndexRange
        /// write, the written slice merged into the cached value. If the cache cannot
        /// represent the slice the cached value is kept rather than replaced by the slice.
        /// Must be called while holding <c>m_attributeLock</c>.
        /// </summary>
        private Variant MergeIndexRange(NumericRange indexRange, Variant value)
        {
            if (indexRange.IsNull)
            {
                return value;
            }

            Variant merged = m_value;

            if (StatusCode.IsBad(indexRange.UpdateRange(ref merged, value)))
            {
                // the handler accepted the write but the cache cannot represent it; keep the
                // cached value rather than storing the slice, but still report the change so
                // monitored items re-read the value.
                return m_value;
            }

            return merged;
        }

        /// <summary>
        /// Reads an attribute. The Value attribute resolves <see cref="ValueSource"/> once:
        /// an asynchronous source is awaited without holding a lock on the variable.
        /// </summary>
        protected override ValueTask<(ServiceResult Result, DataValue Value)> ReadAttributeCoreAsync(
            ISystemContext context,
            uint attributeId,
            NumericRange indexRange,
            QualifiedName dataEncoding,
            DataValue seed,
            CancellationToken cancellationToken = default)
        {
            // Attributes other than Value, and a Value without a reading source, take the
            // synchronous ReadAttribute path so overrides of ReadAttribute keep applying.
            VariableValueSource? source = m_valueSource;
            if (attributeId != Attributes.Value || source == null || !source.HasReader)
            {
                return base.ReadAttributeCoreAsync(
                    context, attributeId, indexRange, dataEncoding, seed, cancellationToken);
            }
            return ReadValueAsync(context, indexRange, dataEncoding, seed, cancellationToken);
        }

        /// <summary>
        /// Reads the Value attribute: checks the access levels, reads the source and
        /// completes the value (<see cref="CompleteValueRead"/>).
        /// </summary>
#pragma warning disable RCS1229 // Use async/await when necessary - completes synchronously unless the source is pending
        private ValueTask<(ServiceResult Result, DataValue Value)> ReadValueAsync(
            ISystemContext context,
            NumericRange indexRange,
            QualifiedName dataEncoding,
            DataValue seed,
            CancellationToken cancellationToken)
        {
            ValueReadRequest request;
            ValueTask<ValueReadResult> pending;
            try
            {
                ServiceResult? denied = CheckValueReadable(context);
                if (denied != null)
                {
                    return new ValueTask<(ServiceResult, DataValue)>(FailRead(denied, seed));
                }

                request = CreateValueReadRequest(indexRange, dataEncoding);
                VariableValueSource? source = m_valueSource;
                if (source == null || !source.HasReader)
                {
                    return new ValueTask<(ServiceResult, DataValue)>(CompleteValueRead(
                        context, request, new ValueReadResult(request.CachedValue), seed));
                }

                pending = source.ReadAsync(new NodeCallbackContext(context, cancellationToken), this, request);
                if (pending.IsCompletedSuccessfully)
                {
                    return new ValueTask<(ServiceResult, DataValue)>(
                        CompleteValueRead(context, request, pending.Result, seed));
                }
            }
            catch (Exception e)
            {
                return new ValueTask<(ServiceResult, DataValue)>(FailRead(ReadError(e), seed));
            }

            return AwaitValueReadAsync(context, request, pending, seed);
        }
#pragma warning restore RCS1229

        /// <summary>
        /// Completes a read whose source did not complete synchronously.
        /// </summary>
        private async ValueTask<(ServiceResult Result, DataValue Value)> AwaitValueReadAsync(
            ISystemContext context,
            ValueReadRequest request,
            ValueTask<ValueReadResult> pending,
            DataValue seed)
        {
            ValueReadResult result;
            try
            {
                result = await pending.ConfigureAwait(false);
            }
            catch (Exception e)
            {
                return FailRead(ReadError(e), seed);
            }
            return CompleteValueRead(context, request, result, seed);
        }

        /// <summary>
        /// Checks whether the Value attribute may be read in the context: the CurrentRead
        /// bits of the AccessLevel and the UserAccessLevel.
        /// </summary>
        /// <remarks>
        /// A node manager that reads the values of several variables from one
        /// <see cref="IValueIo"/> calls this method, then
        /// <see cref="CreateValueReadRequest"/>, then the provider for all reads and
        /// <see cref="CompleteValueRead"/> for each.
        /// </remarks>
        /// <param name="context">The context of the read.</param>
        /// <returns><c>null</c> if the value may be read, otherwise the error.</returns>
        public ServiceResult? CheckValueReadable(ISystemContext context)
        {
            uint accessLevel;
            byte userAccessLevel;
            lock (m_attributeLock)
            {
                accessLevel = m_accessLevel;
                userAccessLevel = m_userAccessLevel;
            }

            if ((accessLevel & AccessLevels.CurrentRead) == 0)
            {
                return StatusCodes.BadNotReadable;
            }

            OnReadUserAccessLevel?.Invoke(context, this, ref userAccessLevel);

            if ((userAccessLevel & AccessLevels.CurrentRead) == 0)
            {
                return StatusCodes.BadUserAccessDenied;
            }

            return null;
        }

        /// <summary>
        /// Creates the request a source receives for a Value read, with a snapshot of the
        /// stored value, status code and timestamp, and the time the server received that
        /// value from its source (<see cref="ValueReadRequest.CachedAt"/>).
        /// </summary>
        /// <param name="indexRange">The index range.</param>
        /// <param name="dataEncoding">The data encoding.</param>
        public ValueReadRequest CreateValueReadRequest(NumericRange indexRange, QualifiedName dataEncoding)
        {
            lock (m_attributeLock)
            {
                // a value stored after the source last delivered one, or delivered by a
                // source the variable no longer has, has no cache age.
                DateTimeUtc cachedAt = m_cachedVersion == Interlocked.Read(ref m_valueVersion) &&
                    m_cachedSource != null &&
                    ReferenceEquals(m_cachedSource, Volatile.Read(ref m_valueSource))
                    ? m_cachedAt
                    : DateTimeUtc.MinValue;
                return new ValueReadRequest(
                    indexRange, dataEncoding, m_value, m_statusCode, m_timestamp, cachedAt);
            }
        }

        /// <summary>
        /// Completes a Value read from what the source returned: applies the index range,
        /// the data encoding and the copy policy unless the source did, fills in the
        /// stored status code and timestamp the source left out, and builds the value.
        /// </summary>
        /// <param name="context">The context of the read.</param>
        /// <param name="request">The request passed to the source.</param>
        /// <param name="result">What the source returned.</param>
        /// <param name="seed">The value carrying the server timestamp.</param>
        /// <returns>The result of the read and the value.</returns>
        public (ServiceResult Result, DataValue Value) CompleteValueRead(
            ISystemContext context,
            in ValueReadRequest request,
            in ValueReadResult result,
            DataValue seed)
        {
            try
            {
                ServiceResult serviceResult = result.Result ?? ServiceResult.Good;
                if (ServiceResult.IsBad(serviceResult))
                {
                    // a failed read keeps the source timestamp the source reported. The result
                    // says that it is no sample, which the timestamp alone would suggest.
                    if (result.SourceTimestamp != DateTimeUtc.MinValue)
                    {
                        serviceResult = serviceResult.ToFailedRead();
                    }
                    return (serviceResult, new DataValue(
                        Variant.Null,
                        serviceResult.StatusCode,
                        result.SourceTimestamp != DateTimeUtc.MinValue
                            ? result.SourceTimestamp
                            : seed.SourceTimestamp,
                        seed.ServerTimestamp,
                        0,
                        seed.ServerPicoseconds));
                }

                Variant value = result.Value;
                StatusCode statusCode = result.StatusCode ?? request.CachedStatusCode;
                DateTimeUtc sourceTimestamp = result.SourceTimestamp;
                if (sourceTimestamp == DateTimeUtc.MinValue)
                {
                    sourceTimestamp = request.CachedTimestamp == DateTimeUtc.MinValue
                        ? DateTimeUtc.Now
                        : request.CachedTimestamp;
                }

                if (!result.IndexRangeApplied)
                {
                    ServiceResult rangeResult = ApplyIndexRangeAndDataEncoding(
                        context, request.IndexRange, request.DataEncoding, ref value);

                    if (ServiceResult.IsBad(rangeResult))
                    {
                        return FailRead(rangeResult, seed);
                    }

                    if (CopyPolicy is VariableCopyPolicy.CopyOnRead or VariableCopyPolicy.Always)
                    {
                        value = CoreUtils.Clone(value);
                    }
                }

                // return the correct status code if no errors.
                if (ServiceResult.IsGood(serviceResult) &&
                    !statusCode.Equals(StatusCodes.Good, StatusCodeComparison.AllBits))
                {
                    serviceResult = statusCode;
                }

                StatusCode finalStatus = serviceResult != ServiceResult.Good
                    ? serviceResult.StatusCode
                    : StatusCodes.Good;

                return (serviceResult, new DataValue(
                    StatusCode.IsBad(finalStatus) ? Variant.Null : value,
                    finalStatus,
                    sourceTimestamp,
                    seed.ServerTimestamp,
                    0,
                    seed.ServerPicoseconds));
            }
            catch (Exception e)
            {
                return FailRead(ReadError(e), seed);
            }
        }

        private static (ServiceResult Result, DataValue Value) FailRead(ServiceResult error, DataValue seed)
        {
            return (error, new DataValue(
                Variant.Null,
                error.StatusCode,
                seed.SourceTimestamp,
                seed.ServerTimestamp,
                0,
                seed.ServerPicoseconds));
        }

        private static ServiceResult ReadError(Exception e)
        {
            return ServiceResult.Create(
                e,
                StatusCodes.BadUnexpectedError,
                "Failed to read value attribute from node.");
        }

        /// <summary>
        /// Writes an attribute. The Value attribute resolves <see cref="ValueSource"/>
        /// once: an asynchronous source is awaited without holding a lock on the variable.
        /// </summary>
        /// <param name="context">The system context used to validate access and value type.</param>
        /// <param name="attributeId">The attribute to write.</param>
        /// <param name="indexRange">The elements to replace, or a null range to replace the whole value.</param>
        /// <param name="value">The replacement value and its requested status code and source timestamp.</param>
        /// <param name="cancellationToken">The cancellation token passed to the source.</param>
        /// <returns>The validation, source, or cache-commit result.</returns>
        protected override async ValueTask<ServiceResult> WriteAttributeCoreAsync(
            ISystemContext context,
            uint attributeId,
            NumericRange indexRange,
            DataValue value,
            CancellationToken cancellationToken = default)
        {
            AttributeWriteResult result = await WriteAttributeWithResultAsync(
                context, attributeId, indexRange, value, cancellationToken).ConfigureAwait(false);
            return result.Result;
        }

        /// <summary>
        /// Returns a string representation of the node.
        /// </summary>
        /// <returns>
        /// A <see cref="string"/> that represents the current <see cref="object"/>.
        /// </returns>
        public override string ToString()
        {
            return Value.ToString();
        }

        /// <summary>
        /// Writes an attribute while preserving whether the source owns the stored value.
        /// </summary>
        /// <remarks>
        /// Derived variables must not update cached or derived values when the source suppresses cache updates.
        /// </remarks>
        /// <param name="context">The context used for access and value validation.</param>
        /// <param name="attributeId">The attribute to write.</param>
        /// <param name="indexRange">The elements to replace, or a null range for the whole value.</param>
        /// <param name="value">The value, status and source timestamp requested by the caller.</param>
        /// <param name="cancellationToken">The cancellation token passed to the source.</param>
        /// <returns>The operation result with the source's cache-publication ownership preserved.</returns>
        protected async ValueTask<AttributeWriteResult> WriteAttributeWithResultAsync(
            ISystemContext context,
            uint attributeId,
            NumericRange indexRange,
            DataValue value,
            CancellationToken cancellationToken = default)
        {
            if (attributeId != Attributes.Value)
            {
                ServiceResult result = await base.WriteAttributeCoreAsync(
                    context, attributeId, indexRange, value, cancellationToken).ConfigureAwait(false);
                return new AttributeWriteResult(result);
            }

            if (value.ServerTimestamp != DateTimeUtc.MinValue)
            {
                return new AttributeWriteResult(ServiceResult.Create(
                    StatusCodes.BadWriteNotSupported,
                    "Cannot write to server timestamp"));
            }

            return await WriteValueAsync(
                context,
                indexRange,
                value.WrappedValue,
                value.StatusCode,
                value.SourceTimestamp,
                cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Validates a Value write after the standard access, status, timestamp and data
        /// type checks, before the value reaches the source or is stored. Runs for every
        /// Value write, synchronous or asynchronous.
        /// </summary>
        /// <param name="context">The context used for the write.</param>
        /// <param name="indexRange">The elements to replace, or a null range for the whole value.</param>
        /// <param name="value">The value being written.</param>
        /// <returns>
        /// The validation result and an optional dependent-state update run after a successful cache
        /// commit.
        /// </returns>
        protected virtual AttributeWriteResult ValidateValueWrite(
            ISystemContext context,
            NumericRange indexRange,
            Variant value)
        {
            return new AttributeWriteResult(ServiceResult.Good);
        }

        /// <summary>
        /// Prepares a Value write that a node manager passes to the value I/O of the
        /// variable together with the writes of other variables: runs every check of a
        /// write (access level, user access level, status and timestamp write rules, data
        /// type, <see cref="ValidateValueWrite"/>, index range support) and applies the copy
        /// policy.
        /// </summary>
        /// <remarks>
        /// A node manager that writes the values of several variables with one
        /// <see cref="IValueIo.WriteAsync"/> calls this method for each, then the value I/O
        /// for all prepared writes, then <see cref="CompleteValueWrite"/> for each. Node
        /// middleware does not run; write a variable with node middleware through
        /// <see cref="NodeState.WriteAttributeAsync"/>.
        /// </remarks>
        /// <param name="context">The context of the write.</param>
        /// <param name="indexRange">The elements to replace, or a null range for the whole value.</param>
        /// <param name="value">The value, status code and source timestamp to write.</param>
        /// <param name="request">The request to pass to the value I/O.</param>
        /// <param name="afterCommit">The dependent-state update to pass to
        /// <see cref="CompleteValueWrite"/>.</param>
        /// <returns><c>null</c> if the write may reach the value I/O, otherwise the error.</returns>
        public ServiceResult? PrepareValueWrite(
            ISystemContext context,
            NumericRange indexRange,
            DataValue value,
            out ValueWriteRequest request,
            out Action? afterCommit)
        {
            request = default;
            afterCommit = null;
            try
            {
                if (value.ServerTimestamp != DateTimeUtc.MinValue)
                {
                    return ServiceResult.Create(
                        StatusCodes.BadWriteNotSupported,
                        "Cannot write to server timestamp");
                }

                Variant valueToWrite = value.WrappedValue;
                AttributeWriteResult validation = CheckValueWrite(
                    context, indexRange, valueToWrite, value.StatusCode, value.SourceTimestamp);
                if (ServiceResult.IsBad(validation.Result))
                {
                    return validation.Result;
                }

                VariableValueSource? source = m_valueSource;
                if (source == null || !source.HasWriter)
                {
                    return ServiceResult.Create(
                        StatusCodes.BadConfigurationError,
                        "The value source of the variable does not write.");
                }

                if (!indexRange.IsNull && !source.AcceptsIndexRangeWrites)
                {
                    return StatusCodes.BadWriteNotSupported;
                }

                if (CopyPolicy is VariableCopyPolicy.CopyOnWrite or VariableCopyPolicy.Always)
                {
                    valueToWrite = CoreUtils.Clone(valueToWrite);
                }

                request = new ValueWriteRequest(valueToWrite, indexRange, value.StatusCode, value.SourceTimestamp);
                afterCommit = validation.AfterOrdinaryCacheCommit;
                return null;
            }
            catch (Exception e)
            {
                return WriteError(e);
            }
        }

        /// <summary>
        /// Completes a Value write prepared with <see cref="PrepareValueWrite"/> from what the
        /// value I/O returned: stores the accepted value unless the result suppresses the
        /// cache update, and sets the Value change mask.
        /// </summary>
        /// <param name="request">The request passed to the value I/O.</param>
        /// <param name="result">What the value I/O returned.</param>
        /// <param name="afterCommit">The dependent-state update returned by
        /// <see cref="PrepareValueWrite"/>.</param>
        /// <returns>The result of the write.</returns>
        public ServiceResult CompleteValueWrite(
            in ValueWriteRequest request,
            AttributeWriteResult result,
            Action? afterCommit)
        {
            return CommitSourceWrite(request, result, afterCommit).Result ?? ServiceResult.Good;
        }

        /// <summary>
        /// Completes a deferred Value write like the public overload, unless a write or
        /// report the server got from the source after this one (<paramref name="ticket"/>)
        /// is already cached: then the accepted write leaves the newer cache as it is.
        /// </summary>
        /// <param name="request">The request passed to the value I/O.</param>
        /// <param name="result">What the value I/O returned.</param>
        /// <param name="afterCommit">The dependent-state update returned by
        /// <see cref="PrepareValueWrite"/>.</param>
        /// <param name="ticket">Taken with <see cref="TakeSourceTicket"/> when the value
        /// I/O returned.</param>
        /// <returns>The result of the write.</returns>
        internal ServiceResult CompleteDeferredValueWrite(
            in ValueWriteRequest request,
            AttributeWriteResult result,
            Action? afterCommit,
            long ticket)
        {
            return CommitSourceWrite(request, result, afterCommit, ticket).Result ?? ServiceResult.Good;
        }

        /// <summary>
        /// Takes the next ticket in the order the server gets values from the source of
        /// the variable.
        /// </summary>
        internal long TakeSourceTicket()
        {
            return Interlocked.Increment(ref m_sourceTickets);
        }

        /// <summary>
        /// The checks of a Value write before the source: access level, user access level,
        /// status and timestamp write rules, data type and <see cref="ValidateValueWrite"/>.
        /// </summary>
        private AttributeWriteResult CheckValueWrite(
            ISystemContext context,
            NumericRange indexRange,
            Variant valueToWrite,
            StatusCode statusCode,
            DateTimeUtc sourceTimestamp)
        {
            // check the access level for the variable.
            uint accessLevel;
            byte userAccessLevel;
            lock (m_attributeLock)
            {
                accessLevel = m_accessLevel;
                userAccessLevel = m_userAccessLevel;
            }

            if ((accessLevel & AccessLevels.CurrentWrite) == 0)
            {
                return new AttributeWriteResult(StatusCodes.BadNotWritable);
            }

            // check the user access level for the variable.
            OnReadUserAccessLevel?.Invoke(context, this, ref userAccessLevel);

            if ((userAccessLevel & AccessLevels.CurrentWrite) == 0)
            {
                return new AttributeWriteResult(StatusCodes.BadUserAccessDenied);
            }

            // only the status code and timestamp the AccessLevel allows may be written.
            ServiceResult? statusOrTimestampResult = CheckStatusAndTimestampWritable(
                statusCode,
                sourceTimestamp,
                userAccessLevel);

            if (statusOrTimestampResult != null)
            {
                return new AttributeWriteResult(statusOrTimestampResult);
            }

            // verify the data type before any source sees the value (Part 4 5.11.4.2).
            ServiceResult? typeResult = CheckValueType(context, valueToWrite, indexRange);

            if (typeResult != null)
            {
                return new AttributeWriteResult(typeResult);
            }

            return ValidateValueWrite(context, indexRange, valueToWrite);
        }

        /// <summary>
        /// Writes the Value attribute: checks access, status, timestamp and data type,
        /// validates (<see cref="ValidateValueWrite"/>), passes the value to the source
        /// and stores it.
        /// </summary>
#pragma warning disable RCS1229 // Use async/await when necessary - completes synchronously unless the source is pending
        private ValueTask<AttributeWriteResult> WriteValueAsync(
            ISystemContext context,
            NumericRange indexRange,
            Variant valueToWrite,
            StatusCode statusCode,
            DateTimeUtc sourceTimestamp,
            CancellationToken cancellationToken,
            bool synchronous = false)
        {
            try
            {
                AttributeWriteResult validation = CheckValueWrite(
                    context, indexRange, valueToWrite, statusCode, sourceTimestamp);
                if (ServiceResult.IsBad(validation.Result))
                {
                    return new ValueTask<AttributeWriteResult>(validation);
                }

                VariableValueSource? source = m_valueSource;
                if (source == null || !source.HasWriter)
                {
                    if (source != null)
                    {
                        // a source without a writer stores written values (by design);
                        // read-only is expressed by the access level, ValidateValueWrite
                        // or middleware. Surface it to catch a forgotten write binding.
                        m_logger.WriterlessSourceStoredWrite(NodeId, source.GetType().Name);
                    }
                    return new ValueTask<AttributeWriteResult>(StoreWrittenValue(
                        context,
                        indexRange,
                        valueToWrite,
                        statusCode,
                        sourceTimestamp,
                        validation.AfterOrdinaryCacheCommit));
                }

                // index range writes are only passed to a source that supports them
                // (Part 4 5.11.4.4: Bad_WriteNotSupported "is also used if writing of
                // IndexRanges is not supported for a Node").
                if (!indexRange.IsNull && !source.AcceptsIndexRangeWrites)
                {
                    return new ValueTask<AttributeWriteResult>(
                        new AttributeWriteResult(StatusCodes.BadWriteNotSupported));
                }

                // copy passed in value.
                if (CopyPolicy is VariableCopyPolicy.CopyOnWrite or VariableCopyPolicy.Always)
                {
                    valueToWrite = CoreUtils.Clone(valueToWrite);
                }

                var request = new ValueWriteRequest(valueToWrite, indexRange, statusCode, sourceTimestamp);
                ValueTask<AttributeWriteResult> pending = source.WriteAsync(
                    new NodeCallbackContext(context, cancellationToken), this, request);
                if (pending.IsCompletedSuccessfully)
                {
                    return new ValueTask<AttributeWriteResult>(
                        CommitSourceWrite(request, pending.Result, validation.AfterOrdinaryCacheCommit));
                }
                if (synchronous && !pending.IsCompleted)
                {
                    // the synchronous caller reports Bad_NotSupported, so the pending write
                    // must not commit later.
                    Abandon(pending);
                    return new ValueTask<AttributeWriteResult>(new AttributeWriteResult(WouldBlock()));
                }
                return AwaitSourceWriteAsync(request, pending, validation.AfterOrdinaryCacheCommit);
            }
            catch (Exception e)
            {
                return new ValueTask<AttributeWriteResult>(new AttributeWriteResult(WriteError(e)));
            }
        }
#pragma warning restore RCS1229

        /// <summary>
        /// Completes a write whose source did not complete synchronously.
        /// </summary>
        private async ValueTask<AttributeWriteResult> AwaitSourceWriteAsync(
            ValueWriteRequest request,
            ValueTask<AttributeWriteResult> pending,
            Action? afterCommit)
        {
            AttributeWriteResult result;
            try
            {
                result = await pending.ConfigureAwait(false);
            }
            catch (Exception e)
            {
                return new AttributeWriteResult(WriteError(e));
            }
            return CommitSourceWrite(request, result, afterCommit);
        }

        /// <summary>
        /// Stores a value its source reported (<see cref="MonitoredValue.ReportAsync"/>) as
        /// the cached value of the variable. The Value change mask is not set: the report
        /// already reaches the monitored items, so a later <c>ClearChangeMasks</c> must not
        /// deliver it again. Concurrent reports are last-writer-wins, and a report replaces
        /// the commit of a deferred write whose value I/O returned before it
        /// (<see cref="TakeSourceTicket"/>). The copy policy applies as to a write. Only a
        /// report of the current source marks the cache as received from the source.
        /// </summary>
        /// <param name="value">The reported value, status code and source timestamp.</param>
        /// <param name="reportingSource">The source the report comes from.</param>
        /// <param name="order">The order of the report for the observers of the published values.</param>
        /// <returns>The value stamped the way a Read of the cache returns it: the cached
        /// source timestamp, and the time the server received it as server timestamp.</returns>
        internal DataValue StoreReportedValue(
            DataValue value, VariableValueSource? reportingSource, out long order)
        {
            Variant stored = value.WrappedValue;
            if (CopyPolicy is VariableCopyPolicy.CopyOnWrite or VariableCopyPolicy.Always)
            {
                // the cache and the queued notification do not share the object of the source.
                stored = CoreUtils.Clone(stored);
            }

            DateTimeUtc timestamp = value.SourceTimestamp;
            ushort sourcePicoseconds = value.SourcePicoseconds;
            if (timestamp == DateTimeUtc.MinValue)
            {
                timestamp = value.ServerTimestamp != DateTimeUtc.MinValue
                    ? value.ServerTimestamp
                    : DateTimeUtc.Now;
                sourcePicoseconds = 0;
            }

            DateTimeUtc cachedAt = DateTimeUtc.Now;
            lock (m_attributeLock)
            {
                m_value = stored;
                m_committedTicket = Interlocked.Increment(ref m_sourceTickets);
                m_cachedVersion = Interlocked.Add(ref m_valueVersion, kValueAssigned);
                m_cachedAt = cachedAt;
                // a late report of a replaced source does not make the cache of the new one fresh.
                m_cachedSource = ReferenceEquals(reportingSource, m_valueSource) ? reportingSource : null;
                m_statusCode = value.StatusCode;
                m_statusAssigned = true;
                m_timestamp = timestamp;
                order = Volatile.Read(ref m_valueObservers)?.GetNextOrder() ?? 0;
            }

            return new DataValue(
                stored,
                value.StatusCode,
                timestamp,
                cachedAt,
                sourcePicoseconds,
                0);
        }

        /// <summary>
        /// Stores what a source accepted, unless the source owns the stored value.
        /// </summary>
        private AttributeWriteResult CommitSourceWrite(
            in ValueWriteRequest request,
            AttributeWriteResult writeResult,
            Action? afterCommit,
            long ticket = 0)
        {
            try
            {
                if (writeResult.Result == null)
                {
                    writeResult = writeResult with { Result = ServiceResult.Good };
                }

                if (ServiceResult.IsBad(writeResult.Result) || writeResult.SuppressCacheUpdate)
                {
                    return writeResult;
                }

                afterCommit = writeResult.AfterOrdinaryCacheCommit ?? afterCommit;
                Variant valueToWrite = writeResult.ValueToStore ?? request.Value;
                StatusCode statusCode = writeResult.StatusCodeToStore ?? request.StatusCode;
                NumericRange indexRange = request.IndexRange;
                DateTimeUtc effectiveTimestamp = writeResult.TimestampToStore ?? request.SourceTimestamp;
                if (effectiveTimestamp == DateTimeUtc.MinValue)
                {
                    effectiveTimestamp = DateTimeUtc.Now;
                }

                lock (m_attributeLock)
                {
                    if (ticket == 0)
                    {
                        // a write that commits as its source returns is the newest the server got.
                        ticket = Interlocked.Increment(ref m_sourceTickets);
                    }
                    else if (ticket < m_committedTicket)
                    {
                        // the source accepted a newer write or reported a newer value meanwhile.
                        return writeResult;
                    }
                    m_committedTicket = ticket;

                    if (!indexRange.IsNull)
                    {
                        Variant cachedValue = m_value;
                        ServiceResult cacheResult = indexRange.UpdateRange(ref cachedValue, valueToWrite);
                        if (ServiceResult.IsBad(cacheResult))
                        {
                            if (writeResult.UseOrdinaryCacheWrite)
                            {
                                return new AttributeWriteResult(cacheResult);
                            }

                            // The write already succeeded; a missing or stale local cache needs a fresh read.
                            valueToWrite = Variant.Null;
                            statusCode = StatusCodes.BadWaitingForInitialData;
                            effectiveTimestamp = DateTimeUtc.MinValue;
                        }
                        else
                        {
                            valueToWrite = cachedValue;
                        }
                    }
                    m_value = valueToWrite;
                    long version = Interlocked.Add(ref m_valueVersion, kValueAssigned);
                    if (effectiveTimestamp != DateTimeUtc.MinValue && indexRange.IsNull)
                    {
                        // the source accepted the whole value: the cache holds what the source
                        // has now. A write of an index range verifies only its elements, so the
                        // rest of the cache keeps no age.
                        m_cachedVersion = version;
                        m_cachedAt = DateTimeUtc.Now;
                        m_cachedSource = Volatile.Read(ref m_valueSource);
                    }
                    m_statusCode = statusCode;
                    m_statusAssigned = true;
                    m_timestamp = effectiveTimestamp;
                    ChangeMasks |= NodeStateChangeMasks.Value;
                }

                // Complete dependent state even if cancellation arrived after the cache commit.
                afterCommit?.Invoke();
                return writeResult;
            }
            catch (Exception e)
            {
                return new AttributeWriteResult(WriteError(e));
            }
        }

        /// <summary>
        /// Stores a written value in a variable without a writing source.
        /// </summary>
        private AttributeWriteResult StoreWrittenValue(
            ISystemContext context,
            NumericRange indexRange,
            Variant value,
            StatusCode statusCode,
            DateTimeUtc sourceTimestamp,
            Action? afterCommit)
        {
            // ensure the source timestamp has a valid value.
            if (sourceTimestamp == DateTimeUtc.MinValue)
            {
                sourceTimestamp = DateTimeUtc.Now;
            }

            // copy passed in value.
            if (CopyPolicy is VariableCopyPolicy.CopyOnWrite or VariableCopyPolicy.Always)
            {
                value = CoreUtils.Clone(value);
            }

            if (!indexRange.IsNull)
            {
                // apply the index range to the current value and commit it in one critical
                // section, so concurrent writers of different ranges cannot lose each other's
                // update (UpdateRange is pure and runs no callbacks).
                bool validateMerged = IsTrimmedStringCharacterWrite(context, indexRange, value);
                lock (m_attributeLock)
                {
                    Variant target = m_value;
                    ServiceResult result = indexRange.UpdateRange(ref target, value);

                    if (ServiceResult.IsBad(result))
                    {
                        return new AttributeWriteResult(result);
                    }

                    // validated against the value it is merged into, in the same critical
                    // section that commits it.
                    if (validateMerged &&
                        HasUntrimmedTrimmedStringValue(context, m_dataType, target))
                    {
                        return new AttributeWriteResult(CreateUntrimmedResult());
                    }

                    m_value = target;
                    Interlocked.Add(ref m_valueVersion, kValueAssigned);
                    m_statusCode = statusCode;
                    m_statusAssigned = true;
                    m_timestamp = sourceTimestamp;
                    ChangeMasks |= NodeStateChangeMasks.Value;
                }
            }
            else
            {
                // update cached values together, so a concurrent read cannot observe the write
                // half-applied.
                lock (m_attributeLock)
                {
                    m_value = value;
                    Interlocked.Add(ref m_valueVersion, kValueAssigned);
                    m_statusCode = statusCode;
                    m_statusAssigned = true;
                    m_timestamp = sourceTimestamp;
                    ChangeMasks |= NodeStateChangeMasks.Value;
                }
            }

            afterCommit?.Invoke();
            return new AttributeWriteResult(ServiceResult.Good);
        }

        private static ServiceResult WriteError(Exception e)
        {
            return ServiceResult.Create(
                e,
                StatusCodes.BadUnexpectedError,
                "Failed to write value attribute.");
        }

        /// <summary>
        /// Observes a source operation a synchronous caller abandoned, so its failure is not
        /// unobserved.
        /// </summary>
        /// <typeparam name="T">The result type.</typeparam>
        private static void Abandon<T>(ValueTask<T> pending)
        {
            _ = pending.AsTask().ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        /// <summary>
        /// The error of a synchronous read or write of a source that did not complete
        /// synchronously.
        /// </summary>
        private static ServiceResult WouldBlock()
        {
            return ServiceResult.Create(
                StatusCodes.BadNotSupported,
                "The value source of the variable completes asynchronously; use the asynchronous attribute API.");
        }

        /// <summary>
        /// Guards the value attribute fields so the variable synchronizes itself rather
        /// than relying on callers to take a lock on the node instance.
        /// </summary>
        /// <remarks>
        /// Fully private: the lock never leaves this class, so no derived type - inside or
        /// outside this assembly - can take it, hold it across a call back into the stack,
        /// or otherwise participate in an ordering it cannot see. Every critical section it
        /// guards is a field read or write in this file.
        /// </remarks>
        private readonly Lock m_attributeLock = new();

        /// <summary>
        /// The source of the value; <c>null</c> for the stored value.
        /// </summary>
        private VariableValueSource? m_valueSource;
        private Variant m_value;

        /// <summary>
        /// What an assignment of the value adds to <see cref="m_valueVersion"/>. One of the status code
        /// alone adds 1, so the upper half counts the assignments of the value.
        /// </summary>
        private const long kValueAssigned = 1L << 32;
        private long m_valueVersion;
        private DateTimeUtc m_timestamp;

        // when the cached value was last received from the source (a report or an accepted
        // write) and the value version it was stored with: any other store of the value
        // invalidates it.
        private DateTimeUtc m_cachedAt;
        private long m_cachedVersion;
        private VariableValueSource? m_cachedSource;

        // orders the cache commits of deferred writes and reports by when the server got
        // them from the source (TakeSourceTicket): an older one never replaces a newer one.
        private long m_sourceTickets;
        private long m_committedTicket;
        private bool m_valueTouched;
        private StatusCode m_statusCode;
        private bool m_statusAssigned;
        private NodeId m_dataType;
        private int m_valueRank;
        private ArrayOf<uint> m_arrayDimensions;
        private uint m_accessLevel;
        private byte m_userAccessLevel;
        private double m_minimumSamplingInterval;
        private bool m_historizing;
        private ILogger m_logger = LoggerUtils.Null.Logger;
        private static readonly char[] s_commaSeparator = [','];
    }

    /// <summary>
    /// A thread safe object that can be used to access the value of a structure variable.
    /// </summary>
    public class BaseVariableValue
    {
        /// <summary>
        /// Initializes the instance with a synchronization object.
        /// </summary>
        /// <param name="dataLock">
        /// The lock shared by every value projecting the same underlying state, or
        /// <c>null</c> to give this value its own.
        /// </param>
        public BaseVariableValue(Lock? dataLock)
        {
            m_lock = dataLock ?? new Lock();
            CopyPolicy = VariableCopyPolicy.CopyOnRead;
        }

        /// <summary>
        /// The behavior to use when reading or writing all or part of the object.
        /// </summary>
        public VariableCopyPolicy CopyPolicy { get; set; }

        /// <summary>
        /// Gets or sets the current error state.
        /// </summary>
        public ServiceResult? Error { get; set; }

        /// <summary>
        /// Gets or sets the timestamp associated with the value.
        /// </summary>
        public DateTimeUtc Timestamp { get; set; }

        /// <summary>
        /// Clears the change masks for all nodes in the update list.
        /// </summary>
        public void ChangesComplete(ISystemContext context)
        {
            lock (m_lock)
            {
                if (m_updateList != null)
                {
                    for (int ii = 0; ii < m_updateList.Length; ii++)
                    {
                        BaseInstanceState instance = m_updateList[ii];

                        if (instance != null)
                        {
                            instance.UpdateChangeMasks(NodeStateChangeMasks.Value);
                            instance.ClearChangeMasks(context, false);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Raised before the value is read.
        /// </summary>
        public VariableValueEventHandler? OnBeforeRead;

        /// <summary>
        /// Raised after the value is written.
        /// </summary>
        public VariableValueEventHandler? OnAfterWrite;

        /// <summary>
        /// Does any processing before a read operation takes place.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="node">The node.</param>
        protected void DoBeforeReadProcessing(ISystemContext context, NodeState node)
        {
            OnBeforeRead?.Invoke(context, this, node);
        }

        /// <summary>
        /// Enters the lock guarding the value.
        /// </summary>
        /// <remarks>
        /// The lock object itself is private, so a derived value can make its own read or
        /// write atomic with the base class without being able to share the lock, pass it
        /// to another component, or take it in a <c>lock</c> statement somewhere the base
        /// class cannot see. A callback-based helper would be tighter still, but the
        /// generated value classes wrap bodies that pass <c>ref</c> arguments, and those
        /// cannot be captured by a lambda. Pair every call with
        /// <see cref="ExitLock"/> in a <c>finally</c> block.
        /// </remarks>
        protected void EnterLock()
        {
            m_lock.Enter();
        }

        /// <summary>
        /// Exits the lock guarding the value.
        /// </summary>
        /// <remarks>
        /// Must be called from a <c>finally</c> block paired with <see cref="EnterLock"/>.
        /// </remarks>
        protected void ExitLock()
        {
            m_lock.Exit();
        }

        /// <summary>
        /// Reads the value or a component of the value.
        /// </summary>
        protected ServiceResult Read(
            ISystemContext context,
            NodeState node,
            NumericRange indexRange,
            QualifiedName dataEncoding,
            ref Variant value,
            ref StatusCode statusCode,
            ref DateTimeUtc timestamp)
        {
            lock (m_lock)
            {
                // ensure a value timestamp exists.
                if (Timestamp == DateTimeUtc.MinValue)
                {
                    Timestamp = DateTimeUtc.Now;
                }

                timestamp = Timestamp;

                // check for errors.
                if (ServiceResult.IsBad(Error))
                {
                    value = Variant.Null;
                    statusCode = Error!.StatusCode;
                    return Error;
                }

                // apply the index range and encoding.
                ServiceResult result = BaseVariableState.ApplyIndexRangeAndDataEncoding(
                    context,
                    indexRange,
                    dataEncoding,
                    ref value);

                if (ServiceResult.IsBad(result))
                {
                    statusCode = result.StatusCode;
                    return result;
                }

                // apply copy policy
                if ((CopyPolicy & VariableCopyPolicy.CopyOnRead) != 0)
                {
                    value = CoreUtils.Clone(value);
                }

                statusCode = StatusCodes.Good;

                return ServiceResult.Good;
            }
        }

        /// <summary>
        /// Copy the current value on write.
        /// </summary>
        protected bool CopyOnWrite => (CopyPolicy & VariableCopyPolicy.CopyOnWrite) != 0;

        /// <summary>
        /// Reads or writes the value, or a component of the value, of a variable this value
        /// projects. The handler owns the index range, the status code and the timestamp.
        /// </summary>
        /// <param name="context">The context of the operation.</param>
        /// <param name="node">The variable.</param>
        /// <param name="indexRange">The index range.</param>
        /// <param name="dataEncoding">The data encoding of a read.</param>
        /// <param name="value">The value read or written.</param>
        /// <param name="statusCode">The status code read or written.</param>
        /// <param name="timestamp">The source timestamp read or written.</param>
        protected delegate ServiceResult ValueHandler(
            ISystemContext context,
            NodeState node,
            NumericRange indexRange,
            QualifiedName dataEncoding,
            ref Variant value,
            ref StatusCode statusCode,
            ref DateTimeUtc timestamp);

        /// <summary>
        /// Creates the value source through which this value projects a variable.
        /// </summary>
        /// <param name="read">Reads the value of the variable.</param>
        /// <param name="write">Writes the value of the variable.</param>
        protected static CallbackValueSource CreateValueSource(ValueHandler read, ValueHandler write)
        {
            if (read == null)
            {
                throw new ArgumentNullException(nameof(read));
            }
            if (write == null)
            {
                throw new ArgumentNullException(nameof(write));
            }

            return new CallbackValueSource(
                (context, variable, request) =>
                {
                    Variant value = request.CachedValue;
                    StatusCode statusCode = request.CachedStatusCode;
                    DateTimeUtc timestamp = request.CachedTimestamp == DateTimeUtc.MinValue
                        ? DateTimeUtc.Now
                        : request.CachedTimestamp;
                    ServiceResult result = read(
                        context.SystemContext,
                        variable,
                        request.IndexRange,
                        request.DataEncoding,
                        ref value,
                        ref statusCode,
                        ref timestamp);
                    return new ValueTask<ValueReadResult>(ServiceResult.IsBad(result)
                        ? ValueReadResult.FromError(result)
                        : new ValueReadResult(value, statusCode, timestamp)
                        {
                            Result = result,
                            IndexRangeApplied = true
                        });
                },
                (context, variable, request) =>
                {
                    Variant value = request.Value;
                    StatusCode statusCode = request.StatusCode;
                    DateTimeUtc timestamp = request.SourceTimestamp;
                    ServiceResult result = write(
                        context.SystemContext,
                        variable,
                        request.IndexRange,
                        QualifiedName.Null,
                        ref value,
                        ref statusCode,
                        ref timestamp);
                    if (ServiceResult.IsBad(result))
                    {
                        return new ValueTask<AttributeWriteResult>(new AttributeWriteResult(result));
                    }
                    return new ValueTask<AttributeWriteResult>(new AttributeWriteResult(result)
                    {
                        ValueToStore = value,
                        StatusCodeToStore = statusCode,
                        TimestampToStore = timestamp
                    });
                })
            {
                SupportsIndexRangeWrites = true
            };
        }

        /// <summary>
        /// Sets the list of nodes which are updated when ClearChangeMasks is called.
        /// </summary>
        protected void SetUpdateList(IList<BaseInstanceState> updateList)
        {
            lock (m_lock)
            {
                m_updateList = null;

                if (updateList != null && updateList.Count > 0)
                {
                    m_updateList = new BaseInstanceState[updateList.Count];

                    for (int ii = 0; ii < m_updateList.Length; ii++)
                    {
                        m_updateList[ii] = updateList[ii];

                        // the copy copy is enforced by the value wrapper.

                        if (m_updateList[ii] is BaseVariableState variable)
                        {
                            variable.CopyPolicy = VariableCopyPolicy.Never;
                        }
                    }
                }
            }
        }

        private BaseInstanceState[]? m_updateList;

        /// <summary>
        /// The lock guarding the value.
        /// </summary>
        /// <remarks>
        /// Never handed out. It may be shared through the constructor - several generated
        /// structure variables projecting the same underlying buffer are constructed with
        /// one lock so that a read or write spanning them is atomic, and the server passes
        /// the lock that guards its diagnostics so server status and server diagnostics
        /// stay mutually exclusive - but sharing is the caller's decision, made once, with
        /// a lock the caller already owns.
        /// </remarks>
        private readonly Lock m_lock;
    }

    /// <summary>
    /// Used to receive notifications when the value attribute is read or written.
    /// </summary>
    public delegate void VariableValueEventHandler(
        ISystemContext context,
        BaseVariableValue variable,
        NodeState component);

    /// <summary>
    /// Specifies the policies to use when handling reads and write to value.
    /// </summary>
    [Flags]
    public enum VariableCopyPolicy
    {
        /// <summary>
        /// The value is never copied (only useful for value types that do not contain reference types).
        /// </summary>
        Never = 0x0,

        /// <summary>
        /// The value is copied when is read.
        /// </summary>
        CopyOnRead = 0x1,

        /// <summary>
        /// The value is copied before it is written.
        /// </summary>
        CopyOnWrite = 0x2,

        /// <summary>
        /// Data is copied when it is written and when it is read.
        /// </summary>
        Always = CopyOnWrite | CopyOnRead
    }

    /// <summary>
    /// Source-generated log messages for <see cref="BaseVariableState"/>.
    /// </summary>
    internal static partial class BaseVariableStateLog
    {
        [LoggerMessage(EventId = TypesEventIds.BaseVariableState + 0, Level = LogLevel.Error,
            Message = "Unexpected error exporting node")]
        public static partial void ExportNodeError(this ILogger logger, Exception exception);

        [LoggerMessage(EventId = TypesEventIds.BaseVariableState + 1, Level = LogLevel.Debug,
            Message = "Variable {NodeId} has a {SourceType} without a writer; the written value is stored. " +
                "Restrict the access level, override ValidateValueWrite or add middleware to make it read-only.")]
        public static partial void WriterlessSourceStoredWrite(this ILogger logger, NodeId nodeId, string sourceType);
    }
}
