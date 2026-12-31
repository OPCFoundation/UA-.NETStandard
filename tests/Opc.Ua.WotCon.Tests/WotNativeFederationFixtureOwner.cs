// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Server;
using Opc.Ua.XRegistry;
using Opc.Ua.XRegistry.Server;

namespace Opc.Ua.WotCon.Tests
{
    /// <summary>
    /// Hosts one native Proxy under a Registry with a fixture-scoped durable admission policy.
    /// </summary>
    internal sealed class WotNativeFederationFixtureOwner : XRegistryRegistrationNodeManager
    {
        /// <summary>
        /// Binds the explicit test model and native state store before mounting the Registry.
        /// </summary>
        public WotNativeFederationFixtureOwner(
            INodeProviderContext context, ApplicationConfiguration configuration,
            XRegistryServerOptions federation, string directory)
            : this(context, configuration, federation, new Journal(federation, directory))
        {
        }

        private WotNativeFederationFixtureOwner(
            INodeProviderContext context, ApplicationConfiguration configuration,
            XRegistryServerOptions federation, Journal journal)
            : base(context, configuration, new XRegistryServerOptions
            {
                RegistryNamespaceUri = federation.RegistryNamespaceUri,
                RegistryId = kRegistryId,
                RegistrationModel = new XRegistryRegistrationModel(
                    new ExpandedNodeId(kRegistryType, federation.RegistryNamespaceUri),
                    new ExpandedNodeId(kGroupType, federation.RegistryNamespaceUri),
                    new ExpandedNodeId(kResourceType, federation.RegistryNamespaceUri),
                    new ExpandedNodeId(kVersionsType, federation.RegistryNamespaceUri)),
                StateStore = journal.Store,
                FederationAdmissionPolicy = journal.Policy
            })
        {
            m_options = federation;
            m_journal = journal;
        }

        /// <summary>
        /// Finds the actual admitted Proxy in the owning Resource collection.
        /// </summary>
        public ResourceState FindProxy()
        {
            return FindOwnedProxy() ??
                throw new InvalidOperationException("The owning native Resource collection has no admitted Proxy.");
        }

        /// <summary>
        /// Confirms refused startup left no durable binding or published Proxy in the local owner.
        /// </summary>
        public async ValueTask AssertUnpublishedAsync(CancellationToken ct)
        {
            Assert.That(await ReadFederationProxyBindingsAsync(ct).ConfigureAwait(false), Is.Empty);
            Assert.That(FindOwnedProxy(), Is.Null);
        }

        /// <summary>
        /// Authorizes one explicit relocation locator in this test, without changing its pinned source identity.
        /// </summary>
        public void AllowRelocation(string endpoint)
        {
            m_journal.Policy.AllowRelocation(endpoint);
        }

