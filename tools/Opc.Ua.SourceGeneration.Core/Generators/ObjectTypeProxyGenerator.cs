// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using Opc.Ua.Schema.Model;
using Opc.Ua.SourceGeneration.Templating;

namespace Opc.Ua.SourceGeneration
{
    /// <summary>
    /// Generates strongly typed asynchronous wrappers for every OPC UA
    /// <c>ObjectType</c>. Each emitted proxy class derives from the
    /// proxy of its parent ObjectType (forming an inheritance chain that
    /// mirrors the OPC UA type hierarchy) and exposes one wrapper method
    /// per declared <c>MethodDesign</c> child.
    /// </summary>
    /// <remarks>
    /// This generator runs by default for every model; consumers can
    /// suppress it by setting
    /// <see cref="GeneratorOptions.OmitObjectTypeProxies"/> to
    /// <c>true</c>. The output namespace defaults to the model's target
    /// namespace prefix and can be overridden via
    /// <see cref="GeneratorOptions.ObjectTypeProxyNamespace"/>. When a
    /// proxy must derive from a parent proxy emitted in a different
    /// assembly the
    /// <see cref="GeneratorOptions.ObjectTypeProxyExternalNamespaces"/>
    /// dictionary is consulted to resolve the parent's CLR namespace
    /// (the standard UA namespace
    /// <c>http://opcfoundation.org/UA/</c> always maps to
    /// <c>Opc.Ua.Client</c>).
    /// </remarks>
    internal sealed class ObjectTypeProxyGenerator : IGenerator
    {
        /// <summary>
        /// Initializes a new instance of the
        /// <see cref="ObjectTypeProxyGenerator"/> class.
        /// </summary>
        public ObjectTypeProxyGenerator(IGeneratorContext context)
        {
            m_context = context ?? throw new ArgumentNullException(nameof(context));
            m_logger = context.Telemetry.CreateLogger<ObjectTypeProxyGenerator>();
        }

        /// <inheritdoc/>
        public IEnumerable<Resource> Emit()
        {
            List<ObjectTypeDesign> types = GetEmittedObjectTypes();
            if (types.Count == 0)
            {
                return [];
            }
            string outputNamespace = GetOutputNamespace();

            string fileName = Path.Combine(
                m_context.OutputFolder,
                CoreUtils.Format(
                    "{0}.TypeProxies.g.cs",
                    m_context.ModelDesign.TargetNamespace.Prefix));

            using TextWriter writer = m_context.FileSystem.CreateTextWriter(fileName);
            using var templateWriter = new TemplateWriter(writer);
            var template = new Template(templateWriter, ObjectTypeProxyTemplates.File);

            template.AddReplacement(Tokens.Namespace, outputNamespace);
            template.AddReplacement(
                Tokens.ListOfTypes,
                ObjectTypeProxyTemplates.ProxyClass,
                types,
                WriteTemplate_ProxyClass);

            template.Render();
            return [fileName.AsTextFileResource()];
        }

