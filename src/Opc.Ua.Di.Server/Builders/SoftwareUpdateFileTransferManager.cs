// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Di.Server.SoftwareUpdate;
using Opc.Ua.Server;

namespace Opc.Ua.Di.Server.Builders
{
    /// <summary>
    /// Implements the OPC 10000-5 §11.4 <c>TemporaryFileTransferType</c>
    /// server protocol for the DI software-update facet's
    /// <c>PackageLoadingType.FileTransfer</c> slot.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The flow per spec:
    /// </para>
    /// <list type="number">
    ///   <item><description>
    ///     Client calls <c>GenerateFileForWrite(generateOptions)</c>.
    ///     The server allocates a fresh handle, creates a transient
    ///     <see cref="FileState"/> child of the FileTransfer object
    ///     backed by an in-memory buffer, registers it with the node
    ///     manager, and returns its NodeId + handle.
    ///   </description></item>
    ///   <item><description>
    ///     Client opens the returned FileState in
    ///     <c>Write|EraseExisting</c> mode, streams chunks via the
    ///     standard <c>Write</c> method, and closes it.
    ///   </description></item>
    ///   <item><description>
    ///     Client calls <c>CloseAndCommit(handle)</c>. The server
    ///     resolves the buffered bytes, constructs a
    ///     <see cref="SoftwarePackage"/>, hands the payload to
    ///     <see cref="ISoftwarePackageStore.AddAsync"/>, and removes
    ///     the transient FileState from the address space.
    ///   </description></item>
    /// </list>
    /// <para>
    /// Each handle is owned by the session that allocated it; cross-
    /// session access is rejected with
    /// <see cref="StatusCodes.BadUserAccessDenied"/>. The per-instance
    /// handle count is capped at
    /// <see cref="MaxConcurrentHandles"/> to bound memory usage.
    /// </para>
    /// </remarks>
    internal sealed class SoftwareUpdateFileTransferManager : IDisposable
    {
        /// <summary>
        /// Maximum concurrent upload handles per FileTransfer instance.
        /// </summary>
        internal const int MaxConcurrentHandles = 8;

        /// <summary>
        /// Maximum buffered upload size in bytes (64 MiB).
        /// </summary>
        internal const long MaxUploadSizeBytes = 64L * 1024 * 1024;

        /// <summary>
        /// OPC 10000-5 §11.3.3 — Open mode <c>Write|EraseExisting</c>.
        /// </summary>
        private const byte OpenModeWriteEraseExisting = 6;

        private readonly TemporaryFileTransferState m_fileTransfer;
        private readonly DiNodeManager m_manager;
        private readonly ISoftwarePackageStore m_packageStore;
        private readonly ILogger m_logger;
        private readonly Lock m_gate = new();
        private readonly Dictionary<uint, UploadSlot> m_slots = [];
        private uint m_nextHandle;
        private bool m_disposed;

        public SoftwareUpdateFileTransferManager(
            TemporaryFileTransferState fileTransfer,
            DiNodeManager manager,
            ISoftwarePackageStore packageStore,
            ILogger logger)
        {
            m_fileTransfer = fileTransfer ?? throw new ArgumentNullException(nameof(fileTransfer));
            m_manager = manager ?? throw new ArgumentNullException(nameof(manager));
            m_packageStore = packageStore ?? throw new ArgumentNullException(nameof(packageStore));
            m_logger = logger ?? throw new ArgumentNullException(nameof(logger));

            m_fileTransfer.GenerateFileForWrite?.OnCall = OnGenerateFileForWrite;
            m_fileTransfer.CloseAndCommit?.OnCall = OnCloseAndCommit;
        }

        public void Dispose()
        {
            lock (m_gate)
            {
                if (m_disposed)
                {
                    return;
                }
                m_disposed = true;
                foreach (UploadSlot slot in m_slots.Values)
                {
                    slot.Dispose();
                }
                m_slots.Clear();
            }
        }

