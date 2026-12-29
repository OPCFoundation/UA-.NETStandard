// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua;
using Opc.Ua.Gds;
using Opc.Ua.Gds.Server;
using Opc.Ua.Gds.Server.Onboarding;
using Opc.Ua.Identity;
using Opc.Ua.Onboarding;
using Opc.Ua.Server;
using Opc.Ua.Server.Fluent;
using Opc.Ua.Server.Hosting;

namespace OnboardingRegistrar
{
    /// <summary>
    /// Creates the Part 21 onboarding registrar node manager.
    /// </summary>
    /// <remarks>
    /// The node manager has no class of its own: a <see cref="FluentNodeManagerFactory"/> takes
    /// a definition that loads the generated OPC 10000-21 model and binds its standard registrar
    /// administration instance to the injected ticket store.
    /// </remarks>
    public sealed class OnboardingRegistrarNodeManagerFactory : IAsyncNodeManagerFactory
    {
        /// <summary>
        /// Initializes a new factory.
        /// </summary>
        public OnboardingRegistrarNodeManagerFactory(
            ITicketStore ticketStore,
            IOnboardingTicketTrustProvider ticketTrustProvider,
            ICertificateManager certificateManager)
        {
            m_ticketStore = ticketStore ??
                throw new ArgumentNullException(nameof(ticketStore));
            m_ticketTrustProvider = ticketTrustProvider ??
                throw new ArgumentNullException(nameof(ticketTrustProvider));
            m_certificateManager = certificateManager ??
                throw new ArgumentNullException(nameof(certificateManager));
        }

        /// <inheritdoc/>
        public ArrayOf<string> NamespacesUris =>
        [
            Opc.Ua.Onboarding.Namespaces.OpcUaOnboarding,
            Opc.Ua.Gds.Namespaces.OpcUaGds
        ];

        /// <inheritdoc/>
        public ValueTask<IAsyncNodeManager> CreateAsync(
            INodeProviderContext server,
            ApplicationConfiguration configuration,
            CancellationToken cancellationToken = default)
        {
            server.Factory.Builder
                .AddOpcUaGds()
                .AddOpcUaOnboarding()
                .Commit();
            server.MessageContext.Factory.Builder
                .AddOpcUaGds()
                .AddOpcUaOnboarding()
                .Commit();
            var factory = new FluentNodeManagerFactory(
                definition => Define(definition, server),
                [.. NamespacesUris]);
            return factory.CreateAsync(server, configuration, cancellationToken);
        }

        /// <summary>
        /// Describes the address space of one node manager.
        /// </summary>
        private void Define(AddressSpaceDefinitionBuilder definition, INodeProviderContext server)
        {
            var ticketValidator = new OnboardingTicketValidator(m_ticketTrustProvider, server.MessageContext);
            DeviceRegistrarAuthorityTrustLists? authorityTrustLists = null;
            definition
                .AddNodes(context =>
                {
                    NodeStateCollection nodes = new NodeStateCollection()
                        .AddOpcUaGds(context)
                        .AddOpcUaOnboarding(context);
                    DeviceRegistrarState registrar =
                        nodes.OfType<DeviceRegistrarState>().Single();
                    DeviceRegistrarAdminState administration = registrar.Administration ??
                        throw new InvalidOperationException(
                            "The generated DeviceRegistrar has no Administration child.");
                    ConfigurePermissions(context, administration);
                    administration.BindToTicketStore(m_ticketStore, ticketValidator);
                    authorityTrustLists = new DeviceRegistrarAuthorityTrustLists(
                        administration, context, m_certificateManager, server, server.Telemetry);
                    return nodes;
                })
                // the authority file handlers are released after the active requests drained.
                .OnDispose(() =>
                {
                    authorityTrustLists?.Dispose();
                    return default;
                });
        }

        private static void ConfigurePermissions(
            ISystemContext context,
            DeviceRegistrarAdminState administration)
        {
            NodeId roleId = ExpandedNodeId.ToNodeId(
                Opc.Ua.Onboarding.ObjectIds.WellKnownRole_RegistrarAdmin,
                context.NamespaceUris);
            administration.RolePermissions =
            [
                new RolePermissionType
                {
                    RoleId = roleId,
                    Permissions = (uint)PermissionType.Browse
                }
            ];
            ArrayOf<RolePermissionType> methodPermissions =
            [
                new RolePermissionType
                {
                    RoleId = roleId,
                    Permissions = (uint)(PermissionType.Browse | PermissionType.Call)
                }
            ];
            administration.RegisterTickets!.RolePermissions = methodPermissions;
            administration.UnregisterTickets!.RolePermissions = methodPermissions;
        }

