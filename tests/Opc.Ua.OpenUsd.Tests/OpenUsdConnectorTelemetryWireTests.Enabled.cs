// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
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
        /// Only a qualified, readable scalar Boolean true permits telemetry to execute over a signed session.
        /// </summary>
        [Test]
        public Task QualifiedTelemetryEnabledGatesDiscoverySubscriptionsAndWritesAsync()
        {
            XElement model = CreateTelemetryModel();
            AddBinding(model, "reading",
                Property("reading", "decoy", "Enabled", "i=1", Scalar("Boolean", "false")),
                EnabledProperty("reading", "true"));
            AddBinding(model, "off", EnabledProperty("off", "false"));
            AddBinding(model, "missing");
            AddBinding(model, "foreignOnly", Property("foreignOnly", "enabled", "Enabled", "i=1",
                Scalar("Boolean", "true")));
            AddBinding(model, "wrongRelationship", Variable("wrongRelationship-enabled", "1:Enabled",
                "ns=1;s=wrongRelationship", "i=1", Scalar("Boolean", "true"), ReferenceTypeIds.HasComponent, "i=63"));
            AddBinding(model, "ambiguous", EnabledProperty("ambiguous", "true"),
                Property("ambiguous", "second", "1:Enabled", "i=1", Scalar("Boolean", "true")));
            AddBinding(model, "mistyped", Property("mistyped", "enabled", "1:Enabled", "i=6", Scalar("Int32", "1")));
            XElement array = Property("array", "enabled", "1:Enabled", "i=1",
                new XElement(s_types + "ListOfBoolean", Scalar("Boolean", "true")));
            array.SetAttributeValue("ValueRank", "1");
            AddBinding(model, "array", array);
            AddBinding(model, "uncertain", EnabledProperty("uncertain", "true"));
            AddBinding(model, "bad", EnabledProperty("bad", "true"));
            return WithSignedModelAsync(model, builder =>
            {
                var nodes = new TelemetryNodes(builder);
                nodes.Variable("off-source").StatusCode = StatusCodes.BadNotReadable;
                nodes.Variable("off-path").StatusCode = StatusCodes.BadNotReadable;
                nodes.Variable("off-target").StatusCode = StatusCodes.BadNotReadable;
                nodes.Variable("uncertain-enabled").StatusCode = StatusCodes.Uncertain;
                nodes.Variable("bad-enabled").StatusCode = StatusCodes.BadNotReadable;
                return nodes;
            }, ExerciseEnabledAsync);

            static XElement EnabledProperty(string name, string value) =>
                Property(name, "enabled", "1:Enabled", "i=1", Scalar("Boolean", value));
        }

        private static async Task ExerciseEnabledAsync(
            StandardServer server, ClientSession session, TelemetryNodes nodes, string directory, CancellationToken ct)
        {
            using var logs = new RecordingLoggerProvider(LogLevel.Warning);
            using ILoggerFactory loggers = LoggerFactory.Create(builder => builder.AddProvider(logs));
            var sink = new MockUsdSink();
            string path = Path.Combine(directory, "telemetry-enabled.usda");
            await using OpenUsdConnector connector = CreateConnector(session, sink, path, loggers);

            var representations = await connector.DiscoverAllRepresentationsAsync(ct);
            var bindings = representations.Single().Bindings.ToDictionary(binding => binding.DescriptorNodeId);
            Assert.That(bindings.Keys,
                Is.EquivalentTo(s_inactiveTelemetry.Select(test => test.Name).Append("reading").Select(nodes.Id)));
            Assert.That(bindings[nodes.Id("reading")].Enabled, Is.True);
            Assert.That(bindings[nodes.Id("reading")].SourceNodeId, Is.EqualTo(nodes.SourceId));
            var rejections = logs.Records
                .Where(record => record.EventId.Name == nameof(OpenUsdConnectorLog.BindingMetadataRejected))
                .ToDictionary(record => record.Properties["DescriptorId"]!.ToString()!, StringComparer.Ordinal);
            Assert.That(rejections, Has.Count.EqualTo(s_inactiveTelemetry.Length - 1));
            foreach ((string name, StatusCode? status) in s_inactiveTelemetry)
            {
                OpenUsdConnector.BindingInfo binding = bindings[nodes.Id(name)];
                Assert.That(binding.Enabled, Is.False, name);
                Assert.That(binding.SourceNodeId.IsNull, Is.True, name);
                Assert.That(binding.PropertyName, Is.Null, name);
                string descriptor = nodes.Id(name).ToString();
                if (status.HasValue)
                {
                    Assert.That(rejections[descriptor].Properties["StatusCode"]?.ToString(),
                        Does.Contain($"0x{status.Value.Code:X8}"), name);
                }
                else
                {
                    Assert.That(rejections.ContainsKey(descriptor), Is.False, name);
                }
            }

            await connector.StartAsync(ct);
            AssertMonitored(server, session, nodes.SourceId, ["reading"]);
            nodes.SetSource(42.0);
            await WaitForWriteAsync(sink, "reading", 42.0, ct);
            await connector.StopAsync(ct);
            Assert.That(File.ReadAllText(path), Does.Contain("double reading = 42"));
            foreach ((string name, _) in s_inactiveTelemetry)
            {
                Assert.That(sink.WasWritten("/Fixture", name), Is.False, name);
            }
        }

        private static readonly (string Name, StatusCode? Status)[] s_inactiveTelemetry =
        [
            ("off", null),
            ("missing", StatusCodes.BadConfigurationError),
            ("foreignOnly", StatusCodes.BadConfigurationError),
            ("wrongRelationship", StatusCodes.BadConfigurationError),
            ("ambiguous", StatusCodes.BadConfigurationError),
            ("mistyped", StatusCodes.BadTypeMismatch),
            ("array", StatusCodes.BadTypeMismatch),
            ("uncertain", StatusCodes.Uncertain),
            ("bad", StatusCodes.BadNotReadable)
        ];
    }
}
