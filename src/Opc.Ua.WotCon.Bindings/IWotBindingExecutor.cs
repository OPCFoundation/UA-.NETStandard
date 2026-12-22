// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.WotCon.Bindings
{
    /// <summary>
    /// Runtime context handed to an executor while it activates a compiled form:
    /// the credential provider used to resolve secret-free references and the
    /// safety bounds it must enforce.
    /// </summary>
    public sealed class WotExecutorContext
    {
        /// <summary>
        /// Initializes a new executor context.
        /// </summary>
        /// <param name="credentials">The credentials used to initialize the instance.</param>
        /// <param name="codecs">The codecs used to initialize the instance.</param>
        /// <param name="bounds">The bounds used to initialize the instance.</param>
        /// <param name="endpointPolicy">The endpoint policy used to initialize the instance.</param>
        /// <param name="telemetry">The telemetry used to initialize the instance.</param>
        public WotExecutorContext(
            IWotCredentialProvider? credentials = null,
            IWotCodecRegistry? codecs = null,
            WotBindingBounds? bounds = null,
            WotEndpointPolicy? endpointPolicy = null,
            ITelemetryContext? telemetry = null)
        {
            Credentials = credentials ?? NullWotCredentialProvider.Instance;
            Codecs = codecs ?? WotPayloadCodecRegistry.Default;
            Bounds = bounds ?? WotBindingBounds.Default;
            EndpointPolicy = endpointPolicy ?? WotEndpointPolicy.Default;
            Telemetry = telemetry ?? AmbientMessageContext.Telemetry;
            MessageContext = ServiceMessageContext.Create(Telemetry);
        }

        /// <summary>
        /// Gets the credential provider.
        /// </summary>
        public IWotCredentialProvider Credentials { get; }

        /// <summary>
        /// Gets the codec registry.
        /// </summary>
        public IWotCodecRegistry Codecs { get; }

        /// <summary>
        /// Gets the enforced safety bounds.
        /// </summary>
        public WotBindingBounds Bounds { get; }

        /// <summary>
        /// Gets the endpoint policy enforced before opening a live channel.
        /// </summary>
        public WotEndpointPolicy EndpointPolicy { get; }

        /// <summary>
        /// Gets the telemetry context used for executor diagnostics.
        /// </summary>
        public ITelemetryContext? Telemetry { get; }

        /// <summary>
        /// Gets the value context and registered factories available to payload decoders.
        /// </summary>
        public IServiceMessageContext MessageContext { get; private init; }

        /// <summary>
        /// Gets or sets the has explicit message context for <c>WotExecutorContext</c>.
        /// </summary>
        internal bool HasExplicitMessageContext { get; private init; }

        /// <summary>
        /// Returns an executor context with the host's namespace and type-factory context.
        /// </summary>
        /// <exception cref="ArgumentNullException"></exception>
        /// <param name="context">The service message context.</param>
        public WotExecutorContext WithMessageContext(IServiceMessageContext context)
        {
            return new WotExecutorContext(Credentials, Codecs, Bounds, EndpointPolicy, Telemetry)
            {
                MessageContext = context ?? throw new ArgumentNullException(nameof(context)),
                HasExplicitMessageContext = true
            };
        }
    }

    /// <summary>
    /// A push notification from an observe / event channel.
    /// </summary>
    public sealed class WotNotification
    {
        /// <summary>
        /// Initializes a new notification.
        /// </summary>
        /// <param name="value">
        /// The notified value. For a property observe this is the reported
        /// <see cref="DataValue"/>. For an event this is a deterministic
        /// projection of the event (see <see cref="EventFields"/> for the full
        /// per-field envelope) carrying the mapped <see cref="StatusCode"/> and
        /// the event's source / receive timestamps.
        /// </param>
        /// <param name="eventFields">
        /// The optional event field envelope: every <c>EventFilter</c>
        /// select-clause field mapped to its own <see cref="DataValue"/>, keyed
        /// by the joined browse path the document authored. This is the
        /// transport-side index of WoT Binding Section 6.1 and not the shape
        /// the Binding describes; see <see cref="Data"/> for that. Empty for a
        /// property observe notification.
        /// </param>
        /// <param name="data">
        /// The event <c>data</c> object in the nested shape of WoT Binding
        /// Sections 6.1 and 13.3. Empty for a property observe notification.
        /// </param>
        public WotNotification(
            DataValue value,
            IReadOnlyDictionary<string, DataValue>? eventFields = null,
            WotEventData? data = null)
        {
            Value = value;
            EventFields = eventFields ?? ImmutableDictionary<string, DataValue>.Empty;
            Data = data ?? WotEventData.Empty;
        }

        /// <summary>
        /// Initializes a notification with the namespace table that gives its
        /// NodeId and QualifiedName fields their transport-side meaning.
        /// </summary>
        public WotNotification(
            DataValue value,
            IReadOnlyDictionary<string, DataValue>? eventFields,
            WotEventData? data,
            ArrayOf<string> namespaceUris)
            : this(value, eventFields, data)
        {
            NamespaceUris = namespaceUris;
        }

        /// <summary>
        /// Gets the notified value together with its status and timestamps.
        /// </summary>
        public DataValue Value { get; }

        /// <summary>
        /// Gets the event <c>data</c> object in the nested shape WoT Binding
        /// Sections 6.1 and 13.3 describe: <c>EnabledState/Id</c> is
        /// <c>data.EnabledState.Id</c>, and a member name never contains the
        /// browse-path separator. Empty for a property observe notification.
        /// </summary>
        /// <remarks>
        /// This is the normative representation and the one to read.
        /// <see cref="EventFields"/> is the same notification indexed by joined
        /// browse path, which is a transport-side artifact of this runtime; the
        /// two are built together from one selection so they cannot disagree.
        /// </remarks>
        public WotEventData Data { get; }

        /// <summary>
        /// Gets the event field envelope, keyed by the joined select-clause
        /// browse path. Empty for a property observe notification.
        /// </summary>
        /// <remarks>
        /// The index is the transport-side artifact WoT Binding Section 6.1
        /// names as such: a <c>MonitoredItem</c> returns field values
        /// positionally and a runtime keys them by the clause that asked for
        /// them. A document never names a <c>data</c> member with a joined
        /// browse path, so a consumer that wants the shape the Binding
        /// describes reads <see cref="Data"/>.
        /// </remarks>
        public IReadOnlyDictionary<string, DataValue> EventFields { get; }

        /// <summary>
        /// Gets the source namespace table. A notification without a table can
        /// carry namespace-zero or portable identifiers, but not session-local
        /// namespace indexes from an unidentified source.
        /// </summary>
        public ArrayOf<string> NamespaceUris { get; } = [];

        /// <summary>
        /// Gets the complete source value context, when supplied by the channel.
        /// </summary>
        public IServiceMessageContext? Context { get; private init; }

        /// <summary>
        /// Gets independently captured native occurrence facts, when the
        /// executor can retain an authenticated source binding.
        /// </summary>
        public WotCapturedEvent? CapturedEvent { get; private init; }

        /// <summary>
        /// Returns a notification with the context of its selected values.
        /// </summary>
        /// <exception cref="ArgumentNullException"></exception>
        /// <param name="context">The service message context.</param>
        public WotNotification WithContext(IServiceMessageContext context)
        {
            if (context is null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            return new WotNotification(Value, EventFields, Data, context.NamespaceUris.ToArrayOf())
            {
                Context = context,
                CapturedEvent = CapturedEvent
            };
        }

        /// <summary>
        /// Returns a copy of this notification carrying the supplied captured event.
        /// </summary>
        /// <param name="capturedEvent">The captured event.</param>
        internal WotNotification WithCapturedEvent(WotCapturedEvent capturedEvent)
        {
            return new WotNotification(Value, EventFields, Data, NamespaceUris)
            {
                Context = Context,
                CapturedEvent = capturedEvent
            };
        }
    }

    /// <summary>
    /// The result of a read operation.
    /// </summary>
    public sealed class WotReadResult
    {
        /// <summary>
        /// Initializes a new read result.
        /// </summary>
        public WotReadResult(StatusCode status, DataValue value, string? error = null)
        {
            Status = status;
            Value = value;
            RawValue = value;
            Error = error;
        }

        /// <summary>
        /// Gets the mapped status code.
        /// </summary>
        public StatusCode Status { get; }

        /// <summary>
        /// Gets the read value with status and timestamps, withholding any native Bad item payload.
        /// </summary>
        public DataValue Value { get; }

        /// <summary>
        /// Gets the original read value for diagnostics, including any native Bad item payload.
        /// </summary>
        public DataValue RawValue { get; private init; }

        /// <summary>
        /// Gets the native item result, including diagnostics resolved from its own response.
        /// </summary>
        public ServiceResult? OperationResult { get; private init; }

        /// <summary>
        /// Gets the native request failure when no item result was returned.
        /// </summary>
        public ServiceResult? RequestFailure { get; private init; }

        /// <summary>
        /// Gets the source namespace and encoding context of the read value.
        /// </summary>
        public IServiceMessageContext? Context { get; private init; }

        /// <summary>
        /// Gets the error message on failure, if any.
        /// </summary>
        public string? Error { get; }

        /// <summary>
        /// Gets whether the operation succeeded.
        /// </summary>
        public bool Success => StatusCode.IsGood(Status);

        /// <summary>
        /// Returns a read result with the context of its namespace-bearing value.
        /// </summary>
        /// <exception cref="ArgumentNullException"></exception>
        /// <param name="context">The service message context.</param>
        public WotReadResult WithContext(IServiceMessageContext context)
        {
            return new WotReadResult(Status, Value, Error)
            {
                Context = context ?? throw new ArgumentNullException(nameof(context)),
                RawValue = RawValue,
                OperationResult = OperationResult,
                RequestFailure = RequestFailure
            };
        }

        /// <summary>
        /// Creates a native Read item result, withholding any Bad payload from the usable value.
        /// </summary>
        internal static WotReadResult FromOperation(
            in DataValue value, ServiceResult result, IServiceMessageContext context)
        {
            bool bad = StatusCode.IsBad(result.StatusCode);
            return new WotReadResult(
                result.StatusCode, bad ? value.WithWrappedValue(Variant.Null) : value, bad ? result.ToString() : null)
            {
                Context = context,
                RawValue = value,
                OperationResult = result
            };
        }

        /// <summary>
        /// Creates a native request failure without manufacturing an item result or a DataValue.
        /// </summary>
        internal static WotReadResult FromRequestFailure(ServiceResult failure)
        {
            return new WotReadResult(failure.StatusCode, DataValue.Null, failure.ToString())
            {
                RequestFailure = failure
            };
        }
    }

    /// <summary>
    /// The result of a write operation.
    /// </summary>
    public sealed class WotWriteResult
    {
        /// <summary>
        /// Initializes a new write result.
        /// </summary>
        public WotWriteResult(StatusCode status, string? error = null)
        {
            Status = status;
            Error = error;
        }

        /// <summary>
        /// Gets the mapped status code.
        /// </summary>
        public StatusCode Status { get; }

        /// <summary>
        /// Gets the error message on failure, if any.
        /// </summary>
        public string? Error { get; }

        /// <summary>
        /// Gets whether the operation succeeded.
        /// </summary>
        public bool Success => StatusCode.IsGood(Status);
    }

    /// <summary>
    /// The result of an action invocation.
    /// </summary>
    public sealed class WotInvokeResult
    {
        /// <summary>
        /// Initializes a new invoke result.
        /// </summary>
        /// <param name="status">The status used to initialize the instance.</param>
        /// <param name="outputs">The outputs used to initialize the instance.</param>
        /// <param name="error">The error used to initialize the instance.</param>
        public WotInvokeResult(StatusCode status, IReadOnlyList<DataValue>? outputs = null, string? error = null)
        {
            Status = status;
            Outputs = outputs ?? [];
            Error = error;
            OperationResult = new ServiceResult(status, error is null ? LocalizedText.Null : new LocalizedText(error));
        }

        /// <summary>
        /// Gets the mapped status code.
        /// </summary>
        public StatusCode Status { get; }

        /// <summary>
        /// Gets the action outputs in declaration order.
        /// </summary>
        public IReadOnlyList<DataValue> Outputs { get; }

        /// <summary>
        /// Gets the namespace and encodeable context of the returned values,
        /// when supplied by a contextual channel.
        /// </summary>
        public IServiceMessageContext? Context { get; private init; }

        /// <summary>
        /// Gets the operation status and diagnostic text, independent of any
        /// transport response StringTable.
        /// </summary>
        public ServiceResult OperationResult { get; private init; }

        /// <summary>
        /// Gets the input results in argument order. Diagnostic indexes are
        /// resolved against their source StringTable before these results are stored.
        /// </summary>
        public ArrayOf<ServiceResult> InputArgumentResults { get; private init; }

        /// <summary>
        /// Gets the error message on failure, if any.
        /// </summary>
        public string? Error { get; }

        /// <summary>
        /// Gets whether the operation succeeded.
        /// </summary>
        public bool Success => StatusCode.IsGood(Status);

        /// <summary>
        /// Returns a result with the context needed to interpret namespace-bearing outputs.
        /// </summary>
        /// <exception cref="ArgumentNullException"></exception>
        /// <param name="context">The service message context.</param>
        public WotInvokeResult WithContext(IServiceMessageContext context)
        {
            return new WotInvokeResult(Status, Outputs, Error)
            {
                Context = context ?? throw new ArgumentNullException(nameof(context)),
                OperationResult = OperationResult,
                InputArgumentResults = InputArgumentResults
            };
        }

        /// <summary>
        /// Returns a result carrying resolved operation and per-input diagnostics.
        /// </summary>
        /// <exception cref="ArgumentNullException"></exception>
        /// <exception cref="ArgumentException"></exception>
        /// <param name="operationResult">The operation result.</param>
        /// <param name="inputResults">The input results.</param>
        public WotInvokeResult WithResultDetails(ServiceResult operationResult, ArrayOf<ServiceResult> inputResults)
        {
            if (operationResult is null)
            {
                throw new ArgumentNullException(nameof(operationResult));
            }
            if (!operationResult.StatusCode.Equals(Status, StatusCodeComparison.AllBits))
            {
                throw new ArgumentException("The diagnostic result must have the invocation status.",
                    nameof(operationResult));
            }
            ArrayOf<ServiceResult> ownedInputs = inputResults.Span.ToArray();
            foreach (ServiceResult result in ownedInputs)
            {
                if (result is null)
                {
                    throw new ArgumentException(
                        "Input results must retain every argument position.", nameof(inputResults));
                }
            }
            return new WotInvokeResult(Status, Outputs, Error)
            {
                Context = Context,
                OperationResult = operationResult,
                InputArgumentResults = ownedInputs
            };
        }
    }

    /// <summary>
    /// A running observe / event subscription. Disposing it stops delivery.
    /// </summary>
    public interface IWotSubscription : IAsyncDisposable
    {
        /// <summary>
        /// Gets the compiled form the subscription observes.
        /// </summary>
        WotCompiledForm Form { get; }
    }

    /// <summary>
    /// A live per-form binding channel opened by an executor. It exposes the
    /// read / write / invoke / observe / event operations the binding supports.
    /// Operations not supported by the channel's compiled operation return a
    /// <see cref="StatusCodes.BadNotSupported"/> result. Disposing the channel
    /// releases the underlying transport resource.
    /// </summary>
    public interface IWotBindingChannel : IAsyncDisposable
    {
        /// <summary>
        /// Gets the compiled form the channel binds.
        /// </summary>
        WotCompiledForm Form { get; }

        /// <summary>
        /// Reads the current value.
        /// </summary>
        ValueTask<WotReadResult> ReadAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Writes a value.
        /// </summary>
        ValueTask<WotWriteResult> WriteAsync(DataValue value, CancellationToken cancellationToken = default);

        /// <summary>
        /// Invokes an action with ordered inputs.
        /// </summary>
        ValueTask<WotInvokeResult> InvokeAsync(
            IReadOnlyList<Variant> inputs, CancellationToken cancellationToken = default);

        /// <summary>
        /// Observes property-value changes.
        /// </summary>
        ValueTask<IWotSubscription> ObserveAsync(
            Action<WotNotification> onNotification, CancellationToken cancellationToken = default);

        /// <summary>
        /// Subscribes to events.
        /// </summary>
        ValueTask<IWotSubscription> SubscribeEventAsync(
            Action<WotNotification> onEvent, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// A namespace-aware invocation, including the context in which its input
    /// NodeIds, QualifiedNames and structured values were decoded.
    /// </summary>
    public sealed class WotInvokeRequest
    {
        /// <summary>
        /// Initializes an invocation with ordered inputs and their source context.
        /// </summary>
        /// <param name="inputs">The inputs used to initialize the instance.</param>
        /// <param name="context">The service message context used to initialize the instance.</param>
        public WotInvokeRequest(ArrayOf<Variant> inputs, IServiceMessageContext context)
            : this(inputs, context, DiagnosticsMasks.None)
        {
        }

        /// <summary>
        /// Initializes an invocation with requested diagnostics. Server-internal
        /// permission flags are not transferred to the source Session.
        /// </summary>
        /// <param name="inputs">The inputs used to initialize the instance.</param>
        /// <param name="context">The service message context used to initialize the instance.</param>
        /// <param name="diagnosticsMask">The diagnostics mask used to initialize the instance.</param>
        public WotInvokeRequest(
            ArrayOf<Variant> inputs, IServiceMessageContext context, DiagnosticsMasks diagnosticsMask)
        {
            Inputs = inputs;
            Context = context ?? throw new ArgumentNullException(nameof(context));
            DiagnosticsMask = diagnosticsMask & DiagnosticsMasks.All;
        }

        /// <summary>
        /// Gets the ordered inputs.
        /// </summary>
        public ArrayOf<Variant> Inputs { get; }

        /// <summary>
        /// Gets the context of the input values.
        /// </summary>
        public IServiceMessageContext Context { get; }

        /// <summary>
        /// Gets the requested service and operation diagnostics, excluding local permissions.
        /// </summary>
        public DiagnosticsMasks DiagnosticsMask { get; }
    }

    /// <summary>
    /// Optional channel capability for invocations crossing namespace tables.
    /// Existing channels and their context-free API remain compatible.
    /// </summary>
    public interface IWotContextualBindingChannel : IWotBindingChannel
    {
        /// <summary>
        /// Invokes an action after translating namespace-bearing inputs, and
        /// returns the source context alongside its ordered outputs.
        /// </summary>
        ValueTask<WotInvokeResult> InvokeAsync(
            WotInvokeRequest request, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Executes a compiled binding form against a live transport. Executors are
    /// registered independently from planners so a protocol can be validated
    /// without an executor and executed once one is present.
    /// </summary>
    public interface IWotBindingExecutor
    {
        /// <summary>
        /// Gets the identity of the binder this executor serves.
        /// </summary>
        WotBindingIdentity Identity { get; }

        /// <summary>
        /// Gets whether the executor can run the supplied compiled form.
        /// </summary>
        bool CanExecute(WotCompiledForm form);

        /// <summary>
        /// Opens a live channel for the supplied compiled form.
        /// </summary>
        ValueTask<IWotBindingChannel> ActivateAsync(
            WotCompiledForm form, WotExecutorContext context, CancellationToken cancellationToken = default);
    }
}
