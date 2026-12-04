// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using NUnit.Framework;
using Opc.Ua.Export;
using Opc.Ua.Wot;

namespace Opc.Ua.Types.Tests.Wot
{
    /// <summary>
    /// Exercises the Method argument mapping of WoT Binding Section 9.1: a UA
    /// Method's <c>InputArguments</c> and <c>OutputArguments</c> are the WoT
    /// action's <c>input</c> and <c>output</c> DataSchemas, in both directions.
    /// </summary>
    /// <remarks>
    /// Arguments are positional in OPC 10000-4 and JSON object members are
    /// unordered, so every test here is as much about the order surviving as
    /// about the values doing so.
    /// </remarks>
    [TestFixture]
    [Category("WoT")]
    [Parallelizable]
    public sealed class WotMethodArgumentTests
    {
        /// <summary>
        /// Verifies that method arguments become the actions ordered input and output schemas.
        /// </summary>
        [Test]
        public void MethodArgumentsBecomeTheActionsOrderedInputAndOutputSchemas()
        {
            using WotDocument document = WotNodeSetConverter.FromNodeSet(CreateMethodNodeSet());

            JsonElement action = document.Actions["Reset"];
            JsonElement input = action.GetProperty("input");

            Assert.That(input.GetProperty("type").GetString(), Is.EqualTo("object"));
            Assert.That(input.GetProperty("uav:argumentLayout").GetString(), Is.EqualTo("named"));
            Assert.That(
                Order(input),
                Is.EqualTo(s_resetInputOrder),
                "The declaration order of the arguments is what a Call is positional over.");

            JsonElement reason = input.GetProperty("properties").GetProperty("Reason");
            Assert.That(reason.GetProperty("type").GetString(), Is.EqualTo("string"));
            Assert.That(reason.GetProperty("uav:mapToType").GetString(), Is.EqualTo("i=12"));
            Assert.That(reason.GetProperty("uav:valueRank").GetInt32(), Is.EqualTo(-1));
            Assert.That(
                reason.GetProperty("description").GetString(),
                Is.EqualTo("Why the machine was reset."));

            JsonElement level = input.GetProperty("properties").GetProperty("Level");
            Assert.That(level.GetProperty("uav:mapToType").GetString(), Is.EqualTo("i=7"));
            Assert.That(level.GetProperty("uav:valueRank").GetInt32(), Is.EqualTo(1));
            Assert.That(
                level.GetProperty("uav:arrayDimensions").EnumerateArray()
                    .Select(d => d.GetUInt32()),
                Is.EqualTo(s_levelDimensions));

            JsonElement output = action.GetProperty("output");
            Assert.That(output.GetProperty("uav:argumentLayout").GetString(), Is.EqualTo("named"));
            Assert.That(Order(output), Is.EqualTo(s_resetOutputOrder));
            Assert.That(
                output.GetProperty("properties").GetProperty("Accepted")
                    .GetProperty("type").GetString(),
                Is.EqualTo("boolean"));
        }

        /// <summary>
        /// Once the action schemas represent the argument Variables, emitting
        /// them again as properties of the Thing would state the same two Nodes
        /// twice, in two different languages.
        /// </summary>
        [Test]
        public void RepresentedArgumentVariablesAreNotAlsoSiblingProperties()
        {
            using WotDocument document = WotNodeSetConverter.FromNodeSet(CreateMethodNodeSet());

            Assert.That(document.Properties.Keys, Does.Not.Contain("InputArguments"));
            Assert.That(document.Properties.Keys, Does.Not.Contain("OutputArguments"));
            Assert.That(document.Properties.Keys, Does.Contain("Speed"));
        }

        [TestCase(System.Xml.XmlNodeType.Whitespace)]
        [TestCase(System.Xml.XmlNodeType.Comment)]
        [TestCase(System.Xml.XmlNodeType.ProcessingInstruction)]
        public void ArgumentListFormattingDoesNotHideTheMethodSignature(System.Xml.XmlNodeType formatting)
        {
            UANodeSet source = CreateMethodNodeSet();
            UAVariable arguments = source.Items!.OfType<UAVariable>()
                .Single(variable => variable.BrowseName == "InputArguments");
            System.Xml.XmlDocument xml = arguments.Value!.OwnerDocument;
            System.Xml.XmlNode node = formatting switch
            {
                System.Xml.XmlNodeType.Whitespace => xml.CreateWhitespace("\n  "),
                System.Xml.XmlNodeType.Comment => xml.CreateComment("Argument documentation"),
                _ => xml.CreateProcessingInstruction("producer", "example")
            };
            arguments.Value.InsertBefore(node, arguments.Value.FirstChild);

            using WotDocument document = WotNodeSetConverter.FromNodeSet(source);

            Assert.That(document.Actions["Reset"].TryGetProperty("input", out JsonElement input), Is.True);
            Assert.That(Order(input), Is.EqualTo(s_resetInputOrder));
            Assert.That(document.Properties.Keys, Does.Not.Contain("InputArguments"));
        }

        /// <summary>
        /// A value this direction cannot read is not re-stated as an argument
        /// list it is not: the Variable stays a property naming its Method, so
        /// the Node is still carried.
        /// </summary>
        [Test]
        public void AnUndecodableArgumentListStaysAProperty()
        {
            UANodeSet source = CreateMethodNodeSet();
            UAVariable arguments = source.Items!.OfType<UAVariable>()
                .Single(v => v.BrowseName == "InputArguments");
            arguments.Value = WotTestData.ParseValue(
                "<uax:ListOfExtensionObject xmlns:uax=\"" +
                UaXsd +
                "\">" +
                "<uax:ExtensionObject><uax:TypeId><uax:Identifier>i=999</uax:Identifier>" +
                "</uax:TypeId><uax:Body /></uax:ExtensionObject>" +
                "</uax:ListOfExtensionObject>");

            using WotDocument document = WotNodeSetConverter.FromNodeSet(source);

            Assert.That(document.Actions["Reset"].TryGetProperty("input", out _), Is.False);
            Assert.That(document.Properties.Keys, Does.Contain("InputArguments"));
        }

        [Test]
        public void ArgumentsSurviveTheRoundTripBackToTheNodeSet()
        {
            UANodeSet source = CreateMethodNodeSet();

            using WotDocument document = WotNodeSetConverter.FromNodeSet(source);
            WotConversionResult<UANodeSet> result =
                WotNodeSetConverter.ToNodeSetResult(WithoutNativeProjection(document));

            Assert.That(
                result.Diagnostics.Where(d => d.Severity == WotDiagnosticSeverity.Error),
                Is.Empty);

            List<DecodedArgument> input =
                ArgumentsOf(result.Value!, "InputArguments");
            Assert.That(input.Select(a => a.Name), Is.EqualTo(s_resetInputOrder));
            Assert.That(input[0].DataType, Is.EqualTo("i=12"));
            Assert.That(input[0].ValueRank, Is.EqualTo("-1"));
            Assert.That(input[0].Description, Is.EqualTo("Why the machine was reset."));
            Assert.That(input[1].DataType, Is.EqualTo("i=7"));
            Assert.That(input[1].ValueRank, Is.EqualTo("1"));
            Assert.That(input[1].ArrayDimensions, Is.EqualTo(s_levelDimensionText));

            List<DecodedArgument> output =
                ArgumentsOf(result.Value!, "OutputArguments");
            Assert.That(output.Select(a => a.Name), Is.EqualTo(s_resetOutputOrder));
            Assert.That(output[0].DataType, Is.EqualTo("i=1"));

            UAVariable arguments = result.Value!.Items!.OfType<UAVariable>()
                .Single(v => v.BrowseName == "InputArguments");
            Assert.That(arguments.DataType, Is.EqualTo("i=296"));
            Assert.That(arguments.ValueRank, Is.EqualTo(1));
            Assert.That(arguments.ArrayDimensions, Is.EqualTo("2"));

            UAMethod method = result.Value.Items!.OfType<UAMethod>().Single();
            Assert.That(
                method.References!.Count(r =>
                    string.Equals(r.ReferenceType, "HasProperty", StringComparison.Ordinal) &&
                    r.IsForward),
                Is.EqualTo(2),
                "The Method holds both argument Properties.");
            Assert.That(arguments.ParentNodeId, Is.EqualTo(method.NodeId));
        }

