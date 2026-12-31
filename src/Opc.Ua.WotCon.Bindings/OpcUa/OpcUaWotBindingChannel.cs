// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Client;
using Opc.Ua.Wot;

namespace Opc.Ua.WotCon.Bindings.OpcUa
{
    /// <summary>
    /// A live OPC UA binding channel that translates WoT operations onto OPC UA
    /// services: read / write of a NodeId Value attribute, observe and event
    /// subscription via a native <see cref="Subscription"/> / <see cref="MonitoredItem"/>
    /// pair (Part 4 §5.12 / §5.13), and action invocation via Method Call
    /// preserving argument order and <see cref="DataValue"/> / <see cref="StatusCode"/>
    /// metadata.
    /// </summary>
    internal sealed partial class OpcUaWotBindingChannel :
        IWotContextualBindingChannel, IWotPropertyBindingChannel, IWotCapturedConditionActionChannel,
        IWotCapturedEventChannel
    {
        /// <summary>
        /// Initializes a new <c>OpcUaWotBindingChannel</c> instance.
        /// </summary>
        /// <param name="session">The session used to initialize the instance.</param>
        /// <param name="disposeSession">
        /// The dispose-session flag used to initialize <c>OpcUaWotBindingChannel</c>.
        /// </param>
        /// <param name="form">The form used to initialize the instance.</param>
        /// <param name="context">The WoT executor context used to initialize the instance.</param>
        /// <param name="options">The OPC UA WoT binding options used to initialize the instance.</param>
        /// <param name="eventSource">The event source used to initialize the instance.</param>
        public OpcUaWotBindingChannel(
            ISession session,
            bool disposeSession,
            WotCompiledForm form,
            WotExecutorContext context,
            OpcUaWotBindingOptions options,
            WotEventSource? eventSource = null)
        {
            m_session = session;
            m_disposeSession = disposeSession;
            Form = form;
            m_options = options;
            m_nodeId = form.Addressing.Target;
            m_logger = context.Telemetry.CreateLogger<OpcUaWotBindingChannel>();
            m_context = context;
            m_eventSource = eventSource;
            m_enabledPercentForm = options.EnablePercentDeadband &&
                form.OperationInfo.OpcUaMonitoring?.PercentDeadband is not null;
            m_requirePercentDeadbandRangeWitness = m_enabledPercentForm && options.RequirePercentDeadbandRangeWitness;
            m_trackSessionConfiguration = m_enabledPercentForm ||
                form.Addressing.BrowsePathTarget is not null ||
                form.Addressing.Metadata.ContainsKey("sourceCallReceiver");
            if (m_trackSessionConfiguration)
            {
                m_session.SessionConfigurationChanged += OnPathConfigurationChanged;
            }
        }

        /// <inheritdoc cref="IWotBindingChannel.Form"/>
        public WotCompiledForm Form { get; }

        /// <summary>
        /// Reads the current value.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token supplied by the caller.</param>
        public ValueTask<WotReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            return ReadCoreAsync(default, default, null, DiagnosticsMasks.None, cancellationToken);
        }

        /// <summary>
        /// Reads the current value using the supplied request.
        /// </summary>
        /// <param name="request">The WoT read request.</param>
        /// <param name="cancellationToken">The cancellation token supplied by the caller.</param>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="request"/> is <see langword="null"/>.
        /// </exception>
        public ValueTask<WotReadResult> ReadAsync(
            WotReadRequest request, CancellationToken cancellationToken = default)
        {
            if (request is null)
            {
                throw new ArgumentNullException(nameof(request));
            }
            return ReadCoreAsync(
                request.IndexRange, request.DataEncoding, request.Context, request.DiagnosticsMask, cancellationToken);
        }

        /// <summary>
        /// Writes the supplied value.
        /// </summary>
        /// <param name="value">The data value.</param>
        /// <param name="cancellationToken">The cancellation token supplied by the caller.</param>
        public ValueTask<WotWriteResult> WriteAsync(
            DataValue value, CancellationToken cancellationToken = default)
        {
            return WriteCoreAsync(value, default, null, cancellationToken);
        }

        /// <summary>
        /// Writes a value using the supplied request.
        /// </summary>
        /// <param name="request">The WoT write request.</param>
        /// <param name="cancellationToken">The cancellation token supplied by the caller.</param>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="request"/> is <see langword="null"/>.
        /// </exception>
        public ValueTask<WotWriteResult> WriteAsync(
            WotWriteRequest request, CancellationToken cancellationToken = default)
        {
            if (request is null)
            {
                throw new ArgumentNullException(nameof(request));
            }
            return WriteCoreAsync(request.Value, request.IndexRange, request.Context, cancellationToken);
        }

        /// <summary>
        /// Invokes the Method with the supplied input arguments.
        /// </summary>
        /// <param name="inputs">The input arguments.</param>
        /// <param name="cancellationToken">The cancellation token supplied by the caller.</param>
        public ValueTask<WotInvokeResult> InvokeAsync(
            IReadOnlyList<Variant> inputs, CancellationToken cancellationToken = default)
        {
            return InvokeCoreAsync(
                inputs is null ? [] : inputs.ToArrayOf(),
                m_context.HasExplicitMessageContext ? m_context.MessageContext : null,
                DiagnosticsMasks.None, cancellationToken);
        }

        /// <summary>
        /// Invokes the Method using the supplied request.
        /// </summary>
        /// <param name="request">The WoT invoke request.</param>
        /// <param name="cancellationToken">The cancellation token supplied by the caller.</param>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="request"/> is <see langword="null"/>.
        /// </exception>
        public ValueTask<WotInvokeResult> InvokeAsync(
            WotInvokeRequest request, CancellationToken cancellationToken = default)
        {
            if (request is null)
            {
                throw new ArgumentNullException(nameof(request));
            }
            return InvokeCoreAsync(request.Inputs, request.Context, request.DiagnosticsMask, cancellationToken);
        }

