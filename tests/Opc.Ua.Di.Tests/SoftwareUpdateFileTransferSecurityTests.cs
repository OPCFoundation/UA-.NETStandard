// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Di.Server;
using Opc.Ua.Di.Server.Builders;
using Opc.Ua.Di.Server.SoftwareUpdate;
using Opc.Ua.Server;
using Opc.Ua.Server.Tests;
using Opc.Ua.Tests;

namespace Opc.Ua.Di.Tests
{
    /// <summary>
    /// Drives real upload handlers over an offline core model and a recording package store.
    /// </summary>
    [TestFixture]
    [Category("SecurityRegression")]
    public sealed class SoftwareUpdateFileTransferSecurityTests
    {
        /// <summary>
        /// Two authenticated no-session requests cannot allocate state or borrow a real owner's state.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task SecurityR17RemoteSessionlessUploadCannotAllocateOrBorrowHandlesAsync(bool explicitNull)
        {
            await using Harness harness = await Harness.CreateAsync().ConfigureAwait(false);
            ServerSystemContext owner = harness.Context("owner", true);
            foreach (string caller in new[] { "sessionless-A", "sessionless-B" })
            {
                ServerSystemContext remote = harness.Context(caller, false);
                if (explicitNull)
                {
                    remote.SessionId = NodeId.Null;
                }
                GenerateFileForWriteMethodStateResult denied = await harness.GenerateAsync(remote)
                    .ConfigureAwait(false);
                Assert.That(denied.ServiceResult.StatusCode,
                    Is.EqualTo((StatusCode)StatusCodes.BadSessionIdInvalid));
                Assert.That(denied.FileNodeId.IsNull, Is.True);
                Assert.That(denied.FileHandle, Is.Zero);
            }
            (FileState file, uint handle) = await harness.GenerateAndOpenAsync(owner).ConfigureAwait(false);
            Assert.That(handle, Is.EqualTo(1u), "Rejected allocation must not consume a slot or identifier.");
            Assert.That((await harness.WriteAsync(owner, file, handle, [1, 2, 3, 4]).ConfigureAwait(false)).StatusCode,
                Is.EqualTo((StatusCode)StatusCodes.Good));
            foreach (string caller in new[] { "sessionless-A", "sessionless-B" })
            {
                await AssertDeniedOperationsAsync(harness, harness.Context(caller, false), file, handle,
                    StatusCodes.BadSessionIdInvalid).ConfigureAwait(false);
            }
            Assert.That(await harness.PositionAsync(owner, file, handle).ConfigureAwait(false), Is.EqualTo(4UL));
            Assert.That(file.Size!.Value, Is.EqualTo(4UL));
            Assert.That(file.OpenCount!.Value, Is.EqualTo((ushort)1));
            Assert.That(harness.Store.Invocations, Is.Empty);
        }

        /// <summary>
        /// A genuine owner commits exactly its own bytes, metadata and digest and retires its transient node.
        /// </summary>
        [Test]
        public async Task SecurityR17RealSessionOwnerCommitsExactPackageAsync()
        {
            await using Harness harness = await Harness.CreateAsync().ConfigureAwait(false);
            ServerSystemContext owner = harness.Context("owner", true);
            (FileState file, uint handle) = await harness.GenerateAndOpenAsync(owner).ConfigureAwait(false);
            Assert.That((await harness.WriteAsync(owner, file, handle, [1, 2, 3, 4]).ConfigureAwait(false)).StatusCode,
                Is.EqualTo((StatusCode)StatusCodes.Good));
            await AssertDeniedOperationsAsync(harness, harness.Context("other", true), file, handle,
                StatusCodes.BadUserAccessDenied).ConfigureAwait(false);
            Assert.That(await harness.PositionAsync(owner, file, handle).ConfigureAwait(false), Is.EqualTo(4UL));
            Assert.That((await file.Close!.OnCall!(
                new NodeCallbackContext(owner), file.Close, file.NodeId, handle).ConfigureAwait(false)).ServiceResult.StatusCode,
                Is.EqualTo((StatusCode)StatusCodes.Good));
            CloseAndCommitMethodStateResult commit = await harness.Transfer.CloseAndCommit!.OnCall!(
                new NodeCallbackContext(owner), harness.Transfer.CloseAndCommit, harness.Transfer.NodeId, handle)
                .ConfigureAwait(false);
            ServiceResult committed = commit.ServiceResult;
            NodeId completion = commit.CompletionStateMachine;

            Assert.That(committed.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good));
            Assert.That(harness.Payload, Is.EqualTo(new byte[] { 1, 2, 3, 4 }));
            Assert.That(harness.Metadata!.Id, Is.EqualTo("package-A"));
            Assert.That(harness.Metadata.SizeBytes, Is.EqualTo(4L));
            Assert.That(harness.Metadata.Hash, Is.EqualTo(CoreUtils.ToHexString(SHA256.HashData([1, 2, 3, 4]))));
            Assert.That(harness.Store.Invocations, Has.Count.EqualTo(1));
            Assert.That(harness.Manager.Find(file.NodeId), Is.Null);
            Assert.That(completion.IsNull, Is.True);
        }

