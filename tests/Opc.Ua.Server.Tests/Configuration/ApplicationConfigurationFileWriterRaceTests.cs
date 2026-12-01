// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests.Configuration
{
    /// <summary>
    /// The file-wide write flag of the push transaction coordinator when a
    /// write open of a closing Session races a replacement writer.
    /// </summary>
    [TestFixture]
    [Category("Configuration")]
    [Parallelizable]
    public sealed class ApplicationConfigurationFileWriterRaceTests
    {
        [Test]
        public async Task FailedWriterPublicationKeepsReplacementWriterFlagAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var nodeContext = new SystemContext(telemetry)
            {
                NamespaceUris = new NamespaceTable(),
                ServerUris = new StringTable()
            };
            var node = new ApplicationConfigurationFileState(null) { NodeId = new NodeId("ConfigurationFile", 1) };
            node.Create(nodeContext, node.NodeId, new QualifiedName("ConfigurationFile"), default, true);

            // The first provider read (Session A's write open) waits until the
            // test releases it; later reads complete at once.
            var firstRead = new TaskCompletionSource<ByteString>(TaskCreationOptions.RunContinuationsAsynchronously);
            int reads = 0;
            var provider = new Mock<IApplicationConfigurationFileProvider>();
            provider.SetupGet(p => p.CurrentVersion).Returns(1u);
            provider.Setup(p => p.ReadConfigurationAsync(It.IsAny<CancellationToken>()))
                .Returns(() => Interlocked.Increment(ref reads) == 1
                    ? new ValueTask<ByteString>(firstRead.Task)
                    : new ValueTask<ByteString>(ByteString.From([0x3C, 0x61, 0x2F, 0x3E])));

            bool writeOpen = false;
            var coordinator = new Mock<IPushConfigurationTransactionCoordinator>();
            coordinator.Setup(c => c.SetTrustListWriteOpen(It.IsAny<NodeId>(), It.IsAny<bool>()))
                .Callback<NodeId, bool>((_, open) => writeOpen = open);

            using var file = new ApplicationConfigurationFile(
                node,
                provider.Object,
                static _ => { },
                static _ => { },
                telemetry,
                coordinator.Object,
                TimeProvider.System,
                60000);
            var sessionA = new NodeId(Guid.NewGuid(), 1);
            var sessionB = new NodeId(Guid.NewGuid(), 1);
            const byte readWrite = (byte)(OpenFileMode.Read | OpenFileMode.Write);

            // Session A reserves the writer and waits for the provider.
            Task<(ServiceResult Result, List<Variant> Output)> openA =
                CallAsync(node, node.Open!, CreateContext(telemetry, sessionA), [readWrite]);
            Assert.That(openA.IsCompleted, Is.False);
            Assert.That(writeOpen, Is.True);

            // Session A closes; Session B opens the replacement writer.
            file.NotifySessionClosing(sessionA);
            (ServiceResult openB, List<Variant> outputB) =
                await CallAsync(node, node.Open!, CreateContext(telemetry, sessionB), [readWrite]).ConfigureAwait(false);
            Assert.That(openB.StatusCode.Code, Is.EqualTo(StatusCodes.Good));
            Assert.That(writeOpen, Is.True);

            // Session A's open resumes and fails to publish; B still owns the file.
            firstRead.SetResult(ByteString.From([0x3C, 0x61, 0x2F, 0x3E]));
            (ServiceResult failedA, _) = await openA.ConfigureAwait(false);
            Assert.That(failedA.StatusCode.Code, Is.EqualTo(StatusCodes.BadSessionIdInvalid));
            Assert.That(writeOpen, Is.True, "A failed open must not release the replacement writer's flag.");

            // Closing B's writer releases the flag.
            Assert.That(outputB[0].TryGetValue(out uint handleB), Is.True);
            (ServiceResult closeB, _) =
                await CallAsync(node, node.Close!, CreateContext(telemetry, sessionB), [handleB]).ConfigureAwait(false);
            Assert.That(closeB.StatusCode.Code, Is.EqualTo(StatusCodes.Good));
            Assert.That(writeOpen, Is.False);

            await file.StopAsync().ConfigureAwait(false);
        }

        private static SessionSystemContext CreateContext(ITelemetryContext telemetry, NodeId sessionId)
        {
            var namespaceUris = new NamespaceTable();
            return new SessionSystemContext(telemetry)
            {
                SessionId = sessionId,
                NamespaceUris = namespaceUris,
                ServerUris = new StringTable(),
                TypeTable = new TypeTable(namespaceUris),
                EncodeableFactory = EncodeableFactory.Create()
            };
        }

        private static async Task<(ServiceResult Result, List<Variant> Output)> CallAsync(
            NodeState node,
            MethodState method,
            ISystemContext context,
            ArrayOf<Variant> input)
        {
            var errors = new List<ServiceResult>();
            var output = new List<Variant>();
            ServiceResult result;
            try
            {
                result = await method.CallAsync(context, node.NodeId, input, errors, output, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (ServiceResultException ex)
            {
                result = new ServiceResult(ex);
            }
            return (result, output);
        }
    }
}
