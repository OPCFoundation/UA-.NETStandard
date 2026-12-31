// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Server;
using Opc.Ua.Server.RuntimeNodeSet;
using Opc.Ua.WotCon.Bindings;

namespace Opc.Ua.WotCon.Server.Materialization
{
    /// <summary>
    /// The production <see cref="IWotProjectionHost"/> that projects WoT closures
    /// onto the live server through the public NodeManager lifecycle. First
    /// activation prepares an addition; updates prepare a replacement transaction,
    /// migrating compatible monitored items and invalidating items unavailable
    /// in the replacement. The previous generation is not retained for future
    /// requests or continuations. The stable WoT registry NodeManager is never
    /// touched.
    /// </summary>
    public sealed partial class LifecycleWotProjectionHost : IWotReadinessProjectionHost
    {
        /// <summary>
        /// Initializes a new host over the supplied lifecycle.
        /// </summary>
        /// <param name="lifecycle">The node manager lifecycle to project onto.</param>
        /// <param name="runtimeFactory">
        /// The optional projection binding runtime factory. When supplied, each
        /// runtime NodeSet generation created for a document that carries
        /// prepared binding work in <see cref="WotProjectionDocument.BindingPlans"/> owns its own
        /// binding runtime: it is created after the NodeSet is imported (via
        /// <see cref="RuntimeNodeSetOptions.ConfigureAsync"/>) and disposed with
        /// the generation. When <c>null</c>, no binding runtime is wired (the
        /// NodeSet is materialized as data only). The stock factory skips data-only
        /// plans that need no fluent configuration or default namespace. Custom
        /// factories retain their configuration callback for every generation.
        /// </param>
        public LifecycleWotProjectionHost(
            INodeManagerLifecycle lifecycle,
            IWotProjectionBindingRuntimeFactory? runtimeFactory = null)
        {
            m_lifecycle = lifecycle ?? throw new ArgumentNullException(nameof(lifecycle));
            m_runtimeFactory = runtimeFactory;
        }

        /// <inheritdoc/>
        /// <param name="document">The WoT projection document.</param>
        /// <param name="cancellationToken">The cancellation token supplied by the caller.</param>
        public ValueTask<WotProjectionHandle> AddAsync(
            WotProjectionDocument document,
            CancellationToken cancellationToken = default)
        {
            return CommitProjectionAsync(
                WotProjectionChange.Add(document), cancellationToken);
        }

        /// <inheritdoc/>
        /// <param name="current">The WoT projection handle.</param>
        /// <param name="document">The WoT projection document.</param>
        /// <param name="cancellationToken">The cancellation token supplied by the caller.</param>
        public ValueTask<WotProjectionHandle> ShadowReloadAsync(
            WotProjectionHandle current,
            WotProjectionDocument document,
            CancellationToken cancellationToken = default)
        {
            return CommitProjectionAsync(
                current?.Registration is NodeManagerProjectionRegistration
                    ? WotProjectionChange.Replace(current, document)
                    : WotProjectionChange.Add(document),
                cancellationToken);
        }

        /// <inheritdoc/>
        /// <param name="current">The WoT projection handle.</param>
        /// <param name="document">The WoT projection document.</param>
        /// <param name="cancellationToken">The cancellation token supplied by the caller.</param>
        public ValueTask<WotProjectionHandle> ImmediateReloadAsync(
            WotProjectionHandle current,
            WotProjectionDocument document,
            CancellationToken cancellationToken = default)
        {
            return CommitProjectionAsync(
                current?.Registration is NodeManagerProjectionRegistration
                    ? WotProjectionChange.Replace(current, document, WotProjectionRetirementPolicy.Invalidate)
                    : WotProjectionChange.Add(document),
                cancellationToken);
        }

