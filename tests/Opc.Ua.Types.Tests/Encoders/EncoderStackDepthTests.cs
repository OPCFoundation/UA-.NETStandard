// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Xml;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Types.Tests.Encoders
{
    /// <summary>
    /// A stack overflow terminates the process and cannot be caught, so no
    /// nesting a peer can send may overflow the stack of the thread that
    /// decodes it, or of the thread that encodes the decoded value again.
    /// Every test runs the codec on a thread with a small stack and expects
    /// either success or a <see cref="ServiceResultException"/>; an overflow
    /// takes down the test host.
    /// </summary>
    [TestFixture]
    [Category("Encoders")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public class EncoderStackDepthTests
    {
        public enum Codec
        {
            Binary,
            Json,
            Xml,
            XmlParser
        }

        public enum Shape
        {
            VariantArray,
            DataValue,
            ExtensionObjectVariant,
            ExtensionObjectChain,
            EncodeableTree
        }

        private const int kOneMegabyte = 1024 * 1024;
        private const int kQuarterMegabyte = 256 * 1024;
        private const int kBuilderStack = 256 * 1024 * 1024;
        private const int kUnboundedLimit = 1_000_000;

        /// <summary>
        /// Twice the deepest nesting of any codec and shape that fits a one
        /// megabyte stack before the stack check fires.
        /// </summary>
        private const int kBeyondTheStackDepth = 5000;

        private static readonly Codec[] s_decoderCodecs =
            [Codec.Binary, Codec.Json, Codec.Xml, Codec.XmlParser];

        private static readonly Codec[] s_encoderCodecs = [Codec.Binary, Codec.Json, Codec.Xml];

        private static readonly Shape[] s_shapes =
        [
            Shape.VariantArray,
            Shape.DataValue,
            Shape.ExtensionObjectVariant,
            Shape.ExtensionObjectChain,
            Shape.EncodeableTree
        ];

        /// <summary>
        /// A thread can get more stack than it asks for: on Linux, glibc runs it
        /// on the cached stack of an exited thread up to four times the requested
        /// size, and the stack check measures the stack the thread got. A quarter
        /// megabyte request can therefore run on a one megabyte stack.
        /// </summary>
        private static readonly int[] s_stackSizes = [kOneMegabyte, kQuarterMegabyte];

        private static IEnumerable<TestCaseData> DecoderCases()
        {
            foreach (Codec codec in s_decoderCodecs)
            {
                foreach (Shape shape in s_shapes)
                {
                    yield return new TestCaseData(codec, shape);
                }
            }
        }

        private static IEnumerable<TestCaseData> EncoderCases()
        {
            foreach (Codec codec in s_encoderCodecs)
            {
                foreach (Shape shape in s_shapes)
                {
                    yield return new TestCaseData(codec, shape);
                }
            }
        }

        [TestCaseSource(nameof(DecoderCases))]
        public void DecodeBeyondDefaultNestingLimitDoesNotOverflowTheStack(Codec codec, Shape shape)
        {
            // The input nests deeper than the default limit, so the decoder
            // recurses to the limit before it fails.
            object input = EncodeOnLargeStack(
                codec,
                Build(shape, DefaultEncodingLimits.MaxEncodingNestingLevels + 50));

            foreach (int stackSize in s_stackSizes)
            {
                RunOnThread(stackSize, () => Decode(codec, shape, input, CreateContext(null)));
            }
        }

        [TestCaseSource(nameof(EncoderCases))]
        public void EncodeBeyondDefaultNestingLimitDoesNotOverflowTheStack(Codec codec, Shape shape)
        {
            object graph = Build(shape, DefaultEncodingLimits.MaxEncodingNestingLevels + 50);

            foreach (int stackSize in s_stackSizes)
            {
                RunOnThread(stackSize, () => Encode(codec, graph, CreateContext(null)));
            }
        }

        [TestCaseSource(nameof(DecoderCases))]
        public void DecodeWithUnboundedNestingLimitFailsBeforeTheStackOverflows(Codec codec, Shape shape)
        {
            // Without a usable nesting limit only the stack check stands between
            // a deep message and a crash. The JsonEncoder cannot write more than
            // 1000 levels, so the JSON input is written by hand.
            object input = codec == Codec.Json
                ? CreateNestedJson(shape, kBeyondTheStackDepth)
                : EncodeOnLargeStack(codec, Build(shape, kBeyondTheStackDepth));

            foreach (int stackSize in s_stackSizes)
            {
                ServiceResultException sre = RunOnThread(
                    stackSize,
                    () => Decode(codec, shape, input, CreateContext(kUnboundedLimit)));

                Assert.That(sre, Is.Not.Null, $"Stack of {stackSize} bytes");
                Assert.That(sre.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
            }
        }

        [TestCaseSource(nameof(EncoderCases))]
        public void EncodeWithUnboundedNestingLimitFailsBeforeTheStackOverflows(Codec codec, Shape shape)
        {
            object graph = Build(shape, kBeyondTheStackDepth);

            foreach (int stackSize in s_stackSizes)
            {
                ServiceResultException sre = RunOnThread(
                    stackSize,
                    () => Encode(codec, graph, CreateContext(kUnboundedLimit)));

                Assert.That(sre, Is.Not.Null, $"Stack of {stackSize} bytes");
                Assert.That(sre.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
            }
        }

        [Test]
        public void NestedJsonMatchesTheJsonEncoder([Values] Shape shape)
        {
            // The JSON inputs nested beyond the encoder's reach are written by
            // hand. They must stay what the JsonEncoder writes, or the decoder
            // tests stop exercising the encoding a peer sends.
            foreach (int depth in new[] { 1, 2, 7 })
            {
                string encoded = (string)EncodeOnLargeStack(Codec.Json, Build(shape, depth));

                Assert.That(CreateNestedJson(shape, depth), Is.EqualTo(encoded), $"Depth {depth}");
            }
        }

        [TestCase(Codec.Xml)]
        [TestCase(Codec.XmlParser)]
        public void DecodeXmlElementNestedDeeperThanTheLimitThrows(Codec codec)
        {
            // Building the DOM of the value recursed once per element level in
            // System.Xml and overflowed a 1 MB stack at 5800 (XmlParser) and
            // 10700 (XmlDecoder) levels, whatever the nesting limit.
            object input = EncodeOnLargeStack(
                codec,
                new Variant(XmlElement.From(CreateNestedXml(20000))));

            ServiceResultException sre = RunOnThread(
                kOneMegabyte,
                () => Decode(codec, Shape.VariantArray, input, CreateContext(null)));

            Assert.That(sre, Is.Not.Null);
            Assert.That(sre.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
        }

        [Test]
        public void XmlParserRejectsExtensionObjectBodyNestedDeeperThanTheLimit()
        {
            // The body of an unknown type is kept as XML, which serialized the
            // DOM element recursively.
            object input = EncodeOnLargeStack(
                Codec.XmlParser,
                new Variant(new ExtensionObject(
                    new ExpandedNodeId(4712, 0),
                    XmlElement.From(CreateNestedXml(20000)))));

            ServiceResultException sre = RunOnThread(
                kOneMegabyte,
                () => Decode(Codec.XmlParser, Shape.VariantArray, input, CreateContext(null)));

            Assert.That(sre, Is.Not.Null);
            Assert.That(sre.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
        }

        [TestCase(Codec.Xml)]
        [TestCase(Codec.XmlParser)]
        public void DecodeXmlElementWithinTheLimitRoundTrips(Codec codec)
        {
            string nested = CreateNestedXml(10);
            object input = EncodeOnLargeStack(codec, new Variant(XmlElement.From(nested)));

            Variant value = default;
            ServiceResultException sre = RunOnThread(
                kOneMegabyte,
                () => value = Decode(codec, Shape.VariantArray, input, CreateContext(null)));

            Assert.That(sre, Is.Null);
            Assert.That(value.TryGetValue(out XmlElement element), Is.True);
            // The XmlParser writes the innermost element as an empty element.
            Assert.That(CountElements(element.OuterXml!), Is.EqualTo(10));
        }

        [Test]
        public void BinaryDecoderRejectsXmlElementNestedDeeperThanTheLimit()
        {
            object input = EncodeOnLargeStack(
                Codec.Binary,
                new Variant(XmlElement.From(CreateNestedXml(20000))));

            AssertDecodeExceedsLimits(Codec.Binary, input);
        }

        [TestCase("utf-8")]
        [TestCase("utf-16")]
        public void BinaryDecoderRejectsDeepXmlElementWhateverEncodingItDeclares(string encoding)
        {
            // A reader of the text ignores the declaration, so a wrong one must
            // not hide the depth.
            object input = EncodeOnLargeStack(
                Codec.Binary,
                new Variant(XmlElement.From(
                    "<?xml version=\"1.0\" encoding=\"" + encoding + "\"?>" + CreateNestedXml(20000))));

            AssertDecodeExceedsLimits(Codec.Binary, input);
        }

        [Test]
        public void JsonDecoderRejectsXmlElementNestedDeeperThanTheLimit()
        {
            string input = "{\"Value\":{\"UaType\":16,\"Value\":\"" + CreateNestedXml(20000) + "\"}}";

            AssertDecodeExceedsLimits(Codec.Json, input);
        }

        [TestCase(88901u)]
        [TestCase(4712u)]
        public void BinaryDecoderRejectsXmlExtensionObjectBodyNestedDeeperThanTheLimit(uint typeId)
        {
            // 88901 is a registered type whose body is decoded, 4712 is an
            // unknown type whose body is kept as raw XML.
            object input = EncodeOnLargeStack(
                Codec.Binary,
                new Variant(new ExtensionObject(
                    new ExpandedNodeId(typeId, 0),
                    XmlElement.From(CreateHolderXml(20000)))));

            AssertDecodeExceedsLimits(Codec.Binary, input);
        }

        [Test]
        public void JsonDecoderRejectsXmlExtensionObjectBodyNestedDeeperThanTheLimit()
        {
            // The JsonDecoder serialized the DOM of the body, which is
            // quadratic in the depth: 300000 levels took more than a minute.
            string input = "{\"Value\":{\"UaTypeId\":\"i=88901\",\"UaEncoding\":2,\"UaBody\":\"" +
                CreateHolderXml(20000) +
                "\"}}";

            ServiceMessageContext context = CreateContext(null);
            context.MaxStringLength = 0;
            ServiceResultException sre = RunOnThread(
                kOneMegabyte,
                () =>
                {
                    using var decoder = new JsonDecoder(input, context);
                    decoder.ReadEncodeableAsExtensionObject<Holder>("Value");
                });

            Assert.That(sre, Is.Not.Null);
            Assert.That(sre.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
        }

        [Test]
        public void ExtensionObjectDecodesDeepXmlBodyOnFirstUseWithoutOverflowingTheStack()
        {
            // A body that did not come from a decoder is not depth checked. Its
            // unknown content is skipped, which must not recurse either.
            var extension = new ExtensionObject(
                new ExpandedNodeId(88901, 0),
                XmlElement.From(CreateHolderXml(20000)));

            bool decoded = false;
            ServiceResultException sre = RunOnThread(
                kOneMegabyte,
                () => decoded = extension.TryGetValue(out Holder? _, CreateContext(null)));

            Assert.That(sre, Is.Null);
            Assert.That(decoded, Is.True);
        }

        [TestCase(0, true)]
        [TestCase(1, false)]
        public void BinaryDecoderBoundsXmlElementDepthAtTheLimit(int beyond, bool accepted)
        {
            // the variant takes one nesting level, the root element is depth 0.
            string xml = CreateNestedXml(DefaultEncodingLimits.MaxEncodingNestingLevels + beyond);
            object input = EncodeOnLargeStack(Codec.Binary, new Variant(XmlElement.From(xml)));

            Variant value = default;
            ServiceResultException sre = RunOnThread(
                kOneMegabyte,
                () => value = Decode(Codec.Binary, Shape.VariantArray, input, CreateContext(null)));

            if (accepted)
            {
                Assert.That(sre, Is.Null);
                Assert.That(value.TryGetValue(out XmlElement element), Is.True);
                Assert.That(element.OuterXml, Is.EqualTo(xml));
            }
            else
            {
                Assert.That(sre, Is.Not.Null);
                Assert.That(sre.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
            }
        }

        [Test]
        public void DecodersBoundXmlElementDepthAtTheSameLimit(
            [Values(Codec.Binary, Codec.Json, Codec.Xml)] Codec codec,
            [Values] bool extensionObjectBody,
            [Values(0, 1)] int beyond)
        {
            // the variant takes one nesting level, the root element is depth 0.
            var element = XmlElement.From(
                CreateNestedXml(DefaultEncodingLimits.MaxEncodingNestingLevels + beyond));
            Variant graph = extensionObjectBody
                ? new Variant(new ExtensionObject(new ExpandedNodeId(4712, 0), element))
                : new Variant(element);
            object input = EncodeOnLargeStack(codec, graph);

            ServiceResultException sre = RunOnThread(
                kOneMegabyte,
                () => Decode(codec, Shape.VariantArray, input, CreateContext(null)));

            if (beyond == 0)
            {
                Assert.That(sre, Is.Null, sre?.ToString());
            }
            else
            {
                Assert.That(sre, Is.Not.Null);
                Assert.That(sre.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
            }
        }

        [TestCase(0, true)]
        [TestCase(1, false)]
        public void JsonDecoderBoundsDepthOfDecodedXmlBodyAtTheLimit(int beyond, bool accepted)
        {
            // no nesting level is taken, the Holder element is depth 0.
            string input = "{\"Value\":{\"UaTypeId\":\"i=88901\",\"UaEncoding\":2,\"UaBody\":\"" +
                CreateHolderXml(DefaultEncodingLimits.MaxEncodingNestingLevels + beyond) +
                "\"}}";

            ServiceResultException sre = RunOnThread(
                kOneMegabyte,
                () =>
                {
                    using var decoder = new JsonDecoder(input, CreateContext(null));
                    decoder.ReadEncodeableAsExtensionObject<Holder>("Value");
                });

            Assert.That(sre == null, Is.EqualTo(accepted), sre?.ToString());
            if (!accepted)
            {
                Assert.That(sre!.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
            }
        }

        [Test]
        public void JsonDecoderBoundsXmlElementDepthInJsonBodyAtTheSameLimit(
            [Values] bool separateBody,
            [Values] bool typed,
            [Values(0, 1)] int beyond)
        {
            // the extension object and the variant take one nesting level each,
            // a separate UaBody takes none.
            string body = "\"Value\":{\"UaType\":16,\"Value\":\"" +
                CreateNestedXml(DefaultEncodingLimits.MaxEncodingNestingLevels - 1 + beyond) +
                "\"}";
            string input = "{\"Value\":{\"UaTypeId\":\"i=88901\"," +
                (separateBody ? "\"UaBody\":{" + body + "}" : body) +
                "}}";
            var options = new JsonDecoderOptions { ParseStrict = false };
            Holder? holder = null;

            ServiceResultException sre = RunOnThread(
                kOneMegabyte,
                () =>
                {
                    using var decoder = new JsonDecoder(input, CreateContext(null), options);
                    if (typed)
                    {
                        holder = decoder.ReadEncodeableAsExtensionObject<Holder>("Value");
                    }
                    else
                    {
                        decoder.ReadExtensionObject("Value").TryGetValue(out holder);
                    }
                });

            if (beyond == 0)
            {
                Assert.That(sre, Is.Null, sre?.ToString());
                Assert.That(holder, Is.Not.Null);
                Assert.That(holder!.Value.TryGetValue(out XmlElement _), Is.True);
            }
            else
            {
                Assert.That(sre, Is.Not.Null);
                Assert.That(sre.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
            }
        }

        [Test]
        public void DecodersBoundXmlElementDepthInInlineMatrixAtTheSameLimit(
            [Values(Codec.Binary, Codec.Json)] Codec codec,
            [Values("XmlElement", "Body", "Holder", "HolderByTypeId")] string content,
            [Values(0, 1)] int beyond)
        {
            // the object that holds the array and the dimensions takes no nesting
            // level, a structure and its variant take one each.
            bool isHolder = content.StartsWith("Holder", StringComparison.Ordinal);
            var element = XmlElement.From(CreateNestedXml(
                DefaultEncodingLimits.MaxEncodingNestingLevels + (isHolder ? -1 : 1) + beyond));
            var typeId = new ExpandedNodeId(88901, 0);
            int[] dimensions = [1, 1];
            Variant value = content == "Body"
                ? Variant.From(new ExtensionObject[]
                    { new(new ExpandedNodeId(4712, 0), element) }.ToMatrixOf(dimensions))
                : Variant.From(new XmlElement[] { element }.ToMatrixOf(dimensions));
            MatrixOf<Holder> holders = new Holder[]
                { new() { Value = new Variant(element) } }.ToMatrixOf(dimensions);
            object? input = null;

            ServiceResultException sre = RunOnThread(
                kBuilderStack,
                () =>
                {
                    ServiceMessageContext context = CreateContext(kUnboundedLimit);
                    if (codec == Codec.Binary)
                    {
                        using var encoder = new BinaryEncoder(context);
                        WriteMatrix(encoder);
                        input = encoder.CloseAndReturnBuffer();
                    }
                    else
                    {
                        using var encoder = new JsonEncoder(context, JsonEncoderOptions.Verbose);
                        WriteMatrix(encoder);
                        input = encoder.CloseAndReturnText();
                    }
                });
            Assert.That(sre, Is.Null, sre?.ToString());

            int count = 0;
            sre = RunOnThread(
                kOneMegabyte,
                () =>
                {
                    ServiceMessageContext context = CreateContext(null);
                    using IDecoder decoder = codec == Codec.Binary
                        ? new BinaryDecoder((byte[])input!, context)
                        : new JsonDecoder((string)input!, context);
                    count = content switch
                    {
                        "Holder" => decoder.ReadEncodeableMatrix<Holder>("Value").Count,
                        "HolderByTypeId" =>
                            decoder.ReadEncodeableMatrix<Holder>("Value", typeId).Count,
                        _ => decoder.ReadVariantValue("Value", value.TypeInfo).IsNull ? 0 : 1
                    };
                });

            if (beyond == 0)
            {
                Assert.That(sre, Is.Null, sre?.ToString());
                Assert.That(count, Is.EqualTo(1));
            }
            else
            {
                Assert.That(sre, Is.Not.Null);
                Assert.That(sre.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
            }

            void WriteMatrix(IEncoder encoder)
            {
                if (isHolder)
                {
                    encoder.WriteEncodeableMatrix("Value", holders);
                }
                else
                {
                    encoder.WriteVariantValue("Value", value);
                }
            }
        }

        [Test]
        public void XmlExtensionObjectBodyIsDecodedAsItsDomReadsIt(
            [Values(
                "\uFEFF",
                "<?xml version=\"1.0\" encoding=\"iso-8859-1\"?>")] string prolog,
            [Values] bool json)
        {
            // The DOM is built from the bytes of the text: it skips a byte order
            // mark and applies the declared encoding, also to the namespace that
            // the body element is looked up in.
            ServiceMessageContext context = CreateContext(null);
            string fieldNamespace = TypeInfo.GetXmlName(new Holder(), context)!.Namespace;
            string xml = prolog +
                "<Holder xmlns=\"urn:h\u00F6lder\"><Value xmlns=\"" +
                fieldNamespace +
                "\">" +
                "<Value xmlns=\"" +
                Namespaces.OpcUaXsd +
                "\"><Int32>42</Int32></Value>" +
                "</Value></Holder>";

            Holder? holder;
            if (json)
            {
                string input = "{\"Value\":{\"UaTypeId\":\"i=88901\",\"UaEncoding\":2,\"UaBody\":" +
                    System.Text.Json.JsonSerializer.Serialize(xml) +
                    "}}";
                using var decoder = new JsonDecoder(input, context);
                holder = decoder.ReadEncodeableAsExtensionObject<Holder>("Value");
            }
            else
            {
                var extension = new ExtensionObject(
                    new ExpandedNodeId(88901, 0),
                    XmlElement.From(xml));
                Assert.That(extension.TryGetValue(out holder, context), Is.True);
            }

            Assert.That(holder, Is.Not.Null);
            Assert.That(holder!.Value, Is.EqualTo(new Variant(42)));
        }

        [Test]
        public void BinaryDecoderAcceptsWideXmlElement()
        {
            // many elements, but not nested: the limit is on the depth.
            string xml = "<r>" + string.Concat(Enumerable.Repeat("<a></a>", 5000)) + "</r>";
            object input = EncodeOnLargeStack(Codec.Binary, new Variant(XmlElement.From(xml)));

            Variant value = Decode(Codec.Binary, Shape.VariantArray, input, CreateContext(null));

            Assert.That(value.TryGetValue(out XmlElement element), Is.True);
            Assert.That(element.OuterXml, Is.EqualTo(xml));
        }

        private static void AssertDecodeExceedsLimits(Codec codec, object input)
        {
            // only the depth limit may reject the input.
            ServiceMessageContext context = CreateContext(null);
            context.MaxStringLength = 0;

            ServiceResultException sre = RunOnThread(
                kOneMegabyte,
                () => Decode(codec, Shape.VariantArray, input, context));

            Assert.That(sre, Is.Not.Null);
            Assert.That(sre.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
        }

        private static string CreateHolderXml(int depth)
        {
            return "<Holder>" + CreateNestedXml(depth) + "</Holder>";
        }

        private static int CountElements(string xml)
        {
            int count = 0;
            int index = 0;
            while ((index = xml.IndexOf("<a", index, StringComparison.Ordinal)) >= 0)
            {
                count++;
                index += 2;
            }
            return count;
        }

        private static string CreateNestedXml(int depth)
        {
            var builder = new StringBuilder();
            for (int ii = 0; ii < depth; ii++)
            {
                builder.Append("<a>");
            }
            for (int ii = 0; ii < depth; ii++)
            {
                builder.Append("</a>");
            }
            return builder.ToString();
        }

        /// <summary>
        /// Runs the action on a thread with the given stack size and returns the
        /// ServiceResultException it threw, if any. Any other exception fails
        /// the test.
        /// </summary>
        private static ServiceResultException RunOnThread(int stackSize, Action action)
        {
            ServiceResultException? sre = null;
            Exception? unexpected = null;
            var thread = new Thread(
                () =>
                {
                    try
                    {
                        action();
                    }
                    catch (ServiceResultException e)
                    {
                        sre = e;
                    }
                    catch (Exception e)
                    {
                        unexpected = e;
                    }
                },
                stackSize);
            thread.Start();
            thread.Join();
            Assert.That(unexpected, Is.Null, unexpected?.ToString());
            return sre!;
        }

        private static ServiceMessageContext CreateContext(int? maxEncodingNestingLevels)
        {
            var context = ServiceMessageContext.CreateEmpty(NUnitTelemetryContext.Create());
            context.Factory.AddEncodeableType(typeof(Holder));
            context.Factory.AddEncodeableType(typeof(Nested));
            context.Factory.AddEncodeableType(typeof(Tree));
            if (maxEncodingNestingLevels != null)
            {
                context.MaxEncodingNestingLevels = maxEncodingNestingLevels.Value;
            }
            return context;
        }

        private static object Build(Shape shape, int depth)
        {
            switch (shape)
            {
                case Shape.VariantArray:
                {
                    var value = new Variant(1);
                    for (int ii = 0; ii < depth; ii++)
                    {
                        value = new Variant(new Variant[] { value });
                    }
                    return value;
                }
                case Shape.DataValue:
                {
                    var value = new Variant(1);
                    for (int ii = 0; ii < depth; ii++)
                    {
                        value = new Variant(new DataValue(value));
                    }
                    return value;
                }
                case Shape.ExtensionObjectVariant:
                {
                    var value = new Variant(1);
                    for (int ii = 0; ii < depth; ii++)
                    {
                        value = new Variant(new ExtensionObject(new Holder { Value = value }));
                    }
                    return value;
                }
                case Shape.ExtensionObjectChain:
                {
                    var nested = new Nested();
                    for (int ii = 0; ii < depth; ii++)
                    {
                        nested = new Nested { Child = new ExtensionObject(nested) };
                    }
                    return new Variant(new ExtensionObject(nested));
                }
                default:
                {
                    var tree = new Tree();
                    for (int ii = 0; ii < depth; ii++)
                    {
                        tree = new Tree { Children = new Tree[] { tree } };
                    }
                    return tree;
                }
            }
        }

        /// <summary>
        /// Writes the JSON that the JsonEncoder writes for <see cref="Build"/>
        /// at any depth. The encoder itself cannot nest deeper than 1000 JSON
        /// levels.
        /// </summary>
        private static string CreateNestedJson(Shape shape, int depth)
        {
            const string int32 = "{\"UaType\":6,\"Value\":1}";
            (string head, string open, string core, string close, string tail, int levels) = shape switch
            {
                Shape.VariantArray => ("{\"Value\":", "{\"UaType\":24,\"Value\":[", int32, "]}", "}", depth),
                Shape.DataValue => ("{\"Value\":", "{\"UaType\":23,\"Value\":", int32, "}", "}", depth),
                Shape.ExtensionObjectVariant => (
                    "{\"Value\":",
                    "{\"UaType\":22,\"Value\":{\"UaTypeId\":\"i=88901\",\"Value\":",
                    int32,
                    "}}",
                    "}",
                    depth),
                Shape.ExtensionObjectChain => (
                    "{\"Value\":{\"UaType\":22,\"Value\":",
                    "{\"UaTypeId\":\"i=88911\",\"Child\":",
                    "null",
                    "}",
                    "}}",
                    depth + 1),
                _ => ("{\"Value\":", "{\"Children\":[", "{\"Children\":null}", "]}", "}", depth)
            };

            var builder = new StringBuilder(
                head.Length + core.Length + tail.Length + (levels * (open.Length + close.Length)));
            builder.Append(head);
            for (int ii = 0; ii < levels; ii++)
            {
                builder.Append(open);
            }
            builder.Append(core);
            for (int ii = 0; ii < levels; ii++)
            {
                builder.Append(close);
            }
            return builder.Append(tail).ToString();
        }

        /// <summary>
        /// Encodes the input for a decoder test on a large stack with a limit
        /// that allows its depth.
        /// </summary>
        private static object EncodeOnLargeStack(Codec codec, object graph)
        {
            object? result = null;
            ServiceMessageContext context = CreateContext(kUnboundedLimit);

            // the XmlEncoder applies MaxStringLength to XmlElement values.
            context.MaxStringLength = 0;
            ServiceResultException sre = RunOnThread(
                kBuilderStack,
                () => result = Encode(codec, graph, context));
            Assert.That(sre, Is.Null, sre?.ToString());
            return result!;
        }

        private static object Encode(Codec codec, object graph, ServiceMessageContext context)
        {
            switch (codec)
            {
                case Codec.Binary:
                {
                    using var encoder = new BinaryEncoder(context);
                    Write(encoder, graph);
                    return encoder.CloseAndReturnBuffer()!;
                }
                case Codec.Json:
                {
                    using var encoder = new JsonEncoder(context, JsonEncoderOptions.Verbose);
                    Write(encoder, graph);
                    return encoder.CloseAndReturnText();
                }
                default:
                {
                    // The XmlParser reads the document element as the field, so
                    // the Value element is the root of its input.
                    bool isRoot = codec == Codec.XmlParser;
                    var builder = new StringBuilder();
                    using (var writer = XmlWriter.Create(
                        builder,
                        new XmlWriterSettings { OmitXmlDeclaration = true }))
                    using (var encoder = new XmlEncoder(
                        new XmlQualifiedName(isRoot ? "Value" : "Root", Namespaces.OpcUaXsd),
                        writer,
                        context))
                    {
                        encoder.PushNamespace(Namespaces.OpcUaXsd);
                        Write(encoder, graph, (isRoot ? null : "Value")!);
                        encoder.PopNamespace();
                        encoder.Close();
                    }
                    return builder.ToString();
                }
            }
        }

        private static void Write(IEncoder encoder, object graph, string fieldName = "Value")
        {
            if (graph is Tree tree)
            {
                encoder.WriteEncodeable(fieldName, tree);
            }
            else
            {
                encoder.WriteVariant(fieldName, (Variant)graph);
            }
        }

        private static Variant Decode(Codec codec, Shape shape, object input, ServiceMessageContext context)
        {
            switch (codec)
            {
                case Codec.Binary:
                {
                    using var decoder = new BinaryDecoder((byte[])input, context);
                    return Read(decoder, shape);
                }
                case Codec.Json:
                {
                    using var decoder = new JsonDecoder((string)input, context);
                    return Read(decoder, shape);
                }
                case Codec.Xml:
                {
                    using var decoder = new XmlDecoder(
                        null,
                        XmlReader.Create(new StringReader((string)input)),
                        context);
                    decoder.PushNamespace(Namespaces.OpcUaXsd);
                    return Read(decoder, shape);
                }
                default:
                {
                    using var decoder = new XmlParser((string)input, context);
                    decoder.PushNamespace(Namespaces.OpcUaXsd);
                    return Read(decoder, shape);
                }
            }
        }

        private static Variant Read(IDecoder decoder, Shape shape)
        {
            if (shape == Shape.EncodeableTree)
            {
                decoder.ReadEncodeable<Tree>("Value");
                return default;
            }
            return decoder.ReadVariant("Value");
        }

        /// <summary>
        /// A structure with a Variant field.
        /// </summary>
        public sealed class Holder : IEncodeable
        {
            public Variant Value { get; set; }

            public ExpandedNodeId TypeId => new(88901, 0);
            public ExpandedNodeId BinaryEncodingId => new(88902, 0);
            public ExpandedNodeId XmlEncodingId => new(88903, 0);

            public void Encode(IEncoder encoder)
            {
                encoder.WriteVariant("Value", Value);
            }

            public void Decode(IDecoder decoder)
            {
                Value = decoder.ReadVariant("Value");
            }

            public bool IsEqual(IEncodeable? encodeable)
            {
                return ReferenceEquals(this, encodeable);
            }

            public object Clone()
            {
                return new Holder { Value = Value };
            }
        }

        /// <summary>
        /// A structure with an ExtensionObject field.
        /// </summary>
        public sealed class Nested : IEncodeable
        {
            public ExtensionObject Child { get; set; }

            public ExpandedNodeId TypeId => new(88911, 0);
            public ExpandedNodeId BinaryEncodingId => new(88912, 0);
            public ExpandedNodeId XmlEncodingId => new(88913, 0);

            public void Encode(IEncoder encoder)
            {
                encoder.WriteExtensionObject("Child", Child);
            }

            public void Decode(IDecoder decoder)
            {
                Child = decoder.ReadExtensionObject("Child");
            }

            public bool IsEqual(IEncodeable? encodeable)
            {
                return ReferenceEquals(this, encodeable);
            }

            public object Clone()
            {
                return new Nested { Child = Child };
            }
        }

        /// <summary>
        /// A structure with an array of itself.
        /// </summary>
        public sealed class Tree : IEncodeable
        {
            public ArrayOf<Tree> Children { get; set; }

            public ExpandedNodeId TypeId => new(88921, 0);
            public ExpandedNodeId BinaryEncodingId => new(88922, 0);
            public ExpandedNodeId XmlEncodingId => new(88923, 0);

            public void Encode(IEncoder encoder)
            {
                encoder.WriteEncodeableArray("Children", Children);
            }

            public void Decode(IDecoder decoder)
            {
                Children = decoder.ReadEncodeableArray<Tree>("Children");
            }

            public bool IsEqual(IEncodeable? encodeable)
            {
                return ReferenceEquals(this, encodeable);
            }

            public object Clone()
            {
                return new Tree { Children = Children };
            }
        }
    }
}
