// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Bindings;
using Opc.Ua.Tests;

namespace Opc.Ua.Core.Tests.Stack.Client
{
    /// <summary>
    /// Tests the client side of the SessionlessInvoke envelope (OPC 10000-4 §6.3) against a
    /// server that decodes and encodes the messages with tables of its own.
    /// </summary>
    [TestFixture(RequestEncoding.Binary)]
    [TestFixture(RequestEncoding.Json)]
    [Category("SessionLess")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public sealed class SessionlessClientTests
    {
        private const string UriA = "urn:sessionless:a";
        private const string UriB = "urn:sessionless:b";
        private const string UriUnknown = "urn:sessionless:unknown";
        private const string ServerUri = "urn:sessionless:server";
        private const string RemoteUri = "urn:sessionless:remote";
        private static readonly SessionlessInvokeOptions s_versionMode = new() { UseUrisVersion = true };
        private static readonly string[] s_locales = ["de-DE", "en-US"];

        private readonly RequestEncoding m_encoding;
        private readonly ITelemetryContext m_telemetry = NUnitTelemetryContext.Create();

        public SessionlessClientTests(RequestEncoding encoding)
        {
            m_encoding = encoding;
        }

        /// <summary>
        /// The indexes in requests and responses are those of the client, whatever the indexes of
        /// the server are.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task IndexesAreThoseOfTheClientAsync(bool useVersion)
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            using SessionlessClient client = CreateClient(server, useVersion);
            ushort a = client.NamespaceUris.GetIndexOrAppend(UriA);
            var remote = new ExpandedNodeId(new NodeId("node", a), null, client.ServerUris.GetIndexOrAppend(RemoteUri));
            Assert.That(a, Is.Not.EqualTo(server.NamespaceIndex(UriA)), "the test needs different indexes");

            ReadValueId received = default;
            server.Handler = request =>
            {
                received = ((ReadRequest)request).NodesToRead[0];
                return FakeServer.Response(
                    new Variant(new NodeId("a", server.NamespaceIndex(UriA))),
                    new Variant(new QualifiedName("b", server.NamespaceIndex(UriB))),
                    new Variant(new ExpandedNodeId(
                        new NodeId("node", server.NamespaceIndex(UriA)), null, server.ServerIndex(RemoteUri))));
            };

            ReadResponse response = await ReadAsync(client, new NodeId("a", a), new QualifiedName("enc", a))
                .ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(received.NodeId, Is.EqualTo(new NodeId("a", server.NamespaceIndex(UriA))));
                Assert.That(
                    received.DataEncoding,
                    Is.EqualTo(new QualifiedName("enc", server.NamespaceIndex(UriA))));
                Assert.That(
                    response.Results[0].WrappedValue.TryGetValue(out NodeId nodeId) ? nodeId : default,
                    Is.EqualTo(new NodeId("a", a)));
                Assert.That(
                    response.Results[1].WrappedValue.TryGetValue(out QualifiedName name) ? name : default,
                    Is.EqualTo(new QualifiedName("b", (ushort)client.NamespaceUris.GetIndex(UriB))));
                Assert.That(
                    response.Results[2].WrappedValue.TryGetValue(out ExpandedNodeId id) ? id : default,
                    Is.EqualTo(remote));
                Assert.That(client.NamespaceUris.GetIndex(UriB), Is.GreaterThan(0));
            });
        }

        /// <summary>
        /// Sessions can use the same channel, so its tables stay as they are.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task TheTablesOfTheChannelAreLeftAloneAsync(bool useVersion)
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            using SessionlessClient client = CreateClient(server, useVersion);

            await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(server.ClientContext.NamespaceUris.Count, Is.EqualTo(1));
                Assert.That(server.ClientContext.ServerUris.Count, Is.Zero);
                Assert.That(client.NamespaceUris.GetIndex(UriA), Is.GreaterThan(0));
                Assert.That(client.ServerUris.GetString(0), Is.Empty);
                Assert.That(client.ServerUris.GetIndex(RemoteUri), Is.GreaterThan(0));
            });
        }

        /// <summary>
        /// The client can have another URI for the server it is connected to than the server has,
        /// from an old description of the endpoint or from the context of the channel. If the
        /// server uses that URI for another server, a node there is not one of the server itself.
        /// </summary>
        [Test]
        public async Task AnotherServerIsNotTheOneTheClientIsConnectedToAsync(
            [Values] bool useVersion,
            [Values] bool isInContext)
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            string uri = isInContext ? RemoteUri : ServerUri;
            if (isInContext)
            {
                server.ClientContext.ServerUris.Update([RemoteUri]);
            }
            else
            {
                server.ServerContext.ServerUris.Update(["urn:sessionless:renamed", RemoteUri, ServerUri]);
            }
            var node = new ExpandedNodeId(new NodeId("node", 0), null, server.ServerIndex(uri));
            Assert.That(node.ServerIndex, Is.EqualTo(2));
            using SessionlessClient client = CreateClient(server, useVersion);
            server.Handler = _ => FakeServer.Response(new Variant(node));

            ReadResponse response = await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);

            Assert.That(response.Results[0].WrappedValue.TryGetValue(out ExpandedNodeId remote), Is.True);
            Assert.That(remote.ServerIndex, Is.Not.Zero);
            Assert.That(client.ServerUris.GetString(remote.ServerIndex), Is.EqualTo(uri));

            // the server gets its own index back
            Variant[] received = await WriteAsync(client, server, [new Variant(remote)]).ConfigureAwait(false);
            Assert.That(received[0].TryGetValue(out ExpandedNodeId sent) ? sent : default, Is.EqualTo(node));
        }

        /// <summary>
        /// The entry 0 of the ServerArray is the URI of the server itself (OPC 10000-4 §5.5.2.1).
        /// So the server gets index 0 for that URI, and not an unknown one.
        /// </summary>
        [Test]
        public async Task TheUriOfTheServerIsItsIndexZeroAsync([Values] bool useVersion)
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            using SessionlessClient client = CreateClient(server, useVersion);
            var node = new NodeId("node", 0);

            Variant[] received = await WriteAsync(
                client,
                server,
                [
                    new Variant(new ExpandedNodeId(node, null, client.ServerUris.GetIndexOrAppend(ServerUri)))
                ]).ConfigureAwait(false);

            Assert.That(
                received[0].TryGetValue(out ExpandedNodeId local) ? local : default,
                Is.EqualTo(new ExpandedNodeId(node)));
        }

        /// <summary>
        /// An index that is in no table never becomes the index of a namespace, and a namespace
        /// the server does not have is unknown to it.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task UndefinedIndexesStayUndefinedAsync(bool useVersion)
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            using SessionlessClient client = CreateClient(server, useVersion);
            ushort unknown = client.NamespaceUris.GetIndexOrAppend(UriUnknown);
            var received = new List<NodeId>();
            server.Handler = request =>
            {
                received.Add(((ReadRequest)request).NodesToRead[0].NodeId);
                return FakeServer.Response(new Variant(new NodeId("undefined", 77)));
            };

            // fewer namespaces than the server has, and one that only the client has
            await ReadAsync(client, new NodeId("x", 3)).ConfigureAwait(false);
            ReadResponse response = await ReadAsync(client, new NodeId("x", 99)).ConfigureAwait(false);
            await ReadAsync(client, new NodeId("x", unknown)).ConfigureAwait(false);

            Assert.That(received[1].NamespaceIndex, Is.EqualTo(ushort.MaxValue));
            // JSON has the URI instead of the index; it stays in the identifier (OPC 10000-6 §5.4.2.10)
            Assert.That(
                received[2],
                Is.EqualTo(m_encoding == RequestEncoding.Json
                    ? new NodeId("nsu=" + UriUnknown + ";s=x", 0)
                    : new NodeId("x", ushort.MaxValue)));
            Assert.That(response.Results[0].WrappedValue.TryGetValue(out NodeId nodeId), Is.True);
            Assert.That(nodeId.NamespaceIndex, Is.EqualTo(ushort.MaxValue));
        }

        /// <summary>
        /// An index that is in no table is also unknown to a server that has the same tables as
        /// the client. It could define the index later, for a namespace the caller did not mean.
        /// </summary>
        [Test]
        public async Task AnIndexNeitherSideDefinesIsUnknownAsync([Values] bool useVersion)
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            using SessionlessClient client = CreateClient(server, useVersion);
            await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);
            Assert.That(client.NamespaceUris.ToArray(), Is.EqualTo(server.ServerContext.NamespaceUris.ToArray()));
            Assert.That(
                client.ServerUris.ToArray().Skip(1),
                Is.EqualTo(server.ServerContext.ServerUris.ToArray().Skip(1)));
            client.MessageContext.Factory.AddEncodeableType(typeof(Structure));
            server.ServerContext.Factory.AddEncodeableType(typeof(Structure));
            ushort undefined = (ushort)client.NamespaceUris.Count;
            var node = new NodeId("node", undefined);
            var bodies = new List<ExtensionObject>
            {
                new(new Structure { Node = node }),
                Structure.Encoded(ExtensionObjectEncoding.Binary, undefined, client.MessageContext),
                Structure.Encoded(ExtensionObjectEncoding.Xml, undefined, client.MessageContext)
            };
            if (CanSend(ExtensionObjectEncoding.Json))
            {
                bodies.Add(Structure.Encoded(ExtensionObjectEncoding.Json, undefined, client.MessageContext));
            }

            Variant[] received = await WriteAsync(
                client,
                server,
                [
                    new Variant(new ExpandedNodeId(node, null, (uint)client.ServerUris.Count)),
                    .. bodies.Select(body => new Variant(body))
                ]).ConfigureAwait(false);

            var unknown = new NodeId("node", ushort.MaxValue);
            Assert.That(
                received[0].TryGetValue(out ExpandedNodeId remote) ? remote : default,
                Is.EqualTo(new ExpandedNodeId(unknown, null, ushort.MaxValue)));
            Assert.That(
                received.Skip(1).Select(value => GetNode(value, server.ServerContext)),
                Is.EqualTo(bodies.Select(_ => unknown)));
            Assert.That(server.Requests[^1].UrisVersion, Is.EqualTo(useVersion ? server.Version : 0));
        }

        /// <summary>
        /// An index means what it did when the call started. The first call with a version appends
        /// the URIs of the server while it reads the tables, also if the request lists the URIs
        /// then: the server has no version, or the client cannot translate the indexes in a body.
        /// </summary>
        [Test]
        public async Task TheReadOfTheTablesDefinesNoIndexOfTheCallAsync(
            [Values] bool useVersion,
            [Values] bool hasVersion,
            [Values] bool isTypeKnown)
        {
            var server = new FakeServer(m_encoding, m_telemetry) { HasVersion = hasVersion };
            using SessionlessClient client = CreateClient(server, useVersion);
            if (isTypeKnown)
            {
                client.MessageContext.Factory.AddEncodeableType(typeof(Structure));
            }
            server.ServerContext.Factory.AddEncodeableType(typeof(Structure));
            // the type is known, not the index
            ushort undefined = (ushort)(client.NamespaceUris.GetIndexOrAppend(UriA) + 1);
            Assert.That(server.ServerContext.NamespaceUris.Count, Is.GreaterThan(undefined));
            Assert.That(client.ServerUris.Count, Is.EqualTo(1));
            var node = new NodeId("node", undefined);

            Variant[] received = await WriteAsync(
                client,
                server,
                [
                    new Variant(node),
                    new Variant(new ExpandedNodeId(new NodeId("node", 0), null, 1)),
                    new Variant(new QualifiedName("name", undefined)),
                    new Variant(Structure.Encoded(ExtensionObjectEncoding.Binary, undefined, client.MessageContext))
                ]).ConfigureAwait(false);

            Assert.That(client.NamespaceUris.Count, Is.GreaterThan(undefined), "the call appended no URI");
            Assert.Multiple(() =>
            {
                Assert.That(
                    received[0].TryGetValue(out NodeId nodeId) ? nodeId : default,
                    Is.EqualTo(new NodeId("node", ushort.MaxValue)));
                Assert.That(
                    received[1].TryGetValue(out ExpandedNodeId remote) ? remote : default,
                    Is.EqualTo(new ExpandedNodeId(new NodeId("node", 0), null, ushort.MaxValue)));
                Assert.That(
                    received[2].TryGetValue(out QualifiedName name) ? name : default,
                    Is.EqualTo(new QualifiedName("name", ushort.MaxValue)));
                Assert.That(
                    GetNode(received[3], server.ServerContext),
                    Is.EqualTo(new NodeId("node", ushort.MaxValue)));
                Assert.That(
                    server.Requests[^1].UrisVersion,
                    Is.EqualTo(useVersion && hasVersion && isTypeKnown ? server.Version : 0));
            });
        }

        /// <summary>
        /// The type of a structure has a URI, so it needs no index of the caller: the first call
        /// can send the type if the read of the tables appends its namespace.
        /// </summary>
        [Test]
        public async Task ATypeInANamespaceTheTablesAppendIsSentAsync()
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            using SessionlessClient client = CreateClient(server, useVersion: true);
            client.MessageContext.Factory.AddEncodeableType(typeof(Structure));
            server.ServerContext.Factory.AddEncodeableType(typeof(Structure));
            Assert.That(client.NamespaceUris.GetIndex(UriA), Is.Negative);

            Structure received = await WriteStructureAsync(
                client,
                server,
                new ExtensionObject(new Structure
                {
                    Node = new NodeId("node", 1),
                    Inner = new ExtensionObject(new Structure { Node = ObjectIds.Server })
                })).ConfigureAwait(false);

            Assert.That(received.Node, Is.EqualTo(new NodeId("node", ushort.MaxValue)));
            Assert.That(GetNode(new Variant(received.Inner), server.ServerContext), Is.EqualTo(ObjectIds.Server));
        }

        /// <summary>
        /// Another call can append a URI before the request is encoded.
        /// </summary>
        [Test]
        public async Task AnotherCallDefinesNoIndexOfTheRequestAsync(
            [Values] bool useVersion,
            [Values] bool hasManyUris)
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            using SessionlessClient client = CreateClient(server, useVersion);
            await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);
            for (int ii = 0; hasManyUris && ii <= SessionlessInvokeRequest.MaxUris; ii++)
            {
                client.NamespaceUris.Append("urn:sessionless:many:" + ii);
            }
            ushort undefined = (ushort)client.NamespaceUris.Count;
            uint undefinedServer = (uint)client.ServerUris.Count;
            server.Hold = _ =>
            {
                client.NamespaceUris.GetIndexOrAppend(UriUnknown);
                client.ServerUris.GetIndexOrAppend(UriUnknown);
                return Task.CompletedTask;
            };

            Variant[] received = await WriteAsync(
                client,
                server,
                [
                    new Variant(new NodeId("node", undefined)),
                    new Variant(new ExpandedNodeId(new NodeId("node", undefined), null, undefinedServer))
                ]).ConfigureAwait(false);

            Assert.That(client.NamespaceUris.GetIndex(UriUnknown), Is.EqualTo(undefined));
            var unknown = new NodeId("node", ushort.MaxValue);
            Assert.That(received[0].TryGetValue(out NodeId nodeId) ? nodeId : default, Is.EqualTo(unknown));
            Assert.That(
                received[1].TryGetValue(out ExpandedNodeId remote) ? remote : default,
                Is.EqualTo(new ExpandedNodeId(unknown, null, ushort.MaxValue)));
        }

        /// <summary>
        /// Without a version every request lists the URIs, without index 0.
        /// </summary>
        [Test]
        public async Task ASingleCallListsTheUrisAsync()
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            using SessionlessClient client = CreateClient(server, useVersion: false);
            client.NamespaceUris.GetIndexOrAppend(UriA);
            client.ServerUris.GetIndexOrAppend(RemoteUri);

            await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);

            SessionlessInvokeRequest request = server.Requests.Single();
            Assert.Multiple(() =>
            {
                Assert.That(request.UrisVersion, Is.Zero);
                Assert.That(request.NamespaceUris.ToArray(), Is.EqualTo(new[] { UriA }));
                Assert.That(request.ServerUris.ToArray(), Is.EqualTo(new[] { RemoteUri }));
                Assert.That(request.ServiceId, Is.EqualTo(DataTypes.ReadRequest));
            });
        }

        /// <summary>
        /// A server accepts a limited number of URIs. A client that knows more lists those the
        /// request uses, whatever type the index is in.
        /// </summary>
        [Test]
        public async Task ManyUrisAreNotListedAsync()
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            using SessionlessClient client = CreateClient(server, useVersion: false);
            for (int ii = 0; ii < SessionlessInvokeRequest.MaxUris; ii++)
            {
                client.NamespaceUris.Append("urn:sessionless:many:" + ii);
                client.ServerUris.Append("urn:sessionless:manyservers:" + ii);
            }
            ushort b = client.NamespaceUris.GetIndexOrAppend(UriB);
            ushort a = client.NamespaceUris.GetIndexOrAppend(UriA);
            ushort remote = client.ServerUris.GetIndexOrAppend(RemoteUri);
            WriteRequest? received = null;
            server.Handler = request =>
            {
                received = (WriteRequest)request;
                return new WriteResponse { Results = [StatusCodes.Good] };
            };

            await client.WriteAsync(
                null,
                [
                    new WriteValue
                    {
                        NodeId = new NodeId("a", a),
                        AttributeId = Attributes.Value,
                        Value = new DataValue(new Variant(new ExtensionObject(new ReadValueId
                        {
                            NodeId = new NodeId("undefined", 9999),
                            DataEncoding = new QualifiedName("b", b)
                        })))
                    },
                    new WriteValue
                    {
                        NodeId = new NodeId("a", a),
                        AttributeId = Attributes.Value,
                        Value = new DataValue(new Variant(new ExpandedNodeId(new NodeId("r", a), null, remote)))
                    }
                ],
                CancellationToken.None).ConfigureAwait(false);

            SessionlessInvokeRequest sent = server.Requests.Single();
            WriteValue[] values = received!.NodesToWrite.ToArray()!;
            ReadValueId structure = default;
            Assert.That(
                values[0].Value.WrappedValue.TryGetValue(out ExtensionObject extension) &&
                extension.TryGetValue(out structure, server.ServerContext),
                Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(sent.NamespaceUris.ToArray(), Is.EqualTo(new[] { UriB, UriA }));
                Assert.That(sent.ServerUris.ToArray(), Is.EqualTo(new[] { RemoteUri }));
                Assert.That(values[0].NodeId, Is.EqualTo(new NodeId("a", server.NamespaceIndex(UriA))));
                Assert.That(structure.NodeId.NamespaceIndex, Is.EqualTo(ushort.MaxValue));
                Assert.That(
                    structure.DataEncoding,
                    Is.EqualTo(new QualifiedName("b", server.NamespaceIndex(UriB))));
                Assert.That(
                    values[1].Value.WrappedValue.TryGetValue(out ExpandedNodeId id) ? id : default,
                    Is.EqualTo(new ExpandedNodeId(
                        new NodeId("r", server.NamespaceIndex(UriA)), null, server.ServerIndex(RemoteUri))));
            });
        }

        /// <summary>
        /// The read of the tables lists no URIs, so it works however many the client knows.
        /// </summary>
        [Test]
        public async Task TheTablesAreReadWithoutUrisAsync()
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            using SessionlessClient client = CreateClient(server, useVersion: true);
            for (int ii = 0; ii <= SessionlessInvokeRequest.MaxUris; ii++)
            {
                client.NamespaceUris.Append("urn:sessionless:many:" + ii);
            }

            await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);

            Assert.That(server.Requests.Select(r => r.UrisVersion), Is.EqualTo(new[] { 0u, server.Version }));
            Assert.That(server.Requests.Select(r => r.NamespaceUris.Count), Is.All.Zero);
            Assert.That(server.Requests.Select(r => r.ServerUris.Count), Is.All.Zero);
        }

        /// <summary>
        /// A series of calls reads the tables once, also when the calls start together, and
        /// lists no URIs.
        /// </summary>
        [Test]
        public async Task ASeriesOfCallsReadsTheVersionOnceAsync()
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            using SessionlessClient client = CreateClient(server, useVersion: true);

            await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => ReadAsync(client, ObjectIds.Server)))
                .ConfigureAwait(false);

            SessionlessInvokeRequest[] requests = [.. server.Requests];
            Assert.That(requests, Has.Length.EqualTo(6));
            ReadRequest read = (ReadRequest)requests[0].Request!;
            Assert.Multiple(() =>
            {
                Assert.That(requests[0].UrisVersion, Is.Zero);
                Assert.That(
                    read.NodesToRead.ToArray()!.Select(node => node.NodeId),
                    Is.EqualTo(new[]
                    {
                        VariableIds.Server_UrisVersion,
                        VariableIds.Server_NamespaceArray,
                        VariableIds.Server_ServerArray
                    }));
                Assert.That(requests.Skip(1).Select(r => r.UrisVersion), Is.All.EqualTo(server.Version));
                Assert.That(requests.Skip(1).Select(r => r.NamespaceUris.Count), Is.All.Zero);
                Assert.That(requests.Skip(1).Select(r => r.ServerUris.Count), Is.All.Zero);
            });
        }

        /// <summary>
        /// The version is read before the tables. If a table changes in between, the version is
        /// older than the tables, so the server refuses it. It never runs a request with an index
        /// of another table.
        /// </summary>
        [Test]
        public async Task ATableThatChangesWhileItIsReadIsNotUsedAsync()
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            using SessionlessClient client = CreateClient(server, useVersion: true);
            ushort a = client.NamespaceUris.GetIndexOrAppend(UriA);
            var written = new List<NodeId>();
            server.Handler = request =>
            {
                written.Add(((WriteRequest)request).NodesToWrite[0].NodeId);
                return new WriteResponse { Results = [StatusCodes.Good] };
            };
            server.AfterVersionRead = () =>
            {
                server.AfterVersionRead = null;
                server.InsertNamespace("urn:sessionless:meanwhile");
            };

            ServiceResultException exception = (await Assert.ThrowsAsync<ServiceResultException>(WriteAsync)
                .ConfigureAwait(false))!;
            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument));
            Assert.That(written, Is.Empty);

            await WriteAsync().ConfigureAwait(false);
            Assert.That(written, Is.EqualTo(new[] { new NodeId("x", server.NamespaceIndex(UriA)) }));
            Assert.That(server.Requests[^1].UrisVersion, Is.EqualTo(server.Version));

            Task WriteAsync()
            {
                return client.WriteAsync(
                    null,
                    [new WriteValue { NodeId = new NodeId("x", a), AttributeId = Attributes.Value }],
                    CancellationToken.None).AsTask();
            }
        }

