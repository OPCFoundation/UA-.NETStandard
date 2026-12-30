// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Opc.Ua.MigrationAnalyzer.Tests
{
    /// <summary>
    /// <para>
    /// Lightweight, no-extra-package analyzer + code-fix test harness. Lifts the
    /// useful bits of Microsoft.CodeAnalysis.Testing without taking the dependency.
    /// </para>
    /// <para>
    /// Each test feeds a small C# source snippet (optionally with a stub source
    /// that models the API the rule targets) into the harness; the harness compiles
    /// the snippet, runs the given <see cref="DiagnosticAnalyzer"/>, asserts
    /// the diagnostics, optionally applies the matching <see cref="CodeFixProvider"/>,
    /// and verifies the fixed source matches an expected string.
    /// </para>
    /// </summary>
    public static class AnalyzerHarness
    {
        private static readonly ImmutableArray<MetadataReference> s_baseReferences = BuildBaseReferences();

        private static ImmutableArray<MetadataReference> BuildBaseReferences()
        {
            // On .NET Core / .NET 5+, the runtime exposes the full set of trusted
            // platform assemblies via AppContext, which is exactly the closure of
            // reference assemblies we need to compile arbitrary test snippets.
            string trustedAssemblies = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? string.Empty;
            string[] tpaList = [.. trustedAssemblies
                .Split(Path.PathSeparator)
                .Where(p => !string.IsNullOrEmpty(p))];
            if (tpaList.Length > 0)
            {
                return [.. tpaList.Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))];
            }
            // On .NET Framework, TPA is not exposed. Fall back to scanning the
            // runtime directory for the BCL assemblies — that's where mscorlib /
            // System / System.Core etc. live at runtime, and they are sufficient
            // for our small test snippets (the analyzer doesn't need full .NET
            // surface area to bind types from the stub sources).
            string runtimeDir = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory();
            if (string.IsNullOrEmpty(runtimeDir) || !Directory.Exists(runtimeDir))
            {
                return [];
            }
            return [.. Directory.EnumerateFiles(runtimeDir, "*.dll")
                .Where(p => IsBclAssembly(p) && IsAssemblyFile(p))
                .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))];
        }

        /// <summary>
        /// The .NET Framework directory also holds native DLLs whose names start with
        /// System (System.EnterpriseServices.Wrapper / .Thunk); referencing them fails
        /// the compilation with CS0009 / CS1509.
        /// </summary>
        private static bool IsAssemblyFile(string path)
        {
            try
            {
                using FileStream stream = File.OpenRead(path);
                using var reader = new System.Reflection.PortableExecutable.PEReader(stream);
                return reader.HasMetadata &&
                    System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(reader).IsAssembly;
            }
            catch (BadImageFormatException)
            {
                return false;
            }
        }

        private static bool IsBclAssembly(string path)
        {
            string name = Path.GetFileNameWithoutExtension(path);
            return name.Equals("mscorlib", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("netstandard", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("System", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("Microsoft.CSharp", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Compile <paramref name="userSource"/>, together with <paramref name="stubSource"/>
        /// when given, and return the resulting <see cref="Compilation"/>.
        /// </summary>
        public static CSharpCompilation Compile(
            string userSource,
            string? stubSource = null,
            string assemblyName = "TestAssembly")
        {
            var parseOptions = new CSharpParseOptions(LanguageVersion.CSharp13);
            var trees = new List<SyntaxTree>
            {
                CSharpSyntaxTree.ParseText(userSource, parseOptions, "Test.cs")
            };
            if (stubSource != null)
            {
                trees.Add(CSharpSyntaxTree.ParseText(stubSource, parseOptions, "Stubs.cs"));
            }
            var options = new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                allowUnsafe: false,
                nullableContextOptions: NullableContextOptions.Enable);
            return CSharpCompilation.Create(assemblyName, trees, s_baseReferences, options);
        }

        /// <summary>
        /// Run <paramref name="analyzer"/> against <paramref name="userSource"/> and
        /// return only the analyzer's diagnostics (compiler diagnostics are filtered out).
        /// </summary>
        public static Task<ImmutableArray<Diagnostic>> GetAnalyzerDiagnosticsAsync(
            DiagnosticAnalyzer analyzer,
            string userSource,
            string? stubSource = null)
        {
            CSharpCompilation compilation = Compile(userSource, stubSource);
            return RunAsync(analyzer, compilation);
        }

        private static Task<ImmutableArray<Diagnostic>> RunAsync(
            DiagnosticAnalyzer analyzer,
            CSharpCompilation compilation)
        {
            CompilationWithAnalyzers withAnalyzers = compilation.WithAnalyzers(
                [analyzer],
                new CompilationWithAnalyzersOptions(
                    options: null!,
                    onAnalyzerException: null,
                    concurrentAnalysis: true,
                    logAnalyzerExecutionTime: true,
                    reportSuppressedDiagnostics: true));
            return withAnalyzers.GetAnalyzerDiagnosticsAsync();
        }

        /// <summary>
        /// Apply <paramref name="codeFix"/> to every diagnostic raised by
        /// <paramref name="analyzer"/> against <paramref name="userSource"/> and
        /// return the fixed source string for "Test.cs".
        /// </summary>
        public static async Task<string> ApplyFixAsync(
            DiagnosticAnalyzer analyzer,
            CodeFixProvider codeFix,
            string userSource,
            string? stubSource = null)
        {
            CSharpCompilation compilation = Compile(userSource, stubSource);
            CompilationWithAnalyzers withAnalyzers = compilation.WithAnalyzers(
                [analyzer],
                new CompilationWithAnalyzersOptions(
                    options: null!,
                    onAnalyzerException: null,
                    concurrentAnalysis: true,
                    logAnalyzerExecutionTime: true,
                    reportSuppressedDiagnostics: true));
            ImmutableArray<Diagnostic> diags = await withAnalyzers.GetAnalyzerDiagnosticsAsync()
                .ConfigureAwait(false);
            return await ApplyFixesAsync(codeFix, compilation, diags, stubSource).ConfigureAwait(false);
        }

        /// <summary>
        /// Apply <paramref name="codeFix"/> to every compiler diagnostic with the id
        /// <paramref name="diagnosticId"/> (for example the DiagnosticId of an
        /// <c>[Obsolete]</c> attribute) and return the fixed source string for "Test.cs".
        /// </summary>
        public static Task<string> ApplyCompilerFixAsync(
            string diagnosticId,
            CodeFixProvider codeFix,
            string userSource,
            string? stubSource = null)
        {
            CSharpCompilation compilation = Compile(userSource, stubSource);
            ImmutableArray<Diagnostic> diags = [.. compilation.GetDiagnostics().Where(d => d.Id == diagnosticId)];
            return ApplyFixesAsync(codeFix, compilation, diags, stubSource);
        }

        private static async Task<string> ApplyFixesAsync(
            CodeFixProvider codeFix,
            CSharpCompilation compilation,
            ImmutableArray<Diagnostic> diags,
            string? stubSource)
        {
            SyntaxTree testTree = compilation.SyntaxTrees.First(t => t.FilePath == "Test.cs");
            Document document = CreateDocument(testTree, stubSource);

            foreach (Diagnostic diag in diags)
            {
                if (diag.Location.SourceTree?.FilePath != "Test.cs")
                {
                    continue;
                }
                List<CodeAction> actions = [];
                var ctx = new CodeFixContext(
                    document,
                    diag,
                    (action, _) => actions.Add(action),
                    CancellationToken.None);
                await codeFix.RegisterCodeFixesAsync(ctx).ConfigureAwait(false);
                if (actions.Count == 0)
                {
                    continue;
                }
                CodeAction first = actions[0];
                ImmutableArray<CodeActionOperation> ops = await first
                    .GetOperationsAsync(CancellationToken.None)
                    .ConfigureAwait(false);
                Solution? newSolution = null;
                foreach (CodeActionOperation op in ops)
                {
                    if (op is ApplyChangesOperation applyOp)
                    {
                        newSolution = applyOp.ChangedSolution;
                        break;
                    }
                }
                if (newSolution != null)
                {
                    document = newSolution.GetDocument(document.Id)!;
                }
            }

            SourceText resultText = await document.GetTextAsync().ConfigureAwait(false);
            return resultText.ToString();
        }

        private static Document CreateDocument(SyntaxTree tree, string? stubSource)
        {
            var workspace = new AdhocWorkspace();
            var projectId = ProjectId.CreateNewId();
            var documentId = DocumentId.CreateNewId(projectId);
            Solution solution = workspace.CurrentSolution
                .AddProject(projectId, "TestProject", "TestProject", LanguageNames.CSharp)
                .WithProjectParseOptions(projectId, tree.Options)
                .AddMetadataReferences(projectId, s_baseReferences)
                .AddDocument(documentId, "Test.cs", tree.GetText());
            if (stubSource != null)
            {
                // the fix binds to, and simplifies names against, the API the stubs model.
                solution = solution.AddDocument(DocumentId.CreateNewId(projectId), "Stubs.cs", stubSource);
            }
            return solution.GetDocument(documentId)!;
        }
    }
}
