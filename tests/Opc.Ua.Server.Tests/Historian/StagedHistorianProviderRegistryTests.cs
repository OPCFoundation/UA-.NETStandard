// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#pragma warning disable CA2000

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.Historian;
using Opc.Ua.Server.Historian.InMemory;

namespace Opc.Ua.Server.Tests.Historian
{
    [TestFixture]
    [Category("Historian")]
    [NonParallelizable]
    public sealed class StagedHistorianProviderRegistryTests
    {
        private const string kNamespaceUri = "urn:test:staged-historian";

        /// <summary>
        /// Retirement permits private binding cleanup without restoring withdrawn bindings or changing a successor.
        /// </summary>
        [TestCase(0, false)]
        [TestCase(0, true)]
        [TestCase(1, false)]
        [TestCase(1, true)]
        [TestCase(2, false)]
        [TestCase(2, true)]
        public void RetiredBindingCleanupPreservesSuccessorAndBorrowedProvider(int kind, bool sameProvider)
        {
            using var borrowed = new BorrowedSingletonProvider();
            var namespaceTable = new NamespaceTable();
            ushort namespaceIndex = namespaceTable.GetIndexOrAppend(kNamespaceUri);
            var nodeId = new NodeId("retired-node", namespaceIndex);
            var namespaceNode = new NodeId("namespace-node", namespaceIndex);
            var defaultNode = new NodeId("default-node", 0);
            using var serving = new HistorianProviderRegistry(namespaceTable);
            serving.RegisterDefault(borrowed, ownsProvider: false);
            using var previous = new StagedHistorianProviderRegistry(namespaceTable, serving, new object());
            using var successor = new StagedHistorianProviderRegistry(namespaceTable, serving, new object());
            var original = new TrackingProvider();
            TrackingProvider replacement = sameProvider ? original : new TrackingProvider();
            previous.RegisterForNode(nodeId, original);
            previous.RegisterForNamespace(kNamespaceUri, original);
            Assert.That(previous.ResolveForHistorization(defaultNode), Is.SameAs(borrowed));
            previous.Publish();
            Assert.That(previous.Retire(), Is.True);
            successor.RegisterForNode(nodeId, replacement);
            successor.RegisterForNamespace(kNamespaceUri, replacement);
            successor.RegisterDefault(replacement);
            successor.Publish();

            if (kind == 0)
            {
                Assert.That(previous.UnregisterForNode(nodeId), Is.True);
                Assert.That(previous.UnregisterForNode(nodeId), Is.False);
            }
            else if (kind == 1)
            {
                Assert.That(previous.UnregisterForNamespace(kNamespaceUri), Is.True);
                Assert.That(previous.UnregisterForNamespace(kNamespaceUri), Is.False);
            }
            else
            {
                previous.ClearDefault();
                previous.ClearDefault();
            }

            Assert.That(serving.Resolve(nodeId), Is.SameAs(replacement));
            Assert.That(serving.Resolve(namespaceNode), Is.SameAs(replacement));
            Assert.That(serving.Resolve(defaultNode), Is.SameAs(replacement));
            Assert.That(() => previous.RegisterForNode(nodeId, original), Throws.TypeOf<ObjectDisposedException>());
            Assert.That(() => previous.RegisterForNamespace(kNamespaceUri, original),
                Throws.TypeOf<ObjectDisposedException>());
            Assert.That(() => previous.RegisterDefault(original), Throws.TypeOf<ObjectDisposedException>());
            Assert.That(() => previous.Publish(), Throws.TypeOf<ObjectDisposedException>());
            previous.Dispose();
            Assert.That(() => previous.UnregisterForNode(nodeId), Throws.TypeOf<ObjectDisposedException>());
            Assert.That(() => previous.UnregisterForNamespace(kNamespaceUri), Throws.TypeOf<ObjectDisposedException>());
            Assert.That(() => previous.ClearDefault(), Throws.TypeOf<ObjectDisposedException>());
            Assert.That(borrowed.DisposeCount, Is.Zero);
            Assert.That(original.DisposeCount, Is.Zero);
            Assert.That(replacement.DisposeCount, Is.Zero);
            Assert.That(serving.Resolve(defaultNode), Is.SameAs(replacement));
            successor.Dispose();
            serving.Dispose();
            Assert.That(original.DisposeCount, Is.EqualTo(1));
            Assert.That(replacement.DisposeCount, Is.EqualTo(1));
            Assert.That(borrowed.DisposeCount, Is.Zero);
        }

        /// <summary>
        /// Live exact-node registrations supersede scoped ownership without allowing its release to undo the successor.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task PublishedExactReplacementSurvivesPreviousScopedReleaseAsync(bool sameProvider)
        {
            var namespaceTable = new NamespaceTable();
            using var serving = new HistorianProviderRegistry(namespaceTable);
            using var candidate = new StagedHistorianProviderRegistry(namespaceTable, serving, new object());
            var previous = new TrackingProvider();
            var replacement = sameProvider ? previous : new TrackingProvider();
            var node = new BaseDataVariableState(null)
            {
                NodeId = new NodeId("live-exact-replacement", 0),
                AccessLevel = AccessLevels.CurrentRead,
                UserAccessLevel = AccessLevels.CurrentRead
            };
            Assert.That(candidate.TryRegisterForNode(node, previous, out IDisposable? binding), Is.True);
            Assert.That(binding, Is.InstanceOf<IHistorianNodeBinding>());
            using (binding)
            {
                Assert.That(() => candidate.RegisterForNode(node.NodeId, replacement),
                    Throws.InvalidOperationException);
                candidate.Publish();
                candidate.RegisterForNode(node.NodeId, replacement);
                node.Historizing = true;
                node.AccessLevel = AccessLevels.HistoryRead | AccessLevels.HistoryWrite;
                node.UserAccessLevel = AccessLevels.HistoryRead | AccessLevels.HistoryWrite;
                int cleanupCalls = 0;
                await ((IHistorianNodeBinding)binding!).ReleaseAsync(() =>
                {
                    cleanupCalls++;
                    return default;
                }).ConfigureAwait(false);

                Assert.That(cleanupCalls, Is.Zero);
                Assert.That(candidate.Resolve(node.NodeId), Is.SameAs(replacement));
                Assert.That(serving.Resolve(node.NodeId), Is.SameAs(replacement));
                Assert.That(serving.Providers.Contains(replacement), Is.True);
                Assert.That(node.Historizing, Is.True);
                Assert.That(node.AccessLevel, Is.EqualTo(AccessLevels.HistoryRead | AccessLevels.HistoryWrite));
                Assert.That(node.UserAccessLevel, Is.EqualTo(AccessLevels.HistoryRead | AccessLevels.HistoryWrite));
            }

            Assert.That(serving.Resolve(node.NodeId), Is.SameAs(replacement));
            candidate.Dispose();
            Assert.That(previous.DisposeCount, Is.Zero);
            Assert.That(replacement.DisposeCount, Is.Zero);
            serving.Dispose();
            Assert.That(previous.DisposeCount, Is.EqualTo(1));
            Assert.That(replacement.DisposeCount, Is.EqualTo(1));
        }

        /// <summary>
        /// Scoped bindings stay private until publication and restore attributes when released.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public void ScopedBindingPublishesAndRestoresOwnedAttributes(bool publishBeforeBinding)
        {
            var namespaceTable = new NamespaceTable();
            using var serving = new HistorianProviderRegistry(namespaceTable);
            using var candidate = new StagedHistorianProviderRegistry(namespaceTable, serving, new object());
            var provider = new TrackingProvider();
            var node = new BaseDataVariableState(null)
            {
                NodeId = new NodeId("scoped-node", 0),
                AccessLevel = AccessLevels.CurrentRead,
                UserAccessLevel = AccessLevels.CurrentRead
            };
            if (publishBeforeBinding)
            {
                candidate.Publish();
            }

            Assert.That(candidate.TryRegisterForNode(node, provider, out IDisposable? binding), Is.True);
            using (binding)
            {
                Assert.That(candidate.Resolve(node.NodeId), Is.SameAs(provider));
                Assert.That(serving.Resolve(node.NodeId), Is.SameAs(publishBeforeBinding ? provider : null));
                Assert.That(candidate.TryRegisterForNode(node, provider, out IDisposable? duplicate), Is.False);
                Assert.That(duplicate, Is.Null);
                node.Historizing = true;
                node.AccessLevel |= AccessLevels.HistoryRead;
                node.UserAccessLevel |= AccessLevels.HistoryRead;
                candidate.Publish();
                Assert.That(serving.Resolve(node.NodeId), Is.SameAs(provider));
            }

            Assert.That(candidate.Resolve(node.NodeId), Is.Null);
            Assert.That(serving.Resolve(node.NodeId), Is.Null);
            Assert.That(node.Historizing, Is.False);
            Assert.That(node.AccessLevel, Is.EqualTo(AccessLevels.CurrentRead));
            Assert.That(node.UserAccessLevel, Is.EqualTo(AccessLevels.CurrentRead));
            Assert.That(provider.DisposeCount, Is.Zero);
            candidate.Dispose();
            Assert.That(provider.DisposeCount, Is.Zero);
            serving.Dispose();
            Assert.That(provider.DisposeCount, Is.EqualTo(1));
        }

