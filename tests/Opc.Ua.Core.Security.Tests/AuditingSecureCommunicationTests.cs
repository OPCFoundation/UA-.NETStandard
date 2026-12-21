// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Security.Certificates;
using ISession = Opc.Ua.Client.ISession;

namespace Opc.Ua.Core.Security.Tests
{
    /// <summary>
    /// Compliance tests for "Auditing Secure Communication" and "Best Practice –
    /// Audit Events": security related audit events reach only a Session over an
    /// encrypted channel whose user or application holds the rights to receive
    /// them (ReceiveEvents on the audit EventTypes, which the ns0 NodeSet grants
    /// to SecurityAdmin, Part 3 §8.55). The CTT scripts of these units are
    /// placeholders ("not implemented").
    /// </summary>
    /// <remarks>
    /// The test cases trigger the SecureChannel audit with "a connection using an
    /// untrusted certificate". The fixture's server accepts untrusted
    /// certificates (AutoAccept), so the tests use an expired certificate, which
    /// the OpenSecureChannel rejects with the same kind of security audit event
    /// (AuditCertificateEventType subtype / failed AuditOpenSecureChannelEvent).
    /// </remarks>
    [TestFixture]
    [Category("Conformance")]
    [Category("Auditing")]
    [NonParallelizable]
    public class AuditingSecureCommunicationTests : TestFixture
    {
        private const string Cu = "Auditing Secure Communication | ";

        private static readonly IdentityMappingRuleType s_anonymousRule = new()
        {
            CriteriaType = IdentityCriteriaType.Anonymous
        };

        public enum Trigger
        {
            /// <summary>OpenSecureChannel with a rejected certificate.</summary>
            SecureChannel,

            /// <summary>ActivateSession with a wrong password.</summary>
            ActivateSession
        }

        [Test]
        [Property("Compliance", Cu + "001")]
        public Task NoSecureChannelAuditOverNoneChannelAnonymousAsync()
        {
            return AssertAsync(MessageSecurityMode.None, null, Trigger.SecureChannel, expected: false);
        }

        [Test]
        [Property("Compliance", Cu + "002")]
        public Task NoSecureChannelAuditOverNoneChannelWithUserAsync()
        {
            return AssertAsync(MessageSecurityMode.None, SysAdmin, Trigger.SecureChannel, expected: false);
        }

        [Test]
        [Property("Compliance", Cu + "003")]
        public Task NoSecureChannelAuditOverSignedChannelAsync()
        {
            return AssertAsync(MessageSecurityMode.Sign, SysAdmin, Trigger.SecureChannel, expected: false);
        }

        [Test]
        [Property("Compliance", Cu + "004")]
        public Task NoSecureChannelAuditForAnonymousWithoutRightsAsync()
        {
            return AssertAsync(MessageSecurityMode.SignAndEncrypt, null, Trigger.SecureChannel, expected: false);
        }

        [Test]
        [Property("Compliance", Cu + "005")]
        public Task SecureChannelAuditForAnonymousOfAnApplicationWithRightsAsync()
        {
            return AssertAsync(
                MessageSecurityMode.SignAndEncrypt, null, Trigger.SecureChannel, expected: true, grantApplication: true);
        }

        [Test]
        [Property("Compliance", Cu + "006")]
        public Task SecureChannelAuditForUserWithRightsOverEncryptedChannelAsync()
        {
            return AssertAsync(MessageSecurityMode.SignAndEncrypt, SysAdmin, Trigger.SecureChannel, expected: true);
        }

        [Test]
        [Property("Compliance", Cu + "007")]
        public Task NoActivateSessionAuditOverNoneChannelAnonymousAsync()
        {
            return AssertAsync(MessageSecurityMode.None, null, Trigger.ActivateSession, expected: false);
        }

        [Test]
        [Property("Compliance", Cu + "008")]
        public Task NoActivateSessionAuditOverNoneChannelWithUserAsync()
        {
            return AssertAsync(MessageSecurityMode.None, SysAdmin, Trigger.ActivateSession, expected: false);
        }

