// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests.NodeManager
{
    /// <summary>
    /// Verifies binding-record admission and retry through the generation reconciler.
    /// </summary>
    [TestFixture]
    [Parallelizable(ParallelScope.All)]
    public sealed partial class GenerationReconcilerTests
    {
        /// <summary>
        /// Identity refresh activates the existing session without closing it; replacement releases the old session.
        /// </summary>
        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public async Task SessionRebindingSeparatesIdentityRefreshFromReplacementAsync(
            bool reconcile,
            bool replaceSession)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            using (var events = new EventManager(server.Object, 100, 100))
            {
                server.SetupGet(value => value.EventManager).Returns(events);
                var sessionId = new NodeId("ReactivatedSession", 2);
                IUserIdentity identity = new UserIdentity("original", []);
                var replacementIdentity = new UserIdentity("refreshed", []);
                var original = new Mock<ISession>();
                original.SetupGet(value => value.Id).Returns(sessionId);
                original.SetupGet(value => value.Activated).Returns(true);
                original.SetupGet(value => value.EffectiveIdentity).Returns(() => identity);
                var replacement = new Mock<ISession>();
                replacement.SetupGet(value => value.Id).Returns(sessionId);
                replacement.SetupGet(value => value.Activated).Returns(true);
                replacement.SetupGet(value => value.EffectiveIdentity).Returns(replacementIdentity);
                ISession currentSession = original.Object;
                var sessions = new Mock<ISessionManager>();
                sessions.Setup(value => value.GetSessions()).Returns(() => [currentSession]);
                server.SetupGet(value => value.SessionManager).Returns(sessions.Object);
                var manager = new Mock<IAsyncNodeManager>();
                var calls = new List<string>();
                manager.Setup(value => value.SessionActivatedAsync(
                    It.IsAny<OperationContext>(), sessionId, It.IsAny<CancellationToken>()))
                    .Callback(() => calls.Add("activate"));
                manager.Setup(value => value.SessionClosingAsync(
                    It.IsAny<OperationContext>(), sessionId, false, It.IsAny<CancellationToken>()))
                    .Callback(() => calls.Add("close"));
                var generation = new NodeManagerGeneration(
                    new NodeManagerSlot(), 1, manager.Object, NodeManagerGenerationState.Live);
                var reconciler = new GenerationReconciler(server.Object);
                var bindings = new GenerationReconciler.Bindings();
                await reconciler.ActivateSessionAsync(generation, original.Object, CancellationToken.None)
                    .ConfigureAwait(false);
                if (replaceSession)
                {
                    currentSession = replacement.Object;
                }
                else
                {
                    identity = replacementIdentity;
                }

                if (reconcile)
                {
                    await reconciler.ReconcileAsync(generation, bindings, CancellationToken.None).ConfigureAwait(false);
                    await reconciler.ReconcileAsync(generation, bindings, CancellationToken.None).ConfigureAwait(false);
                }
                else
                {
                    await reconciler.ActivateSessionAsync(generation, currentSession, CancellationToken.None)
                        .ConfigureAwait(false);
                    await reconciler.ActivateSessionAsync(generation, currentSession, CancellationToken.None)
                        .ConfigureAwait(false);
                }

                string[] expected = replaceSession
                    ? ["activate", "close", "activate"]
                    : ["activate", "activate"];
                Assert.That(calls, Is.EqualTo(expected));
                Assert.That(generation.SessionBindings[sessionId].Binding!.Session, Is.SameAs(currentSession));
                Assert.That(generation.SessionBindings[sessionId].Binding!.Identity, Is.SameAs(replacementIdentity));
                Assert.That(await GenerationReconciler.CloseSessionAsync(
                    generation, sessionId, CancellationToken.None).ConfigureAwait(false), Is.True);
                Assert.That(await GenerationReconciler.CloseSessionAsync(
                    generation, sessionId, CancellationToken.None).ConfigureAwait(false), Is.False);
                manager.Verify(value => value.SessionClosingAsync(
                    It.IsAny<OperationContext>(), sessionId, false, It.IsAny<CancellationToken>()),
                    Times.Exactly(replaceSession ? 2 : 1));
                Assert.That(generation.SessionBindings, Is.Empty);
            }
        }

        /// <summary>
        /// Failed identity refresh compensates once and leaves no old binding to close again before retry.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task FailedSessionIdentityRefreshCompensatesOnceAndCanRetryAsync(bool cancel)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                var sessionId = new NodeId("FailedIdentityRefresh", 2);
                IUserIdentity identity = new UserIdentity();
                var session = new Mock<ISession>();
                session.SetupGet(value => value.Id).Returns(sessionId);
                session.SetupGet(value => value.Activated).Returns(true);
                session.SetupGet(value => value.EffectiveIdentity).Returns(() => identity);
                var sessions = new Mock<ISessionManager>();
                sessions.Setup(value => value.GetSessions()).Returns([session.Object]);
                server.SetupGet(value => value.SessionManager).Returns(sessions.Object);
                var manager = new Mock<IAsyncNodeManager>();
                Exception failure = cancel
                    ? new OperationCanceledException("Injected identity-refresh cancellation.")
                    : new InvalidOperationException("Injected identity-refresh failure.");
                int activations = 0;
                manager.Setup(value => value.SessionActivatedAsync(
                    It.IsAny<OperationContext>(), sessionId, It.IsAny<CancellationToken>()))
                    .Returns(() =>
                    {
                        if (++activations == 2)
                        {
                            throw failure;
                        }
                        return default;
                    });
                var generation = new NodeManagerGeneration(
                    new NodeManagerSlot(), 1, manager.Object, NodeManagerGenerationState.Live);
                var reconciler = new GenerationReconciler(server.Object);
                await reconciler.ActivateSessionAsync(generation, session.Object, CancellationToken.None)
                    .ConfigureAwait(false);
                identity = new UserIdentity();

                Exception? observed = await Assert.CatchAsync<Exception>(async () =>
                    await reconciler.ActivateSessionAsync(generation, session.Object, CancellationToken.None)
                        .ConfigureAwait(false));

                Assert.That(observed, Is.SameAs(failure));
                Assert.That(generation.SessionBindings[sessionId].Binding, Is.Null);
                manager.Verify(value => value.SessionClosingAsync(
                    It.IsAny<OperationContext>(), sessionId, false, It.IsAny<CancellationToken>()), Times.Once);
                await reconciler.ActivateSessionAsync(generation, session.Object, CancellationToken.None)
                    .ConfigureAwait(false);
                Assert.That(activations, Is.EqualTo(3));
                Assert.That(generation.SessionBindings[sessionId].Binding!.Identity, Is.SameAs(identity));
                await GenerationReconciler.CloseSessionAsync(generation, sessionId, CancellationToken.None)
                    .ConfigureAwait(false);
                manager.Verify(value => value.SessionClosingAsync(
                    It.IsAny<OperationContext>(), sessionId, false, It.IsAny<CancellationToken>()), Times.Exactly(2));
                Assert.That(generation.SessionBindings, Is.Empty);
            }
        }

        /// <summary>
        /// An activation that kept the identity binds only a generation without a binding for the session, even
        /// when the session installed a new identity object.
        /// </summary>
        [Test]
        public async Task UnchangedIdentityActivationBindsOnlyUnboundGenerationsAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            using (var events = new EventManager(server.Object, 100, 100))
            {
                server.SetupGet(value => value.EventManager).Returns(events);
                var sessionId = new NodeId("UnchangedIdentity", 2);
                IUserIdentity identity = new UserIdentity();
                var session = new Mock<ISession>();
                session.SetupGet(value => value.Id).Returns(sessionId);
                session.SetupGet(value => value.Activated).Returns(true);
                session.SetupGet(value => value.EffectiveIdentity).Returns(() => identity);
                var sessions = new Mock<ISessionManager>();
                sessions.Setup(value => value.GetSessions()).Returns([session.Object]);
                server.SetupGet(value => value.SessionManager).Returns(sessions.Object);
                var bound = new Mock<IAsyncNodeManager>();
                var unbound = new Mock<IAsyncNodeManager>();
                var boundGeneration = new NodeManagerGeneration(
                    new NodeManagerSlot(), 1, bound.Object, NodeManagerGenerationState.Live);
                var unboundGeneration = new NodeManagerGeneration(
                    new NodeManagerSlot(), 1, unbound.Object, NodeManagerGenerationState.Live);
                var reconciler = new GenerationReconciler(server.Object);
                await reconciler.ActivateSessionAsync(boundGeneration, session.Object, CancellationToken.None)
                    .ConfigureAwait(false);
                identity = new UserIdentity();

                await reconciler.ActivateSessionAsync(
                    boundGeneration, session.Object, CancellationToken.None, unchangedIdentity: true)
                    .ConfigureAwait(false);
                await reconciler.ActivateSessionAsync(
                    unboundGeneration, session.Object, CancellationToken.None, unchangedIdentity: true)
                    .ConfigureAwait(false);
                await reconciler.ReconcileAsync(
                    boundGeneration, new GenerationReconciler.Bindings(), CancellationToken.None)
                    .ConfigureAwait(false);

                Assert.That(boundGeneration.SessionBindings[sessionId].Binding!.Identity, Is.SameAs(identity));
                bound.Verify(value => value.SessionActivatedAsync(
                    It.IsAny<OperationContext>(), sessionId, It.IsAny<CancellationToken>()), Times.Once);
                unbound.Verify(value => value.SessionActivatedAsync(
                    It.IsAny<OperationContext>(), sessionId, It.IsAny<CancellationToken>()), Times.Once);
                Assert.That(unboundGeneration.SessionBindings[sessionId].Binding!.Identity, Is.SameAs(identity));
            }
        }

        /// <summary>
        /// Publication binding and reconciliation that run after an equivalent reactivation installed a new identity
        /// object, but before its unchanged-identity notification, do not repeat the activation callback; the late
        /// notification then refreshes the binding without a callback.
        /// </summary>
        [Test]
        public async Task BindingBeforeUnchangedIdentityNotificationDoesNotRepeatActivationAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            using (var events = new EventManager(server.Object, 100, 100))
            {
                server.SetupGet(value => value.EventManager).Returns(events);
                var sessionId = new NodeId("BindBeforeUnchanged", 2);
                IUserIdentity identity = new UserIdentity("user", []);
                IUserIdentity boundIdentity = identity;
                var session = new Mock<ISession>();
                session.SetupGet(value => value.Id).Returns(sessionId);
                session.SetupGet(value => value.Activated).Returns(true);
                session.SetupGet(value => value.EffectiveIdentity).Returns(() => identity);
                var sessions = new Mock<ISessionManager>();
                sessions.Setup(value => value.GetSessions()).Returns([session.Object]);
                server.SetupGet(value => value.SessionManager).Returns(sessions.Object);
                var manager = new Mock<IAsyncNodeManager>();
                var generation = new NodeManagerGeneration(
                    new NodeManagerSlot(), 1, manager.Object, NodeManagerGenerationState.Live);
                var reconciler = new GenerationReconciler(server.Object);
                await reconciler.ActivateSessionAsync(generation, session.Object, CancellationToken.None)
                    .ConfigureAwait(false);

                // The reactivation installs an equivalent identity object; its notification has not run yet.
                identity = new UserIdentity("user", []);
                Assert.That(identity, Is.EqualTo(boundIdentity), "Precondition: the identities are equivalent.");
                Assert.That(identity, Is.Not.SameAs(boundIdentity));

                await reconciler.ReconcileAsync(
                    generation, new GenerationReconciler.Bindings(), CancellationToken.None).ConfigureAwait(false);
                await reconciler.BindAsync(generation, CancellationToken.None, [session.Object])
                    .ConfigureAwait(false);

                manager.Verify(value => value.SessionActivatedAsync(
                    It.IsAny<OperationContext>(), sessionId, It.IsAny<CancellationToken>()), Times.Once);
                Assert.That(generation.SessionBindings[sessionId].Binding!.Identity, Is.SameAs(boundIdentity),
                    "Binding alone keeps the snapshot for the pending notification.");

                await reconciler.ActivateSessionAsync(
                    generation, session.Object, CancellationToken.None, unchangedIdentity: true)
                    .ConfigureAwait(false);

                manager.Verify(value => value.SessionActivatedAsync(
                    It.IsAny<OperationContext>(), sessionId, It.IsAny<CancellationToken>()), Times.Once);
                Assert.That(generation.SessionBindings[sessionId].Binding!.Identity, Is.SameAs(identity));
            }
        }

        /// <summary>
        /// An unchanged-identity notification that overtakes the notification of an earlier identity change delivers
        /// that change instead of suppressing it; the late changed notification then does not repeat the callback.
        /// </summary>
        [Test]
        public async Task ReorderedUnchangedIdentityNotificationDeliversEarlierIdentityChangeAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                var sessionId = new NodeId("ReorderedIdentity", 2);
                IUserIdentity identity = new UserIdentity("first", []);
                var session = new Mock<ISession>();
                session.SetupGet(value => value.Id).Returns(sessionId);
                session.SetupGet(value => value.Activated).Returns(true);
                session.SetupGet(value => value.EffectiveIdentity).Returns(() => identity);
                var sessions = new Mock<ISessionManager>();
                sessions.Setup(value => value.GetSessions()).Returns([session.Object]);
                server.SetupGet(value => value.SessionManager).Returns(sessions.Object);
                var manager = new Mock<IAsyncNodeManager>();
                var observed = new List<IUserIdentity>();
                manager.Setup(value => value.SessionActivatedAsync(
                    It.IsAny<OperationContext>(), sessionId, It.IsAny<CancellationToken>()))
                    .Callback<OperationContext, NodeId, CancellationToken>(
                        (context, _, _) => observed.Add(context.UserIdentity));
                var generation = new NodeManagerGeneration(
                    new NodeManagerSlot(), 1, manager.Object, NodeManagerGenerationState.Live);
                var reconciler = new GenerationReconciler(server.Object);
                await reconciler.ActivateSessionAsync(generation, session.Object, CancellationToken.None)
                    .ConfigureAwait(false);

                // Activation 1 changes the identity; activation 2 keeps it and is notified first.
                IUserIdentity changed = new UserIdentity("second", []);
                identity = changed;
                await reconciler.ActivateSessionAsync(
                    generation, session.Object, CancellationToken.None, unchangedIdentity: true)
                    .ConfigureAwait(false);
                await reconciler.ActivateSessionAsync(generation, session.Object, CancellationToken.None)
                    .ConfigureAwait(false);

                Assert.That(observed, Has.Count.EqualTo(2));
                Assert.That(observed[1], Is.SameAs(changed));
                Assert.That(generation.SessionBindings[sessionId].Binding!.Identity, Is.SameAs(changed));
            }
        }

        /// <summary>
        /// An identity installed by a concurrent activation after an unchanged-identity notification compared the
        /// identity is not recorded silently: that activation's own notification still delivers the change.
        /// </summary>
        [Test]
        public async Task IdentityInstalledDuringUnchangedRefreshIsStillDeliveredAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                var sessionId = new NodeId("RacingIdentity", 2);
                IUserIdentity bound = new UserIdentity("operator", []);
                IUserIdentity equivalent = new UserIdentity("operator", []);
                IUserIdentity changed = new UserIdentity("other", []);
                IUserIdentity identity = bound;
                bool switchAfterNextRead = false;
                var session = new Mock<ISession>();
                session.SetupGet(value => value.Id).Returns(sessionId);
                session.SetupGet(value => value.Activated).Returns(true);
                session.SetupGet(value => value.EffectiveIdentity).Returns(() =>
                {
                    IUserIdentity read = identity;
                    if (switchAfterNextRead)
                    {
                        // A concurrent activation installs another identity right after this read.
                        switchAfterNextRead = false;
                        identity = changed;
                    }
                    return read;
                });
                var sessions = new Mock<ISessionManager>();
                sessions.Setup(value => value.GetSessions()).Returns([session.Object]);
                server.SetupGet(value => value.SessionManager).Returns(sessions.Object);
                var manager = new Mock<IAsyncNodeManager>();
                var observed = new List<IUserIdentity>();
                manager.Setup(value => value.SessionActivatedAsync(
                    It.IsAny<OperationContext>(), sessionId, It.IsAny<CancellationToken>()))
                    .Callback<OperationContext, NodeId, CancellationToken>(
                        (context, _, _) => observed.Add(context.UserIdentity));
                var generation = new NodeManagerGeneration(
                    new NodeManagerSlot(), 1, manager.Object, NodeManagerGenerationState.Live);
                var reconciler = new GenerationReconciler(server.Object);
                await reconciler.ActivateSessionAsync(generation, session.Object, CancellationToken.None)
                    .ConfigureAwait(false);
                Assume.That(bound.Equals(equivalent), Is.True);

                identity = equivalent;
                switchAfterNextRead = true;
                await reconciler.ActivateSessionAsync(
                    generation, session.Object, CancellationToken.None, unchangedIdentity: true)
                    .ConfigureAwait(false);

                Assert.That(observed, Has.Count.EqualTo(1));
                Assert.That(generation.SessionBindings[sessionId].Binding!.Identity, Is.SameAs(equivalent));

                await reconciler.ActivateSessionAsync(generation, session.Object, CancellationToken.None)
                    .ConfigureAwait(false);

                Assert.That(observed, Has.Count.EqualTo(2));
                Assert.That(observed[1], Is.SameAs(changed));
                Assert.That(generation.SessionBindings[sessionId].Binding!.Identity, Is.SameAs(changed));
            }
        }

        /// <summary>
        /// A replacement custom session whose activation fails during reconciliation is retried by the next
        /// reconciliation instead of being left unbound.
        /// </summary>
        [Test]
        public async Task FailedReplacementSessionActivationIsRetriedByReconciliationAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            using (var events = new EventManager(server.Object, 100, 100))
            {
                server.SetupGet(value => value.EventManager).Returns(events);
                var sessionId = new NodeId("FailedReplacement", 2);
                var original = new Mock<ISession>();
                original.SetupGet(value => value.Id).Returns(sessionId);
                original.SetupGet(value => value.Activated).Returns(true);
                original.SetupGet(value => value.EffectiveIdentity).Returns(new UserIdentity());
                var replacement = new Mock<ISession>();
                replacement.SetupGet(value => value.Id).Returns(sessionId);
                replacement.SetupGet(value => value.Activated).Returns(true);
                replacement.SetupGet(value => value.EffectiveIdentity).Returns(new UserIdentity());
                ISession currentSession = original.Object;
                var sessions = new Mock<ISessionManager>();
                sessions.Setup(value => value.GetSessions()).Returns(() => [currentSession]);
                server.SetupGet(value => value.SessionManager).Returns(sessions.Object);
                var manager = new Mock<IAsyncNodeManager>();
                int activations = 0;
                manager.Setup(value => value.SessionActivatedAsync(
                    It.IsAny<OperationContext>(), sessionId, It.IsAny<CancellationToken>()))
                    .Returns(() =>
                    {
                        if (++activations == 2)
                        {
                            throw new InvalidOperationException("Injected replacement activation failure.");
                        }
                        return default;
                    });
                var generation = new NodeManagerGeneration(
                    new NodeManagerSlot(), 1, manager.Object, NodeManagerGenerationState.Live);
                var reconciler = new GenerationReconciler(server.Object);
                var bindings = new GenerationReconciler.Bindings();
                await reconciler.ActivateSessionAsync(generation, original.Object, CancellationToken.None)
                    .ConfigureAwait(false);
                currentSession = replacement.Object;

                await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await reconciler.ReconcileAsync(generation, bindings, CancellationToken.None)
                        .ConfigureAwait(false)).ConfigureAwait(false);
                Assert.That(generation.SessionBindings[sessionId].Binding, Is.Null);

                await reconciler.ReconcileAsync(generation, bindings, CancellationToken.None).ConfigureAwait(false);

                Assert.That(activations, Is.EqualTo(3));
                Assert.That(generation.SessionBindings[sessionId].Binding!.Session, Is.SameAs(replacement.Object));
                Assert.That(generation.SessionBindings[sessionId].FailedSession, Is.Null);
                Assert.That(bindings.Sessions[sessionId].Session, Is.SameAs(replacement.Object));
            }
        }

        /// <summary>
        /// A claimed custom session remains registered but cannot acquire a new generation binding.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task ClaimedCustomSessionIsNotBoundAsync(bool reconcile)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            using (var events = new EventManager(server.Object, 100, 100))
            {
                server.SetupGet(value => value.EventManager).Returns(events);
                var session = new Mock<ISession>();
                session.SetupGet(value => value.Id).Returns(new NodeId("ClaimedSession", 2));
                session.SetupGet(value => value.Activated).Returns(true);
                session.SetupGet(value => value.EffectiveIdentity).Returns(new UserIdentity());
                var sessions = new Mock<ISessionManager>();
                sessions.Setup(value => value.GetSessions()).Returns([session.Object]);
                server.SetupGet(value => value.SessionManager).Returns(sessions.Object);
                var manager = new Mock<IAsyncNodeManager>();
                var generation = new NodeManagerGeneration(
                    new NodeManagerSlot(), 1, manager.Object, NodeManagerGenerationState.Live);
                var reconciler = new GenerationReconciler(server.Object);
                Assert.That(SessionTermination.TryClaimClose(session.Object), Is.True);
                Assert.That(session.Object.IsClosing, Is.False,
                    "A custom session's read-only closing property is not set by the server claim.");

                if (reconcile)
                {
                    await reconciler.ReconcileAsync(
                        generation, new GenerationReconciler.Bindings(), CancellationToken.None).ConfigureAwait(false);
                }
                else
                {
                    GenerationReconciler.Bindings bindings = await reconciler.BindAsync(
                        generation, CancellationToken.None).ConfigureAwait(false);
                    Assert.That(bindings.Sessions, Is.Empty);
                }

                using (Assert.EnterMultipleScope())
                {
                    manager.Verify(value => value.SessionActivatedAsync(
                        It.IsAny<OperationContext>(), session.Object.Id, It.IsAny<CancellationToken>()), Times.Never);
                    manager.Verify(value => value.SessionClosingAsync(
                        It.IsAny<OperationContext>(), session.Object.Id, It.IsAny<bool>(),
                        It.IsAny<CancellationToken>()), Times.Never);
                    Assert.That(generation.SessionBindings, Is.Empty);
                    Assert.That(generation.Gate.ActiveCount, Is.Zero);
                }
            }
        }

        /// <summary>
        /// Publication neither lists nor binds the open sessions: a generation learns about a session when that
        /// session activates, so binding and reconciliation cost does not grow with idle sessions.
        /// </summary>
        [Test]
        public async Task PublicationDoesNotListOrBindIdleSessionsAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            using (var events = new EventManager(server.Object, 100, 100))
            {
                server.SetupGet(value => value.EventManager).Returns(events);
                var idle = new Mock<ISession>();
                idle.SetupGet(value => value.Id).Returns(new NodeId("IdleSession", 2));
                idle.SetupGet(value => value.Activated).Returns(true);
                idle.SetupGet(value => value.EffectiveIdentity).Returns(new UserIdentity());
                var active = new Mock<ISession>();
                active.SetupGet(value => value.Id).Returns(new NodeId("ActivatedSession", 2));
                active.SetupGet(value => value.Activated).Returns(true);
                active.SetupGet(value => value.EffectiveIdentity).Returns(new UserIdentity());
                var sessions = new Mock<ISessionManager>();
                sessions.Setup(value => value.GetSessions()).Returns([idle.Object, active.Object]);
                server.SetupGet(value => value.SessionManager).Returns(sessions.Object);
                var manager = new Mock<IAsyncNodeManager>();
                var generation = new NodeManagerGeneration(
                    new NodeManagerSlot(), 1, manager.Object, NodeManagerGenerationState.Live);
                var reconciler = new GenerationReconciler(server.Object);

                GenerationReconciler.Bindings bindings = await reconciler.BindAsync(
                    generation, CancellationToken.None).ConfigureAwait(false);
                await reconciler.ReconcileAsync(generation, bindings, CancellationToken.None).ConfigureAwait(false);

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(bindings.Sessions, Is.Empty);
                    Assert.That(generation.SessionBindings, Is.Empty);
                    sessions.Verify(value => value.GetSessions(), Times.Never);
                    manager.Verify(value => value.SessionActivatedAsync(
                        It.IsAny<OperationContext>(), It.IsAny<NodeId>(), It.IsAny<CancellationToken>()), Times.Never);
                }

                // A session activated while the generation is live binds, and only it is reconciled and retired.
                await reconciler.ActivateSessionAsync(generation, active.Object, CancellationToken.None)
                    .ConfigureAwait(false);
                await reconciler.ReconcileAsync(generation, bindings, CancellationToken.None).ConfigureAwait(false);
                generation.Gate.Retire();
                await reconciler.UnbindRetiredAsync(generation, false, CancellationToken.None).ConfigureAwait(false);

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(generation.SessionBindings, Is.Empty);
                    manager.Verify(value => value.SessionActivatedAsync(
                        It.IsAny<OperationContext>(), active.Object.Id, It.IsAny<CancellationToken>()), Times.Once);
                    manager.Verify(value => value.SessionClosingAsync(
                        It.IsAny<OperationContext>(), active.Object.Id, false, It.IsAny<CancellationToken>()),
                        Times.Once);
                    manager.Verify(value => value.SessionClosingAsync(
                        It.IsAny<OperationContext>(), idle.Object.Id, It.IsAny<bool>(), It.IsAny<CancellationToken>()),
                        Times.Never);
                }
            }
        }

        /// <summary>
        /// Reconciliation releases an existing binding once even while a claimed custom session remains registered.
        /// </summary>
        [Test]
        public async Task ReconcileClosesClaimedCustomSessionExactlyOnceAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            using (var events = new EventManager(server.Object, 100, 100))
            {
                server.SetupGet(value => value.EventManager).Returns(events);
                var session = new Mock<ISession>();
                session.SetupGet(value => value.Id).Returns(new NodeId("BoundClaimedSession", 2));
                session.SetupGet(value => value.Activated).Returns(true);
                session.SetupGet(value => value.EffectiveIdentity).Returns(new UserIdentity());
                var sessions = new Mock<ISessionManager>();
                sessions.Setup(value => value.GetSessions()).Returns([session.Object]);
                server.SetupGet(value => value.SessionManager).Returns(sessions.Object);
                var manager = new Mock<IAsyncNodeManager>();
                var generation = new NodeManagerGeneration(
                    new NodeManagerSlot(), 1, manager.Object, NodeManagerGenerationState.Live);
                var reconciler = new GenerationReconciler(server.Object);
                var bindings = new GenerationReconciler.Bindings();
                await reconciler.ActivateSessionAsync(generation, session.Object, CancellationToken.None)
                    .ConfigureAwait(false);
                Assert.That(generation.SessionBindings, Has.Count.EqualTo(1));
                Assert.That(SessionTermination.TryClaimClose(session.Object), Is.True);

                await reconciler.ReconcileAsync(generation, bindings, CancellationToken.None).ConfigureAwait(false);
                await reconciler.ReconcileAsync(generation, bindings, CancellationToken.None).ConfigureAwait(false);

                using (Assert.EnterMultipleScope())
                {
                    manager.Verify(value => value.SessionActivatedAsync(
                        It.IsAny<OperationContext>(), session.Object.Id, It.IsAny<CancellationToken>()), Times.Once);
                    manager.Verify(value => value.SessionClosingAsync(
                        It.IsAny<OperationContext>(), session.Object.Id, false,
                        It.IsAny<CancellationToken>()), Times.Once);
                    Assert.That(bindings.Sessions, Is.Empty);
                    Assert.That(generation.SessionBindings, Is.Empty);
                    Assert.That(generation.Gate.ActiveCount, Is.Zero);
                }
            }
        }

        /// <summary>
        /// A close claimed during an activation callback compensates before that callback can commit a binding.
        /// </summary>
        [Test]
        public async Task CustomSessionClaimedDuringActivationIsCompensatedExactlyOnceAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                var session = new Mock<ISession>();
                session.SetupGet(value => value.Id).Returns(new NodeId("ClosingDuringActivation", 2));
                session.SetupGet(value => value.Activated).Returns(true);
                session.SetupGet(value => value.EffectiveIdentity).Returns(new UserIdentity());
                var sessions = new Mock<ISessionManager>();
                sessions.Setup(value => value.GetSessions()).Returns([session.Object]);
                server.SetupGet(value => value.SessionManager).Returns(sessions.Object);
                var manager = new Mock<IAsyncNodeManager>();
                var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                manager.Setup(value => value.SessionActivatedAsync(
                    It.IsAny<OperationContext>(), session.Object.Id, It.IsAny<CancellationToken>()))
                    .Returns(async () =>
                    {
                        entered.TrySetResult(true);
                        await release.Task.ConfigureAwait(false);
                    });
                var generation = new NodeManagerGeneration(
                    new NodeManagerSlot(), 1, manager.Object, NodeManagerGenerationState.Live);
                var reconciler = new GenerationReconciler(server.Object);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                Task<GenerationReconciler.SessionBinding?> activation = reconciler.ActivateSessionAsync(
                    generation, session.Object, timeout.Token).AsTask();
                try
                {
                    await entered.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                    Assert.That(SessionTermination.TryClaimClose(session.Object), Is.True);
                }
                finally
                {
                    release.TrySetResult(true);
                }
                GenerationReconciler.SessionBinding? binding = await activation.ConfigureAwait(false);
                await reconciler.UnbindRetiredAsync(
                    generation, unsubscribeAllEvents: false, timeout.Token).ConfigureAwait(false);

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(binding, Is.Null);
                    Assert.That(generation.SessionBindings, Is.Empty);
                    Assert.That(generation.Gate.ActiveCount, Is.Zero);
                    manager.Verify(value => value.SessionActivatedAsync(
                        It.IsAny<OperationContext>(), session.Object.Id, It.IsAny<CancellationToken>()), Times.Once);
                    manager.Verify(value => value.SessionClosingAsync(
                        It.IsAny<OperationContext>(), session.Object.Id, false,
                        It.IsAny<CancellationToken>()), Times.Once);
                }
            }
        }

        /// <summary>
        /// A removed protocol target cannot be activated through the standalone notification fallback.
        /// </summary>
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public async Task MissingActivationTargetPreservesStandaloneNotificationCompatibilityAsync(
            bool registeredActivation,
            bool matchingTarget)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                var sessions = new Mock<ISessionManager>();
                sessions.Setup(value => value.GetSessions()).Returns([]);
                server.SetupGet(value => value.SessionManager).Returns(sessions.Object);
                var manager = new Mock<IAsyncNodeManager>();
                await using MasterNodeManager master =
                    DeterministicServerMock.CreateMasterNodeManager(server, [manager.Object]);
                var sessionId = new NodeId("RemovedActivationTarget", 2);
                using var context = new OperationContext(
                    new RequestHeader(), null, RequestType.ActivateSession, RequestLifetime.None);
                if (registeredActivation)
                {
                    context.ActivationTargetSessionId =
                        matchingTarget ? sessionId : new NodeId("OtherActivationTarget", 2);
                }

                await master.SessionActivatedAsync(context, sessionId).ConfigureAwait(false);

                manager.Verify(value => value.SessionActivatedAsync(
                    context, sessionId, It.IsAny<CancellationToken>()),
                    registeredActivation && matchingTarget ? Times.Never() : Times.Once());
                foreach (IAsyncNodeManager activeManager in master.AsyncNodeManagers)
                {
                    NodeManagerGeneration generation = master.Generations.GetOrCreate(activeManager);
                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(generation.SessionBindings, Is.Empty);
                        Assert.That(generation.Gate.ActiveCount, Is.Zero);
                    }
                }
            }
        }

        /// <summary>
        /// A failed session snapshot releases every notification admission before propagating the failure.
        /// </summary>
        [Test]
        public async Task FailedSessionLookupReleasesAdmittedGenerationsAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                var sessions = new Mock<ISessionManager>();
                sessions.Setup(value => value.GetSessions())
                    .Throws(new InvalidOperationException("The session snapshot failed."));
                server.SetupGet(value => value.SessionManager).Returns(sessions.Object);
                await using MasterNodeManager master = DeterministicServerMock.CreateMasterNodeManager(
                    server, [Mock.Of<IAsyncNodeManager>()]);
                using var context = new OperationContext(
                    new RequestHeader(), null, RequestType.ActivateSession, RequestLifetime.None);

                await Assert.ThatAsync(
                    () => master.SessionActivatedAsync(context, new NodeId("LookupFailure", 2)).AsTask(),
                    Throws.TypeOf<InvalidOperationException>().With.Message.EqualTo("The session snapshot failed."))
                    .ConfigureAwait(false);

                foreach (IAsyncNodeManager manager in master.AsyncNodeManagers)
                {
                    Assert.That(master.Generations.GetOrCreate(manager).Gate.ActiveCount, Is.Zero);
                }
            }
        }

        /// <summary>
        /// Notifications admitted before retirement preserve exactly one recorded session release.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task AdmittedSessionNotificationRetirementPreservesBindingReleaseAsync(
            bool retireDuringActivation)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                var session = new Mock<ISession>();
                session.SetupGet(value => value.Id).Returns(new NodeId("RetiringSession", 2));
                session.SetupGet(value => value.Activated).Returns(true);
                session.SetupGet(value => value.EffectiveIdentity).Returns(new UserIdentity());
                var sessions = new Mock<ISessionManager>();
                NodeManagerGeneration? generation = null;
                sessions.Setup(value => value.GetSessions()).Returns(() => [session.Object]);
                server.SetupGet(value => value.SessionManager).Returns(sessions.Object);
                var manager = new Mock<IAsyncNodeManager>();
                if (retireDuringActivation)
                {
                    manager.Setup(value => value.SessionActivatedAsync(
                        It.IsAny<OperationContext>(), session.Object.Id, It.IsAny<CancellationToken>()))
                        .Callback(() =>
                        {
                            Assert.That(generation!.Gate.ActiveCount, Is.EqualTo(1),
                                "The activation callback runs inside this notification's generation admission.");
                            generation.Gate.Retire();
                        })
                        .Returns(default(ValueTask));
                }
                await using MasterNodeManager master =
                    DeterministicServerMock.CreateMasterNodeManager(server, [manager.Object]);
                generation = master.Generations.GetOrCreate(manager.Object);
                if (!retireDuringActivation)
                {
                    Mock.Get(master.ConfigurationNodeManager!).Setup(value => value.SessionClosingAsync(
                        It.IsAny<OperationContext>(), session.Object.Id, true, It.IsAny<CancellationToken>()))
                        .Callback(() =>
                        {
                            Assert.That(generation.Gate.ActiveCount, Is.EqualTo(1),
                                "The earlier manager closes after all notification admissions were captured.");
                            generation.Gate.Retire();
                        })
                        .Returns(default(ValueTask));
                }
                using var context = new OperationContext(session.Object, DiagnosticsMasks.None);
                await master.SessionActivatedAsync(context, session.Object.Id).ConfigureAwait(false);
                await master.SessionClosingAsync(context, session.Object.Id, deleteSubscriptions: true)
                    .ConfigureAwait(false);
                await master.GenerationReconciler.UnbindRetiredAsync(
                    generation, unsubscribeAllEvents: false, CancellationToken.None).ConfigureAwait(false);

                using (Assert.EnterMultipleScope())
                {
                    manager.Verify(value => value.SessionActivatedAsync(
                        It.IsAny<OperationContext>(), session.Object.Id, It.IsAny<CancellationToken>()), Times.Once);
                    manager.Verify(value => value.SessionClosingAsync(
                        It.IsAny<OperationContext>(), session.Object.Id, It.IsAny<bool>(),
                        It.IsAny<CancellationToken>()), Times.Once);
                    Assert.That(generation.SessionBindings, Is.Empty);
                    Assert.That(generation.Gate.State, Is.EqualTo(NodeManagerGenerationState.Retiring));
                    Assert.That(generation.Gate.ActiveCount, Is.Zero);
                }
            }
        }

        /// <summary>
        /// A failed committed bind preserves earlier successful records so recovery never replays their callbacks.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task FailedCommittedBindingPreservesSuccessfulRecordsForRetryAsync(bool cancel)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            using (var events = new EventManager(server.Object, 100, 100))
            using (var context = new OperationContext(
                new RequestHeader(), null, RequestType.CreateMonitoredItems, RequestLifetime.None))
            {
                server.SetupGet(value => value.EventManager).Returns(events);
                var sessions = new Mock<ISessionManager>();
                sessions.Setup(value => value.GetSessions()).Returns([]);
                server.SetupGet(value => value.SessionManager).Returns(sessions.Object);
                var reconciler = new GenerationReconciler(server.Object);
                var manager = new Mock<IAsyncNodeManager>();
                var generation = new NodeManagerGeneration(
                    new NodeManagerSlot(), 1, manager.Object, NodeManagerGenerationState.Live);
                var ids = new MonitoredItemIdFactory();
                CreateAllEventsItem(events, manager.Object, context, ids);
                CreateAllEventsItem(events, manager.Object, context, ids);
                IEventMonitoredItem? successfulItem = null;
                int subscriptions = 0;
                bool reject = true;
                manager.Setup(value => value.SubscribeToAllEventsAsync(
                    It.IsAny<OperationContext>(), It.IsAny<uint>(), It.IsAny<IEventMonitoredItem>(),
                    It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                    .Returns((OperationContext _, uint _, IEventMonitoredItem item, bool unsubscribe,
                        CancellationToken _) =>
                    {
                        if (!unsubscribe)
                        {
                            subscriptions++;
                            if (subscriptions == 1)
                            {
                                successfulItem = item;
                            }
                            else if (reject)
                            {
                                if (cancel)
                                {
                                    throw new OperationCanceledException();
                                }
                                throw new InvalidOperationException("The later binding failed.");
                            }
                        }
                        return new ValueTask<ServiceResult>(ServiceResult.Good);
                    });

                await Assert.ThatAsync(
                    async () => await reconciler.BindAsync(generation, CancellationToken.None).ConfigureAwait(false),
                    cancel
                        ? Throws.TypeOf<OperationCanceledException>()
                        : Throws.TypeOf<InvalidOperationException>()).ConfigureAwait(false);

                Assert.That(successfulItem, Is.Not.Null);
                Assert.That(generation.EventBindings.ContainsKey(successfulItem!), Is.True);
                manager.Verify(value => value.SubscribeToAllEventsAsync(
                    It.IsAny<OperationContext>(), It.IsAny<uint>(), successfulItem!, true,
                    It.IsAny<CancellationToken>()), Times.Never);
                reject = false;
                GenerationReconciler.Bindings recovered = await reconciler.BindAsync(
                    generation, CancellationToken.None).ConfigureAwait(false);

                Assert.That(recovered.EventMonitoredItems, Has.Count.EqualTo(2));
                Assert.That(subscriptions, Is.EqualTo(3), "Only the failed binding may repeat.");
                manager.Verify(value => value.SubscribeToAllEventsAsync(
                    It.IsAny<OperationContext>(), It.IsAny<uint>(), successfulItem!, false,
                    It.IsAny<CancellationToken>()), Times.Once);
                await reconciler.ReleaseRetiredEventsAsync(generation, CancellationToken.None).ConfigureAwait(false);
                Assert.That(generation.EventBindings, Has.Count.EqualTo(2));
                foreach (GenerationEventBindingRecord record in generation.EventBindings.Values)
                {
                    Assert.That(record.State, Is.EqualTo(GenerationEventBindingState.Removed));
                }
                manager.Verify(value => value.SubscribeToAllEventsAsync(
                    It.IsAny<OperationContext>(), It.IsAny<uint>(), successfulItem!, true,
                    It.IsAny<CancellationToken>()), Times.Once);
            }
        }

        /// <summary>
        /// Retirement rejects new bindings while keeping previously admitted records available for release.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task SealingRefusesNewBindingsAndPreservesAdmittedReleaseAsync(bool admitBeforeSeal)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            using (var events = new EventManager(server.Object, 100, 100))
            {
                server.SetupGet(value => value.EventManager).Returns(events);
                var reconciler = new GenerationReconciler(server.Object);
                var generation = new NodeManagerGeneration(
                    new NodeManagerSlot(), 1, Mock.Of<IAsyncNodeManager>(), NodeManagerGenerationState.Live);
                var item = new Mock<IEventMonitoredItem>();
                GenerationEventBindingRecord? admitted = admitBeforeSeal
                    ? generation.GetEventBinding(item.Object, unsubscribe: false)
                    : null;
                Assert.That(generation.TrySealEventBindings(), Is.True);
                Assert.That(generation.TrySealEventBindings(), Is.False);
                Assert.That(generation.GetEventBinding(item.Object, unsubscribe: false), Is.Null);
                Assert.That(generation.GetEventBinding(item.Object, unsubscribe: true), Is.SameAs(admitted));

                int callbacks = 0;
                ServiceResult result = await reconciler.ChangeAllEventsSubscriptionAsync(
                    generation,
                    item.Object,
                    (_, _, _) =>
                    {
                        callbacks++;
                        return new ValueTask<ServiceResult>(ServiceResult.Good);
                    },
                    unsubscribe: false,
                    CancellationToken.None).ConfigureAwait(false);

                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(callbacks, Is.Zero);
                Assert.That(generation.EventBindings, Has.Count.EqualTo(admitBeforeSeal ? 1 : 0));
            }
        }

        /// <summary>
        /// Releasing an item without a recorded binding never creates or invokes one.
        /// </summary>
        [Test]
        public async Task UnrecordedAllEventsReleaseDoesNotCreateBindingAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                var reconciler = new GenerationReconciler(server.Object);
                var generation = new NodeManagerGeneration(
                    new NodeManagerSlot(), 1, Mock.Of<IAsyncNodeManager>(), NodeManagerGenerationState.Live);
                var item = new Mock<IEventMonitoredItem>();
                int callbacks = 0;

                ServiceResult result = await reconciler.ChangeAllEventsSubscriptionAsync(
                    generation,
                    item.Object,
                    (_, _, _) =>
                    {
                        callbacks++;
                        return new ValueTask<ServiceResult>(ServiceResult.Good);
                    },
                    unsubscribe: true,
                    CancellationToken.None).ConfigureAwait(false);

                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(callbacks, Is.Zero);
                Assert.That(generation.EventBindings, Is.Empty);
                Assert.That(generation.GetEventBinding(item.Object, unsubscribe: true), Is.Null);
            }
        }

        /// <summary>
        /// A failed post-bind release cannot turn a deleted item's record back into a subscribable binding.
        /// Retirement retries the exact release once and never replays a successful release.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task FailedDeletedItemReleaseCannotRebindAndRetirementRetriesAsync(bool throwOnRelease)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            using (var events = new EventManager(server.Object, 100, 100))
            {
                server.SetupGet(value => value.EventManager).Returns(events);
                var reconciler = new GenerationReconciler(server.Object);
                var manager = new Mock<IAsyncNodeManager>();
                manager.Setup(value => value.SubscribeToAllEventsAsync(
                    It.IsAny<OperationContext>(), It.IsAny<uint>(), It.IsAny<IEventMonitoredItem>(),
                    true, It.IsAny<CancellationToken>()))
                    .Returns(new ValueTask<ServiceResult>(ServiceResult.Good));
                var generation = new NodeManagerGeneration(
                    new NodeManagerSlot(), 1, manager.Object, NodeManagerGenerationState.Live);
                var item = new Mock<IEventMonitoredItem>();
                item.SetupGet(value => value.MonitoringAllEvents).Returns(true);
                int subscriptions = 0;
                int releases = 0;
                ValueTask<ServiceResult> DispatchAsync(
                    bool unsubscribe, AllEventsBinding? binding, CancellationToken cancellationToken)
                {
                    if (!unsubscribe)
                    {
                        subscriptions++;
                        return new ValueTask<ServiceResult>(ServiceResult.Good);
                    }
                    releases++;
                    if (throwOnRelease)
                    {
                        throw new InvalidOperationException("Release failed.");
                    }
                    return new ValueTask<ServiceResult>(new ServiceResult(StatusCodes.BadCommunicationError));
                }

                await Assert.ThatAsync(
                    async () => await reconciler.ChangeAllEventsSubscriptionAsync(
                        generation, item.Object, DispatchAsync, false, CancellationToken.None).ConfigureAwait(false),
                    throwOnRelease
                        ? Throws.TypeOf<InvalidOperationException>()
                        : Throws.TypeOf<ServiceResultException>()).ConfigureAwait(false);
                Assert.That(subscriptions, Is.EqualTo(1));
                Assert.That(releases, Is.EqualTo(1));
                GenerationEventBindingRecord record = generation.EventBindings[item.Object];
                Assert.That(record.RemovalRequested, Is.True);
                Assert.That(record.State, Is.EqualTo(GenerationEventBindingState.Bound));

                ServiceResult result = await reconciler.ChangeAllEventsSubscriptionAsync(
                    generation, item.Object, DispatchAsync, false, CancellationToken.None).ConfigureAwait(false);
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(subscriptions, Is.EqualTo(1));
                Assert.That(releases, Is.EqualTo(1));

                await reconciler.ReleaseRetiredEventsAsync(generation, CancellationToken.None).ConfigureAwait(false);
                await reconciler.ReleaseRetiredEventsAsync(generation, CancellationToken.None).ConfigureAwait(false);
                Assert.That(record.State, Is.EqualTo(GenerationEventBindingState.Removed));
                manager.Verify(value => value.SubscribeToAllEventsAsync(
                    It.IsAny<OperationContext>(), It.IsAny<uint>(), item.Object, true,
                    It.IsAny<CancellationToken>()), Times.Once);
            }
        }

        /// <summary>
        /// Reconciliation joins an initial bind once, while modification dispatches a new callback.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task ConcurrentReconciliationBindsOnceButModificationRefreshesAsync(bool bindInFlight)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            using (var events = new EventManager(server.Object, 100, 100))
            using (var context = new OperationContext(
                new RequestHeader(), null, RequestType.CreateMonitoredItems, RequestLifetime.None))
            {
                server.SetupGet(value => value.EventManager).Returns(events);
                var reconciler = new GenerationReconciler(server.Object);
                var generation = new NodeManagerGeneration(
                    new NodeManagerSlot(), 1, Mock.Of<IAsyncNodeManager>(), NodeManagerGenerationState.Live);
                IEventMonitoredItem item = CreateAllEventsItem(events, generation.NodeManager, context);
                var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                int subscriptions = 0;
                int unsubscriptions = 0;
                var dispatchedBindings = new HashSet<AllEventsBinding?>();
                async ValueTask<ServiceResult> DispatchAsync(
                    bool unsubscribe, AllEventsBinding? binding, CancellationToken cancellationToken)
                {
                    dispatchedBindings.Add(binding);
                    if (unsubscribe)
                    {
                        unsubscriptions++;
                    }
                    else
                    {
                        subscriptions++;
                        entered.TrySetResult(true);
                        if (bindInFlight)
                        {
                            await release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                        }
                    }
                    return ServiceResult.Good;
                }

                Task<ServiceResult> first = reconciler.ChangeAllEventsSubscriptionAsync(
                    generation, item, DispatchAsync, false, timeout.Token, refreshExisting: false).AsTask();
                try
                {
                    await entered.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                    Task<ServiceResult> second = reconciler.ChangeAllEventsSubscriptionAsync(
                        generation, item, DispatchAsync, false, timeout.Token, refreshExisting: false).AsTask();
                    if (bindInFlight)
                    {
                        Assert.That(first.IsCompleted, Is.False);
                        Assert.That(second.IsCompleted, Is.False);
                    }
                    release.TrySetResult(true);
                    Assert.That((await first.ConfigureAwait(false)).StatusCode, Is.EqualTo(StatusCodes.Good));
                    Assert.That((await second.ConfigureAwait(false)).StatusCode, Is.EqualTo(StatusCodes.Good));
                    Assert.That(subscriptions, Is.EqualTo(1));
                    Assert.That(unsubscriptions, Is.Zero);

                    ServiceResult modified = await reconciler.ChangeAllEventsSubscriptionAsync(
                        generation, item, DispatchAsync, false, timeout.Token).ConfigureAwait(false);
                    Assert.That(modified.StatusCode, Is.EqualTo(StatusCodes.Good));
                    Assert.That(subscriptions, Is.EqualTo(2));
                    ServiceResult removed = await reconciler.ChangeAllEventsSubscriptionAsync(
                        generation, item, DispatchAsync, true, timeout.Token).ConfigureAwait(false);
                    Assert.That(removed.StatusCode, Is.EqualTo(StatusCodes.Good));
                    // Every change of one record carries the same binding explicitly.
                    Assert.That(dispatchedBindings, Has.Count.EqualTo(1));
                    Assert.That(dispatchedBindings, Has.None.Null);
                    Assert.That(unsubscriptions, Is.EqualTo(1));
                    Assert.That(generation.EventBindings, Is.Empty);

                    ServiceResult repeated = await reconciler.ChangeAllEventsSubscriptionAsync(
                        generation, item, DispatchAsync, true, timeout.Token).ConfigureAwait(false);
                    Assert.That(repeated.StatusCode, Is.EqualTo(StatusCodes.Good));
                    Assert.That(unsubscriptions, Is.EqualTo(1));
                    Assert.That(generation.EventBindings, Is.Empty);
                }
                finally
                {
                    release.TrySetResult(true);
                    await first.ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// An unsupported all-events owner does not abort generation preparation or duplicate its callback.
        /// </summary>
        [Test]
        public async Task UnsupportedAllEventsOwnerDoesNotAbortPreparationAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            using (var events = new EventManager(server.Object, 100, 100))
            using (var context = new OperationContext(
                new RequestHeader(), null, RequestType.CreateMonitoredItems, RequestLifetime.None))
            {
                server.SetupGet(value => value.EventManager).Returns(events);
                var sessions = new Mock<ISessionManager>();
                sessions.Setup(value => value.GetSessions()).Returns([]);
                server.SetupGet(value => value.SessionManager).Returns(sessions.Object);
                var reconciler = new GenerationReconciler(server.Object);
                var manager = new Mock<IAsyncNodeManager>();
                manager.Setup(value => value.SubscribeToAllEventsAsync(
                    It.IsAny<OperationContext>(), It.IsAny<uint>(), It.IsAny<IEventMonitoredItem>(),
                    It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                    .Returns(new ValueTask<ServiceResult>(new ServiceResult(StatusCodes.BadNotSupported)));
                IEventMonitoredItem item = CreateAllEventsItem(events, manager.Object, context);
                NodeManagerGeneration generation =
                    NodeManagerGenerationRegistry.Of(server.Object).GetOrCreate(manager.Object);

                GenerationReconciler.Bindings bindings = await reconciler.BindAsync(
                    generation, CancellationToken.None).ConfigureAwait(false);
                Assert.That(bindings.EventMonitoredItems, Is.Empty);
                Assert.That(generation.EventBindings.ContainsKey(item), Is.True);
                await reconciler.BindAsync(generation, CancellationToken.None).ConfigureAwait(false);
                manager.Verify(value => value.SubscribeToAllEventsAsync(
                    It.IsAny<OperationContext>(), It.IsAny<uint>(), item, false,
                    It.IsAny<CancellationToken>()), Times.Once);
                await reconciler.ReleaseRetiredEventsAsync(generation, CancellationToken.None).ConfigureAwait(false);
                await reconciler.ReleaseRetiredEventsAsync(generation, CancellationToken.None).ConfigureAwait(false);
                manager.Verify(value => value.SubscribeToAllEventsAsync(
                    It.IsAny<OperationContext>(), It.IsAny<uint>(), item, true,
                    It.IsAny<CancellationToken>()), Times.Once);
            }
        }

        /// <summary>
        /// Partial-binding rollback uses the exact record and accepts an unsupported release without retrying it.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task PartialBindingRollbackRemovesItsRecordExactlyOnceAsync(bool unsupportedRelease)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            using (var events = new EventManager(server.Object, 100, 100))
            using (var context = new OperationContext(
                new RequestHeader(), null, RequestType.CreateMonitoredItems, RequestLifetime.None))
            {
                server.SetupGet(value => value.EventManager).Returns(events);
                var reconciler = new GenerationReconciler(server.Object);
                var manager = new Mock<IAsyncNodeManager>();
                manager.Setup(value => value.SubscribeToAllEventsAsync(
                    It.IsAny<OperationContext>(), It.IsAny<uint>(), It.IsAny<IEventMonitoredItem>(),
                    true, It.IsAny<CancellationToken>()))
                    .Returns(new ValueTask<ServiceResult>(unsupportedRelease
                        ? new ServiceResult(StatusCodes.BadNotSupported)
                        : ServiceResult.Good));
                var generation = new NodeManagerGeneration(
                    new NodeManagerSlot(), 1, manager.Object, NodeManagerGenerationState.Live);
                IEventMonitoredItem item = CreateAllEventsItem(events, manager.Object, context);
                await reconciler.ChangeAllEventsSubscriptionAsync(
                    generation, item,
                    (_, _, _) => new ValueTask<ServiceResult>(ServiceResult.Good),
                    false, CancellationToken.None).ConfigureAwait(false);
                GenerationEventBindingRecord record = generation.EventBindings[item];
                var bindings = new GenerationReconciler.Bindings();
                bindings.EventMonitoredItems.Add(item.Id, item);

                await reconciler.UnbindAsync(generation, bindings, CancellationToken.None).ConfigureAwait(false);
                await reconciler.ReleaseRetiredEventsAsync(generation, CancellationToken.None).ConfigureAwait(false);

                Assert.That(record.State, Is.EqualTo(GenerationEventBindingState.Removed));
                Assert.That(generation.EventBindings, Is.Empty);
                manager.Verify(value => value.SubscribeToAllEventsAsync(
                    It.IsAny<OperationContext>(), It.IsAny<uint>(), item, true,
                    It.IsAny<CancellationToken>()), Times.Once);
            }
        }

        /// <summary>
        /// Retirement releases its exact session records even after sessions leave the server registry.
        /// </summary>
        [Test]
        public async Task RetirementClosesOnlyRecordedSessionsIncludingRemovedSessionsAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                var sessions = new Mock<ISessionManager>();
                sessions.Setup(value => value.GetSessions()).Returns([]);
                server.SetupGet(value => value.SessionManager).Returns(sessions.Object);
                var reconciler = new GenerationReconciler(server.Object);
                var manager = new Mock<IAsyncNodeManager>();
                var generation = new NodeManagerGeneration(
                    new NodeManagerSlot(), 1, manager.Object, NodeManagerGenerationState.Retiring);
                var session = new Mock<ISession>();
                var sessionId = new NodeId("RemovedSession", 2);
                var identity = new UserIdentity();
                session.SetupGet(value => value.Id).Returns(sessionId);
                session.SetupGet(value => value.EffectiveIdentity).Returns(identity);
                generation.SessionBindings[sessionId] = new GenerationSessionBindingRecord
                {
                    Binding = new GenerationReconciler.SessionBinding(session.Object, identity, generation.Reference)
                };

                await reconciler.UnbindRetiredAsync(
                    generation, false, CancellationToken.None).ConfigureAwait(false);
                await reconciler.UnbindRetiredAsync(
                    generation, false, CancellationToken.None).ConfigureAwait(false);

                Assert.That(generation.SessionBindings, Is.Empty);
                manager.Verify(value => value.SessionClosingAsync(
                    It.Is<OperationContext>(context => ReferenceEquals(context.Session, session.Object)),
                    sessionId, false, It.IsAny<CancellationToken>()), Times.Once);
            }
        }

        /// <summary>
        /// Retirement releases raw and facade bindings through the owners that created them.
        /// </summary>
        /// <param name="failFirstRelease">Whether the raw owner's first event release needs a retry.</param>
        [TestCase(false)]
        [TestCase(true)]
        public async Task ForwardedRetirementPreservesBindingCallbackOwnersAsync(bool failFirstRelease)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            using (var events = new EventManager(server.Object, 100, 100))
            using (var context = new OperationContext(
                new RequestHeader(), null, RequestType.CreateMonitoredItems, RequestLifetime.None))
            {
                server.SetupGet(value => value.EventManager).Returns(events);
                var session = new Mock<ISession>();
                var sessionId = new NodeId("forwarded-binding-session", 2);
                session.SetupGet(value => value.Id).Returns(sessionId);
                session.SetupGet(value => value.Activated).Returns(true);
                session.SetupGet(value => value.EffectiveIdentity).Returns(new UserIdentity());
                var sessions = new Mock<ISessionManager>();
                sessions.Setup(value => value.GetSessions()).Returns([session.Object]);
                server.SetupGet(value => value.SessionManager).Returns(sessions.Object);
                var resource = new Mock<IAsyncNodeManager>();
                resource.SetupGet(value => value.NamespaceUris).Returns(Array.Empty<string>());
                resource.SetupGet(value => value.SyncNodeManager).Returns(new SyncNodeManagerAdapter(resource.Object));
                int releases = 0;
                resource.Setup(value => value.SubscribeToAllEventsAsync(
                        It.IsAny<OperationContext>(), It.IsAny<uint>(), It.IsAny<IEventMonitoredItem>(),
                        It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                    .Returns((OperationContext _, uint _, IEventMonitoredItem _, bool unsubscribe,
                        CancellationToken _) =>
                    {
                        if (unsubscribe && failFirstRelease && ++releases == 1)
                        {
                            return new ValueTask<ServiceResult>(new ServiceResult(StatusCodes.BadServerNotConnected));
                        }
                        return new ValueTask<ServiceResult>(ServiceResult.Good);
                    });
                var facade = new Mock<IAsyncNodeManager>();
                facade.SetupGet(value => value.NamespaceUris).Returns(Array.Empty<string>());
                facade.SetupGet(value => value.SyncNodeManager).Returns(new SyncNodeManagerAdapter(resource.Object));
                facade.Setup(value => value.SubscribeToAllEventsAsync(
                        It.IsAny<OperationContext>(), It.IsAny<uint>(), It.IsAny<IEventMonitoredItem>(),
                        It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                    .Returns(new ValueTask<ServiceResult>(ServiceResult.Good));
                // The item, its raw generation and the published facade share one server registry.
                var routing = new NodeManagerRoutingTable();
                NodeManagerGenerationRegistry.Bind(server.Object, routing.Generations);
                IEventMonitoredItem item = CreateAllEventsItem(events, resource.Object, context);
                NodeManagerGeneration original = routing.Generations.GetOrCreate(resource.Object);
                var reconciler = new GenerationReconciler(server.Object);
                await reconciler.BindAsync(original, CancellationToken.None).ConfigureAwait(false);
                await reconciler.ActivateSessionAsync(original, session.Object, CancellationToken.None)
                    .ConfigureAwait(false);

                routing.Add(facade.Object, [1]);
                NodeManagerGeneration published = routing.Revision.GetGeneration(facade.Object);
                NodeManagerGenerationReference? itemReference = ((MonitoredItem)item).Generation;
                Assert.That(itemReference, Is.Not.Null);
                Assert.That(itemReference!.TryGetGeneration(out NodeManagerGeneration? itemGeneration), Is.True);
                Assert.That(itemGeneration, Is.SameAs(original));
                Assert.That(published.ResourceOwnership, Is.SameAs(original.ResourceOwnership));
                Assert.That(itemGeneration!.Gate, Is.Not.SameAs(published.Gate));
                await reconciler.BindAsync(published, CancellationToken.None).ConfigureAwait(false);
                await reconciler.ActivateSessionAsync(published, session.Object, CancellationToken.None)
                    .ConfigureAwait(false);
                routing.Remove(facade.Object);

                if (failFirstRelease)
                {
                    await Assert.ThatAsync(
                        async () => await reconciler.UnbindRetiredAsync(
                            published, true, CancellationToken.None).ConfigureAwait(false),
                        Throws.TypeOf<ServiceResultException>()).ConfigureAwait(false);
                }
                await reconciler.UnbindRetiredAsync(published, true, CancellationToken.None).ConfigureAwait(false);
                await reconciler.UnbindRetiredAsync(published, true, CancellationToken.None).ConfigureAwait(false);

                resource.Verify(value => value.SubscribeToAllEventsAsync(
                    It.IsAny<OperationContext>(), It.IsAny<uint>(), item, false, It.IsAny<CancellationToken>()),
                    Times.Once);
                facade.Verify(value => value.SubscribeToAllEventsAsync(
                    It.IsAny<OperationContext>(), It.IsAny<uint>(), item, false, It.IsAny<CancellationToken>()),
                    Times.Once);
                resource.Verify(value => value.SubscribeToAllEventsAsync(
                    It.IsAny<OperationContext>(), It.IsAny<uint>(), item, true, It.IsAny<CancellationToken>()),
                    Times.Exactly(failFirstRelease ? 2 : 1));
                facade.Verify(value => value.SubscribeToAllEventsAsync(
                    It.IsAny<OperationContext>(), It.IsAny<uint>(), item, true, It.IsAny<CancellationToken>()),
                    Times.Once);
                resource.Verify(value => value.SessionClosingAsync(
                    It.IsAny<OperationContext>(), sessionId, false, It.IsAny<CancellationToken>()), Times.Once);
                facade.Verify(value => value.SessionClosingAsync(
                    It.IsAny<OperationContext>(), sessionId, false, It.IsAny<CancellationToken>()), Times.Once);
            }
        }

        /// <summary>
        /// Creates a live all-events item in the deterministic server's event manager.
        /// </summary>
        private static IEventMonitoredItem CreateAllEventsItem(
            EventManager events,
            IAsyncNodeManager manager,
            OperationContext context,
            MonitoredItemIdFactory? ids = null)
        {
            return events.CreateMonitoredItem(
                context, manager, null!, 1, ids ?? new MonitoredItemIdFactory(), TimestampsToReturn.Both, 1000,
                new MonitoredItemCreateRequest
                {
                    ItemToMonitor = new ReadValueId { NodeId = ObjectIds.Server, AttributeId = Attributes.EventNotifier },
                    MonitoringMode = MonitoringMode.Reporting,
                    RequestedParameters = new MonitoringParameters
                    {
                        ClientHandle = 1,
                        SamplingInterval = 0,
                        QueueSize = 10,
                        DiscardOldest = true
                    }
                },
                new EventFilter(), createDurable: false);
        }

        /// <summary>
        /// Two SessionClosing notifications spanning retirement and later reconciliation release one binding once.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task DoubleSessionClosingAcrossRetirementReleasesRecordedBindingOnceAsync(
            bool deleteSubscriptions)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                var session = new Mock<ISession>();
                var sessionId = new NodeId("DoubleClosingRetirement", 2);
                session.SetupGet(value => value.Id).Returns(sessionId);
                session.SetupGet(value => value.Activated).Returns(true);
                session.SetupGet(value => value.EffectiveIdentity).Returns(new UserIdentity());
                var sessions = new Mock<ISessionManager>();
                sessions.Setup(value => value.GetSessions()).Returns([session.Object]);
                server.SetupGet(value => value.SessionManager).Returns(sessions.Object);
                var manager = new Mock<IAsyncNodeManager>();
                await using MasterNodeManager master = DeterministicServerMock.CreateMasterNodeManager(
                    server, [manager.Object]);
                NodeManagerGeneration generation = master.Generations.GetOrCreate(manager.Object);
                using var context = new OperationContext(session.Object, DiagnosticsMasks.None);
                await master.SessionActivatedAsync(context, sessionId).ConfigureAwait(false);
                Assert.That(generation.SessionBindings, Has.Count.EqualTo(1));
                var closeAdmissions = new List<long>();
                Mock.Get(master.ConfigurationNodeManager!).Setup(value => value.SessionClosingAsync(
                    It.IsAny<OperationContext>(), sessionId, deleteSubscriptions, It.IsAny<CancellationToken>()))
                    .Callback(() =>
                    {
                        closeAdmissions.Add(generation.Gate.ActiveCount);
                        generation.Gate.Retire();
                    })
                    .Returns(default(ValueTask));

                await master.SessionClosingAsync(context, sessionId, deleteSubscriptions).ConfigureAwait(false);
                await master.SessionClosingAsync(context, sessionId, deleteSubscriptions).ConfigureAwait(false);
                await master.GenerationReconciler.UnbindRetiredAsync(
                    generation, false, CancellationToken.None).ConfigureAwait(false);
                await master.GenerationReconciler.UnbindRetiredAsync(
                    generation, false, CancellationToken.None).ConfigureAwait(false);

                manager.Verify(value => value.SessionActivatedAsync(
                    It.IsAny<OperationContext>(), sessionId, It.IsAny<CancellationToken>()), Times.Once);
                manager.Verify(value => value.SessionClosingAsync(
                    It.IsAny<OperationContext>(), sessionId, deleteSubscriptions, It.IsAny<CancellationToken>()),
                    Times.Once);
                manager.Verify(value => value.SessionClosingAsync(
                    It.IsAny<OperationContext>(), sessionId, It.IsAny<bool>(), It.IsAny<CancellationToken>()),
                    Times.Once);
                Assert.That(closeAdmissions, Is.EqualTo(new long[] { 1, 0 }),
                    "Both closes ran; only the first owned the application generation admission.");
                Assert.That(generation.SessionBindings, Is.Empty);
                Assert.That(generation.Gate.State, Is.EqualTo(NodeManagerGenerationState.Retiring));
                Assert.That(generation.Gate.ActiveCount, Is.Zero);
            }
        }

        /// <summary>
        /// A replacement session that equals the original by its own equality is still tracked as a distinct
        /// activation, both when the activation is in progress at observation time and when it starts later.
        /// </summary>
        [Test]
        public void EqualReplacementSessionsAreTrackedAsDistinctActivations()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                ISession original = CreateEqualSession();
                ISession replacement = CreateEqualSession();
                Assert.That(original, Is.EqualTo(replacement), "Precondition: the sessions compare equal.");
                Assert.That(original, Is.Not.SameAs(replacement));
                Assert.That(original.GetHashCode(), Is.EqualTo(replacement.GetHashCode()));

                var reconciler = new GenerationReconciler(server.Object);

                // Both activations in progress before the commit starts observing.
                using (reconciler.BeginActivation(original))
                using (reconciler.BeginActivation(replacement))
                using (GenerationReconciler.ActivationObserver observer = reconciler.ObserveActivations())
                {
                    Assert.That(observer.Sessions, Has.Count.EqualTo(2));
                    Assert.That(observer.Sessions, Has.Some.SameAs(original));
                    Assert.That(observer.Sessions, Has.Some.SameAs(replacement));
                }

                // Both activations start while the commit observes.
                using (GenerationReconciler.ActivationObserver observer = reconciler.ObserveActivations())
                using (reconciler.BeginActivation(original))
                using (reconciler.BeginActivation(replacement))
                {
                    Assert.That(observer.Sessions, Has.Count.EqualTo(2));
                    Assert.That(observer.Sessions, Has.Some.SameAs(original));
                    Assert.That(observer.Sessions, Has.Some.SameAs(replacement));
                }

                // Ending the original activation leaves the replacement in progress.
                using (reconciler.BeginActivation(replacement))
                {
                    reconciler.BeginActivation(original).Dispose();
                    using GenerationReconciler.ActivationObserver observer = reconciler.ObserveActivations();
                    Assert.That(observer.Sessions, Has.Count.EqualTo(1));
                    Assert.That(observer.Sessions[0], Is.SameAs(replacement));
                }
            }

            static ISession CreateEqualSession()
            {
                var session = new Mock<ISession>();
                session.Setup(value => value.Equals(It.IsAny<object>()))
                    .Returns<object>(other => other is ISession);
                session.Setup(value => value.GetHashCode()).Returns(42);
                return session.Object;
            }
        }
    }
}
