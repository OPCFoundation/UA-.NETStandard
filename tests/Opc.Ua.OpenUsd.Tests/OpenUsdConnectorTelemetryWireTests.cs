// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Server;
using Opc.Ua.Server.Fluent;
using Opc.Ua.Server.RuntimeNodeSet;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;
using BindingObjectTypes = Opc.Ua.OpenUsd.ObjectTypes;
using ClientSession = Opc.Ua.Client.ISession;

namespace Opc.Ua.OpenUsd.Client.Tests
{
    /// <summary>
    /// Exercises ordinary telemetry through a pinned, authenticated loopback session and a file-backed sink.
    /// </summary>
    [TestFixture]
    [Category("OpenUsd")]
    [Category("Integration")]
    [NonParallelizable]
    public sealed partial class OpenUsdConnectorTelemetryWireTests
    {
        /// <summary>
        /// Qualified, finite coefficients and exactly one typed source are required before telemetry can write.
        /// </summary>
        [Test]
        public Task QualifiedTelemetryMetadataGatesDiscoverySubscriptionsAndWritesAsync()
        {
            XElement model = CreateTelemetryModel();
            AddEnabledBinding("reading");
            AddEnabledBinding("zero",
                Property("zero", "scale", "1:Scale", "i=11", Scalar("Double", "0")),
                Property("zero", "offset", "1:Offset", "i=11", Scalar("Double", "5")));
            AddEnabledBinding("decoys",
                Property("decoys", "offset", "Offset", "i=11", Scalar("Double", "81")),
                Property("decoys", "semantic", "SourceSemanticId", "i=12", Scalar("String", "Unmatched")));
            AddEnabledBinding("several",
                Property("several", "semantic", "1:SourceSemanticId", "i=12", Scalar("String", "Unmatched")));
            AddEnabledBinding("wrongType",
                Property("wrongType", "scale", "1:Scale", "i=6", Scalar("Int32", "1")));
            AddEnabledBinding("nonfinite",
                Property("nonfinite", "offset", "1:Offset", "i=11", Scalar("Double", "NaN")));
            AddEnabledBinding("unreadable",
                Property("unreadable", "scale", "1:Scale", "i=11", Scalar("Double", "1")));
            AddEnabledBinding("unreadableSource",
                Property("unreadableSource", "semantic", "1:SourceSemanticId", "i=12", Scalar("String", "Unmatched")));
            return WithSignedModelAsync(model, builder =>
            {
                var nodes = new TelemetryNodes(builder);
                nodes.Variable("unreadable-scale").StatusCode = StatusCodes.BadNotReadable;
                nodes.Variable("unreadableSource-source").StatusCode = StatusCodes.Uncertain;
                return nodes;
            }, ExerciseMetadataAsync);

            void AddEnabledBinding(string name, params XElement[] metadata) =>
                AddBinding(model, name,
                    [Property(name, "enabled", "1:Enabled", "i=1", Scalar("Boolean", "true")), .. metadata]);
        }

        private static async Task ExerciseMetadataAsync(
            StandardServer server, ClientSession session, TelemetryNodes nodes, string directory, CancellationToken ct)
        {
            using var logs = new RecordingLoggerProvider(LogLevel.Warning);
            using ILoggerFactory loggers = LoggerFactory.Create(builder => builder.AddProvider(logs));
            var sink = new MockUsdSink();
            string path = Path.Combine(directory, "telemetry.usda");
            await using OpenUsdConnector connector = CreateConnector(session, sink, path, loggers);
            var representations = await connector.DiscoverAllRepresentationsAsync(ct);
            var bindings = representations.Single().Bindings.ToDictionary(b => b.PropertyName!, StringComparer.Ordinal);
            string[] accepted = ["reading", "zero", "decoys"];
            (string Name, StatusCode Status)[] rejected =
            [
                ("several", StatusCodes.BadConfigurationError),
                ("wrongType", StatusCodes.BadTypeMismatch),
                ("nonfinite", StatusCodes.BadOutOfRange),
                ("unreadable", StatusCodes.BadNotReadable),
                ("unreadableSource", StatusCodes.Uncertain)
            ];
            Assert.That(bindings.Keys, Is.EquivalentTo(accepted.Concat(rejected.Select(entry => entry.Name))));
            foreach (string name in accepted)
            {
                Assert.That(bindings[name].SourceNodeId, Is.EqualTo(nodes.SourceId), name);
            }
            Assert.That(bindings["reading"].Scale, Is.EqualTo(1));
            Assert.That(bindings["decoys"].Offset, Is.Zero);
            Assert.That(bindings["zero"].Scale, Is.Zero);
            var diagnostics = logs.Records
                .Where(record => record.EventId.Name == nameof(OpenUsdConnectorLog.BindingMetadataRejected))
                .ToDictionary(record => record.Properties["DescriptorId"]!.ToString()!, StringComparer.Ordinal);
            Assert.That(diagnostics, Has.Count.EqualTo(rejected.Length));
            foreach ((string name, StatusCode status) in rejected)
            {
                Assert.That(bindings[name].SourceNodeId.IsNull, Is.True, name);
                Assert.That(diagnostics[nodes.Id(name).ToString()].Properties["StatusCode"]?.ToString(),
                    Does.Contain($"0x{status.Code:X8}"), name);
            }

            await connector.StartAsync(ct);
            AssertMonitored(server, session, nodes.SourceId, accepted);
            nodes.SetSource(42.0);
            await WaitForWriteAsync(sink, "reading", 42.0, ct);
            await WaitForWriteAsync(sink, "decoys", 42.0, ct);
            await WaitForWriteAsync(sink, "zero", 5.0, ct);
            await connector.StopAsync(ct);
            Assert.That(File.ReadAllText(path), Does.Contain("double zero = 5"));
            foreach ((string name, _) in rejected)
            {
                Assert.That(sink.WasWritten("/Fixture", name), Is.False, name);
            }
        }

