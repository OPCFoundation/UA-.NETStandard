// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Server;
using ISession = Opc.Ua.Client.ISession;

namespace Opc.Ua.History.Tests
{
    /// <summary>
    /// Compliance tests (suite 3335) for the CU "A &amp; C CertificateExpiration": the
    /// CertificateExpired alarm of the DefaultApplicationGroup when the application certificate
    /// of the server is replaced through the push model (OPC 10000-9 5.8.24.7, OPC 10000-12 7.8.3).
    /// </summary>
    /// <remarks>
    /// The certificates are only written to the private PKI folder of this fixture. Confirm is
    /// optional and not part of the alarm by default, so the fixture adds it to the instance.
    /// </remarks>
    [TestFixture]
    [Category("Conformance")]
    [Category("AlarmsAndConditions")]
    [NonParallelizable]
    public class CertificateExpirationAlarmComplianceTests : TestFixture
    {
        private const string ActiveId = "ActiveState/Id";
        private const string AckedId = "AckedState/Id";
        private const string ConfirmedId = "ConfirmedState/Id";
        private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(60);

        private NodeId m_alarmId;
        private List<Field> m_fields = null!;
        private bool m_replaced;

        [OneTimeSetUp]
        public async Task AlarmSetUpAsync()
        {
            // the client connects to a server with an expired certificate to replace it.
            ClientFixture.Config.CertificateManager!.AcceptError =
                (_, error) => error.StatusCode == StatusCodes.BadCertificateTimeInvalid ||
                    error.StatusCode == StatusCodes.BadCertificateUntrusted;

            m_alarmId = await FindAsync(
                ObjectIds.ServerConfiguration_CertificateGroups_DefaultApplicationGroup,
                BrowseNames.CertificateExpired).ConfigureAwait(false);
            await AddConfirmAsync().ConfigureAwait(false);
            m_fields = await GetFieldsAsync().ConfigureAwait(false);
        }

        [TearDown]
        public async Task RestoreCertificateAsync()
        {
            if (m_replaced)
            {
                using Certificate certificate = CreateCertificate(DateTime.UtcNow.AddYears(1));
                await LoadCertificateAsync(certificate).ConfigureAwait(false);
                m_replaced = false;
            }
        }

        /// <summary>
        /// A filter with all mandatory and optional fields of the type delivers every mandatory
        /// field, and each field has the DataType and ValueRank of its declaration.
        /// </summary>
        [Test]
        [Property("Compliance", "A & C CertificateExpiration | 001")]
        public async Task FilterWithAllFieldsDeliversTheDefinedDataTypesAsync()
        {
            string[] paths = [.. m_fields.Select(f => f.Path)];
            Assert.That(paths, Is.SupersetOf(s_typeFields));
            Assert.That(
                m_fields.Where(f => f.Mandatory).Select(f => f.Path),
                Is.SupersetOf(new[] { "EnabledState/Id", AckedId, ActiveId }));

            await using AlarmsAndConditionsEventProbe probe = await CreateProbeAsync().ConfigureAwait(false);
            using Certificate certificate = CreateCertificate(DateTime.UtcNow.AddDays(7));
            await LoadCertificateAsync(certificate).ConfigureAwait(false);
            Event e = await WaitForAsync(probe, e => e.Has(ActiveId, true), "activation").ConfigureAwait(false);

            var failures = new List<string>();
            for (int ii = 0; ii < m_fields.Count; ii++)
            {
                Field field = m_fields[ii];
                Variant value = e.Fields[ii + 1];
                if (value.TypeInfo.IsUnknown)
                {
                    if (field.Mandatory)
                    {
                        failures.Add($"{field.Path}: mandatory field is missing");
                    }
                    continue;
                }
                if (value.TypeInfo.BuiltInType != field.BuiltInType ||
                    value.TypeInfo.IsScalar != (field.ValueRank == ValueRanks.Scalar))
                {
                    failures.Add($"{field.Path}: {value.TypeInfo} instead of {field.BuiltInType}[{field.ValueRank}]");
                }
            }
            Assert.That(failures, Is.Empty, string.Join("; ", failures));

            Assert.Multiple(() =>
            {
                Assert.That(e.Get<NodeId>(BrowseNames.EventType),
                    Is.EqualTo(ObjectTypeIds.CertificateExpirationAlarmType));
                Assert.That(e.Get<NodeId>(BrowseNames.SourceNode),
                    Is.EqualTo(ObjectIds.ServerConfiguration_CertificateGroups_DefaultApplicationGroup));
                Assert.That(e.Get<ByteString>(BrowseNames.EventId).IsEmpty, Is.False);
                Assert.That(e.Get<string>(BrowseNames.ConditionName), Is.Not.Empty);
                Assert.That(e.Has(BrowseNames.Retain, true), Is.True);
                Assert.That(e.Get<DateTimeUtc>(BrowseNames.ExpirationDate),
                    Is.EqualTo((DateTimeUtc)certificate.NotAfter.ToUniversalTime()));
                Assert.That(e.Get<double>(BrowseNames.ExpirationLimit), Is.GreaterThan(0));
                Assert.That(e.Get<NodeId>(BrowseNames.CertificateType),
                    Is.EqualTo(ObjectTypeIds.RsaSha256ApplicationCertificateType));
                Assert.That(e.Get<ByteString>(BrowseNames.Certificate).ToArray(), Is.EqualTo(certificate.RawData));
            });
        }