        /// <summary>
        /// Observes the value through a native data-change subscription.
        /// </summary>
        /// <param name="onNotification">The on notification.</param>
        /// <param name="cancellationToken">The cancellation token supplied by the caller.</param>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="onNotification"/> is <see langword="null"/>.
        /// </exception>
        public async ValueTask<IWotSubscription> ObserveAsync(
            Action<WotNotification> onNotification, CancellationToken cancellationToken = default)
        {
            if (onNotification is null)
            {
                throw new ArgumentNullException(nameof(onNotification));
            }
            if (Form.Operation != WoTBindingCapabilityEnum.ObserveProperty)
            {
                throw new ServiceResultException(
                    StatusCodes.BadNotSupported, "The selected form does not provide property observation.");
            }
            WotOpcUaMonitoringRequest? monitoring = Form.OperationInfo.OpcUaMonitoring;
            if (monitoring?.PercentDeadband is not null && !m_enabledPercentForm)
            {
                throw new ServiceResultException(StatusCodes.BadNotSupported, "Percent deadband is not supported.");
            }
            if (Form.TargetMapping.FieldPath is not null &&
                (monitoring?.PercentDeadband is not null || monitoring?.AbsoluteDeadband is not null))
            {
                throw new ServiceResultException(
                    StatusCodes.BadNotSupported, "Deadband cannot be applied to a Structure field mapping.");
            }
            double? samplingInterval = monitoring?.SamplingInterval ?? m_options.ObserveSamplingInterval;
            if (samplingInterval is double interval &&
                (double.IsNaN(interval) || double.IsInfinity(interval) || (interval < 0 && interval != -1)))
            {
                throw new ServiceResultException(
                    StatusCodes.BadConfigurationError,
                    "The configured Observe sampling interval must be -1 or a finite nonnegative number.");
            }
            DataChangeFilter? filter = null;
            if (monitoring?.AbsoluteDeadband is double deadband)
            {
                filter = new DataChangeFilter
                {
                    Trigger = DataChangeTrigger.StatusValue,
                    DeadbandType = (uint)DeadbandType.Absolute,
                    DeadbandValue = deadband
                };
            }
            PathSessionState? percentAdmission = monitoring?.PercentDeadband is not null
                ? CapturePathSessionState() : null;
            ResolvedPathTarget target = await ResolveTargetAsync(NodeClass.Variable, cancellationToken)
                .ConfigureAwait(false);
            if (monitoring?.PercentDeadband is { } percent)
            {
                percentAdmission = target.State ??
                    percentAdmission ??
                        throw new ServiceResultException(
                            StatusCodes.BadInvalidState, "The Percent deadband route was not admitted.");
                filter = await CreatePercentDeadbandFilterAsync(target.NodeId, percent, percentAdmission,
                    cancellationToken).ConfigureAwait(false);
            }
            // Native data-change subscription: the server samples and reports
            // changes (Part 4 §5.12); no client-side polling is involved.
            return await CreateMonitoredSubscriptionAsync(
                target,
                NodeClass.Variable,
                Attributes.Value,
                filter,
                queueSize: monitoring?.QueueSize ?? m_options.ObserveQueueSize,
                translate: (_, notificationValue, sourceContext) =>
                    notificationValue is MonitoredItemNotification change
                    ? new WotNotification(WithholdBadPayload(change.Value)).WithContext(sourceContext)
                    : null,
                onNotification,
                cancellationToken,
                samplingInterval: samplingInterval,
                discardOldest: monitoring?.DiscardOldest ?? m_options.ObserveDiscardOldest,
                percentAdmission: percentAdmission).ConfigureAwait(false);
        }

        /// <summary>
        /// Subscribes to events from the event source.
        /// </summary>
        /// <param name="onEvent">The on event.</param>
        /// <param name="cancellationToken">The cancellation token supplied by the caller.</param>
        public ValueTask<IWotSubscription> SubscribeEventAsync(
            Action<WotNotification> onEvent, CancellationToken cancellationToken = default)
        {
            return SubscribeEventCoreAsync(onEvent, [], cancellationToken);
        }

        /// <summary>
        /// Subscribes to events, optionally capturing the condition fields.
        /// </summary>
        /// <param name="captureConditionFields">The capture-condition-fields flag supplied by the caller.</param>
        /// <param name="onEvent">The on event.</param>
        /// <param name="cancellationToken">The cancellation token supplied by the caller.</param>
        public ValueTask<IWotSubscription> SubscribeCapturedEventAsync(
            bool captureConditionFields,
            Action<WotNotification> onEvent,
            CancellationToken cancellationToken = default)
        {
            return SubscribeCapturedEventAsync(captureConditionFields
                ? Ua.ObjectTypeIds.ConditionType : Ua.ObjectTypeIds.BaseEventType, onEvent, cancellationToken);
        }

        /// <summary>
        /// Subscribes to events of the core event type, capturing the fields it requires.
        /// </summary>
        /// <param name="coreEventType">The core event type.</param>
        /// <param name="onEvent">The on event.</param>
        /// <param name="cancellationToken">The cancellation token supplied by the caller.</param>
        public ValueTask<IWotSubscription> SubscribeCapturedEventAsync(
            NodeId coreEventType,
            Action<WotNotification> onEvent,
            CancellationToken cancellationToken = default)
        {
            return SubscribeEventCoreAsync(
                onEvent, WotCapturedEvent.GetRequiredSelectClauses(coreEventType), cancellationToken);
        }

        /// <inheritdoc />
        public ValueTask DisposeAsync()
        {
            m_eventSource?.DisposeBinding();
            if (m_trackSessionConfiguration)
            {
                m_session.SessionConfigurationChanged -= OnPathConfigurationChanged;
            }
            if (m_disposeSession)
            {
                m_session.Dispose();
            }
            return default;
        }

