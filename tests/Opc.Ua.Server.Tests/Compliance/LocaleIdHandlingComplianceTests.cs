// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;
using Quickstarts.ReferenceServer;

namespace Opc.Ua.Server.Tests.Compliance
{
    /// <summary>
    /// LocaleId handling of the reference server (Server test suite, Behavior
    /// Testing / LocaleId Handling, cases 9.5-*). Sessions are activated with
    /// the locales en-US, de-DE and xx-XX (not supported). Error texts,
    /// localized attributes and values, written values, event messages and a
    /// subscription that times out behave per locale (OPC 10000-4 5.4,
    /// 5.6.3, 7.40; OPC 10000-3 8.5).
    /// </summary>
    [TestFixture]
    [Category("Server")]
    [Category("Compliance")]
    [NonParallelizable]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    public class LocaleIdHandlingComplianceTests
    {
        private const string kReferenceServerNamespace = "http://opcfoundation.org/Quickstarts/ReferenceServer";
        private const string kEventKey = "LocaleIdHandlingComplianceTests.Event";
        private const string kNodeIdUnknownGerman = "Die NodeId ist dem Server nicht bekannt.";
        private const string kNodeIdUnknownEnglish = "The NodeId is not known to the server.";

        private static readonly ArrayOf<string> s_english = ["en-US"];
        private static readonly ArrayOf<string> s_german = ["de-DE", "en-US"];
        private static readonly ArrayOf<string> s_unsupported = ["xx-XX"];

        private ServerFixture<ReferenceServer> m_fixture = null!;
        private ReferenceServer m_server = null!;
        private ushort m_ns;
        private BaseObjectState m_serverObject = null!;
        private LocalizedText m_serverDisplayName;

        [OneTimeSetUp]
        public async Task OneTimeSetUpAsync()
        {
            m_fixture = new ServerFixture<ReferenceServer>(t => new ReferenceServer(t)) { AutoAccept = true };
            await m_fixture.LoadConfigurationAsync().ConfigureAwait(false);
            // Short subscription lifetimes for 9.5-006.
            m_fixture.Config.ServerConfiguration!.MinSubscriptionLifetime = 500;
            m_server = await m_fixture.StartAsync().ConfigureAwait(false);

            IServerInternal server = m_server.CurrentInstance;
            m_ns = (ushort)server.NamespaceUris.GetIndex(kReferenceServerNamespace);
            server.ResourceManager.Add(StatusCodes.BadNodeIdUnknown, "en-US", kNodeIdUnknownEnglish);
            server.ResourceManager.Add(StatusCodes.BadNodeIdUnknown, "de-DE", kNodeIdUnknownGerman);
            server.ResourceManager.Add(kEventKey, "en-US", "Compliance event");
            server.ResourceManager.Add(kEventKey, "de-DE", "Konformitaetsereignis");

            m_serverObject = (BaseObjectState)(await server.NodeManager
                .FindNodeInAddressSpaceAsync(ObjectIds.Server).ConfigureAwait(false))!;
            m_serverDisplayName = m_serverObject.DisplayName;
            m_serverObject.DisplayName = new LocalizedText(new Dictionary<string, string>
            {
                { "en-US", "Reference Server" },
                { "de-DE", "Referenzserver" }
            });
        }

        [OneTimeTearDown]
        public async Task OneTimeTearDownAsync()
        {
            if (m_serverObject != null)
            {
                m_serverObject.DisplayName = m_serverDisplayName;
            }
            if (m_fixture != null)
            {
                await m_fixture.StopAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// 9.5-001: an operation error returns its diagnostic text in the
        /// session's locale, and in the default locale for an unsupported one.
        /// </summary>
        [Test]
        [Property("Compliance", "LocaleId Handling | 9.5-001")]
        public async Task ErrorTextIsReturnedInSessionLocaleAsync()
        {
            Assert.That(await ReadErrorTextAsync(s_german).ConfigureAwait(false), Is.EqualTo(kNodeIdUnknownGerman));
            Assert.That(await ReadErrorTextAsync(s_english).ConfigureAwait(false), Is.EqualTo(kNodeIdUnknownEnglish));
            Assert.That(await ReadErrorTextAsync(s_unsupported).ConfigureAwait(false), Is.EqualTo(kNodeIdUnknownEnglish));
        }

        /// <summary>
        /// 9.5-002: a unit of measure (EngineeringUnits of an AnalogItem) is
        /// returned in every locale; UNECE units are locale independent, so
        /// the unit id and display name do not change.
        /// </summary>
        [Test]
        [Property("Compliance", "LocaleId Handling | 9.5-002")]
        public async Task EngineeringUnitsAreReadInEveryLocaleAsync()
        {
            var nodeId = new NodeId("DataAccess_AnalogType_DataAccess_AnalogType_Byte_EngineeringUnits", m_ns);
            var units = new List<EUInformation>();
            foreach (ArrayOf<string> locales in new[] { s_english, s_german, s_unsupported })
            {
                DataValue value = await ReadAsync(locales, nodeId, Attributes.Value).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(value.StatusCode), Is.True, value.StatusCode.ToString());
                EUInformation unit = null!;
                Assert.That(value.WrappedValue.TryGetStructure(out unit!), Is.True);
                units.Add(unit);
            }
            Assert.That(units[0].UnitId, Is.EqualTo(12890), "mV (UNECE code 2Z)");
            Assert.That(units[0].DisplayName.Text, Is.EqualTo("mV"));
            Assert.That(units.ConvertAll(u => u.UnitId), Has.All.EqualTo(units[0].UnitId));
            Assert.That(units.ConvertAll(u => u.DisplayName.Text), Has.All.EqualTo("mV"));
        }

        /// <summary>
        /// 9.5-003: the server's name (the Server object's DisplayName) is
        /// returned in the session's locale, and in the default locale for an
        /// unsupported one.
        /// </summary>
        [Test]
        [Property("Compliance", "LocaleId Handling | 9.5-003")]
        public async Task ServerNameIsReadInSessionLocaleAsync()
        {
            AssertText(await ReadAsync(s_german, ObjectIds.Server, Attributes.DisplayName).ConfigureAwait(false),
                "de-DE", "Referenzserver");
            AssertText(await ReadAsync(s_english, ObjectIds.Server, Attributes.DisplayName).ConfigureAwait(false),
                "en-US", "Reference Server");
            AssertText(await ReadAsync(s_unsupported, ObjectIds.Server, Attributes.DisplayName).ConfigureAwait(false),
                "en-US", "Reference Server");
        }

        /// <summary>
        /// 9.5-004: a writable LocalizedText variable takes values in the
        /// session's locale, and a session of that locale reads them back.
        /// </summary>
        [Test]
        [Property("Compliance", "LocaleId Handling | 9.5-004")]
        public async Task LocalizedValueIsWrittenAndReadBackAsync()
        {
            var nodeId = new NodeId("Scalar_Static_LocalizedText", m_ns);
            DataValue original = await ReadAsync(s_english, nodeId, Attributes.Value).ConfigureAwait(false);
            try
            {
                StatusCode written = await WriteAsync(s_german, nodeId, new LocalizedText("de-DE", "Hallo Welt"))
                    .ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(written), Is.True, written.ToString());
                AssertText(await ReadAsync(s_german, nodeId, Attributes.Value).ConfigureAwait(false), "de-DE", "Hallo Welt");

                written = await WriteAsync(s_english, nodeId, new LocalizedText("en-US", "Hello world"))
                    .ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(written), Is.True, written.ToString());
                AssertText(await ReadAsync(s_english, nodeId, Attributes.Value).ConfigureAwait(false), "en-US", "Hello world");
            }
            finally
            {
                await WriteAsync(s_english, nodeId, original.WrappedValue).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// 9.5-005: Browse returns DisplayNames in the session's locale and
        /// in the default locale for an unsupported one.
        /// </summary>
        [Test]
        [Property("Compliance", "LocaleId Handling | 9.5-005")]
        public async Task BrowseReturnsDisplayNamesInSessionLocaleAsync()
        {
            Assert.That(await BrowseServerDisplayNameAsync(s_german).ConfigureAwait(false),
                Is.EqualTo(new LocalizedText("de-DE", "Referenzserver")));
            Assert.That(await BrowseServerDisplayNameAsync(s_english).ConfigureAwait(false),
                Is.EqualTo(new LocalizedText("en-US", "Reference Server")));
            Assert.That(await BrowseServerDisplayNameAsync(s_unsupported).ConfigureAwait(false),
                Is.EqualTo(new LocalizedText("en-US", "Reference Server")));
        }

        /// <summary>
        /// 9.5-006: in a de-DE session a subscription that is not published
        /// for longer than its lifetime (MaxLifetimeCount x interval + 10 %)
        /// is closed by the server: the next Publish reports the timeout or
        /// that there is no subscription.
        /// </summary>
        [Test]
        [Property("Compliance", "LocaleId Handling | 9.5-006")]
        public async Task SubscriptionExpiresWithoutPublishInLocaleSessionAsync()
        {
            (RequestHeader header, SecureChannelContext context) = await m_server
                .CreateAndActivateSessionAsync(TestContext.CurrentContext.Test.Name, localeIds: s_german)
                .ConfigureAwait(false);
            try
            {
                var services = new ServerTestServices(m_server, context);
                CreateSubscriptionResponse created = await services
                    .CreateSubscriptionAsync(header, 100, 6, 2, 0, true, 0)
                    .ConfigureAwait(false);
                double lifetime = created.RevisedLifetimeCount * created.RevisedPublishingInterval;
                Assert.That(lifetime, Is.LessThanOrEqualTo(5000), "the test needs a short revised lifetime");
                await services.CreateMonitoredItemsAsync(header, created.SubscriptionId, TimestampsToReturn.Both,
                [
                    new MonitoredItemCreateRequest
                    {
                        ItemToMonitor = new ReadValueId
                        {
                            NodeId = VariableIds.Server_ServerStatus_CurrentTime,
                            AttributeId = Attributes.Value
                        },
                        MonitoringMode = MonitoringMode.Reporting,
                        RequestedParameters = new MonitoringParameters { ClientHandle = 1, SamplingInterval = 100, QueueSize = 1 }
                    }
                ]).ConfigureAwait(false);

                await Task.Delay(TimeSpan.FromMilliseconds((lifetime * 1.1) + 1000)).ConfigureAwait(false);

                Assert.That(m_server.CurrentInstance.SubscriptionManager!.GetSubscriptions(),
                    Has.None.Matches<ISubscription>(s => s!.Id == created.SubscriptionId),
                    "the server closed the subscription after its lifetime");
                StatusCode result = await PublishResultAsync(services, header).ConfigureAwait(false);
                Assert.That(result, Is.AnyOf(StatusCodes.BadTimeout, StatusCodes.BadNoSubscription),
                    "Publish reports the expired subscription");
            }
            finally
            {
                await m_server.CloseSessionAsync(context, header, CancellationToken.None).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// 9.5-007: an event's Message is delivered in the locale of each
        /// subscribing session, and in the default locale for an unsupported
        /// one.
        /// </summary>
        [Test]
        [Property("Compliance", "LocaleId Handling | 9.5-007")]
        public async Task EventMessageIsDeliveredInSessionLocaleAsync()
        {
            var sessions = new List<(ArrayOf<string> Locales, RequestHeader Header, ServerTestServices Services, uint Id)>();
            try
            {
                foreach (ArrayOf<string> locales in new[] { s_german, s_english, s_unsupported })
                {
                    (RequestHeader header, SecureChannelContext context) = await m_server
                        .CreateAndActivateSessionAsync(TestContext.CurrentContext.Test.Name, localeIds: locales)
                        .ConfigureAwait(false);
                    var services = new ServerTestServices(m_server, context);
                    uint id = await CreateEventSubscriptionAsync(services, header).ConfigureAwait(false);
                    sessions.Add((locales, header, services, id));
                }

                IServerInternal server = m_server.CurrentInstance;
                ISystemContext systemContext = server.DefaultSystemContext;
                var e = new BaseEventState(null);
                e.Initialize(systemContext, server.ServerObject, EventSeverity.Medium,
                    new LocalizedText(new TranslationInfo(kEventKey, "en-US", "Compliance event")));
                server.ReportEvent(systemContext, e);

                Assert.That(await ReadEventMessageAsync(sessions[0].Services, sessions[0].Header).ConfigureAwait(false),
                    Is.EqualTo(new LocalizedText("de-DE", "Konformitaetsereignis")));
                Assert.That(await ReadEventMessageAsync(sessions[1].Services, sessions[1].Header).ConfigureAwait(false),
                    Is.EqualTo(new LocalizedText("en-US", "Compliance event")));
                Assert.That(await ReadEventMessageAsync(sessions[2].Services, sessions[2].Header).ConfigureAwait(false),
                    Is.EqualTo(new LocalizedText("en-US", "Compliance event")));
            }
            finally
            {
                foreach ((_, RequestHeader header, ServerTestServices services, _) in sessions)
                {
                    await m_server.CloseSessionAsync(services.SecureChannelContext, header, CancellationToken.None)
                        .ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// 9.5-Err-001: a session that requests only an unsupported locale is
        /// activated, and localized texts come back in the default locale.
        /// </summary>
        [Test]
        [Property("Compliance", "LocaleId Handling | 9.5-Err-001")]
        public async Task UnsupportedLocaleFallsBackToDefaultLocaleAsync()
        {
            DataValue value = await ReadAsync(s_unsupported, ObjectIds.Server, Attributes.DisplayName)
                .ConfigureAwait(false);
            AssertText(value, "en-US", "Reference Server");
        }

        /// <summary>
        /// 9.5-Err-002: writing a LocalizedText in a locale the server does
        /// not support is either rejected with Bad_LocaleNotSupported or
        /// stored unchanged; it never corrupts the value.
        /// </summary>
        [Test]
        [Property("Compliance", "LocaleId Handling | 9.5-Err-002")]
        public async Task WriteInUnsupportedLocaleIsRejectedOrStoredUnchangedAsync()
        {
            var nodeId = new NodeId("Scalar_Static_LocalizedText", m_ns);
            DataValue original = await ReadAsync(s_english, nodeId, Attributes.Value).ConfigureAwait(false);
            try
            {
                StatusCode written = await WriteAsync(s_unsupported, nodeId, new LocalizedText("xx-XX", "xx text"))
                    .ConfigureAwait(false);
                if (written == StatusCodes.BadLocaleNotSupported)
                {
                    DataValue unchanged = await ReadAsync(s_english, nodeId, Attributes.Value).ConfigureAwait(false);
                    Assert.That(unchanged.WrappedValue, Is.EqualTo(original.WrappedValue));
                    return;
                }
                Assert.That(StatusCode.IsGood(written), Is.True, written.ToString());
                AssertText(await ReadAsync(s_unsupported, nodeId, Attributes.Value).ConfigureAwait(false), "xx-XX", "xx text");
            }
            finally
            {
                await WriteAsync(s_english, nodeId, original.WrappedValue).ConfigureAwait(false);
            }
        }

        private async Task<string?> ReadErrorTextAsync(ArrayOf<string> locales)
        {
            (RequestHeader header, SecureChannelContext context) = await m_server
                .CreateAndActivateSessionAsync(TestContext.CurrentContext.Test.Name, localeIds: locales)
                .ConfigureAwait(false);
            try
            {
                header.ReturnDiagnostics = (uint)DiagnosticsMasks.All;
                ReadResponse response = await m_server.ReadAsync(context, header, 0, TimestampsToReturn.Neither,
                    [new ReadValueId { NodeId = new NodeId("DoesNotExist", m_ns), AttributeId = Attributes.Value }],
                    RequestLifetime.None).ConfigureAwait(false);
                Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
                Assert.That(response.DiagnosticInfos.Count, Is.EqualTo(1), "operation diagnostics were requested");
                int index = response.DiagnosticInfos[0].LocalizedText;
                Assert.That(index, Is.GreaterThanOrEqualTo(0), "the diagnostics carry a localized text");
                return response.ResponseHeader.StringTable[index];
            }
            finally
            {
                header.ReturnDiagnostics = 0;
                await m_server.CloseSessionAsync(context, header, CancellationToken.None).ConfigureAwait(false);
            }
        }

        private async Task<DataValue> ReadAsync(ArrayOf<string> locales, NodeId nodeId, uint attributeId)
        {
            (RequestHeader header, SecureChannelContext context) = await m_server
                .CreateAndActivateSessionAsync(TestContext.CurrentContext.Test.Name, localeIds: locales)
                .ConfigureAwait(false);
            try
            {
                ReadResponse response = await m_server.ReadAsync(context, header, 0, TimestampsToReturn.Neither,
                    [new ReadValueId { NodeId = nodeId, AttributeId = attributeId }],
                    RequestLifetime.None).ConfigureAwait(false);
                return response.Results[0];
            }
            finally
            {
                await m_server.CloseSessionAsync(context, header, CancellationToken.None).ConfigureAwait(false);
            }
        }

        private async Task<StatusCode> WriteAsync(ArrayOf<string> locales, NodeId nodeId, Variant value)
        {
            (RequestHeader header, SecureChannelContext context) = await m_server
                .CreateAndActivateSessionAsync(TestContext.CurrentContext.Test.Name, localeIds: locales)
                .ConfigureAwait(false);
            try
            {
                WriteResponse response = await m_server.WriteAsync(context, header,
                    [new WriteValue { NodeId = nodeId, AttributeId = Attributes.Value, Value = new DataValue(value) }],
                    RequestLifetime.None).ConfigureAwait(false);
                return response.Results[0];
            }
            finally
            {
                await m_server.CloseSessionAsync(context, header, CancellationToken.None).ConfigureAwait(false);
            }
        }

        private async Task<LocalizedText> BrowseServerDisplayNameAsync(ArrayOf<string> locales)
        {
            (RequestHeader header, SecureChannelContext context) = await m_server
                .CreateAndActivateSessionAsync(TestContext.CurrentContext.Test.Name, localeIds: locales)
                .ConfigureAwait(false);
            try
            {
                BrowseResponse response = await m_server.BrowseAsync(context, header, null!, 0,
                [
                    new BrowseDescription
                    {
                        NodeId = ObjectIds.ObjectsFolder,
                        BrowseDirection = BrowseDirection.Forward,
                        ReferenceTypeId = ReferenceTypeIds.Organizes,
                        IncludeSubtypes = true,
                        ResultMask = (uint)BrowseResultMask.All
                    }
                ], RequestLifetime.None).ConfigureAwait(false);
                foreach (ReferenceDescription reference in response.Results[0].References)
                {
                    if (reference.NodeId == ObjectIds.Server)
                    {
                        return reference.DisplayName;
                    }
                }
                Assert.Fail("the Objects folder does not organize the Server object");
                return default;
            }
            finally
            {
                await m_server.CloseSessionAsync(context, header, CancellationToken.None).ConfigureAwait(false);
            }
        }

        private static async Task<uint> CreateEventSubscriptionAsync(ServerTestServices services, RequestHeader header)
        {
            CreateSubscriptionResponse created = await services
                .CreateSubscriptionAsync(header, 100, 100, 10, 0, true, 0)
                .ConfigureAwait(false);
            var filter = new EventFilter();
            filter.AddSelectClause(ObjectTypeIds.BaseEventType, QualifiedName.From(BrowseNames.Message));
            CreateMonitoredItemsResponse items = await services.CreateMonitoredItemsAsync(header,
                created.SubscriptionId, TimestampsToReturn.Both,
            [
                new MonitoredItemCreateRequest
                {
                    ItemToMonitor = new ReadValueId { NodeId = ObjectIds.Server, AttributeId = Attributes.EventNotifier },
                    MonitoringMode = MonitoringMode.Reporting,
                    RequestedParameters = new MonitoringParameters
                    {
                        ClientHandle = 1,
                        SamplingInterval = 0,
                        QueueSize = 100,
                        Filter = new ExtensionObject(filter)
                    }
                }
            ]).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(items.Results[0].StatusCode), Is.True, items.Results[0].StatusCode.ToString());
            return created.SubscriptionId;
        }

        private static async Task<LocalizedText> ReadEventMessageAsync(ServerTestServices services, RequestHeader header)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (true)
            {
                PublishResponse response = await services.PublishAsync(header, default, cts.Token).ConfigureAwait(false);
                foreach (ExtensionObject data in response.NotificationMessage.NotificationData)
                {
                    if (data.TryGetValue(out EventNotificationList? events) && events!.Events.Count > 0)
                    {
                        Assert.That(events.Events[0].EventFields[0].TryGetValue(out LocalizedText message), Is.True);
                        return message;
                    }
                }
            }
        }

        private static async Task<StatusCode> PublishResultAsync(ServerTestServices services, RequestHeader header)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                PublishResponse response = await services.PublishAsync(header, default, cts.Token).ConfigureAwait(false);
                foreach (ExtensionObject data in response.NotificationMessage.NotificationData)
                {
                    if (data.TryGetValue(out StatusChangeNotification? change))
                    {
                        return change!.Status;
                    }
                }
                return response.ResponseHeader.ServiceResult;
            }
            catch (ServiceResultException sre)
            {
                return sre.StatusCode;
            }
        }

        private static void AssertText(DataValue value, string locale, string text)
        {
            Assert.That(StatusCode.IsGood(value.StatusCode), Is.True, value.StatusCode.ToString());
            Assert.That(value.WrappedValue.TryGetValue(out LocalizedText result), Is.True);
            Assert.That(result.Locale, Is.EqualTo(locale));
            Assert.That(result.Text, Is.EqualTo(text));
        }
    }
}
