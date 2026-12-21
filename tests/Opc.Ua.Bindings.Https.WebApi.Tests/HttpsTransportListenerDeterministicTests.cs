// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.IO;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace Opc.Ua.Bindings.Https.WebApi.Tests
{
    /// <summary>
    /// Deterministic, socket-free unit tests for the public transport
    /// listener factories and the terminal request-dispatch routing in
    /// <see cref="HttpsTransportListener"/>. Covers the factory
    /// <c>UriScheme</c> / <c>Create</c> surface and the non-POST
    /// <c>405 Method Not Allowed</c> branch of
    /// <see cref="Startup.DispatchListenerRequestAsync"/> using an in-memory
    /// <see cref="DefaultHttpContext"/> (no Kestrel host, sockets, ports,
    /// certificates or TLS handshakes).
    /// </summary>
    [TestFixture]
    [Category("HttpsTransportListenerDeterministic")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public class HttpsTransportListenerDeterministicTests
    {
        [Test]
        public void HttpsTransportListenerFactoryUriSchemeIsHttps()
        {
            var factory = new HttpsTransportListenerFactory();

            Assert.That(factory.UriScheme, Is.EqualTo(Utils.UriSchemeHttps));
        }

        [Test]
        public void OpcHttpsTransportListenerFactoryUriSchemeIsOpcHttps()
        {
            var factory = new OpcHttpsTransportListenerFactory();

            Assert.That(factory.UriScheme, Is.EqualTo(Utils.UriSchemeOpcHttps));
        }

        [Test]
        public void WssTransportListenerFactoryUriSchemeIsWss()
        {
            var factory = new WssTransportListenerFactory();

            Assert.That(factory.UriScheme, Is.EqualTo(Utils.UriSchemeWss));
        }

        [Test]
        public void OpcWssTransportListenerFactoryUriSchemeIsOpcWss()
        {
            var factory = new OpcWssTransportListenerFactory();

            Assert.That(factory.UriScheme, Is.EqualTo(Utils.UriSchemeOpcWss));
        }

        [Test]
        public async Task HttpsTransportListenerFactoryCreateReturnsHttpsListenerAsync()
        {
            var factory = new HttpsTransportListenerFactory();

            await using ITransportListener listener = factory.Create(new TestTelemetryContext());

            Assert.That(listener, Is.InstanceOf<HttpsTransportListener>());
            Assert.That(listener.UriScheme, Is.EqualTo(Utils.UriSchemeHttps));
        }

        [Test]
        public async Task OpcHttpsTransportListenerFactoryCreateReturnsOpcHttpsListenerAsync()
        {
            var factory = new OpcHttpsTransportListenerFactory();

            await using ITransportListener listener = factory.Create(new TestTelemetryContext());

            Assert.That(listener, Is.InstanceOf<HttpsTransportListener>());
            Assert.That(listener.UriScheme, Is.EqualTo(Utils.UriSchemeOpcHttps));
        }

        [Test]
        public async Task WssTransportListenerFactoryCreateReturnsWssListenerAsync()
        {
            var factory = new WssTransportListenerFactory();

            await using ITransportListener listener = factory.Create(new TestTelemetryContext());

            Assert.That(listener, Is.InstanceOf<HttpsTransportListener>());
            Assert.That(listener.UriScheme, Is.EqualTo(Utils.UriSchemeWss));
        }

        [Test]
        public async Task OpcWssTransportListenerFactoryCreateReturnsOpcWssListenerAsync()
        {
            var factory = new OpcWssTransportListenerFactory();

            await using ITransportListener listener = factory.Create(new TestTelemetryContext());

            Assert.That(listener, Is.InstanceOf<HttpsTransportListener>());
            Assert.That(listener.UriScheme, Is.EqualTo(Utils.UriSchemeOpcWss));
        }

        [TestCase("GET")]
        [TestCase("PUT")]
        [TestCase("DELETE")]
        [TestCase("HEAD")]
        public async Task DispatchListenerRequestForNonPostReturnsMethodNotAllowedAsync(string method)
        {
            var factory = new HttpsTransportListenerFactory();
            await using ITransportListener created = factory.Create(new TestTelemetryContext());
            var listener = (HttpsTransportListener)created;
            var context = new DefaultHttpContext
            {
                Request =
                {
                    Method = method
                },
                Response =
                {
                    Body = new MemoryStream()
                }
            };

            await Startup.DispatchListenerRequestAsync(listener, context).ConfigureAwait(false);

            Assert.That(context.Response.StatusCode, Is.EqualTo((int)HttpStatusCode.MethodNotAllowed));
            Assert.That(context.Response.ContentType, Is.EqualTo("text/plain"));
            Assert.That(context.Response.ContentLength, Is.Zero);
        }

        [Test]
        public async Task SharedKestrelHostRoutesRootSubPathsWhenSiblingListenerRegisteredAsync()
        {
            var factory = new HttpsTransportListenerFactory();
            await using ITransportListener rootCreated = factory.Create(new TestTelemetryContext());
            await using ITransportListener subCreated = factory.Create(new TestTelemetryContext());
            var rootListener = (HttpsTransportListener)rootCreated;
            var subListener = (HttpsTransportListener)subCreated;

            var sharedHost = new SharedKestrelHost(new SharedHostKey("localhost", 8443), "thumbprint");
            sharedHost.AddListener("/", rootListener);
            sharedHost.AddListener("/other", subListener);

            Assert.Multiple(() =>
            {
                Assert.That(sharedHost.RouteByPath("/"), Is.SameAs(rootListener));
                Assert.That(sharedHost.RouteByPath("/read"), Is.SameAs(rootListener));
                Assert.That(sharedHost.RouteByPath("/discovery"), Is.SameAs(rootListener));
                Assert.That(sharedHost.RouteByPath("/other2"), Is.SameAs(rootListener));
                Assert.That(sharedHost.RouteByPath("/other"), Is.SameAs(subListener));
                Assert.That(sharedHost.RouteByPath("/other/read"), Is.SameAs(subListener));
            });
        }

        private sealed class TestTelemetryContext : TelemetryContextBase
        {
            public TestTelemetryContext()
                : base(NullLoggerFactory.Instance)
            {
            }
        }
    }
}
