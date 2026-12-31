// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Server;
using Opc.Ua.Wot;
using Opc.Ua.WotCon.Server;
using Opc.Ua.WotCon.Server.Materialization;
using Opc.Ua.WotCon.Server.Registry;

namespace Opc.Ua.WotCon.Tests.Materialization
{
    /// <summary>
    /// Exercises how the materialization coordinator wires a projection document
    /// (OPC 10101-2, WoT Connectivity Section 7.13) into the
    /// address-space pipeline: it is stored and refreshed as an ordinary
    /// resource, its <c>wot:projects</c> sources are registry dependencies, it
    /// is deferred past its sources and materialized as a View through the view
    /// host rather than as affordance Nodes, and a cyclic projection graph is
    /// rejected at dependency resolution.
    /// </summary>
    [TestFixture]
    [Category("WoT")]
    [Category("Integration")]
    public sealed class WotProjectionViewCoordinatorTests : IAsyncDisposable
    {
        /// <summary>
        /// Starts the prepared test runtime and initializes the test registry.
        /// </summary>
        [SetUp]
        public async Task SetUpAsync()
        {
            m_runtime = await PreparedWotTestRuntime.StartAsync().ConfigureAwait(false);
            bool initialized = false;
            try
            {
                m_registry = await m_runtime.CreateRegistryAsync().ConfigureAwait(false);
                m_host = new FakeWotProjectionHost();
                m_converter = new ViewSourceConverter();
                m_viewHost = new LifecycleWotViewProjectionHost(m_runtime.Lifecycle);
                m_coordinator = new WotMaterializationCoordinator(
                    m_registry, m_runtime.Observe(m_host.RecordCommitted),
                    documentConverter: m_converter,
                    viewProjectionHost: m_viewHost)
                {
                    ServerNamespaceUris = m_runtime.Namespaces
                };
                LifecycleResult publication = await m_runtime.Lifecycle.ApplyAsync(
                    [LifecycleChange.Add(new WotRegistryNodeManagerFactory(
                        new WotRegistryServerOptions { AutoRefresh = false }, m_registry, m_coordinator))])
                    .ConfigureAwait(false);
                Assert.That(publication.CleanupFailure, Is.Null);
                Assert.That(publication.Registrations[0].TryGetRegistration(out NodeManagerRegistration? registration),
                    Is.True);
                m_registryManager = (WotRegistryNodeManager)registration!.NodeManager;
                initialized = true;
            }
            finally
            {
                if (!initialized)
                {
                    await DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Disposes the materialization coordinator and the prepared test runtime.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            try
            {
                m_coordinator?.Dispose();
            }
            finally
            {
                m_coordinator = null!;
                try
                {
                    m_viewHost?.Dispose();
                }
                finally
                {
                    m_viewHost = null!;
                    try
                    {
                        if (m_runtime is not null)
                        {
                            await m_runtime.DisposeAsync().ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        m_runtime = null!;
                    }
                }
            }
        }

        /// <summary>
        /// Verifies that projection document materializes a view and creates no affordance source.
        /// </summary>
        [Test]
        public async Task ProjectionDocumentMaterializesAViewAndCreatesNoAffordanceSource()
        {
            await RegisterTd("src-1", TestMaterialization.Td("urn:src-1")).ConfigureAwait(false);
            await RegisterTd("view-1",
                Projection("urn:view:1", "http://example.com/scenario/One", "urn:src-1")).ConfigureAwait(false);

            WotRefreshResult result = await RefreshAsync().ConfigureAwait(false);

            Assert.That(m_host.AddCount, Is.EqualTo(1),
                "The projection and its source share one runtime closure.");
            HostOperation add = m_host.Operations.Single(o => o.Op == "add");
            Assert.That(add.SourceNames, Has.Count.EqualTo(1),
                "The projection document must not be projected as an affordance source; " +
                "only its one real source is materialized as Nodes.");

            Assert.That(m_coordinator.CommittedPublication.Views.Count, Is.EqualTo(1),
                "The projection document must be materialized as a View.");
            WotViewProjectionHandle view = m_coordinator.CommittedPublication.Views[0];
            WoTResourceLoadResultDataType projection =
                result.Results.Single(r => r.ResourceId == "view-1");
            Assert.That(projection.LoadState, Is.EqualTo(WoTLoadStateEnum.Active));
            Assert.That(projection.RootNodeId, Is.EqualTo(view.ViewNodeId),
                "RootNodeId must be the View Node's NodeId.");
        }

        /// <summary>
        /// Verifies that projection view root node ID is distinct from the resource node.
        /// </summary>
        [Test]
        public async Task ProjectionViewRootNodeIdIsDistinctFromTheResourceNode()
        {
            await RegisterTd("src-2", TestMaterialization.Td("urn:src-2")).ConfigureAwait(false);
            await RegisterTd("view-2",
                Projection("urn:view:2", "http://example.com/scenario/Two", "urn:src-2")).ConfigureAwait(false);

            await RefreshAsync().ConfigureAwait(false);

            WotCanonicalViewPublication view = ViewFor("view-2");
            Assert.That(view.ResourceNodeId.IsNull, Is.False);
            Assert.That(view.ViewNodeId.IsNull, Is.False);
            Assert.That(view.ViewNodeId, Is.Not.EqualTo(view.ResourceNodeId));
            var viewId = ExpandedNodeId.ToNodeId(view.ViewNodeId, m_runtime.Namespaces);
            var resourceId = ExpandedNodeId.ToNodeId(view.ResourceNodeId, m_runtime.Namespaces);
            Assert.That(viewId.IdentifierAsString,
                Does.EndWith("/View"));
            Assert.That(viewId.IdentifierAsString,
                Does.StartWith(resourceId.IdentifierAsString));
        }

        /// <summary>
        /// Replacing a source closure retains one committed canonical View
        /// for its Resource instead of retiring the replacement with the old owner.
        /// </summary>
        [Test]
        public async Task RefreshingAProjectionLeavesExactlyOneAppliedView()
        {
            await RegisterTd("src-r", TestMaterialization.Td("urn:src-r")).ConfigureAwait(false);
            await RegisterTd("view-r",
                Projection("urn:view:r", "http://example.com/scenario/R", "urn:src-r")).ConfigureAwait(false);

            await RefreshAsync().ConfigureAwait(false);
            Assert.That(m_coordinator.CommittedPublication.Views.Count, Is.EqualTo(1),
                "The first refresh must apply the View.");
            WotViewProjectionHandle initial = m_coordinator.CommittedPublication.Views[0];

            await RegisterTd("src-r", TestMaterialization.Td("urn:src-r", "Changed")).ConfigureAwait(false);
            await RefreshAsync().ConfigureAwait(false);

            Assert.That(m_coordinator.CommittedPublication.Views.Count, Is.EqualTo(1),
                "Re-materializing must leave the replacement View applied, not remove it.");
            WotViewProjectionHandle replacement = m_coordinator.CommittedPublication.Views[0];
            Assert.That(replacement.ResourceXid, Is.EqualTo(initial.ResourceXid));
            Assert.That(replacement.ViewNodeId, Is.EqualTo(initial.ViewNodeId));
            Assert.That(ViewFor("view-r").Active, Is.True);
        }

        /// <summary>
        /// Verifies that projection materialized node count covers only the view.
        /// </summary>
        [Test]
        public async Task ProjectionMaterializedNodeCountCoversOnlyTheView()
        {
            await RegisterTd("src-3", TestMaterialization.Td("urn:src-3")).ConfigureAwait(false);
            await RegisterTd("view-3",
                Projection("urn:view:3", "http://example.com/scenario/Three", "urn:src-3")).ConfigureAwait(false);

            WotRefreshResult result = await RefreshAsync().ConfigureAwait(false);

            WoTResourceLoadResultDataType projection =
                result.Results.Single(r => r.ResourceId == "view-3");
            // A projection with no organizing links materializes exactly one Node:
            // the View. The organized source Nodes are never counted.
            Assert.That(projection.MaterializedNodeCount, Is.EqualTo(1u));
        }

        /// <summary>
        /// Verifies that out of address space selection is omitted and reported but stays active.
        /// </summary>
        [Test]
        public async Task OutOfAddressSpaceSelectionIsOmittedAndReportedButStaysActive()
        {
            await RegisterTd("src-4", TestMaterialization.Td("urn:src-4")).ConfigureAwait(false);
            await RegisterTd("view-4",
                Projection("urn:view:4", "http://example.com/scenario/Four", "urn:src-4")).ConfigureAwait(false);

            WotRefreshResult result = await RefreshAsync().ConfigureAwait(false);

            // The fake source Nodes carry no portable uav:id and a non-string
            // root, so the selected affordance cannot be located in this address
            // space and is omitted; the load nonetheless reaches Active.
            WotCanonicalViewPublication view = ViewFor("view-4");
            int omittedCount = view.Omissions.Count;
            Assert.That(omittedCount, Is.EqualTo(1),
                "The unlocatable selection must be recorded as an omission.");
            Assert.That(view.Membership.Count, Is.Zero);
            WoTResourceLoadResultDataType projection =
                result.Results.Single(r => r.ResourceId == "view-4");
            Assert.That(projection.Outcome, Is.EqualTo(WoTOutcomeEnum.Warning),
                "A View that selected a member but organized none must not report plain Success.");
            Assert.That(projection.LoadState, Is.EqualTo(WoTLoadStateEnum.Active),
                "Omission is not a failure; the resource still reaches Active.");
            Assert.That(projection.Message.Text, Does.Contain("Affordance 'value'"));
            Assert.That(projection.Message.Text, Does.Contain("urn:src-4"));
            Assert.That(projection.Message.Text, Does.Contain("omitted"),
                "The omission must be reported in the load-result Message.");
        }

        /// <summary>
        /// Verifies that projection view with some selections omitted reports warning.
        /// </summary>
        [Test]
        public async Task ProjectionViewWithSomeSelectionsOmittedReportsWarning()
        {
            await RegisterMappedTd("src-partial-a", "urn:src-partial-a", "PartialSourceA", "valueA")
                .ConfigureAwait(false);
            await RegisterTd("src-partial-b", Td("urn:src-partial-b", "valueB")).ConfigureAwait(false);
            await RegisterTd("view-partial",
                Projection(
                    "urn:view:partial",
                    "http://example.com/scenario/Partial",
                    "urn:src-partial-a",
                    "urn:src-partial-b")).ConfigureAwait(false);

            WotRefreshResult result = await RefreshAsync().ConfigureAwait(false);

            WotCanonicalViewPublication view = ViewFor("view-partial");
            Assert.That(view.Membership.Count, Is.EqualTo(1));
            Assert.That(view.Membership[0], Is.EqualTo(new ExpandedNodeId(
                "PartialSourceA/valueA", $"urn:wot:{WotRegistryGroups.ThingDescriptions}/src-partial-a")));
            Assert.That(view.Omissions.Count, Is.EqualTo(1));
            WoTResourceLoadResultDataType projection =
                result.Results.Single(r => r.ResourceId == "view-partial");
            Assert.That(projection.Outcome, Is.EqualTo(WoTOutcomeEnum.Warning));
            Assert.That(projection.LoadState, Is.EqualTo(WoTLoadStateEnum.Active));
            Assert.That(projection.Message.Text, Does.Contain("Affordance 'valueB'"));
            Assert.That(projection.Message.Text, Does.Contain("omitted"));
            Assert.That(projection.Message.Text, Does.Contain("urn:src-partial-b"));
        }

        /// <summary>
        /// Verifies that projection view with all selections materialized reports success.
        /// </summary>
        [Test]
        public async Task ProjectionViewWithAllSelectionsMaterializedReportsSuccess()
        {
            await RegisterMappedTd("src-clean", "urn:src-clean", "CleanSource", "value").ConfigureAwait(false);
            await RegisterTd("view-clean",
                Projection(
                    "urn:view:clean",
                    "http://example.com/scenario/Clean",
                    "urn:src-clean")).ConfigureAwait(false);

            WotRefreshResult result = await RefreshAsync().ConfigureAwait(false);

            WotCanonicalViewPublication view = ViewFor("view-clean");
            Assert.That(view.Membership.Count, Is.EqualTo(1));
            Assert.That(view.Membership[0], Is.EqualTo(new ExpandedNodeId(
                "CleanSource/value", $"urn:wot:{WotRegistryGroups.ThingDescriptions}/src-clean")));
            Assert.That(view.Omissions.Count, Is.Zero);
            WoTResourceLoadResultDataType projection =
                result.Results.Single(r => r.ResourceId == "view-clean");
            Assert.That(projection.Outcome, Is.EqualTo(WoTOutcomeEnum.Success), projection.Message.Text);
            Assert.That(projection.LoadState, Is.EqualTo(WoTLoadStateEnum.Active), projection.Message.Text);
            Assert.That(projection.Message.Text, Does.Contain("organizing 1 Node(s)"));
            Assert.That(projection.Message.Text, Does.Not.Contain("omitted"));
        }

        /// <summary>
        /// Verifies that generated identities require converter evidence when the root-derived fallback is absent.
        /// </summary>
        /// <param name="converterEvidence">Whether conversion supplies the actual generated affordance identity.</param>
        [TestCase(false)]
        [TestCase(true)]
        public async Task GeneratedSourceIdentityRequiresCapturedConverterEvidence(bool converterEvidence)
        {
            await RegisterMappedTd(
                "src-fallback", "urn:src-fallback", "FallbackSource", "value", explicitAffordanceId: false)
                .ConfigureAwait(false);
            if (!converterEvidence)
            {
                m_converter.OmitAffordanceIdentities("src-fallback");
            }
            await RegisterTd("view-fallback",
                Projection("urn:view:fallback", "urn:scenario:fallback", "urn:src-fallback")).ConfigureAwait(false);

            WotRefreshResult result = await RefreshAsync().ConfigureAwait(false);

            WotCanonicalViewPublication view = ViewFor("view-fallback");
            WoTResourceLoadResultDataType row = result.Results.Single(value => value.ResourceId == "view-fallback");
            Assert.That(view.Active, Is.True);
            Assert.That(view.Membership.Count, Is.EqualTo(converterEvidence ? 1 : 0));
            Assert.That(view.Omissions.Count, Is.EqualTo(converterEvidence ? 0 : 1));
            Assert.That(row.Outcome, Is.EqualTo(
                converterEvidence ? WoTOutcomeEnum.Success : WoTOutcomeEnum.Warning));
            if (converterEvidence)
            {
                Assert.That(view.Membership[0], Is.EqualTo(ExpandedNodeId.Parse(
                    WotPortableIdentity.GenerateNodeId(
                        $"urn:wot:{WotRegistryGroups.ThingDescriptions}/src-fallback",
                        [
                            new WotBrowsePathElement(
                                $"urn:wot:{WotRegistryGroups.ThingDescriptions}/src-fallback", "FallbackSource"),
                            new WotBrowsePathElement(
                                $"urn:wot:{WotRegistryGroups.ThingDescriptions}/src-fallback", "value")
                        ]))));
            }
            Assert.That(row.LoadState, Is.EqualTo(WoTLoadStateEnum.Active));
            Assert.That(row.RootNodeId, Is.EqualTo(m_coordinator.CommittedPublication.Views[0].ViewNodeId));
            Assert.That(m_registry.Current.FindResource(
                WotRegistryGroups.ThingDescriptions, "src-fallback")!.LoadState, Is.EqualTo(WoTLoadStateEnum.Active));
        }

        /// <summary>
        /// Verifies that cyclic projection graph is rejected at dependency resolution.
        /// </summary>
        [Test]
        public async Task CyclicProjectionGraphIsRejectedAtDependencyResolution()
        {
            await RegisterTd("cyc-a",
                Projection("urn:view:cyc-a", "http://example.com/scenario/A", "urn:view:cyc-b")).ConfigureAwait(false);
            await RegisterTd("cyc-b",
                Projection("urn:view:cyc-b", "http://example.com/scenario/B", "urn:view:cyc-a")).ConfigureAwait(false);

            WotRefreshResult result = await RefreshAsync().ConfigureAwait(false);

            Assert.That(m_coordinator.CommittedPublication.Views.Count, Is.Zero,
                "A cyclic projection graph must not materialize any View.");
            Assert.That(m_host.AddCount, Is.Zero);
            WoTResourceLoadResultDataType[] cyclic = [.. result.Results.Where(r => r.ResourceId is "cyc-a" or "cyc-b")];
            Assert.That(cyclic, Has.Length.EqualTo(2));
            Assert.That(
                cyclic.All(r => r.Outcome == WoTOutcomeEnum.Failed &&
                    r.Phase == WoTPhaseEnum.DependencyResolution),
                Is.True,
                "A cyclic projection graph is rejected at Phase = DependencyResolution.");
        }

        /// <summary>
        /// Verifies that projection view is removed when the projection resource is deleted.
        /// </summary>
        [Test]
        public async Task ProjectionViewIsRemovedWhenTheProjectionResourceIsDeleted()
        {
            await RegisterTd("src-5", TestMaterialization.Td("urn:src-5")).ConfigureAwait(false);
            await RegisterTd("view-5",
                Projection("urn:view:5", "http://example.com/scenario/Five", "urn:src-5")).ConfigureAwait(false);
            await RefreshAsync().ConfigureAwait(false);
            Assert.That(m_coordinator.CommittedPublication.Views.Count, Is.EqualTo(1));

            await m_coordinator.DeleteAsync(new WotDeleteRequest
            {
                GroupId = WotRegistryGroups.ThingDescriptions,
                ResourceId = "view-5",
                Policy = WoTDeletePolicyEnum.Reject
            }).ConfigureAwait(false);

            Assert.That(m_coordinator.CommittedPublication.Views.Count, Is.Zero,
                "Deleting the Resource must remove the materialized View.");
            Assert.That(m_registry.Current.FindResource(WotRegistryGroups.ThingDescriptions, "view-5"), Is.Null);
            Assert.That(m_registry.Current.FindResource(WotRegistryGroups.ThingDescriptions, "src-5")!.LoadState,
                Is.EqualTo(WoTLoadStateEnum.Active));
        }

        /// <summary>
        /// Verifies that retired nested projection is not reactivated as a dependency.
        /// </summary>
        [Test]
        public async Task RetiredNestedProjectionIsNotReactivatedAsADependency()
        {
            await RegisterTd("src-retire", TestMaterialization.Td("urn:src-retire")).ConfigureAwait(false);
            await RegisterTd(
                "view-inner",
                Projection(
                    "urn:view:inner-retire",
                    "http://example.com/scenario/InnerRetire",
                    "urn:src-retire")).ConfigureAwait(false);
            await RegisterTd(
                "view-outer",
                Projection(
                    "urn:view:outer-retire",
                    "http://example.com/scenario/OuterRetire",
                    "urn:view:inner-retire")).ConfigureAwait(false);
            await RefreshAsync().ConfigureAwait(false);
            Assert.That(m_coordinator.CommittedPublication.Views.Count, Is.EqualTo(2));

            WotDeleteOutcome outcome = await m_coordinator.DeleteAsync(new WotDeleteRequest
            {
                GroupId = WotRegistryGroups.ThingDescriptions,
                ResourceId = "view-inner",
                Policy = WoTDeletePolicyEnum.Retire
            }).ConfigureAwait(false);

            WotResource inner = m_registry.Current.FindResource(
                WotRegistryGroups.ThingDescriptions,
                "view-inner")!;
            WotResource outer = m_registry.Current.FindResource(
                WotRegistryGroups.ThingDescriptions,
                "view-outer")!;
            WoTResourceLoadResultDataType retired =
                outcome.Results.Single(result => result.ResourceId == "view-inner");
            Assert.Multiple(() =>
            {
                Assert.That(outcome.Delete.Retired, Is.True);
                Assert.That(outcome.Summary.Retired, Is.EqualTo(1));
                Assert.That(inner.Enabled, Is.False);
                Assert.That(inner.LoadState, Is.EqualTo(WoTLoadStateEnum.Retired));
                Assert.That(inner.ActiveVersionId, Is.Null);
                Assert.That(inner.RootNodeId.IsNull, Is.True);
                Assert.That(inner.MaterializedNodeCount, Is.Zero);
                Assert.That(outer.LoadState, Is.EqualTo(WoTLoadStateEnum.Active));
                Assert.That(m_coordinator.CommittedPublication.Views.Count, Is.EqualTo(1));
                Assert.That(
                    m_coordinator.CommittedPublication.Views[0].ResourceXid,
                    Does.EndWith("/view-outer"));
                Assert.That(retired.LoadState, Is.EqualTo(WoTLoadStateEnum.Retired));
                Assert.That(retired.Generation, Is.EqualTo(outcome.Generation));
                Assert.That(retired.RootNodeId.IsNull, Is.True);
                Assert.That(retired.MaterializedNodeCount, Is.Zero);
                Assert.That(ViewFor("view-inner").Active, Is.False);
            });

            WotRefreshResult repeated = await RefreshAsync().ConfigureAwait(false);
            Assert.That(repeated.NewGeneration, Is.EqualTo(outcome.Generation));
            Assert.That(repeated.Summary.Outcome, Is.EqualTo(WoTOutcomeEnum.Unchanged));
            Assert.That(m_registry.Current.FindResourceByXid(inner.Xid)!.LoadState,
                Is.EqualTo(WoTLoadStateEnum.Retired));
            Assert.That(m_coordinator.CommittedPublication.Views.Count, Is.EqualTo(1));
        }

        private async Task<WotRegistryMutationResult> RegisterTd(string resourceId, byte[] content)
        {
            WotRegistryMutationResult result = await m_registry.UpsertResourceAsync(new WotUpsertResourceRequest
            {
                GroupId = WotRegistryGroups.ThingDescriptions,
                ResourceId = resourceId,
                Kind = WoTDocumentKindEnum.ThingDescription,
                Format = "WoT-TD/1.1",
                ContentType = "application/td+json",
                Content = ByteString.From(content)
            }).ConfigureAwait(false);
            Assert.That(result.Outcome, Is.EqualTo(WoTOutcomeEnum.Success), result.Message);
            await m_registryManager.DispatchProjectionAsync(_ => default, CancellationToken.None).ConfigureAwait(false);
            return result;
        }

        private async Task RegisterMappedTd(
            string resourceId, string id, string rootIdentifier, string propertyName, bool explicitAffordanceId = true)
        {
            string modelUri = $"urn:wot:{WotRegistryGroups.ThingDescriptions}/{resourceId}";
            string affordanceId = explicitAffordanceId
                ? $"\"uav:id\":\"nsu={modelUri};s={rootIdentifier}/{propertyName}\","
                : string.Empty;
            m_converter.UseMappedSource(resourceId);
            await RegisterTd(resourceId, Encoding.UTF8.GetBytes($$"""
                {
                  "@context":["https://www.w3.org/2022/wot/td/v1.1",
                    {"uav":"http://opcfoundation.org/UA/WoT-Binding/"}],
                  "@type":"uav:object","id":"{{id}}","title":"{{rootIdentifier}}",
                  "uav:id":"nsu={{modelUri}};s={{rootIdentifier}}",
                  "properties":{
                    "{{propertyName}}":{
                      {{affordanceId}}
                      "type":"number","forms":[{"href":"https://example.test/reading"}]
                    }
                  }
                }
                """)).ConfigureAwait(false);
        }

        private ValueTask<WotRefreshResult> RefreshAsync()
        {
            return m_coordinator.RefreshAsync(new WotRefreshRequest
            {
                Options = new WoTRefreshOptionsDataType { Atomicity = WoTAtomicityEnum.PerRegistry }
            });
        }

        private WotCanonicalViewPublication ViewFor(string resourceId)
        {
            WotResource resource = m_registry.Current.FindResource(
                WotRegistryGroups.ThingDescriptions, resourceId)!;
            return WotCanonicalViewState.Parse(m_registry.Current.CanonicalViewGraphState)
                .Views.ToList().Single(view => view.ResourceXid == resource.Xid);
        }

        private static byte[] Projection(string id, string scenario, params string[] projectHrefs)
        {
            var builder = new StringBuilder();
            builder.Append("{\"@context\":[\"https://www.w3.org/2022/wot/td/v1.1\",")
                .Append("{\"uav\":\"http://opcfoundation.org/UA/WoT-Binding/\",")
                .Append("\"tm\":\"https://www.w3.org/2019/wot/tm#\"}],")
                .Append("\"@type\":[\"Thing\",\"wot:projection\"],")
                .Append("\"id\":\"").Append(id).Append("\",")
                .Append("\"title\":\"").Append(id).Append("\",")
                .Append("\"wot:scenario\":\"").Append(scenario).Append("\",")
                .Append("\"securityDefinitions\":{\"nosec_sc\":{\"scheme\":\"nosec\"}},")
                .Append("\"security\":\"nosec_sc\",")
                .Append("\"wot:projects\":[");
            for (int i = 0; i < projectHrefs.Length; i++)
            {
                if (i > 0)
                {
                    builder.Append(',');
                }
                builder.Append("{\"wot:sourceName\":\"s").Append(i).Append("\",")
                    .Append("\"href\":\"").Append(projectHrefs[i]).Append("\",")
                    .Append("\"type\":\"application/td+json\",")
                    .Append("\"wot:routing\":\"source\",")
                    .Append("\"wot:selectAll\":true}");
            }
            builder.Append("]}");
            return Encoding.UTF8.GetBytes(builder.ToString());
        }

        private static byte[] Td(string id, string propertyName)
        {
            var builder = new StringBuilder();
            builder.Append("{\"@context\":\"https://www.w3.org/2022/wot/td/v1.1\",")
                .Append("\"@type\":\"uav:object\",")
                .Append("\"id\":\"").Append(id).Append("\",")
                .Append("\"title\":\"").Append(id).Append("\",")
                .Append("\"properties\":{\"").Append(propertyName)
                .Append("\":{\"type\":\"number\",\"forms\":[{\"href\":\"x\"}]}}}");
            return Encoding.UTF8.GetBytes(builder.ToString());
        }

        private sealed class ViewSourceConverter : IWotDocumentConverter
        {
            /// <summary>
            /// Marks a resource whose conversion is forwarded to the real converter instead of the unmapped one.
            /// </summary>
            /// <param name="resourceId">The resource ID.</param>
            public void UseMappedSource(string resourceId)
            {
                m_mapped.Add(resourceId);
            }

            /// <summary>
            /// Simulates a converter that cannot supply authoritative generated affordance identities.
            /// </summary>
            /// <param name="resourceId">The resource ID.</param>
            public void OmitAffordanceIdentities(string resourceId)
            {
                m_withoutIdentities.Add(resourceId);
            }

            /// <summary>
            /// Converts a resource with the real converter when its source is mapped, otherwise with the unmapped
            /// converter.
            /// </summary>
            /// <param name="resource">The WoT resource.</param>
            /// <param name="content">The byte string.</param>
            /// <param name="snapshot">The WoT registry snapshot.</param>
            /// <param name="contents">The related resource contents keyed by resource identifier.</param>
            /// <param name="cancellationToken">The cancellation token supplied by the caller.</param>
            public async ValueTask<WotConversionOutput> ConvertAsync(
                WotResource resource,
                ByteString content,
                WotRegistrySnapshot snapshot,
                IReadOnlyDictionary<string, ByteString> contents,
                CancellationToken cancellationToken)
            {
                WotConversionOutput converted = await (m_mapped.Contains(resource.ResourceId) ? m_real : m_unmapped)
                    .ConvertAsync(resource, content, snapshot, contents, cancellationToken).ConfigureAwait(false);
                return m_withoutIdentities.Contains(resource.ResourceId)
                    ? converted.WithProjectedAffordances([]) : converted;
            }

            private readonly HashSet<string> m_mapped = new(StringComparer.Ordinal);
            private readonly HashSet<string> m_withoutIdentities = new(StringComparer.Ordinal);
            private readonly IWotDocumentConverter m_real = new WotNodeSetDocumentConverter();
            private readonly IWotDocumentConverter m_unmapped = new FakeWotDocumentConverter();
        }

        private PreparedWotTestRuntime m_runtime = null!;
        // CA2213: not owned here - the prepared test runtime creates this registry and disposes it.
#pragma warning disable CA2213
        private WotRegistryService m_registry = null!;
#pragma warning restore CA2213
        // CA2213: not owned here - the server owns its registered node managers and disposes them.
#pragma warning disable CA2213
        private WotRegistryNodeManager m_registryManager = null!;
#pragma warning restore CA2213
        private FakeWotProjectionHost m_host = null!;
        private ViewSourceConverter m_converter = null!;
        private LifecycleWotViewProjectionHost m_viewHost = null!;
        private WotMaterializationCoordinator m_coordinator = null!;
    }

    /// <summary>
    /// Exercises the coordinator without starting the server used by the lifecycle fixture.
    /// Only the storage decision and the native publication boundary are in-memory substitutes.
    /// </summary>
    [TestFixture]
    [Category("WoT")]
    public sealed class WotProjectionMixedDependencyTests
    {
        /// <summary>
        /// A single organizer selection pulls in the child and publishes its occurrence.
        /// </summary>
        [Test]
        public async Task OrganizerPublishesIndependentChildAsync()
        {
            using var registry = new WotRegistryService(new PreparedMemoryStore());
            await registry.InitializeAsync().ConfigureAwait(false);
            var observer = new FakeWotProjectionHost();
            using WotMaterializationCoordinator coordinator = CreateCoordinator(registry, observer);
            await RegisterAsync(registry, "meter", kMeter).ConfigureAwait(false);
            await RegisterAsync(registry, "selector", Selection("urn:meter")).ConfigureAwait(false);
            await RegisterAsync(registry, "organizer", kOrganizer).ConfigureAwait(false);

            await AssertPublishedAsync(coordinator, registry, observer).ConfigureAwait(false);
        }

        /// <summary>
        /// Document resolution imports only the selected local property. Registry activation must still
        /// reject the reverse organizing edge before publishing any part of the View graph.
        /// </summary>
        [Test]
        [Category("CTT-WOTC-PROJECTION-ORDERING-001")]
        [Category("CTT-WOTP-GROUP-001")]
        public async Task SelectingLocalPropertyOfOrganizerResolvesButCannotActivateAsync()
        {
            const string selector = """
                {
                  "@context":["https://www.w3.org/2022/wot/td/v1.1",{
                    "tm":"https://www.w3.org/2019/wot/tm#","uav":"http://opcfoundation.org/UA/WoT-Binding/"}],
                  "@type":["Thing","wot:projection"],"id":"urn:selector","title":"Instrument",
                  "security":"open","securityDefinitions":{"open":{"scheme":"nosec"}},
                  "wot:scenario":"urn:plant:instrument",
                  "wot:projects":[{"wot:sourceName":"input","href":"urn:organizer","type":"application/td+json"}],
                  "properties":{"AReading":{"wot:ref":"urn:organizer#/properties/Reading"}}
                }
                """;
            const string organizer = """
                {
                  "@context":["https://www.w3.org/2022/wot/td/v1.1",{
                    "ua":"http://opcfoundation.org/UA/","uav":"http://opcfoundation.org/UA/WoT-Binding/"}],
                  "@type":["Thing","wot:projection"],"id":"urn:organizer","title":"Plant",
                  "security":"open","securityDefinitions":{"open":{"scheme":"nosec"}},
                  "wot:scenario":"urn:plant:overview",
                  "wot:projects":[{"wot:sourceName":"meter","href":"urn:meter","type":"application/td+json",
                    "wot:selectAll":true}],
                  "properties":{"Reading":{"type":"integer","forms":[{"href":"https://plant.test/local"}]}},
                  "links":[{"rel":"ua:Organizes","href":"urn:selector","type":"application/td+json",
                    "uav:refName":"instrument"}]
                }
                """;
            using var registry = new WotRegistryService(new PreparedMemoryStore());
            await registry.InitializeAsync().ConfigureAwait(false);
            var observer = new FakeWotProjectionHost();
            using WotMaterializationCoordinator coordinator = CreateCoordinator(registry, observer);
            await RegisterAsync(registry, "meter", kMeter).ConfigureAwait(false);
            WotResource a = await RegisterAsync(registry, "selector", selector).ConfigureAwait(false);
            WotResource b = await RegisterAsync(registry, "organizer", organizer).ConfigureAwait(false);
            WotRefreshRequest request = Select("selector");
            using (WotRefreshCapture capture = await coordinator.CaptureAsync(request).ConfigureAwait(false))
            {
                var resolver = new WotProjectionResolver(
                    new SnapshotThingResolver(capture.Inputs.Registry, capture.Inputs.Contents));
                using WotDocument first = await ResolveAsync(a).ConfigureAwait(false);
                using WotDocument second = await ResolveAsync(b).ConfigureAwait(false);
                Assert.That(first.Properties.Keys.Single(), Is.EqualTo("AReading"));
                Assert.That(first.Properties["AReading"].GetProperty("type").GetString(), Is.EqualTo("integer"));
                Assert.That(first.Properties["AReading"].GetProperty("wot:resolvedFrom").GetString(),
                    Is.EqualTo("urn:organizer#/properties/Reading"));
                Assert.That(second.Properties.Keys, Has.Exactly(2).Items);
                Assert.That(second.Properties["Reading"].GetProperty("type").GetString(), Is.EqualTo("integer"));
                Assert.That(second.Properties["reading"].GetProperty("type").GetString(), Is.EqualTo("number"));

                async Task<WotDocument> ResolveAsync(WotResource resource)
                {
                    ByteString bytes = capture.Inputs.GetContent(resource, resource.DefaultVersion!);
                    using var plan = WotDocument.Parse(bytes.Span.ToArray());
                    WotConversionResult<WotDocument> result = await resolver.ResolveAsync(plan).ConfigureAwait(false);
                    Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
                    return result.Value!;
                }
            }

            ByteString graph = registry.Current.CanonicalViewGraphState;
            WotRefreshResult refresh = await coordinator.RefreshAsync(request).ConfigureAwait(false);
            WoTResourceLoadResultDataType row = refresh.Results.Single(r => r.Xid == a.Xid);
            Assert.That(row.Outcome, Is.EqualTo(WoTOutcomeEnum.Failed));
            Assert.That(row.Phase, Is.EqualTo(WoTPhaseEnum.DependencyResolution));
            Assert.That(row.Message.Text, Does.Contain("cycle").IgnoreCase);
            Assert.That(coordinator.CommittedPublication.Views.Count, Is.Zero);
            Assert.That(registry.Current.CanonicalViewGraphState, Is.EqualTo(graph));
            Assert.That(observer.Operations, Is.Empty);
        }

        /// <summary>
        /// Each plan resolves on its own. From either endpoint the same pair must be captured as a
        /// strongly connected component and both exact Versions must report the same dependency attempt.
        /// </summary>
        [TestCase("organizer")]
        [TestCase("selector")]
        [Category("CTT-WOTC-PROJECTION-ORDERING-001")]
        public async Task RefreshTracksMixedSelectionBackEdgeAndItsRemovalAsync(string target)
        {
            using var registry = new WotRegistryService(new PreparedMemoryStore());
            await registry.InitializeAsync().ConfigureAwait(false);
            var observer = new FakeWotProjectionHost();
            using WotMaterializationCoordinator coordinator = CreateCoordinator(registry, observer);
            WotResource meter = await RegisterAsync(registry, "meter", kMeter).ConfigureAwait(false);
            WotResource selector = await RegisterAsync(registry, "selector", Selection("urn:organizer"))
                .ConfigureAwait(false);
            WotResource organizer = await RegisterAsync(registry, "organizer", kOrganizer).ConfigureAwait(false);
            WotRefreshRequest request = Select(target);
            request.RequestId = "mixed-" + target;
            (string, string, string)[] edges =
            [
                (organizer.Xid, "ua:Organizes", selector.Xid),
                (selector.Xid, "wot:projects", organizer.Xid),
                (organizer.Xid, "wot:projects", meter.Xid)
            ];
            using (WotRefreshCapture capture = await coordinator.CaptureAsync(request).ConfigureAwait(false))
            {
                Assert.That(capture.Inputs.Selection.ToList().Single().Resource.ResourceId, Is.EqualTo(target));
                WotDependencyClosure closure = capture.Inputs.Closures.ToList().Single();
                Assert.That(closure.AcquisitionFailures, Is.Empty);
                Assert.That(closure.HasMissingDependency, Is.False);
                Assert.That(closure.Dependencies.All(edge => edge.Resolved), Is.True);
                Assert.That(closure.Dependencies.Select(edge => (edge.SourceXid, edge.RefType, edge.TargetXid)),
                    Is.EquivalentTo(edges));
                WotDependencyComponent pair = closure.StronglyConnectedComponents.ToList()
                    .Single(component => component.Members.Count == 2);
                Assert.That(pair.Members.ToList().Select(member => member.Xid),
                    Is.EquivalentTo(new[] { organizer.Xid, selector.Xid }));
                var resolver = new WotProjectionResolver(
                    new SnapshotThingResolver(capture.Inputs.Registry, capture.Inputs.Contents));
                foreach (WotResource resource in new[] { organizer, selector })
                {
                    Assert.That(resource.ActiveVersionId, Is.Null);
                    ByteString bytes = capture.Inputs.GetContent(resource, resource.DefaultVersion!);
                    using var document = WotDocument.Parse(bytes.Span.ToArray());
                    Assert.That(WotProjection.IsProjection(document), Is.True);
                    WotConversionResult<WotDocument> result = await resolver.ResolveAsync(document)
                        .ConfigureAwait(false);
                    using WotDocument? resolved = result.Value;
                    Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
                    Assert.That(resolved!.Properties.Keys.Single(), Is.EqualTo("reading"));
                    Assert.That(resolved.Properties["reading"].GetProperty("wot:resolvedFrom").GetString(),
                        Is.EqualTo("urn:meter#/properties/reading"));
                }
            }

            uint generation = registry.Current.RefreshGeneration;
            ByteString graph = registry.Current.CanonicalViewGraphState;
            WotRefreshResult refresh = await coordinator.RefreshAsync(request).ConfigureAwait(false);
            WotRegistrySnapshot snapshot = coordinator.CommittedPublication.RegistrySnapshot;
            Assert.That(snapshot, Is.SameAs(registry.Current));
            Assert.That(refresh.NewGeneration, Is.EqualTo(generation));
            Assert.That(snapshot.CanonicalViewGraphState, Is.EqualTo(graph));
            Assert.That(coordinator.CommittedPublication.Views.Count, Is.Zero);
            Assert.That(observer.Operations, Is.Empty);
            foreach (WotResource resource in new[] { organizer, selector })
            {
                WoTResourceLoadResultDataType row = refresh.Results.Single(r => r.Xid == resource.Xid);
                Assert.That(row.Outcome, Is.EqualTo(WoTOutcomeEnum.Failed));
                Assert.That(row.Phase, Is.EqualTo(WoTPhaseEnum.DependencyResolution));
                Assert.That(row.Message.Text, Does.Contain("cycle").IgnoreCase);
                Assert.That(row.RootNodeId.IsNull, Is.True);
                Assert.That(snapshot.FindResourceByXid(resource.Xid)!.ActiveVersionId, Is.Null);
                Assert.That(row.GroupId, Is.EqualTo(resource.GroupId));
                Assert.That(row.ResourceId, Is.EqualTo(resource.ResourceId));
                Assert.That(row.VersionId, Is.EqualTo("v1"));
                Assert.That(row.ContentDigest, Is.EqualTo(resource.DefaultVersion!.Digest));
                WotDependencySnapshot attempt = snapshot.FindResourceByXid(resource.Xid)!
                    .DefaultVersion!.LastDependencyAttempt!;
                Assert.That(attempt.RequestId, Is.EqualTo(request.RequestId));
                Assert.That(attempt.SourceVersionId, Is.EqualTo("v1"));
                Assert.That(attempt.Edges.ToList().Select(edge => (edge.SourceXid, edge.RefType, edge.TargetXid)),
                    Is.EquivalentTo(edges));
                Assert.That(attempt.Targets, Has.Count.EqualTo(3));
                foreach (WotDependencyTargetPin pin in attempt.Targets)
                {
                    WotDependency edge = attempt.Edges[(int)pin.EdgeIndex];
                    WotResource destination = snapshot.FindResourceByXid(edge.TargetXid!)!;
                    Assert.That(pin.VersionXid, Is.EqualTo(destination.Xid + "/versions/v1"));
                    Assert.That(pin.ContentDigest, Is.EqualTo(destination.DefaultVersion!.Digest));
                }
            }

            // Only the child's source changes. Keep the organizing relation and the requested parent version.
            await RegisterAsync(registry, "selector", Selection("urn:meter"), "v2").ConfigureAwait(false);
            await AssertPublishedAsync(coordinator, registry, observer).ConfigureAwait(false);
            WotResource corrected = registry.Current.FindResourceByXid(selector.Xid)!;
            Assert.That(corrected.ActiveVersionId, Is.EqualTo("v2"));
            WotDependencySnapshot active = corrected.ActiveVersion!.DependencySnapshot!;
            Assert.That(active.SourceVersionId, Is.EqualTo("v2"));
            Assert.That(active.Edges.ToList().Select(edge => (edge.SourceXid, edge.RefType, edge.TargetXid)),
                Is.EquivalentTo(new[]
                {
                    (organizer.Xid, "ua:Organizes", selector.Xid),
                    (selector.Xid, "wot:projects", meter.Xid),
                    (organizer.Xid, "wot:projects", meter.Xid)
                }));
        }

        private static WotRefreshRequest Select(string resourceId)
        {
            return new WotRefreshRequest
            {
                Selection =
                [
                    new WoTResourceSelectorDataType
                    {
                        Kind = WoTDocumentKindEnum.ThingDescription,
                        GroupId = WotRegistryGroups.ThingDescriptions,
                        ResourceId = resourceId,
                        VersionId = "v1"
                    }
                ],
                Options = new WoTRefreshOptionsDataType { Atomicity = WoTAtomicityEnum.PerRegistry }
            };
        }

        private static async Task AssertPublishedAsync(
            WotMaterializationCoordinator coordinator, WotRegistryService registry, FakeWotProjectionHost observer)
        {
            uint generation = registry.Current.RefreshGeneration;
            int operations = observer.Operations.Count;
            WotRefreshResult refresh = await coordinator.RefreshAsync(Select("organizer")).ConfigureAwait(false);
            Assert.That(refresh.Summary.Failed, Is.Zero,
                string.Join("; ", refresh.Results.Select(row => row.Message.Text)));
            Assert.That(refresh.NewGeneration, Is.EqualTo(generation + 1));
            Assert.That(observer.Operations, Has.Count.EqualTo(operations + 1));
            Assert.That(observer.AddCount, Is.EqualTo(1));
            WotCommittedPublicationState committed = coordinator.CommittedPublication;
            Assert.That(committed.RegistrySnapshot, Is.SameAs(registry.Current));
            WotResource parent = registry.Current.FindResource(WotRegistryGroups.ThingDescriptions, "organizer")!;
            WotResource child = registry.Current.FindResource(WotRegistryGroups.ThingDescriptions, "selector")!;
            Assert.That(committed.Views.ToList().Select(view => view.ResourceXid),
                Is.EquivalentTo(new[] { parent.Xid, child.Xid }));
            var graph = WotCanonicalViewState.Parse(
                committed.RegistrySnapshot.CanonicalViewGraphState);
            WotCanonicalViewNode group = graph.Nodes.ToList().Single(n => n.Role == WotCanonicalViewNodeRole.Group);
            Assert.That(group.ResourceXid, Is.EqualTo(parent.Xid));
            Assert.That(group.BrowseName.Name, Is.EqualTo("instrument"));
            WotCanonicalViewNode root = graph.Nodes.ToList()
                .Single(n => n.Role == WotCanonicalViewNodeRole.ProjectionRoot);
            Assert.That(root.NodeIdValue,
                Is.EqualTo(graph.Views.ToList().Single(v => v.ResourceXid == child.Xid).ViewNodeId));
            var reading = new ExpandedNodeId("Meter/reading", kMeterNamespace);
            foreach (WotResource resource in new[] { parent, child })
            {
                WoTResourceLoadResultDataType row = refresh.Results.Single(r => r.Xid == resource.Xid);
                Assert.That(row.Outcome, Is.EqualTo(WoTOutcomeEnum.Success), row.Message.Text);
                Assert.That(row.LoadState, Is.EqualTo(WoTLoadStateEnum.Active));
                Assert.That(row.RootNodeId.IsNull, Is.False);
                Assert.That(resource.RootNodeId, Is.EqualTo(row.RootNodeId));
                WotCanonicalViewPublication view = graph.Views.ToList().Single(v => v.ResourceXid == resource.Xid);
                Assert.That(view.Active, Is.True);
                Assert.That(view.Omissions, Is.Empty);
                ExpandedNodeId[] members = resource.Xid == parent.Xid
                    ? [reading, group.NodeId, root.NodeId] : [reading];
                Assert.That(view.Membership.ToList(), Is.EquivalentTo(members));
            }
        }

        private static async Task<WotResource> RegisterAsync(
            WotRegistryService registry, string id, string description, string version = "v1")
        {
            WotRegistryMutationResult result = await registry.UpsertResourceAsync(new WotUpsertResourceRequest
            {
                GroupId = WotRegistryGroups.ThingDescriptions,
                ResourceId = id,
                VersionId = version,
                Kind = WoTDocumentKindEnum.ThingDescription,
                Format = "WoT-TD/1.1",
                ContentType = "application/td+json",
                Content = ByteString.From(Encoding.UTF8.GetBytes(description))
            }).ConfigureAwait(false);
            Assert.That(result.Outcome, Is.EqualTo(WoTOutcomeEnum.Success), result.Message);
            return result.Resource!;
        }

        private static WotMaterializationCoordinator CreateCoordinator(
            WotRegistryService registry, FakeWotProjectionHost observer)
        {
            var namespaces = new NamespaceTable();
            namespaces.GetIndexOrAppend(Namespaces.WotCon);
            ushort meterIndex = namespaces.GetIndexOrAppend(kMeterNamespace);
            var context = new WotCanonicalViewGraphContext("urn:plant", Namespaces.WotCon, namespaces,
                [new WotCanonicalViewSource(new NodeId("Meter/reading", meterIndex), NodeClass.Variable)]);
            var views = new Moq.Mock<IWotPreparedViewProjectionHost>(Moq.MockBehavior.Strict);
            views.SetupGet(host => host.SupportsPreparedPublication).Returns(true);
            WotPreparedViewGraphState? graph = null;
            views.Setup(host => host.PrepareAsync(
                Moq.It.IsAny<ArrayOf<WotViewProjectionRequest>>(), Moq.It.IsAny<ArrayOf<WotViewProjectionHandle>>(),
                Moq.It.IsAny<WotCommittedPublicationState>(), Moq.It.IsAny<CancellationToken>()))
                .Returns((ArrayOf<WotViewProjectionRequest> updates, ArrayOf<WotViewProjectionHandle> removals,
                    WotCommittedPublicationState previous, CancellationToken _) =>
                {
                    ByteString image = previous.RegistrySnapshot.CanonicalViewGraphState;
                    WotCanonicalViewState? baseline = image.Length == 0 ? null : WotCanonicalViewState.Parse(image);
                    IEnumerable<string> retired = removals.ToList().Select(view => view.ResourceXid)
                        .Except(updates.ToList().Select(view => view.ResourceXid), StringComparer.Ordinal);
                    WotCanonicalViewPreparation prepared = WotProjectionViewBuilder.PrepareCanonicalGraph(
                        context, baseline, updates, retired.ToArrayOf());
                    graph = new WotPreparedViewGraphState(
                        prepared.State.ToByteString(),
                        prepared.State.Views.ConvertAll(view => new WotViewProjectionHandle(
                            view.ResourceXid, ExpandedNodeId.ToNodeId(view.ViewNodeId, namespaces),
                            view.MaterializedNodeCount, omissions: view.Omissions)),
                        prepared.AffectedResourceXids, namespaces.ToArrayOf());
                    return new ValueTask<IWotPreparedViewPublication>(Moq.Mock.Of<IWotPreparedViewPublication>());
                });
            var publication = new Moq.Mock<IWotProjectionPublication>(Moq.MockBehavior.Strict);
            publication.SetupGet(owner => owner.IsCurrent).Returns(true);
            publication.Setup(owner => owner.DisposeAsync()).Returns(default(ValueTask));
            publication.Setup(owner => owner.PrepareAsync(
                Moq.It.IsAny<ArrayOf<WotProjectionChange>>(), Moq.It.IsAny<IWotPreparedViewPublication>(),
                Moq.It.IsAny<CancellationToken>()))
                .Returns((ArrayOf<WotProjectionChange> changes, IWotPreparedViewPublication _, CancellationToken _) =>
                {
                    var prepared = new Moq.Mock<IWotPreparedProjectionPublication>(Moq.MockBehavior.Strict);
                    prepared.SetupGet(unit => unit.ViewGraph).Returns(graph);
                    prepared.SetupGet(unit => unit.Projections).Returns(changes.ConvertAll(change =>
                        new WotProjectionHandle(change.Document!.ClosureKey, (change.Current?.Generation ?? 0) + 1,
                            null, [new NodeId("Meter", meterIndex)], 2)));
                    prepared.SetupGet(unit => unit.CleanupFailure).Returns((Exception?)null);
                    prepared.Setup(unit => unit.DisposeAsync()).Returns(default(ValueTask));
                    prepared.Setup(unit => unit.CommitAsync(
                        Moq.It.IsAny<Func<CancellationToken, ValueTask>>(), Moq.It.IsAny<Action>(),
                        Moq.It.IsAny<CancellationToken>())).Returns(async (
                            Func<CancellationToken, ValueTask> decide, Action publish, CancellationToken token) =>
                        {
                            await decide(token).ConfigureAwait(false);
                            publish();
                            observer.RecordCommitted(changes);
                        });
                    return new ValueTask<IWotPreparedProjectionPublication>(prepared.Object);
                });
            var capture = new Moq.Mock<IWotProjectionPublicationCapture>(Moq.MockBehavior.Strict);
            capture.Setup(owner => owner.BeginAsync(null, Moq.It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask<IWotProjectionPublication>(publication.Object));
            var host = new Moq.Mock<IWotInvocationProjectionHost>(Moq.MockBehavior.Strict);
            host.SetupGet(owner => owner.SupportsPreparedPublication).Returns(true);
            host.SetupGet(owner => owner.SupportedAtomicities).Returns([WoTAtomicityEnum.PerRegistry]);
            host.Setup(owner => owner.CapturePublication()).Returns(capture.Object);
            return new WotMaterializationCoordinator(registry, host.Object, viewProjectionHost: views.Object)
            {
                ServerNamespaceUris = namespaces,
                RegistryOrigin = new WotRegistryOrigin("urn:plant:registry")
            };
        }

        private sealed class PreparedMemoryStore : IWotRegistryPreparedStore
        {
            public bool SupportsPreparedCommits => true;

            public ValueTask<WotRegistrySnapshot> LoadAsync(CancellationToken cancellationToken)
            {
                return m_store.LoadAsync(cancellationToken);
            }

            public ValueTask CommitAsync(WotRegistrySnapshot snapshot, CancellationToken cancellationToken)
            {
                return m_store.CommitAsync(snapshot, cancellationToken);
            }

            public async ValueTask<IWotRegistryValidatedGeneration> CaptureValidatedGenerationAsync(
                CancellationToken cancellationToken)
            {
                WotRegistrySnapshot snapshot = await m_store.LoadAsync(cancellationToken).ConfigureAwait(false);
                return Moq.Mock.Of<IWotRegistryValidatedGeneration>(generation => generation.Snapshot == snapshot);
            }

            public ValueTask<IWotRegistryPreparedCommit> PrepareCommitAsync(
                WotRegistrySnapshot intendedSnapshot, IWotRegistryValidatedGeneration expectedGeneration,
                WotRegistryCommitScope scope, CancellationToken cancellationToken)
            {
                WotRegistrySnapshot expected = expectedGeneration.Snapshot;
                var pending = new Moq.Mock<IWotRegistryPreparedCommit>(Moq.MockBehavior.Strict);
                pending.SetupGet(commit => commit.IntendedSnapshot).Returns(intendedSnapshot);
                pending.Setup(commit => commit.DisposeAsync()).Returns(default(ValueTask));
                pending.Setup(commit => commit.CommitAsync(Moq.It.IsAny<CancellationToken>()))
                    .Returns(async (CancellationToken token) =>
                    {
                        Assert.That(await m_store.LoadAsync(token).ConfigureAwait(false), Is.SameAs(expected));
                        await m_store.CommitAsync(intendedSnapshot, token).ConfigureAwait(false);
                    });
                return new ValueTask<IWotRegistryPreparedCommit>(pending.Object);
            }

            private readonly InMemoryWotRegistryStore m_store = new();
        }

        private static string Selection(string source)
        {
            return $$"""
            {
              "@context":["https://www.w3.org/2022/wot/td/v1.1",{"uav":"http://opcfoundation.org/UA/WoT-Binding/"}],
              "@type":["Thing","wot:projection"],"id":"urn:selector","title":"Instrument",
              "security":"open","securityDefinitions":{"open":{"scheme":"nosec"} },
              "wot:scenario":"urn:plant:instrument",
              "wot:projects":[{"wot:sourceName":"input","href":"{{source}}","type":"application/td+json",
                "wot:selectAll":true}]
            }
            """;
        }

        private const string kOrganizer = """
            {
              "@context":["https://www.w3.org/2022/wot/td/v1.1",{
                "ua":"http://opcfoundation.org/UA/","uav":"http://opcfoundation.org/UA/WoT-Binding/"}],
              "@type":["Thing","wot:projection"],"id":"urn:organizer","title":"Plant",
              "security":"open","securityDefinitions":{"open":{"scheme":"nosec"}},
              "wot:scenario":"urn:plant:overview",
              "wot:projects":[{"wot:sourceName":"meter","href":"urn:meter","type":"application/td+json",
                "wot:selectAll":true}],
              "links":[{"rel":"ua:Organizes","href":"urn:selector","type":"application/td+json",
                "uav:refName":"instrument"}]
            }
            """;

        private const string kMeterNamespace = $"urn:wot:{WotRegistryGroups.ThingDescriptions}/meter";

        private const string kMeter = $$"""
            {
              "@context":["https://www.w3.org/2022/wot/td/v1.1",{"uav":"http://opcfoundation.org/UA/WoT-Binding/"}],
              "@type":"uav:object","id":"urn:meter","title":"Meter","uav:id":"nsu={{kMeterNamespace}};s=Meter",
              "properties":{"reading":{"type":"number","uav:id":"nsu={{kMeterNamespace}};s=Meter/reading",
                "forms":[{"href":"https://meter.test/reading"}]} }
            }
            """;
    }
}
