// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using Opc.Ua.Schema.Model;
using Opc.Ua.Tests;

namespace Opc.Ua.SourceGeneration
{
    /// <summary>
    /// The nodes of a model must be the same in both formats of
    /// <see cref="NodeStateFormat"/>. The tests generate and compile a model in
    /// both, then compare the predefined nodes and the result of every factory.
    /// </summary>
    [TestFixture]
    [Category("SourceGeneration")]
    public sealed class NodeStateFormatTests
    {
        [OneTimeSetUp]
        public void OneTimeSetUp()
        {
            AppDomain.CurrentDomain.AssemblyResolve += ResolveAssembly;
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            Task<Model>[] tasks =
            [
                .. new[] { NodeStateFormat.Table, NodeStateFormat.Code }.Select(
                    format => Task.Run(() => Compile(
                        GenerateStack(format, telemetry)
                            .WithOpcUaCoreStubs()
                            .Append(new KeyValuePair<string, string>("Stubs.cs", kStateMachineStub)),
                        null)))
            ];
            Task.WaitAll(tasks);
            m_stackTable = tasks[0].Result;
            m_stackCode = tasks[1].Result;
        }

        [OneTimeTearDown]
        public void OneTimeTearDown()
        {
            AppDomain.CurrentDomain.AssemblyResolve -= ResolveAssembly;
        }

        [Test]
        public void StandardModelHasSameNodesInBothFormats()
        {
            // The factories of children are internal, and the table of the
            // standard model has only those the generated classes call.
            Compare(m_stackCode, m_stackTable, allFactories: false);
        }

        [Test]
        public void StandardModelHasSamePublicApiInBothFormats()
        {
            Assert.That(GetPublicApi(m_stackTable), Is.EqualTo(GetPublicApi(m_stackCode)));
        }

        [TestCase("TestDataDesign.xml")]
        [TestCase("DemoModel.xml")]
        [TestCase("TestModel.xml")]
        [TestCase("OpcUaSchedulerModel.xml")]
        [TestCase("AccessAttributes.ModelDesign.xml")]
        [TestCase("InlineMethods.ModelDesign.xml")]
        [TestCase("MethodTypeOverride.ModelDesign.xml")]
        [TestCase("FactoryNames.ModelDesign.xml")]
        [TestCase("RenamedOverride.ModelDesign.xml")]
        [TestCase("RenamedInstanceChild.ModelDesign.xml")]
        [TestCase("BrowseNameCollision.ModelDesign.xml")]
        [TestCase("ValueNamespaces.ModelDesign.xml")]
        [TestCase("StructurePropertyOverride.ModelDesign.xml")]
        [TestCase("TypeGeneratesEvent.ModelDesign.xml")]
        public void ModelDesignHasSameNodesInBothFormats(string design)
        {
            CompareFormats(format => GenerateFromDesign(design, format));
        }

        [TestCase("TestDataDesign.xml")]
        [TestCase("DemoModel.xml")]
        [TestCase("InlineMethods.ModelDesign.xml")]
        [TestCase("RenamedInstanceChild.ModelDesign.xml")]
        public void ModelDesignHasSameNodesWithTypeDefinitionModellingRules(string design)
        {
            CompareFormats(format => GenerateFromDesign(
                design, format, useTypeDefinitionModellingRules: true));
        }

