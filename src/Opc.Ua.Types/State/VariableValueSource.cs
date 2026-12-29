// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading.Tasks;
using Opc.Ua.Types;

namespace Opc.Ua
{
    /// <summary>
    /// Where the Value of a variable comes from.
    /// </summary>
    public enum ValueSourceKind
    {
        /// <summary>
        /// The value is held in memory by the variable (<see cref="StoredValueSource"/>).
        /// </summary>
        Stored,

        /// <summary>
        /// The value is produced and accepted by typed delegates
        /// (<see cref="CallbackValueSource"/>).
        /// </summary>
        Callback,

        /// <summary>
        /// The value is read from and written to an I/O provider that can batch the
        /// operations of a request (<see cref="ExternalValueSource"/>).
        /// </summary>
        External
    }

    /// <summary>
    /// The one source of the Value attribute of a <see cref="BaseVariableState"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A variable has exactly one source, <see cref="BaseVariableState.ValueSource"/>.
    /// The variable checks access levels, the status and timestamp write rules and the
    /// data type of a written value before it calls the source, and applies the index
    /// range, the data encoding and the copy policy to a read value unless the source
    /// did (<see cref="ValueReadResult.IndexRangeApplied"/>).
    /// </para>
    /// <para>
    /// The hierarchy is closed: <see cref="StoredValueSource"/>,
    /// <see cref="CallbackValueSource"/> and <see cref="ExternalValueSource"/>. Use an
    /// <see cref="IValueIo"/> to connect a data source of your own.
    /// </para>
    /// </remarks>
    public abstract class VariableValueSource
    {
        private protected VariableValueSource()
        {
        }

        /// <summary>
        /// The kind of the source.
        /// </summary>
        public abstract ValueSourceKind Kind { get; }

        /// <summary>
        /// The in-memory source of a variable (the default).
        /// </summary>
        public static StoredValueSource Stored => StoredValueSource.Instance;

        /// <summary>
        /// Creates a source that reads and writes through asynchronous delegates. A
        /// <c>null</c> delegate leaves that direction to the in-memory value.
        /// </summary>
        /// <param name="read">The read delegate, or <c>null</c> to read the stored value.</param>
        /// <param name="write">The write delegate, or <c>null</c> to write the stored value.</param>
        public static CallbackValueSource Callback(
            ValueReadCallback? read,
            ValueWriteCallback? write = null)
        {
            return new CallbackValueSource(read, write);
        }

        /// <summary>
        /// Creates a source that reads and writes through synchronous delegates. A
        /// <c>null</c> delegate leaves that direction to the in-memory value.
        /// </summary>
        /// <param name="read">The read delegate, or <c>null</c> to read the stored value.</param>
        /// <param name="write">The write delegate, or <c>null</c> to write the stored value.</param>
        public static CallbackValueSource Callback(
            ValueReadHandler? read,
            ValueWriteHandler? write = null)
        {
            return CallbackValueSource.FromHandlers(read, write);
        }

        /// <summary>
        /// Creates a source backed by a batched value I/O.
        /// </summary>
        /// <param name="io">The value I/O, usually shared by many variables.</param>
        /// <param name="address">What identifies the variable to the value I/O.</param>
        public static ExternalValueSource External(IValueIo io, object? address = null)
        {
            return new ExternalValueSource(io, address);
        }

        /// <summary>
        /// Whether the source reports every change of the value itself, so that monitored
        /// items receive changes without being sampled. When <c>false</c> the node manager's
        /// shared sampler polls the value for its monitored items (under the default
        /// sampling policy).
        /// </summary>
        /// <remarks>
        /// The default depends on the source: a stored value reports changes through its
        /// writes and <c>ClearChangeMasks</c> (always <c>true</c>). A callback source reports
        /// changes when the application calls <c>ClearChangeMasks</c> after a change or
        /// reports them through <see cref="MonitoredValue.ReportAsync"/> (default
        /// <c>true</c>; set <c>false</c> for a value that changes without the application
        /// knowing). An external source reports changes when its value I/O is an
        /// <see cref="IValueMonitor"/> (the default).
        /// </remarks>
        public bool ReportsChanges
        {
            get => m_reportsChanges ?? DefaultReportsChanges;
            init => m_reportsChanges = value;
        }

