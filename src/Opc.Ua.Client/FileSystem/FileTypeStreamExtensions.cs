// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Client.FileSystem;

namespace Opc.Ua.Client
{
    /// <summary>
    /// Bounded, sequential FileType transfers shared by companion clients.
    /// </summary>
    public static class FileTypeStreamExtensions
    {
        /// <summary>
        /// Opens a private handle through a captured session; later operations cannot adopt another connection.
        /// </summary>
        /// <exception cref="ArgumentNullException"></exception>
        public static async ValueTask<SessionFileHandle> OpenFileAsync(
            this SessionRequestContext context, NodeId fileId, byte mode, CancellationToken ct = default)
        {
            if (context is null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            if (fileId.IsNull)
            {
                throw new ArgumentNullException(nameof(fileId));
            }
            var file = new FileTypeClient(context.Session, fileId, context.Session.MessageContext.Telemetry);
            uint handle = await file.OpenOwnedAsync(mode, ct).ConfigureAwait(false);
            return new SessionFileHandle(context, file, handle);
        }

        /// <summary>
        /// Opens a handle and closes it on the issuing session if local delivery fails before it can be returned.
        /// </summary>
        public static ValueTask<uint> OpenOwnedAsync(
            this FileTypeClient file, byte mode, CancellationToken ct = default)
        {
            return file.OpenOwnedAsync(mode, default, default, ct);
        }

        /// <summary>
        /// Uses the specified Open and Close instance methods, or the generated proxy for null identifiers.
        /// A successfully returned handle belongs to the caller.
        /// </summary>
        public static ValueTask<uint> OpenOwnedAsync(
            this FileTypeClient file, byte mode, NodeId openId, NodeId closeId, CancellationToken ct = default)
        {
            return file.OpenOwnedAsync(mode, openId, closeId, allowAdditionalOutputs: false, ct);
        }

        /// <summary>
        /// Opens an instance method that optionally returns companion-specific outputs after the handle.
        /// </summary>
        public static ValueTask<uint> OpenOwnedAsync(
            this FileTypeClient file, byte mode, NodeId openId, NodeId closeId, bool allowAdditionalOutputs,
            CancellationToken ct = default)
        {
            if (file is null)
            {
                throw new ArgumentNullException(nameof(file));
            }
            if (openId.IsNull != closeId.IsNull)
            {
                throw new ArgumentException("Specify both Open and Close method identifiers or neither.",
                    nameof(closeId));
            }
            return AcquireHandleAsync(file, closeId, (owner, isCurrent) =>
            {
                FileTypeClient proxy = file.Session is IActiveSessionSource
                    ? new FileTypeClient(owner, file.ObjectId, file.Telemetry) : file;
                return OpenOnOwnerAsync(owner, proxy, mode, openId, closeId, allowAdditionalOutputs, isCurrent, ct);
            }, ct);
        }

        /// <summary>
        /// Uploads and closes within one captured generation, preserving the final method result.
        /// </summary>
        /// <exception cref="IOException"></exception>
        public static async ValueTask<(long BytesTransferred, CallMethodResult Result)> UploadFromWithResultAsync(
            this SessionRequestContext context, NodeId fileId, Stream source,
            long maxBytes, int chunkSize = 4096, CancellationToken ct = default)
        {
            ValidateStream(source, maxBytes, chunkSize, readingSource: true);
            if (source.CanSeek && source.Length - source.Position > maxBytes)
            {
                throw new IOException("The source exceeds the configured transfer limit.");
            }
            SessionFileHandle handle = await context.OpenFileAsync(fileId, 6, ct).ConfigureAwait(false);
            await using (handle.ConfigureAwait(false))
            {
                long total = await handle.WriteFromAsync(source, maxBytes, chunkSize, ct).ConfigureAwait(false);
                CallMethodResult result = await handle.CloseAsync(ct).ConfigureAwait(false);
                return (total, result);
            }
        }

        /// <summary>
        /// Downloads and closes within one captured generation, preserving the final method result.
        /// </summary>
        public static async ValueTask<(long BytesTransferred, CallMethodResult Result)> DownloadToStreamWithResultAsync(
            this SessionRequestContext context, NodeId fileId, Stream destination,
            long maxBytes, int chunkSize = 4096, CancellationToken ct = default)
        {
            ValidateStream(destination, maxBytes, chunkSize, readingSource: false);
            SessionFileHandle handle = await context.OpenFileAsync(fileId, 1, ct).ConfigureAwait(false);
            await using (handle.ConfigureAwait(false))
            {
                long total = await handle.ReadToAsync(destination, maxBytes, chunkSize, ct).ConfigureAwait(false);
                CallMethodResult result = await handle.CloseAsync(CancellationToken.None).ConfigureAwait(false);
                return (total, result);
            }
        }

        /// <summary>
        /// Opens a file for replacement, streams its content and closes it. The caller owns the source.
        /// </summary>
        public static async ValueTask<long> UploadFromAsync(
            this FileTypeClient file,
            Stream source,
            long maxBytes,
            int chunkSize = 4096,
            CancellationToken ct = default)
        {
            (long total, _) = await file.UploadFromWithResultAsync(source, maxBytes, chunkSize, ct)
                .ConfigureAwait(false);
            return total;
        }

        /// <summary>
        /// Uploads a stream and preserves the final Close method's status and argument diagnostics.
        /// </summary>
        /// <exception cref="IOException"></exception>
        public static async ValueTask<(long BytesTransferred, CallMethodResult Result)> UploadFromWithResultAsync(
            this FileTypeClient file,
            Stream source,
            long maxBytes,
            int chunkSize = 4096,
            CancellationToken ct = default)
        {
            Validate(file, source, maxBytes, chunkSize, readingSource: true);
            if (source.CanSeek && source.Length - source.Position > maxBytes)
            {
                throw new IOException("The source exceeds the configured transfer limit.");
            }
            uint handle = await file.OpenOwnedAsync(6, ct).ConfigureAwait(false);
            return await file.WriteStreamAndCloseWithResultAsync(handle, source, maxBytes, chunkSize, ct)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Streams to an already-open handle and closes it. Cleanup failures never replace a transfer failure.
        /// Closing a partially written remote file does not promise rollback.
        /// </summary>
        public static async ValueTask<long> WriteStreamAndCloseAsync(
            this FileTypeClient file,
            uint handle,
            Stream source,
            long maxBytes,
            int chunkSize = 4096,
            CancellationToken ct = default)
        {
            (long total, _) = await file.WriteStreamAndCloseWithResultAsync(handle, source, maxBytes, chunkSize, ct)
                .ConfigureAwait(false);
            return total;
        }

        /// <summary>
        /// Writes an open file and preserves its completed Close result without a post-commit cancellation check.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        public static async ValueTask<(long BytesTransferred, CallMethodResult Result)>
            WriteStreamAndCloseWithResultAsync(
            this FileTypeClient file,
            uint handle,
            Stream source,
            long maxBytes,
            int chunkSize = 4096,
            CancellationToken ct = default)
        {
            Validate(file, source, maxBytes, chunkSize, readingSource: true);
            bool closing = false;
            try
            {
                long total = await file.WriteStreamAsync(handle, source, maxBytes, chunkSize, ct).ConfigureAwait(false);
                closing = true;
                CallMethodResult result = await file.CallWithResultAsync(
                    MethodIds.FileType_Close, [Variant.From(handle)], ct).ConfigureAwait(false);
                if (StatusCode.IsBad(result.StatusCode))
                {
                    throw new ServiceResultException(result.StatusCode);
                }
                return (total, result);
            }
            catch (Exception ex) when (ShouldCloseAfterFailure(closing, ex))
            {
                await file.CloseAfterFailureAsync(handle).ConfigureAwait(false);
                throw;
            }
        }

        /// <summary>
        /// Writes bounded chunks to a caller-owned open handle without committing or closing it.
        /// </summary>
        /// <exception cref="IOException"></exception>
        public static async ValueTask<long> WriteStreamAsync(
            this FileTypeClient file,
            uint handle,
            Stream source,
            long maxBytes,
            int chunkSize = 4096,
            CancellationToken ct = default)
        {
            Validate(file, source, maxBytes, chunkSize, readingSource: true);
            byte[] buffer = new byte[chunkSize];
            long total = 0;
            while (true)
            {
#if NET6_0_OR_GREATER
                int read = await source.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
#else
                int read = await source.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false);
#endif
                if (read == 0)
                {
                    return total;
                }
                if (read > maxBytes - total)
                {
                    throw new IOException("The upload exceeds the configured transfer limit.");
                }
                await file.WriteAsync(handle, ByteString.From(buffer.AsSpan(0, read)), ct).ConfigureAwait(false);
                total += read;
            }
        }

        /// <summary>
        /// Streams a remote file until an empty read, including when intermediate reads are short.
        /// The caller owns the destination; an oversized chunk is rejected before writing it.
        /// </summary>
        /// <exception cref="IOException"></exception>
        public static async ValueTask<long> DownloadToStreamAsync(
            this FileTypeClient file,
            Stream destination,
            long maxBytes,
            int chunkSize = 4096,
            CancellationToken ct = default)
        {
            Validate(file, destination, maxBytes, chunkSize, readingSource: false);
            uint handle = await file.OpenOwnedAsync(1, ct).ConfigureAwait(false);
            bool closing = false;
            try
            {
                long total = await file.ReadStreamAsync(handle, destination, maxBytes, chunkSize, ct)
                    .ConfigureAwait(false);
                closing = true;
                await file.CloseAsync(handle, CancellationToken.None).ConfigureAwait(false);
                return total;
            }
            catch (Exception ex) when (ShouldCloseAfterFailure(closing, ex))
            {
                await file.CloseAfterFailureAsync(handle).ConfigureAwait(false);
                throw;
            }
        }

        /// <summary>
        /// A received non-Bad terminal result is not a reason to issue a second Close.
        /// </summary>
        public static bool ShouldCloseAfterFailure(bool closing, Exception error)
        {
            if (error is null)
            {
                throw new ArgumentNullException(nameof(error));
            }
            return !closing || !TryGetReceivedCall(error, out _);
        }

        /// <summary>
        /// Releases a handle after a failed transfer, logging cleanup errors without masking the primary failure.
        /// </summary>
        /// <exception cref="ArgumentNullException"></exception>
        public static ValueTask CloseAfterFailureAsync(this FileTypeClient file, uint handle)
        {
            return file.CloseAfterFailureAsync(handle, default);
        }

        /// <summary>
        /// Opens a trust list using the same ownership and compensation rules as a regular file.
        /// </summary>
        internal static ValueTask<uint> OpenWithMasksOwnedAsync(
            this TrustListTypeClient file, uint masks, CancellationToken ct)
        {
            return AcquireHandleAsync(file, default, (owner, isCurrent) =>
            {
                var proxy = new TrustListTypeClient(owner, file.ObjectId, file.Telemetry)
                {
                    ValidateOwner = isCurrent
                };
                return proxy.OpenWithMasksAsync(masks, ct);
            }, ct);
        }

        /// <summary>
        /// Pins the owner for handle acquisition and any compensating operation before returning the handle.
        /// </summary>
        /// <typeparam name="T">The result of acquiring the handle.</typeparam>
        internal static async ValueTask<T> WithHandleOwnerAsync<T>(
            ISessionClient original, Func<ISessionClient, Func<bool>?, ValueTask<T>> operation, CancellationToken ct)
        {
            ISessionClient source = original is IActiveSessionSource facade
                ? facade.Current ?? throw new ServiceResultException(StatusCodes.BadInvalidState)
                : original;
            Session? live = source is ManagedSession managedSource ? managedSource.InnerSession : source as Session;
            SessionClient? concrete = live ?? source as SessionClient;
            if (concrete != null && live?.LazyComplexTypes == null &&
                (live?.TransportChannel is IManagedTransportChannel and not ManagedTransportChannelLease ||
                (concrete is not ISessionBinding && concrete.GetType() != typeof(SessionClient) &&
                concrete.GetType() != typeof(SessionClientBatched) && concrete.GetType() != typeof(Session))))
            {
                // A replacement client cannot reproduce custom Call or request-header overrides.
                if (source is ManagedSession manager && live != null)
                {
                    return await manager.CallCustomHandleOwnerAsync<T>(live, SendAsync, ct).ConfigureAwait(false);
                }
                return await SendUnboundAsync().ConfigureAwait(false);
            }
            // Request contexts support every stack transport and preserve responses received
            // just before cancellation. Reuse an existing context rather than nesting one.
            if (source is Session { IsGenerationBound: false } session)
            {
                SessionRequestContext context = session.CreateRequestContext(owner: null);
                try
                {
                    return await SendAsync(context.Session, () => !context.Invalidated.IsCompleted)
                        .ConfigureAwait(false);
                }
                finally
                {
                    await context.DisposeAsync().ConfigureAwait(false);
                }
            }
            if (source is ManagedSession managed)
            {
                SessionRequestContext context = await SessionRequestContext.CaptureAsync(managed, ct)
                    .ConfigureAwait(false);
                await using (context.ConfigureAwait(false))
                {
                    return await SendAsync(context.Session, () => !context.Invalidated.IsCompleted)
                        .ConfigureAwait(false);
                }
            }
            if (source is ISessionBinding existing && source is not SessionClient { IsNativeBinding: true })
            {
                return await SendAsync(source, () => existing.IsCurrent).ConfigureAwait(false);
            }
            ISessionClient? binding;
            try
            {
                binding = source switch
                {
                    Session => null,
                    SessionClient bare => await bare.CaptureDispatchAsync(ct).ConfigureAwait(false),
                    ISessionBindingProvider provider => await provider.CreateBindingAsync(ct).ConfigureAwait(false),
                    _ => null
                };
            }
            catch (ServiceResultException ex) when (ex.StatusCode == StatusCodes.BadNotSupported)
            {
                // Only acquisition is optional. Never retry a method after it may have been sent.
                ct.ThrowIfCancellationRequested();
                return await SendUnboundAsync().ConfigureAwait(false);
            }
            using (binding)
            {
                return binding != null ? await SendAsync(binding).ConfigureAwait(false) :
                    await SendUnboundAsync().ConfigureAwait(false);
            }

            ValueTask<T> SendUnboundAsync()
            {
                if (concrete != null)
                {
                    return SendAsync(source, concrete.CaptureDispatchValidation());
                }
                NodeId id = source.SessionId;
                ITransportChannel channel = source.TransportChannel;
                return SendAsync(source, () => source.SessionId == id &&
                    ReferenceEquals(source.TransportChannel, channel));
            }

            ValueTask<T> SendAsync(ISessionClient owner, Func<bool>? isCurrent = null)
            {
                if ((original is IActiveSessionSource active && !ReferenceEquals(source, active.Current)) ||
                    (isCurrent != null && !isCurrent()))
                {
                    throw new ServiceResultException(StatusCodes.BadInvalidState);
                }
                return operation(owner, isCurrent);
            }
        }

        /// <summary>
        /// Retrieves a completed non-Bad method result for either kind of local failure.
        /// </summary>
        internal static bool TryGetReceivedCall(Exception error,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out CallMethodResult? result)
        {
            // These operations issue exactly one method. A malformed surplus result does not undo the first.
            result = error is IReceivedCallFailure { Call: { Results.Count: > 0 } call }
                ? call.Results[0] : null;
            return result != null && StatusCode.IsNotBad(result.StatusCode);
        }

        /// <summary>
        /// Attaches cleanup evidence without replacing the original failure.
        /// </summary>
        internal static void RecordCleanup(Exception error, ServiceResult result)
        {
            ((IReceivedCallFailure)error).RecordCleanup(result);
        }

        /// <summary>
        /// Attempts one Close on the original generation only, without masking the delivery exception.
        /// </summary>
        internal static async ValueTask CloseUndeliveredHandleAsync(
            ISessionClient session, NodeId fileId, uint handle, Exception error,
            NodeId closeId = default, Func<bool>? isCurrent = null)
        {
            try
            {
                if (isCurrent != null && !isCurrent())
                {
                    RecordCleanup(error, new ServiceResult(StatusCodes.BadInvalidState));
                    return;
                }
                ISessionClient client = (error as ComplexTypeDeliveryException)?.Origin?.GetOwner()
                    .GetCleanupClient() ?? session;
                var file = new FileTypeClient(client, fileId, client.MessageContext.Telemetry);
                StatusCode status;
                if (closeId.IsNull)
                {
                    CallResponse response = await file.CallWithFallbackAsync(
                        client, (MethodIds.FileType_Close, Namespaces.OpcUa, BrowseNames.Close),
                        [Variant.From(handle)], handleOwner: false, isCurrent, CancellationToken.None)
                        .ConfigureAwait(false);
                    status = response.Results[0].StatusCode;
                }
                else
                {
                    CallMethodResult result = await file.CallWithResultAsync(
                        closeId, [Variant.From(handle)], CancellationToken.None).ConfigureAwait(false);
                    status = result.StatusCode;
                }
                RecordCleanup(error, new ServiceResult(status));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                RecordCleanup(error, new ServiceResult(ex));
            }
        }

        /// <summary>
        /// Releases the handle through a resolved instance method when the server rejected the declaration.
        /// </summary>
        internal static async ValueTask CloseAfterFailureAsync(this FileTypeClient file, uint handle, NodeId closeId)
        {
            if (file is null)
            {
                throw new ArgumentNullException(nameof(file));
            }
            try
            {
                if (closeId.IsNull)
                {
                    await file.CloseAsync(handle, CancellationToken.None).ConfigureAwait(false);
                }
                else
                {
                    CallMethodResult result = await file.CallWithResultAsync(
                        closeId, [Variant.From(handle)], CancellationToken.None).ConfigureAwait(false);
                    if (StatusCode.IsBad(result.StatusCode))
                    {
                        throw new ServiceResultException(result.StatusCode);
                    }
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                file.Telemetry.CreateLogger(nameof(FileTypeStreamExtensions)).FileHandleCleanupFailed(
                    exception, file.ObjectId);
            }
        }

        /// <summary>
        /// Reads a caller-owned handle without closing, rejecting oversized chunks before destination writes.
        /// </summary>
        /// <exception cref="IOException"></exception>
        internal static async ValueTask<long> ReadStreamAsync(
            this FileTypeClient file, uint handle, Stream destination,
            long maxBytes, int chunkSize, CancellationToken ct)
        {
            Validate(file, destination, maxBytes, chunkSize, readingSource: false);
            long total = 0;
            while (true)
            {
                ByteString chunk = await file.ReadAsync(handle, chunkSize, ct).ConfigureAwait(false);
                if (chunk.IsEmpty)
                {
                    return total;
                }
                if (chunk.Length > chunkSize || chunk.Length > maxBytes - total)
                {
                    throw new IOException("The download exceeds the requested chunk or transfer limit.");
                }
#if NET6_0_OR_GREATER
                await destination.WriteAsync(chunk.Memory, ct).ConfigureAwait(false);
#else
                byte[] buffer = chunk.Span.ToArray();
                await destination.WriteAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false);
#endif
                total += chunk.Length;
            }
        }

        /// <summary>
        /// Validates stream direction and transfer bounds before allocating a remote handle.
        /// </summary>
        /// <exception cref="ArgumentNullException"></exception>
        /// <exception cref="ArgumentOutOfRangeException"></exception>
        /// <exception cref="ArgumentException"></exception>
        internal static void ValidateStream(this Stream stream, long maxBytes, int chunkSize, bool readingSource)
        {
            if (stream is null)
            {
                throw new ArgumentNullException(nameof(stream));
            }
            if (maxBytes <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxBytes));
            }
            if (chunkSize is <= 0 or > 1_048_576)
            {
                throw new ArgumentOutOfRangeException(nameof(chunkSize));
            }
            if (readingSource ? !stream.CanRead : !stream.CanWrite)
            {
                throw new ArgumentException(
                    "The stream does not support the requested transfer direction.", nameof(stream));
            }
        }

