// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Wot;
using Opc.Ua.WotCon.Bindings.OpcUa;
using Opc.Ua.WotCon.Bindings.Planners;

namespace Opc.Ua.WotCon.Bindings.Tests
{
    /// <summary>
    /// Contains tests for OPC UA WoT path target.
    /// </summary>
    [TestFixture]
    public sealed partial class OpcUaWotPathTargetTests
    {
        /// <summary>
        /// Verifies that path only forms compile with the complete endpoint.
        /// </summary>
        [TestCase("properties", "readproperty")]
        [TestCase("properties", "writeproperty")]
        [TestCase("properties", "observeproperty")]
        [TestCase("actions", "invokeaction")]
        [TestCase("events", "subscribeevent")]
        public void PathOnlyFormsCompileWithTheCompleteEndpoint(string collection, string operation)
        {
            WotProtocolBinderRegistry registry = Registry(new Mock<ISession>());
            WotBindingPlan plan = Plan(registry, collection, operation, "/Objects/t:Device/t:Value");

            Assert.That(plan.CompiledForms, Has.Length.EqualTo(1), string.Join("; ", plan.Diagnostics));
            Assert.That(plan.CompiledForms[0].Endpoint.BaseUri, Is.EqualTo("opc.tcp://localhost:4840/UA/Factory"));
            Assert.That(plan.CompiledForms[0].IsExecutable, Is.True);
        }

        /// <summary>
        /// Verifies that read uses portable names and the declared anchor before the business operation.
        /// </summary>
        /// <param name="absolute">The absolute flag for this test case.</param>
        [TestCase(false)]
        [TestCase(true)]
        public async Task ReadUsesPortableNamesAndTheDeclaredAnchorBeforeTheBusinessOperation(bool absolute)
        {
            ServiceMessageContext context = Context();
            Mock<ISession> session = Session(context);
            NodeId target = new("ResolvedValue", 2);
            int translated = 0;
            int valueReads = 0;
            session.Setup(value => value.TranslateBrowsePathsToNodeIdsAsync(
                It.IsAny<RequestHeader>(), It.IsAny<ArrayOf<BrowsePath>>(), It.IsAny<CancellationToken>()))
                .Returns((RequestHeader _, ArrayOf<BrowsePath> requests, CancellationToken _) =>
                {
                    translated++;
                    Assert.That(requests.Count, Is.EqualTo(1));
                    Assert.That(requests[0].StartingNode,
                        Is.EqualTo(absolute ? Ua.ObjectIds.RootFolder : new NodeId("Source", 2)));
                    ArrayOf<RelativePathElement> elements = requests[0].RelativePath.Elements;
                    Assert.That(elements.Count, Is.EqualTo(absolute ? 3 : 2));
                    Assert.That(elements[^1].TargetName, Is.EqualTo(new QualifiedName("Value", 2)));
                    Assert.That(elements[^2].TargetName, Is.EqualTo(new QualifiedName("Device/Primary", 2)));
                    Assert.That(elements[^1].ReferenceTypeId,
                        Is.EqualTo(Types.ReferenceTypeIds.HierarchicalReferences));
                    return new ValueTask<TranslateBrowsePathsToNodeIdsResponse>(Translation(target));
                });
            session.Setup(value => value.ReadAsync(
                It.IsAny<RequestHeader>(), It.IsAny<double>(), It.IsAny<TimestampsToReturn>(),
                It.IsAny<ArrayOf<ReadValueId>>(), It.IsAny<CancellationToken>()))
                .Returns((RequestHeader _, double _, TimestampsToReturn _, ArrayOf<ReadValueId> requests,
                    CancellationToken _) =>
                {
                    Assert.That(translated, Is.EqualTo(1));
                    Assert.That(requests.Count, Is.EqualTo(1));
                    Assert.That(requests[0].NodeId, Is.EqualTo(target));
                    if (requests[0].AttributeId == Attributes.NodeClass)
                    {
                        return new ValueTask<ReadResponse>(Read(new Variant((int)NodeClass.Variable)));
                    }
                    Assert.That(requests[0].AttributeId, Is.EqualTo(Attributes.Value));
                    valueReads++;
                    return new ValueTask<ReadResponse>(Read(new Variant(42)));
                });
            WotProtocolBinderRegistry registry = Registry(session);
            string path = (absolute ? "/Objects/" : string.Empty) + "t:Device&/Primary/t:Value";
            WotBindingPlan plan = Plan(registry, "properties", "readproperty", path);
            Assert.That(plan.CompiledForms, Has.Length.EqualTo(1), string.Join("; ", plan.Diagnostics));
            await using IWotBindingChannel channel = await registry.OpenChannelAsync(plan.CompiledForms[0])
                .ConfigureAwait(false);

            WotReadResult result = await channel.ReadAsync().ConfigureAwait(false);

            Assert.That(result.Status, Is.EqualTo(StatusCodes.Good), result.Error);
            Assert.That(result.Value.WrappedValue.TryGetValue(out int value), Is.True);
            Assert.That(value, Is.EqualTo(42));
            Assert.That(translated, Is.EqualTo(1));
            Assert.That(valueReads, Is.EqualTo(1));
            Assert.That(context.NamespaceUris.Count, Is.EqualTo(3));
        }

