// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Export;
using Opc.Ua.Server;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.WotCon.Server;
using Opc.Ua.WotCon.Server.Materialization;
using Opc.Ua.WotCon.Server.Registry;
using Opc.Ua.XRegistry.Server;
using Quickstarts.ReferenceServer;
using UaBrowseNames = global::Opc.Ua.BrowseNames;
using UaObjectIds = global::Opc.Ua.ObjectIds;
using UaObjectTypeIds = global::Opc.Ua.ObjectTypeIds;
using WotConModel = Opc.Ua.WotCon;
using XRegistryModel = Opc.Ua.XRegistry;

namespace Opc.Ua.WotCon.Tests.RuntimeNodeSet
{
    /// <summary>
    /// End-to-end tests that a real subscription with a real
    /// <see cref="EventFilter"/> receives the generated WoT V2 event types through
    /// the running server's notifier chain, and that every typed event field
    /// populated by <see cref="WotRegistryNodeManager"/> from the coordinator's
    /// event arguments is delivered and resolvable via the filter's
    /// <see cref="SimpleAttributeOperand"/> select clauses.
    /// </summary>
    [TestFixture]
    [Category("RuntimeNodeSet")]
    [Category("WotCon")]
    [Category("Server")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Category("Integration")]
    public sealed partial class WotRegistryEventIntegrationTests : IAsyncDisposable
    {
        private string m_pkiRoot = null!;
        private ServerFixture<ReferenceServer> m_fixture = null!;
        private ReferenceServer m_server = null!;
        private RequestHeader m_requestHeader = null!;
        private SecureChannelContext m_secureChannelContext = null!;
        private WotRegistryService m_registry = null!;
        private FileWotRegistryStore m_store = null!;
        private Registry.PreparedWotTestStorage m_storage = null!;
        private WotMaterializationCoordinator m_coordinator = null!;

        /// <summary>
        /// Starts the test server and initializes the session and registry fixtures used by the tests.
        /// </summary>
        [SetUp]
        public async Task SetUpAsync()
        {
            m_pkiRoot = Path.Combine(
                Path.GetTempPath(),
                nameof(WotRegistryEventIntegrationTests),
                Guid.NewGuid().ToString("N")[..12]);

            m_fixture = new ServerFixture<ReferenceServer>(t => new ReferenceServer(t))
            {
                UriScheme = Utils.UriSchemeOpcTcp,
                SecurityNone = true,
                AutoAccept = true
            };
            await WotTestPki.SeedAsync(m_pkiRoot).ConfigureAwait(false);
            m_server = await m_fixture.StartAsync(m_pkiRoot).ConfigureAwait(false);

            (m_requestHeader, m_secureChannelContext) = await m_server
                .CreateAndActivateSessionAsync(TestContext.CurrentContext.Test.Name)
                .ConfigureAwait(false);
            m_requestHeader.Timestamp = DateTimeUtc.Now;

            var options = new WotRegistryServerOptions
            {
                // Refreshes are triggered explicitly by the tests so the raised
                // events are deterministic.
                AutoRefresh = false,
                ManagementAccess = new WotManagementAccessPolicy
                {
                    MinimumSecurityMode = MessageSecurityMode.None,
                    AllowAnonymous = true,
                    RequiredRoleId = UaObjectIds.WellKnownRole_Anonymous
                },
                XRegistryEvents = new XRegistryServerOptions
                {
                    EventsEnabled = true,
                    EventSourceUrl = "https://wot-registry.example.test",
                    ResourceDocumentAttributeName = "thing"
                }
            };
            m_storage = new Registry.PreparedWotTestStorage(Path.Combine(m_pkiRoot, "registry"));
            m_store = m_storage.OpenStore();
            m_registry = new WotRegistryService(m_store);
            var host = new LifecycleWotProjectionHost(m_server.NodeManagerLifecycle);
            m_failureConverter = new SelectiveConverter();
            m_coordinator = new WotMaterializationCoordinator(
                m_registry, host, documentConverter: m_failureConverter);
            var factory = new WotRegistryNodeManagerFactory(options, m_registry, m_coordinator);
            LifecycleResult publication = await m_server.NodeManagerLifecycle.ApplyAsync([LifecycleChange.Add(factory)])
                .ConfigureAwait(false);
            Assert.That(publication.CleanupFailure, Is.Null);
            Assert.That(publication.Registrations[0].TryGetRegistration(out NodeManagerRegistration? registration),
                Is.True);
            m_eventManager = (WotRegistryNodeManager)registration!.NodeManager;
        }

        /// <summary>
        /// Closes client sessions, stops the test server, and releases the registry fixtures and files.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            if (m_requestHeader is not null)
            {
                m_requestHeader.Timestamp = DateTimeUtc.Now;
                await m_server
                    .CloseSessionAsync(m_secureChannelContext, m_requestHeader, true, RequestLifetime.None)
                    .ConfigureAwait(false);
            }