        private async ValueTask<IWotSubscription> SubscribeEventCoreAsync(
            Action<WotNotification> onEvent,
            ArrayOf<WotResolvedEventSelectClause> captureRequirements,
            CancellationToken cancellationToken)
        {
            if (onEvent is null)
            {
                throw new ArgumentNullException(nameof(onEvent));
            }
            if (!captureRequirements.IsEmpty && m_eventSource is null)
            {
                throw new ServiceResultException(
                    StatusCodes.BadNotSupported, "The source cannot retain a binding for private Core event capture.");
            }
            ResolvedPathTarget target = await ResolveTargetAsync(NodeClass.Object | NodeClass.View, cancellationToken)
                .ConfigureAwait(false);
            EventFilter filter = BuildEventFilter(
                captureRequirements, out ArrayOf<int> captureIndexes, target.State?.NamespaceUris);
            WotEventSelection selection = Form.EventSelection ?? WotEventSelection.Default;
            ArrayOf<WotResolvedEventSelectClause> captureClauses = captureRequirements.IsEmpty
                ? selection.Clauses : captureRequirements;
            return await CreateMonitoredSubscriptionAsync(
                target,
                NodeClass.Object,
                Attributes.EventNotifier,
                filter,
                queueSize: m_options.EventQueueSize,
                translate: (_, notificationValue, sourceContext) => notificationValue is EventFieldList eventFields
                    ? BuildCapturedEventNotification(
                        selection, captureClauses, captureIndexes,
                        filter.SelectClauses.Count, eventFields, sourceContext)
                    : null,
                onEvent,
                cancellationToken,
                captureRequirements).ConfigureAwait(false);
        }

        private async ValueTask<WotReadResult> ReadCoreAsync(
            NumericRange indexRange,
            QualifiedName dataEncoding,
            IServiceMessageContext? inputContext,
            DiagnosticsMasks diagnosticsMask,
            CancellationToken cancellationToken)
        {
            try
            {
                ResolvedPathTarget target = await ResolveTargetAsync(NodeClass.Variable, cancellationToken)
                    .ConfigureAwait(false);
                if (!dataEncoding.IsNull && inputContext is not null)
                {
                    Variant encoding = WotBindingValueMapper.Translate(
                        new Variant(dataEncoding), inputContext,
                        target.State?.CreateContext() ?? CreateSourceContext());
                    if (!encoding.TryGetValue(out dataEncoding))
                    {
                        throw new ServiceResultException(
                            StatusCodes.BadDataEncodingInvalid, "The data encoding must be a QualifiedName.");
                    }
                }
                ArrayOf<ReadValueId> requests =
                [
                    new ReadValueId
                    {
                        NodeId = target.NodeId,
                        AttributeId = Attributes.Value,
                        IndexRange = indexRange.ToString(),
                        DataEncoding = dataEncoding
                    }
                ];
                ValidatePathSessionState(target.State);
                if (Form.TargetMapping.FieldPath is null && target.State is { } admittedState)
                {
                    NativeReadOutcome outcome = await ReadNativeAsync(
                        m_session, requests, diagnosticsMask, admittedState.CreateContext(), cancellationToken)
                        .ConfigureAwait(false);
                    if (outcome.RequestFailure is { } failure)
                    {
                        return WotReadResult.FromRequestFailure(failure);
                    }
                    ValidatePathSessionState(admittedState);
                    return outcome.OperationResults[0];
                }
                RequestHeader? header = diagnosticsMask == DiagnosticsMasks.None
                    ? null : new RequestHeader { ReturnDiagnostics = (uint)diagnosticsMask };
                ReadResponse response;
                try
                {
                    response = await m_session.ReadAsync(
                        header, 0, TimestampsToReturn.Both, requests, cancellationToken).ConfigureAwait(false);
                }
                catch (ServiceResultException ex)
                {
                    return WotReadResult.FromRequestFailure(ex.Result);
                }
                ResponseHeader responseHeader = response.ResponseHeader;
                if (StatusCode.IsBad(responseHeader.ServiceResult))
                {
                    ValidateDiagnosticIndexes(responseHeader.ServiceDiagnostics, responseHeader.StringTable.Count);
                    return WotReadResult.FromRequestFailure(new ServiceResult(
                        responseHeader.ServiceResult, responseHeader.ServiceDiagnostics, responseHeader.StringTable));
                }
                ClientBase.ValidateResponse(response.Results, requests);
                ClientBase.ValidateDiagnosticInfos(response.DiagnosticInfos, requests);
                foreach (DiagnosticInfo? diagnostic in response.DiagnosticInfos)
                {
                    ValidateDiagnosticIndexes(diagnostic, responseHeader.StringTable.Count);
                }
                DataValue value = response.Results[0];
                ValidatePathSessionState(target.State);
                return WotReadResult.FromOperation(
                    value,
                    ClientBase.GetResult(value.StatusCode, 0, response.DiagnosticInfos, responseHeader),
                    target.State?.CreateContext() ?? CreateSourceContext());
            }
            catch (ServiceResultException ex)
            {
                return new WotReadResult(ex.StatusCode, DataValue.Null, ex.Message);
            }
        }

        private static DataValue WithholdBadPayload(in DataValue value)
        {
            return StatusCode.IsBad(value.StatusCode) ? value.WithWrappedValue(Variant.Null) : value;
        }

