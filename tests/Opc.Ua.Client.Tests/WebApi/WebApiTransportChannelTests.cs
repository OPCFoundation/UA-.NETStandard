// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Bindings;
using Opc.Ua.Client.Historian;
using Opc.Ua.Client.Subscriptions.Fakes;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Client.WebApi;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Tests;

namespace Opc.Ua.Client.Tests.WebApi
{
    [TestFixture]
    [Category("Client")]
    [Category("WebApi")]
    public sealed class WebApiTransportChannelTests
    {
        [Test]
        public void ConstructorRejectsNullTelemetry()
        {
            Assert.That(
                () => new WebApiTransportChannel(null!),
                Throws.TypeOf<ArgumentNullException>());
        }

        [Test]
        public void DefaultPropertiesAreStableBeforeOpen()
        {
            using var channel = new WebApiTransportChannel(NUnitTelemetryContext.Create());
            channel.OnTokenActivated += (_, _, _) => { };
            channel.OnTokenActivated -= (_, _, _) => { };
            channel.OperationTimeout = 1234;

            Assert.That(channel.UriScheme, Is.EqualTo(global::Opc.Ua.Utils.UriSchemeOpcHttpsWebApi));
            Assert.That(channel.SupportedFeatures, Is.EqualTo(TransportChannelFeatures.None));
            Assert.That(channel.CurrentToken, Is.Not.Null);
            Assert.That(channel.ChannelThumbprint, Is.Empty);
            Assert.That(channel.ClientChannelCertificate, Is.Empty);
            Assert.That(channel.ServerChannelCertificate, Is.Empty);
            Assert.That(channel.OperationTimeout, Is.EqualTo(1234));
        }

        [Test]
        public void ConnectedPropertiesThrowBadNotConnectedBeforeOpen()
        {
            using var channel = new WebApiTransportChannel(NUnitTelemetryContext.Create());

            ServiceResultException endpoint = Assert.Throws<ServiceResultException>(
                () => _ = channel.EndpointDescription);
            ServiceResultException configuration = Assert.Throws<ServiceResultException>(
                () => _ = channel.EndpointConfiguration);
            ServiceResultException context = Assert.Throws<ServiceResultException>(
                () => _ = channel.MessageContext);

            Assert.That(endpoint.StatusCode, Is.EqualTo(StatusCodes.BadNotConnected));
            Assert.That(configuration.StatusCode, Is.EqualTo(StatusCodes.BadNotConnected));
            Assert.That(context.StatusCode, Is.EqualTo(StatusCodes.BadNotConnected));
        }

        [Test]
        public void OpenRejectsNullArguments()
        {
            using var channel = new WebApiTransportChannel(NUnitTelemetryContext.Create());
            var settings = new TransportChannelSettings();
            var connection = new Mock<ITransportWaitingConnection>();
            connection.SetupGet(c => c.EndpointUrl).Returns(new Uri("https://localhost:4843/"));

            Assert.That(
                async () => await channel.OpenAsync((Uri)null!, settings, CancellationToken.None)
                    .ConfigureAwait(false),
                Throws.TypeOf<ArgumentNullException>());
            Assert.That(
                async () => await channel.OpenAsync(new Uri("https://localhost:4843/"), null!, CancellationToken.None)
                    .ConfigureAwait(false),
                Throws.TypeOf<ArgumentNullException>());
            Assert.That(
                async () => await channel.OpenAsync((ITransportWaitingConnection)null!, settings, CancellationToken.None)
                    .ConfigureAwait(false),
                Throws.TypeOf<ArgumentNullException>());
        }

        [TestCase(true)]
        [TestCase(false)]
        public void DisposingTheTlsHandlerDisposesItsClientCertificate(bool validateServer)
        {
            using Certificate certificate = CertificateBuilder.Create("CN=WebApiClient")
                .SetRSAKeySize(2048)
                .CreateForRSA();
            using var channel = new WebApiTransportChannel(NUnitTelemetryContext.Create());
            var settings = new TransportChannelSettings
            {
                ClientCertificate = certificate,
                CertificateValidator = validateServer ? Mock.Of<ICertificateValidatorEx>() : null
            };

            var handler = (WebApiTransportChannel.ClientCertificateHandler)channel.CreateTlsHandler(settings);
            Assert.That(handler.Certificate.Handle, Is.Not.EqualTo(IntPtr.Zero));

            handler.Dispose();

            Assert.That(handler.Certificate.Handle, Is.EqualTo(IntPtr.Zero));
            Assert.That(certificate.HasPrivateKey, Is.True, "The certificate of the caller is not affected.");
        }

        [Test]
        public async Task CloseReconnectAndDisposeAreSafeBeforeOpenAsync()
        {
            using var channel = new WebApiTransportChannel(NUnitTelemetryContext.Create());
            var connection = new Mock<ITransportWaitingConnection>();
            connection.SetupGet(c => c.EndpointUrl).Returns(new Uri("opc.https://localhost:4843/ua"));

            await channel.CloseAsync(CancellationToken.None).ConfigureAwait(false);
            await channel.ReconnectAsync(connection.Object, CancellationToken.None).ConfigureAwait(false);
            channel.Dispose();
            channel.Dispose();

            Assert.That(
                async () => await channel.SendRequestAsync(new ReadRequest(), CancellationToken.None)
                    .ConfigureAwait(false),
                Throws.TypeOf<ObjectDisposedException>());
        }

