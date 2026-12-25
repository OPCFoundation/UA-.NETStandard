// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.SourceGeneration
{
    /// <summary>
    /// Template strings
    /// </summary>
    internal static class DataTypeTemplates
    {
        /// <summary>
        /// Base data type and node state files
        /// </summary>
        public static readonly TemplateString File = TemplateString.Parse(
            $$"""
            {{Tokens.CodeHeader}}

            {{Tokens.ListOfImports}}

            namespace {{Tokens.NamespacePrefix}}
            {
                {{Tokens.ListOfTypes}}

                #if !OPCUA_OMIT_APPLICATION_VALUE_VISITORS
                {{ApplicationValueContainers}}
                #endif

                {{Tokens.ListOfPooledExtensions}}

                {{Tokens.ListOfTypeActivators}}

                /// <summary>
                /// Data type definitions for all classes in the {{Tokens.NamespaceUri}} namespace.
                /// </summary>
                [global::System.CodeDom.Compiler.GeneratedCodeAttribute("{{Tokens.Tool}}", "{{Tokens.Version}}")]
                #if !OPCUA_FUZZING_COVERAGE
                [global::System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverageAttribute()]
                #endif
                public static partial class DataTypeDefinitions
                {
                    {{Tokens.ListOfDataTypeDefinitions}}
                }

                /// <summary>
                /// Extensions that add functionality from the {{Tokens.NamespaceUri}} namespace.
                /// </summary>
                public static partial class {{Tokens.Namespace}}Extensions
                {
                    /// <summary>
                    /// Adds all encodeables of the {{Tokens.NamespaceUri}} namespace to the
                    /// IEncodeableFactoryBuilder.
                    /// </summary>
                    /// <param name="builder">The factory builder.</param>
                    /// <returns>The factory builder passed as parameter.</returns>
                    [global::System.CodeDom.Compiler.GeneratedCodeAttribute("{{Tokens.Tool}}", "{{Tokens.Version}}")]
                    #if !OPCUA_FUZZING_COVERAGE
                    [global::System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverageAttribute()]
                    #endif
                    public static global::Opc.Ua.IEncodeableFactoryBuilder Add{{Tokens.Namespace}}(
                        this global::Opc.Ua.IEncodeableFactoryBuilder builder)
                    {
                        {{Tokens.ListOfActivatorRegistrations}}

                        return builder;
                    }
                }
            }
            """);

        /// <summary>
        /// Structure definition declaration
        /// </summary>
        public static readonly TemplateString StructureDefinition = TemplateString.Parse(
            $$"""
            /// <summary>
            /// The structure definition for the {{Tokens.BrowseName}} DataType.
            /// </summary>
            public static global::Opc.Ua.StructureDefinition Create{{Tokens.ClassName}}(
                global::Opc.Ua.NamespaceTable namespaceUris)
            {
                return new global::Opc.Ua.StructureDefinition
                {
                    BaseDataType = {{Tokens.BaseType}},
                    StructureType = global::Opc.Ua.StructureType.{{Tokens.StructureType}},
                    FirstExplicitFieldIndex = {{Tokens.FirstExplicitFieldIndex}},
                    Fields = new global::Opc.Ua.StructureField[]
                    {
                        {{Tokens.ListOfFields}}
                    }
                };
            }
            """);

        /// <summary>
        /// Structure definition field
        /// </summary>
        public static readonly TemplateString StructureField = TemplateString.Parse(
            $$"""
            new global::Opc.Ua.StructureField
            {
                Name = {{Tokens.FieldName}},
                DataType = {{Tokens.DataType}},
                ValueRank = {{Tokens.ValueRank}},
                ArrayDimensions = {{Tokens.ArrayDimensions}},
                IsOptional = {{Tokens.IsOptional}},
                Description = {{Tokens.Description}}
            },
            """);

        /// <summary>
        /// Enum definition
        /// </summary>
        public static readonly TemplateString EnumDefinition = TemplateString.Parse(
            $$"""
            /// <summary>
            /// The enum definition for the {{Tokens.BrowseName}} DataType.
            /// </summary>
            public static global::Opc.Ua.EnumDefinition Create{{Tokens.ClassName}}(
                global::Opc.Ua.NamespaceTable namespaceUris)
            {
                return new global::Opc.Ua.EnumDefinition
                {
                    IsOptionSet = {{Tokens.IsOptionSet}},
                    Fields = new global::Opc.Ua.EnumField[]
                    {
                        {{Tokens.ListOfFields}}
                    }
                };
            }
            """);

        /// <summary>
        /// Enum field
        /// </summary>
        public static readonly TemplateString EnumField = TemplateString.Parse(
            $$"""
            new global::Opc.Ua.EnumField
            {
                Name = {{Tokens.FieldName}},
                DisplayName = {{Tokens.DisplayName}},
                Value = {{Tokens.ValueCode}},
                Description = {{Tokens.Description}}
            },
            """);

        /// <summary>
        /// Encodeable type activator
        /// </summary>
        public static readonly TemplateString StructureActivatorClass = TemplateString.Parse(
            $$"""
            [global::System.CodeDom.Compiler.GeneratedCodeAttribute("{{Tokens.Tool}}", "{{Tokens.Version}}")]
            #if !OPCUA_FUZZING_COVERAGE
            [global::System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverageAttribute()]
            #endif
            public sealed class {{Tokens.ClassName}}Activator : global::Opc.Ua.EncodeableType<{{Tokens.ClassName}}>
            {
                /// <summary>
                /// The singleton instance of the activator.
                /// </summary>
                public static readonly {{Tokens.ClassName}}Activator Instance
                    = new {{Tokens.ClassName}}Activator();

                /// <inheritdoc/>
                public override global::System.Xml.XmlQualifiedName XmlName { get; } =
                    new global::System.Xml.XmlQualifiedName("{{Tokens.ClassName}}", {{Tokens.XmlNamespaceUri}});

                /// <inheritdoc/>
                public override global::Opc.Ua.IEncodeable CreateInstance()
                {
                    return new {{Tokens.ClassName}}();
                }
            }
            """);

        /// <summary>
        /// Pooled-encodeable activator. Emitted in place of
        /// <see cref="StructureActivatorClass"/> when the design XML
        /// marks the complex type with <c>Poolable="true"</c>. Derives
        /// from <c>PooledEncodeableType&lt;T&gt;</c> so the activator
        /// itself owns a bounded per-type pool. The
        /// <c>InitializeRent</c> override clears the per-instance
        /// pooled sentinel each time an instance is handed out so the
        /// next <c>Reuse()</c> call does real work instead of being
        /// no-op'd by the idempotency guard.
        /// </summary>
        public static readonly TemplateString PooledStructureActivatorClass = TemplateString.Parse(
            $$"""
            [global::System.CodeDom.Compiler.GeneratedCodeAttribute("{{Tokens.Tool}}", "{{Tokens.Version}}")]
            #if !OPCUA_FUZZING_COVERAGE
            [global::System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverageAttribute()]
            #endif
            public sealed class {{Tokens.ClassName}}Activator : global::Opc.Ua.PooledEncodeableType<{{Tokens.ClassName}}>
            {
                /// <summary>
                /// The singleton instance of the activator.
                /// </summary>
                public static readonly {{Tokens.ClassName}}Activator Instance
                    = new {{Tokens.ClassName}}Activator();

                /// <inheritdoc/>
                public override global::System.Xml.XmlQualifiedName XmlName { get; } =
                    new global::System.Xml.XmlQualifiedName("{{Tokens.ClassName}}", {{Tokens.XmlNamespaceUri}});

                /// <inheritdoc/>
                protected override void InitializeRent({{Tokens.ClassName}} instance)
                {
                    instance.ClearPooledSentinel();
                }
            }
            """);

        /// <summary>
        /// Supplemental partial-class body emitted for complex types
        /// tagged <c>Poolable="true"</c>. Adds
        /// <see cref="IPooledEncodeable"/> to the type's base list,
        /// declares the per-instance pooled sentinel, and implements
        /// <c>Reuse()</c> as a CAS-guarded idempotent field reset
        /// that returns the instance to its activator's pool. The
        /// existing <see cref="Class"/> / <see cref="DerivedClass"/>
        /// / <see cref="ClassWithOptionalFields"/> /
        /// <see cref="DerivedClassWithOptionalFields"/> body is
        /// emitted unchanged; this template is appended after it.
        /// </summary>
        public static readonly TemplateString PooledExtensionClass = TemplateString.Parse(
            $$"""
            public partial class {{Tokens.ClassName}} : global::Opc.Ua.IPooledEncodeable
            {
                private int m_pooledSentinel;

                /// <inheritdoc/>
                public void Reuse()
                {
                    ReuseCore();
                }

                /// <summary>
                /// Resets the instance and returns it to the pool of its
                /// runtime type, also when <c>Reuse()</c> is called through
                /// a reference typed as a base class.
                /// </summary>
                protected virtual void ReuseCore()
                {
                    if (global::System.Threading.Interlocked.CompareExchange(
                        ref m_pooledSentinel, 1, 0) != 0)
                    {
                        return;
                    }
                    ResetForReuse();
                    {{Tokens.ClassName}}Activator.Instance.Return(this);
                }

                /// <summary>
                /// Resets every field, including the inherited ones, the
                /// encoding mask and the switch field, to the value a newly
                /// constructed instance has. A pooled instance is handed out
                /// again without running the constructor.
                /// </summary>
                protected virtual void ResetForReuse()
                {
                    {{Tokens.ListOfFieldResets}}
                    Initialize();
                }

                internal void ClearPooledSentinel()
                {
                    global::System.Threading.Volatile.Write(ref m_pooledSentinel, 0);
                }
            }
            """);

        /// <summary>
        /// Variant of <see cref="PooledExtensionClass"/> for derived
        /// types whose base class already declares Reuse and
        /// ClearPooledSentinel. Uses <c>new</c> on the public/internal
        /// methods to hide the inherited versions so each concrete type
        /// routes through its own activator's pool. The sentinel field
        /// is always <c>private</c> (not inherited) so no <c>new</c>
        /// is needed on it.
        /// </summary>
        public static readonly TemplateString DerivedPooledExtensionClass = TemplateString.Parse(
            $$"""
            public partial class {{Tokens.ClassName}} : global::Opc.Ua.IPooledEncodeable
            {
                private int m_pooledSentinel;

                /// <inheritdoc/>
                public new void Reuse()
                {
                    ReuseCore();
                }

                /// <inheritdoc/>
                protected override void ReuseCore()
                {
                    if (global::System.Threading.Interlocked.CompareExchange(
                        ref m_pooledSentinel, 1, 0) != 0)
                    {
                        return;
                    }
                    ResetForReuse();
                    {{Tokens.ClassName}}Activator.Instance.Return(this);
                }

                /// <inheritdoc/>
                protected override void ResetForReuse()
                {
                    base.ResetForReuse();
                    {{Tokens.ListOfFieldResets}}
                    Initialize();
                }

                internal new void ClearPooledSentinel()
                {
                    global::System.Threading.Volatile.Write(ref m_pooledSentinel, 0);
                }
            }
            """);

        /// <summary>
        /// Variant of <see cref="DerivedPooledExtensionClass"/> for derived
        /// types whose nearest pooled base is generated by another model.
        /// That base may live in an assembly built by an older generator
        /// without the overridable <c>ResetForReuse()</c>, so it is neither
        /// overridden nor called: this type declares its own and resets
        /// every field, the inherited ones through their properties. The
        /// base's <c>ResetForReuse()</c> and <c>ClearPooledSentinel()</c>
        /// may not exist or not be accessible, so <c>new</c> may not hide
        /// anything there (CS0109).
        /// </summary>
        public static readonly TemplateString ForeignDerivedPooledExtensionClass = TemplateString.Parse(
            $$"""
            public partial class {{Tokens.ClassName}} : global::Opc.Ua.IPooledEncodeable
            {
                private int m_pooledSentinel;

                /// <inheritdoc/>
                public new void Reuse()
                {
                    ReuseCore();
                }

            #pragma warning disable CS0109 // The member does not hide an accessible member
                /// <summary>
                /// Resets the instance and returns it to the pool of its
                /// runtime type, also when <c>Reuse()</c> is called through
                /// a reference typed as this class.
                /// </summary>
                protected new virtual void ReuseCore()
                {
                    if (global::System.Threading.Interlocked.CompareExchange(
                        ref m_pooledSentinel, 1, 0) != 0)
                    {
                        return;
                    }
                    ResetForReuse();
                    {{Tokens.ClassName}}Activator.Instance.Return(this);
                }

                /// <summary>
                /// Resets every field, including the inherited ones, the
                /// encoding mask and the switch field, to the value a newly
                /// constructed instance has. A pooled instance is handed out
                /// again without running the constructor.
                /// </summary>
                protected new virtual void ResetForReuse()
                {
                    {{Tokens.ListOfFieldResets}}
                    Initialize();
                }

                internal new void ClearPooledSentinel()
                {
                    global::System.Threading.Volatile.Write(ref m_pooledSentinel, 0);
                }
            #pragma warning restore CS0109
            }
            """);

        /// <summary>
        /// Encodeable type activator builder registration
        /// </summary>
        public static readonly TemplateString StructureActivatorRegistration = TemplateString.Parse(
            $$"""
            // Add encodeable activator for {{Tokens.BrowseName}}
            builder = builder
                .AddEncodeableType(DataTypeIds.{{Tokens.BrowseName}}, {{Tokens.ClassName}}Activator.Instance)
                .AddEncodeableType({{Tokens.BinaryEncodingId}}, {{Tokens.ClassName}}Activator.Instance)
                .AddEncodeableType({{Tokens.XmlEncodingId}}, {{Tokens.ClassName}}Activator.Instance);
            """);

        /// <summary>
        /// Enumeration activator
        /// </summary>
        public static readonly TemplateString EnumerationActivatorClass = TemplateString.Parse(
            $$"""
            [global::System.CodeDom.Compiler.GeneratedCodeAttribute("{{Tokens.Tool}}", "{{Tokens.Version}}")]
            #if !OPCUA_FUZZING_COVERAGE
            [global::System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverageAttribute()]
            #endif
            public sealed class {{Tokens.ClassName}}Activator : global::Opc.Ua.EnumeratedType<{{Tokens.ClassName}}>
            {
                /// <summary>
                /// The singleton instance of the activator.
                /// </summary>
                public static readonly {{Tokens.ClassName}}Activator Instance
                    = new {{Tokens.ClassName}}Activator();

                /// <inheritdoc/>
                public override global::System.Xml.XmlQualifiedName XmlName { get; } =
                    new global::System.Xml.XmlQualifiedName("{{Tokens.ClassName}}", {{Tokens.XmlNamespaceUri}});
            }
            """);

        /// <summary>
        /// Encodeable type activator that also exposes the data type definition.
        /// Used only where a matching DataTypeDefinitions.Create method is emitted.
        /// </summary>
        public static readonly TemplateString StructureActivatorClassWithDefinition = TemplateString.Parse(
            $$"""
            [global::System.CodeDom.Compiler.GeneratedCodeAttribute("{{Tokens.Tool}}", "{{Tokens.Version}}")]
            #if !OPCUA_FUZZING_COVERAGE
            [global::System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverageAttribute()]
            #endif
            public sealed class {{Tokens.ClassName}}Activator : global::Opc.Ua.EncodeableType<{{Tokens.ClassName}}>
            {
                /// <summary>
                /// The singleton instance of the activator.
                /// </summary>
                public static readonly {{Tokens.ClassName}}Activator Instance
                    = new {{Tokens.ClassName}}Activator();

                /// <inheritdoc/>
                public override global::System.Xml.XmlQualifiedName XmlName { get; } =
                    new global::System.Xml.XmlQualifiedName("{{Tokens.ClassName}}", {{Tokens.XmlNamespaceUri}});

                /// <inheritdoc/>
                public override global::Opc.Ua.IEncodeable CreateInstance()
                {
                    return new {{Tokens.ClassName}}();
                }

                /// <inheritdoc/>
                public override global::Opc.Ua.DataTypeDefinition GetDataTypeDefinition(
                    global::Opc.Ua.NamespaceTable namespaceUris)
                {
                    return DataTypeDefinitions.Create{{Tokens.ClassName}}(namespaceUris);
                }
            }
            """);

        /// <summary>
        /// Pooled encodeable type activator that also exposes the data type definition.
        /// </summary>
        public static readonly TemplateString PooledStructureActivatorClassWithDefinition = TemplateString.Parse(
            $$"""
            [global::System.CodeDom.Compiler.GeneratedCodeAttribute("{{Tokens.Tool}}", "{{Tokens.Version}}")]
            #if !OPCUA_FUZZING_COVERAGE
            [global::System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverageAttribute()]
            #endif
            public sealed class {{Tokens.ClassName}}Activator : global::Opc.Ua.PooledEncodeableType<{{Tokens.ClassName}}>
            {
                /// <summary>
                /// The singleton instance of the activator.
                /// </summary>
                public static readonly {{Tokens.ClassName}}Activator Instance
                    = new {{Tokens.ClassName}}Activator();

                /// <inheritdoc/>
                public override global::System.Xml.XmlQualifiedName XmlName { get; } =
                    new global::System.Xml.XmlQualifiedName("{{Tokens.ClassName}}", {{Tokens.XmlNamespaceUri}});

                /// <inheritdoc/>
                protected override void InitializeRent({{Tokens.ClassName}} instance)
                {
                    instance.ClearPooledSentinel();
                }

                /// <inheritdoc/>
                public override global::Opc.Ua.DataTypeDefinition GetDataTypeDefinition(
                    global::Opc.Ua.NamespaceTable namespaceUris)
                {
                    return DataTypeDefinitions.Create{{Tokens.ClassName}}(namespaceUris);
                }
            }
            """);

        /// <summary>
        /// Enumeration activator that also exposes the data type definition.
        /// </summary>
        public static readonly TemplateString EnumerationActivatorClassWithDefinition = TemplateString.Parse(
            $$"""
            [global::System.CodeDom.Compiler.GeneratedCodeAttribute("{{Tokens.Tool}}", "{{Tokens.Version}}")]
            #if !OPCUA_FUZZING_COVERAGE
            [global::System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverageAttribute()]
            #endif
            public sealed class {{Tokens.ClassName}}Activator : global::Opc.Ua.EnumeratedType<{{Tokens.ClassName}}>
            {
                /// <summary>
                /// The singleton instance of the activator.
                /// </summary>
                public static readonly {{Tokens.ClassName}}Activator Instance
                    = new {{Tokens.ClassName}}Activator();

                /// <inheritdoc/>
                public override global::System.Xml.XmlQualifiedName XmlName { get; } =
                    new global::System.Xml.XmlQualifiedName("{{Tokens.ClassName}}", {{Tokens.XmlNamespaceUri}});

                /// <inheritdoc/>
                public override global::Opc.Ua.DataTypeDefinition GetDataTypeDefinition(
                    global::Opc.Ua.NamespaceTable namespaceUris)
                {
                    return DataTypeDefinitions.Create{{Tokens.ClassName}}(namespaceUris);
                }
            }
            """);

        /// <summary>
        /// Enumeration activator builder registration
        /// </summary>
        public static readonly TemplateString EnumerationActivatorRegistration = TemplateString.Parse(
            $$"""
            // Add enumerated type activator for {{Tokens.BrowseName}}
            builder = builder
                .AddEnumeratedType(DataTypeIds.{{Tokens.BrowseName}}, {{Tokens.ClassName}}Activator.Instance)
                .AddEnumeratedType({{Tokens.BinaryEncodingId}}, {{Tokens.ClassName}}Activator.Instance)
                .AddEnumeratedType({{Tokens.XmlEncodingId}}, {{Tokens.ClassName}}Activator.Instance);
            """);

        /// <summary>
        /// A union data type
        /// </summary>
        public static readonly TemplateString UnionClass = TemplateString.Parse(
            $$"""
            /// <summary>
            /// The field bitmask for the {{Tokens.ClassName}} class.
            /// </summary>
            public enum {{Tokens.ClassName}}Fields : uint
            {
                None = 0,
                {{Tokens.ListOfSwitchFields}}
            }

            /// <summary>
            /// The {{Tokens.BrowseName}} DataType.
            /// </summary>
            [global::System.CodeDom.Compiler.GeneratedCodeAttribute("{{Tokens.Tool}}", "{{Tokens.Version}}")]
            #if !OPCUA_FUZZING_COVERAGE
            [global::System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverageAttribute()]
            #endif
            [global::System.Runtime.Serialization.DataContractAttribute(Namespace = {{Tokens.XmlNamespaceUri}})]
            public partial class {{Tokens.ClassName}} :
                global::System.IEquatable<{{Tokens.ClassName}}>,
                global::Opc.Ua.IEncodeable
            {
                /// <summary>
                /// The default constructor.
                /// </summary>
                public {{Tokens.ClassName}}()
                {
                    Initialize();
                }

                /// <inheritdoc/>
                [global::System.Runtime.Serialization.OnDeserializing]
                private void Initialize(global::System.Runtime.Serialization.StreamingContext context)
                {
                    Initialize();
                }

                /// <summary>
                /// Initialize the object.
                /// </summary>
                private void Initialize()
                {
                    SwitchField = {{Tokens.ClassName}}Fields.None;
                    {{Tokens.ListOfFieldInitializers}}
                }

                /// <summary>
                /// The switch field for the union.
                /// </summary>
                [global::System.Runtime.Serialization.DataMember(Name = "SwitchField", IsRequired = true, Order = 0)]
                public {{Tokens.ClassName}}Fields SwitchField { get; set; }

                {{Tokens.ListOfProperties}}

                /// <inheritdoc/>
                public virtual global::Opc.Ua.ExpandedNodeId TypeId => DataTypeIds.{{Tokens.BrowseName}};

                /// <inheritdoc/>
                public virtual global::Opc.Ua.ExpandedNodeId BinaryEncodingId => {{Tokens.BinaryEncodingId}};

                /// <inheritdoc/>
                public virtual global::Opc.Ua.ExpandedNodeId XmlEncodingId => {{Tokens.XmlEncodingId}};

                /// <inheritdoc/>
                public virtual void Encode(global::Opc.Ua.IEncoder encoder)
                {
                    encoder.PushNamespace({{Tokens.XmlNamespaceUri}});
                    encoder.WriteSwitchField((uint)SwitchField, out var fieldName);

                    switch (SwitchField)
                    {
                        {{Tokens.ListOfEncodedFields}}
                        default:
                        {
                            break;
                        }
                    }

                    encoder.PopNamespace();
                }

                /// <inheritdoc/>
                public virtual void Decode(global::Opc.Ua.IDecoder decoder)
                {
                    decoder.PushNamespace({{Tokens.XmlNamespaceUri}});
                    SwitchField = ({{Tokens.ClassName}}Fields)decoder.ReadSwitchField(
                        m_FieldNames,
                        out var fieldName);

                    switch (SwitchField)
                    {
                        {{Tokens.ListOfDecodedFields}}
                        default:
                        {
                            break;
                        }
                    }

                    decoder.PopNamespace();
                }

                /// <inheritdoc/>
                public virtual bool IsEqual(global::Opc.Ua.IEncodeable? encodeable)
                {
                    if (encodeable is null)
                    {
                        return false;
                    }

                    if (object.ReferenceEquals(this, encodeable))
                    {
                        return true;
                    }

                    {{Tokens.BrowseName}}? value = encodeable as {{Tokens.BrowseName}};

                    if (value is null)
                    {
                        return false;
                    }

                    if (value.SwitchField != this.SwitchField) return false;

                    switch (SwitchField)
                    {
                        {{Tokens.ListOfComparedFields}}
                        default:
                        {
                            break;
                        }
                    }

                    return true;
                }

                /// <inheritdoc/>
                public static bool operator ==({{Tokens.ClassName}}? left, {{Tokens.ClassName}}? right)
                {
                    return left is null ? right is null : left.Equals(right);
                }

                /// <inheritdoc/>
                public static bool operator !=({{Tokens.ClassName}}? left, {{Tokens.ClassName}}? right)
                {
                    return !(left == right);
                }

                /// <inheritdoc/>
                public bool Equals({{Tokens.ClassName}}? other)
                {
                    return IsEqual((global::Opc.Ua.IEncodeable)other);
                }

                /// <inheritdoc/>
                public override bool Equals(object? obj)
                {
                    return IsEqual(obj as global::Opc.Ua.IEncodeable);
                }

                /// <inheritdoc/>
                public override int GetHashCode()
                {
                    int hashCode = 43624234;
                    {{Tokens.ListOfChildHashes}}
                    return hashCode;
                }

                /// <inheritdoc/>
                public override string ToString()
                {
                    global::System.Text.StringBuilder sb = new global::System.Text.StringBuilder("{{Tokens.ClassName}}")
                        .AppendLine();
                    {{Tokens.ListOfAppendStringFields}}
                    return sb.ToString();
                }

                /// <inheritdoc/>
                public virtual object Clone()
                {
                    return ({{Tokens.ClassName}})this.MemberwiseClone();
                }

                /// <inheritdoc/>
                public new object MemberwiseClone()
                {
                    {{Tokens.ClassName}} clone = ({{Tokens.ClassName}})base.MemberwiseClone();

                    clone.SwitchField = this.SwitchField;

                    switch (SwitchField)
                    {
                        {{Tokens.ListOfClonedFields}}
                        default:
                        {
                            break;
                        }
                    }

                    return clone;
                }

                {{Tokens.ListOfFields}}

                private static readonly string[] m_FieldNames = new string[]
                {
                    {{Tokens.ListOfSwitchFieldNames}}
                };
            }

            """);

        /// <summary>
        /// Derived data type with optional fields
        /// </summary>
        public static readonly TemplateString DerivedClassWithOptionalFields = TemplateString.Parse(
            $$"""
            /// <summary>
            /// The field bitmask for the {{Tokens.ClassName}} class.
            /// </summary>
            [global::System.Flags]
            public enum {{Tokens.ClassName}}Fields : uint
            {
                None = 0,
                {{Tokens.ListOfEncodingMaskFields}}
            }

            /// <summary>
            /// The {{Tokens.BrowseName}} DataType.
            /// </summary>
            [global::System.CodeDom.Compiler.GeneratedCodeAttribute("{{Tokens.Tool}}", "{{Tokens.Version}}")]
            #if !OPCUA_FUZZING_COVERAGE
            [global::System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverageAttribute()]
            #endif
            [global::System.Runtime.Serialization.DataContractAttribute(Namespace = {{Tokens.XmlNamespaceUri}})]
            public partial class {{Tokens.ClassName}} : {{Tokens.BaseType}}, global::System.IEquatable<{{Tokens.ClassName}}>
            {
                /// <summary>
                /// The default constructor.
                /// </summary>
                public {{Tokens.ClassName}}()
                {
                    Initialize();
                }

                /// <inheritdoc/>
                [global::System.Runtime.Serialization.OnDeserializing]
                private void Initialize(global::System.Runtime.Serialization.StreamingContext context)
                {
                    Initialize();
                }

                /// <summary>
                /// Initialize the object.
                /// </summary>
                private void Initialize()
                {
                    EncodingMask = (uint){{Tokens.ClassName}}Fields.None;
                    {{Tokens.ListOfFieldInitializers}}
                }

                {{Tokens.ListOfProperties}}

                /// <summary>
                /// The encoding mask for the optional fields.
                /// </summary>
                [global::System.Runtime.Serialization.DataMember(Name = "EncodingMask", IsRequired = true, Order = 0)]
                public {{Tokens.EncodingMaskModifier}}uint EncodingMask { get; set; }

                /// <summary>
                /// The complete list of optional field names for this structure.
                /// </summary>
                protected {{Tokens.EncodingMaskFieldNamesModifier}}global::System.Collections.Generic.IList<string> EncodingMaskFieldNames
                    => m_FieldNames;

                /// <inheritdoc/>
                public override global::Opc.Ua.ExpandedNodeId TypeId => DataTypeIds.{{Tokens.BrowseName}};

                /// <inheritdoc/>
                public override global::Opc.Ua.ExpandedNodeId BinaryEncodingId => {{Tokens.BinaryEncodingId}};

                /// <inheritdoc/>
                public override global::Opc.Ua.ExpandedNodeId XmlEncodingId  => {{Tokens.XmlEncodingId}};

                /// <inheritdoc/>
                public override void Encode(global::Opc.Ua.IEncoder encoder)
                {
                    {{Tokens.EncodingMaskEncode}}
                    base.Encode(encoder);

                    encoder.PushNamespace({{Tokens.XmlNamespaceUri}});
                    {{Tokens.ListOfEncodedFields}}
                    encoder.PopNamespace();
                }

                /// <inheritdoc/>
                public override void Decode(global::Opc.Ua.IDecoder decoder)
                {
                    {{Tokens.EncodingMaskDecode}}
                    base.Decode(decoder);

                    decoder.PushNamespace({{Tokens.XmlNamespaceUri}});
                    {{Tokens.ListOfDecodedFields}}
                    decoder.PopNamespace();
                }

                /// <inheritdoc/>
                public override bool IsEqual(global::Opc.Ua.IEncodeable? encodeable)
                {
                    if (encodeable is null)
                    {
                        return false;
                    }

                    if (object.ReferenceEquals(this, encodeable))
                    {
                        return true;
                    }

                    {{Tokens.BrowseName}}? value = encodeable as {{Tokens.BrowseName}};

                    if (value is null)
                    {
                        return false;
                    }

                    // The optional fields below are only compared when this
                    // instance's mask bit is set: the masks must match first,
                    // otherwise equality is asymmetric. A base without optional
                    // fields does not compare the mask itself.
                    if (value.EncodingMask != this.EncodingMask) return false;

                    {{Tokens.ListOfComparedFields}}

                    return base.IsEqual(encodeable);
                }

                /// <inheritdoc/>
                public static bool operator ==({{Tokens.ClassName}}? left, {{Tokens.ClassName}}? right)
                {
                    return left is null ? right is null : left.Equals(right);
                }

                /// <inheritdoc/>
                public static bool operator !=({{Tokens.ClassName}}? left, {{Tokens.ClassName}}? right)
                {
                    return !(left == right);
                }

                /// <inheritdoc/>
                public bool Equals({{Tokens.ClassName}}? other)
                {
                    return IsEqual((global::Opc.Ua.IEncodeable)other);
                }

                /// <inheritdoc/>
                public override bool Equals(object? obj)
                {
                    return IsEqual(obj as global::Opc.Ua.IEncodeable);
                }

                /// <inheritdoc/>
                public override int GetHashCode()
                {
                    int hashCode = base.GetHashCode();
                    {{Tokens.ListOfChildHashes}}
                    return hashCode;
                }

                /// <inheritdoc/>
                public override string ToString()
                {
                    global::System.Text.StringBuilder sb = new global::System.Text.StringBuilder("{{Tokens.ClassName}}")
                        .AppendLine();
                    {{Tokens.ListOfAppendStringFields}}
                    return sb.ToString();
                }

                /// <inheritdoc/>
                public override object Clone()
                {
                    return ({{Tokens.ClassName}})this.MemberwiseClone();
                }

                /// <inheritdoc/>
                public new object MemberwiseClone()
                {
                    {{Tokens.ClassName}} clone = ({{Tokens.ClassName}})base.MemberwiseClone();
                    {{Tokens.ListOfClonedFields}}
                    return clone;
                }

                {{Tokens.ListOfFields}}

                private static readonly string[] m_FieldNames = new string[]
                {
                    {{Tokens.ListOfEncodingMaskFieldNames}}
                };
            }

            """);

        /// <summary>
        /// Class with optional fields
        /// </summary>
        public static readonly TemplateString ClassWithOptionalFields = TemplateString.Parse(
            $$"""
            /// <summary>
            /// The field bitmask for the {{Tokens.ClassName}} class.
            /// </summary>
            [global::System.Flags]
            public enum {{Tokens.ClassName}}Fields : uint
            {
                None = 0,
                {{Tokens.ListOfEncodingMaskFields}}
            }

            /// <summary>
            /// The {{Tokens.BrowseName}} DataType.
            /// </summary>
            [global::System.CodeDom.Compiler.GeneratedCodeAttribute("{{Tokens.Tool}}", "{{Tokens.Version}}")]
            #if !OPCUA_FUZZING_COVERAGE
            [global::System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverageAttribute()]
            #endif
            [global::System.Runtime.Serialization.DataContractAttribute(Namespace = {{Tokens.XmlNamespaceUri}})]
            public partial class {{Tokens.ClassName}} :
                global::System.IEquatable<{{Tokens.ClassName}}>,
                global::Opc.Ua.IEncodeable
            {
                /// <summary>
                /// The default constructor.
                /// </summary>
                public {{Tokens.ClassName}}()
                {
                    Initialize();
                }

                /// <inheritdoc/>
                [global::System.Runtime.Serialization.OnDeserializing]
                private void Initialize(global::System.Runtime.Serialization.StreamingContext context)
                {
                    Initialize();
                }

                /// <summary>
                /// Initialize the object.
                /// </summary>
                private void Initialize()
                {
                    EncodingMask = (uint){{Tokens.ClassName}}Fields.None;
                    {{Tokens.ListOfFieldInitializers}}
                }

                /// <summary>
                /// The encoding mask for the optional fields.
                /// </summary>
                [global::System.Runtime.Serialization.DataMember(Name = "EncodingMask", IsRequired = true, Order = 0)]
                public virtual uint EncodingMask { get; set; }

                /// <summary>
                /// The complete list of optional field names for this structure.
                /// </summary>
                protected virtual global::System.Collections.Generic.IList<string> EncodingMaskFieldNames
                    => m_FieldNames;

                {{Tokens.ListOfProperties}}

                /// <inheritdoc/>
                public virtual global::Opc.Ua.ExpandedNodeId TypeId => DataTypeIds.{{Tokens.BrowseName}};

                /// <inheritdoc/>
                public virtual global::Opc.Ua.ExpandedNodeId BinaryEncodingId => {{Tokens.BinaryEncodingId}};

                /// <inheritdoc/>
                public virtual global::Opc.Ua.ExpandedNodeId XmlEncodingId  => {{Tokens.XmlEncodingId}};

                /// <inheritdoc/>
                public virtual void Encode(global::Opc.Ua.IEncoder encoder)
                {
                    encoder.PushNamespace({{Tokens.XmlNamespaceUri}});
                    encoder.WriteEncodingMask((uint)EncodingMask);
                    {{Tokens.ListOfEncodedFields}}
                    encoder.PopNamespace();
                }

                /// <inheritdoc/>
                public virtual void Decode(global::Opc.Ua.IDecoder decoder)
                {
                    decoder.PushNamespace({{Tokens.XmlNamespaceUri}});
                    EncodingMask = decoder.ReadEncodingMask(EncodingMaskFieldNames);
                    {{Tokens.ListOfDecodedFields}}
                    decoder.PopNamespace();
                }

                /// <inheritdoc/>
                public virtual bool IsEqual(global::Opc.Ua.IEncodeable? encodeable)
                {
                    if (encodeable is null)
                    {
                        return false;
                    }

                    if (object.ReferenceEquals(this, encodeable))
                    {
                        return true;
                    }

                    {{Tokens.BrowseName}}? value = encodeable as {{Tokens.BrowseName}};

                    if (value is null)
                    {
                        return false;
                    }

                    if (value.EncodingMask != this.EncodingMask) return false;

                    {{Tokens.ListOfComparedFields}}

                    return true;
                }

                /// <inheritdoc/>
                public static bool operator ==({{Tokens.ClassName}}? left, {{Tokens.ClassName}}? right)
                {
                    return left is null ? right is null : left.Equals(right);
                }

                /// <inheritdoc/>
                public static bool operator !=({{Tokens.ClassName}}? left, {{Tokens.ClassName}}? right)
                {
                    return !(left == right);
                }

                /// <inheritdoc/>
                public bool Equals({{Tokens.ClassName}}? other)
                {
                    return IsEqual((global::Opc.Ua.IEncodeable)other);
                }

                /// <inheritdoc/>
                public override bool Equals(object? obj)
                {
                    return IsEqual(obj as global::Opc.Ua.IEncodeable);
                }

                /// <inheritdoc/>
                public override int GetHashCode()
                {
                    int hashCode = 43624234;
                    {{Tokens.ListOfChildHashes}}
                    return hashCode;
                }

                /// <inheritdoc/>
                public override string ToString()
                {
                    global::System.Text.StringBuilder sb = new global::System.Text.StringBuilder("{{Tokens.ClassName}}")
                        .AppendLine();
                    {{Tokens.ListOfAppendStringFields}}
                    return sb.ToString();
                }

                /// <inheritdoc/>
                public virtual object Clone()
                {
                    return ({{Tokens.ClassName}})this.MemberwiseClone();
                }

                /// <inheritdoc/>
                public new object MemberwiseClone()
                {
                    {{Tokens.ClassName}} clone = ({{Tokens.ClassName}})base.MemberwiseClone();
                    clone.EncodingMask = this.EncodingMask;
                    {{Tokens.ListOfClonedFields}}
                    return clone;
                }

                {{Tokens.ListOfFields}}

                private static readonly string[] m_FieldNames = new string[]
                {
                    {{Tokens.ListOfEncodingMaskFieldNames}}
                };
            }

            """);

        /// <summary>
        /// Data type class
        /// </summary>
        public static readonly TemplateString Class = TemplateString.Parse(
            $$"""
            /// <summary>
            /// The {{Tokens.BrowseName}} DataType.
            /// </summary>
            [global::System.CodeDom.Compiler.GeneratedCodeAttribute("{{Tokens.Tool}}", "{{Tokens.Version}}")]
            #if !OPCUA_FUZZING_COVERAGE
            [global::System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverageAttribute()]
            #endif
            [global::System.Runtime.Serialization.DataContractAttribute(Namespace = {{Tokens.XmlNamespaceUri}})]
            public {{Tokens.IsAbstract}}partial class {{Tokens.ClassName}} :
                {{Tokens.ExtraInterfaces}}global::System.IEquatable<{{Tokens.ClassName}}>,
                global::Opc.Ua.IEncodeable
            {
                /// <summary>
                /// The default constructor.
                /// </summary>
                public {{Tokens.ClassName}}()
                {
                    Initialize();
                }

                /// <inheritdoc/>
                [global::System.Runtime.Serialization.OnDeserializing]
                private void Initialize(global::System.Runtime.Serialization.StreamingContext context)
                {
                    Initialize();
                }

                /// <summary>
                /// Initialize the object.
                /// </summary>
                private void Initialize()
                {
                    {{Tokens.ListOfFieldInitializers}}
                }

                {{Tokens.ListOfProperties}}

                /// <inheritdoc/>
                public virtual global::Opc.Ua.ExpandedNodeId TypeId => DataTypeIds.{{Tokens.BrowseName}};

                /// <inheritdoc/>
                public virtual global::Opc.Ua.ExpandedNodeId BinaryEncodingId => {{Tokens.BinaryEncodingId}};

                /// <inheritdoc/>
                public virtual global::Opc.Ua.ExpandedNodeId XmlEncodingId => {{Tokens.XmlEncodingId}};

                /// <inheritdoc/>
                public virtual void Encode(global::Opc.Ua.IEncoder encoder)
                {
                    encoder.PushNamespace({{Tokens.XmlNamespaceUri}});
                    {{Tokens.ListOfEncodedFields}}
                    encoder.PopNamespace();
                }

                /// <inheritdoc/>
                public virtual void Decode(global::Opc.Ua.IDecoder decoder)
                {
                    decoder.PushNamespace({{Tokens.XmlNamespaceUri}});
                    {{Tokens.ListOfDecodedFields}}
                    decoder.PopNamespace();
                }

                /// <inheritdoc/>
                public virtual bool IsEqual(global::Opc.Ua.IEncodeable? encodeable)
                {
                    if (encodeable is null)
                    {
                        return false;
                    }

                    if (object.ReferenceEquals(this, encodeable))
                    {
                        return true;
                    }

                    {{Tokens.BrowseName}}? value = encodeable as {{Tokens.BrowseName}};

                    if (value is null)
                    {
                        return false;
                    }

                    {{Tokens.ListOfComparedFields}}

                    return true;
                }

                /// <inheritdoc/>
                public static bool operator ==({{Tokens.ClassName}}? left, {{Tokens.ClassName}}? right)
                {
                    return left is null ? right is null : left.Equals(right);
                }

                /// <inheritdoc/>
                public static bool operator !=({{Tokens.ClassName}}? left, {{Tokens.ClassName}}? right)
                {
                    return !(left == right);
                }

                /// <inheritdoc/>
                public bool Equals({{Tokens.ClassName}}? other)
                {
                    return IsEqual((global::Opc.Ua.IEncodeable)other);
                }

                /// <inheritdoc/>
                public override bool Equals(object? obj)
                {
                    return IsEqual(obj as global::Opc.Ua.IEncodeable);
                }

                /// <inheritdoc/>
                public override int GetHashCode()
                {
                    int hashCode = 43624234;
                    {{Tokens.ListOfChildHashes}}
                    return hashCode;
                }

                /// <inheritdoc/>
                public override string ToString()
                {
                    global::System.Text.StringBuilder sb = new global::System.Text.StringBuilder("{{Tokens.ClassName}}")
                        .AppendLine();
                    {{Tokens.ListOfAppendStringFields}}
                    return sb.ToString();
                }

                /// <inheritdoc/>
                public virtual object Clone()
                {
                    return ({{Tokens.ClassName}})this.MemberwiseClone();
                }

                /// <inheritdoc/>
                public new object MemberwiseClone()
                {
                    {{Tokens.ClassName}} clone = ({{Tokens.ClassName}})base.MemberwiseClone();
                    {{Tokens.ListOfClonedFields}}
                    return clone;
                }

                {{Tokens.ListOfFields}}
            }

            """);

        /// <summary>
        /// Data type emitted as a value type, selected by
        /// <c>IsValueType="true"</c> in the design. The validator restricts
        /// it to concrete structures deriving from Structure without
        /// optional fields. The parameterless constructor initializes the
        /// fields like the class does (<c>new T()</c> in the decoders runs it);
        /// <c>default</c> and array elements hold the CLR defaults instead,
        /// e.g. a null <c>DataValue</c>. Collections hold the values inline and the
        /// generic encoder and decoder paths read and write them without
        /// boxing; only the <see cref="IEncodeable"/> interface paths box.
        /// </summary>
        public static readonly TemplateString ValueTypeStruct = TemplateString.Parse(
            $$"""
            /// <summary>
            /// The {{Tokens.BrowseName}} DataType.
            /// </summary>
            [global::System.CodeDom.Compiler.GeneratedCodeAttribute("{{Tokens.Tool}}", "{{Tokens.Version}}")]
            #if !OPCUA_FUZZING_COVERAGE
            [global::System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverageAttribute()]
            #endif
            [global::System.Runtime.Serialization.DataContractAttribute(Namespace = {{Tokens.XmlNamespaceUri}})]
            public partial struct {{Tokens.ClassName}} :
                {{Tokens.ExtraInterfaces}}global::System.IEquatable<{{Tokens.ClassName}}>,
                global::Opc.Ua.IEncodeable
            {
                /// <summary>
                /// The default constructor. A <c>default</c> instance (an array
                /// element) does not run it and holds the CLR defaults instead.
                /// </summary>
                public {{Tokens.ClassName}}()
                {
                    {{Tokens.ListOfFieldInitializers}}
                }

                {{Tokens.ListOfProperties}}

                /// <inheritdoc/>
                public readonly global::Opc.Ua.ExpandedNodeId TypeId => DataTypeIds.{{Tokens.BrowseName}};

                /// <inheritdoc/>
                public readonly global::Opc.Ua.ExpandedNodeId BinaryEncodingId => {{Tokens.BinaryEncodingId}};

                /// <inheritdoc/>
                public readonly global::Opc.Ua.ExpandedNodeId XmlEncodingId => {{Tokens.XmlEncodingId}};

                /// <inheritdoc/>
                public void Encode(global::Opc.Ua.IEncoder encoder)
                {
                    encoder.PushNamespace({{Tokens.XmlNamespaceUri}});
                    {{Tokens.ListOfEncodedFields}}
                    encoder.PopNamespace();
                }

                /// <inheritdoc/>
                public void Decode(global::Opc.Ua.IDecoder decoder)
                {
                    decoder.PushNamespace({{Tokens.XmlNamespaceUri}});
                    {{Tokens.ListOfDecodedFields}}
                    decoder.PopNamespace();
                }

                /// <inheritdoc/>
                public readonly bool IsEqual(global::Opc.Ua.IEncodeable? encodeable)
                {
                    return encodeable is {{Tokens.ClassName}} value && Equals(value);
                }

                /// <inheritdoc/>
                public readonly bool Equals({{Tokens.ClassName}} value)
                {
                    {{Tokens.ListOfComparedFields}}

                    return true;
                }

                /// <inheritdoc/>
                public static bool operator ==({{Tokens.ClassName}} left, {{Tokens.ClassName}} right)
                {
                    return left.Equals(right);
                }

                /// <inheritdoc/>
                public static bool operator !=({{Tokens.ClassName}} left, {{Tokens.ClassName}} right)
                {
                    return !left.Equals(right);
                }

                /// <inheritdoc/>
                public override readonly bool Equals(object? obj)
                {
                    return obj is {{Tokens.ClassName}} value && Equals(value);
                }

                /// <inheritdoc/>
                public override readonly int GetHashCode()
                {
                    int hashCode = 43624234;
                    {{Tokens.ListOfChildHashes}}
                    return hashCode;
                }

                /// <inheritdoc/>
                public override readonly string ToString()
                {
                    global::System.Text.StringBuilder sb = new global::System.Text.StringBuilder("{{Tokens.ClassName}}")
                        .AppendLine();
                    {{Tokens.ListOfAppendStringFields}}
                    return sb.ToString();
                }

                /// <inheritdoc/>
                public readonly object Clone()
                {
                    {{Tokens.ClassName}} clone = this;
                    {{Tokens.ListOfClonedFields}}
                    return clone;
                }

                {{Tokens.ListOfFields}}
            }

            """);

        /// <summary>
        /// Derived data type class
        /// </summary>
        public static readonly TemplateString DerivedClass = TemplateString.Parse(
            $$"""
            /// <summary>
            /// The {{Tokens.BrowseName}} DataType.
            /// </summary>
            [global::System.CodeDom.Compiler.GeneratedCodeAttribute("{{Tokens.Tool}}", "{{Tokens.Version}}")]
            #if !OPCUA_FUZZING_COVERAGE
            [global::System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverageAttribute()]
            #endif
            [global::System.Runtime.Serialization.DataContractAttribute(Namespace = {{Tokens.XmlNamespaceUri}})]
            public partial class {{Tokens.ClassName}} : {{Tokens.BaseType}}, global::System.IEquatable<{{Tokens.ClassName}}>
            {
                /// <summary>
                /// The default constructor.
                /// </summary>
                public {{Tokens.ClassName}}()
                {
                    Initialize();
                }

                /// <inheritdoc/>
                [global::System.Runtime.Serialization.OnDeserializing]
                private void Initialize(global::System.Runtime.Serialization.StreamingContext context)
                {
                    Initialize();
                }

                /// <summary>
                /// Initialize the object.
                /// </summary>
                private void Initialize()
                {
                    {{Tokens.ListOfFieldInitializers}}
                }

                {{Tokens.ListOfProperties}}

                /// <inheritdoc/>
                public override global::Opc.Ua.ExpandedNodeId TypeId => DataTypeIds.{{Tokens.BrowseName}};

                /// <inheritdoc/>
                public override global::Opc.Ua.ExpandedNodeId BinaryEncodingId => {{Tokens.BinaryEncodingId}};

                /// <inheritdoc/>
                public override global::Opc.Ua.ExpandedNodeId XmlEncodingId => {{Tokens.XmlEncodingId}};

                /// <inheritdoc/>
                public override void Encode(global::Opc.Ua.IEncoder encoder)
                {
                    base.Encode(encoder);
                    encoder.PushNamespace({{Tokens.XmlNamespaceUri}});
                    {{Tokens.ListOfEncodedFields}}
                    encoder.PopNamespace();
                }

                /// <inheritdoc/>
                public override void Decode(global::Opc.Ua.IDecoder decoder)
                {
                    base.Decode(decoder);
                    decoder.PushNamespace({{Tokens.XmlNamespaceUri}});
                    {{Tokens.ListOfDecodedFields}}
                    decoder.PopNamespace();
                }

                /// <inheritdoc/>
                public override bool IsEqual(global::Opc.Ua.IEncodeable encodeable)
                {
                    if (encodeable is null)
                    {
                        return false;
                    }

                    if (object.ReferenceEquals(this, encodeable))
                    {
                        return true;
                    }

                    {{Tokens.BrowseName}}? value = encodeable as {{Tokens.BrowseName}};

                    if (value is null)
                    {
                        return false;
                    }

                    {{Tokens.ListOfComparedFields}}

                    return base.IsEqual(encodeable);
                }

                /// <inheritdoc/>
                public static bool operator ==({{Tokens.ClassName}}? left, {{Tokens.ClassName}}? right)
                {
                    return left is null ? right is null : left.Equals(right);
                }

                /// <inheritdoc/>
                public static bool operator !=({{Tokens.ClassName}}? left, {{Tokens.ClassName}}? right)
                {
                    return !(left == right);
                }

                /// <inheritdoc/>
                public bool Equals({{Tokens.ClassName}}? other)
                {
                    return IsEqual((global::Opc.Ua.IEncodeable)other);
                }

                /// <inheritdoc/>
                public override bool Equals(object? obj)
                {
                    return IsEqual(obj as global::Opc.Ua.IEncodeable);
                }

                /// <inheritdoc/>
                public override int GetHashCode()
                {
                    int hashCode = base.GetHashCode();
                    {{Tokens.ListOfChildHashes}}
                    return hashCode;
                }

                /// <inheritdoc/>
                public override string ToString()
                {
                    global::System.Text.StringBuilder sb = new global::System.Text.StringBuilder("{{Tokens.ClassName}}")
                        .AppendLine();
                    {{Tokens.ListOfAppendStringFields}}
                    return sb.ToString();
                }

                /// <inheritdoc/>
                public override object Clone()
                {
                    return ({{Tokens.ClassName}})this.MemberwiseClone();
                }

                /// <inheritdoc/>
                public new object MemberwiseClone()
                {
                    {{Tokens.ClassName}} clone = ({{Tokens.ClassName}})base.MemberwiseClone();
                    {{Tokens.ListOfClonedFields}}
                    return clone;
                }

                {{Tokens.ListOfFields}}
            }

            """);

        /// <summary>
        /// Enum data type
        /// </summary>
        public static readonly TemplateString Enumeration = TemplateString.Parse(
            $$"""
            /// <summary>
            /// The {{Tokens.BrowseName}} DataType.
            /// </summary>
            [global::System.CodeDom.Compiler.GeneratedCodeAttribute("{{Tokens.Tool}}", "{{Tokens.Version}}")]
            [global::System.Runtime.Serialization.DataContractAttribute(Namespace = {{Tokens.XmlNamespaceUri}})] {{Tokens.Flags}}
            public enum {{Tokens.ClassName}}{{Tokens.BasicType}}
            {
                {{Tokens.ListOfProperties}}
            }

            """);

        /// <summary>
        /// Properties of data types
        /// </summary>
        public static readonly TemplateString ScalarProperty = TemplateString.Parse(
            $$"""
            /// <summary>
            /// {{Tokens.BrowseName}} property
            /// </summary>
            [global::System.Runtime.Serialization.DataMember(
                Name = "{{Tokens.BrowseNameLiteral}}",
                IsRequired = {{Tokens.IsRequired}},
                EmitDefaultValue = {{Tokens.EmitDefaultValue}},
                Order = {{Tokens.FieldIndex}})]
            {{Tokens.AccessorSymbol}} {{Tokens.TypeName}} {{Tokens.PropertyName}}
            {
                get => {{Tokens.FieldName}};
                set => {{Tokens.FieldName}} = value;
            }

            """);

        /// <summary>
        /// Array Properties of data types
        /// </summary>
        public static readonly TemplateString ArrayProperty = TemplateString.Parse(
            $$"""
            /// <summary>
            /// {{Tokens.BrowseName}} property
            /// </summary>
            [global::System.Runtime.Serialization.DataMember(
                Name = "{{Tokens.BrowseNameLiteral}}",
                IsRequired = {{Tokens.IsRequired}},
                EmitDefaultValue = {{Tokens.EmitDefaultValue}},
                Order = {{Tokens.FieldIndex}})]
            {{Tokens.AccessorSymbol}} {{Tokens.TypeName}} {{Tokens.PropertyName}}
            {
                get => {{Tokens.FieldName}};
                set => {{Tokens.FieldName}} = value == null ?
                    ({{Tokens.TypeName}}){{Tokens.DefaultValue}} :
                    value;
            }

            """);

        /// <summary>
        /// Hash property template
        /// </summary>
        public static readonly TemplateString HashProperty = TemplateString.Parse(
            $$"""
            {{Tokens.HashCondition}}hashCode = (hashCode * 16777619) ^
                global::System.Collections.Generic.EqualityComparer<{{Tokens.TypeName}}>
                .Default
                .GetHashCode({{Tokens.HashValue}});
            """);

        /// <summary>
        /// ToString property template
        /// </summary>
        public static readonly TemplateString AddPropertyToStringBuilder = TemplateString.Parse(
            $$"""
            sb = sb
                .AppendFormat("{{Tokens.BrowseNameLiteral}}={0}", {{Tokens.FieldName}})
                .AppendLine();

            """);

        /// <summary>
        /// Enumeration value of enum data types
        /// </summary>
        public static readonly TemplateString EnumerationValue = TemplateString.Parse(
            $$"""
            /// <summary>
            /// {{Tokens.EnumerationName}} enumeration value ({{Tokens.Identifier}})
            /// </summary>
            [global::System.Runtime.Serialization.EnumMember(Value = "{{Tokens.XmlIdentifier}}")]
            {{Tokens.EnumerationName}} = {{Tokens.Identifier}},

            """);

        /// <summary>
        /// Template token for the additional partial declarations.
        /// </summary>
        internal const string ApplicationValueContainers = nameof(ApplicationValueContainers);

        /// <summary>
        /// Template token for the active fields of a structure.
        /// </summary>
        internal const string ApplicationValueFields = nameof(ApplicationValueFields);

        /// <summary>
        /// Separate from the wire contracts so older targets can omit the traversal API.
        /// Keep assignments in the declaring type so derived types in other assemblies
        /// can visit private and init-only fields through the protected helper.
        /// </summary>
        internal static readonly TemplateString ApplicationValueContainer = TemplateString.Parse(
            $$"""
            {{Tokens.AccessModifier}} partial {{Tokens.NodeClass}} {{Tokens.ClassName}} :
                global::Opc.Ua.IVisitableEncodeable
            {
                /// <inheritdoc/>
                void global::Opc.Ua.IVisitableEncodeable.VisitFields(
                    global::Opc.Ua.IEncodeableVisitor visitor)
                {
                    if (visitor is null)
                    {
                        throw new global::System.ArgumentNullException(nameof(visitor));
                    }
                    Visit{{Tokens.ClassName}}Fields(visitor);
                }

                /// <summary>
                /// Visits the inherited and declared fields of this type.
                /// </summary>
                {{Tokens.AccessorSymbol}} void Visit{{Tokens.ClassName}}Fields(
                    global::Opc.Ua.IEncodeableVisitor visitor)
                {
                    {{Tokens.BaseClassName}}
                    {{ApplicationValueFields}}
                }
            }
            """);
    }
}
