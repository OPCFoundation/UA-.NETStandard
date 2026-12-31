// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Server;
using Opc.Ua.XRegistry.Server;

namespace Opc.Ua.XRegistry.Tests
{
    /// <summary>
    /// A native Registration owner with explicitly seeded, test-only federation admission.
    /// </summary>
    internal sealed class FederationAdmissionTestRegistry : RegistrationTestOwner
    {
        /// <summary>
        /// Hosts a named local Group and one verified-empty admission collection.
        /// </summary>
        public FederationAdmissionTestRegistry(
            INodeProviderContext context, ApplicationConfiguration configuration, string groupId,
            Func<FederationAdmissionTestRegistry, CancellationToken, ValueTask>? onReady = null)
            : this(context, configuration, groupId, onReady, new Journal(), initializeStore: true, durable: false)
        {
        }

        /// <summary>
        /// Hosts durable Groups over a caller-owned journal that outlives this server incarnation. A new
        /// journal is initialized with retained Group collection evidence and the named Group is durably
        /// admitted through the owner. A reopened journal keeps its selected durable checkpoint and the owner
        /// restores every selected Group record; the configured name is not used and no Group is created.
        /// </summary>
        public FederationAdmissionTestRegistry(
            INodeProviderContext context, ApplicationConfiguration configuration, string groupId,
            FileXRegistryStateStore store, bool initializeStore, bool grantGroupRestore = true,
            Func<FederationAdmissionTestRegistry, CancellationToken, ValueTask>? onReady = null)
            : this(context, configuration, groupId, onReady, new Journal(store), initializeStore, durable: true,
                grantGroupRestore)
        {
        }

        /// <summary>
        /// Gets the outcome of restoring each selected Group record from a reopened journal.
        /// </summary>
        public List<XRegistryGroupAdmissionResult> GroupRestores { get; } = [];

        /// <summary>
        /// Opens the fixture journal in <paramref name="directory"/>; the caller owns and disposes it.
        /// </summary>
        public static FileXRegistryStateStore OpenJournal(string directory)
        {
            string payloads = Path.Combine(directory, "payloads");
            Directory.CreateDirectory(payloads);
            return new FileXRegistryStateStore(XRegistryEntityKey.CreateRegistry(kRegistryId),
                Path.Combine(directory, "state.log"), payloads,
                static checkpoint => XRegistryProxyBindingCodec.Decode(s_registry, checkpoint.Manifest));
        }

        private FederationAdmissionTestRegistry(
            INodeProviderContext context, ApplicationConfiguration configuration, string groupId,
            Func<FederationAdmissionTestRegistry, CancellationToken, ValueTask>? onReady, Journal journal,
            bool initializeStore, bool durable, bool grantGroupRestore = true)
            : this(context, configuration, new AdmissionPolicy(grantGroupRestore), journal)
        {
            m_groupId = groupId;
            m_onReady = onReady;
            m_initializeStore = initializeStore;
            m_durable = durable;
        }

        private FederationAdmissionTestRegistry(
            INodeProviderContext context, ApplicationConfiguration configuration, AdmissionPolicy policy,
            Journal journal)
            : base(context, configuration, new XRegistryServerOptions
            {
                StateStore = journal.Store,
                FederationAdmissionPolicy = policy,
                GroupAdmissionPolicy = policy
            })
        {
            m_journal = journal;
            m_groupId = string.Empty;
        }

        /// <summary>
        /// Finds the actual published logical Proxy beneath the owned Resource collection.
        /// </summary>
        public ResourceState? FindProxy(string resourceId)
        {
            var children = new List<BaseInstanceState>();
            m_resources?.GetChildren(SystemContext, children);
            return children.Find(node => node is ResourceState && node.BrowseName.Name == resourceId) as
                ResourceState;
        }

        /// <inheritdoc/>
        protected override void DefineAddressSpace(AddressSpaceDefinitionBuilder definition)
        {
            base.DefineAddressSpace(definition);
            definition.OnActivated((_, ct) => InitializeAsync(ct));
        }

