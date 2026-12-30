// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

// CA1835: The byte[]-based ReadAsync/WriteAsync overload is used
// throughout because the test fixture targets all TFMs of the parent
// project (incl. net48 which does not expose the Memory<byte>
// overrides). The behaviour is identical on net10+.
#pragma warning disable CA1835

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client.FileSystem;

namespace Opc.Ua.Client.Tests.FileSystem
{
    /// <summary>
    /// Unit tests for <see cref="UaFileStream"/>. Uses a mock
    /// <see cref="ISessionClient"/> via <see cref="FileTypeSessionMock"/>;
    /// the underlying <c>FileTypeClient</c> proxy translates the
    /// async wrappers into <c>Call</c> requests.
    /// </summary>
    /// <remarks>
    /// Tests use the
    /// <c>await using (stream.ConfigureAwait(false))</c> block pattern
    /// so the dispose itself respects ConfigureAwait, matching the
    /// convention used elsewhere in <c>Opc.Ua.Client.Tests</c>.
    /// </remarks>
    [TestFixture]
    [Category("FileSystem")]
    [Parallelizable]
    public class UaFileStreamTests
    {
        private FileTypeSessionMock m_session;
        private FileTypeClient m_proxy;

        [SetUp]
        public void Setup()
        {
            m_session = new FileTypeSessionMock();
            m_proxy = new FileTypeClient(
                m_session.Session,
                new NodeId(42),
                m_session.Session.MessageContext.Telemetry);
            m_session.OnClose(_ => { });
        }

        private UaFileStream NewStream(
            UaFileMode mode = UaFileMode.Read,
            long length = 1024,
            long position = 0,
            int chunkSize = 4)
        {
            return new UaFileStream(
                m_proxy,
                handle: 7,
                mode,
                initialLength: length,
                initialPosition: position,
                chunkSize);
        }

        [TestCase(1)]
        [TestCase(2)]
        public async Task ReadRetryRestoresServerPositionAfterLostReplyAsync(int failedChunk)
        {
            byte[] payload = [1, 2, 3, 4, 5, 6, 7, 8];
            int serverPosition = 0;
            int calls = 0;
            var lostReply = new ServiceResultException(StatusCodes.BadRequestTimeout);
            m_session.OnSetPosition((_, position) => serverPosition = checked((int)position));
            m_session.OnRead((_, count) =>
            {
                int length = Math.Min(count, payload.Length - serverPosition);
                byte[] result = payload.AsSpan(serverPosition, length).ToArray();
                serverPosition += length;
                if (++calls == failedChunk)
                {
                    throw lostReply;
                }
                return result;
            });
            UaFileStream stream = NewStream(UaFileMode.Read, payload.Length);
            await using (stream.ConfigureAwait(false))
            {
                byte[] initial = new byte[8];
                ServiceResultException exception = await Assert.ThrowsAsync<ServiceResultException>(
                    () => stream.ReadAsync(initial, 0, initial.Length, CancellationToken.None));
                Assert.That(exception, Is.SameAs(lostReply));
                int completedBytes = (failedChunk - 1) * 4;
                Assert.That(stream.Position, Is.EqualTo(completedBytes));
                Assert.That(serverPosition, Is.EqualTo(failedChunk * 4));

                byte[] retry = new byte[4];
                int read = await stream.ReadAsync(retry, 0, retry.Length, CancellationToken.None)
                    .ConfigureAwait(false);

                byte[] expected = failedChunk == 1 ? [1, 2, 3, 4] : [5, 6, 7, 8];
                Assert.That(read, Is.EqualTo(4));
                Assert.That(retry, Is.EqualTo(expected));
                Assert.That(stream.Position, Is.EqualTo(completedBytes + 4));
                Assert.That(serverPosition, Is.EqualTo(completedBytes + 4));
                List<CallMethodRequest> positions = m_session.CapturedFor(Methods.FileType_SetPosition);
                Assert.That(positions, Has.Count.EqualTo(1));
                Assert.That(positions[0].InputArguments[1], Is.EqualTo(Variant.From((ulong)completedBytes)));
            }
        }