            if (m_fixture is not null)
            {
                await m_fixture.StopAsync().ConfigureAwait(false);
            }

            m_coordinator?.Dispose();
            m_registry?.Dispose();
            m_store?.Dispose();
            m_storage?.Dispose();
            m_server?.Dispose();

            if (!string.IsNullOrEmpty(m_pkiRoot) && Directory.Exists(m_pkiRoot))
            {
                Directory.Delete(m_pkiRoot, recursive: true);
            }
        }

        /// <summary>
        /// Verifies that refresh completed event delivers populated summary fields through notifier chain.
        /// </summary>
        [Test]
        public async Task RefreshCompletedEventDeliversPopulatedSummaryFieldsThroughNotifierChain()
        {
            var registryNodeId = ExpandedNodeId.ToNodeId(
                WotConModel.ObjectIds.WoTRegistry, m_server.CurrentInstance.NamespaceUris);

            var services = new ServerTestServices(m_server, m_secureChannelContext);
            uint subscriptionId = await CreateEventSubscriptionAsync(services, registryNodeId)
                .ConfigureAwait(false);

            // Trigger a refresh: the registry raises a RefreshCompleted event with
            // the request id, the committed generation and the refresh summary.
            const string RequestId = "req-42";
            WotRefreshResult result = await m_coordinator
                .RefreshAsync(new WotRefreshRequest { RequestId = RequestId })
                .ConfigureAwait(false);

            var refreshCompletedType = ExpandedNodeId.ToNodeId(
                WotConModel.ObjectTypeIds.WoTRefreshCompletedEventType, m_server.CurrentInstance.NamespaceUris);

            EventFieldList? evt = await CollectEventAsync(
                services, subscriptionId,
                efl => EventTypeOf(efl) == refreshCompletedType).ConfigureAwait(false);

            Assert.That(evt, Is.Not.Null,
                "The RefreshCompleted event must be delivered through the notifier chain.");
            ArrayOf<Variant> fields = evt.Value.EventFields;
            Assert.That(AsString(fields[Field.RequestId]), Is.EqualTo(RequestId),
                "RequestId must be populated from the materialization event arguments.");
            Assert.That(AsUInt32(fields[Field.Generation]), Is.EqualTo(result.NewGeneration),
                "The event's Generation must match the committed refresh generation.");
            Assert.That(
                fields[Field.Summary].TryGetValue(out ExtensionObject summaryEo), Is.True,
                "The refresh Summary structure field must be populated.");
            Assert.That(summaryEo.TryGetValue(out WoTRefreshSummaryDataType? summary), Is.True);
            Assert.That(summary!.RequestId, Is.EqualTo(RequestId),
                "The Summary must carry the originating refresh request id.");

            await DeleteSubscriptionAsync(services, subscriptionId).ConfigureAwait(false);
        }

        /// <summary>
        /// Verifies that successful activation retains internal identity without an abstract wire event.
        /// </summary>
        [Test]
        public async Task SuccessfulActivationRetainsInternalIdentityWithoutAnAbstractWireEvent()
        {
            var registryNodeId = ExpandedNodeId.ToNodeId(
                WotConModel.ObjectIds.WoTRegistry, m_server.CurrentInstance.NamespaceUris);

            await m_registry.UpsertResourceAsync(new WotUpsertResourceRequest
            {
                GroupId = WotRegistryGroups.ThingDescriptions,
                ResourceId = "sensor",
                Kind = WoTDocumentKindEnum.ThingDescription,
                Content = ByteString.From(SelectiveConverter.ValidTd("sensor"))
            }).ConfigureAwait(false);

            var services = new ServerTestServices(m_server, m_secureChannelContext);
            uint subscriptionId = await CreateEventSubscriptionAsync(services, registryNodeId)
                .ConfigureAwait(false);

            WotMaterializationEventArgs? resourceChange = null;
            m_coordinator.Event += (_, change) =>
            {
                if (change.Kind == WotMaterializationEventKind.Resource && change.ResourceId == "sensor")
                {
                    resourceChange = change;
                }
            };
            await m_coordinator.RefreshAsync(new WotRefreshRequest()).ConfigureAwait(false);

            var resourceType = ExpandedNodeId.ToNodeId(
                WotConModel.ObjectTypeIds.WoTResourceEventType, m_server.CurrentInstance.NamespaceUris);
            var completedType = ExpandedNodeId.ToNodeId(
                WotConModel.ObjectTypeIds.WoTRefreshCompletedEventType, m_server.CurrentInstance.NamespaceUris);
            var observedTypes = new List<NodeId>();
            EventFieldList? evt = await CollectEventAsync(
                services, subscriptionId,
                efl =>
                {
                    NodeId type = EventTypeOf(efl);
                    observedTypes.Add(type);
                    return type == completedType;
                }).ConfigureAwait(false);

            Assert.That(evt, Is.Not.Null,
                "The concrete refresh completion must be delivered through the notifier chain.");
            Assert.That(observedTypes, Does.Not.Contain(resourceType));
            Assert.That(resourceChange, Is.Not.Null);
            Assert.That(resourceChange!.ResourceId, Is.EqualTo("sensor"));
            Assert.That(resourceChange.Xid, Does.Contain("sensor"));
            Assert.That(resourceChange.DocumentKind, Is.EqualTo(WoTDocumentKindEnum.ThingDescription));
            Assert.That(resourceChange.Outcome, Is.EqualTo(WoTOutcomeEnum.Success));

            await DeleteSubscriptionAsync(services, subscriptionId).ConfigureAwait(false);
        }

