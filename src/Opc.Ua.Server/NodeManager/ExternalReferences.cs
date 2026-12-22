// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;

namespace Opc.Ua.Server
{
    /// <summary>
    /// One reference a node manager declares on a node another node manager owns.
    /// </summary>
    /// <param name="SourceId">The node of the other node manager the reference starts at.</param>
    /// <param name="ReferenceTypeId">The reference type.</param>
    /// <param name="IsInverse">Whether the reference is inverse as seen from the source.</param>
    /// <param name="TargetId">The target, usually a node of the declaring node manager.</param>
    public readonly record struct ExternalReference(
        NodeId SourceId,
        NodeId ReferenceTypeId,
        bool IsInverse,
        ExpandedNodeId TargetId);

    /// <summary>
    /// The references a node manager declares on nodes other node managers own: the half
    /// of a two-way reference that lives on the other side of a node manager boundary.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The host hands every node manager a set of its own in
    /// <see cref="IAsyncNodeManager.CreateAddressSpaceAsync"/>, tagged with
    /// <see cref="Publisher"/>, and delivers the declared references to the owners of the
    /// sources with <see cref="IAsyncNodeManager.AddReferencesAsync"/>.
    /// <see cref="MasterNodeManager.GetDeclaredReferences"/> returns what a node manager
    /// declared.
    /// </para>
    /// <para>
    /// Declaring a reference twice is allowed; the owner of the source adds it once.
    /// </para>
    /// <para>
    /// Not thread safe: one activation fills a set, the host reads it afterwards.
    /// </para>
    /// </remarks>
    public sealed class ExternalReferences
    {
        /// <summary>
        /// Creates an empty set.
        /// </summary>
        /// <param name="publisher">
        /// The node manager that declares the references, or <c>null</c> for a set merged
        /// from several node managers.
        /// </param>
        public ExternalReferences(IAsyncNodeManager? publisher = null)
            : this(new Dictionary<NodeId, IList<IReference>>(), publisher)
        {
        }

        /// <summary>
        /// Wraps references keyed by source; the set and the dictionary share their content.
        /// </summary>
        internal ExternalReferences(
            IDictionary<NodeId, IList<IReference>> references,
            IAsyncNodeManager? publisher)
        {
            Map = references;
            Publisher = publisher;
        }

        /// <summary>
        /// Wraps references keyed by source, for hosts that keep them in a dictionary. The
        /// set and the dictionary share their content.
        /// </summary>
        /// <param name="references">The references by source NodeId.</param>
        /// <exception cref="ArgumentNullException"><paramref name="references"/> is <c>null</c>.</exception>
        public static implicit operator ExternalReferences(
            Dictionary<NodeId, IList<IReference>> references)
        {
            return FromDictionary(references);
        }

        /// <summary>
        /// Wraps references keyed by source, for hosts that keep them in a dictionary. The
        /// set and the dictionary share their content.
        /// </summary>
        /// <param name="references">The references by source NodeId.</param>
        /// <exception cref="ArgumentNullException"><paramref name="references"/> is <c>null</c>.</exception>
        public static ExternalReferences FromDictionary(IDictionary<NodeId, IList<IReference>> references)
        {
            return new ExternalReferences(
                references ?? throw new ArgumentNullException(nameof(references)),
                null);
        }

        /// <summary>
        /// The node manager that declared the references, or <c>null</c> for a set merged
        /// from several node managers.
        /// </summary>
        public IAsyncNodeManager? Publisher { get; }

        /// <summary>
        /// The nodes references are declared on.
        /// </summary>
        public IEnumerable<NodeId> Sources => Map.Keys;

        /// <summary>
        /// Every declared reference, grouped by source.
        /// </summary>
        public IEnumerable<ExternalReference> Declared
        {
            get
            {
                foreach (KeyValuePair<NodeId, IList<IReference>> source in Map)
                {
                    foreach (IReference reference in source.Value)
                    {
                        yield return new ExternalReference(
                            source.Key,
                            reference.ReferenceTypeId,
                            reference.IsInverse,
                            reference.TargetId);
                    }
                }
            }
        }

        /// <summary>
        /// The references declared on <paramref name="sourceId"/>; empty when there are none.
        /// </summary>
        /// <param name="sourceId">The node the references start at.</param>
        public IEnumerable<IReference> GetReferences(NodeId sourceId)
        {
            return Map.TryGetValue(sourceId, out IList<IReference>? references) ? references : [];
        }

        /// <summary>
        /// Declares a reference on a node of another node manager.
        /// </summary>
        /// <param name="sourceId">The node of the other node manager.</param>
        /// <param name="referenceTypeId">The reference type.</param>
        /// <param name="isInverse">Whether the reference is inverse as seen from the source.</param>
        /// <param name="targetId">The target, usually a node of the declaring node manager.</param>
        public void Add(NodeId sourceId, NodeId referenceTypeId, bool isInverse, ExpandedNodeId targetId)
        {
            Add(sourceId, new NodeStateReference(referenceTypeId, isInverse, targetId));
        }

        /// <summary>
        /// Declares a reference on a node of another node manager.
        /// </summary>
        /// <param name="sourceId">The node of the other node manager.</param>
        /// <param name="reference">The reference as seen from the source.</param>
        /// <exception cref="ArgumentNullException"><paramref name="reference"/> is <c>null</c>.</exception>
        public void Add(NodeId sourceId, IReference reference)
        {
            if (reference == null)
            {
                throw new ArgumentNullException(nameof(reference));
            }
            if (!Map.TryGetValue(sourceId, out IList<IReference>? references))
            {
                Map[sourceId] = references = [];
            }
            references.Add(reference);
        }

        /// <summary>
        /// The references keyed by source, for the host and the in-memory implementation.
        /// </summary>
        internal IDictionary<NodeId, IList<IReference>> Map { get; }
    }
}