        /// <inheritdoc/>
        protected override void DefineAddressSpace(AddressSpaceDefinitionBuilder definition)
        {
            base.DefineAddressSpace(definition);
            definition.AddNodes(context =>
            {
                ushort ns = context.NamespaceUris.GetIndexOrAppend(m_options.RegistryNamespaceUri);
                return new NodeStateCollection
                {
                    Type("FixtureRegistryType", kRegistryType, XRegistry.ObjectTypeIds.RegistryType),
                    Type("FixtureGroupType", kGroupType, XRegistry.ObjectTypeIds.GroupType),
                    Type("FixtureResourceType", kResourceType, XRegistry.ObjectTypeIds.ResourceType),
                    Type("FixtureVersionsType", kVersionsType, XRegistry.ObjectTypeIds.ResourceVersionsType)
                };

                BaseObjectTypeState Type(string name, uint id, ExpandedNodeId basis) =>
                    new()
                    {
                        NodeId = new NodeId(id, ns),
                        BrowseName = new QualifiedName(name, ns),
                        DisplayName = new LocalizedText(name),
                        SuperTypeId = ExpandedNodeId.ToNodeId(basis, context.NamespaceUris)
                    };
            }).OnActivated((_, ct) => InitializeOwnerAsync(ct));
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
                    m_journal.Store.Dispose();
                }
            }
        }

        private ResourceState? FindOwnedProxy()
        {
            var children = new List<BaseInstanceState>();
            m_resources?.GetChildren(SystemContext, children);
            return (ResourceState?)children.Find(child => child is ResourceState &&
                child.BrowseName.Name == m_options.FederationProxyResourceId);
        }

        private async ValueTask InitializeOwnerAsync(CancellationToken ct)
        {
            ushort ns = SystemContext.NamespaceUris.GetIndexOrAppend(m_options.RegistryNamespaceUri);
            var rootId = new NodeId(XRegistryWellKnown.RegistryObject, ns);
            var root = (RegistryState)Find(rootId)!;
            CreateGroupMethodStateResult created = await root.CreateGroup!.OnCall!(
                new NodeCallbackContext(SystemContext, ct), root.CreateGroup, rootId,
                m_options.FederationProxyGroupId).ConfigureAwait(false);
            Assert.That(created.ServiceResult, Is.EqualTo(ServiceResult.Good));
            var group = (GroupState)Find(created.GroupNodeId)!;
            var children = new List<BaseInstanceState>();
            group.GetChildren(SystemContext, children);
            m_resources = (ResourceCollectionState?)children.Find(child =>
                child is ResourceCollectionState collection &&
                collection.CollectionName?.Value == m_journal.Policy.Key.OwningCollection!.Name);
            Assert.That(m_resources, Is.Not.Null);
            await m_journal.Store.InitializeAsync(new XRegistryStateCheckpoint(
                new XRegistryStateRevision(s_registry, 1, Guid.NewGuid()),
                XRegistryProxyBindingCodec.Encode(s_registry, []), [],
                [new XRegistryCollectionAssignments(m_journal.Policy.Key.OwningCollection!, [])]), ct)
                .ConfigureAwait(false);
        }

        private sealed class Journal
        {
            public Journal(XRegistryServerOptions options, string directory)
            {
                Policy = new ScopedPolicy(options);
                string payloads = Path.Combine(directory, "payloads");
                Directory.CreateDirectory(payloads);
                Store = new FileXRegistryStateStore(s_registry, Path.Combine(directory, "state.log"), payloads,
                    static current => XRegistryProxyBindingCodec.Decode(s_registry, current.Manifest));
            }

            public ScopedPolicy Policy { get; }
            public FileXRegistryStateStore Store { get; }
        }

        private sealed class ScopedPolicy : IXRegistryFederationAdmissionPolicy
        {
            public ScopedPolicy(XRegistryServerOptions options)
            {
                var group = XRegistryEntityKey.CreateGroup(
                    XRegistryCollectionKey.ForGroups(s_registry, "groups"), options.FederationProxyGroupId);
                Key = XRegistryEntityKey.CreateResource(
                    XRegistryCollectionKey.ForResources(group, "resources"), options.FederationProxyResourceId);
                m_target = options.FederationTarget!;
                m_endpoint = options.RemoteEndpointUrl;
                m_format = options.FederatedFormat;
            }

            public XRegistryEntityKey Key { get; }

            public void AllowRelocation(string endpoint)
            {
                Volatile.Write(ref m_relocation, endpoint);
            }

            public ValueTask<string?> AuthorizeAsync(
                XRegistryStateRevision revision, XRegistryProxyAdmission admission, CancellationToken ct = default)
            {
                ct.ThrowIfCancellationRequested();
                string? endpoint = admission.IsRelocation ? Volatile.Read(ref m_relocation) : m_endpoint;
                bool allowed = revision.Registry == s_registry &&
                    admission.Proxy == Key &&
                    !admission.IsRestoration &&
                    ReferenceEquals(admission.Request.Target, m_target) &&
                    string.Equals(admission.Request.Format, m_format, StringComparison.Ordinal) &&
                    string.Equals(admission.Request.EndpointUrl, endpoint, StringComparison.Ordinal);
                return new ValueTask<string?>(allowed ? "wot-federation-fixture" : null);
            }

            public string GetSourceAuthorityKey(XRegistryProxyAdmission admission)
            {
                return m_target.ResourceXid;
            }

            public ByteString ComposeManifest(XRegistryStateCheckpoint current, XRegistryProxyBinding binding)
            {
                return XRegistryProxyBindingCodec.Encode(
                                s_registry, XRegistryProxyBindingCodec.With(ReadProxyBindings(current), binding));
            }

            public ArrayOf<XRegistryProxyBinding> ReadProxyBindings(XRegistryStateCheckpoint checkpoint)
            {
                return XRegistryProxyBindingCodec.Decode(s_registry, checkpoint.Manifest);
            }

            private readonly XRegistryFederationTarget m_target;
            private readonly string m_endpoint;
            private readonly string m_format;
            private string? m_relocation;
        }

        private const uint kRegistryType = 65201;
        private const uint kGroupType = 65202;
        private const uint kResourceType = 65203;
        private const uint kVersionsType = 65204;
        private const string kRegistryId = "urn:test:wot:federation:local-registry";
        private static readonly XRegistryEntityKey s_registry = XRegistryEntityKey.CreateRegistry(kRegistryId);
        private readonly XRegistryServerOptions m_options;
        private readonly Journal m_journal;
        private ResourceCollectionState? m_resources;
    }
}
