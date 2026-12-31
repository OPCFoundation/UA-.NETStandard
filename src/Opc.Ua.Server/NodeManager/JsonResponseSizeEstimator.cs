// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Computes cheap lower bounds of the JSON encoded size of service results for the
    /// response byte budget of a request that is not binary encoded
    /// (<see cref="ResponseSizeEstimator"/>).
    /// </summary>
    /// <remarks>
    /// The bounds are those of the CompactEncoding, the smallest encoding of a response:
    /// it leaves out fields with a default value, so only fields that are present are
    /// counted, with their names. The VerboseEncoding and the XML encoding, whose element
    /// names are longer, are larger. A number counts one digit, a string one byte per
    /// UTF-16 code unit.
    /// </remarks>
    internal static class JsonResponseSizeEstimator
    {
        /// <summary>
        /// The smallest reference a Browse returns: an object with its NodeId.
        /// </summary>
        public const int MinReferenceDescriptionSize = kObject + 6 + kMember + kNodeId;

        /// <summary>
        /// A response without results: an object.
        /// </summary>
        public const int ResponseFramingSize = kObject;

        /// <summary>
        /// The smallest method call result: an object without members.
        /// </summary>
        public const int MinCallMethodResultSize = kObject;

        /// <summary>
        /// An upper bound of the size of a HistoryRead response without its results: the
        /// envelope, the ResponseHeader without diagnostics and the names of the results
        /// and diagnostic infos arrays.
        /// </summary>
        public const int HistoryReadResponseFramingSize = 512;

        /// <summary>
        /// An upper bound of the size of one HistoryRead result without its values: the
        /// StatusCode with its symbol, a continuation point and the history data object.
        /// </summary>
        public const int HistoryReadResultFramingSize = 208;

        /// <summary>
        /// The bytes a modified history page adds to the framing of its result.
        /// </summary>
        public const int HistoryModifiedDataFramingSize = 24;

        /// <summary>
        /// An empty diagnostic info of a result, with its separator.
        /// </summary>
        public const int EmptyDiagnosticInfoSize = kNull + 1;

        /// <summary>
        /// The bytes a history continuation point (a base64 encoded Guid) adds to a result
        /// over a <c>null</c> continuation point.
        /// </summary>
        public const int HistoryContinuationPointSize = kString + 24 - kNull;

        /// <summary>
        /// The smallest history value that a page is limited by: an object with the UaType and
        /// a Value of one digit, and its separator. A read can leave out both timestamps.
        /// It is not a lower bound: a value without content is smaller. The limit only
        /// shortens a page of such values; a smaller minimum would have the provider read many
        /// more values of every usual page than the response holds.
        /// </summary>
        public const int MinHistoryDataValueSize = kObject + 6 + kMember + 1 + 1 + 5 + kMember + 1 + 1;

        /// <summary>
        /// A lower bound of the size of a reference description.
        /// </summary>
        public static long Estimate(ReferenceDescription? reference)
        {
            if (reference == null)
            {
                return kNull;
            }
            long size = kObject;
            if (!reference.ReferenceTypeId.IsNull)
            {
                size += 15 + kMember + kNodeId;
            }
            if (reference.IsForward)
            {
                size += 9 + kMember + kTrue;
            }
            if (!reference.NodeId.IsNull)
            {
                size += 6 + kMember + kNodeId;
            }
            string? name = reference.BrowseName.Name;
            if (!string.IsNullOrEmpty(name))
            {
                size += 10 + kMember + kString + name!.Length;
            }
            string? text = reference.DisplayName.Text;
            if (!string.IsNullOrEmpty(text))
            {
                // an object with a Text member.
                size += 11 + kMember + kObject + 4 + kMember + kString + text!.Length;
            }
            if (reference.NodeClass != NodeClass.Unspecified)
            {
                size += 9 + kMember + 1;
            }
            if (!reference.TypeDefinition.IsNull)
            {
                size += 14 + kMember + kNodeId;
            }
            return size;
        }

        /// <summary>
        /// A lower bound of the size of a browse result with the references.
        /// </summary>
        public static long Estimate(ArrayOf<ReferenceDescription> references)
        {
            if (references.Count == 0)
            {
                return kObject;
            }
            long size = kObject + 10 + kMember + GetArrayFraming(references.Count);
            for (int ii = 0; ii < references.Count; ii++)
            {
                size += Estimate(references[ii]);
            }
            return size;
        }

        /// <summary>
        /// A lower bound of the size of a method call result with the outputs.
        /// </summary>
        public static long Estimate(ArrayOf<Variant> outputs)
        {
            if (outputs.Count == 0)
            {
                return kObject;
            }
            long size = kObject + 15 + kMember + GetArrayFraming(outputs.Count);
            for (int ii = 0; ii < outputs.Count; ii++)
            {
                size += Estimate(outputs[ii]);
            }
            return size;
        }

        /// <summary>
        /// A lower bound of the size of a data value.
        /// </summary>
        public static long Estimate(in DataValue value)
        {
            long size = EstimateValue(value);
            if (value.IsNull)
            {
                return size;
            }
            if (value.StatusCodeValue != 0)
            {
                // an object with a Code member.
                size += 6 + kMember + kObject + 4 + kMember + 1;
            }
            if (value.SourceTimestamp != DateTimeUtc.MinValue)
            {
                size += kTimestampMember;
            }
            if (value.ServerTimestamp != DateTimeUtc.MinValue)
            {
                size += kTimestampMember;
            }
            return size;
        }

        /// <summary>
        /// A lower bound of the size of a data value that counts its value only.
        /// </summary>
        public static long EstimateValue(in DataValue value)
        {
            if (value.IsNull)
            {
                return kNull;
            }
            Variant wrappedValue = value.WrappedValue;
            return IsUntyped(wrappedValue) ? kObject : Estimate(wrappedValue);
        }

        /// <summary>
        /// A lower bound of the size of a variant. Values whose size is not cheap to
        /// compute count with their type only.
        /// </summary>
        public static long Estimate(in Variant value)
        {
            if (IsUntyped(value))
            {
                return kNull;
            }
            TypeInfo typeInfo = value.TypeInfo;
            // the array of a matrix counts without its elements.
            long content = typeInfo.ValueRank < 0
                ? EstimateScalar(value, typeInfo.BuiltInType)
                : typeInfo.ValueRank == ValueRanks.OneDimension
                    ? EstimateArray(value, typeInfo.BuiltInType)
                    : GetArrayFraming(0);
            // an object with the UaType and, unless it is null, the Value.
            const long typeOnly = kObject + 6 + kMember + 1;
            return content == 0 ? typeOnly : typeOnly + 1 + 5 + kMember + content;
        }

        private static bool IsUntyped(in Variant value)
        {
            return value.IsNull || value.TypeInfo.IsUnknown || value.TypeInfo.BuiltInType == BuiltInType.Null;
        }

        /// <summary>
        /// The size of a scalar, or zero for a value that may be left out.
        /// </summary>
        private static long EstimateScalar(in Variant value, BuiltInType builtInType)
        {
            switch (builtInType)
            {
                case BuiltInType.Boolean:
                    return kTrue;
                case BuiltInType.SByte:
                case BuiltInType.Byte:
                case BuiltInType.Int16:
                case BuiltInType.UInt16:
                case BuiltInType.Int32:
                case BuiltInType.UInt32:
                case BuiltInType.Float:
                case BuiltInType.Double:
                case BuiltInType.Enumeration:
                    return 1;
                case BuiltInType.Int64:
                case BuiltInType.UInt64:
                    return kString + 1;
                case BuiltInType.StatusCode:
                    return kObject;
                case BuiltInType.DateTime:
                    return value.ValueIsDefaultOrNull ? 0 : kDateTime;
                case BuiltInType.Guid:
                    return value.ValueIsDefaultOrNull ? 0 : kString + 36;
                case BuiltInType.String:
                    return value.TryGetValue(out string text) && !string.IsNullOrEmpty(text)
                        ? kString + text.Length
                        : 0;
                case BuiltInType.ByteString:
                    return value.TryGetValue(out ByteString bytes) && bytes.Length > 0
                        ? GetBase64Size(bytes.Length)
                        : 0;
                case BuiltInType.NodeId:
                    return value.TryGetValue(out NodeId nodeId) && !nodeId.IsNull ? EstimateNodeId(nodeId) : 0;
                case BuiltInType.ExpandedNodeId:
                    return value.TryGetValue(out ExpandedNodeId expandedNodeId) && !expandedNodeId.IsNull
                        ? EstimateNodeId(expandedNodeId.InnerNodeId)
                        : 0;
                default:
                    return 0;
            }
        }

        /// <summary>
        /// A lower bound of the size of a NodeId that is not null, without its namespace.
        /// </summary>
        private static long EstimateNodeId(in NodeId nodeId)
        {
            // "s=" and the identifier.
            return nodeId.TryGetValue(out string identifier) && identifier != null
                ? Math.Max(kNodeId, kString + 2L + identifier.Length)
                : kNodeId;
        }

        private static long EstimateArray(in Variant value, BuiltInType builtInType)
        {
            switch (builtInType)
            {
                case BuiltInType.Boolean:
                    return value.TryGetValue(out ArrayOf<bool> booleans)
                        ? GetArraySize(booleans.Count, kTrue) : kObject;
                case BuiltInType.SByte:
                    return value.TryGetValue(out ArrayOf<sbyte> sbytes) ? GetArraySize(sbytes.Count, 1) : kObject;
                case BuiltInType.Byte:
                    return value.TryGetValue(out ArrayOf<byte> bytes) ? GetArraySize(bytes.Count, 1) : kObject;
                case BuiltInType.Int16:
                    return value.TryGetValue(out ArrayOf<short> shorts) ? GetArraySize(shorts.Count, 1) : kObject;
                case BuiltInType.UInt16:
                    return value.TryGetValue(out ArrayOf<ushort> ushorts) ? GetArraySize(ushorts.Count, 1) : kObject;
                case BuiltInType.Int32:
                    return value.TryGetValue(out ArrayOf<int> ints) ? GetArraySize(ints.Count, 1) : kObject;
                case BuiltInType.UInt32:
                    return value.TryGetValue(out ArrayOf<uint> uints) ? GetArraySize(uints.Count, 1) : kObject;
                case BuiltInType.Float:
                    return value.TryGetValue(out ArrayOf<float> floats) ? GetArraySize(floats.Count, 1) : kObject;
                case BuiltInType.Double:
                    return value.TryGetValue(out ArrayOf<double> doubles) ? GetArraySize(doubles.Count, 1) : kObject;
                case BuiltInType.Int64:
                    return value.TryGetValue(out ArrayOf<long> longs)
                        ? GetArraySize(longs.Count, kString + 1) : kObject;
                case BuiltInType.UInt64:
                    return value.TryGetValue(out ArrayOf<ulong> ulongs)
                        ? GetArraySize(ulongs.Count, kString + 1) : kObject;
                case BuiltInType.DateTime:
                    return value.TryGetValue(out ArrayOf<DateTimeUtc> dates)
                        ? GetArraySize(dates.Count, kDateTime) : kObject;
                case BuiltInType.StatusCode:
                    return value.TryGetValue(out ArrayOf<StatusCode> codes)
                        ? GetArraySize(codes.Count, kObject) : kObject;
                case BuiltInType.Guid:
                    // an empty Guid is null.
                    return value.TryGetValue(out ArrayOf<Uuid> guids) ? GetArraySize(guids.Count, kNull) : kObject;
                case BuiltInType.NodeId:
                    if (value.TryGetValue(out ArrayOf<NodeId> nodeIds))
                    {
                        long size = GetArrayFraming(nodeIds.Count);
                        for (int ii = 0; ii < nodeIds.Count; ii++)
                        {
                            size += nodeIds[ii].IsNull ? kNull : EstimateNodeId(nodeIds[ii]);
                        }
                        return size;
                    }
                    return kObject;
                case BuiltInType.Variant:
                    return value.TryGetValue(out ArrayOf<Variant> variants)
                        ? GetArraySize(variants.Count, kNull) : kObject;
                case BuiltInType.String:
                    if (value.TryGetValue(out ArrayOf<string> strings))
                    {
                        long size = GetArrayFraming(strings.Count);
                        for (int ii = 0; ii < strings.Count; ii++)
                        {
                            string? text = strings[ii];
                            size += text == null ? kNull : kString + text.Length;
                        }
                        return size;
                    }
                    return kObject;
                case BuiltInType.ByteString:
                    if (value.TryGetValue(out ArrayOf<ByteString> byteStrings))
                    {
                        long size = GetArrayFraming(byteStrings.Count);
                        for (int ii = 0; ii < byteStrings.Count; ii++)
                        {
                            size += GetBase64Size(byteStrings[ii].Length);
                        }
                        return size;
                    }
                    return kObject;
                default:
                    return kObject;
            }
        }

        private static long GetArraySize(int count, int elementSize)
        {
            return GetArrayFraming(count) + ((long)count * elementSize);
        }

        /// <summary>
        /// The brackets and separators of an array.
        /// </summary>
        private static long GetArrayFraming(int count)
        {
            return count <= 1 ? 2 : 2L + count - 1;
        }

        private static long GetBase64Size(int length)
        {
            return kString + (4 * (((long)length + 2) / 3));
        }

        /// <summary>
        /// The braces of an object, or the brackets of an empty array.
        /// </summary>
        private const int kObject = 2;

        /// <summary>
        /// The quotes and the colon of a member name. The separators of members are not counted.
        /// </summary>
        private const int kMember = 3;

        /// <summary>
        /// The quotes of a string.
        /// </summary>
        private const int kString = 2;
        private const int kNull = 4;
        private const int kTrue = 4;

        /// <summary>
        /// The smallest NodeId that is not null: "i=1".
        /// </summary>
        private const int kNodeId = kString + 3;

        /// <summary>
        /// A timestamp without fractions of a second.
        /// </summary>
        private const int kDateTime = kString + 20;

        /// <summary>
        /// A SourceTimestamp or ServerTimestamp member.
        /// </summary>
        private const int kTimestampMember = 15 + kMember + kDateTime;
    }
}
