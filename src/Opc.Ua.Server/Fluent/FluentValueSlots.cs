// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.Server.Fluent
{
    /// <summary>
    /// Assigns the value source of a variable and the call handler of a method for
    /// the fluent builders. Each node has one value source and one call handler: a
    /// read and a write callback combine into one callback source, and anything that
    /// would replace an assigned source or handler is rejected.
    /// </summary>
    internal static class FluentValueSlots
    {
        /// <summary>
        /// Adapts a synchronous read handler.
        /// </summary>
        public static ValueReadCallback ToCallback(ValueReadHandler handler)
        {
            if (handler == null)
            {
                throw new ArgumentNullException(nameof(handler));
            }
            return CallbackValueSource.FromHandlers(handler).Read!;
        }

        /// <summary>
        /// Adapts a synchronous write handler.
        /// </summary>
        public static ValueWriteCallback ToCallback(ValueWriteHandler handler)
        {
            if (handler == null)
            {
                throw new ArgumentNullException(nameof(handler));
            }
            return CallbackValueSource.FromHandlers(null, handler).Write!;
        }

        /// <summary>
        /// Adds a read or a write callback to the value source of a variable.
        /// </summary>
        /// <param name="node">The node, which must be a variable.</param>
        /// <param name="read">The read callback, or null.</param>
        /// <param name="write">The write callback, or null.</param>
        /// <exception cref="ServiceResultException">
        /// The node is not a variable, or its source already reads or writes.
        /// </exception>
        public static void AddCallback(NodeState node, ValueReadCallback? read, ValueWriteCallback? write)
        {
            BaseVariableState variable = RequireVariable(node, read != null ? "OnRead" : "OnWrite");
            switch (variable.ValueSource)
            {
                case StoredValueSource:
                    variable.ValueSource = new CallbackValueSource(read, write);
                    return;
                case CallbackValueSource callback when
                    (read == null || callback.Read == null) &&
                    (write == null || callback.Write == null):
                    variable.ValueSource = new CallbackValueSource(read ?? callback.Read, write ?? callback.Write)
                    {
                        SupportsIndexRangeWrites = callback.SupportsIndexRangeWrites
                    };
                    return;
                default:
                    throw Occupied(node, read != null ? "OnRead" : "OnWrite");
            }
        }

        /// <summary>
        /// Assigns the value source of a variable that still stores its value.
        /// </summary>
        /// <exception cref="ServiceResultException">
        /// The node is not a variable, or it already has a source.
        /// </exception>
        public static void SetSource(NodeState node, VariableValueSource source)
        {
            if (source == null)
            {
                throw new ArgumentNullException(nameof(source));
            }
            BaseVariableState variable = RequireVariable(node, "WithValueSource");
            if (variable.ValueSource is not StoredValueSource)
            {
                throw Occupied(node, "value source");
            }
            variable.ValueSource = source;
        }

        /// <summary>
        /// Assigns the call handler of a method.
        /// </summary>
        /// <exception cref="ServiceResultException">
        /// The node is not a method, or it already has a handler.
        /// </exception>
        public static void SetCall(NodeState node, MethodCallHandler handler)
        {
            if (handler == null)
            {
                throw new ArgumentNullException(nameof(handler));
            }
            if (node is not MethodState method)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadInvalidArgument,
                    "Cannot wire OnCall on '{0}' (not a MethodState).",
                    node.BrowseName);
            }
            // A built-in binding (condition methods, program state machine causes) is a
            // default that an application handler replaces.
            if (!method.CanBindDefaultOnCall && !ProgramStateMachineState.IsDefaultCauseBinding(method.OnCall))
            {
                throw Occupied(node, "OnCall");
            }
            method.OnCall = handler;
        }

        private static BaseVariableState RequireVariable(NodeState node, string what)
        {
            if (node is not BaseVariableState variable)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadInvalidArgument,
                    "Cannot wire {0} on '{1}' (not a BaseVariableState).",
                    what,
                    node.BrowseName);
            }
            return variable;
        }

        private static ServiceResultException Occupied(NodeState node, string what)
        {
            return ServiceResultException.Create(
                StatusCodes.BadConfigurationError,
                "Node '{0}' (id '{1}') already has a {2} handler assigned.",
                node.BrowseName,
                node.NodeId,
                what);
        }
    }
}
