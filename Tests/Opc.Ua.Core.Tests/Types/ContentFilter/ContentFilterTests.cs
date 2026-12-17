/* ========================================================================
 * Copyright (c) 2005-2025 The OPC Foundation, Inc. All rights reserved.
 *
 * OPC Foundation MIT License 1.00
 *
 * Permission is hereby granted, free of charge, to any person
 * obtaining a copy of this software and associated documentation
 * files (the "Software"), to deal in the Software without
 * restriction, including without limitation the rights to use,
 * copy, modify, merge, publish, distribute, sublicense, and/or sell
 * copies of the Software, and to permit persons to whom the
 * Software is furnished to do so, subject to the following
 * conditions:
 *
 * The above copyright notice and this permission notice shall be
 * included in all copies or substantial portions of the Software.
 * THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND,
 * EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES
 * OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND
 * NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT
 * HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY,
 * WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING
 * FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR
 * OTHER DEALINGS IN THE SOFTWARE.
 *
 * The complete license agreement can be found here:
 * http://opcfoundation.org/License/MIT/1.00/
 * ======================================================================*/

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using NUnit.Framework;
using Opc.Ua.Tests;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

namespace Opc.Ua.Core.Tests.Types.ContentFilter
{
    public class TestFilterTarget : IFilterTarget
    {
        public object GetAttributeValue(
            IFilterContext context,
            NodeId typeDefinitionId,
            IList<QualifiedName> relativePath,
            uint attributeId,
            Ua.NumericRange indexRange)
        {
            throw new NotImplementedException();
        }

        public bool IsTypeOf(IFilterContext context, NodeId typeDefinitionId)
        {
            throw new NotImplementedException();
        }
    }