        /// <summary>
        /// Verifies that validation failure event delivers validation outcome through notifier chain.
        /// </summary>
        [Test]
        public async Task ValidationFailureEventDeliversValidationOutcomeThroughNotifierChain()
        {
            var registryNodeId = ExpandedNodeId.ToNodeId(
                WotConModel.ObjectIds.WoTRegistry, m_server.CurrentInstance.NamespaceUris);

            // The selective converter fails conversion for ids containing 'bad',
            // which the coordinator surfaces as a validation failure event.
            await m_registry.UpsertResourceAsync(new WotUpsertResourceRequest
            {
                GroupId = WotRegistryGroups.ThingDescriptions,
                ResourceId = "bad-thing",
                Kind = WoTDocumentKindEnum.ThingDescription,
                Content = ByteString.From(SelectiveConverter.ValidTd("bad-thing"))
            }).ConfigureAwait(false);

            var services = new ServerTestServices(m_server, m_secureChannelContext);
            uint subscriptionId = await CreateEventSubscriptionAsync(services, registryNodeId)
                .ConfigureAwait(false);

            await m_coordinator.RefreshAsync(new WotRefreshRequest()).ConfigureAwait(false);

            var validationFailureType = ExpandedNodeId.ToNodeId(
                WotConModel.ObjectTypeIds.WoTValidationFailureEventType, m_server.CurrentInstance.NamespaceUris);

            EventFieldList? evt = await CollectEventAsync(
                services, subscriptionId,
                efl => EventTypeOf(efl) == validationFailureType).ConfigureAwait(false);

            Assert.That(evt, Is.Not.Null,
                "The validation failure event must be delivered through the notifier chain.");
            ArrayOf<Variant> fields = evt.Value.EventFields;
            Assert.That(AsString(fields[Field.ResourceId]), Is.EqualTo("bad-thing"));
            Assert.That(
                fields[Field.ValidationOutcome].TryGetValue(out ExtensionObject outcomeEo), Is.True,
                "The ValidationOutcome structure field must be populated.");
            Assert.That(outcomeEo.TryGetValue(out WoTValidationOutcomeDataType? outcome), Is.True);
            Assert.That(outcome!.FormatOutcome, Is.EqualTo(WoTOutcomeEnum.Failed));

            await DeleteSubscriptionAsync(services, subscriptionId).ConfigureAwait(false);
        }

        /// <summary>
        /// Verifies that generic XRegistry events and specialized WoT events share the registry notifier.
        /// </summary>
        [Test]
        public async Task GenericXRegistryAndWotEventsCoexistOnTheRegistryNotifier()
        {
            var registryNodeId = ExpandedNodeId.ToNodeId(
                WotConModel.ObjectIds.WoTRegistry, m_server.CurrentInstance.NamespaceUris);
            var services = new ServerTestServices(m_server, m_secureChannelContext);
            EventFilter filter = XRegistryModel.ResourceCreatedEventTypeRecord.EventFilters.Build(
                m_server.CurrentInstance.NamespaceUris,
                XRegistryModel.xRegistryEventRecordDecoders.RegisterxRegistryDecoders(
                    new EventRecordDecoderRegistry(),
                    m_server.CurrentInstance.NamespaceUris));
            uint subscriptionId = await CreateEventSubscriptionAsync(
                services,
                registryNodeId,
                filter).ConfigureAwait(false);

            await m_registry.UpsertResourceAsync(new WotUpsertResourceRequest
            {
                GroupId = WotRegistryGroups.ThingDescriptions,
                ResourceId = "generic-event",
                Kind = WoTDocumentKindEnum.ThingDescription,
                Content = ByteString.From(SelectiveConverter.ValidTd("generic-event"))
            }).ConfigureAwait(false);

            NodeId resourceCreatedType = ExpandedNodeId.ToNodeId(
                Opc.Ua.XRegistry.ObjectTypeIds.ResourceCreatedEventType,
                m_server.CurrentInstance.NamespaceUris);
            EventFieldList? evt = await CollectEventAsync(
                services,
                subscriptionId,
                efl => EventTypeOf(efl, filter) == resourceCreatedType).ConfigureAwait(false);

            Assert.That(evt, Is.Not.Null);
            Assert.That(
                FieldByBrowseName(evt.Value, filter, Opc.Ua.XRegistry.BrowseNames.SourceUrl)
                    .TryGetValue(out string sourceUrl) ? sourceUrl : string.Empty,
                Is.EqualTo("https://wot-registry.example.test"));
            await DeleteSubscriptionAsync(services, subscriptionId).ConfigureAwait(false);
        }