        /// <summary>
        /// Asynchronous scoped release reserves the node and shares its cleanup failure with every caller.
        /// </summary>
        [Test]
        public async Task ScopedReleaseSharesFailureAndWithdrawsPublishedBindingAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var namespaceTable = new NamespaceTable();
            using var serving = new HistorianProviderRegistry(namespaceTable);
            using var candidate = new StagedHistorianProviderRegistry(namespaceTable, serving, new object());
            var provider = new TrackingProvider();
            var nodeId = new NodeId("async-scoped-node", 0);
            Assert.That(candidate.TryRegisterForNode(nodeId, provider, out IDisposable? binding), Is.True);
            Assert.That(binding, Is.InstanceOf<IHistorianNodeBinding>());
            using (binding)
            {
                var scoped = (IHistorianNodeBinding)binding!;
                candidate.Publish();
                int cleanupCalls = 0;
                var finish = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var failure = new InvalidOperationException("Scoped metadata cleanup failed.");
                Task first = scoped.ReleaseAsync(async () =>
                {
                    cleanupCalls++;
                    await finish.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                    throw failure;
                }).AsTask();
                try
                {
                    Task second = scoped.ReleaseAsync(() => throw new InvalidOperationException(
                        "A second cleanup must not run.")).AsTask();
                    Assert.That(second, Is.SameAs(first));
                    Assert.That(cleanupCalls, Is.EqualTo(1));
                    binding!.Dispose();
                    Assert.That(serving.Resolve(nodeId), Is.SameAs(provider));
                    Assert.That(candidate.TryRegisterForNode(nodeId, provider, out IDisposable? duplicate), Is.False);
                    Assert.That(duplicate, Is.Null);
                }
                finally
                {
                    finish.TrySetResult(true);
                }

                InvalidOperationException? caught = null;
                try
                {
                    await first.ConfigureAwait(false);
                }
                catch (InvalidOperationException exception)
                {
                    caught = exception;
                }
                Assert.That(caught, Is.SameAs(failure));
                Assert.That(async () => await scoped.ReleaseAsync(() => default).ConfigureAwait(false),
                    Throws.Exception.SameAs(failure));
                Assert.That(cleanupCalls, Is.EqualTo(1));
                Assert.That(candidate.Resolve(nodeId), Is.Null);
                Assert.That(serving.Resolve(nodeId), Is.Null);
            }
        }

        /// <summary>
        /// A staged replacement preserves the previous binding until commit and restores it on rollback.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public void ScopedReplacementPublishesOnlyCommittedProvider(bool commit)
        {
            var namespaceTable = new NamespaceTable();
            using var serving = new HistorianProviderRegistry(namespaceTable);
            using var candidate = new StagedHistorianProviderRegistry(namespaceTable, serving, new object());
            var previous = new TrackingProvider();
            var replacement = new TrackingProvider();
            var node = new BaseDataVariableState(null)
            {
                NodeId = new NodeId("replacement-node", 0),
                AccessLevel = AccessLevels.CurrentRead,
                UserAccessLevel = AccessLevels.CurrentRead
            };
            Assert.That(candidate.TryRegisterForNode(node, previous, out IDisposable? binding), Is.True);
            using (binding)
            {
                candidate.Publish();
                using (IHistorianNodeReplacement transaction =
                    ((IHistorianNodeReplacementRegistry)candidate).BeginNodeReplacement(node, replacement))
                {
                    node.Historizing = true;
                    Assert.That(candidate.Resolve(node.NodeId), Is.SameAs(previous));
                    Assert.That(serving.Resolve(node.NodeId), Is.SameAs(previous));
                    if (commit)
                    {
                        transaction.Commit();
                    }
                }

                Assert.That(node.Historizing, Is.EqualTo(commit));
                Assert.That(candidate.Resolve(node.NodeId), Is.SameAs(commit ? replacement : previous));
                Assert.That(serving.Resolve(node.NodeId), Is.SameAs(commit ? replacement : previous));
            }

            Assert.That(node.Historizing, Is.EqualTo(commit));
            Assert.That(candidate.Resolve(node.NodeId), Is.SameAs(commit ? replacement : null));
            Assert.That(serving.Resolve(node.NodeId), Is.SameAs(commit ? replacement : null));
            Assert.That(previous.DisposeCount, Is.Zero);
            candidate.Dispose();
            serving.Dispose();
            Assert.That(previous.DisposeCount, Is.EqualTo(1));
            Assert.That(replacement.DisposeCount, Is.EqualTo(commit ? 1 : 0));
        }

        /// <summary>
        /// Scoped registration and replacement do not transfer a borrowed serving provider's disposal lifetime.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public void ScopedPublicationPreservesBorrowedProviderOwnership(bool replace)
        {
            var namespaceTable = new NamespaceTable();
            using var provider = new BorrowedSingletonProvider();
            using var serving = new HistorianProviderRegistry(namespaceTable);
            serving.RegisterDefault(provider, ownsProvider: false);
            using var candidate = new StagedHistorianProviderRegistry(namespaceTable, serving, new object());
            var node = new BaseDataVariableState(null) { NodeId = new NodeId("borrowed-scoped-node", 0) };
            if (replace)
            {
                using IHistorianNodeReplacement transaction =
                    ((IHistorianNodeReplacementRegistry)candidate).BeginNodeReplacement(node, provider);
                transaction.Commit();
            }
            else
            {
                Assert.That(candidate.TryRegisterForNode(node, provider, out IDisposable? binding), Is.True);
                using (binding)
                {
                    candidate.Publish();
                    Assert.That(serving.Resolve(node.NodeId), Is.SameAs(provider));
                    Assert.That(((IHistorianOwnedProviderRegistry)serving).OwnsProvider(provider), Is.False);
                }
            }

            candidate.Publish();
            Assert.That(((IHistorianOwnedProviderRegistry)serving).OwnsProvider(provider), Is.False);
            candidate.Dispose();
            serving.Dispose();
            Assert.That(provider.DisposeCount, Is.Zero);
        }

        /// <summary>
        /// Explicit node ownership survives staging, publication, route removal and registry disposal.
        /// </summary>
        [Test]
        public void ExplicitNodeOwnershipSurvivesCandidateLifecycle(
            [Values("Abort", "Publish", "PublishedRegistration")] string lifecycle,
            [Values] bool unregister,
            [Values] bool ownsProvider)
        {
            var namespaceTable = new NamespaceTable();
            using var serving = new HistorianProviderRegistry(namespaceTable);
            using var candidate =
                new StagedHistorianProviderRegistry(namespaceTable, serving, new object());
            var provider = new TrackingProvider();
            var nodeId = new NodeId("explicit-ownership", 0);
            IHistorianProviderRegistry registry = candidate;
            if (lifecycle == "PublishedRegistration")
            {
                candidate.Publish();
            }

            registry.RegisterForNode(nodeId, provider, ownsProvider);

            Assert.That(candidate.Resolve(nodeId), Is.SameAs(provider));
            if (lifecycle == "PublishedRegistration")
            {
                Assert.That(serving.Resolve(nodeId), Is.SameAs(provider));
            }
            else
            {
                Assert.That(serving.Resolve(nodeId), Is.Null);
            }
            if (lifecycle == "Publish")
            {
                candidate.Publish();
                Assert.That(serving.Resolve(nodeId), Is.SameAs(provider));
            }
            if (unregister)
            {
                Assert.That(candidate.UnregisterForNode(nodeId), Is.True);
                Assert.That(candidate.Resolve(nodeId), Is.Null);
                Assert.That(serving.Resolve(nodeId), Is.Null);
            }

            candidate.Dispose();
            Assert.That(serving.Resolve(nodeId), Is.Null);
            serving.Dispose();
            Assert.That(provider.DisposeCount, Is.EqualTo(ownsProvider ? 1 : 0));
            if (!ownsProvider)
            {
                provider.Dispose();
            }
        }