        private static OpenUsdConnector CreateConnector(
            ClientSession session, MockUsdSink sink, string path, ILoggerFactory loggers)
        {
            return new(session, new CompositeUsdSink(new UsdFileSink(path), sink), new OpenUsdConnectorOptions
            {
                PublishingIntervalMilliseconds = 50,
                SamplingIntervalMilliseconds = 20
            }, new FixtureTelemetry(loggers));
        }

        private static void AssertMonitored(
            StandardServer server, ClientSession session, NodeId sourceId, string[] expected)
        {
            Ua.Client.Subscription clientSubscription = session.Subscriptions.Single(s => s.Created);
            Assert.That(clientSubscription.MonitoredItems.Select(item => item.DisplayName), Is.EquivalentTo(expected));
            Assert.That(clientSubscription.MonitoredItems.Select(item => item.StartNodeId), Is.All.EqualTo(sourceId));
            ISubscription serverSubscription = server.CurrentInstance.SubscriptionManager.GetSubscriptions().Single();
            Assert.That(serverSubscription.Id, Is.EqualTo(clientSubscription.Id));
            serverSubscription.GetMonitoredItems(out ArrayOf<uint> ids, out _);
            Assert.That(ids.Count, Is.EqualTo(expected.Length));
        }

        private static async Task WaitForWriteAsync(
            MockUsdSink sink, string name, double expected, CancellationToken ct)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            while (!sink.TryGetWritten("/Fixture", name, out Variant value) || value != Variant.From(expected))
            {
                await Task.Delay(20, deadline.Token);
            }
        }

        private static async Task WithSignedModelAsync(
            XElement model, Func<INodeManagerBuilder, TelemetryNodes> attach,
            Func<StandardServer, ClientSession, TelemetryNodes, string, CancellationToken, Task> exercise)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            CancellationToken ct = timeout.Token;
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            string directory = Path.Combine(Path.GetTempPath(), "usd-wire", Guid.NewGuid().ToString("N"));
            var host = new ServerFixture<StandardServer>(context => new StandardServer(context))
            {
                UriScheme = Utils.UriSchemeOpcTcp,
                AutoAccept = false,
                SecurityNone = false
            };
            byte[] credential = new byte[32];
            using (var random = RandomNumberGenerator.Create())
            {
                random.GetBytes(credential);
            }
            string login = Guid.NewGuid().ToString("N");
            try
            {
                await host.LoadConfigurationAsync(directory);
                host.Config.ServerConfiguration!.UserTokenPolicies =
                [
                    new UserTokenPolicy
                    {
                        PolicyId = "fixture-user",
                        TokenType = UserTokenType.UserName,
                        SecurityPolicyUri = SecurityPolicies.Basic256Sha256
                    }
                ];
                StandardServer server = await host.StartAsync(directory);
                server.CurrentInstance.IdentityRegistry.Register(new UserNamePasswordAuthenticator((token, _) =>
                {
                    if (token.UserName != login ||
                        token.DecryptedPassword is not byte[] supplied ||
                        !CryptoUtils.FixedTimeEquals(credential, supplied))
                    {
                        throw new ServiceResultException(StatusCodes.BadIdentityTokenRejected);
                    }
                    return new ValueTask<IUserIdentity>(new UserIdentity(token));
                }));
                TelemetryNodes? nodes = null;
                byte[] nodeSet = Encoding.UTF8.GetBytes(model.ToString());
                await server.NodeManagerLifecycle.ApplyAsync(
                    [LifecycleChange.Add(new RuntimeNodeSetNodeManagerFactory(new RuntimeNodeSetOptions
                    {
                        DefaultNamespaceUri = OpenUsdModel.NamespaceUri,
                        Sources = [RuntimeNodeSetSource.FromStream("TelemetryWire",
                            _ => new ValueTask<Stream>(new MemoryStream(nodeSet, writable: false)),
                            [OpenUsdModel.NamespaceUri])],
                        Configure = builder => nodes = attach(builder)
                    }))], ct);
                Assert.That(nodes, Is.Not.Null);

                await using var client = new ClientFixture(telemetry);
                client.UseSubscriptionEngineFactory(ClassicSubscriptionEngineFactory.Instance);
                await client.LoadClientConfigurationAsync(directory);
                await PinPeersAsync(host.Config, client.Config, telemetry, ct);
                await using ClientSession session = await client.ConnectAsync(
                    new Uri($"opc.tcp://localhost:{host.Port}"), SecurityPolicies.Basic256Sha256,
                    userIdentity: new UserIdentity(login, credential.AsSpan()));
                Assert.That(session.ConfiguredEndpoint.Description.SecurityMode,
                    Is.EqualTo(MessageSecurityMode.SignAndEncrypt));
                Assert.That(session.ConfiguredEndpoint.Description.SecurityPolicyUri,
                    Is.EqualTo(SecurityPolicies.Basic256Sha256));
                Assert.That(session.Identity.DisplayName, Is.EqualTo(login));
                timeout.CancelAfter(TimeSpan.FromSeconds(45));
                await exercise(server, session, nodes!, directory, ct);
            }
            finally
            {
                Array.Clear(credential, 0, credential.Length);
                await host.StopAsync();
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
        }

