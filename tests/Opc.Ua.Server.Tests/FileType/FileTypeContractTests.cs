// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.FileSystem;
using Opc.Ua.Server.Tests.NodeManager;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests.FileType
{
    /// <summary>
    /// The FileType contract (OPC 10000-20 §4.2, OPC 10000-5 Annex C) that
    /// every FileType implementation of the server shares through
    /// <see cref="FileTypeHandleTable{TState}"/>: open/read/write/close, the
    /// Session ownership of handles, the open-mode rules and the
    /// <c>ActivityTimeout</c> of TrustList (OPC 10000-12 §7.8.2.1) and
    /// ConfigurationFile (§7.8.5.1). Each test runs against the TrustList, the
    /// ConfigurationFile and the stream-backed <see cref="FileTypeBinder"/>.
    /// </summary>
    [TestFixture]
    [Category("FileType")]
    [Parallelizable]
    [FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
    public sealed class FileTypeContractTests
    {
        private const uint kUnknownHandle = 0xDEAD_BEEF;

        public static IEnumerable<TestCaseData> AllTargets()
        {
            yield return new TestCaseData("TrustList").SetArgDisplayNames("TrustList");
            yield return new TestCaseData("ConfigurationFile").SetArgDisplayNames("ConfigurationFile");
            yield return new TestCaseData("FileTypeBinder").SetArgDisplayNames("FileTypeBinder");
        }

        public static IEnumerable<TestCaseData> TargetsWithActivityTimeout()
        {
            yield return new TestCaseData("TrustList").SetArgDisplayNames("TrustList");
            yield return new TestCaseData("ConfigurationFile").SetArgDisplayNames("ConfigurationFile");
        }

        [TestCaseSource(nameof(AllTargets))]
        public async Task OpenReadCloseRoundTripsAsync(string name)
        {
            await using ContractTarget target = ContractTarget.Create(name);

            (StatusCode open, uint handle) = await target.OpenAsync(0, target.ReadMode).ConfigureAwait(false);
            Assert.That(open.Code, Is.EqualTo(StatusCodes.Good));
            Assert.That(handle, Is.Not.Zero);
            Assert.That(target.OpenCount, Is.EqualTo(1));

            (StatusCode read, ByteString data) = await target.ReadAsync(0, handle, 4096).ConfigureAwait(false);
            Assert.That(read.Code, Is.EqualTo(StatusCodes.Good));
            Assert.That(data.Length, Is.GreaterThan(0));

            Assert.That((await target.CloseAsync(0, handle).ConfigureAwait(false)).Code, Is.EqualTo(StatusCodes.Good));
            Assert.That(target.OpenCount, Is.Zero);

            // A closed handle is an invalid handle.
            Assert.That(
                (await target.CloseAsync(0, handle).ConfigureAwait(false)).Code,
                Is.EqualTo(StatusCodes.BadInvalidArgument));
            Assert.That(
                (await target.ReadAsync(0, handle, 1).ConfigureAwait(false)).Status.Code,
                Is.EqualTo(StatusCodes.BadInvalidArgument));
        }

        [TestCaseSource(nameof(AllTargets))]
        public async Task WriteHandleAcceptsWritesAndRejectsReadOnlyUseAsync(string name)
        {
            await using ContractTarget target = ContractTarget.Create(name);

            (StatusCode open, uint writer) = await target.OpenAsync(0, target.WriteMode).ConfigureAwait(false);
            Assert.That(open.Code, Is.EqualTo(StatusCodes.Good));
            Assert.That(
                (await target.WriteAsync(0, writer, ByteString.From([1, 2])).ConfigureAwait(false)).Code,
                Is.EqualTo(StatusCodes.Good));
            if (!target.WriteHandleCanRead)
            {
                // OPC 10000-20 §4.2.4: Bad_InvalidState when the file was not
                // opened for reading.
                Assert.That(
                    (await target.ReadAsync(0, writer, 1).ConfigureAwait(false)).Status.Code,
                    Is.EqualTo(StatusCodes.BadInvalidState));
            }
            Assert.That((await target.CloseAsync(0, writer).ConfigureAwait(false)).Code, Is.EqualTo(StatusCodes.Good));

            (_, uint reader) = await target.OpenAsync(0, target.ReadMode).ConfigureAwait(false);

            // OPC 10000-20 §4.2.5: Bad_InvalidState when the file was not
            // opened for writing.
            Assert.That(
                (await target.WriteAsync(0, reader, ByteString.From([1])).ConfigureAwait(false)).Code,
                Is.EqualTo(StatusCodes.BadInvalidState));
        }

        [TestCaseSource(nameof(AllTargets))]
        public async Task UnknownHandleIsInvalidArgumentAsync(string name)
        {
            await using ContractTarget target = ContractTarget.Create(name);
            (_, uint handle) = await target.OpenAsync(0, target.ReadMode).ConfigureAwait(false);

            {
                Assert.That(
                    (await target.ReadAsync(0, kUnknownHandle, 1).ConfigureAwait(false)).Status.Code,
                    Is.EqualTo(StatusCodes.BadInvalidArgument));
                Assert.That(
                    (await target.WriteAsync(0, kUnknownHandle, ByteString.From([1])).ConfigureAwait(false)).Code,
                    Is.EqualTo(StatusCodes.BadInvalidArgument));
                Assert.That(
                    (await target.CloseAsync(0, kUnknownHandle).ConfigureAwait(false)).Code,
                    Is.EqualTo(StatusCodes.BadInvalidArgument));
            }
            Assert.That(handle, Is.Not.EqualTo(kUnknownHandle));
        }

        [TestCaseSource(nameof(AllTargets))]
        public async Task NonPositiveReadLengthIsInvalidArgumentAsync(string name)
        {
            await using ContractTarget target = ContractTarget.Create(name);
            (_, uint handle) = await target.OpenAsync(0, target.ReadMode).ConfigureAwait(false);

            Assert.That(
                (await target.ReadAsync(0, handle, 0).ConfigureAwait(false)).Status.Code,
                Is.EqualTo(StatusCodes.BadInvalidArgument));
            Assert.That(
                (await target.ReadAsync(0, handle, -1).ConfigureAwait(false)).Status.Code,
                Is.EqualTo(StatusCodes.BadInvalidArgument));
        }

        [TestCaseSource(nameof(AllTargets))]
        public async Task HandleOfAnotherSessionIsAccessDeniedAsync(string name)
        {
            await using ContractTarget target = ContractTarget.Create(name);
            (_, uint handle) = await target.OpenAsync(0, target.ReadMode).ConfigureAwait(false);

            {
                Assert.That(
                    (await target.ReadAsync(1, handle, 1).ConfigureAwait(false)).Status.Code,
                    Is.EqualTo(StatusCodes.BadUserAccessDenied));
                Assert.That(
                    (await target.CloseAsync(1, handle).ConfigureAwait(false)).Code,
                    Is.EqualTo(StatusCodes.BadUserAccessDenied));
            }

            // The foreign calls neither closed nor consumed the handle.
            Assert.That(target.OpenCount, Is.EqualTo(1));
            Assert.That(
                (await target.ReadAsync(0, handle, 1).ConfigureAwait(false)).Status.Code,
                Is.EqualTo(StatusCodes.Good));
            Assert.That((await target.CloseAsync(0, handle).ConfigureAwait(false)).Code, Is.EqualTo(StatusCodes.Good));
        }

        [TestCaseSource(nameof(AllTargets))]
        public async Task ReadersShareAndWriterIsExclusiveAsync(string name)
        {
            await using ContractTarget target = ContractTarget.Create(name);

            // Several readers may be open at once.
            (StatusCode firstOpen, uint first) = await target.OpenAsync(0, target.ReadMode).ConfigureAwait(false);
            (StatusCode secondOpen, uint second) = await target.OpenAsync(1, target.ReadMode).ConfigureAwait(false);
            Assert.That(firstOpen.Code, Is.EqualTo(StatusCodes.Good));
            Assert.That(secondOpen.Code, Is.EqualTo(StatusCodes.Good));
            Assert.That(first, Is.Not.EqualTo(second));
            Assert.That(target.OpenCount, Is.EqualTo(2));

            // A file that is open cannot be opened for writing, not even by
            // the Session that holds the handle.
            Assert.That(
                (await target.OpenAsync(0, target.WriteMode).ConfigureAwait(false)).Status.Code,
                Is.EqualTo(StatusCodes.BadNotWritable));

            await target.CloseAsync(0, first).ConfigureAwait(false);
            await target.CloseAsync(1, second).ConfigureAwait(false);

            (StatusCode writeOpen, uint writer) = await target.OpenAsync(0, target.WriteMode).ConfigureAwait(false);
            Assert.That(writeOpen.Code, Is.EqualTo(StatusCodes.Good));

            // A file open for writing cannot be opened again.
            Assert.That(
                (await target.OpenAsync(1, target.ReadMode).ConfigureAwait(false)).Status.Code,
                Is.EqualTo(StatusCodes.BadNotReadable));
            Assert.That(
                (await target.OpenAsync(1, target.WriteMode).ConfigureAwait(false)).Status.Code,
                Is.EqualTo(StatusCodes.BadNotWritable));
            Assert.That(target.OpenCount, Is.EqualTo(1));

            await target.CloseAsync(0, writer).ConfigureAwait(false);
            Assert.That(
                (await target.OpenAsync(1, target.ReadMode).ConfigureAwait(false)).Status.Code,
                Is.EqualTo(StatusCodes.Good));
        }

        [TestCaseSource(nameof(TargetsWithActivityTimeout))]
        public async Task IdleHandleIsClosedByActivityTimeoutAsync(string name)
        {
            await using ContractTarget target = ContractTarget.Create(name);
            (_, uint writer) = await target.OpenAsync(0, target.WriteMode).ConfigureAwait(false);
            Assert.That(target.OpenCount, Is.EqualTo(1));

            target.ExpireIdle(writer);

            // The handle is gone, its changes are discarded and the file can
            // be opened for writing again.
            Assert.That(target.OpenCount, Is.Zero);
            Assert.That(
                (await target.WriteAsync(0, writer, ByteString.From([1])).ConfigureAwait(false)).Code,
                Is.EqualTo(StatusCodes.BadInvalidArgument));
            Assert.That(
                (await target.OpenAsync(1, target.WriteMode).ConfigureAwait(false)).Status.Code,
                Is.EqualTo(StatusCodes.Good));
        }

        /// <summary>
        /// Adapts one FileType implementation to the contract.
        /// </summary>
        private abstract class ContractTarget : IAsyncDisposable
        {
            public static ContractTarget Create(string name)
            {
                return name switch
                {
                    "TrustList" => new TrustListTarget(),
                    "ConfigurationFile" => new ConfigurationFileTarget(),
                    "FileTypeBinder" => new FileTypeBinderTarget(),
                    _ => throw new ArgumentOutOfRangeException(nameof(name))
                };
            }

            protected abstract FileState File { get; }

            public abstract byte ReadMode { get; }

            public abstract byte WriteMode { get; }

            public virtual bool WriteHandleCanRead => false;

            public ushort OpenCount => File.OpenCount!.Value;

            protected abstract ISystemContext Context(int session);

            public virtual void ExpireIdle(uint handle)
            {
                throw new NotSupportedException();
            }

            public virtual async ValueTask<(StatusCode Status, uint Handle)> OpenAsync(int session, byte mode)
            {
                (ServiceResult result, List<Variant> output) = await CallAsync(File.Open!, session, [mode])
                    .ConfigureAwait(false);
                uint handle = 0;
                if (ServiceResult.IsGood(result))
                {
                    Assert.That(output[0].TryGetValue(out handle), Is.True);
                }
                return (result.StatusCode, handle);
            }

            public virtual async ValueTask<(StatusCode Status, ByteString Data)> ReadAsync(
                int session,
                uint handle,
                int length)
            {
                (ServiceResult result, List<Variant> output) = await CallAsync(File.Read!, session, [handle, length])
                    .ConfigureAwait(false);
                ByteString data = default;
                if (ServiceResult.IsGood(result))
                {
                    Assert.That(output[0].TryGetValue(out data), Is.True);
                }
                return (result.StatusCode, data);
            }

            public virtual async ValueTask<StatusCode> WriteAsync(int session, uint handle, ByteString data)
            {
                return (await CallAsync(File.Write!, session, [handle, data]).ConfigureAwait(false))
                    .Result.StatusCode;
            }

            public virtual async ValueTask<StatusCode> CloseAsync(int session, uint handle)
            {
                return (await CallAsync(File.Close!, session, [handle]).ConfigureAwait(false)).Result.StatusCode;
            }

            public abstract ValueTask DisposeAsync();

            private async ValueTask<(ServiceResult Result, List<Variant> Output)> CallAsync(
                MethodState method,
                int session,
                ArrayOf<Variant> input)
            {
                var errors = new List<ServiceResult>();
                var output = new List<Variant>();
                ServiceResult result;
                try
                {
                    result = await method.CallAsync(
                        Context(session), File.NodeId, input, errors, output, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (ServiceResultException ex)
                {
                    result = new ServiceResult(ex);
                }
                return (result, output);
            }
        }

        private static SessionSystemContext CreateSessionContext(ITelemetryContext telemetry, NodeId sessionId)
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

        private sealed class TrustListTarget : ContractTarget
        {
            public TrustListTarget()
            {
                m_telemetry = NUnitTelemetryContext.Create();
                m_basePath = Path.Combine(
                    TestContext.CurrentContext.WorkDirectory,
                    "ftc",
                    Guid.NewGuid().ToString("N")[..8]);
                var context = new SystemContext(m_telemetry)
                {
                    NamespaceUris = new NamespaceTable(),
                    ServerUris = new StringTable()
                };
                m_node = new TrustListState(null) { NodeId = new NodeId("TrustList", 1) };
                m_node.CreateOrReplaceOpen(context, m_node);
                m_node.CreateOrReplaceClose(context, m_node);
                m_node.CreateOrReplaceRead(context, m_node);
                m_node.CreateOrReplaceWrite(context, m_node);
                m_node.CreateOrReplaceOpenCount(context, m_node);
                m_node.CreateOrReplaceOpenWithMasks(context, m_node);
                m_node.CreateOrReplaceCloseAndUpdate(context, m_node);
                m_node.CreateOrReplaceAddCertificate(context, m_node);
                m_node.CreateOrReplaceRemoveCertificate(context, m_node);
                m_node.CreateOrReplaceLastUpdateTime(context, m_node);
                m_trustList = new TrustList(
                    m_node,
                    new CertificateStoreIdentifier(Path.Combine(m_basePath, "trusted")),
                    new CertificateStoreIdentifier(Path.Combine(m_basePath, "issuer")),
                    static (_, _) => { },
                    static (_, _) => { },
                    m_telemetry,
                    null,
                    0,
                    TrustList.DefaultMaxTrustListSizeSafetyCeiling,
                    null);
                m_contexts =
                [
                    CreateSessionContext(m_telemetry, new NodeId(Guid.NewGuid(), 1)),
                    CreateSessionContext(m_telemetry, new NodeId(Guid.NewGuid(), 1))
                ];
            }

            protected override FileState File => m_node;

            public override byte ReadMode => (byte)OpenFileMode.Read;

            public override byte WriteMode => (byte)(OpenFileMode.Write | OpenFileMode.EraseExisting);

            protected override ISystemContext Context(int session)
            {
                return m_contexts[session];
            }

            public override void ExpireIdle(uint handle)
            {
                m_trustList.ExpireForInactivity(handle);
            }

            // The TrustList node is built without InputArguments, so the typed
            // handlers are called directly.
            public override async ValueTask<(StatusCode Status, uint Handle)> OpenAsync(int session, byte mode)
            {
                OpenMethodStateResult result = await m_node.Open!.OnCall!(
                    new NodeCallbackContext(Context(session)),
                    m_node.Open, m_node.NodeId, mode).ConfigureAwait(false);
                return (result.ServiceResult.StatusCode, result.FileHandle);
            }

            public override async ValueTask<(StatusCode Status, ByteString Data)> ReadAsync(
                int session,
                uint handle,
                int length)
            {
                ReadMethodStateResult result = await m_node.Read!.OnCall!(
                    new NodeCallbackContext(Context(session)),
                    m_node.Read, m_node.NodeId, handle, length)
                    .ConfigureAwait(false);
                return (result.ServiceResult.StatusCode, result.Data);
            }

            public override async ValueTask<StatusCode> WriteAsync(int session, uint handle, ByteString data)
            {
                WriteMethodStateResult result = await m_node.Write!.OnCall!(
                    new NodeCallbackContext(Context(session)),
                    m_node.Write, m_node.NodeId, handle, data)
                    .ConfigureAwait(false);
                return result.ServiceResult.StatusCode;
            }

            public override async ValueTask<StatusCode> CloseAsync(int session, uint handle)
            {
                CloseMethodStateResult result = await m_node.Close!.OnCall!(
                    new NodeCallbackContext(Context(session)),
                    m_node.Close, m_node.NodeId, handle)
                    .ConfigureAwait(false);
                return result.ServiceResult.StatusCode;
            }

            public override ValueTask DisposeAsync()
            {
                m_trustList.Dispose();
                if (Directory.Exists(m_basePath))
                {
                    Directory.Delete(m_basePath, true);
                }
                return default;
            }

            private readonly ITelemetryContext m_telemetry;
            private readonly string m_basePath;
            private readonly TrustListState m_node;
            private readonly TrustList m_trustList;
            private readonly SessionSystemContext[] m_contexts;
        }

        private sealed class ConfigurationFileTarget : ContractTarget
        {
            public ConfigurationFileTarget()
            {
                ITelemetryContext telemetry = NUnitTelemetryContext.Create();
                var context = new SystemContext(telemetry)
                {
                    NamespaceUris = new NamespaceTable(),
                    ServerUris = new StringTable()
                };
                m_node = new ApplicationConfigurationFileState(null) { NodeId = new NodeId("ConfigurationFile", 1) };
                m_node.Create(context, m_node.NodeId, new QualifiedName("ConfigurationFile"), default, true);
                var provider = new Mock<IApplicationConfigurationFileProvider>();
                provider.SetupGet(p => p.CurrentVersion).Returns(1u);
                provider.Setup(p => p.ReadConfigurationAsync(It.IsAny<CancellationToken>()))
                    .Returns(new ValueTask<ByteString>(ByteString.From([0x3C, 0x61, 0x2F, 0x3E])));
                m_file = new ApplicationConfigurationFile(
                    m_node,
                    provider.Object,
                    static _ => { },
                    static _ => { },
                    telemetry,
                    null,
                    TimeProvider.System,
                    60000);
                m_contexts =
                [
                    CreateSessionContext(telemetry, new NodeId(Guid.NewGuid(), 1)),
                    CreateSessionContext(telemetry, new NodeId(Guid.NewGuid(), 1))
                ];
            }

            protected override FileState File => m_node;

            public override byte ReadMode => (byte)OpenFileMode.Read;

            public override byte WriteMode => (byte)(OpenFileMode.Read | OpenFileMode.Write);

            public override bool WriteHandleCanRead => true;

            protected override ISystemContext Context(int session)
            {
                return m_contexts[session];
            }

            public override void ExpireIdle(uint handle)
            {
                m_file.ExpireForInactivity();
            }

            public override async ValueTask DisposeAsync()
            {
                await m_file.StopAsync().ConfigureAwait(false);
                m_file.Dispose();
            }

            private readonly ApplicationConfigurationFileState m_node;
            private readonly ApplicationConfigurationFile m_file;
            private readonly SessionSystemContext[] m_contexts;
        }

        private sealed class FileTypeBinderTarget : ContractTarget
        {
            public FileTypeBinderTarget()
            {
                Mock<IServerInternal> server = DeterministicServerMock.Create(out m_queues);
                m_sessions = [new Mock<ISession>(), new Mock<ISession>()];
                m_sessions[0].SetupGet(value => value.Id).Returns(new NodeId("first", 1));
                m_sessions[1].SetupGet(value => value.Id).Returns(new NodeId("second", 1));
                var sessionManager = new Mock<ISessionManager>();
                sessionManager.Setup(value => value.GetSessions()).Returns(() => [m_sessions[0].Object, m_sessions[1].Object]);
                server.SetupGet(value => value.SessionManager).Returns(sessionManager.Object);
                m_contexts =
                [
                    new ServerSystemContext(server.Object) { SessionId = m_sessions[0].Object.Id },
                    new ServerSystemContext(server.Object) { SessionId = m_sessions[1].Object.Id }
                ];
                m_file = m_contexts[0].CreateInstanceOfFileType(new BaseObjectState(null), new QualifiedName("Content", 1));
                m_file.NodeId = new NodeId("Content", 1);
                m_binding = new FileTypeBinder().Bind(
                    m_file,
                    m_contexts[0],
                    ByteString.From([1, 2, 3]),
                    static (_, _) => default,
                    commitOnClose: false,
                    ownerSession: default,
                    maximumBytes: 1024);
            }

            protected override FileState File => m_file;

            public override byte ReadMode => (byte)OpenFileMode.Read;

            public override byte WriteMode => (byte)OpenFileMode.Write;

            protected override ISystemContext Context(int session)
            {
                return m_contexts[session];
            }

            public override async ValueTask DisposeAsync()
            {
                try
                {
                    await m_binding.DisposeAsync().ConfigureAwait(false);
                }
                finally
                {
                    m_queues.Dispose();
                }
            }

            private readonly MonitoredItemQueueFactory m_queues;
            private readonly Mock<ISession>[] m_sessions;
            private readonly ServerSystemContext[] m_contexts;
            private readonly FileState m_file;
            private readonly IFileTypeBinding m_binding;
        }
    }
}
