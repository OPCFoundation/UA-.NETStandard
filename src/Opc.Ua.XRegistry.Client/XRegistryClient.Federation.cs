// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Client;

namespace Opc.Ua.XRegistry.Client
{
    /// <summary>
    /// Base client for an in-server xRegistry registry. Every wire interaction goes through the
    /// source-generated <c>*TypeClient</c> ObjectType proxies, so a domain registry inherits the
    /// whole lifecycle unchanged.
    /// </summary>
    public abstract partial class XRegistryClient
    {
        /// <summary>
        /// Verifies a logical federation target using this client's already established, authenticated
        /// Session. This does not connect to a document-supplied URL, read content or use the fast path.
        /// </summary>
        /// <exception cref="ArgumentNullException">The target is null.</exception>
        /// <exception cref="ArgumentException">The locator is invalid.</exception>
        /// <exception cref="ServiceResultException">
        /// The peer, identity, hierarchy or FileType capability differs.
        /// </exception>
        /// <param name="target">The x registry federation target.</param>
        /// <param name="endpointUrl">The endpoint URL.</param>
        /// <param name="cancellationToken">The cancellation token passed to the asynchronous operation.</param>
        public async ValueTask VerifyLogicalResourceAsync(
            XRegistryFederationTarget target,
            string endpointUrl,
            CancellationToken cancellationToken = default)
        {
            ResourceTypeClient resource = await VerifyFederationResourceAsync(
                target, endpointUrl, cancellationToken).ConfigureAwait(false);
            await CloseBindingAsync(resource.Session).ConfigureAwait(false);
        }

