// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Opc.Ua.AutoID.Tests
{
    /// <summary>
    /// Calls the delegates of a variable's <see cref="CallbackValueSource"/> directly,
    /// bypassing the variable's access and type checks.
    /// </summary>
    internal static class ValueSourceCalls
    {
        /// <summary>
        /// Runs the read delegate of the variable's callback source.
        /// </summary>
        public static ValueTask<ValueReadResult> InvokeReadAsync(
            this BaseVariableState variable,
            ISystemContext context,
            BaseVariableState node,
            NumericRange indexRange,
            QualifiedName dataEncoding,
            CancellationToken cancellationToken)
        {
            ValueReadCallback read = (variable.ValueSource as CallbackValueSource)?.Read ??
                throw new AssertionException($"{variable.BrowseName} has no read callback.");
            return read(
                new NodeCallbackContext(context, cancellationToken),
                node,
                new ValueReadRequest(
                    indexRange,
                    dataEncoding,
                    node.WrappedValue,
                    node.StatusCode,
                    node.Timestamp));
        }

        /// <summary>
        /// Runs the write delegate of the variable's callback source.
        /// </summary>
        public static ValueTask<AttributeWriteResult> InvokeWriteAsync(
            this BaseVariableState variable,
            ISystemContext context,
            BaseVariableState node,
            NumericRange indexRange,
            Variant value,
            CancellationToken cancellationToken)
        {
            ValueWriteCallback write = (variable.ValueSource as CallbackValueSource)?.Write ??
                throw new AssertionException($"{variable.BrowseName} has no write callback.");
            return write(
                new NodeCallbackContext(context, cancellationToken),
                node,
                new ValueWriteRequest(value, indexRange, StatusCodes.Good, DateTimeUtc.MinValue));
        }

        /// <summary>
        /// Whether the variable reads through a callback.
        /// </summary>
        public static bool HasReadCallback(this BaseVariableState variable)
        {
            return variable.ValueSource is CallbackValueSource { Read: not null };
        }

        /// <summary>
        /// Whether the variable writes through a callback.
        /// </summary>
        public static bool HasWriteCallback(this BaseVariableState variable)
        {
            return variable.ValueSource is CallbackValueSource { Write: not null };
        }
    }
}
