// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Tests for the state of <see cref="OperationContext"/> that only some operations set
    /// (callback, history, session establishment, caches beyond the first node manager and
    /// namespace). It is kept out of the context until first use, so a plain service request
    /// allocates a smaller context; the observable values must be the same as before.
    /// </summary>
    [TestFixture]
    [Category("OperationContext")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public class OperationContextColdStateTests
    {
        [Test]
        public void PlainRequestContextReportsTheDefaultsOfItsColdState()
        {
            using OperationContext context = CreateRequestContext();

            Assert.That(context.Readiness, Is.Null);
            Assert.That(context.NodeManagerCallbackPermit, Is.Null);
            Assert.That(context.PublicationDecision, Is.Null);
            Assert.That(context.HistoryFlow.Request, Is.Null);
            Assert.That(context.HistoryFlow.Dispatch, Is.Null);
            Assert.That(context.HistoryFlow.Read, Is.Null);
            Assert.That(context.ActivationTargetSessionId.IsNull, Is.True);
            Assert.That(context.ClientCertificateErrorAccepted, Is.False);
            Assert.That(context.CreatedStringTable, Is.Null);
        }

        [Test]
        public void SessionEstablishmentStateRoundTrips()
        {
            using OperationContext context = CreateRequestContext();
            var sessionId = new NodeId(Guid.NewGuid());

            context.ActivationTargetSessionId = sessionId;
            context.ClientCertificateErrorAccepted = true;

            Assert.That(context.ActivationTargetSessionId, Is.EqualTo(sessionId));
            Assert.That(context.ClientCertificateErrorAccepted, Is.True);

            context.ClientCertificateErrorAccepted = false;
            Assert.That(context.ClientCertificateErrorAccepted, Is.False);
        }

        [Test]
        public void StringTableIsCreatedOnFirstUseAndThenReported()
        {
            using OperationContext context = CreateRequestContext();

            Assert.That(context.CreatedStringTable, Is.Null);
            StringTable table = context.StringTable;

            Assert.That(table, Is.Not.Null);
            Assert.That(context.StringTable, Is.SameAs(table));
            Assert.That(context.CreatedStringTable, Is.SameAs(table));
        }

        [Test]
        public void ConcurrentFirstUsesShareOneStringTable()
        {
            for (int round = 0; round < 50; round++)
            {
                using OperationContext context = CreateRequestContext();
                var tables = new StringTable[8];
                using var start = new Barrier(tables.Length);
                var threads = new Thread[tables.Length];
                for (int ii = 0; ii < threads.Length; ii++)
                {
                    int index = ii;
                    threads[ii] = new Thread(() =>
                    {
                        start.SignalAndWait();
                        tables[index] = context.StringTable;
                    });
                    threads[ii].Start();
                }
                foreach (Thread thread in threads)
                {
                    thread.Join();
                }

                foreach (StringTable table in tables)
                {
                    Assert.That(table, Is.SameAs(context.CreatedStringTable));
                }
            }
        }

        [Test]
        public void HistoryCallbackContextChargesTheRequestsBudgetAndSharesItsStrings()
        {
            using OperationContext request = CreateRequestContext();
            request.StartResponseBudget(100);
            var flow = SessionContinuationPoints.HistoryFlow.ForRequest(null);

            using var callback = new OperationContext(request, flow);

            Assert.That(callback.TryChargeResponse(60), Is.True);
            Assert.That(request.ResponseBytesRemaining, Is.EqualTo(40));
            Assert.That(callback.TryChargeResponse(60), Is.False, "the callback charges the request's budget");
            Assert.That(request.ResponseBudgetExceeded, Is.True);
            Assert.That(callback.StringTable, Is.SameAs(request.StringTable));
            Assert.That(callback.RequestLifetime, Is.SameAs(request.RequestLifetime));
        }

        [Test]
        public void DisabledDefaultPermissionCacheRemembersNothing()
        {
            using OperationContext context = CreateRequestContext();

            // other tests can change the namespace metadata generation concurrently.
            for (int attempt = 0; ; attempt++)
            {
                var permissions = new NamespaceDefaultPermissions(2, AccessRestrictionType.None, default, default);
                bool remembered = context.IsRemembered(permissions);
                if (permissions.Generation != NamespaceDefaultPermissionReader.Generation && attempt < 10)
                {
                    continue;
                }
                Assert.That(remembered, Is.True);

                context.DisableDefaultPermissionCache();
                context.SetDefaultPermissions(permissions);

                Assert.That(context.IsRemembered(permissions), Is.False);
                Assert.That(context.TryGetDefaultPermissions(2, out _), Is.False);
                break;
            }
        }

        [Test]
        public void DefaultPermissionsBeyondTheFirstNamespaceAreRemembered()
        {
            // other tests can change the namespace metadata generation concurrently.
            for (int attempt = 0; ; attempt++)
            {
                using OperationContext context = CreateRequestContext();
                long generation = NamespaceDefaultPermissionReader.Generation;

                // the first namespace, the slot array (below 64) and the overflow dictionary.
                for (ushort ns = 1; ns < 70; ns += 3)
                {
                    context.SetDefaultPermissions(new NamespaceDefaultPermissions(
                        ns, AccessRestrictionType.None, default, default, generation));
                }

                bool[] found = new bool[70];
                for (ushort ns = 1; ns < 70; ns += 3)
                {
                    found[ns] = context.TryGetDefaultPermissions(ns, out NamespaceDefaultPermissions entry) &&
                        entry.NamespaceIndex == ns;
                }
                if (generation != NamespaceDefaultPermissionReader.Generation && attempt < 10)
                {
                    continue;
                }

                for (ushort ns = 1; ns < 70; ns += 3)
                {
                    Assert.That(found[ns], Is.True, $"ns={ns}");
                }
                Assert.That(context.TryGetDefaultPermissions(2, out _), Is.False);
                break;
            }
        }

        [Test]
        public void SettingNullColdStateValuesKeepsTheDefaults()
        {
            using OperationContext context = CreateRequestContext();

            context.Readiness = null;
            context.NodeManagerCallbackPermit = null;

            Assert.That(context.Readiness, Is.Null);
            Assert.That(context.NodeManagerCallbackPermit, Is.Null);
        }

#if NET
        /// <summary>
        /// The context of a plain service request does not carry its cold state: setting the
        /// values a service request always assigns (none) allocates only the context itself,
        /// 208 B instead of the 336 B it had with every field inline.
        /// </summary>
        [Test]
        public void PlainRequestContextAllocatesOnlyTheSlimContext()
        {
            var header = new RequestHeader { TimeoutHint = 10000, RequestHandle = 7 };
            using var lifetime = new RequestLifetime();
            for (int ii = 0; ii < 3; ii++)
            {
                using var warm = new OperationContext(header, null, RequestType.Read, lifetime);
                warm.Readiness = null;
                _ = warm.CreatedStringTable;
            }

            long before = GC.GetAllocatedBytesForCurrentThread();
            var context = new OperationContext(header, null, RequestType.Read, lifetime);
            context.Readiness = null;
            _ = context.CreatedStringTable;
            _ = context.HistoryFlow;
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            context.Dispose();

            TestContext.Out.WriteLine($"OperationContext: {allocated} B");
            Assert.That(allocated, Is.LessThanOrEqualTo(208));
        }
#endif

        private static OperationContext CreateRequestContext()
        {
            return new OperationContext(
                new RequestHeader { TimeoutHint = 10000, RequestHandle = 7 },
                null,
                RequestType.Read,
                RequestLifetime.None);
        }
    }
}