        [Test]
        public void ARoundTrippedMethodStaysImportable()
        {
            using WotDocument document = WotNodeSetConverter.FromNodeSet(CreateMethodNodeSet());
            UANodeSet restored =
                WotNodeSetConverter.ToNodeSet(WithoutNativeProjection(document));

            WotNodeSetImportTests.AssertImportable(restored, "method arguments");
        }

        /// <summary>
        /// The readable schemas state what the arguments are, not which Nodes
        /// hold them, so the exact identity and attributes of the argument
        /// Variables travel in the preservation projection - which is what
        /// keeps the mapping lossless rather than merely readable.
        /// </summary>
        [Test]
        public void TheArgumentVariablesKeepTheirIdentityThroughPreservation()
        {
            using WotDocument document = WotNodeSetConverter.FromNodeSet(CreateMethodNodeSet());
            Assert.That(
                document.TryGetNativeProjection(out _),
                Is.True,
                "The readable mapping does not reproduce the argument Nodes exactly.");

            UANodeSet restored = WotNodeSetConverter.ToNodeSet(document);

            UAVariable input = restored.Items!.OfType<UAVariable>()
                .Single(v => string.Equals(
                    v.BrowseName, "InputArguments", StringComparison.Ordinal));
            Assert.That(input.NodeId, Is.EqualTo("ns=1;i=6002"));
            Assert.That(
                restored.Items!.OfType<UAVariable>().Single(v => string.Equals(
                    v.BrowseName, "OutputArguments", StringComparison.Ordinal)).NodeId,
                Is.EqualTo("ns=1;i=6003"));
        }

        /// <summary>
        /// The half of the mapping that never existed: a document authoring
        /// arguments used to produce a Method with no argument Property at all
        /// and no diagnostic saying so.
        /// </summary>
        [Test]
        public void AnAuthoredInputSchemaBecomesTheInputArgumentsProperty()
        {
            WotConversionResult<UANodeSet> result = Convert(
                "\"actions\":{\"reset\":{\"@type\":\"uav:method\"," +
                "\"uav:browseName\":\"pump:Reset\"," +
                "\"input\":{\"type\":\"object\"," +
                "\"uav:fieldOrder\":[\"Reason\",\"Level\"]," +
                "\"properties\":{" +
                "\"Reason\":{\"type\":\"string\",\"description\":\"Why.\"}," +
                "\"Level\":{\"type\":\"integer\",\"uav:mapToType\":\"i=7\"," +
                "\"uav:valueRank\":1,\"uav:arrayDimensions\":[4]}}}," +
                "\"output\":{\"type\":\"object\",\"uav:fieldOrder\":[\"Accepted\"]," +
                "\"properties\":{\"Accepted\":{\"type\":\"boolean\"}}}}}");

            Assert.That(
                result.Diagnostics.Where(d => d.Severity == WotDiagnosticSeverity.Error),
                Is.Empty);

            List<DecodedArgument> input =
                ArgumentsOf(result.Value!, "InputArguments");
            Assert.That(input.Select(a => a.Name), Is.EqualTo(s_resetInputOrder));
            Assert.That(input[0].DataType, Is.EqualTo("i=12"));
            Assert.That(input[0].Description, Is.EqualTo("Why."));
            Assert.That(input[1].DataType, Is.EqualTo("i=7"));
            Assert.That(input[1].ValueRank, Is.EqualTo("1"));
            Assert.That(input[1].ArrayDimensions, Is.EqualTo(s_levelDimensionText));

            Assert.That(
                ArgumentsOf(result.Value!, "OutputArguments").Select(a => a.Name),
                Is.EqualTo(s_resetOutputOrder));
        }

        /// <summary>
        /// An argument whose DataType is a type the document defines resolves
        /// through the same identity machinery a property affordance uses,
        /// rather than being guessed from the json type.
        /// </summary>
        [Test]
        public void AnArgumentNamingACustomDataTypeResolvesThatIdentity()
        {
            WotConversionResult<UANodeSet> result = Convert(
                "\"actions\":{\"configure\":{\"@type\":\"uav:method\"," +
                "\"input\":{\"type\":\"object\",\"uav:fieldOrder\":[\"Mode\"]," +
                "\"properties\":{\"Mode\":{\"type\":\"integer\"," +
                "\"uav:mapToType\":\"nsu=urn:test:pump;i=3002\"}}}}}");

            Assert.That(
                result.Diagnostics.Where(d => d.Severity == WotDiagnosticSeverity.Error),
                Is.Empty);

            DecodedArgument mode = ArgumentsOf(result.Value!, "InputArguments").Single();
            var resolved = NodeId.Parse(mode.DataType!);
            Assert.That(resolved.IdentifierAsString, Is.EqualTo("3002"));
            Assert.That(
                result.Value!.NamespaceUris![resolved.NamespaceIndex - 1],
                Is.EqualTo("urn:test:pump"));
        }

        /// <summary>
        /// A schema that names one DataType is one value and therefore one
        /// argument, whatever members that type has - the shape a Union-typed
        /// input takes in Section 6.11.4.
        /// </summary>
        [Test]
        public void ASchemaNamingOneDataTypeIsOneArgument()
        {
            WotConversionResult<UANodeSet> result = Convert(
                "\"actions\":{\"setCommand\":{\"@type\":\"uav:method\"," +
                "\"input\":{\"type\":\"object\",\"uav:mapToType\":\"i=22\"," +
                "\"uav:fieldOrder\":[\"Setpoint\",\"Stop\"]," +
                "\"properties\":{\"Setpoint\":{\"type\":\"number\"}," +
                "\"Stop\":{\"type\":\"boolean\"}}}}}");

            List<DecodedArgument> input =
                ArgumentsOf(result.Value!, "InputArguments");
            Assert.That(input, Has.Count.EqualTo(1));
            Assert.That(input[0].DataType, Is.EqualTo("i=22"));
        }

        /// <summary>
        /// Verifies that explicit single object layout does not flatten its fields.
        /// </summary>
        /// <param name="browseName">The browse name used by this test case.</param>
        [TestCase("input", "InputArguments")]
        [TestCase("output", "OutputArguments")]
        public void ExplicitSingleObjectLayoutDoesNotFlattenItsFields(string member, string browseName)
        {
            WotConversionResult<UANodeSet> result = Convert(
                "\"actions\":{\"run\":{\"@type\":\"uav:method\"," +
                "\"" +
                member +
                "\":{\"type\":\"object\",\"uav:argumentLayout\":\"single\"," +
                "\"uav:fieldOrder\":[\"Reason\",\"Level\"],\"properties\":{" +
                "\"Reason\":{\"type\":\"string\"},\"Level\":{\"type\":\"integer\"}}}}}");

            Assert.That(result.Diagnostics.Where(d => d.Severity == WotDiagnosticSeverity.Error), Is.Empty);
            List<DecodedArgument> arguments = ArgumentsOf(result.Value!, browseName);
            Assert.That(arguments, Has.Count.EqualTo(1));
            Assert.That(arguments[0].DataType, Is.EqualTo("i=22"));
            Assert.That(arguments[0].ValueRank, Is.EqualTo("-1"));
        }