        private ValueTask<GenerateFileForWriteMethodStateResult> OnGenerateFileForWrite(
            NodeCallbackContext callContext,
            GenerateFileForWriteMethodState method,
            NodeId objectId,
            Variant generateOptions)
        {
            _ = method;
            _ = objectId;
            ISystemContext context = callContext.SystemContext;

            if (IsRemoteSessionless(context))
            {
                return new ValueTask<GenerateFileForWriteMethodStateResult>(StatusCodes.BadSessionIdInvalid);
            }
            NodeId? sessionId = SessionIdOf(context);
            UploadSlot slot;
            uint fileHandle;
            NodeId fileNodeId;

            lock (m_gate)
            {
                if (m_disposed)
                {
                    return new ValueTask<GenerateFileForWriteMethodStateResult>(StatusCodes.BadInvalidState);
                }
                if (m_slots.Count >= MaxConcurrentHandles)
                {
                    return new ValueTask<GenerateFileForWriteMethodStateResult>(ServiceResult.Create(
                        StatusCodes.BadTooManyOperations,
                        "Concurrent upload handle limit reached."));
                }

                fileHandle = ++m_nextHandle;
                slot = new UploadSlot(
                    fileHandle,
                    sessionId,
                    generateOptions,
                    m_logger);

                try
                {
                    slot.AttachFileState(
                        m_manager,
                        m_fileTransfer,
                        OpenSlot,
                        WriteSlot,
                        ReadSlot,
                        CloseSlot,
                        GetPositionSlot,
                        SetPositionSlot);
                }
                catch (Exception ex)
                {
                    m_logger.FailedToCreateTransientFileState(ex, fileHandle);
                    slot.Dispose();
                    return new ValueTask<GenerateFileForWriteMethodStateResult>(ServiceResult.Create(
                        ex,
                        StatusCodes.BadInternalError,
                        "Failed to create transient upload FileState."));
                }

                m_slots[fileHandle] = slot;
                fileNodeId = slot.FileNodeId;
            }

            return new ValueTask<GenerateFileForWriteMethodStateResult>(
                new GenerateFileForWriteMethodStateResult { FileNodeId = fileNodeId, FileHandle = fileHandle });
        }

        private async ValueTask<CloseAndCommitMethodStateResult> OnCloseAndCommit(
            NodeCallbackContext callContext,
            CloseAndCommitMethodState method,
            NodeId objectId,
            uint fileHandle)
        {
            _ = method;
            _ = objectId;
            ISystemContext context = callContext.SystemContext;

            UploadSlot slot;
            byte[] payload;

            lock (m_gate)
            {
                if (m_disposed)
                {
                    return StatusCodes.BadInvalidState;
                }
                if (!TryGetOwnedSlotLocked(context, fileHandle, null, out slot, out ServiceResult err))
                {
                    return err;
                }
                payload = slot.SnapshotPayload();
                m_slots.Remove(fileHandle);
            }

            try
            {
                SoftwarePackage metadata = BuildPackageMetadata(slot, payload);
                using var payloadStream = new MemoryStream(payload, writable: false);
                _ = await m_packageStore.AddAsync(metadata, payloadStream, CancellationToken.None)
                    .ConfigureAwait(false);
                m_logger.CommittedUploadHandle(fileHandle, payload.Length, metadata.Id);
            }
            catch (Exception ex)
            {
                m_logger.FailedToCommitUploadHandle(ex, fileHandle);
                slot.Dispose();
                return ServiceResult.Create(
                    ex,
                    StatusCodes.BadUserAccessDenied,
                    "Failed to persist the uploaded package.");
            }
            finally
            {
                slot.DetachFromAddressSpace(m_manager);
                slot.Dispose();
            }

            return new CloseAndCommitMethodStateResult { CompletionStateMachine = NodeId.Null };
        }

        private ValueTask<OpenMethodStateResult> OpenSlot(
            NodeCallbackContext callContext,
            OpenMethodState method,
            NodeId objectId,
            byte mode)
        {
            return new ValueTask<OpenMethodStateResult>(Open(callContext.SystemContext, method, mode));
        }

        private OpenMethodStateResult Open(ISystemContext context, MethodState method, byte mode)
        {

            if (IsRemoteSessionless(context))
            {
                return StatusCodes.BadSessionIdInvalid;
            }
            if (mode != OpenModeWriteEraseExisting)
            {
                return ServiceResult.Create(
                    StatusCodes.BadNotSupported,
                    "Transient upload files only support Write|EraseExisting (mode 6).");
            }
            lock (m_gate)
            {
                UploadSlot? slot = FindSlotByFileObject(method.Parent);
                if (slot is null)
                {
                    return StatusCodes.BadNotFound;
                }
                NodeId? sessionId = SessionIdOf(context);
                if (slot.OwnerSessionId != sessionId)
                {
                    return ServiceResult.Create(
                        StatusCodes.BadUserAccessDenied,
                        "File handle is owned by another session.");
                }
                if (slot.IsOpen)
                {
                    return ServiceResult.Create(
                        StatusCodes.BadInvalidState,
                        "Transient upload file is already open.");
                }
                slot.OpenForWrite();
                return new OpenMethodStateResult { FileHandle = slot.Handle };
            }
        }