        /// <summary>
        /// Follows a local proxy's actual ExternalReference to the verified remote logical Resource.
        /// The remote Session and trusted target must be selected independently of the proxy metadata.
        /// Use the returned generated proxy's FileType methods and GetVersionsAsync for content access.
        /// </summary>
        /// <param name="referencingSession">
        /// The Session exposing the local proxy and its namespace/server tables.
        /// </param>
        /// <param name="proxyNodeId">The local logical proxy Object.</param>
        /// <param name="trustedTarget">The independently configured immutable trusted binding.</param>
        /// <param name="cancellationToken">Cancels metadata verification before any file is opened.</param>
        /// <returns>The generated client for the remote logical Resource, not a content lookup Variable.</returns>
        /// <exception cref="ArgumentNullException">A Session or target is null.</exception>
        /// <exception cref="ServiceResultException">
        /// Metadata, trust, identity or required capability is invalid.
        /// </exception>
        public async ValueTask<ResourceTypeClient> FollowExternalReferenceAsync(
            ISession referencingSession,
            NodeId proxyNodeId,
            XRegistryFederationTarget trustedTarget,
            CancellationToken cancellationToken = default)
        {
            if (referencingSession is null)
            {
                throw new ArgumentNullException(nameof(referencingSession));
            }
            if (trustedTarget is null)
            {
                throw new ArgumentNullException(nameof(trustedTarget));
            }
            cancellationToken.ThrowIfCancellationRequested();
            ISessionClient binding = await CaptureFederationBindingAsync(referencingSession, cancellationToken)
                .ConfigureAwait(false);
            try
            {
                return await FollowBoundExternalReferenceAsync(
                    binding, proxyNodeId, trustedTarget, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                await CloseBindingAsync(binding).ConfigureAwait(false);
            }
        }

        private async ValueTask<ResourceTypeClient> FollowBoundExternalReferenceAsync(
            ISessionClient referencingSession,
            NodeId proxyNodeId,
            XRegistryFederationTarget trustedTarget,
            CancellationToken cancellationToken)
        {
            using var typeCache = new NodeCache(new NodeCacheContext(referencingSession), Telemetry);
            await RequireObjectTypeAsync(
                referencingSession, typeCache, proxyNodeId, ObjectTypeIds.ResourceType, cancellationToken)
                .ConfigureAwait(false);

            // Use the generated origin type selected by this build for both the declaration and the body.
            var origin = trustedTarget.OriginRegistry;
            DataValue originValue = await ReadFederationPropertyAsync(
                referencingSession, proxyNodeId, BrowseNames.OriginRegistry, origin.TypeId, cancellationToken)
                .ConfigureAwait(false);
            IServiceMessageContext sourceContext = referencingSession.MessageContext;
            var decodingContext = new ServiceMessageContext(Telemetry, EncodeableFactory.Create())
            {
                NamespaceUris = sourceContext.NamespaceUris,
                ServerUris = sourceContext.ServerUris,
                MaxStringLength = sourceContext.MaxStringLength,
                MaxByteStringLength = sourceContext.MaxByteStringLength,
                MaxArrayLength = sourceContext.MaxArrayLength,
                MaxMessageSize = sourceContext.MaxMessageSize,
                MaxEncodingNestingLevels = sourceContext.MaxEncodingNestingLevels,
                MaxDecoderRecoveries = sourceContext.MaxDecoderRecoveries
            };
            decodingContext.Factory.Builder.AddOpcUaXRegistry().Commit();
            if (!originValue.WrappedValue.TryGetValue(out ExtensionObject extension) ||
                !extension.TryGetValue(out origin, decodingContext))
            {
                throw new ServiceResultException(
                    StatusCodes.BadTypeMismatch, "OriginRegistry does not expose the declared origin Structure.");
            }
            trustedTarget.VerifyOrigin(origin);

            DataValue referenceValue = await ReadFederationPropertyAsync(
                referencingSession, proxyNodeId, BrowseNames.ExternalReference,
                Ua.DataTypeIds.ExpandedNodeId, cancellationToken).ConfigureAwait(false);
            if (!referenceValue.WrappedValue.TryGetValue(out ExpandedNodeId reference) || reference.IsNull)
            {
                throw new ServiceResultException(StatusCodes.BadTypeMismatch, "The proxy reference is not a NodeId.");
            }
            string? serverUri = referencingSession.MessageContext.ServerUris.GetString(reference.ServerIndex);
            string? namespaceUri = reference.NamespaceUri;
            if (string.IsNullOrEmpty(namespaceUri))
            {
                namespaceUri = referencingSession.MessageContext.NamespaceUris.GetString(reference.NamespaceIndex);
            }
            if (string.IsNullOrEmpty(serverUri) ||
                string.IsNullOrEmpty(namespaceUri) ||
                !string.Equals(serverUri, trustedTarget.ServerUri, StringComparison.Ordinal) ||
                new ExpandedNodeId(reference.InnerNodeId, namespaceUri) != trustedTarget.ResourceNodeId)
            {
                throw new ServiceResultException(
                    StatusCodes.BadSecurityChecksFailed, "The proxy reference is not the trusted remote Resource.");
            }

            string endpointUrl = await ReadFederationStringAsync(
                referencingSession, proxyNodeId, BrowseNames.ResourceUrl, cancellationToken).ConfigureAwait(false);
            return await VerifyFederationResourceAsync(trustedTarget, endpointUrl, cancellationToken)
                .ConfigureAwait(false);
        }

        private async ValueTask<ResourceTypeClient> VerifyFederationResourceAsync(
            XRegistryFederationTarget target,
            string endpointUrl,
            CancellationToken cancellationToken)
        {
            if (target is null)
            {
                throw new ArgumentNullException(nameof(target));
            }
            cancellationToken.ThrowIfCancellationRequested();
            XRegistryFederationTarget.ValidateEndpoint(endpointUrl);
            var origin = target.OriginRegistry;
            if (!string.IsNullOrEmpty(origin.OriginUri))
            {
                throw new ServiceResultException(
                    StatusCodes.BadNotSupported,
                    "The native provider requires a trusted application/registry-root origin.");
            }
            ISessionClient binding = await CaptureFederationBindingAsync(Session, cancellationToken)
                .ConfigureAwait(false);
            try
            {
                return await VerifyBoundFederationResourceAsync(
                    binding, target, origin.RegistryNodeId, endpointUrl, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await CloseBindingAsync(binding).ConfigureAwait(false);
                throw;
            }
        }

        private async ValueTask<ResourceTypeClient> VerifyBoundFederationResourceAsync(
            ISessionClient session,
            XRegistryFederationTarget target,
            ExpandedNodeId registryNodeId,
            string endpointUrl,
            CancellationToken cancellationToken)
        {
            using var typeCache = new NodeCache(new NodeCacheContext(session), Telemetry);
            if (!session.Connected)
            {
                throw new ServiceResultException(StatusCodes.BadSessionClosed);
            }
            EndpointDescription endpoint = session.Endpoint;
            if (endpoint.SecurityMode is not (MessageSecurityMode.Sign or MessageSecurityMode.SignAndEncrypt))
            {
                throw new ServiceResultException(
                    StatusCodes.BadSecurityModeInsufficient, "Federation requires an authenticated server Session.");
            }
            if (!string.Equals(endpoint.EndpointUrl, endpointUrl, StringComparison.Ordinal) ||
                !string.Equals(endpoint.Server.ApplicationUri, target.ServerUri, StringComparison.Ordinal) ||
                !string.Equals(
                    session.MessageContext.ServerUris.GetString(0), target.ServerUri, StringComparison.Ordinal) ||
                m_registryIdentity != registryNodeId)
            {
                throw new ServiceResultException(
                    StatusCodes.BadSecurityChecksFailed,
                    "The authorized Session does not match the pinned origin/locator.");
            }

            NodeId registry = ResolveFederationNode(session, registryNodeId);
            NodeId resource = ResolveFederationNode(session, target.ResourceNodeId);
#if XREGISTRY_CLOUD436_REGISTRATION
            ushort registryNamespace = RequireFederationNamespace(session, XRegistryWellKnown.XRegistryNamespaceUri);
            await RequireObjectTypeAsync(
                session, typeCache, registry, ObjectTypeIds.RegistryType, cancellationToken, concrete: true)
                .ConfigureAwait(false);
            await RequireObjectTypeAsync(session, typeCache, resource, ObjectTypeIds.ResourceType, cancellationToken,
                new QualifiedName(target.ResourceId, registryNamespace), concrete: true).ConfigureAwait(false);
#else
            await RequireObjectTypeAsync(session, typeCache, registry, ObjectTypeIds.RegistryType, cancellationToken)
                .ConfigureAwait(false);
            await RequireObjectTypeAsync(session, typeCache, resource, ObjectTypeIds.ResourceType, cancellationToken)
                .ConfigureAwait(false);
#endif
            await RequireObjectTypeAsync(session, typeCache, resource, Ua.ObjectTypeIds.FileType, cancellationToken)
                .ConfigureAwait(false);

#if XREGISTRY_CLOUD436_REGISTRATION
            await VerifyFederationCollectionsAsync(
                session, typeCache, registry, resource, target, registryNamespace, cancellationToken)
                .ConfigureAwait(false);
#else
            ushort domainNamespace = RequireFederationNamespace(session, RegistryNamespaceUri);
            NodeId group = await RequireFederationChildAsync(
                session, registry, ReferenceTypeIds.HierarchicalReferences,
                new QualifiedName(target.GroupId, domainNamespace), NodeClass.Object, cancellationToken)
                .ConfigureAwait(false);
            await RequireObjectTypeAsync(session, typeCache, group, ObjectTypeIds.GroupType, cancellationToken)
                .ConfigureAwait(false);
            string groupXid = await ReadFederationStringAsync(session, group, BrowseNames.Xid, cancellationToken)
                .ConfigureAwait(false);
            string resourceXid = await ReadFederationStringAsync(session, resource, BrowseNames.Xid, cancellationToken)
                .ConfigureAwait(false);
            NodeId ownedResource = await RequireFederationChildAsync(
                session, group, ReferenceTypeIds.HierarchicalReferences,
                new QualifiedName(target.ResourceId, domainNamespace), NodeClass.Object, cancellationToken)
                .ConfigureAwait(false);
            if (ownedResource != resource ||
                !string.Equals(groupXid, target.GroupXid, StringComparison.Ordinal) ||
                !string.Equals(resourceXid, target.ResourceXid, StringComparison.Ordinal))
            {
                throw new ServiceResultException(
                    StatusCodes.BadSecurityChecksFailed,
                    "The Resource's ownership or logical Xid differs from the binding.");
            }
#endif

            NodeId versions = await RequireFederationChildAsync(
                session, resource, ReferenceTypeIds.HasComponent,
                new QualifiedName(BrowseNames.Versions,
                    RequireFederationNamespace(session, XRegistryWellKnown.XRegistryNamespaceUri)),
                NodeClass.Object, cancellationToken).ConfigureAwait(false);
            await RequireObjectTypeAsync(
                session, typeCache, versions, ObjectTypeIds.ResourceVersionsType, cancellationToken)
                .ConfigureAwait(false);
            foreach (string methodName in s_federationReadMethods)
            {
                NodeId method = await RequireFederationChildAsync(
                    session, resource, ReferenceTypeIds.HasComponent,
                    new QualifiedName(methodName, 0), NodeClass.Method, cancellationToken).ConfigureAwait(false);
                Node node = await session.ReadNodeAsync(method, cancellationToken).ConfigureAwait(false);
                if (node is not MethodNode { Executable: true } fileMethod)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadNotSupported,
                        "The logical Resource does not support the required FileType reads.");
                }
                if (!fileMethod.UserExecutable)
                {
                    throw new ServiceResultException(StatusCodes.BadUserAccessDenied);
                }
            }

            var proxy = new ResourceTypeClient(session, resource, Telemetry);
            ResourceVersionsTypeClient? versionProxy = await proxy.GetVersionsAsync(Telemetry, cancellationToken)
                .ConfigureAwait(false);
            if (versionProxy is null || versionProxy.ObjectId != versions)
            {
                throw new ServiceResultException(
                    StatusCodes.BadNotSupported,
                    "The generated client cannot resolve the verified Versions hierarchy.");
            }
            cancellationToken.ThrowIfCancellationRequested();
            return proxy;
        }

#if XREGISTRY_CLOUD436_REGISTRATION
        private static async ValueTask VerifyFederationCollectionsAsync(
            ISessionClient session,
            NodeCache typeCache,
            NodeId registry,
            NodeId resource,
            XRegistryFederationTarget target,
            ushort registryNamespace,
            CancellationToken cancellationToken)
        {
            // Collection BrowseNames can differ from their model keys. Follow only the pinned
            // Resource's immediate owners and compare their typed CollectionName properties.
            var parents = new Browser(session, new BrowserOptions
            {
                BrowseDirection = BrowseDirection.Inverse,
                ReferenceTypeId = ReferenceTypeIds.Organizes,
                IncludeSubtypes = false,
                MaxReferencesPerNode = 2,
                MaxReferencesReturned = 2
            });
            NodeId resources = await RequireFederationParentAsync(session, parents, resource, cancellationToken)
                .ConfigureAwait(false);
            await RequireObjectTypeAsync(
                session, typeCache, resources, ObjectTypeIds.ResourceCollectionType, cancellationToken, concrete: true)
                .ConfigureAwait(false);
            NodeId group = await RequireFederationParentAsync(session, parents, resources, cancellationToken)
                .ConfigureAwait(false);
            await RequireObjectTypeAsync(session, typeCache, group, ObjectTypeIds.GroupType, cancellationToken,
                new QualifiedName(target.GroupId, registryNamespace), concrete: true).ConfigureAwait(false);
            NodeId groups = await RequireFederationParentAsync(session, parents, group, cancellationToken)
                .ConfigureAwait(false);
            await RequireObjectTypeAsync(
                session, typeCache, groups, ObjectTypeIds.GroupCollectionType, cancellationToken, concrete: true)
                .ConfigureAwait(false);
            NodeId root = await RequireFederationParentAsync(session, parents, groups, cancellationToken)
                .ConfigureAwait(false);
            if (root != registry)
            {
                throw new ServiceResultException(
                    StatusCodes.BadSecurityChecksFailed, "The collection path does not reach the pinned Registry.");
            }

            // A unique inverse owner does not establish that the collection entry identifies this Node.
            await VerifyFederationCollectionEntryAsync(
                session, groups, group, new QualifiedName(target.GroupId, registryNamespace), cancellationToken)
                .ConfigureAwait(false);
            await VerifyFederationCollectionEntryAsync(
                session, resources, resource, new QualifiedName(target.ResourceId, registryNamespace),
                cancellationToken).ConfigureAwait(false);

            string groupsName = await ReadFederationStringAsync(
                session, groups, BrowseNames.CollectionName, cancellationToken).ConfigureAwait(false);
            string resourcesName = await ReadFederationStringAsync(
                session, resources, BrowseNames.CollectionName, cancellationToken).ConfigureAwait(false);
            string groupXid = await ReadFederationStringAsync(session, group, BrowseNames.Xid, cancellationToken)
                .ConfigureAwait(false);
            string resourceXid = await ReadFederationStringAsync(session, resource, BrowseNames.Xid, cancellationToken)
                .ConfigureAwait(false);
            if (!string.Equals(target.GroupXid, $"/{groupsName}/{target.GroupId}", StringComparison.Ordinal) ||
                !string.Equals(target.ResourceXid,
                    $"{target.GroupXid}/{resourcesName}/{target.ResourceId}", StringComparison.Ordinal) ||
                !string.Equals(groupXid, target.GroupXid, StringComparison.Ordinal) ||
                !string.Equals(resourceXid, target.ResourceXid, StringComparison.Ordinal))
            {
                throw new ServiceResultException(
                    StatusCodes.BadSecurityChecksFailed,
                    "The Resource's collection ownership or logical Xid differs from the binding.");
            }
        }