        /// <summary>
        /// Verifies that explicit named layout uses its complete order.
        /// </summary>
        /// <param name="browseName">The browse name used by this test case.</param>
        [TestCase("input", "InputArguments")]
        [TestCase("output", "OutputArguments")]
        public void ExplicitNamedLayoutUsesItsCompleteOrder(string member, string browseName)
        {
            WotConversionResult<UANodeSet> result = Convert(
                "\"actions\":{\"run\":{\"@type\":\"uav:method\"," +
                "\"" +
                member +
                "\":{\"type\":\"object\",\"uav:argumentLayout\":\"named\"," +
                "\"uav:fieldOrder\":[\"Level\",\"Reason\"],\"properties\":{" +
                "\"Reason\":{\"type\":\"string\"},\"Level\":{\"type\":\"integer\",\"uav:mapToType\":\"i=7\"}}}}}");

            Assert.That(result.Diagnostics.Where(d => d.Severity == WotDiagnosticSeverity.Error), Is.Empty);
            List<DecodedArgument> arguments = ArgumentsOf(result.Value!, browseName);
            Assert.That(arguments.Select(argument => argument.Name), Is.EqualTo(s_explicitInputOrder));
            Assert.That(arguments.Select(argument => argument.DataType), Is.EqualTo(s_explicitInputTypes));
        }

        /// <summary>
        /// Verifies that public layout names match the effective native argument names.
        /// </summary>
        [TestCase("input", "", "Input")]
        [TestCase("output", "", "Output")]
        [TestCase("input", "\"title\":\"NamedValue\",", "NamedValue")]
        [TestCase("output", "\"uav:browseName\":\"pump:Explicit\",", "Explicit")]
        public void PublicLayoutNamesMatchTheEffectiveNativeArgumentNames(
            string member, string naming, string expected)
        {
            string action = "{\"" + member + "\":{" + naming + "\"type\":\"integer\",\"uav:dataTypeId\":\"i=6\"}}";
            WotMethodArgumentLayout layout;
            using (var document = JsonDocument.Parse(action))
            {
                WotConversionResult<WotMethodArgumentLayout> mapped =
                    WotNodeSetConverter.GetMethodArgumentLayout(document.RootElement, member);
                Assert.That(mapped.Success, Is.True);
                layout = mapped.Value!;
            }
            WotConversionResult<UANodeSet> converted = Convert("\"actions\":{\"run\":" + action + "}");

            Assert.That(converted.Success, Is.True);
            List<DecodedArgument> arguments = ArgumentsOf(
                converted.Value!, member == "input" ? "InputArguments" : "OutputArguments");
            Assert.That(arguments, Has.Count.EqualTo(1));
            Assert.That(arguments[0].Name, Is.EqualTo(expected));
            Assert.That(layout.GetArgumentName(0), Is.EqualTo(expected));
        }

        /// <summary>
        /// Verifies that public layout names reject an out of range position.
        /// </summary>
        [TestCase(-1)]
        [TestCase(1)]
        public void PublicLayoutNamesRejectAnOutOfRangePosition(int index)
        {
            using var document = JsonDocument.Parse("""{"input":{"type":"integer"}}""");
            WotMethodArgumentLayout layout = WotNodeSetConverter.GetMethodArgumentLayout(
                document.RootElement, "input").Value!;

            Assert.Throws<ArgumentOutOfRangeException>(() => layout.GetArgumentName(index));
        }

        /// <summary>
        /// Verifies that malformed required sets do not materialize native arguments.
        /// </summary>
        [TestCase("true")]
        [TestCase("[7]")]
        [TestCase("[\"Missing\"]")]
        [TestCase("[\"Value\",\"Value\"]")]
        public void MalformedRequiredSetsDoNotMaterializeNativeArguments(string required)
        {
            string action = "{\"input\":{\"type\":\"object\",\"uav:argumentLayout\":\"named\"," +
                "\"uav:fieldOrder\":[\"Value\"],\"required\":" +
                required +
                ",\"properties\":{\"Value\":{\"type\":\"integer\"}}}}";
            using var document = JsonDocument.Parse(action);

            WotConversionResult<WotMethodArgumentLayout> layout =
                WotNodeSetConverter.GetMethodArgumentLayout(document.RootElement, "input");
            WotConversionResult<UANodeSet> converted = Convert("\"actions\":{\"run\":" + action + "}");

            Assert.That(layout.Success, Is.False);
            Assert.That(converted.Diagnostics.Any(diagnostic =>
                diagnostic.Severity == WotDiagnosticSeverity.Error &&
                diagnostic.Code == WotDiagnosticCode.MethodArgumentSchemaInvalid), Is.True);
            Assert.That(converted.Value!.Items.Required().OfType<UAVariable>().Any(
                variable => variable.BrowseName == "InputArguments"), Is.False);
        }

        /// <summary>
        /// Verifies that invalid explicit layout does not materialize an argument list.
        /// </summary>
        [TestCase("\"uav:argumentLayout\":\"named\",")]
        [TestCase("\"uav:argumentLayout\":\"named\",\"uav:mapToType\":\"i=22\",\"uav:fieldOrder\":[\"Value\"],")]
        [TestCase("\"uav:argumentLayout\":\"flattened\",\"uav:fieldOrder\":[\"Value\"],")]
        [TestCase("\"uav:argumentLayout\":null,\"uav:fieldOrder\":[\"Value\"],")]
        [TestCase("\"uav:argumentLayout\":1,\"uav:fieldOrder\":[\"Value\"],")]
        [TestCase("\"uav:argumentLayout\":\"named\",\"uav:fieldOrder\":[],")]
        [TestCase("\"uav:argumentLayout\":\"named\",\"uav:fieldOrder\":[\"Value\",\"Value\"],")]
        public void InvalidExplicitLayoutDoesNotMaterializeAnArgumentList(string layout)
        {
            WotConversionResult<UANodeSet> result = Convert(
                "\"actions\":{\"run\":{\"@type\":\"uav:method\"," +
                "\"input\":{\"type\":\"object\"," +
                layout +
                "\"properties\":{\"Value\":{\"type\":\"string\"}}}}}");

            Assert.That(result.Diagnostics.Any(d =>
                d.Severity == WotDiagnosticSeverity.Error &&
                d.Code == WotDiagnosticCode.MethodArgumentSchemaInvalid), Is.True);
            Assert.That(result.Value!.Items.Required().OfType<UAVariable>().Any(
                v => v.BrowseName == "InputArguments"), Is.False);
        }

        /// <summary>
        /// JSON object member order carries no meaning, so a two-argument
        /// schema that states none is reported rather than silently ordered by
        /// however the document happened to be serialized.
        /// </summary>
        [Test]
        public void AnUnorderedMultiArgumentSchemaIsReportedAndPreserved()
        {
            WotConversionResult<UANodeSet> result = Convert(
                "\"actions\":{\"reset\":{\"@type\":\"uav:method\"," +
                "\"input\":{\"type\":\"object\",\"properties\":{" +
                "\"Reason\":{\"type\":\"string\"},\"Level\":{\"type\":\"integer\"}}}}}");

            Assert.That(
                result.Diagnostics.Any(d =>
                    d.Code == WotDiagnosticCode.MethodArgumentOrderAmbiguous &&
                    d.Severity == WotDiagnosticSeverity.Error),
                Is.True);
            Assert.That(
                result.Value!.Items!.OfType<UAVariable>()
                    .Any(v => v.BrowseName == "InputArguments"),
                Is.False,
                "Nothing is materialized from an order that cannot be known.");

            // Reported is not the same as dropped: the schema is still carried,
            // so converting back returns exactly what was authored.
            using WotDocument restored = WotNodeSetConverter.FromNodeSet(result.Value);
            Assert.That(
                restored.Actions["reset"].GetProperty("input")
                    .GetProperty("properties").EnumerateObject().Select(p => p.Name),
                Is.EquivalentTo(s_resetInputOrder));
        }

