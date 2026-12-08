// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Di.Server.Builders;
using Opc.Ua.Di.Server.SoftwareUpdate;

namespace Opc.Ua.Di.Tests
{
    /// <summary>
    /// Direct-invocation tests for the
    /// <c>PackageLoadingType.FileTransfer</c> wiring delivered in
    /// SU Phase 3. Exercises the OPC 10000-5 §11.4
    /// <c>GenerateFileForWrite</c> → file <c>Open</c> / <c>Write</c> /
    /// <c>Close</c> → <c>CloseAndCommit</c> flow against an in-proc
    /// fixture and asserts the uploaded payload lands in the
    /// <see cref="ISoftwarePackageStore"/>.
    /// </summary>
    [TestFixture]
    [Category("DI")]
    [Category("DeviceBuilder")]
    [Category("SoftwareUpdate")]
    [Category("FileTransfer")]
    public sealed class SoftwareUpdateFileTransferTests
    {
        private DiServerFixture m_fixture = null!;
        private MemoryPackageStore m_store = null!;

        [SetUp]
        public async Task SetUpAsync()
        {
            m_fixture = new DiServerFixture();
            await m_fixture.StartAsync().ConfigureAwait(false);
            m_store = new MemoryPackageStore();
        }

        [TearDown]
        public async Task TearDownAsync()
        {
            await m_fixture.DisposeAsync().ConfigureAwait(false);
        }

        [Test]
        public async Task WithSoftwareUpdateMaterialisesFileTransferUnderPackageLoading()
        {
            (NodeState _, PackageLoadingState loading, _) =
                await CreateDeviceAsync("FtMaterialise").ConfigureAwait(false);

            Assert.That(loading.FileTransfer, Is.Not.Null,
                "Package loading must materialise the FileTransfer slot.");
            Assert.That(loading.FileTransfer!.GenerateFileForWrite, Is.Not.Null);
            Assert.That(loading.FileTransfer.CloseAndCommit, Is.Not.Null);
            Assert.That(loading.FileTransfer.GenerateFileForWrite!.OnCall,
                Is.Not.Null,
                "GenerateFileForWrite must have an OnCall handler.");
            Assert.That(loading.FileTransfer.CloseAndCommit!.OnCall,
                Is.Not.Null,
                "CloseAndCommit must have an OnCall handler.");
        }

        [Test]
        public async Task GenerateFileForWriteReturnsValidNodeIdAndHandle()
        {
            (NodeState _, PackageLoadingState loading, _) =
                await CreateDeviceAsync("FtGenerate").ConfigureAwait(false);

            (NodeId fileNodeId, uint fileHandle) = await InvokeGenerateFileForWriteAsync(
                loading.FileTransfer!, Variant.Null).ConfigureAwait(false);

            Assert.That(fileNodeId.IsNull, Is.False);
            Assert.That(fileHandle, Is.GreaterThan(0u));
        }

        [Test]
        public async Task EndToEndUploadCommitsPayloadToPackageStore()
        {
            const string packageId = "acme-firmware-2.0";
            byte[] payload = MakeSequentialPayload(4096);

            (NodeState _, PackageLoadingState loading, _) =
                await CreateDeviceAsync("FtEndToEnd").ConfigureAwait(false);

            (NodeId fileNodeId, uint commitHandle) = await InvokeGenerateFileForWriteAsync(
                loading.FileTransfer!, new Variant(packageId)).ConfigureAwait(false);

            NodeState fileObject = ResolveNode(fileNodeId);
            uint openHandle = await InvokeOpenAsync(fileObject, mode: 6).ConfigureAwait(false);

            // Write in two equal chunks to exercise the append path.
            await InvokeWriteAsync(fileObject, openHandle, payload.AsSpan(0, 2048).ToArray()).ConfigureAwait(false);
            await InvokeWriteAsync(fileObject, openHandle, payload.AsSpan(2048).ToArray()).ConfigureAwait(false);

            await InvokeCloseAsync(fileObject, openHandle).ConfigureAwait(false);
            NodeId completion = await InvokeCloseAndCommitAsync(
                loading.FileTransfer!, commitHandle).ConfigureAwait(false);

            Assert.That(completion, Is.EqualTo(NodeId.Null),
                "CompletionStateMachine is not implemented in v1.");

            List<SoftwarePackage> packages = await m_store
                .ListAsync().ToListAsync().ConfigureAwait(false);
            Assert.That(packages, Has.Count.EqualTo(1));
            Assert.That(packages[0].Id, Is.EqualTo(packageId));
            Assert.That(packages[0].SizeBytes, Is.EqualTo(payload.LongLength));

            byte[] stored = await m_store
                .ReadAllAsync(packageId).ConfigureAwait(false);
            Assert.That(stored, Is.EqualTo(payload));
        }

