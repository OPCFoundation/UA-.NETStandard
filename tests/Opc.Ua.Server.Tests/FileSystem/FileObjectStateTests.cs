// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.FileSystem;
using Opc.Ua.Server.Tests.NodeManager;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests.FileSystem
{
    /// <summary>
    /// Deterministic offline tests for <see cref="FileObjectState"/> that drive
    /// the FileType method handlers (Open/Read/Write/Close/Get/SetPosition), the
    /// metadata property read hooks and the browser population against a physical
    /// provider rooted at a temp directory.
    /// </summary>
    [TestFixture]
    [Category("FileSystem")]
    public class FileObjectStateTests
    {
        private string m_root = null!;
        private ITelemetryContext m_telemetry = null!;
        private FileSystemNodeManager m_manager = null!;
        private ISystemContext m_context = null!;
        private Mock<ISession> m_session = null!;
        private NodeId m_sessionId;

        [SetUp]
        public void SetUp()
        {
            m_root = Path.Combine(AppContext.BaseDirectory, "fos-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(m_root);
            m_telemetry = NUnitTelemetryContext.Create();

            Mock<IServerInternal> mockServer = DeterministicServerMock.Create(out _);
            mockServer.Setup(s => s.Telemetry).Returns(m_telemetry);
            var provider = new PhysicalFileSystemProvider(m_root, "TestMount");
            m_manager = new FileSystemNodeManager(mockServer.Object.AsNodeProviderContext(), new ApplicationConfiguration(), provider);
            m_sessionId = new NodeId("file-session", 0);
            m_session = CreateSession(m_sessionId);
            m_context = m_manager.SystemContext.Copy(m_session.Object);
        }

        [TearDown]
        public void TearDown()
        {
            m_manager?.Dispose();
            try
            {
                if (Directory.Exists(m_root))
                {
                    Directory.Delete(m_root, recursive: true);
                }
            }
            catch (IOException)
            {
                // best-effort
            }
        }

        private FileObjectState CreateFileState(string providerPath, string? content = null)
        {
            string full = Path.Combine(m_root, providerPath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content ?? string.Empty);
            NodeId nodeId = FileSystemNodeId.BuildFile(providerPath, m_manager.NamespaceIndex);
            return new FileObjectState(m_context, nodeId, providerPath, Path.GetFileName(providerPath));
        }

        private static Mock<ISession> CreateSession(NodeId sessionId)
        {
            var session = new Mock<ISession>();
            session.Setup(s => s.Id).Returns(sessionId);
            session.Setup(s => s.Identity).Returns(Mock.Of<IUserIdentity>(i => i.TokenType == UserTokenType.UserName));
            session.Setup(s => s.PreferredLocales).Returns([]);
            return session;
        }

        [Test]
        public async Task OpenForReadThenReadReturnsFileContentAsync()
        {
            FileObjectState state = CreateFileState("data.txt", "hello");

            uint fileHandle = 0;
            OpenMethodStateResult openResult2 = await state.Open!.OnCall!(
                new NodeCallbackContext(m_context),
                state.Open, state.NodeId, 0x1).ConfigureAwait(false);
            ServiceResult openResult = openResult2.ServiceResult;
            fileHandle = openResult2.FileHandle;

            Assert.That(ServiceResult.IsGood(openResult), Is.True);
            Assert.That(fileHandle, Is.GreaterThan(0u));

            ByteString data = default;
            ReadMethodStateResult readResult2 = await state.Read!.OnCall!(
                new NodeCallbackContext(m_context),
                state.Read, state.NodeId, fileHandle, 5).ConfigureAwait(false);
            ServiceResult readResult = readResult2.ServiceResult;
            data = readResult2.Data;

            Assert.That(ServiceResult.IsGood(readResult), Is.True);
            Assert.That(Encoding.UTF8.GetString(data.ToArray()), Is.EqualTo("hello"));
        }

        [Test]
        public async Task OpenReturnsDistinctOpaqueHandlesAsync()
        {
            FileObjectState state = CreateFileState("data.txt", "hello");

            uint firstHandle = 0;
            uint secondHandle = 0;
            OpenMethodStateResult openResult = await state.Open!.OnCall!(
                new NodeCallbackContext(m_context),
                state.Open, state.NodeId, 0x1).ConfigureAwait(false);
            ServiceResult firstResult = openResult.ServiceResult;
            firstHandle = openResult.FileHandle;
            OpenMethodStateResult openResult2 = await state.Open.OnCall!(
                new NodeCallbackContext(m_context),
                state.Open, state.NodeId, 0x1).ConfigureAwait(false);
            ServiceResult secondResult = openResult2.ServiceResult;
            secondHandle = openResult2.FileHandle;

            Assert.That(ServiceResult.IsGood(firstResult), Is.True);
            Assert.That(ServiceResult.IsGood(secondResult), Is.True);
            Assert.That(firstHandle, Is.Not.Zero);
            Assert.That(secondHandle, Is.Not.Zero);
            Assert.That(secondHandle, Is.Not.EqualTo(firstHandle));
        }

        [TestCase("DATA.TXT")]
        [TestCase("data.txt.")]
        [TestCase("data.txt.. ")]
        public async Task FileAliasesShareOpenCountAndWriterExclusionOnWindowsAsync(string alternatePath)
        {
            FileObjectState original = CreateFileState("data.txt", "payload");
            bool sameFile = Path.DirectorySeparatorChar == '\\';
            if (!sameFile)
            {
                // Unix mounts can also be case-insensitive; these are deliberately distinct entries.
                alternatePath = "distinct-" + alternatePath;
                await m_manager.Provider.CreateFileAsync(alternatePath, CancellationToken.None).ConfigureAwait(false);
            }
            var alternate = new FileObjectState(m_context,
                FileSystemNodeId.BuildFile(alternatePath, m_manager.NamespaceIndex), alternatePath, alternatePath);
            uint opened = await FileReadRegressionTests.OpenAsync(original, m_context, 2).ConfigureAwait(false);

            (ServiceResult result, DataValue value) = await alternate.OpenCount!.ReadAttributeAsync(
                m_context, Attributes.Value, NumericRange.Null, QualifiedName.Null, default).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(value.WrappedValue.TryGetValue(out ushort count), Is.True);
            Assert.That(count, Is.EqualTo(sameFile ? 1 : 0));
            if (sameFile)
            {
                OpenMethodStateResult second = await alternate.Open!.OnCall!(
                    new NodeCallbackContext(m_context),
                    alternate.Open, alternate.NodeId, 6).ConfigureAwait(false);
                Assert.That(second.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.BadNotWritable));
                Assert.That(second.FileHandle, Is.Zero);
            }

            FileState closingFile = sameFile ? alternate : original;
            CloseMethodStateResult closed = await closingFile.Close!.OnCall!(
                new NodeCallbackContext(m_context), closingFile.Close, closingFile.NodeId, opened).ConfigureAwait(false);
            Assert.That(closed.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.Good));
        }

        [TestCase(BrowseNames.Size)]
        [TestCase(BrowseNames.MimeType)]
        [TestCase(BrowseNames.LastModifiedTime)]
        [TestCase(BrowseNames.Writable)]
        [TestCase(BrowseNames.UserWritable)]
        [TestCase(BrowseNames.OpenCount)]
        public async Task MetadataReadsDoNotRetainFileHandleStateAsync(string property)
        {
            for (int ii = 0; ii < 128; ii++)
            {
                FileObjectState file = CreateFileState("metadata-" + ii + ".txt", "payload");
                NodeState variable = file.FindChild(m_context, new QualifiedName(property))!;
                (ServiceResult result, DataValue value) = await variable.ReadAttributeAsync(
                    m_context, Attributes.Value, NumericRange.Null, QualifiedName.Null, default).ConfigureAwait(false);
                Assert.That(result.StatusCode, Is.EqualTo(
                    property == BrowseNames.MimeType ? StatusCodes.Uncertain : StatusCodes.Good));
                Assert.That(value.StatusCode, Is.EqualTo(
                    property == BrowseNames.MimeType ? StatusCodes.Uncertain : StatusCodes.Good));
            }

            Assert.That(m_manager.TrackedFileCount, Is.Zero,
                "Read-only metadata requests must not retain one handle bag per requested path.");
        }

        [Test]
        public async Task ClosingTheLastStreamReleasesIdleFileHandleStateAsync()
        {
            for (int ii = 0; ii < 32; ii++)
            {
                FileObjectState file = CreateFileState("open-" + ii + ".txt", "payload");
                uint opened = await FileReadRegressionTests.OpenAsync(file, m_context).ConfigureAwait(false);
                Assert.That(m_manager.TrackedFileCount, Is.EqualTo(1));
                CloseMethodStateResult closed = await file.Close!.OnCall!(
                    new NodeCallbackContext(m_context), file.Close, file.NodeId, opened).ConfigureAwait(false);
                Assert.That(closed.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(m_manager.TrackedFileCount, Is.Zero);
            }
        }

        [Test]
        public async Task OpenWithoutSessionReturnsBadSessionIdInvalidAsync()
        {
            FileObjectState state = CreateFileState("data.txt", "hello");
            ISystemContext contextWithoutSession = m_manager.SystemContext.Copy();

            uint fileHandle = 0;
            OpenMethodStateResult openResult = await state.Open!.OnCall!(
                new NodeCallbackContext(contextWithoutSession),
                state.Open, state.NodeId, 0x1).ConfigureAwait(false);
            ServiceResult result = openResult.ServiceResult;
            fileHandle = openResult.FileHandle;

            Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.BadSessionIdInvalid));
            Assert.That(fileHandle, Is.Zero);
        }

        [Test]
        public async Task CloseWithoutSessionReturnsBadSessionIdInvalidAsync()
        {
            FileObjectState state = CreateFileState("data.txt", "hello");
            uint fileHandle = 0;
            OpenMethodStateResult openResult = await state.Open!.OnCall!(
                new NodeCallbackContext(m_context), state.Open, state.NodeId, 0x1).ConfigureAwait(false);
            fileHandle = openResult.FileHandle;
            ISystemContext contextWithoutSession = m_manager.SystemContext.Copy();

            CloseMethodStateResult closeResult = await state.Close!.OnCall!(
                new NodeCallbackContext(contextWithoutSession),
                state.Close, state.NodeId, fileHandle).ConfigureAwait(false);
            ServiceResult result = closeResult.ServiceResult;

            Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.BadSessionIdInvalid));
        }

        [Test]
        public async Task SetPositionWithoutSessionReturnsBadSessionIdInvalidAsync()
        {
            FileObjectState state = CreateFileState("data.txt", "hello");
            uint fileHandle = 0;
            OpenMethodStateResult openResult = await state.Open!.OnCall!(
                new NodeCallbackContext(m_context), state.Open, state.NodeId, 0x1).ConfigureAwait(false);
            fileHandle = openResult.FileHandle;
            ISystemContext contextWithoutSession = m_manager.SystemContext.Copy();

            SetPositionMethodStateResult setPositionResult = await state.SetPosition!.OnCall!(
                new NodeCallbackContext(contextWithoutSession),
                state.SetPosition, state.NodeId, fileHandle, 1u).ConfigureAwait(false);
            ServiceResult result = setPositionResult.ServiceResult;

            Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.BadSessionIdInvalid));
        }

        [Test]
        public async Task GetPositionWithoutSessionReturnsBadSessionIdInvalidAsync()
        {
            FileObjectState state = CreateFileState("data.txt", "hello");
            uint fileHandle = 0;
            OpenMethodStateResult openResult = await state.Open!.OnCall!(
                new NodeCallbackContext(m_context), state.Open, state.NodeId, 0x1).ConfigureAwait(false);
            fileHandle = openResult.FileHandle;
            ISystemContext contextWithoutSession = m_manager.SystemContext.Copy();

            ulong position = 0;
            GetPositionMethodStateResult getPositionResult = await state.GetPosition!.OnCall!(
                new NodeCallbackContext(contextWithoutSession),
                state.GetPosition, state.NodeId, fileHandle).ConfigureAwait(false);
            ServiceResult result = getPositionResult.ServiceResult;
            position = getPositionResult.Position;

            Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.BadSessionIdInvalid));
        }

        [Test]
        public async Task ReadWithoutSessionReturnsBadSessionIdInvalidAsync()
        {
            FileObjectState state = CreateFileState("data.txt", "hello");
            uint fileHandle = 0;
            OpenMethodStateResult openResult = await state.Open!.OnCall!(
                new NodeCallbackContext(m_context), state.Open, state.NodeId, 0x1).ConfigureAwait(false);
            fileHandle = openResult.FileHandle;
            ISystemContext contextWithoutSession = m_manager.SystemContext.Copy();

            ByteString data = default;
            ReadMethodStateResult readResult = await state.Read!.OnCall!(
                new NodeCallbackContext(contextWithoutSession),
                state.Read, state.NodeId, fileHandle, 1).ConfigureAwait(false);
            ServiceResult result = readResult.ServiceResult;
            data = readResult.Data;

            Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.BadSessionIdInvalid));
        }

        [Test]
        public async Task WriteWithoutSessionReturnsBadSessionIdInvalidAsync()
        {
            FileObjectState state = CreateFileState("out.txt");
            uint fileHandle = 0;
            OpenMethodStateResult openResult = await state.Open!.OnCall!(
                new NodeCallbackContext(m_context), state.Open, state.NodeId, 0x2).ConfigureAwait(false);
            fileHandle = openResult.FileHandle;
            ISystemContext contextWithoutSession = m_manager.SystemContext.Copy();

            var payload = ByteString.From([1, 2, 3]);
            WriteMethodStateResult writeResult = await state.Write!.OnCall!(
                new NodeCallbackContext(contextWithoutSession),
                state.Write, state.NodeId, fileHandle, payload).ConfigureAwait(false);
            ServiceResult result = writeResult.ServiceResult;

            Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.BadSessionIdInvalid));
        }

        [Test]
        public async Task FileHandleMethodsRejectDifferentSessionAsync()
        {
            FileObjectState state = CreateFileState("data.txt", "hello");
            uint fileHandle = 0;
            OpenMethodStateResult openResult2 = await state.Open!.OnCall!(
                new NodeCallbackContext(m_context),
                state.Open, state.NodeId, 0x1).ConfigureAwait(false);
            ServiceResult openResult = openResult2.ServiceResult;
            fileHandle = openResult2.FileHandle;
            Assert.That(ServiceResult.IsGood(openResult), Is.True);

            Mock<ISession> otherSession = CreateSession(new NodeId("other-file-session", 0));
            ISystemContext otherContext = m_manager.SystemContext.Copy(otherSession.Object);

            ByteString data = default;
            ReadMethodStateResult readResult2 = await state.Read!.OnCall!(
                new NodeCallbackContext(otherContext),
                state.Read, state.NodeId, fileHandle, 1).ConfigureAwait(false);
            ServiceResult readResult = readResult2.ServiceResult;
            data = readResult2.Data;
            var payload = ByteString.From([1]);
            WriteMethodStateResult writeResult2 = await state.Write!.OnCall!(
                new NodeCallbackContext(otherContext),
                state.Write, state.NodeId, fileHandle, payload).ConfigureAwait(false);
            ServiceResult writeResult = writeResult2.ServiceResult;
            ulong position = 0;
            GetPositionMethodStateResult getPositionResult2 = await state.GetPosition!.OnCall!(
                new NodeCallbackContext(otherContext),
                state.GetPosition, state.NodeId, fileHandle).ConfigureAwait(false);
            ServiceResult getPositionResult = getPositionResult2.ServiceResult;
            position = getPositionResult2.Position;
            SetPositionMethodStateResult setPositionResult2 = await state.SetPosition!.OnCall!(
                new NodeCallbackContext(otherContext),
                state.SetPosition, state.NodeId, fileHandle, 1).ConfigureAwait(false);
            ServiceResult setPositionResult = setPositionResult2.ServiceResult;
            CloseMethodStateResult closeResult2 = await state.Close!.OnCall!(
                new NodeCallbackContext(otherContext),
                state.Close, state.NodeId, fileHandle).ConfigureAwait(false);
            ServiceResult closeResult = closeResult2.ServiceResult;

            Assert.Multiple(() =>
            {
                Assert.That(readResult.StatusCode.Code, Is.EqualTo(StatusCodes.BadUserAccessDenied));
                Assert.That(writeResult.StatusCode.Code, Is.EqualTo(StatusCodes.BadUserAccessDenied));
                Assert.That(getPositionResult.StatusCode.Code, Is.EqualTo(StatusCodes.BadUserAccessDenied));
                Assert.That(setPositionResult.StatusCode.Code, Is.EqualTo(StatusCodes.BadUserAccessDenied));
                Assert.That(closeResult.StatusCode.Code, Is.EqualTo(StatusCodes.BadUserAccessDenied));
            });
        }

        [Test]
        public async Task SessionClosingClosesOwnedFileHandlesAsync()
        {
            FileObjectState state = CreateFileState("data.txt", "hello");
            uint fileHandle = 0;
            OpenMethodStateResult openResult2 = await state.Open!.OnCall!(
                new NodeCallbackContext(m_context),
                state.Open, state.NodeId, 0x1).ConfigureAwait(false);
            ServiceResult openResult = openResult2.ServiceResult;
            fileHandle = openResult2.FileHandle;
            Assert.That(ServiceResult.IsGood(openResult), Is.True);

            Mock<ISession> otherSession = CreateSession(new NodeId("other-file-session", 0));
            ISystemContext otherContext = m_manager.SystemContext.Copy(otherSession.Object);
            uint otherFileHandle = 0;
            OpenMethodStateResult openResult3 = await state.Open.OnCall!(
                new NodeCallbackContext(otherContext),
                state.Open, state.NodeId, 0x1).ConfigureAwait(false);
            ServiceResult otherOpenResult = openResult3.ServiceResult;
            otherFileHandle = openResult3.FileHandle;
            Assert.That(ServiceResult.IsGood(otherOpenResult), Is.True);

            var operationContext = new OperationContext(m_session.Object, DiagnosticsMasks.None);
            await m_manager.SessionClosingAsync(
                operationContext,
                m_sessionId,
                deleteSubscriptions: false).ConfigureAwait(false);

            ByteString data = default;
            ReadMethodStateResult readResult2 = await state.Read!.OnCall!(
                new NodeCallbackContext(m_context),
                state.Read, state.NodeId, fileHandle, 1).ConfigureAwait(false);
            ServiceResult readResult = readResult2.ServiceResult;
            data = readResult2.Data;
            ReadMethodStateResult readResult3 = await state.Read.OnCall!(
                new NodeCallbackContext(otherContext),
                state.Read, state.NodeId, otherFileHandle, 1).ConfigureAwait(false);
            ServiceResult otherReadResult = readResult3.ServiceResult;
            data = readResult3.Data;
            Variant openCount = await ReadPropertyAsync(state.OpenCount!).ConfigureAwait(false);

            Assert.That(readResult.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidArgument));
            Assert.That(ServiceResult.IsGood(otherReadResult), Is.True);
            Assert.That(openCount.TryGetValue(out ushort count), Is.True);
            Assert.That(count, Is.EqualTo(1));
        }

        [Test]
        public async Task ReadWithShortRemainderTrimsBufferAsync()
        {
            FileObjectState state = CreateFileState("data.txt", "abc");

            uint fileHandle = 0;
            OpenMethodStateResult openResult = await state.Open!.OnCall!(
                new NodeCallbackContext(m_context), state.Open, state.NodeId, 0x1).ConfigureAwait(false);
            fileHandle = openResult.FileHandle;

            ByteString data = default;
            ReadMethodStateResult readResult2 = await state.Read!.OnCall!(
                new NodeCallbackContext(m_context),
                state.Read, state.NodeId, fileHandle, 100).ConfigureAwait(false);
            ServiceResult readResult = readResult2.ServiceResult;
            data = readResult2.Data;

            Assert.That(ServiceResult.IsGood(readResult), Is.True);
            Assert.That(data.Length, Is.EqualTo(3));
        }

        [Test]
        public async Task ReadWithNegativeLengthReturnsBadInvalidArgumentAsync()
        {
            FileObjectState state = CreateFileState("data.txt", "hello");

            uint fileHandle = 0;
            OpenMethodStateResult openResult = await state.Open!.OnCall!(
                new NodeCallbackContext(m_context), state.Open, state.NodeId, 0x1).ConfigureAwait(false);
            fileHandle = openResult.FileHandle;

            ByteString data = default;
            ReadMethodStateResult readResult = await state.Read!.OnCall!(
                new NodeCallbackContext(m_context),
                state.Read, state.NodeId, fileHandle, -1).ConfigureAwait(false);
            ServiceResult result = readResult.ServiceResult;
            data = readResult.Data;

            Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidArgument));
        }

        [Test]
        public async Task ReadWithUnknownHandleReturnsBadInvalidArgumentAsync()
        {
            FileObjectState state = CreateFileState("data.txt", "hello");

            ByteString data = default;
            ReadMethodStateResult readResult = await state.Read!.OnCall!(
                new NodeCallbackContext(m_context),
                state.Read, state.NodeId, 999u, 4).ConfigureAwait(false);
            ServiceResult result = readResult.ServiceResult;
            data = readResult.Data;

            Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidArgument));
        }

        [Test]
        public async Task OpenForWriteThenWritePersistsData()
        {
            FileObjectState state = CreateFileState("out.txt");

            uint fileHandle = 0;
            OpenMethodStateResult openResult2 = await state.Open!.OnCall!(
                new NodeCallbackContext(m_context),
                state.Open, state.NodeId, 0x2).ConfigureAwait(false);
            ServiceResult openResult = openResult2.ServiceResult;
            fileHandle = openResult2.FileHandle;
            Assert.That(ServiceResult.IsGood(openResult), Is.True);

            var payload = ByteString.From(Encoding.UTF8.GetBytes("written"));
            WriteMethodStateResult writeResult2 = await state.Write!.OnCall!(
                new NodeCallbackContext(m_context),
                state.Write, state.NodeId, fileHandle, payload).ConfigureAwait(false);
            ServiceResult writeResult = writeResult2.ServiceResult;
            Assert.That(ServiceResult.IsGood(writeResult), Is.True);

            CloseMethodStateResult closeResult = await state.Close!.OnCall!(
                new NodeCallbackContext(m_context),
                state.Close, state.NodeId, fileHandle).ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(closeResult.ServiceResult), Is.True);

            Assert.That(File.ReadAllText(Path.Combine(m_root, "out.txt")), Is.EqualTo("written"));
        }

        [Test]
        public async Task WriteWithUnknownHandleReturnsBadInvalidArgumentAsync()
        {
            FileObjectState state = CreateFileState("out.txt");

            var payload = ByteString.From(new byte[] { 1, 2, 3 });
            WriteMethodStateResult writeResult = await state.Write!.OnCall!(
                new NodeCallbackContext(m_context),
                state.Write, state.NodeId, 999u, payload).ConfigureAwait(false);
            ServiceResult result = writeResult.ServiceResult;

            Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidArgument));
        }

        [Test]
        public async Task SetPositionAndGetPositionRoundTripAsync()
        {
            FileObjectState state = CreateFileState("data.txt", "0123456789");

            uint fileHandle = 0;
            OpenMethodStateResult openResult = await state.Open!.OnCall!(
                new NodeCallbackContext(m_context), state.Open, state.NodeId, 0x1).ConfigureAwait(false);
            fileHandle = openResult.FileHandle;

            SetPositionMethodStateResult setPositionResult = await state.SetPosition!.OnCall!(
                new NodeCallbackContext(m_context),
                state.SetPosition, state.NodeId, fileHandle, 3u).ConfigureAwait(false);
            ServiceResult setResult = setPositionResult.ServiceResult;
            Assert.That(ServiceResult.IsGood(setResult), Is.True);

            ulong position = 0;
            GetPositionMethodStateResult getPositionResult = await state.GetPosition!.OnCall!(
                new NodeCallbackContext(m_context),
                state.GetPosition, state.NodeId, fileHandle).ConfigureAwait(false);
            ServiceResult getResult = getPositionResult.ServiceResult;
            position = getPositionResult.Position;
            Assert.That(ServiceResult.IsGood(getResult), Is.True);
            Assert.That(position, Is.EqualTo(3u));
        }

        [Test]
        public async Task SetPositionWithUnknownHandleReturnsBadInvalidArgumentAsync()
        {
            FileObjectState state = CreateFileState("data.txt", "hello");

            SetPositionMethodStateResult setPositionResult = await state.SetPosition!.OnCall!(
                new NodeCallbackContext(m_context),
                state.SetPosition, state.NodeId, 999u, 1u).ConfigureAwait(false);
            ServiceResult result = setPositionResult.ServiceResult;

            Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidArgument));
        }

        [Test]
        public async Task GetPositionWithUnknownHandleReturnsBadInvalidArgumentAsync()
        {
            FileObjectState state = CreateFileState("data.txt", "hello");

            ulong position = 0;
            GetPositionMethodStateResult getPositionResult = await state.GetPosition!.OnCall!(
                new NodeCallbackContext(m_context),
                state.GetPosition, state.NodeId, 999u).ConfigureAwait(false);
            ServiceResult result = getPositionResult.ServiceResult;
            position = getPositionResult.Position;

            Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidArgument));
        }

        [Test]
        public async Task CloseWithInvalidHandleReturnsBadInvalidArgumentAsync()
        {
            FileObjectState state = CreateFileState("data.txt", "hello");

            CloseMethodStateResult closeResult = await state.Close!.OnCall!(
                new NodeCallbackContext(m_context),
                state.Close, state.NodeId, 999u).ConfigureAwait(false);
            ServiceResult result = closeResult.ServiceResult;

            Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidArgument));
        }

        [Test]
        public async Task SizePropertyReadReturnsFileLengthAsync()
        {
            FileObjectState state = CreateFileState("data.txt", "hello");

            Variant value = await ReadPropertyAsync(state.Size!).ConfigureAwait(false);

            Assert.That(value.TryGetValue(out ulong size), Is.True);
            Assert.That(size, Is.EqualTo(5u));
        }

        [Test]
        public async Task WritablePropertyReadReturnsTrueForWritableProviderAsync()
        {
            FileObjectState state = CreateFileState("data.txt", "hello");

            Variant value = await ReadPropertyAsync(state.Writable!).ConfigureAwait(false);

            Assert.That(value.TryGetValue(out bool writable), Is.True);
            Assert.That(writable, Is.True);
        }

        [Test]
        public async Task MimeTypePropertyReadReturnsValueAsync()
        {
            FileObjectState state = CreateFileState("data.txt", "hello");

            (ServiceResult result, DataValue value) = await state.MimeType!.ReadAttributeAsync(
                m_context, Attributes.Value, NumericRange.Null, QualifiedName.Null, default).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Uncertain));
            Assert.That(value.StatusCode, Is.EqualTo(StatusCodes.Uncertain));
            Assert.That(value.WrappedValue.TryGetValue(out string mimeType), Is.True);
            Assert.That(mimeType, Is.EqualTo("text/plain"));
        }

        [Test]
        public async Task LastModifiedTimePropertyReadReturnsValueAsync()
        {
            FileObjectState state = CreateFileState("data.txt", "hello");

            Variant value = await ReadPropertyAsync(state.LastModifiedTime!).ConfigureAwait(false);

            Assert.That(value.TryGetValue(out DateTimeUtc modified), Is.True);
            Assert.That(modified, Is.Not.Default);
        }

        [Test]
        public async Task OpenCountPropertyReadReturnsZeroWhenNotOpenAsync()
        {
            FileObjectState state = CreateFileState("data.txt", "hello");

            Variant value = await ReadPropertyAsync(state.OpenCount!).ConfigureAwait(false);

            Assert.That(value.TryGetValue(out ushort count), Is.True);
            Assert.That(count, Is.Zero);
        }

        [Test]
        public async Task OpenWithUnavailableManagerReturnsBadInvalidStateAsync()
        {
            FileObjectState state = CreateFileState("data.txt", "hello");
            var orphanContext = new SystemContext(m_telemetry) { SystemHandle = null };

            uint fileHandle = 0;
            OpenMethodStateResult openResult = await state.Open!.OnCall!(
                new NodeCallbackContext(orphanContext),
                state.Open, state.NodeId, 0x1).ConfigureAwait(false);
            ServiceResult result = openResult.ServiceResult;
            fileHandle = openResult.FileHandle;

            Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidState));
        }

        [Test]
        public void PopulateBrowserAddsParentReferenceForNestedFile()
        {
            FileObjectState state = CreateFileState("folder/data.txt", "hello");

            using INodeBrowser browser = state.CreateBrowser(
                m_context, null, ReferenceTypeIds.HasComponent, true,
                BrowseDirection.Inverse, state.BrowseName, null, false);

            bool foundParent = false;
            for (IReference? reference = browser.Next(); reference != null; reference = browser.Next())
            {
                if (reference.ReferenceTypeId == ReferenceTypeIds.HasComponent && reference.IsInverse)
                {
                    foundParent = true;
                }
            }

            Assert.That(foundParent, Is.True);
        }

        private async ValueTask<Variant> ReadPropertyAsync(BaseVariableState variable)
        {
            (ServiceResult result, DataValue value) = await variable.ReadAttributeAsync(
                m_context, Attributes.Value, NumericRange.Null, QualifiedName.Null, default).ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(result), Is.True);
            return value.WrappedValue;
        }
    }
}
