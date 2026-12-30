// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Xml;
using Moq;
using NUnit.Framework;
using Opc.Ua.Schema.Model;

namespace Opc.Ua.SourceGeneration.Generator.Tests
{
    /// <summary>
    /// Unit tests for the <see cref="ObjectTypeProxyGenerator"/> class.
    /// </summary>
    [TestFixture]
    [Category("Generator")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public class ObjectTypeProxyGeneratorTests
    {
        private const string kTestNamespaceUri = "http://test.org/UA/";
        private const string kTestNamespacePrefix = "Test";
        private const string kForeignNamespaceUri = "http://foreign.org/UA/";
        private const string kForeignNamespacePrefix = "Foreign";

        private Mock<IFileSystem> m_mockFileSystem;
        private Mock<IModelDesign> m_mockModelDesign;
        private Mock<ITelemetryContext> m_mockTelemetry;
        private Namespace m_targetNamespace;
        private GeneratorContext m_context = null!;

        [SetUp]
        public void SetUp()
        {
            m_mockFileSystem = new Mock<IFileSystem>();
            m_mockModelDesign = new Mock<IModelDesign>();
            m_mockTelemetry = new Mock<ITelemetryContext>();

            m_targetNamespace = new Namespace
            {
                Value = kTestNamespaceUri,
                Prefix = kTestNamespacePrefix,
                Name = "TestNamespace"
            };
            m_mockModelDesign.Setup(m => m.TargetNamespace).Returns(m_targetNamespace);
            m_mockModelDesign.Setup(m => m.Namespaces).Returns([m_targetNamespace]);
            m_mockModelDesign.Setup(m => m.GetNodeDesigns()).Returns([]);
            m_mockModelDesign.Setup(m => m.IsExcluded(It.IsAny<NodeDesign>())).Returns(false);
        }

        [Test]
        public void Constructor_NullContext_ThrowsArgumentNullException()
        {
            Assert.Throws<ArgumentNullException>(
                () => new ObjectTypeProxyGenerator(null!));
        }

        [Test]
        public void Constructor_ValidContext_CreatesInstance()
        {
            GeneratorContext context = CreateContext();
            var generator = new ObjectTypeProxyGenerator(context);
            Assert.That(generator, Is.Not.Null);
        }

        [Test]
        public void Emit_NoObjectTypes_DoesNotCreateFile()
        {
            GeneratorContext context = CreateContext();
            var generator = new ObjectTypeProxyGenerator(context);

            Resource[] resources = [.. generator.Emit()];

            Assert.That(resources, Is.Empty);
            m_mockFileSystem.Verify(
                fs => fs.OpenWrite(It.IsAny<string>()),
                Times.Never);
        }

        [Test]
        public void Emit_ObjectTypeWithoutMethods_StillEmitsClass()
        {
            ObjectTypeDesign objectType = CreateObjectType("EmptyType");
            m_mockModelDesign.Setup(m => m.GetNodeDesigns()).Returns([objectType]);

            using var stream = new MemoryStream();
            m_mockFileSystem
                .Setup(fs => fs.OpenWrite(It.IsAny<string>()))
                .Returns(stream);

            GeneratorContext context = CreateContext();
            var generator = new ObjectTypeProxyGenerator(context);

            Resource[] resources = [.. generator.Emit()];

            Assert.That(resources, Has.Length.EqualTo(1));
            string content = Encoding.UTF8.GetString(stream.ToArray());
            // Even with no declared methods we still emit the *TypeClient
            // so derived models can inherit from it.
            Assert.That(content, Does.Contain("public partial class EmptyTypeClient"));
            Assert.That(content, Does.Contain(": global::Opc.Ua.ObjectTypeClient"));
        }

        [Test]
        public void Emit_ExcludedObjectType_IsSkipped()
        {
            ObjectTypeDesign objectType = CreateObjectType(
                "ExcludedType",
                CreateMethod("DoIt"));
            m_mockModelDesign.Setup(m => m.GetNodeDesigns()).Returns([objectType]);
            m_mockModelDesign
                .Setup(m => m.IsExcluded(objectType))
                .Returns(true);

            GeneratorContext context = CreateContext();
            var generator = new ObjectTypeProxyGenerator(context);

            Resource[] resources = [.. generator.Emit()];

            Assert.That(resources, Is.Empty);
            m_mockFileSystem.Verify(
                fs => fs.OpenWrite(It.IsAny<string>()),
                Times.Never);
        }

        [Test]
        public void EmitStatusVariantsAreDisabledByDefault()
        {
            ObjectTypeDesign objectType = CreateObjectType("FooType", CreateMethod("Reset"));
            m_mockModelDesign.Setup(m => m.GetNodeDesigns()).Returns([objectType]);
            using var stream = new MemoryStream();
            m_mockFileSystem.Setup(fs => fs.OpenWrite(It.IsAny<string>())).Returns(stream);

            new ObjectTypeProxyGenerator(CreateContext()).Emit();
            string content = Encoding.UTF8.GetString(stream.ToArray());

            Assert.That(content, Does.Contain("ValueTask ResetAsync("));
            Assert.That(content, Does.Not.Contain("WithStatusAsync"));
            Assert.That(content, Does.Not.Contain("CallMethodWithStatusAsync"));
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        public void EmitStatusVariantsPreserveTypedOutputsAndOriginalMethods(int outputCount)
        {
            Parameter[] outputs = outputCount switch
            {
                0 => [],
                1 => [CreateParameter("returnCode", BasicDataType.UInt32)],
                _ => [
                    CreateParameter("returnCode", BasicDataType.UInt32),
                    CreateParameter("message", BasicDataType.String)
                ]
            };
            MethodDesign method = CreateMethod(
                "Execute", inputs: [CreateParameter("request", BasicDataType.Int32)], outputs: outputs);
            ObjectTypeDesign objectType = CreateObjectType("FooType", method);
            m_mockModelDesign.Setup(m => m.GetNodeDesigns()).Returns([objectType]);
            using var stream = new MemoryStream();
            m_mockFileSystem.Setup(fs => fs.OpenWrite(It.IsAny<string>())).Returns(stream);

            new ObjectTypeProxyGenerator(CreateContext(new GeneratorOptions
            {
                ObjectTypeProxyMethodsWithStatus = true
            })).Emit();
            string content = Encoding.UTF8.GetString(stream.ToArray());
            string statusType = outputCount switch
            {
                0 => "<global::Opc.Ua.StatusCode>",
                1 => "<(global::Opc.Ua.StatusCode CallStatus, uint returnCode)>",
                _ => "<(global::Opc.Ua.StatusCode CallStatus, uint returnCode, string message)>"
            };

            Assert.That(content, Does.Contain($"ValueTask{statusType} ExecuteWithStatusAsync("));
            Assert.That(content, Does.Contain(" ExecuteAsync("));
            Assert.That(content, Does.Contain("int request,"));
            Assert.That(content, Does.Contain("Variant.From(request)"));
            if (outputCount == 0)
            {
                Assert.That(content, Does.Contain("await CallMethodWithStatusAsync("));
                Assert.That(content, Does.Contain("await CallMethodAsync("));
            }
            else
            {
                Assert.That(content, Does.Contain("await base.CallMethodForProjectionAsync("));
                Assert.That(content, Does.Contain("var _callStatus = _completedCall.Results[0].StatusCode;"));
                Assert.That(content, Does.Not.Contain("await CallMethodWithStatusAsync("));
            }
            Assert.That(content, Does.Contain($"global::{kTestNamespacePrefix}.MethodIds.FooType_Execute"));
            Assert.That(content, Does.Contain($"\"{kTestNamespaceUri}\","));
            Assert.That(content, Does.Contain("\"Execute\","));
            Assert.That(content, Does.Contain(outputCount switch
            {
                0 => "return _callStatus;",
                1 => "return (_callStatus, _returnCode);",
                _ => "return (_callStatus, _returnCode, _message);"
            }));
            if (outputCount > 0)
            {
                Assert.That(content, Does.Contain("_outputArguments[0].TryGetValue(out _returnCode"));
            }
        }

        [Test]
        public void EmitStatusVariantsAvoidStatusNameCollisionsWithoutRenamingLegacyArguments()
        {
            MethodDesign method = CreateMethod("Execute",
                inputs: [CreateParameter("_callStatus", BasicDataType.Int32)],
                outputs: [CreateParameter("CallStatus", BasicDataType.UInt32)]);
            ObjectTypeDesign objectType = CreateObjectType("FooType", method);
            m_mockModelDesign.Setup(m => m.GetNodeDesigns()).Returns([objectType]);
            using var stream = new MemoryStream();
            m_mockFileSystem.Setup(fs => fs.OpenWrite(It.IsAny<string>())).Returns(stream);

            new ObjectTypeProxyGenerator(CreateContext(new GeneratorOptions
            {
                ObjectTypeProxyMethodsWithStatus = true
            })).Emit();
            string content = Encoding.UTF8.GetString(stream.ToArray());

            Assert.That(content, Does.Contain("ValueTask<uint> ExecuteAsync("));
            Assert.That(content, Does.Contain("StatusCode CallStatus, uint callStatusOut)> ExecuteWithStatusAsync("));
            Assert.That(content, Does.Contain("int _callStatus,"));
            Assert.That(content, Does.Contain("var _callStatus_ = _completedCall.Results[0].StatusCode;"));
            Assert.That(content, Does.Contain("return (_callStatus_, _callStatusOut);"));
        }

        /// <summary>
        /// Projection locals must not rename public parameters or tuple members when a model uses the same names.
        /// </summary>
        [Test]
        public void ProjectionLocalsAvoidExistingMethodArguments()
        {
            MethodDesign method = CreateMethod("Execute",
                inputs: [CreateParameter("_typedSession", BasicDataType.Int32)],
                outputs:
                [
                    CreateParameter("CompletedCall", BasicDataType.UInt32),
                    CreateParameter("ProjectionError", BasicDataType.UserDefined, symbolicName: "MyStruct")
                ]);
            ObjectTypeDesign objectType = CreateObjectType("FooType", method);
            m_mockModelDesign.Setup(m => m.GetNodeDesigns()).Returns([objectType]);
            using var stream = new MemoryStream();
            m_mockFileSystem.Setup(fs => fs.OpenWrite(It.IsAny<string>())).Returns(stream);

            new ObjectTypeProxyGenerator(CreateContext()).Emit();
            string content = Encoding.UTF8.GetString(stream.ToArray());

            Assert.That(content, Does.Contain("int _typedSession,"));
            Assert.That(content, Does.Contain("(uint completedCall, global::Test.MyStruct projectionError)"));
            Assert.That(content, Does.Contain("var _typedSession_ = await base.EnsureTypedOutputsSupportedAsync(ct)"));
            Assert.That(content, Does.Contain("out _projectionError, _typedSession_.MessageContext"));
            Assert.That(content, Does.Contain("var _completedCall_ = await base.CallMethodForProjectionAsync("));
            Assert.That(content, Does.Contain("_completedCall_, _projectionError_);"));
        }

        [Test]
        public void EmitStatusVariantsRejectNullRequiredPrimitiveOutputsWithoutChangingLegacyNullBehavior()
        {
            ObjectTypeDesign objectType = CreateObjectType("FooType",
                CreateMethod("Execute", outputs: [CreateParameter("returnCode", BasicDataType.Byte)]));
            m_mockModelDesign.Setup(m => m.GetNodeDesigns()).Returns([objectType]);
            using var stream = new MemoryStream();
            m_mockFileSystem.Setup(fs => fs.OpenWrite(It.IsAny<string>())).Returns(stream);

            new ObjectTypeProxyGenerator(CreateContext(new GeneratorOptions
            {
                ObjectTypeProxyMethodsWithStatus = true
            })).Emit();
            string content = Encoding.UTF8.GetString(stream.ToArray());
            int statusStart = content.IndexOf(" ExecuteWithStatusAsync(", StringComparison.Ordinal);
            string legacy = content[..statusStart];
            string withStatus = content[statusStart..];

            Assert.That(legacy, Does.Contain("_returnCode = default!;"));
            Assert.That(withStatus, Does.Match(
                @"if \(_outputArguments\[0\]\.IsNull\)\s*\{\s*" +
                @"throw new global::Opc\.Ua\.ServiceResultException\("));
        }

        [Test]
        public void Emit_ObjectTypeWithMethod_CreatesExpectedFile()
        {
            MethodDesign method = CreateMethod(
                "DoIt",
                inputs: [
                    CreateParameter("requestId", BasicDataType.Int32)
                ],
                outputs: [
                    CreateParameter("result", BasicDataType.NodeId)
                ]);
            ObjectTypeDesign objectType = CreateObjectType("FooType", method);
            m_mockModelDesign.Setup(m => m.GetNodeDesigns()).Returns([objectType]);

            using var stream = new MemoryStream();
            string? capturedPath = null;
            m_mockFileSystem
                .Setup(fs => fs.OpenWrite(It.IsAny<string>()))
                .Callback<string>(p => capturedPath = p)
                .Returns(stream);

            GeneratorContext context = CreateContext();
            var generator = new ObjectTypeProxyGenerator(context);

            Resource[] resources = [.. generator.Emit()];

            Assert.That(resources, Has.Length.EqualTo(1));
            Assert.That(capturedPath, Is.Not.Null);
            Assert.That(
                capturedPath,
                Does.Contain($"{kTestNamespacePrefix}.TypeProxies.g.cs"));

            string content = Encoding.UTF8.GetString(stream.ToArray());
            Assert.That(
                content,
                Does.Contain($"namespace {kTestNamespacePrefix}"));
            Assert.That(content, Does.Contain("public partial class FooTypeClient"));
            Assert.That(
                content,
                Does.Contain(": global::Opc.Ua.ObjectTypeClient"));
            Assert.That(content, Does.Contain("DoItAsync"));
            Assert.That(content, Does.Contain("int requestId"));
            Assert.That(
                content,
                Does.Contain("global::Opc.Ua.Variant.From(requestId)"));
            Assert.That(
                content,
                Does.Contain($"global::{kTestNamespacePrefix}.MethodIds.FooType_DoIt"));
            Assert.That(content, Does.Contain("await base.CallMethodForProjectionAsync("));
            Assert.That(content, Does.Contain("ConfigureAwait(false)"));
            Assert.That(content, Does.Contain("global::Opc.Ua.NodeId _result;"));
            Assert.That(content, Does.Contain("_outputArguments[0].IsNull"));
            Assert.That(content, Does.Contain("_result = default!;"));
            Assert.That(content, Does.Contain("TryGetValue(out _result"));
            Assert.That(content, Does.Contain("return _result;"));
        }

        [Test]
        public void Emit_Method_EmitsBrowseNameAndNamespaceForInteropFallback()
        {
            // Regression for the interoperability fallback (issue #3914):
            // each generated method must pass the method BrowseName and its
            // namespace URI to CallMethodAsync (after the type-declaration
            // MethodId) so the runtime can resolve the instance MethodId via
            // a HasComponent browse path against non-conformant servers.
            MethodDesign method = CreateMethod(
                "DoIt",
                inputs: [
                    CreateParameter("requestId", BasicDataType.Int32)
                ]);
            ObjectTypeDesign objectType = CreateObjectType("FooType", method);
            m_mockModelDesign.Setup(m => m.GetNodeDesigns()).Returns([objectType]);

            using var stream = new MemoryStream();
            m_mockFileSystem
                .Setup(fs => fs.OpenWrite(It.IsAny<string>()))
                .Returns(stream);

            new ObjectTypeProxyGenerator(CreateContext()).Emit();
            string content = Encoding.UTF8.GetString(stream.ToArray());

            // Happy-path argument: the type-declaration MethodId constant.
            int methodIdIndex = content.IndexOf(
                $"global::{kTestNamespacePrefix}.MethodIds.FooType_DoIt",
                StringComparison.Ordinal);
            // Fallback arguments: namespace URI literal then BrowseName literal.
            int namespaceIndex = content.IndexOf(
                $"\"{kTestNamespaceUri}\"",
                StringComparison.Ordinal);
            int browseNameIndex = content.IndexOf(
                "\"DoIt\"",
                StringComparison.Ordinal);

            Assert.That(methodIdIndex, Is.GreaterThan(-1));
            Assert.That(
                namespaceIndex,
                Is.GreaterThan(methodIdIndex),
                "namespace URI literal must follow the type-declaration MethodId argument");
            Assert.That(
                browseNameIndex,
                Is.GreaterThan(namespaceIndex),
                "BrowseName literal must follow the namespace URI argument");
        }

        [Test]
        public void Emit_VoidMethod_EmitsAsyncWithoutReturnType()
        {
            MethodDesign method = CreateMethod("Reset");
            ObjectTypeDesign objectType = CreateObjectType("FooType", method);
            m_mockModelDesign.Setup(m => m.GetNodeDesigns()).Returns([objectType]);

            using var stream = new MemoryStream();
            m_mockFileSystem
                .Setup(fs => fs.OpenWrite(It.IsAny<string>()))
                .Returns(stream);

            new ObjectTypeProxyGenerator(CreateContext()).Emit();
            string content = Encoding.UTF8.GetString(stream.ToArray());

            Assert.That(
                content,
                Does.Contain("public async global::System.Threading.Tasks.ValueTask ResetAsync("));
            Assert.That(content, Does.Contain("_ = await CallMethodAsync"));
            Assert.That(content, Does.Not.Contain("return _"));
        }

        [Test]
        public void Emit_MultiOutputMethod_EmitsValueTuple()
        {
            MethodDesign method = CreateMethod(
                "Query",
                outputs: [
                    CreateParameter("count", BasicDataType.Int32),
                    CreateParameter("name", BasicDataType.String)
                ]);
            ObjectTypeDesign objectType = CreateObjectType("FooType", method);
            m_mockModelDesign.Setup(m => m.GetNodeDesigns()).Returns([objectType]);

            using var stream = new MemoryStream();
            m_mockFileSystem
                .Setup(fs => fs.OpenWrite(It.IsAny<string>()))
                .Returns(stream);

            new ObjectTypeProxyGenerator(CreateContext()).Emit();
            string content = Encoding.UTF8.GetString(stream.ToArray());

            Assert.That(
                content,
                Does.Contain("ValueTask<(int count, string name)>"));
            Assert.That(content, Does.Contain("return (_count, _name);"));
        }

        [Test]
        public void Emit_CustomNamespaceOption_OverridesDefault()
        {
            MethodDesign method = CreateMethod("DoIt");
            ObjectTypeDesign objectType = CreateObjectType("FooType", method);
            m_mockModelDesign.Setup(m => m.GetNodeDesigns()).Returns([objectType]);

            using var stream = new MemoryStream();
            m_mockFileSystem
                .Setup(fs => fs.OpenWrite(It.IsAny<string>()))
                .Returns(stream);

            GeneratorContext context = CreateContext(new GeneratorOptions
            {
                ObjectTypeProxyNamespace = "My.Custom.Ns"
            });

            new ObjectTypeProxyGenerator(context).Emit();
            string content = Encoding.UTF8.GetString(stream.ToArray());

            Assert.That(content, Does.Contain("namespace My.Custom.Ns"));
        }

        [Test]
        public void Emit_StructureInput_UsesFromStructureForBoxing()
        {
            MethodDesign method = CreateMethod(
                "Submit",
                inputs: [
                    CreateParameter(
                        "payload",
                        BasicDataType.UserDefined,
                        symbolicName: "MyStruct")
                ]);
            ObjectTypeDesign objectType = CreateObjectType("FooType", method);
            m_mockModelDesign.Setup(m => m.GetNodeDesigns()).Returns([objectType]);

            using var stream = new MemoryStream();
            m_mockFileSystem
                .Setup(fs => fs.OpenWrite(It.IsAny<string>()))
                .Returns(stream);

            new ObjectTypeProxyGenerator(CreateContext()).Emit();
            string content = Encoding.UTF8.GetString(stream.ToArray());

            Assert.That(
                content,
                Does.Contain("global::Opc.Ua.Variant.FromStructure(payload)"));
        }

        [Test]
        public void StructureOutputUsesSessionMessageContext()
        {
            MethodDesign method = CreateMethod(
                "Read",
                outputs:
                [
                    CreateParameter(
                        "payload",
                        BasicDataType.UserDefined,
                        symbolicName: "MyStruct")
                ]);
            ObjectTypeDesign objectType = CreateObjectType("FooType", method);
            m_mockModelDesign.Setup(m => m.GetNodeDesigns()).Returns([objectType]);

            using var stream = new MemoryStream();
            m_mockFileSystem
                .Setup(fs => fs.OpenWrite(It.IsAny<string>()))
                .Returns(stream);

            new ObjectTypeProxyGenerator(CreateContext()).Emit();
            string content = Encoding.UTF8.GetString(stream.ToArray());

            Assert.Multiple(() =>
            {
                Assert.That(content, Does.Contain("global::Test.MyStruct _payload;"));
                const string select = "await base.EnsureTypedOutputsSupportedAsync(ct).ConfigureAwait(false);";
                Assert.That(content, Does.Contain(select));
                Assert.That(content.IndexOf(select, StringComparison.Ordinal),
                    Is.LessThan(content.IndexOf("await base.CallMethodForProjectionAsync(", StringComparison.Ordinal)));
                Assert.That(content, Does.Contain("throw new global::Opc.Ua.MethodOutputException("));
                Assert.That(
                    content,
                    Does.Contain("TryGetValue(out _payload, _typedSession.MessageContext)"));

                // A Server may leave an unused output argument unset, which arrives as a Null
                // Variant. Strict decoding of that would surface a refusal as a thrown fault,
                // which clause 6.2 of the Robot Intent draft forbids and which any Server that
                // omits its refusal outputs would trigger. The generated proxy takes the type's
                // default instead.
                Assert.That(content, Does.Contain("_outputArguments[0].IsNull"));
                Assert.That(content, Does.Contain("_payload = default!;"));
            });
        }

        /// <summary>
        /// Both proxy overloads must check structure delivery before dispatch and project on the checked session.
        /// </summary>
        [TestCase(ValueRank.Scalar, "global::Opc.Ua.OptionSet")]
        [TestCase(ValueRank.Array, "global::Opc.Ua.ArrayOf<global::Opc.Ua.OptionSet>")]
        [TestCase(ValueRank.OneOrMoreDimensions, "global::Opc.Ua.MatrixOf<global::Opc.Ua.OptionSet>")]
        public void StructureOptionSetOutputsRequireTypedSessionBeforeCall(ValueRank rank, string typeName)
        {
            string content = EmitOptionSetOutput(BasicDataType.UserDefined, rank);
            int statusStart = content.IndexOf(" ApplyWithStatusAsync(", StringComparison.Ordinal);
            Assert.That(statusStart, Is.Positive);
            foreach (string method in new[] { content[..statusStart], content[statusStart..] })
            {
                Assert.That(method, Does.Contain(typeName + " _options;"));
                Assert.That(method, Does.Match(
                    @"var _typedSession = await base\.EnsureTypedOutputsSupportedAsync\(ct\)" +
                    @"\.ConfigureAwait\(false\);\s*" +
                    @"var _completedCall = await base\.CallMethodForProjectionAsync\(\s*_typedSession,"));
                Assert.That(method, Does.Contain("TryGetValue(out _options, _typedSession.MessageContext)"));
            }
        }

        /// <summary>
        /// Integer-backed flags and outputs projected as raw Variants remain callable in Explicit mode.
        /// </summary>
        [TestCase(BasicDataType.UInt32, ValueRank.Scalar, "uint")]
        [TestCase(BasicDataType.UInt32, ValueRank.Array, "global::Opc.Ua.ArrayOf<uint>")]
        [TestCase(BasicDataType.UInt32, ValueRank.OneOrMoreDimensions, "global::Opc.Ua.MatrixOf<uint>")]
        [TestCase(BasicDataType.UserDefined, ValueRank.Any, "global::Opc.Ua.Variant")]
        public void UntypedOptionSetOutputsAllowExplicitDelivery(BasicDataType backing, ValueRank rank, string typeName)
        {
            string content = EmitOptionSetOutput(backing, rank);
            Assert.That(content, Does.Contain($"ValueTask<{typeName}> ApplyAsync("));
            Assert.That(content, Does.Contain(" ApplyWithStatusAsync("));
            Assert.That(content, Does.Not.Contain("EnsureTypedOutputsSupported"));
            Assert.That(content, Does.Match(@"await base\.CallMethodForProjectionAsync\(\s*Session,"));
        }

        [Test]
        public void Emit_ObjectTypeWithBaseType_EmitsInheritance()
        {
            ObjectTypeDesign baseType = CreateObjectType("FooBaseType");
            ObjectTypeDesign derived = CreateObjectType("FooType", CreateMethod("DoIt"));
            derived.BaseTypeNode = baseType;
            m_mockModelDesign
                .Setup(m => m.GetNodeDesigns())
                .Returns([baseType, derived]);

            using var stream = new MemoryStream();
            m_mockFileSystem
                .Setup(fs => fs.OpenWrite(It.IsAny<string>()))
                .Returns(stream);

            new ObjectTypeProxyGenerator(CreateContext()).Emit();
            string content = Encoding.UTF8.GetString(stream.ToArray());

            Assert.That(content, Does.Contain(
                "public partial class FooTypeClient : global::" + kTestNamespacePrefix + ".FooBaseTypeClient"));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void MethodEmitsNewOnlyWhenItsInputSignatureMatchesAncestor(bool matchingSignature)
        {
            MethodDesign baseDoIt = CreateMethod(
                "DoIt",
                inputs: [CreateParameter("requestId", BasicDataType.Int32)]);
            ObjectTypeDesign baseType = CreateObjectType("FooBaseType", baseDoIt);
            MethodDesign derivedDoIt = CreateMethod(
                "DoIt",
                inputs: [CreateParameter(
                    "requestId",
                    matchingSignature ? BasicDataType.Int32 : BasicDataType.String)]);
            ObjectTypeDesign derived = CreateObjectType("FooType", derivedDoIt);
            derived.BaseTypeNode = baseType;
            m_mockModelDesign
                .Setup(m => m.GetNodeDesigns())
                .Returns([baseType, derived]);

            using var stream = new MemoryStream();
            m_mockFileSystem
                .Setup(fs => fs.OpenWrite(It.IsAny<string>()))
                .Returns(stream);

            new ObjectTypeProxyGenerator(CreateContext()).Emit();
            string content = Encoding.UTF8.GetString(stream.ToArray());

            Assert.That(
                content.Contains("public new async", StringComparison.Ordinal),
                Is.EqualTo(matchingSignature));
        }

        [Test]
        public void EmitMethodWithDeclarationBackedInputUsesDeclarationArguments()
        {
            MethodDesign declaration = CreateMethod(
                "AdjustDeclaration",
                inputs:
                [
                    CreateParameter("setpoint", BasicDataType.Float)
                ]);
            MethodDesign method = CreateMethod("Adjust");
            method.MethodDeclarationNode = declaration;
            ObjectTypeDesign objectType = CreateObjectType("ControllerType", method);
            m_mockModelDesign.Setup(m => m.GetNodeDesigns()).Returns([objectType]);

            using var stream = new MemoryStream();
            m_mockFileSystem
                .Setup(fs => fs.OpenWrite(It.IsAny<string>()))
                .Returns(stream);

            new ObjectTypeProxyGenerator(CreateContext()).Emit();
            string content = Encoding.UTF8.GetString(stream.ToArray());

            Assert.Multiple(() =>
            {
                Assert.That(content, Does.Contain(
                    "public async global::System.Threading.Tasks.ValueTask AdjustAsync("));
                Assert.That(content, Does.Contain("float setpoint"));
                Assert.That(content, Does.Contain("global::Opc.Ua.Variant.From(setpoint)"));
            });
        }

        [Test]
        public void Emit_RootObjectType_DerivesFromObjectTypeClient()
        {
            // An ObjectType with no parent (BaseTypeNode == null) inherits
            // from the hand-authored `Opc.Ua.ObjectTypeClient` base.
            ObjectTypeDesign rootType = CreateObjectType("RootType", CreateMethod("Ping"));
            m_mockModelDesign.Setup(m => m.GetNodeDesigns()).Returns([rootType]);

            using var stream = new MemoryStream();
            m_mockFileSystem
                .Setup(fs => fs.OpenWrite(It.IsAny<string>()))
                .Returns(stream);

            new ObjectTypeProxyGenerator(CreateContext()).Emit();
            string content = Encoding.UTF8.GetString(stream.ToArray());

            Assert.That(content, Does.Contain(
                "public partial class RootTypeClient : global::Opc.Ua.ObjectTypeClient"));
        }

        /// <summary>
        /// Regression: the child accessor asked the server for the child's
        /// SymbolicName instead of its BrowseName, so any child whose two names
        /// differ (e.g. BrowseName "Axis 1", SymbolicName "Axis1") never resolved.
        /// </summary>
        [Test]
        public void EmitObjectChildWithDistinctBrowseNameResolvesByBrowseName()
        {
            ObjectTypeDesign childType = CreateObjectType("AxisType");
            ObjectTypeDesign parent = CreateObjectType("RobotType");
            parent.Children = new ListOfChildren
            {
                Items = [CreateObjectChild("Axis1", "Axis 1", childType)]
            };
            m_mockModelDesign.Setup(m => m.GetNodeDesigns()).Returns([childType, parent]);

            string content = EmitToString();

            Assert.Multiple(() =>
            {
                Assert.That(content, Does.Contain("GetAxis1Async("));
                Assert.That(content, Does.Contain($"\"{kTestNamespaceUri}\", \"Axis 1\", ct"));
                Assert.That(content, Does.Not.Contain("\"Axis1\""));
            });
        }

        /// <summary>
        /// Regression: a placeholder child (<c>&lt;MotorIdentifier&gt;</c>, SymbolicName
        /// <c>MotorIdentifier_Placeholder</c>) got a single-child accessor that asked for
        /// a child named "MotorIdentifier_Placeholder" and therefore always returned null.
        /// Instances expose placeholder children under their own names, so no accessor
        /// is emitted.
        /// </summary>
        [TestCase(ModellingRule.OptionalPlaceholder)]
        [TestCase(ModellingRule.MandatoryPlaceholder)]
        public void EmitPlaceholderObjectChildEmitsNoAccessor(ModellingRule rule)
        {
            ObjectTypeDesign childType = CreateObjectType("MotorType");
            ObjectTypeDesign parent = CreateObjectType("PowerTrainType");
            ObjectDesign placeholder = CreateObjectChild(
                "MotorIdentifier_Placeholder", "<MotorIdentifier>", childType);
            placeholder.ModellingRule = rule;
            parent.Children = new ListOfChildren
            {
                Items = [placeholder, CreateObjectChild("Brake", null!, childType)]
            };
            m_mockModelDesign.Setup(m => m.GetNodeDesigns()).Returns([childType, parent]);

            string content = EmitToString();

            Assert.Multiple(() =>
            {
                Assert.That(content, Does.Not.Contain("MotorIdentifier"));
                Assert.That(content, Does.Contain("GetBrakeAsync("), "ordinary children keep their accessor");
            });
        }

        /// <summary>
        /// The Bad_MethodInvalid fallback resolves the instance method by browse
        /// name, so it must be given the BrowseName, not the SymbolicName.
        /// </summary>
        [Test]
        public void EmitMethodWithDistinctBrowseNamePassesBrowseNameToFallback()
        {
            MethodDesign method = CreateMethod("StartMotion");
            method.BrowseName = "Start Motion";
            ObjectTypeDesign objectType = CreateObjectType("FooType", method);
            m_mockModelDesign.Setup(m => m.GetNodeDesigns()).Returns([objectType]);

            string content = EmitToString();

            Assert.Multiple(() =>
            {
                Assert.That(content, Does.Contain("StartMotionAsync("));
                Assert.That(content, Does.Contain("\"Start Motion\","));
            });
        }

        /// <summary>
        /// Regression: no proxy is emitted for an excluded ObjectType, but a child
        /// accessor returning it was, which does not compile (CS0246).
        /// </summary>
        [Test]
        public void EmitObjectChildOfExcludedTypeEmitsNoAccessor()
        {
            ObjectTypeDesign draftType = CreateObjectType("DiagnosticsType");
            ObjectTypeDesign motorType = CreateObjectType("MotorType");
            ObjectTypeDesign machineType = CreateObjectType("MachineType");
            machineType.Children = new ListOfChildren
            {
                Items =
                [
                    CreateObjectChild("Diagnostics", null!, draftType),
                    CreateObjectChild("Motor", null!, motorType)
                ]
            };
            m_mockModelDesign
                .Setup(m => m.GetNodeDesigns())
                .Returns([draftType, motorType, machineType]);
            m_mockModelDesign.Setup(m => m.IsExcluded(draftType)).Returns(true);

            string content = EmitToString();

            Assert.Multiple(() =>
            {
                Assert.That(content, Does.Not.Contain("DiagnosticsTypeClient"));
                Assert.That(content, Does.Not.Contain("GetDiagnosticsAsync"));
                Assert.That(content, Does.Contain("GetMotorAsync("));
            });
        }

        /// <summary>
        /// Regression: a proxy derived from the (never emitted) proxy of an
        /// excluded supertype. It now derives from the nearest emitted ancestor.
        /// </summary>
        [Test]
        public void EmitExcludedSupertypeDerivesFromNearestEmittedAncestor()
        {
            ObjectTypeDesign rootType = CreateObjectType("MachineBaseType", CreateMethod("Ping"));
            ObjectTypeDesign draftType = CreateObjectType("DraftMachineType", CreateMethod("Ping"));
            draftType.BaseTypeNode = rootType;
            ObjectTypeDesign machineType = CreateObjectType("MachineType");
            machineType.BaseTypeNode = draftType;
            m_mockModelDesign
                .Setup(m => m.GetNodeDesigns())
                .Returns([rootType, draftType, machineType]);
            m_mockModelDesign.Setup(m => m.IsExcluded(draftType)).Returns(true);

            string content = EmitToString();

            Assert.Multiple(() =>
            {
                Assert.That(content, Does.Not.Contain("DraftMachineTypeClient"));
                Assert.That(content, Does.Contain(
                    "public partial class MachineTypeClient : global::" +
                    kTestNamespacePrefix +
                    ".MachineBaseTypeClient"));
            });
        }

        /// <summary>
        /// Regression: this model's exclusions were applied to a supertype and a child
        /// type from a referenced model. The referenced assembly emitted their proxies
        /// under its own exclusions (its payload lists them), so the proxy must keep
        /// deriving from, and returning, the referenced proxies.
        /// </summary>
        [Test]
        public void EmitForeignTypeEmittedByReferenceIgnoresLocalExclusions()
        {
            ObjectTypeDesign foreignRoot = CreateObjectType("DeviceBaseType", kForeignNamespaceUri);
            ObjectTypeDesign foreignType = CreateObjectType("DeprecatedDeviceType", kForeignNamespaceUri);
            foreignType.BaseTypeNode = foreignRoot;
            ObjectTypeDesign machineType = CreateObjectType("MachineType");
            machineType.BaseTypeNode = foreignType;
            machineType.Children = new ListOfChildren
            {
                Items = [CreateObjectChild("Legacy", null!, foreignType)]
            };
            m_mockModelDesign.Setup(m => m.GetNodeDesigns()).Returns([machineType]);
            m_mockModelDesign.Setup(m => m.IsExcluded(foreignType)).Returns(true);

            string content = EmitToString(ReferenceForeignModel("DeviceBaseType", "DeprecatedDeviceType"));

            Assert.Multiple(() =>
            {
                Assert.That(content, Does.Contain(
                    "public partial class MachineTypeClient : global::" +
                    kForeignNamespacePrefix +
                    ".DeprecatedDeviceTypeClient"));
                Assert.That(content, Does.Contain("GetLegacyAsync("));
            });
        }

        /// <summary>
        /// Regression (inverse case): a referenced model that excluded a type emitted
        /// no proxy for it although this model does not exclude it. The payload of
        /// the reference omits the type, so the proxy derives from the nearest ancestor
        /// the reference did emit and no accessor returns the missing proxy.
        /// </summary>
        [Test]
        public void EmitForeignTypeExcludedByReferenceSkipsItsProxy()
        {
            ObjectTypeDesign foreignRoot = CreateObjectType("DeviceBaseType", kForeignNamespaceUri);
            ObjectTypeDesign foreignType = CreateObjectType("DraftDeviceType", kForeignNamespaceUri);
            foreignType.BaseTypeNode = foreignRoot;
            ObjectTypeDesign machineType = CreateObjectType("MachineType");
            machineType.BaseTypeNode = foreignType;
            machineType.Children = new ListOfChildren
            {
                Items = [CreateObjectChild("Draft", null!, foreignType)]
            };
            m_mockModelDesign.Setup(m => m.GetNodeDesigns()).Returns([machineType]);

            string content = EmitToString(ReferenceForeignModel("DeviceBaseType"));

            Assert.Multiple(() =>
            {
                Assert.That(content, Does.Contain(
                    "public partial class MachineTypeClient : global::" +
                    kForeignNamespacePrefix +
                    ".DeviceBaseTypeClient"));
                Assert.That(content, Does.Not.Contain("DraftDeviceTypeClient"));
                Assert.That(content, Does.Not.Contain("GetDraftAsync("));
            });
        }

        private Dictionary<string, ModelDependencyReference> ReferenceForeignModel(
            params string[] emittedObjectTypes)
        {
            m_mockModelDesign.Setup(m => m.Namespaces).Returns(
            [
                m_targetNamespace,
                new Namespace
                {
                    Value = kForeignNamespaceUri,
                    Prefix = kForeignNamespacePrefix,
                    Name = "Foreign"
                }
            ]);
            var payload = new Dependency.ModelDependencyV1 { ModelUri = kForeignNamespaceUri };
            foreach (string name in emittedObjectTypes)
            {
                payload.Nodes.Add(new Dependency.DependencyNode
                {
                    SymbolicName = name,
                    SymbolicNamespace = kForeignNamespaceUri,
                    ClassName = name,
                    Kind = Dependency.DependencyNodeKind.ObjectType
                });
            }
            return new Dictionary<string, ModelDependencyReference>
            {
                [kForeignNamespaceUri] = new ModelDependencyReference(
                    "Foreign.Assembly",
                    kForeignNamespaceUri,
                    kForeignNamespacePrefix,
                    "1.0.0",
                    "2024-01-01",
                    "Foreign",
                    payload.ToBase64Payload())
            };
        }

        /// <summary>
        /// Optional value-type method arguments stay non-nullable (only string and
        /// structure references get a nullable annotation), so the emitted
        /// <c>Variant.From(x)</c> / <c>TryGetValue(out x)</c> calls bind to the
        /// existing overloads. Guards against introducing <c>int?</c> etc., for which
        /// Variant has no overloads.
        /// </summary>
        [Test]
        public void EmitOptionalValueTypeArgumentsAreNotNullable()
        {
            MethodDesign method = CreateMethod(
                "Configure",
                inputs:
                [
                    CreateParameter("count", BasicDataType.Int32, isOptional: true),
                    CreateParameter("when", BasicDataType.DateTime, isOptional: true)
                ],
                outputs:
                [
                    CreateParameter("result", BasicDataType.Double, isOptional: true)
                ]);
            ObjectTypeDesign objectType = CreateObjectType("FooType", method);
            m_mockModelDesign.Setup(m => m.GetNodeDesigns()).Returns([objectType]);

            string content = EmitToString();

            Assert.Multiple(() =>
            {
                Assert.That(content, Does.Contain("int count,"));
                Assert.That(content, Does.Contain("global::Opc.Ua.DateTimeUtc when,"));
                Assert.That(content, Does.Contain("ValueTask<double> ConfigureAsync("));
                Assert.That(content, Does.Not.Contain("? count"));
                Assert.That(content, Does.Contain("global::Opc.Ua.Variant.From(count)"));
            });
        }

        [TestCase(BasicDataType.BaseDataType, ValueRank.Scalar)]
        [TestCase(BasicDataType.Number, ValueRank.Scalar)]
        [TestCase(BasicDataType.Integer, ValueRank.Scalar)]
        [TestCase(BasicDataType.UInteger, ValueRank.Scalar)]
        [TestCase(BasicDataType.BaseDataType, ValueRank.Any)]
        [TestCase(BasicDataType.BaseDataType, ValueRank.ScalarOrArray)]
        [TestCase(BasicDataType.BaseDataType, ValueRank.ScalarOrOneDimension)]
        [TestCase(BasicDataType.Double, ValueRank.Any)]
        [TestCase(BasicDataType.Double, ValueRank.ScalarOrArray)]
        [TestCase(BasicDataType.Double, ValueRank.ScalarOrOneDimension)]
        [TestCase(BasicDataType.UserDefined, ValueRank.Any)]
        [TestCase(BasicDataType.UserDefined, ValueRank.ScalarOrArray)]
        [TestCase(BasicDataType.UserDefined, ValueRank.ScalarOrOneDimension)]
        public void VariantBackedMethodArgumentsKeepTheirOriginalWrapper(
            BasicDataType dataType,
            ValueRank rank)
        {
            MethodDesign method = CreateMethod(
                "Report",
                inputs: [CreateParameter("request", dataType, valueRank: rank)],
                outputs: [CreateParameter("result", dataType, valueRank: rank)]);
            ObjectTypeDesign objectType = CreateObjectType("RecordsType", method);
            m_mockModelDesign.Setup(model => model.GetNodeDesigns()).Returns([objectType]);

            string content = EmitToString();

            Assert.That(content, Does.Contain("ValueTask<global::Opc.Ua.Variant> ReportAsync("));
            Assert.That(content, Does.Contain("global::Opc.Ua.Variant request,"));
            Assert.That(content, Does.Contain("global::Opc.Ua.Variant _result = _outputArguments[0];"));
            Assert.That(content, Does.Not.Contain("TryGetValue(out _result"));
            Assert.That(content, Does.Not.Contain("Variant.From(request)"));
            Assert.That(content, Does.Not.Contain("Variant.FromStructure(request)"));
        }

        private string EmitOptionSetOutput(BasicDataType backing, ValueRank rank)
        {
            var ua = new Namespace { Value = Types.Namespaces.OpcUa, Prefix = "Opc.Ua" };
            m_mockModelDesign.Setup(m => m.Namespaces).Returns([m_targetNamespace, ua]);
            var name = new XmlQualifiedName(
                backing == BasicDataType.UserDefined ? "OptionSet" : backing.ToString(), ua.Value);
            Parameter output = CreateParameter("options", BasicDataType.Enumeration, "Flags", rank);
            output.DataTypeNode!.IsOptionSet = true;
            output.DataTypeNode.BaseTypeNode = new DataTypeDesign
            {
                SymbolicId = name,
                SymbolicName = name,
                BasicDataType = backing
            };
            ObjectTypeDesign type = CreateObjectType("FooType", CreateMethod("Apply", outputs: [output]));
            m_mockModelDesign.Setup(m => m.GetNodeDesigns()).Returns([type]);
            return EmitToString(options: new GeneratorOptions { ObjectTypeProxyMethodsWithStatus = true });
        }

        private string EmitToString(
            IReadOnlyDictionary<string, ModelDependencyReference>? referencedModels = null,
            GeneratorOptions? options = null)
        {
            using var stream = new MemoryStream();
            m_mockFileSystem
                .Setup(fs => fs.OpenWrite(It.IsAny<string>()))
                .Returns(stream);
            GeneratorContext context = CreateContext(options);
            if (referencedModels != null)
            {
                context = new GeneratorContext
                {
                    FileSystem = context.FileSystem,
                    OutputFolder = context.OutputFolder,
                    ModelDesign = context.ModelDesign,
                    Telemetry = context.Telemetry,
                    Options = context.Options,
                    ReferencedModels = referencedModels
                };
            }
            new ObjectTypeProxyGenerator(context).Emit();
            return Encoding.UTF8.GetString(stream.ToArray());
        }

        private static ObjectDesign CreateObjectChild(
            string symbolicName,
            string browseName,
            ObjectTypeDesign typeDefinition)
        {
            return new ObjectDesign
            {
                SymbolicName = new XmlQualifiedName(symbolicName, kTestNamespaceUri),
                SymbolicId = new XmlQualifiedName(symbolicName, kTestNamespaceUri),
                BrowseName = browseName,
                TypeDefinition = typeDefinition.SymbolicName,
                TypeDefinitionNode = typeDefinition,
                ModellingRule = ModellingRule.Mandatory
            };
        }

        private GeneratorContext CreateContext(GeneratorOptions? options = null)
        {
            m_context = new GeneratorContext
            {
                FileSystem = m_mockFileSystem.Object,
                OutputFolder = "C:\\output",
                ModelDesign = m_mockModelDesign.Object,
                Telemetry = m_mockTelemetry.Object,
                Options = options ?? new GeneratorOptions()
            };
            return m_context;
        }

        private static ObjectTypeDesign CreateObjectType(string name, string namespaceUri)
        {
            var qname = new XmlQualifiedName(name, namespaceUri);
            return new ObjectTypeDesign
            {
                SymbolicName = qname,
                SymbolicId = qname
            };
        }

        private static ObjectTypeDesign CreateObjectType(
            string name,
            params MethodDesign[] methods)
        {
            var qname = new XmlQualifiedName(name, kTestNamespaceUri);
            var type = new ObjectTypeDesign
            {
                SymbolicName = qname,
                SymbolicId = qname
            };
            if (methods != null && methods.Length > 0)
            {
                foreach (MethodDesign method in methods)
                {
                    method.SymbolicId = new XmlQualifiedName(
                        $"{name}_{method.SymbolicName.Name}",
                        kTestNamespaceUri);
                }
                type.Children = new ListOfChildren
                {
                    Items = [.. methods]
                };
            }
            return type;
        }

        private static MethodDesign CreateMethod(
            string name,
            Parameter[]? inputs = null,
            Parameter[]? outputs = null)
        {
            var qname = new XmlQualifiedName(name, kTestNamespaceUri);
            return new MethodDesign
            {
                SymbolicName = qname,
                SymbolicId = qname,
                InputArguments = inputs ?? [],
                OutputArguments = outputs ?? []
            };
        }

        private static Parameter CreateParameter(
            string name,
            BasicDataType basicDataType,
            string? symbolicName = null,
            ValueRank valueRank = ValueRank.Scalar,
            bool isOptional = false)
        {
            string typeName = symbolicName ?? basicDataType.ToString();
            var dataType = new DataTypeDesign
            {
                SymbolicName = new XmlQualifiedName(typeName, kTestNamespaceUri),
                SymbolicId = new XmlQualifiedName(typeName, kTestNamespaceUri),
                BasicDataType = basicDataType
            };
            return new Parameter
            {
                Name = name,
                DataTypeNode = dataType,
                ValueRank = valueRank,
                IsOptional = isOptional
            };
        }
    }
}