        private static async ValueTask VerifyFederationCollectionEntryAsync(
            ISessionClient session,
            NodeId collection,
            NodeId member,
            QualifiedName browseName,
            CancellationToken cancellationToken)
        {
            NodeId entry = await RequireFederationChildAsync(
                session, collection, ReferenceTypeIds.Organizes, browseName, NodeClass.Object,
                cancellationToken, includeSubtypes: false).ConfigureAwait(false);
            if (entry != member)
            {
                throw new ServiceResultException(
                    StatusCodes.BadSecurityChecksFailed, "The collection entry differs from the pinned Node.");
            }
        }

        private static async ValueTask<NodeId> RequireFederationParentAsync(
            ISessionClient session, Browser parents, NodeId child, CancellationToken cancellationToken)
        {
            ArrayOf<ReferenceDescription> references = await parents.BrowseAsync(child, cancellationToken)
                .ConfigureAwait(false);
            if (references.Count == 0)
            {
                throw new ServiceResultException(StatusCodes.BadNotSupported, "A required collection owner is absent.");
            }
            if (references.Count != 1)
            {
                throw new ServiceResultException(
                    StatusCodes.BadBrowseNameDuplicated, "Collection ownership is ambiguous.");
            }
            ReferenceDescription reference = references[0];
            if (reference.IsForward || reference.ReferenceTypeId != ReferenceTypeIds.Organizes ||
                reference.NodeClass != NodeClass.Object || reference.NodeId.ServerIndex != 0)
            {
                throw new ServiceResultException(
                    StatusCodes.BadNodeClassInvalid, "The collection owner has an invalid role or application.");
            }
            return ResolveFederationNode(session, reference.NodeId);
        }
#endif

