// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Client.FileSystem;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Tests;

namespace Opc.Ua.Client.Tests.FileSystem
{
    /// <summary>
    /// Unit tests for <see cref="TemporaryFileTransferClient"/> that
    /// validate the temp-write commit lifecycle (CloseAndCommit vs
    /// Close, single terminal call).
    /// </summary>
    [TestFixture]
    [Category("FileSystem")]
    [Parallelizable]
    public class TemporaryFileTransferClientTests
    {
        [Test]
        public async Task CommitAsyncSendsCloseAndCommitOnceAsync()
        {
            using var harness = TempTransferHarness.Create();
            UaTemporaryWriteFile temp = await harness
                .GenerateForWriteAsync().ConfigureAwait(false);
            await harness.WriteSomeBytesAsync(temp).ConfigureAwait(false);

            NodeId completion = await temp.CommitAsync().ConfigureAwait(false);
            await temp.DisposeAsync().ConfigureAwait(false);
            await temp.CommitAsync().ConfigureAwait(false);

            Assert.That(harness.CloseAndCommitCount, Is.EqualTo(1));
            Assert.That(harness.CloseCount, Is.Zero);
            Assert.That(completion, Is.EqualTo(new NodeId(99)));
        }

        /// <summary>
        /// After a header failure, a second commit returns the received completion ID without another server call.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task CommitHeaderFailureDoesNotCloseOrRepeatSuccessfulCommitAsync(bool uncertain)
        {
            using var harness = TempTransferHarness.Create();
            UaTemporaryWriteFile temp = await harness.GenerateForWriteAsync().ConfigureAwait(false);
            harness.FailDeliveryFor = Methods.TemporaryFileTransferType_CloseAndCommit;
            harness.FailedDeliveryStatus = uncertain ? StatusCodes.Uncertain : StatusCodes.Good;
            await using (temp.ConfigureAwait(false))
            {
                await Assert.ThrowsAsync<ComplexTypeDeliveryException>(
                    async () => await temp.CommitAsync().ConfigureAwait(false)).ConfigureAwait(false);
                Assert.That(await temp.CommitAsync().ConfigureAwait(false), Is.EqualTo(new NodeId(99)));
            }
            Assert.That(harness.CloseAndCommitCount, Is.EqualTo(1));
            Assert.That(harness.CloseCount, Is.Zero);
        }