        private static async Task PinPeersAsync(
            ApplicationConfiguration server, ApplicationConfiguration client, ITelemetryContext telemetry,
            CancellationToken ct)
        {
            using Certificate serverCert = (await server.SecurityConfiguration.FindApplicationCertificateAsync(
                SecurityPolicies.Basic256Sha256, false, telemetry, ct))!;
            using Certificate clientCert = (await client.SecurityConfiguration.FindApplicationCertificateAsync(
                SecurityPolicies.Basic256Sha256, false, telemetry, ct))!;
            string serverPin = serverCert.Thumbprint;
            string clientPin = clientCert.Thumbprint;
            client.SecurityConfiguration.AutoAcceptUntrustedCertificates = false;
            client.CertificateManager!.AcceptError = (cert, error) =>
                error.StatusCode == StatusCodes.BadCertificateUntrusted &&
                string.Equals(cert.Thumbprint, serverPin, StringComparison.Ordinal);
            server.CertificateManager!.AcceptError = (cert, error) =>
                error.StatusCode == StatusCodes.BadCertificateUntrusted &&
                string.Equals(cert.Thumbprint, clientPin, StringComparison.Ordinal);
        }

        private static XElement CreateTelemetryModel()
        {
            string rootType = ModelTypeId(BindingObjectTypes.OpenUsdRootType);
            string representationType = ModelTypeId(BindingObjectTypes.OpenUsdRepresentationType);
            var registry = new XElement(s_model + "References",
                Reference(ReferenceTypeIds.HasComponent, "ns=1;s=root"),
                Reference(ReferenceTypeIds.HasTypeDefinition, "i=61", inverse: false),
                Reference(ReferenceTypeIds.Organizes, "ns=1;s=rep", inverse: false));
            return new XElement(s_model + "UANodeSet",
                new XElement(s_model + "NamespaceUris", new XElement(s_model + "Uri", OpenUsdModel.NamespaceUri)),
                new XElement(s_model + "Models",
                    new XElement(s_model + "Model", new XAttribute("ModelUri", OpenUsdModel.NamespaceUri),
                        new XAttribute("Version", Opc.Ua.OpenUsd.ModelVersions.Target))),
                Object(rootType, "1:OpenUsdRootType", ReferenceTypeIds.HasSubtype, "i=58"),
                Object(representationType, "1:OpenUsdRepresentationType", ReferenceTypeIds.HasSubtype, "i=58"),
                Object(ModelTypeId(BindingObjectTypes.OpenUsdValueChangeBindingType),
                    "1:OpenUsdValueChangeBindingType", ReferenceTypeIds.HasSubtype, "i=58"),
                Object("s=root", "1:OpenUSD", ReferenceTypeIds.HasComponent, "i=2253", "ns=1;" + rootType),
                Object("s=stages", "1:Stages", ReferenceTypeIds.HasComponent, "ns=1;s=root", "i=61"),
                new XElement(s_model + "UAObject", new XAttribute("NodeId", "ns=1;s=reps"),
                    new XAttribute("BrowseName", "1:Representations"), registry),
                Object("s=owner", "1:Machine", ReferenceTypeIds.Organizes, "i=85", "i=58"),
                Variable("source", "1:Source", "ns=1;s=owner", "i=11", Scalar("Double", "0"),
                    ReferenceTypeIds.HasComponent, "i=63"),
                Object("s=rep", "1:Representation", ReferenceTypeIds.HasAddIn, "ns=1;s=owner",
                    "ns=1;" + representationType),
                Property("rep", "prim", "1:PrimPath", "i=12", Scalar("String", "/Fixture")));
        }