        /// <summary>
        /// Receives a notification when monitored items start or stop monitoring the value,
        /// and when its effective sampling interval changes; <c>null</c> when the source
        /// does not need to know. The default of an external source is its value I/O when
        /// that is an <see cref="IValueMonitor"/>.
        /// </summary>
        public IValueMonitor? Monitor
        {
            get => m_monitor ?? DefaultMonitor;
            init => m_monitor = value;
        }

        /// <summary>
        /// The value of <see cref="ReportsChanges"/> when it is not set.
        /// </summary>
        private protected virtual bool DefaultReportsChanges => true;

        /// <summary>
        /// The value of <see cref="Monitor"/> when it is not set.
        /// </summary>
        private protected virtual IValueMonitor? DefaultMonitor => null;

        private readonly bool? m_reportsChanges;
        private readonly IValueMonitor? m_monitor;

        /// <summary>
        /// Whether the source produces read values. When <c>false</c> reads return the
        /// stored value.
        /// </summary>
        internal abstract bool HasReader { get; }

        /// <summary>
        /// Whether the source accepts written values. When <c>false</c> writes update the
        /// stored value.
        /// </summary>
        internal abstract bool HasWriter { get; }

        /// <summary>
        /// Whether a write with an index range reaches the source. When <c>false</c> such
        /// a write is rejected with <see cref="StatusCodes.BadWriteNotSupported"/>.
        /// </summary>
        internal abstract bool AcceptsIndexRangeWrites { get; }

        /// <summary>
        /// Reads the value of one variable.
        /// </summary>
        internal abstract ValueTask<ValueReadResult> ReadAsync(
            NodeCallbackContext context,
            BaseVariableState variable,
            ValueReadRequest request);

        /// <summary>
        /// Writes the value of one variable.
        /// </summary>
        internal abstract ValueTask<AttributeWriteResult> WriteAsync(
            NodeCallbackContext context,
            BaseVariableState variable,
            ValueWriteRequest request);
    }

    /// <summary>
    /// The value is held in memory by the variable: reads return
    /// <see cref="BaseVariableState.Value"/> with its status code and timestamp, writes
    /// replace them.
    /// </summary>
    public sealed class StoredValueSource : VariableValueSource
    {
        private StoredValueSource()
        {
        }

        /// <summary>
        /// The shared instance.
        /// </summary>
        public static StoredValueSource Instance { get; } = new();

        /// <inheritdoc/>
        public override ValueSourceKind Kind => ValueSourceKind.Stored;

        internal override bool HasReader => false;

        internal override bool HasWriter => false;

        internal override bool AcceptsIndexRangeWrites => true;

        internal override ValueTask<ValueReadResult> ReadAsync(
            NodeCallbackContext context,
            BaseVariableState variable,
            ValueReadRequest request)
        {
            return new ValueTask<ValueReadResult>(new ValueReadResult(request.CachedValue));
        }

        internal override ValueTask<AttributeWriteResult> WriteAsync(
            NodeCallbackContext context,
            BaseVariableState variable,
            ValueWriteRequest request)
        {
            return new ValueTask<AttributeWriteResult>(new AttributeWriteResult(ServiceResult.Good));
        }
    }

    /// <summary>
    /// The value is produced and accepted by delegates.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A read delegate returns the value. Unless it sets
    /// <see cref="ValueReadResult.IndexRangeApplied"/>, the variable applies the index
    /// range, the data encoding and the copy policy; without a status code or source
    /// timestamp in the result the stored ones are used.
    /// </para>
    /// <para>
    /// A write delegate receives the checked value. On success the variable stores it,
    /// merged into the stored value for an index range write, unless the result sets
    /// <see cref="AttributeWriteResult.SuppressCacheUpdate"/> (the delegate owns the
    /// stored value) or <see cref="AttributeWriteResult.ValueToStore"/>. Index range
    /// writes reach the delegate only with <see cref="SupportsIndexRangeWrites"/>.
    /// </para>
    /// <para>
    /// A direction without a delegate uses the stored value.
    /// </para>
    /// </remarks>
    public sealed class CallbackValueSource : VariableValueSource
    {
        /// <summary>
        /// Creates a source with asynchronous delegates.
        /// </summary>
        /// <param name="read">The read delegate, or <c>null</c> to read the stored value.</param>
        /// <param name="write">The write delegate, or <c>null</c> to write the stored value.</param>
        public CallbackValueSource(ValueReadCallback? read, ValueWriteCallback? write = null)
        {
            Read = read;
            Write = write;
        }