        /// <summary>
        /// Handle ownership is exact even for trusted direct calls, alternate receivers and closed handles.
        /// </summary>
        [Test]
        public async Task SecurityR17EveryUploadHandleOperationRequiresRecordedOwnerAsync()
        {
            await using Harness harness = await Harness.CreateAsync().ConfigureAwait(false);
            ServerSystemContext owner = harness.Context("owner", true);
            (FileState victim, uint victimHandle) = await harness.GenerateAndOpenAsync(owner).ConfigureAwait(false);
            (FileState neighbor, uint neighborHandle) = await harness.GenerateAndOpenAsync(owner).ConfigureAwait(false);
            Assert.That((await harness.WriteAsync(owner, victim, victimHandle, [1, 2]).ConfigureAwait(false)).StatusCode,
                Is.EqualTo((StatusCode)StatusCodes.Good));
            await AssertDeniedOperationsAsync(harness, owner, neighbor, victimHandle, StatusCodes.BadUserAccessDenied,
                checkCommit: false, checkOpen: false).ConfigureAwait(false);
            await AssertDeniedOperationsAsync(harness, harness.Manager.SystemContext, victim, victimHandle,
                StatusCodes.BadUserAccessDenied).ConfigureAwait(false);
            Assert.That(await harness.PositionAsync(owner, victim, victimHandle).ConfigureAwait(false), Is.EqualTo(2UL));
            Assert.That(await harness.PositionAsync(owner, neighbor, neighborHandle).ConfigureAwait(false), Is.Zero);
            Assert.That((await victim.Close!.OnCall!(
                new NodeCallbackContext(owner), victim.Close, victim.NodeId, victimHandle).ConfigureAwait(false)).ServiceResult.StatusCode,
                Is.EqualTo((StatusCode)StatusCodes.Good));
            Assert.That((await harness.WriteAsync(owner, victim, victimHandle, [9]).ConfigureAwait(false)).StatusCode,
                Is.EqualTo((StatusCode)StatusCodes.BadInvalidState));
            Assert.That((await harness.WriteAsync(owner, neighbor, uint.MaxValue, [9]).ConfigureAwait(false)).StatusCode,
                Is.EqualTo((StatusCode)StatusCodes.BadInvalidArgument));
            (FileState trusted, uint trustedHandle) = await harness.GenerateAndOpenAsync(harness.Manager.SystemContext).ConfigureAwait(false);
            Assert.That((await harness.WriteAsync(harness.Manager.SystemContext, trusted, trustedHandle, [7]).ConfigureAwait(false)).StatusCode,
                Is.EqualTo((StatusCode)StatusCodes.Good), "Explicit in-process invocation remains supported.");
            Assert.That(harness.Store.Invocations, Is.Empty);
        }