        /// <summary>
        /// Fluent historization borrows a direct serving default without creating staged state.
        /// </summary>
        [Test]
        public void PlainServingDefaultDoesNotCreateCandidateRegistration()
        {
            var namespaceTable = new NamespaceTable();
            using var serving = new HistorianProviderRegistry(namespaceTable);
            var provider = new TrackingProvider();
            serving.RegisterDefault(provider);
            using var candidate =
                new StagedHistorianProviderRegistry(namespaceTable, serving, new object());

            Assert.That(candidate.ResolveForHistorization(new NodeId("node", 0)), Is.SameAs(provider));
            Assert.That(candidate.HasRegistrations, Is.False);

            candidate.Dispose();
            Assert.That(provider.DisposeCount, Is.Zero);
        }

        /// <summary>
        /// A candidate that uses a historian which is serving registers its nodes when it is published,
        /// and never when it fails. What the application sets meanwhile is newer.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public async Task NodesOfTheHistorianAreRegisteredWhenTheCandidateIsPublishedAsync(bool publish)
        {
            var known = new NodeId("known", 1);
            var added = new NodeId("added", 1);
            var changed = new NodeId("changed", 1);
            var confirmed = new NodeId("confirmed", 1);
            var before = new HistorianNodeCapabilities { Definition = "before" };
            var staged = new HistorianNodeCapabilities { Definition = "staged" };
            var newest = new HistorianNodeCapabilities { Definition = "newest" };
            var namespaceTable = new NamespaceTable();
            using var historian = new InMemoryHistorianProvider();
            using var serving = new HistorianProviderRegistry(namespaceTable);
            using var candidate = new StagedHistorianProviderRegistry(namespaceTable, serving, new object());
            historian.Register(known, before);
            historian.Register(confirmed, before);

            candidate.RegisterWhenPublished(historian, known, newest);
            candidate.RegisterWhenPublished(historian, known, staged);
            candidate.RegisterWhenPublished(historian, added, null);
            candidate.RegisterWhenPublished(historian, changed, staged);
            candidate.RegisterWhenPublished(historian, confirmed, staged);
            historian.SetCapabilities(changed, newest);
            // the application decides for the capabilities the node has already.
            historian.SetCapabilities(confirmed, before);

            Assert.That(
                () => candidate.RegisterWhenPublished(historian, NodeId.Null, staged), Throws.ArgumentException);
            await AssertStateAsync(before, isAdded: false).ConfigureAwait(false);
            Assert.That(candidate.Published.IsCompleted, Is.False);
            if (publish)
            {
                candidate.PublishNodes();
                await AssertStateAsync(staged, isAdded: true).ConfigureAwait(false);

                // a node that is historized later is registered at once.
                candidate.RegisterWhenPublished(historian, known, newest);
                await AssertStateAsync(newest, isAdded: true).ConfigureAwait(false);
            }
            else
            {
                candidate.Retire();
                candidate.Dispose();
                await AssertStateAsync(before, isAdded: false).ConfigureAwait(false);
            }
            Assert.That(await candidate.Published.ConfigureAwait(false), Is.EqualTo(publish));
            // also a node that keeps newer capabilities has an archive then.
            Assert.That(historian.Forget(changed), Is.EqualTo(publish));

            async Task AssertStateAsync(HistorianNodeCapabilities expected, bool isAdded)
            {
                Assert.That(
                    await historian.GetCapabilitiesAsync(known, default).ConfigureAwait(false), Is.SameAs(expected));
                Assert.That(
                    await historian.GetCapabilitiesAsync(changed, default).ConfigureAwait(false), Is.SameAs(newest));
                Assert.That(
                    await historian.GetCapabilitiesAsync(confirmed, default).ConfigureAwait(false), Is.SameAs(before));
                Assert.That(
                    await historian.IsHistorizingAsync(added, default).ConfigureAwait(false), Is.EqualTo(isAdded));
            }
        }

        /// <summary>
        /// What a candidate derived from its capabilities follows the ones the application set until the
        /// publication. A node that fails does not keep the others from it.
        /// </summary>
        [Test]
        public async Task NodesFollowTheCapabilitiesTheyArePublishedWithAsync()
        {
            var kept = new NodeId("kept", 1);
            var failing = new NodeId("failing", 1);
            var changed = new NodeId("changed", 1);
            var staged = new HistorianNodeCapabilities { Definition = "staged" };
            var newest = new HistorianNodeCapabilities { Definition = "newest" };
            var namespaceTable = new NamespaceTable();
            using var historian = new InMemoryHistorianProvider();
            using var serving = new HistorianProviderRegistry(namespaceTable);
            using var candidate = new StagedHistorianProviderRegistry(namespaceTable, serving, new object());
            var adjusted = new List<string>();
            var addressSpaces = new List<IAddressSpaceEditor?>();
            IAddressSpaceEditor editor = Mock.Of<IAddressSpaceEditor>();
            var failed = new List<NodeId>();
            foreach (NodeId nodeId in new[] { kept, failing, changed })
            {
                candidate.RegisterWhenPublished(historian, nodeId, staged);
                candidate.AdjustWhenPublished(historian, nodeId, staged, (current, addressSpace) =>
                {
                    adjusted.Add(nodeId.IdentifierAsString + " " + current.Definition);
                    if (nodeId == failing)
                    {
                        throw new InvalidOperationException("The node cannot change.");
                    }
                    addressSpaces.Add(addressSpace);
                    return default;
                });
            }
            historian.SetCapabilities(failing, newest);
            historian.SetCapabilities(changed, newest);

            await AdjustAsync().ConfigureAwait(false);
            Assert.That(adjusted, Is.Empty);
            candidate.PublishNodes();
            await AdjustAsync().ConfigureAwait(false);
            await AdjustAsync().ConfigureAwait(false);

            Assert.That(adjusted, Is.EqualTo(s_adjusted));
            Assert.That(failed, Is.EqualTo(new[] { failing }));
            Assert.That(addressSpaces, Is.EqualTo(new[] { editor }));

            ValueTask AdjustAsync()
            {
                return candidate.AdjustNodesAsync(editor, (nodeId, _) => failed.Add(nodeId));
            }
        }

        private static readonly string[] s_adjusted = ["failing newest", "changed newest"];

        /// <summary>
        /// The capture of the events of a node gets the capabilities the node is published with before it
        /// writes what it kept. One that fails neither fails the publication nor keeps the others from it.
        /// </summary>
        [Test]
        public async Task CapturesGetTheirCapabilitiesBeforeTheyAreReleasedAsync()
        {
            var kept = new NodeId("kept", 1);
            var failing = new NodeId("failing", 1);
            var changed = new NodeId("changed", 1);
            var staged = new HistorianNodeCapabilities { Definition = "staged" };
            var newest = new HistorianNodeCapabilities { Definition = "newest" };
            var namespaceTable = new NamespaceTable();
            using var historian = new InMemoryHistorianProvider();
            using var serving = new HistorianProviderRegistry(namespaceTable);
            using var candidate = new StagedHistorianProviderRegistry(namespaceTable, serving, new object());
            var applied = new List<string>();
            var failed = new List<NodeId>();
            foreach (NodeId nodeId in new[] { kept, failing, changed })
            {
                candidate.RegisterWhenPublished(historian, nodeId, staged);
                candidate.ApplyWhenPublished(historian, nodeId, staged, current =>
                {
                    Assert.That(candidate.Published.IsCompleted, Is.False);
                    applied.Add(nodeId.IdentifierAsString + " " + current.Definition);
                    if (nodeId == failing)
                    {
                        throw new InvalidOperationException("The capabilities are not valid.");
                    }
                });
            }
            historian.SetCapabilities(failing, newest);
            historian.SetCapabilities(changed, newest);

            candidate.PublishNodes();
            Assert.That(applied, Is.EqualTo(s_adjusted));
            Assert.That(candidate.Published.IsCompleted, Is.True);
            await candidate.AdjustNodesAsync(null, (nodeId, _) => failed.Add(nodeId)).ConfigureAwait(false);
            Assert.That(failed, Is.EqualTo(new[] { failing }));

            candidate.ApplyWhenPublished(historian, kept, newest, _ => applied.Add("late"));
            candidate.PublishNodes();
            Assert.That(applied, Is.EqualTo(s_adjusted));
        }