        private static async ValueTask RequireObjectTypeAsync(
            ISessionClient session,
            NodeCache typeCache,
            NodeId nodeId,
            ExpandedNodeId requiredType,
            CancellationToken cancellationToken,
            QualifiedName browseName = default,
            bool concrete = false)
        {
            Node node = await session.ReadNodeAsync(nodeId, cancellationToken).ConfigureAwait(false);
            if (node.NodeClass != NodeClass.Object)
            {
                throw new ServiceResultException(
                    StatusCodes.BadNodeClassInvalid, "A federation target must be an Object.");
            }
            var browser = new Browser(session, new BrowserOptions
            {
                ReferenceTypeId = ReferenceTypeIds.HasTypeDefinition
            });
            ArrayOf<ReferenceDescription> types = await browser.BrowseAsync(nodeId, cancellationToken)
                .ConfigureAwait(false);
            NodeId expectedType = ResolveFederationNode(session, requiredType);
            if (types.Count != 1 ||
                types[0].NodeId.ServerIndex != 0 ||
                !await typeCache.IsTypeOfAsync(
                    ResolveFederationNode(session, types[0].NodeId), expectedType, cancellationToken)
                    .ConfigureAwait(false))
            {
                throw new ServiceResultException(
                    StatusCodes.BadTypeMismatch,
                    "The federation Object does not have the required xRegistry/FileType role.");
            }
            if (concrete && await session.ReadNodeAsync(
                    ResolveFederationNode(session, types[0].NodeId), cancellationToken).ConfigureAwait(false)
                is not ObjectTypeNode { IsAbstract: false })
            {
                throw new ServiceResultException(
                    StatusCodes.BadTypeMismatch, "The federation Object requires a concrete TypeDefinition.");
            }
            if (!browseName.IsNull && node.BrowseName != browseName)
            {
                throw new ServiceResultException(
                    StatusCodes.BadSecurityChecksFailed, "The federation BrowseName differs from the binding.");
            }
        }