#if NET
        /// <summary>
        /// The tables can be long. A call with a version does not copy or search them, neither for
        /// the request nor for the response, as long as they do not change.
        /// </summary>
        [Test]
        public async Task ACallWithAVersionDoesNotGoThroughTheTablesAsync()
        {
            const int count = 20_000;
            const int calls = 10;
            var server = new FakeServer(m_encoding, m_telemetry) { IsSynchronous = true };
            server.ServerContext.NamespaceUris.Update(
                [Ua.Namespaces.OpcUa, .. Enumerable.Range(1, count).Select(ii => "urn:sessionless:long:" + ii)]);
            using SessionlessClient client = CreateClient(server, useVersion: true);
            var node = new NodeId("node", count);
            server.Handler = _ => FakeServer.Response(new Variant(node));
            for (int ii = 0; ii < calls; ii++)
            {
                await ReadAsync(client, node).ConfigureAwait(false);
            }

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int ii = 0; ii < calls; ii++)
            {
                Task<ReadResponse> call = ReadAsync(client, node);
                Assert.That(call.IsCompletedSuccessfully, Is.True, "the call used another thread");
            }
            long allocated = (GC.GetAllocatedBytesForCurrentThread() - before) / calls;
            TestContext.Out.WriteLine("{0} bytes for a call", allocated);

            // one mapping alone needs so much
            Assert.That(allocated, Is.LessThan(count * sizeof(ushort)));
        }
