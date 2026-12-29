// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using NUnit.Framework;

namespace Opc.Ua.Core.Tests.Stack.Server
{
    /// <summary>
    /// Tests for the read-only channel evidence carried by <see cref="SecureChannelContext"/>.
    /// </summary>
    [TestFixture]
    [Category("SecureChannelContext")]
    [Parallelizable]
    public class SecureChannelContextTests
    {
        /// <summary>
        /// Missing evidence stays null rather than becoming empty: the session signature
        /// helpers hash an empty certificate but skip a missing one.
        /// </summary>
        [Test]
        public void MissingEvidenceIsNullNotEmpty()
        {
            var context = new SecureChannelContext("1", null, RequestEncoding.Binary);

            Assert.That(context.ClientChannelCertificate.IsNull, Is.True);
            Assert.That(context.ServerChannelCertificate.IsNull, Is.True);
            Assert.That(context.ChannelThumbprint.IsNull, Is.True);
        }

        /// <summary>
        /// Empty evidence stays empty and is not reported as null.
        /// </summary>
        [Test]
        public void EmptyEvidenceIsNotNull()
        {
            var context = new SecureChannelContext("1", null, RequestEncoding.Binary, [], [], []);

            Assert.That(context.ClientChannelCertificate.IsNull, Is.False);
            Assert.That(context.ClientChannelCertificate.IsEmpty, Is.True);
        }

        /// <summary>
        /// The evidence is a view of the transport's buffer, so contexts created for the
        /// requests of one channel share it without copying it.
        /// </summary>
        [Test]
        public void EvidenceWrapsTheTransportBufferWithoutCopying()
        {
            byte[] certificate = [1, 2, 3, 4];

            var first = new SecureChannelContext("1", null, RequestEncoding.Binary, certificate);
            var second = new SecureChannelContext("1", null, RequestEncoding.Binary, certificate);

            Assert.That(first.ClientChannelCertificate.Span.ToArray(), Is.EqualTo(certificate));
            Assert.That(
                first.ClientChannelCertificate.Span.Overlaps(second.ClientChannelCertificate.Span),
                Is.True);
            Assert.That(first.ClientChannelCertificate, Is.EqualTo(second.ClientChannelCertificate));
        }

        /// <summary>
        /// The context of a request keeps everything the transport said about the channel,
        /// also what a derived context adds, and leaves the context of the channel as it is.
        /// </summary>
        [Test]
        public void ForRequestKeepsTheChannelAndAddsTheRequest()
        {
            var credentials = new UserNameIdentityTokenHandler("user", "password"u8);
            var channel = new DerivedContext
            {
                LocaleIds = ["de"],
                BasicCredentials = credentials,
                UpstreamIdentity = new UserIdentity(),
                Extra = "extra"
            };

            SecureChannelContext request = channel.ForRequest(["fr", "en"], sessionlessInvokeUrisVersion: 7);

            Assert.That(request, Is.TypeOf<DerivedContext>());
            Assert.That(((DerivedContext)request).Extra, Is.EqualTo("extra"));
            Assert.That(request.SecureChannelId, Is.SameAs(channel.SecureChannelId));
            Assert.That(request.EndpointDescription, Is.SameAs(channel.EndpointDescription));
            Assert.That(request.ClientChannelCertificate, Is.EqualTo(channel.ClientChannelCertificate));
            Assert.That(request.BasicCredentials, Is.SameAs(credentials));
            Assert.That(request.UpstreamIdentity, Is.SameAs(channel.UpstreamIdentity));
            Assert.That(string.Join(",", request.LocaleIds.ToArray()!), Is.EqualTo("fr,en"));
            Assert.That(request.SessionlessInvokeUrisVersion, Is.EqualTo(7u));

            Assert.That(string.Join(",", channel.LocaleIds.ToArray()!), Is.EqualTo("de"));
            Assert.That(channel.SessionlessInvokeUrisVersion, Is.Null);
        }

        /// <summary>
        /// A request that names no locales keeps those of the transport.
        /// </summary>
        [Test]
        public void ForRequestWithoutLocalesKeepsThoseOfTheTransport()
        {
            var channel = new DerivedContext { LocaleIds = ["de"] };

            SecureChannelContext request = channel.ForRequest(default, sessionlessInvokeUrisVersion: 0);

            Assert.That(string.Join(",", request.LocaleIds.ToArray()!), Is.EqualTo("de"));
            Assert.That(request.SessionlessInvokeUrisVersion, Is.Zero);
        }

        private sealed class DerivedContext : SecureChannelContext
        {
            public DerivedContext()
                : base("1", new EndpointDescription(), RequestEncoding.Json, [1, 2, 3, 4])
            {
            }

            public string? Extra { get; init; }
        }
    }
}
