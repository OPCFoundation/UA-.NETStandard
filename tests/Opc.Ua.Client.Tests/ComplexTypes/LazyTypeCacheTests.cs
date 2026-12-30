// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Moq;
using NUnit.Framework;
using Opc.Ua.Client.TestFramework;

namespace Opc.Ua.Client.Tests.ComplexTypes
{
    /// <summary>
    /// Exercises the real private type builder and borrowed session through a scripted transport.
    /// DataTypes 1 and 2 share inline DataType 3; their binary and XML ids add 100 and 200.
    /// </summary>
    [TestFixture]
    [Category("Client")]
    public sealed class LazyTypeCacheTests
    {
        /// <summary>
        /// The first request loads an exact closure once; later requests by any supported alias are local.
        /// </summary>
        [TestCase(101u, EncodingType.Binary)]
        [TestCase(1u, EncodingType.Xml)]
        [TestCase(201u, EncodingType.Xml)]
        [TestCase(1u, EncodingType.Json)]
        public async Task WireIdsShareAnIsolatedImageAsync(uint id, EncodingType encoding)
        {
            await using var model = new Model(new ClientComplexTypeOptions { Mode = ComplexTypeMode.Explicit });
            model.Cache.Prefetch([model.Id(1001)]);
            IServiceMessageContext first = await model.LoadAsync(id, encoding).ConfigureAwait(false);
            Assert.That(first.Factory.TryGetEncodeableType(model.Id(1), out IEncodeableType? structure), Is.True);
            Assert.That(first.Factory.ContainsEncodeableType(model.Id(3)), Is.True);
            Assert.That(first.Factory.ContainsEncodeableType(model.Id(2)), Is.False);
            Assert.That(model.Owner.Factory.ContainsEncodeableType(model.Expand(1)), Is.False);
            Assert.That(model.VariableReads, Is.Empty);
            Assert.That(model.InverseBrowses, Is.EqualTo(encoding == EncodingType.Json ? 0 : 1));
            Assert.That(() => first.Factory.Builder, Throws.TypeOf<NotSupportedException>());
            ValueTask<IServiceMessageContext> warm = model.LoadAsync(101, EncodingType.Binary);
            Assert.That(warm.IsCompletedSuccessfully, Is.True);
            IServiceMessageContext image = await warm.ConfigureAwait(false);
            Assert.That(image.Factory.TryGetEncodeableType(model.Expand(201), out IEncodeableType? alias), Is.True);
            Assert.That(alias, Is.SameAs(structure));
            Assert.That(model.Builds, Is.EqualTo(1));
            await Assert.ThatAsync(() => model.LoadAsync(101, EncodingType.Json).AsTask(),
                Throws.TypeOf<ServiceResultException>()).ConfigureAwait(false);
        }

        /// <summary>
        /// An appended dependency namespace becomes visible during discovery without invalidating the borrowed context.
        /// </summary>
        [Test]
        public async Task MetadataBorrowSurvivesAnAppendDuringDiscoveryAsync()
        {
            await using var model = new Model(s_options, pause: true);
            await using var coordinator = new ComplexTypeCoordinator(model.Owner, s_options, model.Clock);
            model.MetadataOwner = coordinator;
            Task<IServiceMessageContext> load = model.LoadAsync(1).AsTask();
            await model.Started.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            SessionRequestContext first = model.Borrowed!;
            model.DependencyNamespace = model.Owner.NamespaceUris.GetIndexOrAppend("urn:late:response");
            model.Release.TrySetResult(true);
            IServiceMessageContext image = await load.ConfigureAwait(false);
            Assert.That(image.Factory.ContainsEncodeableType(model.Id(1)), Is.True);
            Assert.That(image.Factory.ContainsEncodeableType(new ExpandedNodeId(3u, "urn:late:response")), Is.True);
            Assert.That(first.Invalidated.IsCompleted, Is.False);
            await model.LoadAsync(4).ConfigureAwait(false);
            Assert.That(model.Borrowed, Is.SameAs(first));
            Assert.That(first.Invalidated.IsCompleted, Is.False);
            Assert.That((await model.LoadAsync(1).ConfigureAwait(false)).Factory.ContainsType(model.Id(4)), Is.True);
        }

