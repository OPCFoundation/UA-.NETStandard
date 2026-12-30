// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Runtime.CompilerServices;
using System.Threading;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests
{
    [TestFixture]
    [Category("Subscription")]
    [Parallelizable]
    public sealed class SubscriptionRegistryTests
    {
        /// <summary>
        /// An observer of a transfer can start work that goes on after it returned. That work keeps the flow it
        /// was started in, but not the registry with its subscriptions.
        /// </summary>
        [Test]
        public void WorkThatAnObserverLeavesBehindDoesNotKeepTheRegistry()
        {
            (WeakReference registry, ExecutionContext flow) = LeaveWorkBehind();

            for (int ii = 0; ii < 10 && registry.IsAlive; ii++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }

            Assert.That(registry.IsAlive, Is.False);
            GC.KeepAlive(flow);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static (WeakReference Registry, ExecutionContext Flow) LeaveWorkBehind()
        {
            using var registry = new SubscriptionRegistry();
            SubscriptionRegistry.Transfer transfer = registry.BeginTransfer(1, new NodeId(1), new NodeId(2));
            ExecutionContext flow;
            using (registry.EnterNotification(transfer))
            {
                flow = ExecutionContext.Capture()!;
            }
            return (new WeakReference(registry), flow);
        }
    }
}
