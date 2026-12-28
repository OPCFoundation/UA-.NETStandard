// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Opc.Ua.Gds.Server;
using Opc.Ua.Gds.Server.Database.Linq;
using Opc.Ua.Gds.Server.Onboarding;
using Opc.Ua.Tests;

namespace Opc.Ua.Gds.Tests
{
    /// <summary>
    /// Tests the import of LDS registrations with a fake LocalDiscoveryServer
    /// and the in-box applications database.
    /// </summary>
    [TestFixture]
    [Category("GDS")]
    [Category("LdsImport")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    public sealed class LdsRegistrationImporterTests
    {
        private const string LdsA = "opc.tcp://lds-a:4840";
        private const string LdsB = "opc.tcp://lds-b:4840";
        private const string AppUri = "urn:test:server1";

        [SetUp]
        public void SetUp()
        {
            m_logs = new RecordingLoggerProvider();
            m_telemetry = DefaultTelemetry.Create(builder => builder.AddProvider(m_logs));
            m_database = new LinqApplicationsDatabase { NamespaceIndex = 3 };
            m_reader = new FakeReader();
            m_directory = Path.Combine(Path.GetTempPath(), "lds-import-" + Guid.NewGuid().ToString("N"));
        }

        [TearDown]
        public void TearDown()
        {
            foreach (LdsRegistrationImporter importer in m_importers)
            {
                importer.Dispose();
            }
            m_importers.Clear();
            (m_telemetry as IDisposable)?.Dispose();
            m_logs.Dispose();
            if (Directory.Exists(m_directory))
            {
                Directory.Delete(m_directory, true);
            }
        }

        [Test]
        public async Task NewServerIsOnlyRegisteredAfterApprovalAsync()
        {
            LdsRegistrationImporter importer = CreateImporter();
            var changed = new List<ApplicationRecordDataType>();
            importer.RecordChanged = (record, _) =>
            {
                changed.Add(record);
                return default;
            };
            m_reader.Set(LdsA, Server(AppUri, "DA"));
            await importer.RefreshAsync().ConfigureAwait(false);

            PendingLdsRegistration pending = Single(importer);
            Assert.That(pending.ApplicationUri, Is.EqualTo(AppUri));
            Assert.That(pending.ApplicationId.IsNull, Is.True);
            Assert.That(pending.HasConflict, Is.False);
            Assert.That(pending.DiscoveryServerUrls.ToArray(), Is.EqualTo(Strings(LdsA)));
            Assert.That(m_database.FindApplications(AppUri), Is.Empty);
            Assert.That(changed, Is.Empty);

            NodeId id = await importer.ApproveAsync(pending).ConfigureAwait(false);

            ApplicationRecordDataType record = m_database.FindApplications(AppUri).Single();
            Assert.That(record.ApplicationId, Is.EqualTo(id));
            Assert.That(record.ProductUri, Is.EqualTo("urn:test:product"));
            Assert.That(record.ServerCapabilities.ToArray(), Is.EqualTo(Strings("DA")));
            Assert.That(changed.Single().ApplicationId, Is.EqualTo(id));
            Assert.That(importer.PendingRegistrations.Count, Is.Zero);
            await importer.RefreshAsync().ConfigureAwait(false);
            Assert.That(importer.PendingRegistrations.Count, Is.Zero);
        }

        [Test]
        public async Task ApprovalOnlyCoversTheReviewedContentAsync()
        {
            LdsRegistrationImporter importer = CreateImporter();
            m_reader.Set(LdsA, Server(AppUri));
            await importer.RefreshAsync().ConfigureAwait(false);
            PendingLdsRegistration reviewed = Single(importer);

            m_reader.Set(LdsA, Server(AppUri, url: "opc.tcp://attacker:4840"));
            await importer.RefreshAsync().ConfigureAwait(false);

            ServiceResultException ex = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await importer.ApproveAsync(reviewed).ConfigureAwait(false)).ConfigureAwait(false))!;
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadNotFound));
            Assert.That(importer.Reject(reviewed), Is.False);
            Assert.That(m_database.FindApplications(AppUri), Is.Empty);
            Assert.That(Single(importer).Application.DiscoveryUrls[0], Is.EqualTo("opc.tcp://attacker:4840"));
        }

        [Test]
        public async Task ChangingTheReturnedRecordDoesNotChangeWhatIsApprovedAsync()
        {
            LdsRegistrationImporter importer = CreateImporter();
            m_reader.Set(LdsA, Server(AppUri));
            await importer.RefreshAsync().ConfigureAwait(false);
            PendingLdsRegistration pending = Single(importer);
            pending.Application.ProductUri = "urn:changed";

            await importer.ApproveAsync(pending).ConfigureAwait(false);

            Assert.That(m_database.FindApplications(AppUri).Single().ProductUri, Is.EqualTo("urn:test:product"));
        }

        [Test]
        public async Task ServerRemovedFromTheLdsIsNoLongerPendingButStaysRegisteredAsync()
        {
            LdsRegistrationImporter importer = CreateImporter();
            m_reader.Set(LdsA, Server(AppUri), Server("urn:test:server2"));
            await importer.RefreshAsync().ConfigureAwait(false);
            await importer.ApproveAsync(Find(importer, AppUri)).ConfigureAwait(false);

            m_reader.Set(LdsA);
            await importer.RefreshAsync().ConfigureAwait(false);

            Assert.That(importer.PendingRegistrations.Count, Is.Zero);
            Assert.That(m_database.FindApplications(AppUri), Has.Length.EqualTo(1));
        }

        [Test]
        public async Task UnregisteredServerIsOfferedAgainWhileTheLdsListsItAsync()
        {
            LdsRegistrationImporter importer = CreateImporter();
            m_reader.Set(LdsA, Server(AppUri));
            await importer.RefreshAsync().ConfigureAwait(false);
            NodeId id = await importer.ApproveAsync(Single(importer)).ConfigureAwait(false);

            LdsRegistrationImporter.Maintain(m_database, AppUri, () =>
            {
                m_database.UnregisterApplication(id);
                return true;
            });

            Assert.That(Single(importer).ApplicationId.IsNull, Is.True);
        }

        [Test]
        public async Task RejectedServerIsOfferedAgainAfterItChangedOrWasRemovedAsync()
        {
            LdsRegistrationImporter importer = CreateImporter();
            m_reader.Set(LdsA, Server(AppUri));
            await importer.RefreshAsync().ConfigureAwait(false);
            Assert.That(importer.Reject(Single(importer)), Is.True);
            await importer.RefreshAsync().ConfigureAwait(false);
            Assert.That(importer.PendingRegistrations.Count, Is.Zero);

            m_reader.Set(LdsA, Server(AppUri, "HD"));
            await importer.RefreshAsync().ConfigureAwait(false);
            Assert.That(importer.Reject(Single(importer)), Is.True);

            m_reader.Fail(LdsA);
            await importer.RefreshAsync().ConfigureAwait(false);
            m_reader.Set(LdsA, Server(AppUri, "HD"));
            await importer.RefreshAsync().ConfigureAwait(false);
            Assert.That(importer.PendingRegistrations.Count, Is.Zero, "An unreachable LDS removed nothing.");

            m_reader.Set(LdsA);
            await importer.RefreshAsync().ConfigureAwait(false);
            m_reader.Set(LdsA, Server(AppUri, "HD"));
            await importer.RefreshAsync().ConfigureAwait(false);
            Assert.That(Single(importer).ApplicationUri, Is.EqualTo(AppUri));
        }

        [Test]
        public async Task UnreachableLdsKeepsItsServersAndDoesNotAffectOthersAsync()
        {
            LdsRegistrationImporter importer = CreateImporter(c => c.DiscoveryServerUrls = [LdsA, LdsB]);
            m_reader.Set(LdsA, Server(AppUri));
            m_reader.Fail(LdsB);
            await importer.RefreshAsync().ConfigureAwait(false);
            Assert.That(Single(importer).ApplicationUri, Is.EqualTo(AppUri));

            m_reader.Fail(LdsA);
            m_reader.Set(LdsB, Server("urn:test:server2"));
            await importer.RefreshAsync().ConfigureAwait(false);
            await importer.RefreshAsync().ConfigureAwait(false);

            Assert.That(
                importer.PendingRegistrations.ToArray()!.Select(p => p.ApplicationUri),
                Is.EqualTo(Strings(AppUri, "urn:test:server2")));
            Assert.That(Count("could not be read"), Is.EqualTo(2), "Each outage is logged once.");
        }

        [Test]
        public async Task LdsThatDoesNotAnswerIsGivenUpAfterTheTimeoutAsync()
        {
            LdsRegistrationImporter importer = CreateImporter(c =>
            {
                c.DiscoveryServerUrls = [LdsA, LdsB];
                c.QueryTimeout = 200;
            });
            m_reader.Block(LdsA);
            m_reader.Set(LdsB, Server(AppUri));

            await importer.RefreshAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);

            Assert.That(Single(importer).ApplicationUri, Is.EqualTo(AppUri));
        }

        [Test]
        [CancelAfter(60_000)]
        public async Task RealReaderHonorsCancellationOfASilentHostAsync(CancellationToken ct)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                var reader = new LdsRegistrationReader(new ApplicationConfiguration(m_telemetry)
                {
                    TransportQuotas = new TransportQuotas()
                });
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(500);
                await Assert.ThatAsync(
                    async () => await reader.ReadAsync($"opc.tcp://127.0.0.1:{port}", 10, timeout.Token)
                        .AsTask().WaitAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false),
                    Throws.InstanceOf<Exception>().And.Not.InstanceOf<TimeoutException>()).ConfigureAwait(false);
            }
            finally
            {
                listener.Stop();
            }
        }

        [Test]
        [Property("Compliance", "GDS LDS-ME Connectivity | 005")]
        public async Task ServerOnSeveralLdsIsReportedAndRegisteredOnceAsync()
        {
            LdsRegistrationImporter importer = CreateImporter(c =>
            {
                c.DiscoveryServerUrls = [LdsA, LdsB];
                c.AutoApprove = true;
            });
            m_reader.Set(LdsA, Server(AppUri));
            m_reader.Set(LdsB, Server(AppUri));
            await importer.RefreshAsync().ConfigureAwait(false);
            await importer.RefreshAsync().ConfigureAwait(false);

            PendingLdsRegistration pending = Single(importer);
            Assert.That(pending.HasConflict, Is.True);
            Assert.That(pending.DiscoveryServerUrls.ToArray(), Is.EqualTo(Strings(LdsA, LdsB)));
            Assert.That(m_database.FindApplications(AppUri), Is.Empty, "A conflict is never approved automatically.");
            Assert.That(Count("ApplicationUri conflict"), Is.EqualTo(1));

            await importer.ApproveAsync(pending).ConfigureAwait(false);
            Assert.That(m_database.FindApplications(AppUri), Has.Length.EqualTo(1));
            Assert.That(importer.PendingRegistrations.Count, Is.Zero);
        }

        [Test]
        public async Task OneVariantOfAConflictingServerCanBeApprovedAsync()
        {
            LdsRegistrationImporter importer = CreateImporter(c => c.DiscoveryServerUrls = [LdsA, LdsB]);
            m_reader.Set(LdsA, Server(AppUri));
            m_reader.Set(LdsB, Server(AppUri, url: "opc.tcp://other:4840"));
            await importer.RefreshAsync().ConfigureAwait(false);

            PendingLdsRegistration[] pending = importer.PendingRegistrations.ToArray()!;
            Assert.That(pending, Has.Length.EqualTo(2));
            Assert.That(pending.All(p => p.HasConflict), Is.True);
            PendingLdsRegistration second = pending.Single(p => p.DiscoveryServerUrls[0] == LdsB);
            PendingLdsRegistration first = pending.Single(p => p.DiscoveryServerUrls[0] == LdsA);
            await importer.ApproveAsync(second).ConfigureAwait(false);
            await importer.RefreshAsync().ConfigureAwait(false);

            Assert.That(importer.PendingRegistrations.Count, Is.Zero);
            Assert.That(
                m_database.FindApplications(AppUri).Single().DiscoveryUrls[0], Is.EqualTo("opc.tcp://other:4840"));
            await Assert.ThrowsAsync<ServiceResultException>(
                async () => await importer.ApproveAsync(first).ConfigureAwait(false)).ConfigureAwait(false);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task DirectlyRegisteredRecordIsNeverChangedAsync(bool autoApprove)
        {
            ApplicationRecordDataType direct = Record(AppUri, "opc.tcp://direct:4840");
            NodeId id = m_database.RegisterApplication(direct);
            LdsRegistrationImporter importer = CreateImporter(c => c.AutoApprove = autoApprove);
            m_reader.Set(LdsA, Server(AppUri, url: "opc.tcp://attacker:4840"));

            await importer.RefreshAsync().ConfigureAwait(false);
            await importer.RefreshAsync().ConfigureAwait(false);

            Assert.That(importer.PendingRegistrations.Count, Is.Zero);
            ApplicationRecordDataType record = m_database.FindApplications(AppUri).Single();
            Assert.That(record.ApplicationId, Is.EqualTo(id));
            Assert.That(record.DiscoveryUrls[0], Is.EqualTo("opc.tcp://direct:4840"));
            Assert.That(Count("was not imported and is not changed"), Is.EqualTo(1));
        }

        [Test]
        public async Task ServerRegisteredDirectlyWhilePendingIsNotOverwrittenAsync()
        {
            LdsRegistrationImporter importer = CreateImporter();
            m_reader.Set(LdsA, Server(AppUri));
            await importer.RefreshAsync().ConfigureAwait(false);
            PendingLdsRegistration pending = Single(importer);
            m_database.RegisterApplication(Record(AppUri, "opc.tcp://direct:4840"));

            await Assert.ThrowsAsync<ServiceResultException>(
                async () => await importer.ApproveAsync(pending).ConfigureAwait(false)).ConfigureAwait(false);

            Assert.That(m_database.FindApplications(AppUri).Single().DiscoveryUrls[0],
                Is.EqualTo("opc.tcp://direct:4840"));
            Assert.That(importer.PendingRegistrations.Count, Is.Zero);
        }

        [Test]
        public async Task ChangedRegistrationOfAnImportedRecordNeedsApprovalAsync()
        {
            LdsRegistrationImporter importer = CreateImporter();
            m_reader.Set(LdsA, Server(AppUri, "DA"));
            await importer.RefreshAsync().ConfigureAwait(false);
            NodeId id = await importer.ApproveAsync(Single(importer)).ConfigureAwait(false);

            // No capabilities reported: not a change of its own, and the known ones are kept.
            m_reader.Set(LdsA, Server(AppUri));
            await importer.RefreshAsync().ConfigureAwait(false);
            Assert.That(importer.PendingRegistrations.Count, Is.Zero);

            m_reader.Set(LdsA, Server(AppUri, url: "opc.tcp://moved:4840"));
            await importer.RefreshAsync().ConfigureAwait(false);
            PendingLdsRegistration change = Single(importer);
            Assert.That(change.ApplicationId, Is.EqualTo(id));
            Assert.That(
                m_database.FindApplications(AppUri).Single().DiscoveryUrls[0],
                Is.EqualTo("opc.tcp://host:4840"));

            Assert.That(await importer.ApproveAsync(change).ConfigureAwait(false), Is.EqualTo(id));
            ApplicationRecordDataType record = m_database.FindApplications(AppUri).Single();
            Assert.That(record.DiscoveryUrls.ToArray(), Is.EqualTo(Strings("opc.tcp://moved:4840")));
            Assert.That(record.ServerCapabilities.ToArray(), Is.EqualTo(Strings("DA")));
        }

        [Test]
        public async Task RecordUpdatedWithTheGdsIsNoLongerChangedByTheImportAsync()
        {
            LdsRegistrationImporter importer = CreateImporter(c => c.AutoApprove = true);
            m_reader.Set(LdsA, Server(AppUri));
            await importer.RefreshAsync().ConfigureAwait(false);
            ApplicationRecordDataType record = m_database.FindApplications(AppUri).Single();
            record.DiscoveryUrls = ["opc.tcp://admin:4840"];
            LdsRegistrationImporter.Maintain(m_database, AppUri, () => m_database.UpdateApplication(record));

            await importer.RefreshAsync().ConfigureAwait(false);

            Assert.That(importer.PendingRegistrations.Count, Is.Zero);
            Assert.That(
                m_database.FindApplications(AppUri).Single().DiscoveryUrls[0],
                Is.EqualTo("opc.tcp://admin:4840"));
        }

        [Test]
        public async Task AutoApproveRegistersAndUpdatesFromTheSameLdsOnlyAsync()
        {
            LdsRegistrationImporter importer = CreateImporter(c =>
            {
                c.DiscoveryServerUrls = [LdsA, LdsB];
                c.AutoApprove = true;
            });
            m_reader.Set(LdsA, Server(AppUri));
            m_reader.Set(LdsB);
            await importer.RefreshAsync().ConfigureAwait(false);
            NodeId id = m_database.FindApplications(AppUri).Single().ApplicationId;

            m_reader.Set(LdsA, Server(AppUri, url: "opc.tcp://moved:4840"));
            await importer.RefreshAsync().ConfigureAwait(false);
            ApplicationRecordDataType moved = m_database.FindApplications(AppUri).Single();
            Assert.That(moved.ApplicationId, Is.EqualTo(id));
            Assert.That(moved.DiscoveryUrls[0], Is.EqualTo("opc.tcp://moved:4840"));

            // Another LDS must not take the record over.
            m_reader.Set(LdsA);
            m_reader.Set(LdsB, Server(AppUri, url: "opc.tcp://attacker:4840"));
            await importer.RefreshAsync().ConfigureAwait(false);
            Assert.That(
                m_database.FindApplications(AppUri).Single().DiscoveryUrls[0],
                Is.EqualTo("opc.tcp://moved:4840"));
            Assert.That(Single(importer).ApplicationId, Is.EqualTo(id));
        }

        [Test]
        public async Task AutoApproveStopsAtTheRecordLimitAsync()
        {
            LdsRegistrationImporter importer = CreateImporter(c =>
            {
                c.AutoApprove = true;
                c.MaxRecordsPerDiscoveryServer = 2;
            });
            m_reader.Set(LdsA, Server("urn:test:a"), Server("urn:test:b"));
            await importer.RefreshAsync().ConfigureAwait(false);
            m_reader.Set(LdsA, Server("urn:test:c"), Server("urn:test:d"));
            await importer.RefreshAsync().ConfigureAwait(false);

            Assert.That(m_database.FindApplications("urn:test:a"), Has.Length.EqualTo(1));
            Assert.That(m_database.FindApplications("urn:test:c"), Is.Empty);
            Assert.That(importer.PendingRegistrations.Count, Is.EqualTo(2));
        }

        [Test]
        public async Task DecisionsSurviveARestartWithAStateFileAsync()
        {
            string databasePath = Path.Combine(m_directory, "db.json");
            string statePath = Path.Combine(m_directory, "state", "lds.json");
            Directory.CreateDirectory(m_directory);
            m_database = new JsonApplicationsDatabase(databasePath) { NamespaceIndex = 3 };
            LdsRegistrationImporter importer = CreateImporter(c => c.StateStorePath = statePath);
            m_reader.Set(LdsA, Server(AppUri), Server("urn:test:rejected"), Server("urn:test:undecided"));
            await importer.RefreshAsync().ConfigureAwait(false);
            NodeId id = await importer.ApproveAsync(Find(importer, AppUri)).ConfigureAwait(false);
            importer.Reject(Find(importer, "urn:test:rejected"));

            // The namespace index of the GDS may change with its configuration.
            m_database = JsonApplicationsDatabase.Load(databasePath);
            m_database.NamespaceIndex = 5;
            LdsRegistrationImporter restarted = CreateImporter(c => c.StateStorePath = statePath);
            m_reader.Set(
                LdsA,
                Server(AppUri, url: "opc.tcp://moved:4840"),
                Server("urn:test:rejected"),
                Server("urn:test:undecided"));
            await restarted.RefreshAsync().ConfigureAwait(false);

            Assert.That(
                restarted.PendingRegistrations.ToArray()!.Select(p => p.ApplicationUri),
                Is.EqualTo(Strings(AppUri, "urn:test:undecided")));
            Assert.That(
                Find(restarted, AppUri).ApplicationId, Is.EqualTo(id.WithNamespaceIndex(5)),
                "The imported record is still known as one.");
        }

        [Test]
        public async Task WithoutAStateFileEarlierImportsCountAsDirectRecordsAsync()
        {
            LdsRegistrationImporter importer = CreateImporter();
            m_reader.Set(LdsA, Server(AppUri));
            await importer.RefreshAsync().ConfigureAwait(false);
            await importer.ApproveAsync(Single(importer)).ConfigureAwait(false);

            LdsRegistrationImporter restarted = CreateImporter(c => c.AutoApprove = true);
            m_reader.Set(LdsA, Server(AppUri, url: "opc.tcp://moved:4840"));
            await restarted.RefreshAsync().ConfigureAwait(false);

            Assert.That(restarted.PendingRegistrations.Count, Is.Zero);
            Assert.That(
                m_database.FindApplications(AppUri).Single().DiscoveryUrls[0],
                Is.EqualTo("opc.tcp://host:4840"));
        }

        [TestCase("{ not json")]
        [TestCase("")]
        [TestCase(" \r\n")]
        [TestCase("null")]
        [TestCase("{}")]
        [TestCase("{\"Imported\":null,\"Rejected\":[]}")]
        [TestCase("{\"Imported\":[null],\"Rejected\":[]}")]
        [TestCase("{\"Imported\":[{}],\"Rejected\":[]}")]
        [TestCase("{\"Imported\":[{\"DiscoveryServer\":\"a\",\"Reviewed\":false,\"Interrupted\":false," +
            "\"RecordFingerprint\":\"b\"}],\"Rejected\":[]}")]
        [TestCase("{\"Imported\":[{\"ApplicationUri\":\"urn:a\",\"DiscoveryServer\":\"a\"," +
            "\"Interrupted\":false,\"RecordFingerprint\":\"b\"}],\"Rejected\":[]}")]
        [TestCase("{\"Imported\":[{\"ApplicationUri\":\"urn:a\",\"DiscoveryServer\":\"a\"," +
            "\"Reviewed\":false,\"Interrupted\":false}],\"Rejected\":[]}")]
        [TestCase("{\"Imported\":[],\"Rejected\":[{}]}")]
        public async Task UnreadableStateFileStopsOnlyTheImportAsync(string content)
        {
            Directory.CreateDirectory(m_directory);
            string statePath = StatePath();
            File.WriteAllText(statePath, content);
            NodeId unknown = m_database.RegisterApplication(Record("urn:test:unknown", "opc.tcp://unknown:4840"));
            LdsRegistrationImporter importer = CreateImporter(c => c.StateStorePath = statePath);
            importer.Start(() => true);

            ServiceResultException ex = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await importer.RefreshAsync().ConfigureAwait(false)).ConfigureAwait(false))!;
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
            Assert.That(Count("could not be started"), Is.EqualTo(1));
            Assert.That(m_reader.Urls, Is.Empty);

            // Nobody can tell whether an administrator approved the earlier records.
            Assert.That(importer.GetReviewedApplication(unknown), Is.Null);
            NodeId direct = LdsRegistrationImporter.Maintain(
                m_database,
                "urn:test:new",
                () => m_database.RegisterApplication(Record("urn:test:new", "opc.tcp://new:4840")));
            Assert.That(importer.GetReviewedApplication(direct), Is.Not.Null);
            Assert.That(File.ReadAllText(statePath), Is.EqualTo(content), "The file is kept for a repair.");
        }