        /// <summary>
        /// An order that names something the schema does not define, or that
        /// leaves a member out, disagrees with the schema it orders.
        /// </summary>
        [TestCase("[\"Reason\"]")]
        [TestCase("[\"Reason\",\"Reason\"]")]
        [TestCase("[\"Reason\",\"Missing\"]")]
        [TestCase("\"Reason\"")]
        public void AFieldOrderThatDisagreesWithTheMembersIsReported(string order)
        {
            WotConversionResult<UANodeSet> result = Convert(
                "\"actions\":{\"reset\":{\"@type\":\"uav:method\"," +
                "\"input\":{\"type\":\"object\",\"uav:fieldOrder\":" +
                order +
                "," +
                "\"properties\":{" +
                "\"Reason\":{\"type\":\"string\"},\"Level\":{\"type\":\"integer\"}}}}}");

            Assert.That(
                result.Diagnostics.Any(d =>
                    d.Code == WotDiagnosticCode.MethodArgumentSchemaInvalid),
                Is.True);
        }

        [Test]
        public void AnInputThatIsNotADataSchemaIsReported()
        {
            WotConversionResult<UANodeSet> result = Convert(
                "\"actions\":{\"reset\":{\"@type\":\"uav:method\",\"input\":\"Reason\"}}");

            Assert.That(
                result.Diagnostics.Any(d =>
                    d.Code == WotDiagnosticCode.MethodArgumentSchemaInvalid),
                Is.True);
        }

        /// <summary>
        /// Section 13.4 requires an Acknowledge, Confirm or AddComment action to
        /// declare EventId as an input, and OPC 10000-9 fixes the signature of
        /// all three, so the order follows from the Method rather than needing
        /// to be restated.
        /// </summary>
        /// <param name="conditionAction">The condition action used by this test case.</param>
        [TestCase("Acknowledge")]
        [TestCase("Confirm")]
        [TestCase("AddComment")]
        public void AConditionActionMaterializesEventIdFirst(string conditionAction)
        {
            WotConversionResult<UANodeSet> result = Convert(
                "\"events\":{\"highTemperature\":{\"@type\":\"uav:eventType\"," +
                "\"uav:conditionType\":\"ua:LimitAlarmType\"," +
                "\"data\":{\"type\":\"object\",\"properties\":" +
                "{\"EventId\":{\"type\":\"string\",\"contentEncoding\":\"base64\"}}}}}," +
                "\"actions\":{\"act\":{\"@type\":\"uav:method\"," +
                "\"uav:conditionAction\":\"" +
                conditionAction +
                "\"," +
                "\"uav:actsOn\":\"highTemperature\"," +
                "\"input\":{\"type\":\"object\",\"required\":[\"EventId\"]," +
                "\"properties\":{" +
                "\"Comment\":{\"type\":\"string\"}," +
                "\"EventId\":{\"type\":\"string\",\"contentEncoding\":\"base64\"}}}}}");

            Assert.That(
                result.Diagnostics.Where(d => d.Severity == WotDiagnosticSeverity.Error),
                Is.Empty);

            List<DecodedArgument> input =
                ArgumentsOf(result.Value!, "InputArguments");
            Assert.That(
                input.Select(a => a.Name),
                Is.EqualTo(s_conditionOrder),
                "OPC 10000-9 puts EventId first however the members are written.");
            Assert.That(input[0].DataType, Is.EqualTo("i=15"));
            Assert.That(input[1].DataType, Is.EqualTo("i=12"));
        }

        /// <summary>
        /// A term the converter materializes must not also be carried as
        /// residue, or the same argument list would be stated twice.
        /// </summary>
        [Test]
        public void MaterializedArgumentSchemasAreNotAlsoResidue()
        {
            WotConversionResult<UANodeSet> result = Convert(
                "\"actions\":{\"reset\":{\"@type\":\"uav:method\"," +
                "\"input\":{\"type\":\"object\",\"uav:fieldOrder\":[\"Reason\"]," +
                "\"properties\":{\"Reason\":{\"type\":\"string\"}}}}}");

            string extensions = result.Value!.Extensions is null
                ? string.Empty
                : string.Concat(result.Value.Extensions.Select(e => e.OuterXml));
            Assert.That(extensions, Does.Not.Contain("/input"));
        }

        /// <summary>
        /// Verifies that explicit named argument layouts are not retained as unmapped residue.
        /// </summary>
        [Test]
        public void ExplicitNamedArgumentLayoutsAreNotRetainedAsUnmappedResidue()
        {
            WotConversionResult<UANodeSet> result = Convert(
                "\"actions\":{\"reset\":{\"@type\":\"uav:method\"," +
                "\"input\":{\"type\":\"object\",\"uav:argumentLayout\":\"named\"," +
                "\"uav:fieldOrder\":[\"Reason\"],\"properties\":{\"Reason\":{\"type\":\"string\"}}}}}");

            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            string extensions = string.Concat((result.Value!.Extensions ?? []).Select(value => value.OuterXml));
            Assert.That(extensions, Does.Not.Contain("uav:argumentLayout"));
            Assert.That(extensions, Does.Not.Contain("/input"));
        }

        /// <summary>
        /// Verifies that generated argument layouts do not add residue to preserved native models.
        /// </summary>
        [Test]
        public void GeneratedArgumentLayoutsDoNotAddResidueToPreservedNativeModels()
        {
            UANodeSet source = CreateMethodNodeSet();
            using WotDocument document = WotNodeSetConverter.FromNodeSet(source);

            WotConversionResult<UANodeSet> restored = WotNodeSetConverter.ToNodeSetResult(document);

            Assert.That(restored.Success, Is.True, string.Join("; ", restored.Diagnostics));
            Assert.That((restored.Value!.Extensions ?? []).Select(value => value.OuterXml),
                Is.EqualTo((source.Extensions ?? []).Select(value => value.OuterXml)));
        }

