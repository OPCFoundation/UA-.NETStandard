// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;

namespace Opc.Ua
{
    /// <summary>
    /// The context a node callback receives: a value source, an attribute
    /// middleware or a method binding.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Created on the stack once per operation. It carries the system context of the
    /// operation and its cancellation token, and exposes what a callback usually
    /// needs without a downcast. The session and the user identity are extension
    /// properties declared by <c>Opc.Ua.Core</c> (<c>SessionId</c>, <c>UserIdentity</c>);
    /// the server, its session and its operation context by <c>Opc.Ua.Server</c>
    /// (<c>Server</c>, <c>Session</c>, <c>ServerContext</c>, <c>RequestContext</c>).
    /// </para>
    /// <para>
    /// The context is only valid for the duration of the callback; do not keep it.
    /// </para>
    /// </remarks>
    public readonly struct NodeCallbackContext
    {
        /// <summary>
        /// Creates a context for an operation.
        /// </summary>
        /// <param name="systemContext">The system context of the operation.</param>
        /// <param name="cancellationToken">The cancellation token of the operation.</param>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="systemContext"/> is <c>null</c>.
        /// </exception>
        public NodeCallbackContext(
            ISystemContext systemContext,
            CancellationToken cancellationToken = default)
        {
            SystemContext = systemContext ?? throw new ArgumentNullException(nameof(systemContext));
            CancellationToken = cancellationToken;
        }

        /// <summary>
        /// The system context of the operation. Prefer the typed members of this
        /// context and its extension properties to a downcast.
        /// </summary>
        public ISystemContext SystemContext { get; }

        /// <summary>
        /// The cancellation token of the operation.
        /// </summary>
        public CancellationToken CancellationToken { get; }

        /// <summary>
        /// The operation context of a service call (request header values, diagnostics
        /// and deadline), or <c>null</c> for an internal operation.
        /// </summary>
        public IOperationContext? OperationContext => SystemContext as IOperationContext;

        /// <summary>
        /// The id of the user of the operation (the ClientUserId of a session,
        /// OPC 10000-5 6.4.3), or <c>null</c>.
        /// </summary>
        public string? UserId => SystemContext.UserId;

        /// <summary>
        /// The locales preferred by the caller.
        /// </summary>
        public ArrayOf<string> PreferredLocales => SystemContext.PreferredLocales;

        /// <summary>
        /// The namespace table of the address space.
        /// </summary>
        public NamespaceTable NamespaceUris => SystemContext.NamespaceUris;

        /// <summary>
        /// The type table of the address space.
        /// </summary>
        public ITypeTable TypeTable => SystemContext.TypeTable;

        /// <summary>
        /// The telemetry context.
        /// </summary>
        public ITelemetryContext Telemetry => SystemContext.Telemetry;

        /// <summary>
        /// Returns a context for the same operation with another cancellation token.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        public NodeCallbackContext WithCancellation(CancellationToken cancellationToken)
        {
            return new NodeCallbackContext(SystemContext, cancellationToken);
        }
    }
}
