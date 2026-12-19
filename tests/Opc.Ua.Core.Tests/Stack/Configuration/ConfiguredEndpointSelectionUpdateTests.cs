// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using NUnit.Framework;

namespace Opc.Ua.Core.Tests.Stack.Configuration
{
    /// <summary>
    /// A discovery update of an endpoint selected through discovery is compared
    /// with the selection for the selected Server application only, so it must
    /// also select its endpoint from that application.
    /// </summary>
    [TestFixture]
    [Category("Configuration")]
    [Parallelizable]
    public sealed class ConfiguredEndpointSelectionUpdateTests
    {
        private const string kUrl = "opc.tcp://plc:4840";
        private const string kRealUri = "urn:plc:server";
        private const string kSpoofedUri = "urn:spoofed";
        private static readonly Uri s_endpointUrl = new(kUrl);

        /// <summary>
        /// The first reply lists only a Sign endpoint under a spoofed application.
        /// The update keeps that entry and adds the real application's complete
        /// list. The selection check passes for the spoofed application, and the
        /// update must not move the endpoint to the real application: CreateSession
        /// would then compare with the real application's complete list and miss
        /// that the selection hid SignAndEncrypt.
        /// </summary>
        [Test]
        public void UpdateDoesNotMoveToAnUncheckedApplication()
        {
            EndpointDescription spoofedSign = Endpoint(
                kSpoofedUri, MessageSecurityMode.Sign, SecurityPolicies.Basic256Sha256, 1);
            ConfiguredEndpoint configured = Select(spoofedSign, [spoofedSign]);

            ArrayOf<EndpointDescription> update =
            [
                Endpoint(kSpoofedUri, MessageSecurityMode.Sign, SecurityPolicies.Basic256Sha256, 1),
                Endpoint(kRealUri, MessageSecurityMode.Sign, SecurityPolicies.Basic256Sha256, 5),
                Endpoint(kRealUri, MessageSecurityMode.SignAndEncrypt, SecurityPolicies.Basic256Sha256, 10)
            ];

            configured.ApplyDiscoveryUpdate(
                update,
                null,
                s_endpointUrl,
                s_endpointUrl,
                MessageSecurityMode.Sign,
                SecurityPolicies.Basic256Sha256);

            Assert.That(configured.Description.Server.ApplicationUri, Is.EqualTo(kSpoofedUri));
            Assert.That(configured.Description.SecurityLevel, Is.EqualTo(1));
        }

        /// <summary>
        /// The selection is compared once, with the first update. A second update
        /// with the same reply, for example when the connect is retried with the
        /// same endpoint, still selects from the application that was checked, also
        /// on a copy of the endpoint.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public void RepeatedUpdateStaysOnTheCheckedApplication(bool copy)
        {
            EndpointDescription spoofedSign = Endpoint(
                kSpoofedUri, MessageSecurityMode.Sign, SecurityPolicies.Basic256Sha256, 1);
            ConfiguredEndpoint configured = Select(spoofedSign, [spoofedSign]);

            for (int ii = 0; ii < 2; ii++)
            {
                ArrayOf<EndpointDescription> update =
                [
                    Endpoint(kSpoofedUri, MessageSecurityMode.Sign, SecurityPolicies.Basic256Sha256, 1),
                    Endpoint(kRealUri, MessageSecurityMode.Sign, SecurityPolicies.Basic256Sha256, 5),
                    Endpoint(kRealUri, MessageSecurityMode.SignAndEncrypt, SecurityPolicies.Basic256Sha256, 10)
                ];

                configured.ApplyDiscoveryUpdate(
                    update,
                    null,
                    s_endpointUrl,
                    s_endpointUrl,
                    MessageSecurityMode.Sign,
                    SecurityPolicies.Basic256Sha256);

                Assert.That(configured.Description.Server.ApplicationUri, Is.EqualTo(kSpoofedUri));
                if (copy)
                {
                    var copied = new ConfiguredEndpoint(
                        null, CoreUtils.Clone(configured.Description)!, EndpointConfiguration.Create());
                    copied.Update(configured);
                    configured = copied;
                }
            }
        }

