// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Core.Tests.Types.ContentFilter
{
    [TestFixture]
    [Category("ContentFilter")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public class FilterEvaluatorCoverageTests
    {
        private static readonly int[] s_twoIntegers = [1, 2];
        private static readonly DateTime s_date = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private IFilterContext m_context;
        private CoverageFilterTarget m_target;

        [SetUp]
        public void SetUp()
        {
            var namespaceTable = new NamespaceTable();
            var typeTable = new TypeTable(namespaceTable);
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            m_context = new FilterContext(namespaceTable, typeTable, telemetry);
            m_target = new CoverageFilterTarget();
        }

        [Test]
        public void AndFalseLeftShortCircuitsToFalse()
        {
            ContentFilterElement element = Element(
                FilterOperator.And,
                new LiteralOperand(Variant.From(false)),
                new LiteralOperand(Variant.Null));
            Assert.That(Filter(element).Evaluate(m_context, m_target), Is.False);
        }

        [Test]
        public void AndNullLeftWithTrueRightIsNullAndYieldsFalse()
        {
            ContentFilterElement element = Element(
                FilterOperator.And,
                new LiteralOperand(Variant.Null),
                new LiteralOperand(Variant.From(true)));
            Assert.That(Filter(element).Evaluate(m_context, m_target), Is.False);
        }

        [Test]
        public void AndNullLeftWithFalseRightYieldsFalse()
        {
            ContentFilterElement element = Element(
                FilterOperator.And,
                new LiteralOperand(Variant.Null),
                new LiteralOperand(Variant.From(false)));
            Assert.That(Filter(element).Evaluate(m_context, m_target), Is.False);
        }

        [Test]
        public void AndTrueLeftWithNullRightIsNullAndYieldsFalse()
        {
            ContentFilterElement element = Element(
                FilterOperator.And,
                new LiteralOperand(Variant.From(true)),
                new LiteralOperand(Variant.Null));
            Assert.That(Filter(element).Evaluate(m_context, m_target), Is.False);
        }

        [Test]
        public void OrTrueLeftShortCircuitsToTrue()
        {
            ContentFilterElement element = Element(
                FilterOperator.Or,
                new LiteralOperand(Variant.From(true)),
                new LiteralOperand(Variant.Null));
            Assert.That(Filter(element).Evaluate(m_context, m_target), Is.True);
        }

        [Test]
        public void OrNullLeftWithFalseRightIsNullAndYieldsFalse()
        {
            ContentFilterElement element = Element(
                FilterOperator.Or,
                new LiteralOperand(Variant.Null),
                new LiteralOperand(Variant.From(false)));
            Assert.That(Filter(element).Evaluate(m_context, m_target), Is.False);
        }

        [Test]
        public void OrNullLeftWithTrueRightYieldsTrue()
        {
            ContentFilterElement element = Element(
                FilterOperator.Or,
                new LiteralOperand(Variant.Null),
                new LiteralOperand(Variant.From(true)));
            Assert.That(Filter(element).Evaluate(m_context, m_target), Is.True);
        }

        [Test]
        public void OrFalseLeftWithNullRightIsNullAndYieldsFalse()
        {
            ContentFilterElement element = Element(
                FilterOperator.Or,
                new LiteralOperand(Variant.From(false)),
                new LiteralOperand(Variant.Null));
            Assert.That(Filter(element).Evaluate(m_context, m_target), Is.False);
        }

        [Test]
        public void NotNullOperandIsNullAndYieldsFalse()
        {
            ContentFilterElement element = Element(
                FilterOperator.Not,
                new LiteralOperand(Variant.Null));
            Assert.That(Filter(element).Evaluate(m_context, m_target), Is.False);
        }

        [Test]
        public void GreaterThanWithIncomparableTypesYieldsFalse()
        {
            Assert.That(
                BinaryFilter(FilterOperator.GreaterThan, Variant.From("abc"), Variant.From(42))
                    .Evaluate(m_context, m_target),
                Is.False);
        }

        [Test]
        public void GreaterThanOrEqualWithIncomparableTypesYieldsFalse()
        {
            Assert.That(
                BinaryFilter(FilterOperator.GreaterThanOrEqual, Variant.From("abc"), Variant.From(42))
                    .Evaluate(m_context, m_target),
                Is.False);
        }

        [Test]
        public void LessThanWithIncomparableTypesYieldsFalse()
        {
            Assert.That(
                BinaryFilter(FilterOperator.LessThan, Variant.From("abc"), Variant.From(42))
                    .Evaluate(m_context, m_target),
                Is.False);
        }

        [Test]
        public void LessThanOrEqualWithIncomparableTypesYieldsFalse()
        {
            Assert.That(
                BinaryFilter(FilterOperator.LessThanOrEqual, Variant.From("abc"), Variant.From(42))
                    .Evaluate(m_context, m_target),
                Is.False);
        }

        [Test]
        public void BetweenValueBelowMinYieldsFalse()
        {
            ContentFilterElement element = Element(
                FilterOperator.Between,
                new LiteralOperand(Variant.From(0)),
                new LiteralOperand(Variant.From(1)),
                new LiteralOperand(Variant.From(10)));
            Assert.That(Filter(element).Evaluate(m_context, m_target), Is.False);
        }

        [Test]
        public void BetweenValueAtLowerBoundaryYieldsTrue()
        {
            ContentFilterElement element = Element(
                FilterOperator.Between,
                new LiteralOperand(Variant.From(1)),
                new LiteralOperand(Variant.From(1)),
                new LiteralOperand(Variant.From(10)));
            Assert.That(Filter(element).Evaluate(m_context, m_target), Is.True);
        }

        [Test]
        public void BetweenValueAtUpperBoundaryYieldsTrue()
        {
            ContentFilterElement element = Element(
                FilterOperator.Between,
                new LiteralOperand(Variant.From(10)),
                new LiteralOperand(Variant.From(1)),
                new LiteralOperand(Variant.From(10)));
            Assert.That(Filter(element).Evaluate(m_context, m_target), Is.True);
        }

        [Test]
        public void BetweenWithIncomparableMinYieldsFalse()
        {
            ContentFilterElement element = Element(
                FilterOperator.Between,
                new LiteralOperand(Variant.From("abc")),
                new LiteralOperand(Variant.From(1)),
                new LiteralOperand(Variant.From(10)));
            Assert.That(Filter(element).Evaluate(m_context, m_target), Is.False);
        }

        [Test]
        public void BetweenWithIncomparableMaxYieldsFalse()
        {
            ContentFilterElement element = Element(
                FilterOperator.Between,
                new LiteralOperand(Variant.From("m")),
                new LiteralOperand(Variant.From("a")),
                new LiteralOperand(Variant.From(10)));
            Assert.That(Filter(element).Evaluate(m_context, m_target), Is.False);
        }

        [Test]
        public void InListWithStringMemberYieldsTrue()
        {
            ContentFilterElement element = Element(
                FilterOperator.InList,
                new LiteralOperand(Variant.From("b")),
                new LiteralOperand(Variant.From("b")),
                new LiteralOperand(Variant.From("c")));
            Assert.That(Filter(element).Evaluate(m_context, m_target), Is.True);
        }

        /// <summary>
        /// Verifies a leading string mismatch does not prevent InList from finding a later matching operand.
        /// </summary>
        [Test]
        public void InListWithStringMemberAfterLeadingMismatchYieldsTrue()
        {
            // A leading mismatch only rules out that operand; the remaining
            // list entries are still compared.
            ContentFilterElement element = Element(
                FilterOperator.InList,
                new LiteralOperand(Variant.From("x")),
                new LiteralOperand(Variant.From("a")),
                new LiteralOperand(Variant.From("x")));
            Assert.That(Filter(element).Evaluate(m_context, m_target), Is.True);
        }

        [Test]
        public void InListWithStringNonMemberYieldsFalse()
        {
            ContentFilterElement element = Element(
                FilterOperator.InList,
                new LiteralOperand(Variant.From("x")),
                new LiteralOperand(Variant.From("a")),
                new LiteralOperand(Variant.From("b")));
            Assert.That(Filter(element).Evaluate(m_context, m_target), Is.False);
        }

        /// <summary>
        /// Verifies InList evaluates every string operand position.
        /// </summary>
        [TestCase("a")]
        [TestCase("b")]
        [TestCase("c")]
        public void InListMatchesEveryStringOperandPosition(string value)
        {
            ContentFilterElement element = Element(
                FilterOperator.InList,
                new LiteralOperand(Variant.From(value)),
                new LiteralOperand(Variant.From("a")),
                new LiteralOperand(Variant.From("b")),
                new LiteralOperand(Variant.From("c")));
            Assert.That(Filter(element).Evaluate(m_context, m_target), Is.True);
        }

        [Test]
        public void LikeWithLocalizedTextOperandsMatches()
        {
            ContentFilterElement element = Element(
                FilterOperator.Like,
                new LiteralOperand(Variant.From(new LocalizedText("Hello World"))),
                new LiteralOperand(Variant.From(new LocalizedText("Hello%"))));
            Assert.That(Filter(element).Evaluate(m_context, m_target), Is.True);
        }

        [Test]
        public void LikeWithNullOperandYieldsFalse()
        {
            ContentFilterElement element = Element(
                FilterOperator.Like,
                new LiteralOperand(Variant.Null),
                new LiteralOperand(Variant.From("abc")));
            Assert.That(Filter(element).Evaluate(m_context, m_target), Is.False);
        }

        /// <summary>
        /// A Like element whose match takes more than <see cref="Ua.ContentFilter.MaxLikeMatchSteps"/>
        /// steps evaluates to NULL, so it does not turn into TRUE when negated.
        /// </summary>
        [Test]
        public void LikeBeyondTheMatchStepBudgetIsNull()
        {
            // about 20000 x 1000 steps: every wildcard position is retried.
            ContentFilterElement like = Element(
                FilterOperator.Like,
                new LiteralOperand(Variant.From(new string('a', 20000))),
                new LiteralOperand(Variant.From("%" + new string('a', 1000) + "b")));
            Assert.That(
                Filter(Element(FilterOperator.IsNull, new ElementOperand(1)), like)
                    .Evaluate(m_context, m_target),
                Is.True);
            Assert.That(
                Filter(Element(FilterOperator.Not, new ElementOperand(1)), like)
                    .Evaluate(m_context, m_target),
                Is.False);
        }

        /// <summary>
        /// The Like elements of one evaluation share the match step budget: elements that
        /// fit it together are evaluated, and the ones beyond it are NULL.
        /// </summary>
        [TestCase(3, true)]
        [TestCase(5, false)]
        public void LikeElementsOfOneEvaluationShareTheMatchStepBudget(int likeCount, bool expected)
        {
            // Not(Or(Like, Or(Like, ...))) with about 300000 steps per Like element.
            string target = new('a', 3000);
            string pattern = "%" + new string('a', 100) + "b";
            var elements = new List<ContentFilterElement>
            {
                Element(FilterOperator.Not, new ElementOperand(1))
            };
            for (int ii = 0; ii < likeCount - 1; ii++)
            {
                uint or = (uint)elements.Count;
                elements.Add(Element(
                    FilterOperator.Or,
                    new ElementOperand(or + 1),
                    new ElementOperand(or + 2)));
                elements.Add(Element(
                    FilterOperator.Like,
                    new LiteralOperand(Variant.From(target)),
                    new LiteralOperand(Variant.From(pattern))));
            }
            elements.Add(Element(
                FilterOperator.Like,
                new LiteralOperand(Variant.From(target)),
                new LiteralOperand(Variant.From(pattern))));

            Ua.ContentFilter filter = Filter([.. elements]);
            Assert.That(filter.Evaluate(m_context, m_target), Is.EqualTo(expected));

            // the budget is per evaluation.
            Assert.That(filter.Evaluate(m_context, m_target), Is.EqualTo(expected));
        }

        /// <summary>
        /// A literal Like pattern is parsed once and kept by its operand; evaluating the
        /// filter again, for the same or another target, gives the same results.
        /// </summary>
        [TestCase("Hello World", true)]
        [TestCase("Hallo World", true)]
        [TestCase("Hello world", false)]
        public void LikeWithLiteralPatternGivesTheSameResultOnEveryEvaluation(string text, bool expected)
        {
            var pattern = new LiteralOperand(Variant.From("H_llo [A-Z]%"));
            Ua.ContentFilter filter = Filter(Element(
                FilterOperator.Like,
                new LiteralOperand(Variant.From(text)),
                pattern));
            for (int ii = 0; ii < 3; ii++)
            {
                Assert.That(filter.Evaluate(m_context, m_target), Is.EqualTo(expected));
            }
        }

        [Test]
        public void CastWithNullValueYieldsFalse()
        {
            ContentFilterElement element = Element(
                FilterOperator.Cast,
                new LiteralOperand(Variant.Null),
                new LiteralOperand(Variant.From(NodeId.Parse("i=1"))));
            Assert.That(Filter(element).Evaluate(m_context, m_target), Is.False);
        }

        [Test]
        public void CastWithNonNodeIdDataTypeYieldsFalse()
        {
            ContentFilterElement element = Element(
                FilterOperator.Cast,
                new LiteralOperand(Variant.From(1)),
                new LiteralOperand(Variant.From(42)));
            Assert.That(Filter(element).Evaluate(m_context, m_target), Is.False);
        }

        [Test]
        public void CastToUnknownDataTypeYieldsFalse()
        {
            ContentFilterElement element = Element(
                FilterOperator.Cast,
                new LiteralOperand(Variant.From(1)),
                new LiteralOperand(Variant.From(NodeId.Parse("i=9999"))));
            Assert.That(Filter(element).Evaluate(m_context, m_target), Is.False);
        }

        [Test]
        public void CastIntegerToBooleanYieldsTrue()
        {
            ContentFilterElement element = Element(
                FilterOperator.Cast,
                new LiteralOperand(Variant.From(1)),
                new LiteralOperand(Variant.From(NodeId.Parse("i=1"))));
            Assert.That(Filter(element).Evaluate(m_context, m_target), Is.True);
        }

        [Test]
        public void BitwiseAndProducesMaskedValue()
        {
            ContentFilterElement equals = Element(
                FilterOperator.Equals,
                new ElementOperand(1),
                new LiteralOperand(Variant.From(0x0F)));
            ContentFilterElement bitwise = Element(
                FilterOperator.BitwiseAnd,
                new LiteralOperand(Variant.From(0xFF)),
                new LiteralOperand(Variant.From(0x0F)));
            Assert.That(Filter(equals, bitwise).Evaluate(m_context, m_target), Is.True);
        }

        [Test]
        public void BitwiseOrProducesCombinedValue()
        {
            ContentFilterElement equals = Element(
                FilterOperator.Equals,
                new ElementOperand(1),
                new LiteralOperand(Variant.From(0xFF)));
            ContentFilterElement bitwise = Element(
                FilterOperator.BitwiseOr,
                new LiteralOperand(Variant.From(0xF0)),
                new LiteralOperand(Variant.From(0x0F)));
            Assert.That(Filter(equals, bitwise).Evaluate(m_context, m_target), Is.True);
        }

        /// <summary>
        /// OPC 10000-4 7.7.3: an element with a NULL operand evaluates to NULL
        /// (not to an ordered comparison with NULL sorted first).
        /// </summary>
        [TestCase(FilterOperator.Equals, true, true)]
        [TestCase(FilterOperator.Equals, true, false)]
        [TestCase(FilterOperator.GreaterThan, true, false)]
        [TestCase(FilterOperator.GreaterThan, false, true)]
        [TestCase(FilterOperator.GreaterThanOrEqual, true, false)]
        [TestCase(FilterOperator.GreaterThanOrEqual, false, true)]
        [TestCase(FilterOperator.LessThan, true, false)]
        [TestCase(FilterOperator.LessThan, false, true)]
        [TestCase(FilterOperator.LessThanOrEqual, true, false)]
        [TestCase(FilterOperator.LessThanOrEqual, false, true)]
        public void RelationalOperatorWithNullOperandIsNull(
            FilterOperator op,
            bool lhsNull,
            bool rhsNull)
        {
            Variant lhs = lhsNull ? Variant.Null : Variant.From(100.0);
            Variant rhs = rhsNull ? Variant.Null : Variant.From(100.0);
            ContentFilterElement compare = Element(
                op,
                new LiteralOperand(lhs),
                new LiteralOperand(rhs));

            // the element result itself is NULL, so it neither passes nor
            // turns into TRUE when negated.
            Assert.That(BinaryFilter(op, lhs, rhs).Evaluate(m_context, m_target), Is.False);
            Assert.That(
                Filter(Element(FilterOperator.IsNull, new ElementOperand(1)), compare)
                    .Evaluate(m_context, m_target),
                Is.True);
            Assert.That(
                Filter(Element(FilterOperator.Not, new ElementOperand(1)), compare)
                    .Evaluate(m_context, m_target),
                Is.False);
        }

        [Test]
        public void LessThanMissingFieldDoesNotPassFilter()
        {
            // A field missing from the event resolves to NULL; NULL < 100 must
            // not be TRUE.
            Assert.That(
                BinaryFilter(FilterOperator.LessThan, Variant.Null, Variant.From(100.0))
                    .Evaluate(m_context, m_target),
                Is.False);
        }

        [TestCase(true, false, false)]
        [TestCase(false, true, false)]
        [TestCase(false, false, true)]
        public void BetweenWithNullOperandIsNull(bool valueNull, bool minNull, bool maxNull)
        {
            ContentFilterElement between = Element(
                FilterOperator.Between,
                new LiteralOperand(valueNull ? Variant.Null : Variant.From(5)),
                new LiteralOperand(minNull ? Variant.Null : Variant.From(1)),
                new LiteralOperand(maxNull ? Variant.Null : Variant.From(10)));
            Assert.That(Filter(between).Evaluate(m_context, m_target), Is.False);
            Assert.That(
                Filter(Element(FilterOperator.IsNull, new ElementOperand(1)), between)
                    .Evaluate(m_context, m_target),
                Is.True);
        }

        [Test]
        public void InListWithNullValueIsNull()
        {
            ContentFilterElement inList = Element(
                FilterOperator.InList,
                new LiteralOperand(Variant.Null),
                new LiteralOperand(Variant.Null),
                new LiteralOperand(Variant.From(1)));
            Assert.That(
                Filter(Element(FilterOperator.IsNull, new ElementOperand(1)), inList)
                    .Evaluate(m_context, m_target),
                Is.True);
        }

        [Test]
        public void InListWithNullEntryAndNoMatchIsNull()
        {
            ContentFilterElement inList = Element(
                FilterOperator.InList,
                new LiteralOperand(Variant.From(1)),
                new LiteralOperand(Variant.Null),
                new LiteralOperand(Variant.From(2)));
            Assert.That(
                Filter(Element(FilterOperator.IsNull, new ElementOperand(1)), inList)
                    .Evaluate(m_context, m_target),
                Is.True);
        }

        [Test]
        public void InListWithNullEntryAndMatchYieldsTrue()
        {
            ContentFilterElement inList = Element(
                FilterOperator.InList,
                new LiteralOperand(Variant.From(1)),
                new LiteralOperand(Variant.Null),
                new LiteralOperand(Variant.From(1)));
            Assert.That(Filter(inList).Evaluate(m_context, m_target), Is.True);
        }

        /// <summary>
        /// A String-typed operand holding a null string (e.g. a decoded
        /// string of length -1) is NULL and must not throw.
        /// </summary>
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public void EqualsWithNullStringOperandIsNull(bool lhsNull, bool rhsNull)
        {
            ContentFilterElement equals = Element(
                FilterOperator.Equals,
                new LiteralOperand(lhsNull ? Variant.From((string)null!) : Variant.From("a")),
                new LiteralOperand(rhsNull ? Variant.From((string)null!) : Variant.From("a")));
            Assert.That(Filter(equals).Evaluate(m_context, m_target), Is.False);
            Assert.That(
                Filter(Element(FilterOperator.IsNull, new ElementOperand(1)), equals)
                    .Evaluate(m_context, m_target),
                Is.True);
        }

        [Test]
        public void InListWithNullStringValueIsNull()
        {
            ContentFilterElement inList = Element(
                FilterOperator.InList,
                new LiteralOperand(Variant.From((string)null!)),
                new LiteralOperand(Variant.From("a")));
            Assert.That(
                Filter(Element(FilterOperator.IsNull, new ElementOperand(1)), inList)
                    .Evaluate(m_context, m_target),
                Is.True);
        }

        [Test]
        public void InListWithNullStringEntryAndNoMatchIsNull()
        {
            ContentFilterElement inList = Element(
                FilterOperator.InList,
                new LiteralOperand(Variant.From("a")),
                new LiteralOperand(Variant.From((string)null!)),
                new LiteralOperand(Variant.From("b")));
            Assert.That(
                Filter(Element(FilterOperator.IsNull, new ElementOperand(1)), inList)
                    .Evaluate(m_context, m_target),
                Is.True);
        }

        /// <summary>
        /// OPC 10000-4 7.7.3 IsNull: a String-typed Variant holding a null
        /// string is a null value, like it is for every other operator.
        /// </summary>
        [Test]
        public void IsNullWithNullStringOperandYieldsTrue()
        {
            Assert.That(
                Filter(Element(FilterOperator.IsNull, new LiteralOperand(Variant.From((string)null!))))
                    .Evaluate(m_context, m_target),
                Is.True);
            Assert.That(
                Filter(Element(FilterOperator.IsNull, new LiteralOperand(Variant.From(string.Empty))))
                    .Evaluate(m_context, m_target),
                Is.False);
        }

        /// <summary>
        /// OPC 10000-4 7.7.3: a NULL Like operand makes the element NULL, so
        /// it does not turn into TRUE when negated.
        /// </summary>
        [TestCase(true, false)]
        [TestCase(false, true)]
        public void LikeWithNullStringOperandIsNull(bool lhsNull, bool rhsNull)
        {
            ContentFilterElement like = Element(
                FilterOperator.Like,
                new LiteralOperand(lhsNull ? Variant.From((string)null!) : Variant.From("abc")),
                new LiteralOperand(rhsNull ? Variant.From((string)null!) : Variant.From("a%")));
            Assert.That(
                Filter(Element(FilterOperator.IsNull, new ElementOperand(1)), like)
                    .Evaluate(m_context, m_target),
                Is.True);
            Assert.That(
                Filter(Element(FilterOperator.Not, new ElementOperand(1)), like)
                    .Evaluate(m_context, m_target),
                Is.False);
        }

        /// <summary>
        /// OPC 10000-4 7.7.3 Table 121 marks these conversions X, so Cast is
        /// NULL even though the general-purpose Variant converters support them.
        /// </summary>
        [TestCase(BuiltInType.StatusCode, BuiltInType.String)]
        [TestCase(BuiltInType.String, BuiltInType.StatusCode)]
        [TestCase(BuiltInType.String, BuiltInType.XmlElement)]
        [TestCase(BuiltInType.String, BuiltInType.ByteString)]
        [TestCase(BuiltInType.XmlElement, BuiltInType.String)]
        [TestCase(BuiltInType.ExtensionObject, BuiltInType.String)]
        public void CastNotInTable121IsNull(BuiltInType sourceType, BuiltInType targetType)
        {
            Variant value = sourceType switch
            {
                BuiltInType.StatusCode => new Variant(new StatusCode(0x80000000u)),
                BuiltInType.String => Variant.From("0A0B"),
                BuiltInType.XmlElement => new Variant(XmlElement.From("<a>1</a>")),
                _ => new Variant(new ExtensionObject(new Argument { Name = "x" }))
            };
            Assert.That(value.TypeInfo.BuiltInType, Is.EqualTo(sourceType));
            ContentFilterElement cast = Element(
                FilterOperator.Cast,
                new LiteralOperand(value),
                new LiteralOperand(Variant.From(new NodeId((uint)targetType))));
            Assert.That(
                Filter(Element(FilterOperator.IsNull, new ElementOperand(1)), cast)
                    .Evaluate(m_context, m_target),
                Is.True);
        }

        /// <summary>
        /// OPC 10000-4 7.7.3 Table 121: QualifiedName converts implicitly to
        /// LocalizedText.
        /// </summary>
        [Test]
        public void CastQualifiedNameToLocalizedTextUsesName()
        {
            ContentFilterElement equals = Element(
                FilterOperator.Equals,
                new ElementOperand(1),
                new LiteralOperand(Variant.From(new LocalizedText("Name"))));
            ContentFilterElement cast = Element(
                FilterOperator.Cast,
                new LiteralOperand(Variant.From(new QualifiedName("Name", 2))),
                new LiteralOperand(Variant.From(DataTypeIds.LocalizedText)));
            Assert.That(Filter(equals, cast).Evaluate(m_context, m_target), Is.True);
        }

        [Test]
        public void CastWithNullStringOperandIsNull()
        {
            ContentFilterElement cast = Element(
                FilterOperator.Cast,
                new LiteralOperand(Variant.From((string)null!)),
                new LiteralOperand(Variant.From(DataTypeIds.String)));
            Assert.That(
                Filter(Element(FilterOperator.IsNull, new ElementOperand(1)), cast)
                    .Evaluate(m_context, m_target),
                Is.True);
        }

        [Test]
        public void OrNullStringCompareWithTrueRightYieldsTrue()
        {
            ContentFilterElement equals = Element(
                FilterOperator.Equals,
                new LiteralOperand(Variant.From((string)null!)),
                new LiteralOperand(Variant.From("a")));
            Assert.That(
                Filter(
                    Element(
                        FilterOperator.Or,
                        new ElementOperand(1),
                        new LiteralOperand(Variant.From(true))),
                    equals)
                    .Evaluate(m_context, m_target),
                Is.True);
        }

        /// <summary>
        /// OPC 10000-4 7.7.3 Tables 121 and 122: operands of different types are
        /// implicitly converted to the type with the higher precedence.
        /// </summary>
        [Test]
        public void ComparisonImplicitlyConvertsOperandsToCommonType()
        {
            var guid = new Uuid("72962b91-fa75-4ae6-8d28-b404dc7daf63");
            var nodeId = new NodeId("Name", 2);
            (Variant Lhs, Variant Rhs, bool IsEqual)[] cases =
            [
                (Variant.From("12"), Variant.From(12), true),
                (Variant.From("1.5"), Variant.From(1.5), true),
                (Variant.From("13"), Variant.From(12), false),
                (Variant.From("abc"), Variant.From(12), false),
                (Variant.From("300"), Variant.From((byte)44), false),
                (Variant.From(true), Variant.From(1u), true),
                (Variant.From(true), Variant.From(2u), false),
                (Variant.From("TRUE"), Variant.From(true), true),
                (Variant.From("0"), Variant.From(false), true),
                (Variant.From("yes"), Variant.From(true), false),
                (Variant.From(guid.ToString()), Variant.From(guid), true),
                (Variant.From(nodeId), Variant.From(nodeId.ToString()), true),
                (Variant.From(nodeId), Variant.From(new ExpandedNodeId(nodeId)), true),
                (Variant.From(new QualifiedName("Name", 2)), Variant.From("Name"), true),
                (Variant.From(new QualifiedName("Name", 2)), Variant.From(new LocalizedText("Name")), true),
                (Variant.From(new LocalizedText("en", "Name")), Variant.From("Name"), true),
                (Variant.From((ushort)0x8001), Variant.From(new StatusCode(0x80010000)), true),
                // only an explicit conversion, or none.
                (Variant.From(0x80010000u), Variant.From(new StatusCode(0x80010000)), false),
                (Variant.From("2026-01-01T00:00:00Z"), Variant.From((DateTimeUtc)s_date), false),
                (Variant.From(guid.ToByteString()), Variant.From(guid), false)
            ];
            foreach ((Variant lhs, Variant rhs, bool isEqual) in cases)
            {
                foreach (FilterOperator op in new[] { FilterOperator.Equals, FilterOperator.InList })
                {
                    Assert.That(Evaluate(op, lhs, rhs), Is.EqualTo(isEqual), $"{op} {lhs} {rhs}");
                    Assert.That(Evaluate(op, rhs, lhs), Is.EqualTo(isEqual), $"{op} {rhs} {lhs}");
                }
            }

            bool Evaluate(FilterOperator op, Variant lhs, Variant rhs)
            {
                return Filter(Element(op, new LiteralOperand(lhs), new LiteralOperand(rhs)))
                    .Evaluate(m_context, m_target);
            }
        }

        /// <summary>
        /// OPC 10000-4 7.7.3: the ordering operators convert a Boolean and a String to the
        /// type of the number they are compared with; a failing conversion is FALSE.
        /// </summary>
        [TestCase(FilterOperator.GreaterThan, "10", 9, true)]
        [TestCase(FilterOperator.GreaterThan, "10", 10, false)]
        [TestCase(FilterOperator.GreaterThanOrEqual, "10", 10, true)]
        [TestCase(FilterOperator.LessThan, "9", 10, true)]
        [TestCase(FilterOperator.LessThanOrEqual, "10", 10, true)]
        [TestCase(FilterOperator.LessThanOrEqual, "abc", 10, false)]
        [TestCase(FilterOperator.GreaterThanOrEqual, "abc", 10, false)]
        [TestCase(FilterOperator.GreaterThan, true, 0, true)]
        [TestCase(FilterOperator.LessThan, true, 0, false)]
        public void OrderingImplicitlyConvertsOperandToNumber(
            FilterOperator op,
            object lhs,
            int rhs,
            bool expected)
        {
            Variant value = lhs is bool b ? Variant.From(b) : Variant.From((string)lhs);
            Assert.That(
                Filter(Element(op, new LiteralOperand(value), new LiteralOperand(Variant.From(rhs))))
                    .Evaluate(m_context, m_target),
                Is.EqualTo(expected));
        }

        [TestCase("10", true)]
        [TestCase("12", false)]
        [TestCase("abc", false)]
        public void BetweenImplicitlyConvertsStringToNumber(string value, bool expected)
        {
            Assert.That(
                Filter(Element(
                    FilterOperator.Between,
                    new LiteralOperand(Variant.From(value)),
                    new LiteralOperand(Variant.From(9)),
                    new LiteralOperand(Variant.From(11.0))))
                    .Evaluate(m_context, m_target),
                Is.EqualTo(expected));
        }

        /// <summary>
        /// OPC 10000-4 7.7.3: the three operands of Between are converted to one common type,
        /// the one with the highest precedence, whichever operand has it.
        /// </summary>
        [Test]
        public void BetweenConvertsAllOperandsToOneCommonType()
        {
            (Variant Value, Variant Min, Variant Max, bool Expected)[] cases =
            [
                (Variant.From("9.5"), Variant.From(9), Variant.From(11.0), true),
                (Variant.From("9.5"), Variant.From(9.0), Variant.From(11), true),
                (Variant.From("9.5"), Variant.From(9), Variant.From(11), false),
                (Variant.From("8.5"), Variant.From(9), Variant.From(11.0), false),
                (Variant.From("9.5"), Variant.From(9f), Variant.From((byte)11), true),
                (Variant.From("10"), Variant.From("9"), Variant.From(11), true),
                (Variant.From(10.0), Variant.From("9.5"), Variant.From("10.5"), true),
                (Variant.From(10), Variant.From("9"), Variant.From("text"), false),
                (Variant.From("300"), Variant.From((byte)1), Variant.From((ushort)400), true),
                (Variant.From("-5"), Variant.From((sbyte)-10), Variant.From((short)5), true),
                (Variant.From("70000"), Variant.From((ushort)1), Variant.From(80000u), true),
                (Variant.From("5000000000"), Variant.From(1u), Variant.From(6000000000UL), true),
                (Variant.From("-5"), Variant.From(-10L), Variant.From(5UL), true),
                (Variant.From(true), Variant.From(0), Variant.From("1.5"), false),
                (Variant.From(true), Variant.From(0), Variant.From(1.5), true),
                (Variant.From("b"), Variant.From("a"), Variant.From("c"), true)
            ];
            foreach ((Variant value, Variant min, Variant max, bool expected) in cases)
            {
                Assert.That(
                    Filter(Element(
                        FilterOperator.Between,
                        new LiteralOperand(value),
                        new LiteralOperand(min),
                        new LiteralOperand(max)))
                        .Evaluate(m_context, m_target),
                    Is.EqualTo(expected),
                    $"{value} between {min} ({min.TypeInfo}) and {max} ({max.TypeInfo})");
            }
        }

        /// <summary>
        /// OPC 10000-4 7.7.3: a String is converted to every number type, and the comparison
        /// is FALSE if the text is not a value of the type.
        /// </summary>
        [Test]
        public void StringIsConvertedToTheTypeOfTheOtherOperand()
        {
            (string Text, Variant Value, bool IsEqual)[] cases =
            [
                (" -5 ", Variant.From((sbyte)-5), true),
                ("128", Variant.From(sbyte.MinValue), false),
                ("5", Variant.From((byte)5), true),
                ("-1", Variant.From(byte.MaxValue), false),
                ("-5", Variant.From((short)-5), true),
                ("5", Variant.From((ushort)5), true),
                ("65536", Variant.From((ushort)0), false),
                ("5", Variant.From(5u), true),
                ("-1", Variant.From(uint.MaxValue), false),
                ("-5", Variant.From(-5L), true),
                ("18446744073709551615", Variant.From(ulong.MaxValue), true),
                ("18446744073709551616", Variant.From(0UL), false),
                ("1.5e1", Variant.From(15f), true),
                ("INF", Variant.From(float.PositiveInfinity), true),
                (" -INF ", Variant.From(double.NegativeInfinity), true),
                ("1,5", Variant.From(15.0), false),
                (" false ", Variant.From(false), true),
                ("no guid", Variant.From(Uuid.Empty), false),
                (string.Empty, Variant.From(0), false)
            ];
            foreach ((string text, Variant value, bool isEqual) in cases)
            {
                Assert.That(
                    Filter(Element(
                        FilterOperator.Equals,
                        new LiteralOperand(Variant.From(text)),
                        new LiteralOperand(value)))
                        .Evaluate(m_context, m_target),
                    Is.EqualTo(isEqual),
                    $"'{text}' = {value} ({value.TypeInfo})");
            }
        }

        /// <summary>
        /// OPC 10000-4 7.7.3: an array is converted element by element for Equals and InList,
        /// and a conversion error of one element fails the whole conversion.
        /// </summary>
        [Test]
        public void EqualsAndInListConvertArraysByElement()
        {
            Variant strings = Variant.From(Of("12", " 13 "));
            Variant integers = Variant.From(Of(12, 13));
            Variant integerMatrix = Variant.From(Of(1, 2, 3, 4).ToMatrix(2, 2));
            (Variant Lhs, Variant Rhs, bool Expected)[] cases =
            [
                (strings, integers, true),
                (strings, Variant.From(Of(12, 14)), false),
                (strings, Variant.From(Of(12)), false),
                (strings, Variant.From(12), false),
                (Variant.From(Of("12", "x")), integers, false),
                (Variant.From(Of("12", null!)), Variant.From(Of(12, 0)), false),
                (Variant.From(Of("TRUE", "0")), Variant.From(Of(true, false)), true),
                (Variant.From(Of(true, false)), Variant.From(Of(1.0, 0.0)), true),
                (integers, Variant.From(Of(12.0, 13.0)), true),
                (integers, Variant.From(Of(12.0, 13.5)), false),
                (integers, Variant.From(Of(12.0)), false),
                (Variant.From(Of<sbyte>(-1)), Variant.From(Of(ulong.MaxValue)), false),
                (Variant.From(Of(new QualifiedName("Name", 2))), Variant.From(Of("Name")), true),
                (Variant.From(Of(new NodeId(85))), Variant.From(Of("i=85")), true),
                (Variant.From(Of("1", "2", "3", "4").ToMatrix(2, 2)), integerMatrix, true),
                (Variant.From(Of("1", "2", "3", "4").ToMatrix(4, 1)), integerMatrix, false),
                (Variant.From(Of("1", "2", "3", "4")), integerMatrix, false),
                (Variant.From(Of(1.0, 2.0, 3.0, 4.0).ToMatrix(2, 2)), integerMatrix, true),
                (Variant.From(Of(1.0, 2.0, 3.0, 4.0).ToMatrix(4, 1)), integerMatrix, false),
                (Variant.From(Of(1.0, 2.0, 3.0, 4.0)), integerMatrix, false)
            ];
            foreach ((Variant lhs, Variant rhs, bool expected) in cases)
            {
                string message = $"{lhs} ({lhs.TypeInfo}) = {rhs} ({rhs.TypeInfo})";
                Assert.That(Evaluate(FilterOperator.Equals, lhs, rhs), Is.EqualTo(expected), message);
                Assert.That(Evaluate(FilterOperator.Equals, rhs, lhs), Is.EqualTo(expected), message);
                // the second operand of the type uses the value converted for the first one.
                Variant other = Variant.From(Of(99, 98));
                Assert.That(Evaluate(FilterOperator.InList, lhs, other, rhs), Is.EqualTo(expected), message);
                Assert.That(Evaluate(FilterOperator.InList, rhs, other, lhs), Is.EqualTo(expected), message);
            }

            bool Evaluate(FilterOperator op, params Variant[] operands)
            {
                return Filter(Element(op, [.. operands.Select(o => (FilterOperand)new LiteralOperand(o))]))
                    .Evaluate(m_context, m_target);
            }
        }

        /// <summary>
        /// OPC 10000-4 7.7.3: Cast converts each element by the rules for scalars and keeps
        /// the shape; the result is NULL if one element cannot be converted.
        /// </summary>
        [Test]
        public void CastConvertsArraysByElement()
        {
            (Variant Value, NodeId Type, Variant Expected)[] cases =
            [
                (Variant.From(Of("TRUE", "0")), DataTypeIds.Boolean, Variant.From(Of(true, false))),
                (Variant.From(Of("TRUE")), DataTypeIds.Boolean, Variant.From(Of(true))),
                (Variant.From(Of("TRUE", "x")), DataTypeIds.Boolean, Variant.Null),
                (Variant.From(Of(new QualifiedName("Name", 2))), DataTypeIds.String,
                    Variant.From(Of("Name"))),
                (Variant.From(Of("INF", "1.5")), DataTypeIds.Double,
                    Variant.From(Of(double.PositiveInfinity, 1.5))),
                (Variant.From(Of(1, -1)), DataTypeIds.UInt32, Variant.Null),
                (Variant.From(Of(Variant.From("1"), Variant.From(true))), DataTypeIds.Int32,
                    Variant.From(Of(1, 1))),
                (Variant.From(Of(Variant.From("1"), new Variant(new StatusCode(1u)))), DataTypeIds.String,
                    Variant.Null)
            ];
            foreach ((Variant value, NodeId type, Variant expected) in cases)
            {
                AssertCast(value, type, expected);
            }

            Variant text = Variant.From(Of("1", "0", "1", "0").ToMatrix(2, 2));
            AssertMatrix(DataTypeIds.Boolean, Variant.From(Of(true, false, true, false).ToMatrix(2, 2)));
            AssertMatrix(DataTypeIds.SByte, Variant.From(Of<sbyte>(1, 0, 1, 0).ToMatrix(2, 2)));
            AssertMatrix(DataTypeIds.Byte, Variant.From(Of<byte>(1, 0, 1, 0).ToMatrix(2, 2)));
            AssertMatrix(DataTypeIds.Int16, Variant.From(Of<short>(1, 0, 1, 0).ToMatrix(2, 2)));
            AssertMatrix(DataTypeIds.UInt16, Variant.From(Of<ushort>(1, 0, 1, 0).ToMatrix(2, 2)));
            AssertMatrix(DataTypeIds.Int32, Variant.From(Of(1, 0, 1, 0).ToMatrix(2, 2)));
            AssertMatrix(DataTypeIds.UInt32, Variant.From(Of<uint>(1, 0, 1, 0).ToMatrix(2, 2)));
            AssertMatrix(DataTypeIds.Int64, Variant.From(Of<long>(1, 0, 1, 0).ToMatrix(2, 2)));
            AssertMatrix(DataTypeIds.UInt64, Variant.From(Of<ulong>(1, 0, 1, 0).ToMatrix(2, 2)));
            AssertMatrix(DataTypeIds.Float, Variant.From(Of<float>(1, 0, 1, 0).ToMatrix(2, 2)));
            AssertMatrix(DataTypeIds.Double, Variant.From(Of<double>(1, 0, 1, 0).ToMatrix(2, 2)));
            AssertMatrix(DataTypeIds.QualifiedName, Variant.From(
                Of(
                    new QualifiedName("1"),
                    new QualifiedName("0"),
                    new QualifiedName("1"),
                    new QualifiedName("0")).ToMatrix(2, 2)));
            AssertMatrix(DataTypeIds.LocalizedText, Variant.From(
                Of(
                    new LocalizedText(string.Empty, "1"),
                    new LocalizedText(string.Empty, "0"),
                    new LocalizedText(string.Empty, "1"),
                    new LocalizedText(string.Empty, "0")).ToMatrix(2, 2)));

            void AssertMatrix(NodeId type, Variant expected)
            {
                AssertCast(text, type, expected);
            }

            void AssertCast(Variant value, NodeId type, Variant expected)
            {
                ContentFilterElement cast = Element(
                    FilterOperator.Cast,
                    new LiteralOperand(value),
                    new LiteralOperand(Variant.From(type)));
                ContentFilterElement check = expected.IsNull
                    ? Element(FilterOperator.IsNull, new ElementOperand(1))
                    : Element(FilterOperator.Equals, new ElementOperand(1), new LiteralOperand(expected));
                Assert.That(
                    Filter(check, cast).Evaluate(m_context, m_target),
                    Is.True,
                    $"{value} ({value.TypeInfo}) cast to {type}");
            }
        }

        private static ArrayOf<T> Of<T>(params T[] values)
        {
            return values.ToArrayOf();
        }

        /// <summary>
        /// The value of an InList is converted separately for each type in the list.
        /// </summary>
        [TestCase("12", true)]
        [TestCase("7", true)]
        [TestCase("7.5", true)]
        [TestCase("8", false)]
        [TestCase("abc", false)]
        [TestCase("text", true)]
        public void InListConvertsTheValueForEachTypeInTheList(string value, bool expected)
        {
            Assert.That(
                Filter(Element(
                    FilterOperator.InList,
                    new LiteralOperand(Variant.From(value)),
                    new LiteralOperand(Variant.From(1)),
                    new LiteralOperand(Variant.From(7.5)),
                    new LiteralOperand(Variant.From(12)),
                    new LiteralOperand(Variant.From(7.0)),
                    new LiteralOperand(Variant.From("text"))))
                    .Evaluate(m_context, m_target),
                Is.EqualTo(expected));
        }

        /// <summary>
        /// OPC 10000-4 Table 121: a String converts implicitly to a Boolean, and an operand
        /// that cannot be resolved to a Boolean is NULL.
        /// </summary>
        [Test]
        public void LogicalOperatorsImplicitlyConvertStringToBoolean()
        {
            Assert.That(Evaluate(FilterOperator.And, "true", "1"), Is.True);
            Assert.That(Evaluate(FilterOperator.And, "true", "False"), Is.False);
            Assert.That(Evaluate(FilterOperator.And, "true", "abc"), Is.False);
            Assert.That(Evaluate(FilterOperator.Or, "false", "TRUE"), Is.True);
            Assert.That(Evaluate(FilterOperator.Or, "abc", "false"), Is.False);
            Assert.That(Evaluate(FilterOperator.Not, "0"), Is.True);
            Assert.That(Evaluate(FilterOperator.Not, "abc"), Is.False);

            bool Evaluate(FilterOperator op, params string[] operands)
            {
                return Filter(Element(
                    op,
                    [.. operands.Select(o => (FilterOperand)new LiteralOperand(Variant.From(o)))]))
                    .Evaluate(m_context, m_target);
            }
        }

        /// <summary>
        /// OPC 10000-4 Table 121: these types convert implicitly to a String, a number does not.
        /// </summary>
        [Test]
        public void LikeImplicitlyConvertsOperandToString()
        {
            Assert.That(Like(Variant.From(new QualifiedName("Name", 2)), "Na%"), Is.True);
            Assert.That(Like(Variant.From(new NodeId(85)), "i=8_"), Is.True);
            Assert.That(Like(Variant.From(new ExpandedNodeId(85u)), "i=8_"), Is.True);
            Assert.That(Like(Variant.From(new LocalizedText("en", "Name")), "Na%"), Is.True);
            Assert.That(Like(Variant.From(85), "8_"), Is.False);

            bool Like(Variant value, string pattern)
            {
                return Filter(Element(
                    FilterOperator.Like,
                    new LiteralOperand(value),
                    new LiteralOperand(Variant.From(pattern))))
                    .Evaluate(m_context, m_target);
            }
        }

        /// <summary>
        /// OPC 10000-4 7.7.3: the bitwise result matches the size of the largest
        /// operand.
        /// </summary>
        [TestCase(FilterOperator.BitwiseOr, 0x101u)]
        [TestCase(FilterOperator.BitwiseAnd, 0x0u)]
        public void BitwiseResultHasSizeOfLargestOperand(FilterOperator op, uint expected)
        {
            ContentFilterElement equals = Element(
                FilterOperator.Equals,
                new ElementOperand(1),
                new LiteralOperand(Variant.From(expected)));
            ContentFilterElement bitwise = Element(
                op,
                new LiteralOperand(Variant.From((byte)0x01)),
                new LiteralOperand(Variant.From(0x100u)));
            Assert.That(Filter(equals, bitwise).Evaluate(m_context, m_target), Is.True);
        }

        /// <summary>
        /// OPC 10000-4 7.7.3 Table 121: Double, Float and StatusCode only have an
        /// explicit conversion to an integer, so a bitwise element is NULL.
        /// </summary>
        [TestCase(FilterOperator.BitwiseAnd)]
        [TestCase(FilterOperator.BitwiseOr)]
        public void BitwiseWithNonIntegerOperandsIsNull(FilterOperator op)
        {
            Variant[] nonIntegers =
            [
                Variant.From(1.0),
                Variant.From(1.0f),
                new Variant(new StatusCode(1u)),
                Variant.From(Uuid.Empty),
                Variant.From("abc"),
                Variant.From(s_twoIntegers),
                Variant.Null
            ];
            foreach (Variant nonInteger in nonIntegers)
            {
                ContentFilterElement bitwise = Element(
                    op,
                    new LiteralOperand(nonInteger),
                    new LiteralOperand(Variant.From(1)));
                Assert.That(
                    Filter(Element(FilterOperator.IsNull, new ElementOperand(1)), bitwise)
                        .Evaluate(m_context, m_target),
                    Is.True,
                    nonInteger.ToString());
            }
        }

        /// <summary>
        /// OPC 10000-4 7.7.3: Boolean and String operands have an implicit
        /// conversion to integers (Table 121) and a one element array converts
        /// implicitly to a scalar, so the bitwise operators accept them.
        /// </summary>
        [TestCase(FilterOperator.BitwiseAnd, true, 0x0F, 0x01)]
        [TestCase(FilterOperator.BitwiseOr, true, 0xF0, 0xF1)]
        [TestCase(FilterOperator.BitwiseAnd, "12", 0x0F, 0x0C)]
        [TestCase(FilterOperator.BitwiseOr, "12", 0x03, 0x0F)]
        public void BitwiseImplicitlyConvertsOperandsToIntegers(
            FilterOperator op,
            object lhs,
            int rhs,
            int expected)
        {
            Variant lhsValue = lhs is bool b ? Variant.From(b) : Variant.From((string)lhs);
            Variant[] lhsForms = [lhsValue, lhs is bool b2
                ? Variant.From(new[] { b2 })
                : Variant.From(new[] { (string)lhs })];
            Variant[] rhsForms = [Variant.From(rhs), Variant.From(new[] { rhs })];
            foreach (Variant lhsForm in lhsForms)
            {
                foreach (Variant rhsForm in rhsForms)
                {
                    ContentFilterElement equals = Element(
                        FilterOperator.Equals,
                        new ElementOperand(1),
                        new LiteralOperand(Variant.From(expected)));
                    ContentFilterElement bitwise = Element(
                        op,
                        new LiteralOperand(lhsForm),
                        new LiteralOperand(rhsForm));
                    Assert.That(
                        Filter(equals, bitwise).Evaluate(m_context, m_target),
                        Is.True,
                        $"{lhsForm} {op} {rhsForm}");
                }
            }
        }

        [Test]
        public void BitwiseWithBooleanOperandsUsesByte()
        {
            ContentFilterElement equals = Element(
                FilterOperator.Equals,
                new ElementOperand(1),
                new LiteralOperand(Variant.From((byte)1)));
            ContentFilterElement bitwise = Element(
                FilterOperator.BitwiseAnd,
                new LiteralOperand(Variant.From(true)),
                new LiteralOperand(Variant.From(true)));
            Assert.That(Filter(equals, bitwise).Evaluate(m_context, m_target), Is.True);
        }

        [Test]
        public void BitwiseWithUnparsableStringIsNull()
        {
            ContentFilterElement bitwise = Element(
                FilterOperator.BitwiseOr,
                new LiteralOperand(Variant.From("0x1G")),
                new LiteralOperand(Variant.From((byte)1)));
            Assert.That(
                Filter(Element(FilterOperator.IsNull, new ElementOperand(1)), bitwise)
                    .Evaluate(m_context, m_target),
                Is.True);
        }

        [Test]
        public void GreaterThanOrdersStringsOrdinally()
        {
            // 'a' (0x61) sorts after 'B' (0x42) ordinally; a culture aware
            // comparison puts "a" first.
            Assert.That(
                BinaryFilter(FilterOperator.GreaterThan, Variant.From("a"), Variant.From("B"))
                    .Evaluate(m_context, m_target),
                Is.True);
            Assert.That(
                BinaryFilter(FilterOperator.LessThan, Variant.From("a"), Variant.From("B"))
                    .Evaluate(m_context, m_target),
                Is.False);
        }

        [Test]
        public void OfTypeWithNonNodeIdOperandYieldsFalse()
        {
            ContentFilterElement element = Element(
                FilterOperator.OfType,
                new LiteralOperand(Variant.From(42)));
            Assert.That(Filter(element).Evaluate(m_context, m_target), Is.False);
        }

        [Test]
        public void OfTypeWhenTargetThrowsYieldsFalse()
        {
            m_target.ThrowOnIsTypeOf = true;
            ContentFilterElement element = Element(
                FilterOperator.OfType,
                new LiteralOperand(Variant.From(new NodeId(1))));
            Assert.That(Filter(element).Evaluate(m_context, m_target), Is.False);
        }

        [Test]
        public void InViewWithBasicTargetYieldsFalse()
        {
            ContentFilterElement element = Element(
                FilterOperator.InView,
                new LiteralOperand(Variant.From(new NodeId(1))));
            Assert.That(Filter(element).Evaluate(m_context, m_target), Is.False);
        }

        [Test]
        public void InViewWithAdvancedTargetYieldsTrue()
        {
            var advanced = new AdvancedCoverageFilterTarget { IsInViewResult = true };
            ContentFilterElement element = Element(
                FilterOperator.InView,
                new LiteralOperand(Variant.From(new NodeId(1))));
            Assert.That(Filter(element).Evaluate(m_context, advanced), Is.True);
        }

        [Test]
        public void InViewWithAdvancedTargetNonNodeIdYieldsFalse()
        {
            var advanced = new AdvancedCoverageFilterTarget { IsInViewResult = true };
            ContentFilterElement element = Element(
                FilterOperator.InView,
                new LiteralOperand(Variant.From(42)));
            Assert.That(Filter(element).Evaluate(m_context, advanced), Is.False);
        }

        [Test]
        public void InViewWhenAdvancedTargetThrowsYieldsFalse()
        {
            var advanced = new AdvancedCoverageFilterTarget { ThrowOnIsInView = true };
            ContentFilterElement element = Element(
                FilterOperator.InView,
                new LiteralOperand(Variant.From(new NodeId(1))));
            Assert.That(Filter(element).Evaluate(m_context, advanced), Is.False);
        }

        [Test]
        public void RelatedToWithBasicTargetYieldsFalse()
        {
            ContentFilterElement element = RelatedToElement(
                new LiteralOperand(Variant.From(new NodeId(1))),
                new LiteralOperand(Variant.From(new NodeId(2))));
            Assert.That(Filter(element).Evaluate(m_context, m_target), Is.False);
        }

        [Test]
        public void RelatedToWithAdvancedTargetYieldsTrue()
        {
            var advanced = new AdvancedCoverageFilterTarget { IsRelatedToResult = true };
            ContentFilterElement element = RelatedToElement(
                new LiteralOperand(Variant.From(new NodeId(1))),
                new LiteralOperand(Variant.From(new NodeId(2))));
            Assert.That(Filter(element).Evaluate(m_context, advanced), Is.True);
        }

        [Test]
        public void RelatedToWithExplicitParametersYieldsTrue()
        {
            var advanced = new AdvancedCoverageFilterTarget { IsRelatedToResult = true };
            ContentFilterElement element = Element(
                FilterOperator.RelatedTo,
                new LiteralOperand(Variant.From(new NodeId(1))),
                new LiteralOperand(Variant.From(new NodeId(2))),
                new LiteralOperand(Variant.From(new NodeId(3))),
                new LiteralOperand(Variant.From(2)),
                new LiteralOperand(Variant.From(true)),
                new LiteralOperand(Variant.From(false)));
            Assert.That(Filter(element).Evaluate(m_context, advanced), Is.True);
        }

        [TestCase(3)]
        [TestCase(4)]
        [TestCase(5)]
        public void RelatedToNullStringParameterDoesNotMatch(int parameter)
        {
            var advanced = new AdvancedCoverageFilterTarget { IsRelatedToResult = true };
            FilterOperand[] operands =
            [
                new LiteralOperand(Variant.From(new NodeId(1))),
                new LiteralOperand(Variant.From(new NodeId(2))),
                new LiteralOperand(Variant.From(new NodeId(3))),
                new LiteralOperand(Variant.From(1)),
                new LiteralOperand(Variant.From(false)),
                new LiteralOperand(Variant.From(false))
            ];
            operands[parameter] = new LiteralOperand(Variant.From((string)null!));
            Assert.That(Filter(Element(FilterOperator.RelatedTo, operands)).Evaluate(m_context, advanced), Is.False);
        }

        [Test]
        public void RelatedToWithOmittedSubtypeOperandsIncludesSubtypes()
        {
            var advanced = new AdvancedCoverageFilterTarget { IsRelatedToResult = true };
            ContentFilterElement element = RelatedToElement(
                new LiteralOperand(Variant.From(new NodeId(1))),
                new LiteralOperand(Variant.From(new NodeId(2))));

            Assert.That(Filter(element).Evaluate(m_context, advanced), Is.True);
            Assert.Multiple(() =>
            {
                // Part 4 7.7.4: both optional subtype operands default to true.
                Assert.That(advanced.LastIncludeTypeDefinitionSubtypes, Is.True);
                Assert.That(advanced.LastIncludeReferenceSubtypes, Is.True);
            });
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void RelatedToWithSuppliedSubtypeOperandsForwardsThem(
            bool includeTypeSubtypes,
            bool includeReferenceSubtypes)
        {
            var advanced = new AdvancedCoverageFilterTarget { IsRelatedToResult = true };
            ContentFilterElement element = Element(
                FilterOperator.RelatedTo,
                new LiteralOperand(Variant.From(new NodeId(1))),
                new LiteralOperand(Variant.From(new NodeId(2))),
                new LiteralOperand(Variant.From(new NodeId(3))),
                new LiteralOperand(Variant.Null),
                new LiteralOperand(Variant.From(includeTypeSubtypes)),
                new LiteralOperand(Variant.From(includeReferenceSubtypes)));

            Assert.That(Filter(element).Evaluate(m_context, advanced), Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(advanced.LastIncludeTypeDefinitionSubtypes, Is.EqualTo(includeTypeSubtypes));
                Assert.That(advanced.LastIncludeReferenceSubtypes, Is.EqualTo(includeReferenceSubtypes));
            });
        }

        [Test]
        public void RelatedToWithNonNodeIdSourceYieldsFalse()
        {
            var advanced = new AdvancedCoverageFilterTarget { IsRelatedToResult = true };
            ContentFilterElement element = RelatedToElement(
                new LiteralOperand(Variant.From(42)),
                new LiteralOperand(Variant.From(new NodeId(2))));
            Assert.That(Filter(element).Evaluate(m_context, advanced), Is.False);
        }

        [Test]
        public void RelatedToWithNonNodeIdReferenceYieldsFalse()
        {
            var advanced = new AdvancedCoverageFilterTarget { IsRelatedToResult = true };
            ContentFilterElement element = Element(
                FilterOperator.RelatedTo,
                new LiteralOperand(Variant.From(new NodeId(1))),
                new LiteralOperand(Variant.From(new NodeId(2))),
                new LiteralOperand(Variant.From(42)),
                new LiteralOperand(Variant.Null),
                new LiteralOperand(Variant.Null),
                new LiteralOperand(Variant.Null));
            Assert.That(Filter(element).Evaluate(m_context, advanced), Is.False);
        }

        [Test]
        public void RelatedToWithNullTargetTypeYieldsFalse()
        {
            var advanced = new AdvancedCoverageFilterTarget { IsRelatedToResult = true };
            ContentFilterElement element = RelatedToElement(
                new LiteralOperand(Variant.From(new NodeId(1))),
                new LiteralOperand(Variant.Null));
            Assert.That(Filter(element).Evaluate(m_context, advanced), Is.False);
        }

        [Test]
        public void RelatedToWhenAdvancedTargetThrowsYieldsFalse()
        {
            var advanced = new AdvancedCoverageFilterTarget { ThrowOnIsRelatedTo = true };
            ContentFilterElement element = RelatedToElement(
                new LiteralOperand(Variant.From(new NodeId(1))),
                new LiteralOperand(Variant.From(new NodeId(2))));
            Assert.That(Filter(element).Evaluate(m_context, advanced), Is.False);
        }

        [Test]
        public void RelatedToChainedYieldsTrue()
        {
            var advanced = new AdvancedCoverageFilterTarget
            {
                IsRelatedToResult = true,
                RelatedNodes = [new NodeId(100)]
            };
            ContentFilterElement root = Element(
                FilterOperator.RelatedTo,
                new LiteralOperand(Variant.From(new NodeId(1))),
                new ElementOperand(1),
                new LiteralOperand(Variant.From(new NodeId(3))),
                new LiteralOperand(Variant.Null),
                new LiteralOperand(Variant.Null),
                new LiteralOperand(Variant.Null));
            ContentFilterElement chained = RelatedToElement(
                new LiteralOperand(Variant.From(new NodeId(4))),
                new LiteralOperand(Variant.From(new NodeId(2))));
            Assert.That(Filter(root, chained).Evaluate(m_context, advanced), Is.True);
        }

        [Test]
        public void DeepRelatedToChainEvaluatesEachLinkOnce()
        {
            var advanced = new AdvancedCoverageFilterTarget
            {
                IsRelatedToResult = true,
                RelatedNodes = [new NodeId(100)]
            };
            var elements = new ContentFilterElement[1024];
            for (int ii = 0; ii < elements.Length; ii++)
            {
                elements[ii] = RelatedToElement(
                    new LiteralOperand(Variant.From(new NodeId(1))),
                    ii + 1 < elements.Length
                        ? new ElementOperand((uint)(ii + 1))
                        : new LiteralOperand(Variant.From(new NodeId(2))));
            }

            Assert.That(Filter(elements).Evaluate(m_context, advanced), Is.True);
            Assert.That(advanced.RelatedNodeReads, Is.EqualTo(1023));
        }

        [Test]
        public void RelatedToChainedWithOutOfRangeIndexYieldsFalse()
        {
            var advanced = new AdvancedCoverageFilterTarget { IsRelatedToResult = true };
            ContentFilterElement root = Element(
                FilterOperator.RelatedTo,
                new LiteralOperand(Variant.From(new NodeId(1))),
                new ElementOperand(9),
                new LiteralOperand(Variant.From(new NodeId(3))),
                new LiteralOperand(Variant.Null),
                new LiteralOperand(Variant.Null),
                new LiteralOperand(Variant.Null));
            Assert.That(Filter(root).Evaluate(m_context, advanced), Is.False);
        }

        [Test]
        public void AttributeOperandWithBasicTargetResolvesToFalseValue()
        {
            var attribute = new AttributeOperand(new NodeId(1), new QualifiedName("Value"));
            ContentFilterElement element = Element(
                FilterOperator.Equals,
                attribute,
                new LiteralOperand(Variant.From(false)));
            Assert.That(Filter(element).Evaluate(m_context, m_target), Is.True);
        }

        [Test]
        public void AttributeOperandWithAdvancedTargetResolvesRelatedValue()
        {
            var advanced = new AdvancedCoverageFilterTarget { RelatedAttributeValue = Variant.From(7) };
            var attribute = new AttributeOperand(new NodeId(1), new QualifiedName("Value"));
            ContentFilterElement element = Element(
                FilterOperator.Equals,
                attribute,
                new LiteralOperand(Variant.From(7)));
            Assert.That(Filter(element).Evaluate(m_context, advanced), Is.True);
        }

        [Test]
        public void EvaluateWithWrongOperandCountThrowsServiceResultException()
        {
            ContentFilterElement element = Element(
                FilterOperator.IsNull,
                new LiteralOperand(Variant.From(1)),
                new LiteralOperand(Variant.From(2)));
            Assert.That(
                () => Filter(element).Evaluate(m_context, m_target),
                Throws.InstanceOf<ServiceResultException>());
        }

        [Test]
        public void EvaluateWithUnknownOperatorThrowsServiceResultException()
        {
            var element = new ContentFilterElement { FilterOperator = (FilterOperator)12345 };
            Assert.That(
                () => Filter(element).Evaluate(m_context, m_target),
                Throws.InstanceOf<ServiceResultException>());
        }

        private static Ua.ContentFilter Filter(params ContentFilterElement[] elements)
        {
            return new Ua.ContentFilter { Elements = elements };
        }

        private static Ua.ContentFilter BinaryFilter(FilterOperator op, Variant left, Variant right)
        {
            return Filter(Element(op, new LiteralOperand(left), new LiteralOperand(right)));
        }

        private static ContentFilterElement Element(FilterOperator op, params FilterOperand[] operands)
        {
            var element = new ContentFilterElement { FilterOperator = op };
            element.SetOperands(operands);
            return element;
        }

        private static ContentFilterElement RelatedToElement(
            FilterOperand sourceType,
            FilterOperand targetType)
        {
            return Element(
                FilterOperator.RelatedTo,
                sourceType,
                targetType,
                new LiteralOperand(Variant.From(new NodeId(3))),
                new LiteralOperand(Variant.Null),
                new LiteralOperand(Variant.Null),
                new LiteralOperand(Variant.Null));
        }

        private sealed class CoverageFilterTarget : IFilterTarget
        {
            public bool IsTypeOfResult { get; set; }
            public bool ThrowOnIsTypeOf { get; set; }
            public Variant AttributeValue { get; set; } = Variant.Null;

            public bool IsTypeOf(IFilterContext context, NodeId typeDefinitionId)
            {
                if (ThrowOnIsTypeOf)
                {
                    throw new InvalidOperationException("IsTypeOf failed.");
                }
                return IsTypeOfResult;
            }

            public Variant GetAttributeValue(
                IFilterContext context,
                NodeId typeDefinitionId,
                ArrayOf<QualifiedName> relativePath,
                uint attributeId,
                NumericRange indexRange)
            {
                return AttributeValue;
            }
        }

        private sealed class AdvancedCoverageFilterTarget : IAdvancedFilterTarget
        {
            public bool IsTypeOfResult { get; set; }
            public bool IsInViewResult { get; set; }
            public bool IsRelatedToResult { get; set; }
            public bool ThrowOnIsInView { get; set; }
            public bool ThrowOnIsRelatedTo { get; set; }
            public Variant RelatedAttributeValue { get; set; } = Variant.Null;
            public IList<NodeId> RelatedNodes { get; set; } = [];
            public int RelatedNodeReads { get; private set; }
            public bool? LastIncludeTypeDefinitionSubtypes { get; private set; }
            public bool? LastIncludeReferenceSubtypes { get; private set; }

            public bool IsTypeOf(IFilterContext context, NodeId typeDefinitionId)
            {
                return IsTypeOfResult;
            }

            public Variant GetAttributeValue(
                IFilterContext context,
                NodeId typeDefinitionId,
                ArrayOf<QualifiedName> relativePath,
                uint attributeId,
                NumericRange indexRange)
            {
                return Variant.Null;
            }

            public bool IsInView(IFilterContext context, NodeId viewId)
            {
                if (ThrowOnIsInView)
                {
                    throw new InvalidOperationException("IsInView failed.");
                }
                return IsInViewResult;
            }

            public bool IsRelatedTo(
                IFilterContext context,
                NodeId intermediateNodeId,
                NodeId sourceTypeId,
                NodeId targetTypeId,
                NodeId referenceTypeId,
                int hops,
                bool includeTypeDefintionSubtypes,
                bool includeReferenceSubtypes)
            {
                if (ThrowOnIsRelatedTo)
                {
                    throw new InvalidOperationException("IsRelatedTo failed.");
                }
                LastIncludeTypeDefinitionSubtypes = includeTypeDefintionSubtypes;
                LastIncludeReferenceSubtypes = includeReferenceSubtypes;
                return IsRelatedToResult;
            }

            public IList<NodeId> GetRelatedNodes(
                IFilterContext context,
                NodeId intermediateNodeId,
                NodeId sourceTypeId,
                NodeId targetTypeId,
                NodeId referenceTypeId,
                int hops,
                bool includeTypeDefintionSubtypes,
                bool includeReferenceSubtypes)
            {
                RelatedNodeReads++;
                return RelatedNodes;
            }

            public Variant GetRelatedAttributeValue(
                IFilterContext context,
                NodeId typeDefinitionId,
                RelativePath relativePath,
                uint attributeId,
                NumericRange indexRange)
            {
                return RelatedAttributeValue;
            }
        }
    }
}
