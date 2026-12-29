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
    /// Tests for UA0032 (obsolete address space helpers of AsyncCustomNodeManager).
    /// </summary>
    [TestFixture]
    public sealed class UA0032Tests
    {
        [SetUp]
        public void SetUp()
        {
            NodeManagerStubs.RequireValueTask();
        }

        private static string Manager(string body)
        {
            return $$"""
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

        private static Task<string> FixAsync(string source)
        {
            return AnalyzerHarness.ApplyFixAsync(
                new UA0032ObsoleteAddressSpaceHelperAnalyzer(),
                new UA0032ObsoleteAddressSpaceHelperCodeFix(),
                source,
                NodeManagerStubs.NetFramework);
        }

        [Test]
        public async Task ReportsCallOfObsoleteHelperWithoutDiagnosticIdAsync()
        {
            string source = Manager("""
                    async Task M(NodeState node) => await AddPredefinedNodeAsync(node);
                """);

            ImmutableArray<Diagnostic> diagnostics = await AnalyzerHarness.GetAnalyzerDiagnosticsAsync(
                new UA0032ObsoleteAddressSpaceHelperAnalyzer(), source, NodeManagerStubs.NetFramework);

            Diagnostic diagnostic = diagnostics.Single(d => d.Id == "UA0032");
            Assert.That(
                diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture),
                Does.Contain("AddPredefinedNodeAsync").And.Contain("EmitModelChange = false"));
        }

        [Test]
        public async Task ReportsNamespaceUrisSetterAsync()
        {
            string source = Manager("""
                    MyManager() { NamespaceUris = new[] { "urn:a" }; }
                """);

            ImmutableArray<Diagnostic> diagnostics = await AnalyzerHarness.GetAnalyzerDiagnosticsAsync(
                new UA0032ObsoleteAddressSpaceHelperAnalyzer(), source, NodeManagerStubs.NetFramework);

            Assert.That(diagnostics.Count(d => d.Id == "UA0032"), Is.EqualTo(1));
        }

        [Test]
        public async Task DoesNotReportWhenTheCompilerReportsTheDiagnosticIdAsync()
        {
            if (!NodeManagerStubs.SupportsDiagnosticId)
            {
                Assert.Ignore("ObsoleteAttribute.DiagnosticId needs .NET 5 or later.");
            }
            string source = Manager("""
                    async Task M(NodeState node) => await AddPredefinedNodeAsync(node);
                """);

            ImmutableArray<Diagnostic> diagnostics = await AnalyzerHarness.GetAnalyzerDiagnosticsAsync(
                new UA0032ObsoleteAddressSpaceHelperAnalyzer(), source, NodeManagerStubs.Net);
            Diagnostic[] compiler = [.. AnalyzerHarness.Compile(source, NodeManagerStubs.Net).GetDiagnostics()
                .Where(d => d.Id == "UA0032")];

            Assert.That(diagnostics, Is.Empty);
            Assert.That(compiler, Has.Length.EqualTo(1));
        }

        [Test]
        public async Task DoesNotReportInsideObsoleteMemberAsync()
        {
            string source = Manager("""
                    [System.Obsolete("legacy")]
                    async Task M(NodeState node) => await AddPredefinedNodeAsync(node);
                """);

            ImmutableArray<Diagnostic> diagnostics = await AnalyzerHarness.GetAnalyzerDiagnosticsAsync(
                new UA0032ObsoleteAddressSpaceHelperAnalyzer(), source, NodeManagerStubs.NetFramework);

            Assert.That(diagnostics, Is.Empty);
        }

        [Test]
        public async Task DoesNotReportTheEditorAsync()
        {
            string source = Manager("""
                    async Task M(NodeState node) => await AddressSpace.AddNodeAsync(node, new AddNodeOptions());
                """);

            ImmutableArray<Diagnostic> diagnostics = await AnalyzerHarness.GetAnalyzerDiagnosticsAsync(
                new UA0032ObsoleteAddressSpaceHelperAnalyzer(), source, NodeManagerStubs.NetFramework);

            Assert.That(diagnostics, Is.Empty);
        }

        [Test]
        public async Task FixRewritesAddPredefinedNodeAsyncWithoutModelChangeAsync()
        {
            string source = Manager("""
                    async Task M(NodeState node, CancellationToken ct)
                    {
                        await AddPredefinedNodeAsync(node, ct).ConfigureAwait(false);
                    }
                """);
            string expected = Manager("""
                    async Task M(NodeState node, CancellationToken ct)
                    {
                        await AddressSpace.AddNodeAsync(node, new AddNodeOptions { EmitModelChange = false }, ct).ConfigureAwait(false);
                    }
                """);

            Assert.That(await FixAsync(source), Is.EqualTo(expected));
        }

        [Test]
        public async Task FixRewritesSynchronousAddNodeOnAReceiverAsync()
        {
            string source = Manager("""
                    static void M(MyManager manager, NodeState node) => manager.AddNode(node);
                """);
            string expected = Manager("""
                    static void M(MyManager manager, NodeState node) => manager.AddressSpace.AddNode(node, new AddNodeOptions { EmitModelChange = false });
                """);

            Assert.That(await FixAsync(source), Is.EqualTo(expected));
        }

        [Test]
        public async Task FixReadsTheNodeIdOfAnAwaitedAddNodeAsyncAsync()
        {
            string source = Manager("""
                    async Task<NodeId> M(NodeId parent, BaseInstanceState instance, CancellationToken ct)
                    {
                        NodeId id = await AddNodeAsync(SystemContext, parent, instance, ct).ConfigureAwait(false);
                        return id;
                    }
                """);
            string expected = Manager("""
                    async Task<NodeId> M(NodeId parent, BaseInstanceState instance, CancellationToken ct)
                    {
                        NodeId id = (await AddressSpace.AddNodeAsync(instance, new AddNodeOptions { ParentId = parent, NodeIds = NodeIdAssignment.Assign }, ct).ConfigureAwait(false)).NodeId;
                        return id;
                    }
                """);

            Assert.That(await FixAsync(source), Is.EqualTo(expected));
        }

        [Test]
        public async Task FixKeepsADiscardedAddNodeAsyncAsync()
        {
            string source = Manager("""
                    async Task M(NodeId parent, BaseInstanceState instance)
                    {
                        await AddNodeAsync(SystemContext, parent, instance);
                    }
                """);
            string expected = Manager("""
                    async Task M(NodeId parent, BaseInstanceState instance)
                    {
                        await AddressSpace.AddNodeAsync(instance, new AddNodeOptions { ParentId = parent, NodeIds = NodeIdAssignment.Assign });
                    }
                """);

            Assert.That(await FixAsync(source), Is.EqualTo(expected));
        }

        [Test]
        public async Task FixDropsTheContextOfCreateNodeAsyncAsync()
        {
            string source = Manager("""
                    ValueTask<NodeId> M(NodeId p, NodeId r, QualifiedName b, BaseInstanceState i) =>
                        CreateNodeAsync(SystemContext, p, r, b, i);
                """);
            string expected = Manager("""
                    ValueTask<NodeId> M(NodeId p, NodeId r, QualifiedName b, BaseInstanceState i) =>
                        AddressSpace.CreateInstanceAsync(p, r, b, i);
                """);

            Assert.That(await FixAsync(source), Is.EqualTo(expected));
        }

        [Test]
        public async Task FixKeepsTheModelChangeChoiceOfDeleteNodeAsyncAsync()
        {
            string source = Manager("""
                    ValueTask<bool> M(NodeId id, CancellationToken ct) => DeleteNodeAsync(SystemContext, id, false, ct);
                """);
            string expected = Manager("""
                    ValueTask<bool> M(NodeId id, CancellationToken ct) => AddressSpace.RemoveNodeAsync(id, new RemoveNodeOptions { EmitModelChange = false }, ct);
                """);

            Assert.That(await FixAsync(source), Is.EqualTo(expected));
        }

        [Test]
        public async Task FixRewritesDeleteNodeAsyncAsync()
        {
            string source = Manager("""
                    ValueTask<bool> M(NodeId id) => DeleteNodeAsync(SystemContext, id);
                """);
            string expected = Manager("""
                    ValueTask<bool> M(NodeId id) => AddressSpace.RemoveNodeAsync(id);
                """);

            Assert.That(await FixAsync(source), Is.EqualTo(expected));
        }

        [Test]
        public async Task FixMovesTheReplaceArgumentsIntoOptionsAsync()
        {
            string source = Manager("""
                    ValueTask<BaseInstanceState> M(BaseInstanceState e, BaseInstanceState r) =>
                        ReplacePredefinedInstanceSubtypeAsync(SystemContext, e, r, null, x => { });
                """);
            string expected = Manager("""
                    ValueTask<BaseInstanceState> M(BaseInstanceState e, BaseInstanceState r) =>
                        AddressSpace.ReplaceInstanceAsync(e, r, new ReplaceInstanceOptions { OnReplaced = x => { } });
                """);

            Assert.That(await FixAsync(source), Is.EqualTo(expected));
        }

        private static void AssertCompiles(string source)
        {
            Diagnostic[] errors = [.. AnalyzerHarness.Compile(source, NodeManagerStubs.NetFramework).GetDiagnostics()
                .Where(d => d.Severity == DiagnosticSeverity.Error)];
            Assert.That(errors, Is.Empty, source);
        }

        [Test]
        public async Task FixQualifiesTheEditorWhenALocalNameShadowsItAsync()
        {
            string source = Manager("""
                    void M(IAddressSpaceEditor AddressSpace, NodeState node) { AddNode(node); }
                """);
            string expected = Manager("""
                    void M(IAddressSpaceEditor AddressSpace, NodeState node) { this.AddressSpace.AddNode(node, new AddNodeOptions { EmitModelChange = false }); }
                """);

            string actual = await FixAsync(source);

            Assert.That(actual, Is.EqualTo(expected));
            AssertCompiles(actual);
        }

        [TestCase("", "this")]
        [TestCase("manager.", "manager")]
        public async Task FixReadsTheEditorPastAMemberThatHidesItAsync(string qualifier, string receiver)
        {
            string source = Manager($$"""
                    new string AddressSpace = "";
                    void M(MyManager manager, NodeState node) { {{qualifier}}AddNode(node); }
                """);
            string expected = Manager($$"""
                    new string AddressSpace = "";
                    void M(MyManager manager, NodeState node) { ((AsyncCustomNodeManager){{receiver}}).AddressSpace.AddNode(node, new AddNodeOptions { EmitModelChange = false }); }
                """);

            string actual = await FixAsync(source);

            Assert.That(actual, Is.EqualTo(expected));
            AssertCompiles(actual);
        }

        [Test]
        public async Task FixNamesTheCancellationTokenOfDeleteNodeAsyncAsync()
        {
            string source = Manager("""
                    ValueTask<bool> M(NodeId id) => DeleteNodeAsync(SystemContext, id, default);
                """);
            string expected = Manager("""
                    ValueTask<bool> M(NodeId id) => AddressSpace.RemoveNodeAsync(id, cancellationToken: default);
                """);

            string actual = await FixAsync(source);

            Assert.That(actual, Is.EqualTo(expected));
            AssertCompiles(actual);
        }

        [Test]
        public async Task FixKeepsTheEvaluationOrderOfTheAddNodeAsyncArgumentsAsync()
        {
            string source = Manager("""
                    async Task M(NodeId[] ids, BaseInstanceState[] instances, int index)
                    {
                        await AddNodeAsync(SystemContext, ids[index++], instances[index]);
                    }
                """);
            string expected = Manager("""
                    async Task M(NodeId[] ids, BaseInstanceState[] instances, int index)
                    {
                        await AddressSpace.AddNodeAsync(options: new AddNodeOptions { ParentId = ids[index++], NodeIds = NodeIdAssignment.Assign }, node: instances[index]);
                    }
                """);

            string actual = await FixAsync(source);

            Assert.That(actual, Is.EqualTo(expected));
            AssertCompiles(actual);
        }

        [TestCase("CurrentParent", "NextInstance")]
        [TestCase("this.CurrentParent", "instance")]
        [TestCase("parent", "NextInstance")]
        public async Task FixKeepsTheEvaluationOrderOfPropertyGettersAsync(string parent, string instance)
        {
            const string members = """
                    private int m_index;
                    NodeId CurrentParent => new NodeId((uint)m_index++);
                    BaseInstanceState NextInstance { get { m_index++; return null; } }
                """;
            string source = Manager(members +
                $$"""

                    async Task M(NodeId parent, BaseInstanceState instance)
                    {
                        await AddNodeAsync(SystemContext, {{parent}}, {{instance}});
                    }
                """);
            string arguments =
                $"options: new AddNodeOptions {{ ParentId = {parent}, NodeIds = NodeIdAssignment.Assign }}, " +
                $"node: {instance}";
            string expected = Manager(members +
                $$"""

                    async Task M(NodeId parent, BaseInstanceState instance)
                    {
                        await AddressSpace.AddNodeAsync({{arguments}});
                    }
                """);

            Assert.That(await FixAsync(source), Is.EqualTo(expected));
        }

        [Test]
        public async Task FixReordersFieldsWithoutNamingTheArgumentsAsync()
        {
            const string members = """
                    private NodeId m_p;
                    private BaseInstanceState m_i;
                """;
            string source = Manager(members +
                """

                    async Task M()
                    {
                        await AddNodeAsync(SystemContext, this.m_p, m_i);
                    }
                """);
            string expected = Manager(members +
                """

                    async Task M()
                    {
                        await AddressSpace.AddNodeAsync(m_i, new AddNodeOptions { ParentId = this.m_p, NodeIds = NodeIdAssignment.Assign });
                    }
                """);

            Assert.That(await FixAsync(source), Is.EqualTo(expected));
        }

        [Test]
        public async Task FixKeepsTheContextOfTheReceiverAsync()
        {
            string source = Manager("""
                    static ValueTask<NodeId> M(MyManager m, NodeId p, NodeId r, QualifiedName b, BaseInstanceState i) =>
                        m.CreateNodeAsync(m.SystemContext, p, r, b, i);
                """);
            string expected = Manager("""
                    static ValueTask<NodeId> M(MyManager m, NodeId p, NodeId r, QualifiedName b, BaseInstanceState i) =>
                        m.AddressSpace.CreateInstanceAsync(p, r, b, i);
                """);

            Assert.That(await FixAsync(source), Is.EqualTo(expected));
        }

        [TestCase("""
                ValueTask<NodeId> M(ServerSystemContext c, NodeId p, NodeId r, QualifiedName b, BaseInstanceState i) =>
                    CreateNodeAsync(c, p, r, b, i);
            """)]
        [TestCase("""
                static ValueTask<NodeId> M(MyManager m, MyManager n, NodeId p, NodeId r, QualifiedName b, BaseInstanceState i) =>
                    m.CreateNodeAsync(n.SystemContext, p, r, b, i);
            """)]
        [TestCase("""
                ValueTask<BaseInstanceState> M(ISystemContext c, BaseInstanceState e, BaseInstanceState r) =>
                    ReplacePredefinedInstanceSubtypeAsync(c, e, r);
            """)]
        public async Task NoFixWhenAnotherContextIsPassedAsync(string member)
        {
            string source = Manager(member);

            Assert.That(await FixAsync(source), Is.EqualTo(source));
        }

        [TestCase("DeleteNodeAsync(NextContext(), id)")]
        [TestCase("DeleteNodeAsync(NextContext(), id, false, default)")]
        [TestCase("AddNodeAsync(NextContext(), id, instance)")]
        [TestCase("AddNodeAsync(CurrentContext, id, instance)")]
        public async Task NoFixWhenDroppingTheContextDropsASideEffectAsync(string call)
        {
            string source = Manager($$"""
                    ServerSystemContext NextContext() => null;
                    ServerSystemContext CurrentContext => null;

                    async Task M(NodeId id, BaseInstanceState instance)
                    {
                        await {{call}};
                    }
                """);

            Assert.That(await FixAsync(source), Is.EqualTo(source));
        }

        [Test]
        public async Task FixDropsAContextWithoutASideEffectAsync()
        {
            string source = Manager("""
                    ValueTask<bool> M(ServerSystemContext c, NodeId id) => DeleteNodeAsync(c, id);
                """);
            string expected = Manager("""
                    ValueTask<bool> M(ServerSystemContext c, NodeId id) => AddressSpace.RemoveNodeAsync(id);
                """);

            Assert.That(await FixAsync(source), Is.EqualTo(expected));
        }

        [Test]
        public async Task NoFixForAReturnedAddPredefinedNodeAsyncTaskAsync()
        {
            string source = Manager("""
                    ValueTask M(NodeState node) => AddPredefinedNodeAsync(node);
                """);

            Assert.That(await FixAsync(source), Is.EqualTo(source));
        }

        [Test]
        public async Task NoFixForReferenceHelpersAsync()
        {
            string source = Manager("""
                    ValueTask M(NodeState target, NodeId source, NodeId type) =>
                        AddReferenceFromNodeAsync(target, source, type, false);
                """);

            Assert.That(await FixAsync(source), Is.EqualTo(source));
        }

        [Test]
        public async Task FixAppliesToTheCompilerDiagnosticAsync()
        {
            if (!NodeManagerStubs.SupportsDiagnosticId)
            {
                Assert.Ignore("ObsoleteAttribute.DiagnosticId needs .NET 5 or later.");
            }
            string source = Manager("""
                    ValueTask<bool> M(NodeId id) => DeleteNodeAsync(SystemContext, id);
                """);
            string expected = Manager("""
                    ValueTask<bool> M(NodeId id) => AddressSpace.RemoveNodeAsync(id);
                """);

            string actual = await AnalyzerHarness.ApplyCompilerFixAsync(
                "UA0032",
                new UA0032ObsoleteAddressSpaceHelperCodeFix(),
                source,
                NodeManagerStubs.Net);

            Assert.That(actual, Is.EqualTo(expected));
        }
    }
}
