// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#if NET10_0_OR_GREATER

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Server;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;
using Quickstarts.ReferenceServer;
using RedundantServer;

namespace Opc.Ua.Redundancy.Server.Tests.Historian
{
    /// <summary>
    /// The node manager of the RedundantServer sample with a shared historian, which the sample
    /// application itself does not enable.
    /// </summary>
    [TestFixture]
    [Category("Distributed")]
    [Category("Historian")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [NonParallelizable]
    public sealed class HaSampleHistorianTests
    {
        private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(60);

        /// <summary>
        /// The values and the events of the simulation are read back with the History services.
        /// </summary>
        [Test]
        public async Task CounterAndEventsAreHistorizedAsync()
        {
            string pkiRoot = Path.Combine(Path.GetTempPath(), "ua-hasample-" + Guid.NewGuid().ToString("N"));
            using var store = new SharedStore();
            using var protector = new AesCbcHmacRecordProtector(new byte[32]);
            await using var election = new Leader();
            await using var historian = new SharedKeyValueHistorianProvider(
                store,
                ServiceMessageContext.CreateEmpty(NUnitTelemetryContext.Create()),
                protector,
                election);
            var fixture = new ServerFixture<ReferenceServer>(telemetry =>
            {
                var server = new ReferenceServer(telemetry);
                server.AddNodeManager(new HaSampleNodeManagerFactory(
                    election,
                    new HaSampleReplicaInfo("replica-1"),
                    [],
                    [historian]));
                return server;
            })
            {
                UriScheme = Utils.UriSchemeOpcTcp,
                SecurityNone = true,
                AutoAccept = true
            };
            try
            {
                ReferenceServer server = await fixture.StartAsync(pkiRoot).ConfigureAwait(false);
                await new HaSampleSimulationStartupTask()
                    .OnServerStartedAsync(server.CurrentInstance)
                    .ConfigureAwait(false);
                ushort ns = (ushort)server.CurrentInstance.NamespaceUris.GetIndex(
                    HaSampleNodeManagerFactory.NamespaceUri);
                (RequestHeader header, SecureChannelContext channel) = await server
                    .CreateAndActivateSessionAsync(nameof(HaSampleHistorianTests))
                    .ConfigureAwait(false);

                HistoryData values = await ReadHistoryAsync<HistoryData>(
                    server,
                    channel,
                    header,
                    new NodeId("Counter", ns),
                    new ReadRawModifiedDetails
                    {
                        StartTime = DateTime.UtcNow.AddMinutes(-5),
                        EndTime = DateTime.UtcNow.AddMinutes(5)
                    },
                    history => history.DataValues.Count >= 2).ConfigureAwait(false);
                Assert.That(values.DataValues[0].WrappedValue.TryGetValue(out int first), Is.True);
                Assert.That(values.DataValues[1].WrappedValue.TryGetValue(out int second), Is.True);
                Assert.That(first, Is.EqualTo(1));
                Assert.That(second, Is.EqualTo(2));

                var filter = new EventFilter();
                filter.AddSelectClause(ObjectTypeIds.BaseEventType, new QualifiedName(BrowseNames.Message));
                HistoryEvent events = await ReadHistoryAsync<HistoryEvent>(
                    server,
                    channel,
                    header,
                    new NodeId("HistoryEvents", ns),
                    new ReadEventDetails
                    {
                        StartTime = DateTime.UtcNow.AddMinutes(-5),
                        EndTime = DateTime.UtcNow.AddMinutes(5),
                        Filter = filter
                    },
                    history => history.Events.Count >= 1).ConfigureAwait(false);
                Assert.That(
                    events.Events[0].EventFields[0].TryGetValue(out LocalizedText message), Is.True);
                Assert.That(message.Text, Does.Contain("replica-1"));

                await server
                    .CloseSessionAsync(channel, NewHeader(header), true, RequestLifetime.None)
                    .ConfigureAwait(false);
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
                if (Directory.Exists(pkiRoot))
                {
                    Directory.Delete(pkiRoot, recursive: true);
                }
            }
        }

        /// <summary>
        /// Reads the history of a node until it holds what the caller waits for.
        /// </summary>
        private static async Task<T> ReadHistoryAsync<T>(
            ReferenceServer server,
            SecureChannelContext channel,
            RequestHeader header,
            NodeId nodeId,
            HistoryReadDetails details,
            Func<T, bool> complete)
            where T : class, IEncodeable
        {
            using var timeout = new CancellationTokenSource(s_timeout);
            while (true)
            {
                HistoryReadResponse response = await server.HistoryReadAsync(
                    channel,
                    NewHeader(header),
                    new ExtensionObject(details),
                    TimestampsToReturn.Both,
                    false,
                    [new HistoryReadValueId { NodeId = nodeId }],
                    RequestLifetime.None).ConfigureAwait(false);
                Assert.That(response.Results.Count, Is.EqualTo(1));
                HistoryReadResult result = response.Results[0];
                Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());
                if (result.HistoryData.TryGetValue(out T? history) && complete(history))
                {
                    return history;
                }
                await Task.Delay(100, timeout.Token).ConfigureAwait(false);
            }
        }

        private static RequestHeader NewHeader(RequestHeader header)
        {
            return new RequestHeader
            {
                AuthenticationToken = header.AuthenticationToken,
                Timestamp = DateTime.UtcNow
            };
        }

        /// <summary>
        /// A replica that always writes.
        /// </summary>
        private sealed class Leader : ILeaderElection
        {
            public event Action<bool>? LeadershipChanged
            {
                add { }
                remove { }
            }

            public bool IsLeader => true;

            public ValueTask<bool> TryAcquireOrRenewAsync(CancellationToken ct = default)
            {
                return new(true);
            }

            public void Start()
            {
            }

            public ValueTask DisposeAsync()
            {
                return default;
            }
        }

        /// <summary>
        /// An in-memory store that reports the guarantees the shared historian asks for.
        /// </summary>
        private sealed class SharedStore : ISharedKeyValueStore, ISharedKeyValueStoreConsistency, IDisposable
        {
            private readonly InMemorySharedKeyValueStore m_inner = new();

            public bool IsLinearizable(string key)
            {
                return true;
            }

            public bool IsProcessLocal(string key)
            {
                return false;
            }

            public ValueTask<(bool Found, ByteString Value)> TryGetAsync(string key, CancellationToken ct = default)
            {
                return m_inner.TryGetAsync(key, ct);
            }

            public ValueTask SetAsync(string key, ByteString value, CancellationToken ct = default)
            {
                return m_inner.SetAsync(key, value, ct);
            }

            public ValueTask<bool> CompareAndSwapAsync(
                string key,
                ByteString expected,
                ByteString value,
                CancellationToken ct = default)
            {
                return m_inner.CompareAndSwapAsync(key, expected, value, ct);
            }

            public ValueTask<bool> DeleteAsync(string key, CancellationToken ct = default)
            {
                return m_inner.DeleteAsync(key, ct);
            }

            public IAsyncEnumerable<KeyValuePair<string, ByteString>> ScanAsync(
                string keyPrefix,
                CancellationToken ct = default)
            {
                return m_inner.ScanAsync(keyPrefix, ct);
            }

            public IAsyncEnumerable<KeyValueChange> WatchAsync(string keyPrefix, CancellationToken ct = default)
            {
                return m_inner.WatchAsync(keyPrefix, ct);
            }

            public void Dispose()
            {
                m_inner.Dispose();
            }
        }
    }
}
#endif
