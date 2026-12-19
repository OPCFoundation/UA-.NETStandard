// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Opc.Ua.Server.Fluent;

namespace Opc.Ua
{
    /// <summary>
    /// Migration shims for the value callback fields of
    /// <see cref="BaseVariableState"/> that 2.1 replaced with
    /// <see cref="BaseVariableState.ValueSource"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each slot is a property that keeps the 2.0.3 field name and delegate
    /// shape; the delegate types are the ones 2.1 keeps in
    /// <see cref="Opc.Ua.Server.Fluent"/>. Assigning a slot installs one
    /// <see cref="CallbackValueSource"/> built from all slots set on the
    /// variable. As in 2.0.3, the asynchronous slots take precedence over the
    /// synchronous ones, and a full slot over a simple one:
    /// <c>OnReadValueAsync</c>, <c>OnSimpleReadValueAsync</c>,
    /// <c>OnReadValue</c>, <c>OnSimpleReadValue</c> for reads and the same
    /// order for writes. Clearing every slot restores
    /// <see cref="VariableValueSource.Stored"/>.
    /// </para>
    /// <para>
    /// The slots remember what they installed. Assigning
    /// <see cref="BaseVariableState.ValueSource"/> directly, or binding it
    /// with <c>OnRead</c> / <c>OnWrite</c>, discards them: the getters then
    /// return <see langword="null"/> and the next slot assignment starts from
    /// an empty set.
    /// </para>
    /// </remarks>
    public static class BaseVariableStateShims
    {
        private const string kReadSlot = MigrationShim.Removed +
            "A variable has one value source in 2.1. Use variable.OnRead(handler), or assign " +
            "ValueSource = VariableValueSource.Callback(read, write) or a CallbackValueSource." +
            MigrationShim.NodeStateGuide;

        private const string kWriteSlot = MigrationShim.Removed +
            "A variable has one value source in 2.1. Use variable.OnWrite(handler), or assign " +
            "ValueSource = VariableValueSource.Callback(read, write) or a CallbackValueSource." +
            MigrationShim.NodeStateGuide;

        extension(BaseVariableState variable)
        {
            /// <summary>
            /// Reads the value: the handler receives the stored value and may
            /// replace it.
            /// </summary>
            [Obsolete(kReadSlot)]
            public NodeValueSimpleEventHandler? OnSimpleReadValue
            {
                get => Current(variable)?.SimpleRead;
                set => Update(variable, slots => slots.SimpleRead = value);
            }

            /// <summary>
            /// Writes the value: the handler receives the written value and
            /// may replace it before it is stored. Index range writes are
            /// rejected.
            /// </summary>
            [Obsolete(kWriteSlot)]
            public NodeValueSimpleEventHandler? OnSimpleWriteValue
            {
                get => Current(variable)?.SimpleWrite;
                set => Update(variable, slots => slots.SimpleWrite = value);
            }

            /// <summary>
            /// Reads the value with its status code and source timestamp; the
            /// handler applies the index range and the data encoding.
            /// </summary>
            [Obsolete(kReadSlot)]
            public NodeValueEventHandler? OnReadValue
            {
                get => Current(variable)?.Read;
                set => Update(variable, slots => slots.Read = value);
            }

            /// <summary>
            /// Writes the value with its status code and source timestamp,
            /// including the elements of an index range write.
            /// </summary>
            [Obsolete(kWriteSlot)]
            public NodeValueEventHandler? OnWriteValue
            {
                get => Current(variable)?.Write;
                set => Update(variable, slots => slots.Write = value);
            }

            /// <summary>
            /// Reads the value asynchronously with its status code and source
            /// timestamp; the handler applies the index range and the data
            /// encoding.
            /// </summary>
            [Obsolete(kReadSlot)]
            public NodeValueEventHandlerAsync? OnReadValueAsync
            {
                get => Current(variable)?.ReadAsync;
                set => Update(variable, slots => slots.ReadAsync = value);
            }

