// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Text.Json;
using NUnit.Framework;
using Opc.Ua.Wot;

namespace Opc.Ua.Types.Tests.Wot
{
    /// <summary>
    /// Verifies the Binding Server document identity at the JSON output boundary.
    /// </summary>
    [TestFixture]
    [Category("WoT")]
    public sealed class WotThingDescriptionExportTests
    {
        /// <summary>
        /// Server identity is independent of endpoints, namespace indices, and the exporter.
        /// </summary>
        [TestCase("opc.tcp://first.example:4840", false)]
        [TestCase("opc.tcp://first.example:4840", true)]
        [TestCase("opc.tcp://second.example:4841/pump", false)]
        [TestCase("opc.tcp://second.example:4841/pump", true)]
        public void UsesDescribedServerAcrossEndpointsAndNamespaceOrders(string endpoint, bool reversed)
        {
            const string server = "urn:example:server:Pump";
            const string model = "urn:example:model";
            const string auxiliary = "urn:example:auxiliary";
            var table = new NamespaceTable();
            table.Append(server);
            table.Append(reversed ? auxiliary : model);
            table.Append(reversed ? model : auxiliary);
            ushort index = table.GetIndexOrAppend(model);
            ExpandedNodeId propertyId = NodeId.ToExpandedNodeId(new NodeId(42, index), table);
            using JsonDocument draft = JsonDocument.Parse(
                $$"""
                {
                  "title": "Pump Server", "uav:id": "i=2253",
                  "properties": {
                    "pressure": { "uav:id": "{{propertyId}}", "forms": [{ "href": "{{endpoint}}" }] }
                  }
                }
                """);

            using JsonDocument td = Write(draft, true, [server, server], ["urn:example:exporter"]);
            JsonElement root = td.RootElement;
            JsonElement pressure = root.GetProperty("properties").GetProperty("pressure");

            Assert.Multiple(() =>
            {
                Assert.That(index, Is.EqualTo(reversed ? 3 : 2));
                Assert.That(root.GetProperty("id").GetString(),
                    Is.EqualTo("urn:opcua:wot:server:urn%3Aexample%3Aserver%3APump"));
                Assert.That(root.GetProperty("uav:id").GetString(), Is.EqualTo("i=2253"));
                Assert.That(pressure.GetProperty("uav:id").GetString(), Is.EqualTo("nsu=urn:example:model;i=42"));
                Assert.That(pressure.GetProperty("forms")[0].GetProperty("href").GetString(), Is.EqualTo(endpoint));
                Assert.That(draft.RootElement.TryGetProperty("id", out _), Is.False);
            });
        }

        /// <summary>
        /// The exact code points and escape spelling are preserved before UTF-8 percent encoding.
        /// </summary>
        [TestCase("urn:example:a/b", "urn%3Aexample%3Aa%2Fb")]
        [TestCase("urn:example:a%2Fb", "urn%3Aexample%3Aa%252Fb")]
        [TestCase("urn:example:a%2fb", "urn%3Aexample%3Aa%252fb")]
        [TestCase("urn:example:Caf\u00e9-._~9", "urn%3Aexample%3ACaf%C3%A9-._~9")]
        [TestCase("urn:example:Cafe\u0301-._~9", "urn%3Aexample%3ACafe%CC%81-._~9")]
        [TestCase("urn:example:\U0001f680", "urn%3Aexample%3A%F0%9F%9A%80")]
        [TestCase("HTTPS://Example.COM/A/../Pump", "HTTPS%3A%2F%2FExample.COM%2FA%2F..%2FPump")]
        public void EncodesExactUtf8WithoutNormalizing(string applicationUri, string component)
        {
            using JsonDocument draft = JsonDocument.Parse("""{ "title": "Server" }""");
            using JsonDocument td = Write(draft, true, [applicationUri], []);
            Assert.That(td.RootElement.GetProperty("id").GetString(), Is.EqualTo("urn:opcua:wot:server:" + component));
        }

        /// <summary>
        /// An authored root ID passes through unchanged for Server and Node descriptions alike.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public void PreservesAuthoredIdWithoutMutatingSource(bool describesServer)
        {
            const string authored = "HTTPS://Example.COM/a%2fb/Cafe\u0301";
            const string original = """{ "title": "Server", "id": "HTTPS://Example.COM/a%2fb/Cafe\u0301" }""";
            using JsonDocument draft = JsonDocument.Parse(original);
            using JsonDocument td = Write(draft, describesServer, [null], []);
            Assert.Multiple(() =>
            {
                Assert.That(td.RootElement.GetProperty("id").GetString(), Is.EqualTo(authored));
                Assert.That(draft.RootElement.GetRawText(), Is.EqualTo(original));
            });
        }

