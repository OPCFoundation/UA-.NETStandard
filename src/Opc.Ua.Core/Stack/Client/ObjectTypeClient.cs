// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua
{
    /// <summary>
    /// Shares received method outcomes across application decoding and CLR projection failures.
    /// </summary>
    internal interface IReceivedCallFailure
    {
        /// <summary>
        /// Gets the received call, or null for a failure in a different service.
        /// </summary>
        CallResponse? Call { get; }

        /// <summary>
        /// Records the outcome of compensating cleanup.
        /// </summary>
        void RecordCleanup(ServiceResult result);
    }

    /// <summary>
    /// A method completed on the server, but the generated client could not project its outputs.
    /// Inspect the response rather than retrying the method.
    /// </summary>
    public sealed class MethodOutputException : ServiceResultException, IReceivedCallFailure
    {
        /// <summary>
        /// Retains the complete call result and the original conversion error.
        /// </summary>
        public MethodOutputException(CallResponse response, Exception cause)
            : this(response, cause, StatusCodes.BadUnexpectedError)
        {
        }

        /// <summary>
        /// Preserves the existing status code of a local validation failure.
        /// </summary>
        internal MethodOutputException(CallResponse response, Exception cause, StatusCode statusCode)
            : base(statusCode,
                "The method completed, but its outputs could not be converted.",
                cause ?? throw new ArgumentNullException(nameof(cause)))
        {
            Response = response ?? throw new ArgumentNullException(nameof(response));
        }

        /// <summary>
        /// Gets the response received before projecting the method's output arguments.
        /// </summary>
        public CallResponse Response { get; }

        /// <summary>
        /// Gets the outcome of releasing a resource returned by the completed method, when applicable.
        /// </summary>
        public ServiceResult? CleanupResult { get; private set; }

        /// <inheritdoc/>
        CallResponse IReceivedCallFailure.Call => Response;

        /// <inheritdoc/>
        void IReceivedCallFailure.RecordCleanup(ServiceResult result)
        {
            CleanupResult = result;
        }
    }

    /// <summary>
    /// Describes the application value contract of an opted-in client to generated proxies.
    /// </summary>
    public interface IApplicationValueDelivery
    {
        /// <summary>
        /// Gets the session to use for a method with typed structure outputs, or null
        /// if the caller must explicitly resolve encoded application values.
        /// </summary>
        /// <value>
        /// A non-owning reference. A facade returns its current target rather than itself.
        /// </value>
        ISessionClient? TypedOutputSession { get; }
    }

    /// <summary>
    /// Shared abstract base class for all source-generated OPC UA
    /// <c>ObjectType</c> client proxies.
    /// </summary>
    /// <remarks>
    /// Each generated <c>*TypeClient</c> derives from the proxy of its
    /// parent ObjectType (forming a chain that mirrors the OPC UA
    /// inheritance tree); proxies for types that derive directly from
    /// <c>BaseObjectType</c> ultimately inherit from this class. The base
    /// class holds the per-instance plumbing (session, object NodeId,
    /// telemetry) and exposes the <c>CallMethodAsync</c> helpers used by
    /// every generated wrapper.
    /// </remarks>
    public abstract class ObjectTypeClient
    {
        /// <summary>
        /// Initializes a new instance of the
        /// <see cref="ObjectTypeClient"/> class.
        /// </summary>
        /// <param name="session">
        /// The OPC UA session used to invoke methods on the wrapped
        /// object. Must not be <c>null</c>.
        /// </param>
        /// <param name="objectId">
        /// The NodeId of the Object instance whose methods this proxy
        /// forwards. May be <c>null</c> if the derived class resolves the
        /// NodeId lazily.
        /// </param>
        /// <param name="telemetry">
        /// Telemetry context for diagnostics. Must not be <c>null</c>.
        /// </param>
        protected ObjectTypeClient(
            ISessionClient session,
            NodeId objectId,
            ITelemetryContext telemetry)
        {
            Session = session ?? throw new ArgumentNullException(nameof(session));
            ObjectId = objectId;
            Telemetry = telemetry ?? throw new ArgumentNullException(nameof(telemetry));
        }

        /// <summary>
        /// Gets the underlying session used to invoke methods.
        /// </summary>
        public ISessionClient Session { get; }

        /// <summary>
        /// Gets the NodeId of the wrapped Object instance.
        /// </summary>
        public NodeId ObjectId { get; }

        /// <summary>
        /// Gets the telemetry context used for diagnostics.
        /// </summary>
        public ITelemetryContext Telemetry { get; }

        /// <summary>
        /// Verifies a borrowed custom session before each generated method and fallback dispatch.
        /// </summary>
        internal Func<bool>? ValidateOwner { get; init; }

        /// <summary>
        /// Rejects a method with typed structure outputs before it can have server-side effects
        /// when the session only delivers encoded application values.
        /// </summary>
        protected ISessionClient EnsureTypedOutputsSupported()
        {
            return RequireTypedOutputs(Session);
        }

        /// <summary>
        /// Selects the target for a typed operation before any method with side effects runs.
        /// </summary>
        /// <exception cref="ServiceResultException">The session requires explicit resolution.</exception>
        public static ISessionClient RequireTypedOutputs(ISessionClient session)
        {
            if (session == null)
            {
                throw new ArgumentNullException(nameof(session));
            }
            if (session is not IApplicationValueDelivery delivery)
            {
                return session;
            }
            return delivery.TypedOutputSession ?? throw new ServiceResultException(StatusCodes.BadNotSupported,
                "Use CallAsync and resolve the returned ExtensionObjects explicitly.");
        }

        /// <summary>
        /// Calls the method identified by <paramref name="methodId"/> on
        /// the wrapped object and returns the raw output arguments. Used
        /// by every generated proxy method.
        /// </summary>
        /// <param name="methodId">The NodeId of the method to invoke.</param>
        /// <param name="ct">Cancellation token for the request.</param>
        /// <param name="args">The boxed input arguments.</param>
        /// <returns>The output arguments returned by the server.</returns>
        /// <exception cref="ServiceResultException">
        /// Thrown if the call fails or returns a Bad status.
        /// </exception>
        protected async ValueTask<ArrayOf<Variant>> CallMethodAsync(
            NodeId methodId,
            CancellationToken ct,
            params Variant[] args)
        {
            CallResponse response = await CallOnceAsync(Session, methodId, args, handleOwner: false, ct)
                .ConfigureAwait(false);
            return ThrowOrGetOutputArguments(response);
        }

        /// <summary>
        /// Calls the method identified by <paramref name="methodId"/> on
        /// the wrapped object and returns the raw output arguments, with
        /// an interoperability fallback for non-conformant servers.
        /// </summary>
        /// <remarks>
        /// The <paramref name="methodId"/> is the type-declaration
        /// MethodId (the Method on the ObjectType). Per OPC UA Part 4
        /// (v1.04 §5.11.2.2 / v1.05.07 §5.12.2.2) a Call on an Object
        /// instance may use <b>either</b> the instance MethodId <b>or</b>
        /// the type-declaration MethodId, so this is the spec-conformant
        /// happy path and conformant servers (including this stack's own
        /// server) accept it. Some non-conformant servers only bind the
        /// method handler on the instance and reject the type-declaration
        /// MethodId with <see cref="StatusCodes.BadMethodInvalid"/>. To
        /// interoperate with those servers, the instance MethodId is
        /// resolved once via a <c>HasComponent</c> browse path, cached on
        /// this proxy, and the call is retried. Subsequent calls reuse the
        /// cached instance MethodId, so conformant servers pay no extra
        /// cost.
        /// </remarks>
        /// <param name="methodId">The type-declaration NodeId of the
        /// method to invoke.</param>
        /// <param name="methodNamespaceUri">The namespace URI of the
        /// method's browse name, used for the fallback resolution.</param>
        /// <param name="methodBrowseName">The unqualified browse name of
        /// the method, used for the fallback resolution.</param>
        /// <param name="ct">Cancellation token for the request.</param>
        /// <param name="args">The boxed input arguments.</param>
        /// <returns>The output arguments returned by the server.</returns>
        /// <exception cref="ServiceResultException">
        /// Thrown if the call fails or returns a Bad status.
        /// </exception>
        protected ValueTask<ArrayOf<Variant>> CallMethodAsync(
            NodeId methodId,
            string methodNamespaceUri,
            string methodBrowseName,
            CancellationToken ct,
            params Variant[] args)
        {
            return CallMethodAsync(Session, methodId, methodNamespaceUri, methodBrowseName, ct, args);
        }

        /// <summary>
        /// Calls a method on the session selected by typed output preflight.
        /// </summary>
        protected async ValueTask<ArrayOf<Variant>> CallMethodAsync(
            ISessionClient session,
            NodeId methodId,
            string methodNamespaceUri,
            string methodBrowseName,
            CancellationToken ct,
            params ArrayOf<Variant> args)
        {
            (_, ArrayOf<Variant> outputArguments) = await CallMethodWithStatusAsync(
                session, methodId, methodNamespaceUri, methodBrowseName, ct, args).ConfigureAwait(false);
            return outputArguments;
        }

        /// <summary>
        /// Calls a method with the same instance MethodId fallback as
        /// <see cref="CallMethodAsync(NodeId, string, string, CancellationToken, Variant[])"/>
        /// and returns its operation status separately from its output arguments.
        /// Good and Uncertain statuses are preserved. Bad statuses throw before
        /// output arguments can be interpreted; only BadMethodInvalid triggers fallback.
        /// </summary>
        /// <param name="methodId">The type-declaration MethodId.</param>
        /// <param name="methodNamespaceUri">The method browse-name namespace URI.</param>
        /// <param name="methodBrowseName">The method browse name.</param>
        /// <param name="ct">Cancellation token for the request.</param>
        /// <param name="args">The input arguments.</param>
        /// <returns>The operation status and uninterpreted output arguments.</returns>
        /// <exception cref="ServiceResultException">
        /// The service or operation returned a Bad status.
        /// </exception>
        protected ValueTask<(StatusCode CallStatus, ArrayOf<Variant> OutputArguments)> CallMethodWithStatusAsync(
            NodeId methodId,
            string methodNamespaceUri,
            string methodBrowseName,
            CancellationToken ct,
            params Variant[] args)
        {
            return CallMethodWithStatusAsync(Session, methodId, methodNamespaceUri, methodBrowseName, ct, args);
        }

        /// <summary>
        /// Keeps the checked session for both the declaration call and any instance-method fallback.
        /// </summary>
        protected internal async ValueTask<(StatusCode CallStatus, ArrayOf<Variant> OutputArguments)>
            CallMethodWithStatusAsync(
            ISessionClient session,
            NodeId methodId,
            string methodNamespaceUri,
            string methodBrowseName,
            CancellationToken ct,
            params ArrayOf<Variant> args)
        {
            CallResponse response = await CallMethodForProjectionAsync(
                session, methodId, methodNamespaceUri, methodBrowseName, ct, args).ConfigureAwait(false);
            return (response.Results[0].StatusCode, response.Results[0].OutputArguments);
        }

        /// <summary>
        /// Retains the response through projection so the caller can inspect a completed method on failure.
        /// </summary>
        protected ValueTask<CallResponse> CallMethodForProjectionAsync(
            ISessionClient session,
            NodeId methodId,
            string methodNamespaceUri,
            string methodBrowseName,
            CancellationToken ct,
            params ArrayOf<Variant> args)
        {
            return CallWithFallbackAsync(session, methodId, methodNamespaceUri, methodBrowseName, args,
                handleOwner: false, ValidateOwner, ct);
        }

        /// <summary>
        /// Shares method resolution with a handle owner. The owner must validate successful results
        /// itself so that it can release an issued handle even if the diagnostic count is wrong.
        /// </summary>
        internal async ValueTask<CallResponse> CallWithFallbackAsync(
            ISessionClient session, NodeId methodId, string methodNamespaceUri, string methodBrowseName,
            ArrayOf<Variant> args, bool handleOwner, Func<bool>? isCurrent, CancellationToken ct)
        {
            if (session == null)
            {
                throw new ArgumentNullException(nameof(session));
            }
            // Reuse a previously resolved instance MethodId if we already
            // had to fall back for this method against a non-conformant
            // server; otherwise start with the type-declaration MethodId.
            bool useCache = handleOwner || ReferenceEquals(session, Session);
            NodeId callMethodId = default;
            bool usedTypeMethodId = !useCache || !m_instanceMethodIdCache.TryGetValue(methodId, out callMethodId);
            if (usedTypeMethodId)
            {
                callMethodId = methodId;
            }

            CheckOwner();
            CallResponse response = await CallOnceAsync(session, callMethodId, args, handleOwner, ct)
                .ConfigureAwait(false);

            // Interoperability fallback: a conformant server accepts the
            // type-declaration MethodId, but a non-conformant one returns
            // Bad_MethodInvalid. Resolve the instance MethodId via
            // HasComponent, cache it, and retry once.
            if (usedTypeMethodId &&
                response.Results[0].StatusCode == StatusCodes.BadMethodInvalid)
            {
                CheckOwner();
                NodeId instanceMethodId = await ResolveChildNodeIdAsync(
                    session,
                    methodNamespaceUri,
                    methodBrowseName,
                    ct).ConfigureAwait(false);

                if (!instanceMethodId.IsNull && !instanceMethodId.Equals(methodId))
                {
                    CheckOwner();
                    if (useCache)
                    {
                        m_instanceMethodIdCache[methodId] = instanceMethodId;
                    }
                    response = await CallOnceAsync(session, instanceMethodId, args, handleOwner, ct)
                        .ConfigureAwait(false);
                }
            }

            ThrowOrGetOutputArguments(response);
            return response;

            void CheckOwner()
            {
                if (isCurrent != null && !isCurrent())
                {
                    throw new ServiceResultException(StatusCodes.BadInvalidState,
                        "The session owning the method call changed.");
                }
            }
        }

        /// <summary>
        /// Resolves the NodeId of a HasComponent-referenced Object
        /// child of the wrapped object via
        /// <c>TranslateBrowsePathsToNodeIds</c>. Used by every
        /// source-generated typed Object-child accessor (e.g.
        /// <c>AlarmConditionTypeClient.GetShelvingStateAsync</c>).
        /// Returns <see cref="NodeId.Null"/> when the server does not
        /// expose the child (Optional children, unknown namespace,
        /// BadNotFound).
        /// </summary>
        /// <param name="namespaceUri">The namespace URI in which the
        /// child's browse name lives.</param>
        /// <param name="browseName">The unqualified child browse
        /// name.</param>
        /// <param name="ct">Cancellation token.</param>
        protected ValueTask<NodeId> ResolveChildNodeIdAsync(
            string namespaceUri,
            string browseName,
            CancellationToken ct = default)
        {
            return ResolveChildNodeIdAsync(Session, namespaceUri, browseName, ct);
        }

        private async ValueTask<NodeId> ResolveChildNodeIdAsync(
            ISessionClient session, string namespaceUri, string browseName, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            int nsIdx = session.MessageContext.NamespaceUris.GetIndex(namespaceUri);
            if (nsIdx < 0)
            {
                return NodeId.Null;
            }
            var paths = ArrayOf.Wrapped(
            [
                new BrowsePath
                {
                    StartingNode = ObjectId,
                    RelativePath = new RelativePath
                    {
                        Elements = ArrayOf.Wrapped(
                        [
                            new RelativePathElement
                            {
                                ReferenceTypeId = ReferenceTypeIds.HasComponent,
                                IsInverse = false,
                                IncludeSubtypes = true,
                                TargetName = new QualifiedName(browseName, (ushort)nsIdx)
                            }
                        ])
                    }
                }
            ]);

            TranslateBrowsePathsToNodeIdsResponse response =
                await session.TranslateBrowsePathsToNodeIdsAsync(null, paths, ct)
                    .ConfigureAwait(false);
            ClientBase.ValidateResponse(response.Results, paths);
            ClientBase.ValidateDiagnosticInfos(response.DiagnosticInfos, paths);
            BrowsePathResult result = response.Results[0];
            if (result.StatusCode == StatusCodes.BadNoMatch || result.StatusCode == StatusCodes.BadNotFound)
            {
                return NodeId.Null;
            }
            if (StatusCode.IsBad(result.StatusCode))
            {
                throw ServiceResultException.Create(
                    result.StatusCode,
                    "Could not resolve child '{0}' of object '{1}'.",
                    browseName,
                    ObjectId);
            }
            if (result.Targets.Count == 0)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadUnexpectedError,
                    "Resolving child '{0}' returned success without a target.",
                    browseName);
            }
            return ExpandedNodeId.ToNodeId(
                result.Targets[0].TargetId,
                session.MessageContext.NamespaceUris);
        }

        /// <summary>
        /// Issues a single <c>Call</c> for the wrapped object and returns
        /// the validated response without throwing on a Bad operation
        /// status, so callers can inspect the status and optionally retry.
        /// </summary>
        /// <param name="session">The session selected for this method invocation.</param>
        /// <param name="methodId">The NodeId of the method to invoke.</param>
        /// <param name="ct">Cancellation token for the request.</param>
        /// <param name="args">The boxed input arguments.</param>
        /// <param name="handleOwner">Defer successful response validation to the captured handle owner.</param>
        private async ValueTask<CallResponse> CallOnceAsync(
            ISessionClient session,
            NodeId methodId,
            ArrayOf<Variant> args,
            bool handleOwner,
            CancellationToken ct)
        {
            var request = new CallMethodRequest
            {
                ObjectId = ObjectId,
                MethodId = methodId,
                InputArguments = args
            };

            ArrayOf<CallMethodRequest> requests = [request];

            if (!handleOwner && !ReferenceEquals(session, Session) &&
                !ReferenceEquals(session, EnsureTypedOutputsSupported()))
            {
                throw new ServiceResultException(StatusCodes.BadInvalidState, "The selected session has changed.");
            }
            CallResponse response = await session.CallAsync(
                null,
                requests,
                ct).ConfigureAwait(false);

            if (StatusCode.IsBad(response.ResponseHeader.ServiceResult))
            {
                throw new ServiceResultException(response.ResponseHeader.ServiceResult);
            }
            if (handleOwner && response.Results.Count != 0 && StatusCode.IsNotBad(response.Results[0].StatusCode))
            {
                return response;
            }
            ValidateCallResponse(response, requests);
            return response;
        }

        /// <summary>
        /// Preserves a completed method when only the diagnostic array is malformed.
        /// </summary>
        internal static void ValidateCallResponse(CallResponse response, ArrayOf<CallMethodRequest> requests)
        {
            ClientBase.ValidateResponse(response.Results, requests);
            try
            {
                ClientBase.ValidateDiagnosticInfos(response.DiagnosticInfos, requests);
            }
            catch (ServiceResultException ex) when (response.Results.Count == 1 &&
                StatusCode.IsNotBad(response.Results[0].StatusCode))
            {
                throw new MethodOutputException(response, ex);
            }
        }

        /// <summary>
        /// Returns the output arguments of the first (and only) Call
        /// result, or throws a <see cref="ServiceResultException"/> when
        /// the operation status is Bad.
        /// </summary>
        /// <param name="response">The validated Call response.</param>
        /// <exception cref="ServiceResultException"></exception>
        private static ArrayOf<Variant> ThrowOrGetOutputArguments(CallResponse response)
        {
            CallMethodResult result = response.Results[0];

            if (StatusCode.IsBad(result.StatusCode))
            {
                throw ServiceResultException.Create(
                    result.StatusCode,
                    0,
                    response.DiagnosticInfos,
                    response.ResponseHeader.StringTable);
            }

            return result.OutputArguments;
        }

        /// <summary>
        /// Per-proxy cache mapping a type-declaration MethodId to the
        /// instance MethodId resolved via the interoperability fallback.
        /// </summary>
        private readonly ConcurrentDictionary<NodeId, NodeId> m_instanceMethodIdCache = new();
    }
}
