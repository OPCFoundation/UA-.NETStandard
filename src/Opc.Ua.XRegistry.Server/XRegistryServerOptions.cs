// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.XRegistry.Server
{
    /// <summary>
    /// Configuration for the generic server-side xRegistry node managers: the registry companion
    /// namespace, the content-id provider that fingerprints resources, and optional seed/federation
    /// resources. A concrete registry (for example the PubSub Schema Registry) populates these with
    /// its own namespace, provider and seed documents.
    /// </summary>
    public sealed class XRegistryServerOptions
    {
        /// <summary>
        /// Gets or sets whether native xRegistry change events are emitted.
        /// </summary>
        public bool EventsEnabled { get; set; }

        /// <summary>
        /// Gets or sets the stable absolute URL used as the xRegistry event <c>SourceUrl</c>.
        /// </summary>
        public string EventSourceUrl { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets the domain registry's groups collection attribute name.
        /// </summary>
        public string GroupsAttributeName { get; set; } = "groups";

        /// <summary>
        /// Gets or sets the domain group's resources collection attribute name.
        /// </summary>
        public string ResourcesAttributeName { get; set; } = "resources";

        /// <summary>
        /// Gets or sets the domain resource's singular document attribute name.
        /// </summary>
        public string ResourceDocumentAttributeName { get; set; } = "resource";

        /// <summary>
        /// The single effective-model collection pair and concrete types for staged local registration.
        /// </summary>
        public XRegistryRegistrationModel? RegistrationModel { get; set; }

        /// <summary>
        /// The facility-owned domain Registry to mount instead of standalone local registration.
        /// Mounting binds existing collections; it does not enable mutation or assign identifiers.
        /// </summary>
        public XRegistryRegistrationMount? RegistrationMount { get; set; }

        /// <summary>
        /// The registry companion namespace URI the node managers claim. Defaults to the abstract
        /// xRegistry base namespace; a concrete registry overrides it with its own namespace.
        /// </summary>
        public string RegistryNamespaceUri { get; set; } = XRegistryWellKnown.XRegistryNamespaceUri;

        /// <summary>
        /// The provider that computes an opaque document content key and algorithm. Required when a
        /// seed/federation lookup is published or registered Version content is committed.
        /// </summary>
        public IResourceContentIdProvider? ContentIdProvider { get; set; }

        /// <summary>
        /// The store that holds resource document bytes. Defaults to an in-process store; a
        /// high-availability deployment substitutes a shared one so documents survive a failover.
        /// </summary>
        public IXRegistryResourceStore ResourceStore { get; set; } = new InMemoryResourceStore();

        /// <summary>
        /// The BrowseName of the registry root Object the registration manager materializes.
        /// </summary>
        public string RegistryBrowseName { get; set; } = "Registry";

        /// <summary>
        /// The <c>RegistryId</c> published by the registry root Object.
        /// </summary>
        public string RegistryId { get; set; } = "urn:opcfoundation:xregistry";

        /// <summary>
        /// The <c>SpecVersion</c> published by the registry root Object.
        /// </summary>
        public string SpecVersion { get; set; } = "0.1.0";

        /// <summary>
        /// When <c>true</c>, the fast-path manager pre-publishes <see cref="SeedDocument"/>.
        /// </summary>
        public bool PublishSeedResource { get; set; }

        /// <summary>
        /// The seed resource document published by the fast-path manager.
        /// </summary>
        public ByteString SeedDocument { get; set; }

        /// <summary>
        /// The format of <see cref="SeedDocument"/>.
        /// </summary>
        public string SeedFormat { get; set; } = "avro";

        /// <summary>
        /// The BrowseName of the seeded fast-path resource node.
        /// </summary>
        public string SeedBrowseName { get; set; } = "FastPathResource";

        /// <summary>
        /// When <c>true</c>, the federation manager publishes a federated resource proxy.
        /// </summary>
        public bool PublishFederationProxy { get; set; }

        /// <summary>
        /// The independently configured trusted remote logical Resource binding. Required for a proxy.
        /// </summary>
        public XRegistryFederationTarget? FederationTarget { get; set; }

        /// <summary>
        /// The provider that verifies the trusted logical Resource before proxy publication or relocation.
        /// </summary>
        public IXRegistryFederationProvider? FederationProvider { get; set; }

        /// <summary>
        /// The Registry owner that durably admits and places the verified Proxy. Without an owner,
        /// an enabled federation proxy is refused at startup; federation never places a Proxy itself.
        /// </summary>
        public IXRegistryFederationProxyOwner? FederationProxyOwner { get; set; }

        /// <summary>
        /// The Registry state authority in which the owner records federation bindings. Without a store,
        /// the owner denies admission.
        /// </summary>
        public IXRegistryStateStore? StateStore { get; set; }

        /// <summary>
        /// The owner policy that authorizes Proxy admission and encodes its binding. Without a policy,
        /// the owner denies admission.
        /// </summary>
        public IXRegistryFederationAdmissionPolicy? FederationAdmissionPolicy { get; set; }

        /// <summary>
        /// The owner policy that authorizes durable standalone Group admission and restoration and encodes the
        /// Group record. Without a policy, the owner denies durable Group admission and restoration.
        /// </summary>
        public IXRegistryGroupAdmissionPolicy? GroupAdmissionPolicy { get; set; }

        /// <summary>
        /// Optional remote document bytes retained for callers that compute a separate content lookup.
        /// Proxy publication and identity do not depend on these bytes or a content-id provider.
        /// </summary>
        public ByteString FederatedDocument { get; set; }

        /// <summary>
        /// The format of <see cref="FederatedDocument"/>.
        /// </summary>
        public string FederatedFormat { get; set; } = "avro";

        /// <summary>
        /// The namespace used by a remote content lookup. The logical Resource namespace comes from
        /// <see cref="FederationTarget"/> and may be different.
        /// </summary>
        public string RemoteRegistryNamespaceUri { get; set; } = XRegistryWellKnown.XRegistryNamespaceUri;

        /// <summary>
        /// The remote registry endpoint carried by the proxy's <c>ResourceUrl</c>.
        /// </summary>
        public string RemoteEndpointUrl { get; set; } = string.Empty;

        /// <summary>
        /// A legacy server-index hint. Federation identity does not use this value; the current
        /// <c>ServerArray</c> is resolved from <see cref="FederationTarget"/>'s trusted ApplicationUri.
        /// </summary>
        public uint RemoteServerIndex { get; set; }

        /// <summary>
        /// The BrowseName of the federated resource proxy object.
        /// </summary>
        public string FederationProxyBrowseName { get; set; } = "FederatedResourceProxy";

        /// <summary>
        /// The structural group id used for the federated proxy's xRegistry identity.
        /// </summary>
        public string FederationProxyGroupId { get; set; } = "federated";

        /// <summary>
        /// The structural resource id retained by the federated proxy.
        /// </summary>
        public string FederationProxyResourceId { get; set; } = "federated-resource";

        /// <summary>
        /// The structural version id retained by the federated proxy.
        /// </summary>
        public string FederationProxyVersionId { get; set; } = "1";

        /// <summary>
        /// The maximum number of concurrently open upload handles (CreateResource without Close).
        /// A safety valve against memory exhaustion from a remote caller; CreateResource is rejected
        /// with <c>BadTooManyOperations</c> when the limit is reached.
        /// </summary>
        public int MaxConcurrentUploads { get; set; } = 64;

        /// <summary>
        /// The maximum cumulative number of bytes buffered per upload handle. A safety valve against
        /// memory exhaustion; Write is rejected with <c>BadRequestTooLarge</c> beyond this size.
        /// </summary>
        public int MaxResourceBytes { get; set; } = 16 * 1024 * 1024;

        /// <summary>
        /// The maximum number of permanently registered resource nodes. A safety valve against
        /// address-space exhaustion; Close is rejected with <c>BadTooManyOperations</c> at the limit.
        /// </summary>
        public int MaxRegisteredResources { get; set; } = 4096;

        /// <summary>
        /// Allows anonymous callers to request native registry changes, for example on a test host.
        /// The encrypted channel requirement, host policy and node permissions still apply.
        /// </summary>
        public bool AllowAnonymousWrite { get; set; }

        /// <summary>
        /// Whether reading a resource also requires a <c>SignAndEncrypt</c> secure channel.
        /// </summary>
        /// <remarks>
        /// Registry <b>writes</b> always require <c>SignAndEncrypt</c> and this option cannot relax
        /// that: a resource document and its content lookup are integrity-critical, so a
        /// mutation over a channel that is only signed — or not protected at all — is rejected with
        /// <c>BadSecurityModeInsufficient</c>. Reads are permitted on any secure channel by default,
        /// because a registry is usually a public catalogue; set this to <c>true</c> when the
        /// documents themselves are confidential.
        /// </remarks>
        public bool RequireEncryptionForReads { get; set; }

        /// <summary>
        /// Validates enabled event and federation configuration before publication.
        /// </summary>
        /// <exception cref="System.ArgumentException">
        /// Enabled federation has no trusted target or valid locator, or enabled event configuration is incomplete.
        /// </exception>
        /// <exception cref="ServiceResultException">Enabled federation has no verification provider.</exception>
        public void Validate()
        {
            if (PublishFederationProxy)
            {
                if (FederationTarget is null)
                {
                    throw new System.ArgumentException(
                        "A trusted FederationTarget is required to publish a federation proxy.",
                        nameof(FederationTarget));
                }
                XRegistryFederationTarget.ValidateEndpoint(RemoteEndpointUrl);
                if (FederationProvider is null)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadNotSupported,
                        "A FederationProvider with logical Resource verification is required.");
                }
            }
            if (!EventsEnabled)
            {
                return;
            }
            if (!System.Uri.TryCreate(EventSourceUrl, System.UriKind.Absolute, out _))
            {
                throw new System.ArgumentException(
                    "EventSourceUrl must be an absolute URI when xRegistry events are enabled.",
                    nameof(EventSourceUrl));
            }
            EnsureName(GroupsAttributeName, nameof(GroupsAttributeName));
            EnsureName(ResourcesAttributeName, nameof(ResourcesAttributeName));
            EnsureName(ResourceDocumentAttributeName, nameof(ResourceDocumentAttributeName));

            static void EnsureName(string value, string name)
            {
                if (string.IsNullOrWhiteSpace(value))
                {
                    throw new System.ArgumentException(
                        $"{name} is required when xRegistry events are enabled.",
                        name);
                }
            }
        }
    }
}