        private static ValueTask<uint> AcquireHandleAsync(
            FileTypeClient file, NodeId closeId, Func<ISessionClient, Func<bool>?, ValueTask<uint>> open,
            CancellationToken ct)
        {
            return WithHandleOwnerAsync<uint>(file.Session, async (owner, isCurrent) =>
            {
                try
                {
                    return await open(owner, isCurrent).ConfigureAwait(false);
                }
                catch (Exception ex) when (TryGetReceivedCall(ex, out CallMethodResult? result))
                {
                    if (result.OutputArguments.Count > 0 && result.OutputArguments[0].TryGetValue(out uint handle))
                    {
                        await CloseUndeliveredHandleAsync(owner, file.ObjectId, handle, ex, closeId, isCurrent)
                            .ConfigureAwait(false);
                    }
                    throw;
                }
            }, ct);
        }

        private static async ValueTask<uint> OpenOnOwnerAsync(
            ISessionClient client, FileTypeClient file, byte mode, NodeId openId, NodeId closeId,
            bool allowAdditionalOutputs, Func<bool>? isCurrent, CancellationToken ct)
        {
            ArrayOf<CallMethodRequest> requests = [new CallMethodRequest
            {
                ObjectId = file.ObjectId,
                MethodId = openId.IsNull ? MethodIds.FileType_Open : openId,
                InputArguments = [Variant.From(mode)]
            }];
            CallResponse response = openId.IsNull
                ? await file.CallWithFallbackAsync(
                    client, (MethodIds.FileType_Open, Namespaces.OpcUa, BrowseNames.Open),
                    requests[0].InputArguments, handleOwner: true, isCurrent, ct)
                    .ConfigureAwait(false)
                : await client.CallAsync(null, requests, ct).ConfigureAwait(false);
            if (StatusCode.IsBad(response.ResponseHeader.ServiceResult))
            {
                throw new ServiceResultException(response.ResponseHeader.ServiceResult);
            }
            CallMethodResult? result = response.Results.Count != 0 ? response.Results[0] : null;
            uint handle = 0;
            bool issued = result != null && StatusCode.IsNotBad(result.StatusCode) &&
                result.OutputArguments.Count > 0 && result.OutputArguments[0].TryGetValue(out handle);
            try
            {
                if (StatusCode.IsNotGood(response.ResponseHeader.ServiceResult))
                {
                    throw new ServiceResultException(response.ResponseHeader.ServiceResult);
                }
                ClientBase.ValidateResponse(response.Results, requests);
                ClientBase.ValidateDiagnosticInfos(response.DiagnosticInfos, requests);
                if (StatusCode.IsBad(result!.StatusCode) ||
                    (!closeId.IsNull && StatusCode.IsNotGood(result.StatusCode)))
                {
                    throw ServiceResultException.Create(result.StatusCode, 0, response.DiagnosticInfos,
                        response.ResponseHeader.StringTable);
                }
                if (!openId.IsNull && !allowAdditionalOutputs && result.OutputArguments.Count != 1)
                {
                    throw new ServiceResultException(StatusCodes.BadDecodingError, "Open must return one handle.");
                }
                if (!issued)
                {
                    throw new MethodOutputException(response,
                        new ServiceResultException(StatusCodes.BadDecodingError, "Open returned an invalid handle."));
                }
                return handle;
            }
            catch (ServiceResultException ex) when (result != null && StatusCode.IsNotBad(result.StatusCode) &&
                ex is not MethodOutputException)
            {
                throw new MethodOutputException(response, ex, ex.StatusCode);
            }
        }

        /// <summary>
        /// Validates transfer arguments before any remote call or buffer allocation.
        /// </summary>
        /// <exception cref="ArgumentNullException"></exception>
        /// <exception cref="ArgumentOutOfRangeException"></exception>
        /// <exception cref="ArgumentException"></exception>
        private static void Validate(
            FileTypeClient file, Stream stream, long maxBytes, int chunkSize, bool readingSource)
        {
            if (file is null)
            {
                throw new ArgumentNullException(nameof(file));
            }
            ValidateStream(stream, maxBytes, chunkSize, readingSource);
        }
    }

    /// <summary>
    /// Source-generated diagnostics for bounded FileType transfers.
    /// </summary>
    internal static partial class FileTypeStreamExtensionsLog
    {
        /// <summary>
        /// Records a cleanup failure without discarding the original transfer exception.
        /// </summary>
        [LoggerMessage(EventId = ClientEventIds.FileTypeStreamExtensions, Level = LogLevel.Warning,
            Message = "Failed to close a remote file handle after a transfer failure for {FileId}.")]
        internal static partial void FileHandleCleanupFailed(this ILogger logger, Exception exception, NodeId fileId);
    }
}
