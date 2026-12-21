// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.MigrationAnalyzer.Tests.Stubs
{
    /// <summary>
    /// A minimal model of the 2.1 node manager API (<c>AsyncCustomNodeManager</c>, the
    /// address space editor and the obsolete helpers) for the UA0032-UA0034 tests.
    /// </summary>
    public static class NodeManagerStubs
    {
        private const string kTemplate = """
            #nullable disable
            using System;
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;

            namespace Opc.Ua
            {
                public class NodeId { }
                public class QualifiedName { }
                public interface ISystemContext { }
                public interface IReference { }
                public class NodeState { public NodeId NodeId { get; set; } }
                public class BaseInstanceState : NodeState { }
                public class NodeStateCollection : List<NodeState> { }
            }

            namespace Opc.Ua.Server
            {
                public class ServerSystemContext : ISystemContext { }
                public enum NodeIdAssignment { Preserve, Assign }
                public sealed class AddNodeOptions
                {
                    public NodeId ParentId { get; set; }
                    public NodeIdAssignment NodeIds { get; set; }
                    public bool? EmitModelChange { get; set; }
                }
                public sealed class RemoveNodeOptions { public bool? EmitModelChange { get; set; } }
                public sealed class ReplaceInstanceOptions
                {
                    public IReadOnlyDictionary<QualifiedName, NodeId> NewChildNodeIds { get; set; }
                    public Action<BaseInstanceState> OnReplaced { get; set; }
                }
                public interface IAddressSpaceEditor
                {
                    ValueTask<NodeState> AddNodeAsync(NodeState node, AddNodeOptions options, CancellationToken cancellationToken = default);
                    NodeState AddNode(NodeState node, AddNodeOptions options = null);
                    ValueTask<NodeId> CreateInstanceAsync(NodeId parentId, NodeId referenceTypeId, QualifiedName browseName, BaseInstanceState instance, CancellationToken cancellationToken = default);
                    ValueTask<bool> RemoveNodeAsync(NodeId nodeId, CancellationToken cancellationToken = default);
                    ValueTask<bool> RemoveNodeAsync(NodeId nodeId, RemoveNodeOptions options, CancellationToken cancellationToken = default);
                    ValueTask<BaseInstanceState> ReplaceInstanceAsync(BaseInstanceState existing, BaseInstanceState replacement, ReplaceInstanceOptions options = null, CancellationToken cancellationToken = default);
                }
                public class AddressSpaceDefinitionBuilder
                {
                    public AddressSpaceDefinitionBuilder AddNodes(Func<ISystemContext, NodeStateCollection> factory) => this;
                }
                public interface IAsyncNodeManager { }
                public class AsyncCustomNodeManager : IAsyncNodeManager
                {
                    public IAddressSpaceEditor AddressSpace => null;
                    public ServerSystemContext SystemContext => null;
                    protected virtual void DefineAddressSpace(AddressSpaceDefinitionBuilder definition) { }
                    public ValueTask CreateAddressSpaceAsync(IDictionary<NodeId, IList<IReference>> externalReferences, CancellationToken ct = default) => default;
                    protected virtual void OnPredefinedNodeAdded(ISystemContext context, NodeState node) { }
                    [OBSOLETE] public ValueTask AddPredefinedNodeAsync(NodeState node, CancellationToken ct = default) => default;
                    [OBSOLETE] public void AddNode(NodeState node) { }
                    [OBSOLETE] public ValueTask<NodeId> AddNodeAsync(ServerSystemContext context, NodeId parentId, BaseInstanceState instance, CancellationToken ct = default) => default;
                    [OBSOLETE] public ValueTask<NodeId> CreateNodeAsync(ServerSystemContext context, NodeId parentId, NodeId referenceTypeId, QualifiedName browseName, BaseInstanceState instance, CancellationToken ct = default) => default;
                    [OBSOLETE] public ValueTask<bool> DeleteNodeAsync(ServerSystemContext context, NodeId nodeId, CancellationToken ct = default) => default;
                    [OBSOLETE] public ValueTask<bool> DeleteNodeAsync(ServerSystemContext context, NodeId nodeId, bool emitModelChange, CancellationToken ct) => default;
                    [OBSOLETE] public ValueTask<BaseInstanceState> ReplacePredefinedInstanceSubtypeAsync(ISystemContext context, BaseInstanceState existingNode, BaseInstanceState newInstance, IReadOnlyDictionary<QualifiedName, NodeId> newChildNodeIds = null, Action<BaseInstanceState> onReplaced = null, CancellationToken ct = default) => default;
                    [OBSOLETE] public ValueTask AddReferenceFromNodeAsync(NodeState target, NodeId sourceId, NodeId referenceTypeId, bool isInverse, CancellationToken ct = default) => default;
                    public virtual IEnumerable<string> NamespaceUris { get => null; [OBSOLETE] protected set { } }
                }
            }
            """;

        /// <summary>
        /// The API as the .NET Framework build of Opc.Ua.Server exposes it: the obsolete
        /// helpers carry no DiagnosticId, so the compiler reports CS0618 and the analyzer UA0032.
        /// </summary>
        public static string NetFramework { get; } = WithObsolete("[Obsolete(\"Use AddressSpace.\")]");

        /// <summary>
        /// The API as the .NET 5+ build of Opc.Ua.Server exposes it: the compiler reports UA0032.
        /// </summary>
        public static string Net { get; } = WithObsolete("[Obsolete(\"Use AddressSpace.\", DiagnosticId = \"UA0032\")]");

        /// <summary>
        /// True when the runtime's <see cref="ObsoleteAttribute"/> has a DiagnosticId, which
        /// <see cref="Net"/> needs to compile.
        /// </summary>
        public static bool SupportsDiagnosticId => typeof(ObsoleteAttribute).GetProperty("DiagnosticId") != null;

        /// <summary>
        /// Ignores the calling test when the reference assemblies of the harness lack
        /// <c>ValueTask</c>, which the stubs use (.NET Framework keeps it in a package).
        /// </summary>
        private static string WithObsolete(string attribute)
        {
            return string.Join(attribute, kTemplate.Split(["[OBSOLETE]"], StringSplitOptions.None));
        }

        public static void RequireValueTask()
        {
            if (typeof(object).Assembly.GetType("System.Threading.Tasks.ValueTask") == null)
            {
                NUnit.Framework.Assert.Ignore("The harness references no ValueTask on this runtime.");
            }
        }
    }
}