        private readonly ITicketStore m_ticketStore;

        /// <summary>The injected managed ticket authority policy.</summary>
        private readonly IOnboardingTicketTrustProvider m_ticketTrustProvider;

        /// <summary>The borrowed manager owns the named authority stores.</summary>
        private readonly ICertificateManager m_certificateManager;
    }

    /// <summary>
    /// Emits the demo readiness marker after the OPC UA server reaches its
    /// running state.
    /// </summary>
    public sealed class OnboardingReadyStartupTask : IServerStartupTask
    {
        /// <summary>
        /// Initializes the startup task.
        /// </summary>
        public OnboardingReadyStartupTask(string endpoint)
        {
            m_endpoint = endpoint ??
                throw new ArgumentNullException(nameof(endpoint));
        }

        /// <inheritdoc/>
        public ValueTask OnServerStartedAsync(
            IServerContext server,
            CancellationToken cancellationToken = default)
        {
            Console.WriteLine($"ONBOARDING_REGISTRAR_READY {m_endpoint}");
            return default;
        }

        private readonly string m_endpoint;
    }

    /// <summary>
    /// Grants the generated RegistrarAdmin role to the one ephemeral demo
    /// account after its username/password token has been authenticated.
    /// </summary>
    public sealed class OnboardingRegistrarAdminAugmenter : IIdentityAugmenter
    {
        /// <summary>
        /// Initializes the augmenter.
        /// </summary>
        public OnboardingRegistrarAdminAugmenter(string userName)
            : this(userName, false)
        {
        }

        /// <summary>
        /// Grants GDS administration only when a connected registrar mode explicitly selects it.
        /// </summary>
        public OnboardingRegistrarAdminAugmenter(string userName, bool gdsAdministration)
            : this(userName, gdsAdministration, false)
        {
        }

        /// <summary>
        /// Optionally lets the sample administrator report an external software manager's result.
        /// SecurityAdmin is an explicit sample role mapping, not a production software-approval policy.
        /// </summary>
        public OnboardingRegistrarAdminAugmenter(
            string userName,
            bool gdsAdministration,
            bool softwareAdministration)
        {
            m_userName = userName ??
                throw new ArgumentNullException(nameof(userName));
            m_gdsAdministration = gdsAdministration;
            m_softwareAdministration = softwareAdministration;
        }

        /// <inheritdoc/>
        public ValueTask<AuthenticationResult> AugmentAsync(
            IUserIdentity identity,
            AuthenticationContext context,
            CancellationToken ct = default)
        {
            if (context.TokenHandler is not UserNameIdentityTokenHandler userNameToken ||
                !string.Equals(
                    userNameToken.UserName,
                    m_userName,
                    StringComparison.Ordinal))
            {
                return new ValueTask<AuthenticationResult>(
                    AuthenticationResult.NotHandled);
            }
            var registrarAdmin = new Role(
                Opc.Ua.Onboarding.ObjectIds.WellKnownRole_RegistrarAdmin,
                Opc.Ua.Onboarding.BrowseNames.WellKnownRole_RegistrarAdmin);
            var augmented = new RoleBasedIdentity(
                identity,
                m_softwareAdministration
                    ? [registrarAdmin, GdsRole.DiscoveryAdmin, GdsRole.CertificateAuthorityAdmin, Role.SecurityAdmin]
                    : m_gdsAdministration
                        ? [registrarAdmin, GdsRole.DiscoveryAdmin, GdsRole.CertificateAuthorityAdmin]
                        : [registrarAdmin],
                context.MessageContext.NamespaceUris);
            return new ValueTask<AuthenticationResult>(
                AuthenticationResult.Accept(augmented));
        }

        /// <summary>The authenticated sample administrator's configured account name.</summary>
        private readonly string m_userName;

        /// <summary>Whether this account administers the sample's actual GDS directory.</summary>
        private readonly bool m_gdsAdministration;

        /// <summary>Whether the sample administrator may report an external software update result.</summary>
        private readonly bool m_softwareAdministration;
    }
}
