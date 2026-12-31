// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Server;

namespace Opc.Ua.XRegistry.Server
{
    /// <summary>
    /// Serves the xRegistry federation model (Annex B, §4.3): a resource hosted by another registry
    /// is represented locally by a proxy carrying an <c>ExternalReference</c> (an
    /// <see cref="ExpandedNodeId"/> whose <c>ServerIndex</c> names the remote OPC UA server via the
    /// <c>ServerArray</c>, and whose <c>NamespaceUri</c> + <c>Identifier</c> are the remote resource
    /// node's identity), a locator <c>ResourceUrl</c> and an immutable trusted <c>OriginRegistry</c>.
    /// The manager only verifies the remote logical Resource; the configured Registry owner durably admits and
    /// places the logical Proxy under its Group's Resource collection. Without an owner an enabled proxy is refused.
    /// </summary>
    public class XRegistryFederationNodeManager : AsyncCustomNodeManager
    {
        /// <summary>
        /// Initializes the federation node manager for the registry namespace.
        /// </summary>
        /// <param name="server">The server that owns the node manager.</param>
        /// <param name="configuration">The application configuration.</param>
        /// <param name="options">The registry server options.</param>
        public XRegistryFederationNodeManager(
            INodeProviderContext server,
            ApplicationConfiguration configuration,
            XRegistryServerOptions options)
            : base(
                server,
                configuration,
                server.Telemetry.CreateLogger<XRegistryFederationNodeManager>(),
                GetNamespaceUris(options))
        {
            XRegistryServerOptions opts = options ?? new XRegistryServerOptions();
            opts.Validate();
            m_namespaceUri = opts.RegistryNamespaceUri;
            m_publishProxy = opts.PublishFederationProxy;
            m_federatedFormat = opts.FederatedFormat;
            m_remoteEndpointUrl = opts.RemoteEndpointUrl;
            m_target = opts.FederationTarget;
            m_provider = opts.FederationProvider;
            m_owner = opts.FederationProxyOwner;
            m_proxyGroupId = opts.FederationProxyGroupId;
            m_proxyResourceId = opts.FederationProxyResourceId;
        }

        /// <summary>
        /// Verifies the configured logical Resource and asks the Registry owner to admit its Proxy.
        /// </summary>
        /// <param name="activation">The activation.</param>
        /// <param name="cancellationToken">Cancels address-space creation.</param>
        /// <exception cref="ServiceResultException">
        /// No owner is configured, the provider cannot verify the logical Resource, or the owner refuses it.
        /// </exception>
        private async ValueTask InitializeProxyAsync(
            AddressSpaceActivationContext activation,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await m_operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await XRegistryNodeManagerStartup.RunAsync(
                    InitializeAddressSpaceAsync,
                    DeleteProxyAsync,
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                m_operationGate.Release();
            }
        }

        /// <summary>
        /// Frees any resources allocated for the address space.
        /// </summary>
        /// <inheritdoc/>
        /// <param name="cancellationToken">The cancellation token passed to the asynchronous operation.</param>
        public override async ValueTask DeleteAddressSpaceAsync(CancellationToken cancellationToken = default)
        {
            await m_operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await DeleteProxyAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                m_operationGate.Release();
            }
        }

