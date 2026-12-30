// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using Opc.Ua.MigrationAnalyzer.Analyzers;
using Opc.Ua.MigrationAnalyzer.CodeFixer;
using Opc.Ua.MigrationAnalyzer.Tests.Stubs;

namespace Opc.Ua.MigrationAnalyzer.Tests.Analyzers
{
    /// <summary>
    /// Tests for UA0033 (overrides of the removed address space activation virtuals).
    /// </summary>
    [TestFixture]
    public sealed class UA0033Tests
    {
        [SetUp]
        public void SetUp()
        {
            NodeManagerStubs.RequireValueTask();
        }

        private static string Manager(string body, string baseType = "AsyncCustomNodeManager")
        {
            return $$"""
                using System.Collections.Generic;
                using System.Threading;
                using System.Threading.Tasks;
                using Opc.Ua;
                using Opc.Ua.Server;
                class MyManager : {{baseType}}
                {
                {{body}}
                }
                """;
        }

        private static async Task<Diagnostic[]> AnalyzeAsync(string source)
        {
            ImmutableArray<Diagnostic> diagnostics = await AnalyzerHarness.GetAnalyzerDiagnosticsAsync(
                new UA0033RemovedActivationOverrideAnalyzer(), source, NodeManagerStubs.NetFramework);
            return [.. diagnostics.Where(d => d.Id == "UA0033")];
        }

        [TestCase(
            "protected override ValueTask<NodeStateCollection> LoadPredefinedNodesAsync(ISystemContext context, CancellationToken ct) => default;",
            "AddNodes")]
        [TestCase(
            "public override ValueTask CreateAddressSpaceAsync(IDictionary<NodeId, IList<IReference>> externalReferences, CancellationToken ct) => default;",
            "Configure")]
        [TestCase(
            "protected override ValueTask<NodeState> AddBehaviourToPredefinedNodeAsync(ISystemContext context, NodeState node, CancellationToken ct) => default;",
            "OnInstanceOf")]
        [TestCase(
            "protected override ValueTask AddPredefinedNodeAsync(ISystemContext context, NodeState node, object registration, CancellationToken ct) => default;",
            "OnPredefinedNodeAdded")]
        [TestCase(
            "protected override ValueTask AddReverseReferencesAsync(IDictionary<NodeId, IList<IReference>> externalReferences, CancellationToken ct) => default;",
            "publishes")]
        public async Task ReportsOverrideOfRemovedVirtualAsync(string member, string replacement)
        {
            Diagnostic[] diagnostics = await AnalyzeAsync(Manager("    " + member));

            Assert.That(diagnostics, Has.Length.EqualTo(1));
            Assert.That(
                diagnostics[0].GetMessage(System.Globalization.CultureInfo.InvariantCulture),
                Does.Contain(replacement));
        }

        [Test]
        public async Task DoesNotReportOverrideOfAKeptVirtualAsync()
        {
            Diagnostic[] diagnostics = await AnalyzeAsync(Manager("""
                    protected override void OnPredefinedNodeAdded(ISystemContext context, NodeState node) { }
                    protected override void DefineAddressSpace(AddressSpaceDefinitionBuilder definition) { }
                """));

            Assert.That(diagnostics, Is.Empty);
        }

        [Test]
        public async Task DoesNotReportOverrideOfAVirtualTheUserDeclaresAsync()
        {
            string source = Manager(
                """
                    protected override ValueTask<NodeStateCollection> LoadPredefinedNodesAsync(ISystemContext context, CancellationToken ct) => default;
                """,
                "MyBase") +
                """

                abstract class MyBase : AsyncCustomNodeManager
                {
                    protected virtual ValueTask<NodeStateCollection> LoadPredefinedNodesAsync(ISystemContext context, CancellationToken ct) => default;
                }
                """;

            Assert.That(await AnalyzeAsync(source), Is.Empty);
        }

        [Test]
        public async Task DoesNotReportOutsideNodeManagersAsync()
        {
            const string source = """
                using System.Threading;
                using System.Threading.Tasks;
                using Opc.Ua;
                abstract class Base { protected virtual ValueTask<NodeStateCollection> LoadPredefinedNodesAsync(ISystemContext context, CancellationToken ct) => default; }
                class Derived : Base { protected override ValueTask<NodeStateCollection> LoadPredefinedNodesAsync(ISystemContext context, CancellationToken ct) => default; }
                class Other { public override string ToString() => "x"; }
                """;

            Assert.That(await AnalyzeAsync(source), Is.Empty);
        }

        [Test]
        public async Task FixMovesReturnedNodesToDefineAddressSpaceAsync()
        {
            string source = Manager("""
                    protected override ValueTask<NodeStateCollection> LoadPredefinedNodesAsync(
                        ISystemContext context,
                        CancellationToken cancellationToken = default)
                    {
                        return new ValueTask<NodeStateCollection>(Build(context));
                    }

                    static NodeStateCollection Build(ISystemContext context) => new NodeStateCollection();
                """);
            string expected = Manager("""
                    protected override void DefineAddressSpace(AddressSpaceDefinitionBuilder definition)
                    {
                        base.DefineAddressSpace(definition);
                        definition.AddNodes(context => Build(context));
                    }

                    static NodeStateCollection Build(ISystemContext context) => new NodeStateCollection();
                """);

            string actual = await AnalyzerHarness.ApplyFixAsync(
                new UA0033RemovedActivationOverrideAnalyzer(),
                new UA0033LoadPredefinedNodesCodeFix(),
                source,
                NodeManagerStubs.NetFramework);

            Assert.That(actual, Is.EqualTo(expected));
        }

