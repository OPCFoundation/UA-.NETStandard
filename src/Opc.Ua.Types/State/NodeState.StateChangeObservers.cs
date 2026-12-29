// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;

namespace Opc.Ua
{
    public partial class NodeState
    {
        /// <summary>
        /// Adds an observer of the published changes of this node, not of its children.
        /// </summary>
        internal void AddStateChangeObserver(INodeStateChangeObserver observer)
        {
            UpdateObservers(observers => [.. observers, observer]);
        }

        /// <summary>
        /// Removes an observer. It still gets the end of the changes that are being published.
        /// </summary>
        internal void RemoveStateChangeObserver(INodeStateChangeObserver observer)
        {
            UpdateObservers(observers => Array.FindAll(observers, other => !ReferenceEquals(other, observer)));
        }

        private void UpdateObservers(Func<INodeStateChangeObserver[], INodeStateChangeObserver[]> update)
        {
            while (true)
            {
                INodeStateChangeObserver[]? current = Volatile.Read(ref m_stateChangeObservers);
                INodeStateChangeObserver[] updated = update(current ?? []);
                if (Interlocked.CompareExchange(
                    ref m_stateChangeObservers, updated.Length > 0 ? updated : null, current) == current)
                {
                    return;
                }
            }
        }

        /// <summary>
        /// Lets the observers capture a change before the handlers are notified.
        /// </summary>
        private ObservedStateChange BeginStateChange(NodeStateChangeMasks changeMasks)
        {
            INodeStateChangeObserver[]? observers = Volatile.Read(ref m_stateChangeObservers);
            if (observers == null)
            {
                return default;
            }
            object?[] changes = new object?[observers.Length];
            for (int i = 0; i < observers.Length; i++)
            {
                changes[i] = observers[i].OnStateChanging(this, changeMasks);
            }
            return new ObservedStateChange(observers, changes);
        }

        /// <summary>
        /// A change the observers captured; empty without observers.
        /// </summary>
        private readonly struct ObservedStateChange(INodeStateChangeObserver[] observers, object?[] changes)
        {
            /// <summary>
            /// Tells the observers that the asynchronous handlers are notified next.
            /// </summary>
            public void Publish()
            {
                for (int i = 0; i < (changes?.Length ?? 0); i++)
                {
                    if (changes![i] is { } change)
                    {
                        observers[i].OnStatePublishing(change);
                    }
                }
            }

            /// <summary>
            /// Tells the observers that the handlers were notified or that one failed.
            /// </summary>
            public void End(bool failed)
            {
                for (int i = 0; i < (changes?.Length ?? 0); i++)
                {
                    if (changes![i] is { } change)
                    {
                        observers[i].OnStateChanged(change, failed);
                    }
                }
            }
        }

        private INodeStateChangeObserver[]? m_stateChangeObservers;
    }
}