        /// <summary>
        /// Verifies that structural placeholder still emits version created event.
        /// </summary>
        [Test]
        public async Task StructuralPlaceholderStillEmitsVersionCreatedEvent()
        {
            var registryNodeId = ExpandedNodeId.ToNodeId(
                WotConModel.ObjectIds.WoTRegistry, m_server.CurrentInstance.NamespaceUris);
            var services = new ServerTestServices(m_server, m_secureChannelContext);
            EventFilter filter = XRegistryModel.VersionCreatedEventTypeRecord.EventFilters.Build(
                m_server.CurrentInstance.NamespaceUris,
                XRegistryModel.xRegistryEventRecordDecoders.RegisterxRegistryDecoders(
                    new EventRecordDecoderRegistry(),
                    m_server.CurrentInstance.NamespaceUris));
            uint subscriptionId = await CreateEventSubscriptionAsync(
                services,
                registryNodeId,
                filter).ConfigureAwait(false);

            await m_registry.GetOrCreateVersionAsync(
                WotRegistryGroups.ThingDescriptions,
                "placeholder-event",
                "v1",
                WoTDocumentKindEnum.ThingDescription).ConfigureAwait(false);

            NodeId versionCreatedType = ExpandedNodeId.ToNodeId(
                XRegistryModel.ObjectTypeIds.VersionCreatedEventType,
                m_server.CurrentInstance.NamespaceUris);
            EventFieldList? evt = await CollectEventAsync(
                services,
                subscriptionId,
                efl => EventTypeOf(efl, filter) == versionCreatedType).ConfigureAwait(false);

            Assert.That(evt, Is.Not.Null);
            await DeleteSubscriptionAsync(services, subscriptionId).ConfigureAwait(false);
        }

