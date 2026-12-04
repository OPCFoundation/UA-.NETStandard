// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Server;
using Opc.Ua.WotCon.Bindings;
using Opc.Ua.WotCon.Server.Registry;

namespace Opc.Ua.WotCon.Server.Materialization
{
    /// <summary>
    /// Optional graph-wide View preparation on the same owner as the live View host.
    /// It contributes to the coordinator's publication; it does not own a separate decision.
    /// </summary>
    public interface IWotPreparedViewProjectionHost : IWotViewProjectionHost
    {
        /// <summary>
        /// Gets whether the host can retain private View candidates and participate in one lifecycle batch.
        /// </summary>
        bool SupportsPreparedPublication { get; }

        /// <summary>
        /// Plans the complete remaining View graph from a captured committed image and requested changes.
        /// Shared children, role-keyed wrappers and every affected ancestor belong to the same candidate.
        /// Preparation must not mutate the currently live View image.
        /// </summary>
        /// <param name="updates">The View projection requests to plan.</param>
        /// <param name="removals">The View projection handles to remove.</param>
        /// <param name="expectedPublication">The expected publication.</param>
        /// <param name="cancellationToken">The cancellation token supplied by the caller.</param>
        ValueTask<IWotPreparedViewPublication> PrepareAsync(
            ArrayOf<WotViewProjectionRequest> updates,
            ArrayOf<WotViewProjectionHandle> removals,
            WotCommittedPublicationState expectedPublication,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Restores a committed canonical graph through the existing prepared publication owner.
    /// </summary>
    public interface IWotRecoverableViewProjectionHost : IWotPreparedViewProjectionHost
    {
        /// <summary>
        /// Prepares the exact durable graph without allocating new identities or advancing its tokens.
        /// Existing handles, when supplied, must belong to this host's current runtime image.
        /// </summary>
        /// <param name="committedPublication">The committed publication.</param>
        /// <param name="cancellationToken">The cancellation token supplied by the caller.</param>
        ValueTask<IWotPreparedViewPublication> PrepareRecoveryAsync(
            WotCommittedPublicationState committedPublication,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Owns a graph-wide private View participant until C1 publishes or aborts its aggregate batch.
    /// </summary>
    public interface IWotPreparedViewPublication : IAsyncDisposable
    {
        /// <summary>
        /// Gets the ordered lifecycle changes contributed to the aggregate batch.
        /// </summary>
        ArrayOf<LifecycleChange> Changes { get; }

        /// <summary>
        /// Acknowledges the coordinator's committed publication through non-failing, non-I/O bookkeeping.
        /// It cannot allocate generations, change live Nodes, or make another persistence decision.
        /// Disposal must not undo the acknowledged publication.
        /// </summary>
        /// <param name="publication">The WoT committed publication state.</param>
        void OnPublished(WotCommittedPublicationState publication);
    }

    /// <summary>
    /// Binds the prepared NodeManager generations of a custom View participant. Implement it next to
    /// <see cref="IWotPreparedViewPublication"/> when a custom <see cref="IWotPreparedViewProjectionHost"/>
    /// supports prepared publication.
    /// </summary>
    public interface IWotPreparedViewSlotBinding
    {
        /// <summary>
        /// Binds the addition/replacement candidates after aggregate preparation, in the order of
        /// <see cref="IWotPreparedViewPublication.Changes"/>. Each snapshot names the target slot, the
        /// generation the candidate publishes as, and the prepared NodeManager. Nothing is published yet.
        /// Returns a complete candidate graph and all affected Resources, not only the selected parents.
        /// No live mutation or durable publication occurs here.
        /// </summary>
        /// <param name="candidates">The prepared View candidates.</param>
        WotPreparedViewGraphState BindPreparedSlots(ArrayOf<NodeManagerSlotSnapshot> candidates);
    }

    /// <summary>
    /// Binds the server-internal registrations of a prepared View participant. The built-in View host
    /// implements it next to <see cref="IWotPreparedViewPublication"/>.
    /// </summary>
    internal interface IWotPreparedViewRegistrationBinding
    {
        /// <summary>
        /// Binds the corresponding addition/replacement registrations after aggregate preparation.
        /// Returns a complete candidate graph and all affected Resources, not only the selected parents.
        /// No live mutation or durable publication occurs here.
        /// </summary>
        WotPreparedViewGraphState BindPreparedRegistrations(ArrayOf<NodeManagerRegistration> registrations);
    }

    /// <summary>
    /// Supplies immutable membership metadata from a prepared canonical View NodeManager generation.
    /// Implementations retain this image while captured operations drain after retirement.
    /// </summary>
    public interface IWotCanonicalViewReadImage
    {
        /// <summary>
        /// Gets the full membership digest of an active logical projection Resource in this image.
        /// The lookup must not consult a newer global registry or mutate publication state.
        /// </summary>
        /// <param name="resourceNodeId">The local NodeId of the logical Resource.</param>
        /// <param name="digest">The full membership digest when the Resource is active in this image.</param>
        /// <returns>Whether this image contains an active canonical projection for the Resource.</returns>
        bool TryGetMembershipDigest(NodeId resourceNodeId, out ByteString digest);
    }

    /// <summary>
    /// The immutable runtime image of one authoritative materialization decision.
    /// Constructing this value does not publish it; only the coordinator advances the active image.
    /// </summary>
    public sealed class WotCommittedPublicationState
    {
        /// <summary>
        /// Initializes an immutable committed image.
        /// </summary>
        /// <param name="registrySnapshot">The registry snapshot used to initialize the instance.</param>
        /// <param name="views">The views used to initialize the instance.</param>
        /// <param name="activeBindingPlans">The active binding plans used to initialize the instance.</param>
        public WotCommittedPublicationState(
            WotRegistrySnapshot registrySnapshot,
            ArrayOf<WotViewProjectionHandle> views = default,
            ArrayOf<WotBindingPlan> activeBindingPlans = default)
        {
            RegistrySnapshot = registrySnapshot ?? throw new ArgumentNullException(nameof(registrySnapshot));
            Views = views.IsNull ? ArrayOf<WotViewProjectionHandle>.Empty : [.. views];
            m_activeBindingPlans = CopyBindingPlans(activeBindingPlans);
        }

        /// <summary>
        /// Gets the registry snapshot committed with this runtime image.
        /// </summary>
        public WotRegistrySnapshot RegistrySnapshot { get; }

        /// <summary>
        /// Gets the materialization generation from the authoritative registry snapshot.
        /// </summary>
        public uint RefreshGeneration => RegistrySnapshot.RefreshGeneration;

        /// <summary>
        /// Gets the complete current View image, excluding retired-only owners.
        /// </summary>
        public ArrayOf<WotViewProjectionHandle> Views { get; }

        /// <summary>
        /// Gets the actual plans of current committed execution owners, not registered capabilities.
        /// Mutable capability descriptors are returned as detached snapshots.
        /// </summary>
        public ArrayOf<WotBindingPlan> ActiveBindingPlans => CopyBindingPlans(m_activeBindingPlans);

        private static ArrayOf<WotBindingPlan> CopyBindingPlans(ArrayOf<WotBindingPlan> plans)
        {
            if (plans.IsNull)
            {
                return ArrayOf<WotBindingPlan>.Empty;
            }
            return plans.ConvertAll(plan =>
            {
                _ = plan ?? throw new ArgumentException("A binding plan cannot be null.", nameof(plans));
                return new WotBindingPlan(
                    plan.ResourceXid,
                    [.. plan.Capabilities.Select(capability => CoreUtils.Clone(capability) ??
                        throw new ArgumentException("A binding capability cannot be null.", nameof(plans)))],
                    plan.CompiledForms,
                    plan.UnsupportedForms,
                    plan.Diagnostics)
                    .WithProjectedAffordances(plan.ProjectedAffordances)
                    .WithDeclarationContext(plan.IsDeclarationContext);
            });
        }

        private readonly ArrayOf<WotBindingPlan> m_activeBindingPlans;
    }

    /// <summary>
    /// A complete private View graph and its resource-level publication footprint.
    /// Canonical graph validation and serialization belong to the View planner.
    /// </summary>
    public sealed class WotPreparedViewGraphState
    {
        /// <summary>
        /// Initializes a private graph result. Empty graph bytes explicitly clear the graph;
        /// Null is not a complete candidate.
        /// </summary>
        /// <param name="canonicalViewGraphState">
        /// The canonical view graph state used to initialize the instance.
        /// </param>
        /// <param name="views">The views used to initialize the instance.</param>
        /// <param name="affectedResourceXids">The affected resource xids used to initialize the instance.</param>
        public WotPreparedViewGraphState(
            ByteString canonicalViewGraphState,
            ArrayOf<WotViewProjectionHandle> views,
            ArrayOf<string> affectedResourceXids)
            : this(canonicalViewGraphState, views, affectedResourceXids, default)
        {
        }

        /// <summary>
        /// Initializes a private graph with the namespace mapping used by its local NodeIds.
        /// </summary>
        /// <param name="canonicalViewGraphState">
        /// The canonical view graph state used to initialize the instance.
        /// </param>
        /// <param name="views">The views used to initialize the instance.</param>
        /// <param name="affectedResourceXids">The affected resource xids used to initialize the instance.</param>
        /// <param name="capturedNamespaceUris">The captured namespace URIs used to initialize the instance.</param>
        public WotPreparedViewGraphState(
            ByteString canonicalViewGraphState,
            ArrayOf<WotViewProjectionHandle> views,
            ArrayOf<string> affectedResourceXids,
            ArrayOf<string> capturedNamespaceUris)
        {
            if (canonicalViewGraphState.IsNull)
            {
                throw new ArgumentException("A complete graph image is required.", nameof(canonicalViewGraphState));
            }
            var identities = new HashSet<string>(StringComparer.Ordinal);
            foreach (string xid in affectedResourceXids)
            {
                if (string.IsNullOrWhiteSpace(xid) || !identities.Add(xid))
                {
                    throw new ArgumentException(
                        "Affected Resources must have unique, non-empty Xids.", nameof(affectedResourceXids));
                }
            }
            CanonicalViewGraphState = ByteString.From(canonicalViewGraphState.Span.ToArray());
            Views = views.IsNull ? ArrayOf<WotViewProjectionHandle>.Empty : [.. views];
            AffectedResourceXids = affectedResourceXids.IsNull ? ArrayOf<string>.Empty : [.. affectedResourceXids];
            CapturedNamespaceUris = capturedNamespaceUris.IsNull ? ArrayOf<string>.Empty : [.. capturedNamespaceUris];
        }

        /// <summary>
        /// Gets the complete portable canonical graph candidate.
        /// </summary>
        public ByteString CanonicalViewGraphState { get; }

        /// <summary>
        /// Gets the complete resulting View handle image, including unchanged shared Views.
        /// </summary>
        public ArrayOf<WotViewProjectionHandle> Views { get; }

        /// <summary>
        /// Gets every affected Resource, including changed ancestors and retired Views.
        /// </summary>
        public ArrayOf<string> AffectedResourceXids { get; }

        /// <summary>
        /// Gets the private mapping used by the candidate's local NodeIds.
        /// These namespaces need not have been allocated in the serving image.
        /// </summary>
        public ArrayOf<string> CapturedNamespaceUris { get; }
    }
}