    /// <summary>
    /// Tests for the BuiltIn Types.
    /// </summary>
    [TestFixture]
    [Category("ContentFilter")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public class ContentFilterTests
    {
        public ITelemetryContext Telemetry { get; }
        public EventFilter Filter { get; }
        public IFilterContext FilterContext { get; }
        public TestFilterTarget TestFilterTarget { get; }

        public ContentFilterTests()
        {
            // construct the context to use for the event filter.
            var namespaceTable = new NamespaceTable();
            var typeTable = new TypeTable(namespaceTable);
            Telemetry = NUnitTelemetryContext.Create();
            FilterContext = new FilterContext(namespaceTable, typeTable, Telemetry);

            // event filter must be specified.
            Filter = new EventFilter { WhereClause = new Ua.ContentFilter() };

            TestFilterTarget = new TestFilterTarget();
        }

        [OneTimeSetUp]
        protected void OneTimeSetUp()
        {
        }

        [OneTimeTearDown]
        protected void OneTimeTearDown()
        {
        }

        [SetUp]
        protected void SetUp()
        {
        }

        [TearDown]
        protected void TearDown()
        {
        }

        [Test]
        [Category("ContentFilter")]
        public void InvalidWhereClauseElementWithoutOperandResultsConvertsToEventFilterResult()
        {
            var filter = new EventFilter { WhereClause = new Ua.ContentFilter() };
            filter.AddSelectClause(ObjectTypeIds.BaseEventType, BrowseNames.EventId);
            filter.WhereClause.Elements.Add(
                new ContentFilterElement { FilterOperator = FilterOperator.IsNull });

            EventFilter.Result validationResult = filter.Validate(FilterContext);

            NUnit.Framework.Assert.That(
                validationResult.WhereClauseResult.ElementResults[0].Status.StatusCode,
                Is.EqualTo(StatusCodes.BadEventFilterInvalid));
            NUnit.Framework.Assert.That(
                () => validationResult.ToEventFilterResult(
                    DiagnosticsMasks.None,
                    new StringTable(),
                    Telemetry.CreateLogger<ContentFilterTests>()),
                Throws.Nothing);
        }

        [Test]
        [TestCase(5, 3, 7, true)]
        [TestCase(3, 5, 7, false)]
        [Category("ContentFilter")]
        public void Between(
            object operandFirst1,
            object operandFirst2,
            object operandFirst3,
            object expectedResult)
        {
            var loperand1 = new LiteralOperand();
            var loperand2 = new LiteralOperand();
            var loperand3 = new LiteralOperand();

            loperand1.Value = new Variant(operandFirst1);
            loperand2.Value = new Variant(operandFirst2);
            loperand3.Value = new Variant(operandFirst3);

            var filterElement = new ContentFilterElement
            {
                FilterOperator = FilterOperator.Between
            };
            filterElement.SetOperands(new List<LiteralOperand> { loperand1, loperand2, loperand3 });
            Filter.WhereClause.Elements = new[] { filterElement };

            // apply filter.
            object result = Filter.WhereClause.Evaluate(FilterContext, TestFilterTarget);
            Assert.AreEqual(expectedResult, result);
        }

        [Test]
        [TestCase(3, 3, 5, 7, true)]
        [TestCase(3, 1, 5, 7, false)]
        [Category("ContentFilter")]
        public void InList(
            object operandFirst1,
            object operandFirst2,
            object operandFirst3,
            object operandFirst4,
            object expectedResult)
        {
            var loperand1 = new LiteralOperand();
            var loperand2 = new LiteralOperand();
            var loperand3 = new LiteralOperand();
            var loperand4 = new LiteralOperand();

            loperand1.Value = new Variant(operandFirst1);
            loperand2.Value = new Variant(operandFirst2);
            loperand3.Value = new Variant(operandFirst3);
            loperand4.Value = new Variant(operandFirst4);

            var filterElement = new ContentFilterElement { FilterOperator = FilterOperator.InList };
            filterElement.SetOperands(
                new List<LiteralOperand> { loperand1, loperand2, loperand3, loperand4 });
            Filter.WhereClause.Elements = new[] { filterElement };

            // apply filter.
            object result = Filter.WhereClause.Evaluate(FilterContext, TestFilterTarget);
            Assert.AreEqual(expectedResult, result);
        }

        [Test]
        [Category("ContentFilter")]
        [TestCase(1, FilterOperator.IsNull, false)]
        [TestCase(false, FilterOperator.Not, true)]
        [TestCase(true, FilterOperator.Not, false)]
        public void UnaryFilterOperators(
            object operandFirst1,
            FilterOperator filterOp,
            object expectedResult)
        {
            var loperand1 = new LiteralOperand { Value = new Variant(operandFirst1) };

            var filterElement = new ContentFilterElement { FilterOperator = filterOp };
            filterElement.SetOperands(new List<LiteralOperand> { loperand1 });
            Filter.WhereClause.Elements = new[] { filterElement };

            // apply filter.
            object result = Filter.WhereClause.Evaluate(FilterContext, TestFilterTarget);
            Assert.AreEqual(expectedResult, result);
        }

        [Test]
        [TestCase("mainstation", "main%", FilterOperator.Like, true)]
        [TestCase("mainstation", "name%", FilterOperator.Like, false)]
        [TestCase(3, 5, FilterOperator.LessThanOrEqual, true)]
        [TestCase(3, 3, FilterOperator.LessThanOrEqual, true)]
        [TestCase(5, 3, FilterOperator.LessThanOrEqual, false)]
        [TestCase(3, 5, FilterOperator.LessThan, true)]
        [TestCase(5, 3, FilterOperator.LessThan, false)]
        [TestCase(7, 5, FilterOperator.GreaterThan, true)]
        [TestCase(5, 7, FilterOperator.GreaterThan, false)]
        [TestCase(7, 5, FilterOperator.GreaterThanOrEqual, true)]
        [TestCase(5, 5, FilterOperator.GreaterThanOrEqual, true)]
        [TestCase(5, 7, FilterOperator.GreaterThanOrEqual, false)]
        [TestCase(5, 5, FilterOperator.Equals, true)]
        [TestCase(5, 7, FilterOperator.Equals, false)]
        [TestCase(true, false, FilterOperator.Or, true)]
        [TestCase(false, false, FilterOperator.Or, false)]
        [TestCase(true, true, FilterOperator.And, true)]
        [TestCase(true, false, FilterOperator.And, false)]
        public void BinaryFilterOperators(
            object operandFirst1,
            object operandFirst2,
            FilterOperator filterOp,
            object expectedResult)
        {
            var loperand1 = new LiteralOperand();
            var loperand2 = new LiteralOperand();

            loperand1.Value = new Variant(operandFirst1);
            if (filterOp == FilterOperator.Cast)
            {
                var uintNoid = new NodeId((uint)operandFirst2, 0);
                loperand2.Value = new Variant(uintNoid);
            }
            else
            {
                loperand2.Value = new Variant(operandFirst2);
            }

            var filterElement = new ContentFilterElement { FilterOperator = filterOp };
            filterElement.SetOperands(new List<LiteralOperand> { loperand1, loperand2 });
            Filter.WhereClause.Elements = new[] { filterElement };

            // apply filter.
            object result = Filter.WhereClause.Evaluate(FilterContext, TestFilterTarget);
            Assert.AreEqual(expectedResult, result);
        }

        [Test]
        [TestCase("invalid", (byte)3, FilterOperator.BitwiseAnd, FilterOperator.IsNull, true)]
        [TestCase((byte)2, (byte)3, FilterOperator.BitwiseAnd, FilterOperator.IsNull, false)]
        [TestCase(
            (ushort)5,
            (uint)BuiltInType.String,
            FilterOperator.Cast,
            FilterOperator.IsNull,
            false)]
        [TestCase(
            (ushort)5,
            (uint)BuiltInType.Null,
            FilterOperator.Cast,
            FilterOperator.IsNull,
            true)]
        public void NonBoolWithUnary(
            object operandFirst1,
            object operandFirst2,
            FilterOperator filterOp1,
            FilterOperator filterOp2,
            object expectedResult)
        {
            // Setup the First ContentfilterElement (the BitwiseOr or BitwiseAnd filter operation)
            var loperand1 = new LiteralOperand();
            var loperand2 = new LiteralOperand();
            loperand1.Value = new Variant(operandFirst1);
            if (filterOp1 == FilterOperator.Cast)
            {
                var uintNoid = new NodeId((uint)operandFirst2, 0);
                loperand2.Value = new Variant(uintNoid);
            }
            else
            {
                loperand2.Value = new Variant(operandFirst2);
            }

            var filterElement1 = new ContentFilterElement { FilterOperator = filterOp1 };
            filterElement1.SetOperands([loperand1, loperand2]);

            // Setup the Second ContentfilterElement
            var elementOperand = new ElementOperand
            {
                Index = 1 // link to filterElement1
            };

            var filterElement2 = new ContentFilterElement { FilterOperator = filterOp2 };
            filterElement2.SetOperands([elementOperand]);

            Filter.WhereClause.Elements = new[] { filterElement2, filterElement1 };

            // apply filter.
            object result = Filter.WhereClause.Evaluate(FilterContext, TestFilterTarget);
            Assert.AreEqual(expectedResult, result);
        }

        [Test]
        [TestCase((byte)2, (byte)3, FilterOperator.BitwiseOr, (byte)3, FilterOperator.Equals, true)]
        [TestCase(
            (byte)2,
            (byte)3,
            FilterOperator.BitwiseOr,
            (byte)2,
            FilterOperator.Equals,
            false)]
        [TestCase(
            (byte)2,
            (byte)3,
            FilterOperator.BitwiseAnd,
            (byte)2,
            FilterOperator.Equals,
            true)]
        [TestCase(
            (byte)2,
            (byte)3,
            FilterOperator.BitwiseAnd,
            (byte)3,
            FilterOperator.Equals,
            false)]
        [TestCase("invalid", (byte)3, FilterOperator.BitwiseOr, null, FilterOperator.Equals, true)]
        [TestCase("invalid", (byte)3, FilterOperator.BitwiseAnd, null, FilterOperator.Equals, true)]
        [TestCase(
            (ushort)5,
            (uint)BuiltInType.String,
            FilterOperator.Cast,
            "5",
            FilterOperator.Equals,
            true)]
        [TestCase(
            (ushort)5,
            (uint)BuiltInType.String,
            FilterOperator.Cast,
            null,
            FilterOperator.Equals,
            false)]
        [TestCase(
            (ushort)5,
            (uint)BuiltInType.Null,
            FilterOperator.Cast,
            null,
            FilterOperator.Equals,
            true)]
        [TestCase(
            (ushort)5,
            (uint)BuiltInType.Null,
            FilterOperator.Cast,
            "5",
            FilterOperator.Equals,
            false)]
        [Category("ContentFilter")]
        public void NonBoolWithBinary(
            object operandFirst1,
            object operandFirst2,
            FilterOperator filterOp1,
            object operandSecondFilter,
            FilterOperator filterOp2,
            object expectedResult)
        {
            // Setup the First ContentfilterElement (the BitwiseOr or BitwiseAnd filter operation)
            var loperand1 = new LiteralOperand();
            var loperand2 = new LiteralOperand();
            loperand1.Value = new Variant(operandFirst1);
            if (filterOp1 == FilterOperator.Cast)
            {
                var uintNoid = new NodeId((uint)operandFirst2, 0);
                loperand2.Value = new Variant(uintNoid);
            }
            else
            {
                loperand2.Value = new Variant(operandFirst2);
            }

            var filterElement1 = new ContentFilterElement { FilterOperator = filterOp1 };
            filterElement1.SetOperands([loperand1, loperand2]);

            // Setup the Second ContentfilterElement
            var lFirstOperand = new LiteralOperand { Value = new Variant(operandSecondFilter) };
            var elementOperand = new ElementOperand
            {
                Index = 1 // link to filterElement1
            };

            var filterElement2 = new ContentFilterElement { FilterOperator = filterOp2 };
            filterElement2.SetOperands([lFirstOperand, elementOperand]);

            Filter.WhereClause.Elements = new[] { filterElement2, filterElement1 };

            // apply filter.
            object result = Filter.WhereClause.Evaluate(FilterContext, TestFilterTarget);
            Assert.AreEqual(expectedResult, result);
        }

        [Test]
        [TestCase("mainstation", "mainstation", StringComparison.Ordinal, true)]
        [TestCase("mainstation", "Mainstation", StringComparison.Ordinal, false)]
        [TestCase("mainstation", "Mainstation", StringComparison.OrdinalIgnoreCase, true)]
        [TestCase("mainstation", "Mainstation", StringComparison.InvariantCultureIgnoreCase, true)]
        [TestCase("mainstation", "Mainstation", StringComparison.InvariantCulture, false)]
        [TestCase("mainstation", "mainstation", StringComparison.InvariantCulture, true)]
        public void EqualsStringComparsion(
            string operandFirst1,
            string operandFirst2,
            StringComparison stringComparison,
            object expectedResult)
        {
            Ua.ContentFilter.EqualsOperatorDefaultStringComparison = stringComparison;
            var loperand1 = new LiteralOperand { Value = new Variant(operandFirst1) };
            var loperand2 = new LiteralOperand { Value = new Variant(operandFirst2) };

            var filterElement = new ContentFilterElement { FilterOperator = FilterOperator.Equals };
            filterElement.SetOperands(new List<LiteralOperand> { loperand1, loperand2 });
            Filter.WhereClause.Elements = new[] { filterElement };

            // apply filter.
            object result = Filter.WhereClause.Evaluate(FilterContext, TestFilterTarget);
            Assert.AreEqual(expectedResult, result);
        }

        /// <summary>
        /// The regular expression engine times out on wall-clock time, so a benign match
        /// on a loaded machine (or the first match in a process, which also compiles the
        /// engine) can time out. That must not turn a matching Like into false.
        /// </summary>
        [Test]
        public void LikeThatTimedOutOnceIsMatchedAgain()
        {
            var timeouts = new List<TimeSpan>();
            FilterEvaluator evaluator = CreateLikeEvaluator(
                1,
                (input, expression, timeout) =>
                {
                    timeouts.Add(timeout);
                    if (timeouts.Count == 1)
                    {
                        throw new RegexMatchTimeoutException(input, expression, timeout);
                    }
                    return Regex.IsMatch(input, expression, RegexOptions.None, timeout);
                });

            Assert.IsTrue(evaluator.Result);
            Assert.AreEqual(2, timeouts.Count);
            Assert.That(timeouts[1], Is.GreaterThan(TimeSpan.Zero));
            Assert.That(timeouts[1], Is.LessThanOrEqualTo(timeouts[0]));
        }

        /// <summary>
        /// A Like element whose match times out again is NULL, and it uses up the time
        /// of the evaluation: the Like elements after it are not matched at all.
        /// </summary>
        [Test]
        public void LikeThatTimesOutTwiceIsNullAndEndsTheLikeTime()
        {
            int calls = 0;
            FilterEvaluator evaluator = CreateLikeEvaluator(
                3,
                (input, expression, timeout) =>
                {
                    calls++;
                    throw new RegexMatchTimeoutException(input, expression, timeout);
                });

            Assert.IsFalse(evaluator.Result);
            Assert.AreEqual(2, calls);
        }

        /// <summary>
        /// The longest Like pattern that is still matched (FilterEvaluator.kMaxLikePatternLength).
        /// </summary>
        private const int kMaxLikePatternLength = 4096;

        /// <summary>
        /// A pattern over the length limit is not handed to the engine: the element
        /// is NULL.
        /// </summary>
        [Test]
        public void LikeWithPatternOverTheLengthLimitIsNullAndNotMatched()
        {
            // without the limit this pattern matches its target.
            string text = new string('a', kMaxLikePatternLength + 1);
            int calls = 0;

            // The result of a filter does not tell NULL from false, so the Like
            // element is the operand of IsNull: only NULL makes the filter true.
            var whereClause = new Ua.ContentFilter();
            ContentFilterElement like = whereClause.Push(
                FilterOperator.Like,
                new LiteralOperand { Value = new Variant(text) },
                new LiteralOperand { Value = new Variant(text) });
            whereClause.Push(FilterOperator.IsNull, like);
            var evaluator = new FilterEvaluator(whereClause, FilterContext, TestFilterTarget)
            {
                RegexIsMatch = (input, expression, timeout) =>
                {
                    calls++;
                    return Regex.IsMatch(input, expression, RegexOptions.None, timeout);
                }
            };

            Assert.IsTrue(evaluator.Result);
            Assert.AreEqual(0, calls);
        }

        /// <summary>
        /// A pattern of exactly the length limit is matched as before.
        /// </summary>
        [Test]
        public void LikeWithPatternAtTheLengthLimitIsMatched()
        {
            string text = new string('a', kMaxLikePatternLength);
            int calls = 0;
            FilterEvaluator evaluator = CreateLikeEvaluator(
                [(text, text)],
                (input, expression, timeout) =>
                {
                    calls++;
                    return true;
                });

            Assert.IsTrue(evaluator.Result);
            Assert.AreEqual(1, calls);
        }

        /// <summary>
        /// A pattern over the length limit costs no time, so unlike a match that timed
        /// out it does not end the time of the other Like elements in the evaluation.
        /// </summary>
        [Test]
        public void LikeWithPatternOverTheLengthLimitLeavesOtherLikesAlone()
        {
            string text = new string('a', kMaxLikePatternLength + 1);
            var patterns = new List<string>();
            FilterEvaluator evaluator = CreateLikeEvaluator(
                [("mainstation", "main%"), (text, text), ("mainstation", "name%")],
                (input, expression, timeout) =>
                {
                    patterns.Add(expression);
                    return expression == "main.*";
                });

            // Or(false, Or(NULL, true)) is true.
            Assert.IsTrue(evaluator.Result);
            Assert.That(patterns, Is.EquivalentTo(new[] { "name.*", "main.*" }));
        }

        /// <summary>
        /// Creates an evaluator for Or("mainstation" Like "main%", Or(...)) with the
        /// given number of Like elements and regular expression engine.
        /// </summary>
        private FilterEvaluator CreateLikeEvaluator(
            int likeCount,
            Func<string, string, TimeSpan, bool> regexIsMatch)
        {
            var likes = new (string Target, string Pattern)[likeCount];
            for (int ii = 0; ii < likeCount; ii++)
            {
                likes[ii] = ("mainstation", "main%");
            }
            return CreateLikeEvaluator(likes, regexIsMatch);
        }

        /// <summary>
        /// Creates an evaluator for Or(target Like pattern, Or(...)) with one Like
        /// element per pair and the given regular expression engine. The last pair
        /// is the first operand of the root.
        /// </summary>
        private FilterEvaluator CreateLikeEvaluator(
            (string Target, string Pattern)[] likes,
            Func<string, string, TimeSpan, bool> regexIsMatch)
        {
            // Push inserts each element at the front, so the last one is the root.
            var whereClause = new Ua.ContentFilter();
            ContentFilterElement root = null;
            foreach ((string target, string pattern) in likes)
            {
                ContentFilterElement like = whereClause.Push(
                    FilterOperator.Like,
                    new LiteralOperand { Value = new Variant(target) },
                    new LiteralOperand { Value = new Variant(pattern) });
                root = root == null ? like : whereClause.Push(FilterOperator.Or, like, root);
            }

            return new FilterEvaluator(whereClause, FilterContext, TestFilterTarget)
            {
                RegexIsMatch = regexIsMatch
            };
        }
    }
}