        /// <summary>
        /// Array elements retain the DataType description independently of the argument description.
        /// </summary>
        [TestCase("InputArguments", "input", 1, null, true, false)]
        [TestCase("OutputArguments", "output", 2, "de", true, false)]
        [TestCase("InputArguments", "input", 1, null, false, false)]
        [TestCase("OutputArguments", "output", 1, "de", true, true)]
        public void StructureArrayArgumentsRetainElementMetadataAndFields(
            string browseName, string member, int rank, string? locale, bool hasDescription, bool multipleLocales)
        {
            UANodeSet source = CreateMethodNodeSet();
            source.Aliases =
            [
                new NodeIdAlias { Alias = "HasSubtype", Value = "i=45" },
                new NodeIdAlias { Alias = "HasComponent", Value = "i=47" },
                new NodeIdAlias { Alias = "HasProperty", Value = "i=46" },
                new NodeIdAlias { Alias = "HasTypeDefinition", Value = "i=40" }
            ];
            var stateType = new UADataType
            {
                NodeId = "ns=1;i=3006",
                BrowseName = "1:ISA95StateDataType",
                DisplayName = [new Export.LocalizedText { Locale = locale, Value = "ISA95StateDataType" }],
                Description =
                [
                    new Export.LocalizedText
                    {
                        Locale = locale,
                        Value = "Defines the information needed to schedule and execute a job."
                    }
                ],
                References = [new Reference { ReferenceType = "HasSubtype", IsForward = false, Value = "i=22" }],
                Definition = new Export.DataTypeDefinition
                {
                    Name = "1:ISA95StateDataType",
                    Field =
                    [
                        new DataTypeField
                        {
                            Name = "StateNumber",
                            DataType = "i=7",
                            Description = [new Export.LocalizedText { Value = "The state represented as number." }]
                        },
                        new DataTypeField { Name = "StateText", DataType = "i=21", IsOptional = true }
                    ]
                }
            };
            if (!hasDescription)
            {
                stateType.Description = null;
            }
            if (multipleLocales)
            {
                stateType.DisplayName =
                [
                    .. stateType.DisplayName!,
                    new Export.LocalizedText { Locale = "en", Value = stateType.DisplayName![0].Value }
                ];
                stateType.Description =
                [
                    .. stateType.Description!,
                    new Export.LocalizedText { Locale = "en", Value = stateType.Description![0].Value }
                ];
            }
            source.Items = [.. source.Items!, stateType];
            UAVariable variable = source.Items.OfType<UAVariable>().Single(node => node.BrowseName == browseName);
            System.Xml.XmlElement argument = variable.Value.Required().GetElementsByTagName("Argument", UaXsd)
                .OfType<System.Xml.XmlElement>().First();
            Child(Child(argument, "DataType"), "Identifier").InnerText = stateType.NodeId;
            Child(argument, "ValueRank").InnerText = rank.ToString(System.Globalization.CultureInfo.InvariantCulture);
            System.Xml.XmlElement dimensions = Child(argument, "ArrayDimensions");
            dimensions.RemoveAll();
            for (int dimension = 0; dimension < rank; dimension++)
            {
                System.Xml.XmlElement bound = dimensions.OwnerDocument.CreateElement("uax", "UInt32", UaXsd);
                bound.InnerText = "0";
                dimensions.AppendChild(bound);
            }

            using WotDocument document = WotNodeSetConverter.FromNodeSet(source);

            JsonElement schema = document.Actions["Reset"].GetProperty(member).GetProperty("properties")
                .GetProperty(Child(argument, "Name").InnerText);
            Assert.That(schema.GetProperty("uav:mapToType").GetString(),
                Is.EqualTo("nsu=urn:test:model;i=3006"));
            if (member == "input")
            {
                Assert.That(schema.GetProperty("description").GetString(), Is.EqualTo("Why the machine was reset."));
            }
            JsonElement element = schema;
            for (int dimension = 0; dimension < rank; dimension++)
            {
                Assert.That(element.GetProperty("type").GetString(), Is.EqualTo("array"));
                element = element.GetProperty("items");
            }
            Assert.That(element.TryGetProperty("description", out JsonElement description), Is.EqualTo(hasDescription));
            if (hasDescription)
            {
                Assert.That(description.GetString(), Is.EqualTo(stateType.Description![0].Value));
                Assert.That(
                    element.GetProperty("@context").GetProperty("description").GetProperty("@language").GetString(),
                    Is.EqualTo(multipleLocales ? "en" : locale));
            }
            if (multipleLocales)
            {
                Assert.That(element.GetProperty("descriptions").GetProperty("de").GetString(),
                    Is.EqualTo(stateType.Description![0].Value));
                Assert.That(element.GetProperty("titles").GetProperty("de").GetString(),
                    Is.EqualTo(stateType.DisplayName![0].Value));
            }
            Assert.That(element.GetProperty("type").GetString(), Is.EqualTo("object"));
            Assert.That(element.GetProperty("required").EnumerateArray().Single().GetString(),
                Is.EqualTo("StateNumber"));
            JsonElement number = element.GetProperty("properties").GetProperty("StateNumber");
            Assert.That(number.GetProperty("type").GetString(), Is.EqualTo("integer"));
            Assert.That(number.GetProperty("uav:mapToType").GetString(), Is.EqualTo("i=7"));
            Assert.That(number.GetProperty("description").GetString(), Is.EqualTo("The state represented as number."));

            WotConversionResult<UANodeSet> restored = WotNodeSetConverter.ToNodeSetResult(document);
            Assert.That(restored.Success, Is.True, string.Join("; ", restored.Diagnostics));
            NodeSetComparisonResult comparison = NodeSetComparer.Compare(source, restored.Value!);
            Assert.That(comparison.AreEquivalent, Is.True, string.Join("; ", comparison.Differences));
        }

        /// <summary>
        /// Verifies that definition-less Structure subtypes inherit fields without breaking unrelated actions.
        /// </summary>
        [Test]
        public void StructureSubtypesWithoutDefinitionsRoundTripWithActions(
            [Values] bool intermediateWithoutDefinition,
            [Values] bool addsFields,
            [Values] bool argumentUsesSubtype)
        {
            UANodeSet source = CreateMethodNodeSet();
            source.Aliases =
            [
                new NodeIdAlias { Alias = "HasSubtype", Value = "i=45" },
                new NodeIdAlias { Alias = "HasComponent", Value = "i=47" },
                new NodeIdAlias { Alias = "HasProperty", Value = "i=46" },
                new NodeIdAlias { Alias = "HasTypeDefinition", Value = "i=40" }
            ];
            var baseType = new UADataType
            {
                NodeId = "ns=1;i=3005",
                BrowseName = "1:CollectionDataType",
                IsAbstract = true,
                References = [new Reference { ReferenceType = "HasSubtype", IsForward = false, Value = "i=22" }],
                Definition = new Export.DataTypeDefinition
                {
                    Name = "1:CollectionDataType",
                    Field =
                    [
                        new DataTypeField { Name = "ID", DataType = "i=12" },
                        new DataTypeField
                        {
                            Name = "SerialNumbers", DataType = "i=12", ValueRank = 1, ArrayDimensions = "0"
                        }
                    ]
                }
            };
            var intermediate = new UADataType
            {
                NodeId = "ns=1;i=3006",
                BrowseName = "1:IntermediateCollectionDataType",
                IsAbstract = true,
                References =
                [
                    new Reference { ReferenceType = "HasSubtype", IsForward = false, Value = baseType.NodeId }
                ]
            };
            var subtype = new UADataType
            {
                NodeId = "ns=1;i=3008",
                BrowseName = "1:SNCollectionDataType",
                References =
                [
                    new Reference
                    {
                        ReferenceType = "HasSubtype",
                        IsForward = false,
                        Value = intermediateWithoutDefinition ? intermediate.NodeId : baseType.NodeId
                    }
                ],
                Definition = addsFields
                    ? new Export.DataTypeDefinition
                    {
                        Name = "1:SNCollectionDataType",
                        Field = [new DataTypeField { Name = "Count", DataType = "i=7" }]
                    }
                    : null
            };
            source.Items = intermediateWithoutDefinition
                ? [.. source.Items!, baseType, intermediate, subtype]
                : [.. source.Items!, baseType, subtype];
            if (argumentUsesSubtype)
            {
                UAVariable input = source.Items.OfType<UAVariable>()
                    .Single(node => node.BrowseName == "InputArguments");
                System.Xml.XmlElement argument = input.Value.Required().GetElementsByTagName("Argument", UaXsd)
                    .OfType<System.Xml.XmlElement>().First();
                Child(Child(argument, "DataType"), "Identifier").InnerText = subtype.NodeId;
            }

            WotConversionResult<WotDocument> exported = WotNodeSetConverter.FromNodeSetResult(source);
            Assert.That(exported.Success, Is.True, string.Join("; ", exported.Diagnostics));
            using WotDocument document = exported.Value!;
            using var parsed = WotDocument.Parse(document.Utf8Json);
            JsonElement definition = parsed.RootElement.GetProperty("uav:dataTypeDefinitions")
                .EnumerateArray().Single(value =>
                    value.GetProperty("uav:dataTypeId").GetString() == "nsu=urn:test:model;i=3008");
            Assert.That(definition.GetProperty("@type").GetString(), Is.EqualTo("uav:StructureDefinition"));
            Assert.That(definition.GetProperty("uav:fields").EnumerateArray()
                .Select(field => field.GetProperty("uav:fieldName").GetString()),
                Is.EqualTo(addsFields ? s_extendedCollectionFields : s_collectionFields));
            if (argumentUsesSubtype)
            {
                JsonElement argument = parsed.Actions["Reset"].GetProperty("input")
                    .GetProperty("properties").GetProperty("Reason");
                Assert.That(argument.GetProperty("properties").EnumerateObject().Select(field => field.Name),
                    Is.EqualTo(addsFields ? s_extendedCollectionFields : s_collectionFields));
            }
            WotConversionResult<UANodeSet> restored = WotNodeSetConverter.ToNodeSetResult(parsed);
            Assert.That(restored.Success, Is.True, string.Join("; ", restored.Diagnostics));
            NodeSetComparisonResult comparison = NodeSetComparer.Compare(source, restored.Value!);
            Assert.That(comparison.AreEquivalent, Is.True, string.Join("; ", comparison.Differences));
            Assert.That(subtype.Definition?.Field?.Length, Is.EqualTo(addsFields ? (int?)1 : null));
        }

