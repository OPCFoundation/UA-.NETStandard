// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Buffers;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The server-side processing state of one operation of a bulk service
    /// request, such as one <see cref="ReadValueId"/> of a Read or one
    /// <see cref="WriteValue"/> of a Write.
    /// </summary>
    /// <remarks>
    /// The request elements are value types that hold only the fields sent
    /// on the wire. The server keeps the state that the node managers set
    /// while they process the request in an array of this type, with one
    /// element per operation at the index of the operation. A node manager
    /// skips the operations whose <see cref="Processed"/> flag is set and
    /// sets it for every operation that it processes. Access the elements
    /// through the array (<c>states[ii].Processed = true</c>) or by
    /// <see langword="ref"/>: a copy does not update the array.
    /// </remarks>
    public struct NodeOperationState
    {
        /// <summary>
        /// A handle assigned to the operation during processing, for example
        /// the <see cref="NodeHandle"/> the dispatcher resolved for the node.
        /// </summary>
        public object? Handle { get; set; }

        /// <summary>
        /// Whether a node manager has processed the operation (or the
        /// dispatcher rejected it during validation).
        /// </summary>
        public bool Processed { get; set; }

        /// <summary>
        /// The parsed form of the index range of the operation.
        /// </summary>
        public NumericRange ParsedIndexRange { get; set; }

        /// <summary>
        /// Creates the state of operations that no node manager has seen yet,
        /// with the parsed index range of each read operation, for callers
        /// that invoke a node manager directly.
        /// </summary>
        /// <param name="nodesToRead">The operations.</param>
        /// <returns>One state per operation.</returns>
        public static NodeOperationState[] Create(ArrayOf<ReadValueId> nodesToRead)
        {
            var states = new NodeOperationState[nodesToRead.Count];
            for (int ii = 0; ii < states.Length; ii++)
            {
                _ = ReadValueId.Validate(nodesToRead[ii], out NumericRange range);
                states[ii].ParsedIndexRange = range;
            }
            return states;
        }

        /// <summary>
        /// Creates the state of operations that no node manager has seen yet,
        /// with the parsed index range of each write operation, for callers
        /// that invoke a node manager directly.
        /// </summary>
        /// <param name="nodesToWrite">The operations.</param>
        /// <returns>One state per operation.</returns>
        public static NodeOperationState[] Create(ArrayOf<WriteValue> nodesToWrite)
        {
            var states = new NodeOperationState[nodesToWrite.Count];
            for (int ii = 0; ii < states.Length; ii++)
            {
                _ = WriteValue.Validate(nodesToWrite[ii], out NumericRange range);
                states[ii].ParsedIndexRange = range;
            }
            return states;
        }

        /// <summary>
        /// Rents a cleared state array of at least <paramref name="count"/>
        /// elements from <see cref="ArrayPool{T}.Shared"/>. Return it with
        /// <see cref="Return"/>.
        /// </summary>
        /// <param name="count">The number of operations.</param>
        internal static NodeOperationState[] Rent(int count)
        {
            if (count == 0)
            {
                return [];
            }
            NodeOperationState[] states = ArrayPool<NodeOperationState>.Shared.Rent(count);
            Array.Clear(states, 0, count);
            return states;
        }

        /// <summary>
        /// Clears the handles of a rented state array and returns it to
        /// <see cref="ArrayPool{T}.Shared"/>.
        /// </summary>
        /// <param name="states">The array from <see cref="Rent"/>.</param>
        /// <param name="count">The number of operations it was rented for.</param>
        internal static void Return(NodeOperationState[] states, int count)
        {
            if (states.Length == 0)
            {
                return;
            }
            // drop the handles so that the pool does not keep nodes alive.
            Array.Clear(states, 0, Math.Min(count, states.Length));
            ArrayPool<NodeOperationState>.Shared.Return(states);
        }
    }
}
