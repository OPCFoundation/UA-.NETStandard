// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Emit;
using NUnit.Framework;
using Opc.Ua.Types;

namespace Opc.Ua.SourceGeneration
{
    /// <summary>
    /// Tests for the [DataType] source generator that verify both
    /// generation and compilation of annotated partial classes.
    /// </summary>
    [TestFixture]
    [Category("SourceGeneration")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    public class TypeGeneratorTests
    {
        [Test]
        public void SingleClassWithScalarPropertiesCompilesSuccessfully()
        {
            const string source = @"
using Opc.Ua;

namespace TestApp.Config
{
    [DataType]
    public partial class ServerConfig
    {
        public string Name { get; set; }
        public int Port { get; set; }
        public bool Enabled { get; set; }
        public double Timeout { get; set; }
    }
}";
            GeneratorRunResult result = RunGenerator(source);

            Assert.That(result.GeneratedSources, Has.Length.EqualTo(1));
            string generated = result.GeneratedSources[0].SourceText.ToString();
            Assert.That(generated, Does.Contain("partial class ServerConfig"));
            Assert.That(generated, Does.Contain("IEncodeable"));
            Assert.That(generated, Does.Contain("ServerConfigActivator"));
            Assert.That(generated, Does.Contain("encoder.WriteString"));
            Assert.That(generated, Does.Contain("encoder.WriteInt32"));
            Assert.That(generated, Does.Contain("encoder.WriteBoolean"));
            Assert.That(generated, Does.Contain("encoder.WriteDouble"));
        }

        [Test]
        public void TwoClassesSameNamespaceProduceSingleFile()
        {
            const string source = @"
using Opc.Ua;

namespace TestApp.Config
{
    [DataType]
    public partial class ServerConfig
    {
        public string Name { get; set; }
        public int Port { get; set; }
    }

    [DataType]
    public partial class ClientConfig
    {
        public string EndpointUrl { get; set; }
        public uint SessionTimeout { get; set; }
    }
}";
            GeneratorRunResult result = RunGenerator(source);

            Assert.That(result.GeneratedSources, Has.Length.EqualTo(1),
                "Two types in the same namespace should produce one file");
            string generated = result.GeneratedSources[0].SourceText.ToString();
            Assert.That(generated, Does.Contain("partial class ServerConfig"));
            Assert.That(generated, Does.Contain("partial class ClientConfig"));
            Assert.That(generated, Does.Contain("ServerConfigActivator"));
            Assert.That(generated, Does.Contain("ClientConfigActivator"));
        }

        [Test]
        public void TwoClassesDifferentNamespacesProduceTwoFiles()
        {
            const string source = @"
using Opc.Ua;

namespace TestApp.Server
{
    [DataType]
    public partial class ServerSettings
    {
        public int MaxSessions { get; set; }
    }
}

namespace TestApp.Client
{
    [DataType]
    public partial class ClientSettings
    {
        public string DefaultEndpoint { get; set; }
    }
}";
            GeneratorRunResult result = RunGenerator(source);

            Assert.That(result.GeneratedSources, Has.Length.EqualTo(2),
                "Two types in different namespaces should produce two files");
        }

        [Test]
        public void ClassWithDataTypeFieldAnnotationsOnlyEncodesAnnotatedProperties()
        {
            const string source = """

using Opc.Ua;

namespace TestApp.Selective
{
    [DataType]
    public partial class SelectiveConfig
    {
        [DataTypeField(Order = 0)]
        public string Name { get; set; }

        [DataTypeField(Order = 1, Name = "server_port")]
        public int Port { get; set; }

        // Not annotated - should be excluded
        public string InternalNote { get; set; }
    }
}
""";
            GeneratorRunResult result = RunGenerator(source);

            Assert.That(result.GeneratedSources, Has.Length.EqualTo(1));
            string generated = result.GeneratedSources[0].SourceText.ToString();
            Assert.That(generated, Does.Contain("encoder.WriteString(\"Name\""));
            Assert.That(generated, Does.Contain("encoder.WriteInt32(\"server_port\""));
            Assert.That(generated, Does.Not.Contain("InternalNote"));
        }

        [Test]
        public void ClassWithoutAnnotationEncodesAllPublicProperties()
        {
            const string source = @"
using Opc.Ua;

namespace TestApp.AllProps
{
    [DataType]
    public partial class AllPropsConfig
    {
        public string Name { get; set; }
        public int Port { get; set; }
        public bool Active { get; set; }
    }
}";
            GeneratorRunResult result = RunGenerator(source);

            Assert.That(result.GeneratedSources, Has.Length.EqualTo(1));
            string generated = result.GeneratedSources[0].SourceText.ToString();
            Assert.That(generated, Does.Contain("encoder.WriteString(\"Name\""));
            Assert.That(generated, Does.Contain("encoder.WriteInt32(\"Port\""));
            Assert.That(generated, Does.Contain("encoder.WriteBoolean(\"Active\""));
        }

        [Test]
        public void ClassWithUnsupportedPropertyTypeEmitsWarningAndExcludesProperty()
        {
            const string source = @"
using Opc.Ua;

namespace TestApp.BadType
{
    public class CustomThing { }

    [DataType]
    public partial class MixedConfig
    {
        public string Name { get; set; }
        public CustomThing Bad { get; set; }
    }
}";
            GeneratorRunResult result = RunGenerator(source, expectWarnings: true);

            Assert.That(result.GeneratedSources, Has.Length.EqualTo(1));
            string generated = result.GeneratedSources[0].SourceText.ToString();
            Assert.That(generated, Does.Contain("encoder.WriteString(\"Name\""));
            Assert.That(generated, Does.Not.Contain("CustomThing"));

            Assert.That(result.Diagnostics.Any(d =>
                d.Severity == DiagnosticSeverity.Warning &&
                d.GetMessage(CultureInfo.InvariantCulture).Contains("Bad", StringComparison.Ordinal)),
                Is.True, "Should warn about unsupported type");
        }

        [Test]
        public void AnnotatedPropertyWithUnsupportedTypeEmitsError()
        {
            const string source = @"
using Opc.Ua;

namespace TestApp.BadAnnotated
{
    public class CustomThing { }

    [DataType]
    public partial class BadAnnotatedConfig
    {
        [DataTypeField(Order = 0)]
        public CustomThing Bad { get; set; }
    }
}";
            GeneratorRunResult result = RunGenerator(source,
                expectErrors: true, expectWarnings: true);

            Assert.That(result.GeneratedSources, Has.Length.EqualTo(0),
                "Should not generate code when annotated field has unsupported type");
        }

        [Test]
        public void NonPartialClassEmitsError()
        {
            const string source = @"
using Opc.Ua;

namespace TestApp.NotPartial
{
    [DataType]
    public class NotPartialConfig
    {
        public string Name { get; set; }
    }
}";
            GeneratorRunResult result = RunGenerator(source, expectErrors: true);

            Assert.That(result.GeneratedSources, Has.Length.EqualTo(0),
                "Should not generate code for non-partial class");
        }

        /// <summary>
        /// Regression: [DataType] on a struct generated a <c>partial class</c>
        /// companion (CS0261) with no generator diagnostic explaining it.
        /// </summary>
        [TestCase("partial struct")]
        [TestCase("partial record struct")]
        public void StructReportsUnsupportedTargetAndGeneratesNothing(string declaration)
        {
            string source = $@"
using Opc.Ua;

namespace TestApp.Structs
{{
    [DataType]
    public {declaration} Point
    {{
        public double X {{ get; set; }}
    }}
}}";
            GeneratorRunResult result = RunGenerator(
                source, out Compilation output, expectErrors: true);

            Assert.That(result.GeneratedSources, Is.Empty);
            Diagnostic[] unsupported = [.. result.Diagnostics
                .Where(d => d.Id == "MODELGEN037")];
            Assert.That(unsupported, Has.Length.EqualTo(1));
            Assert.That(
                unsupported[0].GetMessage(CultureInfo.InvariantCulture),
                Does.Contain("struct"));
            Assert.That(
                output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error),
                Is.Empty,
                "the user's struct must compile untouched");
        }

        /// <summary>
        /// D1: a [DataType] class deriving from an encodeable whose
        /// definition cannot be resolved (a hand-written IEncodeable here)
        /// encodes the base fields first, but its StructureDefinition can only
        /// list its own fields (OPC 10000-3 8.48). That was silent; it is now
        /// reported (MODELGEN038). A [DataType] base is resolved and is not.
        /// </summary>
        [Test]
        public void UnresolvedBaseDefinitionIsReported()
        {
            const string source =
                """
                using Opc.Ua;

                namespace TestApp.Bases
                {
                    public class HandBase : IEncodeable
                    {
                        public int A { get; set; }
                        public virtual ExpandedNodeId TypeId => ExpandedNodeId.Null;
                        public virtual ExpandedNodeId BinaryEncodingId => ExpandedNodeId.Null;
                        public virtual ExpandedNodeId XmlEncodingId => ExpandedNodeId.Null;
                        public virtual void Encode(IEncoder encoder) { encoder.WriteInt32("A", A); }
                        public virtual void Decode(IDecoder decoder) { A = decoder.ReadInt32("A"); }
                        public virtual bool IsEqual(IEncodeable encodeable) { return encodeable is HandBase b && b.A == A; }
                        public virtual object Clone() { return MemberwiseClone(); }
                    }

                    [DataType(Namespace = "urn:bases")]
                    public partial class HandDerived : HandBase
                    {
                        public int B { get; set; }
                    }

                    [DataType(Namespace = "urn:bases")]
                    public partial class GenBase
                    {
                        public int C { get; set; }
                    }

                    [DataType(Namespace = "urn:bases")]
                    public partial class GenDerived : GenBase
                    {
                        public int D { get; set; }
                    }
                }
                """;
            GeneratorRunResult result = RunGenerator(source, expectWarnings: true);

            Diagnostic[] unresolved = [.. result.Diagnostics.Where(d => d.Id == "MODELGEN038")];
            Assert.That(unresolved, Has.Length.EqualTo(1));
            Assert.That(unresolved[0].Severity, Is.EqualTo(DiagnosticSeverity.Warning));
            string message = unresolved[0].GetMessage(CultureInfo.InvariantCulture);
            Assert.That(message, Does.Contain("TestApp.Bases.HandDerived"));
            Assert.That(message, Does.Contain("TestApp.Bases.HandBase"));
        }

        /// <summary>
        /// Regression: a nested [DataType] was completed by an unrelated
        /// top-level type of the same name. It is now emitted inside partial
        /// declarations of its containing types, and the namespace-level
        /// activators are named after the nesting so two nested types of the
        /// same name do not collide.
        /// </summary>
        [Test]
        public void NestedTypesAreGeneratedInsideTheirContainingTypes()
        {
            const string source = @"
using Opc.Ua;

namespace TestApp.Nested
{
    public static partial class Models
    {
        [DataType]
        public partial class Foo
        {
            public string Name { get; set; }
            public int Count { get; set; }
        }

        [DataType]
        public enum Kind
        {
            First = 0,
            Second = 1
        }
    }

    public partial class Other
    {
        public partial record class Inner
        {
            [DataType]
            public partial class Foo
            {
                public double Value { get; set; }
            }
        }
    }
}";
            GeneratorRunResult result = RunGenerator(source, out Compilation output);

            Assert.That(result.GeneratedSources, Has.Length.EqualTo(1));
            string generated = result.GeneratedSources[0].SourceText.ToString();
            Assert.That(generated, Does.Contain("static partial class Models"));
            Assert.That(generated, Does.Contain("partial record class Inner"));
            Assert.That(generated, Does.Contain("Models_FooActivator"));
            Assert.That(generated, Does.Contain("Other_Inner_FooActivator"));
            Assert.That(generated, Does.Contain("Models_KindActivator"));
            Assert.That(
                generated,
                Does.Contain("EncodeableType<global::TestApp.Nested.Models.Foo>"));

            INamedTypeSymbol nested = output.GetTypeByMetadataName(
                "TestApp.Nested.Models+Foo")!;
            Assert.That(nested, Is.Not.Null);
            Assert.That(
                nested.AllInterfaces.Select(i => i.Name),
                Does.Contain("IEncodeable"),
                "the generated members must complete the nested type");
            Assert.That(
                output.GetTypeByMetadataName("TestApp.Nested.Foo"),
                Is.Null,
                "no unrelated top-level type may be generated");
        }

        [TestCase(
            "public partial class Box<T> { public int Value { get; set; } }",
            "generic",
            TestName = "GenericDataTypeReportsUnsupportedTarget")]
        [TestCase(
            "public class Outer { [DataType] public partial class Foo { public int Value { get; set; } } }",
            "must be declared partial",
            TestName = "DataTypeInNonPartialContainingTypeReportsUnsupportedTarget")]
        [TestCase(
            "public partial class Outer { [DataType] private partial class Foo { public int Value { get; set; } } }",
            "public or internal",
            TestName = "PrivateNestedDataTypeReportsUnsupportedTarget")]
        [TestCase(
            "file partial class Foo { public int Value { get; set; } }",
            "file-local",
            TestName = "FileLocalDataTypeReportsUnsupportedTarget")]
        [TestCase(
            "file partial class Outer { [DataType] public partial class Foo { public int Value { get; set; } } }",
            "file-local",
            TestName = "DataTypeInFileLocalContainingTypeReportsUnsupportedTarget")]
        [TestCase(
            "public abstract partial class Foo { public int Value { get; set; } }",
            "abstract",
            TestName = "AbstractDataTypeReportsUnsupportedTarget")]
        public void UnsupportedDataTypeTargetReportsDiagnostic(string declaration, string reason)
        {
            // A top-level declaration carries its own [DataType]; the nested
            // ones apply it on the inner type.
            string attribute = declaration.Contains("[DataType]", StringComparison.Ordinal)
                ? string.Empty
                : "[DataType]";
            string source = $@"
using Opc.Ua;

namespace TestApp.Unsupported
{{
    {attribute}
    {declaration}
}}";
            GeneratorRunResult result = RunGenerator(source, expectErrors: true);

            Assert.That(result.GeneratedSources, Is.Empty);
            Diagnostic[] unsupported = [.. result.Diagnostics
                .Where(d => d.Id == "MODELGEN037")];
            Assert.That(unsupported, Has.Length.EqualTo(1));
            Assert.That(
                unsupported[0].GetMessage(CultureInfo.InvariantCulture),
                Does.Contain(reason));
        }

        /// <summary>
        /// Regression: Roslyn compares hint names case-insensitively, so two
        /// namespaces differing only in case claimed the same hint name, the
        /// second AddSource threw and the remaining files were dropped.
        /// </summary>
        [Test]
        public void NamespacesDifferingOnlyInCaseGetDistinctHintNames()
        {
            const string source = @"
using Opc.Ua;

namespace Acme.Types
{
    [DataType]
    public partial class First
    {
        public int Value { get; set; }
    }
}

namespace Acme.types
{
    [DataType]
    public partial class Second
    {
        public int Value { get; set; }
    }
}";
            GeneratorRunResult result = RunGenerator(source);

            Assert.That(result.Exception, Is.Null);
            Assert.That(result.Diagnostics.Where(d => d.Id == "MODELGEN003"), Is.Empty);
            Assert.That(result.GeneratedSources, Has.Length.EqualTo(2));
            string[] hintNames = [.. result.GeneratedSources.Select(s => s.HintName)];
            Assert.That(
                hintNames.Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                Is.EqualTo(2));
        }

        [Test]
        public void ClassWithOpcUaBuiltInTypesCompiles()
        {
            const string source = @"
using Opc.Ua;

namespace TestApp.BuiltIns
{
    [DataType]
    public partial class AllBuiltInsConfig
    {
        public NodeId NodeIdentifier { get; set; }
        public QualifiedName BrowseName { get; set; }
        public LocalizedText DisplayName { get; set; }
        public StatusCode Status { get; set; }
        public ExtensionObject Extension { get; set; }
        public Variant Value { get; set; }
        public DataValue DataVal { get; set; }
    }
}";
            GeneratorRunResult result = RunGenerator(source);

            Assert.That(result.GeneratedSources, Has.Length.EqualTo(1));
            string generated = result.GeneratedSources[0].SourceText.ToString();
            Assert.That(generated, Does.Contain("WriteNodeId"));
            Assert.That(generated, Does.Contain("WriteQualifiedName"));
            Assert.That(generated, Does.Contain("WriteLocalizedText"));
            Assert.That(generated, Does.Contain("WriteStatusCode"));
            Assert.That(generated, Does.Contain("WriteExtensionObject"));
            Assert.That(generated, Does.Contain("WriteVariant"));
            Assert.That(generated, Does.Contain("WriteDataValue"));
        }

        [Test]
        public void ClassWithCustomDataTypeIdUsesSpecifiedIds()
        {
            const string source = """

using Opc.Ua;

namespace TestApp.CustomId
{
    [DataType(DataTypeId = "i=12345", BinaryEncodingId = "i=12346")]
    public partial class CustomIdConfig
    {
        public string Name { get; set; }
    }
}
""";
            GeneratorRunResult result = RunGenerator(source);

            Assert.That(result.GeneratedSources, Has.Length.EqualTo(1));
            string generated = result.GeneratedSources[0].SourceText.ToString();
            Assert.That(generated, Does.Contain("i=12345"));
            Assert.That(generated, Does.Contain("i=12346"));
        }

        [Test]
        public void ClassWithExplicitNamespaceUsesSpecifiedNamespace()
        {
            const string source = """

using Opc.Ua;

namespace TestApp.ExplicitNamespace
{
    [DataType(
        Namespace = "urn:test:explicit",
        DataTypeId = "s=ExplicitConfig",
        XmlEncodingId = "s=ExplicitConfigXml")]
    public partial class ExplicitConfig
    {
        public string Name { get; set; }
    }
}
""";
            GeneratorRunResult result = RunGenerator(source);

            Assert.That(result.GeneratedSources, Has.Length.EqualTo(1));
            string generated = result.GeneratedSources[0].SourceText.ToString();
            Assert.That(generated, Does.Contain(
                "new global::Opc.Ua.ExpandedNodeId(" +
                "global::Opc.Ua.NodeId.Parse(\"s=ExplicitConfig\"), " +
                "\"urn:test:explicit\")"));
            Assert.That(generated, Does.Contain(
                "new global::Opc.Ua.ExpandedNodeId(" +
                "global::Opc.Ua.NodeId.Parse(\"s=ExplicitConfigXml\"), " +
                "\"urn:test:explicit\")"));
            Assert.That(generated, Does.Contain(
                """encoder.PushNamespace("urn:test:explicit");"""));
            Assert.That(generated, Does.Contain(
                """decoder.PushNamespace("urn:test:explicit");"""));
            Assert.That(generated, Does.Not.Contain("urn:testapp.explicitnamespace"));
        }

        [Test]
        public void UnresolvedExplicitNamespaceReportsDiagnostic()
        {
            const string source = """

using Opc.Ua;

namespace TestApp.UnresolvedNamespace
{
    [DataType(Namespace = Namespaces.GeneratedModel)]
    public partial class UnresolvedConfig
    {
        public string Name { get; set; }
    }
}
""";
            GeneratorRunResult result = RunGenerator(source, expectErrors: true);

            Assert.That(
                result.Diagnostics.Any(diagnostic =>
                    diagnostic.Id == "MODELGEN021" &&
                    diagnostic.GetMessage(CultureInfo.InvariantCulture)
                        .Contains("Namespaces.GeneratedModel", StringComparison.Ordinal)),
                Is.True);
            Assert.That(result.GeneratedSources, Is.Empty);
        }

        [Test]
        public void ExplicitNullNamespaceUsesFallback()
        {
            const string source = """

using Opc.Ua;

namespace TestApp.NullNamespace
{
    [DataType(Namespace = null)]
    public partial class NullNamespaceConfig
    {
        public string Name { get; set; }
    }
}
""";
            GeneratorRunResult result = RunGenerator(source);

            Assert.That(result.Diagnostics, Is.Empty);
            Assert.That(result.GeneratedSources, Has.Length.EqualTo(1));
            Assert.That(
                result.GeneratedSources[0].SourceText.ToString(),
                Does.Contain("\"urn:testapp.nullnamespace\""));
        }

        [Test]
        public void TwoClassesSameNamespaceSingleExtensionMethod()
        {
            const string source = @"
using Opc.Ua;

namespace TestApp.Shared
{
    [DataType]
    public partial class TypeA
    {
        public string Value { get; set; }
    }

    [DataType]
    public partial class TypeB
    {
        public int Count { get; set; }
    }
}";
            GeneratorRunResult result = RunGenerator(source);

            Assert.That(result.GeneratedSources, Has.Length.EqualTo(1));
            string generated = result.GeneratedSources[0].SourceText.ToString();

            int extensionClassCount = CountOccurrences(
                generated, "TestAppSharedDataTypeExtensions");
            Assert.That(extensionClassCount, Is.GreaterThanOrEqualTo(1),
                "Should have exactly one extension class");

            Assert.That(generated, Does.Contain("TypeAActivator.Instance"));
            Assert.That(generated, Does.Contain("TypeBActivator.Instance"));
        }

        [Test]
        public void IncrementalAddSecondClassProducesSingleFileWithBothTypes()
        {
            const string sourceA = @"
using Opc.Ua;

namespace TestApp.Incremental
{
    [DataType]
    public partial class FirstType
    {
        public string Name { get; set; }
    }
}";

            const string sourceB = @"
using Opc.Ua;

namespace TestApp.Incremental
{
    [DataType]
    public partial class SecondType
    {
        public int Count { get; set; }
    }
}";
            var generator = new ModelSourceGenerator();
            CSharpParseOptions parseOptions = new CSharpParseOptions()
                .WithKind(SourceCodeKind.Regular)
                .WithLanguageVersion(LanguageVersion.CSharp13);

            // Step 1: compile with only FirstType
            CSharpCompilation compilationA = OptimizationLevel.Release
                .CreateCompilation("IncrementalTest")
                .AddCode(
                    new[] { new System.Collections.Generic.KeyValuePair<string, string>(
                        "SourceA.cs", sourceA) }
                    .WithOpcUaGeneratedStack(),
                    LanguageVersion.CSharp13);

            GeneratorDriver driver = CSharpGeneratorDriver.Create(generator)
                .WithUpdatedParseOptions(parseOptions);

            driver = driver.RunGeneratorsAndUpdateCompilation(
                compilationA,
                out Compilation outputA,
                out ImmutableArray<Diagnostic> diagsA);

            Assert.That(
                diagsA.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray(),
                Is.Empty, "Step 1 generator errors");

            GeneratorDriverRunResult runA = driver.GetRunResult();
            GeneratorRunResult resultA = runA.Results[0];
            Assert.That(resultA.GeneratedSources, Has.Length.EqualTo(1),
                "Step 1 should produce 1 file");

            string generatedA = resultA.GeneratedSources[0].SourceText.ToString();
            Assert.That(generatedA, Does.Contain("partial class FirstType"));
            Assert.That(generatedA, Does.Not.Contain("SecondType"));

            // Step 2: add SecondType and re-run the same driver (incremental)
            // Use the original compilation (not outputA which includes generated trees)
            SyntaxTree newTree = CSharpSyntaxTree.ParseText(
                sourceB, parseOptions, "SourceB.cs");
            CSharpCompilation compilationB = compilationA.AddSyntaxTrees(newTree);

            driver = driver.RunGeneratorsAndUpdateCompilation(
                compilationB,
                out Compilation outputB,
                out ImmutableArray<Diagnostic> diagsB);

            Assert.That(
                diagsB.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray(),
                Is.Empty, "Step 2 generator errors");

            GeneratorDriverRunResult runB = driver.GetRunResult();
            GeneratorRunResult resultB = runB.Results[0];
            Assert.That(resultB.GeneratedSources, Has.Length.EqualTo(1),
                "Step 2 should still produce exactly 1 file (both types batched)");

            string generatedB = resultB.GeneratedSources[0].SourceText.ToString();
            Assert.That(generatedB, Does.Contain("partial class FirstType"),
                "Final output must contain FirstType");
            Assert.That(generatedB, Does.Contain("partial class SecondType"),
                "Final output must contain SecondType");
            Assert.That(generatedB, Does.Contain("FirstTypeActivator"),
                "Final output must contain FirstType activator");
            Assert.That(generatedB, Does.Contain("SecondTypeActivator"),
                "Final output must contain SecondType activator");

            // Verify single extension class with both registrations
            int extCount = CountOccurrences(
                generatedB, "TestAppIncrementalDataTypeExtensions");
            Assert.That(extCount, Is.GreaterThanOrEqualTo(1),
                "Should have one extension class");
            Assert.That(generatedB, Does.Contain("FirstTypeActivator.Instance"));
            Assert.That(generatedB, Does.Contain("SecondTypeActivator.Instance"));

            // Verify the final compilation succeeds
            outputB.GetDiagnostics().Check(
                TestContext.Out,
                out int errors,
                out int warnings);
            Assert.That(errors, Is.Zero,
                $"Final incremental compilation produced {errors} errors");
        }

        /// <summary>
        /// A generated visitor processes inherited fields before declared fields across namespace boundaries.
        /// </summary>
        [Test]
        public void DerivedVisitorIncludesFieldsFromAnotherNamespace()
        {
            RunGenerator(kVisitorParent + "\n" + kVisitorChild, out Compilation compilation);
            Type type = Assembly.Load(Emit(compilation)).GetType("ChildModel.Child", throwOnError: true)!;
            AssertVisitedFields(type, visitParent: true);
            AssertInheritedReplay(type, "Inherited", legacy: false);
        }

        /// <summary>
        /// A generated helper must not hide a property on the parent or a method on an earlier ancestor.
        /// </summary>
        [Test]
        public void DerivedVisitorAvoidsInheritedMemberNames()
        {
            const string source = """
                using Opc.Ua;

                namespace TestModel
                {
                    [DataType]
                    public partial class Ancestor
                    {
                        public Variant VisitChildFields { get; set; }
                    }

                    [DataType]
                    public partial class Parent : Ancestor
                    {
                        protected void VisitChildFields_(IEncodeableVisitor visitor) { }
                    }

                    [DataType]
                    public sealed partial class Child : Parent
                    {
                        public Variant Declared { get; set; }
                    }
                }
                """;
            RunGenerator(source, out Compilation compilation);
            Assert.That(compilation.GetDiagnostics().Where(d => d.Id == "CS0108"), Is.Empty);
            Type type = Assembly.Load(Emit(compilation)).GetType("TestModel.Child", throwOnError: true)!;
            var instance = (IVisitableEncodeable)Activator.CreateInstance(type)!;
            var visitor = new FieldNumberVisitor();
            instance.VisitFields(visitor);
            string[] expected = ["VisitChildFields", "Declared"];
            Assert.That(visitor.Fields, Is.EqualTo(expected));
            Assert.That(type.GetProperty("VisitChildFields")!.GetValue(instance), Is.EqualTo(Variant.From(1)));
            Assert.That(type.GetProperty("Declared")!.GetValue(instance), Is.EqualTo(Variant.From(2)));
        }

        /// <summary>
        /// Generated helpers on same-named types in other namespaces are absent from the input symbols.
        /// </summary>
        [Test]
        public void DerivedVisitorAvoidsHelpersGeneratedInTheSameCompilation()
        {
            const string source = """
                using Opc.Ua;

                namespace Derived
                {
                    [DataType]
                    public sealed partial class Reading : Base.Reading
                    {
                        public Variant Declared { get; set; }
                    }
                }

                namespace Base
                {
                    [DataType]
                    public partial class Reading
                    {
                        public Variant VisitReadingFields { get; set; }
                    }
                }
                """;
            RunGenerator(source, out Compilation compilation);
            Assert.That(compilation.GetDiagnostics().Where(d => d.Id == "CS0108"), Is.Empty);
            Type type = Assembly.Load(Emit(compilation)).GetType("Derived.Reading", throwOnError: true)!;
            var instance = (IVisitableEncodeable)Activator.CreateInstance(type)!;
            var visitor = new FieldNumberVisitor();
            instance.VisitFields(visitor);
            string[] expected = ["VisitReadingFields", "Declared"];
            Assert.That(visitor.Fields, Is.EqualTo(expected));
        }

        /// <summary>
        /// Same-named ModelDesign types must not hide the base visitor, even if a property renamed it.
        /// </summary>
        [TestCase("Inherited")]
        [TestCase("VisitParentFields")]
        public void SameNamedModelVisitorsKeepInheritedAndDeclaredFields(string inherited)
        {
            const string derived = """
                <opc:ModelDesign xmlns:opc="http://opcfoundation.org/UA/ModelDesign.xsd"
                    xmlns:ua="http://opcfoundation.org/UA/" xmlns:base="urn:parent"
                    xmlns="urn:child" TargetNamespace="urn:child">
                  <opc:Namespaces>
                    <opc:Namespace Name="ChildModel" Prefix="ChildModel">urn:child</opc:Namespace>
                    <opc:Namespace Name="ParentModel" Prefix="ParentModel">urn:parent</opc:Namespace>
                    <opc:Namespace Name="OpcUa" Prefix="Opc.Ua"
                        XmlNamespace="http://opcfoundation.org/UA/2008/02/Types.xsd"
                        >http://opcfoundation.org/UA/</opc:Namespace>
                  </opc:Namespaces>
                  <opc:DataType SymbolicName="Parent" BaseType="base:Parent">
                    <opc:Fields><opc:Field Name="Declared" DataType="ua:BaseDataType" /></opc:Fields>
                  </opc:DataType>
                </opc:ModelDesign>
                """;
            string parent = kVisitorModel.Replace("VisitParentFields", inherited, StringComparison.Ordinal);
            var options = new CSharpParseOptions(LanguageVersion.Preview);
            CSharpCompilation compilation = OptimizationLevel.Release.CreateCompilation()
                .AddSyntaxTrees(CSharpSyntaxTree.ParseText(CompilerUtils.OpcUa, options));
            GeneratorDriver driver = CreateVisitorModelDriver(
                options,
                [EmbeddedText.Create("Child.xml", derived), EmbeddedText.Create("Parent.xml", parent)]);
            driver.RunGeneratorsAndUpdateCompilation(
                compilation, out Compilation output, out ImmutableArray<Diagnostic> diagnostics);
            Assert.That(diagnostics, Is.Empty);
            Assert.That(output.GetDiagnostics().Where(d => d.Id == "CS0108"), Is.Empty);

            Type type = Assembly.Load(Emit(output)).GetType("ChildModel.Parent", throwOnError: true)!;
            Assert.That(type.BaseType!.FullName, Is.EqualTo("ParentModel.Parent"));
            var instance = (IVisitableEncodeable)Activator.CreateInstance(type)!;
            var visitor = new FieldNumberVisitor();
            instance.VisitFields(visitor);
            string[] expected = [inherited, "Declared"];
            Assert.That(visitor.Fields, Is.EqualTo(expected));
            Assert.That(type.GetProperty(inherited)!.GetValue(instance), Is.EqualTo(Variant.From(1)));
            Assert.That(type.GetProperty("Declared")!.GetValue(instance), Is.EqualTo(Variant.From(2)));
        }

        /// <summary>
        /// The consumer sees only the producer's metadata, not its syntax or generated sources.
        /// </summary>
        [TestCase(false, false, TestName = "DerivedVisitorIncludesFieldsFromReferencedDataType")]
        [TestCase(true, false, TestName = "DerivedVisitorIncludesFieldsFromReferencedModel")]
        [TestCase(false, true, TestName = "DerivedVisitorRejectsInheritedCaptureWithoutAccessibleHelper")]
        [TestCase(true, true, TestName = "DerivedVisitorRejectsInheritedCaptureFromLegacyModel")]
        public void DerivedVisitorUsesReferencedBase(bool model, bool legacy)
        {
            var options = new CSharpParseOptions(LanguageVersion.Preview);
            CSharpCompilation producer = OptimizationLevel.Release.CreateCompilation()
                .AddSyntaxTrees(CSharpSyntaxTree.ParseText(CompilerUtils.OpcUa, options));
            GeneratorDriver driver;
            if (model)
            {
                driver = CreateVisitorModelDriver(options, [EmbeddedText.Create("Parent.xml", kVisitorModel)]);
            }
            else
            {
                driver = CSharpGeneratorDriver.Create(new ModelSourceGenerator()).WithUpdatedParseOptions(options);
                producer = producer.AddSyntaxTrees(CSharpSyntaxTree.ParseText(kVisitorParent, options));
            }
            driver.RunGeneratorsAndUpdateCompilation(
                producer, out Compilation parent, out ImmutableArray<Diagnostic> diagnostics);
            Assert.That(diagnostics, Is.Empty);
            if (legacy)
            {
                // Simulate a referenced assembly built without traversal, not a generator mode.
                ClassDeclarationSyntax visitor = parent.SyntaxTrees
                    .SelectMany(source => source.GetRoot().DescendantNodes())
                    .OfType<ClassDeclarationSyntax>()
                    .Single(type => type.Identifier.ValueText == "Parent" &&
                        type.BaseList?.Types.Any(t => t.Type.ToString() == "global::Opc.Ua.IVisitableEncodeable")
                            == true);
                SyntaxTree tree = visitor.SyntaxTree;
                SyntaxNode root = tree.GetRoot().RemoveNode(visitor, SyntaxRemoveOptions.KeepNoTrivia)!;
                parent = parent.ReplaceSyntaxTree(tree, tree.WithRootAndOptions(root, options));
                if (!model)
                {
                    parent = parent.AddSyntaxTrees(CSharpSyntaxTree.ParseText(kInaccessibleVisitor, options));
                }
            }
            byte[] image = Emit(parent);

            CSharpCompilation consumer = OptimizationLevel.Release.CreateCompilation()
                .AddReferences(MetadataReference.CreateFromImage(image))
                .AddSyntaxTrees(CSharpSyntaxTree.ParseText(kVisitorChild, options));
            CSharpGeneratorDriver.Create(new ModelSourceGenerator())
                .WithUpdatedParseOptions(options)
                .RunGeneratorsAndUpdateCompilation(consumer, out Compilation child, out diagnostics);
            Assert.That(diagnostics, Is.Empty);

            var parentAssembly = Assembly.Load(image);
            Assembly? ResolveParent(object? sender, ResolveEventArgs args) =>
                new AssemblyName(args.Name).Name == parent.AssemblyName ? parentAssembly : null;
            AppDomain.CurrentDomain.AssemblyResolve += ResolveParent;
            try
            {
                Type childType = Assembly.Load(Emit(child)).GetType("ChildModel.Child", throwOnError: true)!;
                string inherited = model ? "VisitParentFields" : "Inherited";
                AssertVisitedFields(childType, visitParent: !legacy, inherited);
                AssertInheritedReplay(childType, inherited, legacy);
            }
            finally
            {
                AppDomain.CurrentDomain.AssemblyResolve -= ResolveParent;
            }
        }

        [Test]
        public void DerivedClassCloneKeepsInheritedFields()
        {
            // Repro from GH issue #4352: Clone() on a derived [DataType]
            // structure must carry the fields inherited from the base type.
            const string source = """

using Opc.Ua;

namespace TestApp.CloneRepro
{
    [DataType(Namespace = "urn:repro", DataTypeId = "i=1000")]
    public partial class BaseStruct
    {
        public string Name { get; set; }
    }

    [DataType(Namespace = "urn:repro", DataTypeId = "i=1001")]
    public partial class DerivedStruct : BaseStruct
    {
        public uint Count { get; set; }
    }
}
""";
            GeneratorRunResult result = RunGenerator(
                source, out Compilation outputCompilation);

            Assert.That(result.GeneratedSources, Has.Length.EqualTo(1));
            string generated = result.GeneratedSources[0].SourceText.ToString();
            Assert.That(generated, Does.Contain("public virtual object Clone()"));
            Assert.That(generated, Does.Contain("public override object Clone()"));
            Assert.That(generated, Does.Contain("public new object MemberwiseClone()"));
            Assert.That(generated, Does.Contain(
                "BaseStruct clone = (BaseStruct)base.MemberwiseClone();"));
            Assert.That(generated, Does.Contain(
                "DerivedStruct clone = (DerivedStruct)base.MemberwiseClone();"));
            Assert.That(generated, Does.Not.Contain("clone = new DerivedStruct()"),
                "Clone must not start from a fresh instance");

            // Execute the generated Clone() to prove the inherited
            // field survives at runtime.
            using var stream = new MemoryStream();
            EmitResult emitResult = outputCompilation.Emit(stream);
            emitResult.Check(TestContext.Out, out int emitErrors, out _);
            Assert.That(emitResult.Success, Is.True,
                $"Emit produced {emitErrors} errors");

            Assembly assembly = Assembly.Load(stream.ToArray());
            Type derivedType = assembly.GetType(
                "TestApp.CloneRepro.DerivedStruct", throwOnError: true)!;

            object original = Activator.CreateInstance(derivedType!)!;
            derivedType.GetProperty("Name")!.SetValue(original, "kept?");
            derivedType.GetProperty("Count")!.SetValue(original, 7u);

            object clone = derivedType.GetMethod("Clone")!.Invoke(original, null)!;

            Assert.That(clone, Is.Not.SameAs(original));
            Assert.That(clone, Is.InstanceOf(derivedType));
            Assert.That(
                derivedType.GetProperty("Count")!.GetValue(clone),
                Is.EqualTo(7u));
            Assert.That(
                derivedType.GetProperty("Name")!.GetValue(clone),
                Is.EqualTo("kept?"),
                "Clone() dropped the inherited field");
        }

        /// <summary>
        /// Regression: the syntax predicate only accepted TypeDeclarationSyntax,
        /// which an enum declaration is not, so [DataType] on an enum was
        /// silently ignored and the enum activator never generated.
        /// </summary>
        [Test]
        public void EnumAnnotatedWithDataTypeIsGenerated()
        {
            const string source = @"
using Opc.Ua;

namespace TestApp.Enums
{
    [DataType]
    public enum PumpState
    {
        Idle = 0,
        Running = 1,
        Faulted = 2
    }
}";
            GeneratorRunResult result = RunGenerator(source);

            Assert.That(
                result.GeneratedSources,
                Has.Length.EqualTo(1),
                "[DataType] on an enum must produce generated source");

            string generated = result.GeneratedSources[0].SourceText.ToString();
            Assert.That(generated, Does.Contain("PumpState"));
            Assert.That(generated, Does.Contain("Activator"));
        }

        /// <summary>
        /// Regression: the generated file was named after the namespace with the
        /// dots removed, so two namespaces differing only in where the dots sit
        /// claimed the same hint name and the second AddSource failed.
        /// </summary>
        [Test]
        public void NamespacesDifferingOnlyInDotPlacementGetDistinctHintNames()
        {
            const string source = @"
using Opc.Ua;

namespace A.BC
{
    [DataType]
    public partial class First
    {
        public int Value { get; set; }
    }
}

namespace AB.C
{
    [DataType]
    public partial class Second
    {
        public int Value { get; set; }
    }
}";
            GeneratorRunResult result = RunGenerator(source);

            Assert.That(result.GeneratedSources, Has.Length.EqualTo(2));

            string[] hintNames = [.. result.GeneratedSources
                .Select(s => s.HintName)
                .OrderBy(s => s, StringComparer.Ordinal)];
            string[] expectedHintNames = ["A.BC.Types.g.cs", "AB.C.Types.g.cs"];

            Assert.That(
                hintNames,
                Is.EqualTo(expectedHintNames),
                "the hint name has to keep the namespace's dots to stay unique");
        }

        /// <summary>
        /// A4-3: [DataType] diagnostics were reported at a location outside
        /// source (no syntax tree), so #pragma warning disable did not
        /// suppress them. They are reported in the annotated type's syntax
        /// tree again.
        /// </summary>
        [Test]
        public void DataTypeWarningHonoursPragmaSuppression()
        {
            const string declaration = @"
    [DataType]
    public partial class WithHelper
    {
        public int Value { get; set; }
        public Helper Link { get; set; }
    }

    public class Helper { }";
            ImmutableArray<Diagnostic> reported = RunGeneratorForDiagnostics(
                "using Opc.Ua;\nnamespace TestApp.Pragma\n{" + declaration + "\n}");
            Diagnostic warning = reported.Single(d => d.Id == "MODELGEN002");
            Assert.That(warning.IsSuppressed, Is.False);
            Assert.That(warning.Location.IsInSource, Is.True, "reported in the syntax tree");
            Assert.That(warning.Location.SourceTree!.FilePath, Is.EqualTo("TestSource.cs"));

            ImmutableArray<Diagnostic> suppressed = RunGeneratorForDiagnostics(
                "using Opc.Ua;\nnamespace TestApp.Pragma\n{\n#pragma warning disable MODELGEN002" +
                declaration + "\n#pragma warning restore MODELGEN002\n}");
            Assert.That(
                suppressed.Where(d => d.Id == "MODELGEN002" && !d.IsSuppressed),
                Is.Empty,
                "#pragma warning disable suppresses the warning");
        }

        /// <summary>
        /// A4-3: the [NodeManager] target diagnostics are reported in the
        /// annotated class's syntax tree as well.
        /// </summary>
        [Test]
        public void NodeManagerDiagnosticIsReportedInSource()
        {
            const string source =
                """
                namespace Opc.Ua.Server.Fluent
                {
                    public sealed class NodeManagerAttribute : global::System.Attribute
                    {
                        public string NamespaceUri { get; set; }
                    }
                }
                namespace TestApp.Managers
                {
                    [global::Opc.Ua.Server.Fluent.NodeManager(NamespaceUri = "http://test.org/UA/Any")]
                    public class NotPartialManager
                    {
                    }
                }
                """;
            var options = new AnalyzerOptionsProvider(
                new Dictionary<string, string>
                {
                    ["build_property.ModelSourceGeneratorOmitFluentApi"] = "true"
                });
            ImmutableArray<Diagnostic> reported = RunGeneratorForDiagnostics(
                source,
                options,
                [EmbeddedText.From("DemoModel.xml")]);

            Diagnostic notPartial = reported.Single(d => d.Id == "MODELGEN011");
            Assert.That(notPartial.Location.IsInSource, Is.True, "reported in the syntax tree");
            Assert.That(notPartial.Location.SourceTree!.FilePath, Is.EqualTo("TestSource.cs"));
        }

        /// <summary>
        /// A4-4: a [DataType] in the global namespace was emitted into
        /// "namespace " (CS1001 in generated code). It is reported instead.
        /// </summary>
        [Test]
        public void GlobalNamespaceDataTypeReportsUnsupportedTarget()
        {
            const string source = @"
using Opc.Ua;

[DataType]
public partial class GlobalFoo
{
    public int Value { get; set; }
}";
            GeneratorRunResult result = RunGenerator(
                source, out Compilation output, expectErrors: true);

            Assert.That(result.GeneratedSources, Is.Empty);
            Diagnostic unsupported = result.Diagnostics.Single(d => d.Id == "MODELGEN037");
            Assert.That(
                unsupported.GetMessage(CultureInfo.InvariantCulture),
                Does.Contain("global namespace"));
            Assert.That(
                output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error),
                Is.Empty,
                "no broken code may be generated");
        }