        /// <summary>
        /// Verifies that explicit single layouts retain the whole value across repeated round trips.
        /// </summary>
        /// <param name="structure">The structure flag for this test case.</param>
        [TestCase("input", false)]
        [TestCase("input", true)]
        [TestCase("output", false)]
        [TestCase("output", true)]
        public void ExplicitSingleLayoutsRetainTheWholeValueAcrossRepeatedRoundTrips(string member, bool structure)
        {
            string schema = structure
                ? /*lang=json,strict*/ """
                  {"type":"object","uav:argumentLayout":"single","uav:mapToType":"i=22",
                   "properties":{"Value":{"type":"integer"}}}
                  """
                : /*lang=json,strict*/ """{"type":"number","uav:argumentLayout":"single","uav:mapToType":"i=11"}""";
            WotConversionResult<UANodeSet> imported = Convert(
                "\"actions\":{\"Run\":{\"@type\":\"uav:method\",\"" + member + "\":" + schema + "}}");
            Assert.That(imported.Success, Is.True, string.Join("; ", imported.Diagnostics));
            UANodeSet current = imported.Value!;
            for (int iteration = 0; iteration < 2; iteration++)
            {
                WotConversionResult<WotDocument> exported = WotNodeSetConverter.FromNodeSetResult(current);
                Assert.That(exported.Success, Is.True, string.Join("; ", exported.Diagnostics));
                using WotDocument document = exported.Value!;
                JsonElement actual = document.Actions["Run"].GetProperty(member);
                Assert.That(actual.GetProperty("uav:argumentLayout").GetString(), Is.EqualTo("single"));
                Assert.That(actual.GetProperty("type").GetString(), Is.EqualTo(structure ? "object" : "number"));
                if (structure)
                {
                    Assert.That(actual.GetProperty("properties").EnumerateObject().Select(property => property.Name),
                        Is.EqualTo(s_singleStructureFields));
                }
                WotConversionResult<UANodeSet> restored = WotNodeSetConverter.ToNodeSetResult(document);
                Assert.That(restored.Success, Is.True, string.Join("; ", restored.Diagnostics));
                current = restored.Value!;
                List<DecodedArgument> arguments = ArgumentsOf(
                    current, member == "input" ? "InputArguments" : "OutputArguments");
                Assert.That(arguments, Has.Count.EqualTo(1));
                Assert.That(arguments[0].DataType, Is.EqualTo(structure ? "i=22" : "i=11"));
            }
        }

        /// <summary>
        /// Verifies that preserved single schemas cannot replace changed native argument facts.
        /// </summary>
        [TestCase("type")]
        [TestCase("rank")]
        [TestCase("any-rank")]
        [TestCase("scalar-or-array")]
        [TestCase("count")]
        public void PreservedSingleSchemasCannotReplaceChangedNativeArgumentFacts(string change)
        {
            WotConversionResult<UANodeSet> imported = Convert(
                "\"actions\":{\"Run\":{\"@type\":\"uav:method\",\"input\":{" +
                "\"type\":\"number\",\"uav:argumentLayout\":\"single\",\"uav:mapToType\":\"i=11\"}}}");
            Assert.That(imported.Success, Is.True);
            UANodeSet source = imported.Value!;
            UAVariable variable = source.Items.Required().OfType<UAVariable>()
                .Single(node => node.BrowseName == "InputArguments");
            System.Xml.XmlElement argument = variable.Value.Required().GetElementsByTagName("Argument", UaXsd)
                .OfType<System.Xml.XmlElement>().Single();
            if (change == "type")
            {
                Child(Child(argument, "DataType"), "Identifier").InnerText = "i=12";
            }
            else if (change is "rank" or "any-rank" or "scalar-or-array")
            {
                Child(argument, "ValueRank").InnerText = change switch
                {
                    "any-rank" => "-2",
                    "scalar-or-array" => "-3",
                    _ => "1"
                };
            }
            else
            {
                System.Xml.XmlElement extension = variable.Value.ChildNodes.OfType<System.Xml.XmlElement>().Single();
                System.Xml.XmlNode extra = extension.CloneNode(true);
                System.Xml.XmlElement extraArgument = ((System.Xml.XmlElement)extra)
                    .GetElementsByTagName("Argument", UaXsd).OfType<System.Xml.XmlElement>().Single();
                Child(extraArgument, "Name").InnerText = "Extra";
                variable.Value.AppendChild(extra);
                variable.ArrayDimensions = "2";
            }
            string expected = variable.Value.OuterXml;

            WotConversionResult<WotDocument> result = WotNodeSetConverter.FromNodeSetResult(source);
            using WotDocument? document = result.Value;

            Assert.That(result.Success, Is.False);
            Assert.That(result.Diagnostics.Any(item =>
                item.Code == WotDiagnosticCode.ResidueConflict &&
                item.Location?.JsonPointer == "/actions/Run/input"), Is.True, string.Join("; ", result.Diagnostics));
            Assert.That(variable.Value.OuterXml, Is.EqualTo(expected));
        }

        /// <summary>
        /// Verifies that effective argument data type cannot be hidden by equivalent JSON number types.
        /// </summary>
        [TestCase("uav:mapToType")]
        [TestCase("uav:dataTypeId")]
        [TestCase("uav:dataTypeName")]
        [TestCase("default")]
        public void EffectiveArgumentDataTypeCannotBeHiddenByEquivalentJsonNumberTypes(string spelling)
        {
            string annotation = spelling switch
            {
                "default" => string.Empty,
                "uav:dataTypeName" => "\"uav:dataTypeName\":\"ua:Double\",",
                _ => "\"" + spelling + "\":\"i=11\","
            };
            WotConversionResult<UANodeSet> imported = Convert(
                "\"actions\":{\"Run\":{\"@type\":\"uav:method\",\"input\":{" +
                annotation +
                "\"type\":\"number\",\"uav:argumentLayout\":\"single\"}}}");
            Assert.That(imported.Success, Is.True, string.Join("; ", imported.Diagnostics));
            UANodeSet source = imported.Value!;
            WotConversionResult<WotDocument> unchanged = WotNodeSetConverter.FromNodeSetResult(source);
            using WotDocument unchangedDocument = unchanged.Value.Required();
            Assert.That(unchanged.Success, Is.True, string.Join("; ", unchanged.Diagnostics));
            UAVariable variable = source.Items.Required().OfType<UAVariable>()
                .Single(node => node.BrowseName == "InputArguments");
            System.Xml.XmlElement argument = variable.Value.Required().GetElementsByTagName("Argument", UaXsd)
                .OfType<System.Xml.XmlElement>().Single();
            Assert.That(Child(Child(argument, "DataType"), "Identifier").InnerText,
                Is.EqualTo(spelling == "default" ? "i=26" : "i=11"));
            Child(Child(argument, "DataType"), "Identifier").InnerText = "i=10";

            WotConversionResult<WotDocument> result = WotNodeSetConverter.FromNodeSetResult(source);
            using WotDocument? document = result.Value;

            Assert.That(result.Success, Is.False);
            Assert.That(result.Diagnostics.Any(item =>
                item.Code == WotDiagnosticCode.ResidueConflict &&
                item.Location?.JsonPointer == "/actions/Run/input"), Is.True, string.Join("; ", result.Diagnostics));
            Assert.That(Child(Child(argument, "DataType"), "Identifier").InnerText, Is.EqualTo("i=10"));
        }