        private async ValueTask<WotWriteResult> WriteCoreAsync(
            DataValue value,
            NumericRange indexRange,
            IServiceMessageContext? inputContext,
            CancellationToken cancellationToken)
        {
            try
            {
                ResolvedPathTarget target = await ResolveTargetAsync(NodeClass.Variable, cancellationToken)
                    .ConfigureAwait(false);
                Variant writtenValue = inputContext is null
                    ? value.WrappedValue
                    : WotBindingValueMapper.Translate(
                        value.WrappedValue, inputContext, target.State?.CreateContext() ?? CreateSourceContext());
                ArrayOf<WriteValue> requests =
                [
                    new WriteValue
                    {
                        NodeId = target.NodeId,
                        AttributeId = Attributes.Value,
                        IndexRange = indexRange.ToString(),
                        Value = new DataValue(writtenValue)
                    }
                ];
                ValidatePathSessionState(target.State);
                WriteResponse response = await m_session.WriteAsync(null, requests, cancellationToken)
                    .ConfigureAwait(false);
                ClientBase.ValidateResponse(response.Results, requests);
                ClientBase.ValidateDiagnosticInfos(response.DiagnosticInfos, requests);
                StatusCode status = response.Results[0];
                return new WotWriteResult(status, StatusCode.IsBad(status) ? status.ToString() : null);
            }
            catch (ServiceResultException ex)
            {
                return new WotWriteResult(ex.StatusCode, ex.Message);
            }
        }

        private async ValueTask<WotInvokeResult> InvokeCoreAsync(
            ArrayOf<Variant> inputs,
            IServiceMessageContext? inputContext,
            DiagnosticsMasks diagnosticsMask,
            CancellationToken cancellationToken)
        {
            try
            {
                WotPayloadDescriptor payload = Form.Payload;
                if (Form.ConditionInvocation is { } invocation)
                {
                    inputs = invocation.NormalizeInputs(inputs);
                    if (inputs.Count != 2)
                    {
                        return new WotInvokeResult(
                            inputs.Count < 2 ? StatusCodes.BadArgumentsMissing : StatusCodes.BadTooManyArguments,
                            error: "A Condition occurrence action requires EventId and Comment; " +
                                "only an explicitly optional Comment can be supplied as a typed null.");
                    }
                }
                if (payload.InputLayout?.Kind != WotMethodArgumentLayoutKind.NamedUnresolved)
                {
                    payload.ValidateInputs(inputs, inputContext ?? CreateSourceContext());
                }
                ResolvedPathTarget target = await ResolveTargetAsync(NodeClass.Method, cancellationToken)
                    .ConfigureAwait(false);
                NodeId objectId = await ResolveCallReceiverAsync(target, cancellationToken).ConfigureAwait(false);
                payload = await ResolveNativeMethodPayloadAsync(
                    target, cancellationToken).ConfigureAwait(false);
                payload.ValidateInputs(inputs, inputContext ?? CreateSourceContext());
                if (inputContext is not null)
                {
                    ServiceMessageContext sourceContext = target.State?.CreateContext() ?? CreateSourceContext();
                    var destination = new ServiceMessageContext(inputContext, inputContext.Telemetry)
                    {
                        NamespaceUris = sourceContext.NamespaceUris,
                        ServerUris = sourceContext.ServerUris
                    };
                    inputs = inputs.ConvertAll(value =>
                        WotBindingValueMapper.Translate(value, inputContext, destination));
                }
                ArrayOf<CallMethodRequest> requests =
                [
                    new CallMethodRequest
                    {
                        ObjectId = objectId,
                        MethodId = target.NodeId,
                        InputArguments = inputs
                    }
                ];
                RequestHeader? header = diagnosticsMask == DiagnosticsMasks.None
                    ? null : new RequestHeader { ReturnDiagnostics = (uint)diagnosticsMask };
                ValidatePathSessionState(target.State);
                CallResponse response = await m_session.CallAsync(header, requests, cancellationToken)
                    .ConfigureAwait(false);
                ClientBase.ValidateResponse(response.Results, requests);
                ClientBase.ValidateDiagnosticInfos(response.DiagnosticInfos, requests);
                ValidatePathSessionState(target.State);
                CallMethodResult result = response.Results[0];
                ValidateInvocationDetails(result, inputs.Count, response);
                ServiceResult operation = ClientBase.GetResult(
                    result.StatusCode, 0, response.DiagnosticInfos, response.ResponseHeader);
                ArrayOf<StatusCode> argumentStatuses = result.InputArgumentResults;
                ClientBase.ValidateDiagnosticInfos(result.InputArgumentDiagnosticInfos, argumentStatuses);
                var argumentResults = new ServiceResult[argumentStatuses.Count];
                for (int i = 0; i < argumentResults.Length; i++)
                {
                    argumentResults[i] = ClientBase.GetResult(
                        argumentStatuses[i], i, result.InputArgumentDiagnosticInfos, response.ResponseHeader);
                }
                if (StatusCode.IsBad(result.StatusCode))
                {
                    return new WotInvokeResult(result.StatusCode, error: operation.ToString())
                        .WithResultDetails(operation, argumentResults)
                        .WithContext(target.State?.CreateContext() ?? CreateSourceContext());
                }
                ArrayOf<Variant> outputs = result.OutputArguments;
                ServiceMessageContext outputContext = target.State?.CreateContext() ?? CreateSourceContext();
                payload.ValidateOutputs(outputs, outputContext);
                var results = new DataValue[outputs.Count];
                for (int i = 0; i < outputs.Count; i++)
                {
                    results[i] = new DataValue(outputs[i], StatusCodes.Good, DateTimeUtc.Now, DateTimeUtc.Now);
                }
                return new WotInvokeResult(result.StatusCode, results)
                    .WithResultDetails(operation, argumentResults)
                    .WithContext(outputContext);
            }
            catch (ServiceResultException ex)
            {
                return new WotInvokeResult(ex.StatusCode, null, ex.Message).WithResultDetails(ex.Result, []);
            }
        }