        [Test]
        public async Task FixUnwrapsFromResultAsync()
        {
            string source = Manager("""
                    protected override ValueTask<NodeStateCollection> LoadPredefinedNodesAsync(ISystemContext ctx, CancellationToken ct) =>
                        ValueTask.FromResult(new NodeStateCollection());
                """);
            string expected = Manager("""
                    protected override void DefineAddressSpace(AddressSpaceDefinitionBuilder definition)
                    {
                        base.DefineAddressSpace(definition);
                        definition.AddNodes(ctx => new NodeStateCollection());
                    }
                """);

            string actual = await AnalyzerHarness.ApplyFixAsync(
                new UA0033RemovedActivationOverrideAnalyzer(),
                new UA0033LoadPredefinedNodesCodeFix(),
                source,
                NodeManagerStubs.NetFramework);

            Assert.That(actual, Is.EqualTo(expected));
        }

        [Test]
        public async Task FixNamesTheBuilderApartFromTheMovedIdentifiersAsync()
        {
            string source = Manager("""
                    readonly NodeStateCollection definition = new NodeStateCollection();

                    protected override ValueTask<NodeStateCollection> LoadPredefinedNodesAsync(ISystemContext context, CancellationToken ct) =>
                        new ValueTask<NodeStateCollection>(definition);
                """);
            string expected = Manager("""
                    readonly NodeStateCollection definition = new NodeStateCollection();

                    protected override void DefineAddressSpace(AddressSpaceDefinitionBuilder definition1)
                    {
                        base.DefineAddressSpace(definition1);
                        definition1.AddNodes(context => definition);
                    }
                """);

            string actual = await AnalyzerHarness.ApplyFixAsync(
                new UA0033RemovedActivationOverrideAnalyzer(),
                new UA0033LoadPredefinedNodesCodeFix(),
                source,
                NodeManagerStubs.NetFramework);

            Assert.That(actual, Is.EqualTo(expected));
        }

        [Test]
        public async Task FixKeepsAnEscapedContextNameAsync()
        {
            string source = Manager("""
                    protected override ValueTask<NodeStateCollection> LoadPredefinedNodesAsync(ISystemContext @event, CancellationToken ct) =>
                        new ValueTask<NodeStateCollection>(new NodeStateCollection());
                """);
            string expected = Manager("""
                    protected override void DefineAddressSpace(AddressSpaceDefinitionBuilder definition)
                    {
                        base.DefineAddressSpace(definition);
                        definition.AddNodes(@event => new NodeStateCollection());
                    }
                """);

            string actual = await AnalyzerHarness.ApplyFixAsync(
                new UA0033RemovedActivationOverrideAnalyzer(),
                new UA0033LoadPredefinedNodesCodeFix(),
                source,
                NodeManagerStubs.NetFramework);

            Assert.That(actual, Is.EqualTo(expected));
        }

        [Test]
        public async Task NoFixForAFromResultOfAnotherTypeAsync()
        {
            string source = Manager("""
                    readonly Factory factory = new Factory();

                    protected override ValueTask<NodeStateCollection> LoadPredefinedNodesAsync(ISystemContext context, CancellationToken ct) =>
                        factory.FromResult(new NodeStateCollection());
                """) +
                """

                class Factory
                {
                    public ValueTask<NodeStateCollection> FromResult(NodeStateCollection nodes) => new ValueTask<NodeStateCollection>(nodes);
                }
                """;

            string actual = await AnalyzerHarness.ApplyFixAsync(
                new UA0033RemovedActivationOverrideAnalyzer(),
                new UA0033LoadPredefinedNodesCodeFix(),
                source,
                NodeManagerStubs.NetFramework);

            Assert.That(actual, Is.EqualTo(source));
        }

        [Test]
        public async Task NoFixWhenAnotherPartDeclaresDefineAddressSpaceAsync()
        {
            const string source = """
                using System.Threading;
                using System.Threading.Tasks;
                using Opc.Ua;
                using Opc.Ua.Server;
                partial class MyManager : AsyncCustomNodeManager
                {
                    protected override ValueTask<NodeStateCollection> LoadPredefinedNodesAsync(ISystemContext context, CancellationToken ct) =>
                        new ValueTask<NodeStateCollection>(new NodeStateCollection());
                }
                partial class MyManager
                {
                    protected override void DefineAddressSpace(AddressSpaceDefinitionBuilder definition) { }
                }
                """;

            string actual = await AnalyzerHarness.ApplyFixAsync(
                new UA0033RemovedActivationOverrideAnalyzer(),
                new UA0033LoadPredefinedNodesCodeFix(),
                source,
                NodeManagerStubs.NetFramework);

            Assert.That(actual, Is.EqualTo(source));
        }

        [TestCase("return new ValueTask<NodeStateCollection>(LoadAsync(context));")]
        [TestCase("return new ValueTask<NodeStateCollection>(Build(ct));")]
        [TestCase("var nodes = new NodeStateCollection(); return new ValueTask<NodeStateCollection>(nodes);")]
        public async Task NoFixWhenTheOverrideDoesMoreThanReturnNodesAsync(string body)
        {
            string source = Manager($$"""
                    protected override ValueTask<NodeStateCollection> LoadPredefinedNodesAsync(ISystemContext context, CancellationToken ct)
                    {
                        {{body}}
                    }

                    static NodeStateCollection Build(CancellationToken ct) => new NodeStateCollection();
                    static Task<NodeStateCollection> LoadAsync(ISystemContext context) => Task.FromResult(new NodeStateCollection());
                """);

            string actual = await AnalyzerHarness.ApplyFixAsync(
                new UA0033RemovedActivationOverrideAnalyzer(),
                new UA0033LoadPredefinedNodesCodeFix(),
                source,
                NodeManagerStubs.NetFramework);

            Assert.That(actual, Is.EqualTo(source));
        }
    }
}
