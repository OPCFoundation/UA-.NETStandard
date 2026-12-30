// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Buffers;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Bindings;
using Opc.Ua.Identity;
using Opc.Ua.Lds.Server;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;
using Quickstarts.ReferenceServer;

namespace Opc.Ua.Server.Tests.Compliance
{
    /// <summary>
    /// Session Sessionless Invocation test cases for the SessionlessInvoke envelope
    /// (OPC 10000-4 §6.3.2). The messages are encoded, dispatched by the endpoint of the
    /// server and decoded again.
    /// </summary>
    public partial class CoreServicesComplianceTests
    {
        private const string UnknownUri = "urn:sessionless:unknown";

        /// <summary>
        /// Version 0: the namespaceUris and serverUris define the indexes of the request,
        /// and the response lists those its own indexes refer to.
        /// </summary>
        [TestCase(RequestEncoding.Binary)]
        [TestCase(RequestEncoding.Json)]
        [Property("Compliance", "Session Sessionless Invocation | 020")]
        public async Task SessionlessInvokeResolvesTheUrisOfTheRequestAsync(RequestEncoding encoding)
        {
            await WithSessionlessAsync(async header =>
            {
                // the server uses another index for the namespace than the request
                ushort index = (ushort)(m_ns + 1);
                string?[] namespaceUris = [.. Enumerable.Repeat(UnknownUri, m_ns), Ns];
                var nodeId = new NodeId("Scalar_Static_Int32", index);
                SessionlessInvokeRequest request = Envelope(
                    header, 0, Read(nodeId, Attributes.BrowseName), Read(nodeId, Attributes.NodeId));
                request.NamespaceUris = namespaceUris;
                request.ServerUris = ["urn:sessionless:server"];

                SessionlessInvokeResponse response = await InvokeEnvelopeAsync(request, encoding: encoding)
                    .ConfigureAwait(false);

                Assert.That(
                    response.NamespaceUris.ToArray(),
                    Is.EqualTo(m_server.CurrentInstance.NamespaceUris.ToArray().Skip(1)));
                Assert.That(
                    response.ServerUris.ToArray(),
                    Is.EqualTo(m_server.CurrentInstance.ServerUris.ToArray().Skip(1)));
                ArrayOf<DataValue> results = ((ReadResponse)response.Response).Results;
                Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(results[0].WrappedValue.TryGetValue(out QualifiedName browseName), Is.True);
                Assert.That(browseName.Name, Is.EqualTo("Scalar_Static_Int32"));
                Assert.That(results[1].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(results[1].WrappedValue.TryGetValue(out NodeId readId), Is.True);
                Assert.That(response.NamespaceUris[readId.NamespaceIndex - 1], Is.EqualTo(Ns));
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// The current urisVersion is read from the server and accepted; the response then
        /// lists no URIs.
        /// </summary>
        [TestCase(RequestEncoding.Binary)]
        [TestCase(RequestEncoding.Json)]
        [Property("Compliance", "Session Sessionless Invocation | 022")]
        public async Task SessionlessInvokeWithTheCurrentUrisVersionIsAcceptedAsync(RequestEncoding encoding)
        {
            await WithSessionlessAsync(async header =>
            {
                uint urisVersion = await ReadUrisVersionAsync(header).ConfigureAwait(false);

                SessionlessInvokeResponse response = await InvokeEnvelopeAsync(
                    Envelope(header, urisVersion, Read(N("Scalar_Static_Int32"), Attributes.BrowseName)),
                    encoding: encoding).ConfigureAwait(false);

                AssertGood(response);
                Assert.That(response.NamespaceUris.Count, Is.Zero);
                Assert.That(response.ServerUris.Count, Is.Zero);
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// The namespaceUris are ignored if the urisVersion is given: the indexes are those
        /// of the server, whatever the list says.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        [Property("Compliance", "Session Sessionless Invocation | 026")]
        public async Task SessionlessInvokeWithAUrisVersionIgnoresTheNamespaceUrisAsync(bool differentUris)
        {
            await WithSessionlessAsync(async header =>
            {
                SessionlessInvokeRequest request = Envelope(
                    header,
                    await ReadUrisVersionAsync(header).ConfigureAwait(false),
                    Read(N("Scalar_Static_Int32"), Attributes.BrowseName));
                request.NamespaceUris = differentUris
                    ? Enumerable.Repeat<string?>(UnknownUri, m_ns + 1).ToArray()
                    : [];

                AssertGood(await InvokeEnvelopeAsync(request).ConfigureAwait(false));
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// The serverUris are ignored if the urisVersion is given.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        [Property("Compliance", "Session Sessionless Invocation | 027")]
        public async Task SessionlessInvokeWithAUrisVersionIgnoresTheServerUrisAsync(bool differentUris)
        {
            await WithSessionlessAsync(async header =>
            {
                SessionlessInvokeRequest request = Envelope(
                    header,
                    await ReadUrisVersionAsync(header).ConfigureAwait(false),
                    Read(N("Scalar_Static_Int32"), Attributes.BrowseName));
                request.ServerUris = differentUris ? [UnknownUri, UnknownUri] : [];

                AssertGood(await InvokeEnvelopeAsync(request).ConfigureAwait(false));
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// The Discovery and Session services work as usual, but not in the envelope, with
        /// valid and with invalid parameters.
        /// </summary>
        [Test]
        [Property("Compliance", "Session Sessionless Invocation | Err-001")]
        [Property("Compliance", "Session Sessionless Invocation | Err-002")]
        [Property("Compliance", "Session Sessionless Invocation | Err-004")]
        [Property("Compliance", "Session Sessionless Invocation | Err-005")]
        public async Task SessionlessInvokeRefusesDiscoveryAndSessionServicesAsync()
        {
            SecureChannelContext none = NoneChannel("SessionlessInvokeUsual");
            string endpointUrl = none.EndpointDescription!.EndpointUrl!;
            CreateSessionRequest CreateSession()
            {
                return new CreateSessionRequest
                {
                    ClientDescription = ClientDescription(),
                    EndpointUrl = endpointUrl,
                    SessionName = "SessionlessInvoke",
                    RequestedSessionTimeout = ServerFixtureUtils.DefaultSessionTimeout
                };
            }

            // the usual calls are valid
            AssertGood(await InvokeAsync(new FindServersRequest { EndpointUrl = endpointUrl }, none)
                .ConfigureAwait(false));
            AssertGood(await InvokeAsync(new GetEndpointsRequest { EndpointUrl = endpointUrl }, none)
                .ConfigureAwait(false));
            var created = (CreateSessionResponse)AssertGood(
                await InvokeAsync(CreateSession(), none).ConfigureAwait(false));
            ActivateSessionRequest ActivateSession()
            {
                return new ActivateSessionRequest
                {
                    RequestHeader = new RequestHeader { AuthenticationToken = created.AuthenticationToken },
                    UserIdentityToken = new ExtensionObject(
                        new AnonymousIdentityToken { PolicyId = AnonymousPolicyId() })
                };
            }
            AssertGood(await InvokeAsync(ActivateSession(), none).ConfigureAwait(false));

            await WithSessionlessAsync(async _ =>
            {
                (string Case, IServiceRequest Request)[] requests =
                [
                    ("Err-001 valid", new FindServersRequest { EndpointUrl = endpointUrl }),
                    ("Err-001 invalid", new FindServersRequest { EndpointUrl = "invalid", ServerUris = [null!] }),
                    ("Err-002 valid", new GetEndpointsRequest { EndpointUrl = endpointUrl }),
                    ("Err-002 invalid", new GetEndpointsRequest { EndpointUrl = "invalid", ProfileUris = [null!] }),
                    ("Err-004 valid", CreateSession()),
                    ("Err-004 invalid", new CreateSessionRequest { RequestedSessionTimeout = -1 }),
                    ("Err-005 valid", ActivateSession()),
                    ("Err-005 invalid", new ActivateSessionRequest())
                ];
                foreach ((string name, IServiceRequest request) in requests)
                {
                    await AssertUnsupportedAsync(m_server, name, request).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);

            AssertGood(await InvokeAsync(
                new CloseSessionRequest
                {
                    RequestHeader = new RequestHeader { AuthenticationToken = created.AuthenticationToken },
                    DeleteSubscriptions = true
                },
                none).ConfigureAwait(false));
        }

        /// <summary>
        /// A discovery server that registers servers does not do it in the envelope, and the
        /// refused request registers nothing. Neither does the reference server.
        /// </summary>
        [Test]
        [Property("Compliance", "Session Sessionless Invocation | Err-003")]
        public async Task SessionlessInvokeRefusesRegisterServerAsync()
        {
            static RegisterServerRequest Register(string? serverUri)
            {
                return new RegisterServerRequest
                {
                    Server = new RegisteredServer
                    {
                        ServerUri = serverUri,
                        ServerNames = [new LocalizedText("en-US", "SessionlessInvoke")],
                        ServerType = ApplicationType.Server,
                        DiscoveryUrls = ["opc.tcp://localhost:4841"],
                        IsOnline = true
                    }
                };
            }

            var fixture = new ServerFixture<LdsServer>(t => new LdsServer(t))
            {
                AutoAccept = true,
                AllNodeManagers = false,
                OperationLimits = false
            };
            string pkiRoot = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            await fixture.LoadConfigurationAsync(pkiRoot).ConfigureAwait(false);
            LdsServer lds = await fixture.StartAsync().ConfigureAwait(false);
            try
            {
                using Certificate certificate = CreateCertificate("urn:sessionless:registered");
                SecureChannelContext channel = EncryptedChannel(
                    "SessionlessInvokeRegister", certificate.RawData);
                await AssertUnsupportedAsync(lds, "valid", Register("urn:sessionless:registered"))
                    .ConfigureAwait(false);
                await AssertUnsupportedAsync(lds, "invalid", Register(null)).ConfigureAwait(false);
                Assert.That(lds.RegistrationStore.Snapshot(), Is.Empty);

                AssertGood(await InvokeAsync(
                    Register("urn:sessionless:registered"), channel, server: lds).ConfigureAwait(false));
                Assert.That(lds.RegistrationStore.Snapshot(), Is.Not.Empty);
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
                if (Directory.Exists(pkiRoot))
                {
                    Directory.Delete(pkiRoot, true);
                }
            }

            await WithSessionlessAsync(async _ =>
            {
                await AssertUnsupportedAsync(m_server, "valid", Register("urn:sessionless:registered"))
                    .ConfigureAwait(false);
                await AssertUnsupportedAsync(m_server, "invalid", Register(null)).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// The services that need a session are refused in the envelope, also with the token
        /// of a session, and so is a service that does not exist.
        /// </summary>
        [Test]
        [Property("Compliance", "Session Sessionless Invocation | 019")]
        [Property("Compliance", "Session Sessionless Invocation | 024")]
        public async Task SessionlessInvokeRefusesServicesThatNeedASessionAsync()
        {
            IServiceRequest[] requests =
            [
                new CloseSessionRequest { DeleteSubscriptions = true },
                new CancelRequest(),
                new RegisterNodesRequest { NodesToRegister = [ObjectIds.Server] },
                new UnregisterNodesRequest { NodesToUnregister = [ObjectIds.Server] },
                new CreateMonitoredItemsRequest(),
                new ModifyMonitoredItemsRequest(),
                new SetMonitoringModeRequest(),
                new SetTriggeringRequest(),
                new DeleteMonitoredItemsRequest(),
                new CreateSubscriptionRequest { RequestedPublishingInterval = 100, PublishingEnabled = true },
                new ModifySubscriptionRequest(),
                new SetPublishingModeRequest(),
                new PublishRequest(),
                new RepublishRequest(),
                new TransferSubscriptionsRequest(),
                new DeleteSubscriptionsRequest()
            ];
            await WithSessionlessAsync(async _ =>
            {
                foreach (IServiceRequest request in requests)
                {
                    await AssertUnsupportedAsync(m_server, request.GetType().Name, request).ConfigureAwait(false);
                    request.RequestHeader = CoreUtils.Clone(m_session.Header)!;
                    await AssertUnsupportedAsync(m_server, request.GetType().Name, request).ConfigureAwait(false);
                }

                SessionlessInvokeRequest unknown = Envelope(
                    new RequestHeader(), 0, Read(ObjectIds.Server, Attributes.BrowseName));
                foreach (uint serviceId in new[] { uint.MaxValue, 0u, DataTypes.SessionlessInvokeRequestType })
                {
                    unknown.ServiceId = serviceId;
                    AssertFault(
                        await InvokeAsync(unknown).ConfigureAwait(false),
                        StatusCodes.BadServiceUnsupported,
                        serviceId.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
            }).ConfigureAwait(false);

            // the session the tokens named still works
            AssertGood(await InvokeAsync(
                new ReadRequest
                {
                    RequestHeader = CoreUtils.Clone(m_session.Header)!,
                    NodesToRead = [Read(ObjectIds.Server, Attributes.BrowseName)]
                },
                m_session.Channel).ConfigureAwait(false));
        }

        /// <summary>
        /// The envelope is refused on a channel that does not encrypt, although the same
        /// server accepts an anonymous session-less request without the envelope there.
        /// </summary>
        [TestCase(MessageSecurityMode.None)]
        [TestCase(MessageSecurityMode.Sign)]
        [Property("Compliance", "Session Sessionless Invocation | Err-022")]
        [Property("Compliance", "Session Sessionless Invocation | 017")]
        [Property("Compliance", "Session Sessionless Invocation | 018")]
        public async Task SessionlessInvokeNeedsAnEncryptedChannelAsync(MessageSecurityMode securityMode)
        {
            SecureChannelContext channel = EncryptedChannel("SessionlessInvokeUnencrypted", securityMode);
            await WithSessionlessAsync(async header =>
            {
                ReadValueId read = Read(N("Scalar_Static_Int32"), Attributes.BrowseName);
                AssertGood(await InvokeAsync(
                    new ReadRequest { RequestHeader = header, NodesToRead = [read] }, channel)
                    .ConfigureAwait(false));

                AssertFault(
                    await InvokeAsync(Envelope(header, 0, read), channel).ConfigureAwait(false),
                    StatusCodes.BadSecurityModeInsufficient);
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// A urisVersion that was valid until the server added a namespace, and one the
        /// server never had, are refused.
        /// </summary>
        /// <remarks>
        /// The behaviour of Session Sessionless Invocation Err-024, except for the result: the
        /// StatusCodes of OPC 10000-6 assign no value to Bad_VersionTimeInvalid.
        /// </remarks>
        [Test]
        public async Task SessionlessInvokeWithAnotherUrisVersionIsRefusedAsync()
        {
            await WithSessionlessAsync(async header =>
            {
                ReadValueId read = Read(N("Scalar_Static_Int32"), Attributes.BrowseName);
                uint oldVersion = await ReadUrisVersionAsync(header).ConfigureAwait(false);
                AssertGood(await InvokeEnvelopeAsync(Envelope(header, oldVersion, read)).ConfigureAwait(false));

                m_server.CurrentInstance.NamespaceUris.GetIndexOrAppend("urn:sessionless:added");

                header.ReturnDiagnostics = (uint)DiagnosticsMasks.ServiceAll;
                IServiceResponse refused = await InvokeAsync(Envelope(header, oldVersion, read))
                    .ConfigureAwait(false);
                AssertFault(refused, StatusCodes.BadInvalidArgument);
                Assert.That(
                    string.Join("|", refused.ResponseHeader.StringTable.ToArray()!),
                    Does.Contain("Bad_VersionTimeInvalid"));
                uint current = await ReadUrisVersionAsync(header).ConfigureAwait(false);
                Assert.That(current, Is.GreaterThan(oldVersion));
                AssertGood(await InvokeEnvelopeAsync(Envelope(header, current, read)).ConfigureAwait(false));
                foreach (uint invalid in new[] { 1u, current + 1, uint.MaxValue })
                {
                    AssertFault(
                        await InvokeAsync(Envelope(header, invalid, read)).ConfigureAwait(false),
                        StatusCodes.BadInvalidArgument);
                }
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// A namespace that is published while the request is validated changes what its indexes
        /// mean, so the version is checked against the tables the request runs with.
        /// </summary>
        [Test]
        public async Task SessionlessInvokeVersionIsThatOfTheTablesTheRequestRunsWithAsync()
        {
            var factory = new PublishingSessionManagerFactory();
            var fixture = new ServerFixture<ReferenceServer>(
                t => new ReferenceServer(t) { SessionManagerFactory = factory })
            {
                AutoAccept = true,
                SecurityNone = true
            };
            ReferenceServer server = await fixture.StartAsync().ConfigureAwait(false);
            try
            {
                PublishingSessionManager manager = factory.Manager!;
                manager.SessionlessInvocation = new SessionlessInvocationOptions
                {
                    AllowAnonymous = true,
                    MaxConcurrentRequests = 1
                };
                ReadValueId read = Read(ObjectIds.Server, Attributes.BrowseName);
                uint version = CurrentUrisVersion(server);
                var header = new RequestHeader { Timestamp = DateTimeUtc.Now, TimeoutHint = 30000 };
                AssertGood(await InvokeAsync(Envelope(header, version, read), server: server).ConfigureAwait(false));

                manager.NamespaceToPublish = "urn:sessionless:published";
                AssertFault(
                    await InvokeAsync(Envelope(header, version, read), server: server).ConfigureAwait(false),
                    StatusCodes.BadInvalidArgument);

                // the refused request is no longer in the budget
                Assert.That(manager.NamespaceToPublish, Is.Null);
                version = CurrentUrisVersion(server);
                AssertGood(await InvokeAsync(Envelope(header, version, read), server: server).ConfigureAwait(false));
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// The NodeManagement Services wait until no other change of the address space runs,
        /// and capture the tables they run with after that, so they check the version again.
        /// A namespace that is published during the wait changes nothing for version 0, and a
        /// version of older tables is refused.
        /// </summary>
        [Test]
        public async Task SessionlessInvokeVersionIsCheckedAfterTheWaitOfNodeManagementAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            IServerInternal server = m_server.CurrentInstance;
            IMasterNodeManager nodeManager = server.NodeManager;
            uint version = CurrentUrisVersion(m_server);
            // an item without a parent is refused before the wait
            var node = new AddNodesItem
            {
                ParentNodeId = N("Unknown_Parent"),
                ReferenceTypeId = ReferenceTypeIds.Organizes,
                BrowseName = new QualifiedName("Unknown_Child", m_ns),
                NodeClass = NodeClass.Object,
                TypeDefinition = ObjectTypeIds.BaseObjectType
            };
            Func<OperationContext, Task<int>>[] services =
            [
                async context => (await nodeManager.AddNodesAsync(
                    context, [node]).ConfigureAwait(false)).results.Count,
                async context => (await nodeManager.DeleteNodesAsync(
                    context, [new DeleteNodesItem()]).ConfigureAwait(false)).results.Count,
                async context => (await nodeManager.AddReferencesAsync(
                    context, [new AddReferencesItem()]).ConfigureAwait(false)).results.Count,
                async context => (await nodeManager.DeleteReferencesAsync(
                    context, [new DeleteReferencesItem()]).ConfigureAwait(false)).results.Count
            ];

            foreach (Func<OperationContext, Task<int>> service in services)
            {
                foreach (uint? accepted in new uint?[] { null, 0u, version })
                {
                    Assert.That(await service(Context(accepted)).ConfigureAwait(false), Is.EqualTo(1));
                }
            }

            // the services wait for the decision about another change, which adds a namespace
            const string namespaceUri = "urn:sessionless:published-during-the-wait";
            await using IPreparedChanges change = await m_server.NodeManagerLifecycle.PrepareAsync(
                [LifecycleChange.Add(new EmptyNodeManagerFactory(namespaceUri))],
                timeout.Token).ConfigureAwait(false);
            var deciding = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var decide = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<LifecycleResult> commit = change.CommitAsync(
                async token =>
                {
                    deciding.TrySetResult(true);
                    await decide.Task.WaitAsync(token).ConfigureAwait(false);
                },
                timeout.Token).AsTask();
            Task<int>[] ofOlderTables;
            Task<int>[] ofTheirOwnUris;
            try
            {
                await deciding.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                version = CurrentUrisVersion(m_server);
                ofOlderTables = [.. services.Select(service => service(Context(version)))];
                ofTheirOwnUris = [.. services.Select(service => service(Context(0u)))];
                Assert.That(
                    ofOlderTables.Concat(ofTheirOwnUris).Select(response => response.IsCompleted),
                    Is.All.False);
                Assert.That(server.NamespaceUris.GetIndex(namespaceUri), Is.EqualTo(-1));
            }
            finally
            {
                decide.TrySetResult(true);
            }
            await commit.WaitAsync(timeout.Token).ConfigureAwait(false);
            Assert.That(server.NamespaceUris.GetIndex(namespaceUri), Is.GreaterThan(0));

            foreach (Task<int> response in ofOlderTables)
            {
                ServiceResultException? refused = await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await response.WaitAsync(timeout.Token).ConfigureAwait(false));
                Assert.That(refused!.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument));
            }
            foreach (Task<int> response in ofTheirOwnUris)
            {
                Assert.That(await response.WaitAsync(timeout.Token).ConfigureAwait(false), Is.EqualTo(1));
            }
            Assert.That(
                await services[0](Context(CurrentUrisVersion(m_server))).ConfigureAwait(false), Is.EqualTo(1));

            await m_server.NodeManagerLifecycle.ApplyAsync(
                [LifecycleChange.Remove(change.Slots[0])]).ConfigureAwait(false);

            OperationContext Context(uint? urisVersion)
            {
                return new OperationContext(
                    new RequestHeader(),
                    EncryptedChannel("SessionlessNodeManagement").ForRequest(default, urisVersion),
                    RequestType.AddNodes,
                    RequestLifetime.None,
                    new UserIdentity());
            }
        }

        /// <summary>
        /// Version 0 with URIs the server does not know: the service succeeds, and only the
        /// operations that use them fail.
        /// </summary>
        [TestCase(RequestEncoding.Binary)]
        [TestCase(RequestEncoding.Json)]
        [Property("Compliance", "Session Sessionless Invocation | Err-025")]
        public async Task SessionlessInvokeWithUnknownUrisReturnsBadOperationResultsAsync(RequestEncoding encoding)
        {
            await WithSessionlessAsync(async header =>
            {
                // the unknown URI has the index the server uses for the namespace of the node,
                // the last index is not in the list at all
                SessionlessInvokeRequest request = Envelope(
                    header,
                    0,
                    Read(N("Scalar_Static_Int32"), Attributes.BrowseName),
                    Read(new NodeId("Scalar_Static_Int32", (ushort)(m_ns + 1)), Attributes.BrowseName),
                    Read(ObjectIds.Server, Attributes.BrowseName));
                request.NamespaceUris = Enumerable.Repeat<string?>(UnknownUri, m_ns).ToArray();
                request.ServerUris = [UnknownUri];

                SessionlessInvokeResponse response = await InvokeEnvelopeAsync(request, encoding: encoding)
                    .ConfigureAwait(false);

                Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
                ArrayOf<DataValue> results = ((ReadResponse)response.Response).Results;
                Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
                Assert.That(results[1].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
                Assert.That(results[2].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(response.NamespaceUris.ToArray(), Has.No.Member(UnknownUri));
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// The server cannot translate the indexes in a structure of a type it does not know: it
        /// refuses to store them, unless they are its own.
        /// </summary>
        [Test]
        public async Task SessionlessInvokeRefusesStructuresItCannotTranslateAsync()
        {
            await WithSessionlessAsync(async header =>
            {
                string?[] uris = m_server.CurrentInstance.NamespaceUris.ToArray().Skip(1).ToArray();
                string?[] serverUris = m_server.CurrentInstance.ServerUris.ToArray().Skip(1).ToArray();
                SessionlessInvokeRequest request = Envelope(
                    new WriteRequest
                    {
                        RequestHeader = CoreUtils.Clone(header)!,
                        NodesToWrite =
                        [
                            new WriteValue
                            {
                                NodeId = new NodeId(85),
                                AttributeId = Attributes.Value,
                                Value = new DataValue(new Variant(new ExtensionObject(
                                    new ExpandedNodeId(987654u),
                                    new byte[] { 1, 2, 3 }.ToByteString())))
                            }
                        ]
                    },
                    0);

                request.ServerUris = serverUris;
                request.NamespaceUris = Enumerable.Reverse(uris).ToArray();
                AssertFault(
                    await InvokeAsync(request).ConfigureAwait(false),
                    StatusCodes.BadDataTypeIdUnknown);

                // one URI less: its index could be in the structure
                request.NamespaceUris = uris.Take(uris.Length - 1).ToArray();
                AssertFault(
                    await InvokeAsync(request).ConfigureAwait(false),
                    StatusCodes.BadDataTypeIdUnknown);

                request.NamespaceUris = uris;
                SessionlessInvokeResponse response = await InvokeEnvelopeAsync(request).ConfigureAwait(false);
                Assert.That(((WriteResponse)response.Response).Results.Count, Is.EqualTo(1));
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// A body that is not the request of the serviceId is an invalid argument.
        /// </summary>
        [Test]
        [Property("Compliance", "Session Sessionless Invocation | 025")]
        public async Task SessionlessInvokeWithABodyOfAnotherServiceIsRefusedAsync()
        {
            await WithSessionlessAsync(async header =>
            {
                SessionlessInvokeRequest request = Envelope(
                    header, 0, Read(ObjectIds.Server, Attributes.BrowseName));

                // more bytes than the request of the service has
                request.ServiceId = DataTypes.QueryNextRequest;
                AssertFault(
                    await InvokeAsync(request).ConfigureAwait(false),
                    StatusCodes.BadInvalidArgument);

                // fewer bytes
                request.Request = new QueryNextRequest { RequestHeader = header };
                request.ServiceId = DataTypes.HistoryReadRequest;
                AssertFault(
                    await InvokeAsync(request).ConfigureAwait(false),
                    StatusCodes.BadInvalidArgument);
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// The envelope is refused unless the server enables session-less invocation, also
        /// with the token of a session.
        /// </summary>
        [Test]
        public async Task SessionlessInvokeIsRefusedUnlessEnabledAsync()
        {
            Assert.That(
                ((SessionManager)m_server.CurrentInstance.SessionManager).SessionlessInvocation, Is.Null);
            ReadValueId read = Read(ObjectIds.Server, Attributes.BrowseName);

            foreach (SecureChannelContext channel in new[] { EncryptedChannel("SessionlessInvokeOff"), m_session.Channel })
            {
                AssertFault(
                    await InvokeAsync(Envelope(new RequestHeader(), 0, read), channel).ConfigureAwait(false),
                    StatusCodes.BadServiceUnsupported);
                AssertFault(
                    await InvokeAsync(Envelope(m_session.Header, 0, read), channel).ConfigureAwait(false),
                    StatusCodes.BadServiceUnsupported);
            }
        }

        /// <summary>
        /// A refused envelope counts as a rejected request, like one without the envelope.
        /// </summary>
        [Test]
        public async Task SessionlessInvokeThatIsRefusedIsCountedAsync()
        {
            uint Rejected()
            {
                uint count = 0;
                m_server.CurrentInstance.UpdateServerDiagnostics(diagnostics =>
                    count = diagnostics.RejectedRequestsCount);
                return count;
            }

            await WithSessionlessAsync(async header =>
            {
                uint requests = Rejected();
                AssertFault(
                    await InvokeAsync(
                        Envelope(header, 0, Read(ObjectIds.Server, Attributes.BrowseName)),
                        NoneChannel("SessionlessInvokeCounted")).ConfigureAwait(false),
                    StatusCodes.BadSecurityModeInsufficient);
                Assert.That(Rejected(), Is.EqualTo(requests + 1));

                // a service that needs a session
                AssertFault(
                    await InvokeAsync(Envelope(new CreateSubscriptionRequest { RequestHeader = header }, 0))
                        .ConfigureAwait(false),
                    StatusCodes.BadServiceUnsupported);
                Assert.That(Rejected(), Is.EqualTo(requests + 2));
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// The token of a session is not accepted in the envelope, not even on the channel
        /// of the session: the envelope never runs as a session.
        /// </summary>
        [Test]
        public async Task SessionlessInvokeNeverRunsAsASessionAsync()
        {
            ComplianceSession session = await OpenAsync(
                "SessionlessInvokeToken", securityMode: MessageSecurityMode.SignAndEncrypt).ConfigureAwait(false);
            try
            {
                await WithSessionlessAsync(async _ =>
                {
                    AssertFault(
                        await InvokeAsync(
                            Envelope(session.Header, 0, Read(ObjectIds.Server, Attributes.BrowseName)),
                            session.Channel).ConfigureAwait(false),
                        StatusCodes.BadSessionIdInvalid);
                }).ConfigureAwait(false);
            }
            finally
            {
                await session.CloseAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// An anonymous envelope needs the option, and the permissions of the anonymous user
        /// are checked. An access token gives the envelope its identity and roles.
        /// </summary>
        [Test]
        public async Task SessionlessInvokeChecksIdentityAndPermissionsAsync()
        {
            const string token = "sessionless.invoke.token";
            ReadValueId restricted = Read(
                N("AccessRights_RolePermissions_AuthenticatedUser"), Attributes.Value);
            var authenticator = new TokenAuthenticator(token);
            m_server.CurrentInstance.IdentityRegistry.Register(authenticator);
            try
            {
                await WithSessionlessAsync(async header =>
                {
                    var manager = (SessionManager)m_server.CurrentInstance.SessionManager;
                    uint version = await ReadUrisVersionAsync(header).ConfigureAwait(false);

                    SessionlessInvokeResponse anonymous = await InvokeEnvelopeAsync(
                        Envelope(header, version, restricted)).ConfigureAwait(false);
                    Assert.That(
                        ((ReadResponse)anonymous.Response).Results[0].StatusCode,
                        Is.EqualTo(StatusCodes.BadUserAccessDenied));

                    // an anonymous request needs the certificate of the client on the channel
                    AssertFault(
                        await InvokeAsync(
                            Envelope(header, version, restricted),
                            EncryptedChannel("NoCertificate", clientCertificate: null)).ConfigureAwait(false),
                        StatusCodes.BadSecurityChecksFailed);

                    manager.SessionlessInvocation = new SessionlessInvocationOptions();
                    AssertFault(
                        await InvokeAsync(Envelope(header, version, restricted)).ConfigureAwait(false),
                        StatusCodes.BadIdentityTokenInvalid);

                    // the identity is checked before the version is: a caller without one
                    // learns nothing about the tables
                    AssertFault(
                        await InvokeAsync(Envelope(header, 1, restricted)).ConfigureAwait(false),
                        StatusCodes.BadIdentityTokenInvalid);

                    var withToken = new RequestHeader { AuthenticationToken = new NodeId(token, 0) };
                    SessionlessInvokeResponse authenticated = await InvokeEnvelopeAsync(
                        Envelope(withToken, version, restricted)).ConfigureAwait(false);
                    Assert.That(
                        ((ReadResponse)authenticated.Response).Results[0].StatusCode,
                        Is.EqualTo(StatusCodes.Good));

                    var unknownToken = new RequestHeader { AuthenticationToken = new NodeId("unknown", 0) };
                    AssertFault(
                        await InvokeAsync(Envelope(unknownToken, version, restricted)).ConfigureAwait(false),
                        StatusCodes.BadIdentityTokenRejected);
                }).ConfigureAwait(false);
            }
            finally
            {
                m_server.CurrentInstance.IdentityRegistry.Unregister(authenticator);
            }
        }

        /// <summary>
        /// Envelopes run in the budget of the session-less requests.
        /// </summary>
        [Test]
        public async Task SessionlessInvokeRunsInTheBudgetOfSessionlessRequestsAsync()
        {
            const string token = "sessionless.invoke.budget";
            var authenticator = new TokenAuthenticator(token) { Hold = true };
            m_server.CurrentInstance.IdentityRegistry.Register(authenticator);
            try
            {
                await WithSessionlessAsync(async _ =>
                {
                    ((SessionManager)m_server.CurrentInstance.SessionManager).SessionlessInvocation =
                        new SessionlessInvocationOptions { MaxConcurrentRequests = 1 };
                    var header = new RequestHeader { AuthenticationToken = new NodeId(token, 0) };
                    ReadValueId read = Read(ObjectIds.Server, Attributes.BrowseName);

                    // without the budget the second request waits for the release, too
                    var deadline = TimeSpan.FromSeconds(30);
                    Task<IServiceResponse> held = InvokeAsync(Envelope(header, 0, read));
                    await authenticator.Held.WaitAsync(deadline).ConfigureAwait(false);
                    AssertFault(
                        await InvokeAsync(Envelope(header, 0, read)).WaitAsync(deadline).ConfigureAwait(false),
                        StatusCodes.BadServerTooBusy);

                    authenticator.Release();
                    AssertGood(await held.WaitAsync(deadline).ConfigureAwait(false));
                    AssertGood(await InvokeAsync(Envelope(header, 0, read))
                        .WaitAsync(deadline).ConfigureAwait(false));
                }).ConfigureAwait(false);
            }
            finally
            {
                authenticator.Release();
                m_server.CurrentInstance.IdentityRegistry.Unregister(authenticator);
            }
        }

        /// <summary>
        /// The session manager refuses a service that needs a session for a request that came
        /// in an envelope, also with the token of a session.
        /// </summary>
        [Test]
        public async Task SessionlessInvokeIsCheckedBySessionManagerAsync()
        {
            await WithSessionlessAsync(async header =>
            {
                var manager = (SessionManager)m_server.CurrentInstance.SessionManager;
                foreach (RequestHeader requestHeader in new[] { header, CoreUtils.Clone(m_session.Header)! })
                {
                    using var lifetime = new RequestLifetime();
                    await Assert.ThatAsync(
                        async () => await manager.ValidateRequestAsync(
                            requestHeader,
                            m_session.Channel.ForRequest(default, sessionlessInvokeUrisVersion: 0),
                            RequestType.CreateSubscription,
                            lifetime)
                            .ConfigureAwait(false),
                        Throws.TypeOf<ServiceResultException>()
                            .With.Property(nameof(ServiceResultException.StatusCode))
                            .EqualTo(StatusCodes.BadServiceUnsupported)).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// The localeIds of the envelope select the language of the response.
        /// </summary>
        [Test]
        public async Task SessionlessInvokeUsesTheLocaleIdsAsync()
        {
            NodeId nodeId = N("Scalar_Static_LocalizedText");
            await WithSessionlessAsync(async header =>
            {
                var manager = (SessionManager)m_server.CurrentInstance.SessionManager;
                // more than a session keeps, and a null entry
                SecureChannelContext channel = EncryptedChannel("SessionlessInvokeLocales").ForRequest(
                    [null, "de-DE", .. Enumerable.Repeat<string?>("en-US", 1000)],
                    sessionlessInvokeUrisVersion: 0);
                using (var lifetime = new RequestLifetime())
                using (OperationContext context = await manager.ValidateRequestAsync(
                    header, channel, RequestType.Read, lifetime)
                    .ConfigureAwait(false))
                {
                    Assert.That(context.Session, Is.Null);
                    Assert.That(context.PreferredLocales[0], Is.EqualTo("de-DE"));
                    Assert.That(context.PreferredLocales.Count, Is.EqualTo(64));
                }

                SessionlessInvokeRequest request = Envelope(header, 0, Read(nodeId, Attributes.DisplayName));
                request.NamespaceUris = m_server.CurrentInstance.NamespaceUris.ToArray().Skip(1).ToArray<string?>();
                request.LocaleIds = ["de-DE", null];
                AssertGood(await InvokeEnvelopeAsync(request).ConfigureAwait(false));
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// The RequestHandle comes back in the response and in every fault.
        /// </summary>
        [Test]
        public async Task SessionlessInvokeReturnsTheRequestHandleAsync()
        {
            await WithSessionlessAsync(async header =>
            {
                header.RequestHandle = 4711;
                ReadValueId read = Read(ObjectIds.Server, Attributes.BrowseName);

                IServiceResponse response = await InvokeAsync(Envelope(header, 0, read)).ConfigureAwait(false);
                Assert.That(response.ResponseHeader.RequestHandle, Is.EqualTo(4711));
                response = await InvokeAsync(Envelope(header, 1, read)).ConfigureAwait(false);
                AssertFault(response, StatusCodes.BadInvalidArgument);
                Assert.That(response.ResponseHeader.RequestHandle, Is.EqualTo(4711));
                response = await InvokeAsync(Envelope(new PublishRequest { RequestHeader = header }, 0))
                    .ConfigureAwait(false);
                AssertFault(response, StatusCodes.BadServiceUnsupported);
                Assert.That(response.ResponseHeader.RequestHandle, Is.EqualTo(4711));
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// The envelope over a real opc.tcp connection: accepted on an encrypted channel,
        /// refused on one without security.
        /// </summary>
        [TestCase(MessageSecurityMode.SignAndEncrypt)]
        [TestCase(MessageSecurityMode.None)]
        public async Task SessionlessInvokeWorksOverTcpAsync(MessageSecurityMode securityMode)
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            EndpointDescription endpoint = m_server.GetEndpoints().Find(e =>
                e.TransportProfileUri == Profiles.UaTcpTransport &&
                e.SecurityMode == securityMode &&
                e.SecurityPolicyUri == (securityMode == MessageSecurityMode.None
                    ? SecurityPolicies.None
                    : SecurityPolicies.Basic256Sha256))
                ?? throw new AssertionException("The fixture requires the endpoint.");
            ServiceMessageContext context = ClientContext();
            context.Factory.Builder
                .AddEncodeableType(new ResponseEnvelopeType())
                .Commit();
            using Certificate certificate = CreateCertificate(ClientApplicationUri);
            var configuration = EndpointConfiguration.Create(m_fixture.Config);
            configuration.OperationTimeout = 60000;
            using var channel = new TcpTransportChannel(telemetry);
            await channel.OpenAsync(
                new Uri(endpoint.EndpointUrl!),
                new TransportChannelSettings
                {
                    Description = endpoint,
                    Configuration = configuration,
                    ClientCertificate = securityMode == MessageSecurityMode.None ? null : certificate.AddRef(),
                    ServerCertificate = securityMode == MessageSecurityMode.None
                        ? null
                        : Utils.ParseCertificateBlob(endpoint.ServerCertificate, telemetry),
                    NamespaceUris = context.NamespaceUris,
                    ServerUris = context.ServerUris,
                    Factory = context.Factory
                },
                CancellationToken.None).ConfigureAwait(false);
            try
            {
                await WithSessionlessAsync(async header =>
                {
                    SessionlessInvokeRequest request = Envelope(
                        header, 0, Read(new NodeId("Scalar_Static_Int32", 1), Attributes.BrowseName));
                    request.NamespaceUris = [Ns];
                    request.ServerUris = [m_server.CurrentInstance.ServerUris.GetString(0)];

                    IServiceResponse response = await channel.SendRequestAsync(request, CancellationToken.None)
                        .ConfigureAwait(false);

                    if (securityMode == MessageSecurityMode.None)
                    {
                        AssertFault(response, StatusCodes.BadSecurityModeInsufficient);
                    }
                    else
                    {
                        AssertGood((SessionlessInvokeResponse)response);

                        // the listener decodes and encodes with the server table of the server
                        const string server = "urn:sessionless:tcp-server";
                        m_server.CurrentInstance.ServerUris.GetIndexOrAppend(server);
                        response = await channel.SendRequestAsync(request, CancellationToken.None)
                            .ConfigureAwait(false);
                        Assert.That(
                            ((SessionlessInvokeResponse)response).ServerUris.ToArray(), Does.Contain(server));
                    }
                }).ConfigureAwait(false);
            }
            finally
            {
                await channel.CloseAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }

        private static ReadValueId Read(NodeId nodeId, uint attributeId)
        {
            return new ReadValueId { NodeId = nodeId, AttributeId = attributeId };
        }

        private static SessionlessInvokeRequest Envelope(
            RequestHeader header,
            uint urisVersion,
            params ReadValueId[] nodesToRead)
        {
            return Envelope(
                new ReadRequest { RequestHeader = CoreUtils.Clone(header)!, NodesToRead = nodesToRead },
                urisVersion);
        }

        private static SessionlessInvokeRequest Envelope(IServiceRequest request, uint urisVersion)
        {
            Assert.That(request.TypeId.TryGetValue(out uint serviceId), Is.True);
            return new SessionlessInvokeRequest
            {
                UrisVersion = urisVersion,
                ServiceId = serviceId,
                Request = request
            };
        }

        private SecureChannelContext EncryptedChannel(
            string channelId,
            MessageSecurityMode securityMode = MessageSecurityMode.SignAndEncrypt)
        {
            return EncryptedChannel(channelId, [1, 2, 3], securityMode);
        }

        private SecureChannelContext EncryptedChannel(
            string channelId,
            byte[]? clientCertificate,
            MessageSecurityMode securityMode = MessageSecurityMode.SignAndEncrypt)
        {
            EndpointDescription endpoint = CoreUtils.Clone(NoneChannel(channelId).EndpointDescription)!;
            endpoint.SecurityMode = securityMode;
            endpoint.SecurityPolicyUri = securityMode == MessageSecurityMode.None
                ? SecurityPolicies.None
                : SecurityPolicies.Basic256Sha256;
            return new SecureChannelContext(channelId, endpoint, RequestEncoding.Binary, clientCertificate);
        }

        private static Certificate CreateCertificate(string applicationUri)
        {
            return CertificateBuilder
                .Create("CN=SessionlessInvoke")
                .AddExtension(new X509SubjectAltNameExtension(applicationUri, ["localhost"]))
                .SetRSAKeySize(2048)
                .CreateForRSA();
        }

        private static ServiceMessageContext ClientContext()
        {
            return ServiceMessageContext.Create(NUnitTelemetryContext.Create());
        }

        /// <summary>
        /// Sends a message through the endpoint of a server and returns the decoded response.
        /// </summary>
        private async Task<IServiceResponse> InvokeAsync(
            IServiceRequest request,
            SecureChannelContext? channel = null,
            RequestEncoding encoding = RequestEncoding.Binary,
            ServerBase? server = null)
        {
            server ??= m_server;
            channel ??= EncryptedChannel("SessionlessInvoke");
            EndpointBase endpoint = server is LdsServer
                ? new DiscoveryEndpoint(server)
                : new SessionEndpoint(server);
            ServiceMessageContext context = ClientContext();

            if (encoding == RequestEncoding.Binary)
            {
                InvokeServiceResponseMessage message = await endpoint.InvokeServiceAsync(
                    new InvokeServiceMessage { InvokeServiceRequest = BinaryEncoder.EncodeMessage(request, context) },
                    channel,
                    CancellationToken.None).ConfigureAwait(false);
                return BinaryDecoder.DecodeMessage<IServiceResponse>(
                    new ReadOnlySequence<byte>(message.InvokeServiceResponse!),
                    context,
                    SessionlessInvokeResponse.Create);
            }

            // the way the HTTPS and WSS listeners decode and encode JSON
            IServiceRequest decoded = JsonDecoder.DecodeMessage<IServiceRequest>(
                EncodeJson(request, context), server.MessageContext, SessionlessInvokeRequest.Create);
            IServiceResponse response = await endpoint.ProcessRequestAsync(decoded, channel)
                .ConfigureAwait(false);
            // the encoder writes URIs, which the client resolves with the tables of the server
            return JsonDecoder.DecodeMessage<IServiceResponse>(
                EncodeJson(response, server.MessageContext),
                server.MessageContext,
                SessionlessInvokeResponse.Create);
        }

        private static byte[] EncodeJson(IEncodeable message, IServiceMessageContext context)
        {
            using var stream = new MemoryStream();
            using (var encoder = new JsonEncoder(stream, context, JsonEncoderOptions.Compact))
            {
                encoder.EncodeMessage(message, message.TypeId);
            }
            return stream.ToArray();
        }

        private async Task<SessionlessInvokeResponse> InvokeEnvelopeAsync(
            SessionlessInvokeRequest request,
            RequestEncoding encoding = RequestEncoding.Binary)
        {
            IServiceResponse response = await InvokeAsync(request, encoding: encoding).ConfigureAwait(false);
            Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
            return (SessionlessInvokeResponse)response;
        }

        private async Task AssertUnsupportedAsync(ServerBase server, string name, IServiceRequest request)
        {
            AssertFault(
                await InvokeAsync(Envelope(request, 0), server: server).ConfigureAwait(false),
                StatusCodes.BadServiceUnsupported,
                name);
        }

        private static uint CurrentUrisVersion(StandardServer server)
        {
            ServerUrisVersion.Update(server.CurrentInstance);
            return server.CurrentInstance.ServerNodeManager
                .FindPredefinedNode<ServerObjectState>(ObjectIds.Server)!
                .UrisVersion!
                .Value;
        }

        /// <summary>
        /// Reads the UrisVersion the way a client without a session does.
        /// </summary>
        private async Task<uint> ReadUrisVersionAsync(RequestHeader header)
        {
            SessionlessInvokeResponse response = await InvokeEnvelopeAsync(
                Envelope(header, 0, Read(VariableIds.Server_UrisVersion, Attributes.Value))).ConfigureAwait(false);
            DataValue value = ((ReadResponse)response.Response).Results[0];
            Assert.That(value.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(value.WrappedValue.TryGetValue(out uint urisVersion), Is.True);
            Assert.That(urisVersion, Is.Not.Zero);
            return urisVersion;
        }

        private static IServiceResponse AssertGood(IServiceResponse response)
        {
            Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
            Assert.That(response, Is.Not.InstanceOf<ServiceFault>());
            if (response is SessionlessInvokeResponse { Response: ReadResponse read })
            {
                foreach (DataValue result in read.Results)
                {
                    Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
                }
            }
            return response;
        }

        private static void AssertFault(IServiceResponse response, StatusCode expected, string? message = null)
        {
            Assert.That(response, Is.InstanceOf<ServiceFault>(), message);
            Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(expected), message);
        }

        private sealed class PublishingSessionManagerFactory : ISessionManagerFactory
        {
            public PublishingSessionManager? Manager { get; private set; }

            public SessionManager Create(
                IServerInternal server,
                ApplicationConfiguration configuration,
                TimeProvider timeProvider,
                Func<string, Certificate?> serverCertificateProvider)
            {
                Manager = new PublishingSessionManager(server, configuration, timeProvider);
                return Manager;
            }
        }

        /// <summary>
        /// Publishes a namespace after it has validated a request.
        /// </summary>
        private sealed class PublishingSessionManager(
            IServerInternal server,
            ApplicationConfiguration configuration,
            TimeProvider timeProvider) : SessionManager(server, configuration, timeProvider)
        {
            public string? NamespaceToPublish { get; set; }

            public override async ValueTask<OperationContext> ValidateRequestAsync(
                RequestHeader? requestHeader,
                SecureChannelContext secureChannelContext,
                RequestType requestType,
                RequestLifetime requestLifetime)
            {
                OperationContext context = await base.ValidateRequestAsync(
                    requestHeader, secureChannelContext, requestType, requestLifetime).ConfigureAwait(false);
                if (NamespaceToPublish is { } namespaceUri)
                {
                    NamespaceToPublish = null;
                    m_namespaceUris.GetIndexOrAppend(namespaceUri);
                }
                return context;
            }

            private readonly NamespaceTable m_namespaceUris = server.NamespaceUris;
        }

        /// <summary>
        /// Creates a node manager without nodes.
        /// </summary>
        private sealed class EmptyNodeManagerFactory(string namespaceUri) : IAsyncNodeManagerFactory
        {
            public ArrayOf<string> NamespacesUris => [namespaceUri];

            public ValueTask<IAsyncNodeManager> CreateAsync(
                INodeProviderContext server,
                ApplicationConfiguration configuration,
                CancellationToken cancellationToken = default)
            {
                return new ValueTask<IAsyncNodeManager>(
                    new EmptyNodeManager(server, configuration, namespaceUri));
            }
        }

        private sealed class EmptyNodeManager(
            INodeProviderContext server,
            ApplicationConfiguration configuration,
            string namespaceUri) : AsyncCustomNodeManager(server, configuration, namespaceUri);

        /// <summary>
        /// Lets the factory of a client decode the envelope.
        /// </summary>
        private sealed class ResponseEnvelopeType : IEncodeableType
        {
            public Type Type => typeof(SessionlessInvokeResponse);

            public System.Xml.XmlQualifiedName XmlName =>
                new("SessionlessInvokeResponseType", Ua.Namespaces.OpcUaXsd);

            public IEncodeable CreateInstance()
            {
                return new SessionlessInvokeResponse();
            }
        }

        /// <summary>
        /// Accepts one access token, optionally only after <see cref="Release"/>.
        /// </summary>
        private sealed class TokenAuthenticator(string token) : IUserTokenAuthenticator
        {
            public UserTokenType TokenType => UserTokenType.IssuedToken;

            public string IssuedTokenProfileUri => Profiles.JwtUserToken;

            public bool Hold { get; init; }

            /// <summary>
            /// Completes when a request waits for <see cref="Release"/>.
            /// </summary>
            public Task Held => m_held.Task;

            public void Release()
            {
                m_release.TrySetResult(true);
            }

            public async ValueTask<AuthenticationResult> AuthenticateAsync(
                AuthenticationContext context,
                CancellationToken ct = default)
            {
                if (context.TokenHandler is not IssuedIdentityTokenHandler issued ||
                    issued.DecryptedTokenData == null ||
                    Encoding.UTF8.GetString(issued.DecryptedTokenData) != token)
                {
                    return AuthenticationResult.NotHandled;
                }
                if (Hold)
                {
                    m_held.TrySetResult(true);
                    await m_release.Task.ConfigureAwait(false);
                }
                return AuthenticationResult.Accept(new UserIdentity(issued));
            }

            private readonly TaskCompletionSource<bool> m_held =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            private readonly TaskCompletionSource<bool> m_release =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }
}