        private static void ValidateInvocationDetails(CallMethodResult result, int inputCount, CallResponse response)
        {
            int resultsCount = result.InputArgumentResults.Count;
            int diagnosticsCount = result.InputArgumentDiagnosticInfos.Count;
            if ((resultsCount != 0 &&
                (resultsCount != inputCount || result.StatusCode != StatusCodes.BadInvalidArgument)) ||
                (diagnosticsCount != 0 && diagnosticsCount != resultsCount))
            {
                throw new ServiceResultException(
                    StatusCodes.BadDecodingError, "The server returned inconsistent Call input-result details.");
            }
            ArrayOf<string> strings = response.ResponseHeader.StringTable;
            foreach (DiagnosticInfo? diagnostic in response.DiagnosticInfos)
            {
                ValidateDiagnosticIndexes(diagnostic, strings.Count);
            }
            foreach (DiagnosticInfo? diagnostic in result.InputArgumentDiagnosticInfos)
            {
                ValidateDiagnosticIndexes(diagnostic, strings.Count);
            }
        }

        private static void ValidateDiagnosticIndexes(DiagnosticInfo? diagnostic, int stringCount)
        {
            for (int depth = 0; diagnostic is not null; depth++, diagnostic = diagnostic.InnerDiagnosticInfo)
            {
                if (depth >= DiagnosticInfo.MaxInnerDepth ||
                    !IsValidIndex(diagnostic.SymbolicId, stringCount) ||
                    !IsValidIndex(diagnostic.NamespaceUri, stringCount) ||
                    !IsValidIndex(diagnostic.Locale, stringCount) ||
                    !IsValidIndex(diagnostic.LocalizedText, stringCount))
                {
                    throw new ServiceResultException(
                        StatusCodes.BadDecodingError, "The server returned invalid diagnostic indexes or depth.");
                }
            }
        }

        private static bool IsValidIndex(int index, int count)
        {
            return index >= -1 && index < count;
        }

        /// <summary>
        /// Opens a native OPC UA <see cref="Subscription"/> with a single
        /// <see cref="MonitoredItem"/>, translates each notification through
        /// <paramref name="translate"/> and forwards it to <paramref name="onNotification"/>.
        /// Ownership of the created subscription (and its server-side
        /// resources) transfers to the returned <see cref="IWotSubscription"/>;
        /// on any failure to create/apply, the subscription is torn down and
        /// removed from the session before the exception propagates, so no
        /// session/subscription is leaked.
        /// </summary>
        [System.Diagnostics.CodeAnalysis.SuppressMessage(
            "Reliability", "CA2000:Dispose objects before losing scope",
            Justification = "Ownership of the subscription is transferred to the caller (an " +
                "IWotSubscription), who disposes it; on failure it is disposed in the catch block.")]
        private async ValueTask<IWotSubscription> CreateMonitoredSubscriptionAsync(
            ResolvedPathTarget target,
            NodeClass nodeClass,
            uint attributeId,
            MonitoringFilter? filter,
            uint queueSize,
            Func<MonitoredItem, IEncodeable, IServiceMessageContext, WotNotification?> translate,
            Action<WotNotification> onNotification,
            CancellationToken cancellationToken,
            ArrayOf<WotResolvedEventSelectClause> captureRequirements = default,
            double? samplingInterval = null,
            bool discardOldest = true,
            PathSessionState? percentAdmission = null)
        {
            int interval = NormalizeInterval(m_options.ObserveInterval);
            var subscription = new Subscription(m_session.MessageContext.Telemetry)
            {
                DisplayName = "wot-" + Form.AffordanceName,
                PublishingEnabled = true,
                PublishingInterval = interval,
                KeepAliveCount = 10,
                LifetimeCount = 1000,
                Priority = 255
            };
            m_session.AddSubscription(subscription);
            OpcUaMonitoredItemSubscription? lifetime = null;
            try
            {
                ValidatePathSessionState(target.State);
                ValidatePathSessionState(percentAdmission);
                await subscription.CreateAsync(cancellationToken).ConfigureAwait(false);

                var item = new MonitoredItem(subscription.DefaultItem)
                {
                    StartNodeId = target.NodeId,
                    NodeClass = nodeClass,
                    AttributeId = attributeId,
                    DisplayName = Form.AffordanceName,
                    SamplingIntervalMilliseconds = samplingInterval ?? interval,
                    QueueSize = queueSize,
                    DiscardOldest = discardOldest,
                    MonitoringMode = target.State is not null
                        ? MonitoringMode.Disabled
                        : subscription.DefaultItem.MonitoringMode
                };
                if (filter is not null)
                {
                    item.Filter = filter;
                }

                void OnItemNotification(MonitoredItem monitoredItem, MonitoredItemNotificationEventArgs e)
                {
                    if (target.State is not null)
                    {
                        lifetime?.PublishPathNotification(monitoredItem, e.NotificationValue, translate);
                        return;
                    }
                    WotNotification? notification = translate(
                        monitoredItem, e.NotificationValue, CreateSourceContext());
                    if (notification is not null)
                    {
                        onNotification(notification);
                    }
                }
                item.Notification += OnItemNotification;
                lifetime = new OpcUaMonitoredItemSubscription(
                    Form, m_session, subscription, item, OnItemNotification, this, onNotification, target.State,
                    captureRequirements);

                subscription.AddItem(item);
                ValidatePathSessionState(percentAdmission);
                await subscription.ApplyChangesAsync(cancellationToken).ConfigureAwait(false);
                ValidatePathSessionState(percentAdmission);

                if (!item.Created)
                {
                    item.Notification -= OnItemNotification;
                    StatusCode status = item.Status.Error?.StatusCode ?? StatusCodes.BadMonitoredItemFilterUnsupported;
                    throw new ServiceResultException(
                        status,
                        item.Status.Error?.ToString() ?? "The server rejected the monitored item.");
                }

                await lifetime.StartPathMaintenanceAsync(cancellationToken).ConfigureAwait(false);
                return lifetime;
            }
            catch
            {
                try
                {
                    if (lifetime is not null)
                    {
                        await lifetime.StopPathMaintenanceAsync().ConfigureAwait(false);
                    }
                }
                finally
                {
                    await RemoveSubscriptionSafeAsync(subscription).ConfigureAwait(false);
                }
                throw;
            }
        }