        /// <summary>
        /// Verifies that single layout preservation uses the configured combined JSON depth.
        /// </summary>
        [Test]
        public void SingleLayoutPreservationUsesTheConfiguredCombinedJsonDepth()
        {
            string annotation = "0";
            for (int depth = 0; depth < 70; depth++)
            {
                annotation = "{\"value\":" + annotation + "}";
            }
            WotConversionResult<UANodeSet> imported = Convert(
                "\"actions\":{\"Run\":{\"@type\":\"uav:method\",\"input\":{" +
                "\"type\":\"number\",\"uav:argumentLayout\":\"single\",\"uav:mapToType\":\"i=11\"," +
                "\"urn:test:annotation\":" +
                annotation +
                "}}}");
            Assert.That(imported.Success, Is.True, string.Join("; ", imported.Diagnostics));

            WotConversionResult<WotDocument> exported = WotNodeSetConverter.FromNodeSetResult(imported.Value!);
            Assert.That(exported.Success, Is.True, string.Join("; ", exported.Diagnostics));
            using WotDocument document = exported.Value!;
            JsonElement actual = document.Actions["Run"].GetProperty("input").GetProperty("urn:test:annotation");
            for (int depth = 0; depth < 70; depth++)
            {
                actual = actual.GetProperty("value");
            }
            Assert.That(actual.GetInt32(), Is.Zero);
        }

        /// <summary>
        /// Verifies that single union argument retains its authored value constraints.
        /// </summary>
        /// <param name="explicitLayout">The explicit-layout flag for this test case.</param>
        [TestCase(false)]
        [TestCase(true)]
        public void SingleUnionArgumentRetainsItsAuthoredValueConstraints(bool explicitLayout)
        {
            string layout = explicitLayout ? "\"uav:argumentLayout\":\"single\"," : string.Empty;
            WotConversionResult<UANodeSet> imported = Convert(
                "\"actions\":{\"Run\":{\"@type\":\"uav:method\",\"input\":{" +
                layout +
                "\"type\":\"object\",\"uav:fieldOrder\":[\"Value\"]," +
                "\"properties\":{\"Value\":{\"type\":\"number\",\"uav:mapToType\":\"i=11\"}}," +
                "\"oneOf\":[{\"required\":[\"Value\"]}],\"uav:structureType\":\"Union\"," +
                "\"uav:dataTypeDefinition\":{\"@id\":\"nsu=urn:test:pump;i=7100\"," +
                "\"@type\":\"uav:StructureDefinition\",\"uav:dataTypeName\":\"pump:Command\"," +
                "\"uav:structureType\":\"Union\",\"uav:fields\":[{" +
                "\"@type\":\"uav:StructureField\",\"uav:fieldName\":\"Value\"," +
                "\"uav:fieldDataTypeId\":\"i=11\",\"uav:valueRank\":-1," +
                "\"uav:isOptional\":false,\"uav:allowSubtypes\":false}]}}}}");
            Assert.That(imported.Success, Is.True, string.Join("; ", imported.Diagnostics));
            IReadOnlyList<DecodedArgument> originalArguments = ArgumentsOf(imported.Value!, "InputArguments");
            WotConversionResult<WotDocument> exported = WotNodeSetConverter.FromNodeSetResult(imported.Value!);
            using WotDocument document = exported.Value.Required();

            Assert.That(exported.Success, Is.True, string.Join("; ", exported.Diagnostics));
            JsonElement input = document.Actions["Run"].GetProperty("input");
            Assert.That(input.GetProperty("oneOf").GetArrayLength(), Is.EqualTo(1));
            Assert.That(input.GetProperty("oneOf")[0].GetProperty("required")[0].GetString(), Is.EqualTo("Value"));
            WotConversionResult<UANodeSet> restored = WotNodeSetConverter.ToNodeSetResult(document);
            Assert.That(restored.Success, Is.True, string.Join("; ", restored.Diagnostics));
            IReadOnlyList<DecodedArgument> restoredArguments = ArgumentsOf(restored.Value!, "InputArguments");
            Assert.That(restoredArguments, Has.Count.EqualTo(1));
            Assert.That(restoredArguments[0].DataType, Is.EqualTo(originalArguments[0].DataType));
            Assert.That(restoredArguments[0].ValueRank, Is.EqualTo("-1"));
        }

        /// <summary>
        /// Verifies that single layout replacement reports the combined depth limit.
        /// </summary>
        [Test]
        public void SingleLayoutReplacementReportsTheCombinedDepthLimit()
        {
            string annotation = "0";
            for (int depth = 0; depth < 29; depth++)
            {
                annotation = "{\"value\":" + annotation + "}";
            }
            WotConversionResult<UANodeSet> imported = Convert(
                "\"actions\":{\"Run\":{\"@type\":\"uav:method\",\"input\":{" +
                "\"type\":\"number\",\"uav:argumentLayout\":\"single\",\"uav:mapToType\":\"i=11\"," +
                "\"urn:test:annotation\":" +
                annotation +
                "}}}");
            Assert.That(imported.Success, Is.True, string.Join("; ", imported.Diagnostics));

            WotConversionResult<WotDocument> result = WotNodeSetConverter.FromNodeSetResult(
                imported.Value!, options: new WotNodeSetConverterOptions { MaxJsonDepth = 32 });
            using WotDocument? document = result.Value;

            Assert.That(result.Success, Is.False);
            Assert.That(result.Diagnostics.Any(item =>
                item.Severity == WotDiagnosticSeverity.Error &&
                item.Code == WotDiagnosticCode.ResidueInvalid), Is.True, string.Join("; ", result.Diagnostics));
        }

        /// <summary>
        /// Projects the standard UtcTime subtype in method inputs as an ISO date-time.
        /// </summary>
        [Test]
        public void UtcTimeMethodArgumentsHaveDateTimeFormat()
        {
            UANodeSet source = CreateMethodNodeSet();
            UAVariable arguments = source.Items!.OfType<UAVariable>()
                .Single(variable => variable.BrowseName == "InputArguments");
            System.Xml.XmlElement dataType = arguments.Value!.GetElementsByTagName("DataType", UaXsd)
                .OfType<System.Xml.XmlElement>().First();
            Child(dataType, "Identifier").InnerText = "i=294";

            using WotDocument document = WotNodeSetConverter.FromNodeSet(source);

            JsonElement reason = document.Actions["Reset"].GetProperty("input")
                .GetProperty("properties").GetProperty("Reason");
            Assert.That(reason.GetProperty("type").GetString(), Is.EqualTo("string"));
            Assert.That(reason.GetProperty("format").GetString(), Is.EqualTo("date-time"));
            Assert.That(reason.GetProperty("uav:mapToType").GetString(), Is.EqualTo("i=294"));
        }

        private static IReadOnlyList<string> Order(JsonElement schema)
        {
            return [.. schema.GetProperty("uav:fieldOrder").EnumerateArray()
                .Select(e => e.GetString()!)];
        }

        /// <summary>
        /// Decodes the Argument list a NodeSet's argument Property holds,
        /// independently of the converter's own reader.
        /// </summary>
        private static List<DecodedArgument> ArgumentsOf(
            UANodeSet nodeSet,
            string browseName)
        {
            UAVariable variable = nodeSet.Items!.OfType<UAVariable>()
                .Single(v => string.Equals(v.BrowseName, browseName, StringComparison.Ordinal));
            var decoded = new List<DecodedArgument>();
            foreach (System.Xml.XmlNode node in variable.Value!.ChildNodes)
            {
                System.Xml.XmlElement argument = ((System.Xml.XmlElement)node)
                    .GetElementsByTagName("Argument", UaXsd)
                    .OfType<System.Xml.XmlElement>()
                    .Single();
                decoded.Add(new DecodedArgument(
                    Text(Child(argument, "Name")),
                    Text(Child(Child(argument, "DataType"), "Identifier")),
                    Text(Child(argument, "ValueRank")),
                    [.. Child(argument, "ArrayDimensions").ChildNodes
                        .OfType<System.Xml.XmlElement>().Select(e => e.InnerText)],
                    Text(Child(Child(argument, "Description"), "Text"))));
            }
            return decoded;
        }

        private static System.Xml.XmlElement Child(
            System.Xml.XmlElement parent,
            string localName)
        {
            return parent.ChildNodes.OfType<System.Xml.XmlElement>().FirstOrDefault(e =>
                string.Equals(e.LocalName, localName, StringComparison.Ordinal))!;
        }

        private static string Text(System.Xml.XmlElement element)
        {
            return (element is null || element.InnerText.Length == 0 ? null : element.InnerText)!;
        }