        /// <summary>
        /// A Server Object and a Form do not imply that the TD describes the Server application.
        /// </summary>
        [Test]
        public void DoesNotGenerateAnIndividualNodeDocumentId()
        {
            using JsonDocument draft = JsonDocument.Parse(
                """{ "title": "Node", "uav:id": "i=2253", "forms": [{ "href": "opc.tcp://first.test:4840" }] }""");
            using JsonDocument td = Write(draft, false, ["urn:example:server:Pump"], []);
            Assert.That(td.RootElement.TryGetProperty("id", out _), Is.False);
        }

        /// <summary>
        /// The exporter or another peer is never a fallback for a missing Server ApplicationUri.
        /// </summary>
        [Test]
        public void RefusesMissingApplicationIdentity()
        {
            AssertRefused([], ["urn:example:exporter"], "missing");
        }

        /// <summary>
        /// Missing and invalid ApplicationUri assertions both withhold output.
        /// </summary>
        [TestCase(null, "missing")]
        [TestCase("", "missing")]
        [TestCase("relative/application", "invalid")]
        [TestCase(" https://example.com/application", "invalid")]
        [TestCase("urn:example:bad%XZ", "invalid")]
        [TestCase("urn:example:Caf\u00e9%XZ", "invalid")]
        [TestCase("https://example.com:\u0660", "invalid")]
        [TestCase("urn:", "invalid")]
        public void RefusesInvalidOrEmptyApplicationUri(string? candidate, string reason)
        {
            AssertRefused([candidate], [], reason);
        }

        /// <summary>
        /// An invalid code unit cannot be replaced with a different UTF-8 identity.
        /// </summary>
        [Test]
        public void RefusesUnpairedSurrogateInApplicationUri()
        {
            AssertRefused(["urn:example:" + new string('\ud800', 1)], [], "invalid");
        }

        /// <summary>
        /// No candidate wins through order, case folding, or an endpoint-derived suffix.
        /// </summary>
        [TestCase("urn:example:server:Pump", "urn:example:server:pump")]
        [TestCase("urn:example:server:pump", "urn:example:server:Pump")]
        public void RefusesConflictingCandidatesForOneServer(string first, string second)
        {
            AssertRefused([first, second], [], "conflicting ApplicationUri");
        }

        /// <summary>
        /// Claims from different application instances cannot share a generated ID.
        /// </summary>
        [Test]
        public void RefusesDuplicateApplicationUriAcrossDistinctInstances()
        {
            const string server = "urn:example:server:Pump";
            AssertRefused([server], ["urn:example:exporter", server], "Distinct Server instances");
        }

        private static JsonDocument Write(
            JsonDocument draft, bool describesServer, ArrayOf<string?> candidates, ArrayOf<string> otherClaims)
        {
            using var stream = new MemoryStream();
            using var writer = new Utf8JsonWriter(stream);
            bool written = WotThingDescriptionExport.TryWrite(
                writer, draft.RootElement, describesServer, candidates, otherClaims, out WotDiagnostic? diagnostic);
            Assert.That(written, Is.True, diagnostic?.Message);
            writer.Flush();
            return JsonDocument.Parse(stream.ToArray());
        }

        private static void AssertRefused(ArrayOf<string?> candidates, ArrayOf<string> otherClaims, string reason)
        {
            using JsonDocument draft = JsonDocument.Parse("""{ "title": "Server", "uav:id": "i=2253" }""");
            using var stream = new MemoryStream();
            using var writer = new Utf8JsonWriter(stream);
            bool written = WotThingDescriptionExport.TryWrite(
                writer, draft.RootElement, true, candidates, otherClaims, out WotDiagnostic? diagnostic);
            writer.Flush();
            Assert.Multiple(() =>
            {
                Assert.That(written, Is.False);
                Assert.That(diagnostic?.Severity, Is.EqualTo(WotDiagnosticSeverity.Error));
                Assert.That(diagnostic?.Location?.JsonPointer, Is.EqualTo("/id"));
                Assert.That(diagnostic?.Message, Does.Contain(reason));
                Assert.That(stream.Length, Is.Zero);
            });
        }
    }
}
