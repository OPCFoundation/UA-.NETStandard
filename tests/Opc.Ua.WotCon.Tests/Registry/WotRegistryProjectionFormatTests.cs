// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server;
using Opc.Ua.WotCon.Server.Materialization;
using Opc.Ua.WotCon.Server.Registry;
using Opc.Ua.WotCon.Tests.Materialization;
using Opc.Ua.XRegistry.Server;

namespace Opc.Ua.WotCon.Tests.Registry
{
    /// <summary>
    /// Contains tests for projection plans using ordinary TD/TM registry formats.
    /// </summary>
    [TestFixture]
    [Category("WoT")]
    public sealed class WotRegistryProjectionFormatTests
    {
        private const string UnsupportedContentType = "application/x-unsupported";

        /// <summary>
        /// Verifies that projection plans require matching TD/TM format and media type.
        /// </summary>
        /// <param name="format">The projection format text.</param>
        /// <param name="contentType">The content type used by this test case.</param>
        [TestCase("WoT-TM/1.1", "application/tm+json")]
        [TestCase("Unsupported/1.1", "application/td+json")]
        [TestCase("WoT-TD/1.1", UnsupportedContentType)]
        [TestCase("Unsupported/1.1", UnsupportedContentType)]
        [TestCase("WoT-TD/9.9", "application/td+json")]
        [TestCase("", "application/td+json")]
        [TestCase("WoT-TD/1.1", "")]
        public async Task ProjectionPlansRequireMatchingFormatAndMediaType(string format, string contentType)
        {
            using var service = new WotRegistryService();
            WotUpsertResourceRequest request = Request(WoTDocumentKindEnum.ThingDescription);
            request.Format = format;
            request.ContentType = contentType;
            int changes = 0;
            service.Changed += (_, _) => changes++;

            WotRegistryMutationResult result = await service.UpsertResourceAsync(request).ConfigureAwait(false);

            Assert.That(result.Outcome, Is.EqualTo(WoTOutcomeEnum.Rejected));
            Assert.That(result.Resource, Is.Null);
            Assert.That(result.Diagnostics, Is.Not.Empty);
            Assert.That(service.Current.Generation, Is.Zero);
            Assert.That(service.Current.FindGroup("plans"), Is.Null);
            Assert.That(changes, Is.Zero);
        }

        /// <summary>
        /// Verifies that explicit format detection preserves the declared kind guard.
        /// </summary>
        /// <param name="wrongKind">The wrong-kind flag for this test case.</param>
        [TestCase(false)]
        [TestCase(true)]
        public async Task ExplicitFormatDetectionPreservesTheDeclaredKindGuard(bool wrongKind)
        {
            using var service = new WotRegistryService();
            WotUpsertResourceRequest request = Request(WoTDocumentKindEnum.ThingModel);
            request.Format = "WoT-TD/1.1";
            request.ContentType = "application/td+json";
            request.DetectProjectionFormat = true;
            if (wrongKind)
            {
                request.Kind = WoTDocumentKindEnum.ThingDescription;
            }

            WotRegistryMutationResult result = await service.UpsertResourceAsync(request).ConfigureAwait(false);

            Assert.That(result.Outcome, Is.EqualTo(wrongKind ? WoTOutcomeEnum.Rejected : WoTOutcomeEnum.Success));
            if (wrongKind)
            {
                Assert.That(service.Current.Generation, Is.Zero);
                Assert.That(result.Diagnostics, Is.Not.Empty);
            }
            else
            {
                Assert.That(result.Resource!.Kind, Is.EqualTo(WoTDocumentKindEnum.ThingModel));
                Assert.That(result.Resource.DefaultVersion!.Format, Is.EqualTo("WoT-TM/1.1"));
                Assert.That(result.Resource.DefaultVersion.ContentType, Is.EqualTo("application/tm+json"));
            }
        }

