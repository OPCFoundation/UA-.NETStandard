// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using NUnit.Framework;

namespace Opc.Ua.XRegistry.Tests
{
    /// <summary>
    /// Verifies the two case-folding contracts and the Core wildcard syntax.
    /// </summary>
    [TestFixture]
    public sealed class RegistryTextFoldingTests
    {
        /// <summary>
        /// Checks ASCII tokens without extending the alphabet or trimming whitespace.
        /// </summary>
        [Test]
        public void AsciiTokensFoldOnlyAsciiLetters()
        {
            var tokens = new HashSet<string>(RegistryTextFolding.AsciiTokenComparer) { "KAFKA", "A[]z" };
            Assert.Multiple(() =>
            {
                Assert.That(tokens.Contains("kafka"), Is.True);
                Assert.That(tokens.Contains("\u212AAfka"), Is.False);
                Assert.That(tokens.Contains("a[]Z"), Is.True);
                Assert.That(tokens.Contains("a{}Z"), Is.False);
                Assert.That(tokens.Contains(" kafka"), Is.False);
            });
        }

        /// <summary>
        /// Checks the equality and hashing paths for full folds and non-equivalent text.
        /// </summary>
        [TestCase("Stra\u00DFe", "STRASSE", true)]
        [TestCase("\u1E9E", "ss", true)]
        [TestCase("\uFB03", "ffi", true)]
        [TestCase("\u1F52", "\u03C5\u0313\u0300", true)]
        [TestCase("I", "i", true)]
        [TestCase("I", "\u0131", false)]
        [TestCase("\u0130", "i\u0307", true)]
        [TestCase("\u0130", "i", false)]
        [TestCase("\u00C9", "\u00E9", true)]
        [TestCase("\u00C9", "E\u0301", false)]
        [TestCase("\U0001E921", "\U0001E943", true)]
        [TestCase("", "", true)]
        [TestCase("", "x", false)]
        public void UnicodeTextUsesDefaultFullFoldingWithoutNormalization(string left, string right, bool matches)
        {
            var values = new HashSet<string>(RegistryTextFolding.UnicodeTextComparer) { left };
            Assert.That(values.Contains(right), Is.EqualTo(matches));
        }

        /// <summary>
        /// Checks the comparer needed by the ifvalues subcase of XREG-CTT-201, not model admission.
        /// </summary>
        [TestCase("KAFKA", "\u212AAFKA")]
        [TestCase("\U00016EA0", "\U00016EBB")]
        public void ConditionKeysMatchAndDetectDuplicatesWithoutChangingSourceSpelling(string source, string alias)
        {
            var branches = new Dictionary<string, int>(RegistryTextFolding.UnicodeTextComparer) { { source, 42 } };
            Assert.Multiple(() =>
            {
                Assert.That(branches[alias], Is.EqualTo(42));
                Assert.Throws<ArgumentException>(() => branches.Add(alias, 43));
                Assert.That(branches.Keys, Is.EqualTo(new[] { source }));
                Assert.That(branches[source], Is.EqualTo(42));
            });
        }

        /// <summary>
        /// Checks anchored matching, escaping, and the boundary between absent and empty values.
        /// </summary>
        [TestCase("Stra\u00DFe", "strass*", true)]
        [TestCase("\U00016EA0\n\u0130", "\U00016EBB*i\u0307", true)]
        [TestCase("\u00C9", "*e\u0301*", false)]
        [TestCase("ab**cd", @"AB\*\*cD", true)]
        [TestCase("abXYcd", @"AB\*cD", false)]
        [TestCase(@"a\b", @"A\B", true)]
        [TestCase("abcD", "A**BC*D", true)]
        [TestCase("abcd", "b*d", false)]
        [TestCase("abcdx", "a*d", false)]
        [TestCase("aaa", "aa*aa", false)]
        [TestCase("abx", "a*b*x", true)]
        [TestCase("ax", "a*b*x", false)]
        [TestCase("aaa", "*a*a", true)]
        [TestCase("", "*", true)]
        [TestCase("", "", true)]
        [TestCase("a", "", false)]
        [TestCase(null, "*", false)]
        public void WildcardsUseFoldedLiteralsWithExactAnchorsAndEscapes(string? value, string pattern, bool matches)
        {
            Assert.That(RegistryTextFolding.MatchesWildcard(value, pattern), Is.EqualTo(matches));
        }
    }
}