        /// <summary>
        /// Verifies that placeholder default switch does not invent optional changed attributes.
        /// </summary>
        [Test]
        public async Task PlaceholderDefaultSwitchDoesNotInventOptionalChangedAttributes()
        {
            WotRegistryMutationResult v1 = await m_registry.UpsertResourceAsync(
                new WotUpsertResourceRequest
                {
                    GroupId = WotRegistryGroups.ThingDescriptions,
                    ResourceId = "placeholder-default",
                    VersionId = "v1",
                    Kind = WoTDocumentKindEnum.ThingDescription,
                    Content = ByteString.From(
                        SelectiveConverter.ValidTd("placeholder-default")),
                    ContentType = string.Empty,
                    Format = string.Empty
                }).ConfigureAwait(false);
            Assert.That(v1.Outcome, Is.EqualTo(WoTOutcomeEnum.Success));

            var registryNodeId = ExpandedNodeId.ToNodeId(
                WotConModel.ObjectIds.WoTRegistry, m_server.CurrentInstance.NamespaceUris);
            var services = new ServerTestServices(m_server, m_secureChannelContext);
            EventFilter versionFilter = XRegistryModel.VersionCreatedEventTypeRecord.EventFilters.Build(
                m_server.CurrentInstance.NamespaceUris,
                XRegistryModel.xRegistryEventRecordDecoders.RegisterxRegistryDecoders(
                    new EventRecordDecoderRegistry(),
                    m_server.CurrentInstance.NamespaceUris));
            uint versionSubscriptionId = await CreateEventSubscriptionAsync(
                services,
                registryNodeId,
                versionFilter).ConfigureAwait(false);

            await m_registry.GetOrCreateVersionAsync(
                WotRegistryGroups.ThingDescriptions,
                "placeholder-default",
                "v2",
                WoTDocumentKindEnum.ThingDescription).ConfigureAwait(false);
            NodeId versionCreatedType = ExpandedNodeId.ToNodeId(
                XRegistryModel.ObjectTypeIds.VersionCreatedEventType,
                m_server.CurrentInstance.NamespaceUris);
            EventFieldList? v2Created = await CollectEventAsync(
                services,
                versionSubscriptionId,
                efl =>
                    EventTypeOf(efl, versionFilter) == versionCreatedType &&
                    AsString(FieldByBrowseName(
                        efl,
                        versionFilter,
                        XRegistryModel.BrowseNames.Subject)).EndsWith(
                            "/versions/v2",
                            StringComparison.Ordinal)).ConfigureAwait(false);
            Assert.That(v2Created, Is.Not.Null);
            await DeleteSubscriptionAsync(services, versionSubscriptionId).ConfigureAwait(false);

            WotResource before = m_registry.Current.FindResource(
                WotRegistryGroups.ThingDescriptions,
                "placeholder-default")!;
            EventFilter filter = XRegistryModel.ResourceUpdatedEventTypeRecord.EventFilters.Build(
                m_server.CurrentInstance.NamespaceUris,
                XRegistryModel.xRegistryEventRecordDecoders.RegisterxRegistryDecoders(
                    new EventRecordDecoderRegistry(),
                    m_server.CurrentInstance.NamespaceUris));
            uint subscriptionId = await CreateEventSubscriptionAsync(
                services,
                registryNodeId,
                filter).ConfigureAwait(false);
            WotRegistryMutationResult result = await m_registry.SetDefaultVersionAsync(
                WotRegistryGroups.ThingDescriptions,
                "placeholder-default",
                "v2",
                before.MetaEpoch).ConfigureAwait(false);

            NodeId resourceUpdatedType = ExpandedNodeId.ToNodeId(
                XRegistryModel.ObjectTypeIds.ResourceUpdatedEventType,
                m_server.CurrentInstance.NamespaceUris);
            EventFieldList? evt = await CollectEventAsync(
                services,
                subscriptionId,
                efl => EventTypeOf(efl, filter) == resourceUpdatedType).ConfigureAwait(false);

            Assert.That(result.Outcome, Is.EqualTo(WoTOutcomeEnum.Success));
            Assert.That(evt, Is.Not.Null);
#if XREGISTRY_CLOUD436_REGISTRATION
            WotResource current = m_registry.Current.FindResource(
                WotRegistryGroups.ThingDescriptions, "placeholder-default")!;
            AssertCloud436ResourceUpdate(evt.Value, filter, current);
            Assert.Multiple(() =>
            {
                Assert.That(before.DefaultVersionId, Is.EqualTo("v1"));
                Assert.That(current.DefaultVersionId, Is.EqualTo("v2"));
                Assert.That(current.DefaultVersion!.HasContent, Is.False);
                Assert.That(current.DefaultVersion!.ContentType, Is.Null.Or.Empty);
                Assert.That(current.DefaultVersion!.Format, Is.Null.Or.Empty);
            });
#else
            Variant changedField = FieldByBrowseName(
                evt.Value,
                filter,
                LegacyChangedBrowseName);
            Assert.That(changedField.TryGetValue(out ArrayOf<string> changed), Is.True);
            string[] changedNames = changed.ToArray()!;
            Assert.Multiple(() =>
            {
                Assert.That(changedNames, Is.EqualTo(s_placeholderDefaultSwitchChanged));
                Assert.That(changedNames, Does.Not.Contain("contenttype"));
                Assert.That(changedNames, Does.Not.Contain("format"));
            });
#endif

            await DeleteSubscriptionAsync(services, subscriptionId).ConfigureAwait(false);
        }

