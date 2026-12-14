// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Core.Tests.Stack.Client
{
    /// <summary>
    /// Verifies how the generated client methods fill the request header.
    /// </summary>
    [TestFixture]
    [Parallelizable]
    public sealed class SessionClientRequestHeaderTests
    {
        /// <summary>
        /// Without a caller header, the request keeps the default header its
        /// constructor created, so UpdateRequestHeader does not create another.
        /// </summary>
        [Test]
        public async Task NoCallerHeaderKeepsTheRequestsDefaultHeaderAsync()
        {
            IServiceRequest? sent = null;
            using HeaderProbeClient client = CreateClient(request => sent = request);

            await client.ReadAsync(
                null, 0, TimestampsToReturn.Neither, [new ReadValueId()],
                CancellationToken.None).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(client.HeaderBeforeUpdate, Is.Not.Null);
                Assert.That(client.UseDefaults, Is.True);
                Assert.That(sent!.RequestHeader, Is.SameAs(client.HeaderBeforeUpdate));
                Assert.That(sent!.RequestHeader.RequestHandle, Is.Not.Zero);
            });
        }

        /// <summary>
        /// A caller header is sent as is, not copied into the default header.
        /// </summary>
        [Test]
        public async Task CallerHeaderIsSentAsIsAsync()
        {
            IServiceRequest? sent = null;
            using HeaderProbeClient client = CreateClient(request => sent = request);
            var header = new RequestHeader { RequestHandle = 42 };

            await client.ReadAsync(
                header, 0, TimestampsToReturn.Neither, [new ReadValueId()],
                CancellationToken.None).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(client.HeaderBeforeUpdate, Is.SameAs(header));
                Assert.That(client.UseDefaults, Is.False);
                Assert.That(sent!.RequestHeader, Is.SameAs(header));
                Assert.That(header.RequestHandle, Is.EqualTo(42u));
            });
        }

        private static HeaderProbeClient CreateClient(System.Action<IServiceRequest> onSend)
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var channel = new Mock<ITransportChannel>();
            channel.SetupGet(value => value.MessageContext)
                .Returns(ServiceMessageContext.Create(telemetry));
            channel
                .Setup(value => value.SendRequestAsync(
                    It.IsAny<IServiceRequest>(), It.IsAny<CancellationToken>()))
                .Returns((IServiceRequest request, CancellationToken _) =>
                {
                    onSend(request);
                    return new ValueTask<IServiceResponse>(new ReadResponse
                    {
                        ResponseHeader = new ResponseHeader
                        {
                            RequestHandle = request.RequestHeader.RequestHandle
                        },
                        Results = [new DataValue()]
                    });
                });
            return new HeaderProbeClient(channel.Object, telemetry);
        }

        private sealed class HeaderProbeClient : SessionClient
        {
            public HeaderProbeClient(ITransportChannel channel, ITelemetryContext telemetry)
                : base(channel, telemetry)
            {
            }

            public RequestHeader? HeaderBeforeUpdate { get; private set; }

            public bool UseDefaults { get; private set; }

            protected override void UpdateRequestHeader(IServiceRequest request, bool useDefaults)
            {
                HeaderBeforeUpdate = request.RequestHeader;
                UseDefaults = useDefaults;
                base.UpdateRequestHeader(request, useDefaults);
            }
        }
    }
}