        [Test]
        public async Task CloseAndCommitRemovesTransientFileFromAddressSpace()
        {
            (NodeState _, PackageLoadingState loading, _) =
                await CreateDeviceAsync("FtCleanup").ConfigureAwait(false);

            (NodeId fileNodeId, uint commitHandle) = await InvokeGenerateFileForWriteAsync(
                loading.FileTransfer!, Variant.Null).ConfigureAwait(false);

            NodeState fileObject = ResolveNode(fileNodeId);
            uint openHandle = await InvokeOpenAsync(fileObject, mode: 6).ConfigureAwait(false);
            await InvokeCloseAsync(fileObject, openHandle).ConfigureAwait(false);
            await InvokeCloseAndCommitAsync(loading.FileTransfer!, commitHandle).ConfigureAwait(false);

            // After commit, the transient FileState must be gone from
            // the manager's predefined-node table.
            Assert.That(TryFindPredefinedNode(fileNodeId), Is.Null,
                "Transient upload FileState must be detached after commit.");
        }

        [Test]
        public async Task GenerateFileForWriteRejectsTooManyConcurrentHandles()
        {
            (NodeState _, PackageLoadingState loading, _) =
                await CreateDeviceAsync("FtHandleLimit").ConfigureAwait(false);

            // Cap is 8; allocate 8 and assert the 9th fails.
            for (int i = 0; i < 8; i++)
            {
                await InvokeGenerateFileForWriteAsync(
                    loading.FileTransfer!, Variant.Null).ConfigureAwait(false);
            }

            ServiceResult result = await TryInvokeGenerateFileForWriteAsync(
                loading.FileTransfer!, Variant.Null).ConfigureAwait(false);
            Assert.That(result.StatusCode,
                Is.EqualTo(StatusCodes.BadTooManyOperations));
        }

        [Test]
        public async Task OpenRejectsUnsupportedModes()
        {
            (NodeState _, PackageLoadingState loading, _) =
                await CreateDeviceAsync("FtBadMode").ConfigureAwait(false);

            (NodeId fileNodeId, _) = await InvokeGenerateFileForWriteAsync(
                loading.FileTransfer!, Variant.Null).ConfigureAwait(false);
            NodeState fileObject = ResolveNode(fileNodeId);

            ServiceResult result = await TryInvokeOpenAsync(fileObject, mode: 1).ConfigureAwait(false); // Read
            Assert.That(result.StatusCode,
                Is.EqualTo(StatusCodes.BadNotSupported));
        }

        [Test]
        public async Task CloseAndCommitReturnsBadInvalidArgumentForUnknownHandle()
        {
            (NodeState _, PackageLoadingState loading, _) =
                await CreateDeviceAsync("FtBadHandle").ConfigureAwait(false);

            ServiceResult result = await TryInvokeCloseAndCommitAsync(
                loading.FileTransfer!, fileHandle: 99u).ConfigureAwait(false);
            Assert.That(result.StatusCode,
                Is.EqualTo(StatusCodes.BadInvalidArgument));
        }