        private ValueTask<WriteMethodStateResult> WriteSlot(
            NodeCallbackContext callContext,
            WriteMethodState method,
            NodeId objectId,
            uint fileHandle,
            ByteString data)
        {
            return new ValueTask<WriteMethodStateResult>(Write(callContext.SystemContext, method, objectId, fileHandle, data));
        }

        private ServiceResult Write(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            uint fileHandle,
            ByteString data)
        {
            _ = method;
            _ = objectId;
            lock (m_gate)
            {
                if (!TryGetOwnedSlotLocked(
                    context, fileHandle, method.Parent, out UploadSlot slot, out ServiceResult err))
                {
                    return err;
                }
                if (!slot.IsOpen)
                {
                    return ServiceResult.Create(
                        StatusCodes.BadInvalidState,
                        "Transient upload file is not open.");
                }
                if (data.IsNull || data.Span.Length == 0)
                {
                    return ServiceResult.Good;
                }
                if (slot.BufferedBytes + data.Span.Length > MaxUploadSizeBytes)
                {
                    return ServiceResult.Create(
                        StatusCodes.BadOutOfMemory,
                        "Upload payload exceeds the configured maximum size.");
                }
                slot.AppendWrite(data.Span);
            }
            return ServiceResult.Good;
        }

        private ValueTask<ReadMethodStateResult> ReadSlot(
            NodeCallbackContext callContext,
            ReadMethodState method,
            NodeId objectId,
            uint fileHandle,
            int length)
        {
            return new ValueTask<ReadMethodStateResult>(Read(callContext.SystemContext, method, objectId, fileHandle, length));
        }

        private ServiceResult Read(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            uint fileHandle,
            int length)
        {
            _ = objectId;
            _ = length;
            lock (m_gate)
            {
                if (!TryGetOwnedSlotLocked(context, fileHandle, method.Parent, out _, out ServiceResult error))
                {
                    return error;
                }
            }
            return ServiceResult.Create(
                StatusCodes.BadNotSupported,
                "Transient upload files are write-only.");
        }

        private ValueTask<CloseMethodStateResult> CloseSlot(
            NodeCallbackContext callContext,
            CloseMethodState method,
            NodeId objectId,
            uint fileHandle)
        {
            return new ValueTask<CloseMethodStateResult>(Close(callContext.SystemContext, method, objectId, fileHandle));
        }

        private ServiceResult Close(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            uint fileHandle)
        {
            _ = method;
            _ = objectId;
            lock (m_gate)
            {
                if (!TryGetOwnedSlotLocked(
                    context, fileHandle, method.Parent, out UploadSlot slot, out ServiceResult err))
                {
                    return err;
                }
                if (!slot.IsOpen)
                {
                    return ServiceResult.Create(
                        StatusCodes.BadInvalidState,
                        "Transient upload file is already closed.");
                }
                slot.Close();
            }
            return ServiceResult.Good;
        }

        private ValueTask<GetPositionMethodStateResult> GetPositionSlot(
            NodeCallbackContext callContext,
            GetPositionMethodState method,
            NodeId objectId,
            uint fileHandle)
        {
            _ = objectId;
            lock (m_gate)
            {
                if (!TryGetOwnedSlotLocked(
                    callContext.SystemContext, fileHandle, method.Parent, out UploadSlot slot, out ServiceResult err))
                {
                    return new ValueTask<GetPositionMethodStateResult>(err);
                }
                return new ValueTask<GetPositionMethodStateResult>(
                    new GetPositionMethodStateResult { Position = (ulong)slot.BufferedBytes });
            }
        }

        private ValueTask<SetPositionMethodStateResult> SetPositionSlot(
            NodeCallbackContext callContext,
            SetPositionMethodState method,
            NodeId objectId,
            uint fileHandle,
            ulong position)
        {
            return new ValueTask<SetPositionMethodStateResult>(
                SetPosition(callContext.SystemContext, method, objectId, fileHandle, position));
        }

