// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Opc.Ua.SourceGeneration.Api.Tests;
using Opc.Ua.Tests;

namespace Opc.Ua.SourceGeneration.Generator.Tests
{
    /// <summary>
    /// Exercises generated walkers against the same shared visitor as a client.
    /// </summary>
    [TestFixture]
    [Category("Generator")]
    [Parallelizable]
    public sealed class EncodeableTraversalTests
    {
        /// <summary>
        /// Verify the standard service path, including the value-type element of WriteRequest.
        /// </summary>
        [Test]
        public void StandardServiceModelsExposeApplicationFields()
        {
            string code = GenerateStackTests.GenerateStack(
                StackGenerationType.Models,
                NUnitTelemetryContext.Create(logLevel: LogLevel.Error),
                out _).Single(p => p.Key.EndsWith("Opc.Ua.DataTypes.g.cs", StringComparison.Ordinal)).Value;

            Dictionary<string, string> walkers = CSharpSyntaxTree.ParseText(code).GetRoot().DescendantNodes()
                .OfType<MethodDeclarationSyntax>()
                .Where(m => m.Parent is TypeDeclarationSyntax type &&
                    m.Identifier.ValueText == $"Visit{type.Identifier.ValueText}Fields")
                .ToDictionary(m => ((TypeDeclarationSyntax)m.Parent!).Identifier.ValueText, m => m.ToString());
            Assert.That(walkers["WriteRequest"], Does.Contain("VisitArray(visitor, \"NodesToWrite\""));
            Assert.That(walkers["WriteValue"], Does.Contain("visitor.VisitDataValue(\"Value\""));
            Assert.That(walkers["ReadResponse"], Does.Contain("VisitArray(visitor, \"Results\""));
            Assert.That(walkers["ResponseHeader"], Does.Contain("visitor.VisitExtensionObject(\"AdditionalHeader\""));
            Assert.That(walkers["CallMethodResult"], Does.Contain("VisitArray(visitor, \"OutputArguments\""));
            Assert.That(walkers.ContainsKey("Range"), Is.False, "Scalar-only types need no partial declaration.");
        }

        /// <summary>
        /// Unselected members can contain stale payloads. Neither pass may visit them.
        /// </summary>
        [Test]
        public void OnlyActiveFieldsAreVisitedAndStructUpdatesSurviveBothPasses()
        {
            using var files = new VirtualFileSystem();
            string path = Path.Combine(Directory.GetCurrentDirectory(), "Values.xml");
            files.Add(path, Encoding.UTF8.GetBytes(kModel));
            Generators.GenerateCode(
                new DesignFileCollection { Targets = [path], Dependencies = [path] },
                files,
                string.Empty,
                NUnitTelemetryContext.Create(logLevel: LogLevel.Error),
                new GeneratorOptions { OmitFluentApi = true, OmitEventRecords = true });
            Dictionary<string, string> generated = files.CreatedFiles
                .ToDictionary(name => name, name => Encoding.UTF8.GetString(files.Get(name)));
            generated["Setup.cs"] = kSetup;
            Assembly assembly = DataTypeModelTests.Compile(generated);
            Type type = assembly.GetType("Test.Values.Packet", throwOnError: true)!;
            var packet = (IVisitableEncodeable)type.GetMethod("Create")!.Invoke(null, null)!;
            var reader = new Visitor();
            packet.VisitFields(reader);
            Assert.That(reader.Fields, Is.EqualTo(s_packetFields));
            Assert.That(reader.Values, Is.EqualTo(s_originalValues));

            var writer = new Visitor { Replace = true };
            packet.VisitFields(writer);
            var updated = new Visitor();
            packet.VisitFields(updated);

            Assert.That(updated.Fields, Is.EqualTo(reader.Fields));
            Assert.That(updated.Values, Is.EqualTo(s_updatedValues));
            Assert.That(Get<uint>("EncodingMask"), Is.EqualTo(1u));
            Assert.That(Get<ExtensionObject>("Header").TypeId, Is.EqualTo(new ExpandedNodeId(77)));
            Assert.That(Get<int>("Unrelated"), Is.EqualTo(15));
            Assert.That(Get<Variant>("Absent").GetInt32(), Is.EqualTo(5));
            Assert.That(Get<MatrixOf<Variant>>("Empty").Dimensions, Is.EqualTo(s_emptyDimensions));
            Assert.That(Get<MatrixOf<DataValue>>("Missing").IsNull, Is.True);
            MatrixOf<ExtensionObject> bodies = Get<MatrixOf<ExtensionObject>>("Bodies");
            Assert.That(bodies.Dimensions, Is.EqualTo(s_bodyDimensions));
            Assert.That(bodies.Span[0].TypeId, Is.EqualTo(new ExpandedNodeId(77)));
            Assert.That(bodies.Span[1].TypeId, Is.EqualTo(new ExpandedNodeId(77)));
            object choice = Get<object>("Selection");
            Assert.That(
                choice.GetType().GetProperty("SwitchField")!.GetValue(choice)!.ToString(), Is.EqualTo("Active"));
            Assert.That(choice.GetType().GetProperty("Inactive")!.GetValue(choice), Is.EqualTo(Variant.From(6)));

            T Get<T>(string property)
            {
                return (T)type.GetProperty(property)!.GetValue(packet)!;
            }
        }

