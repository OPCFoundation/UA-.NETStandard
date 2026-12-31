// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Opc.Ua.Server;
using Opc.Ua.Tests;
using ClientSession = Opc.Ua.Client.ISession;

namespace Opc.Ua.OpenUsd.Client.Tests
{
    public sealed partial class OpenUsdConnectorTelemetryWireTests
    {
        /// <summary>
        /// Canonical target strings alone may produce monitored items and persisted opinions over a signed session.
        /// </summary>
        [Test]
        public Task QualifiedExactTargetsGateSignedSubscriptionsAndWritesAsync()
        {
            XElement model = CreateTelemetryModel();
            AddTarget("own", string.Empty);
            AddTarget("relative", "Child", "inputs:reading");
            AddTarget("absolute", "/Absolute");
            AddTarget("absoluteDouble", "/Fixture//Other");
            AddTarget("absoluteTrailing", "/Fixture/Other/");
            AddTarget("relativeDouble", "Child//Other");
            AddTarget("relativeTrailing", "Child/Other/");
            AddTarget("badProperty", string.Empty, "inputs::reading");
            AddTarget("missingPath", string.Empty);
            AddTarget("foreignOnly", string.Empty);
            AddTarget("badStatus", string.Empty);
            AddTarget("wrongType", string.Empty);
            AddTarget("ambiguous", string.Empty,
                extra: Property("ambiguous", "other", "1:TargetPropertyName", "i=12", Scalar("String", "decoy")));
            FindNode("missingPath-path").Remove();
            FindNode("foreignOnly-target").SetAttributeValue("BrowseName", "TargetPropertyName");
            XElement wrongType = FindNode("wrongType-target");
            wrongType.SetAttributeValue("DataType", "i=6");
            wrongType.Element(s_model + "Value")!.ReplaceNodes(Scalar("Int32", "1"));
            FindNode("relative-path").AddBeforeSelf(
                Property("relative", "decoy", "TargetPrimPath", "i=12", Scalar("String", "/Decoy")));
            return WithSignedModelAsync(model, builder =>
            {
                var nodes = new TelemetryNodes(builder);
                nodes.Variable("badStatus-target").StatusCode = StatusCodes.Uncertain;
                return nodes;
            }, ExerciseTargetsAsync);

            XElement FindNode(string id) =>
                model.Elements().Single(node => (string?)node.Attribute("NodeId") == $"ns=1;s={id}");

            void AddTarget(string name, string primPath, string? property = null, XElement? extra = null)
            {
                AddBinding(model, name, Property(name, "enabled", "1:Enabled", "i=1", Scalar("Boolean", "true")));
                FindNode(name + "-path").Element(s_model + "Value")!.ReplaceNodes(Scalar("String", primPath));
                FindNode(name + "-target").Element(s_model + "Value")!.ReplaceNodes(Scalar("String", property ?? name));
                if (extra is not null)
                {
                    model.Add(extra);
                }
            }
        }

        private static async Task ExerciseTargetsAsync(
            StandardServer server, ClientSession session, TelemetryNodes nodes, string directory, CancellationToken ct)
        {
            using var logs = new RecordingLoggerProvider(LogLevel.Warning);
            using ILoggerFactory loggers = LoggerFactory.Create(builder => builder.AddProvider(logs));
            var sink = new MockUsdSink();
            string path = Path.Combine(directory, "telemetry-targets.usda");
            await using OpenUsdConnector connector = CreateConnector(session, sink, path, loggers);
            var bindings = (await connector.DiscoverAllRepresentationsAsync(ct)).Single().Bindings
                .ToDictionary(binding => binding.DescriptorNodeId);
            (string Name, string PrimPath, string Property)[] expected =
            [
                ("own", "/Fixture", "own"),
                ("relative", "/Fixture/Child", "inputs:reading"),
                ("absolute", "/Absolute", "absolute")
            ];
            foreach ((string name, string primPath, string property) in expected)
            {
                OpenUsdConnector.BindingInfo binding = bindings[nodes.Id(name)];
                Assert.That(binding.PrimPath, Is.EqualTo(primPath), name);
                Assert.That(binding.PropertyName, Is.EqualTo(property), name);
                Assert.That(binding.SourceNodeId, Is.EqualTo(nodes.SourceId), name);
            }
            string[] rejected = ["absoluteDouble", "absoluteTrailing", "relativeDouble", "relativeTrailing",
                "badProperty", "missingPath", "foreignOnly", "badStatus", "wrongType", "ambiguous"];
            foreach (string name in rejected)
            {
                Assert.That(bindings[nodes.Id(name)].SourceNodeId.IsNull, Is.True, name);
            }
            Assert.That(logs.Records.Where(record =>
                record.EventId.Name == nameof(OpenUsdConnectorLog.BindingMetadataRejected))
                .Select(record => record.Properties["DescriptorId"]!.ToString()),
                Is.EquivalentTo(rejected.Select(name => nodes.Id(name).ToString())));

            await connector.StartAsync(ct);
            AssertMonitored(server, session, nodes.SourceId, [.. expected.Select(item => item.Property)]);
            nodes.SetSource(42.0);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            foreach ((_, string primPath, string property) in expected)
            {
                while (!sink.TryGetWritten(primPath, property, out Variant value) || value != Variant.From(42.0))
                {
                    await Task.Delay(20, deadline.Token);
                }
            }
            await connector.StopAsync(ct);
            string text = File.ReadAllText(path);
            Assert.That(text, Does.Contain("double inputs:reading = 42"));
            foreach (string name in rejected)
            {
                Assert.That(text, Does.Not.Contain("double " + name));
            }
        }
    }
}