        private ServiceResult SetPosition(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            uint fileHandle,
            ulong position)
        {
            _ = method;
            _ = objectId;
            lock (m_gate)
            {
                if (!TryGetOwnedSlotLocked(
                    context, fileHandle, method.Parent, out UploadSlot slot, out ServiceResult err))
                {
                    return err;
                }
                if (position > (ulong)slot.BufferedBytes)
                {
                    return ServiceResult.Create(
                        StatusCodes.BadInvalidArgument,
                        "Requested position exceeds file length.");
                }
                slot.Seek((long)position);
            }
            return ServiceResult.Good;
        }

        private static NodeId? SessionIdOf(ISystemContext context)
        {
            return context is ISessionSystemContext { SessionId: { IsNull: false } sessionId }
                ? sessionId
                : null;
        }

        private static bool IsRemoteSessionless(ISystemContext context)
        {
            return context is not SystemContext { OperationContext: null } &&
                context is not ServerSystemContext { OperationContext: null } &&
                SessionIdOf(context) == null;
        }

        private bool TryGetOwnedSlotLocked(
            ISystemContext context,
            uint fileHandle,
            NodeState? receiver,
            out UploadSlot slot,
            out ServiceResult error)
        {
            if (IsRemoteSessionless(context))
            {
                slot = null!;
                error = StatusCodes.BadSessionIdInvalid;
                return false;
            }
            if (!m_slots.TryGetValue(fileHandle, out UploadSlot? located))
            {
                slot = null!;
                error = ServiceResult.Create(
                    StatusCodes.BadInvalidArgument,
                    "Unknown file handle.");
                return false;
            }
            NodeId? expected = SessionIdOf(context);
            if (located.OwnerSessionId != expected ||
                (receiver != null && !ReferenceEquals(located.FileObject, receiver)))
            {
                slot = null!;
                error = ServiceResult.Create(
                    StatusCodes.BadUserAccessDenied,
                    "File handle is owned by another session.");
                return false;
            }
            slot = located;
            error = ServiceResult.Good;
            return true;
        }

        private UploadSlot? FindSlotByFileObject(NodeState? parent)
        {
            if (parent is null)
            {
                return null;
            }
            foreach (UploadSlot slot in m_slots.Values)
            {
                if (ReferenceEquals(slot.FileObject, parent))
                {
                    return slot;
                }
            }
            return null;
        }

        private static SoftwarePackage BuildPackageMetadata(
            UploadSlot slot,
            byte[] payload)
        {
            string suggestedId = slot.ExtractSuggestedId();
            return new SoftwarePackage(
                Id: string.IsNullOrEmpty(suggestedId)
                    ? $"upload-{slot.Handle}-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}"
                    : suggestedId,
                Version: string.Empty,
                Vendor: string.Empty,
                Description: "Uploaded via FileTransfer",
                SizeBytes: payload.LongLength,
                CreatedAt: DateTimeOffset.UtcNow,
                Hash: CoreUtils.ToHexString(SHA256.HashData(payload)));
        }

        private sealed class UploadSlot : IDisposable
        {
            private readonly Variant m_generateOptions;
            private readonly ILogger m_logger;
            private readonly MemoryStream m_buffer = new();
            private bool m_disposed;

            public UploadSlot(
                uint handle,
                NodeId? ownerSessionId,
                Variant generateOptions,
                ILogger logger)
            {
                Handle = handle;
                OwnerSessionId = ownerSessionId;
                m_generateOptions = generateOptions;
                m_logger = logger;
            }

            public uint Handle { get; }

            public NodeId? OwnerSessionId { get; }

            public FileState? FileObject { get; private set; }

            public NodeId FileNodeId =>
                FileObject?.NodeId ?? NodeId.Null;

            public bool IsOpen { get; private set; }

            public long BufferedBytes => m_buffer.Length;