        /// <summary>
        /// Updates only the authorized locator after verifying a provider against the existing
        /// immutable origin, logical Resource and Xid binding.
        /// </summary>
        /// <param name="endpointUrl">The replacement authorized locator.</param>
        /// <param name="provider">
        /// The provider for the replacement, already trusted Session or connection policy.
        /// </param>
        /// <param name="cancellationToken">Cancels verification before the locator is changed.</param>
        /// <exception cref="ServiceResultException">The proxy is unavailable or verification fails.</exception>
        /// <exception cref="ArgumentNullException">The verification provider is null.</exception>
        /// <exception cref="ArgumentException">The replacement locator is invalid.</exception>
        public async ValueTask UpdateEndpointAsync(
            string endpointUrl,
            IXRegistryFederationProvider provider,
            CancellationToken cancellationToken = default)
        {
            if (provider is null)
            {
                throw new ArgumentNullException(nameof(provider));
            }
            cancellationToken.ThrowIfCancellationRequested();
            XRegistryFederationTarget.ValidateEndpoint(endpointUrl);
            if (!m_publishProxy)
            {
                throw new ServiceResultException(StatusCodes.BadNotSupported, "Federation is disabled.");
            }
            await m_operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!m_proxyAdmitted || m_owner is null)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadInvalidState, "The federation proxy is not published.");
                }
                await provider.VerifyLogicalResourceAsync(m_target!, endpointUrl, cancellationToken)
                    .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                ThrowUnlessAdmitted(await m_owner.RelocateFederationProxyAsync(
                    CreateRequest(endpointUrl), cancellationToken).ConfigureAwait(false));
            }
            finally
            {
                m_operationGate.Release();
            }
        }

        /// <summary>
        /// Loads the source-generated xRegistry companion model. The model is compiled into the
        /// assembly by the OPC UA model source generator, so no NodeSet2 XML is parsed at runtime.
        /// </summary>
        /// <param name="definition">The definition builder.</param>
        protected override void DefineAddressSpace(AddressSpaceDefinitionBuilder definition)
        {
            base.DefineAddressSpace(definition);
            definition
                .AddNodes(static context => new NodeStateCollection().AddOpcUaXRegistry(context))
                .Configure(InitializeProxyAsync);
        }

        /// <inheritdoc/>
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                m_operationGate.Dispose();
            }
            base.Dispose(disposing);
        }

        private async ValueTask DeleteProxyAsync(CancellationToken cancellationToken)
        {
            m_proxyAdmitted = false;
            await base.DeleteAddressSpaceAsync(cancellationToken).ConfigureAwait(false);
        }

        private async ValueTask InitializeAddressSpaceAsync(
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!m_publishProxy)
            {
                return;
            }
            IXRegistryFederationProxyOwner owner = m_owner ??
                throw new ServiceResultException(
                    StatusCodes.BadNotSupported,
                    "Federation proxy publication requires a configured Registry owner.");
            if (string.IsNullOrEmpty(Context.ServerUris.GetString(0)))
            {
                throw new ServiceResultException(
                    StatusCodes.BadServerUriInvalid, "The local ServerArray has no application identity.");
            }
            await m_provider!.VerifyLogicalResourceAsync(
                m_target!, m_remoteEndpointUrl, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            Context.ServerUris.GetIndexOrAppend(m_target!.ServerUri);

            XRegistryProxyAdmissionResult result = await owner.AdmitFederationProxyAsync(
                CreateRequest(m_remoteEndpointUrl), cancellationToken).ConfigureAwait(false);
            ThrowUnlessAdmitted(result);
            m_proxyAdmitted = true;
        }

        private XRegistryProxyAdmissionRequest CreateRequest(string endpointUrl)
        {
            return new XRegistryProxyAdmissionRequest(
                m_target!, endpointUrl, m_proxyGroupId, m_proxyResourceId, m_federatedFormat);
        }

        private static void ThrowUnlessAdmitted(XRegistryProxyAdmissionResult result)
        {
            if (result.Status != XRegistryProxyAdmissionStatus.Admitted)
            {
                throw new ServiceResultException(
                    StatusCode.IsBad(result.StatusCode) ? result.StatusCode : StatusCodes.BadInvalidState,
                    $"The Registry owner did not admit the federation proxy ({result.Status}).");
            }
        }

        private static string[] GetNamespaceUris(XRegistryServerOptions? options)
        {
            string registryNamespace = options?.RegistryNamespaceUri ?? XRegistryWellKnown.XRegistryNamespaceUri;
            return string.Equals(registryNamespace, XRegistryWellKnown.XRegistryNamespaceUri, StringComparison.Ordinal)
                ? [registryNamespace]
                : [registryNamespace, XRegistryWellKnown.XRegistryNamespaceUri];
        }

        private readonly string m_namespaceUri;
        private readonly bool m_publishProxy;
        private readonly string m_federatedFormat;
        private readonly string m_remoteEndpointUrl;
        private readonly XRegistryFederationTarget? m_target;
        private readonly IXRegistryFederationProvider? m_provider;
        private readonly IXRegistryFederationProxyOwner? m_owner;
        private readonly SemaphoreSlim m_operationGate = new(1, 1);
        private bool m_proxyAdmitted;
        private readonly string m_proxyGroupId;
        private readonly string m_proxyResourceId;
    }
}