        /// <summary>
        /// Verifies that resource metadata changes include name and description.
        /// </summary>
        [Test]
        public async Task ResourceMetadataChangesIncludeNameAndDescription()
        {
            var registryNodeId = ExpandedNodeId.ToNodeId(
                WotConModel.ObjectIds.WoTRegistry,
                m_server.CurrentInstance.NamespaceUris);
            var services = new ServerTestServices(m_server, m_secureChannelContext);
            EventFilter versionFilter = XRegistryModel.VersionCreatedEventTypeRecord.EventFilters.Build(
                m_server.CurrentInstance.NamespaceUris,
                XRegistryModel.xRegistryEventRecordDecoders.RegisterxRegistryDecoders(
                    new EventRecordDecoderRegistry(),
                    m_server.CurrentInstance.NamespaceUris));
            uint versionSubscriptionId = await CreateEventSubscriptionAsync(
                services,
                registryNodeId,
                versionFilter).ConfigureAwait(false);

            await m_registry.UpsertResourceAsync(new WotUpsertResourceRequest
            {
                GroupId = WotRegistryGroups.ThingDescriptions,
                ResourceId = "metadata-event",
                Kind = WoTDocumentKindEnum.ThingDescription,
                Content = ByteString.From(SelectiveConverter.ValidTd("metadata-event")),
                Name = "Old name",
                Description = "Old description"
            }).ConfigureAwait(false);
            NodeId versionCreatedType = ExpandedNodeId.ToNodeId(
                XRegistryModel.ObjectTypeIds.VersionCreatedEventType,
                m_server.CurrentInstance.NamespaceUris);
            EventFieldList? created = await CollectEventAsync(
                services,
                versionSubscriptionId,
                efl => EventTypeOf(efl, versionFilter) == versionCreatedType)
                .ConfigureAwait(false);
            Assert.That(created, Is.Not.Null);
            await DeleteSubscriptionAsync(services, versionSubscriptionId).ConfigureAwait(false);

            EventFilter resourceFilter = XRegistryModel.ResourceUpdatedEventTypeRecord.EventFilters.Build(
                m_server.CurrentInstance.NamespaceUris,
                XRegistryModel.xRegistryEventRecordDecoders.RegisterxRegistryDecoders(
                    new EventRecordDecoderRegistry(),
                    m_server.CurrentInstance.NamespaceUris));
            uint resourceSubscriptionId = await CreateEventSubscriptionAsync(
                services,
                registryNodeId,
                resourceFilter).ConfigureAwait(false);

            WotRegistryMutationResult result = await m_registry.UpsertResourceAsync(
                new WotUpsertResourceRequest
                {
                    GroupId = WotRegistryGroups.ThingDescriptions,
                    ResourceId = "metadata-event",
                    Kind = WoTDocumentKindEnum.ThingDescription,
                    Content = ByteString.From(
                        SelectiveConverter.ValidTd(
                            "metadata-event",
                            "metadata-event-v2")),
                    Name = "New name",
                    Description = "New description"
                }).ConfigureAwait(false);

            NodeId resourceUpdatedType = ExpandedNodeId.ToNodeId(
                XRegistryModel.ObjectTypeIds.ResourceUpdatedEventType,
                m_server.CurrentInstance.NamespaceUris);
            EventFieldList? evt = await CollectEventAsync(
                services,
                resourceSubscriptionId,
                efl => EventTypeOf(efl, resourceFilter) == resourceUpdatedType)
                .ConfigureAwait(false);

            Assert.That(result.Outcome, Is.EqualTo(WoTOutcomeEnum.Success));
            Assert.That(evt, Is.Not.Null);
            WotResource current = m_registry.Current.FindResource(
                WotRegistryGroups.ThingDescriptions,
                "metadata-event")!;
#if XREGISTRY_CLOUD436_REGISTRATION
            AssertCloud436ResourceUpdate(evt.Value, resourceFilter, current);
#else
            Variant changedField = FieldByBrowseName(
                evt.Value,
                resourceFilter,
                LegacyChangedBrowseName);
            Assert.That(changedField.TryGetValue(out ArrayOf<string> changed), Is.True);
            string[] changedNames = changed.ToArray()!;
            Assert.That(changedNames, Does.Contain("name"));
            Assert.That(changedNames, Does.Contain("description"));
            Assert.That(
                AsUInt32(FieldByBrowseName(evt.Value, resourceFilter, XRegistryModel.BrowseNames.MetaEpoch)),
                Is.EqualTo(checked((uint)current.MetaEpoch)));
#endif
            Assert.Multiple(() =>
            {
                Assert.That(current.Name, Is.EqualTo("New name"));
                Assert.That(current.Description, Is.EqualTo("New description"));
            });

            await DeleteSubscriptionAsync(services, resourceSubscriptionId).ConfigureAwait(false);
        }

#if XREGISTRY_CLOUD436_REGISTRATION
        private static void AssertCloud436ResourceUpdate(
            EventFieldList notification, EventFilter filter, WotResource resource)
        {
            Assert.That(filter.SelectClauses.ToList().Exists(clause =>
                clause.BrowsePath.ToList().Exists(name => name.Name == LegacyChangedBrowseName)), Is.False);
            Assert.That(FieldByBrowseName(notification, filter, LegacyChangedBrowseName).IsNull, Is.True);
            Assert.That(AsString(FieldByBrowseName(notification, filter, XRegistryModel.BrowseNames.Subject)),
                Is.EqualTo(resource.Xid));
            Assert.That(AsUInt32(FieldByBrowseName(notification, filter, XRegistryModel.BrowseNames.MetaEpoch)),
                Is.EqualTo(checked((uint)resource.MetaEpoch)));
        }
#endif

        private static class Field
        {
            public const int EventType = 0;
            public const int Xid = 1;
            public const int ResourceId = 2;
            public const int VersionId = 3;
            public const int DocumentKind = 4;
            public const int Generation = 5;
            public const int Phase = 6;
            public const int Outcome = 7;
            public const int ValidationOutcome = 8;
            public const int LoadState = 9;
            public const int FailedNodeId = 10;
            public const int Reason = 11;
            public const int BindingUri = 12;
            public const int Summary = 13;
            public const int RequestId = 14;
        }