        /// <inheritdoc/>
        public async ValueTask<LifecycleResult?> RemoveAsync(
            WotProjectionHandle handle,
            CancellationToken cancellationToken = default)
        {
            if (m_lifecycle.IsShuttingDown)
            {
                return null;
            }

            return await CommitStandaloneAsync(
                [WotProjectionChange.Remove(handle)],
                static async prepared =>
                {
                    LifecycleResult result = prepared.Result!;
                    try
                    {
                        await result.Retired.ConfigureAwait(false);
                    }
                    catch (Exception failure) when (failure is not OutOfMemoryException)
                    {
                        // The committed result retains the original faulted retirement task; removal must not be
                        // replayed.
                        return result;
                    }
                    return result;
                },
                cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Publishes the runtime and registration in the same prepared transaction before readiness.
        /// </summary>
        private ValueTask<WotProjectionHandle> CommitProjectionAsync(
            WotProjectionChange change,
            CancellationToken cancellationToken)
        {
            return CommitStandaloneAsync(
                [change],
                static prepared => new ValueTask<WotProjectionHandle>(CreateCommittedHandle(prepared)),
                cancellationToken);
        }

        /// <summary>
        /// Prepares and commits standalone changes, preparing them again when a concurrent
        /// serving-state write invalidated the candidate before anything was published.
        /// </summary>
        /// <remarks>
        /// Other server components write references of nodes that a projection also edits. The
        /// registry projection, for example, adds Version nodes to a logical Resource node in the
        /// background after a registry change, while a projection adds or removes its reference
        /// on that node. The lifecycle then rejects the reservation with a
        /// <see cref="NodeManagerLifecycleConflictException"/>, nothing is published, and the
        /// changes are prepared again from the live serving state. Every attempt prepares on the
        /// writer captured before the first one, so a competing publication at any point, including
        /// candidate disposal and the delay between attempts, fails the operation with the conflict:
        /// a stale capture is never rebased onto a newer address-space revision.
        /// </remarks>
        /// <typeparam name="TResult">The result produced from the committed publication.</typeparam>
        /// <param name="changes">The projection changes to prepare and commit.</param>
        /// <param name="completeAsync">Produces the result from the committed publication.</param>
        /// <param name="cancellationToken">The cancellation token supplied by the caller.</param>
        private async ValueTask<TResult> CommitStandaloneAsync<TResult>(
            ArrayOf<WotProjectionChange> changes,
            Func<PreparedPublication, ValueTask<TResult>> completeAsync,
            CancellationToken cancellationToken)
        {
            // Capture once: the writer keeps the original revision evidence and owns the cleanup of
            // every candidate it prepared until it is disposed.
            ILifecycleWriter writer = await m_lifecycle.CaptureChanges().BeginAsync(cancellationToken)
                .ConfigureAwait(false);
            await using (writer.ConfigureAwait(false))
            {
                for (int attempt = 1; ; attempt++)
                {
                    PreparedPublication prepared = await PrepareCoreAsync(
                        changes, null, writer, null, cancellationToken).ConfigureAwait(false);
                    NodeManagerLifecycleConflictException? conflict;
                    await using (prepared.ConfigureAwait(false))
                    {
                        conflict = await TryCommitAsync(
                            prepared, writer, attempt < kMaxConflictAttempts, cancellationToken)
                            .ConfigureAwait(false);
                        if (conflict is null)
                        {
                            return await completeAsync(prepared).ConfigureAwait(false);
                        }
                    }
                    // Let the concurrent writer finish before preparing again from the live serving state.
                    await Task.Delay(TimeSpan.FromMilliseconds(10 * attempt), cancellationToken)
                        .ConfigureAwait(false);
                    if (!writer.IsCurrent)
                    {
                        // A competing publication committed after the conflict: report the conflict
                        // instead of preparing the operation against the newer address space.
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(conflict).Throw();
                    }
                }
            }
        }

        /// <summary>
        /// Commits a prepared publication, returning the conflict when it may be prepared again
        /// because the conflict rejected it before anything was published while the writer's
        /// captured address-space revision is still current. A stale capture behind a competing
        /// publication is rejected, never rebased onto the newer address space.
        /// </summary>
        private static async ValueTask<NodeManagerLifecycleConflictException?> TryCommitAsync(
            PreparedPublication prepared,
            ILifecycleWriter writer,
            bool canRetry,
            CancellationToken cancellationToken)
        {
            try
            {
                await prepared.CommitAsync(null, static () => { }, cancellationToken).ConfigureAwait(false);
                return null;
            }
            catch (NodeManagerLifecycleConflictException conflict) when (
                canRetry && !prepared.IsCommitted && writer.IsCurrent)
            {
                return conflict;
            }
        }

        private static WotProjectionHandle CreateCommittedHandle(PreparedPublication prepared)
        {
            WotProjectionHandle candidate = prepared.Projections[0];
            return new WotProjectionHandle(
                candidate.ClosureKey,
                candidate.Generation,
                candidate.Registration,
                candidate.RootNodeIds,
                candidate.MaterializedNodeCount,
                prepared.CleanupFailure is { } failure
                    ? "The projection is active, but reconciliation is pending: " + failure.Message
                    : string.Empty);
        }

        /// <summary>
        /// Rejects stale exact-generation handles before preparing on captured writer evidence.
        /// </summary>
        /// <param name="registration">The exact owner retained by the WoT handle.</param>
        private static void RequireCurrent(NodeManagerRegistration registration)
        {
            if (!registration.Slot.TryGetCurrent(out NodeManagerSlotSnapshot current) ||
                !ReferenceEquals(current.NodeManager, registration.NodeManager))
            {
                throw new InvalidOperationException("The projection handle no longer identifies the current owner.");
            }
        }

        private RuntimeNodeSetOptions BuildOptions(WotProjectionDocument document)
        {
            var sources = new RuntimeNodeSetSource[document.Sources.Length];
            for (int i = 0; i < document.Sources.Length; i++)
            {
                WotProjectionSource source = document.Sources[i];
                byte[] xml = source.NodeSetXml;
                var uris = new ArrayOf<string>(source.ModelNamespaceUris.ToArray());
                sources[i] = RuntimeNodeSetSource.FromStream(
                    source.Name,
                    _ => new ValueTask<Stream>(new MemoryStream(xml, writable: false)),
                    uris);
            }
            var options = new RuntimeNodeSetOptions
            {
                Sources = new ArrayOf<RuntimeNodeSetSource>(sources),
                DefaultNamespaceUri = document.DefaultNamespaceUri
            };
            if (m_runtimeFactory is { } runtimeFactory &&
                (runtimeFactory is not WotProjectionBindingRuntimeFactory ||
                    document.BindingPlans.Contains(plan => plan is not null &&
                        (!plan.CompiledForms.IsEmpty ||
                         !plan.ProjectedAffordances.IsEmpty ||
                         !plan.UnsupportedForms.IsEmpty))))
            {
                ArrayOf<WotBindingPlan> bindingPlans = document.BindingPlans;
                options.ConfigureAsync = (builder, cancellationToken)
                    => runtimeFactory.CreateAsync(builder, bindingPlans, cancellationToken);
            }
            return options;
        }

        /// <summary>The prepare-and-commit attempts made when concurrent serving writes conflict.</summary>
        private const int kMaxConflictAttempts = 5;

        private readonly INodeManagerLifecycle m_lifecycle;
        private readonly IWotProjectionBindingRuntimeFactory? m_runtimeFactory;

        /// <summary>
        /// Carries the lifecycle registration owned by this host through the
        /// host-agnostic <see cref="WotProjectionHandle"/>.
        /// </summary>
        private sealed class NodeManagerProjectionRegistration : IWotProjectionRegistration
        {
            public NodeManagerProjectionRegistration(NodeManagerRegistration registration)
            {
                Registration = registration;
            }

            public Guid Id => Registration.Id;

            public NodeManagerRegistration Registration { get; }
        }
    }
}
