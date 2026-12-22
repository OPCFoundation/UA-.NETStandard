// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;
using Opc.Ua.Wot;
using Opc.Ua.WotCon.Bindings;
using Opc.Ua.WotCon.Client;
using Opc.Ua.WotCon.Server;
using Opc.Ua.WotCon.Server.Registry;

namespace Opc.Ua.WotCon.Tests
{
    /// <summary>
    /// Contains tests for WoT document kind contract.
    /// </summary>
    [TestFixture]
    [Category("WoT")]
    public sealed class WotDocumentKindContractTests
    {
        /// <summary>
        /// Verifies that document kind is distinct from the selector domain.
        /// </summary>
        /// <param name="value">The document kind value under test.</param>
        /// <param name="document">The document flag for this test case.</param>
        [TestCase(-1, false)]
        [TestCase(0, true)]
        [TestCase(1, true)]
        [TestCase(2, false)]
        [TestCase(3, false)]
        [TestCase(int.MaxValue, false)]
        public void DocumentKindIsDistinctFromTheSelectorDomain(int value, bool document)
        {
            Assert.That(WotDocumentKinds.IsDocument((WoTDocumentKindEnum)value), Is.EqualTo(document));
        }

        /// <summary>
        /// Verifies that non document kinds cannot construct stored or executable documents.
        /// </summary>
        [Test]
        public void NonDocumentKindsCannotConstructStoredOrExecutableDocuments(
            [Values(-1, 2, 3)] int value,
            [Values("group", "resource", "upload", "plan")] string surface)
        {
            var kind = (WoTDocumentKindEnum)value;

            Assert.That(() => Construct(surface, kind), Throws.TypeOf<ArgumentOutOfRangeException>()
                .With.Property("ParamName").EqualTo("kind"));
        }

        /// <summary>
        /// Verifies that both document kinds remain valid across document boundaries.
        /// </summary>
        /// <param name="kind">The wo t document kind enum.</param>
        [TestCase(WoTDocumentKindEnum.ThingDescription)]
        [TestCase(WoTDocumentKindEnum.ThingModel)]
        public void BothDocumentKindsRemainValidAcrossDocumentBoundaries(WoTDocumentKindEnum kind)
        {
            var group = new WotResourceGroup("documents", kind);
            var resource = new WotResource("documents", "document", kind, []);
            var upload = new WotRegistryDocument(kind, "documents", "document", ByteString.From("{}"u8));
            var plan = new WotBindingPlanRequest("document", kind, []);

            Assert.That(group.Kind, Is.EqualTo(kind));
            Assert.That(resource.Kind, Is.EqualTo(kind));
            Assert.That(upload.Kind, Is.EqualTo(kind));
            Assert.That(plan.Kind, Is.EqualTo(kind));
            Assert.That(plan.IsDeclarationContext, Is.EqualTo(kind == WoTDocumentKindEnum.ThingModel));
        }