        private async ValueTask RemoveSubscriptionSafeAsync(Subscription subscription)
        {
            try
            {
                await m_session.RemoveSubscriptionAsync(subscription, CancellationToken.None).ConfigureAwait(false);
            }
            catch (ServiceResultException)
            {
                // Best-effort server-side cleanup; the session or subscription
                // may already be unusable (for example a closed session).
            }
            subscription.Dispose();
        }

        /// <summary>
        /// Builds the event select filter from the compiled selection of
        /// WoT Binding Section 6.1.
        /// </summary>
        /// <remarks>
        /// The planner always compiles the effective selection - the eight
        /// mandatory <c>BaseEventType</c> fields when the affordance states
        /// none, the complete authored list when it states one - so this method
        /// retains that public prefix and appends private Core capture operands
        /// when the source supports occurrence capture. Resolution needs a session:
        /// a portable ExpandedNodeId and a NamespaceUri-qualified path element
        /// only become a <see cref="NodeId"/> and a <see cref="QualifiedName"/>
        /// against a namespace table, and a table exists only once a session
        /// does. An empty browse path selects the NodeId Attribute, which is
        /// the OPC 10000-9 <c>ConditionId</c> idiom; every other clause selects
        /// the Value Attribute of the Node its path reaches.
        /// </remarks>
        /// <exception cref="ServiceResultException">
        /// Thrown when a clause names a type or a namespace this session cannot
        /// resolve. Subscribing with a silently shortened field list would
        /// deliver an event whose <c>data</c> object the document does not
        /// describe.
        /// </exception>
        private EventFilter BuildEventFilter(
            ArrayOf<WotResolvedEventSelectClause> captureRequirements,
            out ArrayOf<int> captureIndexes,
            NamespaceTable? namespaceUris = null)
        {
            namespaceUris ??= m_session.NamespaceUris;
            WotEventSelection selection = Form.EventSelection ?? WotEventSelection.Default;
            var filter = new EventFilter();
            foreach (WotResolvedEventSelectClause clause in selection.Clauses)
            {
                if (!TryResolveNodeId(clause.TypeDefinitionId, out NodeId typeDefinitionId, namespaceUris))
                {
                    throw new ServiceResultException(
                        StatusCodes.BadTypeDefinitionInvalid,
                        "The event select clause names the EventType " +
                        $"'{clause.TypeDefinitionId}', which this session cannot resolve.");
                }
                var operand = new SimpleAttributeOperand
                {
                    TypeDefinitionId = typeDefinitionId,
                    AttributeId = clause.IsConditionIdSelection
                        ? Attributes.NodeId
                        : Attributes.Value,
                    BrowsePath = ResolveBrowsePath(clause, namespaceUris)
                };
                filter.SelectClauses = filter.SelectClauses.AddItem(operand);
            }
            if (captureRequirements.IsEmpty)
            {
                int index = 0;
                captureIndexes = selection.Clauses.ConvertAll(_ => index++);
            }
            else
            {
                captureIndexes = AppendRequiredEventFields(filter, captureRequirements);
            }
            return filter;
        }

        /// <summary>
        /// Resolves a select-clause browse path into qualified names against
        /// the connected session's namespace table.
        /// </summary>
        /// <remarks>
        /// The clause's parsed elements are resolved rather than the joined
        /// string, so a NamespaceUri that contains '/' - which every http
        /// NamespaceUri does - stays one element (WoT Binding Section 5.1.3).
        /// </remarks>
        /// <exception cref="ServiceResultException">
        /// Thrown when a path element names a NamespaceUri the Server's
        /// namespace table does not hold.
        /// </exception>
        private static ArrayOf<QualifiedName> ResolveBrowsePath(
            WotResolvedEventSelectClause clause, NamespaceTable namespaceUris)
        {
            ArrayOf<string> elements = clause.PathElements;
            if (elements.Count == 0)
            {
                return [];
            }
            var names = new QualifiedName[elements.Count];
            for (int ii = 0; ii < elements.Count; ii++)
            {
                names[ii] = WotBindingValueMapper.ResolveBrowseName(elements[ii], namespaceUris);
            }
            return names;
        }