        [TestCase(false, "Opc.Ua.Di.NodeSet2.xml", "DeviceSetPump.NodeSet2.xml")]
        [TestCase(true, "Opc.Ua.Di.NodeSet2.xml", "DeviceSetPump.NodeSet2.xml")]
        [TestCase(false, "Opc.Ua.Di.NodeSet2.xml", "ExternalTargetCollisions.NodeSet2.xml")]
        [TestCase(false, "Opc.Ua.Di.NodeSet2.xml", "ExternalTargetNamespaceUriOnly.NodeSet2.xml")]
        [TestCase(false, "Opc.Ua.Di.NodeSet2.xml", "InheritedValueAbsent.NodeSet2.xml")]
        [TestCase(false, "SecurityAttributes.NodeSet2.xml")]
        [TestCase(false, "AnalogInstance.NodeSet2.xml")]
        [TestCase(false, "AttributeNamedChildren.NodeSet2.xml")]
        [TestCase(false, "DeclarationBackedMethod.NodeSet2.xml")]
        [TestCase(false, "DuplicateMethodNames.NodeSet2.xml")]
        [TestCase(false, "MethodArgumentNamespace.NodeSet2.xml")]
        [TestCase(false, "QuotedCategory.NodeSet2.xml")]
        [TestCase(false, "TypedMethodArguments.NodeSet2.xml")]
        [TestCase(false, "TypeRolePermissions.NodeSet2.xml")]
        [TestCase(false, "ValueRoleNamespaces.NodeSet2.xml")]
        [TestCase(false, "VariableTypeRenamedField.NodeSet2.xml")]
        public void NodeSetHasSameNodesInBothFormats(bool nodeSetNodesOnly, params string[] nodeSets)
        {
            CompareFormats(format => GenerateFromNodeSets(nodeSets, nodeSetNodesOnly, format));
        }

        [Test]
        public void TableHasAccessAttributesOfDesign()
        {
            const AccessRestrictionType signing = AccessRestrictionType.SigningRequired;
            const AccessRestrictionType encryption = AccessRestrictionType.EncryptionRequired;
            const AccessRestrictionType session = AccessRestrictionType.SessionRequired;
            const AccessRestrictionType browse = AccessRestrictionType.ApplyRestrictionsToBrowse;
            Model model = Compile(
                GenerateFromDesign("AccessAttributes.ModelDesign.xml", NodeStateFormat.Table),
                m_stackTable);
            ISystemContext context = CreateContext(model);
            List<NodeState> nodes = GetPredefinedNodes(model, context);

            var restrictions = nodes
                .Where(n => n.SymbolicName.StartsWith("Restriction", StringComparison.Ordinal))
                .ToDictionary(n => n.SymbolicName["Restriction".Length..], n => n.AccessRestrictions);
            Assert.That(restrictions, Is.EquivalentTo(new Dictionary<string, AccessRestrictionType?>
            {
                ["None"] = AccessRestrictionType.None,
                ["ApplyToBrowse"] = browse,
                ["SigningRequired"] = signing,
                ["EncryptionRequired"] = encryption,
                ["SessionRequired"] = session,
                ["SessionWithSigningRequired"] = session | signing,
                ["SessionWithEncryptionRequired"] = session | encryption,
                ["SigningAndApplyToBrowseRequired"] = signing | browse,
                ["EncryptionAndApplyToBrowseRequired"] = encryption | browse,
                ["SessionAndApplyToBrowseRequired"] = session | browse,
                ["SessionWithSigningAndApplyToBrowseRequired"] = session | signing | browse,
                ["SessionWithEncryptionAndApplyToBrowseRequired"] = session | encryption | browse
            }));

            var children = new List<BaseInstanceState>();
            nodes.Single(n => n.SymbolicName == "Levels").GetChildren(context, children);
            var levels = children
                .Cast<BaseVariableState>()
                .ToDictionary(v => v.SymbolicName["Level".Length..], v => v.AccessLevel);
            Assert.That(levels, Is.EquivalentTo(new Dictionary<string, byte>
            {
                ["None"] = AccessLevels.None,
                ["Read"] = AccessLevels.CurrentRead,
                ["Write"] = AccessLevels.CurrentWrite,
                ["ReadWrite"] = AccessLevels.CurrentReadOrWrite,
                ["HistoryRead"] = AccessLevels.HistoryRead,
                ["HistoryWrite"] = AccessLevels.HistoryWrite,
                ["HistoryReadWrite"] = AccessLevels.HistoryReadOrWrite
            }));

            Assert.That(
                nodes.OfType<ViewState>().Select(
                    v => (v.SymbolicName, v.EventNotifier, v.ContainsNoLoops)),
                Is.EquivalentTo(new[]
                {
                    ("PlainView", EventNotifiers.None, false),
                    ("EventView", EventNotifiers.SubscribeToEvents, false),
                    ("TreeView", EventNotifiers.None, true)
                }));
        }