#endif

        /// <summary>
        /// The caller can append a URI after the first call that the server has as well. The next
        /// call sends the index of the server for it, although the tables are not read again.
        /// </summary>
        [Test]
        public async Task AnIndexTheCallerAppendsLaterIsSentWithTheVersionAsync()
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            using SessionlessClient client = CreateClient(server, useVersion: true);
            await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);
            server.Requests.Clear();
            // the only URI of the server that no response lists
            uint own = client.ServerUris.GetIndexOrAppend(ServerUri);
            Assert.That(own, Is.EqualTo(server.ServerContext.ServerUris.Count));
            var node = new NodeId("node", 0);

            Variant[] received = await WriteAsync(
                client,
                server,
                [new Variant(new ExpandedNodeId(node, null, own))]).ConfigureAwait(false);

            Assert.That(server.Requests.Select(r => r.UrisVersion), Is.EqualTo(new[] { server.Version }));
            Assert.That(
                received[0].TryGetValue(out ExpandedNodeId local) ? local : default,
                Is.EqualTo(new ExpandedNodeId(node)));
        }

        /// <summary>
        /// The caller can replace the namespaces of the client. A response has the new indexes then,
        /// although the tables of the server are not read again.
        /// </summary>
        [Test]
        public async Task AResponseHasTheIndexesOfReplacedNamespacesAsync()
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            using SessionlessClient client = CreateClient(server, useVersion: true);
            server.Handler = _ => FakeServer.Response(new Variant(new NodeId("node", server.NamespaceIndex(UriA))));
            ReadResponse response = await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);
            int before = client.NamespaceUris.GetIndex(UriA);
            Assert.That(response.Results[0].WrappedValue, Is.EqualTo(new Variant(new NodeId("node", (ushort)before))));
            server.Requests.Clear();

            string[] uris = client.NamespaceUris.ToArray();
            client.NamespaceUris.Update([uris[0], "urn:sessionless:inserted", .. uris.Skip(1)]);
            response = await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);

            Assert.That(server.Requests.Select(r => r.UrisVersion), Is.EqualTo(new[] { server.Version }));
            Assert.That(client.NamespaceUris.GetIndex(UriA), Is.EqualTo(before + 1));
            Assert.That(
                response.Results[0].WrappedValue,
                Is.EqualTo(new Variant(new NodeId("node", (ushort)(before + 1)))));
        }

        /// <summary>
        /// When the server refuses the version, the client reads the tables again and repeats the
        /// call once.
        /// </summary>
        [Test]
        public async Task AnOutdatedVersionIsReadAgainAsync()
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            using SessionlessClient client = CreateClient(server, useVersion: true);
            ushort a = client.NamespaceUris.GetIndexOrAppend(UriA);
            await ReadAsync(client, new NodeId("x", a)).ConfigureAwait(false);
            server.Requests.Clear();
            server.InsertNamespace("urn:sessionless:inserted");
            uint outdated = server.Version - 1;

            NodeId? received = null;
            server.Handler = request =>
            {
                received = ((ReadRequest)request).NodesToRead[0].NodeId;
                return FakeServer.Response(new Variant(1));
            };
            await ReadAsync(client, new NodeId("x", a)).ConfigureAwait(false);

            Assert.That(
                server.Requests.Select(r => r.UrisVersion),
                Is.EqualTo(new[] { outdated, 0u, server.Version }));
            Assert.That(received, Is.EqualTo(new NodeId("x", server.NamespaceIndex(UriA))));
        }

        /// <summary>
        /// Bad_InvalidArgument has other reasons than an outdated version. The call is not
        /// repeated when the version is the same.
        /// </summary>
        [Test]
        public async Task ACallIsNotRepeatedWithTheSameVersionAsync()
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            using SessionlessClient client = CreateClient(server, useVersion: true);
            await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);
            int calls = 0;
            server.Handler = _ =>
            {
                calls++;
                return FakeServer.Fault(StatusCodes.BadInvalidArgument);
            };

            await AssertFailsAsync(client, StatusCodes.BadInvalidArgument).ConfigureAwait(false);
            Assert.That(calls, Is.EqualTo(1));
        }

        /// <summary>
        /// The tables change while the server runs a request with the version before. The response
        /// lists the URIs then, because the client does not have those of the new indexes.
        /// </summary>
        [Test]
        public async Task UrisInTheResponseReplaceTheVersionAsync()
        {
            const string added = "urn:sessionless:inserted";
            const string addedServer = "urn:sessionless:insertedserver";
            var server = new FakeServer(m_encoding, m_telemetry);
            using SessionlessClient client = CreateClient(server, useVersion: true);
            ushort a = client.NamespaceUris.GetIndexOrAppend(UriA);
            await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);
            server.Requests.Clear();
            uint before = server.Version;
            int calls = 0;
            server.Handler = _ =>
            {
                calls++;
                server.InsertNamespace(added);
                server.ServerContext.ServerUris.Append(addedServer);
                return new CallResponse
                {
                    Results =
                    [
                        new CallMethodResult
                        {
                            OutputArguments =
                            [
                                new Variant(new NodeId("new", server.NamespaceIndex(added))),
                                new Variant(new NodeId("a", server.NamespaceIndex(UriA))),
                                new Variant(new ExpandedNodeId(
                                    new NodeId("remote", server.NamespaceIndex(UriA)),
                                    null,
                                    server.ServerIndex(addedServer)))
                            ]
                        }
                    ]
                };
            };

            CallResponse response = await client.CallAsync(null, [new CallMethodRequest()], default)
                .ConfigureAwait(false);

            Variant[] values = response.Results[0].OutputArguments.ToArray()!;
            Assert.Multiple(() =>
            {
                Assert.That(calls, Is.EqualTo(1));
                Assert.That(
                    values[0].TryGetValue(out NodeId inserted) ? inserted : default,
                    Is.EqualTo(new NodeId("new", (ushort)client.NamespaceUris.GetIndex(added))));
                Assert.That(
                    values[1].TryGetValue(out NodeId known) ? known : default,
                    Is.EqualTo(new NodeId("a", a)));
                Assert.That(
                    values[2].TryGetValue(out ExpandedNodeId remote) ? remote : default,
                    Is.EqualTo(new ExpandedNodeId(
                        new NodeId("remote", a), null, (uint)client.ServerUris.GetIndex(addedServer))));
            });

            // the next request does not use the version again
            server.Handler = _ => FakeServer.Response(new Variant(1));
            await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);
            Assert.That(
                server.Requests.Select(r => r.UrisVersion),
                Is.EqualTo(new[] { before, 0u, server.Version }));
        }

        /// <summary>
        /// The status does not say that the server refused the version, so a call that can have
        /// side effects is not repeated, even if the version changed. The next call reads it again.
        /// </summary>
        [Test]
        public async Task ACallWithSideEffectsIsNotRepeatedAsync()
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            using SessionlessClient client = CreateClient(server, useVersion: true);
            await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);
            int calls = 0;
            server.Handler = request =>
            {
                calls++;
                server.InsertNamespace("urn:sessionless:inserted:" + request.GetType().Name);
                return FakeServer.Fault(StatusCodes.BadInvalidArgument);
            };
            server.Requests.Clear();
            uint first = server.Version;

            foreach (Func<Task> call in new Func<Task>[]
            {
                async () => await client.CallAsync(null, [new CallMethodRequest()], default).ConfigureAwait(false),
                async () => await client.WriteAsync(null, [new WriteValue()], default).ConfigureAwait(false)
            })
            {
                calls = 0;
                ServiceResultException exception =
                    (await Assert.ThrowsAsync<ServiceResultException>(call).ConfigureAwait(false))!;
                Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument));
                Assert.That(calls, Is.EqualTo(1));
            }

            server.Handler = _ => FakeServer.Response(new Variant(1));
            await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);
            Assert.That(
                server.Requests.Select(r => r.UrisVersion),
                Is.EqualTo(new[] { first, 0u, first + 1, 0u, first + 2 }));
        }

        /// <summary>
        /// A repeated call that is refused again is not repeated a second time.
        /// </summary>
        [Test]
        public async Task ACallIsRepeatedOnlyOnceAsync()
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            using SessionlessClient client = CreateClient(server, useVersion: true);
            await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);
            int calls = 0;
            server.Handler = _ =>
            {
                calls++;
                server.InsertNamespace("urn:sessionless:inserted:" + calls);
                return FakeServer.Fault(StatusCodes.BadInvalidArgument);
            };

            await AssertFailsAsync(client, StatusCodes.BadInvalidArgument).ConfigureAwait(false);
            Assert.That(calls, Is.EqualTo(2));

            // the next call does not use the version that was refused either
            server.Requests.Clear();
            server.Handler = _ => FakeServer.Response(new Variant(1));
            await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);
            Assert.That(server.Requests.Select(r => r.UrisVersion), Is.EqualTo(new[] { 0u, server.Version }));
        }

        /// <summary>
        /// The response lists the URIs of both tables or of none. So an empty list next to another
        /// one is a table that has only index 0 now, and not the one the client has read.
        /// </summary>
        [Test]
        public async Task AnEmptyListInTheResponseReplacesTheTableAsync()
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            using SessionlessClient client = CreateClient(server, useVersion: true);
            await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);
            uint remote = server.ServerIndex(RemoteUri);
            Assert.That(client.ServerUris.GetIndex(RemoteUri), Is.EqualTo(remote));
            server.Handler = _ =>
            {
                server.InsertNamespace("urn:sessionless:inserted");
                server.ServerContext.ServerUris.Update([ServerUri]);
                return FakeServer.Response(new Variant(new ExpandedNodeId(new NodeId("x", 0), null, remote)));
            };

            ReadResponse response = await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);

            Assert.That(response.Results[0].WrappedValue.TryGetValue(out ExpandedNodeId nodeId), Is.True);
            Assert.That(nodeId.ServerIndex, Is.EqualTo((uint)ushort.MaxValue));
        }

        /// <summary>
        /// A server without a version gets the lists.
        /// </summary>
        [Test]
        public async Task AServerWithoutVersionGetsTheUrisAsync()
        {
            var server = new FakeServer(m_encoding, m_telemetry) { HasVersion = false };
            using SessionlessClient client = CreateClient(server, useVersion: true);
            client.NamespaceUris.GetIndexOrAppend(UriA);

            await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);
            await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);

            Assert.That(server.Requests, Has.Count.EqualTo(3));
            Assert.That(server.Requests.Select(r => r.UrisVersion), Is.All.Zero);
            Assert.That(server.Requests.Skip(1).Select(r => r.NamespaceUris.Count), Is.All.GreaterThan(0));
        }

        /// <summary>
        /// The call fails like the read of the tables does.
        /// </summary>
        [Test]
        public async Task AFailedReadOfTheVersionFailsTheCallAsync()
        {
            var server = new FakeServer(m_encoding, m_telemetry)
            {
                Refuse = _ => StatusCodes.BadIdentityTokenRejected
            };
            using SessionlessClient client = CreateClient(server, useVersion: true);

            await AssertFailsAsync(client, StatusCodes.BadIdentityTokenRejected).ConfigureAwait(false);
            Assert.That(server.Requests, Has.Count.EqualTo(1));

            // and is made again for the next call
            server.Refuse = null;
            await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);
            Assert.That(server.Requests, Has.Count.EqualTo(3));
        }

        /// <summary>
        /// A server whose limits do not allow to read the tables gets the lists, whether it answers
        /// with a fault or the channel fails the request, as it does if the server aborts a response
        /// that is too long. The channel can also close its connection then and name the reason in
        /// the inner result. The client does not try again, also not on another connection.
        /// </summary>
        [Test]
        public async Task AServerThatCannotReadTheTablesGetsTheUrisAsync(
            [Values(
                nameof(StatusCodes.BadTooManyOperations),
                nameof(StatusCodes.BadResponseTooLarge),
                nameof(StatusCodes.BadEncodingLimitsExceeded))] string limit,
            [Values] RefusalKind kind)
        {
            StatusCode refused = limit switch
            {
                nameof(StatusCodes.BadTooManyOperations) => StatusCodes.BadTooManyOperations,
                nameof(StatusCodes.BadResponseTooLarge) => StatusCodes.BadResponseTooLarge,
                _ => StatusCodes.BadEncodingLimitsExceeded
            };
            var server = new FakeServer(m_encoding, m_telemetry)
            {
                Refuse = envelope => envelope.Request is ReadRequest { NodesToRead.Count: > 1 }
                    ? refused
                    : StatusCodes.Good,
                Refusals = kind
            };
            Mock<IManagedTransportChannel> channel = CreateManagedChannel(server);
            using var client = new SessionlessClient(channel.Object, m_telemetry, s_versionMode);
            ushort a = client.NamespaceUris.GetIndexOrAppend(UriA);

            await ReadAsync(client, new NodeId("node", a)).ConfigureAwait(false);
            RaiseStateChanged(channel, ChannelState.Ready, ChannelState.TransportReconnecting);
            await ReadAsync(client, new NodeId("node", a)).ConfigureAwait(false);

            Assert.That(server.Requests, Has.Count.EqualTo(3));
            Assert.That(server.Requests.Select(r => r.UrisVersion), Is.All.Zero);
            Assert.That(server.Requests.Skip(1).Select(r => r.NamespaceUris[a - 1]), Is.All.EqualTo(UriA));
            Assert.That(
                server.Requests.Skip(1).Select(r => ((ReadRequest)r.Request!).NodesToRead[0].NodeId),
                Is.All.EqualTo(new NodeId("node", server.NamespaceIndex(UriA))));
        }

        /// <summary>
        /// Dispose does not wait until the channel has told the server that it closes: that could
        /// block the thread of a user interface. CloseAsync does wait.
        /// </summary>
        [Test]
        public async Task OnlyCloseWaitsForTheChannelAsync([Values] bool isDisposed)
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Mock<IManagedTransportChannel> channel = CreateManagedChannel(server);
            channel
                .Setup(c => c.CloseAsync(It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask(closed.Task));
            using var client = new SessionlessClient(channel.Object, m_telemetry);
            try
            {
                if (isDisposed)
                {
                    Task dispose = Task.Run(client.Dispose);
                    Task first = await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromSeconds(5)))
                        .ConfigureAwait(false);
                    Assert.That(first, Is.SameAs(dispose), "Dispose waits for the server");
                    await dispose.ConfigureAwait(false);
                    Assert.That(client.Disposed, Is.True);
                }
                else
                {
                    Task<StatusCode> close = client.CloseAsync();
                    Assert.That(close.IsCompleted, Is.False);
                    channel.Verify(c => c.Dispose(), Times.Never);
                    closed.TrySetResult(true);
                    Assert.That(await close.ConfigureAwait(false), Is.EqualTo((StatusCode)StatusCodes.Good));
                }
            }
            finally
            {
                closed.TrySetResult(true);
            }
            client.Dispose();

            channel.Verify(
                c => c.CloseAsync(It.IsAny<CancellationToken>()),
                isDisposed ? Times.Never() : Times.Once());
            channel.Verify(c => c.Dispose(), Times.Once);
        }

        /// <summary>
        /// A channel that is no lease of a channel manager can hold its lock while it connects or
        /// closes. Dispose ends a reconnect, and the channel is released when it does not wait for
        /// the server any more.
        /// </summary>
        [Test]
        public async Task DisposeDoesNotWaitForAChannelInUseAsync([Values] bool isClosing, [Values] bool isCancelable)
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            var answered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task inUse = Task.CompletedTask;
            async Task UseAsync(CancellationToken ct)
            {
                Task canceled = Task.Delay(Timeout.Infinite, isCancelable ? ct : CancellationToken.None);
                await (await Task.WhenAny(answered.Task, canceled).ConfigureAwait(false)).ConfigureAwait(false);
            }
            var channel = new Mock<ITransportChannel>();
            channel.SetupGet(c => c.MessageContext).Returns(server.ClientContext);
            channel.SetupGet(c => c.EndpointDescription).Returns(server.Channel.EndpointDescription);
            channel
                .Setup(c => c.ReconnectAsync(It.IsAny<ITransportWaitingConnection?>(), It.IsAny<CancellationToken>()))
                .Returns((ITransportWaitingConnection? _, CancellationToken ct) => new ValueTask(inUse = UseAsync(ct)));
            channel
                .Setup(c => c.CloseAsync(It.IsAny<CancellationToken>()))
                .Returns((CancellationToken ct) => new ValueTask(inUse = UseAsync(ct)));
            channel.Setup(c => c.Dispose()).Callback(() => ((IAsyncResult)inUse).AsyncWaitHandle.WaitOne());
            using var client = new SessionlessClient(channel.Object, m_telemetry);
            ITransportChannel used = client.TransportChannel;
            Task use = isClosing ? used.CloseAsync().AsTask() : used.ReconnectAsync().AsTask();
            try
            {
                Assert.That(use.IsCompleted, Is.False);

                Task dispose = Task.Run(client.Dispose);
                Task first = await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false);

                Assert.That(first, Is.SameAs(dispose), "Dispose waits for the server");
                await dispose.ConfigureAwait(false);
                if (isClosing || !isCancelable)
                {
                    Assert.That(use.IsCompleted, Is.False);
                    channel.Verify(c => c.Dispose(), Times.Never);
                }
                else
                {
                    ServiceResultException exception = (await Assert.ThrowsAsync<ServiceResultException>(
                        () => use).ConfigureAwait(false))!;
                    Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadSecureChannelClosed));
                }
            }
            finally
            {
                answered.TrySetResult(true);
            }
            await Task.WhenAny(use).ConfigureAwait(false);

            channel.Verify(c => c.Dispose(), Times.Once);
            await Assert.ThatAsync(
                () => used.ReconnectAsync().AsTask(),
                Throws.InstanceOf<ObjectDisposedException>()).ConfigureAwait(false);
            channel.Verify(c => c.Dispose(), Times.Once);
        }

        /// <summary>
        /// Disposing the client ends the read of the tables and the calls that wait for it, also
        /// if the channel does not.
        /// </summary>
        [Test]
        public async Task DisposeEndsTheReadOfTheTablesAsync()
        {
            var reading = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var server = new FakeServer(m_encoding, m_telemetry)
            {
                Hold = async ct =>
                {
                    reading.TrySetResult(true);
                    await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                }
            };
            SessionlessClient client = CreateClient(server, useVersion: true);
            Task<ReadResponse>[] calls;
            using (client)
            {
                calls = [.. Enumerable.Range(0, 3).Select(_ => ReadAsync(client, ObjectIds.Server))];
                await reading.Task.ConfigureAwait(false);
                Assert.That(calls.Select(c => c.IsCompleted), Is.All.False);
            }

            foreach (Task<ReadResponse> call in calls)
            {
                await AssertFailsAsync(call, StatusCodes.BadSecureChannelClosed).ConfigureAwait(false);
            }
            Assert.That(server.Requests, Is.Empty);

            // later calls fail like those of every disposed client, and a second Dispose does nothing
            await Assert.ThatAsync(
                () => ReadAsync(client, ObjectIds.Server),
                Throws.InstanceOf<ObjectDisposedException>()).ConfigureAwait(false);
            Assert.That(client.Dispose, Throws.Nothing);
        }

        /// <summary>
        /// The channel can end the read as well when it is disposed. The calls that wait then do
        /// not start another one.
        /// </summary>
        [Test]
        public async Task AReadOfTheTablesThatFailsAfterDisposeKeepsItsErrorAsync()
        {
            var reading = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var disposed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int reads = 0;
            var server = new FakeServer(m_encoding, m_telemetry)
            {
                Hold = async _ =>
                {
                    Interlocked.Increment(ref reads);
                    reading.TrySetResult(true);
                    await disposed.Task.ConfigureAwait(false);
                    throw new ServiceResultException(StatusCodes.BadConnectionClosed);
                }
            };
            Task<ReadResponse> first;
            Task<ReadResponse> second;
            using (SessionlessClient client = CreateClient(server, useVersion: true))
            {
                first = ReadAsync(client, ObjectIds.Server);
                await reading.Task.ConfigureAwait(false);
                second = ReadAsync(client, ObjectIds.Server);
            }

            await AssertFailsAsync(second, StatusCodes.BadSecureChannelClosed).ConfigureAwait(false);
            disposed.SetResult(true);
            await AssertFailsAsync(first, StatusCodes.BadConnectionClosed).ConfigureAwait(false);
            Assert.That(reads, Is.EqualTo(1));
        }

        /// <summary>
        /// A call that is canceled while it waits for the tables does not affect the others.
        /// </summary>
        [Test]
        public async Task ACallCanBeCanceledWhileTheTablesAreReadAsync()
        {
            var reading = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var answered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var server = new FakeServer(m_encoding, m_telemetry)
            {
                Hold = _ =>
                {
                    reading.TrySetResult(true);
                    return answered.Task;
                }
            };
            using SessionlessClient client = CreateClient(server, useVersion: true);
            Task<ReadResponse> first = ReadAsync(client, ObjectIds.Server);
            await reading.Task.ConfigureAwait(false);
            using var cts = new CancellationTokenSource();
            Task<ReadResponse> second = client.ReadAsync(
                null,
                0,
                TimestampsToReturn.Neither,
                [new ReadValueId { NodeId = ObjectIds.Server, AttributeId = Attributes.Value }],
                cts.Token).AsTask();

            cts.Cancel();
            await Assert.ThatAsync(() => second, Throws.InstanceOf<OperationCanceledException>())
                .ConfigureAwait(false);
            answered.SetResult(true);

            Assert.That((await first.ConfigureAwait(false)).Results.Count, Is.EqualTo(1));
        }

        /// <summary>
        /// After a reconnect the client reads the version again.
        /// </summary>
        [Test]
        public async Task AReconnectDropsTheVersionAsync()
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            using SessionlessClient client = CreateClient(server, useVersion: true);
            await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);
            server.Requests.Clear();

            await client.TransportChannel.ReconnectAsync().ConfigureAwait(false);
            await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);

            Assert.That(server.Requests.Select(r => r.UrisVersion), Is.EqualTo(new[] { 0u, server.Version }));
        }

        /// <summary>
        /// Tables that were read before the connection was lost are not used after it, also when
        /// the response arrives later: a server that started again can have the same version for
        /// other tables.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task TablesOfAnEarlierConnectionAreNotUsedAsync(bool explicitReconnect)
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            Mock<IManagedTransportChannel> channel = CreateManagedChannel(server);
            SessionlessClient? reconnecting = null;
            int reads = 0;
            channel
                .Setup(c => c.SendRequestAsync(It.IsAny<IServiceRequest>(), It.IsAny<CancellationToken>()))
                .Returns(async (IServiceRequest request, CancellationToken ct) =>
                {
                    IServiceResponse response = await server.Channel.SendRequestAsync(request, ct)
                        .ConfigureAwait(false);
                    if (((SessionlessInvokeRequest)request).UrisVersion == 0 && reads++ == 0)
                    {
                        server.Restart();
                        if (explicitReconnect)
                        {
                            await reconnecting!.TransportChannel.ReconnectAsync(null, ct).ConfigureAwait(false);
                        }
                        else
                        {
                            RaiseStateChanged(channel, ChannelState.Ready, ChannelState.TransportReconnecting);
                            RaiseStateChanged(channel, ChannelState.TransportReconnecting, ChannelState.Ready);
                        }
                    }
                    return response;
                });
            using var client = new SessionlessClient(channel.Object, m_telemetry, s_versionMode);
            reconnecting = client;
            ushort a = client.NamespaceUris.GetIndexOrAppend(UriA);
            NodeId received = default;
            server.Handler = request =>
            {
                received = ((ReadRequest)request).NodesToRead[0].NodeId;
                return FakeServer.Response(new Variant(1));
            };

            await ReadAsync(client, new NodeId("x", a)).ConfigureAwait(false);

            Assert.That(received, Is.EqualTo(new NodeId("x", server.NamespaceIndex(UriA))));
            Assert.That(
                server.Requests.Select(r => r.UrisVersion),
                Is.EqualTo(new[] { 0u, 0u, server.Version }));
        }

        /// <summary>
        /// While a channel reconnects, the server can still answer over the old connection. The
        /// tables in that answer are not used later.
        /// </summary>
        [Test]
        public async Task TablesReadDuringAReconnectAreNotUsedAsync()
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            Mock<IManagedTransportChannel> channel = CreateManagedChannel(server);
            var reconnected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            channel.Setup(c => c.ReconnectAsync(It.IsAny<ITransportWaitingConnection>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask(reconnected.Task));
            using var client = new SessionlessClient(channel.Object, m_telemetry, s_versionMode);
            ushort a = client.NamespaceUris.GetIndexOrAppend(UriA);
            var received = new List<NodeId>();
            server.Handler = request =>
            {
                received.Add(((ReadRequest)request).NodesToRead[0].NodeId);
                return FakeServer.Response(new Variant(1));
            };

            Task reconnect = client.TransportChannel.ReconnectAsync().AsTask();
            await ReadAsync(client, new NodeId("x", a)).ConfigureAwait(false);
            Assert.That(server.Requests[^1].UrisVersion, Is.Zero, "the URIs are listed meanwhile");
            Assert.That(received[0], Is.EqualTo(new NodeId("x", server.NamespaceIndex(UriA))));

            server.Restart();
            reconnected.SetResult(true);
            await reconnect.ConfigureAwait(false);
            server.Requests.Clear();
            await ReadAsync(client, new NodeId("x", a)).ConfigureAwait(false);

            Assert.That(received[1], Is.EqualTo(new NodeId("x", server.NamespaceIndex(UriA))));
            Assert.That(server.Requests.Select(r => r.UrisVersion), Is.EqualTo(new[] { 0u, server.Version }));
        }

        /// <summary>
        /// A call that waited for the connection is prepared again for the new one. It was not
        /// sent before, so that is right for a Call as well.
        /// </summary>
        [Test]
        public async Task ACallThatWaitedForTheConnectionIsPreparedAgainAsync()
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            Mock<IManagedTransportChannel> channel = CreateManagedChannel(server);
            bool lost = false;
            channel
                .Setup(c => c.SendRequestAsync(It.IsAny<IServiceRequest>(), It.IsAny<CancellationToken>()))
                .Returns((IServiceRequest request, CancellationToken ct) =>
                {
                    if (lost)
                    {
                        lost = false;
                        server.Restart();
                        RaiseStateChanged(channel, ChannelState.Ready, ChannelState.TransportReconnecting);
                    }
                    return server.Channel.SendRequestAsync(request, ct);
                });
            using var client = new SessionlessClient(channel.Object, m_telemetry, s_versionMode);
            ushort a = client.NamespaceUris.GetIndexOrAppend(UriA);
            await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);
            server.Requests.Clear();
            var received = new List<NodeId>();
            server.Handler = request =>
            {
                received.Add(((CallRequest)request).MethodsToCall[0].ObjectId);
                return new CallResponse { Results = [new CallMethodResult()] };
            };

            lost = true;
            await client.CallAsync(null, [new CallMethodRequest { ObjectId = new NodeId("x", a) }], default)
                .ConfigureAwait(false);

            Assert.That(received, Is.EqualTo(new[] { new NodeId("x", server.NamespaceIndex(UriA)) }));
            Assert.That(server.Requests.Select(r => r.UrisVersion), Is.EqualTo(new[] { 0u, server.Version }));
        }

        /// <summary>
        /// The URIs are listed when the connection is lost each time the tables were read.
        /// </summary>
        [Test]
        public async Task TheUrisAreListedWhenTheConnectionIsLostAgainAndAgainAsync()
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            Mock<IManagedTransportChannel> channel = CreateManagedChannel(server);
            channel
                .Setup(c => c.SendRequestAsync(It.IsAny<IServiceRequest>(), It.IsAny<CancellationToken>()))
                .Returns((IServiceRequest request, CancellationToken ct) =>
                {
                    RaiseStateChanged(channel, ChannelState.Ready, ChannelState.TransportReconnecting);
                    return server.Channel.SendRequestAsync(request, ct);
                });
            using var client = new SessionlessClient(channel.Object, m_telemetry, s_versionMode);
            client.NamespaceUris.GetIndexOrAppend(UriA);

            await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);

            // three attempts to read the tables, then the call
            Assert.That(server.Requests, Has.Count.EqualTo(4));
            Assert.That(server.Requests.Select(r => r.UrisVersion), Is.All.Zero);
            Assert.That(server.Requests[^1].NamespaceUris.Count, Is.GreaterThan(0));
        }

        /// <summary>
        /// Not every channel reports that it lost its connection, but its requests fail then.
        /// </summary>
        [Test]
        public async Task AFailedRequestDropsTheVersionAsync()
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            using SessionlessClient client = CreateClient(server, useVersion: true);
            await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);
            server.Handler = _ => throw new ServiceResultException(StatusCodes.BadConnectionClosed);
            await AssertFailsAsync(client, StatusCodes.BadConnectionClosed).ConfigureAwait(false);
            server.Handler = _ => FakeServer.Response(new Variant(1));
            server.Requests.Clear();

            await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);

            Assert.That(server.Requests.Select(r => r.UrisVersion), Is.EqualTo(new[] { 0u, server.Version }));
        }

        /// <summary>
        /// A caller that cancels a request says nothing about the connection.
        /// </summary>
        [Test]
        public async Task ACanceledRequestKeepsTheVersionAsync()
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            using SessionlessClient client = CreateClient(server, useVersion: true);
            await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);
            using var cts = new CancellationTokenSource();
            server.Hold = async ct =>
            {
                cts.Cancel();
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            };
            await Assert.ThatAsync(
                () => client.WriteAsync(null, [new WriteValue()], cts.Token).AsTask(),
                Throws.InstanceOf<OperationCanceledException>()).ConfigureAwait(false);
            server.Hold = null;
            server.Requests.Clear();

            await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);

            Assert.That(server.Requests.Select(r => r.UrisVersion), Is.EqualTo(new[] { server.Version }));
        }

        /// <summary>
        /// A managed channel reconnects on its own. The client then reads the version again.
        /// </summary>
        [Test]
        public async Task AReconnectOfAManagedChannelDropsTheVersionAsync()
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            Mock<IManagedTransportChannel> channel = CreateManagedChannel(server);
            using (var client = new SessionlessClient(channel.Object, m_telemetry, s_versionMode))
            {
                await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);

                // the second is a lease that is moved to another channel
                foreach ((ChannelState previous, ChannelState next) in new[]
                {
                    (ChannelState.Ready, ChannelState.TransportReconnecting),
                    (ChannelState.Disconnected, ChannelState.Ready)
                })
                {
                    server.Requests.Clear();
                    RaiseStateChanged(channel, previous, next);
                    await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);
                    await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);
                    Assert.That(
                        server.Requests.Select(r => r.UrisVersion),
                        Is.EqualTo(new[] { 0u, server.Version, server.Version }));
                }
            }

            channel.VerifyRemove(
                c => c.StateChanged -= It.IsAny<Action<IManagedTransportChannel, ChannelStateChange>>(),
                Times.Once);
        }

        /// <summary>
        /// The locales are sent with every request.
        /// </summary>
        [Test]
        public async Task TheLocalesAreSentAsync()
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            using var client = new SessionlessClient(
                server.Channel,
                m_telemetry,
                new SessionlessInvokeOptions { LocaleIds = s_locales });

            await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);

            Assert.That(server.Requests.Single().LocaleIds.ToArray(), Is.EqualTo(s_locales));
        }

        /// <summary>
        /// The access token is in the header of every request, also of the read of the version.
        /// </summary>
        [TestCase("opc.tcp://localhost:4840", MessageSecurityMode.SignAndEncrypt, null)]
        [TestCase("opc.https://localhost:4840", MessageSecurityMode.None, null)]
        [TestCase("https://localhost:4840", MessageSecurityMode.None, null)]
        [TestCase("opc.wss://localhost:4840", MessageSecurityMode.None, null)]
        [TestCase("wss://localhost:4840", MessageSecurityMode.None, null)]
        [TestCase("opc.tcp://localhost:4840", MessageSecurityMode.SignAndEncrypt, Profiles.UaTcpTransport)]
        [TestCase("https://localhost:4840", MessageSecurityMode.None, Profiles.HttpsBinaryTransport)]
        [TestCase("https://localhost:4840", MessageSecurityMode.None, Profiles.HttpsJsonTransport)]
        [TestCase("opc.wss://localhost:4840", MessageSecurityMode.None, Profiles.UaWssTransport)]
        [TestCase("opc.wss://localhost:4840", MessageSecurityMode.None, Profiles.UaWssJsonTransport)]
        [TestCase("ws://localhost:4840", MessageSecurityMode.SignAndEncrypt, Profiles.UaWssTransport)]
        public async Task TheAccessTokenIsSentOverAnEncryptedChannelAsync(
            string url,
            MessageSecurityMode mode,
            string? profile)
        {
            var server = new FakeServer(m_encoding, m_telemetry, url, mode, profile: profile);
            using SessionlessClient client = CreateClient(server, useVersion: true);
            Assert.That(client.AccessToken, Is.Null);

            client.AccessToken = "token";
            await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);

            Assert.That(client.AccessToken, Is.EqualTo("token"));
            Assert.That(server.Requests, Has.Count.EqualTo(2));
            Assert.That(
                server.Requests.Select(r => r.RequestHeader.AuthenticationToken),
                Is.All.EqualTo(new NodeId("token", 0)));

            client.AccessToken = null;
            await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);
            Assert.That(server.Requests[^1].RequestHeader.AuthenticationToken.IsNull, Is.True);
        }

        /// <summary>
        /// A header the caller uses again, or for another client, does not have the access token of
        /// the client. One the caller has put there is kept.
        /// </summary>
        [Test]
        public async Task TheHeaderOfTheCallerIsLeftAloneAsync([Values] bool useVersion)
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            using SessionlessClient client = CreateClient(server, useVersion);
            var otherServer = new FakeServer(m_encoding, m_telemetry);
            using SessionlessClient otherClient = CreateClient(otherServer, useVersion);
            var header = new RequestHeader { AuditEntryId = "audit" };
            var expected = (RequestHeader)header.Clone();

            foreach (string? token in new[] { "first", "second", null })
            {
                client.AccessToken = token;
                server.Requests.Clear();
                await ReadAsync(client, ObjectIds.Server, header: header).ConfigureAwait(false);

                Assert.That(header.IsEqual(expected), Is.True, "the header of the caller has changed");
                Assert.That(
                    server.Requests.Select(r => r.RequestHeader.AuthenticationToken),
                    Is.All.EqualTo(token == null ? NodeId.Null : new NodeId(token, 0)));
                Assert.That(server.Requests[^1].RequestHeader.AuditEntryId, Is.EqualTo("audit"));

                await ReadAsync(otherClient, ObjectIds.Server, header: header).ConfigureAwait(false);
                Assert.That(
                    otherServer.Requests.Select(r => r.RequestHeader.AuthenticationToken.IsNull),
                    Is.All.True,
                    "another server gets the token");
            }

            client.AccessToken = "token";
            header.AuthenticationToken = new NodeId("own", 0);
            await ReadAsync(client, ObjectIds.Server, header: header).ConfigureAwait(false);
            Assert.That(
                server.Requests[^1].RequestHeader.AuthenticationToken,
                Is.EqualTo(header.AuthenticationToken));
        }

        /// <summary>
        /// A client that is disposed or closed does not keep the access token.
        /// </summary>
        [Test]
        public async Task AClosedClientHasNoAccessTokenAsync([Values] bool isDisposed)
        {
            using SessionlessClient client = CreateClient(new FakeServer(m_encoding, m_telemetry), useVersion: false);
            client.AccessToken = "token";

            if (isDisposed)
            {
                client.Dispose();
            }
            else
            {
                await client.CloseAsync().ConfigureAwait(false);
            }

            Assert.That(client.AccessToken, Is.Null);
        }

        /// <summary>
        /// The access token never leaves the client over a channel others can read. The profile
        /// selects the transport, so an https URL does not make UA TCP use TLS, and only a secure
        /// conversation has the SecurityMode of the endpoint.
        /// </summary>
        [TestCase("opc.tcp://localhost:4840", MessageSecurityMode.Sign, SecurityPolicies.Basic256Sha256, null)]
        [TestCase("opc.tcp://localhost:4840", MessageSecurityMode.None, SecurityPolicies.None, null)]
        [TestCase("opc.tcp://localhost:4840", MessageSecurityMode.SignAndEncrypt, SecurityPolicies.None, null)]
        [TestCase("http://localhost:4840", MessageSecurityMode.None, SecurityPolicies.None, null)]
        [TestCase(
            "http://localhost:4840",
            MessageSecurityMode.SignAndEncrypt,
            SecurityPolicies.Basic256Sha256,
            null)]
        [TestCase(
            "https://localhost:4840",
            MessageSecurityMode.None,
            SecurityPolicies.None,
            Profiles.UaTcpTransport)]
        [TestCase(
            "opc.wss://localhost:4840",
            MessageSecurityMode.Sign,
            SecurityPolicies.Basic256Sha256,
            Profiles.UaTcpTransport)]
        [TestCase(
            "ws://localhost:4840",
            MessageSecurityMode.None,
            SecurityPolicies.None,
            Profiles.UaWssTransport)]
        [TestCase(
            "ws://localhost:4840",
            MessageSecurityMode.SignAndEncrypt,
            SecurityPolicies.Basic256Sha256,
            Profiles.UaWssJsonTransport)]
        [TestCase(
            "http://localhost:4840",
            MessageSecurityMode.SignAndEncrypt,
            SecurityPolicies.Basic256Sha256,
            Profiles.HttpsBinaryTransport)]
        [TestCase("ws://localhost:4840", MessageSecurityMode.SignAndEncrypt, SecurityPolicies.Basic256Sha256, null)]
        [TestCase(
            "opc.http://localhost:4840",
            MessageSecurityMode.SignAndEncrypt,
            SecurityPolicies.Basic256Sha256,
            null)]
        [TestCase("https+plain://localhost:4840", MessageSecurityMode.None, SecurityPolicies.None, null)]
        [TestCase(
            "opc.https+plain://localhost:4840",
            MessageSecurityMode.SignAndEncrypt,
            SecurityPolicies.Basic256Sha256,
            null)]
        [TestCase("opc.wss+plain://localhost:4840", MessageSecurityMode.None, SecurityPolicies.None, null)]
        [TestCase(
            "https+plain://localhost:4840",
            MessageSecurityMode.None,
            SecurityPolicies.None,
            Profiles.HttpsBinaryTransport)]
        [TestCase("localhost", MessageSecurityMode.SignAndEncrypt, SecurityPolicies.Basic256Sha256, null)]
        public async Task TheAccessTokenIsNotSentWithoutEncryptionAsync(
            string url,
            MessageSecurityMode mode,
            string policy,
            string? profile)
        {
            var server = new FakeServer(m_encoding, m_telemetry, url, mode, policy, profile);
            using SessionlessClient client = CreateClient(server, useVersion: false);
            client.AccessToken = "token";

            await AssertFailsAsync(client, StatusCodes.BadSecurityModeInsufficient).ConfigureAwait(false);
            Assert.That(server.Requests, Is.Empty);

            // the server decides about a request without a token
            client.AccessToken = null;
            await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);
            Assert.That(server.Requests, Has.Count.EqualTo(1));
        }

        /// <summary>
        /// Services that need a Session are not sent.
        /// </summary>
        [Test]
        public async Task ServicesThatNeedASessionAreNotSentAsync()
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            using SessionlessClient client = CreateClient(server, useVersion: false);

            ServiceResultException exception = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await client.CreateSubscriptionAsync(null, 1000, 10, 10, 0, true, 0, default)
                    .ConfigureAwait(false)))!;

            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadServiceUnsupported));
            Assert.That(server.Requests, Is.Empty);
        }

        /// <summary>
        /// A failed Service is answered with a ServiceFault that has no envelope.
        /// </summary>
        [Test]
        public async Task AServiceFaultIsReportedAsync()
        {
            var server = new FakeServer(m_encoding, m_telemetry)
            {
                Handler = _ => FakeServer.Fault(StatusCodes.BadServerTooBusy)
            };
            using SessionlessClient client = CreateClient(server, useVersion: false);

            await AssertFailsAsync(client, StatusCodes.BadServerTooBusy).ConfigureAwait(false);
        }

        /// <summary>
        /// A response that cannot be decoded fails the call it belongs to. Calls at the same time and
        /// later ones succeed, also if it is the response with the tables they need.
        /// </summary>
        [Test]
        public async Task AMalformedResponseFailsOnlyItsCallAsync(
            [Values] bool useVersion,
            [Values(1, 2, 3)] int malformed,
            [Values] bool isTruncated)
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            using SessionlessClient client = CreateClient(server, useVersion);
            int responses = 0;
            server.Handler = _ => FakeServer.Response(new Variant(new NodeId("node", server.NamespaceIndex(UriA))));
            server.Tamper = message => ++responses != malformed
                ? message
                : isTruncated ? message.AsSpan(0, message.Length - 1).ToArray() : [.. message, (byte)'x'];

            Task<ReadResponse>[] calls =
            [
                .. Enumerable.Range(0, 4).Select(_ => ReadAsync(client, ObjectIds.Server))
            ];
            foreach (Task<ReadResponse> call in calls)
            {
                await Task.WhenAny(call, Task.Delay(TimeSpan.FromSeconds(30))).ConfigureAwait(false);
            }

            Assert.That(calls.Count(call => call.IsFaulted), Is.EqualTo(1));
            Assert.That(
                calls.Single(call => call.IsFaulted).Exception!.InnerException,
                Is.TypeOf<ServiceResultException>());
            var expected = new NodeId("node", client.NamespaceUris.GetIndexOrAppend(UriA));
            foreach (Task<ReadResponse> call in calls
                .Where(call => !call.IsFaulted)
                .Append(ReadAsync(client, ObjectIds.Server)))
            {
                ReadResponse response = await call.ConfigureAwait(false);
                Assert.That(response.Results[0].WrappedValue.TryGetValue(out NodeId node), Is.True);
                Assert.That(node, Is.EqualTo(expected));
            }
        }

        /// <summary>
        /// A string that is no valid UTF-16 in the body of a response is reported like every other
        /// response that cannot be decoded.
        /// </summary>
        [Test]
        public async Task AnInvalidStringInAResponseIsADecodingErrorAsync([Values] bool useVersion)
        {
            if (m_encoding != RequestEncoding.Json)
            {
                Assert.Ignore("Only a JSON string has escaped surrogates.");
            }
            var server = new FakeServer(m_encoding, m_telemetry);
            using SessionlessClient client = CreateClient(server, useVersion);
            server.Handler = _ => FakeServer.Response(new Variant("text"));
            server.Tamper = message => Encoding.UTF8.GetBytes(
                Encoding.UTF8.GetString(message).Replace("\"text\"", "\"\\uD800\"", StringComparison.Ordinal));

            await AssertFailsAsync(client, StatusCodes.BadDecodingError).ConfigureAwait(false);

            server.Tamper = null;
            await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);
        }

        /// <summary>
        /// A response that is no fault has an envelope.
        /// </summary>
        [Test]
        public async Task AResponseWithoutEnvelopeIsRefusedAsync()
        {
            var server = new FakeServer(m_encoding, m_telemetry) { OmitEnvelope = true };
            using SessionlessClient client = CreateClient(server, useVersion: false);

            await AssertFailsAsync(client, StatusCodes.BadUnknownResponse).ConfigureAwait(false);
        }

        /// <summary>
        /// The OpenAPI transports have no envelope.
        /// </summary>
        [TestCase(Profiles.HttpsOpenApiTransport)]
        [TestCase(Profiles.WssOpenApiTransport)]
        public void OpenApiTransportsAreRefused(string profile)
        {
            var server = new FakeServer(m_encoding, m_telemetry, "opc.https://localhost:4840");
            server.Channel.EndpointDescription.TransportProfileUri = profile;

            Assert.That(
                () => new SessionlessClient(server.Channel, m_telemetry),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode))
                    .EqualTo(StatusCodes.BadNotSupported));
        }

        /// <summary>
        /// The channel passes everything else on to the inner channel, and owns it.
        /// </summary>
        [Test]
        public async Task TheChannelDelegatesToTheInnerChannelAsync()
        {
            var inner = new Mock<ITransportChannel>();
            inner.SetupGet(c => c.EndpointDescription).Returns(new EndpointDescription());
            inner.SetupGet(c => c.EndpointConfiguration).Returns(new EndpointConfiguration());
            inner.SetupGet(c => c.MessageContext).Returns(ServiceMessageContext.Create(m_telemetry));
            inner.SetupGet(c => c.SupportedFeatures).Returns(TransportChannelFeatures.Reconnect);
            inner.SetupGet(c => c.ChannelThumbprint).Returns([1]);
            inner.SetupGet(c => c.ClientChannelCertificate).Returns([2]);
            inner.SetupGet(c => c.ServerChannelCertificate).Returns([3]);
            inner.SetupProperty(c => c.OperationTimeout, 5);

            using (var channel = new SessionlessInvokeChannel(inner.Object))
            {
                channel.OperationTimeout = 7;
                Assert.Multiple(() =>
                {
                    Assert.That(channel.EndpointConfiguration, Is.SameAs(inner.Object.EndpointConfiguration));
                    Assert.That(channel.SupportedFeatures, Is.EqualTo(TransportChannelFeatures.Reconnect));
                    Assert.That(channel.ChannelThumbprint, Is.EqualTo(new byte[] { 1 }));
                    Assert.That(channel.ClientChannelCertificate, Is.EqualTo(new byte[] { 2 }));
                    Assert.That(channel.ServerChannelCertificate, Is.EqualTo(new byte[] { 3 }));
                    Assert.That(channel.OperationTimeout, Is.EqualTo(7));
                    Assert.That(inner.Object.OperationTimeout, Is.EqualTo(7));
                    // the application URI of the server is not known
                    Assert.That(channel.MessageContext.ServerUris.ToArray(), Is.EqualTo(new[] { string.Empty }));
                    Assert.That(() => new SessionlessInvokeChannel(null!), Throws.ArgumentNullException);
                    Assert.That(
                        async () => await channel.SendRequestAsync(null!).ConfigureAwait(false),
                        Throws.ArgumentNullException);
                });
                await channel.CloseAsync().ConfigureAwait(false);
                // the second Dispose, at the end of the block, does nothing
                channel.Dispose();
            }

            inner.Verify(c => c.CloseAsync(It.IsAny<CancellationToken>()), Times.Once);
            inner.Verify(c => c.Dispose(), Times.Once);
        }

        /// <summary>
        /// A managed channel repeats a Read in an envelope after the connection was lost, like
        /// one without it, but never a Call. The tables are read again before a Read with a
        /// version is repeated: the server that started again has other tables with that version.
        /// A Call that was not even encoded is repeated as well, because it was not sent.
        /// </summary>
        [Test]
        public async Task AManagedChannelRepeatsAReadButNoCallAsync(
            [Values] bool useVersion,
            [Values] bool isSent)
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            var transport = new Mock<IChannel>();
            transport.SetupGet(c => c.SupportedFeatures).Returns(TransportChannelFeatures.Reconnect);
            transport.SetupGet(c => c.MessageContext).Returns(server.ClientContext);
            transport.SetupGet(c => c.EndpointDescription).Returns(server.Channel.EndpointDescription);
            int lost = 0;
            transport
                .Setup(c => c.SendRequestAsync(It.IsAny<IServiceRequest>(), It.IsAny<CancellationToken>()))
                .Returns((IServiceRequest request, CancellationToken ct) =>
                {
                    if (lost == 1)
                    {
                        lost++;
                        if (isSent)
                        {
                            BinaryEncoder.EncodeMessage(request, server.ClientContext);
                        }
                        server.Restart();
                        throw new ServiceResultException(
                            isSent ? StatusCodes.BadConnectionClosed : StatusCodes.BadNotConnected);
                    }
                    return server.Channel.SendRequestAsync(request, ct);
                });
            var bindings = new Mock<ITransportChannelBindings>();
            bindings.Setup(b => b.Create(It.IsAny<string>(), It.IsAny<ITelemetryContext>()))
                .Returns(transport.Object);
            var manager = new ClientChannelManager(
                new ApplicationConfiguration(m_telemetry), m_telemetry, bindings.Object);
            await using (manager.ConfigureAwait(false))
            {
                var endpoint = new ConfiguredEndpoint(null!, new EndpointDescription
                {
                    EndpointUrl = "opc.tcp://localhost:4840",
                    SecurityMode = MessageSecurityMode.None,
                    SecurityPolicyUri = SecurityPolicies.None
                });
                using var client = new SessionlessClient(
                    await manager.GetAsync(
                        new ClientChannelReconnectParticipant("test", endpoint), CancellationToken.None)
                        .ConfigureAwait(false),
                    m_telemetry,
                    useVersion ? s_versionMode : null);
                ushort a = client.NamespaceUris.GetIndexOrAppend(UriA);
                await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);
                server.Requests.Clear();
                NodeId received = default;
                server.Handler = request =>
                {
                    received = ((ReadRequest)request).NodesToRead[0].NodeId;
                    return FakeServer.Response(new Variant(1));
                };

                lost = 1;
                await ReadAsync(client, new NodeId("x", a)).ConfigureAwait(false);
                Assert.That(lost, Is.EqualTo(2));
                Assert.That(received, Is.EqualTo(new NodeId("x", server.NamespaceIndex(UriA))));
                Assert.That(
                    server.Requests.Select(r => r.UrisVersion),
                    Is.EqualTo(useVersion ? new[] { 0u, server.Version } : [0u]));

                server.Requests.Clear();
                lost = 1;
                if (!isSent)
                {
                    server.Handler = request =>
                    {
                        received = ((CallRequest)request).MethodsToCall[0].MethodId;
                        return new CallResponse { Results = [new CallMethodResult()] };
                    };
                    await client.CallAsync(
                        null, [new CallMethodRequest { MethodId = new NodeId("y", a) }], default)
                        .ConfigureAwait(false);
                    Assert.That(lost, Is.EqualTo(2));
                    Assert.That(received, Is.EqualTo(new NodeId("y", server.NamespaceIndex(UriA))));
                    Assert.That(
                        server.Requests.Select(r => r.UrisVersion),
                        Is.EqualTo(useVersion ? new[] { 0u, server.Version } : [0u]));
                    return;
                }
                ServiceResultException exception = (await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await client.CallAsync(null, [new CallMethodRequest()], default)
                        .ConfigureAwait(false)))!;
                Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadConnectionClosed));
                Assert.That(lost, Is.EqualTo(2));
                Assert.That(server.Requests, Is.Empty);
            }
        }

        /// <summary>
        /// A channel of the channel manager does not tell everybody that its state changes: a handler
        /// that throws keeps the event from those after it. The client still notices the reconnect.
        /// </summary>
        [Test]
        public async Task AReconnectIsNoticedWithoutTheEventAsync([Values] ReconnectTime time)
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            IManagedTransportChannel? lease = null;
            bool isLostByTheRead = false;
            bool isLostByTheWrite = false;
            var connecting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var connected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var transport = new Mock<IChannel>();
            transport.SetupGet(c => c.SupportedFeatures).Returns(TransportChannelFeatures.Reconnect);
            transport.SetupGet(c => c.MessageContext).Returns(server.ClientContext);
            transport.SetupGet(c => c.EndpointDescription).Returns(server.Channel.EndpointDescription);
            transport
                .Setup(c => c.ReconnectAsync(It.IsAny<ITransportWaitingConnection>(), It.IsAny<CancellationToken>()))
                .Returns(async () =>
                {
                    connecting.TrySetResult(true);
                    if (time == ReconnectTime.WhileACallWaits)
                    {
                        await connected.Task.ConfigureAwait(false);
                    }
                    server.Restart();
                });
            transport
                .Setup(c => c.SendRequestAsync(It.IsAny<IServiceRequest>(), It.IsAny<CancellationToken>()))
                .Returns(async (IServiceRequest request, CancellationToken ct) =>
                {
                    if (isLostByTheWrite)
                    {
                        isLostByTheWrite = false;
                        await lease!.ReconnectAsync(null, ct).ConfigureAwait(false);
                    }
                    IServiceResponse response = await server.Channel.SendRequestAsync(request, ct)
                        .ConfigureAwait(false);
                    if (isLostByTheRead)
                    {
                        isLostByTheRead = false;
                        await lease!.ReconnectAsync(null, ct).ConfigureAwait(false);
                    }
                    return response;
                });
            var bindings = new Mock<ITransportChannelBindings>();
            bindings.Setup(b => b.Create(It.IsAny<string>(), It.IsAny<ITelemetryContext>()))
                .Returns(transport.Object);
            var manager = new ClientChannelManager(
                new ApplicationConfiguration(m_telemetry),
                m_telemetry,
                bindings.Object,
                new ExponentialBackoffChannelReconnectPolicy
                {
                    MinDelay = TimeSpan.FromMilliseconds(1),
                    MaxDelay = TimeSpan.FromMilliseconds(1)
                });
            await using (manager.ConfigureAwait(false))
            {
                var endpoint = new ConfiguredEndpoint(null!, new EndpointDescription
                {
                    EndpointUrl = "opc.tcp://localhost:4840",
                    SecurityMode = MessageSecurityMode.None,
                    SecurityPolicyUri = SecurityPolicies.None
                });
                lease = await manager.GetAsync(
                    new ClientChannelReconnectParticipant("test", endpoint), CancellationToken.None)
                    .ConfigureAwait(false);
                lease.StateChanged += (_, _) => throw new InvalidOperationException("a faulty observer");
                using var client = new SessionlessClient(lease, m_telemetry, s_versionMode);
                ushort a = client.NamespaceUris.GetIndexOrAppend(UriA);
                NodeId received = default;
                server.Handler = request =>
                {
                    if (request is not WriteRequest write)
                    {
                        return FakeServer.Response(new Variant(1));
                    }
                    received = write.NodesToWrite[0].NodeId;
                    return new WriteResponse { Results = [StatusCodes.Good] };
                };
                async Task WriteNodeAsync()
                {
                    await client.WriteAsync(
                        null,
                        [new WriteValue { NodeId = new NodeId("x", a), AttributeId = Attributes.Value }],
                        CancellationToken.None).ConfigureAwait(false);
                }
                if (time != ReconnectTime.WhileTheTablesAreRead)
                {
                    await WriteNodeAsync().ConfigureAwait(false);
                    Assert.That(received, Is.EqualTo(new NodeId("x", server.NamespaceIndex(UriA))));
                    server.Requests.Clear();
                }

                switch (time)
                {
                    case ReconnectTime.BetweenCalls:
                        await lease.ReconnectAsync(null, CancellationToken.None).ConfigureAwait(false);
                        await WriteNodeAsync().ConfigureAwait(false);
                        break;
                    case ReconnectTime.WhileACallWaits:
                        Task reconnect = lease.ReconnectAsync(null, CancellationToken.None).AsTask();
                        await connecting.Task.ConfigureAwait(false);
                        Task call = WriteNodeAsync();
                        Assert.That(call.IsCompleted, Is.False);
                        connected.SetResult(true);
                        await reconnect.ConfigureAwait(false);
                        await call.ConfigureAwait(false);
                        break;
                    case ReconnectTime.BeforeTheCallIsEncoded:
                        isLostByTheWrite = true;
                        await WriteNodeAsync().ConfigureAwait(false);
                        break;
                    case ReconnectTime.WhileTheTablesAreRead:
                        isLostByTheRead = true;
                        await WriteNodeAsync().ConfigureAwait(false);
                        break;
                    default:
                        // the manager gives up and gets another channel for the next reconnect
                        await Assert.ThatAsync(
                            () => manager.ReconnectAsync(
                                lease,
                                new RetryBudget(TimeSpan.Zero, TimeProvider.System),
                                CancellationToken.None).AsTask(),
                            Throws.InstanceOf<ServiceResultException>()).ConfigureAwait(false);
                        Assert.That(lease.State, Is.EqualTo(ChannelState.Faulted));
                        server.Restart();
                        await manager.ReconnectAsync(lease, CancellationToken.None).ConfigureAwait(false);
                        await WriteNodeAsync().ConfigureAwait(false);
                        break;
                }

                Assert.That(received, Is.EqualTo(new NodeId("x", server.NamespaceIndex(UriA))));
                // Tables that are requested before the channel is ready are read twice, because the
                // first ones can be those of the old connection.
                Assert.That(
                    server.Requests.Select(r => r.UrisVersion),
                    Is.EqualTo(time is ReconnectTime.WhileTheTablesAreRead or ReconnectTime.WhileACallWaits
                        ? new[] { 0u, 0u, server.Version }
                        : [0u, server.Version]),
                    "the tables are read again");
                server.Requests.Clear();
                await WriteNodeAsync().ConfigureAwait(false);
                Assert.That(
                    server.Requests.Select(r => r.UrisVersion),
                    Is.EqualTo(new[] { server.Version }),
                    "the tables are kept as long as the connection is the same");
            }
        }

        /// <summary>
        /// The indexes in a body that is not decoded are those of the client as well. The body is
        /// decoded to send them with the version of the server's tables.
        /// </summary>
        [TestCase(ExtensionObjectEncoding.Binary)]
        [TestCase(ExtensionObjectEncoding.Xml)]
        [TestCase(ExtensionObjectEncoding.Json)]
        public async Task AnEncodedBodyGetsTheIndexesOfTheServerAsync(ExtensionObjectEncoding encoding)
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            using SessionlessClient client = CreateClient(server, useVersion: true);
            ushort a = client.NamespaceUris.GetIndexOrAppend(UriA);
            Assert.That(a, Is.Not.EqualTo(server.NamespaceIndex(UriA)), "the test needs different indexes");
            server.ServerContext.Factory.AddEncodeableType(typeof(Structure));
            client.MessageContext.Factory.AddEncodeableType(typeof(Structure));
            ExtensionObject body = Structure.Encoded(encoding, a, client.MessageContext);
            if (!CanSend(encoding))
            {
                await AssertCannotBeSentAsync(client, server, body).ConfigureAwait(false);
                return;
            }

            Structure received = await WriteStructureAsync(client, server, body).ConfigureAwait(false);

            Assert.That(received.Node, Is.EqualTo(new NodeId("node", server.NamespaceIndex(UriA))));
            Assert.That(
                server.Requests.Select(r => r.UrisVersion),
                Is.EqualTo(new[] { 0u, server.Version }));
        }

        /// <summary>
        /// The indexes in a body of an unknown type cannot be translated. The request lists the
        /// URIs then, so that they are right as they are.
        /// </summary>
        [TestCase(ExtensionObjectEncoding.Binary)]
        [TestCase(ExtensionObjectEncoding.Xml)]
        [TestCase(ExtensionObjectEncoding.Json)]
        public async Task ABodyOfAnUnknownTypeIsSentWithTheUrisAsync(ExtensionObjectEncoding encoding)
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            using SessionlessClient client = CreateClient(server, useVersion: true);
            ushort a = client.NamespaceUris.GetIndexOrAppend(UriA);
            Assert.That(a, Is.Not.EqualTo(server.NamespaceIndex(UriA)), "the test needs different indexes");
            ExtensionObject body = Structure.Encoded(encoding, a, client.MessageContext);

            if (!CanSend(encoding))
            {
                await AssertCannotBeSentAsync(client, server, body).ConfigureAwait(false);
                return;
            }
            // the server translates the indexes, so it has to know the type
            server.ServerContext.Factory.AddEncodeableType(typeof(Structure));
            Structure received = await WriteStructureAsync(client, server, body).ConfigureAwait(false);
            Assert.That(received.Node, Is.EqualTo(new NodeId("node", server.NamespaceIndex(UriA))));
            await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);

            Assert.That(server.Requests[1].NamespaceUris[a - 1], Is.EqualTo(UriA));
            Assert.That(
                server.Requests.Select(r => r.UrisVersion),
                Is.EqualTo(new[] { 0u, 0u, server.Version }));
        }

        /// <summary>
        /// That is also so if the client has the indexes of the server, because the body can have
        /// one that neither of them defines. The server accepts the body, also if it does not know
        /// the type either.
        /// </summary>
        [TestCase(ExtensionObjectEncoding.Binary)]
        [TestCase(ExtensionObjectEncoding.Xml)]
        public async Task ABodyWithTheIndexesOfTheServerIsSentWithTheUrisAsync(ExtensionObjectEncoding encoding)
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            using SessionlessClient client = CreateClient(server, useVersion: true);
            await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);
            ushort a = client.NamespaceUris.GetIndexOrAppend(UriA);
            Assert.That(a, Is.EqualTo(server.NamespaceIndex(UriA)), "the test needs the same indexes");
            ExtensionObject body = Structure.Encoded(encoding, a, client.MessageContext);

            Assert.That(await WriteAsync(client, server, body).ConfigureAwait(false), Is.EqualTo(body));

            Assert.That(server.Requests[^1].UrisVersion, Is.Zero);
            Assert.That(server.Requests[^1].NamespaceUris[a - 1], Is.EqualTo(UriA));
        }

        /// <summary>
        /// An index in a body that the server does not define never becomes one of the client,
        /// also if the client gets a namespace with this index before it knows the type.
        /// </summary>
        [Test]
        public async Task AnUndefinedIndexInABodyStaysUndefinedAsync(
            [Values] bool useVersion,
            [Values(ExtensionObjectEncoding.Binary, ExtensionObjectEncoding.Xml)] ExtensionObjectEncoding encoding)
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            using SessionlessClient client = CreateClient(server, useVersion);
            ushort undefined = (ushort)server.ServerContext.NamespaceUris.Count;
            server.Handler = _ => FakeServer.Response(
                new Variant(Structure.Encoded(encoding, undefined, server.ServerContext)));

            ReadResponse response = await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);

            Assert.That(response.Results[0].WrappedValue.TryGetValue(out ExtensionObject body), Is.True);
            // it means nothing to both as long as they have the same tables
            ExtensionObject written = await WriteAsync(client, server, body).ConfigureAwait(false);
            Assert.That(
                encoding == ExtensionObjectEncoding.Binary
                    ? body.TryGetAsBinary(out ByteString sent) &&
                        written.TryGetAsBinary(out ByteString received) && received == sent
                    : body.TryGetAsXml(out XmlElement sentXml) &&
                        written.TryGetAsXml(out XmlElement receivedXml) && receivedXml == sentXml,
                Is.True);

            Assert.That(client.NamespaceUris.GetIndexOrAppend("urn:sessionless:own"), Is.EqualTo(undefined));
            ServiceResultException exception = (await Assert.ThrowsAsync<ServiceResultException>(
                () => WriteAsync(client, server, body)).ConfigureAwait(false))!;
            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadEncodingError));

            client.MessageContext.Factory.AddEncodeableType(typeof(Structure));
            Assert.That(body.TryGetValue(out Structure? structure, client.MessageContext), Is.True);
            Assert.That(structure!.Node, Is.EqualTo(new NodeId("node", ushort.MaxValue)));
        }

        /// <summary>
        /// JSON can have a URI that is not in the tables of the server. The client appends it, also
        /// if it is in a body that is decoded later.
        /// </summary>
        [Test]
        public async Task AUriInABodyIsAppendedWhenTheBodyIsDecodedAsync([Values] bool useVersion)
        {
            if (m_encoding == RequestEncoding.Binary)
            {
                Assert.Ignore("Only JSON messages can have a JSON body.");
            }
            var server = new FakeServer(m_encoding, m_telemetry);
            using SessionlessClient client = CreateClient(server, useVersion);
            server.Handler = _ => FakeServer.Response(new Variant(new ExtensionObject(
                new Structure().TypeId, "{\"Node\":\"nsu=" + UriUnknown + ";s=node\"}")));

            ReadResponse response = await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);

            Assert.That(response.Results[0].WrappedValue.TryGetValue(out ExtensionObject body), Is.True);
            Assert.That(client.NamespaceUris.GetIndex(UriUnknown), Is.Negative);
            client.MessageContext.Factory.AddEncodeableType(typeof(Structure));
            Assert.That(body.TryGetValue(out Structure? structure, client.MessageContext), Is.True);
            Assert.That(client.NamespaceUris.GetIndex(UriUnknown), Is.Positive);
            Assert.That(
                structure!.Node,
                Is.EqualTo(new NodeId("node", (ushort)client.NamespaceUris.GetIndex(UriUnknown))));
        }

        /// <summary>
        /// A request can list only the URIs it uses if the client knows more than a server
        /// accepts. That needs the indexes in every body.
        /// </summary>
        [TestCase(ExtensionObjectEncoding.Binary)]
        [TestCase(ExtensionObjectEncoding.Xml)]
        [TestCase(ExtensionObjectEncoding.Json)]
        public async Task TheUrisAnEncodedBodyUsesAreListedAsync(ExtensionObjectEncoding encoding)
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            using SessionlessClient client = CreateClient(server, useVersion: false);
            for (int ii = 0; ii < SessionlessInvokeRequest.MaxUris; ii++)
            {
                client.NamespaceUris.Append("urn:sessionless:many:" + ii);
            }
            ushort a = client.NamespaceUris.GetIndexOrAppend(UriA);
            server.ServerContext.Factory.AddEncodeableType(typeof(Structure));
            ExtensionObject body = Structure.Encoded(encoding, a, client.MessageContext);

            ServiceResultException exception = (await Assert.ThrowsAsync<ServiceResultException>(
                () => WriteAsync(client, server, body)).ConfigureAwait(false))!;
            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadEncodingError));
            Assert.That(server.Requests, Is.Empty);

            client.MessageContext.Factory.AddEncodeableType(typeof(Structure));
            if (!CanSend(encoding))
            {
                await AssertCannotBeSentAsync(client, server, body).ConfigureAwait(false);
                return;
            }
            Structure received = await WriteStructureAsync(client, server, body).ConfigureAwait(false);

            Assert.That(received.Node, Is.EqualTo(new NodeId("node", server.NamespaceIndex(UriA))));
            Assert.That(server.Requests.Single().NamespaceUris.ToArray(), Is.EqualTo(new[] { UriA }));
        }

        /// <summary>
        /// A URI in a JSON body that the client does not know reaches the server, also if the client
        /// decodes the body to translate an index in it.
        /// </summary>
        [Test]
        public async Task AUriTheClientDoesNotKnowIsSentInAJsonBodyAsync(
            [Values] bool useVersion,
            [Values] bool hasManyUris,
            [Values] bool hasIndex)
        {
            if (m_encoding == RequestEncoding.Binary)
            {
                Assert.Ignore("Only JSON messages can have a JSON body.");
            }
            var server = new FakeServer(m_encoding, m_telemetry);
            using SessionlessClient client = CreateClient(server, useVersion);
            for (int ii = 0; hasManyUris && ii < SessionlessInvokeRequest.MaxUris; ii++)
            {
                client.NamespaceUris.Append("urn:sessionless:many:" + ii);
            }
            ushort a = client.NamespaceUris.GetIndexOrAppend(UriA);
            Assert.That(a, Is.Not.EqualTo(server.NamespaceIndex(UriA)), "the test needs different indexes");
            Assert.That(client.NamespaceUris.GetIndex(UriB), Is.Negative);
            client.MessageContext.Factory.AddEncodeableType(typeof(Structure));
            server.ServerContext.Factory.AddEncodeableType(typeof(Structure));
            string json = "{\"Node\":\"nsu=" + UriB + ";s=node\"";
            if (hasIndex)
            {
                json += ",\"Inner\":{\"UaTypeId\":\"nsu=" + UriA + ";i=1\",\"Node\":\"ns=" + a + ";s=node\"}";
            }

            Structure received = await WriteStructureAsync(
                client, server, new ExtensionObject(new Structure().TypeId, json + "}")).ConfigureAwait(false);

            Assert.That(received.Node, Is.EqualTo(new NodeId("node", server.NamespaceIndex(UriB))));
            Assert.That(
                received.Inner.TryGetValue(out Structure? inner, server.ServerContext) ? inner.Node : default,
                Is.EqualTo(hasIndex ? new NodeId("node", server.NamespaceIndex(UriA)) : default));
            Assert.That(server.Requests[^1].UrisVersion, Is.EqualTo(useVersion ? server.Version : 0));
        }

        /// <summary>
        /// The client appends such a URI while it encodes the request. That does not define the
        /// index for the caller: one beyond the end of the tables stays unknown in the same body
        /// and in the rest of the request.
        /// </summary>
        [Test]
        public async Task AUriInAJsonBodyDefinesNoIndexOfTheRequestAsync(
            [Values] bool useVersion,
            [Values] bool hasManyUris)
        {
            if (m_encoding == RequestEncoding.Binary)
            {
                Assert.Ignore("Only JSON messages can have a JSON body.");
            }
            var server = new FakeServer(m_encoding, m_telemetry);
            using SessionlessClient client = CreateClient(server, useVersion);
            // the first call can append the URIs of the server
            await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);
            for (int ii = 0; hasManyUris && ii <= SessionlessInvokeRequest.MaxUris; ii++)
            {
                client.NamespaceUris.Append("urn:sessionless:many:" + ii);
            }
            Assert.That(client.NamespaceUris.GetIndex(UriUnknown), Is.Negative);
            client.MessageContext.Factory.AddEncodeableType(typeof(Structure));
            server.ServerContext.Factory.AddEncodeableType(typeof(Structure));
            ushort undefined = (ushort)client.NamespaceUris.Count;
            var node = new NodeId("node", undefined);
            string appended = "\"Node\":\"nsu=" + UriUnknown + ";s=node\"";
            string inner = "{\"UaTypeId\":\"nsu=" + UriA + ";i=1\",\"Node\":\"ns=" + undefined + ";s=node\"}";

            Variant[] received = await WriteAsync(
                client,
                server,
                [
                    new Variant(new ExtensionObject(
                        new Structure().TypeId, "{" + appended + ",\"Inner\":" + inner + "}")),
                    new Variant(Structure.Encoded(ExtensionObjectEncoding.Json, undefined, client.MessageContext)),
                    new Variant(new ExtensionObject(new Structure { Node = node })),
                    new Variant(node)
                ]).ConfigureAwait(false);

            var unknown = new NodeId("node", ushort.MaxValue);
            Structure outer = GetStructure(received[0], server.ServerContext);
            Assert.Multiple(() =>
            {
                Assert.That(outer.Node, Is.EqualTo(new NodeId("nsu=" + UriUnknown + ";s=node", 0)));
                Assert.That(GetNode(new Variant(outer.Inner), server.ServerContext), Is.EqualTo(unknown));
                Assert.That(GetNode(received[1], server.ServerContext), Is.EqualTo(unknown));
                Assert.That(GetNode(received[2], server.ServerContext), Is.EqualTo(unknown));
                Assert.That(received[3].TryGetValue(out NodeId last) ? last : default, Is.EqualTo(unknown));
            });
        }

        /// <summary>
        /// A JSON body of an unknown type that has no indexes is sent as it is, however many URIs
        /// the client knows and with the version as well.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task AJsonBodyWithoutIndexesIsSentAsItIsAsync(bool useVersion)
        {
            if (m_encoding == RequestEncoding.Binary)
            {
                Assert.Ignore("Only JSON messages can have a JSON body.");
            }
            var server = new FakeServer(m_encoding, m_telemetry);
            using SessionlessClient client = CreateClient(server, useVersion);
            for (int ii = 0; ii < SessionlessInvokeRequest.MaxUris; ii++)
            {
                client.NamespaceUris.Append("urn:sessionless:many:" + ii);
            }
            client.NamespaceUris.GetIndexOrAppend(UriA);
            server.ServerContext.Factory.AddEncodeableType(typeof(Structure));

            Structure received = await WriteStructureAsync(
                client,
                server,
                new ExtensionObject(
                    new Structure().TypeId,
                    "{\"Node\":\"nsu=" + UriB + ";s=node\"}")).ConfigureAwait(false);

            Assert.That(received.Node, Is.EqualTo(new NodeId("node", server.NamespaceIndex(UriB))));
            Assert.That(server.Requests[^1].UrisVersion, Is.EqualTo(useVersion ? server.Version : 0));
        }

        /// <summary>
        /// A body in a response whose type the client does not know has the indexes of the server.
        /// They are translated when the client gets to know the type. Until then the body cannot
        /// be sent, because its indexes would mean something else.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task ABodyInAResponseCanBeDecodedLaterAsync(bool useVersion)
        {
            var server = new FakeServer(m_encoding, m_telemetry);
            using SessionlessClient client = CreateClient(server, useVersion);
            ushort serverIndex = server.NamespaceIndex(UriA);
            ushort a = client.NamespaceUris.GetIndexOrAppend(UriA);
            Assert.That(a, Is.Not.EqualTo(serverIndex), "the test needs different indexes");
            List<ExtensionObjectEncoding> encodings = [ExtensionObjectEncoding.Binary, ExtensionObjectEncoding.Xml];
            if (CanSend(ExtensionObjectEncoding.Json))
            {
                encodings.Add(ExtensionObjectEncoding.Json);
            }
            server.Handler = _ => FakeServer.Response(
            [
                new Variant(new ExtensionObject(new Structure
                {
                    Node = new NodeId("node", serverIndex),
                    Inner = new ExtensionObject(new Structure { Node = new NodeId("node", serverIndex) })
                })),
                .. encodings.Select(
                    encoding => new Variant(Structure.Encoded(encoding, serverIndex, server.ServerContext)))
            ]);

            ReadResponse response = await ReadAsync(client, ObjectIds.Server).ConfigureAwait(false);

            ExtensionObject[] bodies = [.. response.Results.ToArray()!
                .Select(r => r.WrappedValue.TryGetValue(out ExtensionObject value) ? value : default)];
            Assert.That(bodies, Has.Length.EqualTo(encodings.Count + 1));
            Assert.That(bodies.Select(b => b.IsNull), Is.All.False);
            Assert.That(
                bodies.Select(b => b.TryGetValue(out IEncodeable? _, client.MessageContext)),
                Is.All.False);
            server.Requests.Clear();
            foreach (ExtensionObject body in bodies)
            {
                if (body.TryGetAsJson(out string? json) &&
                    json.Contains("nsu=" + UriA + ";s=node", StringComparison.Ordinal))
                {
                    // the server writes the URIs in JSON, so there is no index to translate
                    Assert.That(body, Is.EqualTo(bodies[0]));
                    continue;
                }
                ServiceResultException exception = (await Assert.ThrowsAsync<ServiceResultException>(
                    () => WriteAsync(client, server, body)).ConfigureAwait(false))!;
                Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadEncodingError));
            }
            Assert.That(server.Requests, Is.Empty);

            client.MessageContext.Factory.AddEncodeableType(typeof(Structure));
            server.ServerContext.Factory.AddEncodeableType(typeof(Structure));
            foreach (ExtensionObject body in bodies)
            {
                Assert.That(body.TryGetValue(out Structure? structure, client.MessageContext), Is.True);
                Assert.That(structure!.Node, Is.EqualTo(new NodeId("node", a)));

                Structure received = await WriteStructureAsync(client, server, body).ConfigureAwait(false);
                Assert.That(received.Node, Is.EqualTo(new NodeId("node", serverIndex)));
            }
            Assert.That(
                bodies[0].TryGetValue(out Structure? outer, client.MessageContext) &&
                outer.Inner.TryGetValue(out Structure? inner, client.MessageContext)
                    ? inner.Node
                    : default,
                Is.EqualTo(new NodeId("node", a)));
        }

        /// <summary>
        /// A body that one client has received can be sent by another one. That one has as many
        /// URIs, but with other indexes, so the body is only sent if its indexes can be translated.
        /// </summary>
        [Test]
        public async Task ABodyOfAnotherClientKeepsItsMeaningAsync(
            [Values] bool useVersion,
            [Values(ExtensionObjectEncoding.Binary, ExtensionObjectEncoding.Xml)] ExtensionObjectEncoding encoding)
        {
            var source = new FakeServer(m_encoding, m_telemetry);
            using SessionlessClient reader = CreateClient(source, useVersion);
            ushort sourceIndex = source.NamespaceIndex(UriA);
            source.Handler = _ => FakeServer.Response(
                new Variant(Structure.Encoded(encoding, sourceIndex, source.ServerContext)));
            ReadResponse response = await ReadAsync(reader, ObjectIds.Server).ConfigureAwait(false);
            Assert.That(response.Results[0].WrappedValue.TryGetValue(out ExtensionObject body), Is.True);

            var target = new FakeServer(m_encoding, m_telemetry);
            target.ServerContext.NamespaceUris.Update(
                [Ua.Namespaces.OpcUa, UriA, UriB, "urn:sessionless:other"]);
            target.ServerContext.Factory.AddEncodeableType(typeof(Structure));
            Assert.That(target.NamespaceIndex(UriA), Is.Not.EqualTo(sourceIndex), "the test needs different indexes");
            using SessionlessClient writer = CreateClient(target, useVersion);
            if (!useVersion)
            {
                // the client gets the URIs with the first response, or reads them before the first call
                await ReadAsync(writer, ObjectIds.Server).ConfigureAwait(false);
                Assert.That(writer.NamespaceUris.Count, Is.EqualTo(reader.NamespaceUris.Count));
            }
            target.Requests.Clear();
            await AssertCannotBeSentAsync(writer, target, body).ConfigureAwait(false);

            using SessionlessClient other = CreateClient(target, useVersion);
            other.MessageContext.Factory.AddEncodeableType(typeof(Structure));
            if (!useVersion)
            {
                await ReadAsync(other, ObjectIds.Server).ConfigureAwait(false);
            }
            Structure received = await WriteStructureAsync(other, target, body).ConfigureAwait(false);

            Assert.That(received.Node, Is.EqualTo(new NodeId("node", target.NamespaceIndex(UriA))));
            Assert.That(body.TryGetValue(out Structure? structure, other.MessageContext), Is.True);
            Assert.That(
                structure!.Node,
                Is.EqualTo(new NodeId("node", (ushort)other.NamespaceUris.GetIndex(UriA))));
        }

        /// <summary>
        /// Whether a message can have a body with this encoding. Only JSON messages can have a
        /// JSON body.
        /// </summary>
        private bool CanSend(ExtensionObjectEncoding encoding)
        {
            return encoding != ExtensionObjectEncoding.Json || m_encoding == RequestEncoding.Json;
        }

        private static async Task AssertCannotBeSentAsync(
            SessionlessClient client,
            FakeServer server,
            ExtensionObject body)
        {
            ServiceResultException exception = (await Assert.ThrowsAsync<ServiceResultException>(
                () => WriteAsync(client, server, body)).ConfigureAwait(false))!;
            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadEncodingError));
            Assert.That(
                server.Requests.Select(r => r.ServiceId),
                Is.All.EqualTo(DataTypes.ReadRequest),
                "only the tables are read");
        }

        /// <summary>
        /// Writes a structure and returns what the server decoded.
        /// </summary>
        private static async Task<Structure> WriteStructureAsync(
            SessionlessClient client,
            FakeServer server,
            ExtensionObject value)
        {
            ExtensionObject received = await WriteAsync(client, server, value).ConfigureAwait(false);
            Assert.That(
                received.TryGetValue(out Structure? structure, server.ServerContext),
                Is.True,
                "the server cannot decode the structure");
            return structure!;
        }

        /// <summary>
        /// Writes a structure and returns what the server received.
        /// </summary>
        private static async Task<ExtensionObject> WriteAsync(
            SessionlessClient client,
            FakeServer server,
            ExtensionObject value)
        {
            Variant[] received = await WriteAsync(client, server, [new Variant(value)]).ConfigureAwait(false);
            return received[0].TryGetValue(out ExtensionObject body) ? body : default;
        }

        /// <summary>
        /// Writes values and returns what the server received.
        /// </summary>
        private static async Task<Variant[]> WriteAsync(
            SessionlessClient client,
            FakeServer server,
            Variant[] values)
        {
            Func<IServiceRequest, IServiceResponse> handler = server.Handler;
            Variant[] received = [];
            server.Handler = request =>
            {
                received = [.. ((WriteRequest)request).NodesToWrite.ToArray()!.Select(n => n.Value.WrappedValue)];
                return new WriteResponse { Results = [.. received.Select(_ => (StatusCode)StatusCodes.Good)] };
            };
            try
            {
                await client.WriteAsync(
                    null,
                    [
                        .. values.Select(value => new WriteValue
                        {
                            NodeId = ObjectIds.Server,
                            AttributeId = Attributes.Value,
                            Value = new DataValue(value)
                        })
                    ],
                    CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                server.Handler = handler;
            }
            return received;
        }

        private static Structure GetStructure(Variant value, IServiceMessageContext context)
        {
            Structure? structure = null;
            Assert.That(
                value.TryGetValue(out ExtensionObject body) && body.TryGetValue(out structure, context),
                Is.True,
                "the structure cannot be decoded");
            return structure!;
        }

        private static NodeId GetNode(Variant value, IServiceMessageContext context)
        {
            return GetStructure(value, context).Node;
        }

        private SessionlessClient CreateClient(FakeServer server, bool useVersion)
        {
            return new SessionlessClient(server.Channel, m_telemetry, useVersion ? s_versionMode : null);
        }

        private static Mock<IManagedTransportChannel> CreateManagedChannel(FakeServer server)
        {
            var channel = new Mock<IManagedTransportChannel>();
            channel.SetupGet(c => c.MessageContext).Returns(server.ClientContext);
            channel.SetupGet(c => c.EndpointDescription).Returns(server.Channel.EndpointDescription);
            channel
                .Setup(c => c.SendRequestAsync(It.IsAny<IServiceRequest>(), It.IsAny<CancellationToken>()))
                .Returns((IServiceRequest request, CancellationToken ct) =>
                    server.Channel.SendRequestAsync(request, ct));
            return channel;
        }

        private static void RaiseStateChanged(
            Mock<IManagedTransportChannel> channel,
            ChannelState previous,
            ChannelState next)
        {
            channel.Raise(
                c => c.StateChanged += null,
                channel.Object,
                new ChannelStateChange(previous, next, null, 0));
        }

        private static async Task<ReadResponse> ReadAsync(
            SessionlessClient client,
            NodeId nodeId,
            QualifiedName dataEncoding = default,
            RequestHeader? header = null)
        {
            return await client.ReadAsync(
                header,
                0,
                TimestampsToReturn.Neither,
                [
                    new ReadValueId
                    {
                        NodeId = nodeId,
                        AttributeId = Attributes.Value,
                        DataEncoding = dataEncoding
                    }
                ],
                CancellationToken.None).ConfigureAwait(false);
        }

        private static Task AssertFailsAsync(SessionlessClient client, StatusCode expected)
        {
            return AssertFailsAsync(ReadAsync(client, ObjectIds.Server), expected);
        }

        private static async Task AssertFailsAsync(Task<ReadResponse> call, StatusCode expected)
        {
            Assert.That(
                await Task.WhenAny(call, Task.Delay(TimeSpan.FromSeconds(30))).ConfigureAwait(false),
                Is.SameAs(call),
                "the call does not end");
            ServiceResultException exception = (await Assert.ThrowsAsync<ServiceResultException>(
                () => call).ConfigureAwait(false))!;
            Assert.That(exception.StatusCode, Is.EqualTo(expected));
        }

        public interface IChannel : ITransportChannel, ISecureChannel;

        /// <summary>
        /// When a channel gets another connection.
        /// </summary>
        public enum ReconnectTime
        {
            /// <summary>
            /// Between two calls.
            /// </summary>
            BetweenCalls,

            /// <summary>
            /// While a call waits for the connection.
            /// </summary>
            WhileACallWaits,

            /// <summary>
            /// After a call was prepared, but before its request is encoded.
            /// </summary>
            BeforeTheCallIsEncoded,

            /// <summary>
            /// Before the response with the tables arrives.
            /// </summary>
            WhileTheTablesAreRead,

            /// <summary>
            /// Between two calls, after the channel manager had given up the first channel.
            /// </summary>
            OnAnotherChannel
        }

        /// <summary>
        /// What happens to a request the server refuses.
        /// </summary>
        public enum RefusalKind
        {
            /// <summary>
            /// The server answers with a fault.
            /// </summary>
            Fault,

            /// <summary>
            /// The channel fails the request.
            /// </summary>
            Error,

            /// <summary>
            /// The channel closes the connection for that reason.
            /// </summary>
            Close
        }

        /// <summary>
        /// A structure of a type that only the contexts know it is added to.
        /// </summary>
        public sealed class Structure : IEncodeable
        {
            public NodeId Node { get; set; }

            public ExtensionObject Inner { get; set; }

            public ExpandedNodeId TypeId => new(1u, UriA);

            public ExpandedNodeId BinaryEncodingId => new(2u, UriA);

            public ExpandedNodeId XmlEncodingId => new(3u, UriA);

            /// <summary>
            /// Returns a structure in its encoded form.
            /// </summary>
            public static ExtensionObject Encoded(
                ExtensionObjectEncoding encoding,
                ushort namespaceIndex,
                IServiceMessageContext context)
            {
                var structure = new Structure { Node = new NodeId("node", namespaceIndex) };
                switch (encoding)
                {
                    case ExtensionObjectEncoding.Json:
                        return new ExtensionObject(
                            structure.TypeId,
                            "{\"Node\":\"ns=" + namespaceIndex + ";s=node\"}");
                    case ExtensionObjectEncoding.Xml:
                        return new ExtensionObject(
                            structure.XmlEncodingId,
                            XmlElement.From(
                                "<Structure xmlns=\"" + UriA + "\"><Node><Identifier xmlns=\"" +
                                Ua.Namespaces.OpcUaXsd + "\">ns=" + namespaceIndex +
                                ";s=node</Identifier></Node></Structure>"));
                    default:
                        using (var encoder = new BinaryEncoder(context))
                        {
                            structure.Encode(encoder);
                            return new ExtensionObject(
                                structure.BinaryEncodingId,
                                ByteString.From(encoder.CloseAndReturnBuffer()!));
                        }
                }
            }

            public void Encode(IEncoder encoder)
            {
                encoder.PushNamespace(UriA);
                encoder.WriteNodeId("Node", Node);
                encoder.WriteExtensionObject("Inner", Inner);
                encoder.PopNamespace();
            }

            public void Decode(IDecoder decoder)
            {
                decoder.PushNamespace(UriA);
                Node = decoder.ReadNodeId("Node");
                Inner = decoder.ReadExtensionObject("Inner");
                decoder.PopNamespace();
            }

            public bool IsEqual(IEncodeable? encodeable)
            {
                return encodeable is Structure other && other.Node == Node && other.Inner == Inner;
            }

            public object Clone()
            {
                return new Structure { Node = Node, Inner = Inner };
            }
        }

        /// <summary>
        /// A server behind a channel. Both ends encode and decode every message.
        /// </summary>
        private sealed class FakeServer
        {
            public FakeServer(
                RequestEncoding encoding,
                ITelemetryContext telemetry,
                string url = "opc.tcp://localhost:4840",
                MessageSecurityMode mode = MessageSecurityMode.SignAndEncrypt,
                string? policy = null,
                string? profile = null)
            {
                m_encoding = encoding;
                m_context = ServiceMessageContext.Create(telemetry);
                m_context.NamespaceUris.Update([Ua.Namespaces.OpcUa, UriB, "urn:sessionless:other", UriA]);
                m_context.ServerUris.Update([ServerUri, "urn:sessionless:other", RemoteUri]);
                ClientContext = ServiceMessageContext.Create(telemetry);
                var channel = new Mock<ITransportChannel>();
                channel.SetupGet(c => c.MessageContext).Returns(ClientContext);
                channel.SetupGet(c => c.EndpointDescription).Returns(new EndpointDescription
                {
                    EndpointUrl = url,
                    TransportProfileUri = profile,
                    SecurityMode = mode,
                    SecurityPolicyUri = policy ??
                        (mode == MessageSecurityMode.None ? SecurityPolicies.None : SecurityPolicies.Basic256Sha256),
                    Server = new ApplicationDescription { ApplicationUri = ServerUri }
                });
                channel
                    .Setup(c => c.SendRequestAsync(It.IsAny<IServiceRequest>(), It.IsAny<CancellationToken>()))
                    .Returns((IServiceRequest request, CancellationToken ct) => SendAsync(request, ct));
                Channel = channel.Object;
            }

            public ITransportChannel Channel { get; }

            /// <summary>
            /// The context of the channel.
            /// </summary>
            public ServiceMessageContext ClientContext { get; }

            /// <summary>
            /// The context of the server.
            /// </summary>
            public ServiceMessageContext ServerContext => m_context;

            /// <summary>
            /// The envelopes received, decoded.
            /// </summary>
            public List<SessionlessInvokeRequest> Requests { get; } = [];

            /// <summary>
            /// The version of the tables.
            /// </summary>
            public uint Version { get; private set; } = 100;

            public bool HasVersion { get; init; } = true;

            public bool OmitEnvelope { get; init; }

            /// <summary>
            /// Whether the response is there when the channel has sent the request.
            /// </summary>
            public bool IsSynchronous { get; init; }

            /// <summary>
            /// Answers requests that do not read the tables.
            /// </summary>
            public Func<IServiceRequest, IServiceResponse> Handler { get; set; } =
                _ => Response(new Variant(1));

            /// <summary>
            /// Returns the status to refuse a request with.
            /// </summary>
            public Func<SessionlessInvokeRequest, StatusCode>? Refuse { get; set; }

            /// <summary>
            /// How a request is refused.
            /// </summary>
            public RefusalKind Refusals { get; init; }

            /// <summary>
            /// Returns what a request waits for before the server gets it.
            /// </summary>
            public Func<CancellationToken, Task>? Hold { get; set; }

            /// <summary>
            /// Changes an encoded response.
            /// </summary>
            public Func<byte[], byte[]>? Tamper { get; set; }

            /// <summary>
            /// Runs between the version and the tables when both are read.
            /// </summary>
            public Action? AfterVersionRead { get; set; }

            public ushort NamespaceIndex(string uri)
            {
                return (ushort)m_context.NamespaceUris.GetIndex(uri);
            }

            public uint ServerIndex(string uri)
            {
                return (uint)m_context.ServerUris.GetIndex(uri);
            }

            /// <summary>
            /// Changes the indexes of all namespaces but that of OPC UA.
            /// </summary>
            public void InsertNamespace(string uri)
            {
                m_context.NamespaceUris.Update(
                    [Ua.Namespaces.OpcUa, uri, .. m_context.NamespaceUris.ToArray().Skip(1)]);
                Version++;
            }

            /// <summary>
            /// Changes the indexes of all namespaces, but not the version, like a server that
            /// starts again and does not store its version.
            /// </summary>
            public void Restart()
            {
                InsertNamespace("urn:sessionless:restart:" + m_context.NamespaceUris.Count);
                Version--;
            }

            public static ReadResponse Response(params Variant[] values)
            {
                return new ReadResponse { Results = [.. values.Select(value => new DataValue(value))] };
            }

            public static ServiceFault Fault(StatusCode status)
            {
                return new ServiceFault { ResponseHeader = new ResponseHeader { ServiceResult = status } };
            }

            private async ValueTask<IServiceResponse> SendAsync(IServiceRequest request, CancellationToken ct)
            {
                if (!IsSynchronous)
                {
                    await Task.Yield();
                }
                if (Hold != null)
                {
                    await Hold(ct).ConfigureAwait(false);
                }
                byte[] message = Encode(request, ClientContext);
                SessionlessInvokeRequest envelope;
                IServiceResponse response;
                lock (m_lock)
                {
                    envelope = (SessionlessInvokeRequest)(m_encoding == RequestEncoding.Binary
                        ? ServiceRequestDecoder.FromBinary(message, m_context)
                        : ServiceRequestDecoder.FromJson(message, m_context));
                    Requests.Add(envelope);
                    response = Invoke(envelope);
                    if (response is not ServiceFault && !OmitEnvelope)
                    {
                        // like the server, also if the version changed since it was accepted
                        response = new SessionlessInvokeResponse(response, envelope.UrisVersion != Version);
                    }
                    message = Encode(response, m_context);
                    message = Tamper?.Invoke(message) ?? message;
                }

                if (m_encoding == RequestEncoding.Json)
                {
                    return ServiceResponseDecoder.FromJson(message, ClientContext);
                }
                using var stream = new MemoryStream(message);
                return ServiceResponseDecoder.FromBinary(stream, ClientContext);
            }

            private IServiceResponse Invoke(SessionlessInvokeRequest envelope)
            {
                StatusCode refused = Refuse?.Invoke(envelope) ?? StatusCodes.Good;
                if (StatusCode.IsBad(refused))
                {
                    return Refusals switch
                    {
                        RefusalKind.Fault => Fault(refused),
                        RefusalKind.Error => throw new ServiceResultException(refused),
                        _ => throw new ServiceResultException(new ServiceResult(
                            StatusCodes.BadSecureChannelClosed, new ServiceResult(refused)))
                    };
                }
                if (envelope.UrisVersion != 0 && envelope.UrisVersion != Version)
                {
                    return Fault(StatusCodes.BadInvalidArgument);
                }
                if (envelope.Request is not ReadRequest read ||
                    read.NodesToRead[0].NodeId != VariableIds.Server_UrisVersion)
                {
                    return Handler(envelope.Request!);
                }
                var version = new Variant(Version);
                AfterVersionRead?.Invoke();
                return new ReadResponse
                {
                    Results =
                    [
                        HasVersion ? new DataValue(version) : DataValue.FromStatusCode(StatusCodes.BadNodeIdUnknown),
                        new DataValue(new Variant(m_context.NamespaceUris.ToArrayOf())),
                        new DataValue(new Variant(m_context.ServerUris.ToArrayOf()))
                    ]
                };
            }

            private byte[] Encode(IEncodeable message, IServiceMessageContext context)
            {
                if (m_encoding == RequestEncoding.Binary)
                {
                    return BinaryEncoder.EncodeMessage(message, context);
                }
                using var stream = new MemoryStream();
                using (var encoder = new JsonEncoder(stream, context, JsonEncoderOptions.Compact))
                {
                    encoder.EncodeMessage(message, message.TypeId);
                }
                return stream.ToArray();
            }

            private readonly RequestEncoding m_encoding;
            private readonly ServiceMessageContext m_context;
            private readonly System.Threading.Lock m_lock = new();
        }
    }
}