        /// <summary>
        /// Projects a raw <see cref="EventFieldList"/> notification into a
        /// <see cref="WotNotification"/> deterministically. Both
        /// representations of WoT Binding Section 6.1 are built here, from one
        /// selection and one pass: the nested <c>data</c> object the Binding
        /// describes (<see cref="WotNotification.Data"/>), and the flat
        /// transport-side index keyed by the joined browse path the
        /// <em>document</em> authored (<see cref="WotNotification.EventFields"/>).
        /// Each field carries the event's own Time / ReceiveTime as its source
        /// / server timestamp so no timestamp is lost. The notification's
        /// primary <see cref="DataValue"/> wraps the Message field (or the
        /// first field, if Message was not selected) with a
        /// <see cref="StatusCodes.Good"/> status.
        /// </summary>
        /// <remarks>
        /// Building the nested object once here, rather than leaving every
        /// consumer to rebuild it from the flat index, is what keeps the two
        /// representations from drifting: a consumer that split a key on '/'
        /// would have to re-derive the member names, the state-Variable rule
        /// and the collision handling for itself.
        /// <para>
        /// The keys come from the compiled selection rather than from the
        /// resolved <see cref="SimpleAttributeOperand"/>, whose browse path
        /// renders a non-zero namespace as the connected Server's numeric
        /// index: a member name that changed with the Server's namespace table
        /// would not be the member the document describes. The two are
        /// index-aligned because the filter is built from the same selection,
        /// clause by clause.
        /// </para>
        /// </remarks>
        private WotNotification BuildEventNotification(
            WotEventSelection selection, EventFieldList eventFields, IServiceMessageContext sourceContext,
            WotCapturedEvent? captured = null)
        {
            ArrayOf<Variant> values = eventFields.EventFields;
            int count = Math.Min(selection.Clauses.Count, values.Count);

            DateTimeUtc sourceTimestamp = captured is { HasTime: true } ? captured.Time : DateTimeUtc.Now;
            DateTimeUtc serverTimestamp = captured is { HasReceiveTime: true } ? captured.ReceiveTime : DateTimeUtc.Now;
            for (int i = 0; i < count; i++)
            {
                string name = selection.Clauses[i].FieldName;
                if (captured is not { HasTime: true } &&
                    string.Equals(name, EventBrowseNames.Time, StringComparison.Ordinal) &&
                    values[i].TryGetValue(out DateTimeUtc time))
                {
                    sourceTimestamp = time;
                }
                else if (captured is not { HasReceiveTime: true } &&
                    string.Equals(name, EventBrowseNames.ReceiveTime, StringComparison.Ordinal) &&
                    values[i].TryGetValue(out DateTimeUtc receiveTime))
                {
                    serverTimestamp = receiveTime;
                }
            }

            var fields = new Dictionary<string, DataValue>(count, StringComparer.Ordinal);
            var data = new WotEventDataBuilder();
            Variant primary = Variant.Null;
            bool havePrimary = false;
            for (int i = 0; i < count; i++)
            {
                WotResolvedEventSelectClause clause = selection.Clauses[i];
                string key = FormatTransportKey(clause);
                Variant fieldValue = values[i];
                var value = new DataValue(
                    fieldValue, StatusCodes.Good, sourceTimestamp, serverTimestamp);
                // Two clauses may select the same path under different
                // EventTypes; the flat index can carry one, and the planner
                // reports the collision, so the first stated clause wins rather
                // than the last quietly replacing it.
                if (!fields.ContainsKey(key))
                {
                    fields[key] = value;
                }
                if (!data.Add(clause.MemberPath, value))
                {
                    // The planner rejects a selection whose clauses materialize
                    // into one member, so reaching this is a defect rather than
                    // an authored condition - a plan built around the planner,
                    // or a Server field list the selection does not describe. It
                    // is reported rather than dropped silently: a member that
                    // quietly kept the first value would make the notification
                    // disagree with the document that described it.
                    m_logger.EventFieldCollidesInDataObject(
                        WotEventSelectClauses.FormatMemberPath(clause.MemberPath),
                        clause.TypeDefinitionId,
                        clause.BrowsePath);
                }
                if (!havePrimary &&
                    string.Equals(
                        clause.FieldName, EventBrowseNames.Message, StringComparison.Ordinal))
                {
                    primary = fieldValue;
                    havePrimary = true;
                }
            }
            // Defensive: the implicit BaseEventType default always carries the
            // Message field, but a selection derived from a linked EventType
            // need not select it. The fallback keeps the notification meaningful
            // when it does not.
            if (!havePrimary && count > 0)
            {
                primary = values[0];
            }

            var dataValue = new DataValue(primary, StatusCodes.Good, sourceTimestamp, serverTimestamp);
            return new WotNotification(dataValue, fields, data.Build()).WithContext(sourceContext);
        }

        private ServiceMessageContext CreateSourceContext()
        {
            return new ServiceMessageContext(
                m_context.Telemetry ??
                AmbientMessageContext.Telemetry ??
                    TelemetryExtensions.InternalOnly__TelemetryHook(), m_session.Factory)
            {
                NamespaceUris = new NamespaceTable(m_session.NamespaceUris),
                ServerUris = m_session.ServerUris is { } serverUris
                    ? new StringTable(serverUris) : new StringTable(),
                MaxMessageSize = m_context.Bounds.MaxPayloadBytes
            };
        }

        /// <summary>
        /// Names the transport-side index key a clause fills: the joined browse
        /// path the document authored, or <c>ConditionId</c> for the empty path,
        /// which is the OPC 10000-9 idiom (WoT Binding Sections 6.1 and 13.3).
        /// </summary>
        /// <remarks>
        /// This is deliberately not a <c>data</c> member name. Section 6.1
        /// forbids a member name to contain the path separator, so the nested
        /// object of <see cref="WotNotification.Data"/> is what a consumer reads
        /// for the shape the Binding describes.
        /// </remarks>
        private static string FormatTransportKey(WotResolvedEventSelectClause clause)
        {
            return clause.IsConditionIdSelection
                ? WotEventSelectClauses.ConditionIdFieldName
                : clause.BrowsePath;
        }

        /// <summary>
        /// The mandatory <c>BaseEventType</c> browse names (Part 5 §6.4.2) the
        /// notification projection recognizes so an event's own Time and
        /// ReceiveTime become the notification's source and server timestamps
        /// and its Message becomes the primary value. The select clauses
        /// themselves come from the compiled selection of WoT Binding
        /// Section 6.1, not from here.
        /// </summary>
        private static class EventBrowseNames
        {
            public const string Time = "Time";
            public const string ReceiveTime = "ReceiveTime";
            public const string Message = "Message";
        }

        /// <summary>
        /// Normalizes an observe interval into a bounded millisecond publishing/sampling interval.
        /// </summary>
        private static int NormalizeInterval(TimeSpan interval)
        {
            double ms = interval.TotalMilliseconds;
            return ms > 100.0 ? (int)ms : 100;
        }