        /// <summary>
        /// An update without the endpoints of the checked application is refused.
        /// </summary>
        [Test]
        public void UpdateWithoutTheCheckedApplicationIsRefused()
        {
            EndpointDescription spoofedSign = Endpoint(
                kSpoofedUri, MessageSecurityMode.Sign, SecurityPolicies.Basic256Sha256, 1);
            ConfiguredEndpoint configured = Select(spoofedSign, [spoofedSign]);

            ArrayOf<EndpointDescription> update =
            [
                Endpoint(kRealUri, MessageSecurityMode.Sign, SecurityPolicies.Basic256Sha256, 5),
                Endpoint(kRealUri, MessageSecurityMode.SignAndEncrypt, SecurityPolicies.Basic256Sha256, 10)
            ];

            ServiceResultException ex = Assert.Throws<ServiceResultException>(() =>
                configured.ApplyDiscoveryUpdate(
                    update,
                    null,
                    s_endpointUrl,
                    s_endpointUrl,
                    MessageSecurityMode.Sign,
                    SecurityPolicies.Basic256Sha256));
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));
        }

        /// <summary>
        /// An update that lists another application next to the selected one, and
        /// the selected options once per host, selects from the selected application.
        /// </summary>
        [Test]
        public void UpdateWithOtherApplicationsAndDuplicatesSelectsTheCheckedApplication()
        {
            EndpointDescription[] real =
            [
                Endpoint(kRealUri, MessageSecurityMode.Sign, SecurityPolicies.Basic256Sha256, 5),
                Endpoint(kRealUri, MessageSecurityMode.SignAndEncrypt, SecurityPolicies.Basic256Sha256, 10)
            ];
            ConfiguredEndpoint configured = Select(CoreUtils.Clone(real[1])!, real);

            EndpointDescription perHost = Endpoint(
                kRealUri, MessageSecurityMode.SignAndEncrypt, SecurityPolicies.Basic256Sha256, 10);
            perHost.EndpointUrl = "opc.tcp://192.0.2.10:4840";
            ArrayOf<EndpointDescription> update =
            [
                .. real,
                perHost,
                Endpoint("urn:other", MessageSecurityMode.SignAndEncrypt, SecurityPolicies.Basic256Sha256, 200)
            ];

            configured.ApplyDiscoveryUpdate(
                update,
                null,
                s_endpointUrl,
                s_endpointUrl,
                MessageSecurityMode.SignAndEncrypt,
                SecurityPolicies.Basic256Sha256);

            Assert.That(configured.Description.Server.ApplicationUri, Is.EqualTo(kRealUri));
            Assert.That(configured.Description.SecurityMode, Is.EqualTo(MessageSecurityMode.SignAndEncrypt));
        }

        private static ConfiguredEndpoint Select(
            EndpointDescription selected,
            ArrayOf<EndpointDescription> endpoints)
        {
            ConfiguredEndpoint.SetSelectionEndpoints(selected, endpoints);
            return new ConfiguredEndpoint(null, selected, EndpointConfiguration.Create());
        }

        private static EndpointDescription Endpoint(
            string applicationUri,
            MessageSecurityMode mode,
            string policy,
            byte level)
        {
            return new EndpointDescription
            {
                EndpointUrl = kUrl,
                SecurityMode = mode,
                SecurityPolicyUri = policy,
                SecurityLevel = level,
                TransportProfileUri = Profiles.UaTcpTransport,
                Server = new ApplicationDescription { ApplicationUri = applicationUri },
                UserIdentityTokens =
                [
                    new UserTokenPolicy(UserTokenType.Anonymous) { PolicyId = "anonymous" }
                ]
            };
        }
    }
}