        private EventFilter BuildWotEventFilter()
        {
            ushort v2 = (ushort)m_server.CurrentInstance.NamespaceUris.GetIndex(
                WotConModel.Namespaces.WotCon);

            SimpleAttributeOperand Wot(string name)
                => new()
                {
                    AttributeId = Attributes.Value,
                    TypeDefinitionId = UaObjectTypeIds.BaseEventType,
                    BrowsePath = [new QualifiedName(name, v2)]
                };

            SimpleAttributeOperand Base(string name)
                => new()
                {
                    AttributeId = Attributes.Value,
                    TypeDefinitionId = UaObjectTypeIds.BaseEventType,
                    BrowsePath = [QualifiedName.From(name)]
                };

            return new EventFilter
            {
                SelectClauses =
                [
                    Base(UaBrowseNames.EventType),           // 0
                    Wot(WotConModel.BrowseNames.Xid),               // 1
                    Wot(WotConModel.BrowseNames.ResourceId),        // 2
                    Wot(WotConModel.BrowseNames.VersionId),         // 3
                    Wot(WotConModel.BrowseNames.DocumentKind),      // 4
                    Wot(WotConModel.BrowseNames.Generation),        // 5
                    Wot(WotConModel.BrowseNames.Phase),             // 6
                    Wot(WotConModel.BrowseNames.Outcome),           // 7
                    Wot(WotConModel.BrowseNames.ValidationOutcome), // 8
                    Wot(WotConModel.BrowseNames.LoadState),         // 9
                    Wot(WotConModel.BrowseNames.FailedNodeId),      // 10
                    Wot(WotConModel.BrowseNames.Reason),            // 11
                    Wot(WotConModel.BrowseNames.BindingUri),        // 12
                    Wot(WotConModel.BrowseNames.Summary),           // 13
                    Wot(WotConModel.BrowseNames.RequestId)          // 14
                ],
                WhereClause = new ContentFilter()
            };
        }

        private async Task<uint> CreateEventSubscriptionAsync(
            IServerTestServices services,
            NodeId sourceNodeId,
            EventFilter? filter = null,
            RequestHeader? suppliedHeader = null)
        {
            RequestHeader requestHeader = suppliedHeader ?? m_requestHeader;
            requestHeader.Timestamp = DateTimeUtc.Now;
            CreateSubscriptionResponse subscription = await services
                .CreateSubscriptionAsync(requestHeader, 100, 1200, 20, 0, true, 0)
                .ConfigureAwait(false);
            uint subscriptionId = subscription.SubscriptionId;

            ArrayOf<MonitoredItemCreateRequest> items =
            [
                new MonitoredItemCreateRequest
                {
                    ItemToMonitor = new ReadValueId
                    {
                        NodeId = sourceNodeId,
                        AttributeId = Attributes.EventNotifier
                    },
                    MonitoringMode = MonitoringMode.Reporting,
                    RequestedParameters = new MonitoringParameters
                    {
                        ClientHandle = ClientHandle,
                        SamplingInterval = 0,
                        QueueSize = 100,
                        DiscardOldest = true,
                        Filter = new ExtensionObject(filter ?? BuildWotEventFilter())
                    }
                }
            ];
            requestHeader = suppliedHeader ?? m_requestHeader;
            requestHeader.Timestamp = DateTimeUtc.Now;
            CreateMonitoredItemsResponse created = await services
                .CreateMonitoredItemsAsync(
                    requestHeader, subscriptionId, TimestampsToReturn.Neither, items)
                .ConfigureAwait(false);
            Assert.That(created.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good),
                "The event monitored item must be created on the WoTRegistry notifier.");
            return subscriptionId;
        }

        private async Task<EventFieldList?> CollectEventAsync(
            IServerTestServices services,
            uint subscriptionId,
            Func<EventFieldList, bool> predicate,
            RequestHeader? suppliedHeader = null)
        {
            ArrayOf<SubscriptionAcknowledgement> acks = default;
            for (int attempt = 0; attempt < 40; attempt++)
            {
                RequestHeader requestHeader = suppliedHeader ?? m_requestHeader;
                requestHeader.Timestamp = DateTimeUtc.Now;
                using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                PublishResponse response = await services
                    .PublishAsync(requestHeader, acks, timeoutCts.Token).ConfigureAwait(false);
                acks = response.AvailableSequenceNumbers.ToArrayOf(
                    sequenceNumber => new SubscriptionAcknowledgement
                    {
                        SubscriptionId = subscriptionId,
                        SequenceNumber = sequenceNumber
                    });

                if (response.NotificationMessage is { } message)
                {
                    ArrayOf<ExtensionObject> notifications = message.NotificationData;
                    for (int n = 0; n < notifications.Count; n++)
                    {
                        if (!notifications[n].TryGetValue(out EventNotificationList? events))
                        {
                            continue;
                        }
                        for (int i = 0; i < events.Events.Count; i++)
                        {
                            EventFieldList efl = events.Events[i];
                            if (efl.ClientHandle == ClientHandle && predicate(efl))
                            {
                                return efl;
                            }
                        }
                    }
                }
            }
            return null;
        }

        private async Task DeleteSubscriptionAsync(
            IServerTestServices services, uint subscriptionId, RequestHeader? suppliedHeader = null)
        {
            RequestHeader requestHeader = suppliedHeader ?? m_requestHeader;
            requestHeader.Timestamp = DateTimeUtc.Now;
            ArrayOf<uint> ids = [subscriptionId];
            await services.DeleteSubscriptionsAsync(requestHeader, ids).ConfigureAwait(false);
        }

        private static NodeId EventTypeOf(EventFieldList efl)
        {
            return efl.EventFields[Field.EventType].TryGetValue(out NodeId n) ? n : NodeId.Null;
        }

        private static NodeId EventTypeOf(EventFieldList efl, EventFilter filter)
        {
            Variant field = FieldByBrowseName(efl, filter, UaBrowseNames.EventType);
            return field.TryGetValue(out NodeId nodeId) ? nodeId : NodeId.Null;
        }

        private static Variant FieldByBrowseName(
            EventFieldList efl,
            EventFilter filter,
            string browseName)
        {
            for (int index = 0; index < filter.SelectClauses.Count; index++)
            {
                SimpleAttributeOperand clause = filter.SelectClauses[index];
                if (clause.BrowsePath.Count > 0 &&
                    string.Equals(
                        clause.BrowsePath[^1].Name,
                        browseName,
                        StringComparison.Ordinal))
                {
                    return efl.EventFields[index];
                }
            }
            return Variant.Null;
        }

        private static string AsString(Variant variant)
        {
            return variant.TryGetValue(out string s) ? s : string.Empty;
        }

        private static uint AsUInt32(Variant variant)
        {
            return variant.TryGetValue(out uint u) ? u : 0u;
        }

        private const uint ClientHandle = 77;

        // Cloud436 removed this field; older editions retain the exact Changed assertions.
        private const string LegacyChangedBrowseName = "Changed";