        /// <summary>
        /// Creates a source with synchronous delegates.
        /// </summary>
        /// <param name="read">The read delegate, or <c>null</c> to read the stored value.</param>
        /// <param name="write">The write delegate, or <c>null</c> to write the stored value.</param>
        public static CallbackValueSource FromHandlers(ValueReadHandler? read, ValueWriteHandler? write = null)
        {
            ValueReadCallback? readCallback = null;
            if (read != null)
            {
                readCallback = (context, variable, request) =>
                {
                    Variant value = request.CachedValue;
                    ServiceResult result = read(context, variable, ref value);
                    return new ValueTask<ValueReadResult>(ServiceResult.IsBad(result)
                        ? ValueReadResult.FromError(result)
                        : new ValueReadResult(value) { Result = result });
                };
            }

            ValueWriteCallback? writeCallback = null;
            if (write != null)
            {
                writeCallback = (context, variable, request) =>
                {
                    Variant value = request.Value;
                    ServiceResult result = write(context, variable, ref value);
                    if (ServiceResult.IsBad(result))
                    {
                        return new ValueTask<AttributeWriteResult>(new AttributeWriteResult(result));
                    }
                    return new ValueTask<AttributeWriteResult>(new AttributeWriteResult(result)
                    {
                        ValueToStore = value
                    });
                };
            }

            return new CallbackValueSource(readCallback, writeCallback);
        }

        /// <inheritdoc/>
        public override ValueSourceKind Kind => ValueSourceKind.Callback;

        /// <summary>
        /// The read delegate, or <c>null</c> when reads return the stored value.
        /// </summary>
        public ValueReadCallback? Read { get; }

        /// <summary>
        /// The write delegate, or <c>null</c> when writes update the stored value.
        /// </summary>
        public ValueWriteCallback? Write { get; }

        /// <summary>
        /// Whether a write with an index range is passed to <see cref="Write"/>. When
        /// <c>false</c> (the default) such a write is rejected with
        /// <see cref="StatusCodes.BadWriteNotSupported"/> (OPC 10000-4 5.11.4.4).
        /// </summary>
        public bool SupportsIndexRangeWrites { get; init; }

        internal override bool HasReader => Read != null;

        internal override bool HasWriter => Write != null;

        internal override bool AcceptsIndexRangeWrites => Write == null || SupportsIndexRangeWrites;

        internal override ValueTask<ValueReadResult> ReadAsync(
            NodeCallbackContext context,
            BaseVariableState variable,
            ValueReadRequest request)
        {
            return Read!(context, variable, request);
        }

        internal override ValueTask<AttributeWriteResult> WriteAsync(
            NodeCallbackContext context,
            BaseVariableState variable,
            ValueWriteRequest request)
        {
            return Write!(context, variable, request);
        }
    }

    /// <summary>
    /// The value is read from and written to a batched value I/O (<see cref="IValueIo"/>).
    /// </summary>
    /// <remarks>
    /// A node manager normally reads all variables of one value I/O that a request routes to it
    /// with one call of <see cref="IValueIo.ReadAsync"/> (subject to the read-ahead limits
    /// described by <see cref="IValueIo"/>), and writes them with one call of
    /// <see cref="IValueIo.WriteAsync"/>. A single read or write through the attribute API
    /// of the variable calls the value I/O with one operation.
    /// </remarks>
    public sealed class ExternalValueSource : VariableValueSource
    {
        /// <summary>
        /// Creates a source backed by a value I/O.
        /// </summary>
        /// <param name="io">The value I/O.</param>
        /// <param name="address">What identifies the variable to the value I/O.</param>
        /// <exception cref="ArgumentNullException"><paramref name="io"/> is <c>null</c>.</exception>
        public ExternalValueSource(IValueIo io, object? address = null)
        {
            Io = io ?? throw new ArgumentNullException(nameof(io));
            Address = address;
        }

        /// <inheritdoc/>
        public override ValueSourceKind Kind => ValueSourceKind.External;

        /// <summary>
        /// The value I/O.
        /// </summary>
        public IValueIo Io { get; }

        /// <summary>
        /// What identifies the variable to the value I/O (a tag name, a register, ...).
        /// </summary>
        public object? Address { get; }

        /// <summary>
        /// Whether the value I/O accepts writes. When <c>false</c> writes update the stored
        /// value, as without a source.
        /// </summary>
        public bool Writable { get; init; } = true;

        /// <summary>
        /// Whether a write with an index range is passed to the value I/O. When
        /// <c>false</c> (the default) such a write is rejected with
        /// <see cref="StatusCodes.BadWriteNotSupported"/>.
        /// </summary>
        public bool SupportsIndexRangeWrites { get; init; }