        /// <summary>
        /// Verifies that invalid path targets never send the business read.
        /// </summary>
        [TestCase("missing", WotBindingProcessingMode.Current)]
        [TestCase("ambiguous", WotBindingProcessingMode.Current)]
        [TestCase("partial", WotBindingProcessingMode.Current)]
        [TestCase("remote", WotBindingProcessingMode.Current)]
        [TestCase("wrong-class", WotBindingProcessingMode.Current)]
        [TestCase("id-disagrees", WotBindingProcessingMode.Current)]
        [TestCase("missing", WotBindingProcessingMode.PublishedOneZero)]
        [TestCase("ambiguous", WotBindingProcessingMode.PublishedOneZero)]
        [TestCase("partial", WotBindingProcessingMode.PublishedOneZero)]
        [TestCase("remote", WotBindingProcessingMode.PublishedOneZero)]
        [TestCase("wrong-class", WotBindingProcessingMode.PublishedOneZero)]
        [TestCase("id-disagrees", WotBindingProcessingMode.PublishedOneZero)]
        public async Task InvalidPathTargetsNeverSendTheBusinessRead(
            string failure, WotBindingProcessingMode processingMode)
        {
            ServiceMessageContext context = Context();
            Mock<ISession> session = Session(context);
            NodeId target = new("ResolvedValue", 2);
            TranslateBrowsePathsToNodeIdsResponse response = Translation(target);
            if (failure == "missing")
            {
                response.Results = [new BrowsePathResult { StatusCode = StatusCodes.BadNoMatch }];
            }
            else if (failure == "ambiguous")
            {
                response.Results[0].Targets =
                [
                    response.Results[0].Targets[0],
                    new BrowsePathTarget
                    {
                        TargetId = new ExpandedNodeId("Other", 2),
                        RemainingPathIndex = uint.MaxValue
                    }
                ];
            }
            else if (failure == "partial")
            {
                response.Results[0].Targets[0].RemainingPathIndex = 1;
            }
            else if (failure == "remote")
            {
                response.Results[0].Targets[0].TargetId = new ExpandedNodeId(target, null, 1);
            }
            session.Setup(value => value.TranslateBrowsePathsToNodeIdsAsync(
                    It.IsAny<RequestHeader>(), It.IsAny<ArrayOf<BrowsePath>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(response);
            int businessReads = 0;
            session.Setup(value => value.ReadAsync(
                    It.IsAny<RequestHeader>(), It.IsAny<double>(), It.IsAny<TimestampsToReturn>(),
                    It.IsAny<ArrayOf<ReadValueId>>(), It.IsAny<CancellationToken>()))
                .Returns((RequestHeader _, double _, TimestampsToReturn _, ArrayOf<ReadValueId> requests,
                    CancellationToken _) =>
                {
                    if (requests[0].AttributeId == Attributes.Value)
                    {
                        businessReads++;
                    }
                    return new ValueTask<ReadResponse>(Read(new Variant((int)NodeClass.Method)));
                });
            WotProtocolBinderRegistry registry = Registry(session);
            WotBindingPlan plan = Plan(
                registry, "properties", "readproperty", "/Objects/t:Value",
                failure == "id-disagrees" ? "\"uav:id\":\"nsu=urn:path:source;s=Other\"," : string.Empty,
                processingMode: processingMode);
            Assert.That(plan.CompiledForms, Has.Length.EqualTo(1), string.Join("; ", plan.Diagnostics));
            await using IWotBindingChannel channel = await registry.OpenChannelAsync(plan.CompiledForms[0])
                .ConfigureAwait(false);

            WotReadResult result = await channel.ReadAsync().ConfigureAwait(false);

            Assert.That(StatusCode.IsBad(result.Status), Is.True);
            Assert.That(result.Error, Is.Not.Null.And.Not.Empty);
            Assert.That(businessReads, Is.Zero);
            Assert.That(context.NamespaceUris.Count, Is.EqualTo(3));
        }

        /// <summary>
        /// Verifies that a numeric namespace index in the published browse
        /// path is resolved through the document's namespace authority rather
        /// than reused as an index into the reordered server NamespaceArray.
        /// </summary>
        [Test]
        public async Task PublishedNumericBrowsePrefixUsesDocumentNamespaceAuthority()
        {
            ServiceMessageContext context = Context();
            Mock<ISession> session = Session(context);
            NodeId target = new("ResolvedValue", 2);
            int translated = 0;
            int valueReads = 0;
            session.Setup(value => value.TranslateBrowsePathsToNodeIdsAsync(
                    It.IsAny<RequestHeader>(), It.IsAny<ArrayOf<BrowsePath>>(),
                    It.IsAny<CancellationToken>()))
                .Returns((RequestHeader _, ArrayOf<BrowsePath> requests, CancellationToken _) =>
                {
                    translated++;
                    ArrayOf<RelativePathElement> elements = requests[0].RelativePath.Elements;
                    Assert.That(requests[0].StartingNode, Is.EqualTo(Ua.ObjectIds.RootFolder));
                    Assert.That(elements, Has.Count.EqualTo(3));
                    Assert.That(elements[0].TargetName, Is.EqualTo(new QualifiedName("Objects", 0)));
                    Assert.That(elements[1].TargetName, Is.EqualTo(new QualifiedName("Device", 2)));
                    Assert.That(elements[2].TargetName, Is.EqualTo(new QualifiedName("Value", 2)));
                    return new ValueTask<TranslateBrowsePathsToNodeIdsResponse>(Translation(target));
                });
            session.Setup(value => value.ReadAsync(
                    It.IsAny<RequestHeader>(), It.IsAny<double>(), It.IsAny<TimestampsToReturn>(),
                    It.IsAny<ArrayOf<ReadValueId>>(), It.IsAny<CancellationToken>()))
                .Returns((RequestHeader _, double _, TimestampsToReturn _, ArrayOf<ReadValueId> requests,
                    CancellationToken _) =>
                {
                    if (requests[0].AttributeId == Attributes.NodeClass)
                    {
                        return new ValueTask<ReadResponse>(Read(new Variant((int)NodeClass.Variable)));
                    }
                    Assert.That(requests[0].NodeId, Is.EqualTo(target));
                    valueReads++;
                    return new ValueTask<ReadResponse>(Read(new Variant(731)));
                });
            WotProtocolBinderRegistry registry = Registry(session);
            const string document = """
                {
                  "@context": {
                    "1": "urn:path:source",
                    "uav": "http://opcfoundation.org/UA/WoT-Binding/"
                  },
                  "@type": ["Thing", "uav:object"],
                  "uav:id": "nsu=urn:path:source;s=Source",
                  "security": "none",
                  "securityDefinitions": { "none": { "scheme": "nosec" } },
                  "properties": {
                    "value": {
                      "type": "integer",
                      "forms": [{
                        "href": "opc.tcp://localhost:4840/UA/Factory",
                        "uav:browsePath": "/Objects/1:Device/1:Value",
                        "op": "readproperty"
                      }]
                    }
                  }
                }
                """;
            WotBindingPlanRequest request = WotBindingPlanRequest.FromDocument(
                "/things/published-path",
                WoTDocumentKindEnum.ThingDescription,
                Encoding.UTF8.GetBytes(document),
                selection: new WotBindingSelectionContext(
                    [], [], WotBindingProcessingMode.PublishedOneZero));
            WotBindingPlan plan = registry.Prepare(request);

            Assert.That(plan.CompiledForms, Has.Length.EqualTo(1), string.Join("; ", plan.Diagnostics));
            Assert.That(request.CreateContext(
                WotPayloadCodecRegistry.Default, WotBindingBounds.Default).ProcessingMode,
                Is.EqualTo(WotBindingProcessingMode.PublishedOneZero));
            await using IWotBindingChannel channel = await registry.OpenChannelAsync(plan.CompiledForms[0])
                .ConfigureAwait(false);

            WotReadResult result = await channel.ReadAsync().ConfigureAwait(false);

            Assert.That(result.Status, Is.EqualTo(StatusCodes.Good), result.Error);
            Assert.That(result.Value.WrappedValue.TryGetValue(out int value), Is.True);
            Assert.That(value, Is.EqualTo(731));
            Assert.That(translated, Is.EqualTo(1));
            Assert.That(valueReads, Is.EqualTo(1));
        }

        /// <summary>
        /// Verifies the root identity's numeric namespace is captured independently from a nearer
        /// context that resolves the relative path step.
        /// </summary>
        [Test]
        public void PublishedRelativePathPreservesNumericRootAnchorAcrossNearerNamespaceOverride()
        {
            const string document = """
                {
                  "@context": {
                    "1": "urn:device",
                    "uav": "http://opcfoundation.org/UA/WoT-Binding/"
                  },
                  "@type": ["Thing", "uav:object"],
                  "uav:id": "ns=1;s=Device",
                  "properties": {
                    "temperature": {
                      "type": "integer",
                      "forms": [{
                        "@context": { "1": "urn:path:nearer" },
                        "href": "opc.tcp://localhost:4840/UA/Factory",
                        "uav:browsePath": "1:Temperature",
                        "op": "readproperty"
                      }]
                    }
                  }
                }
                """;
            WotBindingPlanRequest request = WotBindingPlanRequest.FromDocument(
                "/things/numeric-root-anchor",
                WoTDocumentKindEnum.ThingDescription,
                Encoding.UTF8.GetBytes(document),
                selection: new WotBindingSelectionContext([], [], WotBindingProcessingMode.PublishedOneZero));
            WotBindingPlan plan = new WotProtocolBinderRegistry([new OpcUaBindingPlanner()]).Prepare(request);

            Assert.That(plan.CompiledForms, Has.Length.EqualTo(1), string.Join("; ", plan.Diagnostics));
            WotBrowsePathTarget path = plan.CompiledForms[0].Addressing.BrowsePathTarget!;
            Assert.Multiple(() =>
            {
                Assert.That(path.AnchorId, Is.EqualTo("nsu=urn:device;s=Device"));
                Assert.That(path.Elements, Has.Count.EqualTo(1));
                Assert.That(path.Elements[0].TargetName,
                    Is.EqualTo(new WotBrowsePathElement("urn:path:nearer", "Temperature")));
                Assert.That(plan.CompiledForms[0].Addressing.Target, Is.Empty);
            });
        }

        /// <summary>
        /// Verifies a numeric query NodeId and its matching published browse path use document
        /// namespace authority even when the live Session places that URI at a different index.
        /// </summary>
        [Test]
        public async Task PublishedNumericHrefIdAndBrowsePathResolveWithReorderedSessionNamespaces()
        {
            ServiceMessageContext context = Context();
            Mock<ISession> session = Session(context);
            NodeId target = new("ResolvedValue", 2);
            int translations = 0;
            int valueReads = 0;
            session.Setup(value => value.TranslateBrowsePathsToNodeIdsAsync(
                    It.IsAny<RequestHeader>(), It.IsAny<ArrayOf<BrowsePath>>(), It.IsAny<CancellationToken>()))
                .Returns((RequestHeader _, ArrayOf<BrowsePath> requests, CancellationToken _) =>
                {
                    translations++;
                    Assert.That(requests, Has.Count.EqualTo(1));
                    Assert.That(requests[0].StartingNode, Is.EqualTo(Ua.ObjectIds.RootFolder));
                    ArrayOf<RelativePathElement> elements = requests[0].RelativePath.Elements;
                    Assert.That(elements, Has.Count.EqualTo(3));
                    Assert.That(elements[0].TargetName, Is.EqualTo(new QualifiedName("Objects", 0)));
                    Assert.That(elements[1].TargetName, Is.EqualTo(new QualifiedName("Device", 2)));
                    Assert.That(elements[2].TargetName, Is.EqualTo(new QualifiedName("Value", 2)));
                    return new ValueTask<TranslateBrowsePathsToNodeIdsResponse>(Translation(target));
                });
            session.Setup(value => value.ReadAsync(
                    It.IsAny<RequestHeader>(), It.IsAny<double>(), It.IsAny<TimestampsToReturn>(),
                    It.IsAny<ArrayOf<ReadValueId>>(), It.IsAny<CancellationToken>()))
                .Returns((RequestHeader _, double _, TimestampsToReturn _, ArrayOf<ReadValueId> requests,
                    CancellationToken _) =>
                {
                    Assert.That(requests, Has.Count.EqualTo(1));
                    Assert.That(requests[0].NodeId, Is.EqualTo(target));
                    if (requests[0].AttributeId == Attributes.NodeClass)
                    {
                        return new ValueTask<ReadResponse>(Read(new Variant((int)NodeClass.Variable)));
                    }
                    Assert.That(requests[0].AttributeId, Is.EqualTo(Attributes.Value));
                    valueReads++;
                    return new ValueTask<ReadResponse>(Read(new Variant(947)));
                });
            WotProtocolBinderRegistry registry = Registry(session);
            const string document = """
                {
                  "@context": {
                    "1": "urn:path:source",
                    "uav": "http://opcfoundation.org/UA/WoT-Binding/"
                  },
                  "@type": ["Thing", "uav:object"],
                  "uav:id": "nsu=urn:path:source;s=Source",
                  "security": "none",
                  "securityDefinitions": { "none": { "scheme": "nosec" } },
                  "properties": {
                    "value": {
                      "type": "integer",
                      "forms": [{
                        "href": "opc.tcp://localhost:4840/UA/Factory?id=ns=1;s=ResolvedValue",
                        "uav:browsePath": "/Objects/1:Device/1:Value",
                        "op": "readproperty"
                      }]
                    }
                  }
                }
                """;
            WotBindingPlan plan = registry.Prepare(WotBindingPlanRequest.FromDocument(
                "/things/published-numeric-href-path",
                WoTDocumentKindEnum.ThingDescription,
                Encoding.UTF8.GetBytes(document),
                selection: new WotBindingSelectionContext([], [], WotBindingProcessingMode.PublishedOneZero)));

            Assert.That(plan.CompiledForms, Has.Length.EqualTo(1), string.Join("; ", plan.Diagnostics));
            WotCompiledForm form = plan.CompiledForms[0];
            Assert.That(form.Addressing.Target, Is.EqualTo("nsu=urn:path:source;s=ResolvedValue"));
            Assert.That(form.Addressing.BrowsePathTarget, Is.Not.Null);
            await using IWotBindingChannel channel = await registry.OpenChannelAsync(form).ConfigureAwait(false);

            WotReadResult result = await channel.ReadAsync().ConfigureAwait(false);

            Assert.That(result.Status, Is.EqualTo(StatusCodes.Good), result.Error);
            Assert.That(result.Value.WrappedValue.TryGetValue(out int value), Is.True);
            Assert.That(value, Is.EqualTo(947));
            Assert.That(translations, Is.EqualTo(1));
            Assert.That(valueReads, Is.EqualTo(1));
            Assert.That(context.NamespaceUris.GetString(2), Is.EqualTo("urn:path:source"));
        }

        /// <summary>
        /// Verifies that a numeric browse prefix is not enabled by URI or vocabulary heuristics.
        /// </summary>
        [Test]
        public void NumericBrowsePrefixRequiresPublishedProcessingSelection()
        {
            const string document = """
                {
                  "@context": {
                    "1": "urn:path:source",
                    "uav": "http://opcfoundation.org/UA/WoT-Binding/"
                  },
                  "properties": {
                    "value": {
                      "type": "integer",
                      "forms": [{
                        "href": "opc.tcp://localhost:4840/UA/Factory",
                        "uav:browsePath": "/Objects/1:Device/1:Value",
                        "op": "readproperty"
                      }]
                    }
                  }
                }
                """;
            WotBindingPlan plan = new WotProtocolBinderRegistry([new OpcUaBindingPlanner()]).Prepare(
                WotBindingPlanRequest.FromDocument(
                    "/things/current-path",
                    WoTDocumentKindEnum.ThingDescription,
                    Encoding.UTF8.GetBytes(document)));

            Assert.That(plan.CompiledForms, Is.Empty);
            Assert.That(
                plan.Diagnostics.Any(diagnostic =>
                    diagnostic.Code == WotBindingDiagnosticCode.InvalidFieldValue),
                Is.True);
        }

        /// <summary>
        /// Verifies a published numeric NodeId namespace resolves through the
        /// original document context rather than the connected Session index.
        /// </summary>
        [TestCase("identity", "root")]
        [TestCase("query", "root")]
        [TestCase("identity", "form")]
        [TestCase("query", "form")]
        public void PublishedNumericNodeIdUsesDocumentNamespaceAuthority(
            string targetLocation,
            string contextLocation)
        {
            string formTarget = targetLocation == "identity"
                ? "\"uav:id\":\"ns=1;s=Temperature\","
                : "\"href\":\"opc.tcp://localhost:4840/UA/Factory?id=ns=1;s=Temperature\",";
            string href = targetLocation == "identity"
                ? "\"href\":\"opc.tcp://localhost:4840/UA/Factory\","
                : string.Empty;
            string rootContext = contextLocation == "root"
                ? "\"@context\": { \"1\": \"urn:path:source\" },"
                : string.Empty;
            string formContext = contextLocation == "form"
                ? "\"@context\": { \"1\": \"urn:path:source\" },"
                : string.Empty;
            string document = $$"""
                {
                  {{rootContext}}
                  "properties": {
                    "value": {
                      "type": "integer",
                      "forms": [{
                        {{formContext}}
                        {{formTarget}}
                        {{href}}
                        "op": "readproperty"
                      }]
                    }
                  }
                }
                """;
            WotBindingPlanRequest request = WotBindingPlanRequest.FromDocument(
                "/things/published-numeric-id",
                WoTDocumentKindEnum.ThingDescription,
                Encoding.UTF8.GetBytes(document),
                selection: new WotBindingSelectionContext(
                    [], [], WotBindingProcessingMode.PublishedOneZero));
            using var parsed = WotDocument.Parse(Encoding.UTF8.GetBytes(document));
            JsonElement sourceForm = parsed.RootElement
                .GetProperty("properties")
                .GetProperty("value")
                .GetProperty("forms")[0];

            Assert.That(
                parsed.TryGetContextPrefix("1", out string namespaceUri, sourceForm),
                Is.True);
            Assert.That(namespaceUri, Is.EqualTo("urn:path:source"));
            WotBindingPlan plan = new WotProtocolBinderRegistry([new OpcUaBindingPlanner()]).Prepare(request);

            Assert.That(plan.CompiledForms, Has.Length.EqualTo(1), string.Join("; ", plan.Diagnostics));
            Assert.That(
                plan.CompiledForms[0].Addressing.Target,
                Is.EqualTo("nsu=urn:path:source;s=Temperature"));
        }

        /// <summary>
        /// Verifies a published numeric NodeId fails closed without context
        /// authority, even when the index could exist in the Session.
        /// </summary>
        [Test]
        public void PublishedNumericNodeIdWithoutDocumentAuthorityFailsPlanning()
        {
            const string document = """
                {
                  "properties": {
                    "value": {
                      "type": "integer",
                      "forms": [{
                        "href": "opc.tcp://localhost:4840/UA/Factory?id=ns=1;s=Temperature",
                        "op": "readproperty"
                      }]
                    }
                  }
                }
                """;
            WotBindingPlanRequest request = WotBindingPlanRequest.FromDocument(
                "/things/unmapped-published-numeric-id",
                WoTDocumentKindEnum.ThingDescription,
                Encoding.UTF8.GetBytes(document),
                selection: new WotBindingSelectionContext(
                    [], [], WotBindingProcessingMode.PublishedOneZero));
            WotBindingPlan plan = new WotProtocolBinderRegistry([new OpcUaBindingPlanner()]).Prepare(request);

            Assert.That(plan.CompiledForms, Is.Empty);
            Assert.That(plan.UnsupportedForms, Has.Length.EqualTo(1));
            Assert.That(plan.Diagnostics.Any(diagnostic =>
                diagnostic.Code == WotBindingDiagnosticCode.InvalidFieldValue), Is.True);
        }

        /// <summary>
        /// Verifies that an unresolved numeric browse namespace cannot be
        /// replaced by a coincidentally valid server NamespaceArray index.
        /// </summary>
        [Test]
        public void PublishedNumericBrowsePrefixWithoutDocumentAuthorityFailsPlanning()
        {
            var registry = new WotProtocolBinderRegistry([new OpcUaBindingPlanner()]);
            const string document = """
                {
                  "@context": { "uav": "http://opcfoundation.org/UA/WoT-Binding/" },
                  "@type": ["Thing", "uav:object"],
                  "uav:id": "nsu=urn:path:source;s=Source",
                  "properties": {
                    "value": {
                      "type": "integer",
                      "forms": [{
                        "href": "opc.tcp://localhost:4840/UA/Factory",
                        "uav:browsePath": "/Objects/1:Value",
                        "op": "readproperty"
                      }]
                    }
                  }
                }
                """;
            WotBindingPlan plan = registry.Prepare(WotBindingPlanRequest.FromDocument(
                "/things/unmapped-published-path",
                WoTDocumentKindEnum.ThingDescription,
                Encoding.UTF8.GetBytes(document),
                selection: new WotBindingSelectionContext(
                    [], [], WotBindingProcessingMode.PublishedOneZero)));

            Assert.That(plan.CompiledForms, Is.Empty);
            Assert.That(plan.UnsupportedForms, Has.Length.EqualTo(1));
            Assert.That(plan.Diagnostics.Any(diagnostic => diagnostic.IsError), Is.True);
        }

        private static WotBindingPlan Plan(
            WotProtocolBinderRegistry registry,
            string collection,
            string operation,
            string path,
            string formTerms = "",
            string href = "opc.tcp://localhost:4840/UA/Factory",
            WotBindingProcessingMode processingMode = WotBindingProcessingMode.Current)
        {
            string json = $$$"""
                {
                  "@context": {"t":"urn:path:source","uav":"http://opcfoundation.org/UA/WoT-Binding/"},
                  "@type":["Thing","uav:object"],
                  "title":"Path target",
                  "uav:id":"nsu=urn:path:source;s=Source",
                  "security":"none",
                  "securityDefinitions":{"none":{"scheme":"nosec"}},
                  "{{{collection}}}":{
                    "Value":{
                      "type":"integer",
                      "forms":[{
                        {{{formTerms}}}
                        "href":"{{{href}}}",
                        "uav:browsePath":"{{{path}}}",
                        "uav:callObjectId":"nsu=urn:path:source;s=Source",
                        "op":"{{{operation}}}"
                      }]
                    }
                  }
                }
                """;
            if (collection != "actions")
            {
                json = json.Replace("\"uav:callObjectId\":\"nsu=urn:path:source;s=Source\",", string.Empty,
                    StringComparison.Ordinal);
            }
            WotBindingSelectionContext? selection = processingMode == WotBindingProcessingMode.Current
                ? null
                : new WotBindingSelectionContext([], [], processingMode);
            return registry.Prepare(WotBindingPlanRequest.FromDocument(
                "/things/path", WoTDocumentKindEnum.ThingDescription,
                Encoding.UTF8.GetBytes(json), selection: selection));
        }

        private static WotProtocolBinderRegistry Registry(Mock<ISession> session, WotBindingBounds? bounds = null)
        {
            return new WotProtocolBinderRegistry(
                [new OpcUaBindingPlanner()],
                [new OpcUaWotBindingExecutor(new OpcUaWotBindingOptions
                {
                    SessionFactory = (_, _) => new ValueTask<ISession>(session.Object),
                    DisposeSession = false
                })],
                bounds: bounds,
                endpointPolicy: new WotEndpointPolicy { AllowLoopback = true });
        }

        private static ServiceMessageContext Context()
        {
            var context = ServiceMessageContext.CreateEmpty(
                TelemetryExtensions.InternalOnly__TelemetryHook());
            context.NamespaceUris.Append("urn:path:unrelated");
            context.NamespaceUris.Append("urn:path:source");
            return context;
        }

        private static Mock<ISession> Session(ServiceMessageContext context)
        {
            var session = new Mock<ISession>();
            session.SetupGet(value => value.NamespaceUris).Returns(context.NamespaceUris);
            session.SetupGet(value => value.ServerUris).Returns(context.ServerUris);
            session.SetupGet(value => value.Factory).Returns(context.Factory);
            return session;
        }

        private static TranslateBrowsePathsToNodeIdsResponse Translation(NodeId target)
        {
            return new TranslateBrowsePathsToNodeIdsResponse
            {
                ResponseHeader = new ResponseHeader(),
                Results =
                [
                    new BrowsePathResult
                    {
                        StatusCode = StatusCodes.Good,
                        Targets = [new BrowsePathTarget { TargetId = target, RemainingPathIndex = uint.MaxValue }]
                    }
                ]
            };
        }

        private static ReadResponse Read(Variant value)
        {
            return new ReadResponse { ResponseHeader = new ResponseHeader(), Results = [new DataValue(value)] };
        }

        /// <summary>
        /// Completion is required for every entry, but repeated complete destinations are not ambiguous.
        /// </summary>
        [TestCase("single")]
        [TestCase("duplicate")]
        [TestCase("uri-alias")]
        [TestCase("complete-first")]
        [TestCase("partial-first")]
        [TestCase("partial")]
        [TestCase("distinct")]
        [TestCase("empty")]
        [TestCase("no-match")]
        [TestCase("wrong-class")]
        public async Task PathReadDistinguishesDuplicateCompleteAndMixedTargetsAsync(string scenario)
        {
            var target = new NodeId("Outlet", 2);
            TranslateBrowsePathsToNodeIdsResponse response = Translation(target);
            BrowsePathResult translated = response.Results[0];
            BrowsePathTarget complete = translated.Targets[0];
            var partial = new BrowsePathTarget { TargetId = target, RemainingPathIndex = 0 };
            switch (scenario)
            {
                case "duplicate":
                    translated.Targets = [complete, Completed(target)];
                    break;
                case "uri-alias":
                    translated.Targets = [complete, Completed(ExpandedNodeId.Parse("nsu=urn:path:source;s=Outlet"))];
                    break;
                case "complete-first":
                    translated.Targets = [complete, partial];
                    break;
                case "partial-first":
                    translated.Targets = [partial, complete];
                    break;
                case "partial":
                    translated.Targets = [partial];
                    break;
                case "distinct":
                    translated.Targets = [complete, Completed(new ExpandedNodeId("Bypass", 2))];
                    break;
                case "empty":
                    translated.Targets = [];
                    break;
                case "no-match":
                    translated.StatusCode = StatusCodes.BadNoMatch;
                    translated.Targets = [];
                    break;
            }
            var peer = new PathReadPeer(Context(), response,
                scenario == "wrong-class" ? NodeClass.Method : NodeClass.Variable);
            WotProtocolBinderRegistry registry = Registry(peer.Client);
            WotBindingPlan plan = Plan(registry, "properties", "readproperty", "t:Pump/t:Outlet");
            WotCompiledForm form = plan.CompiledForms.Single();
            Assert.That(form.Addressing.Target, Is.Empty);
            Assert.That(form.OperationInfo.Method, Is.EqualTo("Read"));
            await using IWotBindingChannel channel = await registry.OpenChannelAsync(form).ConfigureAwait(false);

            WotReadResult result = await channel.ReadAsync().ConfigureAwait(false);

            peer.AssertTranslation(new NodeId("Source", 2),
                new QualifiedName("Pump", 2), new QualifiedName("Outlet", 2));
            switch (scenario)
            {
                case "single":
                case "duplicate":
                case "uri-alias":
                    peer.AssertValueRead(result, target);
                    break;
                case "distinct":
                    peer.AssertRejected(result, StatusCodes.BadNodeIdInvalid,
                        "The browse path does not resolve to one unambiguous local Node.");
                    break;
                case "empty":
                    peer.AssertRejected(result, StatusCodes.BadNoMatch, "The browse path did not resolve to a target.");
                    break;
                case "no-match":
                    peer.AssertRejected(result, StatusCodes.BadNoMatch,
                        "The Server could not resolve the browse-path target.");
                    break;
                case "wrong-class":
                    peer.AssertRejected(result, StatusCodes.BadNodeClassInvalid,
                        "The browse path resolves to the wrong NodeClass for this operation.", target);
                    break;
                default:
                    peer.AssertRejected(result, StatusCodes.BadNodeIdInvalid,
                        "A browse-path target must be complete and belong to this Server.");
                    break;
            }

            static BrowsePathTarget Completed(ExpandedNodeId id) =>
                new() { TargetId = id, RemainingPathIndex = uint.MaxValue };
        }

        /// <summary>
        /// An empty final name is not a search request, even when the peer would return a single match.
        /// </summary>
        [Test]
        public async Task TerminalWildcardIsRejectedBeforeAnySearchAsync()
        {
            var target = new NodeId("Outlet", 2);
            var peer = new PathReadPeer(Context(), Translation(target));
            WotProtocolBinderRegistry registry = Registry(peer.Client);
            WotBindingPlan wildcard = Plan(registry, "properties", "readproperty", "t:Pump/");

            peer.AssertInvalidPath(wildcard, "Every browse-path step requires a complete target BrowseName.");

            WotBindingPlan concrete = Plan(registry, "properties", "readproperty", "t:Pump/t:Outlet");
            WotCompiledForm form = concrete.CompiledForms.Single();
            Assert.That(form.Operation, Is.EqualTo(WoTBindingCapabilityEnum.ReadProperty));
            await using IWotBindingChannel channel = await registry.OpenChannelAsync(form).ConfigureAwait(false);
            WotReadResult result = await channel.ReadAsync().ConfigureAwait(false);

            peer.AssertTranslation(new NodeId("Source", 2),
                new QualifiedName("Pump", 2), new QualifiedName("Outlet", 2));
            peer.AssertValueRead(result, target);
        }

        /// <summary>
        /// A valid path cannot make an incompatible or unmodelled operation executable.
        /// </summary>
        [TestCase("properties", "invokeaction", WotBindingDiagnosticCode.IncompatibleOperation)]
        [TestCase("actions", "readproperty", WotBindingDiagnosticCode.IncompatibleOperation)]
        [TestCase("actions", "queryaction", WotBindingDiagnosticCode.UnsupportedOperation)]
        public void UnsupportedPathOperationsDoNotReachTheSession(
            string collection, string operation, WotBindingDiagnosticCode expected)
        {
            var peer = new PathReadPeer(Context(), Translation(new NodeId("Outlet", 2)));
            WotBindingPlan plan = Plan(Registry(peer.Client), collection, operation, "t:Pump/t:Outlet");

            Assert.That(plan.CompiledForms, Is.Empty);
            Assert.That(plan.UnsupportedForms, Has.Length.EqualTo(1));
            WotBindingDiagnostic diagnostic = plan.Diagnostics.Single(d => d.Code == expected);
            Assert.That(diagnostic.Term, Is.EqualTo(operation));
            Assert.That(diagnostic.JsonPointer, Is.EqualTo($"/{collection}/Value/forms/0/op"));
            peer.Client.VerifyNoOtherCalls();
        }

        /// <summary>
        /// A Read-only channel declines Observe without resolving its path or allocating a subscription.
        /// </summary>
        [Test]
        public async Task ReadOnlyPathDeclinesObserveBeforeTranslationAsync()
        {
            var peer = new PathReadPeer(Context(), Translation(new NodeId("Outlet", 2)));
            WotProtocolBinderRegistry registry = Registry(peer.Client);
            WotCompiledForm form = Plan(registry, "properties", "readproperty", "t:Pump/t:Outlet")
                .CompiledForms.Single();
            Assert.That(form.OperationInfo.Method, Is.EqualTo("Read"));
            await using IWotBindingChannel channel = await registry.OpenChannelAsync(form).ConfigureAwait(false);

            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await channel.ObserveAsync(_ => Assert.Fail("Unexpected notification.")).ConfigureAwait(false));

            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadNotSupported));
            Assert.That(error.Message, Is.EqualTo("The selected form does not provide property observation."));
            peer.AssertNoSearch();
            peer.Client.Verify(client => client.AddSubscription(It.IsAny<Subscription>()), Times.Never);
        }

