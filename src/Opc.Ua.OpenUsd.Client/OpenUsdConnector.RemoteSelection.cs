// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Client;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua.OpenUsd.Client
{
    public sealed partial class OpenUsdConnector
    {
        private RemotePeer? m_remotePeer;
        private readonly Lock m_remoteAuthoringGate = new();
        private string? m_remoteDestination;
        private ArrayOf<string> m_remoteNamespaces;
        private bool m_remoteActive;

        private async Task ReadRemoteComponentAsync(ComponentInfo component, CancellationToken ct)
        {
            try
            {
                Dictionary<string, NodeId> properties = await RemotePropertiesAsync(component.NodeId, ct)
                    .ConfigureAwait(false);
                component.ComponentServerUri = await ReadRemoteScalarAsync<string?>(
                    properties, "ComponentServerUri", ReadString, ct, optional: true).ConfigureAwait(false);
                component.ComponentEndpointUrl = await ReadRemoteScalarAsync<string?>(
                    properties, "ComponentEndpointUrl", ReadString, ct, optional: true).ConfigureAwait(false);
                component.ComponentExpandedNodeId = await ReadRemoteScalarAsync(
                    properties, "ComponentExpandedNodeId", static (Variant v, out ExpandedNodeId r) =>
                        v.TryGetValue(out r), ct, optional: true).ConfigureAwait(false);
                if (!component.HasRemoteSelection)
                {
                    return;
                }

                component.Enabled = await ReadRemoteScalarAsync<bool>(
                    properties, "Enabled", ReadBool, ct).ConfigureAwait(false);
                if (!component.Enabled)
                {
                    return;
                }

                component.Cardinality = (OpenUsdCardinality)await ReadRemoteScalarAsync<int>(
                    properties, "Cardinality", ReadInt, ct).ConfigureAwait(false);
                component.Arc = (OpenUsdCompositionArc)await ReadRemoteScalarAsync<int>(
                    properties, "CompositionArc", ReadInt, ct).ConfigureAwait(false);
                component.TargetPrimPath = await ReadRemoteScalarAsync<string?>(
                    properties, "TargetPrimPath", ReadString, ct).ConfigureAwait(false);
                component.ComponentTypeDefinition = await ReadRemoteScalarAsync<NodeId>(
                    properties, "ComponentTypeDefinition", ReadNodeId, ct, optional: true).ConfigureAwait(false);
                component.ComponentRepresentation = await ReadRemoteScalarAsync<NodeId>(
                    properties, "ComponentRepresentation", ReadNodeId, ct, optional: true).ConfigureAwait(false);
                component.ComponentReferenceType = await ReadRemoteScalarAsync<NodeId>(
                    properties, "ComponentReferenceType", ReadNodeId, ct, optional: true).ConfigureAwait(false);
                Variant browsePath = await ReadRemotePropertyAsync(
                    properties, "ComponentBrowsePath", ct).ConfigureAwait(false);
                if (!component.ComponentReferenceType.IsNull ||
                    (!browsePath.IsNull &&
                        (!browsePath.TryGetStructure<RelativePath>(out RelativePath? path) || path.Elements.Count > 0)))
                {
                    throw ConfigurationError("A remote descriptor cannot contain local selection rules.");
                }
                component.Dynamic = await ReadRemoteScalarAsync<bool>(
                    properties, "Dynamic", ReadBool, ct, optional: true).ConfigureAwait(false);
                component.ComponentAssetReference = await ReadRemoteScalarAsync<string?>(
                    properties, "ComponentAssetReference", ReadString, ct, optional: true).ConfigureAwait(false);
            }
            catch (ServiceResultException ex)
            {
                component.RemoteConfigurationError = ex.Message;
            }
        }

        private async Task ComposeCrossServerAsync(RepresentationInfo parent, ComponentInfo component,
            CancellationToken ct)
        {
            ISession? candidate = null;
            OpenUsdConnector? remote = null;
            try
            {
                if (component.RemoteConfigurationError is string error)
                {
                    throw ConfigurationError(error);
                }
                if (component.Cardinality != OpenUsdCardinality.One ||
                    !Uri.TryCreate(component.ComponentServerUri, UriKind.Absolute, out _) ||
                    component.ComponentExpandedNodeId.IsNull ||
                    string.IsNullOrEmpty(component.ComponentExpandedNodeId.NamespaceUri) ||
                    component.ComponentExpandedNodeId.ServerIndex != 0)
                {
                    throw ConfigurationError("Remote selection requires One and a complete qualified identity.");
                }
                if (string.IsNullOrEmpty(component.TargetPrimPath))
                {
                    throw ConfigurationError("A remote descriptor requires a target prim path.");
                }
                string destination = ResolveTarget(parent, component);
                if (component.Dynamic ||
                    component.Arc != OpenUsdCompositionArc.Child ||
                    !string.IsNullOrEmpty(component.ComponentAssetReference) ||
                    string.IsNullOrEmpty(parent.PrimPath) ||
                    !destination.StartsWith(parent.PrimPath.TrimEnd('/') + "/", StringComparison.Ordinal) ||
                    destination.Contains("//", StringComparison.Ordinal) ||
                    !UsdFileSink.IsValidPrimPath(destination))
                {
                    throw Unresolved("Only a static Child prim under the parent is supported for remote selection.");
                }
                if (m_remoteSessionFactory == null || string.IsNullOrEmpty(component.ComponentEndpointUrl))
                {
                    throw Unresolved("No configured secure route is available for the remote Object.");
                }

                candidate = await m_remoteSessionFactory(component.ComponentEndpointUrl, ct).ConfigureAwait(false);
                if (ReferenceEquals(candidate, m_session))
                {
                    candidate = null;
                    throw Unresolved("The remote factory returned the caller-owned descriptor Session.");
                }
                var peer = RemotePeer.Admit(candidate, component.ComponentServerUri!);
                remote = new OpenUsdConnector(candidate, m_sink, m_options, m_telemetry, ownsSession: true)
                {
                    m_remotePeer = peer
                };
                candidate = null;
                peer.RequireCurrent();
                if (remote.m_session.NamespaceUris.GetIndex(OpenUsdModel.NamespaceUri) < 0)
                {
                    throw Unresolved("The remote Server does not expose the OpenUSD model namespace.");
                }
                NamespaceTable namespaces = remote.m_session.NamespaceUris;
                var owner = ExpandedNodeId.ToNodeId(component.ComponentExpandedNodeId, namespaces);
                NodeId expectedType = MapRemoteSelector(component.ComponentTypeDefinition, namespaces);
                NodeId explicitAddIn = MapRemoteSelector(component.ComponentRepresentation, namespaces);
                NodeId addIn = await remote.SelectRemoteAddInAsync(owner, expectedType, explicitAddIn, ct)
                    .ConfigureAwait(false);
                RepresentationInfo selected = await remote.ReadSelectedRemoteRepresentationAsync(addIn, ct)
                    .ConfigureAwait(false);
                if (!selected.RootLayerDigest.IsNull || selected.DigestAlgorithm != OpenUsdDigestAlgorithm.None)
                {
                    int expectedLength = selected.DigestAlgorithm switch
                    {
                        OpenUsdDigestAlgorithm.Sha256 => 32,
                        OpenUsdDigestAlgorithm.Sha384 => 48,
                        OpenUsdDigestAlgorithm.Sha512 => 64,
                        _ => 0
                    };
                    if (expectedLength == 0 ||
                        selected.RootLayerDigest.Length != expectedLength ||
                        !await remote.VerifyStageDigestAsync(selected, ct).ConfigureAwait(false))
                    {
                        throw Unresolved("The selected remote representation's root layer could not be verified.");
                    }
                }
                foreach (BindingInfo binding in selected.Bindings)
                {
                    if (!string.Equals(binding.PrimPath, selected.PrimPath, StringComparison.Ordinal) ||
                        binding.SourceNodeId.IsNull ||
                        binding.PropertyName is not string property ||
                        !UsdFileSink.IsValidPropertyName(property))
                    {
                        throw Unresolved("A remote telemetry binding does not target a property of the selected root.");
                    }
                    binding.PrimPath = destination;
                }
                peer.RequireCurrent();
                await remote.SubscribeLiveBindingsAsync([selected], ct, publishingEnabled: false).ConfigureAwait(false);
                Subscription subscription = remote.m_subscription!;
                foreach (MonitoredItem item in subscription.MonitoredItems)
                {
                    if (!item.Created || !ServiceResult.IsGood(item.Status.Error))
                    {
                        throw Unresolved("The remote telemetry subscription could not monitor a selected binding.");
                    }
                }
                peer.RequireCurrent();
                await subscription.SetPublishingModeAsync(true, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                remote.CommitRemotePlacement(peer, destination, subscription);
                m_remoteConnectors.Add(remote);
                remote = null;
                m_logger.CrossServerFederated(component.ComponentEndpointUrl);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ct.ThrowIfCancellationRequested();
                if (ex is ServiceResultException serviceError &&
                    (serviceError.StatusCode == StatusCodes.BadConfigurationError ||
                        serviceError.StatusCode == StatusCodes.BadTooManyMatches))
                {
                    m_logger.RemoteConfigurationInvalid(component.NodeId, ex);
                }
                else
                {
                    m_logger.CrossServerFederationFailed(component.ComponentEndpointUrl ?? string.Empty, ex);
                }
            }
            finally
            {
                if (remote != null)
                {
                    await remote.DisposeAsync().ConfigureAwait(false);
                }
                else if (candidate != null)
                {
                    await DisposeRemoteSessionAsync(candidate).ConfigureAwait(false);
                }
            }
        }

        private async ValueTask DisposeRemoteSessionAsync(ISession session)
        {
            try
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                m_logger.RemoteSessionCloseFailed(ex);
            }
        }

        private void CommitRemotePlacement(RemotePeer peer, string destination, Subscription subscription)
        {
            lock (m_remoteAuthoringGate)
            {
                peer.RequireCurrent();
                m_remoteNamespaces = m_session.NamespaceUris.ToArrayOf();
                m_sink.ComposePrim(destination, OpenUsdCompositionArc.Child, null, active: true);
                try
                {
                    // Initial values still belong to the exact generation used for selection.
                    foreach (MonitoredItem item in subscription.MonitoredItems)
                    {
                        ApplyLiveValues(item);
                    }
                    peer.RequireCurrent();
                    m_remoteDestination = destination;
                    m_remoteActive = true;
                }
                catch
                {
                    m_sink.ComposePrim(destination, OpenUsdCompositionArc.Child, null, active: false);
                    throw;
                }
            }
        }

        private void ApplyRemoteNotification(MonitoredItem item)
        {
            lock (m_remoteAuthoringGate)
            {
                if (m_remoteDestination is not string destination || m_remotePeer is not RemotePeer peer)
                {
                    return;
                }
                try
                {
                    // Re-admit only at a notification boundary, never partway through selection or a batch.
                    if (!m_remoteActive || !peer.IsCurrent)
                    {
                        peer = peer.Readmit(m_remoteNamespaces);
                    }
                    peer.RequireSource(item.Subscription?.Session);
                    m_remotePeer = peer;
                    if (!m_remoteActive)
                    {
                        m_sink.ComposePrim(destination, OpenUsdCompositionArc.Child, null, active: true);
                        m_remoteActive = true;
                    }
                    ApplyLiveValues(item);
                }
                catch (Exception ex)
                {
                    // Rejected samples must not be replayed when a subsequent channel is admitted.
                    _ = item.DequeueValues();
                    if (m_remoteActive)
                    {
                        m_remoteActive = false;
                        m_logger.RemoteComponentInactive(destination, ex);
                        m_sink.ComposePrim(destination, OpenUsdCompositionArc.Child, null, active: false);
                    }
                }
            }
        }

        private async Task<RepresentationInfo> ReadSelectedRemoteRepresentationAsync(NodeId addIn, CancellationToken ct)
        {
            Dictionary<string, NodeId> properties = await RemotePropertiesAsync(addIn, ct).ConfigureAwait(false);
            string? root = await ReadRemoteScalarAsync<string?>(properties, "PrimPath", ReadString, ct)
                .ConfigureAwait(false);
            if (string.IsNullOrEmpty(root) ||
                root.Contains("//", StringComparison.Ordinal) ||
                !UsdFileSink.IsValidPrimPath(root))
            {
                throw Unresolved("The selected remote representation does not have a supported root prim path.");
            }
            var selected = new RepresentationInfo
            {
                NodeId = addIn,
                PrimPath = root,
                StageNodeId = await ReadRemoteScalarAsync<NodeId>(properties, "Stage", ReadNodeId, ct)
                    .ConfigureAwait(false)
            };
            if (!selected.StageNodeId.IsNull)
            {
                properties = await RemotePropertiesAsync(selected.StageNodeId, ct).ConfigureAwait(false);
                selected.RootLayerIdentifier = await ReadRemoteScalarAsync<string?>(
                    properties, "RootLayerIdentifier", ReadString, ct, optional: true).ConfigureAwait(false);
                selected.RootLayerDigest = await ReadRemoteScalarAsync(
                    properties, "RootLayerDigest", static (Variant value, out ByteString digest) =>
                        value.TryGetValue(out digest), ct, optional: true).ConfigureAwait(false);
                selected.DigestAlgorithm = properties.ContainsKey("RootLayerDigestAlgorithm")
                    ? (OpenUsdDigestAlgorithm)await ReadRemoteScalarAsync<int>(
                        properties, "RootLayerDigestAlgorithm", ReadInt, ct).ConfigureAwait(false)
                    : selected.RootLayerDigest.IsNull ? OpenUsdDigestAlgorithm.None : OpenUsdDigestAlgorithm.Sha256;
            }

            var liveType = new NodeId(OpenUsdModel.LiveBindingTypeId, m_ns);
            var telemetryType = new NodeId(OpenUsdModel.ValueChangeBindingTypeId, m_ns);
            ArrayOf<ReferenceDescription> declarations = await BrowseRemoteAsync(
                addIn, ReferenceTypeIds.HasComponent, BrowseDirection.Forward, NodeClass.Object, ct)
                .ConfigureAwait(false);
            for (int i = 0; i < declarations.Count; i++)
            {
                NodeId type = LocalRemoteId(declarations[i].TypeDefinition);
                bool component = await m_session.NodeCache.IsTypeOfAsync(type, m_componentTypeId, ct)
                    .ConfigureAwait(false);
                if (!component && !await m_session.NodeCache.IsTypeOfAsync(type, liveType, ct).ConfigureAwait(false))
                {
                    continue;
                }
                properties = await RemotePropertiesAsync(LocalRemoteId(declarations[i].NodeId), ct)
                    .ConfigureAwait(false);
                bool telemetry = !component &&
                    await m_session.NodeCache.IsTypeOfAsync(type, telemetryType, ct)
                        .ConfigureAwait(false);
                if (!telemetry &&
                    properties.ContainsKey("Enabled") &&
                    !await ReadRemoteScalarAsync<bool>(properties, "Enabled", ReadBool, ct).ConfigureAwait(false))
                {
                    continue;
                }
                if (component)
                {
                    throw Unresolved("Remote descendants are not supported.");
                }
                if (!telemetry)
                {
                    continue;
                }
                BindingInfo binding = await ReadLiveBindingAsync(
                    selected, LocalRemoteId(declarations[i].NodeId), properties, OpenUsdIntentProfile.UaToUsdTelemetry,
                    ct).ConfigureAwait(false);
                if (binding.Enabled)
                {
                    selected.Bindings.Add(binding);
                }
            }
            return selected;
        }

        private NodeId MapRemoteSelector(NodeId selector, NamespaceTable remoteNamespaces)
        {
            if (selector.IsNull)
            {
                return NodeId.Null;
            }
            string? uri = m_session.NamespaceUris.GetString(selector.NamespaceIndex);
            int index = string.IsNullOrEmpty(uri) ? -1 : remoteNamespaces.GetIndex(uri);
            return index is >= 0 and <= ushort.MaxValue
                ? selector.WithNamespaceIndex((ushort)index)
                : throw Unresolved("A remote selector's namespace URI is unavailable.");
        }

        private async Task<NodeId> SelectRemoteAddInAsync(
            NodeId owner, NodeId expectedType, NodeId explicitAddIn, CancellationToken ct)
        {
            if (owner.IsNull || await ReadRemoteNodeClassAsync(owner, ct).ConfigureAwait(false) != NodeClass.Object)
            {
                throw Unresolved("The remote component is not a concrete Object.");
            }
            if (!expectedType.IsNull)
            {
                if (await ReadRemoteNodeClassAsync(expectedType, ct).ConfigureAwait(false) != NodeClass.ObjectType)
                {
                    throw ConfigurationError("The remote component type selector does not name an ObjectType.");
                }
                ArrayOf<ReferenceDescription> types = await BrowseRemoteAsync(
                    owner, ReferenceTypeIds.HasTypeDefinition, BrowseDirection.Forward, NodeClass.ObjectType, ct)
                    .ConfigureAwait(false);
                if (types.Count != 1 ||
                    !await m_session.NodeCache.IsTypeOfAsync(
                        LocalRemoteId(types[0].NodeId), expectedType, ct).ConfigureAwait(false))
                {
                    throw ConfigurationError("The selected remote Object does not match the specified type.");
                }
            }

            if (!explicitAddIn.IsNull)
            {
                _ = await ReadRemoteNodeClassAsync(explicitAddIn, ct).ConfigureAwait(false);
            }
            NodeId root = await FindRemoteChildAsync(
                ObjectIds.Server, "OpenUSD", new NodeId(OpenUsdModel.RootTypeId, m_ns), ct)
                .ConfigureAwait(false);
            NodeId registry = await FindRemoteChildAsync(root, "Representations", ObjectTypeIds.FolderType, ct)
                .ConfigureAwait(false);
            var registered = new HashSet<NodeId>();
            ArrayOf<ReferenceDescription> entries = await BrowseRemoteAsync(
                registry, ReferenceTypeIds.Organizes, BrowseDirection.Forward, NodeClass.Object, ct)
                .ConfigureAwait(false);
            for (int i = 0; i < entries.Count; i++)
            {
                registered.Add(LocalRemoteId(entries[i].NodeId));
            }

            var eligible = new HashSet<NodeId>();
            ArrayOf<ReferenceDescription> attached = await BrowseRemoteAsync(
                owner, ReferenceTypeIds.HasAddIn, BrowseDirection.Forward, NodeClass.Object, ct).ConfigureAwait(false);
            for (int i = 0; i < attached.Count; i++)
            {
                NodeId addIn = LocalRemoteId(attached[i].NodeId);
                if (addIn.IsNull ||
                    !registered.Contains(addIn) ||
                    !await m_session.NodeCache.IsTypeOfAsync(
                        LocalRemoteId(attached[i].TypeDefinition), m_representationTypeId, ct).ConfigureAwait(false))
                {
                    continue;
                }
                ArrayOf<ReferenceDescription> owners = await BrowseRemoteAsync(
                    addIn, ReferenceTypeIds.HasAddIn, BrowseDirection.Inverse, NodeClass.Object, ct)
                    .ConfigureAwait(false);
                if (owners.Count != 1 || LocalRemoteId(owners[0].NodeId) != owner)
                {
                    throw ConfigurationError("A registered remote representation has ambiguous ownership.");
                }
                eligible.Add(addIn);
            }

            NodeId selected = explicitAddIn;
            if (!selected.IsNull && !eligible.Contains(selected))
            {
                throw ConfigurationError(
                    "The specified remote representation is not registered and attached to the Object.");
            }
            if (eligible.Count == 0)
            {
                throw Unresolved("The selected Object has no registered representation.");
            }
            if (selected.IsNull && eligible.Count > 1)
            {
                throw ServiceResultException.Create(StatusCodes.BadTooManyMatches,
                    "The selected remote Object has multiple representations; name one explicitly.");
            }

            var keys = new HashSet<Uuid>();
            foreach (NodeId addIn in eligible)
            {
                if (explicitAddIn.IsNull)
                {
                    selected = addIn;
                }
                await CheckRemoteBindingKeysAsync(addIn, keys, ct).ConfigureAwait(false);
            }
            return selected;
        }

        private async Task<NodeClass> ReadRemoteNodeClassAsync(NodeId node, CancellationToken ct)
        {
            m_remotePeer?.RequireCurrent();
            NodeClass result = (await m_session.ReadNodeAsync(node, ct).ConfigureAwait(false)).NodeClass;
            m_remotePeer?.RequireCurrent();
            return result;
        }

        private async Task CheckRemoteBindingKeysAsync(NodeId addIn, HashSet<Uuid> keys, CancellationToken ct)
        {
            var liveType = new NodeId(OpenUsdModel.LiveBindingTypeId, m_ns);
            ArrayOf<ReferenceDescription> declarations = await BrowseRemoteAsync(
                addIn, ReferenceTypeIds.HasComponent, BrowseDirection.Forward, NodeClass.Object, ct)
                .ConfigureAwait(false);
            for (int i = 0; i < declarations.Count; i++)
            {
                NodeId type = LocalRemoteId(declarations[i].TypeDefinition);
                if (type.IsNull ||
                    (!await m_session.NodeCache.IsTypeOfAsync(type, liveType, ct).ConfigureAwait(false) &&
                        !await m_session.NodeCache.IsTypeOfAsync(type, m_componentTypeId, ct).ConfigureAwait(false)))
                {
                    continue;
                }
                // Include disabled and unsupported declarations in the same-owner key inventory.
                Dictionary<string, NodeId> properties = await RemotePropertiesAsync(
                    LocalRemoteId(declarations[i].NodeId), ct).ConfigureAwait(false);
                Uuid key = await ReadRemoteScalarAsync(
                    properties, "BindingDefinitionId", static (Variant v, out Uuid r) =>
                        v.TryGetValue(out r), ct).ConfigureAwait(false);
                if (key == Guid.Empty || !keys.Add(key))
                {
                    throw ConfigurationError("The remote Object has an empty or duplicate BindingDefinitionId.");
                }
            }
        }

        private async Task<NodeId> FindRemoteChildAsync(
            NodeId parent, string name, NodeId expectedType, CancellationToken ct)
        {
            var qualified = new QualifiedName(name, m_ns);
            NodeId found = NodeId.Null;
            ArrayOf<ReferenceDescription> children = await BrowseRemoteAsync(
                parent, ReferenceTypeIds.HasComponent, BrowseDirection.Forward, NodeClass.Object, ct)
                .ConfigureAwait(false);
            for (int i = 0; i < children.Count; i++)
            {
                if (children[i].BrowseName != qualified)
                {
                    continue;
                }
                if (!found.IsNull)
                {
                    throw ConfigurationError("The remote representation registry is ambiguous.");
                }
                found = LocalRemoteId(children[i].NodeId);
                if (found.IsNull ||
                    children[i].ReferenceTypeId != ReferenceTypeIds.HasComponent ||
                    !await m_session.NodeCache.IsTypeOfAsync(
                        LocalRemoteId(children[i].TypeDefinition), expectedType, ct).ConfigureAwait(false))
                {
                    throw Unresolved("A remote OpenUSD registry Object has the wrong reference or type.");
                }
            }
            return !found.IsNull ? found : throw Unresolved("The remote representation registry is unavailable.");
        }

        private async Task<Dictionary<string, NodeId>> RemotePropertiesAsync(NodeId parent, CancellationToken ct)
        {
            var properties = new Dictionary<string, NodeId>(StringComparer.Ordinal);
            ArrayOf<ReferenceDescription> children = await BrowseRemoteAsync(
                parent, ReferenceTypeIds.HasProperty, BrowseDirection.Forward, NodeClass.Variable, ct)
                .ConfigureAwait(false);
            for (int i = 0; i < children.Count; i++)
            {
                ReferenceDescription property = children[i];
                if (property.BrowseName.NamespaceIndex == m_ns &&
                    property.BrowseName.Name is string name &&
                    !properties.TryAdd(name, LocalRemoteId(property.NodeId)))
                {
                    throw ConfigurationError("An OpenUSD Property has more than one qualified occurrence.");
                }
            }
            return properties;
        }

        private async Task<T> ReadRemoteScalarAsync<T>(
            Dictionary<string, NodeId> properties, string name, ReadScalar<T> tryRead, CancellationToken ct,
            bool optional = false)
        {
            Variant value = await ReadRemotePropertyAsync(properties, name, ct).ConfigureAwait(false);
            if (value.IsNull && optional)
            {
                return default!;
            }
            return !value.IsNull && tryRead(value, out T result) ? result :
                throw ConfigurationError($"Remote {name} has no Good scalar of the required type.");
        }

        private async Task<Variant> ReadRemotePropertyAsync(
            Dictionary<string, NodeId> properties, string name, CancellationToken ct)
        {
            if (!properties.TryGetValue(name, out NodeId property))
            {
                return default;
            }
            m_remotePeer?.RequireCurrent();
            if (!property.IsNull)
            {
                DataValue result = await ReadAsync(property, ct).ConfigureAwait(false);
                m_remotePeer?.RequireCurrent();
                if (StatusCode.IsGood(result.StatusCode))
                {
                    return result.WrappedValue;
                }
            }
            throw ConfigurationError($"Remote {name} does not expose a Good value.");
        }

        private NodeId LocalRemoteId(ExpandedNodeId id)
        {
            return id.ServerIndex == 0 ? ExpandedNodeId.ToNodeId(id, m_session.NamespaceUris) : NodeId.Null;
        }

        private async Task<ArrayOf<ReferenceDescription>> BrowseRemoteAsync(
            NodeId node, NodeId reference, BrowseDirection direction, NodeClass classes, CancellationToken ct)
        {
            m_remotePeer?.RequireCurrent();
            (ArrayOf<ArrayOf<ReferenceDescription>> results, ArrayOf<ServiceResult> errors) =
                await m_session.ManagedBrowseAsync(null, null, [node], 0, direction, reference, true, (uint)classes, ct)
                    .ConfigureAwait(false);
            if (errors.Count != 1 || !ServiceResult.IsGood(errors[0]) || results.Count != 1)
            {
                throw Unresolved("OpenUSD remote selection did not receive a complete Browse result.");
            }
            m_remotePeer?.RequireCurrent();
            return results[0];
        }

        private static ServiceResultException ConfigurationError(string message)
        {
            return ServiceResultException.Create(StatusCodes.BadConfigurationError, message);
        }

        private static ServiceResultException Unresolved(string message)
        {
            return ServiceResultException.Create(StatusCodes.BadNoMatch, message);
        }

        private delegate bool ReadScalar<T>(Variant variant, out T result);

        private static bool ReadString(Variant value, out string? result)
        {
            return value.TryGetValue(out result);
        }

        private static bool ReadInt(Variant value, out int result)
        {
            return value.TryGetValue(out result);
        }

        private static bool ReadBool(Variant value, out bool result)
        {
            return value.TryGetValue(out result);
        }

        private static bool ReadNodeId(Variant value, out NodeId result)
        {
            return value.TryGetValue(out result);
        }

        /// <summary>
        /// Retains the exact stack Session and channel checked before component access.
        /// </summary>
        private sealed class RemotePeer(
            ISession session, ITransportChannel channel, NodeId sessionId, byte[] thumbprint, string expectedUri)
        {
            public bool IsCurrent => session.Connected &&
                session.SessionId == sessionId &&
                ReferenceEquals(session.TransportChannel, channel) &&
                channel.ChannelThumbprint.AsSpan().SequenceEqual(thumbprint);

            public static RemotePeer Admit(ISession session, string expectedUri)
            {
                if (session is not (Session or ManagedSession) || !session.Connected || session.SessionId.IsNull)
                {
                    throw Unresolved("Remote selection requires a connected stack Session.");
                }
                NodeId sessionId = session.SessionId;
                ITransportChannel channel = session.TransportChannel;
                EndpointDescription endpoint = channel.EndpointDescription;
                byte[] thumbprint = [.. channel.ChannelThumbprint];
                if (thumbprint.Length == 0 ||
                    endpoint.TransportProfileUri is not (Profiles.UaTcpTransport or Profiles.UaWssTransport) ||
                    endpoint.SecurityMode is not (MessageSecurityMode.Sign or MessageSecurityMode.SignAndEncrypt) ||
                    endpoint.SecurityPolicyUri is null or SecurityPolicies.None ||
                    !string.Equals(endpoint.Server?.ApplicationUri, expectedUri, StringComparison.Ordinal) ||
                    !string.Equals(session.ConfiguredEndpoint.Description.Server?.ApplicationUri,
                        expectedUri, StringComparison.Ordinal) ||
                    channel.ServerChannelCertificate is not { Length: > 0 } certificate)
                {
                    throw Unresolved("The authenticated remote channel does not identify the specified Server.");
                }
                using var peerCertificate = Certificate.FromRawData(certificate);
                if (!X509Utils.CompareApplicationUriWithCertificate(peerCertificate, expectedUri))
                {
                    throw Unresolved("The authenticated remote certificate does not identify the specified Server.");
                }
                var peer = new RemotePeer(session, channel, sessionId, thumbprint, expectedUri);
                peer.RequireCurrent();
                return peer;
            }

            public RemotePeer Readmit(ArrayOf<string> namespaces)
            {
                RemotePeer replacement = Admit(session, expectedUri);
                // The existing monitored NodeIds still use the indexes resolved during selection.
                if (!session.NamespaceUris.ToArrayOf().Span.StartsWith(namespaces.Span))
                {
                    throw Unresolved("Remote namespace indexes changed after component selection.");
                }
                replacement.RequireCurrent();
                return replacement;
            }

            public void RequireSource(ISession? source)
            {
                // A ManagedSession can replace its inner Session while old callbacks are still queued.
                if (source == null ||
                    source.Reconnecting ||
                    source.SessionId != sessionId ||
                    !ReferenceEquals(source.TransportChannel, channel))
                {
                    throw Unresolved("The notification does not belong to the admitted remote Session.");
                }
            }

            public void RequireCurrent()
            {
                if (!IsCurrent)
                {
                    throw Unresolved("The authenticated remote Session or channel changed during selection.");
                }
            }
        }
    }
}
