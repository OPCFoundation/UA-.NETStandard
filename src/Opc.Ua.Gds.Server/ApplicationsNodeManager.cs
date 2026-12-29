// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Gds.Server.Database;
using Opc.Ua.Gds.Server.Diagnostics;
using Opc.Ua.Gds.Server.Identity;
using Opc.Ua.Gds.Server.Onboarding;
using Opc.Ua.Redaction;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Server;
using Opc.Ua.Server.Fluent;
using X509AuthorityKeyIdentifierExtension = Opc.Ua.Security.Certificates.X509AuthorityKeyIdentifierExtension;

namespace Opc.Ua.Gds.Server
{
    /// <summary>
    /// A node manager for a global discovery server
    /// </summary>
    /// <remarks>
    /// <para>
    /// The GDS companion model, its loader and the fluent plumbing are
    /// source-generated from the <c>[NodeManager]</c> attribute below. The
    /// design stays owned by <c>Opc.Ua.Gds</c>, which emits the model
    /// types; this assembly only binds a manager to it. What is written by
    /// hand is the behaviour, and it all arrives in one pass:
    /// <see cref="ConfigureAsync"/> starts the certificate authorities —
    /// real I/O — and binds them, then wires everything else against the
    /// loaded model. That hook can await and carries the builder, so the
    /// I/O and the address-space work no longer need separate passes.
    /// </para>
    /// <para>
    /// The manager owns two namespaces in the order the attribute below
    /// declares them: the companion model's, which every node it loads
    /// lives in, and the application-record namespace, which the
    /// application database, the certificate-request store and every
    /// other server-owned instance mint into. The constructor points the
    /// NodeId factory at the second one, so which of them comes first is
    /// no longer part of the NodeIds this manager hands out.
    /// </para>
    /// <para>
    /// The model ships its <c>AuthorizationServices</c> and
    /// <c>KeyCredentialManagement</c> folders empty. The GDS fills the
    /// first with a <c>Default</c> service, created and wired together in
    /// the <c>Configure</c> pass through the builder's node-creation
    /// surface. A host that adds further services later wires each through
    /// <see cref="ConfigureAuthorizationService"/> or
    /// <see cref="ConfigureKeyCredentialServiceAsync"/>;
    /// that is a direct call rather than an
    /// <c>AddBehaviourToPredefinedNodeAsync</c> override, because the
    /// fluent lifecycle hooks are keyed by NodeId and cannot name a node
    /// that does not exist yet.
    /// </para>
    /// </remarks>
    [NodeManager(
        NamespaceUri = Namespaces.OpcUaGds,
        AdditionalNamespaceUris = [ApplicationsNamespaceUri],
        GenerateFactory = false,
        GenerateDefaultConstructor = false)]
    public partial class ApplicationsNodeManager : INodeManagerReadinessNotification
    {
        /// <summary>
        /// Namespace the GDS mints application records, certificate
        /// requests and other server-owned instance NodeIds in.
        /// </summary>
        public const string ApplicationsNamespaceUri =
            "http://opcfoundation.org/UA/GDS/applications/";

        /// <summary>
        /// Browse name of the authorization service the GDS materialises
        /// under the model's <c>AuthorizationServices</c> folder, which
        /// the companion model itself ships empty.
        /// </summary>
        public const string DefaultAuthorizationServiceName = "Default";

        /// <summary>
        /// Gets or sets the trust-list manager for named store access.
        /// </summary>
        public ICertificateTrustListManager? TrustListManager { get; set; }

        /// <summary>
        /// Gets or sets the optional device-onboarding gate for certificate requests and delivery.
        /// Configure before loading the address space. A known onboarding relation must pass this gate;
        /// unrelated applications retain the existing GDS role and privilege checks.
        /// </summary>
        public IDeviceRegistrarCertificateAuthorization? DeviceRegistrarCertificateAuthorization { get; set; }

        private readonly NodeId m_directoryId;
        private readonly NodeId m_defaultApplicationGroupId;
        private readonly NodeId m_defaultHttpsGroupId;
        private readonly NodeId m_defaultUserTokenGroupId;

        /// <summary>
        /// Initializes the node manager.
        /// </summary>
        public ApplicationsNodeManager(
            INodeProviderContext server,
            ApplicationConfiguration configuration,
            IApplicationsDatabase database,
            ICertificateRequest request,
            ICertificateGroup certificateGroupFactory,
            bool autoApprove = false)
            // null adopts DefaultNamespaceUris(): the companion model's
            // namespace, then the application-record one.
            : this(server, configuration, namespaceUris: null)
        {
            // Application records, certificate requests and the certificate
            // groups a deployment adds are the server's own instances, so
            // they are minted into the application-record namespace rather
            // than into the model's, which is this manager's first one.
            // Counter identifiers because those instances are registered and
            // unregistered under repeating names, and Counter is the only
            // mode that stays unique when a browse path repeats.
            NodeIdFactory = NodeIdFactory
                .WithMode(NodeIdAssignmentMode.Counter)
                .WithDefaultNamespaceIndex(ApplicationsNamespaceIndex);

            m_configuration = configuration;
            // get the configuration for the node manager.
            m_globalDiscoveryServerConfiguration =
                configuration.ParseExtension<GlobalDiscoveryServerConfiguration>()
                ?? new GlobalDiscoveryServerConfiguration();
            AliasNameAggregationEnabled =
                m_globalDiscoveryServerConfiguration.EnableAliasNameAggregation;
            LdsImport = m_globalDiscoveryServerConfiguration.LdsImport;

            // use suitable defaults if no configuration exists.

            string? defaultSubjectNameContext = m_globalDiscoveryServerConfiguration.DefaultSubjectNameContext;
            if (!string.IsNullOrEmpty(defaultSubjectNameContext) &&
                defaultSubjectNameContext![0] != ',')
            {
                m_globalDiscoveryServerConfiguration.DefaultSubjectNameContext =
                    "," + defaultSubjectNameContext;
            }

            m_directoryId = ExpandedNodeId.ToNodeId(ObjectIds.Directory, Server.NamespaceUris);
            m_defaultApplicationGroupId = ExpandedNodeId.ToNodeId(
                ObjectIds.Directory_CertificateGroups_DefaultApplicationGroup,
                Server.NamespaceUris);
            m_defaultHttpsGroupId = ExpandedNodeId.ToNodeId(
                ObjectIds.Directory_CertificateGroups_DefaultHttpsGroup,
                Server.NamespaceUris);
            m_defaultUserTokenGroupId = ExpandedNodeId.ToNodeId(
                ObjectIds.Directory_CertificateGroups_DefaultUserTokenGroup,
                Server.NamespaceUris);

            m_autoApprove = autoApprove;
            m_database = database;
            m_request = request;
            ClientCertificateBoundRequestStore = request as IClientCertificateBoundCertificateRequestStore;
            m_certificateGroupFactory = certificateGroupFactory;
            m_ownedCertificateGroups = [];
            m_certificateGroups = [];

            try
            {
                ServerOnNetwork[]? results = m_database.QueryServers(
                    0,
                    5,
                    null!,
                    null!,
                    null!,
                    default,
                    out DateTimeUtc lastResetTime);
                m_logger.QueryServersReturned(results?.Length ?? 0);

                if (results != null)
                {
                    foreach (ServerOnNetwork result in results)
                    {
                        m_logger.ServerFound(result.DiscoveryUrl);
                    }
                }
            }
            catch (Exception e)
            {
                m_logger.CouldNotConnectToDatabase(e);

                Exception? ie = e.InnerException;

                while (ie != null)
                {
                    m_logger.Exception(ie);
                    ie = ie.InnerException;
                }

                m_logger.InitializeDatabaseTables();
                m_database.Initialize();

                m_logger.DatabaseInitialized();
            }
        }

        // Everything the Directory object, its certificate groups and
        // the authorization service need is resolved against the
        // loaded address space here, once, from the source-generated
        // CreateAddressSpaceAsync.
        /// <summary>
        /// Brings the GDS up and binds its handlers to the loaded model.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="builder"/> compares equal to <see langword="null"/>.
        /// </exception>
        /// <remarks>
        /// <para>
        /// One pass. The certificate authorities are real I/O — opening
        /// stores, creating CA certificates — and everything else resolves
        /// against the address space, but both can live here because this
        /// hook can await and carries the builder.
        /// </para>
        /// <para>
        /// Every lookup resolves eagerly and throws
        /// <see cref="ServiceResultException"/> when it fails, so a model
        /// that no longer matches the code is reported at startup rather
        /// than as a <c>Bad_NotImplemented</c> on the first call.
        /// </para>
        /// <para>
        /// Subclasses that add their own wiring should override this and
        /// await <c>base.ConfigureAsync(builder, cancellationToken)</c>
        /// first; the builder is sealed once the generated
        /// <c>CreateAddressSpaceAsync</c> finishes.
        /// </para>
        /// </remarks>
        /// <param name="builder">The active fluent builder.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        protected override async ValueTask ConfigureAsync(
            INodeManagerBuilder builder,
            CancellationToken cancellationToken)
        {
            if (builder == null)
            {
                throw new ArgumentNullException(nameof(builder));
            }

            m_certTypeMap = s_certificateTypeMap;
            m_database.NamespaceIndex = ApplicationsNamespaceIndex;
            CertificateRequestStore.NamespaceIndex = ApplicationsNamespaceIndex;

            await InitializeCertificateGroupsAsync(builder).ConfigureAwait(false);

            INodeBuilder<CertificateDirectoryState> directory =
                builder.Node<CertificateDirectoryState>(m_directoryId);

            ConfigureDirectoryServices(directory);
            ConfigureCertificateGroups(directory);

            // Created and wired in one place: the builder's Add surface
            // stages the node, finalises its NodeIds before handing it back,
            // and registers it once this pass returns.
            ConfigureAuthorizationService(EnsureDefaultAuthorizationService(builder));
        }