        private protected override bool DefaultReportsChanges => Io is IValueMonitor;

        private protected override IValueMonitor? DefaultMonitor => Io as IValueMonitor;

        internal override bool HasReader => true;

        internal override bool HasWriter => Writable;

        internal override bool AcceptsIndexRangeWrites => !Writable || SupportsIndexRangeWrites;

        internal override async ValueTask<ValueReadResult> ReadAsync(
            NodeCallbackContext context,
            BaseVariableState variable,
            ValueReadRequest request)
        {
            var reads = new ValueIoRead[] { new(variable, Address, request) };
            await Io.ReadAsync(context, reads).ConfigureAwait(false);
            return reads[0].Result;
        }

        internal override async ValueTask<AttributeWriteResult> WriteAsync(
            NodeCallbackContext context,
            BaseVariableState variable,
            ValueWriteRequest request)
        {
            var writes = new ValueIoWrite[] { new(variable, Address, request) };
            await Io.WriteAsync(context, writes).ConfigureAwait(false);
            return writes[0].Result;
        }
    }

    /// <summary>
    /// Batched value I/O of the variables backed by <see cref="ExternalValueSource"/>:
    /// reads and writes many values in one call.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The operations are value types in a buffer the caller owns: set
    /// <see cref="ValueIoRead.Result"/> / <see cref="ValueIoWrite.Result"/>
    /// through the span (<c>reads.Span[i].Result = ...</c>), and do not hold a span
    /// across an <c>await</c>. The access, status, timestamp and data type checks of the
    /// variables ran before the call; the variable applies the index range and data
    /// encoding to a read value unless the result says the value I/O did.
    /// </para>
    /// <para>
    /// A node manager calls <see cref="ReadAsync"/> once per Read request (and once per
    /// sampling pass of its shared sampler) and <see cref="WriteAsync"/> once per Write
    /// request with all operations of that request that target this value I/O, in request
    /// order. For budgeted Reads, an optional value after an intervening provider
    /// starts a new batch if its maximum size is unknown or exceeds the remaining
    /// read-ahead allowance. The server completes the reads in request order.
    /// Calls can run concurrently (other requests, the sampler, single attribute
    /// accesses); an implementation that needs to order the accesses of a device
    /// serializes them itself. A value I/O that can report changes implements
    /// <see cref="IValueMonitor"/> as well.
    /// </para>
    /// </remarks>
    public interface IValueIo
    {
        /// <summary>
        /// Reads the values of a batch of variables.
        /// </summary>
        /// <param name="context">The context of the operations.</param>
        /// <param name="reads">The reads; set the result of each.</param>
        ValueTask ReadAsync(NodeCallbackContext context, Memory<ValueIoRead> reads);

        /// <summary>
        /// Writes the values of a batch of variables.
        /// </summary>
        /// <param name="context">The context of the operations.</param>
        /// <param name="writes">The writes; set the result of each.</param>
        ValueTask WriteAsync(NodeCallbackContext context, Memory<ValueIoWrite> writes);
    }

    /// <summary>
    /// One read of an <see cref="IValueIo"/>.
    /// </summary>
    public struct ValueIoRead
    {
        /// <summary>
        /// Creates a read.
        /// </summary>
        /// <param name="variable">The variable.</param>
        /// <param name="address">The address of the variable at the provider.</param>
        /// <param name="request">What is read.</param>
        public ValueIoRead(BaseVariableState variable, object? address, ValueReadRequest request)
        {
            Variable = variable;
            Address = address;
            Request = request;
            Result = ValueReadResult.FromError(StatusCodes.BadWaitingForInitialData);
        }

        /// <summary>
        /// The variable.
        /// </summary>
        public BaseVariableState Variable { get; }

        /// <summary>
        /// The address of the variable at the provider (<see cref="ExternalValueSource.Address"/>).
        /// </summary>
        public object? Address { get; }

        /// <summary>
        /// What is read.
        /// </summary>
        public ValueReadRequest Request { get; }

        /// <summary>
        /// The result; <see cref="StatusCodes.BadWaitingForInitialData"/> until set.
        /// </summary>
        public ValueReadResult Result { get; set; }
    }