        /// <summary>
        /// Resolving a query against a base without a trailing slash must not discard the last endpoint segment.
        /// </summary>
        [TestCase("?id=s%3DPump", "opc.tcp://localhost:4840/UA/Factory")]
        [TestCase("/?id=s%3DPump", "opc.tcp://localhost:4840")]
        public async Task RelativeTargetQueryKeepsTheSelectedEndpointAsync(string href, string expectedEndpoint)
        {
            var target = new NodeId("Pump", 0);
            var peer = new PathReadPeer(Context(), Translation(target));
            WotProtocolBinderRegistry registry = Registry(peer.Client);
            string document = $$$"""
                {
                  "base":"opc.tcp://localhost:4840/UA/Factory",
                  "@context":{"t":"urn:path:source"},
                  "properties":{"pressure":{
                    "type":"integer","uav:browsePath":"/Objects/t:Pressure",
                    "forms":[{"op":"readproperty","href":"{{{href}}}"}]
                  }}
                }
                """;
            WotBindingPlan plan = registry.Prepare(WotBindingPlanRequest.FromDocument(
                "relative-target", WoTDocumentKindEnum.ThingDescription, Encoding.UTF8.GetBytes(document)));
            WotCompiledForm form = plan.CompiledForms.Single();
            Assert.That(form.Endpoint.BaseUri, Is.EqualTo(expectedEndpoint));
            Assert.That(form.Addressing.Target, Is.EqualTo("s=Pump"));
            await using IWotBindingChannel channel = await registry.OpenChannelAsync(form).ConfigureAwait(false);

            WotReadResult result = await channel.ReadAsync().ConfigureAwait(false);

            peer.AssertTranslation(Ua.ObjectIds.RootFolder,
                new QualifiedName("Objects"), new QualifiedName("Pressure", 2));
            peer.AssertValueRead(result, target);
        }