        /// <inheritdoc/>
        public ValueTask OnServerReadyAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // First, because it knows which records must not be read for AliasNames.
            InitializeLdsImport();
            TaskCompletionSource<bool> operation = BeginAliasNameOperation();
            try
            {
                InitializeAliasNameAggregation();
            }
            finally
            {
                CompleteAliasNameOperation(operation);
            }
            return default;
        }

        /// <summary>
        /// Wires the methods of the <c>Directory</c> object
        /// (OPC 10000-12 §7.5 - §7.8).
        /// </summary>
        private void ConfigureDirectoryServices(
            INodeBuilder<CertificateDirectoryState> directory)
        {
            // Services without a self-administration grant: these carry
            // no application id a caller could own, so the handlers apply
            // the plain role checks themselves.
            Method<QueryServersMethodState>(directory, BrowseNames.QueryServers)
                .OnCall = OnQueryServers;
            Method<QueryApplicationsMethodState>(directory, BrowseNames.QueryApplications)
                .OnCall = OnQueryApplications;
            Method<RegisterApplicationMethodState>(directory, BrowseNames.RegisterApplication)
                .OnCall = OnRegisterApplicationAsync;
            Method<RevokeCertificateMethodState>(directory, BrowseNames.RevokeCertificate)
                .OnCall = OnRevokeCertificateAsync;
            Method<CheckRevocationStatusMethodState>(directory, BrowseNames.CheckRevocationStatus)
                .OnCall = (context, method, objectId, certificate) => OnCheckRevocationStatusAsync(
                    context.SystemContext, method, objectId, certificate, context.CancellationToken);

            // Services an application may invoke for its own record. The
            // permission hooks add the SelfAdmin role while the method's
            // RolePermissions are read, so the stack's access check lets
            // the owning application through before the handler runs.
            SelfAdministered<UpdateApplicationMethodState>(
                    directory, BrowseNames.UpdateApplication)
                .OnCall = (context, method, objectId, application) =>
                    new ValueTask<UpdateApplicationMethodStateResult>(
                        OnUpdateApplication(context.SystemContext, method, objectId, application));
            SelfAdministered<UnregisterApplicationMethodState>(
                    directory, BrowseNames.UnregisterApplication)
                .OnCall = OnUnregisterApplicationAsync;
            SelfAdministered<FindApplicationsMethodState>(
                    directory, BrowseNames.FindApplications)
                .OnCall = OnFindApplications;
            SelfAdministered<GetApplicationMethodState>(
                    directory, BrowseNames.GetApplication)
                .OnCall = OnGetApplication;
            OnboardingCertificateMethod<StartNewKeyPairRequestMethodState>(
                    directory, BrowseNames.StartNewKeyPairRequest)
                .OnCall = (
                    context,
                    method,
                    objectId,
                    applicationId,
                    certificateGroupId,
                    certificateTypeId,
                    subjectName,
                    domainNames,
                    privateKeyFormat,
                    privateKeyPassword) => OnStartNewKeyPairRequestAsync(
                        context.SystemContext,
                        method,
                        objectId,
                        applicationId,
                        certificateGroupId,
                        certificateTypeId,
                        subjectName,
                        domainNames,
                        privateKeyFormat,
                        privateKeyPassword,
                        context.CancellationToken);
            OnboardingCertificateMethod<StartSigningRequestMethodState>(
                    directory, BrowseNames.StartSigningRequest)
                .OnCall = (context, method, objectId, applicationId, certificateGroupId, certificateTypeId, certificateRequest) =>
                    OnStartSigningRequestAsync(
                        context.SystemContext,
                        method,
                        objectId,
                        applicationId,
                        certificateGroupId,
                        certificateTypeId,
                        certificateRequest,
                        context.CancellationToken);
            OnboardingCertificateMethod<FinishRequestMethodState>(
                    directory, BrowseNames.FinishRequest)
                .OnCall = (context, method, objectId, applicationId, requestId) => OnFinishRequestAsync(
                    context.SystemContext, method, objectId, applicationId, requestId, context.CancellationToken);
            SelfAdministered<GetCertificateGroupsMethodState>(
                    directory, BrowseNames.GetCertificateGroups)
                .OnCall = (context, method, objectId, applicationId) =>
                {
                    ArrayOf<NodeId> certificateGroupIds = default;
                    ServiceResult result = OnGetCertificateGroups(
                        context.SystemContext, method, objectId, applicationId, ref certificateGroupIds);
                    return new ValueTask<GetCertificateGroupsMethodStateResult>(
                        new GetCertificateGroupsMethodStateResult
                        {
                            ServiceResult = result,
                            CertificateGroupIds = certificateGroupIds
                        });
                };
            OnboardingCertificateMethod<GetTrustListMethodState>(
                    directory, BrowseNames.GetTrustList)
                .OnCall = (context, method, objectId, applicationId, certificateGroupId) => OnGetTrustListAsync(
                    context.SystemContext, method, objectId, applicationId, certificateGroupId, context.CancellationToken);
            SelfAdministered<GetCertificateStatusMethodState>(
                    directory, BrowseNames.GetCertificateStatus)
                .OnCall = (context, method, objectId, applicationId, certificateGroupId, certificateTypeId) =>
                {
                    bool updateRequired = false;
                    ServiceResult result = OnGetCertificateStatus(
                        context.SystemContext,
                        method,
                        objectId,
                        applicationId,
                        certificateGroupId,
                        certificateTypeId,
                        ref updateRequired);
                    return new ValueTask<GetCertificateStatusMethodStateResult>(
                        new GetCertificateStatusMethodStateResult
                        {
                            ServiceResult = result,
                            UpdateRequired = updateRequired
                        });
                };
            OnboardingCertificateMethod<GetCertificatesMethodState>(
                    directory, BrowseNames.GetCertificates)
                .OnCall = (context, method, objectId, applicationId, certificateGroupId) => OnGetCertificatesAsync(
                    context.SystemContext, method, objectId, applicationId, certificateGroupId, context.CancellationToken);
        }

        /// <summary>
        /// Publishes the state of the three certificate groups the model
        /// declares. The groups are already bound to their nodes by
        /// <see cref="InitializeCertificateGroupsAsync"/>, which is what
        /// gives them the ids this pass looks them up by.
        /// </summary>
        /// <param name="directory">The <c>Directory</c> object.</param>
        private void ConfigureCertificateGroups(
            INodeBuilder<CertificateDirectoryState> directory)
        {
            INodeBuilder<CertificateGroupFolderState> groups =
                directory.Child<CertificateGroupFolderState>(
                    GdsName(BrowseNames.CertificateGroups));

            ConfigureCertificateGroup(
                groups,
                Ua.BrowseNames.DefaultApplicationGroup,
                m_defaultApplicationGroupId,
                Ua.ObjectTypeIds.ApplicationCertificateType);
            ConfigureCertificateGroup(
                groups,
                Ua.BrowseNames.DefaultHttpsGroup,
                m_defaultHttpsGroupId,
                Ua.ObjectTypeIds.HttpsCertificateType);
            ConfigureCertificateGroup(
                groups,
                Ua.BrowseNames.DefaultUserTokenGroup,
                m_defaultUserTokenGroupId,
                Ua.ObjectTypeIds.UserCertificateType);
        }

        /// <summary>
        /// Publishes one predefined certificate group's certificate types
        /// and marks its trust list writeable.
        /// </summary>
        /// <param name="groups">The <c>CertificateGroups</c> folder.</param>
        /// <param name="browseName">Browse name of the group node.</param>
        /// <param name="groupId">
        /// NodeId the configured group registers itself under.
        /// </param>
        /// <param name="fallbackCertificateType">
        /// Concrete certificate type to advertise when the deployment
        /// does not configure this group at all.
        /// </param>
        private void ConfigureCertificateGroup(
            INodeBuilder<CertificateGroupFolderState> groups,
            string browseName,
            NodeId groupId,
            NodeId fallbackCertificateType)
        {
            INodeBuilder<CertificateGroupState> group =
                groups.Child<CertificateGroupState>(new QualifiedName(browseName));

            // OPC 10000-12 §7.8.2 requires CertificateTypes to list the
            // concrete types that can be requested through the group,
            // while the model declares the abstract base type. The
            // configured group knows what it can actually issue; without
            // one, fall back to the concrete type of this group.
            ArrayOf<NodeId> certificateTypes;
            if (m_certificateGroups.TryGetValue(
                groupId,
                out ICertificateGroup? certificateGroup))
            {
                certificateTypes = [.. certificateGroup.CertificateTypes];
            }
            else
            {
                certificateTypes = [fallbackCertificateType];
            }
            group.Node.CertificateTypes!.Value = certificateTypes;

            // OPC 10000-12 §7.8.2.1: a TrustList that supports
            // CloseAndUpdate / AddCertificate / RemoveCertificate is
            // writeable; Writable / UserWritable advertise the capability
            // while the role-based access on the individual methods
            // enforces who may actually mutate the trust list.
            TrustListState trustList = group
                .Child<TrustListState>(new QualifiedName(Ua.BrowseNames.TrustList))
                .Node;
            trustList.LastUpdateTime!.Value = DateTime.UtcNow;
            trustList.Writable!.Value = true;
            trustList.UserWritable!.Value = true;
        }

        /// <summary>
        /// Binds an initialized certificate group to the address space:
        /// its group node, its trust list, and the trust-list handler that
        /// serves the group's certificate stores. Creates the group node
        /// first for a group the model does not predefine.
        /// </summary>
        /// <remarks>
        /// This is where a group learns the NodeId it is addressed by, which
        /// is why it runs in the <c>Configure</c> pass rather than alongside
        /// the group's own startup: for a group the model does not predefine
        /// the id does not exist until the node is staged.
        /// </remarks>
        /// <param name="builder">The active fluent builder.</param>
        /// <param name="certificateGroup">The group to bind.</param>
        protected void SetCertificateGroupNodes(
            INodeManagerBuilder builder,
            ICertificateGroup certificateGroup)
        {
            certificateGroup.DefaultTrustList = null!;
            string groupId = certificateGroup.Configuration.Id!;

            if (string.Equals(groupId, "DefaultHttpsGroup", StringComparison.OrdinalIgnoreCase))
            {
                certificateGroup.Id = m_defaultHttpsGroupId;
                certificateGroup.DefaultTrustList = FindPredefinedNode<TrustListState>(
                    ExpandedNodeId.ToNodeId(
                        ObjectIds.Directory_CertificateGroups_DefaultHttpsGroup_TrustList,
                        Server.NamespaceUris
                    ))!;
            }
            else if (string.Equals(groupId, "DefaultUserTokenGroup", StringComparison.OrdinalIgnoreCase))
            {
                certificateGroup.Id = m_defaultUserTokenGroupId;
                certificateGroup.DefaultTrustList = FindPredefinedNode<TrustListState>(
                    ExpandedNodeId.ToNodeId(
                        ObjectIds.Directory_CertificateGroups_DefaultUserTokenGroup_TrustList,
                        Server.NamespaceUris
                    ))!;
            }
            else if (string.Equals(groupId, "Default", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(groupId, "DefaultApplicationGroup", StringComparison.OrdinalIgnoreCase))
            {
                certificateGroup.Id = m_defaultApplicationGroupId;
                certificateGroup.DefaultTrustList = FindPredefinedNode<TrustListState>(
                    ExpandedNodeId.ToNodeId(
                        ObjectIds.Directory_CertificateGroups_DefaultApplicationGroup_TrustList,
                        Server.NamespaceUris
                    ))!;
            }
            else
            {
                // Create a new custom certificate group node in the address space
                // for any group whose Id does not match one of the three predefined groups.
                var customGroupNode = new CertificateGroupState(null);
                customGroupNode.Create(
                    SystemContext,
                    NodeId.Null,
                    new QualifiedName(groupId, ApplicationsNamespaceIndex),
                    new LocalizedText(groupId),
                    assignNodeIds: false);

                customGroupNode.CertificateTypes?.Value = [.. certificateGroup.CertificateTypes];

                // Staging the subtree through the builder attaches it to the
                // folder, sheds the namespace-0 declaration ids the whole
                // subtree still carries — Create ran with a null NodeId and
                // assignNodeIds: false — for ids minted in the
                // application-record namespace, and registers it once this
                // pass returns. The ids are final by the time Add hands the
                // node back, which is what lets the group key off one.
                CertificateGroupState addedGroupNode = builder
                    .Add(
                        customGroupNode,
                        ExpandedNodeId.ToNodeId(
                            ObjectIds.Directory_CertificateGroups,
                            Server.NamespaceUris))
                    .Node;

                certificateGroup.Id = addedGroupNode.NodeId;
                certificateGroup.DefaultTrustList = addedGroupNode.TrustList!;

                m_logger.CreatedCustomCertificateGroupNode(groupId, certificateGroup.Id);
            }

            if (certificateGroup.DefaultTrustList == null)
            {
                return;
            }

            var trustList = new TrustList(
                certificateGroup.DefaultTrustList,
                new CertificateStoreIdentifier(certificateGroup.Configuration.TrustedListPath!),
                new CertificateStoreIdentifier(certificateGroup.Configuration.IssuerListPath!),
                new TrustList.SecureAccess(HasTrustListAccess),
                // the group trust list is shared by all applications of
                // the group: SelfAdmin / ApplicationAdmin may only read it.
                new TrustList.SecureAccess(
                    (context, _) => AuthorizationHelper.HasTrustListWriteAccess(context)),
                Server.Telemetry,
                coordinator: null,
                maxTrustListSize: 0,
                TrustList.DefaultMaxTrustListSizeSafetyCeiling,
                StoreResolver);
            if (DeviceRegistrarCertificateAuthorization != null)
            {
                trustList.SetReadAuthorization(AuthorizeOnboardingTrustListReadAsync);
                ConfigureOnboardingTrustListMethods(certificateGroup.DefaultTrustList);
            }
            if (!string.Equals(groupId, "DefaultHttpsGroup", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(groupId, "DefaultUserTokenGroup", StringComparison.OrdinalIgnoreCase))
            {
                // OPC 10000-12 §7.8.2.5/§7.8.2.6: certificates written to an
                // ApplicationCertificateType TrustList are validated with the
                // OPC 10000-4 process. Issuers and CRLs come from the group's
                // own TrustList content; the GDS security configuration only
                // supplies the validation rules.
                trustList.SetCertificateValidation(m_configuration.SecurityConfiguration);
            }
            trustList.SetAuditEventServer(Server);
            certificateGroup.DefaultTrustList.Handle = trustList;
        }

        /// <summary>
        /// Materialises the <c>Default</c> authorization service the model's
        /// <c>AuthorizationServices</c> folder ships empty, and hands it back
        /// for wiring.
        /// </summary>
        /// <remarks>
        /// Creating it through the builder rather than registering it by hand
        /// is what lets creation and wiring live together in <c>Configure</c>:
        /// the node is staged, its NodeIds are final by the time the builder
        /// returns, and it is registered after the pass. The declaration ids
        /// its children carry — <c>Create</c> is called with
        /// <c>assignNodeIds: false</c> — are rebased by the same staging pass.
        /// </remarks>
        /// <param name="builder">The active fluent builder.</param>
        /// <returns>The service to wire, existing or newly created.</returns>
        private AuthorizationServiceState EnsureDefaultAuthorizationService(
            INodeManagerBuilder builder)
        {
            ushort namespaceIndex = NamespaceIndex;
            var folderId = new NodeId(Objects.AuthorizationServices, namespaceIndex);
            var browseName = new QualifiedName(DefaultAuthorizationServiceName, namespaceIndex);

            // A deployment may have contributed its own Default already.
            if (FindPredefinedNode<BaseObjectState>(folderId)?
                    .FindChild(SystemContext, browseName) is AuthorizationServiceState existing)
            {
                return existing;
            }

            AuthorizationServiceState service = CreateDefaultAuthorizationService(
                null,
                SystemContext,
                namespaceIndex,
                browseName);

            return builder.Add(service, folderId).Node;
        }

        private AuthorizationServiceState CreateDefaultAuthorizationService(
            NodeState? folder,
            ISystemContext context,
            ushort namespaceIndex,
            QualifiedName browseName)
        {
            var service = new AuthorizationServiceState(folder);

            service.Create(
                context,
                new NodeId("AuthorizationServices/Default", namespaceIndex),
                browseName,
                new LocalizedText("Default"),
                false);

            // ServiceUri, ServiceCertificate and the mandatory GetServiceDescription method
            // are created automatically by the source-generated AuthorizationServiceState.
            // The Optional method children must be added explicitly using the generated
            // Add* helpers; the Configure pass wires their OnCall handlers afterwards.
            service
                .AddRequestAccessToken(context)
                .AddStartRequestToken(context)
                .AddFinishRequestToken(context)
                .AddRefreshToken(context);

            service.ServiceUri!.Value = m_configuration.ApplicationUri ?? string.Empty;
            service.ServiceCertificate!.Value = ByteString.Empty;
            service.UserTokenPolicies?.Value = m_configuration.ServerConfiguration?.UserTokenPolicies ?? default;

            return service;
        }

        /// <summary>
        /// Wires an <c>AuthorizationService</c> object (OPC 10000-12 §7.10).
        /// The GDS calls this from its <c>Configure</c> pass for the
        /// <c>Default</c> service it materialises itself; a host that adds
        /// further services to the folder at runtime calls it for each.
        /// </summary>
        /// <param name="authServiceNode">The service object to wire.</param>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="authServiceNode"/> compares equal to <see langword="null"/>.
        /// </exception>
        protected void ConfigureAuthorizationService(AuthorizationServiceState authServiceNode)
        {
            if (authServiceNode == null)
            {
                throw new ArgumentNullException(nameof(authServiceNode));
            }

            authServiceNode.GetServiceDescription!.OnCall = OnGetServiceDescription;
            authServiceNode.RequestAccessToken?.OnCall = OnRequestAccessTokenAsync;
            authServiceNode.StartRequestToken?.OnCall = OnStartRequestTokenAsync;
            authServiceNode.FinishRequestToken?.OnCall = OnFinishRequestTokenAsync;
            authServiceNode.RefreshToken?.OnCall = OnRefreshTokenAsync;
        }

        /// <summary>
        /// Wires a <c>KeyCredentialService</c> object contributed by the
        /// host (OPC 10000-12 §7.9). Unlike the <c>Directory</c>, these
        /// instances are not part of the companion model, so they are
        /// wired as they are registered rather than from
        /// <see cref="ConfigureAsync"/>.
        /// </summary>
        /// <param name="service">The service object to wire.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="service"/> compares equal to <see langword="null"/>.
        /// </exception>
        protected async ValueTask ConfigureKeyCredentialServiceAsync(
            KeyCredentialServiceState service,
            CancellationToken cancellationToken = default)
        {
            if (service == null)
            {
                throw new ArgumentNullException(nameof(service));
            }

            NodeManagerBuilder builder = CreateFluentBuilder(NamespaceIndex);
            ConfigureKeyCredentialService(builder, service);
            await builder.SealAsync(cancellationToken).ConfigureAwait(false);
        }

        private void ConfigureKeyCredentialService(
            INodeManagerBuilder builder,
            KeyCredentialServiceState service)
        {
            // As on the Directory, the self-administration grant is what
            // lets an application manage its own credentials.
            SelfAdministered(builder.Node(service.StartRequest!))
                .OnCall = OnKeyCredentialStartRequestAsync;
            SelfAdministered(builder.Node(service.FinishRequest!))
                .OnCall = OnKeyCredentialFinishRequestAsync;

            // Revoke is an optional child of KeyCredentialServiceType.
            if (service.Revoke != null)
            {
                SelfAdministered(builder.Node(service.Revoke))
                    .OnCall = OnKeyCredentialRevokeAsync;
            }
        }

        /// <summary>
        /// Resolves a method of the <c>Directory</c> object by browse name.
        /// </summary>
        /// <typeparam name="TMethod">
        /// The generated method state the child must be assignable to.
        /// </typeparam>
        private TMethod Method<TMethod>(
            INodeBuilder<CertificateDirectoryState> directory,
            string browseName)
            where TMethod : MethodState
        {
            return directory.Child<TMethod>(GdsName(browseName)).Node;
        }

        /// <summary>
        /// As <see cref="Method{TMethod}"/>, and additionally grants the
        /// SelfAdmin role on the resolved method so an application can
        /// invoke it for its own record.
        /// </summary>
        /// <typeparam name="TMethod">
        /// The generated method state the child must be assignable to.
        /// </typeparam>
        private TMethod SelfAdministered<TMethod>(
            INodeBuilder<CertificateDirectoryState> directory,
            string browseName)
            where TMethod : MethodState
        {
            return SelfAdministered(directory.Child<TMethod>(GdsName(browseName)));
        }

        /// <summary>
        /// Grants the SelfAdmin role on an already-resolved method.
        /// </summary>
        /// <typeparam name="TMethod">The method's state type.</typeparam>
        private TMethod SelfAdministered<TMethod>(INodeBuilder<TMethod> method)
            where TMethod : MethodState
        {
            return method
                .OnReadRolePermissions(OnAddSelfAdminRolePermissions)
                .OnReadUserRolePermissions(OnAddSelfAdminUserRolePermissions)
                .Node;
        }

        /// <summary>
        /// Qualifies a browse name of the GDS companion model.
        /// </summary>
        private QualifiedName GdsName(string browseName)
        {
            return new QualifiedName(browseName, NamespaceIndex);
        }

        /// <summary>
        /// The index of the namespace the GDS mints its own instances in
        /// (<see cref="ApplicationsNamespaceUri"/>), as opposed to
        /// <see cref="AsyncCustomNodeManager.NamespaceIndex"/>, which every node
        /// of the loaded companion model lives in.
        /// </summary>
        /// <remarks>
        /// Resolved through the namespace table rather than read off a fixed
        /// position in <c>NamespaceIndexes</c>, so that a subclass owning
        /// further namespaces can order them as it likes.
        /// </remarks>
        public ushort ApplicationsNamespaceIndex
            => (ushort)Server.NamespaceUris.GetIndex(ApplicationsNamespaceUri);

        private NodeId GetTrustListId(NodeId certificateGroupId)
        {
            if (certificateGroupId.IsNull)
            {
                certificateGroupId = m_defaultApplicationGroupId;
            }

            if (m_certificateGroups.TryGetValue(
                certificateGroupId,
                out ICertificateGroup? certificateGroup))
            {
                return certificateGroup.DefaultTrustList?.NodeId ?? default;
            }

            return default;
        }

        private bool? GetCertificateStatus(NodeId certificateGroupId, NodeId certificateTypeId)
        {
            if (m_certificateGroups.TryGetValue(
                certificateGroupId,
                out ICertificateGroup? certificateGroup))
            {
                if (!certificateTypeId.IsNull &&
                    !certificateGroup.CertificateTypes.Contains(certificateTypeId))
                {
                    return null;
                }
                return certificateGroup.UpdateRequired;
            }

            return null;
        }

        /// <summary>
        /// Builds the issuer-certificate chain for a newly issued
        /// <paramref name="certificate"/> per OPC 10000-12 §7.6.6.
        /// </summary>
        /// <remarks>
        /// The chain is returned in leaf-to-root order, excluding the leaf
        /// itself. The immediate issuing CA is always included. The
        /// in-memory <see cref="ICertificateGroup.Certificates"/> map is
        /// used as the additional chain-building candidate set so the
        /// helper does not contend with concurrent
        /// <c>SigningRequestAsync</c> / <c>NewKeyPairRequestAsync</c>
        /// writes against the CertificateGroup's AuthoritiesStore. The
        /// stores of the group are only read if a CA of the group has an
        /// issuer itself.
        /// </remarks>
        internal async ValueTask<ArrayOf<ByteString>> BuildIssuerCertificateChainAsync(
            Certificate certificate,
            ICertificateGroup certificateGroup,
            NodeId certificateTypeNodeId,
            CancellationToken cancellationToken)
        {
            var issuerChain = new List<ByteString>();
            var clones = new List<X509Certificate2>();

            try
            {
                var candidates = new X509Certificate2Collection();
                bool hasParent = false;

                // Use the in-memory CA cert(s) the CertificateGroup
                // already exposes; clone the byte arrays so the chain
                // build holds independent X509Certificate2 handles.
                foreach (KeyValuePair<NodeId, Certificate?> kvp in certificateGroup.Certificates)
                {
                    if (kvp.Value == null)
                    {
                        continue;
                    }
                    X509Certificate2 clone = X509CertificateLoader.LoadCertificate(kvp.Value.RawData);
                    clones.Add(clone);
                    candidates.Add(clone);
                    // a CA can have the subject or the key of its issuer.
                    hasParent |= !X509Utils.IsSelfSigned(kvp.Value) ||
                        !X509Utils.VerifySelfSigned(kvp.Value);
                }

                if (hasParent)
                {
                    using CertificateCollection parents = await LoadGroupIssuersAsync(
                        certificateGroup, cancellationToken).ConfigureAwait(false);
                    foreach (Certificate parent in parents)
                    {
                        X509Certificate2 clone = X509CertificateLoader.LoadCertificate(parent.RawData);
                        clones.Add(clone);
                        candidates.Add(clone);
                    }
                }

                var policy = new X509ChainPolicy
                {
                    RevocationMode = X509RevocationMode.NoCheck,
                    VerificationFlags =
                        X509VerificationFlags.AllowUnknownCertificateAuthority |
                        X509VerificationFlags.IgnoreEndRevocationUnknown |
                        X509VerificationFlags.IgnoreCertificateAuthorityRevocationUnknown |
                        X509VerificationFlags.IgnoreCtlNotTimeValid |
                        X509VerificationFlags.IgnoreRootRevocationUnknown
                };
                policy.ExtraStore.AddRange(candidates);

                using X509Certificate2 leaf = certificate.AsX509Certificate2();
                using X509Chain chain = CertificateChainBuilder.Build(
                    leaf, policy, allowDownload: false, out bool isValid);
                if (isValid)
                {
                    // ChainElements is leaf-first; skip the leaf and emit
                    // the remaining issuers in order (immediate issuer
                    // first).
                    bool linked = true;
                    for (int i = 1; i < chain.ChainElements.Count; i++)
                    {
                        X509Certificate2 issuer = chain.ChainElements[i].Certificate;
                        linked &= NamesIssuer(chain.ChainElements[i - 1].Certificate, issuer);
                        issuerChain.Add(ByteString.From(issuer.RawData));
                        // prefer the choice of the platform, which can be from its own stores.
                        candidates.Insert(i - 1, issuer);
                    }

                    // Windows finds issuers by key. With a CA that has the same
                    // key as its issuer it leaves out the CA or ends the chain there.
                    X509Certificate2 last = chain.ChainElements[^1].Certificate;
                    if (!linked || !NamesIssuer(last, last))
                    {
                        List<ByteString> issuers = FindNamedIssuers(leaf, candidates);
                        if (issuers.Count >= issuerChain.Count)
                        {
                            issuerChain = issuers;
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                m_logger.FailedToBuildIssuerChain(ex, certificate.Subject);
            }
            finally
            {
                foreach (X509Certificate2 clone in clones)
                {
                    clone.Dispose();
                }
            }

            // Always ensure the immediate issuing CA is included even if
            // chain building did not produce one (e.g. AKI mismatch).
            if (issuerChain.Count == 0 &&
                certificateGroup.Certificates.TryGetValue(
                    certificateTypeNodeId,
                    out Certificate? issuingCa) &&
                issuingCa != null)
            {
                issuerChain.Add(ByteString.From(issuingCa.RawData));
            }

            return [.. issuerChain];
        }

        /// <summary>
        /// Follows the issuer names, key identifiers and signatures from <paramref name="certificate"/>
        /// up to a self-signed certificate or the last issuer in <paramref name="candidates"/>.
        /// Prefers the first candidate that is valid now.
        /// </summary>
        private static List<ByteString> FindNamedIssuers(
            X509Certificate2 certificate,
            X509Certificate2Collection candidates)
        {
            DateTime now = DateTime.Now;
            var issuers = new List<ByteString>();
            X509Certificate2? current = certificate;
            while (current != null && !IsIssuer(current, current))
            {
                X509Certificate2? issuer = null;
                foreach (X509Certificate2 candidate in candidates)
                {
                    bool isValid = candidate.NotBefore <= now && now <= candidate.NotAfter;
                    if ((isValid || issuer == null) &&
                        !issuers.Contains(ByteString.From(candidate.RawData)) &&
                        IsIssuer(candidate, current))
                    {
                        issuer = candidate;
                        if (isValid)
                        {
                            break;
                        }
                    }
                }
                if (issuer != null)
                {
                    issuers.Add(ByteString.From(issuer.RawData));
                }
                current = issuer;
            }
            return issuers;

            static bool IsIssuer(X509Certificate2 issuer, X509Certificate2 subject)
            {
                if (!NamesIssuer(subject, issuer))
                {
                    return false;
                }
                try
                {
                    return new X509Signature(subject.RawData).Verify(issuer);
                }
                catch (CryptographicException)
                {
                    // X509Signature does not support all algorithms, e.g. RSA-PSS.
                    // The chain is no trust decision, the key identifiers are sufficient.
                    return NamesIssuer(subject, issuer, requireKeyIdentifier: true);
                }
            }
        }

        /// <summary>
        /// Whether the issuer name and the authority key identifier of
        /// <paramref name="certificate"/> match <paramref name="issuer"/>.
        /// </summary>
        private static bool NamesIssuer(
            X509Certificate2 certificate,
            X509Certificate2 issuer,
            bool requireKeyIdentifier = false)
        {
            if (!X509Utils.CompareDistinguishedName(certificate.IssuerName, issuer.SubjectName))
            {
                return false;
            }
            X509AuthorityKeyIdentifierExtension? authority =
                certificate.Extensions.FindExtension<X509AuthorityKeyIdentifierExtension>();
            if (!string.IsNullOrEmpty(authority?.SerialNumber) &&
                authority!.SerialNumber != issuer.SerialNumber)
            {
                return false;
            }
            string? issuerKey = issuer.Extensions
                .FindExtension<X509SubjectKeyIdentifierExtension>()?.SubjectKeyIdentifier;
            if (string.IsNullOrEmpty(authority?.KeyIdentifier) || string.IsNullOrEmpty(issuerKey))
            {
                return !requireKeyIdentifier;
            }
            return authority!.KeyIdentifier == issuerKey;
        }

        /// <summary>
        /// Loads the CA certificates from the configured stores of a group. A
        /// store that cannot be read is skipped.
        /// </summary>
        private async Task<CertificateCollection> LoadGroupIssuersAsync(
            ICertificateGroup certificateGroup,
            CancellationToken cancellationToken)
        {
            var stores = new List<CertificateStoreIdentifier?>
            {
                certificateGroup.AuthoritiesStore,
                certificateGroup.IssuerCertificatesStore
            };
            foreach (string? path in new[]
            {
                certificateGroup.Configuration?.TrustedListPath,
                certificateGroup.Configuration?.IssuerListPath
            })
            {
                if (!string.IsNullOrEmpty(path))
                {
                    stores.Add(new CertificateStoreIdentifier(path!));
                }
            }

            var issuers = new CertificateCollection();
            foreach (CertificateStoreIdentifier? identifier in stores)
            {
                if (identifier == null)
                {
                    continue;
                }
                try
                {
                    using ICertificateStore store = OpenStore(identifier);
                    using CertificateCollection certificates = await store.EnumerateAsync(cancellationToken)
                        .ConfigureAwait(false);
                    foreach (Certificate candidate in certificates)
                    {
                        if (X509Utils.IsIssuerAllowed(candidate))
                        {
                            issuers.Add(candidate);
                        }
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    issuers.Dispose();
                    throw;
                }
                catch (Exception ex)
                {
                    m_logger.FailedToReadIssuerStore(ex, identifier.StorePath);
                }
            }
            return issuers;
        }

        /// <summary>
        /// Brings up one configured certificate authority: creates the group
        /// and opens the certificate stores it serves from.
        /// </summary>
        /// <remarks>
        /// Only the I/O belongs here. Binding the group to its address-space
        /// nodes is synchronous work that happens in the <c>Configure</c>
        /// pass; see <see cref="SetCertificateGroupNodes"/>.
        /// </remarks>
        /// <param name="certificateGroupConfiguration">
        /// The configured group to bring up.
        /// </param>
        /// <returns>The initialized group, already owned by this manager.</returns>
        protected async Task<ICertificateGroup> InitializeCertificateGroupAsync(
            CertificateGroupConfiguration certificateGroupConfiguration)
        {
            if (string.IsNullOrEmpty(certificateGroupConfiguration.SubjectName))
            {
                throw new ArgumentNullException(
                    nameof(certificateGroupConfiguration),
                    "SubjectName not specified");
            }

            if (string.IsNullOrEmpty(certificateGroupConfiguration.BaseStorePath))
            {
                throw new ArgumentNullException(
                    nameof(certificateGroupConfiguration),
                    "BaseStorePath not specified");
            }

            ICertificateGroup certificateGroup = m_certificateGroupFactory.Create(
                m_globalDiscoveryServerConfiguration.AuthoritiesStorePath!,
                certificateGroupConfiguration,
                m_configuration.SecurityConfiguration.TrustedIssuerCertificates.StorePath);

            // Take ownership before the first call that can throw: InitAsync
            // opens certificate stores, so a group that fails half way through
            // still has to reach Dispose.
            m_ownedCertificateGroups.Add(certificateGroup);

            await certificateGroup.InitAsync().ConfigureAwait(false);

            return certificateGroup;
        }

        /// <summary>
        /// The certificate types this GDS understands, by NodeId
        /// (OPC 10000-12 V1.04).
        /// </summary>
        private static Dictionary<NodeId, string> CreateCertificateTypeMap()
        {
            return new Dictionary<NodeId, string>
            {
                // list of supported cert type mappings (V1.04)
                {
                    Ua.ObjectTypeIds.HttpsCertificateType,
                    nameof(Ua.ObjectTypeIds.HttpsCertificateType)
                },
                {
                    Ua.ObjectTypeIds.UserCertificateType,
                    nameof(Ua.ObjectTypeIds.UserCertificateType)
                },
                {
                    Ua.ObjectTypeIds.ApplicationCertificateType,
                    nameof(Ua.ObjectTypeIds.ApplicationCertificateType)
                },
                {
                    Ua.ObjectTypeIds.RsaMinApplicationCertificateType,
                    nameof(Ua.ObjectTypeIds.RsaMinApplicationCertificateType)
                },
                {
                    Ua.ObjectTypeIds.RsaSha256ApplicationCertificateType,
                    nameof(Ua.ObjectTypeIds.RsaSha256ApplicationCertificateType)
                },
                {
                    Ua.ObjectTypeIds.EccApplicationCertificateType,
                    nameof(Ua.ObjectTypeIds.EccApplicationCertificateType)
                },
                {
                    Ua.ObjectTypeIds.EccNistP256ApplicationCertificateType,
                    nameof(Ua.ObjectTypeIds.EccNistP256ApplicationCertificateType)
                },
                {
                    Ua.ObjectTypeIds.EccNistP384ApplicationCertificateType,
                    nameof(Ua.ObjectTypeIds.EccNistP384ApplicationCertificateType)
                },
                {
                    Ua.ObjectTypeIds.EccBrainpoolP256r1ApplicationCertificateType,
                    nameof(Ua.ObjectTypeIds.EccBrainpoolP256r1ApplicationCertificateType)
                },
                {
                    Ua.ObjectTypeIds.EccBrainpoolP384r1ApplicationCertificateType,
                    nameof(Ua.ObjectTypeIds.EccBrainpoolP384r1ApplicationCertificateType)
#if CURVE25519
                },
                {
                    Ua.ObjectTypeIds.EccCurve25519ApplicationCertificateType,
                    nameof(Ua.ObjectTypeIds.EccCurve25519ApplicationCertificateType)
                },
                {
                    Ua.ObjectTypeIds.EccCurve448ApplicationCertificateType,
                    nameof(Ua.ObjectTypeIds.EccCurve448ApplicationCertificateType)
#endif
                }
            };
        }

        /// <summary>
        /// Gets the GDS certificate type identifier associated with a supported certificate type node.
        /// </summary>
        internal static bool TryGetCertificateTypeName(NodeId certificateTypeId, out string? certificateTypeName)
        {
            return s_certificateTypeMap.TryGetValue(certificateTypeId, out certificateTypeName);
        }

        /// <summary>
        /// Brings up every configured certificate authority and binds it to
        /// its nodes, in one pass per group.
        /// </summary>
        /// <remarks>
        /// Acquisition is I/O and binding is address-space work, but a group
        /// only learns the NodeId it is addressed by when it is bound, so
        /// doing both here is what lets <see cref="m_certificateGroups"/> be
        /// keyed correctly before anything looks a group up.
        /// </remarks>
        /// <param name="builder">The active fluent builder.</param>
        private async ValueTask InitializeCertificateGroupsAsync(INodeManagerBuilder builder)
        {
            foreach (
                CertificateGroupConfiguration certificateGroupConfiguration in m_globalDiscoveryServerConfiguration
                    .CertificateGroups.ToList())
            {
                try
                {
                    ICertificateGroup certificateGroup = await InitializeCertificateGroupAsync(
                            certificateGroupConfiguration)
                        .ConfigureAwait(false);

                    SetCertificateGroupNodes(builder, certificateGroup);
                    m_certificateGroups[certificateGroup.Id] = certificateGroup;
                }
                catch (Exception e)
                {
                    m_logger.UnexpectedErrorInitializingCertificateGroup(e, certificateGroupConfiguration.Id);
                    // make sure gds server doesn't start without cert groups!
                    throw;
                }
            }
        }

        private ServiceResult OnAddSelfAdminRolePermissions(
            ISystemContext context,
            NodeState node,
            ref ArrayOf<RolePermissionType> value)
        {
            if (value.IsEmpty)
            {
                return ServiceResult.Good;
            }
            return AddSelfAdminRolePermission(context, ref value);
        }

        private ServiceResult OnAddSelfAdminUserRolePermissions(
            ISystemContext context,
            NodeState node,
            ref ArrayOf<RolePermissionType> value)
        {
            var selfAdminRole = ExpandedNodeId.ToNodeId(
                GdsRole.ApplicationSelfAdmin.RoleId,
                context.NamespaceUris);
            IUserIdentity? userIdentity = (context as ISessionSystemContext)?.UserIdentity;

            if (userIdentity == null ||
                !userIdentity.GrantedRoleIds.Contains(selfAdminRole))
            {
                return ServiceResult.Good;
            }

            // This contains the self admin role and other permissions
            return AddSelfAdminRolePermission(context, ref value);
        }

        private static ServiceResult AddSelfAdminRolePermission(
            ISystemContext context,
            ref ArrayOf<RolePermissionType> value)
        {
            var selfAdminRole = ExpandedNodeId.ToNodeId(
                GdsRole.ApplicationSelfAdmin.RoleId,
                context.NamespaceUris);
            var selfAdminPermission = new RolePermissionType
            {
                RoleId = selfAdminRole,
                Permissions = (uint)PermissionType.Call
            };
            value = ArrayOf.Combine(value, [selfAdminPermission]);
            return ServiceResult.Good;
        }

        private ValueTask<QueryServersMethodStateResult> OnQueryServers(
            NodeCallbackContext context,
            QueryServersMethodState method,
            NodeId objectId,
            uint startingRecordId,
            uint maxRecordsToReturn,
            string applicationName,
            string applicationUri,
            string productUri,
            ArrayOf<string> serverCapabilities)
        {
            m_logger.QueryServers(applicationUri, applicationName);

            ArrayOf<ServerOnNetwork> servers = m_database.QueryServers(
                startingRecordId,
                maxRecordsToReturn,
                applicationName,
                applicationUri,
                productUri,
                serverCapabilities,
                out DateTimeUtc lastCounterResetTime)!;

            return new ValueTask<QueryServersMethodStateResult>(new QueryServersMethodStateResult
            {
                ServiceResult = ServiceResult.Good,
                LastCounterResetTime = lastCounterResetTime,
                Servers = servers
            });
        }

        private ValueTask<QueryApplicationsMethodStateResult> OnQueryApplications(
            NodeCallbackContext context,
            QueryApplicationsMethodState method,
            NodeId objectId,
            uint startingRecordId,
            uint maxRecordsToReturn,
            string applicationName,
            string applicationUri,
            uint applicationType,
            string productUri,
            ArrayOf<string> serverCapabilities)
        {
            m_logger.QueryApplications(applicationUri, applicationName);

            ArrayOf<ApplicationDescription> applications = m_database.QueryApplications(
                startingRecordId,
                maxRecordsToReturn,
                applicationName,
                applicationUri,
                applicationType,
                productUri,
                serverCapabilities,
                out DateTimeUtc lastCounterResetTime,
                out uint nextRecordId)!;
            return new ValueTask<QueryApplicationsMethodStateResult>(new QueryApplicationsMethodStateResult
            {
                ServiceResult = ServiceResult.Good,
                LastCounterResetTime = lastCounterResetTime,
                NextRecordId = nextRecordId,
                Applications = applications
            });
        }

        private async ValueTask<RegisterApplicationMethodStateResult> OnRegisterApplicationAsync(
            NodeCallbackContext callContext,
            RegisterApplicationMethodState method,
            NodeId objectId,
            ApplicationRecordDataType application)
        {
            ISystemContext context = callContext.SystemContext;
            CancellationToken cancellationToken = callContext.CancellationToken;

            NodeId applicationId;
            AuthorizationHelper.HasAuthorization(
                context,
                ServerAuthorizationDecision.ApplicationRegistration,
                AuthorizationHelper.DiscoveryAdminOrAppAdmin);

            m_logger.OnRegisterApplication(application.ApplicationUri);

            try
            {
                applicationId = LdsRegistrationImporter.Maintain(
                    m_database,
                    application.ApplicationUri,
                    () => m_database.RegisterApplication(application));
            }
            catch (ArgumentException ex)
            {
                throw new ServiceResultException(StatusCodes.BadInvalidArgument, ex);
            }

            if (!applicationId.IsNull)
            {
                ArrayOf<Variant> inputArguments = [Variant.FromStructure(application), applicationId];
                Server.ReportApplicationRegistrationChangedAuditEvent(
                    context,
                    objectId,
                    method,
                    inputArguments,
                    m_logger);

                // GDS AliasName Server facet (OPC 10000-17 Annex C.2): merge
                // the AliasNames of the registering Server before returning.
                await OnAliasNameSourceRegisteredAsync(applicationId, application, cancellationToken)
                    .ConfigureAwait(false);
            }

            return new RegisterApplicationMethodStateResult
            {
                ServiceResult = ServiceResult.Good,
                ApplicationId = applicationId
            };
        }

        private ServiceResult OnUpdateApplication(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            ApplicationRecordDataType application)
        {
            AuthorizationHelper.HasAuthorization(
                context,
                ServerAuthorizationDecision.ApplicationRegistration,
                AuthorizationHelper.DiscoveryAdminOrSelfAdminOrAppAdmin,
                application.ApplicationId);

            m_logger.OnUpdateApplication(application.ApplicationUri);

            ApplicationRecordDataType? record = m_database.GetApplication(application.ApplicationId);

            if (record == null)
            {
                return new ServiceResult(
                    StatusCodes.BadNotFound,
                    LocalizedText.From("The application id does not exist."));
            }

            try
            {
                LdsRegistrationImporter.Maintain(
                    m_database,
                    application.ApplicationUri,
                    () => m_database.UpdateApplication(application));
            }
            catch (ArgumentException ex)
            {
                throw new ServiceResultException(StatusCodes.BadInvalidArgument, ex);
            }

            ArrayOf<Variant> inputArguments = [Variant.FromStructure(application)];
            Server.ReportApplicationRegistrationChangedAuditEvent(
                context,
                objectId,
                method,
                inputArguments,
                m_logger);

            // The record may have gained or lost the ALIAS capability or
            // changed its DiscoveryUrls; read it again in the background.
            if (AliasNameAggregator != null)
            {
                _ = RefreshAliasNameSourceInBackground(application.ApplicationId);
            }

            return ServiceResult.Good;
        }

        private async ValueTask<UnregisterApplicationMethodStateResult> OnUnregisterApplicationAsync(
            NodeCallbackContext callContext,
            UnregisterApplicationMethodState method,
            NodeId objectId,
            NodeId applicationId)
        {
            ISystemContext context = callContext.SystemContext;
            CancellationToken cancellationToken = callContext.CancellationToken;

            AuthorizationHelper.HasAuthorization(
                context,
                ServerAuthorizationDecision.ApplicationRegistration,
                AuthorizationHelper.DiscoveryAdminOrSelfAdminOrAppAdmin,
                applicationId);

            if (m_logger.IsEnabled(LogLevel.Information))
            {
                m_logger.OnUnregisterApplication(applicationId.ToString());
            }

            ApplicationRecordDataType? application = m_database.GetApplication(applicationId);
            if (application == null)
            {
                return new UnregisterApplicationMethodStateResult
                {
                    ServiceResult = new ServiceResult(
                        StatusCodes.BadNotFound,
                        LocalizedText.From("The application id does not exist."))
                };
            }

            // Revoke every certificate the GDS issued to the application, the
            // current ones and the ones they replaced, and remove the record.
            // A certificate published at the same time is either seen here or
            // finds the record gone and is revoked by the publication.
            await m_publicationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                foreach (ByteString certificate in await GetIssuedCertificatesAsync(
                    application, cancellationToken).ConfigureAwait(false))
                {
                    try
                    {
                        await RevokeIssuedCertificateAsync(certificate, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        m_logger.FailedToRevoke(ex, applicationId);
                    }
                }

                LdsRegistrationImporter.Maintain(
                    m_database,
                    application.ApplicationUri,
                    () =>
                    {
                        m_database.UnregisterApplication(applicationId);
                        return true;
                    });
            }
            finally
            {
                m_publicationLock.Release();
            }

            // OPC 10000-17 Annex C.3. The record is gone, so the cleanup must
            // not be cancelled with the request.
            await OnAliasNameSourceUnregisteredAsync(applicationId, CancellationToken.None)
                .ConfigureAwait(false);

            ArrayOf<Variant> inputArguments = [applicationId];
            Server.ReportApplicationRegistrationChangedAuditEvent(
                context,
                objectId,
                method,
                inputArguments,
                m_logger);

            return new UnregisterApplicationMethodStateResult
            {
                ServiceResult = ServiceResult.Good
            };
        }

        private async ValueTask<RevokeCertificateMethodStateResult> OnRevokeCertificateAsync(
            NodeCallbackContext callContext,
            RevokeCertificateMethodState method,
            NodeId objectId,
            NodeId applicationId,
            ByteString certificate)
        {
            ISystemContext context = callContext.SystemContext;
            CancellationToken cancellationToken = callContext.CancellationToken;

            // Per OPC 10000-12 §7.6.9 the CertificateRevokedAuditEvent shall
            // be generated on success or failure. The InputArguments are
            // (applicationId, certificate) per the method signature; the
            // certificate is a public ByteString so no redaction is needed.
            var result = new RevokeCertificateMethodStateResult
            {
                ServiceResult = ServiceResult.Good
            };
            Exception? auditException = null;

            try
            {
                AuthorizationHelper.HasAuthorization(
                    context,
                    ServerAuthorizationDecision.CertificateRevocation,
                    AuthorizationHelper.CertificateAuthorityAdmin,
                    applicationId);

                ApplicationRecordDataType? application = m_database.GetApplication(applicationId);
                if (application == null)
                {
                    result.ServiceResult = new ServiceResult(
                        StatusCodes.BadNotFound,
                        LocalizedText.From("The ApplicationId does not refer to a registered application."));
                    return result;
                }
                if (certificate.IsEmpty)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadInvalidArgument,
                        "The certificate is not a Certificate for the specified Application that was issued by the CertificateManager.");
                }

                // Accept any certificate the GDS issued to the application,
                // not only the one it holds now. A failure to
                // update the CRL is reported as such and never as Good.
                bool revoked =
                    await IsIssuedToApplicationAsync(application, certificate, cancellationToken)
                        .ConfigureAwait(false) &&
                    await RevokeIssuedCertificateAsync(certificate, cancellationToken)
                        .ConfigureAwait(false);
                if (!revoked)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadInvalidArgument,
                        "The certificate is not a Certificate for the specified Application that was issued by the CertificateManager.");
                }
                result.ServiceResult = ServiceResult.Good;
                return result;
            }
            catch (Exception ex)
            {
                auditException = ex;
                throw;
            }
            finally
            {
                if (auditException == null &&
                    result.ServiceResult != null &&
                    StatusCode.IsBad(result.ServiceResult.StatusCode))
                {
                    auditException = new ServiceResultException(result.ServiceResult);
                }

                ArrayOf<Variant> auditInputs = [applicationId, certificate];
                Server.ReportCertificateRevokedAuditEvent(
                    context,
                    objectId,
                    method,
                    auditInputs,
                    m_logger,
                    auditException);
            }
        }

        private ValueTask<FindApplicationsMethodStateResult> OnFindApplications(
            NodeCallbackContext context,
            FindApplicationsMethodState method,
            NodeId objectId,
            string applicationUri)
        {
            // OPC 10000-12 §6.5.3: FindApplications "can be called by any
            // Client", and §6.5.4 names no Role. It is also the only way a
            // pull client (§7.6, Anonymous + ApplicationSelfAdmin) learns
            // the ApplicationId of its own record, so no role check here.
            m_logger.OnFindApplications(applicationUri);

            // OPC 10000-12 §6.5.4: the result holds at most the one application
            // with this ApplicationUri, so an empty ApplicationUri is not a
            // wildcard; it is rejected with Bad_InvalidArgument. Any other string
            // that is not a registered ApplicationUri returns an empty array
            // ("the GDS does not have an entry"), which the CTT GDS Application
            // Directory 003.js/005.js string length tests expect.
            if (string.IsNullOrWhiteSpace(applicationUri))
            {
                return new ValueTask<FindApplicationsMethodStateResult>(new ServiceResult(
                    StatusCodes.BadInvalidArgument,
                    LocalizedText.From("The ApplicationUri is empty.")));
            }

            return new ValueTask<FindApplicationsMethodStateResult>(new FindApplicationsMethodStateResult
            {
                ServiceResult = ServiceResult.Good,
                Applications = m_database.FindApplications(applicationUri) ?? []
            });
        }

        private ValueTask<GetApplicationMethodStateResult> OnGetApplication(
            NodeCallbackContext context,
            GetApplicationMethodState method,
            NodeId objectId,
            NodeId applicationId)
        {
            ApplicationRecordDataType application;
            AuthorizationHelper.HasAuthorization(
                context.SystemContext,
                ServerAuthorizationDecision.ApplicationQuery,
                AuthorizationHelper.AuthenticatedUserOrSelfAdmin,
                applicationId);
            m_logger.OnGetApplication(applicationId);
            try
            {
                application = m_database.GetApplication(applicationId)
                    ?? throw new ServiceResultException(StatusCodes.BadNotFound);
            }
            catch (ArgumentException ex)
            {
                throw new ServiceResultException(StatusCodes.BadInvalidArgument, ex);
            }
            return new ValueTask<GetApplicationMethodStateResult>(new GetApplicationMethodStateResult
            {
                ServiceResult = ServiceResult.Good,
                Application = application
            });
        }

        /// <summary>
        /// Checks a caller certificate using only configured issuer certificates and local CRLs.
        /// </summary>
        internal async ValueTask<CheckRevocationStatusMethodStateResult> OnCheckRevocationStatusAsync(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            ByteString certificate,
            CancellationToken cancellationToken)
        {
            AuthorizationHelper.HasAuthenticatedSecureChannel(context);

            var result = new CheckRevocationStatusMethodStateResult
            {
                ServiceResult = ServiceResult.Good,
                ValidityTime = DateTime.MinValue
            };

            Certificate x509;
            try
            {
                x509 = Certificate.FromRawData(certificate);
            }
            catch (Exception ex) when (ex is CryptographicException or ArgumentException)
            {
                // OPC 10000-12 §7.9.11: a Certificate that cannot be parsed
                // (and so its signature not checked) is invalid, not revoked.
                result.CertificateStatus = StatusCodes.BadCertificateInvalid;
                return result;
            }

            using (x509)
            {
                try
                {
                    using ICertificateStore? store = m_configuration.SecurityConfiguration
                        .TrustedIssuerCertificates
                        .OpenStore(Server.Telemetry, StoreResolver);
                    using CertificateCollection issuerCerts = await EnumerateCertificatesAsync(
                        store,
                        cancellationToken).ConfigureAwait(false);
                    using var localChain = new CertificateCollection();
                    result.CertificateStatus = BuildOfflineIssuerChain(x509, issuerCerts, localChain);
                    if (StatusCode.IsBad(result.CertificateStatus))
                    {
                        return result;
                    }
                    if (store == null || !store.SupportsCRLs)
                    {
                        result.CertificateStatus = StatusCodes.BadCertificateRevocationUnknown;
                        return result;
                    }

                    X509CRLCollection crls = await store.EnumerateCRLsAsync(cancellationToken)
                        .ConfigureAwait(false);
                    (StatusCode status, DateTime validityTime) = CheckRevocationWithGdsCrls(localChain, crls);
                    result.CertificateStatus = status;
                    if (StatusCode.IsGood(status))
                    {
                        result.ValidityTime = validityTime;
                    }
                }
                catch (CryptographicException)
                {
                    result.CertificateStatus = StatusCodes.BadCertificateInvalid;
                }
            }

            return result;
        }

        /// <summary>
        /// Enumerates caller-owned references from the configured local issuer store.
        /// </summary>
        private static async Task<CertificateCollection> EnumerateCertificatesAsync(
            ICertificateStore? store,
            CancellationToken cancellationToken)
        {
            if (store == null)
            {
                return [];
            }
            return await store.EnumerateAsync(cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Resolves and verifies a complete chain without consulting caller-controlled issuer URLs.
        /// </summary>
        private static StatusCode BuildOfflineIssuerChain(
            Certificate certificate,
            CertificateCollection issuerCerts,
            CertificateCollection localChain)
        {
            if (localChain.Any(existing => existing.Thumbprint == certificate.Thumbprint))
            {
                return StatusCodes.BadCertificateChainIncomplete;
            }
            localChain.Add(certificate);
            bool complete = false;
            try
            {
                DateTime now = DateTime.UtcNow;
                if (certificate.NotBefore > now || certificate.NotAfter < now)
                {
                    return localChain.Count == 1
                        ? StatusCodes.BadCertificateTimeInvalid
                        : StatusCodes.BadCertificateIssuerTimeInvalid;
                }
                HashAlgorithmName hash = certificate.HashAlgorithmName;
                if (hash != HashAlgorithmName.SHA256 &&
                    hash != HashAlgorithmName.SHA384 &&
                    hash != HashAlgorithmName.SHA512)
                {
                    return StatusCodes.BadCertificatePolicyCheckFailed;
                }
                X509BasicConstraintsExtension? constraints = certificate.FindExtension<X509BasicConstraintsExtension>();
                if (localChain.Count > 1 &&
                    constraints is { HasPathLengthConstraint: true } &&
                    localChain.Count - 2 > constraints.PathLengthConstraint)
                {
                    return StatusCodes.BadCertificateInvalid;
                }
                if (X509Utils.IsSelfSigned(certificate))
                {
                    if (localChain.Count == 1 ||
                        !issuerCerts.Any(issuer => Utils.IsEqual(issuer.RawData, certificate.RawData)))
                    {
                        return StatusCodes.BadCertificateUntrusted;
                    }
                    if (!X509Utils.VerifySelfSigned(certificate))
                    {
                        return StatusCodes.BadCertificateInvalid;
                    }
                    StatusCode status = ValidateOfflineIssuerChain(localChain);
                    complete = StatusCode.IsGood(status);
                    return status;
                }

                StatusCode missingIssuerStatus = StatusCodes.BadCertificateChainIncomplete;
                foreach (Certificate issuer in issuerCerts)
                {
                    if (!X509Utils.CompareDistinguishedName(certificate.IssuerName, issuer.SubjectName))
                    {
                        continue;
                    }
                    if (!X509Utils.IsIssuerAllowed(issuer) ||
                        (X509Utils.GetKeyUsage(issuer) & X509KeyUsageFlags.KeyCertSign) == 0)
                    {
                        missingIssuerStatus = StatusCodes.BadCertificateIssuerUseNotAllowed;
                        continue;
                    }

                    using X509Certificate2 issuerCertificate = issuer.AsX509Certificate2();
                    if (!new X509Signature(certificate.RawData).Verify(issuerCertificate))
                    {
                        missingIssuerStatus = StatusCodes.BadCertificateInvalid;
                        continue;
                    }
                    missingIssuerStatus = BuildOfflineIssuerChain(issuer, issuerCerts, localChain);
                    if (StatusCode.IsGood(missingIssuerStatus))
                    {
                        complete = true;
                        return missingIssuerStatus;
                    }
                }
                return missingIssuerStatus;
            }
            finally
            {
                if (!complete)
                {
                    Certificate removed = localChain[^1];
                    localChain.RemoveAt(localChain.Count - 1);
                    removed.Dispose();
                }
            }
        }

        /// <summary>
        /// Validates path constraints without platform issuer or revocation retrieval.
        /// </summary>
        private static StatusCode ValidateOfflineIssuerChain(CertificateCollection localChain)
        {
#if NETFRAMEWORK
            // .NET Framework has no DisableCertificateDownloads. Never give its chain engine
            // caller certificates, even with NoCheck or a short URL timeout.
            var parser = new Org.BouncyCastle.X509.X509CertificateParser();
            var certificates = new List<Org.BouncyCastle.X509.X509Certificate>();
            for (int ii = 0; ii < localChain.Count - 1; ii++)
            {
                certificates.Add(parser.ReadCertificate(localChain[ii].RawData));
            }
            var anchors = new HashSet<Org.BouncyCastle.Pkix.TrustAnchor>
            {
                new(
                    parser.ReadCertificate(localChain[^1].RawData),
                    localChain[^1].Extensions["2.5.29.30"]?.RawData)
            };
            var parameters = new Org.BouncyCastle.Pkix.PkixParameters(anchors)
            {
                IsRevocationEnabled = false
            };
            try
            {
                var validator = new Org.BouncyCastle.Pkix.PkixCertPathValidator();
                validator.Validate(new Org.BouncyCastle.Pkix.PkixCertPath(certificates), parameters);
                return StatusCodes.Good;
            }
            catch (Org.BouncyCastle.Pkix.PkixCertPathValidatorException)
            {
                return StatusCodes.BadCertificateInvalid;
            }
#else
            using var chain = new X509Chain();
            chain.ChainPolicy.DisableCertificateDownloads = true;
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            X509Certificate2Collection extraCerts = localChain.AsX509Certificate2Collection();
            try
            {
                chain.ChainPolicy.CustomTrustStore.Add(extraCerts[^1]);
                chain.ChainPolicy.ExtraStore.AddRange(extraCerts);
                if (!chain.Build(extraCerts[0]))
                {
                    StatusCode status = GetFirstChainError(chain);
                    return StatusCode.IsBad(status) ? status : StatusCodes.BadCertificateInvalid;
                }
                if (chain.ChainElements.Count != localChain.Count)
                {
                    return StatusCodes.BadCertificateChainIncomplete;
                }
                for (int ii = 0; ii < localChain.Count; ii++)
                {
                    if (!Utils.IsEqual(chain.ChainElements[ii].Certificate.RawData, localChain[ii].RawData))
                    {
                        return StatusCodes.BadCertificateUntrusted;
                    }
                }
                return StatusCodes.Good;
            }
            finally
            {
                foreach (X509Certificate2 extraCert in extraCerts)
                {
                    extraCert.Dispose();
                }
            }
#endif
        }

        /// <summary>
        /// Checks every certificate of the chain against the CRL of its issuer
        /// in the local GDS issuer-store snapshot.
        /// </summary>
        private static (StatusCode Status, DateTime ValidityTime) CheckRevocationWithGdsCrls(
            CertificateCollection localChain,
            X509CRLCollection crls)
        {
            DateTime now = DateTime.UtcNow;
            DateTime validityTime = localChain.Min(certificate => certificate.NotAfter);
            for (int ii = 0; ii < localChain.Count - 1; ii++)
            {
                Certificate subject = localChain[ii];
                Certificate issuer = localChain[ii + 1];
                bool currentCrl = false;
                foreach (X509CRL crl in crls)
                {
                    if (!X509Utils.CompareDistinguishedName(crl.IssuerName, issuer.SubjectName) ||
                        !crl.VerifySignature(issuer, false))
                    {
                        continue;
                    }
                    if (crl.IsRevoked(subject))
                    {
                        return (
                            ii == 0 ? StatusCodes.BadCertificateRevoked : StatusCodes.BadCertificateIssuerRevoked,
                            DateTime.MinValue);
                    }
                    if (crl.ThisUpdate <= now &&
                        (crl.NextUpdate == DateTime.MinValue || crl.NextUpdate >= now))
                    {
                        currentCrl = true;
                        if (crl.NextUpdate != DateTime.MinValue && crl.NextUpdate < validityTime)
                        {
                            validityTime = crl.NextUpdate;
                        }
                    }
                }
                if (!currentCrl)
                {
                    return (
                        ii == 0
                            ? StatusCodes.BadCertificateRevocationUnknown
                            : StatusCodes.BadCertificateIssuerRevocationUnknown,
                        DateTime.MinValue);
                }
            }
            return (StatusCodes.Good, validityTime);
        }

#if !NETFRAMEWORK
        /// <summary>
        /// Maps the first chain error to a StatusCode, or returns Good.
        /// </summary>
        private static StatusCode GetFirstChainError(X509Chain chain)
        {
            foreach (X509ChainStatus chainStatus in chain.ChainStatus)
            {
                X509ChainStatusFlags status = chainStatus.Status;
                if (status == X509ChainStatusFlags.NoError)
                {
                    continue;
                }

                if ((status & X509ChainStatusFlags.NotTimeValid) != 0)
                {
                    return StatusCodes.BadCertificateTimeInvalid;
                }
                if ((status & X509ChainStatusFlags.Revoked) != 0)
                {
                    return StatusCodes.BadCertificateRevoked;
                }
                if ((status & X509ChainStatusFlags.NotValidForUsage) != 0)
                {
                    return StatusCodes.BadCertificateUseNotAllowed;
                }
                if ((status &
                    (X509ChainStatusFlags.RevocationStatusUnknown |
                        X509ChainStatusFlags.OfflineRevocation)) != 0)
                {
                    return StatusCodes.BadCertificateRevocationUnknown;
                }
                if ((status & X509ChainStatusFlags.PartialChain) != 0)
                {
                    return StatusCodes.BadCertificateChainIncomplete;
                }
                if ((status &
                    (X509ChainStatusFlags.ExplicitDistrust |
                        X509ChainStatusFlags.UntrustedRoot)) != 0)
                {
                    return StatusCodes.BadCertificateUntrusted;
                }
                return StatusCodes.BadCertificateInvalid;
            }
            return StatusCodes.Good;
        }
#endif

        private ServiceResult GetCertificatesCore(
            NodeId applicationId,
            NodeId certificateGroupId,
            ref ArrayOf<NodeId> certificateTypeIds,
            ref ArrayOf<ByteString> certificates)
        {
            var certificateTypeIdsList = new List<NodeId>();
            var certificatesList = new List<ByteString>();

            if (m_database.GetApplication(applicationId) == null)
            {
                return new ServiceResult(
                    StatusCodes.BadNotFound,
                    LocalizedText.From("The ApplicationId does not refer to a registered application."));
            }

            // If CertificateGroupId is null, the CertificateManager shall return the Certificates
            // for all CertificateGroups assigned to the Application.
            if (certificateGroupId.IsNull)
            {
                foreach (KeyValuePair<NodeId, string> certType in m_certTypeMap)
                {
                    if (m_database.GetApplicationCertificate(
                            applicationId,
                            certType.Value,
                            out ByteString certificate) &&
                        !certificate.IsEmpty)
                    {
                        certificateTypeIdsList.Add(certType.Key);
                        certificatesList.Add(certificate);
                    }
                }
            }
            // get only Certificate of the provided CertificateGroup
            else
            {
                if (!m_certificateGroups.TryGetValue(
                    certificateGroupId,
                    out ICertificateGroup? certificateGroup))
                {
                    return new ServiceResult(
                        StatusCodes.BadInvalidArgument,
                        LocalizedText.From(
                            "The CertificateGroupId is not recognized or not valid for the Application."));
                }
                foreach (NodeId certificateType in certificateGroup.CertificateTypes)
                {
                    if (m_certTypeMap.TryGetValue(certificateType, out string? certificateTypeId) &&
                        m_database.GetApplicationCertificate(
                            applicationId,
                            certificateTypeId,
                            out ByteString certificate
                        ) &&
                        !certificate.IsEmpty)
                    {
                        certificateTypeIdsList.Add(certificateType);
                        certificatesList.Add(certificate);
                    }
                }
            }

            certificates = [.. certificatesList];
            certificateTypeIds = [.. certificateTypeIdsList];

            return ServiceResult.Good;
        }

        private static ServiceResult CheckHttpsDomain(
            ApplicationRecordDataType application,
            string commonName)
        {
            if (application.ApplicationType == ApplicationType.Client)
            {
                return new ServiceResult(
                    StatusCodes.BadInvalidArgument,
                    LocalizedText.From("Cannot issue HTTPS certificates to client applications."));
            }

            bool found = false;

            foreach (string discoveryUrl in application.DiscoveryUrls)
            {
                if (Uri.IsWellFormedUriString(discoveryUrl, UriKind.Absolute))
                {
                    var url = new Uri(discoveryUrl);

                    if (url.Scheme == Utils.UriSchemeHttps &&
                        Utils.AreDomainsEqual(commonName, url.IdnHost))
                    {
                        found = true;
                        break;
                    }
                }
            }

            if (!found)
            {
                return new ServiceResult(
                    StatusCodes.BadInvalidArgument,
                    LocalizedText.From("Cannot issue HTTPS certificates to server applications without a matching HTTPS discovery URL."));
            }

            return ServiceResult.Good;
        }

        private static string GetDefaultHttpsDomain(ApplicationRecordDataType application)
        {
            foreach (string discoveryUrl in application.DiscoveryUrls)
            {
                if (Uri.IsWellFormedUriString(discoveryUrl, UriKind.Absolute))
                {
                    var url = new Uri(discoveryUrl);

                    if (url.Scheme == Utils.UriSchemeHttps)
                    {
                        return url.IdnHost;
                    }
                }
            }

            throw new ServiceResultException(
                StatusCodes.BadInvalidArgument,
                LocalizedText.From("Cannot issue HTTPS certificates to server applications without a HTTPS discovery URL."));
        }

        private static string GetDefaultUserToken()
        {
            return "USER";
        }

        /// <summary>
        /// Quotes the value of a subject name with a single field, such as
        /// "CN=Acme, Inc.". OPC 10000-12 §7.9.4 separates fields by "/", so any
        /// other delimiter belongs to the value, but the parser would split at
        /// it. A name with a "/", such as "CN=A, B/", or with a value that starts
        /// or ends with "," or ";", such as "CN=A,", is returned unchanged and
        /// rejected as malformed.
        /// </summary>
        private static string QuoteSingleFieldValue(string subjectName)
        {
            string[] parts = subjectName.Split('=');
            if (parts.Length != 2 || parts[1].IndexOfAny(s_quoteOrFieldDelimiter) >= 0)
            {
                return subjectName;
            }

            string value = parts[1].Trim();
            if (value.Length == 0 || value[0] is ',' or ';' || value[^1] is ',' or ';')
            {
                return subjectName;
            }
            return parts[0] + "=\"" + value + "\"";
        }

        /// <summary>
        /// Whether a subject name has a field without a value, such as the
        /// last one in "CN=A,O=B,CN", "CN=A,O=" and "CN=A,", an unclosed quote, text
        /// around a quoted value, such as "CN="A"B", or an unquoted "=" in a
        /// value, which shows that no delimiter separates two fields, such as
        /// "CN=A OU=B,O=C", or a null character, at which Windows would cut off
        /// the encoded name. The delimiter is found the way
        /// <see cref="X509Utils.ParseDistinguishedName"/> finds it, so
        /// slash-delimited and quoted names are handled alike.
        /// </summary>
        private static bool IsMalformedSubjectName(string subjectName)
        {
            char delimiter = ',';
            bool singleField = true;
            bool quoted = false;
            for (int ii = subjectName.Length - 1; ii >= 0; ii--)
            {
                char ch = subjectName[ii];
                if (ch == '"')
                {
                    quoted = !quoted;
                    continue;
                }

                if (!quoted && ch == '=')
                {
                    ii--;
                    while (ii >= 0 && char.IsWhiteSpace(subjectName[ii]))
                    {
                        ii--;
                    }
                    while (ii >= 0 && (char.IsLetterOrDigit(subjectName[ii]) || subjectName[ii] == '.'))
                    {
                        ii--;
                    }
                    while (ii >= 0 && char.IsWhiteSpace(subjectName[ii]))
                    {
                        ii--;
                    }
                    if (ii >= 0)
                    {
                        delimiter = subjectName[ii];
                        singleField = false;
                        if (delimiter is not (',' or ';' or '/' or '+'))
                        {
                            return true;
                        }
                    }
                    break;
                }
            }

            quoted = false;
            bool hasEquals = false;
            bool hasValue = false;
            bool closed = false;
            foreach (char ch in subjectName)
            {
                if (ch == '\0')
                {
                    return true;
                }

                if (quoted)
                {
                    if (ch == '"')
                    {
                        quoted = false;
                        closed = true;
                    }
                    else if (!char.IsWhiteSpace(ch))
                    {
                        hasValue = true;
                    }
                    continue;
                }

                // a delimiter that QuoteSingleFieldValue left unquoted in a name
                // with a single "=" starts another field, which has no value
                if (ch == delimiter || (singleField && (ch is '/' or ';')))
                {
                    if (!hasValue)
                    {
                        return true;
                    }
                    hasEquals = false;
                    hasValue = false;
                    closed = false;
                    continue;
                }

                if (char.IsWhiteSpace(ch))
                {
                    continue;
                }

                // nothing but white space may follow a closing quote
                if (closed)
                {
                    return true;
                }

                if (ch == '"')
                {
                    // a quote may only open the value
                    if (!hasEquals || hasValue)
                    {
                        return true;
                    }
                    quoted = true;
                }
                else if (ch == '=')
                {
                    // a second one belongs to a field without a delimiter
                    if (hasEquals)
                    {
                        return true;
                    }
                    hasEquals = true;
                }
                else if (hasEquals)
                {
                    hasValue = true;
                }
            }
            return quoted || !hasValue;
        }

        /// <summary>
        /// Whether a subject name is a distinguished name that a certificate
        /// can be issued for: every field is a known attribute with a value.
        /// </summary>
        private static bool IsValidSubjectName(string subjectName)
        {
            try
            {
                var distinguishedName = new X500DistinguishedName(subjectName);
                return distinguishedName.RawData.Length > 2;
            }
            catch (CryptographicException)
            {
                return false;
            }
        }

        private string GetSubjectName(
            ApplicationRecordDataType application,
            ICertificateGroup certificateGroup,
            string subjectName)
        {
            bool contextFound = false;

            List<string> fields = X509Utils.ParseDistinguishedName(subjectName);

            var builder = new StringBuilder();

            foreach (string field in fields)
            {
                if (builder.Length > 0)
                {
                    builder.Append(',');
                }

                if (field.StartsWith("CN=", StringComparison.Ordinal) &&
                    certificateGroup.Id == m_defaultHttpsGroupId)
                {
                    ServiceResult error = CheckHttpsDomain(application, field[3..]);

                    if (StatusCode.IsBad(error.StatusCode))
                    {
                        builder.Append("CN=")
                            .Append(GetDefaultHttpsDomain(application));
                        continue;
                    }
                }

                contextFound |=
                    field.StartsWith("DC=", StringComparison.Ordinal) ||
                    field.StartsWith("O=", StringComparison.Ordinal);

                // the parser removes the quotes from a value with a "+" or ";",
                // which X.500 encoding would then take for delimiters.
                int value = field.AsSpan().IndexOf('=') + 1;
                if (field.IndexOfAny(s_plusOrSemicolon, value) >= 0 && field[value] != '"')
                {
                    builder.Append(field, 0, value).Append('"').Append(field, value, field.Length - value).Append('"');
                }
                else
                {
                    builder.Append(field);
                }
            }

            if (!contextFound &&
                !string.IsNullOrEmpty(
                    m_globalDiscoveryServerConfiguration.DefaultSubjectNameContext))
            {
                builder.Append(m_globalDiscoveryServerConfiguration.DefaultSubjectNameContext);
            }

            return builder.ToString();
        }

        private static string[] GetDefaultDomainNames(ApplicationRecordDataType application)
        {
            if (application.DiscoveryUrls.IsEmpty)
            {
                return [];
            }
            var names = new List<string>();
            foreach (string discoveryUrl in application.DiscoveryUrls)
            {
                if (Uri.IsWellFormedUriString(discoveryUrl, UriKind.Absolute))
                {
                    var url = new Uri(discoveryUrl);

                    foreach (string name in names)
                    {
                        if (Utils.AreDomainsEqual(name, url.IdnHost))
                        {
                            url = null;
                            break;
                        }
                    }

                    if (url != null)
                    {
                        names.Add(url.IdnHost);
                    }
                }
            }
            return [.. names];
        }

        /// <summary>
        /// Authorizes the exact onboarding relation before accepting a new private-key request.
        /// </summary>
        internal async ValueTask<StartNewKeyPairRequestMethodStateResult> OnStartNewKeyPairRequestAsync(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            NodeId applicationId,
            NodeId certificateGroupId,
            NodeId certificateTypeId,
            string subjectName,
            ArrayOf<string> domainNames,
            string privateKeyFormat,
            string privateKeyPassword,
            CancellationToken cancellationToken)
        {
            try
            {
                AuthorizationHelper.HasAuthenticatedSecureChannel(context, requireEncryption: true);
                await AuthorizeCertificateApplicationAsync(context, applicationId, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception error)
            {
                Server.ReportCertificateRequestedAuditEvent(
                    context, objectId, method,
                    [
                        applicationId, certificateGroupId, certificateTypeId, subjectName, domainNames,
                        privateKeyFormat, Diagnostics.AuditEvents.RedactedPrivateKeyPassword
                    ],
                    certificateGroupId, certificateTypeId, m_logger, error);
                throw;
            }
            NodeId requestId = default;
            ServiceResult result = StartNewKeyPairRequestCore(
                context, method, objectId, applicationId, certificateGroupId, certificateTypeId,
                subjectName, domainNames, privateKeyFormat, privateKeyPassword, ref requestId,
                authorizationChecked: true);
            return new StartNewKeyPairRequestMethodStateResult { RequestId = requestId, ServiceResult = result };
        }

        /// <summary>
        /// Retains the synchronous internal entry point for callers without asynchronous onboarding authorization.
        /// </summary>
        internal ServiceResult OnStartNewKeyPairRequest(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            NodeId applicationId,
            NodeId certificateGroupId,
            NodeId certificateTypeId,
            string subjectName,
            ArrayOf<string> domainNames,
            string privateKeyFormat,
            string privateKeyPassword,
            ref NodeId requestId)
        {
            return StartNewKeyPairRequestCore(
                context, method, objectId, applicationId, certificateGroupId, certificateTypeId,
                subjectName, domainNames, privateKeyFormat, privateKeyPassword, ref requestId,
                authorizationChecked: false);
        }

        /// <summary>
        /// Performs the existing synchronous request-store operation after its caller's authorization.
        /// </summary>
        private ServiceResult StartNewKeyPairRequestCore(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            NodeId applicationId,
            NodeId certificateGroupId,
            NodeId certificateTypeId,
            string subjectName,
            ArrayOf<string> domainNames,
            string privateKeyFormat,
            string privateKeyPassword,
            ref NodeId requestId,
            bool authorizationChecked)
        {
            // Per OPC 10000-12 §7.6.4 / §7.9.3, CertificateRequestedAuditEvent
            // is emitted after the method outcome is known so Status reflects
            // success or failure. The privateKeyPassword input is redacted to
            // avoid leaking secrets into audit payloads.
            ServiceResult result = ServiceResult.Good;
            Exception? auditException = null;
            NodeId resolvedGroupId = certificateGroupId;
            NodeId resolvedTypeId = certificateTypeId;

            try
            {
                // OPC 10000-12 §7.9.4: the private key password is an input
                // and the private key an output, so the channel must be encrypted.
                AuthorizationHelper.HasAuthenticatedSecureChannel(context, requireEncryption: true);
                if (!authorizationChecked)
                {
                    if (DeviceRegistrarCertificateAuthorization != null)
                    {
                        throw new ServiceResultException(
                            StatusCodes.BadNotSupported, "Onboarding authorization requires the asynchronous handler.");
                    }
                    AuthorizationHelper.HasAuthorization(
                        context,
                        ServerAuthorizationDecision.CertificateManagement,
                        AuthorizationHelper.CertificateAuthorityAdminOrSelfAdminOrAppAdmin,
                        applicationId);
                }

                ApplicationRecordDataType? application = m_database.GetApplication(applicationId);

                if (application == null)
                {
                    return result = new ServiceResult(
                        StatusCodes.BadNotFound,
                        LocalizedText.From("The ApplicationId does not refer to a valid application."));
                }

                if (resolvedGroupId.IsNull)
                {
                    resolvedGroupId = ExpandedNodeId.ToNodeId(
                        ObjectIds.Directory_CertificateGroups_DefaultApplicationGroup,
                        Server.NamespaceUris);
                }

                if (!m_certificateGroups.TryGetValue(
                    resolvedGroupId,
                    out ICertificateGroup? certificateGroup))
                {
                    return result = new ServiceResult(
                        StatusCodes.BadInvalidArgument,
                        LocalizedText.From("The certificateGroup is not supported."));
                }

                if (!resolvedTypeId.IsNull)
                {
                    // Only a concrete type of the group can be issued; an abstract
                    // supertype (e.g. ApplicationCertificateType) is not valid.
                    if (!certificateGroup.CertificateTypes.Contains(certificateType =>
                            certificateType == resolvedTypeId))
                    {
                        return result = new ServiceResult(
                            StatusCodes.BadInvalidArgument,
                            LocalizedText.From("The CertificateType is not supported by the certificateGroup."));
                    }
                }
                else
                {
                    resolvedTypeId = certificateGroup.CertificateTypes[0];
                }

                if (!m_certTypeMap.TryGetValue(resolvedTypeId, out string? certificateTypeNameId))
                {
                    return result = new ServiceResult(
                        StatusCodes.BadInvalidArgument,
                        LocalizedText.From("The CertificateType is invalid."));
                }

                // OPC 10000-12 §7.9.4: the private key is returned as "PFX" or
                // "PEM"; the certificate group cannot issue any other format, so
                // reject it now instead of failing the approved request later.
                if (privateKeyFormat != "PFX" && privateKeyFormat != "PEM")
                {
                    return result = new ServiceResult(
                        StatusCodes.BadInvalidArgument,
                        LocalizedText.From("The PrivateKeyFormat must be PFX or PEM."));
                }

                if (!string.IsNullOrEmpty(subjectName))
                {
                    // the parser behind GetSubjectName drops fields without a
                    // value, so check the supplied name before it is normalized.
                    subjectName = QuoteSingleFieldValue(subjectName);
                    if (IsMalformedSubjectName(subjectName))
                    {
                        return result = new ServiceResult(
                            StatusCodes.BadInvalidArgument,
                            LocalizedText.From("The SubjectName is not a valid distinguished name."));
                    }

                    subjectName = GetSubjectName(application, certificateGroup, subjectName);
                    if (!IsValidSubjectName(subjectName))
                    {
                        return result = new ServiceResult(
                            StatusCodes.BadInvalidArgument,
                            LocalizedText.From("The SubjectName is not a valid distinguished name."));
                    }
                }
                else
                {
                    var buffer = new StringBuilder();

                    buffer.Append("CN=");

                    if ((certificateGroup.Id.IsNull ||
                        (certificateGroup.Id == m_defaultApplicationGroupId)) &&
                        (application.ApplicationNames.Count > 0))
                    {
                        buffer.Append(application.ApplicationNames[0]);
                    }
                    else if (certificateGroup.Id == m_defaultHttpsGroupId)
                    {
                        buffer.Append(GetDefaultHttpsDomain(application));
                    }
                    else if (certificateGroup.Id == m_defaultUserTokenGroupId)
                    {
                        buffer.Append(GetDefaultUserToken());
                    }

                    if (!string.IsNullOrEmpty(
                        m_globalDiscoveryServerConfiguration.DefaultSubjectNameContext))
                    {
                        buffer.Append(m_globalDiscoveryServerConfiguration.DefaultSubjectNameContext);
                    }

                    subjectName = buffer.ToString();
                }

                if (domainNames.Count > 0)
                {
                    foreach (string domainName in domainNames)
                    {
                        if (Uri.CheckHostName(domainName) == UriHostNameType.Unknown)
                        {
                            return result = ServiceResult.Create(
                                StatusCodes.BadInvalidArgument,
                                "The domainName ({0}) is not a valid DNS Name or IPAddress.",
                                domainName);
                        }
                    }
                }
                else
                {
                    domainNames = GetDefaultDomainNames(application);
                }

                IUserIdentity? userIdentity = (context as ISessionSystemContext)?.UserIdentity;
                ByteString clientCertificateFingerprint =
                    AuthorizationHelper.GetClientCertificateFingerprint(context);
                requestId = RequireClientCertificateBoundRequestStore().StartBoundNewKeyPairRequest(
                    applicationId,
                    certificateGroup.Configuration.Id!,
                    certificateTypeNameId,
                    subjectName,
                    domainNames,
                    privateKeyFormat,
                    privateKeyPassword?.ToCharArray()!,
                    clientCertificateFingerprint,
                    userIdentity?.DisplayName!);

                if (m_autoApprove)
                {
                    try
                    {
                        CertificateRequestStore.ApproveRequest(requestId, false);
                    }
                    catch
                    {
                        // ignore error as user may not have authorization to approve requests
                    }
                }

                return result = ServiceResult.Good;
            }
            catch (Exception ex)
            {
                auditException = ex;
                throw;
            }
            finally
            {
                if (auditException == null && result != null && StatusCode.IsBad(result.StatusCode))
                {
                    auditException = new ServiceResultException(result);
                }

                ArrayOf<Variant> auditInputs =
                [
                    applicationId,
                    certificateGroupId,
                    certificateTypeId,
                    subjectName,
                    domainNames,
                    privateKeyFormat,
                    Diagnostics.AuditEvents.RedactedPrivateKeyPassword
                ];
                Server.ReportCertificateRequestedAuditEvent(
                    context,
                    objectId,
                    method,
                    auditInputs,
                    resolvedGroupId,
                    resolvedTypeId,
                    m_logger,
                    auditException);
            }
        }

        internal async ValueTask<StartSigningRequestMethodStateResult> OnStartSigningRequestAsync(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            NodeId applicationId,
            NodeId certificateGroupId,
            NodeId certificateTypeId,
            ByteString certificateRequest,
            CancellationToken cancellationToken)
        {
            // Per OPC 10000-12 §7.6.4 / §7.9.3, CertificateRequestedAuditEvent
            // is emitted after the method outcome is known so Status reflects
            // success or failure.
            var result = new StartSigningRequestMethodStateResult();
            Exception? auditException = null;
            NodeId resolvedGroupId = certificateGroupId;
            NodeId resolvedTypeId = certificateTypeId;

            try
            {
                // OPC 10000-12 §7.9.3: shall be called from an encrypted SecureChannel.
                AuthorizationHelper.HasAuthenticatedSecureChannel(context, requireEncryption: true);
                await AuthorizeCertificateApplicationAsync(context, applicationId, cancellationToken)
                    .ConfigureAwait(false);

                ApplicationRecordDataType? application = m_database.GetApplication(applicationId);

                if (application == null)
                {
                    result.ServiceResult = new ServiceResult(
                        StatusCodes.BadNotFound,
                        LocalizedText.From("The ApplicationId does not refer to a valid application."));
                    return result;
                }

                if (resolvedGroupId.IsNull)
                {
                    resolvedGroupId = ExpandedNodeId.ToNodeId(
                        ObjectIds.Directory_CertificateGroups_DefaultApplicationGroup,
                        Server.NamespaceUris);
                }

                if (!m_certificateGroups.TryGetValue(
                    resolvedGroupId,
                    out ICertificateGroup? certificateGroup))
                {
                    result.ServiceResult = new ServiceResult(
                        StatusCodes.BadInvalidArgument,
                        LocalizedText.From("The CertificateGroupId does not refer to a supported certificateGroup."));
                    return result;
                }

                if (!resolvedTypeId.IsNull)
                {
                    // Only a concrete type of the group can be issued; an abstract
                    // supertype (e.g. ApplicationCertificateType) is not valid.
                    if (!certificateGroup.CertificateTypes.Contains(certificateType =>
                            certificateType == resolvedTypeId))
                    {
                        result.ServiceResult = new ServiceResult(
                            StatusCodes.BadInvalidArgument,
                            LocalizedText.From("The CertificateTypeId is not supported by the certificateGroup."));
                        return result;
                    }
                }
                else
                {
                    resolvedTypeId = certificateGroup.CertificateTypes[0];
                }

                if (!m_certTypeMap.TryGetValue(resolvedTypeId, out string? certificateTypeNameId))
                {
                    result.ServiceResult = new ServiceResult(
                        StatusCodes.BadInvalidArgument,
                        LocalizedText.From("The CertificateType is invalid."));
                    return result;
                }

                // verify the CSR integrity for the application and, per
                // OPC 10000-12 §7.9.3, that its key fits the requested type
                await certificateGroup.VerifySigningRequestAsync(
                    application,
                    resolvedTypeId,
                    certificateRequest,
                    cancellationToken).ConfigureAwait(false);

                // store request in the queue for approval
                IUserIdentity? userIdentity = (context as ISessionSystemContext)?.UserIdentity;
                ByteString clientCertificateFingerprint =
                    AuthorizationHelper.GetClientCertificateFingerprint(context);
                result.RequestId = RequireClientCertificateBoundRequestStore().StartBoundSigningRequest(
                    applicationId,
                    certificateGroup.Configuration.Id!,
                    certificateTypeNameId,
                    certificateRequest,
                    clientCertificateFingerprint,
                    userIdentity?.DisplayName!);

                if (m_autoApprove)
                {
                    try
                    {
                        CertificateRequestStore.ApproveRequest(result.RequestId, false);
                    }
                    catch
                    {
                        // ignore error as user may not have authorization to approve requests
                    }
                }

                result.ServiceResult = ServiceResult.Good;
                return result;
            }
            catch (Exception ex)
            {
                auditException = ex;
                throw;
            }
            finally
            {
                if (auditException == null &&
                    result.ServiceResult != null &&
                    StatusCode.IsBad(result.ServiceResult.StatusCode))
                {
                    auditException = new ServiceResultException(result.ServiceResult);
                }

                ArrayOf<Variant> auditInputs =
                [
                    applicationId,
                    certificateGroupId,
                    certificateTypeId,
                    certificateRequest
                ];
                Server.ReportCertificateRequestedAuditEvent(
                    context,
                    objectId,
                    method,
                    auditInputs,
                    resolvedGroupId,
                    resolvedTypeId,
                    m_logger,
                    auditException);
            }
        }

        /// <summary>
        /// Builds the FinishRequest result for a certificate the group failed
        /// to issue.
        /// </summary>
        /// <remarks>
        /// OPC 10000-12 §7.9.5 has no Bad_ConfigurationError: the status of a
        /// <see cref="ServiceResultException"/> is kept (e.g.
        /// Bad_InvalidArgument for a CSR the group cannot sign), any other
        /// failure maps to Bad_RequestNotAllowed, and the text indicates the
        /// exact reason. The exception stays attached to the result.
        /// </remarks>
        internal static ServiceResult CreateIssueFailureResult(
            Exception exception,
            string what,
            NodeId applicationId,
            ApplicationRecordDataType application)
        {
            return ServiceResult.Create(
                exception,
                StatusCodes.BadRequestNotAllowed,
                "Error Generating {0}={1}\nApplicationId={2}\nApplicationUri={3}\nApplicationName={4}",
                what,
                exception.Message,
                applicationId.ToString(),
                application.ApplicationUri ?? string.Empty,
                application.ApplicationNames.IsEmpty
                    ? string.Empty
                    : application.ApplicationNames[0].Text ?? string.Empty);
        }

        internal async ValueTask<FinishRequestMethodStateResult> OnFinishRequestAsync(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            NodeId applicationId,
            NodeId requestId,
            CancellationToken cancellationToken)
        {
            // OPC 10000-12 §7.9.5: the private key is returned, so the
            // channel must be encrypted (Bad_SecurityModeInsufficient).
            AuthorizationHelper.HasAuthenticatedSecureChannel(context, requireEncryption: true);
            bool onboarding = await AuthorizeCertificateApplicationAsync(context, applicationId, cancellationToken)
                .ConfigureAwait(false);
            ICertificateRequestIssuanceStore? issuanceStore = CertificateRequestIssuanceStore;
            if (onboarding && issuanceStore == null)
            {
                throw new ServiceResultException(
                    StatusCodes.BadConfigurationError, "Onboarding certificate completion requires an issuance store.");
            }
            if (issuanceStore == null)
            {
                return await FinishCertificateRequestCoreAsync(
                    context, method, objectId, applicationId, requestId, null, cancellationToken).ConfigureAwait(false);
            }
            await m_finishRequestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // Authorization may have changed while another completion was publishing its receipt.
                await AuthorizeCertificateApplicationAsync(context, applicationId, cancellationToken)
                    .ConfigureAwait(false);
                return await FinishCertificateRequestCoreAsync(
                    context, method, objectId, applicationId, requestId, issuanceStore, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                m_finishRequestGate.Release();
            }
        }

        /// <summary>
        /// Completes an authorized request, retaining its exact issuance before any device privilege changes.
        /// </summary>
        private async ValueTask<FinishRequestMethodStateResult> FinishCertificateRequestCoreAsync(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            NodeId applicationId,
            NodeId requestId,
            ICertificateRequestIssuanceStore? issuanceStore,
            CancellationToken cancellationToken)
        {
            var result = new FinishRequestMethodStateResult();

            ApplicationRecordDataType? application = m_database.GetApplication(applicationId);
            if (application == null)
            {
                result.ServiceResult = new ServiceResult(
                    StatusCodes.BadNotFound,
                    LocalizedText.From("The ApplicationId does not refer to a valid application."));
                return result;
            }

            ByteString clientCertificateFingerprint = AuthorizationHelper.GetClientCertificateFingerprint(context);
            CertificateRequestState state = RequireClientCertificateBoundRequestStore().FinishBoundRequest(
                applicationId,
                requestId,
                clientCertificateFingerprint,
                out string? certificateGroupId,
                out string? certificateTypeId,
                out ByteString generatedCertificate,
                out ByteString privateKey);

            result.Certificate = generatedCertificate;
            result.PrivateKey = privateKey;

            result.ServiceResult = VerifyApprovedState(state)!;
            if (result.ServiceResult != null)
            {
                return result;
            }

            ICertificateGroup? certificateGroup = null;
            if (!string.IsNullOrWhiteSpace(certificateGroupId))
            {
                foreach (KeyValuePair<NodeId, ICertificateGroup> group in m_certificateGroups)
                {
                    if (string.Equals(
                            group.Value.Configuration.Id,
                            certificateGroupId,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        certificateGroup = group.Value;
                        break;
                    }
                }
            }

            if (certificateGroup == null)
            {
                result.ServiceResult = new ServiceResult(
                    StatusCodes.BadInvalidArgument,
                    LocalizedText.From("The CertificateGroupId does not refer to a supported certificate group."));
                return result;
            }

            NodeId certificateTypeNodeId = m_certTypeMap
                .Where(
                    pair => pair.Value
                        .Equals(certificateTypeId, StringComparison.OrdinalIgnoreCase))
                .Select(pair => pair.Key)
                .SingleOrDefault();

            if (!certificateTypeNodeId.IsNull &&
                !certificateGroup.CertificateTypes.Contains(certificateType =>
                    Server.TypeTree.IsTypeOf(certificateType, certificateTypeNodeId)))
            {
                result.ServiceResult = new ServiceResult(
                    StatusCodes.BadInvalidArgument,
                    LocalizedText.From("The CertificateTypeId is not supported by the certificateGroup."));
                return result;
            }

            if (issuanceStore != null)
            {
                CertificateRequestIssuance receipt = await issuanceStore.GetOrCreateAsync(
                    applicationId, requestId,
                    async token =>
                    {
                        FinishRequestMethodStateResult issued = await GenerateCertificateIssuanceAsync(
                            application, applicationId, requestId, certificateGroup, certificateTypeNodeId,
                            generatedCertificate, privateKey, token).ConfigureAwait(false);
                        if (ServiceResult.IsBad(issued.ServiceResult))
                        {
                            throw new ServiceResultException(issued.ServiceResult);
                        }
                        return new CertificateRequestIssuance(
                            certificateGroupId!, certificateTypeId!, issued.Certificate, issued.PrivateKey,
                            issued.IssuerCertificates);
                    },
                    cancellationToken).ConfigureAwait(false);
                if (!string.Equals(receipt.CertificateGroupId, certificateGroupId, StringComparison.Ordinal) ||
                    !string.Equals(receipt.CertificateTypeId, certificateTypeId, StringComparison.Ordinal) ||
                    (!generatedCertificate.IsEmpty && generatedCertificate != receipt.Certificate) ||
                    (!privateKey.IsEmpty && privateKey != receipt.PrivateKey))
                {
                    throw new ServiceResultException(
                        StatusCodes.BadInvalidState, "The retained issuance does not match the approved request.");
                }
                result.Certificate = receipt.Certificate;
                result.PrivateKey = receipt.PrivateKey;
                result.IssuerCertificates = receipt.IssuerCertificates;
            }
            else
            {
                result = await GenerateCertificateIssuanceAsync(
                    application, applicationId, requestId, certificateGroup, certificateTypeNodeId,
                    generatedCertificate, privateKey, cancellationToken).ConfigureAwait(false);
                if (ServiceResult.IsBad(result.ServiceResult))
                {
                    return result;
                }
            }

            if (DeviceRegistrarCertificateAuthorization is { } onboarding)
            {
                await onboarding.RecordCertificateIssuedAsync(
                    context, application, result.Certificate, cancellationToken).ConfigureAwait(false);
            }

            await PublishCertificateIssuanceAsync(
                applicationId, requestId, certificateGroup, certificateTypeNodeId, result.Certificate,
                cancellationToken).ConfigureAwait(false);

            // FinishRequest has only applicationId/requestId inputs. Never place private-key output in audit.
            ArrayOf<Variant> inputArguments = [applicationId, requestId];
            Server.ReportCertificateDeliveredAuditEvent(context, objectId, method, inputArguments, m_logger);

            result.ServiceResult = ServiceResult.Good;
            return result;
        }

        /// <summary>
        /// Produces the certificate, private-key output and issuer chain without publishing device privilege.
        /// </summary>
        private async ValueTask<FinishRequestMethodStateResult> GenerateCertificateIssuanceAsync(
            ApplicationRecordDataType application,
            NodeId applicationId,
            NodeId requestId,
            ICertificateGroup certificateGroup,
            NodeId certificateTypeNodeId,
            ByteString generatedCertificate,
            ByteString privateKey,
            CancellationToken cancellationToken)
        {
            var result = new FinishRequestMethodStateResult
            {
                Certificate = generatedCertificate,
                PrivateKey = privateKey
            };
            Certificate? certificate = null;
            try
            {
                if (generatedCertificate.IsEmpty)
                {
                    CertificateRequestState state = CertificateRequestStore.ReadRequest(
                        applicationId, requestId, out _, out _,
                        out ByteString certificateRequest, out string? subjectName,
                        out string[]? domainNames, out string? privateKeyFormat,
                        out ReadOnlySpan<char> privateKeyPassword);
                    result.ServiceResult = VerifyApprovedState(state)!;
                    if (result.ServiceResult != null)
                    {
                        return result;
                    }
                    try
                    {
                        if (!certificateRequest.IsEmpty)
                        {
                            certificate = await certificateGroup.SigningRequestAsync(
                                application, certificateTypeNodeId, GetDefaultDomainNames(application),
                                certificateRequest, cancellationToken).ConfigureAwait(false);
                        }
                        else
                        {
                            char[] password = privateKeyPassword.ToArray();
                            try
                            {
                                X509Certificate2KeyPair pair = await certificateGroup.NewKeyPairRequestAsync(
                                    application, certificateTypeNodeId, subjectName!, domainNames!, privateKeyFormat!,
                                    password, cancellationToken).ConfigureAwait(false);
                                certificate = pair.Certificate;
                                result.PrivateKey = pair.PrivateKey;
                            }
                            finally
                            {
                                Array.Clear(password, 0, password.Length);
                            }
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception error)
                    {
                        m_logger.FinishRequestIssueFailed(error, requestId, application.ApplicationUri);
                        result.ServiceResult = CreateIssueFailureResult(
                            error, certificateRequest.IsEmpty ? "New Key Pair Certificate" : "Certificate",
                            applicationId, application);
                        return result;
                    }
                    result.Certificate = certificate.RawData.ToByteString();
                }
                else
                {
                    certificate = Certificate.FromRawData(generatedCertificate);
                }

                // Every certificate signed for the application is in the
                // application certificate store before it is retained or
                // delivered, so UnregisterApplication and RevokeCertificate
                // find it even when the publication never completes.
                await RecordIssuedCertificateAsync(applicationId, certificate).ConfigureAwait(false);

                result.IssuerCertificates = await BuildIssuerCertificateChainAsync(
                    certificate, certificateGroup, certificateTypeNodeId, cancellationToken).ConfigureAwait(false);
                return result;
            }
            finally
            {
                certificate?.Dispose();
            }
        }

        public ServiceResult OnGetCertificateGroups(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            NodeId applicationId,
            ref ArrayOf<NodeId> certificateGroupIds)
        {
            AuthorizationHelper.HasAuthorization(
                context,
                ServerAuthorizationDecision.CertificateManagement,
                AuthorizationHelper.CertificateAuthorityAdminOrSelfAdminOrAppAdmin,
                applicationId);

            ApplicationRecordDataType? application = m_database.GetApplication(applicationId);

            if (application == null)
            {
                return new ServiceResult(
                    StatusCodes.BadNotFound,
                    LocalizedText.From("The ApplicationId does not refer to a valid application."));
            }

            var certificateGroupIdList = new List<NodeId>();
            foreach (KeyValuePair<NodeId, ICertificateGroup> certificateGroup in m_certificateGroups)
            {
                certificateGroupIdList.Add(certificateGroup.Key);
            }
            certificateGroupIds = [.. certificateGroupIdList];

            return ServiceResult.Good;
        }

        public ServiceResult OnGetTrustList(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            NodeId applicationId,
            NodeId certificateGroupId,
            ref NodeId trustListId)
        {
            if (DeviceRegistrarCertificateAuthorization != null)
            {
                throw new ServiceResultException(
                    StatusCodes.BadNotSupported, "Onboarding authorization requires the asynchronous handler.");
            }
            AuthorizationHelper.HasAuthorization(
                context,
                ServerAuthorizationDecision.CertificateManagement,
                AuthorizationHelper.CertificateAuthorityAdminOrSelfAdminOrAppAdmin,
                applicationId);

            return GetTrustListCore(applicationId, certificateGroupId, ref trustListId);
        }

        /// <summary>
        /// Resolves the group TrustList after the caller's application-specific authorization.
        /// </summary>
        private ServiceResult GetTrustListCore(
            NodeId applicationId,
            NodeId certificateGroupId,
            ref NodeId trustListId)
        {
            ApplicationRecordDataType? application = m_database.GetApplication(applicationId);

            if (application == null)
            {
                return new ServiceResult(
                    StatusCodes.BadNotFound,
                    LocalizedText.From("The ApplicationId does not refer to a valid application."));
            }

            if (certificateGroupId.IsNull)
            {
                certificateGroupId = m_defaultApplicationGroupId;
            }

            trustListId = GetTrustListId(certificateGroupId);

            if (trustListId.IsNull)
            {
                return new ServiceResult(
                    StatusCodes.BadNotFound,
                    LocalizedText.From("The CertificateGroupId does not refer to a group that is valid for the application."));
            }

            return ServiceResult.Good;
        }

        public ServiceResult OnGetCertificateStatus(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            NodeId applicationId,
            NodeId certificateGroupId,
            NodeId certificateTypeId,
            ref bool updateRequired)
        {
            // Per OPC 10000-12 §7.6.12 GetCertificateStatus shall be called from
            // a Client with the CertificateAuthorityAdmin Role, the
            // ApplicationSelfAdmin Privilege, or the ApplicationAdmin Privilege.
            AuthorizationHelper.HasAuthorization(
                context,
                ServerAuthorizationDecision.CertificateManagement,
                AuthorizationHelper.CertificateAuthorityAdminOrSelfAdminOrAppAdmin,
                applicationId);

            ApplicationRecordDataType? application = m_database.GetApplication(applicationId);

            if (application == null)
            {
                return new ServiceResult(
                    StatusCodes.BadNotFound,
                    LocalizedText.From("The ApplicationId does not refer to a valid application."));
            }

            if (certificateGroupId.IsNull)
            {
                certificateGroupId = m_defaultApplicationGroupId;
            }

            bool? updateRequiredResult = GetCertificateStatus(
                certificateGroupId,
                certificateTypeId);
            if (updateRequiredResult == null)
            {
                return new ServiceResult(
                    StatusCodes.BadNotFound,
                    LocalizedText.From(
                        "The CertificateGroupId and CertificateTypeId do not refer to a group and type that is valid for the application."));
            }

            updateRequired = (bool)updateRequiredResult;

            return ServiceResult.Good;
        }

        private void HasTrustListAccess(
            ISystemContext context,
            CertificateStoreIdentifier trustedStore)
        {
            AuthorizationHelper.HasTrustListAccess(
                context,
                trustedStore,
                m_certTypeMap,
                m_database);
        }

        private static ServiceResult? VerifyApprovedState(CertificateRequestState state)
        {
            switch (state)
            {
                case CertificateRequestState.New:
                    return new ServiceResult(
                        StatusCodes.BadNothingToDo,
                        LocalizedText.From("The request has not been approved by the administrator."));
                case CertificateRequestState.Rejected:
                    return new ServiceResult(
                        StatusCodes.BadRequestNotAllowed,
                        LocalizedText.From("The request has been rejected by the administrator."));
                case CertificateRequestState.Accepted:
                    return new ServiceResult(
                        StatusCodes.BadInvalidArgument,
                        LocalizedText.From("The request has already been accepted by the application."));
                case CertificateRequestState.Approved:
                    return null;
                default:
                    throw ServiceResultException.Unexpected(
                        $"Unexpected CertificateRequestState {state}");
            }
        }

        private ValueTask<GetServiceDescriptionMethodStateResult> OnGetServiceDescription(
            NodeCallbackContext context,
            GetServiceDescriptionMethodState method,
            NodeId objectId)
        {
            AuthorizationHelper.HasAuthenticatedSecureChannel(context.SystemContext);

            var result = new GetServiceDescriptionMethodStateResult { ServiceResult = ServiceResult.Good };

            // Read the ServiceUri and ServiceCertificate from the parent
            // AuthorizationServiceState instance; these are populated from
            // the predefined nodeset.
            if (method.Parent is AuthorizationServiceState parentService)
            {
                result.ServiceUri = parentService.ServiceUri?.Value ?? string.Empty;
                result.ServiceCertificate = parentService.ServiceCertificate?.Value ?? default;
                result.UserTokenPolicies = ResolveServiceUserTokenPolicies(parentService);
            }
            else
            {
                // Guarantee a valid, non-null output even for a detached Method
                // node: a null array cannot round-trip through the Method call.
                result.UserTokenPolicies = [];
            }

            return new ValueTask<GetServiceDescriptionMethodStateResult>(result);
        }

        /// <summary>
        /// Resolves the UserTokenPolicies advertised by GetServiceDescription.
        /// The optional <c>UserTokenPolicies</c> Property may be absent on the
        /// AuthorizationService instance, so fall back to the Server's configured
        /// user token policies. The result is always non-null so the Method
        /// output round-trips (OPC 10000-12 §9).
        /// </summary>
        private ArrayOf<UserTokenPolicy> ResolveServiceUserTokenPolicies(AuthorizationServiceState service)
        {
            if (service.UserTokenPolicies is { } policyNode && !policyNode.Value.IsNull)
            {
                return policyNode.Value;
            }

            if (m_configuration.ServerConfiguration is { } serverConfiguration &&
                !serverConfiguration.UserTokenPolicies.IsNull)
            {
                return serverConfiguration.UserTokenPolicies;
            }

            return [];
        }

        /// <summary>
        /// Handles the legacy Part 12 <c>RequestAccessToken</c> method.
        /// Prefer <see cref="OnStartRequestTokenAsync"/> and
        /// <see cref="OnFinishRequestTokenAsync"/> for v1.05 clients.
        /// </summary>
        private async ValueTask<RequestAccessTokenMethodStateResult> OnRequestAccessTokenAsync(
            NodeCallbackContext callContext,
            RequestAccessTokenMethodState method,
            NodeId objectId,
            UserIdentityToken identityToken,
            string resourceId)
        {
            ISystemContext context = callContext.SystemContext;
            CancellationToken cancellationToken = callContext.CancellationToken;

            AuthorizationHelper.HasAuthenticatedSecureChannel(context, requireEncryption: true);

            var result = new RequestAccessTokenMethodStateResult();

            ArrayOf<Variant> auditInputs =
            [
                Diagnostics.AuditEvents.RedactUserIdentityToken(identityToken),
                resourceId
            ];
            IAccessTokenProvider provider = GetAccessTokenProvider(
                context,
                objectId,
                method,
                auditInputs,
                "RequestAccessToken is not implemented by this GDS. Set AccessTokenProvider to enable.");

            try
            {
                // Bind the request to the session identity so the configured
                // access control applies and the token subject is the caller.
                IUserIdentity? callerIdentity = (context as ISessionSystemContext)?.UserIdentity;
#pragma warning disable CS0618 // Legacy wire method is intentionally kept functional.
                result.AccessToken = provider is ICallerIdentityAccessTokenProvider callerAware
                    ? await callerAware.RequestAccessTokenAsync(
                        identityToken, resourceId, callerIdentity, cancellationToken).ConfigureAwait(false)
                    : await provider.RequestAccessTokenAsync(
                        identityToken, resourceId, cancellationToken).ConfigureAwait(false);
#pragma warning restore CS0618
            }
            catch (Exception ex)
            {
                Server.ReportAccessTokenIssuedAuditEvent(
                    context, objectId, method, auditInputs, m_logger, ex);
                throw;
            }

            Server.ReportAccessTokenIssuedAuditEvent(
                context, objectId, method, auditInputs, m_logger);

            result.ServiceResult = ServiceResult.Good;
            return result;
        }

        private async ValueTask<StartRequestTokenMethodStateResult> OnStartRequestTokenAsync(
            NodeCallbackContext callContext,
            StartRequestTokenMethodState method,
            NodeId objectId,
            string resourceId,
            string policyId,
            ByteString requestorData)
        {
            ISystemContext context = callContext.SystemContext;
            CancellationToken cancellationToken = callContext.CancellationToken;

            AuthorizationHelper.HasAuthenticatedSecureChannel(context, requireEncryption: true);

            var result = new StartRequestTokenMethodStateResult();
            ArrayOf<Variant> auditInputs = [resourceId, policyId, requestorData];

            IAccessTokenProvider provider = GetAccessTokenProvider(
                context,
                objectId,
                method,
                auditInputs,
                "StartRequestToken is not implemented by this GDS. Set AccessTokenProvider to enable.");

            try
            {
                IUserIdentity? callerIdentity = (context as ISessionSystemContext)?.UserIdentity;

                (ByteString serviceData, Guid requestId) = provider is ICallerIdentityAccessTokenProvider callerAware
                    ? await callerAware.StartRequestTokenAsync(
                        resourceId,
                        policyId,
                        requestorData,
                        callerIdentity,
                        cancellationToken).ConfigureAwait(false)
                    : await provider.StartRequestTokenAsync(
                        resourceId,
                        policyId,
                        requestorData,
                        cancellationToken).ConfigureAwait(false);

                result.ServiceData = serviceData;
                result.RequestId = requestId;
            }
            catch (Exception ex)
            {
                Server.ReportAccessTokenIssuedAuditEvent(
                    context, objectId, method, auditInputs, m_logger, ex);
                throw;
            }

            Server.ReportAccessTokenIssuedAuditEvent(
                context, objectId, method, auditInputs, m_logger);

            result.ServiceResult = ServiceResult.Good;
            return result;
        }

        private async ValueTask<FinishRequestTokenMethodStateResult> OnFinishRequestTokenAsync(
            NodeCallbackContext callContext,
            FinishRequestTokenMethodState method,
            NodeId objectId,
            Uuid requestId,
            ArrayOf<string> requestedRoles,
            UserIdentityToken userIdentityToken,
            SignatureData userTokenSignature)
        {
            ISystemContext context = callContext.SystemContext;
            CancellationToken cancellationToken = callContext.CancellationToken;

            AuthorizationHelper.HasAuthenticatedSecureChannel(context, requireEncryption: true);

            var result = new FinishRequestTokenMethodStateResult();
            ArrayOf<Variant> auditInputs =
            [
                requestId,
                requestedRoles,
                // The token secret and the proof-of-possession signature must
                // not be published to audit subscribers.
                Diagnostics.AuditEvents.RedactUserIdentityToken(userIdentityToken),
                Variant.Null
            ];

            IAccessTokenProvider provider = GetAccessTokenProvider(
                context,
                objectId,
                method,
                auditInputs,
                "FinishRequestToken is not implemented by this GDS. Set AccessTokenProvider to enable.");

            try
            {
                AccessTokenResult atr = await provider.FinishRequestTokenAsync(
                    requestId, requestedRoles, userIdentityToken, userTokenSignature, cancellationToken)
                    .ConfigureAwait(false);

                result.AccessToken = atr.AccessToken;
                result.AccessTokenExpiryTime = atr.AccessTokenExpiryTime;
                result.RefreshToken = atr.RefreshToken ?? string.Empty;
                result.RefreshTokenExpiryTime = atr.RefreshTokenExpiryTime;
            }
            catch (Exception ex)
            {
                Server.ReportAccessTokenIssuedAuditEvent(
                    context, objectId, method, auditInputs, m_logger, ex);
                throw;
            }

            Server.ReportAccessTokenIssuedAuditEvent(
                context, objectId, method, auditInputs, m_logger);

            result.ServiceResult = ServiceResult.Good;
            return result;
        }

        private async ValueTask<RefreshTokenMethodStateResult> OnRefreshTokenAsync(
            NodeCallbackContext callContext,
            RefreshTokenMethodState method,
            NodeId objectId,
            string resourceId,
            string currentRefreshToken)
        {
            ISystemContext context = callContext.SystemContext;
            CancellationToken cancellationToken = callContext.CancellationToken;

            AuthorizationHelper.HasAuthenticatedSecureChannel(context, requireEncryption: true);

            var result = new RefreshTokenMethodStateResult();
            ArrayOf<Variant> auditInputs = [resourceId];

            IAccessTokenProvider provider = GetAccessTokenProvider(
                context,
                objectId,
                method,
                auditInputs,
                "RefreshToken is not implemented by this GDS. Set AccessTokenProvider to enable.");

            try
            {
                AccessTokenResult atr = await provider
                    .RefreshTokenAsync(resourceId, currentRefreshToken, cancellationToken)
                    .ConfigureAwait(false);

                result.AccessToken = atr.AccessToken;
                result.AccessTokenExpiryTime = atr.AccessTokenExpiryTime;
                result.NewRefreshToken = atr.RefreshToken ?? string.Empty;
                result.NewRefreshTokenExpiryTime = atr.RefreshTokenExpiryTime;
            }
            catch (Exception ex)
            {
                Server.ReportAccessTokenIssuedAuditEvent(
                    context, objectId, method, auditInputs, m_logger, ex);
                throw;
            }

            Server.ReportAccessTokenIssuedAuditEvent(
                context, objectId, method, auditInputs, m_logger);

            result.ServiceResult = ServiceResult.Good;
            return result;
        }

        private IAccessTokenProvider GetAccessTokenProvider(
            ISystemContext context,
            NodeId objectId,
            MethodState method,
            ArrayOf<Variant> auditInputs,
            string message)
        {
            if (AccessTokenProvider != null)
            {
                return AccessTokenProvider;
            }

            var ex = new ServiceResultException(StatusCodes.BadNotSupported, message);
            Server.ReportAccessTokenIssuedAuditEvent(
                context, objectId, method, auditInputs, m_logger, ex);
            throw ex;
        }

        private async ValueTask<KeyCredentialStartRequestMethodStateResult> OnKeyCredentialStartRequestAsync(
            NodeCallbackContext callContext,
            KeyCredentialStartRequestMethodState method,
            NodeId objectId,
            string applicationUri,
            ByteString publicKey,
            string securityPolicyUri,
            ArrayOf<NodeId> requestedRoles)
        {
            ISystemContext context = callContext.SystemContext;
            CancellationToken cancellationToken = callContext.CancellationToken;

            ArrayOf<Variant> auditInputs = [applicationUri, publicKey, securityPolicyUri, requestedRoles];
            NodeId requestId;
            try
            {
                AuthorizationHelper.HasAuthenticatedSecureChannel(context, requireEncryption: true);
                if (!string.IsNullOrEmpty(securityPolicyUri) && publicKey.IsEmpty)
                {
                    // OPC 10000-12 §8.5.5: if the SecurityPolicyUri is provided
                    // the PublicKey shall be provided.
                    throw new ServiceResultException(
                        StatusCodes.BadInvalidArgument,
                        "A PublicKey is required when a SecurityPolicyUri is provided.");
                }
                if (!publicKey.IsEmpty && string.IsNullOrEmpty(securityPolicyUri))
                {
                    // OPC 10000-12 §8.5.5: if the PublicKey is provided the
                    // SecurityPolicyUri shall be provided.
                    throw new ServiceResultException(
                        StatusCodes.BadInvalidArgument,
                        "A SecurityPolicyUri is required when a PublicKey is provided.");
                }
                if (!publicKey.IsEmpty)
                {
                    // OPC 10000-12 §8.5.5 / §8.5.6: a PublicKey asks for the secret
                    // encrypted with it (RsaEncryptedSecret/EccEncryptedSecret).
                    // Encrypting the secret is not implemented, so reject the
                    // request instead of returning the secret in plain text.
                    throw new ServiceResultException(
                        StatusCodes.BadSecurityPolicyRejected,
                        "Encrypting the KeyCredential secret with a PublicKey is not supported.");
                }
                ByteString clientCertificateFingerprint =
                    AuthorizationHelper.GetClientCertificateFingerprint(context);
                NodeId applicationId = ResolveKeyCredentialApplicationId(m_database, applicationUri);
                AuthorizationHelper.HasAuthorization(
                    context,
                    ServerAuthorizationDecision.KeyCredentialManagement,
                    AuthorizationHelper.KeyCredentialAdminOrSelfAdminOrAppAdmin,
                    applicationId);
                IApplicationOwnedKeyCredentialRequestStore store = GetApplicationOwnedKeyCredentialStore();

                m_logger.OnKeyCredentialStartRequest(applicationUri);

                requestId = await store.StartOwnedBoundRequestAsync(
                    applicationUri,
                    applicationId,
                    publicKey,
                    securityPolicyUri,
                    requestedRoles,
                    clientCertificateFingerprint,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Server.ReportKeyCredentialRequestedAuditEvent(
                    context, objectId, method, auditInputs, m_logger, ex);
                throw;
            }

            Server.ReportKeyCredentialRequestedAuditEvent(
                context, objectId, method, auditInputs, m_logger);

            return new KeyCredentialStartRequestMethodStateResult
            {
                ServiceResult = ServiceResult.Good,
                RequestId = requestId
            };
        }

        private async ValueTask<KeyCredentialFinishRequestMethodStateResult> OnKeyCredentialFinishRequestAsync(
            NodeCallbackContext callContext,
            KeyCredentialFinishRequestMethodState method,
            NodeId objectId,
            NodeId requestId,
            bool cancelRequest)
        {
            ISystemContext context = callContext.SystemContext;
            CancellationToken cancellationToken = callContext.CancellationToken;

            ArrayOf<Variant> auditInputs = [requestId, cancelRequest];
            try
            {
                AuthorizationHelper.HasAuthenticatedSecureChannel(context, requireEncryption: true);
                ByteString clientCertificateFingerprint =
                    AuthorizationHelper.GetClientCertificateFingerprint(context);
                IApplicationOwnedKeyCredentialRequestStore store = GetApplicationOwnedKeyCredentialStore();
                NodeId applicationId = await store
                    .GetRequestApplicationIdAsync(requestId, cancellationToken)
                    .ConfigureAwait(false);
                AuthorizationHelper.HasAuthorization(
                    context,
                    ServerAuthorizationDecision.KeyCredentialManagement,
                    AuthorizationHelper.KeyCredentialAdminOrSelfAdminOrAppAdmin,
                    applicationId);

                m_logger.OnKeyCredentialFinishRequest(requestId);

                FinishKeyCredentialRequestResult finished =
                    await store.FinishOwnedBoundRequestAsync(
                        requestId,
                        cancelRequest,
                        applicationId,
                        clientCertificateFingerprint,
                        cancellationToken).ConfigureAwait(false);
                KeyCredentialFinishRequestMethodStateResult result =
                    CreateKeyCredentialFinishResult(finished, cancelRequest);

                if (StatusCode.IsBad(result.ServiceResult.StatusCode))
                {
                    var exception = new ServiceResultException(result.ServiceResult);
                    Server.ReportKeyCredentialDeliveredAuditEvent(
                        context, objectId, method, auditInputs, m_logger, exception);
                    return result;
                }

                Server.ReportKeyCredentialDeliveredAuditEvent(
                    context, objectId, method, auditInputs, m_logger);

                return result;
            }
            catch (Exception ex)
            {
                Server.ReportKeyCredentialDeliveredAuditEvent(
                    context, objectId, method, auditInputs, m_logger, ex);
                throw;
            }
        }

        private async ValueTask<KeyCredentialRevokeMethodStateResult> OnKeyCredentialRevokeAsync(
            NodeCallbackContext callContext,
            KeyCredentialRevokeMethodState method,
            NodeId objectId,
            string credentialId)
        {
            ISystemContext context = callContext.SystemContext;
            CancellationToken cancellationToken = callContext.CancellationToken;

            ArrayOf<Variant> auditInputs = [credentialId];
            try
            {
                AuthorizationHelper.HasAuthenticatedSecureChannel(context, requireEncryption: true);
                _ = AuthorizationHelper.GetClientCertificateFingerprint(context);
                IApplicationOwnedKeyCredentialRequestStore store = GetApplicationOwnedKeyCredentialStore();
                NodeId applicationId = await store
                    .GetCredentialApplicationIdAsync(credentialId, cancellationToken)
                    .ConfigureAwait(false);
                AuthorizationHelper.HasAuthorization(
                    context,
                    ServerAuthorizationDecision.KeyCredentialManagement,
                    AuthorizationHelper.KeyCredentialAdminOrSelfAdminOrAppAdmin,
                    applicationId);

                m_logger.OnKeyCredentialRevoke(credentialId);

                await store
                    .RevokeOwnedAsync(credentialId, applicationId, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Server.ReportKeyCredentialRevokedAuditEvent(
                    context, objectId, method, auditInputs, m_logger, ex);
                throw;
            }

            Server.ReportKeyCredentialRevokedAuditEvent(
                context, objectId, method, auditInputs, m_logger);

            return new KeyCredentialRevokeMethodStateResult { ServiceResult = ServiceResult.Good };
        }

        internal static NodeId ResolveKeyCredentialApplicationId(
            IApplicationsDatabase database,
            string applicationUri)
        {
            if (database == null)
            {
                throw new ArgumentNullException(nameof(database));
            }
            if (string.IsNullOrWhiteSpace(applicationUri))
            {
                throw new ServiceResultException(
                    StatusCodes.BadNotFound,
                    "The ApplicationUri is not known to the GDS.");
            }

            ApplicationRecordDataType[] matches = database
                .FindApplications(applicationUri)?
                .Where(application => string.Equals(
                    application.ApplicationUri,
                    applicationUri,
                    StringComparison.Ordinal))
                .ToArray() ??
                [];
            if (matches.Length == 0)
            {
                throw new ServiceResultException(
                    StatusCodes.BadNotFound,
                    "The ApplicationUri is not known to the GDS.");
            }
            if (matches.Length != 1 || matches[0].ApplicationId.IsNull)
            {
                throw new ServiceResultException(
                    StatusCodes.BadConfigurationError,
                    "The ApplicationUri does not uniquely identify a registered application.");
            }

            return matches[0].ApplicationId;
        }

        internal static ServiceResult GetKeyCredentialFinishServiceResult(
            KeyCredentialRequestState state,
            bool cancelRequest)
        {
            if (state == KeyCredentialRequestState.New)
            {
                return new ServiceResult(StatusCodes.BadRequestNotComplete);
            }
            if (state == KeyCredentialRequestState.Rejected && !cancelRequest)
            {
                return new ServiceResult(StatusCodes.BadRequestNotAllowed);
            }
            return ServiceResult.Good;
        }

        internal static KeyCredentialFinishRequestMethodStateResult CreateKeyCredentialFinishResult(
            FinishKeyCredentialRequestResult finished,
            bool cancelRequest)
        {
            ServiceResult serviceResult =
                GetKeyCredentialFinishServiceResult(finished.State, cancelRequest);
            if (StatusCode.IsBad(serviceResult.StatusCode) || cancelRequest)
            {
                return new KeyCredentialFinishRequestMethodStateResult
                {
                    ServiceResult = serviceResult
                };
            }

            return new KeyCredentialFinishRequestMethodStateResult
            {
                ServiceResult = ServiceResult.Good,
                CredentialId = finished.CredentialId ?? string.Empty,
                CredentialSecret = finished.CredentialSecret,
                CertificateThumbprint = finished.CertificateThumbprint ?? string.Empty,
                SecurityPolicyUri = finished.SecurityPolicyUri ?? string.Empty,
                GrantedRoles = finished.GrantedRoles
            };
        }

        private IApplicationOwnedKeyCredentialRequestStore GetApplicationOwnedKeyCredentialStore()
        {
            return KeyCredentialRequestStore as IApplicationOwnedKeyCredentialRequestStore ??
                throw new ServiceResultException(
                    StatusCodes.BadSecurityChecksFailed,
                    "The key-credential store does not support application ownership checks.");
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Resource ownership rather than address-space plumbing: the
        /// certificate groups and the certificate stores their trust-list
        /// handlers hold open are acquired while the address space comes up
        /// and have to be released deterministically. The fluent registries
        /// (events, simulation, monitored sources) are torn down by the base
        /// class.
        /// </remarks>
        public override async ValueTask DeleteAddressSpaceAsync(CancellationToken cancellationToken = default)
        {
            await StopLdsImportAsync().ConfigureAwait(false);
            await StopAliasNameAggregationAsync().ConfigureAwait(false);
            await base.DeleteAddressSpaceAsync(cancellationToken).ConfigureAwait(false);
        }

        /// <inheritdoc/>
        protected override async ValueTask DisposeAsyncCore()
        {
            var failures = new List<Exception>();
            try
            {
                await StopLdsImportAsync().ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                failures.Add(error);
            }
            try
            {
                await StopAliasNameAggregationAsync().ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                failures.Add(error);
            }
            try
            {
                await base.DisposeAsyncCore().ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                failures.Add(error);
            }
            try
            {
                m_finishRequestGate.Dispose();
                m_publicationLock.Dispose();
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                failures.Add(error);
            }
            foreach (ICertificateGroup certificateGroup in m_ownedCertificateGroups)
            {
                try
                {
                    (certificateGroup.DefaultTrustList?.Handle as IDisposable)?.Dispose();
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    failures.Add(error);
                }
                try
                {
                    certificateGroup.Dispose();
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    failures.Add(error);
                }
            }
            m_ownedCertificateGroups.Clear();
            m_certificateGroups.Clear();
            if (failures.Count > 0)
            {
                throw new AggregateException("GDS resource disposal failed.", failures);
            }
        }

        /// <summary>
        /// Gets or sets the hosted GDS store resolver, when supplied separately.
        /// </summary>
        internal ICertificateStoreResolver? HostedStoreResolver { get; set; }

        /// <summary>
        /// Opens stores through the hosted resolver or the server's certificate manager.
        /// </summary>
        private ICertificateStoreResolver? StoreResolver =>
            HostedStoreResolver ?? m_configuration.CertificateManager as ICertificateStoreResolver;

        /// <summary>
        /// Opens a store through <see cref="StoreResolver"/>.
        /// </summary>
        /// <exception cref="ServiceResultException">The identifier has no store path.</exception>
        private ICertificateStore OpenStore(CertificateStoreIdentifier storeIdentifier)
        {
            return storeIdentifier.OpenStore(Server.Telemetry, StoreResolver) ??
                throw ServiceResultException.ConfigurationError(
                    "The certificate store {0} cannot be opened.", storeIdentifier);
        }

        private readonly bool m_autoApprove;

        private readonly ApplicationConfiguration m_configuration;
        private readonly GlobalDiscoveryServerConfiguration m_globalDiscoveryServerConfiguration;
        private readonly IApplicationsDatabase m_database;
        private readonly ICertificateRequest m_request;
        private readonly ICertificateGroup m_certificateGroupFactory;

        /// <summary>
        /// The certificate authorities this manager brought up and therefore
        /// owns, in configuration order. Filled while the address space comes
        /// up; Dispose releases them from here.
        /// </summary>
        private readonly List<ICertificateGroup> m_ownedCertificateGroups;

        /// <summary>
        /// The same groups indexed by the NodeId of the certificate group node
        /// each is bound to. A group only learns that id in the Configure
        /// pass, so this index stays empty until then.
        /// </summary>
        private readonly Dictionary<NodeId, ICertificateGroup> m_certificateGroups;
        private Dictionary<NodeId, string> m_certTypeMap = [];
        private IKeyCredentialRequestStore? m_keyCredentialStore;
        private static readonly Dictionary<NodeId, string> s_certificateTypeMap = CreateCertificateTypeMap();
        private static readonly char[] s_quoteOrFieldDelimiter = ['"', '/'];
        private static readonly char[] s_plusOrSemicolon = ['+', ';'];

        /// <summary>
        /// Gets or sets the key-credential request store used by
        /// KeyCredentialService handler methods. When <c>null</c> an
        /// in-memory store is created lazily on first use.
        /// </summary>
        public IKeyCredentialRequestStore KeyCredentialRequestStore
        {
            get => m_keyCredentialStore ??= new InMemoryKeyCredentialRequestStore();
            set => m_keyCredentialStore = value;
        }

        /// <summary>
        /// Gets or sets the access-token provider used by
        /// AuthorizationService handler methods. When <c>null</c> the
        /// built-in handlers return <c>Bad_NotSupported</c>.
        /// </summary>
        public IAccessTokenProvider? AccessTokenProvider { get; set; }
    }

    internal static partial class ApplicationsNodeManagerLog
    {
        [LoggerMessage(EventId = GdsServerCommonEventIds.ApplicationsNodeManager + 0, Level = LogLevel.Information,
            Message = "QueryServers Returned: {Count} records")]
        public static partial void QueryServersReturned(this ILogger logger, int count);

        [LoggerMessage(EventId = GdsServerCommonEventIds.ApplicationsNodeManager + 1, Level = LogLevel.Information,
            Message = "Server Found at {DiscoveryUrl}")]
        public static partial void ServerFound(this ILogger logger, [NetworkAddress] string? discoveryUrl);

        [LoggerMessage(EventId = GdsServerCommonEventIds.ApplicationsNodeManager + 2, Level = LogLevel.Error,
            Message = "Could not connect to the Database!")]
        public static partial void CouldNotConnectToDatabase(this ILogger logger, Exception e);

        [LoggerMessage(EventId = GdsServerCommonEventIds.ApplicationsNodeManager + 3, Level = LogLevel.Information,
            Message = "Exception")]
        public static partial void Exception(this ILogger logger, Exception ie);

        [LoggerMessage(EventId = GdsServerCommonEventIds.ApplicationsNodeManager + 4, Level = LogLevel.Information,
            Message = "Initialize Database tables!")]
        public static partial void InitializeDatabaseTables(this ILogger logger);

        [LoggerMessage(EventId = GdsServerCommonEventIds.ApplicationsNodeManager + 5, Level = LogLevel.Information,
            Message = "Database Initialized!")]
        public static partial void DatabaseInitialized(this ILogger logger);

        [LoggerMessage(EventId = GdsServerCommonEventIds.ApplicationsNodeManager + 6, Level = LogLevel.Error,
            Message = "Unexpected error revoking certificate. {Subject} for Authority={CertificateGroupId}")]
        public static partial void UnexpectedErrorRevokingCertificate(
            this ILogger logger,
            Exception e,
            [ApplicationIdentity] string subject,
            NodeId certificateGroupId);

        [LoggerMessage(EventId = GdsServerCommonEventIds.ApplicationsNodeManager + 7, Level = LogLevel.Warning,
            Message = "Failed to build issuer chain for {Subject}; falling back to the immediate issuing CA.")]
        public static partial void FailedToBuildIssuerChain(
            this ILogger logger,
            Exception ex,
            [ApplicationIdentity] string subject);

        [LoggerMessage(EventId = GdsServerCommonEventIds.ApplicationsNodeManager + 8, Level = LogLevel.Error,
            Message = "Unexpected error initializing certificateGroup: {CertificateGroupId}")]
        public static partial void UnexpectedErrorInitializingCertificateGroup(
            this ILogger logger,
            Exception e,
            string? certificateGroupId);

        [LoggerMessage(EventId = GdsServerCommonEventIds.ApplicationsNodeManager + 9, Level = LogLevel.Information,
            Message = "QueryServers: {ApplicationUri} {ApplicationName}")]
        public static partial void QueryServers(
            this ILogger logger,
            [ApplicationIdentity] string applicationUri,
            string applicationName);

        [LoggerMessage(EventId = GdsServerCommonEventIds.ApplicationsNodeManager + 10, Level = LogLevel.Information,
            Message = "QueryApplications: {ApplicationUri} {ApplicationName}")]
        public static partial void QueryApplications(
            this ILogger logger,
            [ApplicationIdentity] string applicationUri,
            string applicationName);

        [LoggerMessage(EventId = GdsServerCommonEventIds.ApplicationsNodeManager + 11, Level = LogLevel.Information,
            Message = "OnRegisterApplication: {ApplicationUri}")]
        public static partial void OnRegisterApplication(
            this ILogger logger,
            [ApplicationIdentity] string? applicationUri);

        [LoggerMessage(EventId = GdsServerCommonEventIds.ApplicationsNodeManager + 12, Level = LogLevel.Information,
            Message = "OnUpdateApplication: {ApplicationUri}")]
        public static partial void OnUpdateApplication(
            this ILogger logger,
            [ApplicationIdentity] string? applicationUri);

        [LoggerMessage(EventId = GdsServerCommonEventIds.ApplicationsNodeManager + 13, Level = LogLevel.Information,
            Message = "OnUnregisterApplication: {ApplicationId}")]
        public static partial void OnUnregisterApplication(this ILogger logger, string applicationId);

        [LoggerMessage(EventId = GdsServerCommonEventIds.ApplicationsNodeManager + 14, Level = LogLevel.Warning,
            Message = "Failed to revoke a certificate of application {ApplicationId}.")]
        public static partial void FailedToRevoke(this ILogger logger, Exception ex, NodeId applicationId);

        [LoggerMessage(EventId = GdsServerCommonEventIds.ApplicationsNodeManager + 15, Level = LogLevel.Information,
            Message = "OnFindApplications: {ApplicationUri}")]
        public static partial void OnFindApplications(
            this ILogger logger,
            [ApplicationIdentity] string applicationUri);

        [LoggerMessage(EventId = GdsServerCommonEventIds.ApplicationsNodeManager + 16, Level = LogLevel.Information,
            Message = "OnGetApplication: {ApplicationId}")]
        public static partial void OnGetApplication(this ILogger logger, NodeId applicationId);

        [LoggerMessage(EventId = GdsServerCommonEventIds.ApplicationsNodeManager + 17, Level = LogLevel.Information,
            Message = "Created custom certificate group node: {Id} with NodeId {NodeId}")]
        public static partial void CreatedCustomCertificateGroupNode(this ILogger logger, string id, NodeId nodeId);

        [LoggerMessage(EventId = GdsServerCommonEventIds.ApplicationsNodeManager + 18, Level = LogLevel.Information,
            Message = "OnKeyCredentialStartRequest: {ApplicationUri}")]
        public static partial void OnKeyCredentialStartRequest(
            this ILogger logger,
            [ApplicationIdentity] string applicationUri);

        [LoggerMessage(EventId = GdsServerCommonEventIds.ApplicationsNodeManager + 19, Level = LogLevel.Information,
            Message = "OnKeyCredentialFinishRequest: {RequestId}")]
        public static partial void OnKeyCredentialFinishRequest(this ILogger logger, NodeId requestId);

        [LoggerMessage(EventId = GdsServerCommonEventIds.ApplicationsNodeManager + 20, Level = LogLevel.Information,
            Message = "OnKeyCredentialRevoke: {CredentialId}")]
        public static partial void OnKeyCredentialRevoke(this ILogger logger, string credentialId);

        [LoggerMessage(EventId = GdsServerCommonEventIds.ApplicationsNodeManager + 21, Level = LogLevel.Warning,
            Message = "FinishRequest {RequestId} for {ApplicationUri} failed to issue the certificate.")]
        public static partial void FinishRequestIssueFailed(
            this ILogger logger,
            Exception exception,
            NodeId requestId,
            [ApplicationIdentity] string? applicationUri);

        [LoggerMessage(EventId = GdsServerCommonEventIds.ApplicationsNodeManager + 22, Level = LogLevel.Error,
            Message = "Failed to notify the server of the revocation in certificate group {CertificateGroupId}.")]
        public static partial void RevocationNotificationFailed(
            this ILogger logger,
            Exception exception,
            NodeId certificateGroupId);

        [LoggerMessage(EventId = GdsServerCommonEventIds.ApplicationsNodeManager + 23, Level = LogLevel.Warning,
            Message = "Failed to read the issuer certificates from {StorePath}.")]
        public static partial void FailedToReadIssuerStore(
            this ILogger logger,
            Exception exception,
            [FilePath] string? storePath);
    }
}