        /// <summary>
        /// Refreshing an older root through an alias protects its warm dependency without retaining siblings.
        /// </summary>
        [Test]
        public async Task CapacityCountsSharedDependenciesOnceAndEvictsActualAliasesAsync()
        {
            await using var model = new Model(s_options with { MaxCachedTypes = 3, TypeIdleTimeout = null });
            await model.LoadAsync(1).ConfigureAwait(false);
            IServiceMessageContext both = await model.LoadAsync(2).ConfigureAwait(false);
            Assert.That(both.Factory.ContainsEncodeableType(model.Id(1)), Is.True);
            Assert.That(both.Factory.ContainsEncodeableType(model.Id(2)), Is.True);
            await model.LoadAsync(101, EncodingType.Binary).ConfigureAwait(false);
            IServiceMessageContext current = await model.LoadAsync(4).ConfigureAwait(false);
            Assert.That(current.Factory.ContainsEncodeableType(model.Id(1)), Is.True);
            Assert.That(current.Factory.ContainsEncodeableType(model.Id(103)), Is.True);
            Assert.That(current.Factory.ContainsEncodeableType(model.Id(2)), Is.False);
            Assert.That(current.Factory.ContainsEncodeableType(model.Id(202)), Is.False);
            Assert.That(both.Factory.ContainsEncodeableType(model.Id(202)), Is.True);
            await model.LoadAsync(5).ConfigureAwait(false);
            current = await model.SnapshotAsync().ConfigureAwait(false);
            Assert.That(current.Factory.ContainsEncodeableType(model.Id(3)), Is.False);
            Assert.That(current.Factory.ContainsEncodeableType(model.Id(4)), Is.True);
            Assert.That(model.Builds, Is.EqualTo(4));
        }

        /// <summary>
        /// Independent idle expiry leaves the dependency of a different, newer root live.
        /// </summary>
        [Test]
        public async Task IdleExpirySlidesAndPreservesWarmSharedDependenciesAsync()
        {
            await using var model = new Model(s_options with { TypeIdleTimeout = TimeSpan.FromSeconds(10) });
            await model.LoadAsync(1).ConfigureAwait(false);
            model.Clock.Advance(TimeSpan.FromSeconds(5));
            await model.LoadAsync(2).ConfigureAwait(false);
            model.Clock.Advance(TimeSpan.FromSeconds(5));
            IServiceMessageContext image = await model.LoadAsync(2).ConfigureAwait(false);
            Assert.That(image.Factory.ContainsEncodeableType(model.Id(101)), Is.False);
            Assert.That(image.Factory.ContainsEncodeableType(model.Id(3)), Is.True);
            model.Clock.Advance(TimeSpan.FromSeconds(9));
            Assert.That((await model.SnapshotAsync().ConfigureAwait(false)).Factory.ContainsType(model.Id(2)), Is.True);
            model.Clock.Advance(TimeSpan.FromSeconds(1));
            image = await model.SnapshotAsync().ConfigureAwait(false);
            Assert.That(image.Factory.ContainsType(model.Id(2)), Is.False);
            Assert.That(image.Factory.ContainsType(model.Id(3)), Is.False);
            await model.LoadAsync(2).ConfigureAwait(false);
            Assert.That(model.Builds, Is.EqualTo(3));
        }

        /// <summary>
        /// An oversized closure is returned to the requester but does not displace a smaller warm entry.
        /// </summary>
        [Test]
        public async Task OversizedClosureIsTemporaryAsync()
        {
            await using var model = new Model(s_options with { MaxCachedTypes = 1 });
            await model.LoadAsync(4).ConfigureAwait(false);
            IServiceMessageContext large = await model.LoadAsync(1).ConfigureAwait(false);
            IServiceMessageContext current = await model.SnapshotAsync().ConfigureAwait(false);
            Assert.That(large.Factory.ContainsType(model.Id(1)), Is.True);
            Assert.That(large.Factory.ContainsType(model.Id(3)), Is.True);
            Assert.That(current.Factory.ContainsType(model.Id(4)), Is.True);
            Assert.That(current.Factory.ContainsType(model.Id(1)), Is.False);
            Assert.That(current.Factory.ContainsType(model.Id(3)), Is.False);
        }

