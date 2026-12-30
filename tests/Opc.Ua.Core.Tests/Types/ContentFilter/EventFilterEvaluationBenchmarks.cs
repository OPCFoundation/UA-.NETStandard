// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using BenchmarkDotNet.Attributes;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Core.Tests.Types.ContentFilter
{
    /// <summary>
    /// Measures the evaluation of typical event filter where clauses, the Like operator
    /// on typical patterns, and Variant equality and hashing on scalars and small arrays.
    /// Only public API is used, so the class can be built against older versions for
    /// paired comparisons.
    /// </summary>
    [TestFixture]
    [Category("Benchmark")]
    [MemoryDiagnoser]
    public class EventFilterEvaluationBenchmarks
    {
        [GlobalSetup]
        [OneTimeSetUp]
        public void Setup()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.CreateForBenchmarks();
            var namespaces = new NamespaceTable();
            m_context = new FilterContext(namespaces, new TypeTable(namespaces), telemetry);
            m_target = new EventTarget();

            // OfType(BaseEventType)
            m_ofType = Filter(Element(
                FilterOperator.OfType,
                new LiteralOperand(Variant.From(ObjectTypeIds.BaseEventType))));

            // Severity >= 500 And Like(Message, "%Boiler _%")
            m_severityAndLike = Filter(
                Element(FilterOperator.And, new ElementOperand(1), new ElementOperand(2)),
                Element(
                    FilterOperator.GreaterThanOrEqual,
                    Attribute(BrowseNames.Severity),
                    new LiteralOperand(Variant.From((ushort)500))),
                Element(
                    FilterOperator.Like,
                    Attribute(BrowseNames.Message),
                    new LiteralOperand(Variant.From("%Boiler _%"))));

            // Like(Message, "Temperature [a-z]% on Boiler%")
            m_likeList = Filter(Element(
                FilterOperator.Like,
                Attribute(BrowseNames.Message),
                new LiteralOperand(Variant.From("Temperature [a-z]% on Boiler%"))));

            // Like(SourceName, "Area1/%/Pump_")
            m_likePath = Filter(Element(
                FilterOperator.Like,
                Attribute(BrowseNames.SourceName),
                new LiteralOperand(Variant.From("Area1/%/Pump_"))));

            // Equals(EventType, literal) Or InList(Severity, 100, 500, 900)
            m_equalsOrInList = Filter(
                Element(FilterOperator.Or, new ElementOperand(1), new ElementOperand(2)),
                Element(
                    FilterOperator.Equals,
                    Attribute(BrowseNames.EventType),
                    new LiteralOperand(Variant.From(ObjectTypeIds.AuditEventType))),
                Element(
                    FilterOperator.InList,
                    Attribute(BrowseNames.Severity),
                    new LiteralOperand(Variant.From((ushort)100)),
                    new LiteralOperand(Variant.From((ushort)500)),
                    new LiteralOperand(Variant.From((ushort)900))));

            // operands that need an implicit conversion, which fails or succeeds.
            m_equalsNotANumber = Filter(Element(
                FilterOperator.Equals,
                Attribute(BrowseNames.SourceName),
                new LiteralOperand(Variant.From(12))));
            m_equalsNodeIdString = Filter(Element(
                FilterOperator.Equals,
                Attribute(BrowseNames.EventType),
                new LiteralOperand(Variant.From("i=2041"))));

            var notANumber = new FilterOperand[1001];
            notANumber[0] = Attribute(BrowseNames.Severity);
            var numbers = new FilterOperand[1001];
            numbers[0] = new LiteralOperand(Variant.From(new string('0', 10_000)));
            for (int ii = 1; ii < numbers.Length; ii++)
            {
                notANumber[ii] = new LiteralOperand(Variant.From("x" + ii));
                numbers[ii] = new LiteralOperand(Variant.From(ii));
            }
            m_inListNotANumber = Filter(Element(FilterOperator.InList, notANumber));
            m_inListLongString = Filter(Element(FilterOperator.InList, numbers));

            // a long array is compared with many short ones of other types.
            var arrays = new FilterOperand[1001];
            var texts = new string[10_000];
            for (int ii = 0; ii < texts.Length; ii++)
            {
                texts[ii] = "1";
            }
            arrays[0] = new LiteralOperand(Variant.From(texts));
            for (int ii = 1; ii < arrays.Length; ii++)
            {
                arrays[ii] = new LiteralOperand(ii % 2 == 0
                    ? Variant.From(new[] { ii })
                    : Variant.From(new double[] { ii }));
            }
            m_inListLongArray = Filter(Element(FilterOperator.InList, arrays));

            m_int = new Variant(42);
            m_int2 = new Variant(42);
            m_string = new Variant("Temperature high on Boiler 7");
            m_string2 = new Variant("Temperature high on Boiler 7");
            m_intArray = new Variant(s_oneToEight);
            m_intArray2 = new Variant((int[])s_oneToEight.Clone());
            m_variantArray = new Variant(new[] { new Variant(1), new Variant("a"), new Variant(2.5) });
            m_variantArray2 = new Variant(new[] { new Variant(1), new Variant("a"), new Variant(2.5) });
            m_dataValue = new Variant(new DataValue(new Variant(3.5)));
            m_dataValue2 = new Variant(new DataValue(new Variant(3.5)));
        }

        [Benchmark]
        [Test(ExpectedResult = true)]
        public bool WhereOfType()
        {
            return m_ofType.Evaluate(m_context, m_target);
        }

        [Benchmark]
        [Test(ExpectedResult = true)]
        public bool WhereSeverityAndLike()
        {
            return m_severityAndLike.Evaluate(m_context, m_target);
        }

        [Benchmark]
        [Test(ExpectedResult = false)]
        public bool WhereEqualsOrInList()
        {
            return m_equalsOrInList.Evaluate(m_context, m_target);
        }

        [Benchmark]
        [Test(ExpectedResult = false)]
        public bool EqualsStringThatIsNotANumber()
        {
            return m_equalsNotANumber.Evaluate(m_context, m_target);
        }

        [Benchmark]
        [Test(ExpectedResult = true)]
        public bool EqualsNodeIdAndString()
        {
            return m_equalsNodeIdString.Evaluate(m_context, m_target);
        }

        [Benchmark]
        [Test(ExpectedResult = false)]
        public bool InListOfStringsThatAreNotNumbers()
        {
            return m_inListNotANumber.Evaluate(m_context, m_target);
        }

        [Benchmark]
        [Test(ExpectedResult = false)]
        public bool InListOfNumbersForLongString()
        {
            return m_inListLongString.Evaluate(m_context, m_target);
        }

        [Benchmark]
        [Test(ExpectedResult = false)]
        public bool InListOfNumberArraysForLongStringArray()
        {
            return m_inListLongArray.Evaluate(m_context, m_target);
        }

        [Benchmark]
        [Test(ExpectedResult = true)]
        public bool LikeCharacterList()
        {
            return m_likeList.Evaluate(m_context, m_target);
        }

        [Benchmark]
        [Test(ExpectedResult = true)]
        public bool LikePath()
        {
            return m_likePath.Evaluate(m_context, m_target);
        }

        [Benchmark]
        [Test(ExpectedResult = true)]
        public bool VariantEqualsInt32()
        {
            return m_int.Equals(m_int2);
        }

        [Benchmark]
        [Test(ExpectedResult = true)]
        public bool VariantEqualsString()
        {
            return m_string.Equals(m_string2);
        }

        [Benchmark]
        [Test(ExpectedResult = true)]
        public bool VariantEqualsInt32Array()
        {
            return m_intArray.Equals(m_intArray2);
        }

        [Benchmark]
        [Test(ExpectedResult = true)]
        public bool VariantEqualsVariantArray()
        {
            return m_variantArray.Equals(m_variantArray2);
        }

        [Benchmark]
        [Test(ExpectedResult = true)]
        public bool VariantEqualsDataValue()
        {
            return m_dataValue.Equals(m_dataValue2);
        }

        [Benchmark]
        public int VariantHashVariantArray()
        {
            return m_variantArray.GetHashCode();
        }

        private static Ua.ContentFilter Filter(params ContentFilterElement[] elements)
        {
            var filter = new Ua.ContentFilter();
            foreach (ContentFilterElement element in elements)
            {
                filter.Elements = filter.Elements.AddItem(element);
            }
            return filter;
        }

        private static ContentFilterElement Element(FilterOperator op, params FilterOperand[] operands)
        {
            var element = new ContentFilterElement { FilterOperator = op };
            foreach (FilterOperand operand in operands)
            {
                element.FilterOperands = element.FilterOperands.AddItem(new ExtensionObject(operand));
            }
            return element;
        }

        private static SimpleAttributeOperand Attribute(string browseName)
        {
            return new SimpleAttributeOperand
            {
                TypeDefinitionId = ObjectTypeIds.BaseEventType,
                BrowsePath = [QualifiedName.From(browseName)],
                AttributeId = Attributes.Value
            };
        }

        /// <summary>
        /// An event with fixed field values.
        /// </summary>
        private sealed class EventTarget : IFilterTarget
        {
            public bool IsTypeOf(IFilterContext context, NodeId typeDefinitionId)
            {
                return typeDefinitionId == ObjectTypeIds.BaseEventType;
            }

            public Variant GetAttributeValue(
                IFilterContext context,
                NodeId typeDefinitionId,
                ArrayOf<QualifiedName> relativePath,
                uint attributeId,
                NumericRange indexRange)
            {
                return relativePath.Count != 1 ? Variant.Null : relativePath[0].Name switch
                {
                    BrowseNames.Severity => m_severity,
                    BrowseNames.Message => m_message,
                    BrowseNames.SourceName => m_sourceName,
                    BrowseNames.EventType => m_eventType,
                    _ => Variant.Null
                };
            }

            private readonly Variant m_severity = Variant.From((ushort)700);

            private readonly Variant m_message =
                Variant.From(new LocalizedText("Temperature high on Boiler 7"));

            private readonly Variant m_sourceName = Variant.From("Area1/Line3/Pump7");
            private readonly Variant m_eventType = Variant.From(ObjectTypeIds.BaseEventType);
        }

        private static readonly int[] s_oneToEight = [1, 2, 3, 4, 5, 6, 7, 8];
        private FilterContext m_context = null!;
        private EventTarget m_target = null!;
        private Ua.ContentFilter m_ofType = null!;
        private Ua.ContentFilter m_severityAndLike = null!;
        private Ua.ContentFilter m_likeList = null!;
        private Ua.ContentFilter m_likePath = null!;
        private Ua.ContentFilter m_equalsOrInList = null!;
        private Ua.ContentFilter m_equalsNotANumber = null!;
        private Ua.ContentFilter m_equalsNodeIdString = null!;
        private Ua.ContentFilter m_inListNotANumber = null!;
        private Ua.ContentFilter m_inListLongString = null!;
        private Ua.ContentFilter m_inListLongArray = null!;
        private Variant m_int;
        private Variant m_int2;
        private Variant m_string;
        private Variant m_string2;
        private Variant m_intArray;
        private Variant m_intArray2;
        private Variant m_variantArray;
        private Variant m_variantArray2;
        private Variant m_dataValue;
        private Variant m_dataValue2;
    }
}
