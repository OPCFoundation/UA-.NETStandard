// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Server.TestFramework;
using Quickstarts.ReferenceServer;

namespace Opc.Ua.Interop.Tests
{
    /// <summary>
    /// A 1.5.x client (the legacy peer in client mode) against this stack's
    /// reference server. The peer runs once per configuration and reports
    /// each check separately; every check is its own test result here.
    /// </summary>
    [TestFixture]
    [PeerDifferences]
    [Category("Interop")]
    [NonParallelizable]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    public class LegacyClientInteropTests
    {
        private static readonly TimeSpan s_clientTimeout = TimeSpan.FromMinutes(4);

        /// <summary>
        /// The session-level checks every security configuration runs.
        /// </summary>
        private static readonly string[] s_basicChecks =
        [
            "Connect",
            "NamespaceArray",
            "ReadServerStatusStructure",
            "BrowseObjectsFolder",
            "TranslateBrowsePath",
            "ReadScalars",
            "ReadAttributes",
            "WriteAndReadBack",
            "CallMethods",
            "Subscription",
            "CloseSession"
        ];

        /// <summary>
        /// Checks of complex types, message sizes and service limits; they do
        /// not depend on the security configuration and run once.
        /// </summary>
        private static readonly string[] s_extendedChecks =
        [
            "Connect",
            "ComplexTypes",
            "LargeArrayRoundTrip",
            "LargeByteStringRoundTrip",
            "OversizedRequestRejected",
            "BrowseContinuationPoints",
            "ReadManyNodes",
            "CloseSession"
        ];

        /// <summary>
        /// Checks of events and alarms, subscription features, identities and
        /// further services; they run once on a SignAndEncrypt channel.
        /// SessionReconnect runs last because it replaces the channel.
        /// </summary>
        private static readonly string[] s_featureChecks =
        [
            "Connect",
            "EventSubscription",
            "ConditionRefresh",
            "AlarmAcknowledge",
            "DeadbandFilter",
            "QueueOverflow",
            "Triggering",
            "Republish",
            "TransferSubscription",
            "WrongPasswordRejected",
            "X509UserToken",
            "RegisterNodes",
            "HistoryReadRaw",
            "NodeManagement",
            "IndexRange",
            "FindServers",
            "SessionReconnect",
            "CloseSession"
        ];

        /// <summary>
        /// Checks of the remaining Interoperability lab cases; only the 1.5
        /// peer implements them.
        /// </summary>
        private static readonly string[] s_labChecks =
        [
            "Connect",
            "ActivateSessionChangeUser",
            "BrowseReferenceFilter",
            "BrowseNodeClassFilter",
            "BrowseResultMaskFilter",
            "TranslateBrowsePathNonHierarchical",
            "RegisterUaNodes",
            "ReadMaxAge",
            "ReadDataEncoding",
            "StandardFolders",
            "StandardTypes",
            "MultipleSessions",
            "SubscriptionEmptyKeepAlive",
            "SubscriptionModify",
            "SubscriptionSetPublishingMode",
            "PublishParallel",
            "SubscriptionDelete",
            "MonitoringModeSampling",
            "NodeManagementReferences",
            "ConditionTypesBrowse",
            "ConditionEnableDisable",
            "AlarmConfirm",
            "CloseSession"
        ];

        private static readonly Dictionary<string, (string Policy, MessageSecurityMode Mode, bool UserName)>
            s_securityConfigurations = new()
            {
                ["None"] = (SecurityPolicies.None, MessageSecurityMode.None, false),
                ["Basic256Sha256-Sign"] = (SecurityPolicies.Basic256Sha256, MessageSecurityMode.Sign, false),
                ["Basic256Sha256-SignAndEncrypt"] =
                    (SecurityPolicies.Basic256Sha256, MessageSecurityMode.SignAndEncrypt, false),
                ["Basic256Sha256-SignAndEncrypt-UserName"] =
                    (SecurityPolicies.Basic256Sha256, MessageSecurityMode.SignAndEncrypt, true),
                ["Aes128_Sha256_RsaOaep-SignAndEncrypt"] =
                    (SecurityPolicies.Aes128_Sha256_RsaOaep, MessageSecurityMode.SignAndEncrypt, false),
                ["Aes256_Sha256_RsaPss-SignAndEncrypt"] =
                    (SecurityPolicies.Aes256_Sha256_RsaPss, MessageSecurityMode.SignAndEncrypt, false),
                ["Aes256_Sha256_RsaPss-SignAndEncrypt-UserName"] =
                    (SecurityPolicies.Aes256_Sha256_RsaPss, MessageSecurityMode.SignAndEncrypt, true)
            };

        private readonly Dictionary<string, Task<PeerRun>> m_runs = new(StringComparer.Ordinal);
        private ServerFixture<ReferenceServer> m_serverFixture;
        private string m_pkiRoot;
        private string m_serverUrl;
        private string m_x509UserCertificatePath;
        private string m_x509UserCertificateDerPath;
        private string m_x509UserKeyPemPath;

        public static IEnumerable<TestCaseData> BasicCases()
        {
            foreach (string configuration in s_securityConfigurations.Keys)
            {
                foreach (string check in s_basicChecks)
                {
                    var data = new TestCaseData(configuration, check);
                    if (check == "Connect")
                    {
                        if (configuration == "None")
                        {
                            data.SetProperty("Compliance", "Interoperability | Session-NoSecurity");
                        }
                        if (configuration.EndsWith("-UserName", StringComparison.Ordinal))
                        {
                            data.SetProperty("Compliance", "Interoperability | Session-UsernamePassword");
                        }
                    }
                    yield return Tag(data, check);
                }
            }
        }

        public static IEnumerable<TestCaseData> ExtendedCases()
        {
            return s_extendedChecks.Select(check => Tag(new TestCaseData(check), check));
        }

        public static IEnumerable<TestCaseData> FeatureCases()
        {
            return s_featureChecks.Select(check => Tag(new TestCaseData(check), check));
        }

        public static IEnumerable<TestCaseData> LabCases()
        {
            return s_labChecks.Select(check => Tag(new TestCaseData(check), check));
        }

        /// <summary>
        /// Marks a peer check with the Interoperability test cases of the
        /// OPC Foundation server test lab (test suite 3335) that it covers.
        /// </summary>
        private static TestCaseData Tag(TestCaseData data, string check)
        {
            switch (check)
            {
                case "Connect":
                    data.SetProperty("Compliance", "Interoperability | Discovery-GetEndpoints");
                    data.SetProperty("Compliance", "Interoperability | Session-ActivateSession");
                    break;
                case "ReadServerStatusStructure":
                    data.SetProperty("Compliance", "Interoperability | Attributes-ReadUaNodes");
                    break;
                case "BrowseObjectsFolder":
                    data.SetProperty("Compliance", "Interoperability | View-BrowseSingleNode");
                    break;
                case "TranslateBrowsePath":
                    data.SetProperty("Compliance", "Interoperability | View-TranslateBPNID");
                    break;
                case "ReadScalars":
                case "ReadAttributes":
                    data.SetProperty("Compliance", "Interoperability | Attributes-ReadVendorNodes");
                    break;
                case "WriteAndReadBack":
                    data.SetProperty("Compliance", "Interoperability | Attributes-WriteAttributes");
                    break;
                case "CallMethods":
                    data.SetProperty("Compliance", "Interoperability | Method-Generic");
                    break;
                case "Subscription":
                    data.SetProperty("Compliance", "Interoperability | Subscription-PublishValueChanges");
                    data.SetProperty("Compliance", "Interoperability | DataChange-MonitoredItems");
                    break;
                case "CloseSession":
                    data.SetProperty("Compliance", "Interoperability | Session-Close");
                    break;
                case "ComplexTypes":
                    data.SetProperty("Compliance", "Interoperability | View-BrowseMultipleNodes");
                    break;
                case "BrowseContinuationPoints":
                    data.SetProperty("Compliance", "Interoperability | View-BrowseNextCP");
                    break;
                case "EventSubscription":
                    data.SetProperty("Compliance", "Interoperability | Eventing-SubscribeServer");
                    data.SetProperty("Compliance", "Interoperability | Eventing-SubscribeFilter");
                    data.SetProperty("Compliance", "Interoperability | Eventing-Publish");
                    break;
                case "ConditionRefresh":
                    data.SetProperty("Compliance", "Interoperability | AC-Refresh");
                    break;
                case "AlarmAcknowledge":
                    data.SetProperty("Compliance", "Interoperability | AC-Ack");
                    data.SetProperty("Compliance", "Interoperability | AC-Publish");
                    data.SetProperty("Compliance", "Interoperability | AC-FilterMonitoredItems");
                    data.SetProperty("Compliance", "Interoperability | Eventing-SusbcribeNonServer");
                    break;
                case "DeadbandFilter":
                    data.SetProperty("Compliance", "Interoperability | DataChange-AbsoluteDeadband");
                    break;
                case "Triggering":
                    data.SetProperty("Compliance", "Interoperability | DataChange-Triggering");
                    break;
                case "Republish":
                    data.SetProperty("Compliance", "Interoperability | Subscription-Republish");
                    break;
                case "TransferSubscription":
                    data.SetProperty("Compliance", "Interoperability | Redundancy-TransferSub");
                    break;
                case "WrongPasswordRejected":
                    data.SetProperty("Compliance", "Interoperability | Session-UsernamePassword");
                    break;
                case "RegisterNodes":
                    data.SetProperty("Compliance", "Interoperability | View-RegisterVendorNodes");
                    break;
                case "NodeManagement":
                    data.SetProperty("Compliance", "Interoperability | NodeManagement-Add");
                    data.SetProperty("Compliance", "Interoperability | NodeManagement-Delete");
                    data.SetProperty("Compliance", "Runtime Changes | 002");
                    break;
                case "IndexRange":
                    data.SetProperty("Compliance", "Interoperability | Attributes-ReadArray");
                    break;
                case "FindServers":
                    data.SetProperty("Compliance", "Interoperability | Discovery-ConnectLDS");
                    data.SetProperty("Compliance", "Interoperability | Discovery-GetEndpoints");
                    break;
                case "ActivateSessionChangeUser":
                    data.SetProperty("Compliance", "Interoperability | Session-ActivateSessionChangeUser");
                    break;
                case "BrowseReferenceFilter":
                    data.SetProperty("Compliance", "Interoperability | View-BrowseReferenceFilter");
                    break;
                case "BrowseNodeClassFilter":
                    data.SetProperty("Compliance", "Interoperability | View-BrowseNodeClassFilter");
                    break;
                case "BrowseResultMaskFilter":
                    data.SetProperty("Compliance", "Interoperability | View-BrowseResultMaskFilter");
                    break;
                case "TranslateBrowsePathNonHierarchical":
                    data.SetProperty("Compliance", "Interoperability | View-TranslateBPNIDNonHier");
                    break;
                case "RegisterUaNodes":
                    data.SetProperty("Compliance", "Interoperability | View-RegisterUaNodes");
                    break;
                case "ReadMaxAge":
                    data.SetProperty("Compliance", "Interoperability | Attributes-ReadMaxAge");
                    break;
                case "ReadDataEncoding":
                    data.SetProperty("Compliance", "Interoperability | Attributes-ReadEncoding");
                    break;
                case "StandardFolders":
                    data.SetProperty("Compliance", "Interoperability | InformationModel-StandardFolders");
                    break;
                case "StandardTypes":
                    data.SetProperty("Compliance", "Interoperability | InformationModel-StandardTypes");
                    break;
                case "MultipleSessions":
                    data.SetProperty("Compliance", "Interoperability | Session-Multiple");
                    break;
                case "SubscriptionEmptyKeepAlive":
                    data.SetProperty("Compliance", "Interoperability | Subscription-Empty");
                    data.SetProperty("Compliance", "Interoperability | Subscription-PublishKeepAlive");
                    break;
                case "SubscriptionModify":
                    data.SetProperty("Compliance", "Interoperability | Subscription-Modify");
                    break;
                case "SubscriptionSetPublishingMode":
                    data.SetProperty("Compliance", "Interoperability | Subscription-SetPublishingMode");
                    data.SetProperty("Compliance", "Interoperability | DataChange-Publishing");
                    break;
                case "PublishParallel":
                    data.SetProperty("Compliance", "Interoperability | Subscription-PublishParallel");
                    break;
                case "SubscriptionDelete":
                    data.SetProperty("Compliance", "Interoperability | Subscription-Delete");
                    break;
                case "MonitoringModeSampling":
                    data.SetProperty("Compliance", "Interoperability | DataChange-Sampling");
                    break;
                case "NodeManagementReferences":
                    data.SetProperty("Compliance", "Interoperability | NodeManagement-AddRef");
                    data.SetProperty("Compliance", "Interoperability | NodeManagement-DeleteRef");
                    break;
                case "ConditionTypesBrowse":
                    data.SetProperty("Compliance", "Interoperability | AC-BrowseTypes");
                    break;
                case "ConditionEnableDisable":
                    data.SetProperty("Compliance", "Interoperability | AC-MethodEnabling");
                    break;
                case "AlarmConfirm":
                    data.SetProperty("Compliance", "Interoperability | AC-Confirm");
                    break;
            }
            return data;
        }

        [OneTimeSetUp]
        public async Task OneTimeSetUpAsync()
        {
            m_pkiRoot = InteropPki.CreateRoot();
            // All node managers: the TestData model holds the custom structure
            // types the complex type check decodes. Operation limits: the read
            // limit check crosses MaxNodesPerRead.
            m_serverFixture = new ServerFixture<ReferenceServer>(t => new ReferenceServer(t))
            {
                AutoAccept = true,
                SecurityNone = true,
                AllNodeManagers = true,
                OperationLimits = true
            };
            await m_serverFixture.LoadConfigurationAsync(InteropPki.ServerPki(m_pkiRoot)).ConfigureAwait(false);
            // The fixture only advertises anonymous logon; the user name cases
            // log on as a user of the reference server's user database.
            m_serverFixture.Config.ServerConfiguration!.UserTokenPolicies +=
                new UserTokenPolicy(UserTokenType.UserName);
            // The X509UserToken check logs on with a self-signed user
            // certificate, which must be explicitly trusted as a user token:
            // the reference server never auto-accepts user certificates.
            // Every peer gets the same certificate, as a PFX (the 1.5 peer)
            // or as DER plus an unencrypted PKCS#8 PEM key (foreign peers).
            m_serverFixture.Config.ServerConfiguration.UserTokenPolicies +=
                new UserTokenPolicy(UserTokenType.Certificate);
            await m_serverFixture.StartAsync().ConfigureAwait(false);
            using Certificate userCertificate = CertificateBuilder
                .Create("CN=InteropUser, O=OPC Foundation")
                .SetRSAKeySize(2048)
                .CreateForRSA();
            m_x509UserCertificatePath = Path.Combine(m_pkiRoot, "x509-user.pfx");
            File.WriteAllBytes(m_x509UserCertificatePath, userCertificate.Export(X509ContentType.Pfx));
            m_x509UserCertificateDerPath = Path.Combine(m_pkiRoot, "x509-user.der");
            File.WriteAllBytes(m_x509UserCertificateDerPath, userCertificate.RawData);
            m_x509UserKeyPemPath = Path.Combine(m_pkiRoot, "x509-user.key.pem");
            File.WriteAllBytes(m_x509UserKeyPemPath, PEMWriter.ExportPrivateKeyAsPEM(userCertificate));
            await using (ITrustListTransaction transaction = await m_serverFixture.Config.CertificateManager
                .BeginUpdateAsync(TrustListIdentifier.Users).ConfigureAwait(false))
            {
                await transaction.AddTrustedCertificateAsync(userCertificate).ConfigureAwait(false);
                await transaction.CommitAsync().ConfigureAwait(false);
            }
            m_serverUrl = string.Format(
                CultureInfo.InvariantCulture,
                "opc.tcp://localhost:{0}/{1}",
                m_serverFixture.Port,
                nameof(ReferenceServer));
        }

        [OneTimeTearDown]
        public async Task OneTimeTearDownAsync()
        {
            foreach (Task<PeerRun> run in m_runs.Values)
            {
                try
                {
                    await run.ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Already reported by the tests that awaited it.
                }
            }
            if (m_serverFixture != null)
            {
                await m_serverFixture.StopAsync().ConfigureAwait(false);
            }
            InteropPki.Delete(m_pkiRoot);
        }

        /// <summary>
        /// A session-level check of the 1.5 client in one security
        /// configuration: discovery and session, namespace array, structure
        /// decoding, browse, translate, read, write, method calls,
        /// subscription and close.
        /// </summary>
        [Test]
        [TestCaseSource(nameof(BasicCases))]
        public async Task LegacyClientCheckAsync(string configuration, string check)
        {
            (string policy, MessageSecurityMode mode, bool userName) = s_securityConfigurations[configuration];
            var arguments = new List<string>
            {
                "--policy", policy,
                "--mode", mode.ToString(),
                "--checks", string.Join(",", s_basicChecks)
            };
            if (userName)
            {
                // A user of the reference server's user database.
                arguments.AddRange(["--user", "user1", "--password", "password"]);
            }
            PeerRun run = await GetRunAsync(configuration, arguments).ConfigureAwait(false);
            run.AssertPassed(check);
        }

        /// <summary>
        /// The 1.5 client loads and decodes the custom data types of the 2.0
        /// server (structures, unions, optional fields, enumerations) and
        /// writes them back; sends messages much larger than a chunk; crosses
        /// the server's MaxByteStringLength and MaxNodesPerRead; and pages a
        /// browse with continuation points.
        /// </summary>
        [Test]
        [TestCaseSource(nameof(ExtendedCases))]
        public async Task LegacyClientExtendedCheckAsync(string check)
        {
            PeerRun run = await GetRunAsync(
                "extended",
                [
                    "--policy", SecurityPolicies.Basic256Sha256,
                    "--mode", nameof(MessageSecurityMode.SignAndEncrypt),
                    "--checks", string.Join(",", s_extendedChecks)
                ]).ConfigureAwait(false);
            run.AssertPassed(check);
        }

        /// <summary>
        /// The peer client's event, alarm, subscription, identity and service
        /// checks against the 2.0 reference server (with the Alarms, TestData
        /// and history node managers) on a Basic256Sha256 SignAndEncrypt channel.
        /// </summary>
        [Test]
        [TestCaseSource(nameof(FeatureCases))]
        public async Task LegacyClientFeatureCheckAsync(string check)
        {
            PeerRun run = await GetRunAsync(
                "features",
                [
                    "--policy", SecurityPolicies.Basic256Sha256,
                    "--mode", nameof(MessageSecurityMode.SignAndEncrypt),
                    "--checks", string.Join(",", s_featureChecks),
                    "--x509-user-cert", m_x509UserCertificatePath,
                    "--x509-user-cert-der", m_x509UserCertificateDerPath,
                    "--x509-user-key-pem", m_x509UserKeyPemPath
                ]).ConfigureAwait(false);
            run.AssertPassed(check);
        }

        /// <summary>
        /// The 1.5 client's checks for the Interoperability cases of the
        /// server test lab that the other runs do not cover (view filters,
        /// session user change, the subscription services one by one,
        /// references, condition types, Enable/Disable and Confirm), on a
        /// Basic256Sha256 SignAndEncrypt channel. Only the 1.5 peer
        /// implements them; the test is skipped with a foreign peer.
        /// </summary>
        [Test]
        [TestCaseSource(nameof(LabCases))]
        public async Task LegacyClientLabCheckAsync(string check)
        {
            string? peer = Environment.GetEnvironmentVariable(LegacyPeerProcess.PeerPathVariable);
            if (!string.IsNullOrEmpty(peer) &&
                !peer.EndsWith("Opc.Ua.Interop.LegacyPeer.dll", StringComparison.OrdinalIgnoreCase))
            {
                Assert.Ignore("Only the 1.5 peer implements the interoperability lab checks.");
            }
            PeerRun run = await GetRunAsync(
                "lab",
                [
                    "--policy", SecurityPolicies.Basic256Sha256,
                    "--mode", nameof(MessageSecurityMode.SignAndEncrypt),
                    "--checks", string.Join(",", s_labChecks)
                ]).ConfigureAwait(false);
            run.AssertPassed(check);
        }

        /// <summary>
        /// The 1.5 client keeps reading through a security token renewal of
        /// a SignAndEncrypt channel. Both stacks revise the token lifetime to
        /// at least 60 s and the client renews at 75 %, so this runs about a
        /// minute.
        /// </summary>
        [Test]
        public async Task LegacyClientTokenRenewalAsync()
        {
            PeerRun run = await GetRunAsync(
                "token-renewal",
                [
                    "--policy", SecurityPolicies.Basic256Sha256,
                    "--mode", nameof(MessageSecurityMode.SignAndEncrypt),
                    "--checks", "TokenRenewal",
                    "--token-lifetime", "60000",
                    "--token-test-seconds", "65"
                ]).ConfigureAwait(false);
            run.AssertPassed("Connect");
            run.AssertPassed("TokenRenewal");
            run.AssertPassed("CloseSession");
        }

        /// <summary>
        /// Starts the peer for a configuration once and shares the result
        /// between the tests that report its checks.
        /// </summary>
        private Task<PeerRun> GetRunAsync(string key, List<string> arguments)
        {
            if (!m_runs.TryGetValue(key, out Task<PeerRun>? run))
            {
                arguments.InsertRange(0,
                [
                    "client",
                    "--url", m_serverUrl,
                    "--pki", InteropPki.ClientPki(m_pkiRoot)
                ]);
                run = PeerRun.ExecuteAsync(s_clientTimeout, [.. arguments]);
                m_runs[key] = run;
            }
            return run;
        }
    }

