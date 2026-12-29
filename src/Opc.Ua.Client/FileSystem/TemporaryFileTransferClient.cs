// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Client.FileSystem
{
    /// <summary>
    /// Client for the OPC UA <c>TemporaryFileTransferType</c>
    /// (Part 5 §C.5). Wraps the
    /// <see cref="TemporaryFileTransferTypeClient"/> proxy and exposes
    /// the read/commit lifecycles as <see cref="UaFileStream"/> /
    /// <see cref="UaTemporaryWriteFile"/> values.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The temporary-file-transfer pattern is intentionally separate
    /// from <see cref="FileSystemClient"/> because its lifecycle does
    /// not fit the <see cref="System.IO"/> abstraction: the server
    /// allocates a transient file, the client streams data through it,
    /// and a final commit (or rollback) signals the server to either
    /// publish or discard the result.
    /// </para>
    /// <para>
    /// <see cref="UaTemporaryWriteFile"/> owns the close lifecycle for
    /// the underlying handle: exactly one terminal call is made,
    /// either <see cref="UaTemporaryWriteFile.CommitAsync"/> (which
    /// invokes <c>CloseAndCommit</c>) or
    /// <see cref="UaTemporaryWriteFile.DisposeAsync"/> (which falls
    /// back to <c>Close</c>). The wrapped <see cref="Stream"/>
    /// itself does NOT close the server handle on disposal.
    /// </para>
    /// </remarks>
    public sealed partial class TemporaryFileTransferClient
    {
        /// <summary>
        /// Creates a new client rooted at the supplied
        /// <c>TemporaryFileTransferType</c> object.
        /// </summary>
        /// <param name="session">The OPC UA session.</param>
        /// <param name="temporaryFileTransferObjectId">NodeId of the
        /// <c>TemporaryFileTransferType</c> instance.</param>
        /// <param name="options">Optional configuration; defaults are
        /// applied when <c>null</c>.</param>
        public TemporaryFileTransferClient(
            ISession session,
            NodeId temporaryFileTransferObjectId,
            FileSystemClientOptions? options = null)
        {
            Session = session ?? throw new ArgumentNullException(nameof(session));
            if (temporaryFileTransferObjectId.IsNull)
            {
                throw new ArgumentNullException(nameof(temporaryFileTransferObjectId));
            }
            ObjectId = temporaryFileTransferObjectId;
            Options = (options ?? new FileSystemClientOptions()).Clone();
            Options.Validate();
            Proxy = new TemporaryFileTransferTypeClient(
                session,
                temporaryFileTransferObjectId,
                session.MessageContext.Telemetry);
        }

        /// <summary>
        /// The session.
        /// </summary>
        public ISession Session { get; }

        /// <summary>
        /// The NodeId of the underlying <c>TemporaryFileTransferType</c> object.
        /// </summary>
        public NodeId ObjectId { get; }

        /// <summary>
        /// The (cloned, immutable) configuration.
        /// </summary>
        public FileSystemClientOptions Options { get; }

        /// <summary>
        /// The underlying generated proxy.
        /// </summary>
        public TemporaryFileTransferTypeClient Proxy { get; }

        /// <summary>
        /// Allocates a temporary read handle in the context used to construct this client.
        /// </summary>
        public async ValueTask<SessionFileHandle> GenerateFileForReadAsync(
            SessionRequestContext requestContext, Variant generateOptions = default, CancellationToken ct = default)
        {
            ValidateRequestContext(requestContext);
            (FileTypeClient file, uint handle) = await GenerateAsync(generateOptions, true, ct)
                .ConfigureAwait(false);
            return new SessionFileHandle(requestContext, file, handle);
        }

        /// <summary>
        /// Allocates a temporary write handle that can only write, close or commit through the original context.
        /// </summary>
        public async ValueTask<SessionFileHandle> GenerateFileForWriteAsync(
            SessionRequestContext requestContext, Variant generateOptions = default, CancellationToken ct = default)
        {
            ValidateRequestContext(requestContext);
            (FileTypeClient file, uint handle) = await GenerateAsync(generateOptions, false, ct)
                .ConfigureAwait(false);
            return new SessionFileHandle(requestContext, file, handle, GetTransferProxy(file.Session));
        }

        /// <summary>
        /// Performs a bounded temporary upload and explicit CloseAndCommit through one captured session.
        /// The caller owns the source and receives the final method result without a post-commit cancellation check.
        /// </summary>
        /// <exception cref="IOException"></exception>
        public async ValueTask<(
            long BytesTransferred, NodeId FileId, NodeId CompletionStateMachine, CallMethodResult Result)>
            UploadFromAsync(
            SessionRequestContext requestContext, Stream source, long maxBytes,
            Variant generateOptions = default, CancellationToken ct = default)
        {
            ValidateRequestContext(requestContext);
            source.ValidateStream(maxBytes, Options.ChunkSize, readingSource: true);
            if (source.CanSeek && source.Length - source.Position > maxBytes)
            {
                throw new IOException("The source exceeds the configured transfer limit.");
            }
            SessionFileHandle handle = await GenerateFileForWriteAsync(requestContext, generateOptions, ct)
                .ConfigureAwait(false);
            await using (handle.ConfigureAwait(false))
            {
                long total = await handle.WriteFromAsync(source, maxBytes, Options.ChunkSize, ct).ConfigureAwait(false);
                (NodeId completion, CallMethodResult result) = await handle.CommitAsync(ct).ConfigureAwait(false);
                return (total, handle.FileId, completion, result);
            }
        }

        /// <summary>
        /// Performs a bounded temporary download and Close through one captured session.
        /// The caller owns the destination; short nonempty reads are not treated as end of file.
        /// </summary>
        public async ValueTask<(long BytesTransferred, NodeId FileId, CallMethodResult Result)> DownloadToAsync(
            SessionRequestContext requestContext, Stream destination, long maxBytes,
            Variant generateOptions = default, CancellationToken ct = default)
        {
            ValidateRequestContext(requestContext);
            destination.ValidateStream(maxBytes, Options.ChunkSize, readingSource: false);
            SessionFileHandle handle = await GenerateFileForReadAsync(requestContext, generateOptions, ct)
                .ConfigureAwait(false);
            await using (handle.ConfigureAwait(false))
            {
                long total = await handle.ReadToAsync(destination, maxBytes, Options.ChunkSize, ct)
                    .ConfigureAwait(false);
                CallMethodResult result = await handle.CloseAsync(CancellationToken.None).ConfigureAwait(false);
                return (total, handle.FileId, result);
            }
        }

        /// <summary>
        /// Asks the server to generate a temporary file for reading.
        /// Returns a <see cref="UaFileStream"/> wrapping the server
        /// handle; disposing the stream issues <c>Close</c> per the
        /// regular <c>FileType</c> lifecycle.
        /// </summary>
        /// <remarks>
        /// When the server generates the file asynchronously it returns a
        /// <c>FileTransferStateMachineType</c> object, and <c>Read</c> fails
        /// until its state reaches <c>ReadTransfer</c> (Part 20 §4.4.3). This
        /// method waits for that transition (bounded by
        /// <paramref name="ct"/>) before returning the stream.
        /// </remarks>
        /// <param name="generateOptions">Server-defined generation
        /// options; pass <c>default</c> for "no options".</param>
        /// <param name="ct">Cancellation token.</param>
        /// <exception cref="IOException">The server reported that
        /// generating the file failed (the state machine entered
        /// <c>Error</c>).</exception>
        public async ValueTask<UaFileStream> GenerateFileForReadAsync(
            Variant generateOptions = default,
            CancellationToken ct = default)
        {
            (FileTypeClient file, uint handle) = await GenerateAsync(generateOptions, true, ct).ConfigureAwait(false);
            return new UaFileStream(
                file,
                handle,
                UaFileMode.Read,
                initialLength: 0,
                initialPosition: 0,
                chunkSize: Options.ChunkSize);
        }

        /// <summary>
        /// Asks the server to allocate a temporary file for writing.
        /// The returned <see cref="UaTemporaryWriteFile"/> owns the close lifecycle:
        /// call <see cref="UaTemporaryWriteFile.CommitAsync"/> to publish the file,
        /// or <see cref="UaTemporaryWriteFile.DisposeAsync"/> to request Close.
        /// </summary>
        /// <param name="generateOptions">Server-defined generation options.</param>
        /// <param name="ct">Cancellation token.</param>
        public async ValueTask<UaTemporaryWriteFile> GenerateFileForWriteAsync(
            Variant generateOptions = default, CancellationToken ct = default)
        {
            (FileTypeClient file, uint handle) = await GenerateAsync(generateOptions, false, ct).ConfigureAwait(false);
            return new UaTemporaryWriteFile(
                GetTransferProxy(file.Session), file, file.ObjectId, handle, Options.ChunkSize);
        }

        private TemporaryFileTransferTypeClient GetTransferProxy(ISessionClient session, Func<bool>? isCurrent = null)
        {
            return ReferenceEquals(session, Session) && isCurrent == null
                ? Proxy : new TemporaryFileTransferTypeClient(session, ObjectId, Proxy.Telemetry)
                {
                    ValidateOwner = isCurrent
                };
        }

        private ValueTask<(FileTypeClient, uint)> GenerateAsync(
            Variant options, bool read, CancellationToken ct)
        {
            return Session.WithFileHandleOwnerAsync(
                (owner, session) => GenerateOnOwnerAsync(owner, session, options, read, ct), ct);
        }

        private async ValueTask<(FileTypeClient, uint)> GenerateOnOwnerAsync(
            CallOwner owner, ISession session, Variant options, bool read, CancellationToken ct)
        {
            TemporaryFileTransferTypeClient proxy = GetTransferProxy(owner.Client, owner.IsCurrent);
            NodeId fileId;
            uint issuedHandle;
            NodeId completion = default;
            try
            {
                if (read)
                {
                    (fileId, issuedHandle, completion) = await proxy.GenerateFileForReadAsync(options, ct)
                        .ConfigureAwait(false);
                }
                else
                {
                    (fileId, issuedHandle) = await proxy.GenerateFileForWriteAsync(options, ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IReceivedCallFailure failure &&
                FileTypeStreamExtensions.TryGetReceivedCall(ex, out CallMethodResult? result))
            {
                if (result.OutputArguments.Count >= 2 &&
                    result.OutputArguments[0].TryGetValue(out NodeId id) &&
                    !id.IsNull &&
                    result.OutputArguments[1].TryGetValue(out uint handle))
                {
                    await FileTypeStreamExtensions.CloseUndeliveredHandleAsync(
                        owner, id, handle, failure, ct: CancellationToken.None)
                        .ConfigureAwait(false);
                }
                throw;
            }

            // Keep the issuing binding alive until the handle can be returned. A failure in the
            // readiness service is not a failed Generate response and must not be projected as one.
            try
            {
                if (!completion.IsNull)
                {
                    await WaitForReadTransferAsync(owner, session, completion, ct).ConfigureAwait(false);
                }
                owner.Validate();
                Session.ValidateActiveSession(session);
                return (new FileTypeClient(session, fileId, Proxy.Telemetry), issuedHandle);
            }
            catch
            {
                var file = new FileTypeClient(owner.Client, fileId, Proxy.Telemetry)
                {
                    ValidateOwner = owner.IsCurrent
                };
                await file.CloseAfterFailureAsync(issuedHandle).ConfigureAwait(false);
                throw;
            }
        }

        /// <summary>
        /// Polls <c>CurrentState/Id</c> of the completion state machine until
        /// the asynchronous generation reaches <c>ReadTransfer</c>.
        /// </summary>
        /// <exception cref="IOException"></exception>
        private async ValueTask WaitForReadTransferAsync(
            CallOwner owner,
            ISession session,
            NodeId stateMachine,
            CancellationToken ct)
        {
            ArrayOf<BrowsePath> browsePaths = new[]
            {
                new BrowsePath
                {
                    StartingNode = stateMachine,
                    RelativePath = new RelativePath
                    {
                        Elements =
                        [
                            new RelativePathElement
                            {
                                ReferenceTypeId = ReferenceTypeIds.HasComponent,
                                IsInverse = false,
                                IncludeSubtypes = true,
                                TargetName = new QualifiedName(BrowseNames.CurrentState)
                            },
                            new RelativePathElement
                            {
                                ReferenceTypeId = ReferenceTypeIds.HasProperty,
                                IsInverse = false,
                                IncludeSubtypes = true,
                                TargetName = new QualifiedName(BrowseNames.Id)
                            }
                        ]
                    }
                }
            }.ToArrayOf();
            owner.Validate();
            Session.ValidateActiveSession(session);
            TranslateBrowsePathsToNodeIdsResponse response = await owner.Client
                .TranslateBrowsePathsToNodeIdsAsync(null, browsePaths, ct)
                .ConfigureAwait(false);
            ClientBase.ValidateResponse(response.Results, browsePaths);
            BrowsePathResult result = response.Results[0];
            if (StatusCode.IsBad(result.StatusCode) || result.Targets.Count == 0)
            {
                // The state cannot be observed; Read reports the outcome.
                return;
            }

            ArrayOf<ReadValueId> nodesToRead = new[]
            {
                new ReadValueId
                {
                    NodeId = ExpandedNodeId.ToNodeId(
                        result.Targets[0].TargetId,
                        owner.Client.MessageContext.NamespaceUris),
                    AttributeId = Attributes.Value
                }
            }.ToArrayOf();
            var delay = TimeSpan.FromMilliseconds(50);
            while (true)
            {
                owner.Validate();
                Session.ValidateActiveSession(session);
                ReadResponse read = await owner.Client.ReadAsync(
                    null,
                    0.0,
                    TimestampsToReturn.Neither,
                    nodesToRead,
                    ct).ConfigureAwait(false);
                ClientBase.ValidateResponse(read.Results, nodesToRead);
                DataValue value = read.Results[0];
                if (StatusCode.IsBad(value.StatusCode) ||
                    !value.WrappedValue.TryGetValue(out NodeId state))
                {
                    return;
                }
                // Part 20 4.4.3: Read fails until the state reaches
                // ReadTransfer. Idle means generation has not started yet,
                // so keep waiting (bounded by the caller's token).
                if (state.Equals(ObjectIds.FileTransferStateMachineType_ReadTransfer))
                {
                    return;
                }
                if (state.Equals(ObjectIds.FileTransferStateMachineType_Error))
                {
                    throw new IOException(
                        "The server failed to generate the temporary file for reading " +
                        "(the FileTransferStateMachine entered the Error state).");
                }
                await Task.Delay(delay, ct).ConfigureAwait(false);
                if (delay < s_maxStatePollDelay)
                {
                    delay = TimeSpan.FromTicks(Math.Min(
                        delay.Ticks * 2,
                        s_maxStatePollDelay.Ticks));
                }
            }
        }

        /// <summary>
        /// Refuses to attach a context to a client that was constructed for a different session.
        /// </summary>
        /// <exception cref="ArgumentNullException"></exception>
        /// <exception cref="ArgumentException"></exception>
        private void ValidateRequestContext(SessionRequestContext requestContext)
        {
            if (requestContext is null)
            {
                throw new ArgumentNullException(nameof(requestContext));
            }
            if (!ReferenceEquals(Session, requestContext.Session))
            {
                throw new ArgumentException(
                    "Construct the temporary-file client with the captured context's Session.", nameof(requestContext));
            }
        }

        private static readonly TimeSpan s_maxStatePollDelay = TimeSpan.FromSeconds(1);
    }
}
