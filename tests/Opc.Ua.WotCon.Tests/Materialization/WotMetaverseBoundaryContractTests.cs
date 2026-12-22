// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.SpecTraceability;
using Opc.Ua.Wot;

namespace Opc.Ua.WotCon.Tests.Materialization
{
    /// <summary>
    /// Exercises the available managed consumers of the shared WoT and OpenUSD Binding corpus.
    /// </summary>
    [TestFixture]
    [Parallelizable]
    public sealed class WotMetaverseBoundaryContractTests
    {
        /// <summary>
        /// Selects the frozen editions explicitly and keeps newer managed vectors out of Binding.
        /// </summary>
        [Test]
        public void CorpusKeepsEditionTuplesSeparate()
        {
            JsonElement current = Edition(k_current);
            JsonElement binding = Edition(k_binding);
            Assert.That(Text(current, "wotCommit"), Is.EqualTo("6d9d1af97816c60a9ddd0030afd70af4b8b42d20"));
            Assert.That(Text(binding, "wotCommit"), Is.EqualTo("7c84d94d49b3fad11312734158e63504dab38e4f"));
            JsonElement currentCe = current.GetProperty("cloudEvents");
            JsonElement bindingCe = binding.GetProperty("cloudEvents");
            foreach (string extension in new[] { "descriptor", "opcua", "wot" })
            {
                Assert.That(Text(bindingCe.GetProperty(extension), "commit"),
                    Is.EqualTo("6ac67d40c38e63621d32f29c9f1a0d69c2d583da"));
                Assert.That(Text(currentCe.GetProperty(extension), "sha256"),
                    Is.Not.EqualTo(Text(bindingCe.GetProperty(extension), "sha256")));
            }
            Assert.That(current.TryGetProperty("managed", out _), Is.True);
            Assert.That(binding.TryGetProperty("managed", out _), Is.False);
        }

        /// <summary>
        /// Rejects requests that cannot name the exact corpus and edition.
        /// </summary>
        [Test]
        public void CorpusRejectsUnknownRevisionHashAndEdition()
        {
            Assert.That(() => WotSpecVectors.MetaverseBoundaryEdition(k_revision, new string('0', 64), k_current),
                Throws.TypeOf<InvalidDataException>().With.Message.Contains("SHA-256 mismatch"));
            Assert.That(() => WotSpecVectors.MetaverseBoundaryEdition("2.0.0", k_sha256, k_current),
                Throws.TypeOf<InvalidDataException>().With.Message.Contains("revision '2.0.0'"));
            Assert.That(() => Edition("wot-current/openusd-binding-normative"),
                Throws.TypeOf<InvalidDataException>().With.Message.Contains("edition"));
        }

        /// <summary>
        /// Captures the annotated native type in its owning scope and rejects a detached schema.
        /// </summary>
        [Test]
        public void SourceSchemaUsesItsOwnTypedAnnotations()
        {
            JsonElement mapping = Managed("mapping");
            using var document = WotDocument.Parse(Received(Managed("capture")));
            JsonElement property = document.Properties[Text(mapping, "affordance")];
            WotPayloadSchema schema = WotNodeSetConverter.CapturePayloadSchema(
                document, WotAffordanceKind.Property, property);
            Assert.That(schema.Diagnostics, Is.Empty);
            Assert.That(schema.TryGetTypeBinding(string.Empty, out WotPayloadTypeBinding? type), Is.True);
            var dataTypeId = new ExpandedNodeId(mapping.GetProperty("dataTypeId").GetUInt32());
            var builtInType = (BuiltInType)Enum.Parse(typeof(BuiltInType), Text(mapping, "builtInType"));
            Assert.That(type!.DataTypeId, Is.EqualTo(dataTypeId));
            TypeInfo expected = TypeInfo.Create(builtInType, mapping.GetProperty("valueRank").GetInt32());
            Assert.That(type.TypeInfo, Is.EqualTo(expected));
            Assert.That(type.ResolvedBrowseName, Is.EqualTo(Text(mapping, "expandedBrowseName")));
            Assert.That(() => WotNodeSetConverter.CapturePayloadSchema(
                    document, WotAffordanceKind.Property, property.Clone()),
                Throws.ArgumentException.With.Property("ParamName").EqualTo("affordance"));
        }

        /// <summary>
        /// Projection preserves the original origin only when the received source satisfies its pin.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task ImportedProjectionRequiresExactBytesAndRetainsOrigin(bool changedBytes)
        {
            JsonElement capture = Managed("capture");
            JsonElement vector = Managed("importedProjection");
            string sourceHref = Text(capture, "thingId");
            string received = Text(capture, "received");
            string representation = changedBytes ? received + Text(vector, "transformedSourceSuffix") : received;
            WotResolverResult source = WotResolverResult.FromBytes(
                Encoding.UTF8.GetBytes(representation), Text(capture, "contentType"));
            var sources = new Mock<IWotThingResolver>(MockBehavior.Strict);
            sources.Setup(r => r.ResolveThingAsync(
                sourceHref, It.IsAny<WotResolutionContext>(), It.IsAny<CancellationToken>())).ReturnsAsync(source);
            using var plan = WotDocument.Parse(Received(vector));
            var resolver = new WotProjectionResolver(sources.Object);
            WotConversionResult<WotDocument> result = await resolver.ResolveAsync(plan).ConfigureAwait(false);
            using WotDocument? view = result.Value;

            if (changedBytes)
            {
                var code = (WotDiagnosticCode)Enum.Parse(typeof(WotDiagnosticCode), Text(vector, "mismatchCode"));
                Assert.That(result.Success, Is.False);
                Assert.That(view, Is.Null);
                Assert.That(result.Diagnostics, Has.Some.Matches<WotDiagnostic>(d => d is not null &&
                    d.Code == code && d.Message?.Contains(
                        "'" + Text(vector, "sourceName") + "'", StringComparison.Ordinal) == true));
            }
            else
            {
                Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
                JsonElement imported = view!.Properties[Text(vector, "importedAffordance")];
                Assert.That(Text(imported, "type"), Is.EqualTo("integer"));
                Assert.That(Text(imported, "uav:resolvedFrom"), Is.EqualTo(Text(vector, "resolvedFrom")));
                JsonElement local = view.Properties[Text(vector, "localAffordance")];
                Assert.That(local.TryGetProperty("uav:resolvedFrom", out _), Is.False);
            }
            sources.Verify(r => r.ResolveThingAsync(
                sourceHref, It.IsAny<WotResolutionContext>(), It.IsAny<CancellationToken>()), Times.AtLeastOnce);
            sources.VerifyNoOtherCalls();
        }

        private static byte[] Received(JsonElement group)
        {
            return Encoding.UTF8.GetBytes(Text(group, "received"));
        }

        private static JsonElement Managed(string group)
        {
            return Edition(k_current).GetProperty("managed").GetProperty(group);
        }

        private static JsonElement Edition(string edition)
        {
            return WotSpecVectors.MetaverseBoundaryEdition(k_revision, k_sha256, edition);
        }

        private static string Text(JsonElement element, string property)
        {
            return element.GetProperty(property).GetString()!;
        }

        private const string k_revision = "1.0.0";
        private const string k_sha256 = "308b24ff894086c2fe9157f91c753584d5458fc0cc4d12186549aced74d8db76";
        private const string k_current = "wot-current";
        private const string k_binding = "openusd-binding-normative";
    }
}