        /// <summary>
        /// Verifies that non document creation kinds fail before any snapshot mutation.
        /// </summary>
        /// <param name="operation">The registry operation under test.</param>
        /// <param name="exists">The exists flag for this test case.</param>
        [Test]
        public async Task NonDocumentCreationKindsFailBeforeAnySnapshotMutation(
            [Values("createGroup", "getGroup", "createResource", "getResource", "createVersion", "getVersion")]
            string operation,
            [Values] bool exists)
        {
            using var service = new WotRegistryService();
            if (exists)
            {
                await service.GetOrCreateVersionAsync(
                    "documents", "document", "version", WoTDocumentKindEnum.ThingDescription).ConfigureAwait(false);
            }
            WotRegistrySnapshot before = service.Current;

            ServiceResultException error = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await CreateAsync(service, operation, WoTDocumentKindEnum.All).ConfigureAwait(false)))!;

            Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument));
            Assert.That(service.Current, Is.SameAs(before));
        }

        /// <summary>
        /// Verifies that non document upsert kinds are rejected without publishing.
        /// </summary>
        /// <param name="value">The numeric document kind value under test.</param>
        /// <param name="exists">The exists flag for this test case.</param>
        [Test]
        public async Task NonDocumentUpsertKindsAreRejectedWithoutPublishing(
            [Values(-1, 2, 3)] int value, [Values] bool exists)
        {
            using var service = new WotRegistryService();
            if (exists)
            {
                await service.UpsertResourceAsync(new WotUpsertResourceRequest
                {
                    GroupId = "documents",
                    ResourceId = "document",
                    Kind = WoTDocumentKindEnum.ThingDescription,
                    Content = ByteString.From(TestMaterialization.Td("urn:test:original"))
                }).ConfigureAwait(false);
            }
            WotRegistrySnapshot before = service.Current;

            WotRegistryMutationResult result = await service.UpsertResourceAsync(new WotUpsertResourceRequest
            {
                GroupId = "documents",
                ResourceId = "document",
                Kind = (WoTDocumentKindEnum)value,
                Content = ByteString.From(TestMaterialization.Td("urn:test:replacement"))
            }).ConfigureAwait(false);

            Assert.That(result.Outcome, Is.EqualTo(WoTOutcomeEnum.Rejected));
            Assert.That(result.Diagnostics, Is.Not.Empty);
            Assert.That(service.Current, Is.SameAs(before));
        }

        /// <summary>
        /// Verifies that non document plan kind fails before resolving an event definition.
        /// </summary>
        [Test]
        public void NonDocumentPlanKindFailsBeforeResolvingAnEventDefinition()
        {
            var resolver = new Mock<IWotThingResolver>(MockBehavior.Strict);
            byte[] document = Encoding.UTF8.GetBytes(
                                     /*lang=json,strict*/
                                     """
                {
                  "events":{"alarm":{"tm:ref":"urn:source:event",
                    "forms":[{"href":"https://source.test/events","op":"subscribeevent"}]}}
                }
                """);

            Assert.That(() => WotBindingPlanRequest.FromDocumentAsync(
                "document", WoTDocumentKindEnum.All, document, resolver.Object).AsTask(),
                Throws.TypeOf<ArgumentOutOfRangeException>().With.Property("ParamName").EqualTo("kind"));
            resolver.VerifyNoOtherCalls();
        }

        /// <summary>
        /// Exercises the ordinary validator's TD/TM version distinction.
        /// </summary>
        [TestCase("Thing", "", true)]
        [TestCase("Thing", """ "version":{"instance":"1.0.0"}, """, true)]
        [TestCase("Thing", """ "version":{"instance":"1.0.0","model":"2.0.0"}, """, true)]
        [TestCase("Thing", """ "version":{"model":"2.0.0"}, """, false)]
        [TestCase("Thing", """ "version":{}, """, false)]
        [TestCase("tm:ThingModel", """ "version":{"model":"2.0.0"}, """, true)]
        [Category("CTT-WOTB-VERSION-101")]
        public async Task OrdinaryVersionEnvelopeUsesTheDocumentRoleAsync(string role, string version, bool valid)
        {
            byte[] content = Encoding.UTF8.GetBytes(VersionedDocument(role, version));
            using var document = WotDocument.Parse(content);
            WotConversionResult<Export.UANodeSet> sync = WotNodeSetConverter.ToNodeSetResult(document);
            WotConversionResult<Export.UANodeSet> asyncResult = await WotNodeSetConverter.ToNodeSetResultAsync(document)
                .ConfigureAwait(false);

            Assert.That(sync.Value is not null, Is.EqualTo(valid), string.Join("; ", sync.Diagnostics));
            Assert.That(asyncResult.Value is not null, Is.EqualTo(valid), string.Join("; ", asyncResult.Diagnostics));
            Assert.That(sync.Diagnostics.Any(value => value.Location?.JsonPointer == "/version/instance"),
                Is.EqualTo(!valid));
            Assert.That(asyncResult.Diagnostics.Any(value => value.Location?.JsonPointer == "/version/instance"),
                Is.EqualTo(!valid));
            Assert.That(document.Utf8Json.ToArray(), Is.EqualTo(content));
            if (valid)
            {
                WoTDocumentKindEnum kind = role == "Thing"
                    ? WoTDocumentKindEnum.ThingDescription
                    : WoTDocumentKindEnum.ThingModel;
                Assert.That(WotBindingPlanRequest.FromDocument("document", kind, document).Forms,
                    Has.Length.EqualTo(1));
            }
        }

        /// <summary>
        /// Rejects invalid TDs before event resolution or executable plan creation.
        /// </summary>
        [Test]
        [Category("CTT-WOTB-VERSION-101")]
        public async Task InvalidOrdinaryTdVersionStopsBeforeResolutionAndPlanningAsync()
        {
            var resolver = new Mock<IWotThingResolver>(MockBehavior.Strict);
            byte[] content = Encoding.UTF8.GetBytes(VersionedDocument(
                "Thing", """ "version":{"model":"2.0.0"}, """,
                """ "events":{"alarm":{"tm:ref":"urn:source:event"}}, """));
            using var document = WotDocument.Parse(content);

            Assert.That(() => WotFormExtractor.Extract(content), Throws.TypeOf<FormatException>()
                .With.Message.Contains("version.instance"));
            Assert.That(() => WotBindingPlanRequest.FromDocument(
                "document", WoTDocumentKindEnum.ThingDescription, document),
                Throws.TypeOf<FormatException>().With.Message.Contains("version.instance"));
            Assert.That(() => WotBindingPlanRequest.FromDocument(
                "document", WoTDocumentKindEnum.ThingDescription, content),
                Throws.TypeOf<FormatException>().With.Message.Contains("version.instance"));
            Assert.That(() => WotBindingPlanRequest.FromDocument(
                "document", WoTDocumentKindEnum.ThingModel, document),
                Throws.TypeOf<FormatException>().With.Message.Contains("version.instance"));
            FormatException error = (await Assert.ThrowsAsync<FormatException>(async () =>
                    await WotBindingPlanRequest.FromDocumentAsync(
                        "document", WoTDocumentKindEnum.ThingDescription, content, resolver.Object)
                        .ConfigureAwait(false))
                .ConfigureAwait(false))!;

            Assert.That(error.Message, Does.Contain("version.instance"));
            WotConversionResult<Export.UANodeSet> converted = await WotNodeSetConverter.ToNodeSetResultAsync(
                document, thingResolver: resolver.Object).ConfigureAwait(false);
            Assert.That(converted.Value, Is.Null);
            Assert.That(converted.Diagnostics.Single().Location?.JsonPointer, Is.EqualTo("/version/instance"));
            resolver.VerifyNoOtherCalls();
        }

        /// <summary>
        /// Ensures a TD result role does not make a Projection plan an ordinary TD.
        /// </summary>
        [Test]
        [Category("CTT-WOTB-VERSION-101")]
        public void ProjectionPlanKeepsItsOwnAdmission()
        {
            const string text = """
                {
                  "@type":["Thing","uav:projection"],
                  "id":"urn:test:plan",
                  "version":{"model":"2.0.0"},
                  "uav:projects":[]
                }
                """;
            using var document = WotDocument.Parse(Encoding.UTF8.GetBytes(text));
            Assert.That(WotProjection.IsProjection(document), Is.True);

            WotConversionResult<Export.UANodeSet> result = WotNodeSetConverter.ToNodeSetResult(document);

            Assert.That(result.Value, Is.Null);
            Assert.That(result.Diagnostics.Single().Code, Is.EqualTo(WotDiagnosticCode.ProjectionManifestInvalid));
            Assert.That(WotFormExtractor.Extract(document.Utf8Json), Is.Empty);
        }

        /// <summary>
        /// A host can supply the ordinary document role when the TD omits its root type.
        /// </summary>
        [Test]
        [Category("CTT-WOTB-VERSION-101")]
        public void RolelessDocumentRequiresExplicitTdAdmissionContext()
        {
            const string text = """
                {"title":"Pump","version":{"model":"2.0.0"}}
                """;
            using var document = WotDocument.Parse(Encoding.UTF8.GetBytes(text));

            Assert.That(document.GetOrdinaryVersionDiagnostic(), Is.Null);
            Assert.That(() => WotBindingPlanRequest.FromDocument(
                "document", WoTDocumentKindEnum.ThingDescription, document),
                Throws.TypeOf<FormatException>().With.Message.Contains("version.instance"));
            Assert.That(WotBindingPlanRequest.FromDocument("document", WoTDocumentKindEnum.ThingModel, document).Kind,
                Is.EqualTo(WoTDocumentKindEnum.ThingModel));
        }

        /// <summary>
        /// Refuses the invalid version before publishing any registry state.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [Category("CTT-WOTB-VERSION-101")]
        public async Task InvalidOrdinaryTdVersionDoesNotPublishAsync(bool useFluentBuilder)
        {
            var services = new ServiceCollection();
            if (useFluentBuilder)
            {
                services.AddOpcUa().AddWotRegistryServer();
            }
            await using ServiceProvider provider = services.BuildServiceProvider();
            using WotRegistryService? direct = useFluentBuilder ? null : new WotRegistryService();
            IWotRegistryService registry = direct ?? provider.GetRequiredService<IWotRegistryService>();
            WotRegistrySnapshot before = registry.Current;

            WotRegistryMutationResult result = await registry.UpsertResourceAsync(new WotUpsertResourceRequest
            {
                GroupId = "documents",
                ResourceId = "pump",
                Kind = WoTDocumentKindEnum.ThingDescription,
                Content = ByteString.From(Encoding.UTF8.GetBytes(
                    VersionedDocument("Thing", """ "version":{"model":"2.0.0"}, """)))
            }).ConfigureAwait(false);

            Assert.That(result.Outcome, Is.EqualTo(WoTOutcomeEnum.Rejected));
            Assert.That(result.Diagnostics.Single(), Does.Contain("version.instance"));
            Assert.That(registry.Current, Is.SameAs(before));
        }

        private static string VersionedDocument(string role, string version, string? extra = null)
        {
            return $$$"""
                {
                  "@context":["https://www.w3.org/2022/wot/td/v1.1",
                    {"uav":"http://opcfoundation.org/UA/WoT-Binding/"}],
                  "@type":"{{{role}}}",
                  "id":"urn:test:pump",
                  "title":"Pump",
                  {{{version}}}
                  {{{extra}}}
                  "securityDefinitions":{"none":{"scheme":"nosec"}},
                  "security":"none",
                  "properties":{"speed":{"type":"number","readOnly":true,
                    "forms":[{"href":"https://pump.example/speed","op":"readproperty"}]}}
                }
                """;
        }

        private static void Construct(string surface, WoTDocumentKindEnum kind)
        {
            switch (surface)
            {
                case "group":
                    _ = new WotResourceGroup("documents", kind);
                    break;
                case "resource":
                    _ = new WotResource("documents", "document", kind, []);
                    break;
                case "upload":
                    _ = new WotRegistryDocument(kind, "documents", "document", ByteString.From("{}"u8));
                    break;
                case "plan":
                    _ = new WotBindingPlanRequest("document", kind, []);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(surface));
            }
        }

        private static async Task CreateAsync(
            WotRegistryService service, string operation, WoTDocumentKindEnum kind)
        {
            switch (operation)
            {
                case "createGroup":
                    await service.TryCreateGroupAsync("documents", kind).ConfigureAwait(false);
                    break;
                case "getGroup":
                    await service.GetOrCreateGroupAsync("documents", kind).ConfigureAwait(false);
                    break;
                case "createResource":
                    await service.TryCreateResourceAsync("documents", "document", kind).ConfigureAwait(false);
                    break;
                case "getResource":
                    await service.GetOrCreateResourceAsync("documents", "document", kind).ConfigureAwait(false);
                    break;
                case "createVersion":
                    await service.TryCreateVersionAsync("documents", "document", "version", kind).ConfigureAwait(false);
                    break;
                case "getVersion":
                    await service.GetOrCreateVersionAsync("documents", "document", "version", kind)
                        .ConfigureAwait(false);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(operation));
            }
        }
    }
}