        /// <summary>
        /// Verifies that the ordinary root role controls the stored subtype without rewriting bytes.
        /// </summary>
        /// <param name="kind">The wo t document kind enum.</param>
        [TestCase(WoTDocumentKindEnum.ThingDescription)]
        [TestCase(WoTDocumentKindEnum.ThingModel)]
        public async Task ProjectionRootRoleControlsTheStoredSubtypeWithoutRewritingBytes(WoTDocumentKindEnum kind)
        {
            using var service = new WotRegistryService();
            WotUpsertResourceRequest request = Request(kind);

            WotRegistryMutationResult result = await service.UpsertResourceAsync(request).ConfigureAwait(false);

            Assert.That(result.Outcome, Is.EqualTo(WoTOutcomeEnum.Success));
            Assert.That(result.Resource!.Kind, Is.EqualTo(kind));
            WotResourceVersion version = result.Resource.DefaultVersion!;
            Assert.That(version.Format, Is.EqualTo(kind == WoTDocumentKindEnum.ThingModel
                ? "WoT-TM/1.1" : "WoT-TD/1.1"));
            Assert.That(version.ContentType, Is.EqualTo(kind == WoTDocumentKindEnum.ThingModel
                ? "application/tm+json" : "application/td+json"));
            ByteString actual = await service.ReadContentAsync(version).ConfigureAwait(false);
            Assert.That(actual, Is.EqualTo(request.Content));
            WoTValidationOutcomeDataType validation = await service.ValidateVersionAsync(
                "plans", "view", version.VersionId).ConfigureAwait(false);
            Assert.That(validation.FormatValidated, Is.False);
            Assert.That(validation.FormatOutcome, Is.EqualTo(WoTOutcomeEnum.Skipped));
            Assert.That(validation.CompatibilityValidated, Is.False);
        }

        /// <summary>
        /// Verifies that projection result kind cannot disagree with the resource.
        /// </summary>
        /// <param name="declared">The wo t document kind enum.</param>
        /// <param name="requested">The wo t document kind enum.</param>
        [TestCase(WoTDocumentKindEnum.ThingDescription, WoTDocumentKindEnum.ThingModel)]
        [TestCase(WoTDocumentKindEnum.ThingModel, WoTDocumentKindEnum.ThingDescription)]
        public async Task ProjectionResultKindCannotDisagreeWithTheResource(
            WoTDocumentKindEnum declared, WoTDocumentKindEnum requested)
        {
            using var service = new WotRegistryService();
            WotUpsertResourceRequest request = Request(declared);
            request.Kind = requested;

            WotRegistryMutationResult result = await service.UpsertResourceAsync(request).ConfigureAwait(false);

            Assert.That(result.Outcome, Is.EqualTo(WoTOutcomeEnum.Rejected));
            Assert.That(service.Current.Generation, Is.Zero);
            Assert.That(result.Diagnostics, Is.Not.Empty);
        }

        /// <summary>
        /// Verifies that an ordinary document without the projection marker is admitted as ordinary TD.
        /// </summary>
        [TestCase("Thing", WoTDocumentKindEnum.ThingDescription)]
        [TestCase("tm:ThingModel", WoTDocumentKindEnum.ThingModel)]
        public async Task OrdinaryDocumentWithoutProjectionMarkerIsNotTreatedAsAPlan(
            string type,
            WoTDocumentKindEnum kind)
        {
            using var service = new WotRegistryService();
            JsonObject document = Plan(kind);
            document["@type"] = type;
            document.Remove("wot:projects");
            WotUpsertResourceRequest request = Request(kind);
            request.Content = ByteString.From(Encoding.UTF8.GetBytes(document.ToJsonString()));

            WotRegistryMutationResult result = await service.UpsertResourceAsync(request).ConfigureAwait(false);

            Assert.That(result.Outcome, Is.EqualTo(WoTOutcomeEnum.Success));
            Assert.That(service.Current.Generation, Is.EqualTo(1));
        }