        /// <summary>
        /// A form can replace a relative path and its anchor, but cannot rebind a path it merely inherits.
        /// Either target selector must agree with the selected route before any attribute is read.
        /// </summary>
        [TestCase(0, "none")]
        [TestCase(1, "none")]
        [TestCase(1, "match")]
        [TestCase(1, "disagree")]
        [TestCase(1, "query-only")]
        [TestCase(1, "query-only-disagrees")]
        [TestCase(1, "href-disagrees")]
        [TestCase(2, "none")]
        [TestCase(2, "match")]
        [TestCase(2, "disagree")]
        [TestCase(2, "query-only")]
        [TestCase(2, "query-only-disagrees")]
        [TestCase(2, "href-disagrees")]
        public async Task FormPathReplacementUsesItsOwnScopeAndChecksTheIdAsync(int index, string identity)
        {
            const string primary = "nsu=urn:path:source;s=PrimaryValue";
            const string alternate = "nsu=urn:path:alternate;s=AlternateValue";
            string document = $$$"""
                {
                  "base":"opc.tcp://localhost:4840/UA/Factory",
                  "@context":{"t":"urn:path:unrelated","uav":"http://opcfoundation.org/UA/WoT-Binding/"},
                  "uav:browsePathAnchor":"nsu=urn:path:unrelated;s=Root",
                  "properties":{"flow":{
                    "@context":{"t":"urn:path:source"},
                    "type":"integer",
                    "uav:browsePathAnchor":"nsu=urn:path:source;s=Primary",
                    "uav:browsePath":"t:Line/t:Outlet",
                    "forms":[
                      {"op":"readproperty","href":"Factory"},
                      {"op":"readproperty","@context":{"t":"urn:path:alternate"},
                       {{{Selectors(primary, alternate)}}}},
                      {"op":"readproperty","@context":{"t":"urn:path:alternate"},
                       "uav:browsePathAnchor":"nsu=urn:path:alternate;s=Spare",
                       "uav:browsePath":"t:Bypass/t:Return",
                       {{{Selectors(alternate, primary)}}}}
                    ]
                  }}
                }
                """;
            ServiceMessageContext context = Context();
            context.NamespaceUris.Append("urn:path:alternate");
            bool replaced = index == 2;
            NodeId target = replaced ? new NodeId("AlternateValue", 3) : new NodeId("PrimaryValue", 2);
            var peer = new PathReadPeer(context, Translation(target));
            WotProtocolBinderRegistry registry = Registry(peer.Client);
            WotBindingPlan plan = registry.Prepare(WotBindingPlanRequest.FromDocument(
                "scoped-flow", WoTDocumentKindEnum.ThingDescription, Encoding.UTF8.GetBytes(document)));
            Assert.That(plan.CompiledForms, Has.Length.EqualTo(3), string.Join("; ", plan.Diagnostics));
            WotCompiledForm form = plan.CompiledForms.Single(f => f.JsonPointer == $"/properties/flow/forms/{index}");
            Assert.That(form.Endpoint.BaseUri, Is.EqualTo("opc.tcp://localhost:4840/UA/Factory"));
            Assert.That(form.Addressing.BrowsePathTarget!.JsonPointer, Is.EqualTo(replaced
                ? "/properties/flow/forms/2/uav:browsePath" : "/properties/flow/uav:browsePath"));
            await using IWotBindingChannel channel = await registry.OpenChannelAsync(form).ConfigureAwait(false);

            WotReadResult result = await channel.ReadAsync().ConfigureAwait(false);

            if (replaced)
            {
                peer.AssertTranslation(new NodeId("Spare", 3),
                    new QualifiedName("Bypass", 3), new QualifiedName("Return", 3));
            }
            else
            {
                peer.AssertTranslation(new NodeId("Primary", 2),
                    new QualifiedName("Line", 2), new QualifiedName("Outlet", 2));
            }
            if (identity is "disagree" or "query-only-disagrees")
            {
                peer.AssertRejected(result, StatusCodes.BadNodeIdInvalid,
                    "The explicit NodeId and browse path identify different Nodes.");
            }
            else if (identity == "href-disagrees")
            {
                peer.AssertRejected(result, StatusCodes.BadNodeIdInvalid,
                    "The href NodeId and browse path identify different Nodes.");
            }
            else
            {
                Assert.That(form.Addressing.Target,
                    Is.EqualTo(identity == "none" ? string.Empty : replaced ? alternate : primary));
                peer.AssertValueRead(result, target);
            }

            string Selectors(string expected, string other)
            {
                if (identity == "none")
                {
                    return "\"href\":\"Factory\"";
                }
                string query = Uri.EscapeDataString(
                    identity is "href-disagrees" or "query-only-disagrees" ? other : expected);
                return identity switch
                {
                    "query-only" or "query-only-disagrees" => $"\"href\":\"?id={query}\"",
                    "disagree" => $"\"href\":\"Factory\",\"uav:id\":\"{other}\"",
                    _ => $"\"href\":\"?id={query}\",\"uav:id\":\"{expected}\""
                };
            }
        }