#if !XREGISTRY_CLOUD436_REGISTRATION
        private static readonly string[] s_placeholderDefaultSwitchChanged =
        [
            "createdat",
            "epoch",
            "isdefault",
            "meta.defaultversionid",
            "meta.epoch",
            "meta.modifiedat",
            "modifiedat",
            "thing",
            "versionid",
            "xid"
        ];
#endif

        /// <summary>
        /// A converter that emits a minimal valid projection for a resource, but
        /// fails conversion for any resource id containing "bad" so a validation
        /// failure event can be exercised deterministically.
        /// </summary>
        private sealed class SelectiveConverter : IWotDocumentConverter
        {
            private const string ModelUri = "urn:wot:events:model";

            /// <summary>
            /// Gets or sets the rejected content for <c>SelectiveConverter</c>.
            /// </summary>
            public ByteString RejectedContent { get; set; }

            public static byte[] ValidTd(string id)
            {
                return ValidTd(id, id);
            }

            public static byte[] ValidTd(string id, string title)
            {
                return Encoding.UTF8.GetBytes(
                    "{\"@context\":\"https://www.w3.org/2022/wot/td/v1.1\"," +
                    "\"@type\":\"uav:object\",\"id\":\"urn:" +
                    id +
                    "\",\"title\":\"" +
                    title +
                    "\"}");
            }

            /// <summary>
            /// Converts the resource through the inner converter.
            /// </summary>
            /// <param name="resource">The WoT resource.</param>
            /// <param name="content">The byte string.</param>
            /// <param name="snapshot">The WoT registry snapshot.</param>
            /// <param name="contents">The related resource contents keyed by resource identifier.</param>
            /// <param name="cancellationToken">The cancellation token supplied by the caller.</param>
            public ValueTask<WotConversionOutput> ConvertAsync(
                WotResource resource,
                ByteString content,
                WotRegistrySnapshot snapshot,
                IReadOnlyDictionary<string, ByteString> contents,
                CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!RejectedContent.IsNull && content == RejectedContent)
                {
                    return new ValueTask<WotConversionOutput>(
                        WotConversionOutput.Failure("Injected candidate conversion failure."));
                }
                return new ValueTask<WotConversionOutput>(Convert(resource));
            }

            private static WotConversionOutput Convert(WotResource resource)
            {
                if (resource.ResourceId.Contains("bad", StringComparison.Ordinal))
                {
                    return WotConversionOutput.Failure(
                        $"Injected conversion failure for '{resource.ResourceId}'.");
                }

                string ns = ModelUri + "/" + resource.ResourceId;
                string xml = $"""
                    <?xml version="1.0" encoding="utf-8"?>
                    <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd"
                               xmlns:uax="http://opcfoundation.org/UA/2008/02/Types.xsd">
                      <NamespaceUris><Uri>{ns}</Uri></NamespaceUris>
                      <Models><Model ModelUri="{ns}" /></Models>
                      <UAObject NodeId="ns=1;i=5000" BrowseName="1:Root">
                        <DisplayName>Root</DisplayName>
                        <References>
                          <Reference ReferenceType="i=40">i=58</Reference>
                          <Reference ReferenceType="i=35" IsForward="false">i=85</Reference>
                        </References>
                      </UAObject>
                    </UANodeSet>
                    """;
                using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml));
                UANodeSet nodeSet = UANodeSet.Read(stream)!;
                return WotConversionOutput.Success(nodeSet);
            }
        }
    }
}