        [Test]
        public void TableIsTheDefaultFormat()
        {
            Assert.Multiple(() =>
            {
                Assert.That(new GeneratorOptions().NodeStateFormat, Is.EqualTo(NodeStateFormat.Table));
                Assert.That(((string?)null).ParseNodeStateFormat(), Is.EqualTo(NodeStateFormat.Table));
                Assert.That("table".ParseNodeStateFormat(), Is.EqualTo(NodeStateFormat.Table));
                Assert.That(" code ".ParseNodeStateFormat(), Is.EqualTo(NodeStateFormat.Code));
            });
        }

        [Test]
        public void TableIsWrittenWithoutUtf8LiteralsForOlderLanguageVersions()
        {
            Dictionary<string, string> files = GenerateFromDesign(
                "TestModel.xml", NodeStateFormat.Table, useUtf8StringLiterals: false);
            string code = files.Single(file =>
                file.Key.EndsWith(".NodeStates.ex.g.cs", StringComparison.Ordinal)).Value;

            Assert.That(code, Does.Contain("ReadOnlySpan<byte> Data =>"));
            Assert.That(code, Does.Contain("new byte[] {"));
            Assert.That(code, Does.Not.Contain("\"u8"));
        }

        /// <summary>
        /// The compiler stores a constant byte array that becomes a span as
        /// data of the assembly, in all language versions. The loader reads
        /// the property often, so it must not create an array.
        /// </summary>
        [TestCase(OptimizationLevel.Release)]
        [TestCase(OptimizationLevel.Debug)]
        public void TableWithoutUtf8LiteralsDoesNotAllocate(OptimizationLevel optimizationLevel)
        {
            Model model = Compile(
                GenerateFromDesign(
                    "TestModel.xml", NodeStateFormat.Table, useUtf8StringLiterals: false),
                m_stackTable,
                LanguageVersion.CSharp10,
                optimizationLevel);
            Type table = model.Assembly.GetTypes().Single(typeof(NodeStateTable).IsAssignableFrom);
            byte[] code = table
                .GetProperty("Data", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetMethod!
                .GetMethodBody()!
                .GetILAsByteArray()!;

            // ldsflda data, ldc.i4 length, newobj ReadOnlySpan<byte>, ret
            Assert.That(code, Has.Length.EqualTo(16));
            Assert.That(code[0], Is.EqualTo(System.Reflection.Emit.OpCodes.Ldsflda.Value));
            Assert.That(code[5], Is.EqualTo(System.Reflection.Emit.OpCodes.Ldc_I4.Value));
            Assert.That(code[10], Is.EqualTo(System.Reflection.Emit.OpCodes.Newobj.Value));
        }

        private void CompareFormats(Func<NodeStateFormat, Dictionary<string, string>> generate)
        {
            Task<Model> code = Task.Run(() => Compile(generate(NodeStateFormat.Code), m_stackTable));
            Task<Model> table = Task.Run(() => Compile(generate(NodeStateFormat.Table), m_stackTable));
            Task.WaitAll(code, table);

            Compare(code.Result, table.Result, allFactories: true);
            Assert.That(GetPublicApi(table.Result), Is.EqualTo(GetPublicApi(code.Result)));
        }

        private static void Compare(Model code, Model table, bool allFactories)
        {
            Assert.That(HasTable(code), Is.False);
            Assert.That(HasTable(table), Is.True);

            SystemContext codeContext = CreateContext(code);
            SystemContext tableContext = CreateContext(table);

            List<NodeState> expectedNodes = GetPredefinedNodes(code, codeContext);
            List<NodeState> actualNodes = GetPredefinedNodes(table, tableContext);
            Assert.That(
                actualNodes.Select(n => n.NodeId),
                Is.EqualTo(expectedNodes.Select(n => n.NodeId)));
            for (int ii = 0; ii < expectedNodes.Count; ii++)
            {
                AssertEqual(
                    $"predefined {expectedNodes[ii].NodeId} {expectedNodes[ii].SymbolicName}",
                    NodeGraphDump.Dump(codeContext, expectedNodes[ii]),
                    NodeGraphDump.Dump(tableContext, actualNodes[ii]));
            }

            // The namespaces that creating the nodes adds, or needs, are the same.
            string ownNamespace = codeContext.NamespaceUris.GetString(
                expectedNodes[0].NodeId.NamespaceIndex)!;
            AssertEqual(
                "predefined nodes, own namespace only",
                InvokeWithOwnNamespace(
                    code, ownNamespace, context => DumpAll(context, GetPredefinedNodes(code, context))),
                InvokeWithOwnNamespace(
                    table, ownNamespace, context => DumpAll(context, GetPredefinedNodes(table, context))));

            Dictionary<string, MethodInfo> expected = GetFactories(code.Assembly);
            Dictionary<string, MethodInfo> actual = GetFactories(table.Assembly);
            Assert.That(actual, Is.Not.Empty);
            Assert.That(actual.Keys, Is.SubsetOf(expected.Keys));
            Assert.That(
                expected.Where(f => allFactories || f.Value.IsPublic).Select(f => f.Key),
                Is.SubsetOf(actual.Keys));
            // A factory below a type creates the children of a well-known instance
            // of the type if that instance is the parent.
            List<(string TypeName, NodeId NodeId)> wellKnownInstances =
                GetWellKnownInstances(codeContext, expectedNodes);
            foreach (KeyValuePair<string, MethodInfo> factory in actual)
            {
                AssertEqual(
                    $"{factory.Key} own namespace only",
                    InvokeWithOwnNamespace(code, ownNamespace, context => Invoke(
                        expected[factory.Key], context, forInstance: true, NodeId.Null)),
                    InvokeWithOwnNamespace(table, ownNamespace, context => Invoke(
                        factory.Value, context, forInstance: true, NodeId.Null)));
                NodeId[] parents =
                [
                    NodeId.Null,
                    new NodeId("Parent", 1),
                    .. wellKnownInstances
                        .Where(i => factory.Value.Name.StartsWith(
                            $"Create{i.TypeName}_", StringComparison.Ordinal))
                        .Select(i => i.NodeId)
                ];
                foreach (NodeId parent in parents)
                {
                    foreach (bool forInstance in new[] { false, true })
                    {
                        if (forInstance && !Array.Exists(
                            factory.Value.GetParameters(), p => p.ParameterType == typeof(bool)))
                        {
                            continue;
                        }
                        AssertEqual(
                            $"{factory.Key} forInstance={forInstance} parent={parent}",
                            Invoke(expected[factory.Key], CreateContext(code), forInstance, parent),
                            Invoke(factory.Value, CreateContext(table), forInstance, parent));
                    }
                }
            }
            TestContext.Out.WriteLine(
                "Compared {0} predefined nodes and {1} factories.",
                expectedNodes.Count,
                actual.Count);
        }

        private static void AssertEqual(string name, List<string> expected, List<string> actual)
        {
            if (expected.SequenceEqual(actual))
            {
                return;
            }
            int line = 0;
            while (line < expected.Count && line < actual.Count && expected[line] == actual[line])
            {
                line++;
            }
            Assert.Fail(
                $"{name}, line {line}:\n" +
                $"node:  {expected.Take(line + 1).LastOrDefault(l => l.Contains(" parent=", StringComparison.Ordinal))}\n" +
                $"code:  {expected.ElementAtOrDefault(line)}\n" +
                $"table: {actual.ElementAtOrDefault(line)}");
        }

        /// <summary>
        /// Creates nodes with a namespace table that has only the standard
        /// namespace and the one of the model. Returns the nodes, or the error if a namespace that the
        /// nodes need is missing, and the namespaces afterwards.
        /// </summary>
        private static List<string> InvokeWithOwnNamespace(
            Model model,
            string ownNamespace,
            Func<ISystemContext, List<string>> create)
        {
            SystemContext context = CreateContext(model);
            context.NamespaceUris = new NamespaceTable();
            context.NamespaceUris.GetIndexOrAppend(ownNamespace);
            List<string> result;
            try
            {
                result = create(context);
            }
            catch (TargetInvocationException e) when (e.InnerException is ServiceResultException error)
            {
                result = [$"{error.StatusCode} {error.Message}"];
            }
            result.Add("namespaces: " + string.Join(", ", context.NamespaceUris.ToArray()));
            return result;
        }

        private static List<string> DumpAll(ISystemContext context, List<NodeState> nodes)
        {
            return [.. nodes.SelectMany(node => NodeGraphDump.Dump(context, node))];
        }

        private static List<string> Invoke(
            MethodInfo factory,
            ISystemContext context,
            bool forInstance,
            NodeId parentId)
        {
            bool withParent = !parentId.IsNull;
            BaseObjectState? parent = withParent
                ? new BaseObjectState(null)
                {
                    NodeId = parentId,
                    BrowseName = new QualifiedName("Parent", 1)
                }
                : null;
            object?[] arguments =
            [
                .. factory.GetParameters().Select(object? (parameter) =>
                    parameter.ParameterType == typeof(ISystemContext) ? context :
                    parameter.ParameterType == typeof(NodeState) ? parent :
                    parameter.ParameterType == typeof(bool) ? forInstance :
                    withParent ? new QualifiedName("Custom", 1) : QualifiedName.Null)
            ];
            // No factory of the models throws. An exception is a defect, even if
            // both formats throw the same one.
            return NodeGraphDump.Dump(context, (NodeState)factory.Invoke(null, arguments)!);
        }

        private static List<(string TypeName, NodeId NodeId)> GetWellKnownInstances(
            ISystemContext context,
            List<NodeState> nodes)
        {
            var typeNames = nodes
                .OfType<BaseTypeState>()
                .ToDictionary(type => type.NodeId, type => type.SymbolicName);
            var instances = new List<(string, NodeId)>();
            var children = new List<BaseInstanceState>();
            var pending = new Queue<NodeState>(nodes.OfType<BaseInstanceState>());
            while (pending.Count > 0)
            {
                NodeState node = pending.Dequeue();
                if (node is BaseInstanceState instance &&
                    typeNames.TryGetValue(instance.TypeDefinitionId, out string? typeName))
                {
                    instances.Add((typeName, instance.NodeId));
                }
                children.Clear();
                node.GetChildren(context, children);
                children.ForEach(pending.Enqueue);
            }
            return instances;
        }

        private static Dictionary<string, MethodInfo> GetFactories(Assembly assembly)
        {
            return GetExtensionMethods(assembly, typeof(ISystemContext))
                .Where(m => m.Name.StartsWith("Create", StringComparison.Ordinal) &&
                    typeof(NodeState).IsAssignableFrom(m.ReturnType))
                .ToDictionary(m => $"{m.DeclaringType}: {m}");
        }

        private static List<NodeState> GetPredefinedNodes(Model model, ISystemContext context)
        {
            var nodes = new NodeStateCollection();
            foreach (MethodInfo method in GetExtensionMethods(
                model.Assembly, typeof(NodeStateCollection)))
            {
                method.Invoke(null, [nodes, context]);
            }
            Assert.That(nodes, Is.Not.Empty);
            return [.. nodes];
        }

        private static IEnumerable<MethodInfo> GetExtensionMethods(Assembly assembly, Type type)
        {
            return assembly.GetTypes()
                .Where(t => t.IsAbstract && t.IsSealed)
                .SelectMany(t => t.GetMethods(
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                .Where(m => m.GetParameters().FirstOrDefault()?.ParameterType == type &&
                    m.IsDefined(typeof(System.Runtime.CompilerServices.ExtensionAttribute), false));
        }

        private static bool HasTable(Model model)
        {
            return model.Assembly.GetTypes().Any(typeof(NodeStateTable).IsAssignableFrom);
        }

        private static List<string> GetPublicApi(Model model)
        {
            return
            [
                .. model.Assembly.GetExportedTypes()
                    .SelectMany(type => type
                        .GetMembers(
                            BindingFlags.Public | BindingFlags.NonPublic |
                            BindingFlags.Static | BindingFlags.Instance |
                            BindingFlags.DeclaredOnly)
                        .Where(member => member switch
                        {
                            MethodBase m => m.IsPublic || m.IsFamily || m.IsFamilyOrAssembly,
                            FieldInfo f => f.IsPublic || f.IsFamily || f.IsFamilyOrAssembly,
                            _ => false
                        })
                        .Select(member => $"{type}: {member}"))
                    .OrderBy(member => member, StringComparer.Ordinal)
            ];
        }

        /// <summary>
        /// Creates a context whose NodeId factory starts from the beginning,
        /// so that both formats must ask for the same ids in the same order.
        /// </summary>
        private static SystemContext CreateContext(Model model)
        {
            (IEncodeableFactory factory, NamespaceTable namespaces) = model.Tables.Value;
            return new SystemContext(NUnitTelemetryContext.Create())
            {
                NamespaceUris = namespaces,
                ServerUris = new StringTable(),
                EncodeableFactory = factory,
                NodeIdFactory = new CountingNodeIdFactory()
            };
        }

        private static (IEncodeableFactory, NamespaceTable) CreateTables(Model model)
        {
            var factory = new EncodeableFactory();
            IEncodeableFactoryBuilder builder = factory.Builder;
            var namespaces = new NamespaceTable();
            namespaces.Append("urn:test");
            foreach (Assembly assembly in new[] { model.Stack?.Assembly, model.Assembly }.OfType<Assembly>())
            {
                foreach (MethodInfo method in GetExtensionMethods(
                    assembly, typeof(IEncodeableFactoryBuilder)))
                {
                    method.Invoke(null, [builder]);
                }
                foreach (FieldInfo field in assembly.GetTypes()
                    .Where(t => t.Name == "Namespaces")
                    .SelectMany(t => t.GetFields(BindingFlags.Static | BindingFlags.Public))
                    .Where(f => f.IsLiteral && f.FieldType == typeof(string)))
                {
                    namespaces.GetIndexOrAppend((string)field.GetRawConstantValue()!);
                }
            }
            builder.Commit();
            return (factory, namespaces);
        }

        private Model Compile(
            IEnumerable<KeyValuePair<string, string>> code,
            Model? stack,
            LanguageVersion languageVersion = LanguageVersion.Latest,
            OptimizationLevel optimizationLevel = OptimizationLevel.Release)
        {
            using var image = new MemoryStream();
            string name = "NodeStateFormat" + Guid.NewGuid().ToString("N");
            CSharpCompilation compilation = optimizationLevel.CreateCompilation(name);
            if (stack != null)
            {
                compilation = compilation.AddReferences(MetadataReference.CreateFromImage(stack.Image));
            }
            Microsoft.CodeAnalysis.Emit.EmitResult result = compilation
                .AddCode(code, languageVersion)
                .Emit(image);
            Assert.That(
                result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Take(20),
                Is.Empty);
            var model = new Model(name, image.ToArray(), stack);
            lock (m_models)
            {
                m_models.Add(model);
            }
            return model;
        }

        private Assembly? ResolveAssembly(object? sender, ResolveEventArgs args)
        {
            lock (m_models)
            {
                return m_models
                    .Find(model => new AssemblyName(args.Name).Name == model.Name)?.Assembly;
            }
        }

        private static Dictionary<string, string> GenerateStack(
            NodeStateFormat format,
            ITelemetryContext telemetry)
        {
            using var fileSystem = new VirtualFileSystem();
            // As in the shipped stack, see StackGeneration.
            GeneratorOptions options = CreateOptions(format);
            options.UseTypeDefinitionModellingRules = true;
            Generators.GenerateStack(
                StackGenerationType.Models,
                fileSystem,
                string.Empty,
                telemetry,
                options);
            return GetCode(fileSystem);
        }

        private static Dictionary<string, string> GenerateFromDesign(
            string design,
            NodeStateFormat format,
            bool useUtf8StringLiterals = true,
            bool useTypeDefinitionModellingRules = false)
        {
            using var fileSystem = new VirtualFileSystem();
            GeneratorOptions options = CreateOptions(format);
            options.UseUtf8StringLiterals = useUtf8StringLiterals;
            options.UseTypeDefinitionModellingRules = useTypeDefinitionModellingRules;
            string identifiers = GetResourcePath(Path.ChangeExtension(design, ".csv"));
            Generators.GenerateCode(
                new DesignFileCollection
                {
                    Targets = [GetResourcePath(design)],
                    IdentifierFilePath = File.Exists(identifiers) ? identifiers : null,
                    Options = new DesignFileOptions()
                },
                fileSystem,
                string.Empty,
                NUnitTelemetryContext.Create(),
                options);
            return GetCode(fileSystem);
        }

        private static Dictionary<string, string> GenerateFromNodeSets(
            string[] nodeSets,
            bool nodeSetNodesOnly,
            NodeStateFormat format)
        {
            using var fileSystem = new VirtualFileSystem();
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var collection = new NodesetFileCollection(
                [.. nodeSets.Select(file => (GetResourcePath(file), new NodesetFileOptions()))],
                [],
                fileSystem,
                telemetry);
            GeneratorOptions options = CreateOptions(format);
            options.EmitNodeSetNodesOnly = nodeSetNodesOnly;
            collection.GenerateCode(fileSystem, string.Empty, telemetry, options);
            return GetCode(fileSystem);
        }

        private static GeneratorOptions CreateOptions(NodeStateFormat format)
        {
            return new GeneratorOptions
            {
                NodeStateFormat = format,
                OmitFluentApi = true,
                OmitObjectTypeProxies = true,
                OmitEventRecords = true
            };
        }

        private static string GetResourcePath(string file)
        {
            return Path.Combine(TestContext.CurrentContext.TestDirectory, "Resources", file);
        }

        private static Dictionary<string, string> GetCode(VirtualFileSystem fileSystem)
        {
            return fileSystem.CreatedFiles
                .Where(file => Path.GetExtension(file) == ".cs")
                .ToDictionary(file => file, file => Encoding.UTF8.GetString(fileSystem.Get(file)));
        }

        private sealed class CountingNodeIdFactory : INodeIdFactory
        {
            public NodeId New(ISystemContext context, NodeState node)
            {
                return new NodeId(++m_lastId, 1);
            }

            private uint m_lastId;
        }

        private sealed class Model
        {
            public Model(string name, byte[] image, Model? stack)
            {
                Name = name;
                Image = image;
                Assembly = Assembly.Load(image);
                Stack = stack;
                Tables = new Lazy<(IEncodeableFactory, NamespaceTable)>(() => CreateTables(this));
            }

            public string Name { get; }

            public byte[] Image { get; }

            public Assembly Assembly { get; }

            public Model? Stack { get; }

            public Lazy<(IEncodeableFactory, NamespaceTable)> Tables { get; }
        }

        /// <summary>
        /// The hand-written member that the state machines of a model override.
        /// </summary>
        private const string kStateMachineStub =
            """
            namespace Opc.Ua
            {
                public partial class FiniteStateMachineState
                {
                    protected virtual string ElementNamespaceUri => Namespaces.OpcUa;
                }
            }
            """;

        private readonly List<Model> m_models = [];
        private Model m_stackTable = null!;
        private Model m_stackCode = null!;
    }
}