        /// <summary>
        /// Checks the native selector against a live type table containing a same-name reference in a
        /// different namespace. A missing reference must not be substituted or searched for.
        /// </summary>
        [TestCase("portable")]
        [TestCase("remapped")]
        [TestCase("missing")]
        [TestCase("malformed")]
        [TestCase("empty-reference")]
        [TestCase("wildcard")]
        public async Task CustomInverseExactPathTranslatesWithoutBroadeningAsync(string scenario)
        {
            var context = ServiceMessageContext.CreateEmpty(TelemetryExtensions.InternalOnly__TelemetryHook());
            context.NamespaceUris.Append("urn:other");
            context.NamespaceUris.Append("urn:pump");
            var types = new TypeTable(context.NamespaceUris);
            types.AddReferenceSubtype(new NodeId(7001, 1), NodeId.Null, new QualifiedName("Feeds", 1));
            if (scenario != "missing")
            {
                types.AddReferenceSubtype(new NodeId(9001, 2), NodeId.Null, new QualifiedName("Feeds", 2));
            }
            var target = new NodeId("Speed", 2);
            var peer = new PathReadPeer(context, Translation(target));
            peer.Client.SetupGet(client => client.TypeTree).Returns(types);
            WotProtocolBinderRegistry registry = Registry(peer.Client);
            string path = scenario switch
            {
                "malformed" => "<#!pump:Feeds",
                "empty-reference" => "<#!>pump:Speed",
                "wildcard" => "<#!pump:Feeds>",
                _ => "<#!pump:Feeds>pump:Speed"
            };
            bool portable = scenario == "portable";
            string anchor = portable ? "nsu=urn:pump;s=Pump" : "ns=10;s=Pump";
            string document = $$$"""
                {
                  "@context":{"pump":"urn:pump","10":"urn:pump","uav":"http://opcfoundation.org/UA/WoT-Binding/"},
                  "uav:browsePathAnchor":"{{{anchor}}}",
                  "properties":{"speed":{
                    "type":"integer",
                    "forms":[{"href":"opc.tcp://localhost:4840/UA/Factory",
                              "op":"readproperty","uav:browsePath":"{{{path}}}"}]
                  }}
                }
                """;
            WotBindingPlan plan = registry.Prepare(WotBindingPlanRequest.FromDocument(
                "inverse-reference", WoTDocumentKindEnum.ThingDescription, Encoding.UTF8.GetBytes(document),
                selection: portable ? null : new WotBindingSelectionContext(
                    [], [], WotBindingProcessingMode.PublishedOneZero)));
            if (scenario is "wildcard" or "malformed" or "empty-reference")
            {
                peer.AssertInvalidPath(plan, scenario switch
                {
                    "wildcard" => "Every browse-path step requires a complete target BrowseName.",
                    "empty-reference" => "Reference type name is null in browse path.",
                    _ => "Missing closing '>' for reference type name in browse path."
                });
                return;
            }
            WotCompiledForm form = plan.CompiledForms.Single();
            Assert.That(form.Addressing.Target, Is.Empty);
            Assert.That(form.OperationInfo.Method, Is.EqualTo("Read"));
            await using IWotBindingChannel channel = await registry.OpenChannelAsync(form).ConfigureAwait(false);

            WotReadResult result = await channel.ReadAsync().ConfigureAwait(false);

            if (scenario == "missing")
            {
                peer.AssertRejected(result, StatusCodes.BadReferenceTypeIdInvalid,
                    "The browse-path reference type is unknown to the Session.");
                peer.AssertNoSearch();
                return;
            }
            RelativePathElement step = peer.AssertTranslation(new NodeId("Pump", 2), new QualifiedName("Speed", 2));
            Assert.That(step.ReferenceTypeId, Is.EqualTo(new NodeId(9001, 2)));
            Assert.That(step.IsInverse, Is.True);
            Assert.That(step.IncludeSubtypes, Is.False);
            peer.AssertValueRead(result, target);
        }