        [Test]
        public async Task ReadOnTransientUploadFileReturnsBadNotSupported()
        {
            (NodeState _, PackageLoadingState loading, _) =
                await CreateDeviceAsync("FtReadOnly").ConfigureAwait(false);

            (NodeId fileNodeId, _) = await InvokeGenerateFileForWriteAsync(
                loading.FileTransfer!, Variant.Null).ConfigureAwait(false);
            NodeState fileObject = ResolveNode(fileNodeId);
            uint openHandle = await InvokeOpenAsync(fileObject, mode: 6).ConfigureAwait(false);

            ServiceResult result = await TryInvokeReadAsync(fileObject, openHandle, length: 16).ConfigureAwait(false);
            Assert.That(result.StatusCode,
                Is.EqualTo(StatusCodes.BadNotSupported));
        }

        // ------------------------------------------------------------------
        // setup helpers
        // ------------------------------------------------------------------

        private async Task<(NodeState Su, PackageLoadingState Loading, NodeState Device)>
            CreateDeviceAsync(string deviceName)
        {
            IDeviceBuilder<DeviceState> builder = await m_fixture.Manager
                .CreateDeviceAsync(new QualifiedName(
                    deviceName, m_fixture.Manager.DiNamespaceIndex))
                .ConfigureAwait(false);

            builder.WithSoftwareUpdate(m_store);

            ushort diNs = m_fixture.Manager.DiNamespaceIndex;
            ISystemContext ctx = m_fixture.Manager.SystemContext;
            NodeState su = builder.Device.FindChild(
                ctx, new QualifiedName("SoftwareUpdate", diNs))!;
            var loading = (PackageLoadingState)su.FindChild(
                ctx, new QualifiedName("Loading", diNs))!;
            return (su, loading, builder.Device);
        }

        // ------------------------------------------------------------------
        // method invocation helpers
        // ------------------------------------------------------------------

        private NodeCallbackContext CallContext => new(m_fixture.Manager.SystemContext);

        private async Task<(NodeId FileNodeId, uint Handle)> InvokeGenerateFileForWriteAsync(
            TemporaryFileTransferState fileTransfer, Variant generateOptions)
        {
            GenerateFileForWriteMethodStateResult result = await fileTransfer.GenerateFileForWrite!.OnCall!(
                CallContext,
                fileTransfer.GenerateFileForWrite,
                fileTransfer.NodeId,
                generateOptions).ConfigureAwait(false);
            Assert.That(result.ServiceResult, Is.EqualTo(ServiceResult.Good),
                $"GenerateFileForWrite returned {result.ServiceResult}.");
            return (result.FileNodeId, result.FileHandle);
        }

        private async Task<ServiceResult> TryInvokeGenerateFileForWriteAsync(
            TemporaryFileTransferState fileTransfer, Variant generateOptions)
        {
            GenerateFileForWriteMethodStateResult result = await fileTransfer.GenerateFileForWrite!.OnCall!(
                CallContext,
                fileTransfer.GenerateFileForWrite,
                fileTransfer.NodeId,
                generateOptions).ConfigureAwait(false);
            return result.ServiceResult;
        }

        private async Task<NodeId> InvokeCloseAndCommitAsync(
            TemporaryFileTransferState fileTransfer, uint commitHandle)
        {
            CloseAndCommitMethodStateResult result = await fileTransfer.CloseAndCommit!.OnCall!(
                CallContext,
                fileTransfer.CloseAndCommit,
                fileTransfer.NodeId,
                commitHandle).ConfigureAwait(false);
            Assert.That(result.ServiceResult, Is.EqualTo(ServiceResult.Good),
                $"CloseAndCommit returned {result.ServiceResult}.");
            return result.CompletionStateMachine;
        }

        private async Task<ServiceResult> TryInvokeCloseAndCommitAsync(
            TemporaryFileTransferState fileTransfer, uint fileHandle)
        {
            CloseAndCommitMethodStateResult result = await fileTransfer.CloseAndCommit!.OnCall!(
                CallContext,
                fileTransfer.CloseAndCommit,
                fileTransfer.NodeId,
                fileHandle).ConfigureAwait(false);
            return result.ServiceResult;
        }

