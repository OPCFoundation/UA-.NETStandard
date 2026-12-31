// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace Opc.Ua.Server
{
    /// <summary>
    /// A concurrent node index with reference-identity conditional mutations.
    /// </summary>
    /// <remarks>
    /// Every write creates a distinct entry, so removing or updating a captured node cannot
    /// remove a different node that has since been stored under the same NodeId, even when
    /// the two nodes compare equal. When the index belongs to a hosted node manager, writes
    /// cannot displace or shadow a retained node. Value factories run outside the write guard.
    /// </remarks>
    public sealed class PredefinedNodeDictionary :
        IDictionary<NodeId, NodeState>,
        IReadOnlyDictionary<NodeId, NodeState>
    {
        /// <summary>
        /// Creates an independent node index.
        /// </summary>
        public PredefinedNodeDictionary()
        {
        }

        /// <summary>
        /// Creates a manager's predefined index. The host may bind after the manager is constructed.
        /// </summary>
        internal PredefinedNodeDictionary(AsyncCustomNodeManager owner)
        {
            m_owner = owner;
        }

        /// <summary>
        /// Gets or replaces the node indexed by the specified NodeId.
        /// </summary>
        // NodeId is the existing dictionary key contract, not an ordinal position.
        // TODO: Remove this exception when CA1043 supports NodeId-keyed dictionaries.
        [SuppressMessage("Design", "CA1043:Use Integral Or String Argument For Indexers",
            Justification = "The index implements the existing NodeId-keyed dictionary contract.")]
        public NodeState this[NodeId key]
        {
            get => m_entries[key].Node;
            set => AddOrReplace(key, value);
        }

        /// <summary>
        /// Gets a snapshot of the indexed NodeIds.
        /// </summary>
        public ICollection<NodeId> Keys => m_entries.Keys;

        /// <summary>
        /// Gets a snapshot of the indexed nodes.
        /// </summary>
        public ICollection<NodeState> Values
        {
            get
            {
                KeyValuePair<NodeId, Entry>[] entries = m_entries.ToArray();
                var nodes = new NodeState[entries.Length];
                for (int ii = 0; ii < entries.Length; ii++)
                {
                    nodes[ii] = entries[ii].Value.Node;
                }
                return nodes;
            }
        }

        /// <summary>
        /// Gets the number of indexed nodes.
        /// </summary>
        public int Count => m_entries.Count;

        /// <summary>
        /// Gets whether the index contains no nodes.
        /// </summary>
        public bool IsEmpty => m_entries.IsEmpty;

        /// <inheritdoc/>
        public bool IsReadOnly => false;

        /// <inheritdoc/>
        IEnumerable<NodeId> IReadOnlyDictionary<NodeId, NodeState>.Keys => Keys;

        /// <inheritdoc/>
        IEnumerable<NodeState> IReadOnlyDictionary<NodeId, NodeState>.Values => Values;

        /// <summary>
        /// Adds a node, rejecting an existing NodeId.
        /// </summary>
        /// <exception cref="ArgumentException">The supplied key is already indexed.</exception>
        public void Add(NodeId key, NodeState value)
        {
            if (!TryAdd(key, value))
            {
                throw new ArgumentException("An element with the same key already exists.");
            }
        }

        /// <summary>
        /// Adds a node if its NodeId is not indexed.
        /// </summary>
        public bool TryAdd(NodeId key, NodeState value)
        {
            return Mutate(key, value, static (index, id, node) => index.TryAdd(id, node));
        }

        /// <summary>
        /// Adds a node or replaces the current entry with the value returned by the update callback.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="updateValueFactory"/> is null.</exception>
        public NodeState AddOrUpdate(
            NodeId key,
            NodeState addValue,
            Func<NodeId, NodeState, NodeState> updateValueFactory)
        {
            if (updateValueFactory == null)
            {
                throw new ArgumentNullException(nameof(updateValueFactory));
            }
            if (addValue == null)
            {
                throw new ArgumentNullException(nameof(addValue));
            }
            while (true)
            {
                if (m_entries.TryGetValue(key, out Entry? current))
                {
                    var replacement = new Entry(updateValueFactory(key, current.Node));
                    if (TryUpdateEntry(key, replacement, current))
                    {
                        return replacement.Node;
                    }
                }
                else if (TryAdd(key, addValue))
                {
                    return addValue;
                }
            }
        }

        /// <summary>
        /// Adds a node if absent and returns the node indexed by the NodeId.
        /// </summary>
        public NodeState GetOrAdd(NodeId key, NodeState value)
        {
            var addition = new Entry(value);
            return TryGetValue(key, out NodeState? current) ? current : GetOrAddEntry(key, addition);
        }

        /// <summary>
        /// Adds a node produced by the callback if absent and returns the indexed node.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="valueFactory"/> is null.</exception>
        public NodeState GetOrAdd(NodeId key, Func<NodeId, NodeState> valueFactory)
        {
            if (valueFactory == null)
            {
                throw new ArgumentNullException(nameof(valueFactory));
            }
            return TryGetValue(key, out NodeState? current)
                ? current
                : GetOrAddEntry(key, new Entry(valueFactory(key)));
        }

        /// <summary>
        /// Adds the node or replaces the current entry, and returns the other instance it
        /// displaced, which is exactly the one that was indexed when the entry changed.
        /// </summary>
        /// <returns>
        /// The displaced instance, or <see langword="null"/> when the NodeId was not indexed or
        /// already indexed this instance.
        /// </returns>
        internal NodeState? AddOrReplace(NodeId key, NodeState value)
        {
            return Mutate(key, value, static (index, id, node) => index.AddOrReplace(id, node));
        }

        /// <summary>
        /// Replaces an entry only if it still contains the exact comparison node.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="comparisonValue"/> is null.</exception>
        public bool TryUpdate(NodeId key, NodeState value, NodeState comparisonValue)
        {
            if (comparisonValue == null)
            {
                throw new ArgumentNullException(nameof(comparisonValue));
            }
            var replacement = new Entry(value);
            while (m_entries.TryGetValue(key, out Entry? current))
            {
                if (!ReferenceEquals(current.Node, comparisonValue))
                {
                    return false;
                }
                if (TryUpdateEntry(key, replacement, current))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Checks whether a NodeId is indexed.
        /// </summary>
        public bool ContainsKey(NodeId key)
        {
            return m_entries.ContainsKey(key);
        }

        /// <summary>
        /// Gets the node currently indexed by a NodeId.
        /// </summary>
        public bool TryGetValue(NodeId key, [NotNullWhen(true)] out NodeState? value)
        {
            if (m_entries.TryGetValue(key, out Entry? entry))
            {
                value = entry.Node;
                return true;
            }
            value = null;
            return false;
        }

        /// <summary>
        /// Removes and returns the current entry for a NodeId.
        /// </summary>
        public bool TryRemove(NodeId key, [NotNullWhen(true)] out NodeState? value)
        {
            value = Mutate(key, (NodeState?)null, static (index, id, _) => index.Remove(id));
            return value is not null;
        }

        /// <summary>
        /// Removes an entry only if it still contains the exact supplied node.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="value"/> is null.</exception>
        public bool TryRemove(NodeId key, NodeState value)
        {
            if (value == null)
            {
                throw new ArgumentNullException(nameof(value));
            }
            return Mutate(key, value, static (index, id, node) => index.TryRemove(id, node));
        }

        /// <summary>
        /// Removes the current entry for a NodeId.
        /// </summary>
        public bool Remove(NodeId key)
        {
            return TryRemove(key, out _);
        }

        /// <summary>
        /// Removes all entries.
        /// </summary>
        public void Clear()
        {
            if (m_owner?.Server.TryGetManagedNodeHost() is { } host)
            {
                host.NodeIds.Clear(m_owner, new GuardedWriter(this));
            }
            else
            {
                m_entries.Clear();
            }
        }

        /// <inheritdoc/>
        public void Add(KeyValuePair<NodeId, NodeState> item)
        {
            Add(item.Key, item.Value);
        }

        /// <inheritdoc/>
        public bool Contains(KeyValuePair<NodeId, NodeState> item)
        {
            return TryGetValue(item.Key, out NodeState? current) && ReferenceEquals(current, item.Value);
        }

        /// <inheritdoc/>
        public bool Remove(KeyValuePair<NodeId, NodeState> item)
        {
            return TryRemove(item.Key, item.Value);
        }

        /// <inheritdoc/>
        public void CopyTo(KeyValuePair<NodeId, NodeState>[] array, int arrayIndex)
        {
            if (array == null)
            {
                throw new ArgumentNullException(nameof(array));
            }
            KeyValuePair<NodeId, NodeState>[] snapshot = CreateSnapshot();
            Array.Copy(snapshot, 0, array, arrayIndex, snapshot.Length);
        }

        /// <inheritdoc/>
        public IEnumerator<KeyValuePair<NodeId, NodeState>> GetEnumerator()
        {
            foreach (KeyValuePair<NodeId, Entry> entry in m_entries)
            {
                yield return new KeyValuePair<NodeId, NodeState>(entry.Key, entry.Value.Node);
            }
        }

        /// <inheritdoc/>
        IEnumerator IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }

        private NodeState GetOrAddEntry(NodeId key, Entry value)
        {
            return Mutate(key, value, static (index, id, entry) => index.GetOrAdd(id, entry));
        }

        private bool TryUpdateEntry(NodeId key, Entry replacement, Entry current)
        {
            return Mutate(key, (replacement, current), static (index, id, pair) =>
                index.TryUpdate(id, pair.replacement, pair.current));
        }

        private TResult Mutate<TState, TResult>(
            NodeId key,
            TState state,
            Func<GuardedWriter, NodeId, TState, TResult> mutate)
        {
            return m_owner?.Server.TryGetManagedNodeHost() is { } host
                ? host.NodeIds.Mutate(m_owner, this, key, state, mutate)
                : mutate(new GuardedWriter(this), key, state);
        }

        private KeyValuePair<NodeId, NodeState>[] CreateSnapshot()
        {
            KeyValuePair<NodeId, Entry>[] entries = m_entries.ToArray();
            var result = new KeyValuePair<NodeId, NodeState>[entries.Length];
            for (int ii = 0; ii < entries.Length; ii++)
            {
                result[ii] = new KeyValuePair<NodeId, NodeState>(entries[ii].Key, entries[ii].Value.Node);
            }
            return result;
        }

        private readonly AsyncCustomNodeManager? m_owner;
        private readonly ConcurrentDictionary<NodeId, Entry> m_entries = new(new NodeIdComparer());

        /// <summary>
        /// Performs only the index operation. Managed writes already hold the reservation gate.
        /// For a protected key, check the operation's condition before rejecting an actual change.
        /// Never resolve the host or call an application factory under the gate.
        /// </summary>
        internal readonly struct GuardedWriter(PredefinedNodeDictionary dictionary, bool retained = false)
        {
            /// <summary>
            /// Adds the entry unless another writer indexed the key first.
            /// </summary>
            internal bool TryAdd(NodeId key, NodeState value)
            {
                var addition = new Entry(value);
                if (retained)
                {
                    if (dictionary.ContainsKey(key))
                    {
                        return false;
                    }
                    throw RetainedNodeError();
                }
                using AsyncCustomNodeManager.AddressSpaceAddition? admission =
                    dictionary.m_owner?.BeginAddressSpaceAddition();
                return dictionary.m_entries.TryAdd(key, addition);
            }

            /// <summary>
            /// Gets the current node or publishes the prepared entry.
            /// </summary>
            internal NodeState GetOrAdd(NodeId key, Entry entry)
            {
                if (retained)
                {
                    return dictionary.TryGetValue(key, out NodeState? current) ? current : throw RetainedNodeError();
                }
                using AsyncCustomNodeManager.AddressSpaceAddition? admission =
                    dictionary.m_owner?.BeginAddressSpaceAddition();
                return dictionary.m_entries.GetOrAdd(key, entry).Node;
            }

            /// <summary>
            /// Commits a replacement only if its source entry is still current.
            /// </summary>
            internal bool TryUpdate(NodeId key, Entry replacement, Entry current)
            {
                if (retained)
                {
                    if (!dictionary.m_entries.TryGetValue(key, out Entry? indexed) ||
                        !ReferenceEquals(indexed, current))
                    {
                        return false;
                    }
                    if (!ReferenceEquals(current.Node, replacement.Node))
                    {
                        throw RetainedNodeError();
                    }
                }
                using AsyncCustomNodeManager.AddressSpaceAddition? admission =
                    dictionary.m_owner?.BeginAddressSpaceAddition();
                return dictionary.m_entries.TryUpdate(key, replacement, current);
            }

            /// <summary>
            /// Publishes a node and returns the exact instance displaced, if any.
            /// </summary>
            internal NodeState? AddOrReplace(NodeId key, NodeState value)
            {
                if (retained &&
                    (!dictionary.TryGetValue(key, out NodeState? existing) ||
                        !ReferenceEquals(existing, value)))
                {
                    throw RetainedNodeError();
                }
                using AsyncCustomNodeManager.AddressSpaceAddition? admission =
                    dictionary.m_owner?.BeginAddressSpaceAddition();
                var replacement = new Entry(value);
                while (true)
                {
                    if (dictionary.m_entries.TryGetValue(key, out Entry? current))
                    {
                        if (dictionary.m_entries.TryUpdate(key, replacement, current))
                        {
                            return ReferenceEquals(current.Node, value) ? null : current.Node;
                        }
                    }
                    else if (dictionary.m_entries.TryAdd(key, replacement))
                    {
                        return null;
                    }
                }
            }

            /// <summary>
            /// Removes and returns the current node, if any.
            /// </summary>
            internal NodeState? Remove(NodeId key)
            {
                if (retained)
                {
                    return dictionary.ContainsKey(key) ? throw RetainedNodeError() : null;
                }
                return dictionary.m_entries.TryRemove(key, out Entry? removed) ? removed.Node : null;
            }

            /// <summary>
            /// Removes the exact node only if it is still indexed.
            /// </summary>
            internal bool TryRemove(NodeId key, NodeState value)
            {
                while (dictionary.m_entries.TryGetValue(key, out Entry? entry))
                {
                    if (!ReferenceEquals(entry.Node, value))
                    {
                        return false;
                    }
                    if (retained)
                    {
                        throw RetainedNodeError();
                    }
                    if (((ICollection<KeyValuePair<NodeId, Entry>>)dictionary.m_entries).Remove(
                        new KeyValuePair<NodeId, Entry>(key, entry)))
                    {
                        return true;
                    }
                }
                return false;
            }

            /// <summary>
            /// Removes all entries.
            /// </summary>
            internal void Clear()
            {
                dictionary.m_entries.Clear();
            }

            private static ServiceResultException RetainedNodeError()
            {
                return new ServiceResultException(StatusCodes.BadInvalidState, NodeIdReservations.RetainedNodeMessage);
            }
        }

        /// <summary>
        /// Gives each published value its own identity independent of NodeState equality.
        /// </summary>
        internal sealed class Entry
        {
            /// <summary>
            /// Creates an entry for a non-null node.
            /// </summary>
            public Entry(NodeState node)
            {
                Node = node ?? throw new ArgumentNullException(nameof(node));
            }

            /// <summary>
            /// Gets the node stored in this entry.
            /// </summary>
            public NodeState Node { get; }
        }
    }
}