        /// <summary>
        /// Records one native route, including the class check separately from the Value read.
        /// </summary>
        private sealed class PathReadPeer
        {
            public PathReadPeer(
                ServiceMessageContext context,
                TranslateBrowsePathsToNodeIdsResponse response,
                NodeClass nodeClass = NodeClass.Variable)
            {
                Client = Session(context);
                Client.Setup(client => client.TranslateBrowsePathsToNodeIdsAsync(
                        It.IsAny<RequestHeader>(), It.IsAny<ArrayOf<BrowsePath>>(), It.IsAny<CancellationToken>()))
                    .Returns((RequestHeader _, ArrayOf<BrowsePath> paths, CancellationToken _) =>
                    {
                        Assert.That(m_path, Is.Null, "Unexpected second translation.");
                        Assert.That(paths, Has.Count.EqualTo(1));
                        m_path = paths[0];
                        return new ValueTask<TranslateBrowsePathsToNodeIdsResponse>(response);
                    });
                Client.Setup(client => client.ReadAsync(
                        It.IsAny<RequestHeader>(), It.IsAny<double>(), It.IsAny<TimestampsToReturn>(),
                        It.IsAny<ArrayOf<ReadValueId>>(), It.IsAny<CancellationToken>()))
                    .Returns((RequestHeader _, double _, TimestampsToReturn timestamps, ArrayOf<ReadValueId> reads,
                        CancellationToken _) =>
                    {
                        Assert.That(m_path, Is.Not.Null, "Read before translation.");
                        Assert.That(reads, Has.Count.EqualTo(1));
                        m_reads.Add(reads[0]);
                        bool metadata = reads[0].AttributeId == Attributes.NodeClass;
                        Assert.That(timestamps,
                            Is.EqualTo(metadata ? TimestampsToReturn.Neither : TimestampsToReturn.Both));
                        return new ValueTask<ReadResponse>(Read(new Variant(metadata ? (int)nodeClass : 731)));
                    });
            }