        /// <summary>
        /// A certificate within the ExpirationLimit (or an expired one) raises the alarm. It is
        /// acknowledged and confirmed, and returns to normal once the certificate is renewed.
        /// </summary>
        /// <param name="remainingDays">The days until the certificate expires.</param>
        /// <param name="confirmOnType">Confirm with the Method of the type instead of the instance.</param>
        [TestCase(7, false)]
        [Property("Compliance", "A & C CertificateExpiration | 002")]
        public Task CertificateWithinExpirationLimitRaisesAlarmAsync(int remainingDays, bool confirmOnType)
        {
            return VerifyAlarmCycleAsync(remainingDays, confirmOnType);
        }

        /// <inheritdoc cref="CertificateWithinExpirationLimitRaisesAlarmAsync"/>
        [TestCase(-1, true)]
        [Property("Compliance", "A & C CertificateExpiration | 003")]
        public Task ExpiredCertificateRaisesAlarmAsync(int remainingDays, bool confirmOnType)
        {
            return VerifyAlarmCycleAsync(remainingDays, confirmOnType);
        }

        private async Task VerifyAlarmCycleAsync(int remainingDays, bool confirmOnType)
        {
            await using AlarmsAndConditionsEventProbe probe = await CreateProbeAsync().ConfigureAwait(false);

            // 1: the event is received when the certificate is loaded.
            using Certificate certificate = CreateCertificate(DateTime.UtcNow.AddDays(remainingDays));
            await LoadCertificateAsync(certificate).ConfigureAwait(false);
            Event raised = await WaitForAsync(probe, e => e.Has(ActiveId, true), "activation").ConfigureAwait(false);
            TimeSpan remaining = Remaining(raised);
            Assert.That(raised.Get<ByteString>(BrowseNames.Certificate).ToArray(), Is.EqualTo(certificate.RawData));
            Assert.That(remaining, Is.LessThan(Limit(raised)));
            Assert.That(remaining < TimeSpan.Zero, Is.EqualTo(remainingDays < 0), $"Remaining: {remaining}");
            Assert.That(raised.Has(AckedId, false), Is.True, "not acknowledged");
            Assert.That(raised.Has(ConfirmedId, false), Is.True, "not confirmed");
            Assert.That(raised.Has(BrowseNames.Retain, true), Is.True, "Retain of the active alarm");

            // 2 and 3: acknowledge and confirm.
            NodeId acknowledge = await FindAsync(m_alarmId, BrowseNames.Acknowledge).ConfigureAwait(false);
            Assert.That(await CallAsync(acknowledge, raised).ConfigureAwait(false), Is.EqualTo(StatusCodes.Good));
            Event acknowledged = await WaitForAsync(probe, e => e.Has(AckedId, true), "acknowledge")
                .ConfigureAwait(false);
            Assert.That(acknowledged.Has(ConfirmedId, false), Is.True, "acknowledged, not confirmed");

            NodeId confirm = confirmOnType
                ? MethodIds.AcknowledgeableConditionType_Confirm
                : await FindAsync(m_alarmId, BrowseNames.Confirm).ConfigureAwait(false);
            Assert.That(await CallAsync(confirm, acknowledged).ConfigureAwait(false), Is.EqualTo(StatusCodes.Good));
            Event confirmed = await WaitForAsync(probe, e => e.Has(ConfirmedId, true), "confirm")
                .ConfigureAwait(false);
            Assert.That(confirmed.Has(ActiveId, true), Is.True, "active until the certificate is renewed");
            Assert.That(confirmed.Has(BrowseNames.Retain, true), Is.True, "Retain while active");

            // 4 and 5: the renewed certificate is outside the ExpirationLimit.
            using Certificate renewed = CreateCertificate(DateTime.UtcNow.AddYears(1));
            await LoadCertificateAsync(renewed).ConfigureAwait(false);
            Event normal = await WaitForAsync(probe, e => e.Has(ActiveId, false), "return to normal")
                .ConfigureAwait(false);
            m_replaced = false;
            Assert.That(Remaining(normal), Is.GreaterThan(Limit(normal)));
            Assert.That(normal.Get<ByteString>(BrowseNames.Certificate).ToArray(),
                Is.Not.EqualTo(certificate.RawData));
            Assert.That(normal.Has(BrowseNames.Retain, false), Is.True, "Retain after the return to normal");
        }