        private async Task<uint> InvokeOpenAsync(NodeState fileObject, byte mode)
        {
            var file = (FileState)fileObject;
            OpenMethodStateResult result = await file.Open!.OnCall!(
                CallContext,
                file.Open,
                file.NodeId,
                mode).ConfigureAwait(false);
            Assert.That(result.ServiceResult, Is.EqualTo(ServiceResult.Good),
                $"Open returned {result.ServiceResult}.");
            return result.FileHandle;
        }

        private async Task<ServiceResult> TryInvokeOpenAsync(NodeState fileObject, byte mode)
        {
            var file = (FileState)fileObject;
            OpenMethodStateResult result = await file.Open!.OnCall!(
                CallContext,
                file.Open,
                file.NodeId,
                mode).ConfigureAwait(false);
            return result.ServiceResult;
        }

        private async Task InvokeWriteAsync(NodeState fileObject, uint fileHandle, byte[] data)
        {
            var file = (FileState)fileObject;
            WriteMethodStateResult result = await file.Write!.OnCall!(
                CallContext,
                file.Write,
                file.NodeId,
                fileHandle,
                ByteString.From(data)).ConfigureAwait(false);
            Assert.That(result.ServiceResult, Is.EqualTo(ServiceResult.Good),
                $"Write returned {result.ServiceResult}.");
        }

        private async Task<ServiceResult> TryInvokeReadAsync(
            NodeState fileObject, uint fileHandle, int length)
        {
            var file = (FileState)fileObject;
            ReadMethodStateResult result = await file.Read!.OnCall!(
                CallContext,
                file.Read,
                file.NodeId,
                fileHandle,
                length).ConfigureAwait(false);
            return result.ServiceResult;
        }

        private async Task InvokeCloseAsync(NodeState fileObject, uint fileHandle)
        {
            var file = (FileState)fileObject;
            CloseMethodStateResult result = await file.Close!.OnCall!(
                CallContext,
                file.Close,
                file.NodeId,
                fileHandle).ConfigureAwait(false);
            Assert.That(result.ServiceResult, Is.EqualTo(ServiceResult.Good),
                $"Close returned {result.ServiceResult}.");
        }

        // ------------------------------------------------------------------
        // node lookup helpers
        // ------------------------------------------------------------------

        private NodeState ResolveNode(NodeId nodeId)
        {
            NodeState? node = TryFindPredefinedNode(nodeId);
            Assert.That(node, Is.Not.Null,
                $"Expected node {nodeId} to be registered with the manager.");
            return node!;
        }

        private NodeState? TryFindPredefinedNode(NodeId nodeId)
        {
            return m_fixture.Manager.FindPredefinedNode<NodeState>(nodeId);
        }

        // ------------------------------------------------------------------
        // payload helpers
        // ------------------------------------------------------------------

        private static byte[] MakeSequentialPayload(int length)
        {
            byte[] bytes = new byte[length];
            for (int i = 0; i < bytes.Length; i++)
            {
                bytes[i] = (byte)(i & 0xFF);
            }
            return bytes;
        }
    }

    /// <summary>
    /// Test-only sugar around the <c>ISoftwarePackageStore</c> async
    /// surface so tests can read packages back as a byte buffer.
    /// </summary>
    internal static class PackageStoreTestExtensions
    {
        public static async Task<List<SoftwarePackage>> ToListAsync(
            this IAsyncEnumerable<SoftwarePackage> source)
        {
            var list = new List<SoftwarePackage>();
            await foreach (SoftwarePackage p in source.ConfigureAwait(false))
            {
                list.Add(p);
            }
            return list;
        }

        public static async Task<byte[]> ReadAllAsync(
            this ISoftwarePackageStore store, string packageId)
        {
            // 'using' (sync dispose) instead of 'await using' so the
            // assertion helper compiles on net48 where System.IO.Stream
            // does not implement IAsyncDisposable. The stream is in-
            // memory in tests so sync dispose is fine.
            using System.IO.Stream stream = await store
                .OpenReadAsync(packageId, CancellationToken.None)
                .ConfigureAwait(false);
            using var ms = new System.IO.MemoryStream();
            await stream.CopyToAsync(ms).ConfigureAwait(false);
            return ms.ToArray();
        }
    }
}