        /// <inheritdoc/>
        protected override void Dispose(bool disposing)
        {
            try
            {
                base.Dispose(disposing);
            }
            finally
            {
                if (disposing)
                {
                    m_journal.Dispose();
                }
            }
        }

        private async ValueTask InitializeAsync(CancellationToken ct)
        {
            if (m_durable)
            {
                await InitializeDurableAsync(ct).ConfigureAwait(false);
            }
            else
            {
                await InitializeCreatedAsync(ct).ConfigureAwait(false);
            }
            if (m_onReady is not null)
            {
                await m_onReady(this, ct).ConfigureAwait(false);
            }
        }

        private async ValueTask InitializeDurableAsync(CancellationToken ct)
        {
            if (m_initializeStore)
            {
                await m_journal.Store.InitializeAsync(new XRegistryStateCheckpoint(
                    new XRegistryStateRevision(s_registry, 1, Guid.NewGuid()),
                    XRegistryProxyBindingCodec.Encode(s_registry, [], []), [],
                    [new XRegistryCollectionAssignments(XRegistryCollectionKey.ForGroups(s_registry, "groups"), [])]),
                    ct).ConfigureAwait(false);
                XRegistryGroupAdmissionResult admitted = await AdmitRegistryGroupAsync(m_groupId, ct)
                    .ConfigureAwait(false);
                Assert.That(admitted.Status, Is.EqualTo(XRegistryProxyAdmissionStatus.Admitted));
                m_resources = ResourcesOf((GroupState)Find(admitted.NodeId)!);
                return;
            }
            ArrayOf<XRegistryGroupBinding> records = await ReadRegistryGroupBindingsAsync(ct).ConfigureAwait(false);
            for (int index = 0; index < records.Count; index++)
            {
                XRegistryGroupBinding record = records[index];
                XRegistryGroupAdmissionResult restored = await RestoreRegistryGroupAsync(record, ct)
                    .ConfigureAwait(false);
                GroupRestores.Add(restored);
                if (restored.Status == XRegistryProxyAdmissionStatus.Admitted)
                {
                    m_resources = ResourcesOf((GroupState)Find(restored.NodeId)!);
                }
            }
        }

        private ResourceCollectionState ResourcesOf(GroupState group)
        {
            var children = new List<BaseInstanceState>();
            group.GetChildren(SystemContext, children);
            var resources = (ResourceCollectionState)children.Find(static child => child is ResourceCollectionState)!;
            Assert.That(resources, Is.Not.Null);
            return resources;
        }