        private static TimeSpan Remaining(Event e)
        {
            return (DateTime)e.Get<DateTimeUtc>(BrowseNames.ExpirationDate) -
                (DateTime)e.Get<DateTimeUtc>(BrowseNames.Time);
        }

        private static TimeSpan Limit(Event e)
        {
            return TimeSpan.FromMilliseconds(e.Get<double>(BrowseNames.ExpirationLimit));
        }

        /// <summary>
        /// Adds the optional ConfirmedState and Confirm to the alarm of the server.
        /// </summary>
        private async Task AddConfirmAsync()
        {
            IServerInternal server = ReferenceServer.CurrentInstance;
            var alarm = (CertificateExpirationAlarmState)(await server.NodeManager
                .FindNodeInAddressSpaceAsync(m_alarmId).ConfigureAwait(false))!;
            IAddressSpaceEditor editor = server.NodeManager.AsyncNodeManagers
                .OfType<IAddressSpaceEditorProvider>()
                .Select(p => p.AddressSpace)
                .First(a => ReferenceEquals(a.Find(m_alarmId), alarm));
            ServerSystemContext context = server.DefaultSystemContext;
            alarm.AddConfirmedState(context).AddConfirm(context);
            // binds the handler of the new Method and sets the initial state again, like the server
            // does when it creates the alarm.
            string sourceName = alarm.SourceName!.Value!;
            alarm.Create(context, alarm.NodeId, alarm.BrowseName, alarm.DisplayName, assignNodeIds: false);
            alarm.EventNotifier |= EventNotifiers.SubscribeToEvents;
            var group = (CertificateGroupState)(await server.NodeManager.FindNodeInAddressSpaceAsync(
                ObjectIds.ServerConfiguration_CertificateGroups_DefaultApplicationGroup).ConfigureAwait(false))!;
            Assert.That(group.CertificateExpired, Is.SameAs(alarm));
            new CertificateGroupAlarmMonitor(
                group,
                sourceName,
                TimeProvider.System,
                Telemetry.CreateLogger<CertificateExpirationAlarmComplianceTests>()).InitializeQuiet(context);
            await editor.AddNodeAsync(alarm.ConfirmedState!).ConfigureAwait(false);
            await editor.AddNodeAsync(alarm.Confirm!).ConfigureAwait(false);
        }

        /// <summary>
        /// Replaces the RSA application certificate of the server like a certificate manager does.
        /// </summary>
        private async Task LoadCertificateAsync(Certificate certificate)
        {
            ISession admin = await ConnectAsSysAdminAsync().ConfigureAwait(false);
            try
            {
                Assert.That(admin.Endpoint.SecurityMode, Is.EqualTo(MessageSecurityMode.SignAndEncrypt));
                CallMethodResult update = await CallAsync(
                    admin,
                    MethodIds.ServerConfiguration_UpdateCertificate,
                    new Variant(ObjectIds.ServerConfiguration_CertificateGroups_DefaultApplicationGroup),
                    new Variant(ObjectTypeIds.RsaSha256ApplicationCertificateType),
                    new Variant(certificate.RawData.ToByteString()),
                    new Variant(Array.Empty<ByteString>().ToArrayOf()),
                    new Variant("PFX"),
                    new Variant(certificate.Export(X509ContentType.Pfx).ToByteString())).ConfigureAwait(false);
                Assert.That(update.StatusCode, Is.EqualTo(StatusCodes.Good), "UpdateCertificate");
                m_replaced = true;
                CallMethodResult apply = await CallAsync(admin, MethodIds.ServerConfiguration_ApplyChanges)
                    .ConfigureAwait(false);
                Assert.That(apply.StatusCode, Is.EqualTo(StatusCodes.Good), "ApplyChanges");
            }
            finally
            {
                // the server closes the channel after ApplyChanges.
                admin.Dispose();
            }

            // the channel of the observing Session is closed too; its Subscription keeps the events.
            var configuration = (ServerConfigurationService)ReferenceServer.CurrentInstance.ServerConfiguration!;
            await configuration.PushConfiguration.ApplyChanges.PendingApplyChangesTask.ConfigureAwait(false);
            await Session.ReconnectAsync(null, null, CancellationToken.None).ConfigureAwait(false);
        }