        private static async ValueTask<NodeId> RequireFederationChildAsync(
            ISessionClient session,
            NodeId parent,
            NodeId referenceType,
            QualifiedName browseName,
            NodeClass nodeClass,
            CancellationToken cancellationToken,
            bool includeSubtypes = true)
        {
            var browser = new Browser(session, new BrowserOptions
            {
                ReferenceTypeId = referenceType,
                IncludeSubtypes = includeSubtypes
            });
            ArrayOf<ReferenceDescription> references = await browser.BrowseAsync(parent, cancellationToken)
                .ConfigureAwait(false);
            NodeId found = NodeId.Null;
            foreach (ReferenceDescription reference in references)
            {
                if (reference.BrowseName != browseName)
                {
                    continue;
                }
                if (reference.NodeClass != nodeClass || reference.NodeId.ServerIndex != 0 ||
                    (!includeSubtypes && (!reference.IsForward || reference.ReferenceTypeId != referenceType)))
                {
                    throw new ServiceResultException(
                        StatusCodes.BadNodeClassInvalid, "The federation member has an invalid role or application.");
                }
                NodeId candidate = ResolveFederationNode(session, reference.NodeId);
                if (!found.IsNull && found != candidate)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadBrowseNameDuplicated, "Federation metadata or ownership is ambiguous.");
                }
                found = candidate;
            }
            if (found.IsNull)
            {
                throw new ServiceResultException(
                    StatusCodes.BadNotSupported, "A required federation member is absent.");
            }
            return found;
        }

        private static async ValueTask<DataValue> ReadFederationPropertyAsync(
            ISessionClient session,
            NodeId parent,
            string name,
            ExpandedNodeId expectedDataType,
            CancellationToken cancellationToken)
        {
            NodeId property = await RequireFederationChildAsync(
                session, parent, ReferenceTypeIds.HasProperty,
                new QualifiedName(name, RequireFederationNamespace(session, XRegistryWellKnown.XRegistryNamespaceUri)),
                NodeClass.Variable, cancellationToken).ConfigureAwait(false);
            Node metadata = await session.ReadNodeAsync(property, cancellationToken).ConfigureAwait(false);
            if (metadata is not VariableNode variable ||
                variable.ValueRank != ValueRanks.Scalar ||
                variable.DataType != ResolveFederationNode(session, expectedDataType))
            {
                throw new ServiceResultException(
                    StatusCodes.BadTypeMismatch, $"{name} must declare the required scalar federation DataType.");
            }
            DataValue value = await session.ReadValueAsync(property, cancellationToken).ConfigureAwait(false);
            if (StatusCode.IsNotGood(value.StatusCode))
            {
                throw new ServiceResultException(value.StatusCode);
            }
            return value;
        }

        private static async ValueTask<string> ReadFederationStringAsync(
            ISessionClient session,
            NodeId parent,
            string name,
            CancellationToken cancellationToken)
        {
            DataValue value = await ReadFederationPropertyAsync(
                session, parent, name, Ua.DataTypeIds.String, cancellationToken).ConfigureAwait(false);
            if (!value.WrappedValue.TryGetValue(out string text) || string.IsNullOrEmpty(text))
            {
                throw new ServiceResultException(
                    StatusCodes.BadTypeMismatch, "The federation identity/locator is empty.");
            }
            return text;
        }

        private static NodeId ResolveFederationNode(ISessionClient session, ExpandedNodeId nodeId)
        {
            var resolved = ExpandedNodeId.ToNodeId(nodeId, session.MessageContext.NamespaceUris);
            if (resolved.IsNull)
            {
                throw new ServiceResultException(
                    StatusCodes.BadNodeIdUnknown, "The federation namespace is unavailable.");
            }
            return resolved;
        }

        private static ushort RequireFederationNamespace(ISessionClient session, string namespaceUri)
        {
            int index = session.MessageContext.NamespaceUris.GetIndex(namespaceUri);
            if (index < 0)
            {
                throw new ServiceResultException(
                    StatusCodes.BadNotSupported, "The Session does not expose the required federation namespace.");
            }
            return (ushort)index;
        }

        private static async ValueTask<ISessionClient> CaptureFederationBindingAsync(
            ISessionClient session,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (session is not ISessionBindingProvider provider)
            {
                throw new ServiceResultException(
                    StatusCodes.BadNotSupported, "Federation requires a generation-bound session provider.");
            }
            try
            {
                return await provider.CreateBindingAsync(ct).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                throw new ServiceResultException(StatusCodes.BadSessionClosed);
            }
        }

        private static async ValueTask CloseBindingAsync(ISessionClient binding)
        {
            try
            {
                await binding.CloseAsync(CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                binding.Dispose();
            }
        }

        private static readonly string[] s_federationReadMethods =
            [Ua.BrowseNames.Open, Ua.BrowseNames.Read, Ua.BrowseNames.Close];
    }
}