        /// <summary>
        /// A source-annotated derived type must route inherited init-only properties
        /// through the declaring type, using their serialized names.
        /// </summary>
        [TestCase(false, TestName = "SourceTypesVisitInheritedInitOnlyAndDeclaredFields")]
        [TestCase(true, TestName = "LegacyTargetCanOmitTheVisitorContract")]
        public void SourceTypesVisitInheritedInitOnlyAndDeclaredFields(bool omitVisitor)
        {
            var parent = new TypeSourceModel
            {
                ClassName = "Parent",
                Namespace = "Test.Source",
                NamespaceSymbol = "TestSource",
                NamespaceUri = "urn:test:source",
                Fields =
                [
                    new TypeFieldModel
                    {
                        PropertyName = "Value",
                        FieldName = "wire-name",
                        TypeName = "global::Opc.Ua.Variant",
                        ShortTypeName = "Variant",
                        DataTypeNodeId = "new global::Opc.Ua.NodeId(24u)",
                        IsInitOnly = true,
                        BackingFieldName = "__Value"
                    }
                ]
            };
            TypeSourceModel child = parent with
            {
                ClassName = "Child",
                IsSealed = true,
                IsDerived = true,
                BaseTypeReference = "global::Test.Source.Parent",
                BaseDefinitionActivator = "global::Test.Source.ParentActivator",
                Fields =
                [
                    new TypeFieldModel
                    {
                        PropertyName = "Values",
                        FieldName = "samples",
                        ShortTypeName = "ArrayOf",
                        TypeName = "global::Opc.Ua.ArrayOf<global::Opc.Ua.DataValue>",
                        DataTypeNodeId = "new global::Opc.Ua.NodeId(23u)",
                        ElementShortTypeName = "DataValue",
                        ElementTypeName = "global::Opc.Ua.DataValue",
                        IsArray = true
                    }
                ]
            };
            string generated = TypeSourceGenerator.GenerateBatch(
                "Test.Source", "TestSource", "urn:test:source", false, [parent, child], [parent, child]);
            if (omitVisitor)
            {
                generated = "#define OPCUA_OMIT_APPLICATION_VALUE_VISITORS\n" + generated;
            }
            Assembly assembly = DataTypeModelTests.Compile(new Dictionary<string, string>
            {
                ["Types.g.cs"] = generated,
                ["Types.cs"] =
                    """
                    using Opc.Ua;
                    namespace Test.Source
                    {
                        public partial class Parent
                        {
                            public partial Variant Value { get; init; }
                        }
                        public sealed partial class Child : Parent
                        {
                            public ArrayOf<DataValue> Values { get; set; } = new DataValue[] { new DataValue(9) };
                        }
                    }
                    """
            });
            Type type = assembly.GetType("Test.Source.Child", throwOnError: true)!;
            if (omitVisitor)
            {
                Assert.That(typeof(IVisitableEncodeable).IsAssignableFrom(type), Is.False);
                Assert.That(typeof(IEncodeable).IsAssignableFrom(type), Is.True);
                return;
            }
            var instance = (IVisitableEncodeable)Activator.CreateInstance(type)!;
            var original = (ArrayOf<DataValue>)type.GetProperty("Values")!.GetValue(instance)!;
            var visitor = new Visitor { Replace = true };
            instance.VisitFields(visitor);
            Assert.That(visitor.Fields, Is.EqualTo(s_sourceFields));
            Assert.That(type.GetProperty("Value")!.GetValue(instance), Is.EqualTo(Variant.From(10)));
            var values = (ArrayOf<DataValue>)type.GetProperty("Values")!.GetValue(instance)!;
            Assert.That(values[0].WrappedValue, Is.EqualTo(Variant.From(19)));
            Assert.That(original[0].WrappedValue, Is.EqualTo(Variant.From(9)));
        }