        /// <summary>
        /// Missing completion output disables the stream and repeated commits return the original projection error.
        /// </summary>
        [Test]
        public async Task MissingGeneratedCompletionDoesNotRepeatTheCommitAsync()
        {
            using var harness = TempTransferHarness.Create();
            harness.MissingCompletion = true;
            UaTemporaryWriteFile temp = await harness.GenerateForWriteAsync().ConfigureAwait(false);
            await using (temp.ConfigureAwait(false))
            {
                MethodOutputException? first = await Assert.ThrowsAsync<MethodOutputException>(
                    async () => await temp.CommitAsync().ConfigureAwait(false)).ConfigureAwait(false);
                MethodOutputException? second = await Assert.ThrowsAsync<MethodOutputException>(
                    async () => await temp.CommitAsync().ConfigureAwait(false)).ConfigureAwait(false);
                Assert.That(second, Is.SameAs(first));
                Assert.That(first!.Response.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(temp.Stream.CanWrite, Is.False);
            }
            Assert.That(harness.CloseAndCommitCount, Is.EqualTo(1));
            Assert.That(harness.CloseCount, Is.Zero);
        }

        /// <summary>
        /// A failed Close adds cleanup details to the original write error instead of replacing it.
        /// </summary>
        [Test]
        public async Task TemporaryCloseFailurePreservesWriteOutcomeAsync()
        {
            using var harness = TempTransferHarness.Create();
            UaTemporaryWriteFile temp = await harness.GenerateForWriteAsync().ConfigureAwait(false);
            harness.FailDeliveryFor = Methods.FileType_Write;
            ComplexTypeDeliveryException? primary = null;
            ComplexTypeDeliveryException? thrown = await Assert.ThrowsAsync<ComplexTypeDeliveryException>(async () =>
            {
                await using (temp.ConfigureAwait(false))
                {
                    try
                    {
                        await harness.WriteSomeBytesAsync(temp).ConfigureAwait(false);
                    }
                    catch (ComplexTypeDeliveryException ex)
                    {
                        primary = ex;
                        harness.FailDeliveryFor = Methods.FileType_Close;
                        throw;
                    }
                }
            }).ConfigureAwait(false);
            Assert.That(thrown, Is.SameAs(primary));
            Assert.That(thrown!.CleanupResult!.StatusCode, Is.EqualTo(StatusCodes.BadDecodingError));
            Assert.That(harness.CloseCount, Is.EqualTo(1));
        }

        /// <summary>
        /// Without a completion ID, a second commit preserves the first delivery error instead of reporting success.
        /// </summary>
        [Test]
        public async Task MissingCompletionIdCannotBecomeASuccessfulSecondCommitAsync()
        {
            using var harness = TempTransferHarness.Create();
            UaTemporaryWriteFile temp = await harness.GenerateForWriteAsync().ConfigureAwait(false);
            harness.FailDeliveryFor = Methods.TemporaryFileTransferType_CloseAndCommit;
            harness.MissingCompletion = true;
            await using (temp.ConfigureAwait(false))
            {
                ComplexTypeDeliveryException? first = await Assert.ThrowsAsync<ComplexTypeDeliveryException>(
                    async () => await temp.CommitAsync().ConfigureAwait(false)).ConfigureAwait(false);
                ComplexTypeDeliveryException? second = await Assert.ThrowsAsync<ComplexTypeDeliveryException>(
                    async () => await temp.CommitAsync().ConfigureAwait(false)).ConfigureAwait(false);
                Assert.That(second, Is.SameAs(first));
                Assert.That(temp.Stream.CanWrite, Is.False);
            }
            Assert.That(harness.CloseAndCommitCount, Is.EqualTo(1));
            Assert.That(harness.CloseCount, Is.Zero);
        }

        /// <summary>
        /// A failed generation response closes the issued handle once and attaches the cleanup status to the error.
        /// </summary>
        [Test]
        public async Task GenerationHeaderFailureClosesTheUnreturnedHandleAsync(
            [Values] bool read, [Values] bool uncertain)
        {
            using var harness = TempTransferHarness.Create();
            harness.FailedDeliveryStatus = uncertain ? StatusCodes.Uncertain : StatusCodes.Good;
            harness.CloseStatus = uncertain ? StatusCodes.Uncertain : StatusCodes.Good;
            harness.FailDeliveryFor = read
                ? Methods.TemporaryFileTransferType_GenerateFileForRead
                : Methods.TemporaryFileTransferType_GenerateFileForWrite;
            ComplexTypeDeliveryException? failure = await Assert.ThrowsAsync<ComplexTypeDeliveryException>(async () =>
            {
                if (read)
                {
                    await harness.Client.GenerateFileForReadAsync(default, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                else
                {
                    await harness.GenerateForWriteAsync().ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
            Assert.That(harness.CloseCount, Is.EqualTo(1));
            Assert.That(failure!.CleanupResult!.StatusCode, Is.EqualTo(harness.CloseStatus));
            Assert.That(harness.CloseAndCommitCount, Is.Zero);
        }

        /// <summary>
        /// A Close delivery error leaves the temporary stream unwritable and further disposal sends no requests.
        /// </summary>
        [Test]
        public async Task CloseHeaderFailureStillDisablesTemporaryStreamAsync()
        {
            using var harness = TempTransferHarness.Create();
            UaTemporaryWriteFile temp = await harness.GenerateForWriteAsync().ConfigureAwait(false);
            harness.FailDeliveryFor = Methods.FileType_Close;
            await Assert.ThrowsAsync<ComplexTypeDeliveryException>(
                async () => await temp.DisposeAsync().ConfigureAwait(false)).ConfigureAwait(false);
            Assert.That(temp.Stream.CanWrite, Is.False);
            await Assert.ThrowsAsync<ObjectDisposedException>(
                () => temp.Stream.WriteAsync(new byte[1], 0, 1, CancellationToken.None)).ConfigureAwait(false);
            await temp.DisposeAsync().ConfigureAwait(false);
            Assert.That(harness.CloseCount, Is.EqualTo(1));
        }

        [Test]
        public async Task DisposeWithoutCommitSendsCloseAsync()
        {
            using var harness = TempTransferHarness.Create();
            UaTemporaryWriteFile temp = await harness
                .GenerateForWriteAsync().ConfigureAwait(false);

            await temp.DisposeAsync().ConfigureAwait(false);
            await temp.DisposeAsync().ConfigureAwait(false);

            Assert.That(harness.CloseCount, Is.EqualTo(1));
            Assert.That(harness.CloseAndCommitCount, Is.Zero);
        }

        [Test]
        public async Task GenerateForReadReturnsStreamThatClosesHandleOnDisposeAsync()
        {
            using var harness = TempTransferHarness.Create();
            UaFileStream stream = await harness.Client
                .GenerateFileForReadAsync(default, CancellationToken.None)
                .ConfigureAwait(false);

            await stream.DisposeAsync().ConfigureAwait(false);

            Assert.That(harness.CloseCount, Is.EqualTo(1));
        }

        [Test]
        public async Task GenerateForReadWaitsForReadTransferStateAsync()
        {
            using var harness = TempTransferHarness.Create();
            harness.UseCompletionStateMachine(
                ObjectIds.FileTransferStateMachineType_ReadPrepare,
                ObjectIds.FileTransferStateMachineType_ReadPrepare,
                ObjectIds.FileTransferStateMachineType_ReadTransfer);

            UaFileStream stream = await harness.Client
                .GenerateFileForReadAsync(default, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.That(harness.StateReads, Is.EqualTo(3),
                "Read must only be possible once the state reached ReadTransfer.");
            await stream.DisposeAsync().ConfigureAwait(false);
        }

        [Test]
        public async Task GenerateForReadKeepsWaitingWhileStateIsIdleAsync()
        {
            // Idle means generation has not started yet; only ReadTransfer
            // makes Read possible (Part 20 4.4.3).
            using var harness = TempTransferHarness.Create();
            harness.UseCompletionStateMachine(
                ObjectIds.FileTransferStateMachineType_Idle,
                ObjectIds.FileTransferStateMachineType_ReadPrepare,
                ObjectIds.FileTransferStateMachineType_ReadTransfer);

            UaFileStream stream = await harness.Client
                .GenerateFileForReadAsync(default, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.That(harness.StateReads, Is.EqualTo(3));
            await stream.DisposeAsync().ConfigureAwait(false);
        }

        /// <summary>
        /// The readiness failure only closes a handle if its issuing session still owns the channel.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public void GenerateForReadThrowsAndClosesHandleWhenStateMachineFails(bool replaceSession)
        {
            using var harness = TempTransferHarness.Create();
            harness.UseCompletionStateMachine(
                ObjectIds.FileTransferStateMachineType_ReadPrepare,
                ObjectIds.FileTransferStateMachineType_Error);
            if (replaceSession)
            {
                harness.SessionMock.SetupGet(session => session.SessionId)
                    .Returns(() => new NodeId(harness.StateReads >= 2 ? 2u : 1u));
            }

            Assert.That(
                async () => await harness.Client
                    .GenerateFileForReadAsync(default, CancellationToken.None)
                    .ConfigureAwait(false),
                Throws.TypeOf<System.IO.IOException>());
            Assert.That(harness.StateReads, Is.EqualTo(2));
            Assert.That(harness.CloseCount, Is.EqualTo(replaceSession ? 0 : 1));
        }

        [Test]
        public async Task TempStreamWrapperDisposeDoesNotCloseHandleAsync()
        {
            using var harness = TempTransferHarness.Create();
            UaTemporaryWriteFile temp = await harness
                .GenerateForWriteAsync().ConfigureAwait(false);

            // Disposing the wrapped Stream must NOT close the server handle.
            temp.Stream.Dispose();
            Assert.That(harness.CloseCount, Is.Zero);
            Assert.That(harness.CloseAndCommitCount, Is.Zero);

            await temp.CommitAsync().ConfigureAwait(false);
            Assert.That(harness.CloseAndCommitCount, Is.EqualTo(1));
        }

        private sealed class TempTransferHarness : IDisposable
        {
            private readonly Dictionary<uint, Func<CallMethodRequest, Variant[]>> m_handlers = [];

            private TempTransferHarness(
                TemporaryFileTransferClient client,
                Mock<ISession> sessionMock)
            {
                Client = client;
                SessionMock = sessionMock;
            }

            public TemporaryFileTransferClient Client { get; }
            public Mock<ISession> SessionMock { get; }
            public int StateReads { get; private set; }

            /// <summary>
            /// Makes GenerateFileForRead return a completion state machine
            /// whose CurrentState/Id reads as <paramref name="states"/> in
            /// turn (the last one repeats).
            /// </summary>
            public void UseCompletionStateMachine(params NodeId[] states)
            {
                var stateMachine = new NodeId(500);
                var stateIdNode = new NodeId(501);
                m_handlers[Methods.TemporaryFileTransferType_GenerateFileForRead] = _ =>
                [
                    new Variant(new NodeId(123)),
                    new Variant(7u),
                    new Variant(stateMachine)
                ];
                SessionMock
                    .Setup(s => s.TranslateBrowsePathsToNodeIdsAsync(
                        It.IsAny<RequestHeader>(),
                        It.IsAny<ArrayOf<BrowsePath>>(),
                        It.IsAny<CancellationToken>()))
                    .Returns<RequestHeader, ArrayOf<BrowsePath>, CancellationToken>(
                        (_, paths, _) =>
                        {
                            Assert.That(paths[0].StartingNode, Is.EqualTo(stateMachine));
                            return new ValueTask<TranslateBrowsePathsToNodeIdsResponse>(
                                new TranslateBrowsePathsToNodeIdsResponse
                                {
                                    ResponseHeader = new ResponseHeader(),
                                    Results = new[]
                                    {
                                        new BrowsePathResult
                                        {
                                            StatusCode = StatusCodes.Good,
                                            Targets = new[]
                                            {
                                                new BrowsePathTarget
                                                {
                                                    TargetId = stateIdNode,
                                                    RemainingPathIndex = uint.MaxValue
                                                }
                                            }.ToArrayOf()
                                        }
                                    }.ToArrayOf()
                                });
                        });
                SessionMock
                    .Setup(s => s.ReadAsync(
                        It.IsAny<RequestHeader>(),
                        It.IsAny<double>(),
                        It.IsAny<TimestampsToReturn>(),
                        It.IsAny<ArrayOf<ReadValueId>>(),
                        It.IsAny<CancellationToken>()))
                    .Returns<RequestHeader, double, TimestampsToReturn, ArrayOf<ReadValueId>,
                        CancellationToken>(
                        (_, _, _, nodes, _) =>
                        {
                            Assert.That(nodes[0].NodeId, Is.EqualTo(stateIdNode));
                            NodeId state = states[Math.Min(StateReads, states.Length - 1)];
                            StateReads++;
                            return new ValueTask<ReadResponse>(new ReadResponse
                            {
                                ResponseHeader = new ResponseHeader(),
                                Results = new[] { new DataValue(new Variant(state)) }.ToArrayOf()
                            });
                        });
            }

            public int CloseAndCommitCount { get; private set; }
            public int CloseCount { get; private set; }

            /// <summary>
            /// Gets or sets the method ID whose completed response triggers a local delivery failure.
            /// </summary>
            public uint? FailDeliveryFor { get; set; }

            /// <summary>
            /// Gets or sets the method result status preserved in the delivery exception.
            /// </summary>
            public StatusCode FailedDeliveryStatus { get; set; } = StatusCodes.Good;

            /// <summary>
            /// Gets or sets the result returned when cleanup closes a temporary file.
            /// </summary>
            public StatusCode CloseStatus { get; set; } = StatusCodes.Good;

            /// <summary>
            /// Gets or sets whether CloseAndCommit omits its completion ID.
            /// </summary>
            public bool MissingCompletion { get; set; }

            public static TempTransferHarness Create()
            {
                ITelemetryContext telemetry = NUnitTelemetryContext.Create();
                IServiceMessageContext messageContext = ServiceMessageContext.Create(telemetry);
                var sessionMock = new Mock<ISession>(MockBehavior.Loose);
                sessionMock.SetupGet(s => s.MessageContext).Returns(messageContext);

                TempTransferHarness? harness = null;
                sessionMock
                    .Setup(s => s.CallAsync(
                        It.IsAny<RequestHeader>(),
                        It.IsAny<ArrayOf<CallMethodRequest>>(),
                        It.IsAny<CancellationToken>()))
                    .Returns<RequestHeader, ArrayOf<CallMethodRequest>, CancellationToken>(
                        (_, requests, _) =>
                        {
                            CallMethodRequest req = requests[0];
                            req.MethodId.TryGetValue(out uint methodId);
                            Variant[] outputs = harness!.m_handlers[methodId](req);
                            var result = new CallMethodResult
                            {
                                StatusCode = methodId == Methods.FileType_Close
                                    ? harness.CloseStatus : StatusCodes.Good,
                                OutputArguments = outputs.ToArrayOf()
                            };
                            var response = new CallResponse
                            {
                                ResponseHeader = new ResponseHeader(),
                                Results = new[] { result }.ToArrayOf(),
                                DiagnosticInfos = default
                            };
                            if (harness.FailDeliveryFor == methodId)
                            {
                                result.StatusCode = harness.FailedDeliveryStatus;
                                throw new ComplexTypeDeliveryException(response, ["ResponseHeader.AdditionalHeader"],
                                    new ServiceResultException(StatusCodes.BadDecodingError));
                            }
                            return new ValueTask<CallResponse>(response);
                        });

                var client = new TemporaryFileTransferClient(
                    sessionMock.Object,
                    new NodeId(1000));

                harness = new TempTransferHarness(client, sessionMock);
                harness.RegisterHandlers();
                return harness;
            }

            public async Task<UaTemporaryWriteFile> GenerateForWriteAsync()
            {
                return await Client
                    .GenerateFileForWriteAsync(default, CancellationToken.None)
                    .ConfigureAwait(false);
            }

            public async Task WriteSomeBytesAsync(UaTemporaryWriteFile temp)
            {
                byte[] payload = [1, 2, 3];
#if NET
                await temp.Stream
                    .WriteAsync(payload.AsMemory(), CancellationToken.None)
                    .ConfigureAwait(false);
#else
                await temp.Stream
                    .WriteAsync(payload, 0, payload.Length, CancellationToken.None)
                    .ConfigureAwait(false);
#endif
            }

            public void Dispose()
            {
                // No-op (mock-only).
            }

            private void RegisterHandlers()
            {
                m_handlers[Methods.FileType_Close] = _ =>
                {
                    CloseCount++;
                    return [];
                };
                m_handlers[Methods.FileType_Write] = _ => [];
                m_handlers[Methods.FileType_SetPosition] = _ => [];
                m_handlers[Methods.FileType_Read] = _ =>
                    [new Variant(Array.Empty<byte>().ToByteString())];

                // GenerateFileForRead → (NodeId, uint handle, NodeId completionStateMachine).
                m_handlers[Methods.TemporaryFileTransferType_GenerateFileForRead] = _ =>
                [
                    new Variant(new NodeId(123)),
                    new Variant(7u),
                    new Variant(NodeId.Null)
                ];

                // GenerateFileForWrite → (NodeId, uint handle).
                m_handlers[Methods.TemporaryFileTransferType_GenerateFileForWrite] = _ =>
                [
                    new Variant(new NodeId(123)),
                    new Variant(7u)
                ];

                // CloseAndCommit → NodeId.
                m_handlers[Methods.TemporaryFileTransferType_CloseAndCommit] = _ =>
                {
                    CloseAndCommitCount++;
                    return MissingCompletion ? [] : [new Variant(new NodeId(99)), new Variant(42)];
                };
            }
        }
    }
}