        /// <summary>
        /// Asserts all allocating and consuming delegates without permitting any mutation.
        /// </summary>
        private static async Task AssertDeniedOperationsAsync(
            Harness harness, ServerSystemContext caller, FileState file, uint handle, StatusCode expected,
            bool checkCommit = true, bool checkOpen = true)
        {
            if (checkOpen)
            {
                OpenMethodStateResult open = await file.Open!.OnCall!(
                    new NodeCallbackContext(caller), file.Open, file.NodeId, 6).ConfigureAwait(false);
                Assert.That(open.ServiceResult.StatusCode, Is.EqualTo((StatusCode)expected));
                Assert.That(open.FileHandle, Is.Zero);
            }
            Assert.That((await harness.WriteAsync(caller, file, handle, [9, 9]).ConfigureAwait(false)).StatusCode, Is.EqualTo((StatusCode)expected));
            var callContext = new NodeCallbackContext(caller);
            GetPositionMethodStateResult position = await file.GetPosition!.OnCall!(
                callContext, file.GetPosition, file.NodeId, handle).ConfigureAwait(false);
            Assert.That(position.ServiceResult.StatusCode, Is.EqualTo((StatusCode)expected));
            SetPositionMethodStateResult setPosition = await file.SetPosition!.OnCall!(
                callContext, file.SetPosition, file.NodeId, handle, 0).ConfigureAwait(false);
            Assert.That(setPosition.ServiceResult.StatusCode, Is.EqualTo((StatusCode)expected));
            ReadMethodStateResult read = await file.Read!.OnCall!(
                callContext, file.Read, file.NodeId, handle, 2).ConfigureAwait(false);
            Assert.That(read.ServiceResult.StatusCode, Is.EqualTo((StatusCode)expected));
            Assert.That(read.Data.IsNull, Is.True);
            CloseMethodStateResult close = await file.Close!.OnCall!(
                callContext, file.Close, file.NodeId, handle).ConfigureAwait(false);
            Assert.That(close.ServiceResult.StatusCode, Is.EqualTo((StatusCode)expected));
            if (checkCommit)
            {
                CloseAndCommitMethodStateResult commit = await harness.Transfer.CloseAndCommit!.OnCall!(
                    callContext, harness.Transfer.CloseAndCommit, harness.Transfer.NodeId, handle)
                    .ConfigureAwait(false);
                Assert.That(commit.ServiceResult.StatusCode, Is.EqualTo((StatusCode)expected));
                Assert.That(commit.CompletionStateMachine.IsNull, Is.True);
            }
        }

