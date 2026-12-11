// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Asynchronous locks keyed by node: operations on the same node are serialized,
    /// operations on different nodes never wait for each other.
    /// </summary>
    /// <remarks>
    /// A lock exists only while it is held or awaited; its entry is recycled when the last
    /// holder releases it. Hold one node lock at a time (or acquire several in
    /// <see cref="NodeId"/> order) so that two operations cannot wait for each other.
    /// </remarks>
    internal sealed class NodeOperationLocks
    {
        /// <summary>
        /// Acquires the lock of a node.
        /// </summary>
        /// <param name="nodeId">The node.</param>
        /// <param name="cancellationToken">Cancels the wait.</param>
        /// <returns>The held lock; dispose it to release the lock.</returns>
        public ValueTask<Releaser> AcquireAsync(NodeId nodeId, CancellationToken cancellationToken = default)
        {
            Entry entry;
            lock (m_lock)
            {
                if (!m_entries.TryGetValue(nodeId, out entry!))
                {
                    entry = m_pool.Count != 0 ? m_pool.Pop() : new Entry();
                    m_entries[nodeId] = entry;
                }
                entry.References++;
            }

            Task wait = entry.Gate.WaitAsync(cancellationToken);
            if (wait.Status == TaskStatus.RanToCompletion)
            {
                return new ValueTask<Releaser>(new Releaser(this, nodeId, entry));
            }
            return AwaitAsync(wait, nodeId, entry);
        }

        /// <summary>
        /// The number of nodes whose lock is held or awaited.
        /// </summary>
        internal int Count
        {
            get
            {
                lock (m_lock)
                {
                    return m_entries.Count;
                }
            }
        }

        private async ValueTask<Releaser> AwaitAsync(Task wait, NodeId nodeId, Entry entry)
        {
            try
            {
                await wait.ConfigureAwait(false);
            }
            catch
            {
                Release(nodeId, entry, held: false);
                throw;
            }
            return new Releaser(this, nodeId, entry);
        }

        private void Release(NodeId nodeId, Entry entry, bool held)
        {
            if (held)
            {
                entry.Gate.Release();
            }
            lock (m_lock)
            {
                if (--entry.References == 0)
                {
                    m_entries.Remove(nodeId);
                    if (m_pool.Count < kMaxPooled)
                    {
                        m_pool.Push(entry);
                    }
                    else
                    {
                        entry.Gate.Dispose();
                    }
                }
            }
        }

        /// <summary>
        /// A held node lock.
        /// </summary>
        public readonly struct Releaser : IDisposable
        {
            internal Releaser(NodeOperationLocks owner, NodeId nodeId, Entry entry)
            {
                m_owner = owner;
                m_nodeId = nodeId;
                m_entry = entry;
            }

            /// <summary>
            /// Releases the lock.
            /// </summary>
            public void Dispose()
            {
                m_owner?.Release(m_nodeId, m_entry, held: true);
            }

            private readonly NodeOperationLocks m_owner;
            private readonly NodeId m_nodeId;
            private readonly Entry m_entry;
        }

        internal sealed class Entry
        {
            public SemaphoreSlim Gate { get; } = new(1, 1);

            public int References { get; set; }
        }

        private const int kMaxPooled = 64;
        private readonly Lock m_lock = new();
        private readonly Dictionary<NodeId, Entry> m_entries = new(NodeIdComparer.Default);
        private readonly Stack<Entry> m_pool = new();
    }
}