        /// <summary>
        /// Verifies that current plan admission requires its complete plan header.
        /// </summary>
        [TestCase("@type")]
        [TestCase("wot:scenario")]
        [TestCase("wot:projects")]
        public async Task CurrentPlanAdmissionRequiresItsCompletePlanHeader(string missing)
        {
            using var service = new WotRegistryService();
            JsonObject document = Plan(WoTDocumentKindEnum.ThingDescription);
            document.Remove(missing);
            WotUpsertResourceRequest request = Request(WoTDocumentKindEnum.ThingDescription);
            request.Content = ByteString.From(Encoding.UTF8.GetBytes(document.ToJsonString()));

            WotRegistryMutationResult result = await service.UpsertResourceAsync(request).ConfigureAwait(false);

            Assert.That(result.Outcome, Is.EqualTo(WoTOutcomeEnum.Rejected));
            Assert.That(service.Current.Generation, Is.Zero);
            Assert.That(result.Diagnostics, Is.Not.Empty);
        }

        /// <summary>
        /// Registry admission checks a direct selector without confusing ordinary TM event references with it.
        /// </summary>
        [TestCase("wot:ref", WoTOutcomeEnum.Rejected)]
        [TestCase("tm:ref", WoTOutcomeEnum.Success)]
        public async Task EventReferenceWithoutPointerIsOnlyInvalidAsSelector(string term, WoTOutcomeEnum expected)
        {
            const WoTDocumentKindEnum kind = WoTDocumentKindEnum.ThingDescription;
            using var service = new WotRegistryService();
            JsonObject document = Plan(kind);
            document["wot:projects"]![0]!["type"] = "application/tm+json";
            document["events"] = new JsonObject
            {
                ["alarm"] = new JsonObject
                {
                    [term] = "urn:registry:projection:source",
                    ["forms"] = new JsonArray(new JsonObject
                    {
                        ["op"] = "subscribeevent",
                        ["href"] = "https://example.test/alarms"
                    })
                }
            };
            WotUpsertResourceRequest request = Request(kind);
            request.Content = ByteString.From(Encoding.UTF8.GetBytes(document.ToJsonString()));

            WotRegistryMutationResult result = await service.UpsertResourceAsync(request).ConfigureAwait(false);

            Assert.That(result.Outcome, Is.EqualTo(expected));
            Assert.That(service.Current.Generation, Is.EqualTo(expected == WoTOutcomeEnum.Success ? 1 : 0));
        }

        /// <summary>
        /// Verifies that projection cannot change the kind of an existing group.
        /// </summary>
        /// <param name="existing">The wo t document kind enum.</param>
        /// <param name="incoming">The wo t document kind enum.</param>
        [TestCase(WoTDocumentKindEnum.ThingDescription, WoTDocumentKindEnum.ThingModel)]
        [TestCase(WoTDocumentKindEnum.ThingModel, WoTDocumentKindEnum.ThingDescription)]
        public async Task ProjectionCannotChangeTheKindOfAnExistingGroup(
            WoTDocumentKindEnum existing, WoTDocumentKindEnum incoming)
        {
            using var service = new WotRegistryService();
            await service.GetOrCreateGroupAsync("plans", existing).ConfigureAwait(false);
            long generation = service.Current.Generation;

            WotRegistryMutationResult result = await service.UpsertResourceAsync(Request(incoming)).ConfigureAwait(false);

            Assert.That(result.Outcome, Is.EqualTo(WoTOutcomeEnum.Rejected));
            Assert.That(service.Current.Generation, Is.EqualTo(generation));
            Assert.That(service.Current.FindGroup("plans")!.Kind, Is.EqualTo(existing));
            Assert.That(service.Current.FindResource("plans", "view"), Is.Null);
        }

