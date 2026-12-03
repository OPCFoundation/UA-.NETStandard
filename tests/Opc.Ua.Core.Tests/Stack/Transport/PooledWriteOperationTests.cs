// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Opc.Ua.Bindings;
using Opc.Ua.Tests;

namespace Opc.Ua.Core.Tests.Stack.Transport
{
    /// <summary>
    /// The request operation that a client channel reuses for later requests: it goes back
    /// to the pool only once its waiter and its write released it, and a completion meant
    /// for the request it served before is ignored.
    /// </summary>
    [TestFixture]
    [Category("TcpTransport")]
    [Parallelizable]
    public sealed class PooledWriteOperationTests
    {
        [Test]
        public void TheLastOfTheTwoHoldsReleasesTheOperationOnce()
        {
            var operation = new PooledOperation(m_logger);
            Assert.That(operation.TryRenew(1), Is.True);

            Assert.That(operation.TryRelease(PooledOperation.WaitHold), Is.False);
            Assert.That(operation.TryRelease(PooledOperation.WaitHold), Is.False);
            Assert.That(operation.TryRelease(PooledOperation.WriteHold), Is.True);
            Assert.That(operation.TryRelease(PooledOperation.WriteHold), Is.False);
            Assert.That(operation.RequestId, Is.Zero, "A released operation serves no request.");
        }

        [Test]
        public void TheWriteMayReleaseItsHoldBeforeTheWaiter()
        {
            var operation = new PooledOperation(m_logger);
            Assert.That(operation.TryRenew(1), Is.True);

            Assert.That(operation.TryRelease(PooledOperation.WriteHold), Is.False);
            Assert.That(operation.RequestId, Is.EqualTo(1));
            Assert.That(operation.TryRelease(PooledOperation.WaitHold), Is.True);
        }

        [Test]
        [CancelAfter(10000)]
        public async Task CompletionsForTheRequestServedBeforeAreIgnoredAfterReuseAsync()
        {
            var operation = new PooledOperation(m_logger);
            Assert.That(operation.TryRenew(1), Is.True);

            // the first request's wait is cancelled before its response arrives
            using (var cancellation = new CancellationTokenSource())
            {
                ValueTask wait = operation.Operation.WaitForCompletionAsync(cancellation.Token);
                cancellation.Cancel();
                ServiceResultException? interrupted = await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await wait.ConfigureAwait(false));
                Assert.That(interrupted!.StatusCode, Is.EqualTo(StatusCodes.BadRequestInterrupted));
            }
            operation.TryRelease(PooledOperation.WaitHold);
            Assert.That(operation.TryRelease(PooledOperation.WriteHold), Is.True);
            Assert.That(operation.TryRenew(2), Is.True);

            ValueTask second = operation.Operation.WaitForCompletionAsync(CancellationToken.None);
            var stale = new ReadResponse();
            Assert.That(operation.TryCompleteResponse(1, stale), Is.False);
            Assert.That(operation.TryFault(1, new ServiceResult(StatusCodes.BadSecureChannelClosed)), Is.False);
            Assert.That(operation.TimeOutIfExpired(1, long.MaxValue), Is.True,
                "The timeout scan skips an operation that serves another request.");
            Assert.That(operation.Operation.IsCompleted, Is.False);
            Assert.That(second.IsCompleted, Is.False);

            var response = new ReadResponse();
            Assert.That(operation.TryCompleteResponse(2, response), Is.True);
            await second.ConfigureAwait(false);
            Assert.That(operation.MessageBody, Is.SameAs(response));
            Assert.That(operation.Operation.Error, Is.EqualTo(ServiceResult.Good));
        }