            /// <summary>
            /// Reads the value asynchronously.
            /// </summary>
            [Obsolete(kReadSlot)]
            public NodeValueSimpleEventHandlerAsync? OnSimpleReadValueAsync
            {
                get => Current(variable)?.SimpleReadAsync;
                set => Update(variable, slots => slots.SimpleReadAsync = value);
            }

            /// <summary>
            /// Writes the value asynchronously, including the elements of an
            /// index range write.
            /// </summary>
            [Obsolete(kWriteSlot)]
            public NodeValueWriteEventHandlerAsync? OnWriteValueAsync
            {
                get => Current(variable)?.WriteAsync;
                set => Update(variable, slots => slots.WriteAsync = value);
            }

            /// <summary>
            /// Writes the value asynchronously. Index range writes are
            /// rejected.
            /// </summary>
            [Obsolete(kWriteSlot)]
            public NodeValueSimpleWriteEventHandlerAsync? OnSimpleWriteValueAsync
            {
                get => Current(variable)?.SimpleWriteAsync;
                set => Update(variable, slots => slots.SimpleWriteAsync = value);
            }
        }

        private static Slots? Current(BaseVariableState variable)
        {
            if (variable == null)
            {
                throw new ArgumentNullException(nameof(variable));
            }
            if (!s_slots.TryGetValue(variable, out Slots? slots))
            {
                return null;
            }
            lock (slots)
            {
                return slots.Installed != null && ReferenceEquals(slots.Installed, variable.ValueSource)
                    ? slots
                    : null;
            }
        }

        private static void Update(BaseVariableState variable, Action<Slots> assign)
        {
            if (variable == null)
            {
                throw new ArgumentNullException(nameof(variable));
            }
            Slots slots = s_slots.GetValue(variable, _ => new Slots());
            lock (slots)
            {
                if (slots.Installed == null || !ReferenceEquals(slots.Installed, variable.ValueSource))
                {
                    // ValueSource was replaced through the 2.1 API: start over.
                    slots.Clear();
                }
                assign(slots);

                ValueReadCallback? read = slots.ReadCallback();
                ValueWriteCallback? write = slots.WriteCallback(out bool indexRangeWrites);
                if (read == null && write == null)
                {
                    slots.Installed = null;
                    variable.ValueSource = VariableValueSource.Stored;
                    return;
                }
                var source = new CallbackValueSource(read, write)
                {
                    SupportsIndexRangeWrites = indexRangeWrites
                };
                slots.Installed = source;
                variable.ValueSource = source;
            }
        }

        private static readonly ConditionalWeakTable<BaseVariableState, Slots> s_slots = new();

        /// <summary>
        /// The 2.0.3 slots of one variable and the source built from them.
        /// </summary>
        private sealed class Slots
        {
            public NodeValueSimpleEventHandler? SimpleRead;
            public NodeValueSimpleEventHandler? SimpleWrite;
            public NodeValueEventHandler? Read;
            public NodeValueEventHandler? Write;
            public NodeValueEventHandlerAsync? ReadAsync;
            public NodeValueSimpleEventHandlerAsync? SimpleReadAsync;
            public NodeValueWriteEventHandlerAsync? WriteAsync;
            public NodeValueSimpleWriteEventHandlerAsync? SimpleWriteAsync;
            public CallbackValueSource? Installed;

            public void Clear()
            {
                SimpleRead = null;
                SimpleWrite = null;
                Read = null;
                Write = null;
                ReadAsync = null;
                SimpleReadAsync = null;
                WriteAsync = null;
                SimpleWriteAsync = null;
                Installed = null;
            }

            public ValueReadCallback? ReadCallback()
            {
                if (ReadAsync != null)
                {
                    return ValueSlotAdapters.Read(ReadAsync);
                }
                if (SimpleReadAsync != null)
                {
                    return ValueSlotAdapters.Read(SimpleReadAsync);
                }
                if (Read != null)
                {
                    return ValueSlotAdapters.Read(Read);
                }
                if (SimpleRead != null)
                {
                    return ValueSlotAdapters.Read(SimpleRead);
                }
                return null;
            }