            public Mock<ISession> Client { get; }

            public RelativePathElement AssertTranslation(NodeId anchor, params QualifiedName[] names)
            {
                AssertNoBrowse();
                Assert.That(m_path, Is.Not.Null);
                Assert.That(m_path!.StartingNode, Is.EqualTo(anchor));
                ArrayOf<RelativePathElement> steps = m_path.RelativePath.Elements;
                Assert.That(steps.ConvertAll(step => step.TargetName).ToArray(), Is.EqualTo(names));
                return steps[^1];
            }

            public void AssertValueRead(WotReadResult result, NodeId target)
            {
                Assert.That(result.Status, Is.EqualTo(StatusCodes.Good), result.Error);
                Assert.That(result.Value.WrappedValue, Is.EqualTo(new Variant(731)));
                Assert.That(m_reads.Select(read => read.AttributeId),
                    Is.EqualTo(new[] { Attributes.NodeClass, Attributes.Value }));
                Assert.That(m_reads.Select(read => read.NodeId), Is.All.EqualTo(target));
            }

            public void AssertRejected(
                WotReadResult result, StatusCode status, string error, NodeId classRead = default)
            {
                Assert.That(result.Status, Is.EqualTo(status));
                Assert.That(result.Error, Is.EqualTo(error));
                Assert.That(result.Value.WrappedValue, Is.EqualTo(Variant.Null));
                if (classRead.IsNull)
                {
                    Assert.That(m_reads, Is.Empty);
                    return;
                }
                Assert.That(m_reads, Has.Count.EqualTo(1));
                Assert.That(m_reads[0].NodeId, Is.EqualTo(classRead));
                Assert.That(m_reads[0].AttributeId, Is.EqualTo(Attributes.NodeClass));
            }

