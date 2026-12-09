// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua
{
    /// <summary>
    /// The description of a value to write.
    /// </summary>
    /// <remarks>
    /// <see cref="WriteValue"/> is a value type: it holds only the fields
    /// sent on the wire. A server node manager gets the per-operation state
    /// from the operation it is handed: <c>Opc.Ua.Server.WriteOperation.Handle</c>
    /// for the node handle and <c>Opc.Ua.Server.WriteOperation.IndexRange</c> for
    /// the parsed index range. Pass it by
    /// <see langword="in"/> or <see langword="ref"/> on hot paths: it
    /// carries a <see cref="DataValue"/>.
    /// </remarks>
    public partial struct WriteValue
    {
        /// <summary>
        /// Validates a write value parameter.
        /// </summary>
        /// <param name="value">The value to validate.</param>
        /// <returns><c>null</c> if the value is valid, otherwise the error.</returns>
        public static ServiceResult? Validate(in WriteValue value)
        {
            return Validate(value, out _);
        }

        /// <summary>
        /// Validates a write value parameter and parses its index range.
        /// </summary>
        /// <param name="value">The value to validate.</param>
        /// <param name="parsedIndexRange">The parsed index range, or the
        /// empty range when none is specified or the value is invalid.</param>
        /// <returns><c>null</c> if the value is valid, otherwise the error.</returns>
        public static ServiceResult? Validate(
            in WriteValue value,
            out NumericRange parsedIndexRange)
        {
            parsedIndexRange = default;

            // null node ids are always invalid. A default (missing) element
            // has a null node id too.
            if (value.NodeId.IsNull)
            {
                return StatusCodes.BadNodeIdInvalid;
            }

            // must be a legitimate attribute value.
            if (!Attributes.IsValid(value.AttributeId))
            {
                return StatusCodes.BadAttributeIdInvalid;
            }

            // parse the index range if specified.
            string? indexRange = value.IndexRange;
            if (!string.IsNullOrEmpty(indexRange))
            {
                ServiceResult result = NumericRange.Validate(
                    indexRange!,
                    out NumericRange range);
                if (ServiceResult.IsBad(result))
                {
                    return result;
                }
                parsedIndexRange = range;
            }

            // passed basic validation.
            return null;
        }
    }
}
