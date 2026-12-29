// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using Opc.Ua.MigrationAnalyzer.Analyzers;
using Opc.Ua.MigrationAnalyzer.Tests.Stubs;

namespace Opc.Ua.MigrationAnalyzer.Tests.Analyzers
{
    /// <summary>
    /// Tests for UA0034 (calls of removed address space helpers without a forwarder).
    /// </summary>
    [TestFixture]
    public sealed class UA0034Tests
    {
        [SetUp]
        public void SetUp()
        {
            NodeManagerStubs.RequireValueTask();
        }

        private static string Source(string body)
        {
            return $$"""
                using System.Collections.Generic;
                using System.Threading;
                using System.Threading.Tasks;
                using Opc.Ua;
                using Opc.Ua.Server;
                class MyManager : AsyncCustomNodeManager
                {
                {{body}}
                }
                """;
        }

        private static async Task<Diagnostic[]> AnalyzeAsync(string source)
        {
            ImmutableArray<Diagnostic> diagnostics = await AnalyzerHarness.GetAnalyzerDiagnosticsAsync(
                new UA0034RemovedAddressSpaceHelperAnalyzer(), source, NodeManagerStubs.NetFramework);
            return [.. diagnostics.Where(d => d.Id == "UA0034")];
        }

        [TestCase("await LoadPredefinedNodesAsync(SystemContext, typeof(MyManager).Assembly, \"x.xml\", ext);", "AddNodeSetResource")]
        [TestCase("await AddPredefinedNodeAsync(SystemContext, node, ext);", "activation.Editor.AddNodeAsync")]
        [TestCase("await AddReverseReferencesAsync(ext);", "Remove the call")]
        [TestCase("AddExternalReference(node.NodeId, node.NodeId, false, node.NodeId, ext);", "AddReferenceAsync")]
        [TestCase("await this.RemovePredefinedNodeAsync(SystemContext, node, null);", "RemoveNodeAsync")]
        [TestCase("await SealConfigurationAsync(default);", "seals")]
        [TestCase("this?.AddReverseReferencesAsync(ext);", "Remove the call")]
        public async Task ReportsCallOfRemovedHelperAsync(string statement, string replacement)
        {
            string source = Source($$"""
                    async Task M(NodeState node, IDictionary<NodeId, IList<IReference>> ext)
                    {
                        {{statement}}
                    }
                """);

            Diagnostic[] diagnostics = await AnalyzeAsync(source);

            Assert.That(diagnostics, Has.Length.EqualTo(1), statement);
            Assert.That(
                diagnostics[0].GetMessage(System.Globalization.CultureInfo.InvariantCulture),
                Does.Contain(replacement));
        }

        [TestCase("manager.AddNode(node)")]
        [TestCase("manager?.AddNode(node)")]
        [TestCase("holder?.Manager?.AddNode(node)")]
        [TestCase("holder?.Manager.AddNode(node)")]
        public async Task ReportsRemovedInterfaceAddNodeAsync(string call)
        {
            string source = $$"""
                using Opc.Ua;
                using Opc.Ua.Server;
                class Holder { public IAsyncNodeManager Manager { get; set; } }
                static class C
                {
                    static void M(IAsyncNodeManager manager, Holder holder, NodeState node) => {{call}};
                }
                """;

            Diagnostic[] diagnostics = await AnalyzeAsync(source);

            Assert.That(diagnostics, Has.Length.EqualTo(1));
            Assert.That(
                diagnostics[0].GetMessage(System.Globalization.CultureInfo.InvariantCulture),
                Does.Contain("IAddressSpaceEditorProvider"));
        }

        [Test]
        public async Task DoesNotReportAMethodTheUserDeclaresAsync()
        {
            string source = Source("""
                    ValueTask AddReverseReferencesAsync(IDictionary<NodeId, IList<IReference>> ext) => default;
                    async Task M(IDictionary<NodeId, IList<IReference>> ext) => await AddReverseReferencesAsync(ext);
                """);

            Assert.That(await AnalyzeAsync(source), Is.Empty);
        }

        [Test]
        public async Task DoesNotReportShimsOrOtherTypesAsync()
        {
            string source = Source("""
                    async Task M(NodeState node, Other other)
                    {
                        await AddPredefinedNodeAsync(node);
                        AddNode(node);
                        other.LoadPredefinedNodesAsync();
                        other?.LoadPredefinedNodesAsync();
                    }
                """) +
                """

                class Other { }
                """;

            Assert.That(await AnalyzeAsync(source), Is.Empty);
        }
    }
}