    /// <summary>
    /// The outcome of a peer run in client mode.
    /// </summary>
    public sealed class PeerRun
    {
        public int ExitCode { get; private set; }
        public string Output { get; private set; } = null!;
        public IReadOnlyList<PeerCheckResult> Results { get; private set; } = null!;

        /// <summary>
        /// Asserts that the run completed (exit code 0 or 1 - all checks
        /// passed or some failed - and a SUMMARY line) and that the named
        /// check passed. A crash of the peer after its last result, e.g. while
        /// it disposes its session, fails every check of the run.
        /// </summary>
        public void AssertPassed(string check)
        {
            Assert.That(
                ExitCode,
                Is.AnyOf(0, 1),
                "The 1.5 client did not complete normally." + Environment.NewLine + Output);
            Assert.That(
                Output,
                Does.Contain("SUMMARY "),
                "The 1.5 client did not complete its checks." + Environment.NewLine + Output);
            PeerCheckResult.AssertPassed(Results, check, Output);
        }

        public static async Task<PeerRun> ExecuteAsync(TimeSpan timeout, params string[] arguments)
        {
            (LegacyPeerProcess peer, int exitCode) = await LegacyPeerProcess.RunAsync(timeout, arguments)
                .ConfigureAwait(false);
            using (peer)
            {
                return new PeerRun
                {
                    ExitCode = exitCode,
                    Output = peer.Output,
                    Results = peer.Results
                };
            }
        }
    }
}