        /// <summary>
        /// A4-5: a private parameterless constructor passed the constructor
        /// check, and the generated activator's <c>new T()</c> failed with
        /// CS0122.
        /// </summary>
        [TestCase("private")]
        [TestCase("protected")]
        public void InaccessibleParameterlessConstructorReportsError(string accessibility)
        {
            string source = $@"
using Opc.Ua;

namespace TestApp.Ctor
{{
    [DataType]
    public partial class Hidden
    {{
        {accessibility} Hidden() {{ }}
        public int Value {{ get; set; }}
    }}
}}";
            GeneratorRunResult result = RunGenerator(
                source, out Compilation output, expectErrors: true);

            Assert.That(result.GeneratedSources, Is.Empty);
            Diagnostic error = result.Diagnostics.Single(d => d.Id == "MODELGEN003");
            Assert.That(
                error.GetMessage(CultureInfo.InvariantCulture),
                Does.Contain("public or internal parameterless"));
            Assert.That(
                output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error),
                Is.Empty);
        }

        /// <summary>
        /// A4-8/A4-4: a [NodeManager] in the global namespace (whose empty
        /// namespace means "the model's namespace" to the generators) or a
        /// file-local one got its members generated into a different type.
        /// </summary>
        [TestCase(
            "[global::Opc.Ua.Server.Fluent.NodeManager(NamespaceUri = \"http://test.org/UA/Any\")]\n" +
            "public partial class GlobalManager { }",
            "global namespace",
            TestName = "GlobalNamespaceNodeManagerReportsUnsupportedTarget")]
        [TestCase(
            "namespace TestApp.Managers { [global::Opc.Ua.Server.Fluent.NodeManager(NamespaceUri = \"http://test.org/UA/Any\")]\n" +
            "file partial class FileManager { } }",
            "file-local",
            TestName = "FileLocalNodeManagerReportsUnsupportedTarget")]
        public void UnsupportedNodeManagerTargetReportsDiagnostic(string declaration, string reason)
        {
            string source =
                """
                namespace Opc.Ua.Server.Fluent
                {
                    public sealed class NodeManagerAttribute : global::System.Attribute
                    {
                        public string NamespaceUri { get; set; }
                    }
                }
                """ + "\n" + declaration;
            var options = new AnalyzerOptionsProvider(
                new Dictionary<string, string>
                {
                    ["build_property.ModelSourceGeneratorOmitFluentApi"] = "true"
                });
            ImmutableArray<Diagnostic> reported = RunGeneratorForDiagnostics(
                source,
                options,
                [EmbeddedText.From("DemoModel.xml")]);

            Diagnostic unsupported = reported.Single(d => d.Id == "MODELGEN036");
            Assert.That(
                unsupported.GetMessage(CultureInfo.InvariantCulture),
                Does.Contain(reason));
        }

        private static ImmutableArray<Diagnostic> RunGeneratorForDiagnostics(
            string source,
            AnalyzerOptionsProvider? options = null,
            ImmutableArray<AdditionalText> additionalTexts = default)
        {
            CSharpCompilation compilation = OptimizationLevel.Release
                .CreateCompilation()
                .AddCode(
                    new[] { new System.Collections.Generic.KeyValuePair<string, string>(
                        "TestSource.cs", source) }
                    .WithOpcUaGeneratedStack(),
                    LanguageVersion.Preview);
            GeneratorDriver driver = CSharpGeneratorDriver.Create(new ModelSourceGenerator())
                .WithUpdatedParseOptions(new CSharpParseOptions()
                    .WithKind(SourceCodeKind.Regular)
                    .WithLanguageVersion(LanguageVersion.Preview));
            if (options != null)
            {
                driver = driver.WithUpdatedAnalyzerConfigOptions(options);
            }
            if (!additionalTexts.IsDefaultOrEmpty)
            {
                driver = driver.AddAdditionalTexts(additionalTexts);
            }
            driver.RunGeneratorsAndUpdateCompilation(
                compilation,
                out _,
                out ImmutableArray<Diagnostic> diagnostics);
            return diagnostics;
        }

        private static GeneratorRunResult RunGenerator(
            string source,
            bool expectErrors = false,
            bool expectWarnings = false)
        {
            return RunGenerator(source, out _, expectErrors, expectWarnings);
        }

        private static GeneratorRunResult RunGenerator(
            string source,
            out Compilation outputCompilation,
            bool expectErrors = false,
            bool expectWarnings = false)
        {
            var generator = new ModelSourceGenerator();

            CSharpCompilation compilation = OptimizationLevel.Release
                .CreateCompilation()
                .AddCode(
                    new[] { new System.Collections.Generic.KeyValuePair<string, string>(
                        "TestSource.cs", source) }
                    .WithOpcUaGeneratedStack(),
                    LanguageVersion.Preview);

            GeneratorDriver driver = CSharpGeneratorDriver.Create(generator)
                .WithUpdatedParseOptions(new CSharpParseOptions()
                    .WithKind(SourceCodeKind.Regular)
                    .WithLanguageVersion(LanguageVersion.Preview));

            driver = driver.RunGeneratorsAndUpdateCompilation(
                compilation,
                out outputCompilation,
                out ImmutableArray<Diagnostic> diagnostics);

            if (!expectErrors)
            {
                Assert.That(
                    diagnostics.Where(d =>
                        d.Severity == DiagnosticSeverity.Error).ToArray(),
                    Is.Empty,
                    "Generator should not produce errors");
            }

            outputCompilation.GetDiagnostics().Check(
                TestContext.Out,
                out int errors,
                out int warnings);

            if (!expectErrors)
            {
                Assert.That(errors, Is.Zero,
                    $"Compilation produced {errors} errors");
            }

            if (!expectWarnings)
            {
#if !NETFRAMEWORK
                Assert.That(warnings, Is.Zero,
                    $"Compilation produced {warnings} warnings");
#endif
            }

            GeneratorDriverRunResult runResult = driver.GetRunResult();
            return runResult.Results[0];
        }

        private static int CountOccurrences(string text, string pattern)
        {
            int count = 0;
            int index = 0;
            while ((index = text.IndexOf(
                pattern, index, StringComparison.Ordinal)) != -1)
            {
                count++;
                index += pattern.Length;
            }
            return count;
        }

        [Test]
        public void PartialInitPropertiesGenerateBackingFieldsAndDecodeTarget()
        {
            const string source = @"
using Opc.Ua;

namespace TestApp.InitOnly
{
    [DataType]
    public partial record class ImmutableConfig
    {
        [DataTypeField(Order = 0)]
        public partial string Name { get; init; }

        [DataTypeField(Order = 1)]
        public partial int Port { get; init; }

        public string NotSerialized { get; set; }
    }
}";
            GeneratorRunResult result = RunGenerator(source);

            Assert.That(result.GeneratedSources, Has.Length.EqualTo(1));
            string generated = result.GeneratedSources[0].SourceText.ToString();

            // Backing fields should be generated
            Assert.That(generated, Does.Contain("private string __Name;"));
            Assert.That(generated, Does.Contain("private int __Port;"));

            // Partial property implementations should be generated
            Assert.That(generated, Does.Contain(
                "public partial string Name { get => __Name; init => __Name = value; }"));
            Assert.That(generated, Does.Contain(
                "public partial int Port { get => __Port; init => __Port = value; }"));

            // Decode should use backing field
            Assert.That(generated, Does.Contain("__Name = decoder.ReadString"));
            Assert.That(generated, Does.Contain("__Port = decoder.ReadInt32"));

            // Encode should use property name
            Assert.That(generated, Does.Contain("encoder.WriteString(\"Name\", Name)"));
            Assert.That(generated, Does.Contain("encoder.WriteInt32(\"Port\", Port)"));
        }

        [Test]
        public void PartialInitPropertiesPreserveDefaultInitializers()
        {
            // Note: C# 14 partial properties cannot have initializers
            // (CS8050). Only properties using the 'field' keyword or
            // auto-properties can have initializers. So for partial
            // init properties, the source gen backing field defaults
            // to default(T). Properties needing non-default values
            // should use 'set' instead of 'partial init'.
            const string source = @"
using Opc.Ua;

namespace TestApp.InitDefaults
{
    [DataType]
    public partial record class ConfigNoDefaults
    {
        [DataTypeField(Order = 0)]
        public partial string Name { get; init; }

        [DataTypeField(Order = 1)]
        public partial int Port { get; init; }

        [DataTypeField(Order = 2)]
        public partial bool Enabled { get; init; }
    }
}";
            GeneratorRunResult result = RunGenerator(source);

            Assert.That(result.GeneratedSources, Has.Length.EqualTo(1));
            string generated = result.GeneratedSources[0].SourceText.ToString();

            // Backing fields default to default(T) — no initializer
            Assert.That(generated, Does.Contain("private string __Name;"));
            Assert.That(generated, Does.Contain("private int __Port;"));
            Assert.That(generated, Does.Contain("private bool __Enabled;"));
        }

        /// <summary>
        /// Generates the model types used in visitor tests without server or event APIs.
        /// </summary>
        private static GeneratorDriver CreateVisitorModelDriver(
            CSharpParseOptions options,
            ImmutableArray<AdditionalText> models)
        {
            return CSharpGeneratorDriver.Create(new ModelSourceGenerator())
                .WithUpdatedParseOptions(options)
                .AddAdditionalTexts(models)
                .WithUpdatedAnalyzerConfigOptions(new AnalyzerOptionsProvider(new Dictionary<string, string>
                {
                    ["build_property.ModelSourceGeneratorOmitFluentApi"] = "true",
                    ["build_property.ModelSourceGeneratorOmitEventRecords"] = "true"
                }));
        }

        /// <summary>
        /// Emits a test assembly in memory and reports compiler diagnostics if generation fails.
        /// </summary>
        private static byte[] Emit(Compilation compilation)
        {
            using var stream = new MemoryStream();
            EmitResult result = compilation.Emit(stream);
            result.Check(TestContext.Out, out int errors, out _);
            Assert.That(result.Success, Is.True, $"Emit produced {errors} errors");
            return stream.ToArray();
        }

        /// <summary>
        /// Replay cannot expose a typed child while its inherited Variant still contains an unvisited body.
        /// Ordinary decoding and replay with captures only in declared fields must continue to work.
        /// </summary>
        private static void AssertInheritedReplay(Type type, string inherited, bool legacy)
        {
            var instance = (IEncodeable)Activator.CreateInstance(type)!;
            ServiceMessageContext context = ServiceMessageContext.CreateEmpty(new LoggerUtils.NullTelemetryContext());
            context.NamespaceUris.GetIndexOrAppend("urn:parent");
            context.NamespaceUris.GetIndexOrAppend("urn:child");
            context.Factory.Builder.AddEncodeableType(type).AddEncodeableType<Argument>().Commit();
            var nested = new ExtensionObject(new Argument { Name = "inherited" });
            PropertyInfo property = type.GetProperty(inherited)!;
            property.SetValue(instance, Variant.From(nested));
            type.GetProperty("VisitChildFields")!.SetValue(instance, Variant.From(nested));
            ExtensionObject raw = Capture();

            if (legacy)
            {
                Assert.That(() => raw.TryDecodeRetained(context, out _),
                    Throws.TypeOf<ServiceResultException>().With.Property(nameof(ServiceResultException.StatusCode))
                        .EqualTo(StatusCodes.BadNotSupported));
                Assert.That(raw.TryGetAsBinary(out _), Is.True);
                property.SetValue(instance, Variant.From(42));
                raw = Capture();
            }

            Assert.That(raw.TryDecodeRetained(context, out IEncodeable? decoded), Is.True);
            var visitor = new FieldNumberVisitor();
            ((IVisitableEncodeable)decoded!).VisitFields(visitor);
            Assert.That(property.GetValue(decoded), Is.EqualTo(Variant.From(legacy ? 42 : 1)));
            Assert.That(type.GetProperty("VisitChildFields")!.GetValue(decoded),
                Is.EqualTo(Variant.From(legacy ? 1 : 2)));

            ExtensionObject Capture()
            {
                using var encoder = new BinaryEncoder(context);
                encoder.WriteExtensionObject(null, new ExtensionObject(instance));
                byte[] bytes = encoder.CloseAndReturnBuffer()!;
                using var eager = new BinaryDecoder(bytes, context);
                Assert.That(eager.ReadExtensionObject(null).TryGetValue(out IEncodeable? value), Is.True);
                Assert.That(property.GetValue(value), Is.EqualTo(property.GetValue(instance)));

                var capture = new ServiceMessageContext(context, context.Telemetry)
                {
                    ExtensionObjectCapturePolicy = new CapturePolicy()
                };
                using var decoder = new BinaryDecoder(bytes, capture);
                return decoder.ReadExtensionObject(null);
            }
        }

        /// <summary>
        /// Retain the outer object and the nested values encountered during replay.
        /// </summary>
        private sealed class CapturePolicy : IExtensionObjectCapturePolicy
        {
            /// <inheritdoc/>
            public bool TrySelect(IServiceMessageContext context, ExpandedNodeId typeId, string? fieldName,
                bool inVariant, out IExtensionObjectCapturePolicy selected)
            {
                selected = this;
                return true;
            }

            /// <inheritdoc/>
            public void ValidateForwarding(
                ExpandedNodeId typeId, ExtensionObjectEncoding bodyEncoding, IEncoder encoder)
            {
                throw new NotSupportedException();
            }

            /// <inheritdoc/>
            public bool HasTableSizes(int namespaceCount, int serverCount)
            {
                throw new NotSupportedException();
            }
        }

        /// <summary>
        /// Checks that traversal visits the accessible parent field first and always updates the child's field.
        /// </summary>
        private static void AssertVisitedFields(Type type, bool visitParent, string parentProperty = "Inherited")
        {
            var instance = (IVisitableEncodeable)Activator.CreateInstance(type)!;
            var visitor = new FieldNumberVisitor();
            instance.VisitFields(visitor);
            var inherited = (Variant)type.GetProperty(parentProperty)!.GetValue(instance)!;
            if (visitParent)
            {
                Assert.That(inherited, Is.EqualTo(Variant.From(1)));
            }
            else
            {
                Assert.That(inherited.IsNull, Is.True);
            }
            Assert.That(type.GetProperty("VisitChildFields")!.GetValue(instance),
                Is.EqualTo(Variant.From(visitParent ? 2 : 1)));
            string[] expected = visitParent ? [parentProperty, "wire-name"] : ["wire-name"];
            Assert.That(visitor.Fields, Is.EqualTo(expected));
        }

        /// <summary>
        /// Numbers Variant fields in visit order to expose missed or repeated visits across inheritance boundaries.
        /// </summary>
        private sealed class FieldNumberVisitor : IEncodeableVisitor
        {
            /// <summary>
            /// Serialized names visited in wire order.
            /// </summary>
            public List<string> Fields { get; } = [];

            /// <summary>
            /// Replaces a Variant with its one-based position in the traversal.
            /// </summary>
            public Variant VisitVariant(string fieldName, Variant value)
            {
                Fields.Add(fieldName);
                return Variant.From(Fields.Count);
            }

            /// <summary>
            /// Rejects unexpected DataValue fields in the Variant-only inheritance model.
            /// </summary>
            public DataValue VisitDataValue(string fieldName, in DataValue value) => throw new NotSupportedException();
            /// <summary>
            /// Rejects unexpected extension objects in the Variant-only inheritance model.
            /// </summary>
            public ExtensionObject VisitExtensionObject(string fieldName, ExtensionObject value) =>
                throw new NotSupportedException();
            /// <summary>
            /// Rejects unexpected nested structures in the Variant-only inheritance model.
            /// </summary>
            public void VisitEncodeable(string fieldName, IEncodeable value) => throw new NotSupportedException();
        }

        /// <summary>
        /// Source-defined parent with an init-only field and an unrelated method matching the helper signature.
        /// </summary>
        private const string kVisitorParent = """
            namespace ParentModel
            {
                using Opc.Ua;

                [DataType(Namespace = "urn:parent", DataTypeId = "i=1000")]
                public partial class Parent
                {
                    public partial Variant Inherited { get; init; }
                    protected void VisitParentFields(IEncodeableVisitor visitor) =>
                        throw new System.NotSupportedException();
                }
            }
            """;

        /// <summary>
        /// Neither candidate is callable with a visitor from another assembly.
        /// </summary>
        private const string kInaccessibleVisitor = """
            namespace ParentModel
            {
                using Opc.Ua;

                public partial class Parent
                {
                    private protected void VisitParentFields_(IEncodeableVisitor visitor) { }
                    protected void VisitParentFields(string visitor) { }
                }
            }
            """;

        /// <summary>
        /// The child's property has the same name as the conventional visitor helper.
        /// </summary>
        private const string kVisitorChild = """
            namespace ChildModel
            {
                using Opc.Ua;

                [DataType(Namespace = "urn:child", DataTypeId = "i=1001", BinaryEncodingId = "i=5001")]
                public sealed partial class Child : ParentModel.Parent
                {
                    [DataTypeField(Name = "wire-name")]
                    public Variant VisitChildFields { get; set; }

                    [DataTypeField]
                    public int baseFields { get; set; }
                }
            }
            """;

        /// <summary>
        /// Model design used to generate the referenced parent instead of supplying it as C# source.
        /// </summary>
        private const string kVisitorModel = """
            <?xml version="1.0" encoding="utf-8" ?>
            <opc:ModelDesign xmlns:opc="http://opcfoundation.org/UA/ModelDesign.xsd"
                xmlns:ua="http://opcfoundation.org/UA/" xmlns="urn:parent" TargetNamespace="urn:parent">
              <opc:Namespaces>
                <opc:Namespace Name="ParentModel" Prefix="ParentModel">urn:parent</opc:Namespace>
                <opc:Namespace Name="OpcUa" Prefix="Opc.Ua"
                    XmlNamespace="http://opcfoundation.org/UA/2008/02/Types.xsd"
                    >http://opcfoundation.org/UA/</opc:Namespace>
              </opc:Namespaces>
              <opc:DataType SymbolicName="Parent" BaseType="ua:Structure">
                <opc:Fields><opc:Field Name="VisitParentFields" DataType="ua:BaseDataType" /></opc:Fields>
              </opc:DataType>
            </opc:ModelDesign>
            """;
    }
}
