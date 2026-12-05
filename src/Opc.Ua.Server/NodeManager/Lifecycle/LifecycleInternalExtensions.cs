// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Server;

namespace Opc.Ua
{
    /// <summary>
    /// Exposes the server-internal members of the public lifecycle contracts to the server and its
    /// friend assemblies. Each member requires the built-in implementation of the contract.
    /// The class lives in the <c>Opc.Ua</c> namespace so that friend code in any nested namespace keeps
    /// the call syntax of the former public members without another using directive.
    /// </summary>
    internal static class LifecycleInternalExtensions
    {
        extension(INodeManagerLifecycle lifecycle)
        {
            /// <summary>
            /// Gets a snapshot of the live application registrations of the built-in lifecycle.
            /// </summary>
            /// <exception cref="NotSupportedException">The lifecycle is not the built-in one.</exception>
            internal ArrayOf<NodeManagerRegistration> Registrations
                => (lifecycle as INodeManagerCallbackLifecycle ?? throw NotBuiltIn(lifecycle)).Registrations;
        }

        extension(ILifecycleWriter writer)
        {
            /// <summary>
            /// Prepares typed immutable metadata for live owners without replacing their managers.
            /// </summary>
            /// <param name="images">The immutable generation-owned images.</param>
            /// <param name="cancellationToken">Cancels preparation.</param>
            /// <returns>The unpublished metadata unit.</returns>
            /// <exception cref="NotSupportedException">The writer is not the built-in one.</exception>
            internal ValueTask<IPreparedChanges> PrepareReadImagesAsync(
                ArrayOf<INodeManagerReadImage> images, CancellationToken cancellationToken = default)
                => (writer as IInternalLifecycleWriter ?? throw NotBuiltIn(writer))
                    .PrepareReadImagesAsync(images, cancellationToken);
        }

        extension(IPreparedChanges prepared)
        {
            /// <summary>
            /// Gets weak candidate registration snapshots in addition/replacement order.
            /// </summary>
            /// <exception cref="NotSupportedException">The prepared changes are not the built-in ones.</exception>
            internal ArrayOf<NodeManagerRegistrationSnapshot> Registrations => Internal(prepared).Registrations;

            /// <summary>
            /// Binds immutable metadata once per slot before consumption.
            /// </summary>
            /// <param name="slot">The slot that remains in the resulting view.</param>
            /// <param name="metadata">The generation-owned immutable image.</param>
            internal void SetMetadata(NodeManagerSlot slot, INodeManagerReadImage metadata)
                => Internal(prepared).SetMetadata(slot, metadata);

            /// <summary>
            /// Binds immutable metadata using its exact owner's registered slot.
            /// </summary>
            /// <param name="metadata">The candidate or unchanged live owner's immutable image.</param>
            internal void SetMetadata(INodeManagerReadImage metadata)
                => Internal(prepared).SetMetadata(metadata);

            /// <summary>
            /// Commits with a durable decision that can identify its own reservation when calling back into the host.
            /// </summary>
            /// <param name="decideAsync">The durable decision, called with its revocable context.</param>
            /// <param name="publishCommittedState">Optional application state to install after the routing swap.</param>
            /// <param name="cancellationToken">Cancels before publication.</param>
            /// <returns>The authoritative committed result.</returns>
            internal ValueTask<LifecycleResult> CommitWithDecisionAsync(
                Func<NodeManagerDecisionContext, CancellationToken, ValueTask> decideAsync,
                Action? publishCommittedState = null,
                CancellationToken cancellationToken = default)
                => Internal(prepared).CommitWithDecisionAsync(decideAsync, publishCommittedState, cancellationToken);

            /// <summary>
            /// Publishes in memory, rejecting re-entry from an active decision on the owning lifecycle.
            /// </summary>
            /// <param name="decisionContext">The context supplied to the durable decision.</param>
            /// <param name="cancellationToken">Cancels before publication.</param>
            /// <returns>The authoritative committed result.</returns>
            internal ValueTask<LifecycleResult> CommitInMemoryAsync(
                NodeManagerDecisionContext decisionContext,
                CancellationToken cancellationToken)
                => Internal(prepared).CommitInMemoryAsync(decisionContext, cancellationToken);

            /// <summary>
            /// Disposes the prepared changes, rejecting re-entry from an active decision on the owning lifecycle.
            /// </summary>
            /// <param name="decisionContext">The context supplied to the durable decision.</param>
            /// <returns>Completion of disposal.</returns>
            internal ValueTask DisposeAsync(NodeManagerDecisionContext decisionContext)
                => Internal(prepared).DisposeAsync(decisionContext);
        }

        private static IInternalPreparedChanges Internal(IPreparedChanges prepared)
        {
            return prepared as IInternalPreparedChanges ?? throw NotBuiltIn(prepared);
        }

        private static Exception NotBuiltIn(object? instance)
        {
            if (instance is null)
            {
                return new ArgumentNullException(nameof(instance));
            }
            return new NotSupportedException(
                $"{instance.GetType().Name} does not implement the server-internal lifecycle members.");
        }
    }
}