        /// <summary>
        /// A second delivery failure during disposal adds cleanup information to the original write exception.
        /// </summary>
        [Test]
        public async Task CloseDeliveryFailureDoesNotReplaceCompletedWriteFailureAsync()
        {
            var write = new ComplexTypeDeliveryException(
                new CallResponse { Results = [new CallMethodResult { StatusCode = StatusCodes.Good }] },
                ["ResponseHeader.AdditionalHeader"], new ServiceResultException(StatusCodes.BadNodeIdUnknown));
            var close = new ComplexTypeDeliveryException(
                new CallResponse { Results = [new CallMethodResult { StatusCode = StatusCodes.Good }] },
                ["ResponseHeader.AdditionalHeader"], new ServiceResultException(StatusCodes.BadDecodingError));
            m_session.OnWrite((_, _) => throw write);
            m_session.OnClose(_ => throw close);
            ComplexTypeDeliveryException? thrown = await Assert.ThrowsAsync<ComplexTypeDeliveryException>(async () =>
            {
                UaFileStream stream = NewStream(UaFileMode.Write, length: 0);
                await using (stream.ConfigureAwait(false))
                {
                    await stream.WriteAsync([1], 0, 1, CancellationToken.None).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
            Assert.That(thrown, Is.SameAs(write));
            Assert.That(write.CleanupResult!.StatusCode, Is.EqualTo(close.StatusCode));
        }

        /// <summary>
        /// Invalid diagnostics do not undo the confirmed byte count, and a later close error remains secondary.
        /// </summary>
        [Test]
        public async Task ConfirmedWriteAdvancesCursorDespiteInvalidDiagnosticsAsync()
        {
            var failure = new MethodOutputException(
                new CallResponse { Results = [new CallMethodResult { StatusCode = StatusCodes.Good }] },
                new ServiceResultException(StatusCodes.BadUnexpectedError));
            m_session.OnWrite((_, _) => throw failure);
            m_session.OnClose(_ => throw new ServiceResultException(StatusCodes.BadNotFound));
            UaFileStream stream = NewStream(UaFileMode.Write, length: 0);
            await using (stream.ConfigureAwait(false))
            {
                MethodOutputException? thrown = await Assert.ThrowsAsync<MethodOutputException>(
                    () => stream.WriteAsync([1, 2, 3], 0, 3, CancellationToken.None)).ConfigureAwait(false);
                Assert.That(thrown, Is.SameAs(failure));
                Assert.That(stream.Position, Is.EqualTo(3));
                Assert.That(stream.Length, Is.EqualTo(3));
            }
            Assert.That(failure.CleanupResult!.StatusCode, Is.EqualTo(StatusCodes.BadNotFound));
        }

        /// <summary>
        /// A subsequent write resumes after the confirmed chunk even if its response header could not be decoded.
        /// </summary>
        [Test]
        public async Task ConfirmedWriteAdvancesCursorDespiteHeaderFailureAsync()
        {
            var failure = new ComplexTypeDeliveryException(
                new CallResponse { Results = [new CallMethodResult { StatusCode = StatusCodes.Good }] },
                ["ResponseHeader.AdditionalHeader"], new ServiceResultException(StatusCodes.BadNodeIdUnknown));
            byte[] stored = new byte[6];
            int cursor = 0;
            m_session.OnSetPosition((_, value) => cursor = checked((int)value));
            m_session.OnWrite((_, bytes) =>
            {
                bytes.CopyTo(stored, cursor);
                cursor += bytes.Length;
                if (cursor == 4)
                {
                    throw failure;
                }
            });
            UaFileStream stream = NewStream(UaFileMode.Write, length: 0);
            await using (stream.ConfigureAwait(false))
            {
                ComplexTypeDeliveryException? thrown = await Assert.ThrowsAsync<ComplexTypeDeliveryException>(
                    () => stream.WriteAsync([1, 2, 3, 4, 5], 0, 5, CancellationToken.None)).ConfigureAwait(false);
                Assert.That(thrown, Is.SameAs(failure));
                Assert.That(stream.Position, Is.EqualTo(4));
                Assert.That(stream.Length, Is.EqualTo(4));
                await stream.WriteAsync([5, 6], 0, 2, CancellationToken.None).ConfigureAwait(false);
                Assert.That(stored, Is.EqualTo(new byte[] { 1, 2, 3, 4, 5, 6 }));
            }
        }

        [TestCase(1)]
        [TestCase(2)]
        public async Task WriteRetryRestoresServerPositionAfterLostReplyAsync(int failedChunk)
        {
            byte[] payload = [1, 2, 3, 4, 5, 6, 7, 8];
            byte[] serverContents = new byte[12];
            int serverPosition = 0;
            int calls = 0;
            var lostReply = new ServiceResultException(StatusCodes.BadRequestTimeout);
            m_session.OnSetPosition((_, position) => serverPosition = checked((int)position));
            m_session.OnWrite((_, data) =>
            {
                data.CopyTo(serverContents, serverPosition);
                serverPosition += data.Length;
                if (++calls == failedChunk)
                {
                    throw lostReply;
                }
            });
            UaFileStream stream = NewStream(UaFileMode.Write, length: 0);
            await using (stream.ConfigureAwait(false))
            {
                ServiceResultException exception = await Assert.ThrowsAsync<ServiceResultException>(
                    () => stream.WriteAsync(payload, 0, payload.Length, CancellationToken.None));
                Assert.That(exception, Is.SameAs(lostReply));
                int completedBytes = (failedChunk - 1) * 4;
                Assert.That(stream.Position, Is.EqualTo(completedBytes));
                Assert.That(stream.Length, Is.EqualTo(completedBytes));
                Assert.That(serverPosition, Is.EqualTo(failedChunk * 4));

                await stream.WriteAsync(
                    payload, completedBytes, payload.Length - completedBytes, CancellationToken.None)
                    .ConfigureAwait(false);

                byte[] expected = [1, 2, 3, 4, 5, 6, 7, 8, 0, 0, 0, 0];
                Assert.That(serverContents, Is.EqualTo(expected));
                Assert.That(stream.Position, Is.EqualTo(8));
                Assert.That(stream.Length, Is.EqualTo(8));
                Assert.That(serverPosition, Is.EqualTo(8));
                List<CallMethodRequest> positions = m_session.CapturedFor(Methods.FileType_SetPosition);
                Assert.That(positions, Has.Count.EqualTo(1));
                Assert.That(positions[0].InputArguments[1], Is.EqualTo(Variant.From((ulong)completedBytes)));
            }
        }

        [Test]
        public async Task ReadAsyncChunksAcrossMultipleServerCallsAsync()
        {
            byte[] payload = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10];
            int offset = 0;
            m_session.OnRead((handle, len) =>
            {
                int remaining = payload.Length - offset;
                int take = Math.Min(remaining, len);
                byte[] slice = payload.AsSpan(offset, take).ToArray();
                offset += take;
                return slice;
            });

            UaFileStream stream = NewStream(
                UaFileMode.Read, length: payload.Length, chunkSize: 4);
            await using (stream.ConfigureAwait(false))
            {
                byte[] buffer = new byte[10];
                int total = await stream
                    .ReadAsync(buffer, 0, 10, CancellationToken.None)
                    .ConfigureAwait(false);
                Assert.That(total, Is.EqualTo(10));
                Assert.That(buffer, Is.EqualTo(payload));
            }
            Assert.That(
                m_session.CapturedFor(Methods.FileType_Read),
                Has.Count.EqualTo(3));
        }

        [Test]
        public async Task ReadAsyncEmptyByteStringMeansEofAsync()
        {
            int callCount = 0;
            m_session.OnRead((_, _) =>
            {
                callCount++;
                return [];
            });

            UaFileStream stream = NewStream(UaFileMode.Read);
            await using (stream.ConfigureAwait(false))
            {
                byte[] buffer = new byte[8];
                int read = await stream
                    .ReadAsync(buffer, 0, 8, CancellationToken.None)
                    .ConfigureAwait(false);
                Assert.That(read, Is.Zero);
                Assert.That(callCount, Is.EqualTo(1));
            }
        }

        [Test]
        public async Task ZeroLengthReadDoesNotHitTheWireAsync()
        {
            UaFileStream stream = NewStream(UaFileMode.Read);
            await using (stream.ConfigureAwait(false))
            {
                int read = await stream
                    .ReadAsync([], 0, 0, CancellationToken.None)
                    .ConfigureAwait(false);
                Assert.That(read, Is.Zero);
                Assert.That(m_session.CapturedFor(Methods.FileType_Read), Is.Empty);
            }
        }

        [Test]
        public async Task WriteAsyncChunksAtChunkSizeBoundaryAsync()
        {
            var written = new List<byte>();
            m_session.OnWrite((_, data) => written.AddRange(data));

            UaFileStream stream = NewStream(
                UaFileMode.Write, length: 0, chunkSize: 3);
            await using (stream.ConfigureAwait(false))
            {
                byte[] payload = [1, 2, 3, 4, 5, 6, 7];
                await stream
                    .WriteAsync(payload, 0, 7, CancellationToken.None)
                    .ConfigureAwait(false);
            }

            Assert.That(written, Is.EqualTo(new byte[] { 1, 2, 3, 4, 5, 6, 7 }));
            Assert.That(
                m_session.CapturedFor(Methods.FileType_Write),
                Has.Count.EqualTo(3));
        }

        [Test]
        public async Task ZeroLengthWriteDoesNotHitTheWireAsync()
        {
            m_session.OnWrite((_, _) => { });
            UaFileStream stream = NewStream(UaFileMode.Write);
            await using (stream.ConfigureAwait(false))
            {
                await stream
                    .WriteAsync([], 0, 0, CancellationToken.None)
                    .ConfigureAwait(false);
                Assert.That(m_session.CapturedFor(Methods.FileType_Write), Is.Empty);
            }
        }

        [Test]
        public async Task WriteExtendsLengthAsync()
        {
            m_session.OnWrite((_, _) => { });
            UaFileStream stream = NewStream(
                UaFileMode.Write, length: 0, chunkSize: 8);
            await using (stream.ConfigureAwait(false))
            {
                await stream
                    .WriteAsync(new byte[5], 0, 5, CancellationToken.None)
                    .ConfigureAwait(false);
                Assert.That(stream.Length, Is.EqualTo(5));
                Assert.That(stream.Position, Is.EqualTo(5));
            }
        }

        [Test]
        public async Task SeekDoesNotCallSetPositionUntilNextOperationAsync()
        {
            m_session.OnSetPosition((_, _) => { });
            m_session.OnRead((_, _) => []);

            UaFileStream stream = NewStream(UaFileMode.Read, length: 100);
            await using (stream.ConfigureAwait(false))
            {
                stream.Seek(20, SeekOrigin.Begin);
                Assert.That(stream.Position, Is.EqualTo(20));
                Assert.That(m_session.CapturedFor(Methods.FileType_SetPosition), Is.Empty);

                byte[] tmp = new byte[1];
                _ = await stream
                    .ReadAsync(tmp, 0, 1, CancellationToken.None)
                    .ConfigureAwait(false);
            }

            List<CallMethodRequest> setPositions =
                m_session.CapturedFor(Methods.FileType_SetPosition);
            Assert.That(setPositions, Has.Count.EqualTo(1));
            setPositions[0].InputArguments[1].TryGetValue(out ulong pushed);
            Assert.That(pushed, Is.EqualTo(20UL));
        }

        [Test]
        public async Task SecondReadAfterFirstDoesNotResendSetPositionAsync()
        {
            m_session.OnSetPosition((_, _) => { });
            int callCount = 0;
            m_session.OnRead((_, len) =>
            {
                callCount++;
                return new byte[Math.Min(len, 4)];
            });

            UaFileStream stream = NewStream(
                UaFileMode.Read, length: 100, chunkSize: 4);
            await using (stream.ConfigureAwait(false))
            {
                byte[] buffer = new byte[8];
                _ = await stream
                    .ReadAsync(buffer, 0, 8, CancellationToken.None)
                    .ConfigureAwait(false);
            }

            Assert.That(m_session.CapturedFor(Methods.FileType_SetPosition), Is.Empty);
            Assert.That(callCount, Is.EqualTo(2));
        }

        [Test]
        public async Task SeekBeforeStartThrowsAsync()
        {
            UaFileStream stream = NewStream(UaFileMode.Read, length: 100);
            await using (stream.ConfigureAwait(false))
            {
                Assert.Throws<IOException>(() => stream.Seek(-1, SeekOrigin.Begin));
            }
        }

        [Test]
        public async Task SetLengthThrowsNotSupportedAsync()
        {
            UaFileStream stream = NewStream(UaFileMode.Write);
            await using (stream.ConfigureAwait(false))
            {
                Assert.Throws<NotSupportedException>(() => stream.SetLength(0));
            }
        }

        [Test]
        public async Task DisposeAsyncCallsCloseExactlyOnceAsync()
        {
            int closeCount = 0;
            m_session.OnClose(_ => closeCount++);
            UaFileStream stream = NewStream(UaFileMode.Read);
            await stream.DisposeAsync().ConfigureAwait(false);
            await stream.DisposeAsync().ConfigureAwait(false);
            Assert.That(closeCount, Is.EqualTo(1));
        }

        [Test]
        public async Task ReadAfterDisposeThrowsAsync()
        {
            UaFileStream stream = NewStream(UaFileMode.Read);
            await stream.DisposeAsync().ConfigureAwait(false);
            byte[] buffer = new byte[1];
            await Assert.ThrowsAsync<ObjectDisposedException>(
                async () => await stream
                    .ReadAsync(buffer, 0, 1, CancellationToken.None)
                    .ConfigureAwait(false));
        }

        [Test]
        public async Task ReadsQueuedBehindDisposeThrowObjectDisposedAsync()
        {
            using var release = new ManualResetEventSlim();
            UaFileStream stream = NewStream(UaFileMode.Read);
            Task<int> held = await StartHeldReadAsync(stream, release).ConfigureAwait(false);

            Task dispose = stream.DisposeAsync().AsTask();
            Task<int> first = stream.ReadAsync(new byte[1], 0, 1, CancellationToken.None);
            Task<int> second = stream.ReadAsync(new byte[1], 0, 1, CancellationToken.None);
            release.Set();

            Assert.That(await held.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false), Is.EqualTo(1));
            await dispose.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            ObjectDisposedException? firstError = await Assert.ThrowsAsync<ObjectDisposedException>(
                async () => await first.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false));
            Assert.That(firstError!.ObjectName, Is.EqualTo(nameof(UaFileStream)));
            ObjectDisposedException? secondError = await Assert.ThrowsAsync<ObjectDisposedException>(
                async () => await second.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false));
            Assert.That(secondError!.ObjectName, Is.EqualTo(nameof(UaFileStream)));
        }

