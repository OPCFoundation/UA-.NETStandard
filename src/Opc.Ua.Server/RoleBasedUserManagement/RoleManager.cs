// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Opc.Ua.Identity;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua.Server
{
    /// <summary>
    /// In-memory default implementation of <see cref="IRoleManager"/>.
    /// Pre-populates the nine well-known roles per OPC UA Part 3 §4.9.2 and
    /// their default identities per Part 18 §4.3. All operations are
    /// thread-safe.
    /// </summary>
    /// <remarks>
    /// Per Part 18 §6.4 "the management of these Roles is server-specific" —
    /// this default keeps everything in memory and does not persist across
    /// server restarts. Integrators that need persistence should implement
    /// <see cref="IRoleManager"/> directly and inject the instance via
    /// <see cref="ServerComponentResolver.CreateRoleManager"/>, or by registering it in
    /// the service container.
    /// </remarks>
    public sealed class RoleManager : IRoleManager, IDisposable
    {
        private static readonly NodeId s_anonymous
            = ObjectIds.WellKnownRole_Anonymous;

        private static readonly NodeId s_authenticatedUser
            = ObjectIds.WellKnownRole_AuthenticatedUser;

        private static readonly NodeId s_trustedApplication
            = ObjectIds.WellKnownRole_TrustedApplication;

        private readonly ReaderWriterLockSlim m_lock = new(LockRecursionPolicy.NoRecursion);
        private readonly Dictionary<NodeId, MutableRole> m_roles = [];

        private readonly Dictionary<string, NodeId> m_browseNameIndex
            = new(StringComparer.Ordinal);

        private uint m_nextDynamicId = 1;
        private bool m_disposed;

        /// <summary>
        /// Creates a new role manager pre-populated with the nine well-known
        /// roles per Part 3 §4.9.2 and the default identity rules mandated by
        /// Part 18 §4.3.
        /// </summary>
        public RoleManager()
        {
            // Anonymous role: identities = { Anonymous, AuthenticatedUser }
            AddBuiltInRole(s_anonymous, BrowseNames.WellKnownRole_Anonymous, isReserved: true)
                .Identities.Add(new IdentityMappingRuleType
                {
                    CriteriaType = IdentityCriteriaType.Anonymous
                });
            m_roles[s_anonymous].Identities.Add(new IdentityMappingRuleType
            {
                CriteriaType = IdentityCriteriaType.AuthenticatedUser
            });

            // AuthenticatedUser role: identities = { AuthenticatedUser }
            AddBuiltInRole(s_authenticatedUser, BrowseNames.WellKnownRole_AuthenticatedUser, isReserved: true)
                .Identities.Add(new IdentityMappingRuleType
                {
                    CriteriaType = IdentityCriteriaType.AuthenticatedUser
                });

            // TrustedApplication role: identities = { TrustedApplication }
            AddBuiltInRole(s_trustedApplication, BrowseNames.WellKnownRole_TrustedApplication, isReserved: true)
                .Identities.Add(new IdentityMappingRuleType
                {
                    CriteriaType = IdentityCriteriaType.TrustedApplication
                });

            // Configurable well-known roles (no default identities).
            AddBuiltInRole(ObjectIds.WellKnownRole_Observer,
                BrowseNames.WellKnownRole_Observer, isReserved: false);
            AddBuiltInRole(ObjectIds.WellKnownRole_Operator,
                BrowseNames.WellKnownRole_Operator, isReserved: false);
            AddBuiltInRole(ObjectIds.WellKnownRole_Engineer,
                BrowseNames.WellKnownRole_Engineer, isReserved: false);
            AddBuiltInRole(ObjectIds.WellKnownRole_Supervisor,
                BrowseNames.WellKnownRole_Supervisor, isReserved: false);
            AddBuiltInRole(ObjectIds.WellKnownRole_ConfigureAdmin,
                BrowseNames.WellKnownRole_ConfigureAdmin, isReserved: false);
            AddBuiltInRole(ObjectIds.WellKnownRole_SecurityAdmin,
                BrowseNames.WellKnownRole_SecurityAdmin, isReserved: false);
        }

        /// <inheritdoc/>
        public event EventHandler<RoleConfigurationChangedEventArgs>? RoleConfigurationChanged;

        /// <summary>
        /// Predicate consulted by <see cref="AllocateDynamicNodeId"/> to skip
        /// identifiers that already name a node in the server address space.
        /// Installed by <see cref="RoleStateBinding"/>, which is the only
        /// component that can see the address space.
        /// </summary>
        /// <remarks>
        /// Invoked while the manager holds its write lock, so the callback must
        /// not call back into the manager.
        /// </remarks>
        internal Func<NodeId, bool>? NodeIdInUseProbe { get; set; }

        /// <summary>
        /// Role definitions supplied through <c>ConfigureRoles</c> that have not
        /// been applied yet.
        /// </summary>
        /// <remarks>
        /// Roles are created with a server-assigned NodeId, so the namespace
        /// table the server ends up with has to exist before they can be
        /// allocated. The hosting extensions therefore stage the options here
        /// and <see cref="RoleStateBinding"/> applies them once the address
        /// space is up — see <see cref="ApplyPendingConfiguration"/>.
        /// </remarks>
        internal RoleConfigurationOptions? PendingConfiguration { get; set; }

        /// <summary>
        /// Applies <see cref="PendingConfiguration"/>.
        /// </summary>
        /// <param name="namespaces">
        /// The server's namespace table, which allows roles that do not exist
        /// yet to be created and clears the staged configuration. Pass
        /// <c>null</c> before the address space exists: settings on roles that
        /// are already there — the well-known ones — are applied, everything
        /// else stays staged for the call that supplies a table.
        /// </param>
        /// <param name="defaultNamespaceIndex">
        /// Namespace index the NodeIds of newly created roles are allocated in.
        /// Ignored when <paramref name="namespaces"/> is <c>null</c>.
        /// </param>
        /// <exception cref="InvalidOperationException">
        /// A configured role could not be created, or it has an invalid Applications
        /// or Endpoints entry. No role is changed in the latter case: skipping the
        /// entry could leave the role without the configured restriction.
        /// </exception>
        internal void ApplyPendingConfiguration(
            NamespaceTable? namespaces,
            ushort defaultNamespaceIndex = 0)
        {
            RoleConfigurationOptions? options = PendingConfiguration;
            if (options == null)
            {
                return;
            }
            ValidateConfiguredRestrictions(options);
            if (namespaces != null)
            {
                PendingConfiguration = null;
            }

            foreach (RoleDefinitionOptions role in options.Roles)
            {
                if (string.IsNullOrWhiteSpace(role.Name))
                {
                    continue;
                }

                NodeId roleId = FindRoleByBrowseName(role.Name);
                if (roleId.IsNull)
                {
                    if (namespaces == null)
                    {
                        // The role needs a server-assigned NodeId, which cannot
                        // be allocated before the namespace table exists.
                        continue;
                    }
                    roleId = CreateConfiguredRole(namespaces, defaultNamespaceIndex, role);
                }

                foreach (RoleIdentityMappingOptions identity in role.Identities)
                {
                    AddIdentity(roleId, new IdentityMappingRuleType
                    {
                        CriteriaType = identity.CriteriaType,
                        Criteria = identity.Criteria
                    });
                }
                foreach (string application in role.Applications)
                {
                    AddApplication(roleId, application);
                }
                foreach (EndpointType endpoint in role.Endpoints)
                {
                    AddEndpoint(roleId, endpoint);
                }
                SetApplicationsExclude(roleId, role.ApplicationsExclude);
                SetEndpointsExclude(roleId, role.EndpointsExclude);
                SetCustomConfiguration(roleId, role.CustomConfiguration);
            }
        }

        /// <inheritdoc/>
        public IReadOnlyList<NodeId> RoleIds
        {
            get
            {
                m_lock.EnterReadLock();
                try
                {
                    return [.. m_roles.Keys];
                }
                finally
                {
                    m_lock.ExitReadLock();
                }
            }
        }

        /// <inheritdoc/>
        public RoleEntry? GetRole(NodeId roleId)
        {
            if (roleId.IsNull)
            {
                return null;
            }

            m_lock.EnterReadLock();
            try
            {
                return m_roles.TryGetValue(roleId, out MutableRole? role)
                    ? role.Snapshot()
                    : null;
            }
            finally
            {
                m_lock.ExitReadLock();
            }
        }

        /// <inheritdoc/>
        public ServiceResult AddIdentity(NodeId roleId, IdentityMappingRuleType rule)
        {
            ServiceResult validation = IdentityRuleValidator.Validate(rule);
            if (ServiceResult.IsBad(validation))
            {
                return validation;
            }

            m_lock.EnterWriteLock();
            try
            {
                ServiceResult lookup = TryGetMutableRole(roleId, requireMutable: true, out MutableRole? role);
                if (ServiceResult.IsBad(lookup))
                {
                    return lookup;
                }

                if (role!.Identities.Any(r => IdentityRuleValidator.AreEquivalent(r, rule)))
                {
                    return new ServiceResult(StatusCodes.BadAlreadyExists,
                        new LocalizedText("An equivalent identity rule already exists."));
                }
                role.Identities.Add(Clone(rule));
            }
            finally
            {
                m_lock.ExitWriteLock();
            }

            RaiseChanged(roleId, RoleConfigurationChangeKind.IdentityAdded);
            return ServiceResult.Good;
        }

        /// <inheritdoc/>
        public ServiceResult RemoveIdentity(NodeId roleId, IdentityMappingRuleType rule)
        {
            if (rule == null)
            {
                return new ServiceResult(StatusCodes.BadInvalidArgument);
            }

            m_lock.EnterWriteLock();
            try
            {
                ServiceResult lookup = TryGetMutableRole(roleId, requireMutable: true, out MutableRole? role);
                if (ServiceResult.IsBad(lookup))
                {
                    return lookup;
                }

                int idx = role!.Identities.FindIndex(r => IdentityRuleValidator.AreEquivalent(r, rule));
                if (idx < 0)
                {
                    return new ServiceResult(StatusCodes.BadNotFound);
                }
                role.Identities.RemoveAt(idx);
            }
            finally
            {
                m_lock.ExitWriteLock();
            }

            RaiseChanged(roleId, RoleConfigurationChangeKind.IdentityRemoved);
            return ServiceResult.Good;
        }

        /// <inheritdoc/>
        public ServiceResult AddApplication(NodeId roleId, string applicationUri)
        {
            ServiceResult validation = ValidateApplicationRule(applicationUri);
            if (ServiceResult.IsBad(validation))
            {
                return validation;
            }

            m_lock.EnterWriteLock();
            try
            {
                ServiceResult lookup = TryGetMutableRole(roleId, requireMutable: true, out MutableRole? role);
                if (ServiceResult.IsBad(lookup))
                {
                    return lookup;
                }

                if (role!.Applications.Contains(applicationUri))
                {
                    return new ServiceResult(StatusCodes.BadAlreadyExists,
                        new LocalizedText($"ApplicationUri '{applicationUri}' is already assigned to this role."));
                }
                role.Applications.Add(applicationUri);
            }
            finally
            {
                m_lock.ExitWriteLock();
            }

            RaiseChanged(roleId, RoleConfigurationChangeKind.ApplicationAdded);
            return ServiceResult.Good;
        }

        /// <inheritdoc/>
        public ServiceResult RemoveApplication(NodeId roleId, string applicationUri)
        {
            if (string.IsNullOrEmpty(applicationUri))
            {
                return new ServiceResult(StatusCodes.BadInvalidArgument);
            }

            m_lock.EnterWriteLock();
            try
            {
                ServiceResult lookup = TryGetMutableRole(roleId, requireMutable: true, out MutableRole? role);
                if (ServiceResult.IsBad(lookup))
                {
                    return lookup;
                }

                if (!role!.Applications.Remove(applicationUri))
                {
                    return new ServiceResult(StatusCodes.BadNotFound);
                }
            }
            finally
            {
                m_lock.ExitWriteLock();
            }

            RaiseChanged(roleId, RoleConfigurationChangeKind.ApplicationRemoved);
            return ServiceResult.Good;
        }

        /// <inheritdoc/>
        public ServiceResult AddEndpoint(NodeId roleId, EndpointType endpoint)
        {
            ServiceResult validation = ValidateEndpointRule(endpoint);
            if (ServiceResult.IsBad(validation))
            {
                return validation;
            }

            m_lock.EnterWriteLock();
            try
            {
                ServiceResult lookup = TryGetMutableRole(roleId, requireMutable: true, out MutableRole? role);
                if (ServiceResult.IsBad(lookup))
                {
                    return lookup;
                }

                if (role!.Endpoints.Any(e => EndpointTypeComparer.RulesEqual(e, endpoint)))
                {
                    return new ServiceResult(StatusCodes.BadAlreadyExists,
                        new LocalizedText("An equivalent endpoint is already assigned to this role."));
                }
                role.Endpoints.Add(EndpointTypeComparer.Clone(endpoint));
            }
            finally
            {
                m_lock.ExitWriteLock();
            }

            RaiseChanged(roleId, RoleConfigurationChangeKind.EndpointAdded);
            return ServiceResult.Good;
        }

        /// <inheritdoc/>
        public ServiceResult RemoveEndpoint(NodeId roleId, EndpointType endpoint)
        {
            if (endpoint == null)
            {
                return new ServiceResult(StatusCodes.BadInvalidArgument);
            }

            m_lock.EnterWriteLock();
            try
            {
                ServiceResult lookup = TryGetMutableRole(roleId, requireMutable: true, out MutableRole? role);
                if (ServiceResult.IsBad(lookup))
                {
                    return lookup;
                }

                int idx = role!.Endpoints.FindIndex(e => EndpointTypeComparer.RulesEqual(e, endpoint));
                if (idx < 0)
                {
                    return new ServiceResult(StatusCodes.BadNotFound);
                }
                role.Endpoints.RemoveAt(idx);
            }
            finally
            {
                m_lock.ExitWriteLock();
            }

            RaiseChanged(roleId, RoleConfigurationChangeKind.EndpointRemoved);
            return ServiceResult.Good;
        }

        /// <inheritdoc/>
        public ServiceResult SetApplicationsExclude(NodeId roleId, bool value)
        {
            return SetFlag(roleId, value, role => role.ApplicationsExclude,
                (role, v) => role.ApplicationsExclude = v,
                RoleConfigurationChangeKind.ApplicationsExcludeChanged);
        }

        /// <inheritdoc/>
        public ServiceResult SetEndpointsExclude(NodeId roleId, bool value)
        {
            return SetFlag(roleId, value, role => role.EndpointsExclude,
                (role, v) => role.EndpointsExclude = v,
                RoleConfigurationChangeKind.EndpointsExcludeChanged);
        }

        /// <inheritdoc/>
        public ServiceResult SetCustomConfiguration(NodeId roleId, bool value)
        {
            return SetFlag(roleId, value, role => role.CustomConfiguration,
                (role, v) => role.CustomConfiguration = v,
                RoleConfigurationChangeKind.CustomConfigurationChanged);
        }

        private ServiceResult SetFlag(
            NodeId roleId,
            bool value,
            Func<MutableRole, bool> getter,
            Action<MutableRole, bool> setter,
            RoleConfigurationChangeKind kind)
        {
            bool changed;
            m_lock.EnterWriteLock();
            try
            {
                ServiceResult lookup = TryGetMutableRole(roleId, requireMutable: true, out MutableRole? role);
                if (ServiceResult.IsBad(lookup))
                {
                    return lookup;
                }
                changed = getter(role!) != value;
                setter(role!, value);
            }
            finally
            {
                m_lock.ExitWriteLock();
            }

            if (changed)
            {
                RaiseChanged(roleId, kind);
            }
            return ServiceResult.Good;
        }

        /// <inheritdoc/>
        public ServiceResult AddRole(
            string roleName,
            string? namespaceUri,
            NamespaceTable namespaces,
            ushort defaultNamespaceIndex,
            out NodeId newRoleId)
        {
            newRoleId = NodeId.Null;

            if (string.IsNullOrEmpty(roleName))
            {
                return new ServiceResult(StatusCodes.BadInvalidArgument,
                    new LocalizedText("RoleName must be non-empty."));
            }
            if (namespaces == null)
            {
                throw new ArgumentNullException(nameof(namespaces));
            }

            bool useOpcUaNamespace =
                string.IsNullOrEmpty(namespaceUri) ||
                string.Equals(namespaceUri, Ua.Namespaces.OpcUa, StringComparison.Ordinal);

            // If naming a well-known role under the OPC UA namespace, reuse
            // the well-known NodeId per Part 18 §4.2.2.
            NodeId? wellKnownId = useOpcUaNamespace
                ? ResolveWellKnownNodeId(roleName)
                : null;

            // Per Part 18 §4.2.2 the NamespaceUri argument qualifies the
            // BrowseName of the new role. It deliberately does NOT select the
            // namespace the role's NodeId is allocated in: the NodeId is
            // server-assigned, and counting up from i=1 in a namespace owned by
            // some other NodeManager would hand out identifiers that already
            // belong to that manager's model.
            //
            // Only the URI is kept. An index is meaningless outside the table it
            // came from, and this one need not be the server's — consumers
            // resolve the URI against the table they are working with.
            string? browseNamespaceUri;
            if (!useOpcUaNamespace)
            {
                if (namespaces.GetIndex(namespaceUri!) < 0)
                {
                    return new ServiceResult(StatusCodes.BadInvalidArgument,
                        new LocalizedText($"Namespace URI '{namespaceUri}' is not registered."));
                }
                browseNamespaceUri = namespaceUri;
            }
            else if (wellKnownId != null)
            {
                browseNamespaceUri = Ua.Namespaces.OpcUa;
            }
            else
            {
                // "If empty the Server chooses a namespace" — use the one the
                // NodeId is allocated in rather than ns=0, whose BrowseNames are
                // reserved for names the OPC UA specification defines.
                browseNamespaceUri = namespaces.GetString(defaultNamespaceIndex);
            }

            m_lock.EnterWriteLock();
            try
            {
                if (m_browseNameIndex.ContainsKey(roleName))
                {
                    return new ServiceResult(StatusCodes.BadAlreadyExists,
                        new LocalizedText($"A role with browse name '{roleName}' already exists."));
                }

                NodeId allocated;
                if (wellKnownId != null)
                {
                    if (m_roles.ContainsKey(wellKnownId.Value))
                    {
                        return new ServiceResult(StatusCodes.BadAlreadyExists,
                            new LocalizedText($"Well-known role '{roleName}' is already registered."));
                    }
                    allocated = wellKnownId.Value;
                }
                else
                {
                    allocated = AllocateDynamicNodeId(defaultNamespaceIndex);
                }

                // Per §4.2.2: initial values of ApplicationsExclude/EndpointsExclude
                // shall be TRUE on newly created roles when the properties exist.
                m_roles[allocated] = new MutableRole(allocated, roleName,
                    browseNamespaceUri,
                    isReserved: false, isWellKnown: wellKnownId != null)
                {
                    ApplicationsExclude = true,
                    EndpointsExclude = true
                };
                m_browseNameIndex[roleName] = allocated;
                newRoleId = allocated;
            }
            finally
            {
                m_lock.ExitWriteLock();
            }

            RaiseChanged(newRoleId, RoleConfigurationChangeKind.RoleAdded);
            return ServiceResult.Good;
        }

        /// <inheritdoc/>
        public ServiceResult RemoveRole(NodeId roleId)
        {
            if (roleId.IsNull)
            {
                return new ServiceResult(StatusCodes.BadInvalidArgument);
            }

            m_lock.EnterWriteLock();
            try
            {
                if (!m_roles.TryGetValue(roleId, out MutableRole? role))
                {
                    return new ServiceResult(StatusCodes.BadNodeIdUnknown);
                }
                if (role.IsReserved)
                {
                    return new ServiceResult(StatusCodes.BadRequestNotAllowed,
                        new LocalizedText($"Role '{role.BrowseName}' cannot be removed (Part 18 §4.3)."));
                }
                m_roles.Remove(roleId);
                if (role.BrowseName != null)
                {
                    m_browseNameIndex.Remove(role.BrowseName);
                }
            }
            finally
            {
                m_lock.ExitWriteLock();
            }

            RaiseChanged(roleId, RoleConfigurationChangeKind.RoleRemoved);
            return ServiceResult.Good;
        }

        /// <inheritdoc/>
        public IList<NodeId> ResolveGrantedRoles(
            IUserIdentity identity,
            Certificate? clientCertificate,
            EndpointDescription? endpoint)
        {
            if (identity == null)
            {
                throw new ArgumentNullException(nameof(identity));
            }

            IReadOnlyList<string> clientApplicationUris = clientCertificate != null
                ? X509Utils.GetApplicationUrisFromCertificate(clientCertificate)
                : [];
            using Certificate? userCertificate = identity.TokenType == UserTokenType.Certificate &&
                identity.TokenHandler?.Token is X509IdentityToken { CertificateData.IsEmpty: false } userToken
                    ? Certificate.FromRawData(userToken.CertificateData)
                    : null;
            string userThumbprint = userCertificate != null
                ? IdentityRuleValidator.NormaliseThumbprint(userCertificate.Thumbprint)
                : string.Empty;
            string userSubject = userCertificate != null
                ? IdentityRuleValidator.NormaliseX509Subject(userCertificate.Subject)
                : string.Empty;

            string endpointUrl = endpoint?.EndpointUrl ?? string.Empty;
            bool isSignedChannel = endpoint != null &&
                endpoint.SecurityMode is MessageSecurityMode.Sign
                    or MessageSecurityMode.SignAndEncrypt;
            bool isEncryptedChannel = endpoint?.SecurityMode == MessageSecurityMode.SignAndEncrypt;

            var candidate = new EndpointType
            {
                EndpointUrl = endpointUrl,
                SecurityMode = endpoint?.SecurityMode ?? MessageSecurityMode.Invalid,
                SecurityPolicyUri = endpoint?.SecurityPolicyUri,
                TransportProfileUri = endpoint?.TransportProfileUri
            };

            var granted = new List<NodeId>();

            m_lock.EnterReadLock();
            try
            {
                foreach (MutableRole role in m_roles.Values)
                {
                    if (RoleMatches(role, identity, clientCertificate, clientApplicationUris,
                            userThumbprint, userSubject, candidate, isSignedChannel,
                            isEncryptedChannel))
                    {
                        granted.Add(role.RoleId);
                    }
                }
            }
            finally
            {
                m_lock.ExitReadLock();
            }

            return granted;
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (m_disposed)
            {
                return;
            }
            m_disposed = true;
            m_lock.Dispose();
        }

        /// <summary>
        /// Checks a role's application and endpoint restrictions before evaluating the user's identity rules.
        /// </summary>
        private static bool RoleMatches(
            MutableRole role,
            IUserIdentity identity,
            Certificate? clientCertificate,
            IReadOnlyList<string> clientApplicationUris,
            string userThumbprint,
            string userSubject,
            EndpointType candidateEndpoint,
            bool isSignedChannel,
            bool isEncryptedChannel)
        {
            // Apply Application filter (Part 18 §4.4.1).
            if (role.Applications.Count > 0)
            {
                // "If Applications has entries in the array, the Role shall only
                // be granted if the Session uses a signed or signed and encrypted
                // communication channel." — §4.4.1
                if (!isSignedChannel || clientApplicationUris.Count == 0)
                {
                    return false;
                }
                // The certificate may advertise multiple ApplicationUris (Subject
                // Alternative Names); any match against the role's Applications list
                // counts as inclusion.
                bool inList = clientApplicationUris.Any(role.Applications.Contains);
                if (role.ApplicationsExclude ? inList : !inList)
                {
                    return false;
                }
            }

            // Apply Endpoint filter (Part 18 §4.4.1, §4.4.2).
            if (role.Endpoints.Count > 0)
            {
                bool matchesEndpoint = role.Endpoints.Any(
                    e => EndpointTypeComparer.Matches(e, candidateEndpoint));
                if (role.EndpointsExclude ? matchesEndpoint : !matchesEndpoint)
                {
                    return false;
                }
            }

            // Evaluate identity rules.
            if (role.Identities.Count == 0)
            {
                // Per §4.4.1: "If this Property is an empty array and
                // CustomConfiguration is not TRUE, then the Role cannot be
                // granted to any Session."
                return role.CustomConfiguration;
            }

            foreach (IdentityMappingRuleType rule in role.Identities)
            {
                if (IdentityRuleMatches(rule, identity, clientCertificate,
                        clientApplicationUris, userThumbprint, userSubject,
                        isSignedChannel, isEncryptedChannel))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Matches one identity rule, distinguishing user-certificate attributes from application-certificate identity.
        /// </summary>
        private static bool IdentityRuleMatches(
            IdentityMappingRuleType rule,
            IUserIdentity identity,
            Certificate? clientCertificate,
            IReadOnlyList<string> clientApplicationUris,
            string userThumbprint,
            string userSubject,
            bool isSignedChannel,
            bool isEncryptedChannel)
        {
            UserTokenType tokenType = identity.TokenType;
            string criteria = rule.Criteria ?? string.Empty;
            IUserIdentity claimIdentity = identity;
            while (claimIdentity is RoleBasedIdentity roleBasedIdentity)
            {
                claimIdentity = roleBasedIdentity.InnerIdentity;
            }
            var claims = claimIdentity as IIdentityClaims;

            return rule.CriteriaType switch
            {
                IdentityCriteriaType.Anonymous => tokenType == UserTokenType.Anonymous,
                IdentityCriteriaType.AuthenticatedUser => tokenType != UserTokenType.Anonymous,
                IdentityCriteriaType.UserName => tokenType == UserTokenType.UserName &&
                    string.Equals(identity.DisplayName, criteria, StringComparison.Ordinal),
                IdentityCriteriaType.Thumbprint => tokenType == UserTokenType.Certificate &&
                    !string.IsNullOrEmpty(userThumbprint) &&
                    string.Equals(userThumbprint, criteria, StringComparison.Ordinal),
                IdentityCriteriaType.X509Subject => tokenType == UserTokenType.Certificate &&
                    !string.IsNullOrEmpty(userSubject) &&
                    string.Equals(userSubject, criteria, StringComparison.Ordinal),
                IdentityCriteriaType.Role => claims != null && MatchClaimRole(claims, criteria),
                // The certificate may advertise multiple ApplicationUris; any one
                // matching the rule's criteria is sufficient.
                IdentityCriteriaType.Application => clientCertificate != null &&
                    isSignedChannel &&
                    clientApplicationUris.Any(uri => string.Equals(uri, criteria, StringComparison.Ordinal)),
                IdentityCriteriaType.TrustedApplication => clientCertificate != null &&
                    isSignedChannel,
                IdentityCriteriaType.GroupId => claims != null &&
                    claims.Groups.Contains(criteria, StringComparer.Ordinal),
                _ => false
            };
        }

        /// <summary>
        /// Matches a Part 18 §4.4.4 Role criterion against roles asserted in
        /// an access token, including the optional <c>iss/roleName</c> prefix.
        /// </summary>
        private static bool MatchClaimRole(IIdentityClaims claims, string criteria)
        {
            if (string.IsNullOrEmpty(criteria))
            {
                return false;
            }

            int separator = criteria.LastIndexOf('/', StringComparison.Ordinal);
            if (separator < 0)
            {
                return claims.Roles.Contains(criteria, StringComparer.Ordinal);
            }

            string issuer = criteria[..separator];
            string roleName = criteria[(separator + 1)..];
            return !string.IsNullOrEmpty(issuer) &&
                !string.IsNullOrEmpty(roleName) &&
                string.Equals(claims.Issuer, issuer, StringComparison.Ordinal) &&
                claims.Roles.Contains(roleName, StringComparer.Ordinal);
        }

        private NodeId FindRoleByBrowseName(string browseName)
        {
            m_lock.EnterReadLock();
            try
            {
                return m_browseNameIndex.TryGetValue(browseName, out NodeId roleId)
                    ? roleId
                    : NodeId.Null;
            }
            finally
            {
                m_lock.ExitReadLock();
            }
        }

        private static ServiceResult ValidateApplicationRule(string applicationUri)
        {
            return RoleRuleUriValidator.IsValidApplicationUri(applicationUri)
                ? ServiceResult.Good
                : new ServiceResult(StatusCodes.BadInvalidArgument,
                    new LocalizedText("ApplicationUri must be a non-empty, well-formed absolute URI."));
        }

        private static ServiceResult ValidateEndpointRule(EndpointType endpoint)
        {
            if (!EndpointTypeComparer.HasNonDefaultFields(endpoint))
            {
                return new ServiceResult(StatusCodes.BadInvalidArgument,
                    new LocalizedText("Endpoint must specify at least one non-default field."));
            }

            // An empty EndpointUrl is a wildcard (Part 18 §4.4.2); a set one must be a URL.
            if (!string.IsNullOrEmpty(endpoint.EndpointUrl) &&
                !RoleRuleUriValidator.IsValidEndpointUrl(endpoint.EndpointUrl))
            {
                return new ServiceResult(StatusCodes.BadInvalidArgument,
                    new LocalizedText("EndpointUrl must be a well-formed endpoint URL with a known scheme and a host."));
            }
            return ServiceResult.Good;
        }

        /// <summary>
        /// Rejects a configuration with an invalid Applications or Endpoints entry. An empty list
        /// does not restrict a role, so dropping an entry could grant the role to any application
        /// or on any endpoint.
        /// </summary>
        /// <exception cref="InvalidOperationException">An entry is invalid.</exception>
        private static void ValidateConfiguredRestrictions(RoleConfigurationOptions options)
        {
            foreach (RoleDefinitionOptions role in options.Roles)
            {
                if (string.IsNullOrWhiteSpace(role.Name))
                {
                    continue;
                }
                foreach (string application in role.Applications)
                {
                    ThrowIfInvalid(role, $"ApplicationUri '{application}'", ValidateApplicationRule(application));
                }
                foreach (EndpointType endpoint in role.Endpoints)
                {
                    ThrowIfInvalid(role, $"EndpointUrl '{endpoint?.EndpointUrl}'", ValidateEndpointRule(endpoint!));
                }
            }

            static void ThrowIfInvalid(RoleDefinitionOptions role, string entry, ServiceResult result)
            {
                if (ServiceResult.IsBad(result))
                {
                    throw new InvalidOperationException(
                        $"Role '{role.Name}' could not be configured: {entry} is invalid: {result}.");
                }
            }
        }

        private NodeId CreateConfiguredRole(
            NamespaceTable namespaces,
            ushort defaultNamespaceIndex,
            RoleDefinitionOptions role)
        {
            string? namespaceUri = role.NamespaceUri;
            if (!string.IsNullOrEmpty(namespaceUri))
            {
                // Make sure the BrowseName namespace is resolvable; the URI need
                // not belong to any NodeManager.
                namespaces.GetIndexOrAppend(namespaceUri!);
            }

            ServiceResult result = AddRole(
                role.Name,
                namespaceUri,
                namespaces,
                defaultNamespaceIndex,
                out NodeId newRoleId);
            if (ServiceResult.IsBad(result))
            {
                throw new InvalidOperationException(
                    $"Role '{role.Name}' could not be configured: {result}.");
            }
            return newRoleId;
        }

        private MutableRole AddBuiltInRole(NodeId roleId, string browseName, bool isReserved)
        {
            var role = new MutableRole(roleId, browseName,
                Ua.Namespaces.OpcUa, isReserved: isReserved, isWellKnown: true);
            m_roles[roleId] = role;
            m_browseNameIndex[browseName] = roleId;
            return role;
        }

        /// <summary>
        /// Allocates the next free numeric identifier in
        /// <paramref name="namespaceIndex"/>.
        /// </summary>
        /// <remarks>
        /// Identifiers already used by another role — or reported as taken by
        /// <see cref="NodeIdInUseProbe"/>, which <see cref="RoleStateBinding"/>
        /// points at the address space — are skipped. Handing out an identifier
        /// that is already in use would silently replace the existing node when
        /// the role is materialized under the <c>RoleSet</c>.
        /// </remarks>
        private NodeId AllocateDynamicNodeId(ushort namespaceIndex)
        {
            Func<NodeId, bool>? probe = NodeIdInUseProbe;
            while (true)
            {
                if (m_nextDynamicId == 0)
                {
                    // Identifier 0 is not a usable numeric NodeId; skip it on
                    // the (theoretical) wrap-around of the counter.
                    m_nextDynamicId = 1;
                }
                var candidate = new NodeId(m_nextDynamicId++, namespaceIndex);
                if (m_roles.ContainsKey(candidate))
                {
                    continue;
                }
                if (probe != null && probe(candidate))
                {
                    continue;
                }
                return candidate;
            }
        }

        private ServiceResult TryGetMutableRole(NodeId roleId, bool requireMutable, out MutableRole? role)
        {
            role = null;
            if (roleId.IsNull)
            {
                return new ServiceResult(StatusCodes.BadInvalidArgument);
            }
            if (!m_roles.TryGetValue(roleId, out role))
            {
                return new ServiceResult(StatusCodes.BadNodeIdUnknown);
            }
            if (requireMutable && role.IsReserved)
            {
                return new ServiceResult(StatusCodes.BadRequestNotAllowed,
                    new LocalizedText(
                        $"Role '{role.BrowseName}' is reserved and cannot be modified (Part 18 §4.3)."));
            }
            return ServiceResult.Good;
        }

        private void RaiseChanged(NodeId roleId, RoleConfigurationChangeKind kind)
        {
            RoleConfigurationChanged?.Invoke(this, new RoleConfigurationChangedEventArgs(roleId, kind));
        }

        private static IdentityMappingRuleType Clone(IdentityMappingRuleType rule)
        {
            return new IdentityMappingRuleType
            {
                CriteriaType = rule.CriteriaType,
                Criteria = rule.Criteria
            };
        }

        private static NodeId? ResolveWellKnownNodeId(string roleName)
        {
            return roleName switch
            {
                BrowseNames.WellKnownRole_Anonymous
                    => ObjectIds.WellKnownRole_Anonymous,
                BrowseNames.WellKnownRole_AuthenticatedUser
                    => ObjectIds.WellKnownRole_AuthenticatedUser,
                BrowseNames.WellKnownRole_TrustedApplication
                    => ObjectIds.WellKnownRole_TrustedApplication,
                BrowseNames.WellKnownRole_Observer
                    => ObjectIds.WellKnownRole_Observer,
                BrowseNames.WellKnownRole_Operator
                    => ObjectIds.WellKnownRole_Operator,
                BrowseNames.WellKnownRole_Engineer
                    => ObjectIds.WellKnownRole_Engineer,
                BrowseNames.WellKnownRole_Supervisor
                    => ObjectIds.WellKnownRole_Supervisor,
                BrowseNames.WellKnownRole_ConfigureAdmin
                    => ObjectIds.WellKnownRole_ConfigureAdmin,
                BrowseNames.WellKnownRole_SecurityAdmin
                    => ObjectIds.WellKnownRole_SecurityAdmin,
                // Part 14 §8.2 Security Key Service roles. They are not
                // created by default, but a role configured under one of
                // these names is the well-known role, so that RolePermissions
                // that reference its NodeId apply to it.
                BrowseNames.WellKnownRole_SecurityKeyServerAdmin
                    => ObjectIds.WellKnownRole_SecurityKeyServerAdmin,
                BrowseNames.WellKnownRole_SecurityKeyServerAccess
                    => ObjectIds.WellKnownRole_SecurityKeyServerAccess,
                BrowseNames.WellKnownRole_SecurityKeyServerPush
                    => ObjectIds.WellKnownRole_SecurityKeyServerPush,
                _ => null
            };
        }

        /// <summary>
        /// Mutable per-role state held inside the manager. Not exposed
        /// outside this class; callers see immutable <see cref="RoleEntry"/>
        /// snapshots.
        /// </summary>
        private sealed class MutableRole
        {
            public MutableRole(NodeId roleId, string browseName,
                string? namespaceUri, bool isReserved, bool isWellKnown)
            {
                RoleId = roleId;
                BrowseName = browseName;
                NamespaceUri = namespaceUri;
                IsReserved = isReserved;
                IsWellKnown = isWellKnown;
                Identities = [];
                Applications = [];
                Endpoints = [];
            }

            public NodeId RoleId { get; }
            public string BrowseName { get; }
            public string? NamespaceUri { get; }
            public bool IsReserved { get; }
            public bool IsWellKnown { get; }
            public List<IdentityMappingRuleType> Identities { get; }
            public List<string> Applications { get; }
            public List<EndpointType> Endpoints { get; }
            public bool ApplicationsExclude { get; set; }
            public bool EndpointsExclude { get; set; }
            public bool CustomConfiguration { get; set; }

            public RoleEntry Snapshot()
            {
                return new RoleEntry(
                    RoleId,
                    BrowseName,
                    NamespaceUri,
                    IsReserved,
                    IsWellKnown,
                    [.. Identities.Select(Clone)],
                    [.. Applications],
                    ApplicationsExclude,
                    [.. Endpoints.Select(EndpointTypeComparer.Clone)],
                    EndpointsExclude,
                    CustomConfiguration);
            }
        }
    }
}