    /// <summary>
    /// One write of an <see cref="IValueIo"/>.
    /// </summary>
    public struct ValueIoWrite
    {
        /// <summary>
        /// Creates a write.
        /// </summary>
        /// <param name="variable">The variable.</param>
        /// <param name="address">The address of the variable at the provider.</param>
        /// <param name="request">What is written.</param>
        public ValueIoWrite(BaseVariableState variable, object? address, ValueWriteRequest request)
        {
            Variable = variable;
            Address = address;
            Request = request;
            Result = new AttributeWriteResult(StatusCodes.BadNotWritable);
        }

        /// <summary>
        /// The variable.
        /// </summary>
        public BaseVariableState Variable { get; }

        /// <summary>
        /// The address of the variable at the provider (<see cref="ExternalValueSource.Address"/>).
        /// </summary>
        public object? Address { get; }

        /// <summary>
        /// What is written.
        /// </summary>
        public ValueWriteRequest Request { get; }

        /// <summary>
        /// The result; <see cref="StatusCodes.BadNotWritable"/> until set.
        /// </summary>
        public AttributeWriteResult Result { get; set; }
    }

    /// <summary>
    /// What a Value read asks a source for.
    /// </summary>
    public readonly struct ValueReadRequest
    {
        /// <summary>
        /// Creates a request.
        /// </summary>
        public ValueReadRequest(
            NumericRange indexRange,
            QualifiedName dataEncoding,
            Variant cachedValue,
            StatusCode cachedStatusCode,
            DateTimeUtc cachedTimestamp)
            : this(indexRange, dataEncoding, cachedValue, cachedStatusCode, cachedTimestamp, DateTimeUtc.MinValue)
        {
        }

        /// <summary>
        /// Creates a request whose cached value was received from the source at
        /// <paramref name="cachedAt"/>.
        /// </summary>
        public ValueReadRequest(
            NumericRange indexRange,
            QualifiedName dataEncoding,
            Variant cachedValue,
            StatusCode cachedStatusCode,
            DateTimeUtc cachedTimestamp,
            DateTimeUtc cachedAt)
        {
            IndexRange = indexRange;
            DataEncoding = dataEncoding;
            CachedValue = cachedValue;
            CachedStatusCode = cachedStatusCode;
            CachedTimestamp = cachedTimestamp;
            CachedAt = cachedAt;
        }

        /// <summary>
        /// The requested index range. Applied by the variable unless the result sets
        /// <see cref="ValueReadResult.IndexRangeApplied"/>.
        /// </summary>
        public NumericRange IndexRange { get; }

        /// <summary>
        /// The requested data encoding. Applied by the variable unless the result sets
        /// <see cref="ValueReadResult.IndexRangeApplied"/>.
        /// </summary>
        public QualifiedName DataEncoding { get; }

        /// <summary>
        /// The stored value of the variable when the read started.
        /// </summary>
        public Variant CachedValue { get; }

        /// <summary>
        /// The stored status code of the variable when the read started.
        /// </summary>
        public StatusCode CachedStatusCode { get; }

        /// <summary>
        /// The stored source timestamp of the variable when the read started.
        /// </summary>
        public DateTimeUtc CachedTimestamp { get; }

        /// <summary>
        /// When the server received the cached value from its source: the time of the last
        /// <see cref="MonitoredValue.ReportAsync"/> or of the last write the source accepted.
        /// <see cref="DateTimeUtc.MinValue"/> when the cached value did not come from the
        /// source, or was stored otherwise after it did. A Read with a MaxAge serves the
        /// cached value while it is no older than the MaxAge.
        /// </summary>
        public DateTimeUtc CachedAt { get; }
    }

