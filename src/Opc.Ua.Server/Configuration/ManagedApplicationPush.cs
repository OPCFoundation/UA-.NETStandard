// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The managed-application part of the push surface: attaches the push engine to an
    /// <c>ApplicationConfiguration</c> instance (OPC 10000-12 §7.10.4), keeps each typed call
    /// inside its <see cref="ApplicationConfigurationPushBinding"/> lifetime, and applies
    /// committed effects to the application's registry and runtime through its
    /// <see cref="IApplicationConfigurationPushTarget"/> instead of the hosting server.
    /// </summary>
    internal sealed class ManagedApplicationPush
    {
        /// <summary>
        /// Creates the managed-application part of <paramref name="engine"/>.
        /// </summary>
        public ManagedApplicationPush(
            ServerPushConfiguration engine,
            IApplicationConfigurationPushTarget target)
        {
            m_engine = engine ?? throw new ArgumentNullException(nameof(engine));
            Target = target ?? throw new ArgumentNullException(nameof(target));
            m_operations = engine.Options.PushAuthorization as IApplicationConfigurationPushOperations;
        }

        /// <summary>The application-specific effects provider.</summary>
        internal IApplicationConfigurationPushTarget Target { get; }

        /// <summary>The optional deployment admission shared by calls, registry reload and runtime effects.</summary>
        internal IApplicationConfigurationPushOperations? Operations => m_operations;

        /// <summary>Whether any attachment can currently serve calls.</summary>
        internal bool IsServing =>
            Array.Exists(Volatile.Read(ref m_attachments), static attachment => attachment.IsServing);

        /// <summary>
        /// Attaches the push engine to a configuration tree, reusing the previous attachment's
        /// certificate-group ids when the tree is a staged successor.
        /// </summary>
        internal ApplicationPushAttachment Attach(
            ServerSystemContext context,
            ApplicationConfigurationState node,
            ApplicationConfigurationPushBinding binding,
            AsyncCustomNodeManager permissionOwner,
            ApplicationPushAttachment? previous = null)
        {
            PrepareApplicationPushNodes(context, node);
            List<(ServerCertificateGroup Group, CertificateGroupState Node)> groups =
                GetApplicationCertificateGroupNodes(context, node);
            foreach ((ServerCertificateGroup group, CertificateGroupState groupNode) in groups)
            {
                if (previous == null)
                {
                    group.NodeId = groupNode.NodeId;
                    group.TrustListId = groupNode.TrustList!.NodeId;
                }
                else if (group.NodeId != groupNode.NodeId || group.TrustListId != groupNode.TrustList!.NodeId)
                {
                    throw new ServiceResultException(StatusCodes.BadConfigurationError);
                }
            }

            var attachment = new ApplicationPushAttachment(this, m_engine, context, node, groups, binding);
            try
            {
                m_engine.ConfigurePushMethodNodes(node);
                m_engine.ConfigureOptionalServerConfigurationSurface(node);
                attachment.File = m_engine.ConfigureConfigurationFile(context, node, previous?.Node.ConfigurationFile);
                if (previous == null)
                {
                    m_engine.ValidateSecurityAdminPermissionDefaults(context, node);
                }
                ServerPushConfiguration.RegisterSecurityAdminCallPermissions(context, node, permissionOwner);
                WrapPushCalls(node, binding);
                foreach ((ServerCertificateGroup group, CertificateGroupState groupNode) in groups)
                {
                    m_engine.ConfigurePushTrustList(context, group, groupNode);
                    WrapTrustListCalls(groupNode.TrustList!, binding);
                }
                if (node.ConfigurationFile != null)
                {
                    WrapConfigurationFileCalls(node.ConfigurationFile, binding);
                }
                attachment.RefreshDiagnostics();
                lock (m_attachmentLock)
                {
                    Volatile.Write(ref m_attachments, [.. m_attachments, attachment]);
                }
                return attachment;
            }
            catch
            {
                attachment.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Refreshes the TransactionDiagnostics of every serving attachment.
        /// </summary>
        internal void UpdateDiagnostics(ISystemContext context)
        {
            foreach (ApplicationPushAttachment attachment in Volatile.Read(ref m_attachments))
            {
                if (attachment.IsServing)
                {
                    m_engine.UpdateTransactionDiagnostics(context, attachment.Node.TransactionDiagnostics);
                }
            }
        }

        /// <summary>
        /// Removes a disposed attachment.
        /// </summary>
        internal void Detach(ApplicationPushAttachment attachment)
        {
            lock (m_attachmentLock)
            {
                Volatile.Write(ref m_attachments,
                    m_attachments.Where(existing => existing != attachment).ToArray());
            }
        }

        /// <summary>
        /// Materializes the managed application's push surface without consulting its providers.
        /// </summary>
        private void PrepareApplicationPushNodes(ServerSystemContext context, ApplicationConfigurationState node)
        {
            node.AddGetCertificates(context)
                .AddCreateSelfSignedCertificate(context)
                .AddDeleteCertificate(context)
                .AddCancelChanges(context)
                .AddSupportsTransactions(context)
                .AddTransactionDiagnostics(context)
                .AddApplicationUri(context)
                .AddProductUri(context)
                .AddApplicationType(context)
                .AddApplicationNames(context);
            if (m_engine.Options.ConfigurationFileProvider != null)
            {
                node.AddConfigurationFile(context);
            }
            else
            {
                node.ConfigurationFile = null;
            }
        }

        /// <summary>
        /// Resolves group nodes in the supplied tree without changing the engine's group descriptors.
        /// </summary>
        private List<(ServerCertificateGroup Group, CertificateGroupState Node)> GetApplicationCertificateGroupNodes(
            ServerSystemContext context, ApplicationConfigurationState node)
        {
            CertificateGroupFolderState groups = node.CertificateGroups ??
                throw new ArgumentException("The application has no certificate-groups folder.", nameof(node));
            var groupIds = new HashSet<NodeId>();
            IReadOnlyList<ServerCertificateGroup> certificateGroups = m_engine.CertificateGroups;
            var groupNodes = new List<(ServerCertificateGroup, CertificateGroupState)>(certificateGroups.Count);
            foreach (ServerCertificateGroup group in certificateGroups)
            {
                CertificateGroupState? groupNode;
                if (group.BrowseName == BrowseNames.DefaultHttpsGroup)
                {
                    groups.AddDefaultHttpsGroup(context);
                    groupNode = groups.DefaultHttpsGroup;
                }
                else if (group.BrowseName == BrowseNames.DefaultUserTokenGroup)
                {
                    groups.AddDefaultUserTokenGroup(context);
                    groupNode = groups.DefaultUserTokenGroup;
                }
                else
                {
                    groupNode = groups.DefaultApplicationGroup;
                }
                if (groupNode?.TrustList == null ||
                    groupNode.NodeId.IsNull ||
                    groupNode.NodeId.NamespaceIndex == 0 ||
                    !groupIds.Add(groupNode.NodeId) ||
                    groupNode.TrustList.NodeId.NamespaceIndex == 0)
                {
                    throw new ArgumentException("Application certificate groups require distinct own-namespace ids.",
                        nameof(node));
                }
                groupNodes.Add((group, groupNode));
            }
            return groupNodes;
        }

        /// <summary>
        /// Admits all application file operations through the same deployment, registrar and software policy.
        /// </summary>
        private void WrapConfigurationFileCalls(
            ApplicationConfigurationFileState node,
            ApplicationConfigurationPushBinding binding)
        {
            OpenMethodStateMethodCallHandler open = node.Open!.OnCall!;
            node.Open.OnCall = (c, m, o, mode) =>
                RunAsync(c.SystemContext, () => open(c, m, o, mode), c.CancellationToken);
            ReadMethodStateMethodCallHandler read = node.Read!.OnCall!;
            node.Read.OnCall = (c, m, o, handle, length) =>
                RunAsync(c.SystemContext, () => read(c, m, o, handle, length), c.CancellationToken);
            WriteMethodStateMethodCallHandler write = node.Write!.OnCall!;
            node.Write.OnCall = (c, m, o, handle, data) =>
                RunAsync(c.SystemContext, () => write(c, m, o, handle, data), c.CancellationToken);
            CloseMethodStateMethodCallHandler close = node.Close!.OnCall!;
            node.Close.OnCall = (c, m, o, handle) =>
                RunAsync(c.SystemContext, () => close(c, m, o, handle), c.CancellationToken);
            GetPositionMethodStateMethodCallHandler getPosition = node.GetPosition!.OnCall!;
            node.GetPosition.OnCall = (c, m, o, handle) =>
                RunAsync(c.SystemContext, () => getPosition(c, m, o, handle), c.CancellationToken);
            SetPositionMethodStateMethodCallHandler setPosition = node.SetPosition!.OnCall!;
            node.SetPosition.OnCall = (c, m, o, handle, position) =>
                RunAsync(c.SystemContext, () => setPosition(c, m, o, handle, position), c.CancellationToken);
            ConfigurationFileCloseAndUpdateMethodStateMethodCallHandler update = node.CloseAndUpdate!.OnCall!;
            node.CloseAndUpdate.OnCall = (c, m, o, handle, version, targets, revert, restart) =>
                RunAsync(c.SystemContext, () => update(c, m, o, handle, version, targets, revert, restart), c.CancellationToken);
            ConfigurationFileConfirmUpdateMethodStateMethodCallHandler confirm = node.ConfirmUpdate!.OnCall!;
            node.ConfirmUpdate.OnCall = (c, m, o, id) =>
                RunAsync(c.SystemContext, () => confirm(c, m, o, id), c.CancellationToken);

            ValueTask<T> RunAsync<T>(ISystemContext context, Func<ValueTask<T>> action, CancellationToken ct)
            {
                return binding.RunAsync(async () =>
                {
                    await m_engine.AuthorizePushMutationAsync(context, false, ct).ConfigureAwait(false);
                    return await action().ConfigureAwait(false);
                }, ct);
            }
        }

        /// <summary>
        /// Retains the engine until each typed push call has completed, including authorization and store access.
        /// </summary>
        private void WrapPushCalls(
            ApplicationConfigurationState node,
            ApplicationConfigurationPushBinding binding)
        {
            UpdateCertificateMethodStateMethodCallHandler update = node.UpdateCertificate!.OnCall!;
            node.UpdateCertificate.OnCall = (c, m, o, g, t, cert, issuers, format, key) =>
                binding.RunAsync(() => update(c, m, o, g, t, cert, issuers, format, key), c.CancellationToken);
            CreateSigningRequestMethodStateMethodCallHandler request = node.CreateSigningRequest!.OnCall!;
            node.CreateSigningRequest.OnCall = (c, m, o, g, t, subject, regenerate, nonce) =>
                binding.RunAsync(() => request(c, m, o, g, t, subject, regenerate, nonce), c.CancellationToken);
            CreateSelfSignedCertificateMethodStateMethodCallHandler create = node.CreateSelfSignedCertificate!.OnCall!;
            node.CreateSelfSignedCertificate.OnCall =
                (c, m, o, g, t, subject, dns, ips, lifetime, keySize) =>
                    binding.RunAsync(() =>
                        create(c, m, o, g, t, subject, dns, ips, lifetime, keySize), c.CancellationToken);
            DeleteCertificateMethodStateMethodCallHandler delete = node.DeleteCertificate!.OnCall!;
            node.DeleteCertificate.OnCall = (c, m, o, g, t) =>
                binding.RunAsync(() => delete(c, m, o, g, t), c.CancellationToken);
            MethodCallHandler apply = node.ApplyChanges!.OnCall!;
            node.ApplyChanges.OnCall = (c, call) =>
                binding.RunAsync(() => apply(c, call), c.CancellationToken);
            MethodCallHandler cancel = node.CancelChanges!.OnCall!;
            node.CancelChanges.OnCall = (c, call) =>
                binding.RunAsync(() => cancel(c, call), c.CancellationToken);
            node.GetCertificates!.OnCall = (c, m, o, g) =>
                binding.RunAsync(() => GetApplicationCertificatesAsync(c, m, o, g), c.CancellationToken);
            node.GetRejectedList!.OnCall = (c, _, _) =>
                binding.RunAsync(() => GetApplicationRejectedListAsync(c.SystemContext, c.CancellationToken), c.CancellationToken);
        }

        /// <summary>
        /// Keeps trust-list reads, writes and closes inside the binding's asynchronous lifetime.
        /// </summary>
        private static void WrapTrustListCalls(TrustListState node, ApplicationConfigurationPushBinding binding)
        {
            OpenMethodStateMethodCallHandler open = node.Open!.OnCall!;
            node.Open.OnCall = (c, m, o, mode) =>
                binding.RunAsync(() => open(c, m, o, mode), c.CancellationToken);
            OpenWithMasksMethodStateMethodCallHandler masks = node.OpenWithMasks!.OnCall!;
            node.OpenWithMasks.OnCall = (c, m, o, mask) =>
                binding.RunAsync(() => masks(c, m, o, mask), c.CancellationToken);
            ReadMethodStateMethodCallHandler read = node.Read!.OnCall!;
            node.Read.OnCall = (c, m, o, handle, length) =>
                binding.RunAsync(() => read(c, m, o, handle, length), c.CancellationToken);
            WriteMethodStateMethodCallHandler write = node.Write!.OnCall!;
            node.Write.OnCall = (c, m, o, handle, data) =>
                binding.RunAsync(() => write(c, m, o, handle, data), c.CancellationToken);
            CloseMethodStateMethodCallHandler close = node.Close!.OnCall!;
            node.Close.OnCall = (c, m, o, handle) =>
                binding.RunAsync(() => close(c, m, o, handle), c.CancellationToken);
            CloseAndUpdateMethodStateMethodCallHandler update = node.CloseAndUpdate!.OnCall!;
            node.CloseAndUpdate.OnCall = (c, m, o, handle) =>
                binding.RunAsync(() => update(c, m, o, handle), c.CancellationToken);
            AddCertificateMethodStateMethodCallHandler add = node.AddCertificate!.OnCall!;
            node.AddCertificate.OnCall = (c, m, o, certificate, trusted) =>
                binding.RunAsync(() => add(c, m, o, certificate, trusted), c.CancellationToken);
            RemoveCertificateMethodStateMethodCallHandler remove = node.RemoveCertificate!.OnCall!;
            node.RemoveCertificate.OnCall = (c, m, o, thumbprint, trusted) =>
                binding.RunAsync(() => remove(c, m, o, thumbprint, trusted), c.CancellationToken);
        }

        /// <summary>
        /// Authorizes certificate reads against the device and software gate before selecting occupied slots.
        /// </summary>
        private async ValueTask<GetCertificatesMethodStateResult> GetApplicationCertificatesAsync(
            NodeCallbackContext callContext,
            MethodState method,
            NodeId objectId,
            NodeId groupId)
        {
            ISystemContext context = callContext.SystemContext;
            CancellationToken cancellationToken = callContext.CancellationToken;
            await m_engine.AuthorizePushMutationAsync(context, false, cancellationToken).ConfigureAwait(false);
            ArrayOf<NodeId> types = [];
            ArrayOf<ByteString> certificates = [];
            ServiceResult result = m_engine.CertificatePush.GetCertificates(
                context, method, objectId, groupId, ref types, ref certificates);
            return new GetCertificatesMethodStateResult
            {
                ServiceResult = result,
                CertificateTypeIds = types,
                Certificates = certificates
            };
        }

        /// <summary>
        /// Reads the target rejected store asynchronously, without the legacy synchronous compatibility shim.
        /// </summary>
        private async ValueTask<GetRejectedListMethodStateResult> GetApplicationRejectedListAsync(
            ISystemContext context,
            CancellationToken cancellationToken)
        {
            await m_engine.AuthorizePushMutationAsync(context, false, cancellationToken).ConfigureAwait(false);
            var certificates = new List<ByteString>();
            if (m_engine.RejectedStore != null)
            {
                using CertificateCollection rejected = await m_engine.CertificatePush.GetRejectedStore()
                    .EnumerateAsync(cancellationToken)
                    .ConfigureAwait(false);
                foreach (Certificate certificate in rejected)
                {
                    certificates.Add(certificate.RawData.ToByteString());
                }
            }
            return new GetRejectedListMethodStateResult
            {
                ServiceResult = ServiceResult.Good,
                Certificates = certificates.ToArrayOf()
            };
        }

        /// <summary>
        /// Applies committed effects only to the managed application's registry and runtime.
        /// Deployment admission covers registry reload as well as channel and listener effects.
        /// </summary>
        internal ValueTask ApplyChangesAsync(
            List<PendingCertificateRotation> rotations,
            ArrayOf<NodeId> certificateGroups,
            List<TrustListChangeEffect> trustListEffects)
        {
            return m_operations == null
                ? ApplyEffectsAsync()
                : m_operations.ExecuteAsync(ApplyEffectsAsync);

            async ValueTask ApplyEffectsAsync()
            {
                ApplicationConfiguration configuration = m_engine.Configuration;
                if (certificateGroups.Count > 0)
                {
                    await configuration.CertificateManager!.UpdateAsync(
                        configuration.SecurityConfiguration,
                        configuration.ApplicationUri,
                        CancellationToken.None).ConfigureAwait(false);
                    var previousCertificates = new List<ApplicationCertificateRotation>();
                    foreach (PendingCertificateRotation rotation in rotations)
                    {
                        if (rotation.OldCertificate != null)
                        {
                            previousCertificates.Add(new ApplicationCertificateRotation(
                                rotation.CertificateType, rotation.OldCertificate.RawData.ToByteString()));
                        }
                    }
                    await Target.ApplyCertificateChangesAsync(
                        certificateGroups, previousCertificates.ToArrayOf(), CancellationToken.None)
                        .ConfigureAwait(false);
                }
                if (trustListEffects.Count > 0)
                {
                    m_engine.TrustMaterial.NotifyTrustMaterialChanged(trustListEffects);
                    await Target.ApplyTrustListChangesAsync(
                        trustListEffects.ToArrayOf(), CancellationToken.None).ConfigureAwait(false);
                }
                m_engine.ApplyChanges.ReevaluateCertificateAlarms();
            }
        }

        /// <summary>
        /// Applies externally observed trust changes within the same deployment admission as method effects.
        /// </summary>
        internal ValueTask ApplyTrustChangesAsync(
            ArrayOf<TrustListChangeEffect> effects,
            CancellationToken cancellationToken)
        {
            return m_operations == null
                ? Target.ApplyTrustListChangesAsync(effects, cancellationToken)
                : m_operations.ExecuteAsync(
                    () => Target.ApplyTrustListChangesAsync(effects, cancellationToken),
                    cancellationToken);
        }

        private readonly ServerPushConfiguration m_engine;
        private readonly IApplicationConfigurationPushOperations? m_operations;
        private readonly Lock m_attachmentLock = new();
        private ApplicationPushAttachment[] m_attachments = [];
    }

    /// <summary>
    /// A node manager without namespaces or nodes that only owns the SecurityAdmin call grants
    /// of a managed application's push nodes when no hosting node manager is supplied. Disposing
    /// it retires the grants.
    /// </summary>
    internal sealed class PushPermissionOwner(INodeProviderContext server, ApplicationConfiguration configuration)
        : AsyncCustomNodeManager(server, configuration);

    /// <summary>
    /// Owns the nodes and handles of one attachment to the managed application's push engine.
    /// </summary>
    internal sealed class ApplicationPushAttachment(
        ManagedApplicationPush owner,
        ServerPushConfiguration engine,
        ServerSystemContext context,
        ApplicationConfigurationState node,
        List<(ServerCertificateGroup Group, CertificateGroupState Node)> groups,
        ApplicationConfigurationPushBinding binding) : IDisposable
    {
        internal ApplicationConfigurationState Node { get; } = node;

        internal ServerSystemContext Context { get; } = context;

        internal ApplicationConfigurationFile? File { get; set; }

        internal bool IsServing => binding.IsServing;

        internal bool HasOutstandingWork =>
            engine.Coordinator.IsTransactionActive ||
            engine.Coordinator.HasOpenTrustListWriter ||
            File?.HasOutstandingAttachmentWork == true ||
            groups.Any(pair => pair.Node.TrustList?.Handle is TrustList { HasOpenHandles: true });

        internal void RefreshFrom(ApplicationPushAttachment previous)
        {
            if (Node.ConfigurationFile is { } file && previous.Node.ConfigurationFile is { } oldFile)
            {
                file.CurrentVersion!.Value = oldFile.CurrentVersion!.Value;
                file.LastUpdateTime!.Value = oldFile.LastUpdateTime!.Value;
            }
            RefreshDiagnostics();
        }

        internal void RefreshDiagnostics()
        {
            engine.UpdateTransactionDiagnostics(Context, Node.TransactionDiagnostics);
            Node.ClearChangeMasks(Context, true);
        }

        internal void SessionClosing(NodeId sessionId)
        {
            engine.Coordinator.CancelForSessionClose(sessionId);
            owner.UpdateDiagnostics(Context);
            foreach ((_, CertificateGroupState group) in groups)
            {
                (group.TrustList?.Handle as TrustList)?.NotifySessionClosing(sessionId);
            }
            File?.NotifySessionClosing(sessionId);
        }

        public void Dispose()
        {
            owner.Detach(this);
            foreach ((_, CertificateGroupState group) in groups)
            {
                (group.TrustList?.Handle as TrustList)?.Dispose();
            }
            File?.Dispose();
        }
    }
}