        /// <summary>
        /// A caller-provided local id is available even through its absolute form. Discovery
        /// cannot overwrite it with the server's default encoding for another type.
        /// </summary>
        [Test]
        public async Task ApplicationRegistrationWinsConflictingDiscoveryAsync()
        {
            await using var model = new Model(s_options, pinAlias: true);
            IServiceMessageContext registered = await model.LoadAsync(101, EncodingType.Binary).ConfigureAwait(false);
            Assert.That(model.Borrowed, Is.Null);
            Assert.That(registered.Factory.TryGetEncodeableType(model.Expand(101), out IEncodeableType? codec),
                Is.True);
            await Assert.ThatAsync(() => model.LoadAsync(1).AsTask(), Throws.TypeOf<ServiceResultException>())
                .ConfigureAwait(false);
            IServiceMessageContext after = await model.SnapshotAsync().ConfigureAwait(false);
            Assert.That(after.Factory.TryGetEncodeableType(model.Id(101), out IEncodeableType? retained), Is.True);
            Assert.That(retained, Is.SameAs(codec));
            Assert.That(after.Factory.ContainsType(model.Id(1)), Is.False);
            Assert.That(after.Factory.ContainsType(model.Id(3)), Is.False);
        }

        /// <summary>
        /// A primitive alias remains part of a cached child's cost after the wire field becomes Int32.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task NormalizedFieldAliasCountsForColdAndWarmChildAsync(bool warm)
        {
            await using var model = new Model(s_options with { MaxTypesPerLoad = 2 }) { UseFieldAlias = true };
            if (warm)
            {
                await model.LoadAsync(3).ConfigureAwait(false);
            }
            await Assert.ThatAsync(() => model.LoadAsync(1).AsTask(), Throws.TypeOf<ServiceResultException>()
                .With.Property(nameof(ServiceResultException.StatusCode))
                .EqualTo(StatusCodes.BadEncodingLimitsExceeded)).ConfigureAwait(false);
            IServiceMessageContext after = await model.SnapshotAsync().ConfigureAwait(false);
            Assert.That(after.Factory.ContainsType(model.Id(1)), Is.False);
            Assert.That(after.Factory.ContainsType(model.Id(3)), Is.EqualTo(warm));
        }

