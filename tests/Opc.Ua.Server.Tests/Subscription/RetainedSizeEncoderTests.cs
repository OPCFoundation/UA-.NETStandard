// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Xml;
using NUnit.Framework;
using Opc.Ua.Encoders;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// The estimate of the memory held by a value is close to what the runtime reports.
    /// </summary>
    [TestFixture]
    [Category("Subscription")]
    public sealed class RetainedSizeEncoderTests
    {
        private static IEnumerable<TestCaseData> Values()
        {
            yield return Case("String", 10_011, i => new Variant(Text(i, 5000)));
            yield return Case("ByteString", 9_000, _ => new Variant(ByteString.From(new byte[9000])));
            yield return Case("LocalizedText", 12_053, i => new Variant(new LocalizedText(Text(i, 3000), Text(i, 3000))));
            yield return Case("LocalizedTextOnly", 6_006, i => new Variant(new LocalizedText(Text(i, 3000))));
            yield return Case("Translations", 728, i => new Variant(new LocalizedText("mul", Translations(i, 3))));
            yield return Case("ManyTranslations", 67_148, i => new Variant(new LocalizedText("mul", Translations(i, 500))));
            yield return Case("QualifiedName", 6_006, i => new Variant(new QualifiedName(Text(i, 3000), 1)));
            yield return Case("NodeId", 5_971, i => new Variant(new NodeId(Text(i, 3000), 1)));
            yield return Case("XmlElement", 6_040, i => new Variant(new XmlElement("<a>" + Text(i, 3000) + "</a>")));
            yield return Case("Int32Array", 12_032, _ => new Variant(new int[3000].ToArrayOf()));
            yield return Case("DoubleArray", 24_032, _ => new Variant(new double[3000].ToArrayOf()));
            yield return Case("ByteArray", 3_047, _ => new Variant(new byte[3000].ToArrayOf()));
            yield return Case("Matrix", 12_072, _ => new Variant(new int[3000].ToArrayOf().ToMatrix(30, 100)));
            yield return Case(
                "StringArray", 21_773,
                i => new Variant(Enumerable.Range(0, 300).Select(j => Text(i + j, 20)).ToArray().ToArrayOf()));
            yield return Case("NullStringArray", 23_952, _ => new Variant(new string[3000].ToArrayOf()));
            yield return Case(
                "LocalizedTextArray", 26_298,
                i => new Variant(
                    Enumerable.Range(0, 300).Select(j => new LocalizedText("en", Text(i + j, 20))).ToArray().ToArrayOf()));
            yield return Case(
                "VariantArray", 8_136,
                i => new Variant(
                    new Variant[] { new(Text(i, 2000)), new(new long[500].ToArrayOf()), new(1) }.ToArrayOf()));
            yield return Case(
                "Structure", 8_261,
                i => new Variant(new ExtensionObject(new Argument(Text(i, 2000), new NodeId(1), -1, Text(i, 2000)))));
            yield return Case(
                "StructureArray", 52_576,
                i => new Variant(Enumerable.Range(0, 200)
                    .Select(j => new ExtensionObject(new Argument(Text(i + j, 20), new NodeId(1), -1, Text(i, 20))))
                    .ToArray().ToArrayOf()));
            yield return Case(
                "UndecodedStructure", 5_060,
                _ => new Variant(new ExtensionObject(new ExpandedNodeId(9999u), ByteString.From(new byte[5000]))));

            yield return Case(
                "Decimal", 1_080,
                _ => new Variant(new ExtensionObject(new Decimal(BigInteger.Pow(2, 8000), 0))));
            yield return Case(
                "ViewOfArray", 40_048, _ => new Variant(new int[10_000].ToArrayOf().Slice(3, 1)));
            yield return Case(
                "ViewOfStrings", 201_000,
                i => new Variant(
                    Enumerable.Range(0, 100).Select(j => Text(i + j, 1000)).ToArray().ToArrayOf().Slice(1, 1)));
            yield return Case(
                "ViewsOfByteString", 20_200,
                _ =>
                {
                    ByteString bytes = ByteString.From(new byte[20_000]);
                    return new Variant(new ByteString[] { bytes.Slice(1), bytes.Slice(20_000) }.ToArrayOf());
                });
            yield return Case(
                "Symbols", 20_500,
                i => new Variant(
                    Enumerable.Range(0, 10).Select(j => new StatusCode(1, Text(i + j, 1000))).ToArray().ToArrayOf()));
            yield return Case(
                "EnumSymbols", 20_500,
                i => new Variant(
                    Enumerable.Range(0, 10).Select(j => new EnumValue(1, Text(i + j, 1000))).ToArray().ToArrayOf()));
            yield return Case(
                "BracketsInTranslation", 400_000,
                _ => new Variant(new LocalizedText("mul", "{\"t\":[[\"en\",\"\\\"" + new string('[', 100_000) + "\"]]}")));
            yield return Case(
                "FilteredTranslations", 210_000,
                i => new Variant(new LocalizedText(
                    "key", new Dictionary<string, string> { ["en"] = "a", ["de"] = Text(i, 100_000) })
                        .FilterByPreferredLocales(["mul", "de"])));
            yield return Case(
                "MergedTranslations", 210_000,
                i => new Variant(new LocalizedText("en", "a")
                    .WithTranslations(new Dictionary<string, string> { ["de"] = Text(i, 100_000) })));
            yield return Case(
                "TranslationKey", 20_300, i => new Variant(new LocalizedText(Text(i, 10_000), "en", "a")));
            yield return Case(
                "CopiedTranslations", 210_000,
                i => new Variant(new LocalizedText(
                    "key", new Dictionary<string, string> { ["en"] = "a", ["de"] = Text(i, 100_000) }).Copy()));
            yield return Case(
                "DecodedTranslations", 400_400,
                i => new Variant(new LocalizedText(
                    "key", "mul", "{\"t\":[[\"en\",\"a\"],[\"de\",\"" + Text(i, 100_000) + "\"]]}")));

            static TestCaseData Case(string name, int retained, Func<int, Variant> create)
            {
                return new TestCaseData(retained, create).SetArgDisplayNames(name);
            }
        }

        /// <summary>
        /// The estimate is close to the memory that a value takes.
        /// </summary>
        /// <param name="retained">The size of a value on the heap of a 64-bit process, measured
        /// with 200 values and nothing else running.</param>
        /// <param name="create">Creates a value.</param>
        [TestCaseSource(nameof(Values))]
        public void EstimateIsCloseToTheRetainedMemory(int retained, Func<int, Variant> create)
        {
            long estimate = RetainedSizeEncoder.Estimate(create(0));

            Assert.That((double)retained / estimate, Is.InRange(0.7, 1.1));
        }

        /// <summary>
        /// Values stored inline refer to nothing.
        /// </summary>
        [Test]
        public void InlineValuesHoldNothing()
        {
            Variant[] values = [Variant.Null, new(1), new(1.5), new(true), new(DateTimeUtc.Now), new(new NodeId(5))];
            Assert.That(values.Select(value => RetainedSizeEncoder.Estimate(value)), Is.All.Zero);
        }

        /// <summary>
        /// Values that contain themselves, or are nested deeper than any encoder accepts,
        /// do not fit in any budget.
        /// </summary>
        [Test]
        public void EndlessValuesHaveTheLargestSize()
        {
            var cycle = new Variant[2];
            cycle[0] = cycle[1] = new Variant(cycle.ToArrayOf());
            Assert.That(RetainedSizeEncoder.Estimate(cycle[0]), Is.LessThan(500), "One array, counted once.");
            cycle[0] = cycle[1] = new Variant(new Variant[] { new(cycle.ToArrayOf()) }.ToArrayOf());
            Assert.That(RetainedSizeEncoder.Estimate(cycle[0]), Is.EqualTo(RetainedSizeEncoder.kUnknownSize));

            var info = new DiagnosticInfo();
            info.InnerDiagnosticInfo = info;
            var header = new Variant(new ExtensionObject(new ResponseHeader { ServiceDiagnostics = info }));
            Assert.That(RetainedSizeEncoder.Estimate(header), Is.EqualTo(RetainedSizeEncoder.kUnknownSize));

            Variant nested = Nest(100);
            Assert.That(RetainedSizeEncoder.Estimate(nested), Is.InRange(5_000, 20_000));
            Assert.That(RetainedSizeEncoder.Estimate(Nest(5_000)), Is.EqualTo(RetainedSizeEncoder.kUnknownSize));
            Assert.That(RetainedSizeEncoder.Estimate(nested), Is.LessThan(20_000), "The limit is not kept.");

            // the same array is visited 2^40 times.
            var shared = new Variant(1);
            for (int ii = 0; ii < 40; ii++)
            {
                shared = new Variant(new Variant[] { shared, 1, shared }.ToArrayOf());
            }
            Assert.That(RetainedSizeEncoder.Estimate(shared), Is.EqualTo(RetainedSizeEncoder.kUnknownSize));

            static Variant Nest(int depth)
            {
                var value = new Variant(1);
                for (int ii = 0; ii < depth; ii++)
                {
                    value = new Variant(new Variant[] { value }.ToArrayOf());
                }
                return value;
            }
        }

        /// <summary>
        /// The fields of a structure are counted when they exist, and not created for it.
        /// </summary>
        [Test]
        public void FieldsOfAStructureAreNotCreated()
        {
            var type = new Structure(
                new XmlQualifiedName("Sample", "urn:sample"),
                new ExpandedNodeId(1u),
                new ExpandedNodeId(2u),
                new ExpandedNodeId(3u),
                new StructureDefinition
                {
                    BaseDataType = DataTypeIds.Structure,
                    StructureType = StructureType.Structure,
                    Fields = [new StructureField
                    {
                        Name = "Value",
                        DataType = DataTypeIds.String,
                        ValueRank = ValueRanks.Scalar
                    }]
                },
                new Dictionary<string, BuiltInType> { ["Value"] = BuiltInType.String });
            var value = (Structure)((IEncodeableType)type).CreateInstance();
            var variant = new Variant(new ExtensionObject(value));

            Assert.That(RetainedSizeEncoder.Estimate(variant), Is.LessThan(500));
            Assert.That(value.CreatedFields, Is.Null);

            value["Value"] = new Variant(Text(0, 10_000));
            Assert.That(RetainedSizeEncoder.Estimate(variant), Is.InRange(20_000, 20_500));
        }

        /// <summary>
        /// The dictionary of the application is shared by its texts.
        /// </summary>
        [Test]
        public void TranslationsOfTheApplicationAreNotCounted()
        {
            var text = new LocalizedText(
                "key", new Dictionary<string, string> { ["en"] = "a", ["de"] = Text(0, 100_000) });
            Assert.That(RetainedSizeEncoder.Estimate(new Variant(text)), Is.LessThan(1000));
        }

        private static IEnumerable<TestCaseData> Arguments()
        {
            const int length = 10_000;
            string text = Text(0, length);
            yield return Case("Null", 0, null);
            yield return Case("Number", 0, 5);
            yield return Case("Object", 0, new object());
            yield return Case("String", 2 * length, text);
            yield return Case("Variant", 2 * length, new Variant(text));
            yield return Case("LocalizedText", 2 * length, new LocalizedText(text));
            yield return Case("QualifiedName", 2 * length, new QualifiedName(text));
            yield return Case("NodeId", 2 * length, new NodeId(text, 1));
            yield return Case("ExpandedNodeId", 2 * length, new ExpandedNodeId(new NodeId(text, 0)));
            yield return Case("ByteString", length, ByteString.From(new byte[length]));
            yield return Case("ExtensionObject", 2 * length, new ExtensionObject(new Argument { Name = text }));
            yield return Case("Structure", 2 * length, new Argument { Name = text });
            yield return Case("Bytes", length, new byte[length]);
            yield return Case("Guids", 24 * length, new Guid[length]);
            yield return Case("Strings", 2 * length, new string[] { text });

            static TestCaseData Case(string name, int expected, object? argument)
            {
                return new TestCaseData(expected, argument).SetArgDisplayNames(name);
            }
        }

        /// <summary>
        /// The formatting arguments of a text are held with it.
        /// </summary>
        [TestCaseSource(nameof(Arguments))]
        public void ArgumentsOfATextAreCounted(int expected, object? argument)
        {
            var text = new LocalizedText("key", "en", "{0}", [argument!]);

            Assert.That(
                RetainedSizeEncoder.Estimate(new Variant(text)), Is.InRange(expected, expected + 500));
        }

        /// <summary>
        /// Arguments that contain the text they belong to do not end the process.
        /// </summary>
        [Test]
        public void ArgumentsThatContainThemselvesHaveTheLargestSize()
        {
            object[] arguments = [1];
            var text = new LocalizedText("key", "en", "{0}", arguments);
            arguments[0] = text;

            Assert.That(
                RetainedSizeEncoder.Estimate(new Variant(text)), Is.EqualTo(RetainedSizeEncoder.kUnknownSize));
        }

        /// <summary>
        /// A body kept as bytes counts with the object it was decoded to.
        /// </summary>
        [Test]
        public void DecodedBodyIsCountedWithItsBytes()
        {
            ServiceMessageContext context = ServiceMessageContext.Create(NUnitTelemetryContext.Create());
            context.DeferNotificationBodies = true;
            byte[] encoded;
            using (var encoder = new BinaryEncoder(context))
            {
                encoder.WriteExtensionObject(null, new ExtensionObject(new EventNotificationList
                {
                    Events = [new EventFieldList { EventFields = [new Variant(Text(0, 10_000))] }]
                }));
                encoded = encoder.CloseAndReturnBuffer()!;
            }
            using var decoder = new BinaryDecoder(encoded, context);
            ExtensionObject body = decoder.ReadExtensionObject(null);
            Assert.That(body.IsDeferred, Is.True);

            Assert.That(RetainedSizeEncoder.Estimate(new Variant(body)), Is.InRange(10_000, 11_000));
            Assert.That(body.DecodedDeferredBody, Is.Null, "The estimate does not decode the body.");
            Assert.That(body.TryGetValue(out EventNotificationList? _), Is.True);
            Assert.That(RetainedSizeEncoder.Estimate(new Variant(body)), Is.InRange(30_000, 31_500));
        }

#if NET8_0_OR_GREATER
        /// <summary>
        /// Comparing the fields of an event does not allocate once the thread has a set.
        /// </summary>
        [Test]
        public void ComparingViewsDoesNotAllocate()
        {
            ArrayOf<int> values = new int[1000].ToArrayOf();
            Variant[] views =
            [
                new Variant(values.Slice(1, 5)),
                new Variant(values.Slice(2, 5)),
                new Variant(values.ToMatrix(10, 100)),
                new Variant(new LocalizedText("en", Text(0, 1000)))
            ];
            long total = Measure();

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int ii = 0; ii < 100; ii++)
            {
                total += Measure();
            }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.That(total, Is.InRange(101 * 6000, 101 * 6500));
            Assert.That(allocated, Is.LessThan(100));

            long Measure()
            {
                using RetainedValues held = RetainedValues.Rent();
                long size = 0;
                foreach (Variant view in views)
                {
                    size += held.Add(view);
                }
                return size;
            }
        }

        [TestCaseSource(nameof(Values))]
        public void EstimateDoesNotAllocate(int _, Func<int, Variant> create)
        {
            Variant value = create(0);
            long total = RetainedSizeEncoder.Estimate(value);

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int ii = 0; ii < 100; ii++)
            {
                total += RetainedSizeEncoder.Estimate(value);
            }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.That(total, Is.Positive);
            Assert.That(allocated, Is.LessThan(100));
        }
#endif

        private static string Text(int seed, int length)
        {
            return new string((char)('a' + ((seed & 0xff) % 26)), length);
        }

        private static string Translations(int seed, int count)
        {
            return "{\"t\":[" + string.Join(
                ",", Enumerable.Range(0, count).Select(j => $"[\"{j + 1000}\",\"{(seed & 0xff) % 10}\"]")) + "]}";
        }
    }
}