        /// <summary>
        /// Verifies that restored plan admission runs before any runtime publication.
        /// </summary>
        /// <param name="format">The projection format text.</param>
        /// <param name="contentType">The content type used by this test case.</param>
        /// <param name="storedKind">The stored kind used by this test case.</param>
        [TestCase("WoT-TD/1.1", "application/json", WoTDocumentKindEnum.ThingDescription)]
        [TestCase("Unsupported/1.1", "application/td+json", WoTDocumentKindEnum.ThingDescription)]
        [TestCase("Unsupported/1.1", UnsupportedContentType, WoTDocumentKindEnum.ThingModel)]
        [Category("Integration")]
        public async Task RestoredPlanAdmissionRunsBeforeAnyRuntimePublication(
            string format, string contentType, WoTDocumentKindEnum storedKind)
        {
            string root = Path.Combine(
                Path.GetTempPath(), "format-restore", Guid.NewGuid().ToString("N")[..12]);
            Directory.CreateDirectory(root);
            try
            {
                using var storage = new PreparedWotTestStorage(root);
                WotUpsertResourceRequest plan = Request(WoTDocumentKindEnum.ThingDescription);
                using (FileWotRegistryStore store = storage.OpenStore())
                using (var initial = new WotRegistryService(store))
                {
                    await initial.InitializeAsync().ConfigureAwait(false);
                    await initial.UpsertResourceAsync(new WotUpsertResourceRequest
                    {
                        GroupId = "plans",
                        ResourceId = "source",
                        Content = ByteString.From(TestMaterialization.Td("urn:registry:projection:source"))
                    }).ConfigureAwait(false);
                    Assert.That((await initial.UpsertResourceAsync(plan).ConfigureAwait(false)).Changed, Is.True);
                }
                string manifestPath = Path.Combine(root, "manifest.json");
                JsonObject manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
                JsonObject group = manifest["Groups"]!.AsArray().OfType<JsonObject>()
                    .Single(value => value["GroupId"]!.GetValue<string>() == "plans");
                JsonObject resource = group["Resources"]!.AsArray().OfType<JsonObject>()
                    .Single(value => value["ResourceId"]!.GetValue<string>() == "view");
                resource["Kind"] = (int)storedKind;
                JsonObject version = resource["Versions"]![0]!.AsObject();
                version["Format"] = format;
                version["ContentType"] = contentType;
                File.WriteAllText(manifestPath, manifest.ToJsonString());

                await using PreparedWotTestRuntime runtime = await PreparedWotTestRuntime.StartAsync().ConfigureAwait(false);
                ArrayOf<NodeManagerRegistration> registrations = runtime.Lifecycle.Registrations;
                using FileWotRegistryStore restoredStore = storage.OpenStore();
                using var service = new WotRegistryService(restoredStore);
                if (storedKind != WoTDocumentKindEnum.ThingDescription)
                {
                    await Assert.ThatAsync(async () => await service.InitializeAsync().ConfigureAwait(false),
                        Throws.TypeOf<InvalidDataException>()).ConfigureAwait(false);
                    Assert.That(runtime.Lifecycle.Registrations, Is.EqualTo(registrations));
                    Assert.That(service.Current.RefreshGeneration, Is.Zero);
                    return;
                }
                await service.InitializeAsync().ConfigureAwait(false);
                Assert.That(await service.ReadContentAsync(service.Current.FindResource("plans", "view")!.DefaultVersion!)
                    .ConfigureAwait(false), Is.EqualTo(plan.Content));
                WoTValidationOutcomeDataType validation = await service.ValidateResourceAsync("plans", "view")
                    .ConfigureAwait(false);
                Assert.That(validation.FormatOutcome, Is.EqualTo(WoTOutcomeEnum.Failed));
                var host = new FakeWotProjectionHost();
                using var viewHost = new LifecycleWotViewProjectionHost(runtime.Lifecycle);
                using var coordinator = new WotMaterializationCoordinator(
                    service, runtime.Observe(host.RecordCommitted),
                    documentConverter: new FakeWotDocumentConverter(), viewProjectionHost: viewHost);

                WotRefreshResult refresh = await coordinator.RefreshAsync(new WotRefreshRequest
                {
                    Options = new WoTRefreshOptionsDataType { Atomicity = WoTAtomicityEnum.PerRegistry }
                }).ConfigureAwait(false);

                Assert.That(host.Operations, Is.Empty, "An invalid plan cannot publish its atomic unit's sources first.");
                Assert.That(runtime.Lifecycle.Registrations, Is.EqualTo(registrations));
                Assert.That(refresh.NewGeneration, Is.Zero);
                WoTResourceLoadResultDataType result = refresh.Results.Single(value => value.ResourceId == "view");
                Assert.That(result.Outcome, Is.EqualTo(WoTOutcomeEnum.Failed));
                Assert.That(result.Phase, Is.EqualTo(WoTPhaseEnum.FormatValidation));
                Assert.That(result.LoadState, Is.EqualTo(WoTLoadStateEnum.Failed));
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        }

        /// <summary>
        /// Verifies that changing content type for identical bytes invalidates validation and runtime admission.
        /// </summary>
        [Test]
        [Category("Integration")]
        public async Task ChangingContentTypeForIdenticalBytesInvalidatesValidationAndRuntimeAdmission()
        {
            await using PreparedWotTestRuntime runtime = await PreparedWotTestRuntime.StartAsync().ConfigureAwait(false);
            WotRegistryService service = await runtime.CreateRegistryAsync().ConfigureAwait(false);
            var request = new WotUpsertResourceRequest
            {
                GroupId = "ordinary",
                ResourceId = "source",
                Content = ByteString.From(TestMaterialization.Td("urn:source"))
            };
            WotRegistryMutationResult created = await service.UpsertResourceAsync(request).ConfigureAwait(false);
            WotResourceVersion original = created.Resource!.DefaultVersion!;
            var changes = new List<ArrayOf<WotProjectionChange>>();
            IWotInvocationProjectionHost host = runtime.Observe(changes.Add);
            using var coordinator = new WotMaterializationCoordinator(
                service, host, documentConverter: new FakeWotDocumentConverter())
            {
                ServerNamespaceUris = runtime.Namespaces
            };
            await coordinator.RefreshAsync(new WotRefreshRequest()).ConfigureAwait(false);
            WoTValidationOutcomeDataType validation = await service.ValidateResourceAsync("ordinary", "source")
                .ConfigureAwait(false);
            Assert.That(validation.FormatOutcome, Is.EqualTo(WoTOutcomeEnum.Skipped));

            request.ContentType = "application/td+json; charset=utf-8";
            WotRegistryMutationResult changed = await service.UpsertResourceAsync(request).ConfigureAwait(false);

            Assert.That(changed.Outcome, Is.EqualTo(WoTOutcomeEnum.Success));
            WotResource resource = changed.Resource!;
            Assert.That(resource.DefaultVersion!.Digest, Is.EqualTo(original.Digest));
            Assert.That(resource.DefaultVersion.VersionId, Is.EqualTo(original.VersionId));
            Assert.That(resource.DefaultVersion.Validation, Is.Null, "Format validation also depends on ContentType.");
            Assert.That(resource.Validation, Is.Null);
            Assert.That(resource.LoadState, Is.EqualTo(WoTLoadStateEnum.Unloaded));
            WotRefreshResult refreshed = await coordinator.RefreshAsync(new WotRefreshRequest()).ConfigureAwait(false);
            Assert.That(refreshed.Results.Single().Outcome, Is.Not.EqualTo(WoTOutcomeEnum.Unchanged));
            Assert.That(changes, Has.Count.EqualTo(2));
            Assert.That(changes[0].ToList().Single().Current, Is.Null);
            Assert.That(changes[1].ToList().Single().Current, Is.Not.Null);
        }

        /// <summary>
        /// Verifies that validation publication remains bound to the read version.
        /// </summary>
        [TestCase("unchanged")]
        [TestCase("contentType")]
        [TestCase("incarnation")]
        public async Task ValidationPublicationRemainsBoundToTheReadVersion(string mutation)
        {
            var persisted = new InMemoryWotRegistryStore();
            var blobStore = new Mock<IXRegistryResourceStore>(MockBehavior.Strict);
            blobStore.Setup(value => value.WriteAsync(
                    It.IsAny<string>(), It.IsAny<long>(), It.IsAny<ByteString>(), It.IsAny<CancellationToken>()))
                .Returns((string key, long offset, ByteString data, CancellationToken ct) =>
                    persisted.ResourceStore.WriteAsync(key, offset, data, ct));
            var store = new ValidationStore(persisted, blobStore.Object);
            using var service = new WotRegistryService(store);
            var request = new WotUpsertResourceRequest
            {
                GroupId = "ordinary",
                ResourceId = "source",
                VersionId = "v1",
                Content = ByteString.From(TestMaterialization.Td("urn:source"))
            };
            WotRegistryMutationResult created = await service.UpsertResourceAsync(request).ConfigureAwait(false);
            WotResourceVersion original = created.Resource!.DefaultVersion!;
            var readStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var readResult = new TaskCompletionSource<ByteString>(TaskCreationOptions.RunContinuationsAsynchronously);
            blobStore.Setup(value => value.ReadAsync(
                    original.DigestHex, 0, request.Content.Length, It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    readStarted.SetResult(true);
                    return new ValueTask<ByteString>(readResult.Task);
                });

            Task<WoTValidationOutcomeDataType> validating =
                service.ValidateVersionAsync("ordinary", "source", "v1").AsTask();
            try
            {
                Assert.That(readStarted.Task.IsCompleted, Is.True);
                if (mutation == "contentType")
                {
                    request.ContentType = "application/td+json; charset=utf-8";
                    await service.UpsertResourceAsync(request).ConfigureAwait(false);
                }
                else if (mutation == "incarnation")
                {
                    await service.DeleteResourceAsync("ordinary", "source").ConfigureAwait(false);
                    await service.UpsertResourceAsync(request).ConfigureAwait(false);
                }
            }
            finally
            {
                readResult.TrySetResult(request.Content);
            }

            if (mutation == "unchanged")
            {
                WoTValidationOutcomeDataType result = await validating.ConfigureAwait(false);
                Assert.That(result.FormatOutcome, Is.EqualTo(WoTOutcomeEnum.Skipped));
                Assert.That(service.Current.FindResource("ordinary", "source")!.DefaultVersion!.Validation,
                    Is.Not.Null);
            }
            else
            {
                ServiceResultException error = (await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await validating.ConfigureAwait(false)))!;
                Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
                Assert.That(service.Current.FindResource("ordinary", "source")!.DefaultVersion!.Validation, Is.Null);
            }
        }