            public void AssertInvalidPath(WotBindingPlan plan, string message)
            {
                Assert.That(plan.CompiledForms, Is.Empty);
                Assert.That(plan.UnsupportedForms, Has.Length.EqualTo(1));
                WotBindingDiagnostic error = plan.Diagnostics.Single(d => d.IsError);
                Assert.That(error.Code, Is.EqualTo(WotBindingDiagnosticCode.InvalidFieldValue));
                Assert.That(error.Term, Is.EqualTo("uav:browsePath"));
                Assert.That(error.Message, Is.EqualTo(message));
                AssertNoSearch();
            }

            public void AssertNoSearch()
            {
                Assert.That(m_path, Is.Null);
                Assert.That(m_reads, Is.Empty);
                AssertNoBrowse();
            }

            private void AssertNoBrowse()
            {
                Client.Verify(client => client.BrowseAsync(
                    It.IsAny<RequestHeader>(), It.IsAny<ViewDescription>(), It.IsAny<uint>(),
                    It.IsAny<ArrayOf<BrowseDescription>>(), It.IsAny<CancellationToken>()), Times.Never);
                Client.Verify(client => client.BrowseNextAsync(
                    It.IsAny<RequestHeader>(), It.IsAny<bool>(), It.IsAny<ArrayOf<ByteString>>(),
                    It.IsAny<CancellationToken>()), Times.Never);
            }

            private readonly System.Collections.Generic.List<ReadValueId> m_reads = [];
            private BrowsePath? m_path;
        }
    }
}