        private static async Task<CallMethodResult> CallAsync(
            ISession session,
            NodeId methodId,
            params Variant[] arguments)
        {
            CallResponse response = await session.CallAsync(
                null,
                [
                    new CallMethodRequest
                    {
                        ObjectId = ObjectIds.ServerConfiguration,
                        MethodId = methodId,
                        InputArguments = arguments.ToArrayOf()
                    }
                ],
                CancellationToken.None).ConfigureAwait(false);
            return response.Results[0];
        }

        private Certificate CreateCertificate(DateTime notAfter)
        {
            string subject = ServerFixture.Config.SecurityConfiguration.ApplicationCertificates.ToArray()!
                .First(c => c.CertificateType == ObjectTypeIds.RsaSha256ApplicationCertificateType)
                .SubjectName!;
            return CertificateBuilder.Create(subject)
                .SetNotBefore(DateTime.UtcNow.AddDays(-30))
                .SetNotAfter(notAfter)
                .AddExtension(new X509SubjectAltNameExtension(
                    ServerFixture.Config.ApplicationUri!,
                    ["localhost", Utils.GetHostName()]))
                .SetRSAKeySize(2048)
                .CreateForRSA();
        }

        private async Task<StatusCode> CallAsync(NodeId methodId, Event e)
        {
            CallResponse response = await Session.CallAsync(
                null,
                [
                    new CallMethodRequest
                    {
                        ObjectId = m_alarmId,
                        MethodId = methodId,
                        InputArguments =
                        [
                            new Variant(e.Get<ByteString>(BrowseNames.EventId)),
                            new Variant(new LocalizedText("en", "Certificate expiration"))
                        ]
                    }
                ],
                CancellationToken.None).ConfigureAwait(false);
            return response.Results[0].StatusCode;
        }

        private async Task<AlarmsAndConditionsEventProbe> CreateProbeAsync()
        {
            var where = new ContentFilter();
            where.Push(
                FilterOperator.OfType,
                new Variant(ObjectTypeIds.CertificateExpirationAlarmType));
            AlarmsAndConditionsEventProbe probe = await AlarmsAndConditionsEventProbe.CreateAsync(
                Session,
                new EventFilter
                {
                    SelectClauses = m_fields
                        .Select(f => f.Operand)
                        .Prepend(AlarmsAndConditionsEventProbe.SelectConditionId())
                        .ToArray()
                        .ToArrayOf(),
                    WhereClause = where
                }).ConfigureAwait(false);
            MonitoredItemCreateResult result = probe.Results[0];
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
            if (result.FilterResult.TryGetValue(out EventFilterResult? filterResult))
            {
                Assert.That(
                    filterResult!.SelectClauseResults.ToArray() ?? [],
                    Has.None.Matches<StatusCode>(s => StatusCode.IsBad(s)));
            }
            return probe;
        }

        /// <summary>
        /// Waits for the first event of the alarm that satisfies the condition.
        /// </summary>
        private async Task<Event> WaitForAsync(
            AlarmsAndConditionsEventProbe probe,
            Func<Event, bool> condition,
            string description)
        {
            Event? found = null;
            await probe.WaitForAsync(
                p =>
                {
                    found = p.Events(0)
                        .Where(e => e[0].TryGetValue(out NodeId conditionId) && conditionId == m_alarmId)
                        .Select(e => new Event(e, m_fields))
                        .FirstOrDefault(condition);
                    return found != null;
                },
                s_timeout).ConfigureAwait(false);
            Assert.That(found, Is.Not.Null, $"No event for the {description}.");
            return found!;
        }

