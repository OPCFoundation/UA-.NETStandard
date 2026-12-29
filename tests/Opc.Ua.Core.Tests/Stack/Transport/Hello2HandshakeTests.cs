// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Bindings;
using Opc.Ua.Tests;

namespace Opc.Ua.Core.Tests.Stack.Transport
{
    /// <summary>
    /// The Hello2 and Acknowledge2 messages of the OPC UA Connection Protocol
    /// (OPC 10000-6, Hello2 Message and Acknowledge2 Message) as a server
    /// answers them: a raw socket sends the Hello2 message and reads the
    /// Acknowledge2 or Error message.
    /// </summary>
    [TestFixture]
    [Category("TcpTransport")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [NonParallelizable]
    public sealed class Hello2HandshakeTests
    {
        private const int kServerBufferSize = 32768;
        private const int kServerMaxMessageSize = 8 * kServerBufferSize;

        [Test]
        public void MessageTypesAreTheAsciiCodesOfTheSpecification()
        {
            Assert.That(
                BinaryPrimitives.ReadUInt32LittleEndian(Encoding.ASCII.GetBytes("HE2F")),
                Is.EqualTo(TcpMessageType.Hello2));
            Assert.That(
                BinaryPrimitives.ReadUInt32LittleEndian(Encoding.ASCII.GetBytes("AK2F")),
                Is.EqualTo(TcpMessageType.Acknowledge2));
            Assert.That(TcpMessageType.IsValid(TcpMessageType.Hello2), Is.True);
            Assert.That(TcpMessageType.IsValid(TcpMessageType.Acknowledge2), Is.True);

            // the SenderCapabilities bits are numbered from 0.
            Assert.That(TcpSenderCapabilities.IsSubscriber, Is.EqualTo(0x1u));
            Assert.That(TcpSenderCapabilities.SupportsSession, Is.EqualTo(0x2u));
            Assert.That(TcpSenderCapabilities.SupportsSessionless, Is.EqualTo(0x4u));
        }

        [Test]
        [CancelAfter(30000)]
        public async Task ServerRevisesTheChunkSizesWithinTheRequestedRangesAsync()
        {
            Reply reply = await ExchangeAsync(
                new Hello2
                {
                    MinConnectionChunkSize = 8192,
                    MaxConnectionChunkSize = 65535,
                    MinDataChunkSize = 1024,
                    MaxDataChunkSize = 16000,
                    MaxMessageSize = 0,
                    MaxChunkCount = 0
                }).ConfigureAwait(false);

            Assert.That(reply.MessageType, Is.EqualTo(TcpMessageType.Acknowledge2), reply.ToString());
            // the server allows its buffer size for both and the client less for the data chunks.
            Assert.That(reply.ConnectionChunkSize, Is.InRange(8192u, (uint)kServerBufferSize));
            Assert.That(reply.DataChunkSize, Is.EqualTo(16000u));
            Assert.That(reply.MaxMessageSize, Is.GreaterThanOrEqualTo(reply.ConnectionChunkSize));
            Assert.That(reply.MaxMessageSize, Is.LessThanOrEqualTo((uint)kServerMaxMessageSize));
            Assert.That(reply.MaxChunkCount, Is.GreaterThan(0u));
            Assert.That(reply.MaxChunkCount, Is.LessThanOrEqualTo(reply.MaxMessageSize / reply.DataChunkSize));
            Assert.That(
                reply.SenderCapabilities & TcpSenderCapabilities.SupportsSession,
                Is.EqualTo(TcpSenderCapabilities.SupportsSession));
        }

        [Test]
        [CancelAfter(30000)]
        public async Task ServerHonoursTheLimitsOfTheClientAsync()
        {
            Reply reply = await ExchangeAsync(
                new Hello2
                {
                    MinConnectionChunkSize = 8192,
                    MaxConnectionChunkSize = 8192,
                    MinDataChunkSize = 1024,
                    MaxDataChunkSize = 1024,
                    MaxMessageSize = 16384,
                    MaxChunkCount = 4
                }).ConfigureAwait(false);

            Assert.That(reply.MessageType, Is.EqualTo(TcpMessageType.Acknowledge2), reply.ToString());
            Assert.That(reply.ConnectionChunkSize, Is.EqualTo(8192u));
            Assert.That(reply.DataChunkSize, Is.EqualTo(1024u));
            Assert.That(reply.MaxMessageSize, Is.EqualTo(16384u));
            Assert.That(reply.MaxChunkCount, Is.EqualTo(4u));
        }

        [Test]
        [CancelAfter(30000)]
        public async Task ServerRejectsChunkSizesItDoesNotSupportAsync()
        {
            Reply reply = await ExchangeAsync(
                new Hello2
                {
                    MinConnectionChunkSize = 2 * kServerBufferSize,
                    MaxConnectionChunkSize = 4 * kServerBufferSize,
                    MinDataChunkSize = 1024,
                    MaxDataChunkSize = 8192
                }).ConfigureAwait(false);

            Assert.That(reply.MessageType, Is.EqualTo(TcpMessageType.Error), reply.ToString());
            Assert.That(reply.Error, Is.EqualTo(StatusCodes.BadRequestTooLarge.Code), reply.ToString());

            reply = await ExchangeAsync(
                new Hello2
                {
                    MinConnectionChunkSize = 8192,
                    MaxConnectionChunkSize = 8192,
                    MinDataChunkSize = 2 * kServerBufferSize,
                    MaxDataChunkSize = 4 * kServerBufferSize
                }).ConfigureAwait(false);

            Assert.That(reply.MessageType, Is.EqualTo(TcpMessageType.Error), reply.ToString());
            Assert.That(reply.Error, Is.EqualTo(StatusCodes.BadRequestTooLarge.Code), reply.ToString());
        }

        [Test]
        [CancelAfter(30000)]
        public async Task ServerRejectsRangesThatAreNotValidAsync()
        {
            // maximum below the minimum.
            Reply reply = await ExchangeAsync(
                new Hello2
                {
                    MinConnectionChunkSize = 16384,
                    MaxConnectionChunkSize = 8192,
                    MinDataChunkSize = 1024,
                    MaxDataChunkSize = 8192
                }).ConfigureAwait(false);

            Assert.That(reply.MessageType, Is.EqualTo(TcpMessageType.Error), reply.ToString());

            // MinDataChunkSize shall be at least 1024 bytes.
            reply = await ExchangeAsync(
                new Hello2
                {
                    MinConnectionChunkSize = 8192,
                    MaxConnectionChunkSize = 8192,
                    MinDataChunkSize = 512,
                    MaxDataChunkSize = 8192
                }).ConfigureAwait(false);

            Assert.That(reply.MessageType, Is.EqualTo(TcpMessageType.Error), reply.ToString());
        }

        [Test]
        [CancelAfter(30000)]
        public async Task ServerRejectsASenderThatActsAsServerAsync()
        {
            Reply reply = await ExchangeAsync(
                new Hello2
                {
                    MinConnectionChunkSize = 8192,
                    MaxConnectionChunkSize = 8192,
                    MinDataChunkSize = 1024,
                    MaxDataChunkSize = 8192,
                    ActingAsServer = true
                }).ConfigureAwait(false);

            Assert.That(reply.MessageType, Is.EqualTo(TcpMessageType.Error), reply.ToString());
            Assert.That(reply.Error, Is.EqualTo(StatusCodes.BadServiceUnsupported.Code), reply.ToString());
        }

        [Test]
        [CancelAfter(30000)]
        public async Task ServerRejectsASecondHello2Async()
        {
            var hello = new Hello2
            {
                MinConnectionChunkSize = 8192,
                MaxConnectionChunkSize = 8192,
                MinDataChunkSize = 1024,
                MaxDataChunkSize = 8192
            };

            Reply reply = await ExchangeAsync(hello, sendTwice: true).ConfigureAwait(false);

            Assert.That(reply.MessageType, Is.EqualTo(TcpMessageType.Error), reply.ToString());
            Assert.That(reply.Error, Is.EqualTo(StatusCodes.BadTcpMessageTypeInvalid.Code), reply.ToString());
        }

        /// <summary>
        /// Sends a Hello2 message to a new listener and returns the last
        /// message the listener answers with.
        /// </summary>
        private static async Task<Reply> ExchangeAsync(Hello2 hello, bool sendTwice = false)
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            int port = GetFreeTcpPort();
            Uri endpointUrl = new($"opc.tcp://127.0.0.1:{port}");
            var endpoint = new EndpointDescription
            {
                EndpointUrl = endpointUrl.ToString(),
                SecurityMode = MessageSecurityMode.None,
                SecurityPolicyUri = SecurityPolicies.None,
                TransportProfileUri = Profiles.UaTcpTransport
            };
            EndpointConfiguration configuration = EndpointConfiguration.Create();
            configuration.OperationTimeout = 10000;
            configuration.MaxMessageSize = kServerMaxMessageSize;
            configuration.MaxBufferSize = kServerBufferSize;
            configuration.ChannelLifetime = 60000;
            configuration.SecurityTokenLifetime = 60000;

            await using var listener = new TcpTransportListener(telemetry);
            await listener.OpenAsync(
                endpointUrl,
                new TransportListenerSettings
                {
                    Descriptions = new List<EndpointDescription> { endpoint },
                    Configuration = configuration,
                    ServerCertificates = new Mock<ICertificateRegistry>().Object,
                    CertificateValidator = new Mock<ICertificateValidatorEx>().Object,
                    NamespaceUris = new NamespaceTable(),
                    Factory = EncodeableFactory.Create(),
                    MaxChannelCount = 10
                },
                new Mock<ITransportListenerCallback>().Object,
                CancellationToken.None).ConfigureAwait(false);

            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port).ConfigureAwait(false);
            NetworkStream stream = client.GetStream();

            byte[] message = hello.Encode(endpointUrl.ToString());
            await stream.WriteAsync(message).ConfigureAwait(false);
            Reply reply = await ReadReplyAsync(stream).ConfigureAwait(false);

            if (sendTwice)
            {
                Assert.That(reply.MessageType, Is.EqualTo(TcpMessageType.Acknowledge2), reply.ToString());
                await stream.WriteAsync(message).ConfigureAwait(false);
                reply = await ReadReplyAsync(stream).ConfigureAwait(false);
            }

            return reply;
        }