        /// <summary>
        /// Owns only offline node managers, real bound delegates and an external storage fake.
        /// </summary>
        private sealed class Harness : IAsyncDisposable
        {
            /// <summary>
            /// Creates an offline standard model and DI manager.
            /// </summary>
            private Harness()
            {
                ITelemetryContext telemetry = NUnitTelemetryContext.Create();
                m_queues = new MonitoredItemQueueFactory(telemetry);
                m_server = new Mock<IServerInternal>().WithServerDefaults();
                var namespaces = new NamespaceTable();
                var master = new Mock<IMasterNodeManager>();
                m_server.SetupGet(value => value.NamespaceUris).Returns(namespaces);
                m_server.SetupGet(value => value.ServerUris).Returns(new StringTable());
                m_server.SetupGet(value => value.TypeTree).Returns(new TypeTable(namespaces));
                m_server.SetupGet(value => value.Factory).Returns(EncodeableFactory.Create());
                m_server.SetupGet(value => value.Telemetry).Returns(telemetry);
                m_server.SetupGet(value => value.NodeManager).Returns(master.Object);
                m_server.SetupGet(value => value.SessionManager).Returns(Mock.Of<ISessionManager>());
                m_server.SetupGet(value => value.MonitoredItemQueueFactory).Returns(m_queues);
                m_server.SetupGet(value => value.DefaultSystemContext)
                    .Returns(new ServerSystemContext(m_server.Object));
                IServerDiagnostics diagnostics = Mock.Of<IServerDiagnostics>();
                IServerCapabilitiesRegistry capabilities = Mock.Of<IServerCapabilitiesRegistry>();
                master.SetupGet(value => value.ServerNodeManager)
                    .Returns(Mock.Of<IServerNodeManager>(value =>
                        value.Diagnostics == diagnostics && value.Capabilities == capabilities));
                m_server.SetupGet(value => value.Diagnostics).Returns(diagnostics);
                m_server.SetupGet(value => value.Capabilities).Returns(capabilities);
                m_server.SetupGet(value => value.NamespaceMetadata)
                    .Returns(Mock.Of<INamespaceMetadataService>());
                var configuration = new ApplicationConfiguration
                {
                    ApplicationUri = "urn:security:r17",
                    ServerConfiguration = new ServerConfiguration()
                };
                m_core = new StandardModelNodeManager(m_server.Object, configuration);
                Manager = new DiNodeManager(m_server.Object.AsNodeProviderContext(), configuration);
                Store = new Mock<ISoftwarePackageStore>(MockBehavior.Strict);
                Store.Setup(value => value.AddAsync(
                    It.IsAny<SoftwarePackage>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
                    .Returns(async (SoftwarePackage metadata, Stream payload, CancellationToken ct) =>
                    {
                        using var copy = new MemoryStream();
                        await payload.CopyToAsync(copy, 81920, ct).ConfigureAwait(false);
                        Payload = copy.ToArray();
                        Metadata = metadata;
                        return metadata;
                    });
            }

            /// <summary>
            /// Gets the real address-space owner.
            /// </summary>
            public DiNodeManager Manager { get; }

            /// <summary>
            /// Gets the recording store.
            /// </summary>
            public Mock<ISoftwarePackageStore> Store { get; }

            /// <summary>
            /// Gets the real transfer object's bound handlers.
            /// </summary>
            public TemporaryFileTransferState Transfer { get; private set; } = null!;

            /// <summary>
            /// Gets the exact payload received by storage.
            /// </summary>
            public byte[] Payload { get; private set; } = [];

            /// <summary>
            /// Gets the metadata received by storage.
            /// </summary>
            public SoftwarePackage? Metadata { get; private set; }

            /// <summary>
            /// Imports real standard and DI nodes without opening a listening endpoint.
            /// </summary>
            public static async ValueTask<Harness> CreateAsync()
            {
                var harness = new Harness();
                try
                {
                    foreach (NodeState node in new NodeStateCollection().AddOpcUa(harness.m_core.SystemContext))
                    {
                        await harness.m_core.AddressSpace.AddNodeAsync(node).ConfigureAwait(false);
                    }
                    await harness.Manager.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>())
                        .ConfigureAwait(false);
                    harness.Transfer = harness.Manager.SystemContext.CreateInstanceOfTemporaryFileTransferType(
                        null!, new QualifiedName("Transfer", harness.Manager.DiNamespaceIndex));
                    harness.Transfer.NodeId = new NodeId("R17Transfer", harness.Manager.DiNamespaceIndex);
                    // the transient files are added under the transfer object, which the
                    // address space editor requires to be a node of the manager.
                    await harness.Manager.AddressSpace.AddNodeAsync(harness.Transfer).ConfigureAwait(false);
                    harness.m_transfer = new SoftwareUpdateFileTransferManager(
                        harness.Transfer, harness.Manager, harness.Store.Object,
                        harness.m_server.Object.Telemetry.CreateLogger<SoftwareUpdateFileTransferSecurityTests>());
                    return harness;
                }
                catch
                {
                    await harness.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
            }

            /// <summary>
            /// Supplies distinct authenticated request identities and optional genuine protocol session ownership.
            /// </summary>
            public ServerSystemContext Context(string name, bool withSession)
            {
                var identity = new Mock<IUserIdentity>();
                identity.SetupGet(value => value.TokenType).Returns(UserTokenType.UserName);
                identity.SetupGet(value => value.DisplayName).Returns(name);
                var channel = new SecureChannelContext(name, new EndpointDescription
                {
                    SecurityMode = MessageSecurityMode.SignAndEncrypt,
                    SecurityPolicyUri = SecurityPolicies.Basic256Sha256
                }, RequestEncoding.Binary);
                OperationContext operation;
                if (withSession)
                {
                    var session = new Mock<ISession>();
                    session.SetupGet(value => value.Id).Returns(new NodeId(name, 1));
                    session.SetupGet(value => value.EffectiveIdentity).Returns(identity.Object);
                    session.SetupGet(value => value.PreferredLocales).Returns([]);
                    operation = new OperationContext(
                        new RequestHeader(), channel, RequestType.Call, RequestLifetime.None, session.Object);
                }
                else
                {
                    operation = new OperationContext(
                        new RequestHeader(), channel, RequestType.Call, RequestLifetime.None, identity.Object);
                }
                m_operations.Add(operation);
                return new ServerSystemContext(m_server.Object, operation);
            }

            /// <summary>
            /// Invokes the real allocation delegate.
            /// </summary>
            public async Task<GenerateFileForWriteMethodStateResult> GenerateAsync(ServerSystemContext context)
            {
                return await Transfer.GenerateFileForWrite!.OnCall!(
                    new NodeCallbackContext(context), Transfer.GenerateFileForWrite, Transfer.NodeId,
                    new Variant("package-A")).ConfigureAwait(false);
            }

            /// <summary>
            /// Allocates and opens a real transient file.
            /// </summary>
            public async Task<(FileState File, uint Handle)> GenerateAndOpenAsync(ServerSystemContext context)
            {
                GenerateFileForWriteMethodStateResult generated = await GenerateAsync(context).ConfigureAwait(false);
                Assert.That(generated.ServiceResult.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good));
                var file = (FileState)Manager.Find(generated.FileNodeId)!;
                OpenMethodStateResult opened = await file.Open!.OnCall!(
                    new NodeCallbackContext(context), file.Open, file.NodeId, 6).ConfigureAwait(false);
                Assert.That(opened.ServiceResult.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good));
                Assert.That(opened.FileHandle, Is.EqualTo(generated.FileHandle));
                return (file, generated.FileHandle);
            }