        /// <summary>
        /// The limit covers custom ancestors and cached field registrations, even with a warm ancestor codec.
        /// </summary>
        [TestCase(2, false, false, false)]
        [TestCase(2, true, false, false)]
        [TestCase(3, false, false, true)]
        [TestCase(3, true, false, true)]
        [TestCase(2, false, true, false)]
        [TestCase(3, false, true, true)]
        public async Task WarmFieldAndAncestorShareOneBudgetAsync(
            int limit, bool warmAncestor, bool derivedField, bool fits)
        {
            await using var model = new Model(s_options with { MaxTypesPerLoad = limit })
            {
                DerivedType = derivedField ? 3u : 1u
            };
            await model.LoadAsync(3).ConfigureAwait(false);
            if (warmAncestor)
            {
                await model.LoadAsync(7).ConfigureAwait(false);
            }
            if (fits)
            {
                await model.LoadAsync(1).ConfigureAwait(false);
            }
            else
            {
                await Assert.ThatAsync(() => model.LoadAsync(1).AsTask(), Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode))
                    .EqualTo(StatusCodes.BadEncodingLimitsExceeded)).ConfigureAwait(false);
            }
            IServiceMessageContext after = await model.SnapshotAsync().ConfigureAwait(false);
            Assert.That(after.Factory.ContainsType(model.Id(1)), Is.EqualTo(fits));
            Assert.That(after.Factory.ContainsType(model.Id(3)), Is.True);
        }

        /// <summary>
        /// Warm dependencies count against the same closure limit as newly built dependencies.
        /// </summary>
        [Test]
        public async Task WarmDependencyCannotBypassLoadLimitAsync()
        {
            await using var model = new Model(s_options with { MaxTypesPerLoad = 1 });
            await model.LoadAsync(3).ConfigureAwait(false);
            await Assert.ThatAsync(() => model.LoadAsync(1).AsTask(), Throws.TypeOf<ServiceResultException>()
                .With.Property(nameof(ServiceResultException.StatusCode))
                .EqualTo(StatusCodes.BadEncodingLimitsExceeded)).ConfigureAwait(false);
            IServiceMessageContext after = await model.SnapshotAsync().ConfigureAwait(false);
            Assert.That(after.Factory.ContainsType(model.Id(1)), Is.False);
            Assert.That(after.Factory.ContainsType(model.Id(3)), Is.True);
        }

        /// <summary>
        /// A waiter that joined a running miss and queued another obtains both closures, even
        /// if intermediate publications already displaced the first one.
        /// </summary>
        [Test]
        public async Task OverlappingBatchesKeepEveryRequestedClosureAsync()
        {
            await using var model = new Model(s_options with { MaxCachedTypes = 1 }, pause: true);
            Task<IServiceMessageContext> first = model.LoadAsync(1).AsTask();
            await model.Started.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            Task<IServiceMessageContext> both = model.Cache.EnsureAsync(
                [model.Id(1), model.Id(4), model.Id(4)], EncodingType.Json, CancellationToken.None).AsTask();
            model.Release.TrySetResult(true);
            await first.ConfigureAwait(false);
            IServiceMessageContext image = await both.ConfigureAwait(false);
            Assert.That(image.Factory.ContainsType(model.Id(1)), Is.True);
            Assert.That(image.Factory.ContainsType(model.Id(3)), Is.True);
            Assert.That(image.Factory.ContainsType(model.Id(4)), Is.True);
            Assert.That(model.Builds, Is.EqualTo(2));
        }

        /// <summary>
        /// Encoding 199 has an invalid forward edge. Waiters for 104 alone must not inherit its failure.
        /// </summary>
        [Test]
        public async Task JoinedKeySurvivesUnrelatedBatchFailureAsync()
        {
            await using var model = new Model(s_options with { MaxPendingTypes = 2 }, pause: true);
            Task<IServiceMessageContext> both = model.Cache.EnsureAsync(
                [model.Id(104), model.Id(199)], EncodingType.Binary, CancellationToken.None).AsTask();
            await model.Started.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            Task<IServiceMessageContext> same = model.Cache.EnsureAsync(
                [model.Id(199), model.Id(104)], EncodingType.Binary, CancellationToken.None).AsTask();
            Task<IServiceMessageContext> first = model.LoadAsync(104, EncodingType.Binary).AsTask();
            Task<IServiceMessageContext> second = model.LoadAsync(104, EncodingType.Binary).AsTask();
            model.Release.TrySetResult(true);

            await Assert.ThatAsync(() => both, Throws.TypeOf<ServiceResultException>()
                .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadDecodingError))
                .ConfigureAwait(false);
            await Assert.ThatAsync(() => same, Throws.TypeOf<ServiceResultException>()
                .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadDecodingError))
                .ConfigureAwait(false);
            IServiceMessageContext image = await first.ConfigureAwait(false);
            Assert.That(image.Factory.ContainsEncodeableType(model.Id(104)), Is.True);
            Assert.That(image.Factory.ContainsEncodeableType(model.Id(1)), Is.False);
            Assert.That((await second.ConfigureAwait(false)).Factory, Is.SameAs(image.Factory));
            Assert.That(model.Builds, Is.EqualTo(2));
        }

        /// <summary>
        /// An in-flight key admits another waiter even at capacity. Its cancellation never owns metadata work.
        /// </summary>
        [Test]
        public async Task WaitersAndAliasesCoalesceWithIndependentCancellationAsync()
        {
            await using var model = new Model(s_options with { MaxPendingTypes = 3 }, pause: true);
            using var cancellation = new CancellationTokenSource();
            Task<IServiceMessageContext> first = model.Cache.EnsureAsync(
                [model.Id(1), model.Id(2)], EncodingType.Json, cancellation.Token).AsTask();
            await model.Started.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            Task<IServiceMessageContext> alias = model.LoadAsync(101, EncodingType.Binary).AsTask();
            Task<IServiceMessageContext> joined = model.LoadAsync(1).AsTask();
            await Assert.ThatAsync(() => model.LoadAsync(4).AsTask(), Throws.TypeOf<ServiceResultException>()
                .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadTooManyOperations))
                .ConfigureAwait(false);
            await cancellation.CancelAsync().ConfigureAwait(false);
            await Assert.ThatAsync(() => first, Throws.InstanceOf<OperationCanceledException>()).ConfigureAwait(false);
            Assert.That(joined.IsCompleted, Is.False);
            model.Release.TrySetResult(true);
            IServiceMessageContext json = await joined.ConfigureAwait(false);
            IServiceMessageContext binary = await alias.ConfigureAwait(false);
            Assert.That(binary.Factory, Is.SameAs(json.Factory));
            Assert.That(model.Builds, Is.EqualTo(1));
            Assert.That(model.InverseBrowses, Is.Zero);
        }

        /// <summary>
        /// A single bounded metadata read seeds both requested types without any Value reads.
        /// </summary>
        [Test]
        public async Task PrefetchBatchesDistinctDataTypeReadsWithoutBlockingAsync()
        {
            await using var model = new Model(s_options with { MaxPendingTypes = 2 }, pause: true);
            model.Cache.Prefetch([model.Id(1001), model.Id(1001), model.Id(1002), model.Id(1004)]);
            await model.Started.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            model.Cache.Prefetch([model.Id(1001)]);
            Task<IServiceMessageContext> demand = model.LoadAsync(101, EncodingType.Binary).AsTask();
            model.Release.TrySetResult(true);
            IServiceMessageContext image = await demand.ConfigureAwait(false);
            Assert.That(model.VariableReads, Is.EqualTo(new[] { model.Id(1001), model.Id(1002) }));
            Assert.That(model.ReadBatches, Is.EqualTo(1));
            Assert.That(model.ValueReads, Is.Zero);
            Assert.That(model.Builds, Is.EqualTo(1));
            Assert.That(model.InverseBrowses, Is.Zero);
            Assert.That(image.Factory.ContainsType(model.Id(2)), Is.True);
            Assert.That(image.Factory.ContainsType(model.Id(4)), Is.False);
        }

        /// <summary>
        /// An inverse edge that does not match the owner's forward encoding cannot publish partial work.
        /// </summary>
        [Test]
        public async Task InvalidForwardAliasIsBrieflyNegativelyCachedAsync()
        {
            await using var model = new Model(s_options);
            await Assert.ThatAsync(() => model.LoadAsync(199, EncodingType.Binary).AsTask(),
                Throws.TypeOf<ServiceResultException>()).ConfigureAwait(false);
            await Assert.ThatAsync(() => model.LoadAsync(199, EncodingType.Binary).AsTask(),
                Throws.TypeOf<ServiceResultException>()).ConfigureAwait(false);
            Assert.That(model.InverseBrowses, Is.EqualTo(1));
            IServiceMessageContext failed = await model.SnapshotAsync().ConfigureAwait(false);
            Assert.That(failed.Factory.ContainsType(model.Id(1)), Is.False);
            model.Clock.Advance(TimeSpan.FromSeconds(1));
            await Assert.ThatAsync(() => model.LoadAsync(199, EncodingType.Binary).AsTask(),
                Throws.TypeOf<ServiceResultException>()).ConfigureAwait(false);
            Assert.That(model.InverseBrowses, Is.EqualTo(2));
            IServiceMessageContext image = await model.LoadAsync(101, EncodingType.Binary).ConfigureAwait(false);
            Assert.That(image.Factory.ContainsType(model.Id(1)), Is.True);
        }

        /// <summary>
        /// A stalled transport cannot extend the caller's deadline or later publish its timed-out candidate.
        /// </summary>
        [Test]
        public async Task DeadlineRejectsLatePublicationAsync()
        {
            await using var model = new Model(s_options, pause: true);
            Task<IServiceMessageContext> load = model.Cache.EnsureAsync(
                [model.Id(1), model.Id(2)], EncodingType.Json, CancellationToken.None).AsTask();
            await model.Started.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            model.Clock.Advance(TimeSpan.FromSeconds(1));
            Task<IServiceMessageContext> joined = model.LoadAsync(1).AsTask();
            model.Clock.Advance(s_options.ResolutionTimeout - TimeSpan.FromSeconds(1));
            await Assert.ThatAsync(() => load, Throws.TypeOf<ServiceResultException>()
                .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadTimeout))
                .ConfigureAwait(false);
            model.Release.TrySetResult(true);
            await Assert.ThatAsync(
                () => joined.WaitAsync(TimeSpan.FromSeconds(10)),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadTimeout))
                .ConfigureAwait(false);
            IServiceMessageContext image = await model.LoadAsync(4).ConfigureAwait(false);
            Assert.That(image.Factory.ContainsType(model.Id(1)), Is.False);
        }

        /// <summary>
        /// Retiring a blocked worker releases all waiters immediately and only disposes its borrow after drain.
        /// </summary>
        [Test]
        public async Task RetirementCancelsDemandAndDrainsBorrowWithoutClosingOwnerAsync()
        {
            await using var model = new Model(s_options, pause: true);
            Task<IServiceMessageContext> load = model.Cache.EnsureAsync(
                [model.Id(1), model.Id(2)], EncodingType.Json, CancellationToken.None).AsTask();
            await model.Started.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            Task<IServiceMessageContext> joined = model.LoadAsync(1).AsTask();
            model.Cache.Retire();
            model.Cache.Retire();
            Task shutdown = model.Cache.DisposeAsync().AsTask();
            Assert.That(shutdown.IsCompleted, Is.False);
            await Assert.ThatAsync(() => load, Throws.TypeOf<ServiceResultException>()
                .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadSessionIdInvalid))
                .ConfigureAwait(false);
            await Assert.ThatAsync(
                () => joined.WaitAsync(TimeSpan.FromSeconds(10)),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadSessionIdInvalid))
                .ConfigureAwait(false);
            model.Release.TrySetResult(true);
            await shutdown.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            Assert.That(model.Borrowed!.Invalidated.IsCompleted, Is.True);
            Assert.That(model.Owner.Connected, Is.True);
            model.Owner.Channel.Verify(c => c.CloseAsync(It.IsAny<CancellationToken>()), Times.Never);
        }

        /// <summary>
        /// Models two structures with a shared dependency and exposes discovery timing and traffic to the tests.
        /// </summary>
        private sealed class Model : IAsyncDisposable
        {
            /// <summary>
            /// Configures the mock namespace, optional application codec and discovery gate for the cache.
            /// </summary>
            public Model(ClientComplexTypeOptions options, bool pause = false, bool pinAlias = false)
            {
                Owner.SetConnected();
                m_ns = Owner.NamespaceUris.GetIndexOrAppend("urn:test:lazy-cache");
                if (pinAlias)
                {
                    if (!Owner.Factory.TryGetEncodeableType(DataTypeIds.Range, out IEncodeableType? codec))
                    {
                        throw new InvalidOperationException("The test needs the standard Range codec.");
                    }
                    Owner.Factory.Builder.AddEncodeableType(Id(101), codec).Commit();
                }
                Owner.Channel.Setup(c => c.SendRequestAsync(It.IsAny<ReadRequest>(), It.IsAny<CancellationToken>()))
                    .Returns((ReadRequest request, CancellationToken _) =>
                    {
                        if (request.NodesToRead[0].AttributeId == Attributes.DataType)
                        {
                            ReadBatches++;
                        }
                        return new ValueTask<IServiceResponse>(new ReadResponse
                        {
                            Results = request.NodesToRead.ConvertAll(Read)
                        });
                    });
                Owner.Channel.Setup(c => c.SendRequestAsync(It.IsAny<BrowseRequest>(), It.IsAny<CancellationToken>()))
                    .Returns((BrowseRequest request, CancellationToken _) =>
                        new ValueTask<IServiceResponse>(new BrowseResponse
                        {
                            Results = request.NodesToBrowse.ConvertAll(Browse)
                        }));
                if (!pause)
                {
                    Release.TrySetResult(true);
                }
                Cache = new LazyTypeCache(CaptureAsync, Owner.MessageContext, options with
                {
                    TypeBuilderFactory = () =>
                    {
                        Builds++;
                        return new DefaultComplexTypeFactory();
                    }
                }, Clock);
            }

            /// <summary>
            /// Gets the connected session that owns the namespace table and serves discovery requests.
            /// </summary>
            public SessionMock Owner { get; } = SessionMock.Create();

            /// <summary>
            /// Gets the clock used to advance expiry and discovery deadlines deterministically.
            /// </summary>
            public FakeTimeProvider Clock { get; } = new();

            /// <summary>
            /// Gets the cache backed by the model's discovery requests.
            /// </summary>
            public LazyTypeCache Cache { get; }

            /// <summary>
            /// Gets or sets the coordinator associated with borrowed metadata requests.
            /// </summary>
            public ComplexTypeCoordinator? MetadataOwner { get; set; }

            /// <summary>
            /// Gets or sets a separate namespace index for the shared dependency and its encoding aliases.
            /// </summary>
            public ushort? DependencyNamespace { get; set; }

            /// <summary>
            /// Selects the root or field that has a custom structure ancestor.
            /// </summary>
            public uint DerivedType { get; init; }

            /// <summary>
            /// Makes the shared child's field an alias of Int32 rather than Int32 itself.
            /// </summary>
            public bool UseFieldAlias { get; init; }

            /// <summary>
            /// Gets the most recent request context borrowed for discovery.
            /// </summary>
            public SessionRequestContext? Borrowed { get; private set; }

            /// <summary>
            /// Gets the variables whose DataType attributes were requested, in request order.
            /// </summary>
            public List<NodeId> VariableReads { get; } = [];

            /// <summary>
            /// Gets the number of batched requests for variable data types.
            /// </summary>
            public int ReadBatches { get; private set; }

            /// <summary>
            /// Gets the number of Value attribute reads, which metadata prefetch must avoid.
            /// </summary>
            public int ValueReads { get; private set; }

            /// <summary>
            /// Gets the number of inverse HasEncoding lookups used to find data type owners.
            /// </summary>
            public int InverseBrowses { get; private set; }

            /// <summary>
            /// Gets the number of type builders created for discovery.
            /// </summary>
            public int Builds { get; private set; }

            /// <summary>
            /// Signals that discovery has borrowed a request context and reached the test gate.
            /// </summary>
            public TaskCompletionSource<bool> Started { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            /// <summary>
            /// Allows a paused discovery operation to use its borrowed context.
            /// </summary>
            public TaskCompletionSource<bool> Release { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            /// <summary>
            /// Unblocks discovery before disposing the cache and its owning session.
            /// </summary>
            public async ValueTask DisposeAsync()
            {
                Release.TrySetResult(true);
                await Cache.DisposeAsync().ConfigureAwait(false);
                await Owner.DisposeAsync().ConfigureAwait(false);
            }

            /// <summary>
            /// Creates an identifier in the model namespace or the selected dependency namespace.
            /// </summary>
            public NodeId Id(uint number)
            {
                return new(number,
                number is 3 or 103 or 203 ? DependencyNamespace ?? m_ns : m_ns);
            }

            /// <summary>
            /// Expands a model identifier against the session's current namespace table.
            /// </summary>
            public ExpandedNodeId Expand(uint number)
            {
                return NodeId.ToExpandedNodeId(Id(number), Owner.NamespaceUris);
            }

            /// <summary>
            /// Requests a type or encoding alias and returns the resulting decoder context.
            /// </summary>
            public ValueTask<IServiceMessageContext> LoadAsync(uint id, EncodingType encoding = EncodingType.Json)
            {
                return Cache.EnsureAsync([Id(id)], encoding, CancellationToken.None);
            }

            /// <summary>
            /// Returns the current decoder context without asking the cache to load another type.
            /// </summary>
            public ValueTask<IServiceMessageContext> SnapshotAsync()
            {
                return Cache.EnsureAsync([], EncodingType.Json, CancellationToken.None);
            }

            /// <summary>
            /// Borrows a metadata context and waits for the test to release discovery.
            /// </summary>
            private async ValueTask<SessionRequestContext> CaptureAsync(CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                Borrowed = Owner.CreateRequestContext(owner: null, metadataOwner: MetadataOwner);
                Started.TrySetResult(true);
                await Release.Task.ConfigureAwait(false);
                return Borrowed;
            }

            /// <summary>
            /// Returns simulated type, encoding and inverse owner references while counting owner lookups.
            /// </summary>
            private BrowseResult Browse(BrowseDescription request)
            {
                request.NodeId.TryGetValue(out uint number);
                if (request.ReferenceTypeId == ReferenceTypeIds.HasEncoding &&
                    request.BrowseDirection == BrowseDirection.Inverse)
                {
                    InverseBrowses++;
                    return new BrowseResult
                    {
                        References = number < 100 ? [] :
                        [
                            new ReferenceDescription
                            {
                                NodeId = Id(number == 199 ? 1 : number % 100),
                                ReferenceTypeId = ReferenceTypeIds.HasEncoding,
                                NodeClass = NodeClass.DataType,
                                IsForward = false
                            }
                        ]
                    };
                }
                return new BrowseResult
                {
                    References =
                    [
                        new ReferenceDescription
                        {
                            ReferenceTypeId = ReferenceTypeIds.HasSubtype,
                            NodeId = UseFieldAlias && number == 8 ? DataTypeIds.Int32 :
                                DerivedType == number ? Id(7) : DataTypeIds.Structure,
                            NodeClass = NodeClass.DataType,
                            IsForward = false
                        },
                        Encoding(number + 100, BrowseNames.DefaultBinary),
                        Encoding(number + 200, BrowseNames.DefaultXml)
                    ]
                };
            }

            /// <summary>
            /// Creates a forward HasEncoding reference for a named wire encoding.
            /// </summary>
            private ReferenceDescription Encoding(uint id, string name)
            {
                return new ReferenceDescription
                {
                    ReferenceTypeId = ReferenceTypeIds.HasEncoding,
                    NodeId = Id(id),
                    NodeClass = NodeClass.Object,
                    IsForward = true,
                    BrowseName = new QualifiedName(name)
                };
            }

            /// <summary>
            /// Supplies mock variable and structure metadata, including the dependency shared by the two root types.
            /// </summary>
            private DataValue Read(ReadValueId item)
            {
                item.NodeId.TryGetValue(out uint number);
                if (item.AttributeId == Attributes.DataType)
                {
                    VariableReads.Add(item.NodeId);
                    return new DataValue(Id(number - 1000));
                }
                if (item.AttributeId == Attributes.Value)
                {
                    ValueReads++;
                }
                string name = "Type" + item.NodeId.IdentifierAsString;
                return item.AttributeId switch
                {
                    Attributes.NodeClass => new DataValue((int)NodeClass.DataType),
                    Attributes.NodeId => new DataValue(item.NodeId),
                    Attributes.BrowseName => new DataValue(new QualifiedName(name, item.NodeId.NamespaceIndex)),
                    Attributes.DisplayName => new DataValue(new LocalizedText(name)),
                    Attributes.IsAbstract => new DataValue(false),
                    Attributes.DataTypeDefinition when UseFieldAlias && number == 8 => DataValue.Null,
                    Attributes.DataTypeDefinition => new DataValue(new ExtensionObject(new StructureDefinition
                    {
                        BaseDataType = DerivedType == number ? Id(7) : DataTypeIds.Structure,
                        DefaultEncodingId = Id(number + 100),
                        Fields =
                        [
                            new StructureField
                            {
                                Name = "Inline",
                                DataType = number is 1 or 2 ? Id(3) :
                                    UseFieldAlias && number == 3 ? Id(8) : DataTypeIds.Int32,
                                ValueRank = ValueRanks.Scalar
                            }
                        ]
                    })),
                    _ => DataValue.FromStatusCode(StatusCodes.BadAttributeIdInvalid)
                };
            }

            /// <summary>
            /// Default namespace index for the model's types, encodings and variables.
            /// </summary>
            private readonly ushort m_ns;
        }

        /// <summary>
        /// Baseline cache settings for materialized delivery.
        /// </summary>
        private static readonly ClientComplexTypeOptions s_options = new()
        {
            Mode = ComplexTypeMode.OnDemand
        };
    }
}
