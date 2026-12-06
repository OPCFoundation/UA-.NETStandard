// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua
{
    /// <summary>
    /// The description of a value to read.
    /// </summary>
    /// <remarks>
    /// <see cref="ReadValueId"/> is a value type: it holds only the fields
    /// sent on the wire. A server keeps the per-operation processing state
    /// (node handle, processed flag, parsed index range) in a separate array
    /// (see <c>Opc.Ua.Server.NodeOperationState</c>).
    /// </remarks>
    public partial struct ReadValueId
    {
        /// <summary>
        /// Validates a read value id parameter.
        /// </summary>
        /// <param name="valueId">The value to validate.</param>
        /// <returns><c>null</c> if the value is valid, otherwise the error.</returns>
        public static ServiceResult? Validate(in ReadValueId valueId)
        {
            return Validate(valueId, out _);
        }

        /// <summary>
        /// Validates a read value id parameter and parses its index range.
        /// </summary>
        /// <param name="valueId">The value to validate.</param>
        /// <param name="parsedIndexRange">The parsed index range, or the
        /// empty range when none is specified or the value is invalid.</param>
        /// <returns><c>null</c> if the value is valid, otherwise the error.</returns>
        public static ServiceResult? Validate(
            in ReadValueId valueId,
            out NumericRange parsedIndexRange)
        {
            parsedIndexRange = default;

            // null node ids are always invalid. A default (missing) element
            // has a null node id too.
            if (valueId.NodeId.IsNull)
            {
                return StatusCodes.BadNodeIdInvalid;
            }

            // must be a legitimate attribute value.
            if (!Attributes.IsValid(valueId.AttributeId))
            {
                return StatusCodes.BadAttributeIdInvalid;
            }

            // data encoding and index range is only valid for value attributes.
            if (valueId.AttributeId != Attributes.Value)
            {
                if (!string.IsNullOrEmpty(valueId.IndexRange))
                {
                    return StatusCodes.BadIndexRangeNoData;
                }

                if (!valueId.DataEncoding.IsNull)
                {
                    return StatusCodes.BadDataEncodingInvalid;
                }
            }

            // parse the index range if specified.
            string? indexRange = valueId.IndexRange;
            if (!string.IsNullOrEmpty(indexRange))
            {
                try
                {
                    parsedIndexRange = NumericRange.Parse(indexRange!);
                }
                catch (Exception e)
                {
                    parsedIndexRange = default;
                    return ServiceResult.Create(e, StatusCodes.BadIndexRangeInvalid, string.Empty);
                }
            }

            // passed basic validation.
            return null;
        }
    }
}