            /// <summary>
            /// Invokes the real write delegate.
            /// </summary>
            public async Task<ServiceResult> WriteAsync(
                ServerSystemContext context, FileState file, uint handle, byte[] bytes)
            {
                WriteMethodStateResult result = await file.Write!.OnCall!(
                    new NodeCallbackContext(context), file.Write, file.NodeId, handle, ByteString.From(bytes))
                    .ConfigureAwait(false);
                return result.ServiceResult;
            }

            /// <summary>
            /// Obtains the current cursor through the real delegate.
            /// </summary>
            public async Task<ulong> PositionAsync(ServerSystemContext context, FileState file, uint handle)
            {
                GetPositionMethodStateResult result = await file.GetPosition!.OnCall!(
                    new NodeCallbackContext(context), file.GetPosition, file.NodeId, handle).ConfigureAwait(false);
                Assert.That(result.ServiceResult.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good));
                return result.Position;
            }

            /// <inheritdoc/>
            public async ValueTask DisposeAsync()
            {
                m_transfer?.Dispose();
                foreach (OperationContext operation in m_operations)
                {
                    operation.Dispose();
                }
                await Manager.DisposeAsync().ConfigureAwait(false);
                await m_core.DisposeAsync().ConfigureAwait(false);
                m_queues.Dispose();
            }

            private readonly Mock<IServerInternal> m_server;
            private readonly StandardModelNodeManager m_core;
            private readonly MonitoredItemQueueFactory m_queues;
            private readonly List<OperationContext> m_operations = [];
            private SoftwareUpdateFileTransferManager? m_transfer;
        }

        /// <summary>
        /// Offline owner of the imported standard namespace 0 nodes, which registers their types in the type tree.
        /// </summary>
        private sealed class StandardModelNodeManager : AsyncCustomNodeManager
        {
            /// <summary>
            /// Creates a manager without namespace registrations of its own.
            /// </summary>
            public StandardModelNodeManager(IServerInternal server, ApplicationConfiguration configuration)
                : base(server.AsNodeProviderContext(), configuration, samplingPolicy: ValueSamplingPolicy.Always)
            {
            }
        }
    }
}
