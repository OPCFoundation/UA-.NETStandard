// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;

namespace Opc.Ua.SourceGeneration
{
    /// <summary>
    /// Checks the client forwarding methods against the service contract built by the stack generator.
    /// </summary>
    [TestFixture]
    [Category("SourceGeneration")]
    public sealed class SessionServiceGenerationTests
    {
        /// <summary>
        /// Consumer models must not require a reference to Core or emit client implementation classes.
        /// </summary>
        [Test]
        public void SessionServicesRequireClientOptIn()
        {
            GeneratorDriver driver = CSharpGeneratorDriver.Create(new ModelSourceGenerator());
            GeneratorDriverRunResult result = driver.RunGenerators(CSharpCompilation.Create("Consumer")).GetRunResult();
            Assert.That(result.Diagnostics, Is.Empty);
            Assert.That(result.GeneratedTrees, Is.Empty);
        }

        /// <summary>
        /// Each inherited service reaches the same method on the pinned client. The engine owns
        /// notification receipt, and opening or closing the session must not require a generation.
        /// </summary>
        [Test]
        public void SessionStubsReuseTheCompleteCoreContract()
        {
            CSharpCompilation compilation = ModelDependencyScannerTests.CreateStackCompilation("Client");
            INamedTypeSymbol contract = compilation.GetTypeByMetadataName("Opc.Ua.ISessionClientMethods")!;
            string[] services = [.. contract.AllInterfaces.Add(contract)
                .SelectMany(i => i.GetMembers().OfType<IMethodSymbol>()).Select(m => m.Name)];
            string[] control = ["CreateSessionAsync", "ActivateSessionAsync", "CloseSessionAsync", "CancelAsync"];
            var options = new AnalyzerOptionsProvider(new Dictionary<string, string>
            {
                ["build_property.ModelSourceGeneratorSessionServices"] = "true"
            });
            GeneratorDriver driver = CSharpGeneratorDriver.Create(new ModelSourceGenerator())
                .WithUpdatedAnalyzerConfigOptions(options);
            GeneratorDriverRunResult result = driver.RunGenerators(compilation).GetRunResult();
            Assert.That(result.Diagnostics, Is.Empty);
            SyntaxNode root = result.GeneratedTrees.Single().GetRoot();
            Assert.That(root.DescendantNodes().OfType<InterfaceDeclarationSyntax>(), Is.Empty);

            Dictionary<string, MethodDeclarationSyntax> adapter = Methods("ComplexTypeServiceAdapter");
            Dictionary<string, MethodDeclarationSyntax> session = Methods("Session");
            string bypassCode = adapter["BypassesDelivery"].ToString();
            adapter.Remove("BypassesDelivery");
            Assert.That(bypassCode, Does.Contain("BrowseNextRequest { ReleaseContinuationPoints: true }")
                .And.Contain("HistoryReadRequest { ReleaseContinuationPoints: true }")
                .And.Contain("QueryNextRequest { ReleaseContinuationPoint: true }"));
            Assert.That(adapter.Keys, Is.EquivalentTo(services));
            Assert.That(session.Keys, Is.EquivalentTo(services.Except(control)));
            foreach (string name in control)
            {
                Assert.That(adapter[name].ToString(), Does.Contain($"session.{name}("));
                Assert.That(bypassCode, Does.Contain(name[..^5] + "Request"));
            }
            foreach (string name in session.Keys)
            {
                Assert.That(session[name].ToString(), Does.Contain($"base.{name}(")
                    .And.Contain($"m_serviceAdapter.{name}("));
                Assert.That(adapter[name].ToString(), Does
                    .Contain("ExecuteDeliveryAsync(request, requestHeader == null,")
                    .And.Contain($"next.{name}(useDefaults ? null : prepared.RequestHeader"));
            }
            INamedTypeSymbol subscriptions = contract.AllInterfaces.Single(
                i => i.Name == "ISubscriptionServiceSetClientMethods");
            Assert.That(Methods("SessionEngineContext").Keys, Is.EquivalentTo(subscriptions.GetMembers()
                .OfType<IMethodSymbol>().Select(m => m.Name).Except(["PublishAsync", "RepublishAsync"])));

            Dictionary<string, MethodDeclarationSyntax> Methods(string type)
            {
                return root.DescendantNodes().OfType<ClassDeclarationSyntax>()
                    .Single(c => c.Identifier.ValueText == type).Members.OfType<MethodDeclarationSyntax>()
                    .ToDictionary(m => m.Identifier.ValueText);
            }
        }
    }
}