        /// <summary>
        /// Verifies that a projection without an ordinary root role cannot publish a resource.
        /// </summary>
        /// <param name="kind">The declared resource kind.</param>
        [TestCase(WoTDocumentKindEnum.ThingDescription)]
        [TestCase(WoTDocumentKindEnum.ThingModel)]
        public async Task UpsertRejectsMissingRootRoleWithoutPublishing(WoTDocumentKindEnum kind)
        {
            JsonObject document = PlanWithoutRootRole(kind);
            WotUpsertResourceRequest request = Request(kind);
            request.Content = ByteString.From(Encoding.UTF8.GetBytes(document.ToJsonString()));
            using var service = new WotRegistryService();
            int publications = 0;
            service.Changed += (_, _) => publications++;

            WotRegistryMutationResult result = await service.UpsertResourceAsync(request).ConfigureAwait(false);

            Assert.That(result.Outcome, Is.EqualTo(WoTOutcomeEnum.Rejected));
            Assert.That(result.Resource, Is.Null);
            Assert.That(result.Diagnostics, Is.Not.Empty);
            Assert.That(service.Current.Generation, Is.Zero);
            Assert.That(service.Current.FindGroup("plans"), Is.Null);
            Assert.That(publications, Is.Zero);
        }

        /// <summary>
        /// Verifies that unsupported metadata cannot publish a resource.
        /// </summary>
        /// <param name="kind">The declared resource kind.</param>
        [TestCase(WoTDocumentKindEnum.ThingDescription)]
        [TestCase(WoTDocumentKindEnum.ThingModel)]
        public async Task UpsertRejectsUnsupportedFormatAndMediaTypeWithoutPublishing(WoTDocumentKindEnum kind)
        {
            JsonObject document = Plan(kind);
            WotUpsertResourceRequest request = Request(kind);
            request.Format = "Unsupported/1.1";
            request.ContentType = UnsupportedContentType;
            request.Content = ByteString.From(Encoding.UTF8.GetBytes(document.ToJsonString()));
            using var service = new WotRegistryService();
            int publications = 0;
            service.Changed += (_, _) => publications++;

            WotRegistryMutationResult result = await service.UpsertResourceAsync(request).ConfigureAwait(false);

            Assert.That(result.Outcome, Is.EqualTo(WoTOutcomeEnum.Rejected));
            Assert.That(result.Resource, Is.Null);
            Assert.That(result.Diagnostics, Is.Not.Empty);
            Assert.That(service.Current.Generation, Is.Zero);
            Assert.That(service.Current.FindGroup("plans"), Is.Null);
            Assert.That(publications, Is.Zero);
        }

