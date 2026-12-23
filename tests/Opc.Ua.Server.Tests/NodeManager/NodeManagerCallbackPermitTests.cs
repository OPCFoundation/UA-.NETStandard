// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests.NodeManager
{
    /// <summary>
    /// Verifies explicit callback capabilities and their lifetime.
    /// </summary>
    [TestFixture]
    [Category("Server")]
    [Category("NodeManagerLifecycle")]
    [Parallelizable(ParallelScope.All)]
    public sealed class NodeManagerCallbackPermitTests
    {
        /// <summary>
        /// A nested permit names its parent explicitly; either can close without revoking the other.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task NestedPermitClosesIndependentlyOfItsParentAsync(bool closeParentFirst)
        {
            var parent = new NodeManagerCallbackPermit(NodeManagerAdmissionCapability.ServerLifecycle);
            var child = new NodeManagerCallbackPermit(NodeManagerAdmissionCapability.AddressSpaceMutation, parent);
            try
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(child.Previous, Is.SameAs(parent));
                    Assert.That(child.Capabilities, Is.EqualTo(NodeManagerAdmissionCapability.AddressSpaceMutation));
                    Assert.That(parent.Capabilities, Is.EqualTo(NodeManagerAdmissionCapability.ServerLifecycle));
                    Assert.That(child.IsActive, Is.True);
                    Assert.That(parent.IsActive, Is.True);
                }
                NodeManagerCallbackPermit closed = closeParentFirst ? parent : child;
                NodeManagerCallbackPermit remaining = closeParentFirst ? child : parent;
                await closed.DisposeAsync().ConfigureAwait(false);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(closed.IsActive, Is.False);
                    Assert.That(remaining.IsActive, Is.True);
                }
                using NodeManagerCallbackPermit.Borrow? borrow = remaining.TryBorrow(remaining.Capabilities);
                Assert.That(borrow, Is.Not.Null);
            }
            finally
            {
                await child.DisposeAsync().ConfigureAwait(false);
                await parent.DisposeAsync().ConfigureAwait(false);
            }
            Assert.That(parent.IsActive, Is.False);
            Assert.That(child.IsActive, Is.False);
        }

        /// <summary>
        /// A callback context captured beyond the callback loses its permit's authority when the permit closes.
        /// </summary>
        [Test]
        public async Task CapturedCallbackContextLosesPermitAuthorityAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            CancellationToken cancellationToken = timeout.Token;
            var permit = new NodeManagerCallbackPermit(
                NodeManagerAdmissionCapability.ServerLifecycle | NodeManagerAdmissionCapability.AddressSpaceMutation);
            using var request = new OperationContext(
                new RequestHeader(), null, RequestType.CloseSession, RequestLifetime.None);
            var callbackContext = new OperationContext(request, permit);
            var captured = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<(bool ActiveBefore, bool ActiveAfter, bool Borrowed)> escaped = Task.Run(async () =>
            {
                NodeManagerCallbackPermit? inherited = callbackContext.Execution.NodeManagerCallbackPermit;
                bool activeBefore = inherited is { IsActive: true };
                captured.TrySetResult(true);
                await release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                using NodeManagerCallbackPermit.Borrow? borrow =
                    inherited?.TryBorrow(NodeManagerAdmissionCapability.AddressSpaceMutation);
                return (activeBefore, inherited is { IsActive: true }, borrow is not null);
            }, cancellationToken);
            try
            {
                await captured.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                await permit.DisposeAsync().ConfigureAwait(false);
                callbackContext.Dispose();
                Assert.That(callbackContext.Execution.NodeManagerCallbackPermit, Is.Null);
            }
            finally
            {
                release.TrySetResult(true);
                callbackContext.Dispose();
                await permit.DisposeAsync().ConfigureAwait(false);
            }
            (bool activeBefore, bool activeAfter, bool borrowed) =
                await escaped.WaitAsync(cancellationToken).ConfigureAwait(false);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(activeBefore, Is.True);
                Assert.That(activeAfter, Is.False);
                Assert.That(borrowed, Is.False);
            }
        }

        /// <summary>
        /// Closing a callback revokes new borrows but drains all capabilities already admitted.
        /// </summary>
        [Test]
        public async Task ClosingPermitDrainsPreviouslyBorrowedCapabilitiesAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var permit = new NodeManagerCallbackPermit(
                NodeManagerAdmissionCapability.ServerLifecycle | NodeManagerAdmissionCapability.AddressSpaceMutation);
            NodeManagerCallbackPermit.Borrow? borrowed = null;
            NodeManagerCallbackPermit.Borrow? late = null;
            try
            {
                borrowed = permit.TryBorrow(
                    NodeManagerAdmissionCapability.AddressSpaceMutation |
                    NodeManagerAdmissionCapability.ServerLifecycle);
                Assert.That(borrowed, Is.Not.Null);

                ValueTask closing = permit.DisposeAsync();
                Assert.That(permit.IsActive, Is.False);
                Assert.That(closing.IsCompleted, Is.False);
                late = permit.TryBorrow(NodeManagerAdmissionCapability.AddressSpaceMutation);
                Assert.That(late, Is.Null);

                borrowed!.Dispose();
                borrowed.Dispose();
                await closing.AsTask().WaitAsync(timeout.Token).ConfigureAwait(false);
                Assert.That(permit.IsActive, Is.False);
            }
            finally
            {
                borrowed?.Dispose();
                late?.Dispose();
                await permit.DisposeAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Sibling operations take turns borrowing the callback's complete admission.
        /// </summary>
        [Test]
        public async Task SiblingBorrowsAreSerializedAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var permit = new NodeManagerCallbackPermit(
                NodeManagerAdmissionCapability.ServerLifecycle | NodeManagerAdmissionCapability.AddressSpaceMutation);
            NodeManagerCallbackPermit.Borrow? first = null;
            Task<NodeManagerCallbackPermit.Borrow?>? pending = null;
            try
            {
                first = permit.TryBorrow(NodeManagerAdmissionCapability.AddressSpaceMutation);
                Assert.That(first, Is.Not.Null);
                Assert.That(first!.Capabilities, Is.EqualTo(permit.Capabilities));
                pending = permit.BorrowAsync(
                    NodeManagerAdmissionCapability.ServerLifecycle, timeout.Token).AsTask();
                Assert.That(pending.IsCompleted, Is.False);

                first.Dispose();
                first = null;
                using NodeManagerCallbackPermit.Borrow? second =
                    await pending.WaitAsync(timeout.Token).ConfigureAwait(false);
                pending = null;
                Assert.That(second, Is.Not.Null);
                Assert.That(second!.Capabilities, Is.EqualTo(permit.Capabilities));
            }
            finally
            {
                await DisposePendingBorrowAsync(first, pending).ConfigureAwait(false);
                await permit.DisposeAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// A queued sibling cannot enter after the callback revokes its admission.
        /// </summary>
        [Test]
        public async Task ClosingPermitRejectsQueuedBorrowAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var permit = new NodeManagerCallbackPermit(NodeManagerAdmissionCapability.AddressSpaceMutation);
            NodeManagerCallbackPermit.Borrow? first = null;
            Task<NodeManagerCallbackPermit.Borrow?>? pending = null;
            try
            {
                first = permit.TryBorrow(NodeManagerAdmissionCapability.AddressSpaceMutation);
                Assert.That(first, Is.Not.Null);
                pending = permit.BorrowAsync(
                    NodeManagerAdmissionCapability.AddressSpaceMutation, timeout.Token).AsTask();
                Assert.That(pending.IsCompleted, Is.False);
                ValueTask closing = permit.DisposeAsync();
                Assert.That(closing.IsCompleted, Is.False);

                first!.Dispose();
                first = null;
                await closing.AsTask().WaitAsync(timeout.Token).ConfigureAwait(false);
                using NodeManagerCallbackPermit.Borrow? rejected =
                    await pending.WaitAsync(timeout.Token).ConfigureAwait(false);
                pending = null;
                Assert.That(rejected, Is.Null);
            }
            finally
            {
                await DisposePendingBorrowAsync(first, pending).ConfigureAwait(false);
                await permit.DisposeAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Releases borrows left by an interrupted assertion before closing their callback permit.
        /// </summary>
        private static async Task DisposePendingBorrowAsync(
            NodeManagerCallbackPermit.Borrow? first,
            Task<NodeManagerCallbackPermit.Borrow?>? pending)
        {
            first?.Dispose();
            if (pending is not null)
            {
                using NodeManagerCallbackPermit.Borrow? remaining =
                    await pending.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }
        }
    }
}