        [Test]
        public void CandidateRegistrationsRemainPrivateUntilPublishAndPreserveScopePrecedence()
        {
            const string otherNamespaceUri = "urn:test:staged-historian:other";
            var namespaceTable = new NamespaceTable();
            namespaceTable.Append(kNamespaceUri);
            namespaceTable.Append(otherNamespaceUri);
            var serving = new HistorianProviderRegistry(namespaceTable);
            var legacyNode = new TrackingProvider();
            var legacyNamespace = new TrackingProvider();
            var legacyOtherNamespace = new TrackingProvider();
            var legacyDefault = new TrackingProvider();
            var candidateNode = new TrackingProvider();
            var candidateNamespace = new TrackingProvider();
            var candidateDefault = new TrackingProvider();
            var exactNode = new NodeId("exact-node", 1);
            var servingExactNode = new NodeId("serving-exact-node", 1);
            var servingOtherNamespaceNode = new NodeId("serving-other-namespace-node", 2);
            object owner = new();
            using var candidate = new StagedHistorianProviderRegistry(namespaceTable, serving, owner);

            serving.RegisterDefault(legacyDefault);
            serving.RegisterForNamespace(kNamespaceUri, legacyNamespace);
            serving.RegisterForNamespace(otherNamespaceUri, legacyOtherNamespace);
            serving.RegisterForNode(exactNode, legacyNode);
            var servingExact = new TrackingProvider();
            serving.RegisterForNode(servingExactNode, servingExact);
            candidate.RegisterDefault(candidateDefault);
            candidate.RegisterForNamespace(kNamespaceUri, candidateNamespace);
            candidate.RegisterForNode(exactNode, candidateNode);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(candidate.Resolve(exactNode), Is.SameAs(candidateNode));
                Assert.That(candidate.Resolve(servingExactNode), Is.SameAs(servingExact));
                Assert.That(
                    candidate.Resolve(new NodeId("namespace-node", 1)),
                    Is.SameAs(candidateNamespace));
                Assert.That(candidate.Resolve(new NodeId("default-node", 0)), Is.SameAs(candidateDefault));
                Assert.That(
                    candidate.Resolve(servingOtherNamespaceNode),
                    Is.SameAs(legacyOtherNamespace));
                Assert.That(serving.Resolve(exactNode), Is.SameAs(legacyNode));
                Assert.That(
                    serving.Resolve(new NodeId("namespace-node", 1)),
                    Is.SameAs(legacyNamespace));
                Assert.That(serving.Resolve(new NodeId("default-node", 0)), Is.SameAs(legacyDefault));
                Assert.That(candidate.Providers.Contains(candidateNode), Is.True);
                Assert.That(candidate.Providers.Contains(candidateNamespace), Is.True);
                Assert.That(candidate.Providers.Contains(candidateDefault), Is.True);
            }