        private static void AddBinding(XElement model, string name, params XElement[] metadata)
        {
            model.Add(Object($"s={name}", $"1:{name}", ReferenceTypeIds.HasComponent, "ns=1;s=rep",
                    "ns=1;" + ModelTypeId(BindingObjectTypes.OpenUsdValueChangeBindingType)),
                Property(name, "id", "1:BindingDefinitionId", "i=14",
                    new XElement(s_types + "Guid", Scalar("String", Guid.NewGuid().ToString()))),
                Property(name, "source", "1:SourceNodeId", "i=17",
                    new XElement(s_types + "NodeId", Scalar("Identifier", "ns=1;s=source"))),
                Property(name, "path", "1:TargetPrimPath", "i=12", Scalar("String", string.Empty)),
                Property(name, "target", "1:TargetPropertyName", "i=12", Scalar("String", name)),
                Property(name, "type", "1:TargetUsdTypeName", "i=12", Scalar("String", "double")),
                Property(name, "kind", "1:RenderTargetKind", "i=6",
                    Scalar("Int32", ((int)OpenUsdRenderTargetKind.Custom).ToString(
                        System.Globalization.CultureInfo.InvariantCulture))),
                metadata);
        }

        private static XElement Property(string owner, string id, string name, string type, XElement value)
        {
            return Variable(
                $"{owner}-{id}", name, $"ns=1;s={owner}", type, value, ReferenceTypeIds.HasProperty, "i=68");
        }

        private static XElement Variable(
            string id, string name, string parent, string dataType, XElement value, NodeId edge, string type)
        {
            return new(
                s_model + "UAVariable", new XAttribute("NodeId", $"ns=1;s={id}"), new XAttribute("BrowseName", name),
                new XAttribute("DataType", dataType), new XAttribute("ValueRank", "-1"),
                new XAttribute("AccessLevel", "1"), new XAttribute("UserAccessLevel", "1"),
                new XElement(s_model + "References", Reference(edge, parent),
                    Reference(ReferenceTypeIds.HasTypeDefinition, type, inverse: false)),
                new XElement(s_model + "Value", value));
        }

        private static XElement Object(string id, string name, NodeId edge, string parent, string? type = null)
        {
            return new(s_model + (type == null ? "UAObjectType" : "UAObject"),
                new XAttribute("NodeId", $"ns=1;{id}"), new XAttribute("BrowseName", name),
                new XElement(s_model + "References", Reference(edge, parent),
                    type == null ? null : Reference(ReferenceTypeIds.HasTypeDefinition, type, inverse: false)));
        }

        private static XElement Reference(NodeId edge, string target, bool inverse = true)
        {
            return new(s_model + "Reference", new XAttribute("ReferenceType", edge.ToString()),
                inverse ? new XAttribute("IsForward", "false") : null, target);
        }

        private static XElement Scalar(string type, string value)
        {
            return new(s_types + type, value);
        }

        private static string ModelTypeId(uint value)
        {
            return FormattableString.Invariant($"i={value}");
        }

        private sealed class FixtureTelemetry(ILoggerFactory loggers) : TelemetryContextBase(loggers);

        private sealed class TelemetryNodes
        {
            public TelemetryNodes(INodeManagerBuilder builder)
            {
                m_builder = builder;
                m_source = Variable("source");
                m_source.StatusCode = StatusCodes.BadNoData;
            }

            public NodeId SourceId => m_source.NodeId;

            public NodeId Id(string name)
            {
                return new(name, m_builder.DefaultNamespaceIndex);
            }

            public BaseVariableState Variable(string name)
            {
                return m_builder.Node<BaseVariableState>(Id(name)).Node;
            }

            public void SetSource(double value)
            {
                m_source.WrappedValue = Variant.From(value);
                m_source.StatusCode = StatusCodes.Good;
                m_source.Timestamp = DateTime.UtcNow;
                m_source.ClearChangeMasks(m_builder.Context, false);
            }

            private readonly INodeManagerBuilder m_builder;
            private readonly BaseVariableState m_source;
        }

        private static readonly XNamespace s_model = "http://opcfoundation.org/UA/2011/03/UANodeSet.xsd";
        private static readonly XNamespace s_types = "http://opcfoundation.org/UA/2008/02/Types.xsd";
    }
}