        [Test]
        public async Task SendRequestRequiresOpenChannel()
        {
            using var channel = new WebApiTransportChannel(NUnitTelemetryContext.Create());

            Assert.That(
                async () => await channel.SendRequestAsync(null!, CancellationToken.None)
                    .ConfigureAwait(false),
                Throws.TypeOf<ArgumentNullException>());
            ServiceResultException ex = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await channel.SendRequestAsync(new ReadRequest(), CancellationToken.None)
                    .ConfigureAwait(false));
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadNotConnected));
        }

        [Test]
        public void SelectMatchingEndpointPrefersWebApiProfileAndFallsBackToSecurityModeNone()
        {
            MethodInfo method = typeof(WebApiTransportChannel).GetMethod(
                "SelectMatchingEndpoint",
                BindingFlags.NonPublic | BindingFlags.Static)!;
            var expected = new EndpointDescription { SecurityMode = MessageSecurityMode.None };
            var secure = new EndpointDescription { SecurityMode = MessageSecurityMode.Sign };
            var none = new EndpointDescription { SecurityMode = MessageSecurityMode.None };
            var webApi = new EndpointDescription
            {
                SecurityMode = MessageSecurityMode.None,
                TransportProfileUri = Profiles.HttpsOpenApiTransport
            };

            ArrayOf<EndpointDescription> webApiEndpoints = [secure, none, webApi];
            ArrayOf<EndpointDescription> fallbackEndpoints = [secure, none];

            object? selectedWebApi = method.Invoke(null, [webApiEndpoints, expected]);
            object? selectedFallback = method.Invoke(null, [fallbackEndpoints, expected]);

            Assert.That(selectedWebApi, Is.SameAs(webApi));
            Assert.That(selectedFallback, Is.SameAs(none));
        }

        [Test]
        public void NormalizeUrlMapsOpcUaSchemesToHttps()
        {
            MethodInfo method = typeof(WebApiTransportChannel).GetMethod(
                "NormalizeUrl",
                BindingFlags.NonPublic | BindingFlags.Static)!;

            var webApi = (Uri)method.Invoke(null, [new Uri("opc.https+webapi://localhost:4843/ua")])!;
            var https = (Uri)method.Invoke(null, [new Uri("opc.https://localhost:4843/ua")])!;
            var unchanged = (Uri)method.Invoke(null, [new Uri("https://localhost:4843/ua")])!;

            Assert.That(webApi.Scheme, Is.EqualTo(Uri.UriSchemeHttps));
            Assert.That(https.Scheme, Is.EqualTo(Uri.UriSchemeHttps));
            Assert.That(unchanged, Is.EqualTo(new Uri("https://localhost:4843/ua")));
        }

        [TestCase(503)]
        [TestCase(429)]
        public async Task SendRequestMapsThrottlingToServerTooBusyAsync(int status)
        {
            using WebApiTransportChannel channel = await OpenChannelAsync(
                new StubHandler((_, _) =>
                {
                    var response = new HttpResponseMessage((HttpStatusCode)status);
                    response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(2));
                    return Task.FromResult(response);
                }))
                .ConfigureAwait(false);

            ServiceResultException ex = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await channel.SendRequestAsync(NewReadRequest(), CancellationToken.None)
                    .ConfigureAwait(false));
            // Same on every target framework (the library maps the status code
            // itself instead of relying on HttpRequestException.StatusCode).
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadServerTooBusy));
            Assert.That(ex.Result.AdditionalInfo, Is.EqualTo("RetryAfterMs=2000"));
        }

        [Test]
        public async Task SendRequestMapsHttpErrorStatusToServiceResultExceptionAsync()
        {
            using WebApiTransportChannel channel = await OpenChannelAsync(
                new StubHandler((_, _) => Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.InternalServerError))))
                .ConfigureAwait(false);

            ServiceResultException ex = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await channel.SendRequestAsync(NewReadRequest(), CancellationToken.None)
                    .ConfigureAwait(false));
            Assert.That(StatusCode.IsBad(ex.StatusCode), Is.True);
            Assert.That(ex.InnerException, Is.TypeOf<HttpRequestException>());
        }

        [Test]
        public async Task SendRequestMapsConnectionFailureToServiceResultExceptionAsync()
        {
            using WebApiTransportChannel channel = await OpenChannelAsync(
                new StubHandler((_, _) => throw new HttpRequestException(
                    "connection refused",
                    new SocketException((int)SocketError.ConnectionRefused))))
                .ConfigureAwait(false);

            ServiceResultException ex = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await channel.SendRequestAsync(NewReadRequest(), CancellationToken.None)
                    .ConfigureAwait(false));
            Assert.That(StatusCode.IsBad(ex.StatusCode), Is.True);
        }

        [Test]
        public async Task SendRequestAppliesOperationTimeoutAsync()
        {
            using WebApiTransportChannel channel = await OpenChannelAsync(
                new StubHandler(async (_, ct) =>
                {
                    await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                    return new HttpResponseMessage(HttpStatusCode.OK);
                }))
                .ConfigureAwait(false);
            channel.OperationTimeout = 200;

            ServiceResultException ex = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await channel.SendRequestAsync(NewReadRequest(), CancellationToken.None)
                    .ConfigureAwait(false));
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadRequestTimeout));
        }

        [Test]
        public async Task SendRequestPropagatesCallerCancellationAsync()
        {
            using WebApiTransportChannel channel = await OpenChannelAsync(
                new StubHandler(async (_, ct) =>
                {
                    await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                    return new HttpResponseMessage(HttpStatusCode.OK);
                }))
                .ConfigureAwait(false);
            using var cts = new CancellationTokenSource(100);

            Assert.That(
                async () => await channel.SendRequestAsync(NewReadRequest(), cts.Token)
                    .ConfigureAwait(false),
                Throws.InstanceOf<OperationCanceledException>());
        }

        /// <summary>
        /// Review G14: the HttpClient timeout is infinite (OperationTimeout
        /// governs each request), so the GetEndpoints hydrate issued by
        /// OpenAsync must be bounded by OperationTimeout as well - a server
        /// that never answers must not hang the open forever.
        /// </summary>
        [Test]
        public async Task OpenBoundsEndpointHydrateByOperationTimeoutAsync()
        {
            using var channel = new WebApiTransportChannel(
                NUnitTelemetryContext.Create(),
                new WebApiClientOptions
                {
                    HttpMessageHandler = new StubHandler(async (_, ct) =>
                    {
                        await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                        return new HttpResponseMessage(HttpStatusCode.OK);
                    })
                });
            TransportChannelSettings settings = CreateSettings();
            settings.Configuration!.OperationTimeout = 200;
            settings.Description = new EndpointDescription
            {
                EndpointUrl = "https://localhost:4843/",
                SecurityMode = MessageSecurityMode.None,
                SecurityPolicyUri = SecurityPolicies.None
            };

            Task open = channel.OpenAsync(
                new Uri("https://localhost:4843/"),
                settings,
                CancellationToken.None).AsTask();
            Task completed = await Task.WhenAny(open, Task.Delay(30_000)).ConfigureAwait(false);

            Assert.That(completed, Is.SameAs(open), "OpenAsync hung on the endpoint hydrate.");
            await open.ConfigureAwait(false);
            Assert.That(settings.Description.ServerCertificate.Length, Is.Zero);
        }

        /// <summary>
        /// Review G14: caller cancellation of the open is not swallowed by the
        /// best-effort endpoint hydrate.
        /// </summary>
        [Test]
        public void OpenPropagatesCallerCancellationDuringEndpointHydrate()
        {
            using var channel = new WebApiTransportChannel(
                NUnitTelemetryContext.Create(),
                new WebApiClientOptions
                {
                    HttpMessageHandler = new StubHandler(async (_, ct) =>
                    {
                        await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                        return new HttpResponseMessage(HttpStatusCode.OK);
                    })
                });
            TransportChannelSettings settings = CreateSettings();
            settings.Description = new EndpointDescription
            {
                EndpointUrl = "https://localhost:4843/",
                SecurityMode = MessageSecurityMode.None,
                SecurityPolicyUri = SecurityPolicies.None
            };
            using var cts = new CancellationTokenSource(100);

            Assert.That(
                async () => await channel.OpenAsync(
                    new Uri("https://localhost:4843/"),
                    settings,
                    cts.Token).ConfigureAwait(false),
                Throws.InstanceOf<OperationCanceledException>());
        }

        [Test]
        public async Task OpenRejectsCredentialsOverPlainHttp()
        {
            using var channel = new WebApiTransportChannel(
                NUnitTelemetryContext.Create(),
                new WebApiClientOptions
                {
                    BearerToken = "secret",
                    HttpMessageHandler = new StubHandler((_, _) => Task.FromResult(
                        new HttpResponseMessage(HttpStatusCode.OK)))
                });

            ServiceResultException ex = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await channel.OpenAsync(
                    new Uri("http://localhost:4843/"),
                    CreateSettings(),
                    CancellationToken.None).ConfigureAwait(false));
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));
        }

        [Test]
        public void PublicClientConstructorRejectsCredentialsOverPlainHttp()
        {
            using var httpClient = new HttpClient(new StubHandler((_, _) => Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK))))
            {
                BaseAddress = new Uri("http://localhost:4843/")
            };

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => new WebApiClient(httpClient, new WebApiClientOptions { BearerToken = "secret" }));
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));
            Assert.That(httpClient.DefaultRequestHeaders.Authorization, Is.Null,
                "The credentials must not be installed on the caller's client.");
        }

        [Test]
        public async Task PublicClientRejectsCredentialsWhenPlainHttpBaseAddressIsSetLater()
        {
            int sent = 0;
            using var httpClient = new HttpClient(new StubHandler((_, _) =>
            {
                sent++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }));
            using var client = new WebApiClient(
                httpClient,
                new WebApiClientOptions { BearerToken = "secret" });
            httpClient.BaseAddress = new Uri("http://localhost:4843/");

            ServiceResultException ex = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await client.ReadAsync(NewReadRequest(), CancellationToken.None)
                    .ConfigureAwait(false));
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));
            Assert.That(sent, Is.Zero);
        }

        /// <summary>
        /// A compact JSON range can be forwarded unchanged alongside an edited copy without altering the original.
        /// </summary>
        [TestCase(null)]
        [TestCase(ComplexTypeMode.OnDemand)]
        [TestCase(ComplexTypeMode.OnDemand, true)]
        [TestCase(ComplexTypeMode.Explicit)]
        public async Task CompactCallOutputCanBeForwardedAndEditedAsync(
            ComplexTypeMode? delivery, bool unsetNestingLimit = false)
        {
            ServiceMessageContext context = ServiceMessageContext.Create(NUnitTelemetryContext.Create());
            WriteRequest? written = null;
            using var handler = new StubHandler(async (request, ct) =>
            {
                IServiceResponse response;
                if (request.RequestUri!.AbsolutePath.EndsWith("/call", StringComparison.Ordinal))
                {
                    response = new CallResponse
                    {
                        Results = [new CallMethodResult { OutputArguments = [Variant.FromStructure(new Range(0, 0))] }]
                    };
                }
                else
                {
                    written = await DecodeRequestAsync<WriteRequest>(request, context, ct).ConfigureAwait(false);
                    response = new WriteResponse { Results = [StatusCodes.Good, StatusCodes.Good] };
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(
                        WebApiBodyCodec.EncodeBody(response, context, JsonEncoderOptions.Compact))
                };
            });
            using WebApiTransportChannel channel = await OpenChannelAsync(handler).ConfigureAwait(false);
            if (unsetNestingLimit)
            {
                ((ServiceMessageContext)channel.MessageContext).MaxEncodingNestingLevels = 0;
            }
            await using Session session = CreateSession(channel, delivery);
            CallResponse result = await session.CallAsync(null, [new CallMethodRequest()], CancellationToken.None)
                .ConfigureAwait(false);
            ExtensionObject original = result.Results[0].OutputArguments[0].GetExtensionObject();
            ExtensionObject editable;
            if (delivery == ComplexTypeMode.Explicit)
            {
                Assert.That(original.TryGetValue(out Range? _), Is.False);
                Assert.That(original.TryGetAsJson(out _), Is.True);
                editable = await original.ResolveAsync().ConfigureAwait(false);
            }
            else
            {
                Assert.That(original.TryGetValue(out Range? _), Is.True);
                editable = CoreUtils.Clone(original);
            }
            Assert.That(editable.TryGetValue(out Range? range), Is.True);
            Assert.That(range!.High, Is.Zero);
            range.High = 12.5;
            await session.WriteAsync(null,
            [
                new WriteValue { Value = new DataValue(original) },
                new WriteValue { Value = new DataValue(editable) }
            ], CancellationToken.None).ConfigureAwait(false);
            Assert.That(written!.NodesToWrite[0].Value.WrappedValue.TryGetStructure<Range>(out Range? first), Is.True);
            Assert.That(written.NodesToWrite[1].Value.WrappedValue.TryGetStructure<Range>(out Range? second), Is.True);
            Assert.That(first!.High, Is.Zero);
            Assert.That(second!.High, Is.EqualTo(12.5));
            Assert.That(original.TryGetAsJson(out _), Is.EqualTo(delivery == ComplexTypeMode.Explicit));
        }

        /// <summary>
        /// A retained JSON value from an incompatible profile prevents dispatch of even the first write batch.
        /// </summary>
        [TestCase(WebApiEncoding.Compact, WebApiEncoding.Verbose)]
        [TestCase(WebApiEncoding.Verbose, WebApiEncoding.Compact)]
        public async Task ExplicitRelayRejectsDifferentJsonProfilesBeforeFirstBatchAsync(
            WebApiEncoding sourceProfile, WebApiEncoding destinationProfile)
        {
            byte[] payload = WebApiBodyCodec.EncodeBody(new CallResponse
            {
                Results = [new CallMethodResult { OutputArguments = [Variant.FromStructure(new Range(2, 0))] }]
            }, ServiceMessageContext.Create(NUnitTelemetryContext.Create()),
                WebApiMediaType.ToEncoderOptions(sourceProfile));
            using var sourceHandler = new StubHandler((_, _) => Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) }));
            int sent = 0;
            using var targetHandler = new StubHandler((_, _) =>
            {
                sent++;
                return Task.FromResult(JsonResponse("""{"ResponseHeader":{},"Results":[{}]}"""));
            });
            using WebApiTransportChannel from = await OpenChannelAsync(sourceHandler, sourceProfile)
                .ConfigureAwait(false);
            using WebApiTransportChannel to = await OpenChannelAsync(targetHandler, destinationProfile)
                .ConfigureAwait(false);
            await using Session source = CreateSession(from, ComplexTypeMode.Explicit);
            await using Session target = CreateSession(to, ComplexTypeMode.Explicit);
            target.OperationLimits.MaxNodesPerWrite = 1;
            CallResponse response = await source.CallAsync(null, [new CallMethodRequest()], CancellationToken.None)
                .ConfigureAwait(false);
            ExtensionObject raw = response.Results[0].OutputArguments[0].GetExtensionObject();
            Assert.That(raw.TryGetAsJson(out _), Is.True);
            await Assert.ThatAsync(async () => await target.WriteAsync(null,
                [new WriteValue(), new WriteValue { Value = new DataValue(raw) }], CancellationToken.None)
                .ConfigureAwait(false), Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadEncodingError));
            Assert.That(sent, Is.Zero);
        }

        /// <summary>
        /// The request, NodesToWrite array, WriteValue, DataValue and inlined ExtensionObject
        /// use five levels before the retained payload. An array of ExtensionObjects uses one more.
        /// </summary>
        [TestCase(8, 3, false, true)]
        [TestCase(8, 3, true, false)]
        [TestCase(0, 59, false, true)]
        [TestCase(0, 60, false, false)]
        public async Task ExplicitRelayChecksJsonDepthBeforeFirstBatchAsync(
            int limit, int levels, bool array, bool fits)
        {
            string payload = new string('[', levels) + "42" + new string(']', levels);
            using var sourceHandler = new StubHandler((_, _) => Task.FromResult(JsonResponse($$$"""
                {"ResponseHeader":{"AdditionalHeader":{"UaTypeId":"i=999999","Payload":{{{payload}}}}},"Results":[{}]}
                """)));
            var writes = new List<string>();
            using var targetHandler = new StubHandler(async (request, ct) =>
            {
#if NET8_0_OR_GREATER
                writes.Add(await request.Content!.ReadAsStringAsync(ct).ConfigureAwait(false));
#else
                writes.Add(await request.Content!.ReadAsStringAsync().ConfigureAwait(false));
#endif
                return JsonResponse("""{"ResponseHeader":{},"Results":[{}]}""");
            });
            using WebApiTransportChannel from = await OpenChannelAsync(sourceHandler).ConfigureAwait(false);
            using WebApiTransportChannel to = await OpenChannelAsync(targetHandler).ConfigureAwait(false);
            ((ServiceMessageContext)from.MessageContext).MaxEncodingNestingLevels = 100;
            ((ServiceMessageContext)to.MessageContext).MaxEncodingNestingLevels = limit;
            ((ServiceMessageContext)to.MessageContext).MaxArrayLength = 1;
            await using Session source = CreateSession(from, ComplexTypeMode.Explicit);
            await using Session target = CreateSession(to, ComplexTypeMode.Explicit);
            target.OperationLimits.MaxNodesPerWrite = 1;
            CallResponse response = await source.CallAsync(null, [new CallMethodRequest()], CancellationToken.None)
                .ConfigureAwait(false);
            ExtensionObject raw = response.ResponseHeader.AdditionalHeader;
            Assert.That(raw.TryGetAsJson(out _), Is.True);
            var second = new WriteValue
            {
                Value = array ? new DataValue(new Variant(new[] { raw })) : new DataValue(raw)
            };
            if (fits)
            {
                await target.WriteAsync(null, [new WriteValue(), second], CancellationToken.None).ConfigureAwait(false);
                Assert.That(writes, Has.Count.EqualTo(2));
                Assert.That(writes[1], Does.Contain(payload));
            }
            else
            {
                await Assert.ThatAsync(async () => await target.WriteAsync(
                    null, [new WriteValue(), second], CancellationToken.None).ConfigureAwait(false),
                    Throws.TypeOf<ServiceResultException>().With.Property(nameof(ServiceResultException.StatusCode))
                        .EqualTo(StatusCodes.BadEncodingLimitsExceeded));
                Assert.That(writes, Is.Empty);
            }
        }

        /// <summary>
        /// Splitting the operation list does not exempt a nested array from the destination quotas.
        /// Binary and XML bodies still need the JSON container around each array element.
        /// </summary>
        [TestCase(ExtensionObjectEncoding.Json, """ "Payload":42 """, 6)]
        [TestCase(ExtensionObjectEncoding.Json, """ "Groups":[{"Samples":[1,2]}] """, 9, true)]
        [TestCase(ExtensionObjectEncoding.Binary, """ "UaEncoding":1,"UaBody":"KgAAAA==" """, 5)]
        [TestCase(ExtensionObjectEncoding.Xml, """ "UaEncoding":2,"UaBody":"<Payload/>" """, 5)]
        public async Task ExplicitRelayChecksNestedArrayBeforeFirstBatchAsync(
            ExtensionObjectEncoding encoding, string fields, int limit, bool scalar = false)
        {
            int writes = 0;
            using var handler = new StubHandler((request, _) =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("/call", StringComparison.Ordinal))
                {
                    return Task.FromResult(JsonResponse($$$"""
                        {"ResponseHeader":{"AdditionalHeader":{"UaTypeId":"i=999999",{{{fields}}}}},"Results":[{}]}
                        """));
                }
                writes++;
                return Task.FromResult(JsonResponse("""{"ResponseHeader":{},"Results":[{}]}"""));
            });
            using WebApiTransportChannel channel = await OpenChannelAsync(handler).ConfigureAwait(false);
            var context = (ServiceMessageContext)channel.MessageContext;
            context.MaxArrayLength = 1;
            context.MaxEncodingNestingLevels = limit;
            await using Session session = CreateSession(channel, ComplexTypeMode.Explicit);
            session.OperationLimits.MaxNodesPerWrite = 1;
            CallResponse response = await session.CallAsync(null, [new CallMethodRequest()], CancellationToken.None)
                .ConfigureAwait(false);
            ExtensionObject raw = response.ResponseHeader.AdditionalHeader;
            Assert.That(raw.Encoding, Is.EqualTo(encoding));
            ArrayOf<ExtensionObject> values = encoding == ExtensionObjectEncoding.Json ? [raw, raw] : [raw];
            await Assert.ThatAsync(async () => await session.WriteAsync(null,
            [
                new WriteValue { Value = new DataValue(1) },
                new WriteValue { Value = scalar ? new DataValue(raw) : new DataValue(Variant.From(values)) }
            ], CancellationToken.None).ConfigureAwait(false), Throws.TypeOf<ServiceResultException>()
                .With.Property(nameof(ServiceResultException.StatusCode))
                .EqualTo(StatusCodes.BadEncodingLimitsExceeded));
            Assert.That(writes, Is.Zero);
        }

        /// <summary>
        /// The retained JSON fits on its own. The second write must fit with its actual request
        /// and header, but the two writes do not have to fit in a single message.
        /// </summary>
        [TestCase(384, false)]
        [TestCase(450, false)]
        [TestCase(560, true)]
        public async Task ExplicitRelayChecksJsonMessageSizeBeforeFirstBatchAsync(int limit, bool fits)
        {
            string payload = new('x', 300);
            var lengths = new List<long>();
            using var handler = new StubHandler((request, _) =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("/call", StringComparison.Ordinal))
                {
                    return Task.FromResult(JsonResponse($$$"""
                        {"ResponseHeader":{"AdditionalHeader":{"UaTypeId":"i=999999","Payload":"{{{payload}}}"}},
                         "Results":[{}]}
                        """));
                }
                lengths.Add(request.Content!.Headers.ContentLength!.Value);
                return Task.FromResult(JsonResponse("""{"ResponseHeader":{},"Results":[{}]}"""));
            });
            using WebApiTransportChannel channel = await OpenChannelAsync(handler).ConfigureAwait(false);
            await using Session session = CreateSession(channel, ComplexTypeMode.Explicit);
            session.OperationLimits.MaxNodesPerWrite = 1;
            CallResponse response = await session.CallAsync(null, [new CallMethodRequest()], CancellationToken.None)
                .ConfigureAwait(false);
            ExtensionObject raw = response.ResponseHeader.AdditionalHeader;
            Assert.That(raw.TryGetAsJson(out string? body), Is.True);
            Assert.That(Encoding.UTF8.GetByteCount(body!), Is.LessThan(limit));
            ((ServiceMessageContext)channel.MessageContext).MaxMessageSize = limit;
            ArrayOf<WriteValue> values =
            [
                new WriteValue { Value = new DataValue(new string('a', 180)) },
                new WriteValue { Value = new DataValue(raw) }
            ];
            if (fits)
            {
                await session.WriteAsync(null, values, CancellationToken.None).ConfigureAwait(false);
                Assert.That(lengths, Has.Count.EqualTo(2));
                Assert.That(lengths[0], Is.LessThanOrEqualTo(384));
                Assert.That(lengths[1], Is.GreaterThan(450).And.LessThanOrEqualTo(limit));
            }
            else
            {
                await Assert.ThatAsync(async () => await session.WriteAsync(null, values, CancellationToken.None)
                    .ConfigureAwait(false), Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode))
                    .EqualTo(StatusCodes.BadEncodingLimitsExceeded));
                Assert.That(lengths, Is.Empty);
            }
        }

        /// <summary>
        /// An active trace contributes to each wire header exactly once, even when the operation
        /// list is split, and can make the second message too large to send.
        /// </summary>
        [TestCase(600, false)]
        [TestCase(1024, true)]
        [TestCase(1024, true, true)]
        public async Task ExplicitRelayIncludesTraceInEachBatchQuotaAsync(
            int limit, bool fits, bool customParameter = false)
        {
            ServiceMessageContext wire = ServiceMessageContext.Create(NUnitTelemetryContext.Create());
            var writes = new List<WriteRequest>();
            using var handler = new StubHandler(async (request, ct) =>
            {
                writes.Add(await DecodeRequestAsync<WriteRequest>(request, wire, ct).ConfigureAwait(false));
                return JsonResponse("""{"ResponseHeader":{},"Results":[{}]}""");
            });
            using WebApiTransportChannel channel = await OpenChannelAsync(handler).ConfigureAwait(false);
            var context = (ServiceMessageContext)channel.MessageContext;
            context.MaxMessageSize = limit;
            context.MaxArrayLength = customParameter ? 2 : 1;
            await using Session session = CreateSession(channel, ComplexTypeMode.Explicit);
            session.OperationLimits.MaxNodesPerWrite = 1;
            session.ActivityTraceFlags = ClientTraceFlags.Traces;
            var header = new RequestHeader();
            if (customParameter)
            {
                header.AdditionalHeader = new ExtensionObject(new AdditionalParametersType
                {
                    Parameters = [new KeyValuePair { Key = QualifiedName.From("Custom"), Value = Variant.From(42) }]
                });
            }
            var raw = new ExtensionObject(new ExpandedNodeId(999999u), $$"""{"Payload":"{{new string('x', 300)}}"}""");
            ArrayOf<WriteValue> values =
            [
                new WriteValue { Value = new DataValue(1) },
                new WriteValue { Value = new DataValue(raw) }
            ];
            using Activity activity = new Activity("Relay").SetIdFormat(ActivityIdFormat.W3C).Start();
            if (fits)
            {
                await session.WriteAsync(header, values, CancellationToken.None).ConfigureAwait(false);
                Assert.That(writes, Has.Count.EqualTo(2));
                foreach (WriteRequest write in writes)
                {
                    Assert.That(write.RequestHeader.AdditionalHeader.TryGetValue(out AdditionalParametersType? extra),
                        Is.True);
                    Assert.That(extra!.Parameters.Count, Is.EqualTo(context.MaxArrayLength));
                    Assert.That(extra.Parameters.Find(p => p.Key == "SpanContext").Value
                        .TryGetStructure<SpanContextDataType>(out SpanContextDataType? span), Is.True);
                    Assert.That(span!.SpanId, Is.Not.Zero);
                    if (customParameter)
                    {
                        Assert.That(extra.Parameters[0].Key, Is.EqualTo(QualifiedName.From("Custom")));
                    }
                }
            }
            else
            {
                await Assert.ThatAsync(async () => await session.WriteAsync(header, values, CancellationToken.None)
                    .ConfigureAwait(false), Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode))
                    .EqualTo(StatusCodes.BadEncodingLimitsExceeded));
                Assert.That(writes, Is.Empty);
                Assert.That(activity.Events, Is.Empty);
            }
            Assert.That(header.RequestHandle, Is.Zero);
            if (customParameter)
            {
                Assert.That(header.AdditionalHeader.TryGetValue(out AdditionalParametersType? original), Is.True);
                Assert.That(original!.Parameters.Count, Is.EqualTo(1));
            }
            else
            {
                Assert.That(header.AdditionalHeader.IsNull, Is.True);
            }
        }

        /// <summary>
        /// SetTriggering shares its batch size across two lists. The first batch has one of each;
        /// the remaining removals must fit the wire array quota before either batch is sent.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task ExplicitRelayChecksEachTriggeringListBeforeFirstBatchAsync(bool oversized)
        {
            int sent = 0;
            using var handler = new StubHandler((_, _) => Task.FromResult(++sent == 1
                ? JsonResponse("""{"ResponseHeader":{},"AddResults":[{}],"RemoveResults":[{}]}""")
                : JsonResponse("""{"ResponseHeader":{},"RemoveResults":[{}]}""")));
            using WebApiTransportChannel channel = await OpenChannelAsync(handler).ConfigureAwait(false);
            ((ServiceMessageContext)channel.MessageContext).MaxArrayLength = 1;
            await using Session session = CreateSession(channel, ComplexTypeMode.Explicit);
            session.OperationLimits.MaxMonitoredItemsPerCall = 2;
            var header = new RequestHeader
            {
                AdditionalHeader = new ExtensionObject(new ExpandedNodeId(999999u), """{"Payload":42}""")
            };
            if (oversized)
            {
                await Assert.ThatAsync(async () => await session.SetTriggeringAsync(
                    header, 1, 2, [3], [4, 5, 6], CancellationToken.None).ConfigureAwait(false),
                    Throws.TypeOf<ServiceResultException>().With.Property(nameof(ServiceResultException.StatusCode))
                        .EqualTo(StatusCodes.BadEncodingLimitsExceeded));
                Assert.That(sent, Is.Zero);
            }
            else
            {
                SetTriggeringResponse response = await session.SetTriggeringAsync(
                    header, 1, 2, [3], [4, 5], CancellationToken.None).ConfigureAwait(false);
                Assert.That(sent, Is.EqualTo(2));
                Assert.That(response.AddResults.Count, Is.EqualTo(1));
                Assert.That(response.RemoveResults.Count, Is.EqualTo(2));
            }
        }

        /// <summary>
        /// A typed application body with no opaque JSON is encoded only by the transport.
        /// </summary>
        [Test]
        public async Task ExplicitWriteEncodesTypedJsonOnlyOnceAsync()
        {
            var body = new Mock<IEncodeable>();
            body.SetupGet(value => value.TypeId).Returns(new ExpandedNodeId(999999u));
            body.Setup(value => value.Clone()).Returns(body.Object);
            body.Setup(value => value.Encode(It.IsAny<IEncoder>()))
                .Callback<IEncoder>(encoder => encoder.WriteInt32("Payload", 42));
            using var handler = new StubHandler((_, _) => Task.FromResult(
                JsonResponse("""{"ResponseHeader":{},"Results":[{}]}""")));
            using WebApiTransportChannel channel = await OpenChannelAsync(handler).ConfigureAwait(false);
            await using Session session = CreateSession(channel, ComplexTypeMode.Explicit);
            await session.WriteAsync(null, [new WriteValue { Value = new DataValue(new ExtensionObject(body.Object)) }],
                CancellationToken.None).ConfigureAwait(false);
            body.Verify(value => value.Encode(It.IsAny<IEncoder>()), Times.Once);
        }

        /// <summary>
        /// The read fast path skips the request clone, but each wire batch still needs its own handle.
        /// </summary>
        [TestCase(ComplexTypeMode.Explicit)]
        [TestCase(ComplexTypeMode.OnDemand)]
        public async Task LazyBatchedReadPreservesCallerHeaderAsync(ComplexTypeMode delivery)
        {
            ServiceMessageContext wire = ServiceMessageContext.Create(NUnitTelemetryContext.Create());
            var handles = new List<uint>();
            using var handler = new StubHandler(async (request, ct) =>
            {
                ReadRequest read = await DecodeRequestAsync<ReadRequest>(request, wire, ct).ConfigureAwait(false);
                Assert.That(read.RequestHeader.TimeoutHint, Is.EqualTo(30000u));
                Assert.That(read.NodesToRead.Count, Is.EqualTo(1));
                Assert.That(read.MaxAge, Is.EqualTo(12.5));
                Assert.That(read.TimestampsToReturn, Is.EqualTo(TimestampsToReturn.Source));
                handles.Add(read.RequestHeader.RequestHandle);
                return JsonResponse("""{"ResponseHeader":{},"Results":[{}]}""");
            });
            using WebApiTransportChannel channel = await OpenChannelAsync(handler).ConfigureAwait(false);
            await using Session session = CreateSession(channel, delivery);
            session.OperationLimits.MaxNodesPerRead = 1;
            var header = new RequestHeader { TimeoutHint = 30000 };
            ReadResponse response = await session.ReadAsync(header, 12.5, TimestampsToReturn.Source,
                [new ReadValueId(), new ReadValueId()], CancellationToken.None).ConfigureAwait(false);
            Assert.That(response.Results.Count, Is.EqualTo(2));
            Assert.That(handles, Has.Count.EqualTo(2).And.Unique);
            Assert.That(handles, Has.All.GreaterThan(0u));
            Assert.That(header.RequestHandle, Is.Zero);
        }

        /// <summary>
        /// Cloning onto an unsupported channel fails before a second subscription engine is created.
        /// </summary>
        [Test]
        public async Task UnsupportedCloneChannelIsRejectedBeforeEngineConstructionAsync()
        {
            var factory = new Mock<ISubscriptionEngineFactory>();
            factory.Setup(f => f.Create(It.IsAny<ISubscriptionEngineContext>()))
                .Returns(Mock.Of<ISubscriptionEngine>());
            using var handler = new StubHandler((_, _) => throw new InvalidOperationException());
            using WebApiTransportChannel channel = await OpenChannelAsync(handler).ConfigureAwait(false);
            await using Session session = CreateSession(channel, ComplexTypeMode.OnDemand, factory.Object);
            var unsupported = new Mock<ITransportChannel>(MockBehavior.Strict);
            Assert.That(() => session.CloneSession(unsupported.Object, false), Throws.TypeOf<ServiceResultException>()
                .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadNotSupported));
            factory.Verify(f => f.Create(It.IsAny<ISubscriptionEngineContext>()), Times.Once);
            unsupported.VerifyNoOtherCalls();
        }

        /// <summary>
        /// A bare session client can open an instance file once while preserving any request header override.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task BareClientOpensInstanceFileWithoutTransportBindingAsync(bool derived)
        {
            int calls = 0;
            var response = new CallResponse
            {
                Results = [new CallMethodResult { OutputArguments = [Variant.From(42u)] }]
            };
            byte[] body = WebApiBodyCodec.EncodeBody(response,
                ServiceMessageContext.Create(NUnitTelemetryContext.Create()), JsonEncoderOptions.Compact);
            using var handler = new StubHandler((_, _) =>
            {
                calls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(body)
                });
            });
            using WebApiTransportChannel channel = await OpenChannelAsync(handler).ConfigureAwait(false);
            using SessionClient client = derived
                ? new DerivedSessionClient(channel)
                : new SessionClient(channel, channel.MessageContext.Telemetry);
            client.SessionCreated(new NodeId(1), new NodeId(2));
            var file = new FileTypeClient(client, new NodeId(100), channel.MessageContext.Telemetry);
            uint handle = await file.OpenOwnedAsync(6, new NodeId(101), new NodeId(102)).ConfigureAwait(false);
            Assert.That(handle, Is.EqualTo(42u));
            if (client is DerivedSessionClient custom)
            {
                Assert.That(custom.Headers, Is.EqualTo(1));
            }
            Assert.That(calls, Is.EqualTo(1));
            Assert.That(client.Connected, Is.True);
        }

        /// <summary>
        /// A malformed Open result retains its handle but cleanup cannot send Close to a replacement session.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task BareClientDoesNotCloseAnUndeliveredHandleOnAReplacementSessionAsync(bool derived)
        {
            int calls = 0;
            SessionClient? original = null;
            byte[] body = WebApiBodyCodec.EncodeBody(new CallResponse
            {
                Results = [new CallMethodResult { OutputArguments = [Variant.From(42u), Variant.From(43u)] }]
            }, ServiceMessageContext.Create(NUnitTelemetryContext.Create()), JsonEncoderOptions.Compact);
            using var handler = new StubHandler((_, _) =>
            {
                calls++;
                original!.SessionCreated(new NodeId(1), new NodeId(2));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(body)
                });
            });
            using WebApiTransportChannel channel = await OpenChannelAsync(handler).ConfigureAwait(false);
            using SessionClient client = derived
                ? new DerivedSessionClient(channel)
                : new SessionClient(channel, channel.MessageContext.Telemetry);
            original = client;
            client.SessionCreated(new NodeId(1), new NodeId(2));
            var file = new FileTypeClient(client, new NodeId(100), channel.MessageContext.Telemetry);
            MethodOutputException? failure = await Assert.ThrowsAsync<MethodOutputException>(
                async () => await file.OpenOwnedAsync(6, new NodeId(101), new NodeId(102)).ConfigureAwait(false))
                .ConfigureAwait(false);
            Assert.That(failure!.StatusCode, Is.EqualTo(StatusCodes.BadDecodingError));
            Assert.That(failure.Response.Results[0].OutputArguments[0], Is.EqualTo(Variant.From(42u)));
            Assert.That(ServiceResult.IsBad(failure.CleanupResult), Is.True);
            Assert.That(calls, Is.EqualTo(1));
            Assert.That(client.Connected, Is.True);
        }

        /// <summary>
        /// The session updates its namespace table in one request despite an unknown response header type.
        /// </summary>
        [Test]
        public async Task InternalNamespaceReadBypassesHeaderDiscoveryAsync()
        {
            var response = new ReadResponse
            {
                ResponseHeader = new ResponseHeader
                {
                    AdditionalHeader = new ExtensionObject(new ExpandedNodeId(999999u), """{"Payload":42}""")
                },
                Results = [new DataValue(Variant.From((ArrayOf<string>)[Namespaces.OpcUa, "urn:test:control"])),
                    new DataValue(Variant.From((ArrayOf<string>)["urn:test:server"]))]
            };
            byte[] bytes = WebApiBodyCodec.EncodeBody(response, ServiceMessageContext.Create(
                NUnitTelemetryContext.Create()), JsonEncoderOptions.Compact);
            int calls = 0;
            using var handler = new StubHandler((_, _) =>
            {
                calls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(bytes)
                });
            });
            using WebApiTransportChannel channel = await OpenChannelAsync(handler).ConfigureAwait(false);
            await using Session session = CreateSession(channel, ComplexTypeMode.OnDemand);
            await session.FetchNamespaceTablesAsync().ConfigureAwait(false);
            Assert.That(session.NamespaceUris.GetString(1), Is.EqualTo("urn:test:control"));
            Assert.That(calls, Is.EqualTo(1));
        }

        /// <summary>
        /// Unlike public calls, engine transfer and handle recovery skip discovery of unknown header types.
        /// </summary>
        [Test]
        public async Task EngineTransferDoesNotDiscoverResponseHeaderTypesAsync()
        {
            ISubscriptionEngineContext? context = null;
            var factory = new Mock<ISubscriptionEngineFactory>();
            factory.Setup(f => f.Create(It.IsAny<ISubscriptionEngineContext>()))
                .Callback<ISubscriptionEngineContext>(c => context = c)
                .Returns(Mock.Of<ISubscriptionEngine>());
            int sends = 0;
            using var handler = new StubHandler((_, _) =>
            {
                sends++;
                return Task.FromResult(JsonResponse("""
                    {"ResponseHeader":{"AdditionalHeader":{"UaTypeId":"i=999999","Payload":42}},
                     "Results":[{"AvailableSequenceNumbers":[17]}]}
                    """));
            });
            using WebApiTransportChannel channel = await OpenChannelAsync(handler).ConfigureAwait(false);
            await using Session session = CreateSession(channel, ComplexTypeMode.OnDemand, factory.Object);
            TransferSubscriptionsResponse result = await context!.TransferSubscriptionsAsync(
                null, [51], false, CancellationToken.None).ConfigureAwait(false);
            Assert.That(result.Results[0].AvailableSequenceNumbers[0], Is.EqualTo(17));
            Assert.That(sends, Is.EqualTo(1));
            CallResponse handles = await context.MethodServiceSet.CallAsync(
                null, [new CallMethodRequest
                {
                    ObjectId = ObjectIds.Server,
                    MethodId = MethodIds.Server_GetMonitoredItems
                }],
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(handles.Results.Count, Is.EqualTo(1));
            Assert.That(sends, Is.EqualTo(2));
            await Assert.ThatAsync(async () => await session.TransferSubscriptionsAsync(null, [52], false,
                CancellationToken.None).ConfigureAwait(false), Throws.TypeOf<ComplexTypeDeliveryException>());
        }

        /// <summary>
        /// Orphan cleanup accepts the deletion result without resolving the unknown header required by a public call.
        /// </summary>
        [Test]
        public async Task OrphanCleanupDoesNotDiscoverResponseHeaderTypesAsync()
        {
            ISubscriptionEngineContext? context = null;
            var factory = new Mock<ISubscriptionEngineFactory>();
            factory.Setup(f => f.Create(It.IsAny<ISubscriptionEngineContext>()))
                .Callback<ISubscriptionEngineContext>(c => context = c)
                .Returns(Mock.Of<ISubscriptionEngine>());
            int sends = 0;
            using var handler = new StubHandler((_, _) =>
            {
                sends++;
                return Task.FromResult(JsonResponse("""
                    {"ResponseHeader":{"AdditionalHeader":{"UaTypeId":"i=999999","Payload":42}},"Results":[{}]}
                    """));
            });
            using WebApiTransportChannel channel = await OpenChannelAsync(handler).ConfigureAwait(false);
            await using Session session = CreateSession(channel, ComplexTypeMode.OnDemand, factory.Object);
            DeleteSubscriptionsResponse result = await context!.DeleteSubscriptionsAsync(null, [51],
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(result.Results.Count, Is.EqualTo(1));
            Assert.That(sends, Is.EqualTo(1));
            await Assert.ThatAsync(async () => await session.DeleteSubscriptionsAsync(null, [52],
                CancellationToken.None).ConfigureAwait(false), Throws.TypeOf<ComplexTypeDeliveryException>());
        }

        /// <summary>
        /// Both entry points exposed to the engine must leave the notification for ordered delivery.
        /// </summary>
        [Test]
        public async Task EnginePublishDefersConversionThroughBothInterfacesAsync()
        {
            ISubscriptionEngineContext? context = null;
            var factory = new Mock<ISubscriptionEngineFactory>();
            factory.Setup(f => f.Create(It.IsAny<ISubscriptionEngineContext>()))
                .Callback<ISubscriptionEngineContext>(c => context = c)
                .Returns(Mock.Of<ISubscriptionEngine>());
            var response = new PublishResponse
            {
                SubscriptionId = 7,
                NotificationMessage = CreateNotificationWithUnknownField()
            };
            ServiceMessageContext wire = ServiceMessageContext.Create(NUnitTelemetryContext.Create());
            byte[] payload = WebApiBodyCodec.EncodeBody(response, wire, JsonEncoderOptions.Compact);
            using var handler = new StubHandler((_, _) => Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) }));
            using WebApiTransportChannel channel = await OpenChannelAsync(handler).ConfigureAwait(false);
            await using Session session = CreateSession(channel, ComplexTypeMode.OnDemand, factory.Object);
            PublishResponse direct = await context!.PublishAsync(new RequestHeader(), [], CancellationToken.None)
                .ConfigureAwait(false);
            PublishResponse viaSet = await context.SubscriptionServiceSet.PublishAsync(null, [], CancellationToken.None)
                .ConfigureAwait(false);
            Assert.That(direct.NotificationMessage.SequenceNumber, Is.EqualTo(42));
            Assert.That(viaSet.NotificationMessage.SequenceNumber, Is.EqualTo(42));
            Assert.That(viaSet.NotificationMessage.NotificationData[0].TryGetValue(
                out EventNotificationList? events), Is.True);
            Assert.That(events!.Events[0].EventFields[0].GetExtensionObject().TryGetAsJson(out string? json), Is.True);
            Assert.That(json, Does.Contain("Payload"));
            await Assert.ThatAsync(
                async () => await session.PublishAsync(null, [], CancellationToken.None).ConfigureAwait(false),
                Throws.TypeOf<ComplexTypeDeliveryException>());
        }

        /// <summary>
        /// The engine must receive the recovered sequence even when its application data
        /// cannot be materialized. A public Republish call still reports the delivery failure.
        /// </summary>
        [Test]
        public async Task EngineRepublishDefersConversionUntilOrderedDeliveryAsync()
        {
            ISubscriptionEngineContext? context = null;
            var factory = new Mock<ISubscriptionEngineFactory>();
            factory.Setup(f => f.Create(It.IsAny<ISubscriptionEngineContext>()))
                .Callback<ISubscriptionEngineContext>(c => context = c)
                .Returns(Mock.Of<ISubscriptionEngine>());
            var response = new RepublishResponse { NotificationMessage = CreateNotificationWithUnknownField() };
            ServiceMessageContext wire = ServiceMessageContext.Create(NUnitTelemetryContext.Create());
            byte[] payload = WebApiBodyCodec.EncodeBody(response, wire, JsonEncoderOptions.Compact);
            int requests = 0;
            using var handler = new StubHandler(async (request, ct) =>
            {
                RepublishRequest republish = await DecodeRequestAsync<RepublishRequest>(request, wire, ct)
                    .ConfigureAwait(false);
                Assert.That(republish.SubscriptionId, Is.EqualTo(7));
                Assert.That(republish.RetransmitSequenceNumber, Is.EqualTo(42));
                requests++;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
            });
            using WebApiTransportChannel channel = await OpenChannelAsync(handler).ConfigureAwait(false);
            await using Session session = CreateSession(channel, ComplexTypeMode.OnDemand, factory.Object);

            RepublishResponse received = await context!.SubscriptionServiceSet
                .RepublishAsync(null, 7, 42, CancellationToken.None).ConfigureAwait(false);
            Assert.That(received.NotificationMessage.SequenceNumber, Is.EqualTo(42));
            Assert.That(received.NotificationMessage.NotificationData[0].TryGetValue(
                out EventNotificationList? events), Is.True);
            Assert.That(events!.Events[0].EventFields[0].GetExtensionObject().TryGetAsJson(out _), Is.True);
            Assert.That(requests, Is.EqualTo(1));

            (NotificationMessage original, ServiceResult? error) = await NotificationDelivery.PrepareAsync(
                (INotificationDelivery)context, received.NotificationMessage, CancellationToken.None)
                .ConfigureAwait(false);
            Assert.That(error, Is.Not.Null);
            Assert.That(original, Is.SameAs(received.NotificationMessage));
            Assert.That(requests, Is.EqualTo(1));
            await Assert.ThatAsync(
                async () => await session.RepublishAsync(null, 7, 42, CancellationToken.None).ConfigureAwait(false),
                Throws.TypeOf<ComplexTypeDeliveryException>());
            Assert.That(requests, Is.EqualTo(2));
        }

        /// <summary>
        /// A replacement received after transfer notifies its own session exactly once, even when
        /// the original was saved before any source session handler was attached.
        /// </summary>
        [TestCase(false, ComplexTypeMode.OnDemand)]
        [TestCase(true, ComplexTypeMode.OnDemand)]
        [TestCase(true, ComplexTypeMode.Explicit)]
        [TestCase(true, null)]
        [CancelAfter(10_000)]
        public async Task ClassicRepublishNotifiesOnlyReplacementOwnerAsync(
            bool sourceHandler, ComplexTypeMode? targetMode, CancellationToken ct)
        {
            var factory = new Mock<ISubscriptionEngineFactory>();
            factory.Setup(f => f.Create(It.IsAny<ISubscriptionEngineContext>()))
                .Returns(() => Mock.Of<ISubscriptionEngine>());
            using var create = new StubHandler((_, _) =>
                Task.FromResult(JsonResponse("""{"ResponseHeader":{},"SubscriptionId":7}""")));
            using WebApiTransportChannel from = await OpenChannelAsync(create).ConfigureAwait(false);
            await using Session source = CreateSession(from, null, factory.Object);
            var response = new RepublishResponse
            {
                NotificationMessage = new NotificationMessage
                {
                    SequenceNumber = 1,
                    NotificationData = [new ExtensionObject(new DataChangeNotification
                    {
                        MonitoredItems = [new MonitoredItemNotification
                        {
                            ClientHandle = 1,
                            Value = new DataValue(new ExtensionObject(new BuildInfo { ProductName = "replacement" }))
                        }]
                    })]
                }
            };
            byte[] payload = WebApiBodyCodec.EncodeBody(response, from.MessageContext, JsonEncoderOptions.Compact);
            using var republish = new StubHandler((_, _) => Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) }));
            using WebApiTransportChannel to = await OpenChannelAsync(republish).ConfigureAwait(false);
            await using Session target = CreateSession(to, targetMode, factory.Object);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var delivered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var notified = new List<NotificationMessage>();
            int sourceNotifications = 0;
            if (sourceHandler)
            {
                source.Notification += (_, _) => sourceNotifications++;
            }
            target.Notification += (_, args) => notified.Add(args.NotificationMessage);
            using var subscription = new Subscription(from.MessageContext.Telemetry)
            {
                RepublishAfterTransfer = true,
                NotificationMessageHandler = new NotificationMessageCallback(_ => delivered.TrySetResult(true))
            };
            Assert.That(source.AddSubscription(subscription), Is.True);
            await subscription.CreateAsync(ct).ConfigureAwait(false);
            var delivery = new FakeNotificationDelivery(async (_, token) =>
            {
                entered.TrySetResult(true);
                await release.Task.WaitAsync(token).ConfigureAwait(false);
                throw new ServiceResultException(new NotificationConversionError(
                    new ServiceResultException(StatusCodes.BadInvalidState), [], generationRetired: true));
            })
            {
                Notified = _ => sourceNotifications++,
                Failed = _ => delivered.TrySetResult(false)
            };
            target.ComplexTypeDeliveryFailed += (_, _) => delivered.TrySetResult(false);
            Assert.That(subscription.SaveMessageInCache([1], response.NotificationMessage, null, delivery), Is.False);
            await entered.Task.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                Assert.That(await subscription.TransferAsync(target, subscription.Id, [1], ct)
                    .ConfigureAwait(false), Is.True);
            }
            finally
            {
                release.TrySetResult(true);
            }
            Assert.That(await delivered.Task.WaitAsync(ct).ConfigureAwait(false), Is.True);
            Assert.That(sourceNotifications, Is.Zero);
            Assert.That(notified, Has.Count.EqualTo(1));
            Assert.That(notified[0], Is.SameAs(subscription.LastNotification));
            Assert.That(notified[0], Is.Not.SameAs(response.NotificationMessage));
            Assert.That(notified[0].NotificationData[0].TryGetValue(out DataChangeNotification? change), Is.True);
            ExtensionObject body = change!.MonitoredItems[0].Value.WrappedValue.GetExtensionObject();
            Assert.That(body.TryGetValue(out BuildInfo? _), Is.EqualTo(targetMode != ComplexTypeMode.Explicit));
            if (targetMode == ComplexTypeMode.Explicit)
            {
                Assert.That(body.Encoding, Is.EqualTo(ExtensionObjectEncoding.Json));
            }
        }

        /// <summary>
        /// Reusing the session token cannot authorize a second method batch after the delivery generation changes.
        /// </summary>
        [TestCase(ComplexTypeMode.Explicit)]
        [TestCase(ComplexTypeMode.OnDemand)]
        public async Task CallBatchStopsWhenGenerationChangesWithSameTokenAsync(ComplexTypeMode delivery)
        {
            int calls = 0;
            using var received = new CancellationTokenSource();
            using var handler = new StubHandler((_, _) =>
            {
                calls++;
                received.Cancel();
                return Task.FromResult(JsonResponse("""{"ResponseHeader":{},"Results":[{}]}"""));
            });
            using WebApiTransportChannel channel = await OpenChannelAsync(handler).ConfigureAwait(false);
            await using Session session = CreateSession(channel, delivery);
            session.SessionCreated(new NodeId(1), new NodeId(2));
            session.OperationLimits.MaxNodesPerMethodCall = 1;
            using CancellationTokenRegistration registration = received.Token.Register(session.RetireComplexTypes);
            try
            {
                ServiceResultException? error = await Assert.CatchAsync<ServiceResultException>(
                    async () => await session.CallAsync(null, [new CallMethodRequest(), new CallMethodRequest()],
                        CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
                Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
                Assert.That(calls, Is.EqualTo(1));
            }
            finally
            {
                session.AbandonServerSession();
            }
        }

        /// <summary>
        /// A failed header conversion exposes both successful and failed deletion statuses from the received batches.
        /// </summary>
        [Test]
        public async Task BatchedDeletionReportsAllReceivedStatusesOnHeaderFailureAsync()
        {
            int deletes = 0;
            using var handler = new StubHandler((request, _) =>
            {
                if (!request.RequestUri!.AbsolutePath.EndsWith("/deletemonitoreditems", StringComparison.Ordinal))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                }
                return Task.FromResult(++deletes == 1
                    ? JsonResponse("""{"ResponseHeader":{},"Results":[{}]}""")
                    : JsonResponse("""
                        {"ResponseHeader":{"AdditionalHeader":{"UaTypeId":"i=999999","Payload":42}},
                         "Results":[{"Code":2150891520}]}
                        """));
            });
            using WebApiTransportChannel channel = await OpenChannelAsync(handler).ConfigureAwait(false);
            await using Session session = CreateSession(channel, ComplexTypeMode.OnDemand);
            session.OperationLimits.MaxMonitoredItemsPerCall = 1;
            ComplexTypeDeliveryException? error = await Assert.ThrowsAsync<ComplexTypeDeliveryException>(
                async () => await session.DeleteMonitoredItemsAsync(null, 7, [41, 42], CancellationToken.None)
                    .ConfigureAwait(false)).ConfigureAwait(false);
            var response = (DeleteMonitoredItemsResponse)error!.Response;
            Assert.That(deletes, Is.EqualTo(2));
            Assert.That(response.Results.Count, Is.EqualTo(2));
            Assert.That(response.Results[0], Is.EqualTo(StatusCodes.Good));
            Assert.That(response.Results[1], Is.EqualTo(StatusCodes.BadNodeIdUnknown));
            Assert.That(error.Paths[0], Does.Contain("AdditionalHeader"));
        }

        /// <summary>
        /// A short history release response attaches BadUnexpectedError to the original delivery failure.
        /// </summary>
        [Test]
        public async Task TruncatedHistoryCleanupDoesNotReportSuccessAsync()
        {
            int releases = 0;
            ServiceMessageContext context = ServiceMessageContext.Create(NUnitTelemetryContext.Create());
            using var handler = new StubHandler(async (request, ct) =>
            {
                if (!request.RequestUri!.AbsolutePath.EndsWith("/historyread", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }
                HistoryReadRequest read = await DecodeRequestAsync<HistoryReadRequest>(request, context, ct)
                    .ConfigureAwait(false);
                if (read.ReleaseContinuationPoints)
                {
                    Assert.That(read.NodesToRead[0].ContinuationPoint, Is.EqualTo(ByteString.From(1)));
                    releases++;
                    return JsonResponse("""{"ResponseHeader":{},"Results":[]}""");
                }
                return JsonResponse("""
                    {"ResponseHeader":{"AdditionalHeader":{"UaTypeId":"i=999999","Payload":42}},
                     "Results":[{"ContinuationPoint":"AQ=="}]}
                    """);
            });
            using WebApiTransportChannel channel = await OpenChannelAsync(handler).ConfigureAwait(false);
            await using Session session = CreateSession(channel, ComplexTypeMode.OnDemand);
            ComplexTypeDeliveryException? error = await Assert.ThrowsAsync<ComplexTypeDeliveryException>(
                async () => await session.HistoryReadAsync(null, new ExtensionObject(new ReadRawModifiedDetails()),
                    TimestampsToReturn.Both, false, [new HistoryReadValueId { NodeId = new NodeId(41) }],
                    CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
            Assert.That(releases, Is.EqualTo(1));
            Assert.That(error!.CleanupResult!.StatusCode, Is.EqualTo(StatusCodes.BadUnexpectedError));
        }

        /// <summary>
        /// A partial page replaces answered points and leaves the unreturned node's point live.
        /// Even a failed delivery reports each release and retains the original conversion error.
        /// </summary>
        [Test]
        public async Task FailedHistoryPageReleasesRevisedAndUnansweredPointsTogetherAsync()
        {
            var requests = new List<HistoryReadRequest>();
            ServiceMessageContext context = ServiceMessageContext.Create(NUnitTelemetryContext.Create());
            using var handler = new StubHandler(async (request, ct) =>
            {
                if (!request.RequestUri!.AbsolutePath.EndsWith("/historyread", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }
                HistoryReadRequest read = await DecodeRequestAsync<HistoryReadRequest>(request, context, ct)
                    .ConfigureAwait(false);
                requests.Add(read);
                if (read.ReleaseContinuationPoints)
                {
                    var released = new HistoryReadResponse
                    {
                        Results = [new(), new() { StatusCode = StatusCodes.BadContinuationPointInvalid }]
                    };
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(
                            WebApiBodyCodec.EncodeBody(released, context, JsonEncoderOptions.Compact))
                    };
                }
                return requests.Count == 1
                    ? JsonResponse("""
                        {"ResponseHeader":{},"Results":[
                         {"ContinuationPoint":"AQ=="},{"ContinuationPoint":"Ag=="},{"ContinuationPoint":"Aw=="}]}
                        """)
                    : JsonResponse("""
                        {"ResponseHeader":{"AdditionalHeader":{"UaTypeId":"i=999999","Payload":42}},
                         "Results":[{"ContinuationPoint":"BA=="},{}]}
                        """);
            });
            using WebApiTransportChannel channel = await OpenChannelAsync(handler).ConfigureAwait(false);
            await using Session session = CreateSession(channel, ComplexTypeMode.OnDemand);
            var outcomes = new List<(NodeId Node, StatusCode Status)>();
            var client = new HistoryClient(session, new HistoryClientOptions
            {
                ContinuationPointReleased = (node, result) => outcomes.Add((node, result.StatusCode))
            });
            ArrayOf<NodeId> nodes = [new NodeId(41), new NodeId(42), new NodeId(43)];
            DateTime start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            await using IAsyncEnumerator<HistoryReadPage<DataValue>> cursor = client.ReadRawPagesAsync(
                nodes, start, start.AddHours(1)).GetAsyncEnumerator();
            for (int i = 0; i < nodes.Count; i++)
            {
                Assert.That(await cursor.MoveNextAsync().ConfigureAwait(false), Is.True);
            }
            ComplexTypeDeliveryException? error = await Assert.ThrowsAsync<ComplexTypeDeliveryException>(
                async () => await cursor.MoveNextAsync().ConfigureAwait(false)).ConfigureAwait(false);

            Assert.That(error!.Paths[0], Does.Contain("AdditionalHeader"));
            Assert.That(requests, Has.Count.EqualTo(3));
            HistoryReadRequest release = requests[2];
            Assert.That(release.ReleaseContinuationPoints, Is.True);
            Assert.That(release.NodesToRead.Count, Is.EqualTo(2));
            Assert.That(release.NodesToRead[0].NodeId, Is.EqualTo(nodes[0]));
            Assert.That(release.NodesToRead[0].ContinuationPoint, Is.EqualTo(ByteString.From(4)));
            Assert.That(release.NodesToRead[1].NodeId, Is.EqualTo(nodes[2]));
            Assert.That(release.NodesToRead[1].ContinuationPoint, Is.EqualTo(ByteString.From(3)));
            Assert.That(outcomes, Has.Count.EqualTo(2));
            Assert.That(outcomes[0], Is.EqualTo((nodes[0], (StatusCode)StatusCodes.Good)));
            Assert.That(outcomes[1], Is.EqualTo((nodes[2], (StatusCode)StatusCodes.BadContinuationPointInvalid)));
            Assert.That(error.CleanupResult!.StatusCode, Is.EqualTo(StatusCodes.BadContinuationPointInvalid));
        }

        /// <summary>
        /// The historian's deadline or shutdown token bounds cleanup after local conversion fails.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [CancelAfter(10_000)]
        public async Task FailedHistoryDeliveryHonorsReleaseCancellationAsync(bool shutdown, CancellationToken testCt)
        {
            using var stopping = new CancellationTokenSource();
            var releases = new List<HistoryReadRequest>();
            ServiceMessageContext context = ServiceMessageContext.Create(NUnitTelemetryContext.Create());
            using var handler = new StubHandler(async (request, ct) =>
            {
                if (!request.RequestUri!.AbsolutePath.EndsWith("/historyread", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }
                HistoryReadRequest read = await DecodeRequestAsync<HistoryReadRequest>(request, context, ct)
                    .ConfigureAwait(false);
                if (read.ReleaseContinuationPoints)
                {
                    releases.Add(read);
                    if (shutdown)
                    {
                        await stopping.CancelAsync().ConfigureAwait(false);
                    }
                    await Task.Delay(Timeout.Infinite, ct).WaitAsync(testCt).ConfigureAwait(false);
                }
                return JsonResponse("""
                    {"ResponseHeader":{"AdditionalHeader":{"UaTypeId":"i=999999","Payload":42}},
                     "Results":[{"ContinuationPoint":"AQ=="}]}
                    """);
            });
            using WebApiTransportChannel channel = await OpenChannelAsync(handler).ConfigureAwait(false);
            await using Session session = CreateSession(channel, ComplexTypeMode.OnDemand);
            var outcomes = new List<StatusCode>();
            var client = new HistoryClient(session, new HistoryClientOptions
            {
                ContinuationPointReleaseTimeout = shutdown ? TimeSpan.Zero : TimeSpan.FromMilliseconds(100),
                ContinuationPointReleaseToken = stopping.Token,
                ContinuationPointReleased = (_, result) => outcomes.Add(result.StatusCode)
            });
            DateTime start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            await using IAsyncEnumerator<DataValue> cursor = client.ReadRawAsync(
                new NodeId(41), start, start.AddHours(1), cancellationToken: testCt).GetAsyncEnumerator(testCt);
            ComplexTypeDeliveryException? error = await Assert.ThrowsAsync<ComplexTypeDeliveryException>(
                async () => await cursor.MoveNextAsync().ConfigureAwait(false)).ConfigureAwait(false);

            StatusCode expected = shutdown ? StatusCodes.BadRequestCancelledByClient : StatusCodes.BadTimeout;
            Assert.That(error!.Paths[0], Does.Contain("AdditionalHeader"));
            Assert.That(releases, Has.Count.EqualTo(1));
            Assert.That(releases[0].NodesToRead[0].ContinuationPoint, Is.EqualTo(ByteString.From(1)));
            Assert.That(outcomes, Is.EqualTo(new[] { expected }));
            Assert.That(error.CleanupResult!.StatusCode, Is.EqualTo(expected));
        }

        /// <summary>
        /// A retired generation reports failed cleanup without sending its point to the new session.
        /// </summary>
        [Test]
        public async Task FailedHistoryDeliveryNeverReleasesOnReplacementSessionAsync()
        {
            int requests = 0;
            using var received = new CancellationTokenSource();
            using var handler = new StubHandler((_, _) =>
            {
                requests++;
                received.Cancel();
                return Task.FromResult(JsonResponse(
                    """{"ResponseHeader":{},"Results":[{"ContinuationPoint":"AQ=="}]}"""));
            });
            using WebApiTransportChannel channel = await OpenChannelAsync(handler).ConfigureAwait(false);
            await using Session session = CreateSession(channel, ComplexTypeMode.OnDemand);
            session.SessionCreated(new NodeId(1), new NodeId(2));
            using CancellationTokenRegistration registration = received.Token.Register(
                () => session.SessionCreated(new NodeId(3), new NodeId(4)));
            try
            {
                var outcomes = new List<StatusCode>();
                var client = new HistoryClient(session, new HistoryClientOptions
                {
                    ContinuationPointReleased = (_, result) => outcomes.Add(result.StatusCode)
                });
                DateTime start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                await using IAsyncEnumerator<DataValue> cursor = client.ReadRawAsync(
                    new NodeId(41), start, start.AddHours(1)).GetAsyncEnumerator();
                ComplexTypeDeliveryException? error = await Assert.ThrowsAsync<ComplexTypeDeliveryException>(
                    async () => await cursor.MoveNextAsync().ConfigureAwait(false)).ConfigureAwait(false);
                Assert.That(requests, Is.EqualTo(1));
                Assert.That(session.SessionId, Is.EqualTo(new NodeId(3)));
                Assert.That(outcomes, Is.EqualTo(new StatusCode[] { StatusCodes.BadInvalidState }));
                Assert.That(error!.CleanupResult!.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
            }
            finally
            {
                session.AbandonServerSession();
            }
        }

        /// <summary>
        /// An incomplete BrowseNext release response counts as failed cleanup, not a successful release.
        /// </summary>
        [Test]
        public async Task TruncatedBrowseCleanupDoesNotReportSuccessAsync()
        {
            using var handler = new StubHandler((request, _) =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("/browsenext", StringComparison.Ordinal))
                {
                    return Task.FromResult(JsonResponse("""{"ResponseHeader":{},"Results":[{}]}"""));
                }
                return Task.FromResult(JsonResponse("""
                    {"ResponseHeader":{"AdditionalHeader":{"UaTypeId":"i=999999","Payload":42}},
                     "Results":[{"ContinuationPoint":"AQ=="},{"ContinuationPoint":"Ag=="}]}
                    """));
            });
            using WebApiTransportChannel channel = await OpenChannelAsync(handler).ConfigureAwait(false);
            await using Session session = CreateSession(channel, ComplexTypeMode.OnDemand);
            ComplexTypeDeliveryException? error = await Assert.ThrowsAsync<ComplexTypeDeliveryException>(
                async () => await session.BrowseAsync(null, null, 0,
                    [new BrowseDescription(), new BrowseDescription()], CancellationToken.None).ConfigureAwait(false))
                .ConfigureAwait(false);
            Assert.That(error!.CleanupResult!.StatusCode, Is.EqualTo(StatusCodes.BadUnexpectedError));
        }

        /// <summary>
        /// A browse header failure releases every batch's continuation points and reports any release failure.
        /// </summary>
        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public async Task FailedBrowseHeaderReleasesPointsFromEveryBatchAsync(bool failedRelease, bool emptyResults)
        {
            var points = new List<byte>();
            int browses = 0;
            ServiceMessageContext context = ServiceMessageContext.Create(NUnitTelemetryContext.Create());
            using var handler = new StubHandler(async (request, ct) =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("/browsenext", StringComparison.Ordinal))
                {
                    BrowseNextRequest release = await DecodeRequestAsync<BrowseNextRequest>(request, context, ct)
                        .ConfigureAwait(false);
                    Assert.That(release.ReleaseContinuationPoints, Is.True);
                    Assert.That(release.ContinuationPoints.Count, Is.EqualTo(1));
                    points.Add(release.ContinuationPoints[0][0]);
                    if (failedRelease && (!emptyResults || points.Count == 2))
                    {
                        var rejected = new BrowseNextResponse
                        {
                            Results = [new BrowseResult { StatusCode = StatusCodes.BadContinuationPointInvalid }]
                        };
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new ByteArrayContent(
                                WebApiBodyCodec.EncodeBody(rejected, context, JsonEncoderOptions.Compact))
                        };
                    }
                    return emptyResults
                        ? JsonResponse("""{"ResponseHeader":{},"Results":[]}""")
                        : JsonResponse("""{"ResponseHeader":{},"Results":[{}]}""");
                }
                return ++browses == 1
                    ? JsonResponse("""{"ResponseHeader":{},"Results":[{"ContinuationPoint":"AQ=="}]}""")
                    : JsonResponse("""
                        {"ResponseHeader":{"AdditionalHeader":{"UaTypeId":"i=999999","Payload":42}},
                         "Results":[{"ContinuationPoint":"Ag=="}]}
                        """);
            });
            using WebApiTransportChannel channel = await OpenChannelAsync(handler).ConfigureAwait(false);
            await using Session session = CreateSession(channel, ComplexTypeMode.OnDemand);
            session.OperationLimits.MaxNodesPerBrowse = 1;
            var header = new RequestHeader();
            ComplexTypeDeliveryException? error = await Assert.ThrowsAsync<ComplexTypeDeliveryException>(
                async () => await session.BrowseAsync(header, null, 0,
                    [new BrowseDescription(), new BrowseDescription()], CancellationToken.None).ConfigureAwait(false))
                .ConfigureAwait(false);
            Assert.That(((BrowseResponse)error!.Response).Results.Count, Is.EqualTo(2));
            Assert.That(error.CleanupResult!.StatusCode,
                Is.EqualTo(failedRelease ? StatusCodes.BadContinuationPointInvalid : StatusCodes.Good));
            Assert.That(points, Is.EqualTo(new byte[] { 1, 2 }));
            Assert.That(header.RequestHandle, Is.Zero);
        }

        /// <summary>
        /// Creates an event notification whose field carries an unregistered JSON body.
        /// </summary>
        private static NotificationMessage CreateNotificationWithUnknownField()
        {
            var unknown = new ExtensionObject(new ExpandedNodeId(999999u), """{"Payload":42}""");
            return new NotificationMessage
            {
                SequenceNumber = 42,
                NotificationData = [new ExtensionObject(new EventNotificationList
                {
                    Events = [new EventFieldList { EventFields = [Variant.From(unknown)] }]
                })]
            };
        }

        /// <summary>
        /// Decodes an outgoing Web API request so the test handler can inspect its wire values.
        /// </summary>
        /// <typeparam name="T">The service request type expected by the handler.</typeparam>
        private static async Task<T> DecodeRequestAsync<T>(
            HttpRequestMessage request,
            IServiceMessageContext context,
            CancellationToken ct)
            where T : IServiceRequest, new()
        {
#if NET8_0_OR_GREATER
            using Stream stream = await request.Content!.ReadAsStreamAsync(ct).ConfigureAwait(false);
#else
            using Stream stream = await request.Content!.ReadAsStreamAsync().ConfigureAwait(false);
#endif
            return await WebApiBodyCodec.DecodeBodyAsync<T>(stream, context, ct: ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Wraps a UTF-8 JSON service body in a successful HTTP response.
        /// </summary>
        private static HttpResponseMessage JsonResponse(string body)
        {
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        }

        /// <summary>
        /// Creates a session on the test channel with the requested delivery mode and subscription engine factory.
        /// </summary>
        private static Session CreateSession(
            WebApiTransportChannel channel,
            ComplexTypeMode? delivery,
            ISubscriptionEngineFactory? engineFactory = null)
        {
            var endpoint = new ConfiguredEndpoint(null, new EndpointDescription
            {
                EndpointUrl = "https://localhost:4843/",
                TransportProfileUri = Profiles.HttpsOpenApiTransport,
                SecurityMode = MessageSecurityMode.None,
                SecurityPolicyUri = SecurityPolicies.None
            }, null);
            var config = new ApplicationConfiguration(channel.MessageContext.Telemetry)
            {
                ClientConfiguration = new ClientConfiguration()
            };
            ClientComplexTypeOptions? policy = delivery is ComplexTypeMode mode
                ? new ClientComplexTypeOptions { Mode = mode }
                : null;
            return new Session(policy, channel, config, endpoint, engineFactory: engineFactory);
        }

        private static ReadRequest NewReadRequest()
        {
            return new ReadRequest { RequestHeader = new RequestHeader() };
        }

        private static TransportChannelSettings CreateSettings()
        {
            return new TransportChannelSettings
            {
                Configuration = EndpointConfiguration.Create(),
                Factory = ServiceMessageContext.Create(NUnitTelemetryContext.Create()).Factory,
                NamespaceUris = new NamespaceTable()
            };
        }

        /// <summary>
        /// Opens the Web API channel using the test handler and the selected JSON encoding profile.
        /// </summary>
        private static async Task<WebApiTransportChannel> OpenChannelAsync(
            HttpMessageHandler handler, WebApiEncoding encoding = WebApiEncoding.Compact)
        {
            var channel = new WebApiTransportChannel(
                NUnitTelemetryContext.Create(),
                new WebApiClientOptions { HttpMessageHandler = handler, Encoding = encoding });
            await channel.OpenAsync(
                new Uri("https://localhost:4843/"),
                CreateSettings(),
                CancellationToken.None).ConfigureAwait(false);
            return channel;
        }

        /// <summary>
        /// Tracks request header updates to verify that file operations respect session client overrides.
        /// </summary>
        private sealed class DerivedSessionClient : SessionClient
        {
            /// <summary>
            /// Initializes the client with the supplied transport and its telemetry context.
            /// </summary>
            public DerivedSessionClient(ITransportChannel channel)
                : base(channel, channel.MessageContext.Telemetry)
            {
            }

            /// <summary>
            /// Gets the number of requests that passed through the header override.
            /// </summary>
            public int Headers { get; private set; }

            /// <summary>
            /// Counts each invocation before applying the standard request header settings.
            /// </summary>
            protected override void UpdateRequestHeader(IServiceRequest request, bool useDefaults)
            {
                Headers++;
                base.UpdateRequestHeader(request, useDefaults);
            }
        }

        private sealed class StubHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> m_send;

            public StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
            {
                m_send = send;
            }

            protected override Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                return m_send(request, cancellationToken);
            }
        }
    }
}