        /// <summary>
        /// Records field order and values during traversal and optionally replaces the visited data.
        /// </summary>
        private sealed class Visitor : IEncodeableVisitor
        {
            /// <summary>
            /// Gets a value indicating whether traversal replaces integer values and extension objects.
            /// </summary>
            public bool Replace { get; init; }
            /// <summary>
            /// Gets field names in traversal order, including repeated array and matrix elements.
            /// </summary>
            public List<string> Fields { get; } = [];
            /// <summary>
            /// Gets the integer values seen before any replacements were applied.
            /// </summary>
            public List<int> Values { get; } = [];

            /// <summary>
            /// Records the integer field and optionally adds ten to distinguish a replacement from its original.
            /// </summary>
            public Variant VisitVariant(string fieldName, Variant value)
            {
                Fields.Add(fieldName);
                Values.Add(value.GetInt32());
                return Replace ? Variant.From(value.GetInt32() + 10) : value;
            }

            /// <summary>
            /// Visits the wrapped Variant while preserving the other components of the data value.
            /// </summary>
            public DataValue VisitDataValue(string fieldName, in DataValue value)
            {
                return value.WithWrappedValue(VisitVariant(fieldName, value.WrappedValue));
            }

            /// <summary>
            /// Records the field and optionally substitutes an extension object with a recognizable type ID.
            /// </summary>
            public ExtensionObject VisitExtensionObject(string fieldName, ExtensionObject value)
            {
                Fields.Add(fieldName);
                return Replace ? new ExtensionObject(new ExpandedNodeId(77)) : value;
            }

            /// <summary>
            /// Records the enclosing field before recursively visiting the nested object's fields.
            /// </summary>
            public void VisitEncodeable(string fieldName, IEncodeable value)
            {
                Fields.Add(fieldName);
                ((IVisitableEncodeable)value).VisitFields(this);
            }
        }

        /// <summary>
        /// Expected traversal order for the inherited, active and nested packet fields.
        /// </summary>
        private static readonly string[] s_packetFields =
        [
            "Header", "Selection", "Active", "One", "Data", "Many", "Data", "Grid", "Data", "Bodies", "Bodies"
        ];
        /// <summary>
        /// Integer values expected on the first traversal of the sample packet.
        /// </summary>
        private static readonly int[] s_originalValues = [1, 2, 3, 4];
        /// <summary>
        /// Integer values expected after the replacing visitor has updated each active field.
        /// </summary>
        private static readonly int[] s_updatedValues = [11, 12, 13, 14];
        /// <summary>
        /// Dimensions that distinguish the empty matrix from a missing field.
        /// </summary>
        private static readonly int[] s_emptyDimensions = [0, 3];
        /// <summary>
        /// Shape the visitor must preserve when replacing extension object elements.
        /// </summary>
        private static readonly int[] s_bodyDimensions = [1, 2, 1];
        /// <summary>
        /// Serialized names of the inherited and declared fields on the source-defined type.
        /// </summary>
        private static readonly string[] s_sourceFields = ["wire-name", "samples"];