            public void AttachFileState(
                DiNodeManager manager,
                TemporaryFileTransferState parent,
                OpenMethodStateMethodCallHandler openHandler,
                WriteMethodStateMethodCallHandler writeHandler,
                ReadMethodStateMethodCallHandler readHandler,
                CloseMethodStateMethodCallHandler closeHandler,
                GetPositionMethodStateMethodCallHandler getPositionHandler,
                SetPositionMethodStateMethodCallHandler setPositionHandler)
            {
                ServerSystemContext ctx = manager.SystemContext;
                var browseName = new QualifiedName(
                    $"UploadFile_{Handle}",
                    manager.DiNamespaceIndex);

                FileState file = ctx.CreateInstanceOfFileType(parent, browseName);
                file.SymbolicName = browseName.Name ?? string.Empty;
                file.BrowseName = browseName;
                file.DisplayName = new LocalizedText(browseName.Name);
                file.NodeId = ctx.NodeIdFactory.New(ctx, file);
                file.ReferenceTypeId = Types.ReferenceTypeIds.HasComponent;
                file.ModellingRuleId = NodeId.Null;

                file.Writable?.Value = true;
                file.UserWritable?.Value = true;
                file.Size?.Value = 0;
                file.OpenCount?.Value = 0;
                file.MimeType?.Value = "application/octet-stream";
                file.Open?.OnCall = openHandler;
                file.Write?.OnCall = writeHandler;
                file.Read?.OnCall = readHandler;
                file.Close?.OnCall = closeHandler;
                file.GetPosition?.OnCall = getPositionHandler;
                file.SetPosition?.OnCall = setPositionHandler;
                parent.AddChild(file);
                manager.AddressSpace.AddNodeAsync(
                    file, new AddNodeOptions { EmitModelChange = false }, CancellationToken.None)
                    .AsTask()
                    .GetAwaiter()
                    .GetResult();

                FileObject = file;
            }

            public void DetachFromAddressSpace(DiNodeManager manager)
            {
                FileState? file = FileObject;
                if (file is null)
                {
                    return;
                }
                try
                {
                    manager.AddressSpace.RemoveNodeAsync(file.NodeId)
                        .AsTask()
                        .GetAwaiter()
                        .GetResult();
                }
                catch (Exception ex)
                {
                    m_logger.FailedToDeleteTransientUploadFileState(ex, file.NodeId);
                }
                FileObject = null;
            }

            public void OpenForWrite()
            {
                m_buffer.Position = 0;
                m_buffer.SetLength(0);
                IsOpen = true;
                if (FileObject?.OpenCount != null)
                {
                    FileObject.OpenCount.Value = 1;
                }
            }

            public void AppendWrite(ReadOnlySpan<byte> chunk)
            {
                byte[] copy = chunk.ToArray();
                m_buffer.Write(copy, 0, copy.Length);
                if (FileObject?.Size != null)
                {
                    FileObject.Size.Value = (ulong)m_buffer.Length;
                }
            }

            public void Seek(long position)
            {
                m_buffer.Position = position;
            }

            public void Close()
            {
                IsOpen = false;
                if (FileObject?.OpenCount != null)
                {
                    FileObject.OpenCount.Value = 0;
                }
            }

            public byte[] SnapshotPayload()
            {
                return m_buffer.ToArray();
            }

            public string ExtractSuggestedId()
            {
                // The OPC 10000-100 spec lets vendors pass a vendor-defined
                // generateOptions structure; we don't parse it for v1, but
                // expose a string passthrough so a calling application can
                // bake their package id directly into the request.
                if (m_generateOptions.TryGetValue(out string s) && !string.IsNullOrEmpty(s))
                {
                    return s;
                }
                return string.Empty;
            }

            public void Dispose()
            {
                if (m_disposed)
                {
                    return;
                }
                m_disposed = true;
                IsOpen = false;
                m_buffer.Dispose();
            }
        }
    }

    internal static partial class SoftwareUpdateFileTransferManagerLog
    {
        [LoggerMessage(
            EventId = DiServerEventIds.SoftwareUpdateFileTransferManager + 0,
            Level = LogLevel.Error,
            Message = "Failed to create transient FileState for upload handle {Handle}.")]
        public static partial void FailedToCreateTransientFileState(this ILogger logger, Exception ex, uint handle);

        [LoggerMessage(
            EventId = DiServerEventIds.SoftwareUpdateFileTransferManager + 1,
            Level = LogLevel.Information,
            Message = "Committed upload handle {Handle} ({Bytes} bytes) as package {PackageId}.")]
        public static partial void CommittedUploadHandle(
            this ILogger logger,
            uint handle,
            int bytes,
            string packageId);

        [LoggerMessage(
            EventId = DiServerEventIds.SoftwareUpdateFileTransferManager + 2,
            Level = LogLevel.Error,
            Message = "Failed to commit upload handle {Handle} to the package store.")]
        public static partial void FailedToCommitUploadHandle(this ILogger logger, Exception ex, uint handle);

        [LoggerMessage(
            EventId = DiServerEventIds.SoftwareUpdateFileTransferManager + 3,
            Level = LogLevel.Debug,
            Message = "Failed to delete transient upload FileState {NodeId}; will rely on dispose to release " +
                "the buffer.")]
        public static partial void FailedToDeleteTransientUploadFileState(
            this ILogger logger,
            Exception ex,
            NodeId nodeId);
    }
}
