// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.Diagnostics;
using NUnit.Framework;

namespace Opc.Ua.MigrationAnalyzer.Tests
{
    /// <summary>
    /// Invariants every rule of the migration analyzer package must keep.
    /// They hold for any number of rules, including none.
    /// </summary>
    [TestFixture]
    public sealed class AnalyzerPackageTests
    {
        /// <summary>
        /// DiagnosticIds is linked into both the analyzer and the code-fix assembly, so the
        /// tests use the literal values instead of the ambiguous internal type.
        /// </summary>
        private const string kCategory = "Migration";

        private const string kHelpLinkBase =
            "https://github.com/OPCFoundation/UA-.NETStandard/blob/master/docs/MigrationGuide.md#";

        private static IEnumerable<DiagnosticAnalyzer> Analyzers()
        {
            return Assembly.Load("Opc.Ua.MigrationAnalyzer").GetTypes()
                .Where(t => !t.IsAbstract &&
                    typeof(DiagnosticAnalyzer).IsAssignableFrom(t) &&
                    t.GetCustomAttribute<DiagnosticAnalyzerAttribute>() != null)
                .Select(t => (DiagnosticAnalyzer)Activator.CreateInstance(t)!);
        }

        private static IEnumerable<CodeFixProvider> CodeFixes()
        {
            return Assembly.Load("Opc.Ua.MigrationAnalyzer.CodeFixer").GetTypes()
                .Where(t => !t.IsAbstract &&
                    typeof(CodeFixProvider).IsAssignableFrom(t) &&
                    t.GetCustomAttribute<ExportCodeFixProviderAttribute>() != null)
                .Select(t => (CodeFixProvider)Activator.CreateInstance(t)!);
        }

        [Test]
        public void EveryRuleUsesANewIdTheMigrationCategoryAndAHelpLink()
        {
            foreach (DiagnosticDescriptor descriptor in Analyzers().SelectMany(a => a.SupportedDiagnostics))
            {
                Assert.That(descriptor.Id, Does.StartWith("UA").And.Length.EqualTo(6), descriptor.Id);
                Assert.That(descriptor.Id.Skip(2).All(char.IsDigit), Is.True, descriptor.Id);
                // Fixed-width IDs order like their numbers: UA0001-UA0031 are retired.
                Assert.That(
                    string.CompareOrdinal(descriptor.Id, "UA0032"),
                    Is.GreaterThanOrEqualTo(0),
                    $"{descriptor.Id} reuses a retired ID");
                Assert.That(descriptor.Category, Is.EqualTo(kCategory), descriptor.Id);
                Assert.That(descriptor.HelpLinkUri, Is.EqualTo(kHelpLinkBase + descriptor.Id.ToLowerInvariant()), descriptor.Id);
            }
        }

        [Test]
        public void EveryCodeFixTargetsARuleOfThePackage()
        {
            var ids = new HashSet<string>(
                Analyzers().SelectMany(a => a.SupportedDiagnostics).Select(d => d.Id),
                StringComparer.Ordinal);
            foreach (CodeFixProvider fix in CodeFixes())
            {
                foreach (string id in fix.FixableDiagnosticIds)
                {
                    Assert.That(ids, Does.Contain(id), fix.GetType().Name);
                }
            }
        }

        [Test]
        public void HarnessCompilesASnippetWithAndWithoutStubs()
        {
            const string stub = "namespace Opc.Ua { public sealed class Legacy { } }";
            const string source = "namespace Sample { public static class C { public static object M() => new Opc.Ua.Legacy(); } }";

            Assert.That(
                AnalyzerHarness.Compile(source, stub).GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error),
                Is.Empty);
            Assert.That(
                AnalyzerHarness.Compile(source).GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error),
                Is.Not.Empty);
        }
    }
}