    /// <summary>
    /// The value a source returns for a read.
    /// </summary>
    public readonly struct ValueReadResult
    {
        /// <summary>
        /// A value with the stored status code and source timestamp.
        /// </summary>
        /// <param name="value">The value.</param>
        public ValueReadResult(Variant value)
        {
            Value = value;
            StatusCode = null;
            SourceTimestamp = DateTimeUtc.MinValue;
            Result = null;
            IndexRangeApplied = false;
        }

        /// <summary>
        /// A value with its own status code and source timestamp.
        /// </summary>
        /// <param name="value">The value.</param>
        /// <param name="statusCode">The status code of the value.</param>
        /// <param name="sourceTimestamp">
        /// The source timestamp; <see cref="DateTimeUtc.MinValue"/> uses the stored one,
        /// or the current time.
        /// </param>
        public ValueReadResult(Variant value, StatusCode statusCode, DateTimeUtc sourceTimestamp)
        {
            Value = value;
            StatusCode = statusCode;
            SourceTimestamp = sourceTimestamp;
            Result = null;
            IndexRangeApplied = false;
        }

        /// <summary>
        /// A failed read.
        /// </summary>
        /// <param name="error">The error.</param>
        public static ValueReadResult FromError(ServiceResult error)
        {
            return new ValueReadResult(Variant.Null) { Result = error };
        }

        /// <summary>
        /// The value.
        /// </summary>
        public Variant Value { get; init; }

        /// <summary>
        /// The status code of the value, or <c>null</c> for the stored one.
        /// </summary>
        public StatusCode? StatusCode { get; init; }

        /// <summary>
        /// The source timestamp, or <see cref="DateTimeUtc.MinValue"/> for the stored one
        /// (the current time if none is stored).
        /// </summary>
        public DateTimeUtc SourceTimestamp { get; init; }

        /// <summary>
        /// The operation result: <c>null</c> or good for success; a bad result fails the
        /// read and discards the value.
        /// </summary>
        public ServiceResult? Result { get; init; }

        /// <summary>
        /// Whether the source applied the index range and the data encoding of the
        /// request. When <c>false</c> the variable applies them and its copy policy.
        /// </summary>
        public bool IndexRangeApplied { get; init; }

        /// <summary>
        /// A value with the stored status code and source timestamp.
        /// </summary>
        /// <param name="value">The value.</param>
        public static implicit operator ValueReadResult(Variant value)
        {
            return new ValueReadResult(value);
        }
    }

    /// <summary>
    /// What a Value write passes to a source. The value passed the access, status,
    /// timestamp and data type checks of the variable.
    /// </summary>
    public readonly struct ValueWriteRequest
    {
        /// <summary>
        /// Creates a request.
        /// </summary>
        public ValueWriteRequest(
            Variant value,
            NumericRange indexRange,
            StatusCode statusCode,
            DateTimeUtc sourceTimestamp)
        {
            Value = value;
            IndexRange = indexRange;
            StatusCode = statusCode;
            SourceTimestamp = sourceTimestamp;
        }

        /// <summary>
        /// The written value; the elements of <see cref="IndexRange"/> for an index range
        /// write.
        /// </summary>
        public Variant Value { get; }

        /// <summary>
        /// The written elements, or a null range for the whole value.
        /// </summary>
        public NumericRange IndexRange { get; }

        /// <summary>
        /// The written status code.
        /// </summary>
        public StatusCode StatusCode { get; }

        /// <summary>
        /// The written source timestamp, or <see cref="DateTimeUtc.MinValue"/>.
        /// </summary>
        public DateTimeUtc SourceTimestamp { get; }
    }

    /// <summary>
    /// Reads the value of a variable.
    /// </summary>
    /// <param name="context">The context of the operation.</param>
    /// <param name="variable">The variable.</param>
    /// <param name="request">What is read.</param>
    public delegate ValueTask<ValueReadResult> ValueReadCallback(
        NodeCallbackContext context,
        BaseVariableState variable,
        ValueReadRequest request);

    /// <summary>
    /// Writes the value of a variable.
    /// </summary>
    /// <param name="context">The context of the operation.</param>
    /// <param name="variable">The variable.</param>
    /// <param name="request">What is written.</param>
    public delegate ValueTask<AttributeWriteResult> ValueWriteCallback(
        NodeCallbackContext context,
        BaseVariableState variable,
        ValueWriteRequest request);

    /// <summary>
    /// Reads the value of a variable synchronously. <paramref name="value"/> holds the
    /// stored value on entry; the variable applies the index range, the data encoding
    /// and the copy policy to the value on return, with the stored status code and
    /// source timestamp.
    /// </summary>
    /// <param name="context">The context of the operation.</param>
    /// <param name="variable">The variable.</param>
    /// <param name="value">The value to return.</param>
    public delegate ServiceResult ValueReadHandler(
        NodeCallbackContext context,
        BaseVariableState variable,
        ref Variant value);

    /// <summary>
    /// Writes the value of a variable synchronously. Index range writes do not reach
    /// it. On success the variable stores <paramref name="value"/>, which the handler
    /// may replace.
    /// </summary>
    /// <param name="context">The context of the operation.</param>
    /// <param name="variable">The variable.</param>
    /// <param name="value">The written value; the value to store on return.</param>
    public delegate ServiceResult ValueWriteHandler(
        NodeCallbackContext context,
        BaseVariableState variable,
        ref Variant value);
}
