// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Xml;
using NUnit.Framework;
using Opc.Ua.Encoders;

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
            Assert.That(RetainedSizeEncoder.Estimate(cycle[0]), Is.EqualTo(int.MaxValue));

            var info = new DiagnosticInfo();
            info.InnerDiagnosticInfo = info;
            var header = new Variant(new ExtensionObject(new ResponseHeader { ServiceDiagnostics = info }));
            Assert.That(RetainedSizeEncoder.Estimate(header), Is.EqualTo(int.MaxValue));

            Variant nested = Nest(100);
            Assert.That(RetainedSizeEncoder.Estimate(nested), Is.InRange(5_000, 20_000));
            Assert.That(RetainedSizeEncoder.Estimate(Nest(5_000)), Is.EqualTo(int.MaxValue));
            Assert.That(RetainedSizeEncoder.Estimate(nested), Is.LessThan(20_000), "The limit is not kept.");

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

#if NET8_0_OR_GREATER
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