        private static async Task<Reply> ReadReplyAsync(NetworkStream stream)
        {
            byte[] header = new byte[8];
            await stream.ReadExactlyAsync(header).ConfigureAwait(false);
            uint messageType = BinaryPrimitives.ReadUInt32LittleEndian(header);
            int size = (int)BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4));
            byte[] body = new byte[size - 8];
            await stream.ReadExactlyAsync(body).ConfigureAwait(false);

            var reply = new Reply { MessageType = messageType };
            if (messageType == TcpMessageType.Acknowledge2)
            {
                Assert.That(body, Has.Length.EqualTo(20), "an Acknowledge2 message has five UInt32 fields");
                reply.ConnectionChunkSize = BinaryPrimitives.ReadUInt32LittleEndian(body);
                reply.DataChunkSize = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(4));
                reply.MaxMessageSize = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(8));
                reply.MaxChunkCount = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(12));
                reply.SenderCapabilities = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(16));
            }
            else if (messageType == TcpMessageType.Error)
            {
                reply.Error = BinaryPrimitives.ReadUInt32LittleEndian(body);
                int length = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(4));
                reply.Reason = length > 0 ? Encoding.UTF8.GetString(body, 8, length) : string.Empty;
            }
            return reply;
        }

        private static int GetFreeTcpPort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                return ((IPEndPoint)listener.LocalEndpoint).Port;
            }
            finally
            {
                listener.Stop();
            }
        }

        /// <summary>
        /// The fields of a Hello2 message.
        /// </summary>
        private sealed class Hello2
        {
            public uint MinConnectionChunkSize { get; init; }

            public uint MaxConnectionChunkSize { get; init; }

            public uint MinDataChunkSize { get; init; }

            public uint MaxDataChunkSize { get; init; }

            public uint MaxMessageSize { get; init; }

            public uint MaxChunkCount { get; init; }

            public bool ActingAsServer { get; init; }

            public uint SenderCapabilities { get; init; }

            public byte[] Encode(string endpointUrl)
            {
                using var stream = new MemoryStream();
                using var writer = new BinaryWriter(stream);
                writer.Write(TcpMessageType.Hello2);
                writer.Write(0u);
                writer.Write(MinConnectionChunkSize);
                writer.Write(MaxConnectionChunkSize);
                writer.Write(MinDataChunkSize);
                writer.Write(MaxDataChunkSize);
                writer.Write(MaxMessageSize);
                writer.Write(MaxChunkCount);
                byte[] url = Encoding.UTF8.GetBytes(endpointUrl);
                writer.Write(url.Length);
                writer.Write(url);
                writer.Write(ActingAsServer);
                writer.Write(SenderCapabilities);
                writer.Flush();
                byte[] message = stream.ToArray();
                BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(4), (uint)message.Length);
                return message;
            }
        }

        /// <summary>
        /// An Acknowledge2 or Error message.
        /// </summary>
        private sealed class Reply
        {
            public uint MessageType { get; init; }

            public uint ConnectionChunkSize { get; set; }

            public uint DataChunkSize { get; set; }

            public uint MaxMessageSize { get; set; }

            public uint MaxChunkCount { get; set; }

            public uint SenderCapabilities { get; set; }

            public uint Error { get; set; }

            public string Reason { get; set; } = string.Empty;

            public override string ToString()
            {
                return $"type {MessageType:X8}, error {Error:X8} '{Reason}'";
            }
        }
    }
}