#if NET8_0_OR_GREATER
        [Test]
        public async Task StateIsSavedThroughASymbolicLinkAsync()
        {
            string target = Path.Combine(m_directory, "volume", "lds.json");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            try
            {
                File.CreateSymbolicLink(StatePath(), target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Assert.Ignore("Creating a symbolic link is not permitted: " + ex.Message);
            }
            LdsRegistrationImporter importer = CreateImporter(c => c.AutoApprove = true);

            // The first save creates the target, the second one replaces it.
            m_reader.Set(LdsA, Server(AppUri));
            await importer.RefreshAsync().ConfigureAwait(false);
            m_reader.Set(LdsA, Server(AppUri), Server("urn:test:server2"));
            await importer.RefreshAsync().ConfigureAwait(false);

            Assert.That(new FileInfo(StatePath()).LinkTarget, Is.EqualTo(target));
            Assert.That(
                LdsImportState.Load(target).Imported.Select(i => i.ApplicationUri),
                Is.EquivalentTo(Strings(AppUri, "urn:test:server2")));
        }
#endif

        [Test]
        public async Task AutoApproveNeedsAStateFileAsync()
        {
            using var importer = new LdsRegistrationImporter(
                new LdsImportConfiguration { DiscoveryServerUrls = [LdsA], AutoApprove = true },
                m_database,
                m_telemetry)
            {
                Reader = m_reader
            };
            m_reader.Set(LdsA, Server(AppUri));
            await importer.RefreshAsync().ConfigureAwait(false);

            Assert.That(Single(importer).ApplicationUri, Is.EqualTo(AppUri));
            Assert.That(m_database.FindApplications(AppUri), Is.Empty);
            Assert.That(Count("AutoApprove is ignored"), Is.EqualTo(1));
        }

        [Test]
        public async Task NothingIsRegisteredWithoutApprovalWhileTheStateCannotBeSavedAsync()
        {
            LdsRegistrationImporter importer = CreateImporter(c => c.AutoApprove = true);
            m_reader.Set(LdsA, Server(AppUri));
            BlockStateFile();
            await importer.RefreshAsync().ConfigureAwait(false);
            Assert.That(m_database.FindApplications(AppUri), Is.Empty);
            Assert.That(Single(importer).ApplicationUri, Is.EqualTo(AppUri));

            UnblockStateFile();
            await importer.RefreshAsync().ConfigureAwait(false);
            Assert.That(m_database.FindApplications(AppUri), Has.Length.EqualTo(1));
            Assert.That(importer.PendingRegistrations.Count, Is.Zero);
        }

        [Test]
        public async Task UrlsOfARecordAreOnlyUsedAfterAnAdministratorAcceptedItAsync()
        {
            LdsRegistrationImporter importer = CreateImporter(c => c.AutoApprove = true);
            m_reader.Set(LdsA, Server(AppUri, "ALIAS"));
            await importer.RefreshAsync().ConfigureAwait(false);
            ApplicationRecordDataType record = m_database.FindApplications(AppUri).Single();
            Assert.That(importer.GetReviewedApplication(record.ApplicationId), Is.Null);

            LdsRegistrationImporter restarted = CreateImporter(c => c.AutoApprove = true);
            Assert.That(restarted.GetReviewedApplication(record.ApplicationId), Is.Null);
            LdsRegistrationImporter.Maintain(m_database, AppUri, () => m_database.UpdateApplication(record));
            Assert.That(restarted.GetReviewedApplication(record.ApplicationId), Is.Not.Null);
        }

        [Test]
        public async Task ApprovedRecordChangedWithoutApprovalIsNoLongerReviewedAsync()
        {
            LdsRegistrationImporter importer = CreateImporter(c => c.StateStorePath = StatePath());
            m_reader.Set(LdsA, Server(AppUri, "ALIAS"));
            await importer.RefreshAsync().ConfigureAwait(false);
            NodeId id = await importer.ApproveAsync(Single(importer)).ConfigureAwait(false);
            Assert.That(importer.GetReviewedApplication(id), Is.Not.Null);

            LdsRegistrationImporter automatic = CreateImporter(c => c.AutoApprove = true);
            Assert.That(automatic.GetReviewedApplication(id), Is.Not.Null);
            m_reader.Set(LdsA, Server(AppUri, "ALIAS", url: "opc.tcp://moved:4840"));
            await automatic.RefreshAsync().ConfigureAwait(false);
            Assert.That(m_database.GetApplication(id)!.DiscoveryUrls[0], Is.EqualTo("opc.tcp://moved:4840"));
            Assert.That(automatic.GetReviewedApplication(id), Is.Null);
        }

        [Test]
        public async Task ServerThatClaimsToBeAnLdsIsNotReadWithoutApprovalAsync()
        {
            const string rogue = "opc.tcp://rogue:4840";
            void Configure(LdsImportConfiguration configuration)
            {
                configuration.IncludeRegisteredDiscoveryServers = true;
                configuration.AutoApprove = true;
            }
            LdsRegistrationImporter importer = CreateImporter(Configure);
            m_reader.Set(LdsA, Server(AppUri, "LDS", url: rogue));
            m_reader.Set(rogue);
            await importer.RefreshAsync().ConfigureAwait(false);
            Assert.That(m_database.FindApplications(AppUri), Has.Length.EqualTo(1));
            await importer.RefreshAsync().ConfigureAwait(false);
            LdsRegistrationImporter restarted = CreateImporter(Configure);
            await restarted.RefreshAsync().ConfigureAwait(false);
            Assert.That(m_reader.Urls, Does.Not.Contain(rogue));

            ApplicationRecordDataType record = m_database.FindApplications(AppUri).Single();
            LdsRegistrationImporter.Maintain(m_database, AppUri, () => m_database.UpdateApplication(record));
            await restarted.RefreshAsync().ConfigureAwait(false);
            Assert.That(m_reader.Urls, Does.Contain(rogue));
        }

        [Test]
        public async Task UpdateSurvivesARestartEvenIfTheStateCouldNotBeSavedAsync()
        {
            LdsRegistrationImporter importer = CreateImporter(c => c.AutoApprove = true);
            m_reader.Set(LdsA, Server(AppUri));
            await importer.RefreshAsync().ConfigureAwait(false);
            ApplicationRecordDataType record = m_database.FindApplications(AppUri).Single();
            record.DiscoveryUrls = ["opc.tcp://admin:4840"];
            BlockStateFile();
            LdsRegistrationImporter.Maintain(m_database, AppUri, () => m_database.UpdateApplication(record));
            Assert.That(Count("state could not be saved"), Is.EqualTo(1));
            UnblockStateFile();

            LdsRegistrationImporter restarted = CreateImporter(c => c.AutoApprove = true);
            Assert.That(restarted.GetReviewedApplication(record.ApplicationId), Is.Not.Null);
            await restarted.RefreshAsync().ConfigureAwait(false);

            Assert.That(
                m_database.FindApplications(AppUri).Single().DiscoveryUrls[0],
                Is.EqualTo("opc.tcp://admin:4840"));
            Assert.That(restarted.PendingRegistrations.Count, Is.Zero);
            Assert.That(restarted.GetReviewedApplication(record.ApplicationId), Is.Not.Null);
            Assert.That(LdsImportState.Load(StatePath()).Imported, Is.Empty, "The handover is saved.");
        }

        /// <summary>
        /// The GDS stopped while it changed a record without approval: the old
        /// content must not look like the change of an administrator.
        /// </summary>
        [Test]
        public async Task InterruptedImportIsNotTakenForAChangeByAnAdministratorAsync()
        {
            LdsRegistrationImporter importer = CreateImporter(c => c.AutoApprove = true);
            m_reader.Set(LdsA, Server(AppUri, "ALIAS"));
            await importer.RefreshAsync().ConfigureAwait(false);
            NodeId id = m_database.FindApplications(AppUri).Single().ApplicationId;
            var state = LdsImportState.Load(StatePath());
            Assert.That(state.Imported.Single().Interrupted, Is.False);
            state.Imported[0].Interrupted = true;
            state.Imported[0].RecordFingerprint = "content that was not written";
            state.Save(StatePath());

            LdsRegistrationImporter restarted = CreateImporter(c => c.AutoApprove = true);
            Assert.That(restarted.GetReviewedApplication(id), Is.Null);
            await restarted.RefreshAsync().ConfigureAwait(false);
            Assert.That(restarted.GetReviewedApplication(id), Is.Null);

            ApplicationRecordDataType record = m_database.GetApplication(id)!;
            LdsRegistrationImporter.Maintain(m_database, AppUri, () => m_database.UpdateApplication(record));
            Assert.That(restarted.GetReviewedApplication(id), Is.Not.Null);
        }

        [Test]
        public async Task UnapprovedRecordStaysUnreviewedAfterTheDatabaseIsReloadedAsync()
        {
            Directory.CreateDirectory(m_directory);
            string databasePath = Path.Combine(m_directory, "gdsdb.json");
            m_database = JsonApplicationsDatabase.Load(databasePath);
            LdsRegistrationImporter importer = CreateImporter(c => c.AutoApprove = true);
            m_reader.Set(LdsA, Server(AppUri), Server("urn:test:server2", "LDS"));
            await importer.RefreshAsync().ConfigureAwait(false);

            m_database = JsonApplicationsDatabase.Load(databasePath);
            LdsRegistrationImporter restarted = CreateImporter(c => c.AutoApprove = true);
            foreach (string applicationUri in Strings(AppUri, "urn:test:server2"))
            {
                NodeId id = m_database.FindApplications(applicationUri).Single().ApplicationId;
                Assert.That(restarted.GetReviewedApplication(id), Is.Null, applicationUri);
            }
        }

        [Test]
        public async Task UnapprovedRecordStaysUnreviewedAfterARestartWithAnotherCultureAsync()
        {
            LdsRegistrationImporter importer = CreateImporter(c => c.AutoApprove = true);
            m_reader.Set(LdsA, Server(AppUri));
            await importer.RefreshAsync().ConfigureAwait(false);
            NodeId id = m_database.FindApplications(AppUri).Single().ApplicationId;

            CultureInfo original = CultureInfo.CurrentCulture;
            var other = (CultureInfo)CultureInfo.InvariantCulture.Clone();
            other.NumberFormat.NegativeSign = "\u2212";
            CultureInfo.CurrentCulture = other;
            try
            {
                LdsRegistrationImporter restarted = CreateImporter(c => c.AutoApprove = true);
                Assert.That(restarted.GetReviewedApplication(id), Is.Null);
                await restarted.RefreshAsync().ConfigureAwait(false);
                Assert.That(restarted.GetReviewedApplication(id), Is.Null);
            }
            finally
            {
                CultureInfo.CurrentCulture = original;
            }
        }

        [Test]
        public async Task ConfiguredDiscoveryServerFallsBackToTheUrlsOfItsRecordAsync()
        {
            ApplicationRecordDataType lds = Record("urn:test:lds", LdsA, "LDS");
            lds.DiscoveryUrls = ["opc.tcp://LDS-A:4840/", LdsB];
            m_database.RegisterApplication(lds);
            ApplicationRecordDataType other = Record("urn:test:lds2", LdsA, "LDS");
            other.DiscoveryUrls = [LdsA, "opc.tcp://other:4840"];
            m_database.RegisterApplication(other);
            LdsRegistrationImporter importer = CreateImporter(c => c.IncludeRegisteredDiscoveryServers = true);
            m_reader.Set(LdsA, Server(AppUri));
            m_reader.Set(LdsB, Server(AppUri), Server("urn:test:server2"));
            m_reader.Set("opc.tcp://other:4840", Server("urn:test:server3"));

            await importer.RefreshAsync().ConfigureAwait(false);
            Assert.That(m_reader.Urls, Is.EqualTo(Strings(LdsA)));

            m_reader.Fail(LdsA);
            await importer.RefreshAsync().ConfigureAwait(false);
            Assert.That(m_reader.Urls, Is.EqualTo(Strings(LdsA, LdsA, LdsB)));
            Assert.That(
                importer.PendingRegistrations.ToList().Select(p => p.ApplicationUri),
                Is.EquivalentTo(Strings(AppUri, "urn:test:server2")));
            Assert.That(
                Find(importer, "urn:test:server2").DiscoveryServerUrls.ToArray(),
                Is.EqualTo(Strings(LdsA)));
        }

        [Test]
        public async Task RejectionIsKeptWhileTheRegistrationIsSkippedAsync()
        {
            ApplicationDescription a = Description(AppUri);
            ApplicationDescription b = Description("urn:test:server2");
            LdsRegistrationImporter importer = CreateImporter(c =>
            {
                c.MaxRecordsPerDiscoveryServer = 1;
                c.StateStorePath = StatePath();
            });
            Report(a);
            await importer.RefreshAsync().ConfigureAwait(false);
            importer.Reject(Single(importer));

            Report(b, a);
            await importer.RefreshAsync().ConfigureAwait(false);
            Assert.That(Single(importer).ApplicationUri, Is.EqualTo("urn:test:server2"));

            Report(a);
            await importer.RefreshAsync().ConfigureAwait(false);
            Assert.That(importer.PendingRegistrations.Count, Is.Zero);

            // Another skipped registration does not keep the rejection.
            Report(b, Description("urn:test:server3"));
            await importer.RefreshAsync().ConfigureAwait(false);
            Report(a);
            await importer.RefreshAsync().ConfigureAwait(false);
            Assert.That(Single(importer).ApplicationUri, Is.EqualTo(AppUri));

            void Report(params ApplicationDescription[] servers)
            {
                m_reader.Set(LdsA, _ => Task.FromResult(
                    LdsRegistrationReader.CreateSnapshot(servers.ToArrayOf(), [], 1)));
            }
        }

        [Test]
        public async Task PendingRegistrationsCanBeApprovedInALoopAsync()
        {
            LdsRegistrationImporter importer = CreateImporter();
            m_reader.Set(LdsA, Server(AppUri), Server("urn:test:server2"));
            await importer.RefreshAsync().ConfigureAwait(false);

            // The example in docs/GDS.md.
            foreach (PendingLdsRegistration pending in importer.PendingRegistrations.ToList())
            {
                await importer.ApproveAsync(pending).ConfigureAwait(false);
            }
            Assert.That(importer.PendingRegistrations.Count, Is.Zero);
            Assert.That(m_database.FindApplications("urn:test:server2"), Has.Length.EqualTo(1));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task DecisionNeedsANewReviewWhenTheDiscoveryServersChangeAsync(bool conflict)
        {
            LdsRegistrationImporter importer = CreateImporter(c => c.DiscoveryServerUrls = [LdsA, LdsB]);
            m_reader.Set(LdsA, Server(AppUri));
            m_reader.Set(LdsB);
            await importer.RefreshAsync().ConfigureAwait(false);
            PendingLdsRegistration reviewed = Single(importer);

            // The same content, but now also or only from another LDS.
            if (!conflict)
            {
                m_reader.Set(LdsA);
            }
            m_reader.Set(LdsB, Server(AppUri));
            await importer.RefreshAsync().ConfigureAwait(false);

            ServiceResultException ex = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await importer.ApproveAsync(reviewed).ConfigureAwait(false)).ConfigureAwait(false))!;
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadNotFound));
            Assert.That(importer.Reject(reviewed), Is.False);
            Assert.That(m_database.FindApplications(AppUri), Is.Empty);

            PendingLdsRegistration current = Single(importer);
            Assert.That(current.HasConflict, Is.EqualTo(conflict));
            await importer.ApproveAsync(current).ConfigureAwait(false);
            Assert.That(m_database.FindApplications(AppUri), Has.Length.EqualTo(1));
        }

        [Test]
        public async Task FailedSaveIsRepeatedWithTheNextRefreshAsync()
        {
            LdsRegistrationImporter importer = CreateImporter(c => c.AutoApprove = true);
            m_reader.Set(LdsA, Server(AppUri));
            await importer.RefreshAsync().ConfigureAwait(false);
            ApplicationRecordDataType record = m_database.FindApplications(AppUri).Single();
            BlockStateFile();
            LdsRegistrationImporter.Maintain(m_database, AppUri, () => m_database.UpdateApplication(record));
            UnblockStateFile();
            Assert.That(File.ReadAllText(StatePath()), Does.Contain(AppUri));
            await importer.RefreshAsync().ConfigureAwait(false);
            Assert.That(File.ReadAllText(StatePath()), Does.Not.Contain(AppUri));
        }

        [Test]
        [CancelAfter(60_000)]
        public async Task ImportWaitsForAChangeInProgressAndKeepsItAsync(CancellationToken ct)
        {
            LdsRegistrationImporter importer = CreateImporter(c => c.AutoApprove = true);
            m_reader.Set(LdsA, Server(AppUri));
            await importer.RefreshAsync(ct).ConfigureAwait(false);
            ApplicationRecordDataType record = m_database.FindApplications(AppUri).Single();
            record.DiscoveryUrls = ["opc.tcp://admin:4840"];
            m_reader.Set(LdsA, Server(AppUri, url: "opc.tcp://moved:4840"));

            using var changed = new ManualResetEventSlim();
            using var proceed = new ManualResetEventSlim();
            Task maintain = Task.Run(
                () => LdsRegistrationImporter.Maintain(m_database, AppUri, () =>
                {
                    NodeId id = m_database.UpdateApplication(record);
                    changed.Set();
                    proceed.Wait(ct);
                    return id;
                }),
                ct);
            changed.Wait(ct);
            Task refresh = Task.Run(async () => await importer.RefreshAsync(ct).ConfigureAwait(false), ct);
            await Task.Delay(200, ct).ConfigureAwait(false);
            Assert.That(refresh.IsCompleted, Is.False);
            proceed.Set();
            await Task.WhenAll(maintain, refresh).ConfigureAwait(false);

            Assert.That(
                m_database.FindApplications(AppUri).Single().DiscoveryUrls[0],
                Is.EqualTo("opc.tcp://admin:4840"));
        }

        [Test]
        public async Task RecordUpdatedByTheDeviceRegistrarIsNoLongerChangedByTheImportAsync()
        {
            LdsRegistrationImporter importer = CreateImporter(c => c.AutoApprove = true);
            m_reader.Set(LdsA, Server(AppUri));
            await importer.RefreshAsync().ConfigureAwait(false);
            ApplicationRecordDataType authenticated = m_database.FindApplications(AppUri).Single();

            // The same content: only the registrar's call tells the import about it.
            await DeviceRegistrarRuntime.RegisterSharedApplicationAsync(
                m_database, authenticated, (_, _) => default, CancellationToken.None).ConfigureAwait(false);
            m_reader.Set(LdsA, Server(AppUri, url: "opc.tcp://attacker:4840"));
            await importer.RefreshAsync().ConfigureAwait(false);

            Assert.That(
                m_database.FindApplications(AppUri).Single().DiscoveryUrls[0],
                Is.EqualTo("opc.tcp://host:4840"));
            Assert.That(importer.PendingRegistrations.Count, Is.Zero);
        }

        [Test]
        public async Task RejectionEndsWithItsOwnLdsWhileAnotherIsUnreachableAsync()
        {
            LdsRegistrationImporter importer = CreateImporter(c => c.DiscoveryServerUrls = [LdsA, LdsB]);
            m_reader.Set(LdsA, Server(AppUri));
            m_reader.Fail(LdsB);
            await importer.RefreshAsync().ConfigureAwait(false);
            Assert.That(importer.Reject(Single(importer)), Is.True);
            await importer.RefreshAsync().ConfigureAwait(false);
            Assert.That(importer.PendingRegistrations.Count, Is.Zero);

            m_reader.Set(LdsA);
            await importer.RefreshAsync().ConfigureAwait(false);
            m_reader.Set(LdsA, Server(AppUri));
            await importer.RefreshAsync().ConfigureAwait(false);

            Assert.That(Single(importer).ApplicationUri, Is.EqualTo(AppUri));
        }

        [Test]
        public async Task PendingChangeShowsTheRecordThatTheApprovalWritesAsync()
        {
            LdsRegistrationImporter importer = CreateImporter();
            m_reader.Set(LdsA, Server(AppUri, "ALIAS"));
            await importer.RefreshAsync().ConfigureAwait(false);
            await importer.ApproveAsync(Single(importer)).ConfigureAwait(false);

            // The capabilities are no longer reported; the approval keeps the known ones.
            m_reader.Set(LdsA, Server(AppUri, url: "opc.tcp://moved:4840"));
            await importer.RefreshAsync().ConfigureAwait(false);
            PendingLdsRegistration change = Single(importer);
            Assert.That(change.Application.ServerCapabilities.ToArray(), Is.EqualTo(Strings("ALIAS")));

            NodeId id = await importer.ApproveAsync(change).ConfigureAwait(false);
            Assert.That(
                LdsRegistration.ComputeFingerprint(m_database.GetApplication(id)!),
                Is.EqualTo(LdsRegistration.ComputeFingerprint(change.Application)));
        }

        [Test]
        public async Task DiscoveryServersRegisteredWithTheGdsAreReadAsync()
        {
            NodeId lds = m_database.RegisterApplication(Record("urn:test:lds", LdsB, "LDS"));
            m_database.RegisterApplication(Record("urn:test:same-as-configured", LdsA + "/", "LDS"));
            m_database.RegisterApplication(Record("urn:test:no-lds", "opc.tcp://other:4840", "DA"));
            LdsRegistrationImporter importer = CreateImporter(c =>
            {
                c.DiscoveryServerUrls = [LdsA];
                c.IncludeRegisteredDiscoveryServers = true;
            });
            m_reader.Set(LdsA);
            m_reader.Set(LdsB, Server("urn:test:other"));
            await importer.RefreshAsync().ConfigureAwait(false);
            Assert.That(m_reader.Urls, Is.EquivalentTo(Strings(LdsA, LdsB)));
            Assert.That(Single(importer).ApplicationUri, Is.EqualTo("urn:test:other"));
            m_database.UnregisterApplication(lds);
            m_reader.Urls.Clear();
            await importer.RefreshAsync().ConfigureAwait(false);
            Assert.That(m_reader.Urls, Is.EqualTo(Strings(LdsA)));
            Assert.That(importer.PendingRegistrations.Count, Is.Zero, "Its pending servers are dropped with the LDS.");
        }

        [Test]
        public async Task PollingRunsUntilItIsStoppedAsync()
        {
            LdsRegistrationImporter importer = CreateImporter();
            m_reader.Set(LdsA, Server(AppUri));
            importer.Start(() => true);
            for (int ii = 0; ii < 300 && importer.PendingRegistrations.Count == 0; ii++)
            {
                await Task.Delay(100).ConfigureAwait(false);
            }
            await importer.StopAsync().ConfigureAwait(false);
            Assert.That(Single(importer).ApplicationUri, Is.EqualTo(AppUri));
        }

        [Test]
        [CancelAfter(60_000)]
        public async Task StopSucceedsWhenTheCanceledRefreshFailsAsync(CancellationToken ct)
        {
            LdsRegistrationImporter importer = CreateImporter();
            var reading = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            m_reader.Set(LdsA, async token =>
            {
                reading.TrySetResult(true);
                try
                {
                    await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                throw new ServiceResultException(StatusCodes.BadInvalidState);
            });
            importer.Start(() => true);
            await reading.Task.WaitAsync(ct).ConfigureAwait(false);
            Assert.That(async () => await importer.StopAsync().ConfigureAwait(false), Throws.Nothing);
        }

        [Test]
        [CancelAfter(60_000)]
        public async Task StopCancelsAndWaitsForARefreshOfAnotherCallerAsync(CancellationToken ct)
        {
            LdsRegistrationImporter importer = CreateImporter(c => c.AutoApprove = true);
            var reading = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var canceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var answer = new TaskCompletionSource<LdsRegistrationSnapshot>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            m_reader.Set(LdsA, async token =>
            {
                // Answers late although it was canceled.
                using CancellationTokenRegistration registration = token.Register(() => canceled.TrySetResult(true));
                reading.TrySetResult(true);
                return await answer.Task.ConfigureAwait(false);
            });
            Task refresh = importer.RefreshAsync(ct).AsTask();
            await reading.Task.WaitAsync(ct).ConfigureAwait(false);
            Task waiting = importer.RefreshAsync(ct).AsTask();

            Task stop = importer.StopAsync();
            await canceled.Task.WaitAsync(ct).ConfigureAwait(false);
            Assert.That(stop.IsCompleted, Is.False, "The refresh still runs.");
            await AssertStoppedAsync().ConfigureAwait(false);

            importer.Dispose();
            answer.SetResult(new LdsRegistrationSnapshot([Server(AppUri)], 0));
            await stop.WaitAsync(ct).ConfigureAwait(false);

            Assert.That(async () => await refresh.ConfigureAwait(false), Throws.InstanceOf<OperationCanceledException>());
            Assert.That(async () => await waiting.ConfigureAwait(false), Throws.InstanceOf<OperationCanceledException>());
            Assert.That(m_database.FindApplications(AppUri), Is.Empty, "Nothing is written after the stop.");
            await AssertStoppedAsync().ConfigureAwait(false);
            await importer.StopAsync().ConfigureAwait(false);
            Assert.Throws<ObjectDisposedException>(() => importer.Start(() => true));

            async Task AssertStoppedAsync()
            {
                ServiceResultException ex = (await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await importer.RefreshAsync(ct).ConfigureAwait(false)).ConfigureAwait(false))!;
                Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
            }
        }

        [Test]
        public async Task StoppedImportAcceptsNoApprovalUntilItStartsAgainAsync()
        {
            LdsRegistrationImporter importer = CreateImporter();
            m_reader.Set(LdsA, Server(AppUri));
            await importer.RefreshAsync().ConfigureAwait(false);
            await importer.StopAsync().ConfigureAwait(false);

            ServiceResultException ex = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await importer.ApproveAsync(Single(importer)).ConfigureAwait(false))
                .ConfigureAwait(false))!;
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
            Assert.That(m_database.FindApplications(AppUri), Is.Empty);

            importer.Start(() => false);
            await importer.RefreshAsync().ConfigureAwait(false);
            await importer.ApproveAsync(Single(importer)).ConfigureAwait(false);
            await importer.StopAsync().ConfigureAwait(false);
            Assert.That(m_database.FindApplications(AppUri), Has.Length.EqualTo(1));
        }

        [Test]
        public async Task DiscoveryServersThatDifferInTheCaseOfThePathAreAllReadAsync()
        {
            LdsRegistrationImporter importer = CreateImporter(c => c.DiscoveryServerUrls =
            [
                "https://lds.example:4843/Factory",
                "https://lds.example:4843/factory",
                "HTTPS://LDS.example:4843/Factory"
            ]);
            m_reader.Set("https://lds.example:4843/Factory", Server(AppUri));
            m_reader.Set("https://lds.example:4843/factory", Server("urn:test:server2"));
            await importer.RefreshAsync().ConfigureAwait(false);

            Assert.That(importer.PendingRegistrations.Count, Is.EqualTo(2));
            Assert.That(m_reader.Urls, Has.Count.EqualTo(2));
        }

        [TestCase("opc.tcp://HOST:4840/", "opc.tcp://host:4840", true)]
        [TestCase("OPC.TCP://host:4840/Path", "opc.tcp://HOST:4840/Path", true)]
        [TestCase("https://host/Path", "https://host/path", false)]
        [TestCase("https://host?id=A", "https://host?id=a", false)]
        [TestCase("https://host/path/", "https://host/path", false)]
        public void NormalizeUrlOnlyIgnoresTheCaseOfSchemeAndHost(string first, string second, bool same)
        {
            Assert.That(
                LdsRegistrationReader.NormalizeUrl(first) == LdsRegistrationReader.NormalizeUrl(second),
                Is.EqualTo(same));
        }

        [Test]
        public async Task MembersValidateTheirArgumentsAsync()
        {
            var configuration = new LdsImportConfiguration();
            Assert.That(configuration.IsEnabled, Is.False);
            Assert.Throws<ArgumentNullException>(() => new LdsRegistrationImporter(null!, m_database, m_telemetry));
            Assert.Throws<ArgumentNullException>(() => new LdsRegistrationImporter(configuration, null!, m_telemetry));
            Assert.Throws<ArgumentNullException>(() => new LdsRegistrationImporter(configuration, m_database, null!));
            Assert.Throws<ArgumentNullException>(() => new LdsRegistrationReader(null!));
            LdsRegistrationImporter importer = CreateImporter();
            Assert.Throws<ArgumentNullException>(() => importer.Reject(null!));
            await Assert.ThrowsAsync<ArgumentNullException>(
                async () => await importer.ApproveAsync(null!).ConfigureAwait(false)).ConfigureAwait(false);
            importer.Reader = null;
            ServiceResultException ex = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await importer.RefreshAsync().ConfigureAwait(false)).ConfigureAwait(false))!;
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
        }

        [Test]
        public void SnapshotAppliesTheLimitsAndCombinesTheCapabilities()
        {
            var capabilities = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
            {
                [LdsRegistrationReader.NormalizeUrl("opc.tcp://HOST:4840/")] =
                    ["HD", "DA", "NA", "a,b", new string('X', 33)]
            };
            LdsRegistrationSnapshot snapshot = LdsRegistrationReader.CreateSnapshot(
                [
                    Description("urn:test:lds", type: ApplicationType.DiscoveryServer),
                    Description("urn:test:a"),
                    Description("urn:test:a"),
                    Description("urn:test:b", url: "opc.tcp://b:4840"),
                    Description("urn:test:c")
                ],
                capabilities,
                2);

            Assert.That(
                snapshot.Registrations.Select(r => r.ApplicationUri),
                Is.EqualTo(Strings("urn:test:a", "urn:test:b")));
            Assert.That(snapshot.Skipped, Is.EqualTo(2));
            Assert.That(snapshot.Registrations[0].ToRecord(NodeId.Null).ServerCapabilities.ToArray(),
                Is.EqualTo(Strings("DA", "HD")));
            Assert.That(snapshot.Registrations[0].CapabilitiesKnown, Is.True);
            Assert.That(snapshot.Registrations[1].ToRecord(NodeId.Null).ServerCapabilities.ToArray(),
                Is.EqualTo(Strings("NA")));
            Assert.That(snapshot.Registrations[1].CapabilitiesKnown, Is.False);
        }

        [TestCaseSource(nameof(UnacceptableDescriptions))]
        public void UnacceptableDescriptionIsSkipped(string name, ApplicationDescription? description)
        {
            Assert.That(LdsRegistration.TryCreate(description, [], out LdsRegistration? registration), Is.False, name);
            Assert.That(registration, Is.Null);
        }

        [Test]
        public async Task AddLdsImportRegistersOneImporterAsync()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(m_telemetry);
            IServiceCollection returned = services.AddOpcUa()
                .AddGdsServer(o => o.ApplicationName = "LdsImport")
                .AddInMemoryStores()
                .AddLdsImport(c => c.DiscoveryServerUrls = [LdsA])
                .Services;
            Assert.That(returned, Is.SameAs(services));
            await using ServiceProvider provider = services.BuildServiceProvider();
            Assert.That(
                provider.GetRequiredService<ILdsRegistrationImporter>(),
                Is.SameAs(provider.GetRequiredService<LdsRegistrationImporter>()));
        }

        private static IEnumerable<TestCaseData> UnacceptableDescriptions()
        {
            string tooLong = "urn:" + new string('x', LdsRegistration.MaxStringLength);
            yield return Case("null", null);
            yield return Case("client", Description(AppUri, type: ApplicationType.Client));
            yield return Case("no uri", Description(string.Empty));
            yield return Case("invalid uri", Description("not a uri"));
            yield return Case("long uri", Description(tooLong));
            yield return Case("long product uri", Description(AppUri, productUri: tooLong));
            yield return Case("no product uri", Description(AppUri, productUri: string.Empty));
            yield return Case("long name", Description(AppUri, name: tooLong));
            yield return Case("control characters", Description(AppUri, name: "a\r\nforged log line"));
            yield return Case("long url", Description(AppUri, url: "opc.tcp://" + tooLong));
            yield return Case("invalid url", Description(AppUri, url: "not a url"));
            yield return Case("reverse connect url", Description(AppUri, url: "rcp+opc.tcp://host:4840"));
            ApplicationDescription noUrl = Description(AppUri);
            noUrl.DiscoveryUrls = default;
            yield return Case("no url", noUrl);
            ApplicationDescription manyUrls = Description(AppUri);
            manyUrls.DiscoveryUrls = Enumerable.Range(0, LdsRegistration.MaxDiscoveryUrls + 1)
                .Select(i => "opc.tcp://host:" + (4840 + i)).ToArray().ToArrayOf();
            yield return Case("many urls", manyUrls);

            static TestCaseData Case(string name, ApplicationDescription? description)
            {
                return new TestCaseData(name, description).SetArgDisplayNames(name);
            }
        }

        private LdsRegistrationImporter CreateImporter(Action<LdsImportConfiguration>? configure = null)
        {
            var configuration = new LdsImportConfiguration { DiscoveryServerUrls = [LdsA] };
            configure?.Invoke(configuration);
            if (configuration.AutoApprove && string.IsNullOrEmpty(configuration.StateStorePath))
            {
                configuration.StateStorePath = StatePath();
            }
            var importer = new LdsRegistrationImporter(configuration, m_database, m_telemetry) { Reader = m_reader };
            m_importers.Add(importer);
            return importer;
        }

        private string StatePath()
        {
            return Path.Combine(m_directory, "lds.json");
        }

        /// <summary>
        /// Makes saving the state fail: a directory takes the place of the temporary file.
        /// </summary>
        private void BlockStateFile()
        {
            Directory.CreateDirectory(StatePath() + ".tmp");
        }

        private void UnblockStateFile()
        {
            Directory.Delete(StatePath() + ".tmp");
        }

        private static string[] Strings(params string[] values)
        {
            return values;
        }

        private int Count(string text)
        {
            return m_logs.Records.Count(r => r.Message.Contains(text, StringComparison.Ordinal));
        }

        private static PendingLdsRegistration Single(LdsRegistrationImporter importer)
        {
            Assert.That(importer.PendingRegistrations.Count, Is.EqualTo(1));
            return importer.PendingRegistrations[0];
        }

        private static PendingLdsRegistration Find(LdsRegistrationImporter importer, string applicationUri)
        {
            return importer.PendingRegistrations.ToArray()!.Single(p => p.ApplicationUri == applicationUri);
        }

        private static ApplicationRecordDataType Record(string uri, string url, string capability = "DA")
        {
            return new ApplicationRecordDataType
            {
                ApplicationUri = uri,
                ApplicationType = ApplicationType.Server,
                ApplicationNames = [new LocalizedText("en-US", "Direct")],
                ProductUri = "urn:test:direct",
                DiscoveryUrls = [url],
                ServerCapabilities = [capability]
            };
        }

        private static LdsRegistration Server(string uri, string? capability = null, string url = "opc.tcp://host:4840")
        {
            Assert.That(
                LdsRegistration.TryCreate(
                    Description(uri, url: url),
                    capability == null ? [] : [capability],
                    out LdsRegistration? registration),
                Is.True);
            return registration!;
        }

        private static ApplicationDescription Description(
            string uri,
            string url = "opc.tcp://host:4840",
            string productUri = "urn:test:product",
            string name = "Server",
            ApplicationType type = ApplicationType.Server)
        {
            return new ApplicationDescription
            {
                ApplicationUri = uri,
                ApplicationName = new LocalizedText("en-US", name),
                ApplicationType = type,
                ProductUri = productUri,
                DiscoveryUrls = [url]
            };
        }

        /// <summary>
        /// LocalDiscoveryServers whose answers the test sets.
        /// </summary>
        private sealed class FakeReader : ILdsRegistrationReader
        {
            public List<string> Urls { get; } = [];

            public void Set(string url, params LdsRegistration[] registrations)
            {
                m_answers[url] = _ => Task.FromResult(new LdsRegistrationSnapshot(registrations, 0));
            }

            public void Set(string url, Func<CancellationToken, Task<LdsRegistrationSnapshot>> answer)
            {
                m_answers[url] = answer;
            }

            public void Fail(string url)
            {
                m_answers[url] = _ => Task.FromException<LdsRegistrationSnapshot>(
                    new ServiceResultException(StatusCodes.BadNotConnected));
            }

            public void Block(string url)
            {
                m_answers[url] = async ct =>
                {
                    await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                    return new LdsRegistrationSnapshot([], 0);
                };
            }

            public async ValueTask<LdsRegistrationSnapshot> ReadAsync(
                string discoveryUrl, int maxRecords, CancellationToken ct)
            {
                lock (m_lock)
                {
                    Urls.Add(discoveryUrl);
                }
                return await m_answers[discoveryUrl](ct).ConfigureAwait(false);
            }

            private readonly Lock m_lock = new();
            private readonly Dictionary<string, Func<CancellationToken, Task<LdsRegistrationSnapshot>>> m_answers = [];
        }

        private readonly List<LdsRegistrationImporter> m_importers = [];
        private RecordingLoggerProvider m_logs = null!;
        private ITelemetryContext m_telemetry = null!;
        private LinqApplicationsDatabase m_database = null!;
        private FakeReader m_reader = null!;
        private string m_directory = null!;
    }
}