        [Test]
        public async Task DisposeAsyncQueuedBehindDisposeAsyncDoesNotThrowAsync()
        {
            int closeCount = 0;
            m_session.OnClose(_ => closeCount++);
            using var release = new ManualResetEventSlim();
            UaFileStream stream = NewStream(UaFileMode.Read);
            Task<int> held = await StartHeldReadAsync(stream, release).ConfigureAwait(false);

            Task first = stream.DisposeAsync().AsTask();
            Task second = stream.DisposeAsync().AsTask();
            release.Set();

            Assert.That(await held.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false), Is.EqualTo(1));
            await first.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            await second.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            Assert.That(closeCount, Is.EqualTo(1));
        }

        /// <summary>
        /// Starts a read whose server call holds the stream's lock until
        /// <paramref name="release"/> is set.
        /// </summary>
        private async Task<Task<int>> StartHeldReadAsync(UaFileStream stream, ManualResetEventSlim release)
        {
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            m_session.OnRead((_, _) =>
            {
                started.TrySetResult(true);
                if (!release.Wait(TimeSpan.FromSeconds(5)))
                {
                    throw new TimeoutException("The held read was not released.");
                }
                return [1];
            });
            Task<int> read = Task.Run(() => stream.ReadAsync(new byte[1], 0, 1, CancellationToken.None));
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            return read;
        }

        [Test]
        public async Task ReadOnReadOnlyStreamThrowsOnWriteAsync()
        {
            UaFileStream stream = NewStream(UaFileMode.Read);
            await using (stream.ConfigureAwait(false))
            {
                await Assert.ThrowsAsync<NotSupportedException>(
                    async () => await stream
                        .WriteAsync(new byte[1], 0, 1, CancellationToken.None)
                        .ConfigureAwait(false));
            }
        }

        [Test]
        public async Task WriteOnWriteOnlyStreamThrowsOnReadAsync()
        {
            UaFileStream stream = NewStream(UaFileMode.Write);
            await using (stream.ConfigureAwait(false))
            {
                await Assert.ThrowsAsync<NotSupportedException>(
                    async () => await stream
                        .ReadAsync(new byte[1], 0, 1, CancellationToken.None)
                        .ConfigureAwait(false));
            }
        }

        [Test]
        public async Task SyncReadProducesSameResultAsAsyncReadAsync()
        {
            byte[] payload = [10, 20, 30, 40, 50];
            int offset = 0;
            m_session.OnRead((_, len) =>
            {
                int remaining = payload.Length - offset;
                int take = Math.Min(remaining, len);
                byte[] slice = payload.AsSpan(offset, take).ToArray();
                offset += take;
                return slice;
            });

            UaFileStream stream = NewStream(
                UaFileMode.Read, length: payload.Length, chunkSize: 8);
            await using (stream.ConfigureAwait(false))
            {
                byte[] buffer = new byte[5];
                int read = stream.Read(buffer, 0, 5);
                Assert.That(read, Is.EqualTo(5));
                Assert.That(buffer, Is.EqualTo(payload));
            }
        }

        [Test]
        public async Task ReadCallsTargetCorrectMethodIdAsync()
        {
            m_session.OnRead((_, _) => [1, 2]);
            UaFileStream stream = NewStream(
                UaFileMode.Read, length: 2, chunkSize: 2);
            await using (stream.ConfigureAwait(false))
            {
                _ = await stream
                    .ReadAsync(new byte[2], 0, 2, CancellationToken.None)
                    .ConfigureAwait(false);
            }

            CallMethodRequest req = m_session.Capture
                .First(r => r.MethodId.TryGetValue(out uint id) &&
                    id == Methods.FileType_Read);
            req.InputArguments[0].TryGetValue(out uint handle);
            req.InputArguments[1].TryGetValue(out int length);
            Assert.That(handle, Is.EqualTo(7u));
            Assert.That(length, Is.EqualTo(2));
            Assert.That(req.ObjectId, Is.EqualTo(new NodeId(42)));
        }

        [Test]
        public async Task WriteCallsTargetCorrectMethodIdAsync()
        {
            m_session.OnWrite((_, _) => { });
            UaFileStream stream = NewStream(
                UaFileMode.Write, length: 0, chunkSize: 8);
            await using (stream.ConfigureAwait(false))
            {
                await stream
                    .WriteAsync([9, 8, 7], 0, 3, CancellationToken.None)
                    .ConfigureAwait(false);
            }

            CallMethodRequest req = m_session.Capture
                .First(r => r.MethodId.TryGetValue(out uint id) &&
                    id == Methods.FileType_Write);
            req.InputArguments[0].TryGetValue(out uint handle);
            req.InputArguments[1].TryGetValue(out ByteString data);
            Assert.That(handle, Is.EqualTo(7u));
            Assert.That(data.ToArray(), Is.EqualTo(new byte[] { 9, 8, 7 }));
        }
    }
}