        private sealed record DecodedArgument(
            string Name,
            string DataType,
            string ValueRank,
            IReadOnlyList<string> ArrayDimensions,
            string Description);

        /// <summary>
        /// Builds a type with one Method whose two argument Properties hold the
        /// canonical <c>Argument</c> value shape a NodeSet2 document carries.
        /// </summary>
        private static UANodeSet CreateMethodNodeSet()
        {
            return new UANodeSet
            {
                NamespaceUris = ["urn:test:model"],
                Models = [new ModelTableEntry { ModelUri = "urn:test:model" }],
                Items =
                [
                    new UAObjectType
                    {
                        NodeId = "ns=1;i=1001",
                        BrowseName = "1:MachineType",
                        DisplayName = [new Export.LocalizedText { Value = "MachineType" }],
                        References =
                        [
                            new Reference
                            {
                                ReferenceType = "HasSubtype", IsForward = false, Value = "i=58"
                            },
                            new Reference
                            {
                                ReferenceType = "HasComponent",
                                IsForward = true,
                                Value = "ns=1;i=6001"
                            },
                            new Reference
                            {
                                ReferenceType = "HasComponent",
                                IsForward = true,
                                Value = "ns=1;i=7001"
                            }
                        ]
                    },
                    new UAVariable
                    {
                        NodeId = "ns=1;i=6001",
                        BrowseName = "1:Speed",
                        DisplayName = [new Export.LocalizedText { Value = "Speed" }],
                        DataType = "i=11",
                        AccessLevel = 1,
                        ParentNodeId = "ns=1;i=1001",
                        References =
                        [
                            new Reference
                            {
                                ReferenceType = "HasTypeDefinition",
                                IsForward = true,
                                Value = "i=63"
                            },
                            new Reference
                            {
                                ReferenceType = "HasComponent",
                                IsForward = false,
                                Value = "ns=1;i=1001"
                            }
                        ]
                    },
                    new UAMethod
                    {
                        NodeId = "ns=1;i=7001",
                        BrowseName = "1:Reset",
                        DisplayName = [new Export.LocalizedText { Value = "Reset" }],
                        ParentNodeId = "ns=1;i=1001",
                        References =
                        [
                            new Reference
                            {
                                ReferenceType = "HasProperty",
                                IsForward = true,
                                Value = "ns=1;i=6002"
                            },
                            new Reference
                            {
                                ReferenceType = "HasProperty",
                                IsForward = true,
                                Value = "ns=1;i=6003"
                            },
                            new Reference
                            {
                                ReferenceType = "HasComponent",
                                IsForward = false,
                                Value = "ns=1;i=1001"
                            }
                        ]
                    },
                    ArgumentProperty(
                        "ns=1;i=6002",
                        "InputArguments",
                        "<uax:Argument><uax:Name>Reason</uax:Name>" +
                        "<uax:DataType><uax:Identifier>i=12</uax:Identifier></uax:DataType>" +
                        "<uax:ValueRank>-1</uax:ValueRank><uax:ArrayDimensions />" +
                        "<uax:Description><uax:Locale>en</uax:Locale>" +
                        "<uax:Text>Why the machine was reset.</uax:Text>" +
                        "</uax:Description></uax:Argument>",
                        "<uax:Argument><uax:Name>Level</uax:Name>" +
                        "<uax:DataType><uax:Identifier>i=7</uax:Identifier></uax:DataType>" +
                        "<uax:ValueRank>1</uax:ValueRank>" +
                        "<uax:ArrayDimensions><uax:UInt32>4</uax:UInt32></uax:ArrayDimensions>" +
                        "<uax:Description /></uax:Argument>"),
                    ArgumentProperty(
                        "ns=1;i=6003",
                        "OutputArguments",
                        "<uax:Argument><uax:Name>Accepted</uax:Name>" +
                        "<uax:DataType><uax:Identifier>i=1</uax:Identifier></uax:DataType>" +
                        "<uax:ValueRank>-1</uax:ValueRank><uax:ArrayDimensions />" +
                        "<uax:Description /></uax:Argument>")
                ]
            };
        }

        private static UAVariable ArgumentProperty(
            string nodeId,
            string browseName,
            params string[] arguments)
        {
            System.Xml.XmlElement value = WotTestData.ParseValue(
                "<uax:ListOfExtensionObject xmlns:uax=\"" +
                UaXsd +
                "\">" +
                string.Concat(arguments.Select(a =>
                    "<uax:ExtensionObject><uax:TypeId>" +
                    "<uax:Identifier>i=297</uax:Identifier></uax:TypeId>" +
                    "<uax:Body>" +
                    a +
                    "</uax:Body></uax:ExtensionObject>")) +
                "</uax:ListOfExtensionObject>");

            return new UAVariable
            {
                NodeId = nodeId,
                BrowseName = browseName,
                DisplayName = [new Export.LocalizedText { Value = browseName }],
                ParentNodeId = "ns=1;i=7001",
                DataType = "i=296",
                ValueRank = 1,
                ArrayDimensions = arguments.Length.ToString(
                    System.Globalization.CultureInfo.InvariantCulture),
                AccessLevel = 1,
                Value = value,
                References =
                [
                    new Reference
                    {
                        ReferenceType = "HasTypeDefinition", IsForward = true, Value = "i=68"
                    },
                    new Reference
                    {
                        ReferenceType = "HasProperty", IsForward = false, Value = "ns=1;i=7001"
                    }
                ]
            };
        }

        /// <summary>
        /// Strips the native projection so a round trip exercises the readable
        /// mapping; left in place it is preferred on the way back and the
        /// readable terms are never read at all.
        /// </summary>
        private static WotDocument WithoutNativeProjection(WotDocument document)
        {
            using var buffer = new System.IO.MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                foreach (JsonProperty member in document.RootElement.EnumerateObject())
                {
                    if (member.Name is "uav:nodes" or "uav:nodeSet")
                    {
                        continue;
                    }
                    writer.WritePropertyName(member.Name);
                    member.Value.WriteTo(writer);
                }
                writer.WriteEndObject();
            }
            return WotDocument.Parse(buffer.ToArray());
        }

        private static WotConversionResult<UANodeSet> Convert(string members)
        {
            byte[] json = WotTestData.Utf8(
                "{\"@context\":[\"https://www.w3.org/2022/wot/td/v1.1\"," +
                "{\"uav\":\"http://opcfoundation.org/UA/WoT-Binding/\"," +
                "\"ua\":\"http://opcfoundation.org/UA/\"," +
                "\"pump\":\"urn:test:pump\"}]," +
                "\"@type\":[\"Thing\",\"uav:object\"]," +
                "\"title\":\"Pump\",\"uav:browseName\":\"pump:Pump\"," +
                "\"uav:id\":\"nsu=urn:test:pump;i=5001\"," +
                "\"security\":\"nosec_sc\"," +
                "\"securityDefinitions\":{\"nosec_sc\":{\"scheme\":\"nosec\"}}," +
                members +
                "}");

            using var document = WotDocument.Parse(json);
            return WotNodeSetConverter.ToNodeSetResult(document);
        }

        private static readonly string[] s_resetInputOrder = ["Reason", "Level"];
        private static readonly string[] s_explicitInputOrder = ["Level", "Reason"];
        private static readonly string[] s_explicitInputTypes = ["i=7", "i=12"];
        private static readonly string[] s_singleStructureFields = ["Value"];
        private static readonly string[] s_collectionFields = ["ID", "SerialNumbers"];
        private static readonly string[] s_extendedCollectionFields = ["ID", "SerialNumbers", "Count"];
        private static readonly string[] s_resetOutputOrder = ["Accepted"];
        private static readonly uint[] s_levelDimensions = [4];
        private static readonly string[] s_levelDimensionText = ["4"];
        private static readonly string[] s_conditionOrder = ["EventId", "Comment"];

        private const string UaXsd = "http://opcfoundation.org/UA/2008/02/Types.xsd";
    }
}