        [Test]
        [CancelAfter(10000)]
        public async Task AReusedOperationStartsWithoutTheResultOfItsLastRequestAsync()
        {
            var operation = new PooledOperation(m_logger);
            Assert.That(operation.TryRenew(1), Is.True);
            Assert.That(operation.TryFault(1, new ServiceResult(StatusCodes.BadTimeout)), Is.True);
            await Assert.ThrowsAsync<ServiceResultException>(
                async () => await operation.Operation.WaitForCompletionAsync(CancellationToken.None)
                    .ConfigureAwait(false));
            operation.TryRelease(PooledOperation.WaitHold);
            operation.TryRelease(PooledOperation.WriteHold);

            Assert.That(operation.TryRenew(2), Is.True);
            Assert.That(operation.Operation.IsCompleted, Is.False);
            Assert.That(operation.Operation.Error, Is.EqualTo(ServiceResult.Good));
            Assert.That(operation.TimeOutIfExpired(2, 0), Is.False, "The renewed deadline applies.");

            ValueTask wait = operation.Operation.WaitForCompletionAsync(CancellationToken.None);
            Assert.That(operation.TimeOutIfExpired(2, long.MaxValue), Is.True);
            ServiceResultException? timedOut = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await wait.ConfigureAwait(false));
            Assert.That(timedOut!.StatusCode, Is.EqualTo(StatusCodes.BadRequestTimeout));
        }

        [Test]
        public void AnOperationThatIsNotPooledIsNeverReleased()
        {
            PooledOperation writeOperation = PooledOperation.CreateUnpooled(m_logger, requestId: 5);

            Assert.That(writeOperation.TryRelease(PooledOperation.WaitHold), Is.False);
            Assert.That(writeOperation.TryRelease(PooledOperation.WriteHold), Is.False);
            Assert.That(writeOperation.RequestId, Is.EqualTo(5));
            Assert.That(writeOperation.TryFault(7, new ServiceResult(StatusCodes.BadTimeout)), Is.True,
                "An operation that is not pooled serves one request only, whatever id it is found under.");
        }

        private readonly ILogger m_logger =
            NUnitTelemetryContext.Create().CreateLogger<PooledWriteOperationTests>();

        /// <summary>
        /// Calls the internal members of the channel's protected operation type.
        /// </summary>
        private sealed class PooledOperation
        {
            public PooledOperation(ILogger logger)
                : this((ChannelAsyncOperation<int>)CreatePooledConstructor().Invoke([logger, TimeProvider.System]))
            {
            }

            private PooledOperation(ChannelAsyncOperation<int> operation)
            {
                Operation = operation;
            }

            public static int WaitHold => (int)s_type.GetField("kWaitHold", kFlags)!.GetValue(null)!;

            public static int WriteHold => (int)s_type.GetField("kWriteHold", kFlags)!.GetValue(null)!;

            public ChannelAsyncOperation<int> Operation { get; }

            public uint RequestId => (uint)s_type.GetProperty("RequestId", kFlags)!.GetValue(Operation)!;

            public IEncodeable? MessageBody => (IEncodeable?)s_type.GetProperty("MessageBody", kFlags)!.GetValue(Operation);

            public static PooledOperation CreateUnpooled(ILogger logger, uint requestId)
            {
                var operation = (ChannelAsyncOperation<int>)Activator.CreateInstance(
                    s_type, int.MaxValue, null, null, logger)!;
                s_type.GetProperty("RequestId", kFlags)!.SetValue(operation, requestId);
                return new PooledOperation(operation);
            }

            public bool TryRenew(uint requestId)
            {
                return Invoke<bool>("TryRenew", requestId, long.MaxValue);
            }

            public bool TryRelease(int hold)
            {
                return Invoke<bool>("TryRelease", hold);
            }

            public bool TryFault(uint requestId, ServiceResult error)
            {
                return Invoke<bool>("TryFault", requestId, true, error);
            }

            public bool TryCompleteResponse(uint requestId, IEncodeable response)
            {
                return Invoke<bool>("TryCompleteResponse", requestId, response);
            }

            public bool TimeOutIfExpired(uint requestId, long now)
            {
                MethodInfo method = s_type.GetMethod(
                    "TimeOutIfExpired", kFlags, null, [typeof(uint), typeof(long)], null)!;
                return (bool)method.Invoke(Operation, [requestId, now])!;
            }

            private T Invoke<T>(string name, params object[] arguments)
            {
                return (T)s_type.GetMethod(name, kFlags)!.Invoke(Operation, arguments)!;
            }

            private static ConstructorInfo CreatePooledConstructor()
            {
                return s_type.GetConstructor(kFlags, null, [typeof(ILogger), typeof(TimeProvider)], null)!;
            }

            private const BindingFlags kFlags =
                BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

            private static readonly Type s_type =
                typeof(UaSCUaBinaryChannel).GetNestedType("WriteOperation", BindingFlags.NonPublic)!;
        }
    }
}