        /// <summary>
        /// Model with optional fields, a union and nested value types in scalar, array and matrix form.
        /// </summary>
        private const string kModel =
            """
            <?xml version="1.0" encoding="utf-8" ?>
            <opc:ModelDesign xmlns:opc="http://opcfoundation.org/UA/ModelDesign.xsd"
                xmlns:ua="http://opcfoundation.org/UA/" xmlns="urn:test:values" TargetNamespace="urn:test:values">
              <opc:Namespaces>
                <opc:Namespace Name="Values" Prefix="Test.Values">urn:test:values</opc:Namespace>
                <opc:Namespace Name="OpcUa" Prefix="Opc.Ua"
                    XmlNamespace="http://opcfoundation.org/UA/2008/02/Types.xsd"
                    >http://opcfoundation.org/UA/</opc:Namespace>
              </opc:Namespaces>
              <opc:DataType SymbolicName="Parent" BaseType="ua:Structure">
                <opc:Fields><opc:Field Name="Header" DataType="ua:Structure" IsOptional="true" /></opc:Fields>
              </opc:DataType>
              <opc:DataType SymbolicName="Choice" BaseType="ua:Union" IsUnion="true">
                <opc:Fields>
                  <opc:Field Name="Inactive" DataType="ua:BaseDataType" />
                  <opc:Field Name="Active" DataType="ua:BaseDataType" />
                </opc:Fields>
              </opc:DataType>
              <opc:DataType SymbolicName="Sample" BaseType="ua:Structure" IsValueType="true">
                <opc:Fields><opc:Field Name="Data" DataType="ua:DataValue" /></opc:Fields>
              </opc:DataType>
              <opc:DataType SymbolicName="Packet" BaseType="Parent">
                <opc:Fields>
                  <opc:Field Name="Absent" DataType="ua:BaseDataType" IsOptional="true" />
                  <opc:Field Name="Selection" DataType="Choice" />
                  <opc:Field Name="One" DataType="Sample" />
                  <opc:Field Name="Many" DataType="Sample" ValueRank="Array" />
                  <opc:Field Name="Grid" DataType="Sample" ValueRank="OneOrMoreDimensions" />
                  <opc:Field Name="Bodies" DataType="ua:Structure" ValueRank="OneOrMoreDimensions"
                      ArrayDimensions="0,0,0" />
                  <opc:Field Name="Empty" DataType="ua:BaseDataType" ValueRank="OneOrMoreDimensions" />
                  <opc:Field Name="Missing" DataType="ua:DataValue" ValueRank="OneOrMoreDimensions" />
                  <opc:Field Name="Unrelated" DataType="ua:Int32" />
                </opc:Fields>
              </opc:DataType>
            </opc:ModelDesign>
            """;

        /// <summary>
        /// Packet initializer with deliberately populated inactive fields to detect unintended visits.
        /// </summary>
        private const string kSetup =
            """
            using Opc.Ua;
            namespace Test.Values
            {
                public partial class Packet
                {
                    public static Packet Create() => new Packet
                    {
                        EncodingMask = 1u,
                        Absent = Variant.From(5),
                        Selection = new Choice
                        {
                            SwitchField = ChoiceFields.Active,
                            Inactive = Variant.From(6),
                            Active = Variant.From(1)
                        },
                        One = new Sample { Data = new DataValue(2) },
                        Many = new Sample[] { new Sample { Data = new DataValue(3) } },
                        Grid = new Sample[] { new Sample { Data = new DataValue(4) } }.ToMatrixOf(1, 1),
                        Bodies = new ExtensionObject[2].ToMatrixOf(1, 2, 1),
                        Empty = new Variant[0].ToMatrixOf(0, 3),
                        Missing = default,
                        Unrelated = 15
                    };
                }
            }
            """;
    }
}