            public ValueWriteCallback? WriteCallback(out bool indexRangeWrites)
            {
                indexRangeWrites = false;
                if (WriteAsync != null)
                {
                    indexRangeWrites = true;
                    return ValueSlotAdapters.Write(WriteAsync);
                }
                if (SimpleWriteAsync != null)
                {
                    return ValueSlotAdapters.Write(SimpleWriteAsync);
                }
                if (Write != null)
                {
                    indexRangeWrites = true;
                    return ValueSlotAdapters.Write(Write);
                }
                if (SimpleWrite != null)
                {
                    return ValueSlotAdapters.Write(SimpleWrite);
                }
                return null;
            }
        }
    }

    /// <summary>
    /// Adapts the 2.0.3 value delegates to the 2.1 value source callbacks,
    /// the same way the 2.1 fluent builder does.
    /// </summary>
    internal static class ValueSlotAdapters
    {
        public static ValueReadCallback Read(NodeValueSimpleEventHandler handler)
        {
            return CallbackValueSource.FromHandlers(
                (NodeCallbackContext context, BaseVariableState node, ref Variant value) =>
                    handler(context.SystemContext, node, ref value)).Read!;
        }

        public static ValueWriteCallback Write(NodeValueSimpleEventHandler handler)
        {
            return CallbackValueSource.FromHandlers(
                null,
                (NodeCallbackContext context, BaseVariableState node, ref Variant value) =>
                    handler(context.SystemContext, node, ref value)).Write!;
        }

        public static ValueReadCallback Read(NodeValueEventHandler handler)
        {
            return (context, node, request) =>
            {
                Variant value = request.CachedValue;
                StatusCode statusCode = request.CachedStatusCode;
                DateTimeUtc timestamp = request.CachedTimestamp == DateTimeUtc.MinValue
                    ? DateTimeUtc.Now
                    : request.CachedTimestamp;
                ServiceResult result = handler(
                    context.SystemContext,
                    node,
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
            };
        }

        public static ValueWriteCallback Write(NodeValueEventHandler handler)
        {
            return (context, node, request) =>
            {
                Variant value = request.Value;
                StatusCode statusCode = request.StatusCode;
                DateTimeUtc timestamp = request.SourceTimestamp;
                ServiceResult result = handler(
                    context.SystemContext,
                    node,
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
            };
        }

        public static ValueReadCallback Read(NodeValueSimpleEventHandlerAsync handler)
        {
            return async (context, node, request) =>
            {
                AttributeSimpleReadResult result = await handler(
                    context.SystemContext, node, context.CancellationToken).ConfigureAwait(false);
                return ServiceResult.IsBad(result.Result)
                    ? ValueReadResult.FromError(result.Result)
                    : new ValueReadResult(result.Value) { Result = result.Result };
            };
        }

        public static ValueReadCallback Read(NodeValueEventHandlerAsync handler)
        {
            return async (context, node, request) =>
            {
                AttributeReadResult result = await handler(
                    context.SystemContext,
                    node,
                    request.IndexRange,
                    request.DataEncoding,
                    context.CancellationToken).ConfigureAwait(false);
                if (ServiceResult.IsBad(result.Result))
                {
                    return ValueReadResult.FromError(result.Result);
                }
                DateTimeUtc timestamp = result.SourceTimestamp == DateTimeUtc.MinValue
                    ? DateTimeUtc.Now
                    : result.SourceTimestamp;
                return new ValueReadResult(result.Value, result.StatusCode, timestamp)
                {
                    Result = result.Result,
                    IndexRangeApplied = true
                };
            };
        }

        public static ValueWriteCallback Write(NodeValueSimpleWriteEventHandlerAsync handler)
        {
            return (context, node, request) =>
                handler(context.SystemContext, node, request.Value, context.CancellationToken);
        }

        public static ValueWriteCallback Write(NodeValueWriteEventHandlerAsync handler)
        {
            return (context, node, request) =>
                handler(context.SystemContext, node, request.IndexRange, request.Value, context.CancellationToken);
        }
    }
}