        private async ValueTask InitializeCreatedAsync(CancellationToken ct)
        {
            ushort ns = (ushort)SystemContext.NamespaceUris.GetIndex(XRegistryWellKnown.XRegistryNamespaceUri);
            var rootId = new NodeId(XRegistryWellKnown.RegistryObject, ns);
            var root = (RegistryState)Find(rootId)!;
            CreateGroupMethodStateResult created = await root.CreateGroup!.OnCall!(
                new NodeCallbackContext(SystemContext, ct), root.CreateGroup, rootId, m_groupId).ConfigureAwait(false);
            Assert.That(created.ServiceResult, Is.EqualTo(ServiceResult.Good));
            var group = (GroupState)Find(created.GroupNodeId)!;
            var children = new List<BaseInstanceState>();
            group.GetChildren(SystemContext, children);
            m_resources = (ResourceCollectionState)children.Find(static child => child is ResourceCollectionState)!;
            Assert.That(m_resources, Is.Not.Null);
            var registry = XRegistryEntityKey.CreateRegistry(kRegistryId);
            var groupKey = XRegistryEntityKey.CreateGroup(XRegistryCollectionKey.ForGroups(registry, "groups"),
                m_groupId);
            var collection = XRegistryCollectionKey.ForResources(groupKey, "resources");
            if (m_initializeStore)
            {
                await m_journal.Store.InitializeAsync(new XRegistryStateCheckpoint(
                    new XRegistryStateRevision(registry, 1, Guid.NewGuid()),
                    XRegistryProxyBindingCodec.Encode(registry, []), [],
                    [new XRegistryCollectionAssignments(collection, [])]), ct).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Test-only grants for Proxy and Group attempts over one format 2 manifest that keeps both record kinds.
        /// </summary>
        private sealed class AdmissionPolicy(bool grantGroupRestore) :
            IXRegistryFederationAdmissionPolicy, IXRegistryGroupAdmissionPolicy
        {
            public ValueTask<string?> AuthorizeAsync(
                XRegistryStateRevision revision, XRegistryProxyAdmission admission, CancellationToken ct = default)
            {
                return new("fixture-federation");
            }

            public string GetSourceAuthorityKey(XRegistryProxyAdmission admission)
            {
                return admission.Request.Target.ResourceXid;
            }

            public ByteString ComposeManifest(XRegistryStateCheckpoint current, XRegistryProxyBinding binding)
            {
                return XRegistryProxyBindingCodec.Encode(
                                s_registry, ReadGroupBindings(current),
                                XRegistryProxyBindingCodec.With(ReadProxyBindings(current), binding));
            }

            public ArrayOf<XRegistryProxyBinding> ReadProxyBindings(XRegistryStateCheckpoint checkpoint)
            {
                return XRegistryProxyBindingCodec.Decode(s_registry, checkpoint.Manifest);
            }

            public ValueTask<string?> AuthorizeAsync(
                XRegistryStateRevision revision, XRegistryGroupAdmission admission, CancellationToken ct = default)
            {
                return new(!admission.IsRestoration || grantGroupRestore ? "fixture-groups" : null);
            }

            public string GetSourceAuthorityKey(XRegistryGroupAdmission admission)
            {
                return "fixture-group:" + admission.Group.Identifier;
            }

            public ByteString ComposeManifest(XRegistryStateCheckpoint current, XRegistryGroupBinding binding)
            {
                return XRegistryProxyBindingCodec.Encode(
                                s_registry, XRegistryProxyBindingCodec.WithGroup(ReadGroupBindings(current), binding),
                                ReadProxyBindings(current));
            }

            public ArrayOf<XRegistryGroupBinding> ReadGroupBindings(XRegistryStateCheckpoint checkpoint)
            {
                return XRegistryProxyBindingCodec.DecodeGroups(s_registry, checkpoint.Manifest);
            }
        }

        private sealed class Journal : IDisposable
        {
            public Journal()
            {
                m_path =
                    Path.Combine(TestContext.CurrentContext.WorkDirectory, "proxy-" + Guid.NewGuid().ToString("N"));
                string payloads = Path.Combine(m_path, "payloads");
                Directory.CreateDirectory(payloads);
                Store = new FileXRegistryStateStore(XRegistryEntityKey.CreateRegistry(kRegistryId),
                    Path.Combine(m_path, "state.log"), payloads,
                    static checkpoint => XRegistryProxyBindingCodec.Decode(s_registry, checkpoint.Manifest));
            }

            public Journal(FileXRegistryStateStore store)
            {
                Store = store;
                m_path = null;
            }

            public FileXRegistryStateStore Store { get; }

            public void Dispose()
            {
                if (m_path is null)
                {
                    return;
                }
                Store.Dispose();
                if (Directory.Exists(m_path))
                {
                    Directory.Delete(m_path, recursive: true);
                }
            }

            private readonly string? m_path;
        }

        private const string kRegistryId = "urn:opcfoundation:xregistry";
        private static readonly XRegistryEntityKey s_registry = XRegistryEntityKey.CreateRegistry(kRegistryId);
        private readonly string m_groupId;
        private readonly Journal m_journal;
        private readonly Func<FederationAdmissionTestRegistry, CancellationToken, ValueTask>? m_onReady;
        private readonly bool m_initializeStore;
        private readonly bool m_durable;
        private ResourceCollectionState? m_resources;
    }
}