        /// <summary>
        /// All fields of the type and its supertypes with their declared DataType.
        /// </summary>
        private async Task<List<Field>> GetFieldsAsync()
        {
            var fields = new List<Field>();
            var visited = new HashSet<string>(StringComparer.Ordinal);
            NodeId typeId = ObjectTypeIds.CertificateExpirationAlarmType;
            while (true)
            {
                await AddFieldsAsync(typeId, [], true).ConfigureAwait(false);
                if (typeId == ObjectTypeIds.BaseEventType)
                {
                    return fields;
                }
                typeId = ToNodeId((await BrowseAsync(
                    typeId, ReferenceTypeIds.HasSubtype, BrowseDirection.Inverse).ConfigureAwait(false))[0].NodeId);
            }

            async Task AddFieldsAsync(NodeId parentId, string[] parentPath, bool parentMandatory)
            {
                foreach (ReferenceDescription child in await BrowseAsync(
                    parentId, ReferenceTypeIds.Aggregates, BrowseDirection.Forward).ConfigureAwait(false))
                {
                    string[] path = [.. parentPath, child.BrowseName.Name!];
                    // the Properties of Methods are not event fields.
                    if (child.NodeClass != NodeClass.Variable || !visited.Add(string.Join("/", path)))
                    {
                        continue;
                    }
                    NodeId nodeId = ToNodeId(child.NodeId);
                    ReadResponse read = await Session.ReadAsync(
                        null,
                        0,
                        TimestampsToReturn.Neither,
                        [
                            new ReadValueId { NodeId = nodeId, AttributeId = Attributes.DataType },
                            new ReadValueId { NodeId = nodeId, AttributeId = Attributes.ValueRank }
                        ],
                        CancellationToken.None).ConfigureAwait(false);
                    ReferenceDescription[] rule = await BrowseAsync(
                        nodeId, ReferenceTypeIds.HasModellingRule, BrowseDirection.Forward).ConfigureAwait(false);
                    // a mandatory field of an optional parent is only there if the parent is.
                    bool mandatory = parentMandatory &&
                        rule.Any(r => ToNodeId(r.NodeId) == ObjectIds.ModellingRule_Mandatory);
                    fields.Add(new Field(
                        string.Join("/", path),
                        mandatory,
                        TypeInfo.GetBuiltInType(
                            read.Results[0].WrappedValue.GetNodeId(), ReferenceServer.CurrentInstance.TypeTree),
                        read.Results[1].WrappedValue.GetInt32(),
                        AlarmsAndConditionsEventProbe.Select(typeId, path)));
                    await AddFieldsAsync(nodeId, path, mandatory).ConfigureAwait(false);
                }
            }
        }

        private async Task<NodeId> FindAsync(NodeId parentId, string browseName)
        {
            ReferenceDescription[] children = await BrowseAsync(
                parentId, ReferenceTypeIds.HierarchicalReferences, BrowseDirection.Forward).ConfigureAwait(false);
            ReferenceDescription? child = children.FirstOrDefault(r => r.BrowseName.Name == browseName);
            Assert.That(child, Is.Not.Null, $"{parentId} must have {browseName}.");
            return ToNodeId(child!.NodeId);
        }

        private async Task<ReferenceDescription[]> BrowseAsync(
            NodeId nodeId,
            NodeId referenceTypeId,
            BrowseDirection direction)
        {
            BrowseResponse response = await Session.BrowseAsync(
                null,
                null,
                0,
                [
                    new BrowseDescription
                    {
                        NodeId = nodeId,
                        BrowseDirection = direction,
                        ReferenceTypeId = referenceTypeId,
                        IncludeSubtypes = true,
                        ResultMask = (uint)BrowseResultMask.All
                    }
                ],
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good), $"Browse {nodeId}");
            Assert.That(response.Results[0].ContinuationPoint.IsEmpty, Is.True);
            return response.Results[0].References.ToArray() ?? [];
        }

        private static readonly string[] s_typeFields =
        [
            BrowseNames.ExpirationDate, BrowseNames.ExpirationLimit,
            BrowseNames.CertificateType, BrowseNames.Certificate,
            BrowseNames.EventId, BrowseNames.EventType, BrowseNames.SourceNode, BrowseNames.SourceName,
            BrowseNames.Time, BrowseNames.ReceiveTime, BrowseNames.Message, BrowseNames.Severity,
            BrowseNames.ConditionName, BrowseNames.Retain, BrowseNames.NormalState, BrowseNames.InputNode,
            ActiveId, AckedId, ConfirmedId, "EnabledState/Id"
        ];

        private sealed record Field(
            string Path,
            bool Mandatory,
            BuiltInType BuiltInType,
            int ValueRank,
            SimpleAttributeOperand Operand);

        /// <summary>
        /// The fields of one event; the first one is the ConditionId.
        /// </summary>
        private sealed class Event(ArrayOf<Variant> fields, List<Field> definitions)
        {
            public ArrayOf<Variant> Fields { get; } = fields;

            public bool Has(string path, bool expected)
            {
                return Value(path).TryGetValue(out bool value) && value == expected;
            }

            public T Get<T>(string path)
            {
                Variant value = Value(path);
                Assert.That(value.IsNull, Is.False, $"{path} must have a value.");
                return (T)value.AsBoxedObject()!;
            }

            private Variant Value(string path)
            {
                return Fields[definitions.FindIndex(d => d.Path == path) + 1];
            }
        }
    }
}
