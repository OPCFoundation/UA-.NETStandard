// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using Opc.Ua.Types;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Rejects a write of an AnalogItem value outside its InstrumentRange with
    /// <see cref="StatusCodes.BadOutOfRange"/> (OPC 10000-8 5.3.2.2). Every
    /// <see cref="AsyncCustomNodeManager"/> runs it on the writes of its nodes.
    /// </summary>
    /// <remarks>
    /// A value that cannot be converted to <see cref="double"/> is not checked.
    /// </remarks>
    public sealed class InstrumentRangeMiddleware : AttributeMiddleware
    {
        private InstrumentRangeMiddleware()
        {
        }

        /// <summary>
        /// The middleware.
        /// </summary>
        public static InstrumentRangeMiddleware Instance { get; } = new();

        /// <inheritdoc/>
        public override ServiceResult? OnWriting(in AttributeAccess access, ref DataValue value)
        {
            if (access.AttributeId != Attributes.Value ||
                access.Node is not AnalogItemState analogItem ||
                analogItem.InstrumentRange is not { } instrumentRange)
            {
                return null;
            }

            try
            {
                double high = instrumentRange.Value.High;
                double low = instrumentRange.Value.Low;
                Variant doubleVariant = value.WrappedValue.ConvertTo(BuiltInType.Double);
                if (doubleVariant.TypeInfo.IsArray)
                {
                    foreach (double newValue in doubleVariant.GetDoubleArray())
                    {
                        if (newValue > high || newValue < low)
                        {
                            return StatusCodes.BadOutOfRange;
                        }
                    }
                }
                // a null value has nothing to check (GetDouble would yield 0.0).
                else if (!doubleVariant.IsNull)
                {
                    double newValue = doubleVariant.GetDouble();
                    if (newValue > high || newValue < low)
                    {
                        return StatusCodes.BadOutOfRange;
                    }
                }
            }
            catch (Exception)
            {
                // skip the InstrumentRange check if the transformation isn't possible.
            }
            return null;
        }
    }
}