        /// <summary>
        /// Returns true when a proxy class exists (or is emitted here) for
        /// <paramref name="type"/>. This model's exclusions only decide that
        /// for types of models generated with them: the target model, and
        /// other inputs of this run. A type supplied by a referenced assembly
        /// was emitted under that assembly's own exclusions, which its
        /// dependency payload records by omitting the excluded types.
        /// </summary>
        internal bool HasProxy(ObjectTypeDesign type)
        {
            string? typeUri = type.SymbolicId?.Namespace ?? type.SymbolicName?.Namespace;
            if (!string.IsNullOrEmpty(typeUri) &&
                !string.Equals(typeUri, m_context.ModelDesign.TargetNamespace?.Value, StringComparison.Ordinal) &&
                m_context.ReferencedModels != null &&
                m_context.ReferencedModels.TryGetValue(typeUri, out ModelDependencyReference reference))
            {
                Dependency.ModelDependencyV1? payload =
                    reference.GetDependencyForGeneration(m_context.Options?.Cancellation ?? default);
                if (payload == null)
                {
                    // No record of what the reference excluded: take the
                    // type as emitted.
                    return true;
                }
                string? name = type.SymbolicId?.Name ?? type.SymbolicName?.Name;
                foreach (Dependency.DependencyNode node in payload.Nodes)
                {
                    if (node.Kind == Dependency.DependencyNodeKind.ObjectType &&
                        string.Equals(node.SymbolicName, name, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
                return false;
            }
            return !m_context.ModelDesign.IsExcluded(type);
        }

        /// <summary>
        /// Returns the C# namespace into which the proxy for
        /// <paramref name="type"/> is (or would be) emitted. Internal
        /// types use the configured output namespace; external types are
        /// looked up via the standard UA → <c>Opc.Ua</c> default
        /// and the user-supplied
        /// <see cref="GeneratorOptions.ObjectTypeProxyExternalNamespaces"/>
        /// override; otherwise the model's namespace prefix is used as a
        /// last resort.
        /// </summary>
        internal string ResolveProxyNamespaceForType(TypeDesign type)
        {
            string? typeUri = type.SymbolicName?.Namespace;
            string? targetUri = m_context.ModelDesign.TargetNamespace?.Value;

            if (!string.IsNullOrEmpty(typeUri) &&
                string.Equals(typeUri, targetUri, StringComparison.Ordinal))
            {
                return GetOutputNamespace();
            }

            if (!string.IsNullOrEmpty(typeUri))
            {
                IDictionary<string, string>? overrides =
                    m_context.Options?.ObjectTypeProxyExternalNamespaces;
                if (overrides != null &&
                    overrides.TryGetValue(typeUri, out string? mapped) &&
                    !string.IsNullOrWhiteSpace(mapped))
                {
                    return mapped;
                }

                if (string.Equals(typeUri, kStandardUaNamespaceUri, StringComparison.Ordinal))
                {
                    return kStandardUaProxyNamespace;
                }

                Namespace[] namespaces = m_context.ModelDesign.Namespaces;
                if (namespaces != null)
                {
                    foreach (Namespace ns in namespaces)
                    {
                        if (string.Equals(ns?.Value, typeUri, StringComparison.Ordinal) &&
                            !string.IsNullOrWhiteSpace(ns!.Prefix))
                        {
                            return ns.Prefix;
                        }
                    }
                }
            }

            return GetOutputNamespace();
        }

        /// <summary>
        /// Selects every non-excluded <see cref="ObjectTypeDesign"/> in
        /// the model. A proxy class is emitted for each one regardless
        /// of whether it declares any methods so that the generated
        /// inheritance chain mirrors the full OPC UA type hierarchy.
        /// </summary>
        private List<ObjectTypeDesign> GetEmittedObjectTypes()
        {
            var result = new List<ObjectTypeDesign>();
            foreach (NodeDesign node in m_context.ModelDesign.GetNodeDesigns())
            {
                if (node is not ObjectTypeDesign objectType)
                {
                    continue;
                }
                if (m_context.ModelDesign.IsExcluded(objectType))
                {
                    continue;
                }
                result.Add(objectType);
            }
            // Make output order deterministic across runs.
            result.Sort(static (a, b) => string.CompareOrdinal(
                a.SymbolicName?.Name,
                b.SymbolicName?.Name));
            return result;
        }

        /// <summary>
        /// Returns the methods declared directly on the given type.
        /// Inherited methods coming from supertypes are intentionally
        /// excluded — they are surfaced via the generated inheritance
        /// chain instead.
        /// </summary>
        private List<MethodDesign> GetDeclaredMethods(ObjectTypeDesign objectType)
        {
            var methods = new List<MethodDesign>();
            InstanceDesign[]? children = objectType.Children?.Items;
            if (children == null)
            {
                return methods;
            }
            foreach (InstanceDesign child in children)
            {
                if (child is not MethodDesign method)
                {
                    continue;
                }
                if (m_context.ModelDesign.IsExcluded(method))
                {
                    continue;
                }
                if (method.MethodDeclarationNode != null &&
                    m_context.ModelDesign.IsExcluded(method.MethodDeclarationNode))
                {
                    continue;
                }
                methods.Add(method);
            }
            methods.Sort(static (a, b) => string.CompareOrdinal(
                a.SymbolicName?.Name,
                b.SymbolicName?.Name));
            return methods;
        }

        /// <summary>
        /// Resolves the C# namespace for the generated proxy classes.
        /// Falls back to the model's target namespace prefix when the
        /// option is not set.
        /// </summary>
        private string GetOutputNamespace()
        {
            string? @override = m_context.Options?.ObjectTypeProxyNamespace;
            return string.IsNullOrWhiteSpace(@override)
                ? m_context.ModelDesign.TargetNamespace.Prefix
                : @override;
        }

        /// <summary>
        /// Resolves the fully qualified base-class name for a generated
        /// proxy class. Walks <see cref="TypeDesign.BaseTypeNode"/>: when
        /// the parent is itself an <see cref="ObjectTypeDesign"/> the
        /// emitted parent proxy is used; otherwise the shared abstract
        /// <c>global::Opc.Ua.ObjectTypeClient</c> base is
        /// returned.
        /// </summary>
        private string ResolveBaseClassName(ObjectTypeDesign objectType)
        {
            if (GetEmittedBaseType(objectType) is not ObjectTypeDesign parent)
            {
                return kRootBaseClass;
            }
            string? parentName = parent.SymbolicName?.Name;
            if (string.IsNullOrEmpty(parentName))
            {
                return kRootBaseClass;
            }

            string parentNamespace = ResolveProxyNamespaceForType(parent);
            return CoreUtils.Format(
                "global::{0}.{1}Client",
                parentNamespace,
                parentName);
        }

        /// <summary>
        /// Returns the nearest supertype of <paramref name="objectType"/> that
        /// has a generated proxy, skipping excluded ObjectTypes (no proxy is
        /// emitted for those, see <see cref="GetEmittedObjectTypes"/>), or
        /// <c>null</c> when the chain ends at a non-ObjectType.
        /// </summary>
        private ObjectTypeDesign? GetEmittedBaseType(ObjectTypeDesign objectType)
        {
            TypeDesign? current = objectType.BaseTypeNode;
            while (current is ObjectTypeDesign parent)
            {
                if (HasProxy(parent))
                {
                    return parent;
                }
                current = parent.BaseTypeNode;
            }
            return null;
        }

        /// <summary>
        /// Walks the supertype chain of <paramref name="objectType"/> and
        /// returns the union of the emitted C# member names of every
        /// method declared anywhere above it. Used to decide which
        /// generated methods need the C# <c>new</c> modifier (method
        /// shadowing). Method names are emitted as
        /// <c>{methodSymbolicName}Async</c>.
        /// </summary>
        private HashSet<string> CollectInheritedMethodNames(
            ObjectTypeDesign objectType,
            bool includeSignature = false)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            ObjectTypeDesign? parent = GetEmittedBaseType(objectType);
            while (parent != null)
            {
                foreach (MethodDesign method in GetDeclaredMethods(parent))
                {
                    string? name = method.SymbolicName?.Name;
                    if (!string.IsNullOrEmpty(name))
                    {
                        names.Add(includeSignature ? GetMethodSignature(method) : name + "Async");
                    }
                }
                parent = GetEmittedBaseType(parent);
            }
            return names;
        }

        /// <summary>
        /// Identifies C# method hiding by input types, not just by the OPC UA
        /// method name. A narrowed generate-options argument creates an overload.
        /// </summary>
        private string GetMethodSignature(MethodDesign method)
        {
            MethodDesign effective = method.IsOverridden()
                ? (MethodDesign)method.GetMergedInstance()
                : method;
            Parameter[] inputs = MethodDesignArgumentResolver.ResolveMethodInputs(effective);
            return method.SymbolicName.Name + "(" + string.Join(
                ",",
                Array.ConvertAll(inputs, input => input.DataTypeNode!.GetMethodArgumentTypeAsCode(
                    input.ValueRank,
                    m_context.ModelDesign.TargetNamespace.Value,
                    m_context.ModelDesign.Namespaces,
                    input.IsOptional))) + ")";
        }

        /// <summary>
        /// Walks the supertype chain and returns the union of the
        /// emitted C# accessor names for Object children declared
        /// anywhere above <paramref name="objectType"/>. The generated
        /// subtype accessor uses the C# <c>new</c> modifier to hide
        /// the parent's accessor (same emitted name). Child accessors
        /// are emitted as <c>Get{childBrowseName}Async</c>.
        /// </summary>
        private HashSet<string> CollectInheritedObjectChildNames(ObjectTypeDesign objectType)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            ObjectTypeDesign? parent = GetEmittedBaseType(objectType);
            while (parent != null)
            {
                foreach (ObjectDesign child in GetDeclaredObjectChildren(parent))
                {
                    string? name = child.SymbolicName?.Name;
                    if (!string.IsNullOrEmpty(name))
                    {
                        names.Add("Get" + name + "Async");
                    }
                }
                parent = GetEmittedBaseType(parent);
            }
            return names;
        }

        /// <summary>
        /// Renders one proxy class for a given <see cref="ObjectTypeDesign"/>.
        /// </summary>
        private bool WriteTemplate_ProxyClass(IWriteContext context)
        {
            if (context.Target is not ObjectTypeDesign objectType)
            {
                return false;
            }
            string typeName = objectType.SymbolicName.Name;
            string className = CoreUtils.Format("{0}Client", typeName);
            string baseClassName = ResolveBaseClassName(objectType);

            // Stash inherited method names so LoadTemplate_Method can
            // emit the C# 'new' modifier on shadowed methods.
            m_inheritedMethodNames = CollectInheritedMethodNames(objectType);
            m_inheritedMethodSignatures = CollectInheritedMethodNames(objectType, includeSignature: true);
            // And inherited Object child names so the Object accessor
            // emitter does the same.
            m_inheritedObjectChildNames = CollectInheritedObjectChildNames(objectType);

            context.Template.AddReplacement(Tokens.SymbolicName, typeName);
            context.Template.AddReplacement(Tokens.ClassName, className);
            context.Template.AddReplacement(Tokens.BaseClassName, baseClassName);

            List<MethodDesign> methods = GetDeclaredMethods(objectType);
            context.Template.AddReplacement(
                Tokens.MethodList,
                methods,
                LoadTemplate_Method);

            List<ObjectDesign> objectChildren = GetDeclaredObjectChildren(objectType);
            // Compute the same-class own-method emitted names so the
            // child accessor emitter can detect collisions on this
            // class (child accessor emits Get{X}Async; method emits
            // {Name}Async). Without this, a method named 'GetFoo' and
            // a child named 'Foo' would both produce GetFooAsync.
            HashSet<string> declaredEmittedMethodNames = [];
            foreach (MethodDesign m in methods)
            {
                if (!string.IsNullOrEmpty(m.SymbolicName?.Name))
                {
                    declaredEmittedMethodNames.Add(m.SymbolicName.Name + "Async");
                }
            }
            m_inheritedAccessorNames = declaredEmittedMethodNames;
            context.Template.AddReplacement(
                Tokens.ListOfChildren,
                ObjectTypeProxyTemplates.ChildAccessor,
                objectChildren,
                LoadTemplate_ObjectChildAccessor,
                WriteTemplate_ObjectChildAccessor);

            return context.Template.Render();
        }

        /// <summary>
        /// Returns the Object children declared directly on the type
        /// (excludes inherited children — they are surfaced via the
        /// proxy inheritance chain). Each child becomes a typed,
        /// lazily-resolved accessor on the parent's generated client.
        /// </summary>
        private List<ObjectDesign> GetDeclaredObjectChildren(ObjectTypeDesign objectType)
        {
            var result = new List<ObjectDesign>();
            InstanceDesign[]? children = objectType.Children?.Items;
            if (children == null)
            {
                return result;
            }
            foreach (InstanceDesign child in children)
            {
                if (child is not ObjectDesign objectChild)
                {
                    continue;
                }
                if (m_context.ModelDesign.IsExcluded(objectChild))
                {
                    continue;
                }
                if (objectChild.TypeDefinitionNode is not ObjectTypeDesign childType)
                {
                    continue;
                }
                // No proxy is emitted for an excluded type, so an accessor
                // returning one would not compile (CS0246).
                if (!HasProxy(childType))
                {
                    continue;
                }
                if (string.IsNullOrEmpty(objectChild.SymbolicName?.Name))
                {
                    continue;
                }
                // A placeholder (<Name>) only declares that instances can
                // carry any number of children of that type under their own
                // browse names; no instance has a child named "<Name>", so
                // a single-child accessor could never resolve anything.
                if (objectChild.ModellingRule is
                    ModellingRule.OptionalPlaceholder or
                    ModellingRule.MandatoryPlaceholder)
                {
                    continue;
                }
                result.Add(objectChild);
            }
            result.Sort(static (a, b) => string.CompareOrdinal(
                a.SymbolicName?.Name,
                b.SymbolicName?.Name));
            return result;
        }

        /// <summary>
        /// Selects the per-item template for one Object child of the
        /// parent type. Returns the
        /// <see cref="ObjectTypeProxyTemplates.ChildAccessor"/> template
        /// for emittable children, or <c>null</c> to skip emission for
        /// children whose generated name would collide with a
        /// same-class method (e.g. method <c>GetFoo</c> + child
        /// <c>Foo</c> would both emit <c>GetFooAsync</c>).
        /// </summary>
        private TemplateString? LoadTemplate_ObjectChildAccessor(ILoadContext context)
        {
            if (context.Target is not ObjectDesign objectChild)
            {
                return null;
            }
            if (objectChild.TypeDefinitionNode is not ObjectTypeDesign typeDef)
            {
                return null;
            }
            string? childBrowseName = objectChild.SymbolicName?.Name;
            if (string.IsNullOrEmpty(childBrowseName))
            {
                return null;
            }
            string emittedName = "Get" + childBrowseName + "Async";
            if (m_inheritedAccessorNames != null &&
                m_inheritedAccessorNames.Contains(emittedName))
            {
                return null;
            }
            string? typeName = typeDef.SymbolicName?.Name;
            if (string.IsNullOrEmpty(typeName))
            {
                return null;
            }
            return ObjectTypeProxyTemplates.ChildAccessor;
        }

        /// <summary>
        /// Fills the <see cref="ObjectTypeProxyTemplates.ChildAccessor"/>
        /// template tokens for one Object child of the parent type.
        /// </summary>
        private bool WriteTemplate_ObjectChildAccessor(IWriteContext context)
        {
            if (context.Target is not ObjectDesign objectChild)
            {
                return false;
            }
            if (objectChild.TypeDefinitionNode is not ObjectTypeDesign typeDef)
            {
                return false;
            }
            string childBrowseName = objectChild.SymbolicName.Name;
            string typeName = typeDef.SymbolicName.Name;
            string typeNamespace = ResolveProxyNamespaceForType(typeDef);
            string clientType = CoreUtils.Format(
                "global::{0}.{1}Client", typeNamespace, typeName);
            string emittedName = "Get" + childBrowseName + "Async";

            string? browseNameNamespaceUri = objectChild.SymbolicName?.Namespace;
            if (string.IsNullOrEmpty(browseNameNamespaceUri))
            {
                browseNameNamespaceUri = m_context.ModelDesign.TargetNamespace?.Value;
            }
            string fieldName = CoreUtils.Format("m_{0}", LowerFirst(childBrowseName));
            // 'new' is needed if the EMITTED name shadows ANY
            // inherited emitted member (a sibling child accessor or
            // an inherited method). Without this, hiding an inherited
            // method 'GetFoo' (emitted as GetFooAsync) from a subtype
            // child 'Foo' (emitted as GetFooAsync) triggers CS0108.
            bool isShadow = (m_inheritedObjectChildNames != null &&
                m_inheritedObjectChildNames.Contains(emittedName)) ||
                (m_inheritedMethodNames != null &&
                    m_inheritedMethodNames.Contains(emittedName));

            // The accessor is named after the symbolic name (a C# identifier),
            // but the server is asked for the child's real BrowseName, which
            // differs whenever the design or NodeSet sets one explicitly
            // (e.g. BrowseName "Axis 1", SymbolicName "Axis1").
            context.Template.AddBrowseNameReplacement(
                Tokens.BrowseName,
                Tokens.BrowseNameLiteral,
                GetBrowseName(objectChild),
                m_logger);
            context.Template.AddReplacement(Tokens.BrowseName, childBrowseName);
            context.Template.AddReplacement(Tokens.TypeName, typeName);
            context.Template.AddReplacement(Tokens.ClassName, clientType);
            context.Template.AddReplacement(Tokens.AccessModifier, isShadow ? "new " : string.Empty);
            context.Template.AddReplacement(
                Tokens.BrowseNameNamespaceUri,
                StringLiteralEscaper.AsCSharpStringLiteralContent(browseNameNamespaceUri));
            context.Template.AddReplacement(Tokens.FieldName, fieldName);
            return context.Template.Render();
        }

        /// <summary>
        /// The on-the-wire browse name of a child: the explicit BrowseName
        /// when the design sets one, otherwise the symbolic name (the design
        /// schema default).
        /// </summary>
        private static string GetBrowseName(NodeDesign node)
        {
            return string.IsNullOrEmpty(node.BrowseName)
                ? node.SymbolicName?.Name ?? string.Empty
                : node.BrowseName;
        }

        private static string LowerFirst(string s)
        {
            if (string.IsNullOrEmpty(s))
            {
                return s;
            }
            if (char.IsLower(s[0]))
            {
                return s;
            }
            return char.ToLowerInvariant(s[0]) + s[1..];
        }

        /// <summary>
        /// Streams the entire async wrapper for one method (XML doc,
        /// signature and body) into the surrounding template at the
        /// position of the <see cref="Tokens.MethodList"/> placeholder.
        /// </summary>
        private TemplateString? LoadTemplate_Method(ILoadContext context)
        {
            EmitMethod(context, false);
            if (m_context.Options?.ObjectTypeProxyMethodsWithStatus == true)
            {
                EmitMethod(context, true);
            }
            return null;
        }

        /// <summary>
        /// Emits either the original wrapper or the opt-in status-preserving variant.
        /// </summary>
        private void EmitMethod(ILoadContext context, bool withStatus)
        {
            if (context.Target is not MethodDesign method)
            {
                return;
            }
            string targetNamespace = m_context.ModelDesign.TargetNamespace.Value;
            Namespace[] namespaces = m_context.ModelDesign.Namespaces;

            string methodName = method.SymbolicName.Name;
            MethodDesign effectiveMethod = method.IsOverridden()
                ? (MethodDesign)method.GetMergedInstance()
                : method;
            (Parameter[] inputs, Parameter[] outputs) =
                MethodDesignArgumentResolver.ResolveMethodArguments(effectiveMethod);
            ModelDesignExtensions.AssignMethodArgumentCodeNames(
                inputs,
                outputs,
                s_methodArgumentCodeNameScope);
            var (statusLocal, statusLabel, typedSession, completedCall, projectionError) =
                GetMethodIdentifiers(inputs, outputs);

            string methodIdConstant = CoreUtils.Format(
                "global::{0}.MethodIds.{1}",
                m_context.ModelDesign.TargetNamespace.Prefix,
                method.SymbolicId.Name);

            // The instance-method browse name + namespace are emitted as
            // string literals so the runtime can perform the
            // Bad_MethodInvalid interoperability fallback against
            // non-conformant servers (resolve the instance MethodId via a
            // HasComponent browse path). Mirrors the child-accessor path.
            string? methodBrowseNamespaceUri = method.SymbolicName?.Namespace;
            if (string.IsNullOrEmpty(methodBrowseNamespaceUri))
            {
                methodBrowseNamespaceUri = targetNamespace;
            }
            string methodBrowseNamespaceLiteral =
                StringLiteralEscaper.AsCSharpStringLiteralContent(methodBrowseNamespaceUri);
            string methodBrowseNameLiteral =
                StringLiteralEscaper.AsCSharpStringLiteralContent(GetBrowseName(method));

            // Compute the strongly typed return signature.
            string returnTypeAnnotation = GetReturnTypeAnnotation(
                outputs, targetNamespace, namespaces, withStatus, statusLabel);

            bool isShadow = m_inheritedMethodSignatures != null &&
                m_inheritedMethodSignatures.Contains(GetMethodSignature(method));

            // XML doc and signature
            context.Out.WriteLine();
            context.Out.WriteLine("/// <summary>");
            context.Out.WriteLine(
                "/// Invokes the <c>{0}</c> method on the wrapped object.",
                methodName);
            context.Out.WriteLine("/// </summary>");
            if (withStatus)
            {
                context.Out.WriteLine("/// <remarks>");
                context.Out.WriteLine("/// Preserves Good or Uncertain Call status separately from declared outputs.");
                context.Out.WriteLine("/// Bad status throws ServiceResultException before output decoding.");
                context.Out.WriteLine("/// </remarks>");
            }
            for (int ii = 0; ii < inputs.Length; ii++)
            {
                context.Out.WriteLine(
                    "/// <param name=\"{0}\">Input argument {1}.</param>",
                    GetMethodArgumentIdentifier(inputs[ii]).TrimStart('@'),
                    ii);
            }
            context.Out.WriteLine(
                "/// <param name=\"ct\">Token used to cancel the invocation.</param>");

            context.Out.Write(
                "public {0}async global::System.Threading.Tasks.ValueTask{1} {2}Async(",
                isShadow ? "new " : string.Empty,
                returnTypeAnnotation,
                methodName + (withStatus ? "WithStatus" : string.Empty));

            for (int ii = 0; ii < inputs.Length; ii++)
            {
                context.Out.WriteLine();
                context.Out.Write(
                    "    {0} {1},",
                    inputs[ii].DataTypeNode!.GetMethodArgumentTypeAsCode(
                        inputs[ii].ValueRank,
                        targetNamespace,
                        namespaces,
                        inputs[ii].IsOptional),
                    GetMethodArgumentIdentifier(inputs[ii]));
            }
            context.Out.WriteLine();
            context.Out.WriteLine(
                "    global::System.Threading.CancellationToken ct = default)");
            context.Out.WriteLine("{");

            // Argument null checks for non-nullable reference inputs.
            // String inputs are intentionally NOT null-checked here so
            // that callers can pass a null subjectName / privateKeyFormat
            // through to the server (preserving the OPC UA wire
            // semantics for optional string inputs).
            foreach (Parameter input in inputs)
            {
                if (RequiresNullCheck(input))
                {
                    context.Out.WriteLine(
                        "    if ({0} is null) throw new global::System.ArgumentNullException(nameof({0}));",
                        GetMethodArgumentIdentifier(input));
                }
            }

            bool typed = Array.Exists(outputs, output =>
                output.DataTypeNode!.BasicDataType == BasicDataType.UserDefined &&
                output.DataTypeNode.GetMethodArgumentTypeAsCode(
                    output.ValueRank, targetNamespace, namespaces, output.IsOptional) != "global::Opc.Ua.Variant");
            if (typed)
            {
                context.Out.WriteLine("#if !OPCUA_OMIT_APPLICATION_VALUE_VISITORS");
                context.Out.WriteLine("    var {0} = base.EnsureTypedOutputsSupported();", typedSession);
                context.Out.WriteLine("#else");
                context.Out.WriteLine("    var {0} = base.Session;", typedSession);
                context.Out.WriteLine("#endif");
            }

            if (outputs.Length != 0)
            {
                context.Out.WriteLine("#if !OPCUA_OMIT_APPLICATION_VALUE_VISITORS");
                context.Out.WriteLine("    var {0} = await base.CallMethodForProjectionAsync(", completedCall);
                context.Out.WriteLine("        {0},", typed ? typedSession : "Session");
                context.Out.WriteLine("#else");
            }
            if (withStatus)
            {
                context.Out.WriteLine(
                    "    var ({0}, _outputArguments) = await CallMethodWithStatusAsync(", statusLocal);
            }
            else if (outputs.Length > 0)
            {
                context.Out.WriteLine(
                    "    global::Opc.Ua.ArrayOf<global::Opc.Ua.Variant> _outputArguments = await CallMethodAsync(");
            }
            else
            {
                context.Out.WriteLine(
                    "    _ = await CallMethodAsync(");
            }
            if (outputs.Length != 0)
            {
                context.Out.WriteLine("#endif");
            }
            context.Out.WriteLine(
                "        global::Opc.Ua.ExpandedNodeId.ToNodeId({0}, {1}.MessageContext.NamespaceUris),",
                methodIdConstant, typed ? typedSession : "Session");
            context.Out.WriteLine("        \"{0}\",", methodBrowseNamespaceLiteral);
            context.Out.WriteLine("        \"{0}\",", methodBrowseNameLiteral);
            context.Out.Write("        ct");
            // Before C# 13 a params collection is an ordinary parameter. An array also works
            // with the older params Variant[] overload when application visitors are omitted.
            if (inputs.Length == 0)
            {
                context.Out.Write(", global::System.Array.Empty<global::Opc.Ua.Variant>()");
            }
            else
            {
                context.Out.WriteLine(", new global::Opc.Ua.Variant[]");
                context.Out.WriteLine("        {");
                foreach (Parameter input in inputs)
                {
                    context.Out.WriteLine("            {0},", BoxInputArgument(input, targetNamespace, namespaces));
                }
                context.Out.Write("        }");
            }
            context.Out.WriteLine(").ConfigureAwait(false);");

            if (outputs.Length != 0)
            {
                context.Out.WriteLine("#if !OPCUA_OMIT_APPLICATION_VALUE_VISITORS");
                context.Out.WriteLine("    var _outputArguments = {0}.Results[0].OutputArguments;", completedCall);
                if (withStatus)
                {
                    context.Out.WriteLine("    var {0} = {1}.Results[0].StatusCode;", statusLocal, completedCall);
                }
                context.Out.WriteLine("    try");
                context.Out.WriteLine("    {");
                context.Out.WriteLine("#endif");
            }
            // Unpack the output arguments and produce the typed return value.
            EmitOutputUnpacking(
                context,
                outputs,
                methodName,
                typedSession,
                targetNamespace,
                namespaces,
                withStatus,
                statusLocal);

            if (outputs.Length != 0)
            {
                context.Out.WriteLine("#if !OPCUA_OMIT_APPLICATION_VALUE_VISITORS");
                context.Out.WriteLine("    }");
                context.Out.WriteLine("    catch (global::System.Exception {0})", projectionError);
                context.Out.WriteLine("        when (!({0} is global::System.OutOfMemoryException))", projectionError);
                context.Out.WriteLine("    {");
                context.Out.WriteLine("        throw new global::Opc.Ua.MethodOutputException(");
                context.Out.WriteLine("            {0}, {1});", completedCall, projectionError);
                context.Out.WriteLine("    }");
                context.Out.WriteLine("#endif");
            }
            context.Out.WriteLine("}");
        }

        /// <summary>
        /// Returns the suffix appended to <c>ValueTask</c> in the method
        /// signature: empty for void methods, <c>&lt;T&gt;</c> for a single
        /// output, or a tuple for multiple outputs.
        /// </summary>
        private static string GetReturnTypeAnnotation(
            Parameter[] outputs,
            string targetNamespace,
            Namespace[] namespaces,
            bool withStatus = false,
            string statusLabel = "CallStatus")
        {
            if (outputs.Length == 0)
            {
                return withStatus ? "<global::Opc.Ua.StatusCode>" : string.Empty;
            }
            if (outputs.Length == 1 && !withStatus)
            {
                return CoreUtils.Format(
                    "<{0}>",
                    outputs[0].DataTypeNode!.GetMethodArgumentTypeAsCode(
                        outputs[0].ValueRank,
                        targetNamespace,
                        namespaces,
                        outputs[0].IsOptional));
            }

            var builder = new System.Text.StringBuilder();
            builder.Append("<(");
            if (withStatus)
            {
                builder.Append("global::Opc.Ua.StatusCode ").Append(statusLabel).Append(", ");
            }
            for (int ii = 0; ii < outputs.Length; ii++)
            {
                if (ii > 0)
                {
                    builder.Append(", ");
                }
                builder
                    .Append(outputs[ii].DataTypeNode!.GetMethodArgumentTypeAsCode(
                        outputs[ii].ValueRank,
                        targetNamespace,
                        namespaces,
                        outputs[ii].IsOptional))
                    .Append(' ')
                    .Append(GetMethodArgumentIdentifier(outputs[ii]));
            }
            builder.Append(")>");
            return builder.ToString();
        }

        /// <summary>
        /// Writes the result-unpacking section of a method body.
        /// </summary>
        private static void EmitOutputUnpacking(
            ILoadContext context,
            Parameter[] outputs,
            string methodName,
            string typedSession,
            string targetNamespace,
            Namespace[] namespaces,
            bool withStatus = false,
            string statusLocal = "_callStatus")
        {
            if (outputs.Length == 0)
            {
                if (withStatus)
                {
                    context.Out.WriteLine("    return {0};", statusLocal);
                }
                return;
            }
            context.Out.WriteLine(
                "    if (_outputArguments.Count < {0})",
                outputs.Length);
            context.Out.WriteLine("    {");
            context.Out.WriteLine(
                "        throw new global::Opc.Ua.ServiceResultException(");
            context.Out.WriteLine(
                "            global::Opc.Ua.StatusCodes.BadUnexpectedError,");
            context.Out.WriteLine(
                "            \"Method '{0}' returned fewer output arguments than expected.\");",
                methodName);
            context.Out.WriteLine("    }");

            for (int ii = 0; ii < outputs.Length; ii++)
            {
                if (withStatus && outputs[ii].ValueRank == ValueRank.Scalar && !outputs[ii].IsOptional &&
                    outputs[ii].DataTypeNode!.BasicDataType is
                        BasicDataType.Boolean or BasicDataType.SByte or BasicDataType.Byte or
                        BasicDataType.Int16 or BasicDataType.UInt16 or BasicDataType.Int32 or BasicDataType.UInt32 or
                        BasicDataType.Int64 or BasicDataType.UInt64 or BasicDataType.Float or BasicDataType.Double)
                {
                    context.Out.WriteLine("    if (_outputArguments[{0}].IsNull)", ii);
                    EmitConversionFailure(context, methodName, outputs[ii].Name);
                }
                EmitOutputDeclaration(
                    context,
                    outputs[ii],
                    ii,
                    methodName,
                    typedSession,
                    targetNamespace,
                    namespaces);
            }

            // Build the return expression.
            if (outputs.Length == 1 && !withStatus)
            {
                context.Out.WriteLine(
                    "    return {0};",
                    GetLocalVariableName(outputs[0]));
                return;
            }

            context.Out.Write("    return (");
            if (withStatus)
            {
                context.Out.Write("{0}, ", statusLocal);
            }
            for (int ii = 0; ii < outputs.Length; ii++)
            {
                if (ii > 0)
                {
                    context.Out.Write(", ");
                }
                context.Out.Write(GetLocalVariableName(outputs[ii]));
            }
            context.Out.WriteLine(");");
        }

        /// <summary>
        /// Emits a single <c>var</c> declaration that unpacks one output
        /// argument from the <c>_outputArguments</c> collection. Falls back
        /// to <c>BadUnexpectedError</c> when conversion fails.
        /// </summary>
        private static void EmitOutputDeclaration(
            ILoadContext context,
            Parameter parameter,
            int index,
            string methodName,
            string typedSession,
            string targetNamespace,
            Namespace[] namespaces)
        {
            string typeName = parameter.DataTypeNode!.GetMethodArgumentTypeAsCode(
                parameter.ValueRank,
                targetNamespace,
                namespaces,
                parameter.IsOptional);
            string localName = GetLocalVariableName(parameter);

            if (typeName == "global::Opc.Ua.Variant")
            {
                context.Out.WriteLine(
                    "    {0} {1} = _outputArguments[{2}];",
                    typeName,
                    localName,
                    index);
                return;
            }

            switch (parameter.DataTypeNode!.BasicDataType)
            {
                case BasicDataType.UserDefined:
                    context.Out.WriteLine(
                        "    {0} {1};",
                        typeName,
                        localName);
                    context.Out.WriteLine(
                        "    if (_outputArguments[{0}].IsNull)",
                        index);
                    context.Out.WriteLine("    {");
                    context.Out.WriteLine(
                        "        {0} = default!;",
                        localName);
                    context.Out.WriteLine("    }");
                    context.Out.WriteLine(
                        "    else if (!_outputArguments[{0}].TryGetValue(" +
                        "out {1}, {2}.MessageContext))",
                        index,
                        localName,
                        typedSession);
                    EmitConversionFailure(context, methodName, parameter.Name);
                    break;
                default:
                    context.Out.WriteLine(
                        "    {0} {1};",
                        typeName,
                        localName);
                    context.Out.WriteLine(
                        "    if (_outputArguments[{0}].IsNull)",
                        index,
                        localName);
                    context.Out.WriteLine("    {");
                    context.Out.WriteLine(
                        "        {0} = default!;",
                        localName);
                    context.Out.WriteLine("    }");
                    context.Out.WriteLine(
                        "    else if (!_outputArguments[{0}].TryGetValue(out {1}))",
                        index,
                        localName);
                    EmitConversionFailure(context, methodName, parameter.Name);
                    break;
            }
        }

        /// <summary>
        /// Emits the <c>BadUnexpectedError</c> branch used when an output
        /// argument cannot be converted to the declared CLR type.
        /// </summary>
        private static void EmitConversionFailure(
            ILoadContext context,
            string methodName,
            string parameterName)
        {
            context.Out.WriteLine("    {");
            context.Out.WriteLine(
                "        throw new global::Opc.Ua.ServiceResultException(");
            context.Out.WriteLine(
                "            global::Opc.Ua.StatusCodes.BadUnexpectedError,");
            string message = CoreUtils.Format(
                "Method '{0}' returned an unexpected value for output '{1}'.",
                methodName,
                parameterName);
            context.Out.WriteLine("            {0});", message.AsStringLiteral());
            context.Out.WriteLine("    }");
        }

        /// <summary>
        /// Returns the C# expression used to box an input argument into a
        /// <see cref="Variant"/>.
        /// </summary>
        private static string BoxInputArgument(
            Parameter parameter,
            string targetNamespace,
            Namespace[] namespaces)
        {
            string name = GetMethodArgumentIdentifier(parameter);
            string typeName = parameter.DataTypeNode!.GetMethodArgumentTypeAsCode(
                parameter.ValueRank,
                targetNamespace,
                namespaces,
                parameter.IsOptional);
            if (typeName == "global::Opc.Ua.Variant")
            {
                return name;
            }
            switch (parameter.DataTypeNode!.BasicDataType)
            {
                case BasicDataType.UserDefined:
                    return CoreUtils.Format(
                        "global::Opc.Ua.Variant.FromStructure({0})",
                        name);
                default:
                    return CoreUtils.Format(
                        "global::Opc.Ua.Variant.From({0})",
                        name);
            }
        }

        /// <summary>
        /// Returns true when the parameter requires a non-null check at
        /// runtime (only non-nullable reference-typed inputs other than
        /// <c>String</c>).
        /// </summary>
        private static bool RequiresNullCheck(Parameter parameter)
        {
            if (parameter.IsOptional)
            {
                return false;
            }
            // ArrayOf<T> is a non-nullable value type in v16; arrays never need a null check.
            if (parameter.ValueRank != ValueRank.Scalar)
            {
                return false;
            }
            // Most BasicDataType-mapped scalars are value types in v16
            // (NodeId, ExpandedNodeId, ByteString, QualifiedName, LocalizedText,
            // DataValue, DiagnosticInfo, StatusCode, Variant, primitives, enums, etc.).
            // Strings are intentionally NOT null-checked here so that the
            // caller can pass a null subjectName / privateKeyFormat through to
            // the server (preserving the OPC UA wire semantics for optional
            // string inputs).
            return parameter.DataTypeNode!.BasicDataType == BasicDataType.UserDefined;
        }

        /// <summary>
        /// Returns the local variable name used inside the method body for
        /// an output argument. Always prefixed to avoid colliding with
        /// input parameter names.
        /// </summary>
        private static string GetLocalVariableName(Parameter parameter)
        {
            return GetOutputLocalVariableName(GetMethodArgumentIdentifier(parameter));
        }

        /// <summary>
        /// Allocates implementation names after the public parameter and tuple names have been fixed.
        /// </summary>
        private static (string Status, string Label, string Session, string Response, string Error)
            GetMethodIdentifiers(Parameter[] inputs, Parameter[] outputs)
        {
            var locals = new HashSet<string>(StringComparer.Ordinal);
            var labels = new HashSet<string>(StringComparer.Ordinal);
            foreach (Parameter input in inputs)
            {
                locals.Add(GetMethodArgumentIdentifier(input).TrimStart('@'));
            }
            foreach (Parameter output in outputs)
            {
                locals.Add(GetLocalVariableName(output));
                labels.Add(GetMethodArgumentIdentifier(output).TrimStart('@'));
            }
            return (
                Available(locals, "_callStatus"),
                Available(labels, "CallStatus"),
                Available(locals, "_typedSession"),
                Available(locals, "_completedCall"),
                Available(locals, "_projectionError"));

            static string Available(HashSet<string> names, string name)
            {
                while (names.Contains(name))
                {
                    name += "_";
                }
                return name;
            }
        }

        private static string GetOutputLocalVariableName(string identifier)
        {
            return "_" + identifier.TrimStart('@');
        }

        private static IEnumerable<string> GetMethodArgumentCollisionIdentifiers(
            string identifier,
            bool output)
        {
            yield return identifier;
            if (output)
            {
                yield return GetOutputLocalVariableName(identifier);
            }
        }

        private static string GetMethodArgumentIdentifier(Parameter parameter)
        {
            return parameter.GetGeneratedCodeIdentifier(
                scope: s_methodArgumentCodeNameScope);
        }

        private const string kStandardUaNamespaceUri = "http://opcfoundation.org/UA/";
        private const string kStandardUaProxyNamespace = "Opc.Ua";
        private const string kRootBaseClass = "global::Opc.Ua.ObjectTypeClient";

        private static readonly MethodArgumentCodeNameScope s_methodArgumentCodeNameScope = new(
            GetMethodArgumentCollisionIdentifiers,
            "_",
            "await",
            "ct",
            "cancellationToken",
            "context",
            "inputArguments",
            "method",
            "nameof",
            "objectId",
            "outputArguments",
            "_outputArguments",
            "results",
            "serviceResult",
            "ServiceResult");

        private readonly IGeneratorContext m_context;
        private readonly Microsoft.Extensions.Logging.ILogger m_logger;
        private HashSet<string>? m_inheritedMethodNames;
        private HashSet<string>? m_inheritedMethodSignatures;
        private HashSet<string>? m_inheritedAccessorNames;
        private HashSet<string>? m_inheritedObjectChildNames;
    }
}