        [Test]
        [Property("Compliance", Cu + "009")]
        public Task NoActivateSessionAuditOverSignedChannelAsync()
        {
            return AssertAsync(MessageSecurityMode.Sign, SysAdmin, Trigger.ActivateSession, expected: false);
        }

        [Test]
        [Property("Compliance", Cu + "010")]
        public Task NoActivateSessionAuditForAnonymousWithoutRightsAsync()
        {
            return AssertAsync(MessageSecurityMode.SignAndEncrypt, null, Trigger.ActivateSession, expected: false);
        }

        [Test]
        [Property("Compliance", Cu + "011")]
        public Task ActivateSessionAuditForAnonymousOfAnApplicationWithRightsAsync()
        {
            return AssertAsync(
                MessageSecurityMode.SignAndEncrypt, null, Trigger.ActivateSession, expected: true, grantApplication: true);
        }

        [Test]
        [Property("Compliance", Cu + "012")]
        public Task ActivateSessionAuditForUserWithRightsOverEncryptedChannelAsync()
        {
            return AssertAsync(MessageSecurityMode.SignAndEncrypt, SysAdmin, Trigger.ActivateSession, expected: true);
        }

        /// <summary>
        /// Anonymous and a user without privileges receive no audit event over a
        /// secure connection; a SecurityAdmin user does.
        /// </summary>
        [Test]
        [Property("Compliance", "Best Practice – Audit Events | 001")]
        public async Task AuditEventsAreRestrictedToAuthorizedUsersAsync()
        {
            await AssertAsync(MessageSecurityMode.SignAndEncrypt, null, Trigger.ActivateSession, expected: false)
                .ConfigureAwait(false);
            await AssertAsync(
                MessageSecurityMode.SignAndEncrypt,
                new UserIdentity("user1", "password"u8),
                Trigger.ActivateSession,
                expected: false).ConfigureAwait(false);
            await AssertAsync(MessageSecurityMode.SignAndEncrypt, SysAdmin, Trigger.ActivateSession, expected: true)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Audit events reach a privileged user over a secure connection and are
        /// not sent over an unsecure one (the best practice allows them there
        /// with a warning; the server does not send them at all).
        /// </summary>
        [Test]
        [Property("Compliance", "Best Practice – Audit Events | 002")]
        public async Task AuditEventsAreRestrictedToSecureConnectionsAsync()
        {
            await AssertAsync(MessageSecurityMode.None, SysAdmin, Trigger.ActivateSession, expected: false)
                .ConfigureAwait(false);
            await AssertAsync(MessageSecurityMode.SignAndEncrypt, SysAdmin, Trigger.ActivateSession, expected: true)
                .ConfigureAwait(false);
        }

        private static UserIdentity SysAdmin => new("sysadmin", "demo"u8);

        private async Task AssertAsync(
            MessageSecurityMode mode,
            UserIdentity? identity,
            Trigger trigger,
            bool expected,
            bool grantApplication = false)
        {
            Server.IRoleManager roleManager = ReferenceServer.CurrentInstance!.RoleManager!;
            string applicationUri = $"urn:localhost:opcfoundation.org:AuditSecureCommApp:{Guid.NewGuid():N}";
            CertSessionContext? application = null;
            if (grantApplication)
            {
                // Application roles need a client certificate that passed validation
                // (an auto-accepted certificate grants none), so the test application
                // certificate goes into the server's trusted peer store first.
#pragma warning disable CA2000 // ownership moves to the CertSessionContext
                Certificate certificate = TestCertificateFactory.CreateValidAppInstanceCert(
                    "CN=AuditSecureCommApp, O=OPC Foundation", applicationUri);
#pragma warning restore CA2000
                var certificates = (CertificateManager)ReferenceServer.CertificateManager!;
                using (ICertificateStore trusted = certificates.OpenTrustedStore(TrustListIdentifier.Peers))
                {
                    await trusted.AddAsync(certificate).ConfigureAwait(false);
                }
                // drop the cached validation state so the next channel sees the new trust.
                certificates.NotifyTrustListChanged(TrustListIdentifier.Peers, trustChanged: true, crlChanged: false);
                application = await CertSessionContext.CreateAsync(certificate, applicationUri, Telemetry)
                    .ConfigureAwait(false);
                // Applications restricts a Role to the listed applications; the Role
                // still needs an identity rule (Part 3 §4.9.2), here Anonymous.
                ServiceResult added = roleManager.AddApplication(ObjectIds.WellKnownRole_SecurityAdmin, applicationUri);
                Assert.That(ServiceResult.IsGood(added), Is.True, $"AddApplication: {added}");
                ServiceResult identityAdded = roleManager.AddIdentity(ObjectIds.WellKnownRole_SecurityAdmin, s_anonymousRule);
                Assert.That(ServiceResult.IsGood(identityAdded), Is.True, $"AddIdentity: {identityAdded}");
            }
            try
            {
                ISession monitor = application == null
                    ? await OpenMonitorAsync(mode, identity).ConfigureAwait(false)
                    : await application.OpenSessionAsync(await SecureEndpointAsync(application.ClientConfig)
                        .ConfigureAwait(false), Telemetry).ConfigureAwait(false);
                await using AuditEventRecorder recorder = await AuditEventRecorder.StartAsync(monitor, true)
                    .ConfigureAwait(false);

                string marker = await RunTriggerAsync(trigger).ConfigureAwait(false);

                Func<AuditEventRecord, bool> match = trigger == Trigger.ActivateSession
                    ? e => e.EventType == ObjectTypeIds.AuditActivateSessionEventType && e.ClientUserId == marker
                    : e => e.Status == false &&
                        (e.EventType == ObjectTypeIds.AuditCertificateExpiredEventType ||
                            e.EventType == ObjectTypeIds.AuditOpenSecureChannelEventType);
                List<AuditEventRecord> events = expected
                    ? await recorder.WaitForAsync(match).ConfigureAwait(false)
                    : await recorder.CollectAsync(match, TimeSpan.FromSeconds(3)).ConfigureAwait(false);

                if (expected)
                {
                    Assert.That(
                        events,
                        Is.Not.Empty,
                        $"{mode}/{identity?.DisplayName ?? "Anonymous"} must receive the {trigger} audit. " +
                        $"Monitor roles: {MonitorRoles(monitor)}");
                }
                else
                {
                    Assert.That(
                        recorder.Received,
                        Is.Empty,
                        $"{mode}/{identity?.DisplayName ?? "Anonymous"} must not receive audit events: " +
                        string.Join("; ", recorder.Received));
                }
            }
            finally
            {
                if (application != null)
                {
                    roleManager.RemoveApplication(ObjectIds.WellKnownRole_SecurityAdmin, applicationUri);
                    roleManager.RemoveIdentity(ObjectIds.WellKnownRole_SecurityAdmin, s_anonymousRule);
                    await application.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        private string MonitorRoles(ISession monitor)
        {
            foreach (Server.ISession s in ReferenceServer.CurrentInstance!.SessionManager.GetSessions())
            {
                if (s.Id == monitor.SessionId)
                {
                    return $"{string.Join(",", s.EffectiveIdentity.GrantedRoleIds.ToArray()!)} " +
                        $"cert={s.ClientCertificate?.Subject}";
                }
            }
            return "session not found";
        }

        private async Task<ConfiguredEndpoint> SecureEndpointAsync(ApplicationConfiguration configuration)
        {
            ArrayOf<EndpointDescription> endpoints = await ClientFixture.GetEndpointsAsync(ServerUrl)
                .ConfigureAwait(false);
            EndpointDescription endpoint = endpoints.ToArray()!.First(e =>
                e.EndpointUrl!.StartsWith(Utils.UriSchemeOpcTcp, StringComparison.Ordinal) &&
                e.SecurityMode == MessageSecurityMode.SignAndEncrypt &&
                e.SecurityPolicyUri == SecurityPolicies.Basic256Sha256);
            var endpointConfiguration = EndpointConfiguration.Create(configuration);
            endpointConfiguration.OperationTimeout = 15000;
            return new ConfiguredEndpoint(null, endpoint, endpointConfiguration);
        }

        private async Task<ISession> OpenMonitorAsync(MessageSecurityMode mode, UserIdentity? identity)
        {
            ArrayOf<EndpointDescription> endpoints = await ClientFixture.GetEndpointsAsync(ServerUrl)
                .ConfigureAwait(false);
            EndpointDescription? endpoint = endpoints.ToArray()!.FirstOrDefault(e =>
                e.EndpointUrl!.StartsWith(Utils.UriSchemeOpcTcp, StringComparison.Ordinal) &&
                e.SecurityMode == mode &&
                (mode == MessageSecurityMode.None || e.SecurityPolicyUri == SecurityPolicies.Basic256Sha256));
            if (endpoint == null)
            {
                Assert.Ignore($"The server offers no {mode} endpoint.");
            }
            var configuration = EndpointConfiguration.Create(ClientFixture.Config);
            configuration.OperationTimeout = 15000;
            return await ClientFixture.ConnectAsync(
                new ConfiguredEndpoint(null, endpoint, configuration), identity).ConfigureAwait(false);
        }

        /// <summary>
        /// Runs the audited action. Returns the user name of the rejected
        /// ActivateSession so the event can be told apart.
        /// </summary>
        private async Task<string> RunTriggerAsync(Trigger trigger)
        {
            if (trigger == Trigger.ActivateSession)
            {
                string user = $"audit-sc-{Guid.NewGuid():N}";
                try
                {
                    ISession s = await OpenAuxSessionAsync(
                        SecurityPolicies.Basic256Sha256, new UserIdentity(user, "wrong"u8)).ConfigureAwait(false);
                    await s.CloseAsync(2000, true, CancellationToken.None).ConfigureAwait(false);
                    s.Dispose();
                    Assert.Fail("A wrong password must be rejected.");
                }
                catch (ServiceResultException ex) when (
                    ex.StatusCode == StatusCodes.BadUserAccessDenied ||
                    ex.StatusCode == StatusCodes.BadIdentityTokenRejected ||
                    ex.StatusCode == StatusCodes.BadIdentityTokenInvalid)
                {
                    // expected: the identity is rejected; any other failure (a
                    // transport error before ActivateSession) fails the test.
                }
                return user;
            }

            string uri = $"urn:localhost:opcfoundation.org:AuditSecureComm:{Guid.NewGuid():N}";
#pragma warning disable CA2000 // ownership moves to the CertSessionContext
            Certificate expired = TestCertificateFactory.CreateExpiredAppInstanceCert(
                "CN=AuditSecureComm, O=OPC Foundation", uri);
#pragma warning restore CA2000
            CertSessionContext context = await CertSessionContext.CreateAsync(expired, uri, Telemetry)
                .ConfigureAwait(false);
            await using (context.ConfigureAwait(false))
            {
                ArrayOf<EndpointDescription> endpoints = await ClientFixture.GetEndpointsAsync(ServerUrl)
                    .ConfigureAwait(false);
                EndpointDescription endpoint = endpoints.ToArray()!.First(e =>
                    e.EndpointUrl!.StartsWith(Utils.UriSchemeOpcTcp, StringComparison.Ordinal) &&
                    e.SecurityMode == MessageSecurityMode.SignAndEncrypt &&
                    e.SecurityPolicyUri == SecurityPolicies.Basic256Sha256);
                var configuration = EndpointConfiguration.Create(context.ClientConfig);
                configuration.OperationTimeout = 10000;
                try
                {
                    ISession s = await context.OpenSessionAsync(
                        new ConfiguredEndpoint(null, endpoint, configuration), Telemetry).ConfigureAwait(false);
                    s.Dispose();
                    Assert.Fail("An expired certificate must be rejected.");
                }
                catch (ServiceResultException ex) when (
                    ex.StatusCode == StatusCodes.BadCertificateTimeInvalid ||
                    ex.StatusCode == StatusCodes.BadCertificateIssuerTimeInvalid)
                {
                    // expected: the time-validity check rejects the certificate;
                    // any other failure fails the test.
                }
            }
            return string.Empty;
        }
    }
}