        /// <summary>
        /// Verifies that restoring unsupported metadata fails before runtime publication.
        /// </summary>
        [Test]
        [Category("Integration")]
        public async Task RestoredUnsupportedMetadataFailsBeforeRuntimePublication()
        {
            string root = Path.Combine(
                Path.GetTempPath(),
                "unsupported-format-restore",
                Guid.NewGuid().ToString("N")[..12]);
            Directory.CreateDirectory(root);
            try
            {
                using var storage = new PreparedWotTestStorage(root);
                WotUpsertResourceRequest plan = Request(WoTDocumentKindEnum.ThingDescription);
                using (FileWotRegistryStore store = storage.OpenStore())
                using (var initial = new WotRegistryService(store))
                {
                    await initial.InitializeAsync().ConfigureAwait(false);
                    WotRegistryMutationResult source = await initial.UpsertResourceAsync(new WotUpsertResourceRequest
                    {
                        GroupId = "plans",
                        ResourceId = "source",
                        Content = ByteString.From(TestMaterialization.Td("urn:registry:projection:source"))
                    }).ConfigureAwait(false);
                    Assert.That(source.Outcome, Is.EqualTo(WoTOutcomeEnum.Success));
                    WotRegistryMutationResult admitted =
                        await initial.UpsertResourceAsync(plan).ConfigureAwait(false);
                    Assert.That(admitted.Outcome, Is.EqualTo(WoTOutcomeEnum.Success));
                }

                string manifestPath = Path.Combine(root, "manifest.json");
                JsonObject manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
                JsonObject group = manifest["Groups"]!.AsArray().OfType<JsonObject>()
                    .Single(value => value["GroupId"]!.GetValue<string>() == "plans");
                JsonObject resource = group["Resources"]!.AsArray().OfType<JsonObject>()
                    .Single(value => value["ResourceId"]!.GetValue<string>() == "view");
                JsonObject version = resource["Versions"]![0]!.AsObject();
                version["Format"] = "Unsupported/1.1";
                version["ContentType"] = UnsupportedContentType;
                File.WriteAllText(manifestPath, manifest.ToJsonString());

                await using PreparedWotTestRuntime runtime =
                    await PreparedWotTestRuntime.StartAsync().ConfigureAwait(false);
                ArrayOf<NodeManagerRegistration> registrations = runtime.Lifecycle.Registrations;
                using FileWotRegistryStore restoredStore = storage.OpenStore();
                using var service = new WotRegistryService(restoredStore);

                await service.InitializeAsync().ConfigureAwait(false);
                Assert.That(
                    await service.ReadContentAsync(service.Current.FindResource("plans", "view")!.DefaultVersion!)
                        .ConfigureAwait(false),
                    Is.EqualTo(plan.Content));
                WoTValidationOutcomeDataType validation =
                    await service.ValidateResourceAsync("plans", "view").ConfigureAwait(false);
                Assert.That(validation.FormatOutcome, Is.EqualTo(WoTOutcomeEnum.Failed));
                var host = new FakeWotProjectionHost();
                using var viewHost = new LifecycleWotViewProjectionHost(runtime.Lifecycle);
                using var coordinator = new WotMaterializationCoordinator(
                    service,
                    runtime.Observe(host.RecordCommitted),
                    documentConverter: new FakeWotDocumentConverter(),
                    viewProjectionHost: viewHost);

                WotRefreshResult refresh = await coordinator.RefreshAsync(new WotRefreshRequest
                {
                    Options = new WoTRefreshOptionsDataType { Atomicity = WoTAtomicityEnum.PerRegistry }
                }).ConfigureAwait(false);

                Assert.That(host.Operations, Is.Empty);
                Assert.That(refresh.NewGeneration, Is.Zero);
                Assert.That(service.Current.RefreshGeneration, Is.Zero);
                Assert.That(runtime.Lifecycle.Registrations, Is.EqualTo(registrations));
                WoTResourceLoadResultDataType load = refresh.Results.Single(value => value.ResourceId == "view");
                Assert.That(load.Outcome, Is.EqualTo(WoTOutcomeEnum.Failed));
                Assert.That(load.Phase, Is.EqualTo(WoTPhaseEnum.FormatValidation));
                Assert.That(load.LoadState, Is.EqualTo(WoTLoadStateEnum.Failed));
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        }

        private static WotUpsertResourceRequest Request(WoTDocumentKindEnum kind)
        {
            return new WotUpsertResourceRequest
            {
                GroupId = "plans",
                ResourceId = "view",
                Kind = kind,
                Format = kind == WoTDocumentKindEnum.ThingModel ? "WoT-TM/1.1" : "WoT-TD/1.1",
                ContentType = kind == WoTDocumentKindEnum.ThingModel
                    ? "application/tm+json" : "application/td+json",
                Content = ByteString.From(Encoding.UTF8.GetBytes(Plan(kind).ToJsonString()))
            };
        }

        private static JsonObject Plan(WoTDocumentKindEnum kind)
        {
            return new JsonObject
            {
                ["@context"] = "https://www.w3.org/2022/wot/td/v1.1",
                ["@type"] = new JsonArray(
                    kind == WoTDocumentKindEnum.ThingModel ? "tm:ThingModel" : "Thing",
                    "wot:projection"),
                ["id"] = "urn:registry:projection:view",
                ["title"] = "Projection view",
                ["wot:scenario"] = "urn:scenario:projection",
                ["wot:projects"] = new JsonArray(new JsonObject
                {
                    ["wot:sourceName"] = "source",
                    ["href"] = "urn:registry:projection:source",
                    ["type"] = "application/td+json",
                    ["wot:selectAll"] = true
                })
            };
        }

        private static JsonObject PlanWithoutRootRole(WoTDocumentKindEnum kind)
        {
            JsonObject document = Plan(kind);
            document["@type"] = new JsonArray("wot:projection");
            return document;
        }

        private sealed class ValidationStore(
            IWotRegistryStore inner,
            IXRegistryResourceStore resourceStore) : IWotRegistryStore, IWotRegistryResourceStoreProvider
        {
            /// <summary>
            /// Gets the resource store for <c>ValidationStore</c>.
            /// </summary>
            public IXRegistryResourceStore ResourceStore { get; } = resourceStore;

            /// <summary>
            /// Loads the snapshot from the inner store.
            /// </summary>
            /// <param name="cancellationToken">The cancellation token supplied by the caller.</param>
            public ValueTask<WotRegistrySnapshot> LoadAsync(CancellationToken cancellationToken = default)
            {
                return inner.LoadAsync(cancellationToken);
            }

            /// <summary>
            /// Commits the snapshot to the inner store.
            /// </summary>
            /// <param name="snapshot">The WoT registry snapshot.</param>
            /// <param name="cancellationToken">The cancellation token supplied by the caller.</param>
            public ValueTask CommitAsync(
                WotRegistrySnapshot snapshot, CancellationToken cancellationToken = default)
            {
                return inner.CommitAsync(snapshot, cancellationToken);
            }
        }
    }
}