        /// <summary>
        /// Resolves a compiled-form NodeId string to a local <see cref="NodeId"/>.
        /// Plain <c>ns=</c> / <c>i=</c> / <c>s=</c> / <c>g=</c> / <c>b=</c> forms
        /// resolve without a session round-trip. A portable NodeId carrying an
        /// <c>nsu=</c> namespace URI (Part 6 §5.3.1.11) cannot be resolved by
        /// <see cref="NodeId.Parse(string)"/> alone (it always fails for that
        /// form), so it is parsed as an <see cref="ExpandedNodeId"/> and
        /// resolved against the connected session's namespace table.
        /// </summary>
        private bool TryResolveNodeId(string value, out NodeId nodeId, NamespaceTable? namespaceUris = null)
        {
            bool parsed = ExpandedNodeId.TryParse(value, out ExpandedNodeId expanded);
            if (parsed && expanded.ServerIndex != 0)
            {
                nodeId = NodeId.Null;
                return false;
            }
            if (TryParseNodeId(value, out nodeId))
            {
                return true;
            }
            if (!parsed || expanded.IsNull)
            {
                nodeId = NodeId.Null;
                return false;
            }
            nodeId = ExpandedNodeId.ToNodeId(expanded, namespaceUris ?? m_session.NamespaceUris);
            return !nodeId.IsNull;
        }

        private static bool TryParseNodeId(string value, out NodeId nodeId)
        {
            try
            {
                nodeId = NodeId.Parse(value);
                return !nodeId.IsNull;
            }
            catch (ServiceResultException)
            {
                nodeId = NodeId.Null;
                return false;
            }
            catch (FormatException)
            {
                nodeId = NodeId.Null;
                return false;
            }
            catch (ArgumentException)
            {
                // NodeId.Parse throws ArgumentException (not ServiceResultException)
                // for a portable "nsu=" / missing-identifier form; treat it the
                // same as any other unparseable text so TryResolveNodeId can fall
                // back to ExpandedNodeId + namespace table resolution.
                nodeId = NodeId.Null;
                return false;
            }
        }

        /// <summary>
        /// A running native OPC UA subscription backing an observe or event
        /// channel. Disposing it removes the monitored item's notification
        /// handler and deletes the subscription server-side (via
        /// <see cref="ISession.RemoveSubscriptionAsync"/>) before releasing the
        /// local <see cref="Subscription"/>, so no session/subscription leaks.
        /// </summary>
        private sealed partial class OpcUaMonitoredItemSubscription : IWotSubscription
        {
            /// <summary>
            /// Initializes a new <c>OpcUaMonitoredItemSubscription</c> instance.
            /// </summary>
            /// <param name="form">The form used to initialize the instance.</param>
            /// <param name="session">The session used to initialize the instance.</param>
            /// <param name="subscription">The subscription used to initialize the instance.</param>
            /// <param name="item">The monitored item used to initialize the instance.</param>
            /// <param name="handler">The handler used to initialize the instance.</param>
            /// <param name="owner">The OPC UA WoT binding channel used to initialize the instance.</param>
            /// <param name="onNotification">The on notification used to initialize the instance.</param>
            /// <param name="sessionState">The session state used to initialize the instance.</param>
            /// <param name="captureRequirements">The capture requirements used to initialize the instance.</param>
            public OpcUaMonitoredItemSubscription(
                WotCompiledForm form,
                ISession session,
                Subscription subscription,
                MonitoredItem item,
                MonitoredItemNotificationEventHandler handler,
                OpcUaWotBindingChannel owner,
                Action<WotNotification> onNotification,
                PathSessionState? sessionState,
                ArrayOf<WotResolvedEventSelectClause> captureRequirements)
            {
                Form = form;
                m_session = session;
                m_subscription = subscription;
                m_item = item;
                m_handler = handler;
                m_captureRequirements = captureRequirements;
                m_pathRefresh = sessionState is null
                    ? null
                    : new PathRefresh(this, owner, onNotification, sessionState);
            }

            public WotCompiledForm Form { get; }

            public async ValueTask DisposeAsync()
            {
                try
                {
                    await StopPathMaintenanceAsync().ConfigureAwait(false);
                }
                finally
                {
                    m_item.Notification -= m_handler;
                    try
                    {
                        await m_session.RemoveSubscriptionAsync(m_subscription, CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    catch (ServiceResultException)
                    {
                        // Best-effort server-side cleanup; the session may already
                        // be closed or the subscription already removed.
                    }
                    m_subscription.Dispose();
                }
            }

            private readonly ISession m_session;
            private readonly Subscription m_subscription;
            private MonitoredItem m_item;
            private readonly MonitoredItemNotificationEventHandler m_handler;
            private readonly ArrayOf<WotResolvedEventSelectClause> m_captureRequirements;
        }

        private readonly ISession m_session;
        private readonly WotExecutorContext m_context;
        private readonly bool m_disposeSession;
        private readonly OpcUaWotBindingOptions m_options;
        private readonly string m_nodeId;
        private readonly ILogger m_logger;
        private readonly WotEventSource? m_eventSource;
        private readonly bool m_enabledPercentForm;
        private readonly bool m_requirePercentDeadbandRangeWitness;
        private readonly bool m_trackSessionConfiguration;
    }

    /// <summary>
    /// Provides source-generated diagnostic messages for OPC UA WoT binding channel.
    /// </summary>
    internal static partial class OpcUaWotBindingChannelLog
    {
        /// <summary>
        /// Logs event select clauses that attempt to populate the same WoT data member.
        /// </summary>
        /// <param name="logger">The logger receiving the diagnostic messages.</param>
        /// <param name="memberPath">The WoT event data member receiving more than one selected field.</param>
        /// <param name="typeDefinitionId">The type definition selected by the event select clause.</param>
        /// <param name="browsePath">The qualified path selected from the source event.</param>
        [LoggerMessage(
            EventId = WotConBindingsEventIds.OpcUaWotBindingChannel + 0,
            Level = LogLevel.Error,
            Message = "The event data member '{MemberPath}' was already filled when the " +
                "select clause ({TypeDefinitionId}, '{BrowsePath}') materialized into it. " +
                "WoT Binding Section 6.1 gives a member exactly one clause, so the " +
                "notification does not carry the shape the document describes.")]
        public static partial void EventFieldCollidesInDataObject(
            this ILogger logger, string memberPath, string typeDefinitionId, string browsePath);
    }
}
