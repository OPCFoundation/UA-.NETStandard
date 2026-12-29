// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NodeProviderServer;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;
using Quickstarts.ReferenceServer;

namespace Opc.Ua.Server.Tests.NodeManager.Providers
{
    /// <summary>
    /// The provider of the NodeProviderServer sample on a running server.
    /// </summary>
    [TestFixture]
    [Category("NodeManager")]
    [Category("Server")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [NonParallelizable]
    public sealed class WarehouseNodeProviderTests
    {
        private const uint kStock = 40;

        private static readonly string[] s_articles = ["A-100", "A-200", "B-100"];
        private static readonly string[] s_articleParts = ["Price", "Stock", "Withdraw"];

        private readonly RecordingAuditSink m_audit = new();
        private string m_pkiRoot = null!;
        private WarehouseStore m_store = null!;
        private ServerFixture<ReferenceServer> m_fixture = null!;
        private ReferenceServer m_server = null!;
        private RequestHeader m_requestHeader = null!;
        private SecureChannelContext m_channel = null!;
        private ServerTestServices m_services = null!;
        private ushort m_namespaceIndex;

        [OneTimeSetUp]
        public async Task OneTimeSetUpAsync()
        {
            m_store = new WarehouseStore();
            m_pkiRoot = Path.Combine(Path.GetTempPath(), "ua-warehouse-" + Guid.NewGuid().ToString("N"));
            m_fixture = new ServerFixture<ReferenceServer>(telemetry =>
            {
                var server = new ReferenceServer(telemetry);
                server.Services.AddSingleton<IAuditEventSink>(m_audit);
                server.AddNodeManager(NodeProviders.CreateFactory(
                    (context, configuration) => new WarehouseNodeProvider(m_store),
                    WarehouseNodeProvider.NamespaceUri));
                return server;
            })
            {
                UriScheme = Utils.UriSchemeOpcTcp,
                SecurityNone = true,
                AutoAccept = true
            };
            m_server = await m_fixture.StartAsync(m_pkiRoot).ConfigureAwait(false);
            m_namespaceIndex = (ushort)m_server.CurrentInstance.NamespaceUris.GetIndex(
                WarehouseNodeProvider.NamespaceUri);
            (m_requestHeader, m_channel) = await m_server
                .CreateAndActivateSessionAsync(nameof(WarehouseNodeProviderTests))
                .ConfigureAwait(false);
            m_services = new ServerTestServices(m_server, m_channel);
        }

        [OneTimeTearDown]
        public async Task OneTimeTearDownAsync()
        {
            if (m_requestHeader is not null)
            {
                await m_server
                    .CloseSessionAsync(m_channel, Header(), true, RequestLifetime.None)
                    .ConfigureAwait(false);
            }
            if (m_fixture is not null)
            {
                await m_fixture.StopAsync().ConfigureAwait(false);
            }
            if (Directory.Exists(m_pkiRoot))
            {
                Directory.Delete(m_pkiRoot, recursive: true);
            }
        }

        [SetUp]
        public void SetUp()
        {
            m_store.TrySetStock("A-100", kStock);
        }

        [Test]
        public async Task ArticlesAndTheirPartsAreBrowsedAsync()
        {
            Assert.That(await BrowseAsync(ObjectIds.ObjectsFolder).ConfigureAwait(false), Does.Contain("Warehouse"));
            Assert.That(await BrowseAsync(Id("Warehouse")).ConfigureAwait(false), Is.EqualTo(s_articles));
            Assert.That(
                await BrowseAsync(Id("Warehouse.A-100")).ConfigureAwait(false), Is.EqualTo(s_articleParts));
        }

        [Test]
        public async Task ValuesAreReadFromTheStoreAsync()
        {
            DataValue price = await ReadAsync(Id("Warehouse.A-100.Price")).ConfigureAwait(false);
            Assert.That(price.WrappedValue.TryGetValue(out double amount), Is.True);
            Assert.That(amount, Is.EqualTo(12.5));
            DataValue stock = await ReadAsync(Id("Warehouse.A-100.Stock")).ConfigureAwait(false);
            Assert.That(stock.WrappedValue.TryGetValue(out uint pieces), Is.True);
            Assert.That(pieces, Is.EqualTo(kStock));
        }

        [TestCase("Warehouse.C-1.Stock")]
        [TestCase("Warehouse.A-100.Color")]
        [TestCase("Warehouse.A-100.Stock.Unit")]
        [TestCase("Shop.A-100.Stock")]
        [TestCase("")]
        public async Task OtherNodeIdsAreUnknownAsync(string id)
        {
            DataValue value = await ReadAsync(Id(id)).ConfigureAwait(false);
            Assert.That(value.StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
        }

        [Test]
        public async Task StockIsWrittenAsync()
        {
            Assert.That(
                await WriteAsync("Warehouse.A-100.Stock", new DataValue(Variant.From(17u))).ConfigureAwait(false),
                Is.EqualTo(StatusCodes.Good));
            Assert.That(Stock(), Is.EqualTo(17));
        }

        [Test]
        public async Task RejectedWritesLeaveTheStoreUnchangedAsync()
        {
            const string stock = "Warehouse.A-100.Stock";
            Assert.That(
                await WriteAsync(stock, new DataValue(Variant.From("17"))).ConfigureAwait(false),
                Is.EqualTo(StatusCodes.BadTypeMismatch));
            Assert.That(
                await WriteAsync(stock, new DataValue(Variant.From(17u), StatusCodes.Uncertain)).ConfigureAwait(false),
                Is.EqualTo(StatusCodes.BadWriteNotSupported));
            Assert.That(
                await WriteAsync("Warehouse.A-100.Price", new DataValue(Variant.From(1.0))).ConfigureAwait(false),
                Is.EqualTo(StatusCodes.BadNotWritable));

            Assert.That(m_store.TryGet("A-100", out Article? article), Is.True);
            Assert.That(article, Is.EqualTo(new Article("A-100", 12.5, kStock)));
        }

        [Test]
        public async Task WithdrawTakesPiecesFromTheStockAsync()
        {
            CallMethodResult result = await WithdrawAsync("Warehouse.A-100", Variant.From(15u)).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
            // Part 4, 5.12.2.2: empty unless the result is Bad_InvalidArgument.
            Assert.That(result.InputArgumentResults.IsEmpty, Is.True);
            Assert.That(result.OutputArguments[0].TryGetValue(out uint remaining), Is.True);
            Assert.That(remaining, Is.EqualTo(kStock - 15));
            Assert.That(Stock(), Is.EqualTo(kStock - 15));
        }

        [Test]
        public async Task RejectedCallsLeaveTheStockUnchangedAsync()
        {
            CallMethodResult missing = await WithdrawAsync("Warehouse.A-100").ConfigureAwait(false);
            Assert.That(missing.StatusCode, Is.EqualTo(StatusCodes.BadArgumentsMissing));

            CallMethodResult tooMany = await WithdrawAsync("Warehouse.A-100", Variant.From(1u), Variant.From(1u))
                .ConfigureAwait(false);
            Assert.That(tooMany.StatusCode, Is.EqualTo(StatusCodes.BadTooManyArguments));

            CallMethodResult wrongType = await WithdrawAsync("Warehouse.A-100", Variant.From("1"))
                .ConfigureAwait(false);
            Assert.That(wrongType.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument));
            Assert.That(wrongType.InputArgumentResults[0], Is.EqualTo(StatusCodes.BadTypeMismatch));

            CallMethodResult tooFewPieces = await WithdrawAsync("Warehouse.A-100", Variant.From(kStock + 1))
                .ConfigureAwait(false);
            Assert.That(tooFewPieces.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument));
            Assert.That(tooFewPieces.InputArgumentResults[0], Is.EqualTo(StatusCodes.BadOutOfRange));

            // the method of another article.
            CallMethodResult otherArticle = await WithdrawAsync("Warehouse.B-100", Variant.From(1u))
                .ConfigureAwait(false);
            Assert.That(otherArticle.StatusCode, Is.EqualTo(StatusCodes.BadMethodInvalid));

            Assert.That(Stock(), Is.EqualTo(kStock));
        }

        /// <summary>
        /// Every call leaves one audit event with its arguments, whether it changed the stock or not.
        /// </summary>
        [TestCase(1u, true)]
        [TestCase(kStock + 1, false)]
        public async Task CallsAreAuditedAsync(uint quantity, bool succeeds)
        {
            while (m_audit.Events.TryDequeue(out _))
            {
            }

            await WithdrawAsync("Warehouse.A-100", Variant.From(quantity)).ConfigureAwait(false);

            AuditUpdateMethodEventState[] calls = [.. m_audit.Events.OfType<AuditUpdateMethodEventState>()];
            Assert.That(calls, Has.Length.EqualTo(1));
            Assert.That(calls[0].Status!.Value, Is.EqualTo(succeeds));
            Assert.That(calls[0].SourceNode!.Value, Is.EqualTo(Id("Warehouse.A-100")));
            Assert.That(calls[0].MethodId!.Value, Is.EqualTo(Id("Warehouse.A-100.Withdraw")));
            Assert.That(calls[0].InputArguments!.Value[0], Is.EqualTo(Variant.From(quantity)));
        }

        [Test]
        public async Task SubscriptionReportsTheNewStockAsync()
        {
            CreateSubscriptionResponse subscription = await m_services.CreateSubscriptionAsync(
                Header(), 100, 100, 10, 0, true, 0).ConfigureAwait(false);
            try
            {
                CreateMonitoredItemsResponse created = await m_services.CreateMonitoredItemsAsync(
                    Header(),
                    subscription.SubscriptionId,
                    TimestampsToReturn.Both,
                    [
                        new MonitoredItemCreateRequest
                        {
                            ItemToMonitor = new ReadValueId
                            {
                                NodeId = Id("Warehouse.A-100.Stock"),
                                AttributeId = Attributes.Value
                            },
                            MonitoringMode = MonitoringMode.Reporting,
                            RequestedParameters = new MonitoringParameters { SamplingInterval = 100, QueueSize = 10 }
                        }
                    ]).ConfigureAwait(false);
                Assert.That(created.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(await NextStockAsync().ConfigureAwait(false), Is.EqualTo(kStock));

                await WithdrawAsync("Warehouse.A-100", Variant.From(1u)).ConfigureAwait(false);
                Assert.That(await NextStockAsync().ConfigureAwait(false), Is.EqualTo(kStock - 1));
            }
            finally
            {
                await m_services.DeleteSubscriptionsAsync(Header(), [subscription.SubscriptionId])
                    .ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Publishes until a value arrives; null when none does.
        /// </summary>
        private async Task<uint?> NextStockAsync()
        {
            for (int attempt = 0; attempt < 50; attempt++)
            {
                PublishResponse response = await m_services.PublishAsync(Header(), []).ConfigureAwait(false);
                foreach (ExtensionObject data in response.NotificationMessage.NotificationData)
                {
                    if (data.TryGetValue(out DataChangeNotification? change) &&
                        change.MonitoredItems[0].Value.WrappedValue.TryGetValue(out uint stock))
                    {
                        return stock;
                    }
                }
            }
            return null;
        }

        private async Task<List<string>> BrowseAsync(NodeId nodeId)
        {
            BrowseResponse response = await m_services.BrowseAsync(
                Header(),
                new ViewDescription(),
                0,
                [
                    new BrowseDescription
                    {
                        NodeId = nodeId,
                        BrowseDirection = BrowseDirection.Forward,
                        ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                        IncludeSubtypes = true,
                        ResultMask = (uint)BrowseResultMask.All
                    }
                ]).ConfigureAwait(false);
            Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            return [.. response.Results[0].References.ToList().Select(reference => reference.BrowseName.Name!)];
        }

        private async Task<DataValue> ReadAsync(NodeId nodeId)
        {
            ReadResponse response = await m_server.ReadAsync(
                m_channel,
                Header(),
                0,
                TimestampsToReturn.Both,
                [new ReadValueId { NodeId = nodeId, AttributeId = Attributes.Value }],
                RequestLifetime.None).ConfigureAwait(false);
            return response.Results[0];
        }

        private async Task<StatusCode> WriteAsync(string id, DataValue value)
        {
            WriteResponse response = await m_server.WriteAsync(
                m_channel,
                Header(),
                [new WriteValue { NodeId = Id(id), AttributeId = Attributes.Value, Value = value }],
                RequestLifetime.None).ConfigureAwait(false);
            return response.Results[0];
        }

        /// <summary>
        /// Calls the method of the article A-100 on an article.
        /// </summary>
        private async Task<CallMethodResult> WithdrawAsync(string article, params Variant[] arguments)
        {
            CallResponse response = await m_server.CallAsync(
                m_channel,
                Header(),
                [
                    new CallMethodRequest
                    {
                        ObjectId = Id(article),
                        MethodId = Id("Warehouse.A-100.Withdraw"),
                        InputArguments = arguments
                    }
                ],
                RequestLifetime.None).ConfigureAwait(false);
            return response.Results[0];
        }

        private uint Stock()
        {
            Assert.That(m_store.TryGet("A-100", out Article? article), Is.True);
            return article!.Stock;
        }

        private NodeId Id(string id)
        {
            return new NodeId(id, m_namespaceIndex);
        }

        private RequestHeader Header()
        {
            var header = (RequestHeader)m_requestHeader.Clone();
            header.Timestamp = DateTimeUtc.Now;
            return header;
        }

        /// <summary>
        /// Keeps the audit events of the server.
        /// </summary>
        private sealed class RecordingAuditSink : IAuditEventSink
        {
            public ConcurrentQueue<AuditEventState> Events { get; } = new();

            public void ReportAuditEvent(ISystemContext context, AuditEventState e)
            {
                Events.Enqueue(e);
            }
        }
    }
}