            candidate.Publish();
            candidate.Publish();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(serving.Resolve(exactNode), Is.SameAs(candidateNode));
                Assert.That(serving.Resolve(servingExactNode), Is.SameAs(servingExact));
                Assert.That(
                    serving.Resolve(new NodeId("namespace-node", 1)),
                    Is.SameAs(candidateNamespace));
                Assert.That(serving.Resolve(new NodeId("default-node", 0)), Is.SameAs(candidateDefault));
                Assert.That(
                    serving.Resolve(servingOtherNamespaceNode),
                    Is.SameAs(legacyOtherNamespace));
                Assert.That(serving.Providers.Contains(candidateNode), Is.True);
                Assert.That(serving.Providers.Contains(candidateNamespace), Is.True);
                Assert.That(serving.Providers.Contains(candidateDefault), Is.True);
            }

            candidate.Dispose();
            serving.Dispose();
            Assert.That(candidateNode.DisposeCount, Is.EqualTo(1));
            Assert.That(candidateNamespace.DisposeCount, Is.EqualTo(1));
            Assert.That(candidateDefault.DisposeCount, Is.EqualTo(1));
            Assert.That(legacyNode.DisposeCount, Is.EqualTo(1));
            Assert.That(legacyNamespace.DisposeCount, Is.EqualTo(1));
            Assert.That(legacyOtherNamespace.DisposeCount, Is.EqualTo(1));
            Assert.That(legacyDefault.DisposeCount, Is.EqualTo(1));
            Assert.That(servingExact.DisposeCount, Is.EqualTo(1));
        }

        /// <summary>
        /// Explicit candidate scopes override borrowed and retained bindings in either registration order.
        /// </summary>
        [Test]
        public void ExplicitCandidateRegistrationsOverrideRetainedHistorizationBindings()
        {
            ExplicitCandidateRegistrationsOverrideRetainedHistorizationBindings(false, false);
        }

        /// <summary>
        /// Explicit candidate scopes override borrowed and retained bindings in either registration order.
        /// </summary>
        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void ExplicitCandidateRegistrationsOverrideRetainedHistorizationBindings(
            bool ownedServingBindings,
            bool registerBeforeHistorization)
        {
            var namespaceTable = new NamespaceTable();
            namespaceTable.Append(kNamespaceUri);
            using var serving = new HistorianProviderRegistry(namespaceTable);
            var servingNodeProvider = new TrackingProvider();
            var servingNamespaceProvider = new TrackingProvider();
            var servingDefaultProvider = new TrackingProvider();
            var explicitNodeProvider = new TrackingProvider();
            var explicitNamespaceProvider = new TrackingProvider();
            var explicitDefaultProvider = new TrackingProvider();
            var nodeId = new NodeId("historized-node", 1);
            var namespaceNodeId = new NodeId("historized-namespace-node", 1);
            var defaultNodeId = new NodeId("historized-default-node", 0);
            using var predecessor =
                new StagedHistorianProviderRegistry(namespaceTable, serving, new object());
            IHistorianProviderRegistry original = ownedServingBindings ? predecessor : serving;
            original.RegisterForNode(nodeId, servingNodeProvider);
            original.RegisterForNamespace(kNamespaceUri, servingNamespaceProvider);
            original.RegisterDefault(servingDefaultProvider);
            if (ownedServingBindings)
            {
                predecessor.Publish();
            }
            using var candidate =
                new StagedHistorianProviderRegistry(namespaceTable, serving, new object());

            if (registerBeforeHistorization)
            {
                RegisterExplicitProviders();
            }
            Assert.That(candidate.ResolveForHistorization(nodeId),
                Is.SameAs(registerBeforeHistorization ? explicitNodeProvider : servingNodeProvider));
            Assert.That(
                candidate.ResolveForHistorization(namespaceNodeId),
                Is.SameAs(registerBeforeHistorization ? explicitNamespaceProvider : servingNamespaceProvider));
            Assert.That(
                candidate.ResolveForHistorization(defaultNodeId),
                Is.SameAs(registerBeforeHistorization ? explicitDefaultProvider : servingDefaultProvider));

            if (!registerBeforeHistorization)
            {
                Assert.That(candidate.HasRegistrations, Is.EqualTo(ownedServingBindings),
                    "Only bindings owned by a predecessor generation require candidate retention.");
                Assert.That(candidate.RequiresReadiness, Is.False,
                    "Retaining an already serving binding does not introduce new readiness work.");
                RegisterExplicitProviders();
            }
            using (Assert.EnterMultipleScope())
            {
                Assert.That(candidate.RequiresReadiness, Is.True,
                    "Explicit candidate registrations still require readiness before publication.");
                Assert.That(candidate.Resolve(nodeId), Is.SameAs(explicitNodeProvider));
                Assert.That(candidate.Resolve(namespaceNodeId), Is.SameAs(explicitNamespaceProvider));
                Assert.That(candidate.Resolve(defaultNodeId), Is.SameAs(explicitDefaultProvider));
                Assert.That(serving.Resolve(nodeId), Is.SameAs(servingNodeProvider));
                Assert.That(serving.Resolve(namespaceNodeId), Is.SameAs(servingNamespaceProvider));
                Assert.That(serving.Resolve(defaultNodeId), Is.SameAs(servingDefaultProvider));
            }

            candidate.Publish();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(serving.Resolve(nodeId), Is.SameAs(explicitNodeProvider));
                Assert.That(serving.Resolve(namespaceNodeId), Is.SameAs(explicitNamespaceProvider));
                Assert.That(serving.Resolve(defaultNodeId), Is.SameAs(explicitDefaultProvider));
            }

            void RegisterExplicitProviders()
            {
                candidate.RegisterForNode(nodeId, explicitNodeProvider);
                candidate.RegisterForNamespace(kNamespaceUri, explicitNamespaceProvider);
                candidate.RegisterDefault(explicitDefaultProvider);
            }
        }

        /// <summary>
        /// Publishing an empty replacement removes a retained serving binding after its predecessor retires.
        /// </summary>
        [Test]
        public void EmptyReplacementPublicationRemovesRetainedServingBinding()
        {
            var namespaceTable = new NamespaceTable();
            using var serving = new HistorianProviderRegistry(namespaceTable);
            var provider = new TrackingProvider();
            using var predecessor =
                new StagedHistorianProviderRegistry(namespaceTable, serving, new object());
            using var replacement =
                new StagedHistorianProviderRegistry(namespaceTable, serving, new object());
            var nodeId = new NodeId("retained-default", 0);

            predecessor.RegisterDefault(provider);
            predecessor.Publish();
            Assert.That(replacement.ResolveForHistorization(nodeId), Is.SameAs(provider));

            replacement.ClearDefault();
            replacement.Publish();
            predecessor.Retire();

            Assert.That(serving.Resolve(nodeId), Is.Null);
        }

        /// <summary>
        /// A staged provider published by one candidate remains serving-owned when another candidate aborts.
        /// </summary>
        [Test]
        public void PublishedProviderRemainsOwnedWhenAnotherCandidateAborts()
        {
            var namespaceTable = new NamespaceTable();
            using var serving = new HistorianProviderRegistry(namespaceTable);
            var sharedProvider = new TrackingProvider();
            var publishedCandidate =
                new StagedHistorianProviderRegistry(namespaceTable, serving, new object());
            var abortedCandidate =
                new StagedHistorianProviderRegistry(namespaceTable, serving, new object());
            publishedCandidate.RegisterDefault(sharedProvider);
            abortedCandidate.RegisterForNamespace(kNamespaceUri, sharedProvider);

            publishedCandidate.Publish();
            publishedCandidate.Dispose();
            abortedCandidate.Dispose();

            Assert.That(sharedProvider.DisposeCount, Is.Zero);

            serving.Dispose();

            Assert.That(sharedProvider.DisposeCount, Is.EqualTo(1));
        }

        /// <summary>
        /// Distinct providers with equal values retain separate bindings and disposal ownership.
        /// </summary>
        /// <param name="ownsSecond">Whether the registry owns the second provider.</param>
        [TestCase(false)]
        [TestCase(true)]
        public void EqualProvidersKeepIndependentRegistryOwnership(bool ownsSecond)
        {
            using var registry = new HistorianProviderRegistry(new NamespaceTable());
            var first = new EqualHistorianProvider();
            var second = new EqualHistorianProvider();
            var firstNode = new NodeId("equal-first", 0);
            var secondNode = new NodeId("equal-second", 0);

            registry.RegisterForNode(firstNode, first);
            registry.RegisterForNode(secondNode, second, ownsProvider: ownsSecond);
            Assert.That(registry.Providers, Has.Count.EqualTo(2));
            Assert.That(registry.Resolve(firstNode), Is.SameAs(first));
            Assert.That(registry.Resolve(secondNode), Is.SameAs(second));
            Assert.That(registry.UnregisterForNode(firstNode), Is.True);
            Assert.That(registry.Providers, Has.Count.EqualTo(1));
            Assert.That(registry.Providers[0], Is.SameAs(second));

            registry.Dispose();

            Assert.That(first.DisposeCount, Is.EqualTo(1));
            Assert.That(second.DisposeCount, Is.EqualTo(ownsSecond ? 1 : 0));
        }

        /// <summary>
        /// An aborted candidate does not dispose an equal provider published by another candidate.
        /// </summary>
        [Test]
        public void EqualPublishedProviderSurvivesAnotherCandidateAbort()
        {
            var namespaceTable = new NamespaceTable();
            using var serving = new HistorianProviderRegistry(namespaceTable);
            var original = new EqualHistorianProvider();
            var shared = new EqualHistorianProvider();
            using var abortedCandidate =
                new StagedHistorianProviderRegistry(namespaceTable, serving, new object());
            using var publishedCandidate =
                new StagedHistorianProviderRegistry(namespaceTable, serving, new object());
            var originalNode = new NodeId("equal-serving", 0);
            var abortedNode = new NodeId("equal-aborted", 0);
            var publishedNode = new NodeId("equal-published", 0);

            serving.RegisterForNode(originalNode, original);
            abortedCandidate.RegisterForNode(abortedNode, shared);
            publishedCandidate.RegisterForNode(publishedNode, shared);
            Assert.That(abortedCandidate.Providers, Has.Count.EqualTo(2));

            publishedCandidate.Publish();
            abortedCandidate.Dispose();

            Assert.That(serving.Resolve(originalNode), Is.SameAs(original));
            Assert.That(serving.Resolve(publishedNode), Is.SameAs(shared));
            Assert.That(serving.Providers, Has.Count.EqualTo(2));
            Assert.That(shared.DisposeCount, Is.Zero);

            Assert.That(publishedCandidate.Retire(), Is.True);
            serving.Dispose();

            Assert.That(original.DisposeCount, Is.EqualTo(1));
            Assert.That(shared.DisposeCount, Is.EqualTo(1));
        }

        /// <summary>
        /// Candidate publication and retirement do not invoke provider-defined equality or hashing.
        /// </summary>
        [Test]
        public void CandidateLifecycleUsesProviderReferenceIdentity()
        {
            var namespaceTable = new NamespaceTable();
            using var serving = new HistorianProviderRegistry(namespaceTable);
            using var candidate =
                new StagedHistorianProviderRegistry(namespaceTable, serving, new object());
            var original = new EqualHistorianProvider();
            var first = new EqualHistorianProvider();
            var second = new EqualHistorianProvider();

            serving.RegisterForNode(new NodeId("identity-serving", 0), original);
            candidate.RegisterForNode(new NodeId("identity-first", 0), first);
            candidate.RegisterForNode(new NodeId("identity-second", 0), second);
            Assert.That(candidate.Providers, Has.Count.EqualTo(3));
            candidate.Publish();
            Assert.That(candidate.Retire(), Is.True);
            candidate.Dispose();
            serving.Dispose();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(original.EqualityChecks, Is.Zero);
                Assert.That(first.EqualityChecks, Is.Zero);
                Assert.That(second.EqualityChecks, Is.Zero);
                Assert.That(original.DisposeCount, Is.EqualTo(1));
                Assert.That(first.DisposeCount, Is.EqualTo(1));
                Assert.That(second.DisposeCount, Is.EqualTo(1));
            }
        }

        /// <summary>
        /// Shared providers held only by unpublished candidates are disposed after the last candidate releases them.
        /// </summary>
        [Test]
        public void SharedProviderAcrossAbortedCandidatesIsDisposedOnce()
        {
            var namespaceTable = new NamespaceTable();
            namespaceTable.Append(kNamespaceUri);
            using var serving = new HistorianProviderRegistry(namespaceTable);
            var sharedProvider = new TrackingProvider();
            var first = new StagedHistorianProviderRegistry(namespaceTable, serving, new object());
            var second = new StagedHistorianProviderRegistry(namespaceTable, serving, new object());
            first.RegisterDefault(sharedProvider);
            second.RegisterForNamespace(kNamespaceUri, sharedProvider);

            first.Dispose();

            Assert.That(sharedProvider.DisposeCount, Is.Zero);

            second.Dispose();

            Assert.That(sharedProvider.DisposeCount, Is.EqualTo(1));
        }

        [Test]
        public void SameOwnerReplacementRemovalAndClearUpdateCandidateAndServingSnapshots()
        {
            var namespaceTable = new NamespaceTable();
            namespaceTable.Append(kNamespaceUri);
            var serving = new HistorianProviderRegistry(namespaceTable);
            var originalNode = new TrackingProvider();
            var originalNamespace = new TrackingProvider();
            var originalDefault = new TrackingProvider();
            var firstNode = new TrackingProvider();
            var lastNode = new TrackingProvider();
            var firstNamespace = new TrackingProvider();
            var lastNamespace = new TrackingProvider();
            var firstDefault = new TrackingProvider();
            var lastDefault = new TrackingProvider();
            var nodeId = new NodeId("duplicate-node", 1);
            using var candidate = new StagedHistorianProviderRegistry(namespaceTable, serving, new object());

            serving.RegisterForNode(nodeId, originalNode);
            serving.RegisterForNamespace(kNamespaceUri, originalNamespace);
            serving.RegisterDefault(originalDefault);
            candidate.RegisterForNode(nodeId, firstNode);
            ArrayOf<IHistorianProvider> firstSnapshot = candidate.Providers;
            Assert.That(
                () => candidate.RegisterForNode(nodeId, lastNode),
                Throws.InvalidOperationException);
            Assert.That(candidate.UnregisterForNode(nodeId), Is.True);
            candidate.RegisterForNode(nodeId, lastNode);
            candidate.RegisterForNamespace(kNamespaceUri, firstNamespace);
            Assert.That(
                () => candidate.RegisterForNamespace(kNamespaceUri, lastNamespace),
                Throws.InvalidOperationException);
            Assert.That(candidate.UnregisterForNamespace(kNamespaceUri), Is.True);
            candidate.RegisterForNamespace(kNamespaceUri, lastNamespace);
            candidate.RegisterDefault(firstDefault);
            Assert.That(
                () => candidate.RegisterDefault(lastDefault),
                Throws.InvalidOperationException);
            candidate.ClearDefault();
            candidate.RegisterDefault(lastDefault);
            ArrayOf<IHistorianProvider> latestSnapshot = candidate.Providers;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(candidate.Resolve(nodeId), Is.SameAs(lastNode));
                Assert.That(
                    candidate.Resolve(new NodeId("namespace-node", 1)),
                    Is.SameAs(lastNamespace));
                Assert.That(candidate.Resolve(new NodeId("default-node", 0)), Is.SameAs(lastDefault));
                Assert.That(firstSnapshot.Contains(firstNode), Is.True);
                Assert.That(firstSnapshot.Contains(lastNode), Is.False);
                Assert.That(latestSnapshot.Contains(firstNode), Is.False);
                Assert.That(latestSnapshot.Contains(lastNode), Is.True);
            }

            candidate.Publish();
            Assert.That(serving.Resolve(nodeId), Is.SameAs(lastNode));
            Assert.That(serving.Resolve(new NodeId("namespace-node", 1)), Is.SameAs(lastNamespace));
            Assert.That(serving.Resolve(new NodeId("default-node", 0)), Is.SameAs(lastDefault));

            Assert.That(candidate.UnregisterForNode(nodeId), Is.True);
            Assert.That(candidate.UnregisterForNode(nodeId), Is.False);
            Assert.That(candidate.UnregisterForNamespace(kNamespaceUri), Is.True);
            Assert.That(candidate.UnregisterForNamespace(kNamespaceUri), Is.False);
            candidate.ClearDefault();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(candidate.Resolve(nodeId), Is.SameAs(originalNode));
                Assert.That(
                    candidate.Resolve(new NodeId("namespace-node", 1)),
                    Is.SameAs(originalNamespace));
                Assert.That(candidate.Resolve(new NodeId("default-node", 0)), Is.SameAs(originalDefault));
                Assert.That(candidate.Providers.Contains(firstNode), Is.False);
                Assert.That(candidate.Providers.Contains(lastNode), Is.False);
                Assert.That(candidate.Providers.Contains(firstNamespace), Is.False);
                Assert.That(candidate.Providers.Contains(lastNamespace), Is.False);
                Assert.That(candidate.Providers.Contains(firstDefault), Is.False);
                Assert.That(candidate.Providers.Contains(lastDefault), Is.False);
                Assert.That(latestSnapshot.Contains(lastNode), Is.True);
                Assert.That(latestSnapshot.Contains(lastNamespace), Is.True);
                Assert.That(latestSnapshot.Contains(lastDefault), Is.True);
                Assert.That(serving.Resolve(nodeId), Is.SameAs(originalNode));
                Assert.That(
                    serving.Resolve(new NodeId("namespace-node", 1)),
                    Is.SameAs(originalNamespace));
                Assert.That(serving.Resolve(new NodeId("default-node", 0)), Is.SameAs(originalDefault));
            }

            candidate.Dispose();
            serving.Dispose();
            Assert.That(lastNode.DisposeCount, Is.EqualTo(1));
            Assert.That(lastNamespace.DisposeCount, Is.EqualTo(1));
            Assert.That(lastDefault.DisposeCount, Is.EqualTo(1));
        }

        [Test]
        public void RetiringPredecessorPreservesReplacementAndDirectBindingsAndKeepsLocalResolution()
        {
            const string directNamespaceUri = "urn:test:staged-historian:direct";
            var namespaceTable = new NamespaceTable();
            namespaceTable.Append(kNamespaceUri);
            namespaceTable.Append(directNamespaceUri);
            var serving = new HistorianProviderRegistry(namespaceTable);
            var directNodeProvider = new TrackingProvider();
            var directNamespaceProvider = new TrackingProvider();
            var predecessorNode = new TrackingProvider();
            var predecessorNamespace = new TrackingProvider();
            var predecessorDefault = new TrackingProvider();
            var replacementNode = new TrackingProvider();
            var replacementNamespace = new TrackingProvider();
            var replacementDefault = new TrackingProvider();
            var overlapNode = new NodeId("overlap", 1);
            var directNode = new NodeId("direct", 2);
            var predecessorOwner = new object();
            using var predecessor =
                new StagedHistorianProviderRegistry(namespaceTable, serving, predecessorOwner);
            using var replacement =
                new StagedHistorianProviderRegistry(namespaceTable, serving, new object());

            serving.RegisterForNode(directNode, directNodeProvider);
            serving.RegisterForNamespace(directNamespaceUri, directNamespaceProvider);
            predecessor.RegisterForNode(overlapNode, predecessorNode);
            predecessor.RegisterForNamespace(kNamespaceUri, predecessorNamespace);
            predecessor.RegisterDefault(predecessorDefault);
            predecessor.Publish();
            replacement.RegisterForNode(overlapNode, replacementNode);
            replacement.RegisterForNamespace(kNamespaceUri, replacementNamespace);
            replacement.RegisterDefault(replacementDefault);
            replacement.Publish();

            predecessor.Retire();
            predecessor.Retire();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(serving.Resolve(overlapNode), Is.SameAs(replacementNode));
                Assert.That(
                    serving.Resolve(new NodeId("namespace-node", 1)),
                    Is.SameAs(replacementNamespace));
                Assert.That(serving.Resolve(new NodeId("default-node", 0)), Is.SameAs(replacementDefault));
                Assert.That(serving.Resolve(directNode), Is.SameAs(directNodeProvider));
                Assert.That(
                    serving.Resolve(new NodeId("direct-namespace-node", 2)),
                    Is.SameAs(directNamespaceProvider));
                Assert.That(predecessor.Resolve(overlapNode), Is.SameAs(predecessorNode));
                Assert.That(
                    predecessor.Resolve(new NodeId("namespace-node", 1)),
                    Is.SameAs(predecessorNamespace));
                Assert.That(
                    predecessor.Resolve(new NodeId("default-node", 0)),
                    Is.SameAs(predecessorDefault));
                Assert.That(predecessorNode.DisposeCount, Is.Zero);
                Assert.That(replacementNode.DisposeCount, Is.Zero);
            }

            predecessor.Dispose();
            predecessor.Dispose();
            Assert.That(serving.Resolve(overlapNode), Is.SameAs(replacementNode));
            Assert.That(serving.Resolve(directNode), Is.SameAs(directNodeProvider));
            Assert.That(replacementNode.DisposeCount, Is.Zero);

            serving.Dispose();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(predecessorNode.DisposeCount, Is.EqualTo(1));
                Assert.That(predecessorNamespace.DisposeCount, Is.EqualTo(1));
                Assert.That(predecessorDefault.DisposeCount, Is.EqualTo(1));
                Assert.That(replacementNode.DisposeCount, Is.EqualTo(1));
                Assert.That(replacementNamespace.DisposeCount, Is.EqualTo(1));
                Assert.That(replacementDefault.DisposeCount, Is.EqualTo(1));
                Assert.That(directNodeProvider.DisposeCount, Is.EqualTo(1));
                Assert.That(directNamespaceProvider.DisposeCount, Is.EqualTo(1));
            }
        }

        /// <summary>
        /// Serving unregistration removes a scope across owners without changing local images or provider ownership.
        /// </summary>
        [TestCase("Node", false)]
        [TestCase("Node", true)]
        [TestCase("Namespace", false)]
        [TestCase("Namespace", true)]
        [TestCase("Default", false)]
        [TestCase("Default", true)]
        public void ServingUnregistrationRemovesOwnedBindingsAndPreservesOtherScopes(string scope, bool direct)
        {
            const string otherNamespaceUri = "urn:test:staged-historian:other";
            var namespaceTable = new NamespaceTable();
            namespaceTable.Append(kNamespaceUri);
            namespaceTable.Append(otherNamespaceUri);
            using var serving = new HistorianProviderRegistry(namespaceTable);
            var firstProvider = new TrackingProvider();
            var secondProvider = new TrackingProvider();
            var ownedOtherProvider = new TrackingProvider();
            var directOtherProvider = new TrackingProvider();
            TrackingProvider? directProvider = direct ? new TrackingProvider() : null;
            var targetNode = new NodeId("target", 1);
            var ownedOtherNode = new NodeId("owned-other", 2);
            var directOtherNode = new NodeId("direct-other", 2);
            using var first = new StagedHistorianProviderRegistry(namespaceTable, serving, new object());
            using var second = new StagedHistorianProviderRegistry(namespaceTable, serving, new object());

            serving.RegisterForNode(directOtherNode, directOtherProvider);
            first.RegisterForNode(ownedOtherNode, ownedOtherProvider);
            if (directProvider != null)
            {
                RegisterTarget(serving, directProvider);
            }
            RegisterTarget(first, firstProvider);
            RegisterTarget(second, secondProvider);
            first.Publish();
            second.Publish();
            Assert.That(serving.Resolve(targetNode), Is.SameAs(secondProvider));

            switch (scope)
            {
                case "Node":
                    Assert.That(serving.UnregisterForNode(targetNode), Is.True);
                    Assert.That(serving.UnregisterForNode(targetNode), Is.False);
                    break;
                case "Namespace":
                    Assert.That(serving.UnregisterForNamespace(kNamespaceUri), Is.True);
                    Assert.That(serving.UnregisterForNamespace(kNamespaceUri), Is.False);
                    break;
                case "Default":
                    serving.ClearDefault();
                    serving.ClearDefault();
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(scope));
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(serving.Resolve(targetNode), Is.Null);
                Assert.That(serving.Resolve(ownedOtherNode), Is.SameAs(ownedOtherProvider));
                Assert.That(serving.Resolve(directOtherNode), Is.SameAs(directOtherProvider));
                Assert.That(serving.Providers.Contains(firstProvider), Is.False);
                Assert.That(serving.Providers.Contains(secondProvider), Is.False);
                Assert.That(serving.Providers.Contains(ownedOtherProvider), Is.True);
                if (directProvider != null)
                {
                    Assert.That(serving.Providers.Contains(directProvider), Is.False);
                    Assert.That(directProvider.DisposeCount, Is.Zero);
                }
                Assert.That(first.Resolve(targetNode), Is.SameAs(firstProvider));
                Assert.That(second.Resolve(targetNode), Is.SameAs(secondProvider));
                Assert.That(firstProvider.DisposeCount, Is.Zero);
                Assert.That(secondProvider.DisposeCount, Is.Zero);
            }

            second.Retire();
            first.Retire();
            first.Dispose();
            second.Dispose();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(serving.Resolve(targetNode), Is.Null);
                Assert.That(serving.Resolve(ownedOtherNode), Is.Null);
                Assert.That(serving.Resolve(directOtherNode), Is.SameAs(directOtherProvider));
                Assert.That(serving.Providers.Contains(ownedOtherProvider), Is.False);
                Assert.That(serving.Providers.Contains(directOtherProvider), Is.True);
                Assert.That(firstProvider.DisposeCount, Is.Zero);
                Assert.That(secondProvider.DisposeCount, Is.Zero);
            }

            serving.Dispose();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(firstProvider.DisposeCount, Is.EqualTo(1));
                Assert.That(secondProvider.DisposeCount, Is.EqualTo(1));
                Assert.That(ownedOtherProvider.DisposeCount, Is.EqualTo(1));
                Assert.That(directOtherProvider.DisposeCount, Is.EqualTo(1));
                if (directProvider != null)
                {
                    Assert.That(directProvider.DisposeCount, Is.EqualTo(1));
                }
            }

            void RegisterTarget(IHistorianProviderRegistry registry, IHistorianProvider provider)
            {
                switch (scope)
                {
                    case "Node":
                        registry.RegisterForNode(targetNode, provider);
                        break;
                    case "Namespace":
                        registry.RegisterForNamespace(kNamespaceUri, provider);
                        break;
                    case "Default":
                        registry.RegisterDefault(provider);
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(scope));
                }
            }
        }

        [Test]
        public void RepeatedDisposalDoesNotDisposeProviderStillReferencedByDirectRegistration()
        {
            var namespaceTable = new NamespaceTable();
            var serving = new HistorianProviderRegistry(namespaceTable);
            var sharedProvider = new TrackingProvider();
            var candidateNode = new NodeId("shared-candidate", 0);
            serving.RegisterDefault(sharedProvider);
            using var candidate =
                new StagedHistorianProviderRegistry(namespaceTable, serving, new object());
            candidate.RegisterForNode(candidateNode, sharedProvider);
            candidate.Publish();

            candidate.Dispose();
            candidate.Dispose();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(serving.Resolve(new NodeId("still-direct", 0)), Is.SameAs(sharedProvider));
                Assert.That(serving.Resolve(candidateNode), Is.SameAs(sharedProvider));
                Assert.That(sharedProvider.DisposeCount, Is.Zero);
            }

            serving.Dispose();
            Assert.That(sharedProvider.DisposeCount, Is.EqualTo(1));
        }

        /// <summary>
        /// Abort preserves serving-owned provider lifetimes and disposes only candidate-exclusive providers.
        /// </summary>
        [Test]
        public void AbortedCandidatePreservesServingOwnedProvidersAndDisposesExclusiveProviderOnce()
        {
            var namespaceTable = new NamespaceTable();
            using var serving = new HistorianProviderRegistry(namespaceTable);
            var boundSharedProvider = new TrackingProvider();
            var unregisteredSharedProvider = new TrackingProvider();
            var exclusiveProvider = new TrackingProvider();
            var unregisteredNode = new NodeId("unregistered-serving-provider", 0);
            var candidateNode = new NodeId("shared-candidate", 0);
            var unregisteredCandidateNode = new NodeId("unregistered-shared-candidate", 0);
            serving.RegisterDefault(boundSharedProvider);
            serving.RegisterForNode(unregisteredNode, unregisteredSharedProvider);
            Assert.That(serving.UnregisterForNode(unregisteredNode), Is.True);
            Assert.That(serving.Providers.Contains(unregisteredSharedProvider), Is.False);

            using var candidate =
                new StagedHistorianProviderRegistry(namespaceTable, serving, new object());
            candidate.RegisterForNode(candidateNode, boundSharedProvider);
            candidate.RegisterForNode(unregisteredCandidateNode, unregisteredSharedProvider);
            candidate.RegisterDefault(exclusiveProvider);

            candidate.Dispose();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(serving.Resolve(candidateNode), Is.SameAs(boundSharedProvider));
                Assert.That(serving.Resolve(unregisteredCandidateNode), Is.SameAs(boundSharedProvider));
                Assert.That(serving.Providers.Contains(unregisteredSharedProvider), Is.False);
                Assert.That(boundSharedProvider.DisposeCount, Is.Zero);
                Assert.That(unregisteredSharedProvider.DisposeCount, Is.Zero);
                Assert.That(exclusiveProvider.DisposeCount, Is.EqualTo(1));
            }

            serving.Dispose();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(boundSharedProvider.DisposeCount, Is.EqualTo(1));
                Assert.That(unregisteredSharedProvider.DisposeCount, Is.EqualTo(1));
                Assert.That(exclusiveProvider.DisposeCount, Is.EqualTo(1));
            }
        }

        /// <summary>
        /// Duplicate candidate registrations fail; removed providers remain owned until candidate cleanup.
        /// </summary>
        [TestCase("Node", false)]
        [TestCase("Node", true)]
        [TestCase("Namespace", false)]
        [TestCase("Namespace", true)]
        [TestCase("Default", false)]
        [TestCase("Default", true)]
        public void CandidateRetainsSupersededProvidersUntilCleanupAcrossScopes(
            string scope,
            bool unregisterBeforeReplacement)
        {
            var namespaceTable = new NamespaceTable();
            namespaceTable.Append(kNamespaceUri);
            using var serving = new HistorianProviderRegistry(namespaceTable);
            var candidateProvider = new TrackingProvider();
            var publishedProvider = new TrackingProvider();
            var nodeId = new NodeId("candidate-superseded", 1);
            using var candidate =
                new StagedHistorianProviderRegistry(namespaceTable, serving, new object());

            Register(scope, candidate, candidateProvider);
            if (unregisterBeforeReplacement)
            {
                Assert.That(Unregister(scope, candidate), Is.True);
                Register(scope, candidate, publishedProvider);
            }
            else
            {
                Assert.That(
                    () => Register(scope, candidate, publishedProvider),
                    Throws.InvalidOperationException);
            }
            candidate.Publish();

            Assert.That(
                Resolve(scope, serving, nodeId),
                Is.SameAs(unregisterBeforeReplacement ? publishedProvider : candidateProvider));
            Assert.That(candidateProvider.DisposeCount, Is.Zero);
            Assert.That(publishedProvider.DisposeCount, Is.Zero);

            candidate.Dispose();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(candidateProvider.DisposeCount, Is.EqualTo(unregisterBeforeReplacement ? 1 : 0));
                Assert.That(publishedProvider.DisposeCount, Is.Zero);
            }

            serving.Dispose();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(candidateProvider.DisposeCount, Is.EqualTo(1));
                Assert.That(
                    publishedProvider.DisposeCount,
                    Is.EqualTo(unregisterBeforeReplacement ? 1 : 0));
            }

            void Register(
                string registrationScope,
                IHistorianProviderRegistry registry,
                IHistorianProvider provider)
            {
                switch (registrationScope)
                {
                    case "Node":
                        registry.RegisterForNode(nodeId, provider);
                        break;
                    case "Namespace":
                        registry.RegisterForNamespace(kNamespaceUri, provider);
                        break;
                    case "Default":
                        registry.RegisterDefault(provider);
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(registrationScope));
                }
            }

            bool Unregister(string registrationScope, IHistorianProviderRegistry registry)
            {
                return registrationScope switch
                {
                    "Node" => registry.UnregisterForNode(nodeId),
                    "Namespace" => registry.UnregisterForNamespace(kNamespaceUri),
                    "Default" => ClearDefaultAndReturnTrue(registry),
                    _ => throw new ArgumentOutOfRangeException(nameof(registrationScope))
                };
            }

            IHistorianProvider? Resolve(
                string registrationScope,
                IHistorianProviderRegistry registry,
                NodeId targetNode)
            {
                return registrationScope switch
                {
                    "Node" => registry.Resolve(targetNode),
                    "Namespace" => registry.Resolve(new NodeId("namespace-scope", 1)),
                    "Default" => registry.Resolve(new NodeId("default-scope", 0)),
                    _ => throw new ArgumentOutOfRangeException(nameof(registrationScope))
                };
            }

            static bool ClearDefaultAndReturnTrue(IHistorianProviderRegistry registry)
            {
                registry.ClearDefault();
                return true;
            }
        }

        private sealed class EqualHistorianProvider : IHistorianProvider, IDisposable
        {
            public int DisposeCount { get; private set; }

            public int EqualityChecks { get; private set; }

            public ValueTask<HistorianNodeCapabilities> GetCapabilitiesAsync(
                NodeId nodeId,
                CancellationToken cancellationToken = default)
            {
                return new ValueTask<HistorianNodeCapabilities>(HistorianNodeCapabilities.ReadOnly);
            }

            public ValueTask<bool> IsHistorizingAsync(
                NodeId nodeId,
                CancellationToken cancellationToken)
            {
                return new ValueTask<bool>(true);
            }

            public void Dispose()
            {
                DisposeCount++;
            }

            public override bool Equals(object? obj)
            {
                EqualityChecks++;
                return obj is EqualHistorianProvider;
            }

            public override int GetHashCode()
            {
                EqualityChecks++;
                return 0;
            }
        }

        private sealed class TrackingProvider : IHistorianProvider, IDisposable
        {
            public int DisposeCount { get; private set; }

            public ValueTask<HistorianNodeCapabilities> GetCapabilitiesAsync(
                NodeId nodeId,
                CancellationToken cancellationToken = default)
            {
                return new ValueTask<HistorianNodeCapabilities>(HistorianNodeCapabilities.ReadOnly);
            }

            public ValueTask<bool> IsHistorizingAsync(
                NodeId nodeId,
                CancellationToken cancellationToken)
            {
                return new ValueTask<bool>(true);
            }

            public void Dispose()
            {
                DisposeCount++;
            }
        }

        /// <summary>
        /// Candidate abort must not adopt disposal of a serving DI singleton, in any candidate scope.
        /// </summary>
        [TestCase("Node")]
        [TestCase("Namespace")]
        [TestCase("Default")]
        public async Task AbortedCandidatePreservesNonOwningServingSingletonAndDisposesExclusiveProviderOnceAsync(
            string scope)
        {
            var namespaceTable = new NamespaceTable();
            namespaceTable.Append(kNamespaceUri);
            using var sharedProvider = new BorrowedSingletonProvider();
            using var serving = new HistorianProviderRegistry(namespaceTable);
            var exclusiveProvider = new TrackingProvider();
            var sharedNode = new NodeId("borrowed-singleton", 1);
            var exclusiveNode = new NodeId("candidate-exclusive", 1);

            // AddHistorian<TProvider> resolves a DI singleton and registers it with this ownership setting.
            serving.RegisterDefault(sharedProvider, ownsProvider: false);
            using var candidate =
                new StagedHistorianProviderRegistry(namespaceTable, serving, new object());
            switch (scope)
            {
                case "Node":
                    candidate.RegisterForNode(sharedNode, sharedProvider);
                    break;
                case "Namespace":
                    candidate.RegisterForNamespace(kNamespaceUri, sharedProvider);
                    break;
                case "Default":
                    candidate.RegisterDefault(sharedProvider);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(scope));
            }
            candidate.RegisterForNode(exclusiveNode, exclusiveProvider);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(candidate.Resolve(sharedNode), Is.SameAs(sharedProvider));
                Assert.That(candidate.Resolve(exclusiveNode), Is.SameAs(exclusiveProvider));
                Assert.That(serving.Resolve(exclusiveNode), Is.SameAs(sharedProvider));
                Assert.That(((IHistorianOwnedProviderRegistry)serving).OwnsProvider(sharedProvider), Is.False);
            }

            candidate.Dispose();
            candidate.Dispose();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(sharedProvider.DisposeCount, Is.Zero);
                Assert.That(exclusiveProvider.DisposeCount, Is.EqualTo(1));
                Assert.That(serving.Resolve(sharedNode), Is.SameAs(sharedProvider));
                Assert.That(serving.Resolve(exclusiveNode), Is.SameAs(sharedProvider));
                Assert.That(serving.Providers.Contains(sharedProvider), Is.True);
                Assert.That(serving.Providers.Contains(exclusiveProvider), Is.False);
            }
            IHistorianProvider resolved = serving.Resolve(sharedNode)!;
            HistorianNodeCapabilities capabilities = await resolved.GetCapabilitiesAsync(
                sharedNode, CancellationToken.None)
                .ConfigureAwait(false);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(capabilities, Is.EqualTo(HistorianNodeCapabilities.ReadOnly));
                Assert.That(sharedProvider.LastCapabilitiesNode, Is.EqualTo(sharedNode));
                Assert.That(sharedProvider.CapabilitiesCallCount, Is.EqualTo(1));
            }

            serving.Dispose();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(sharedProvider.DisposeCount, Is.Zero, "Only the DI owner may dispose the singleton.");
                Assert.That(exclusiveProvider.DisposeCount, Is.EqualTo(1));
            }
        }

        private sealed class BorrowedSingletonProvider : IHistorianProvider, IDisposable
        {
            public int DisposeCount { get; private set; }

            public int CapabilitiesCallCount { get; private set; }

            public NodeId LastCapabilitiesNode { get; private set; } = NodeId.Null;

            public ValueTask<HistorianNodeCapabilities> GetCapabilitiesAsync(
                NodeId nodeId,
                CancellationToken cancellationToken = default)
            {
                if (DisposeCount != 0)
                {
                    throw new ObjectDisposedException(nameof(BorrowedSingletonProvider));
                }
                LastCapabilitiesNode = nodeId;
                CapabilitiesCallCount++;
                return new ValueTask<HistorianNodeCapabilities>(HistorianNodeCapabilities.ReadOnly);
            }

            public ValueTask<bool> IsHistorizingAsync(NodeId nodeId, CancellationToken cancellationToken)
            {
                if (DisposeCount != 0)
                {
                    throw new ObjectDisposedException(nameof(BorrowedSingletonProvider));
                }
                return new ValueTask<bool>(true);
            }

            public void Dispose()
            {
                DisposeCount++;
            }
        }
    }
}
