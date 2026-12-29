// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Export;
using Opc.Ua.Server.RuntimeNodeSet;
using Opc.Ua.Server.TestFramework;
using Quickstarts.ReferenceServer;

namespace Opc.Ua.Server.Tests.RuntimeNodeSet
{
    /// <summary>
    /// Loads NodeSets with deep or cyclic hierarchies, as a source of the runtime node
    /// manager and through the fluent import, into a running server.
    /// </summary>
    [TestFixture]
    [Category("RuntimeNodeSet")]
    [Category("Server")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [NonParallelizable]
    public sealed class RuntimeNodeSetHierarchyTests
    {
        private const string kNamespaceUri = "urn:opcfoundation.org:Tests:RuntimeNodeSetHierarchy";
        private const int kDepth = 5_000;

        [Test]
        public async Task DeepParentChainIsLoadedAsync()
        {
            await RunAsync(ReadSource(CreateObjectChain()), configureXml: null, AssertLastNodeIsLoadedAsync)
                .ConfigureAwait(false);
        }

        [Test]
        public async Task DeepTypeChainIsLoadedByTheFluentImportAsync()
        {
            // most derived first: registering the first type registers all its supertypes.
            var types = new StringBuilder();
            for (int ii = kDepth; ii >= 1; ii--)
            {
                AppendObjectType(types, ii, ii == 1 ? "i=58" : "ns=1;i=" + (ii - 1));
            }
            await RunAsync(ReadSource(CreateSeed()), types.ToString(), AssertLastNodeIsLoadedAsync)
                .ConfigureAwait(false);
        }

        [Test]
        public async Task TypeWhichIsItsOwnSupertypeIsRejectedByTheFluentImportAsync()
        {
            var types = new StringBuilder();
            AppendObjectType(types, 1, "ns=1;i=1");

            await AssertStartFailsAsync(types.ToString()).ConfigureAwait(false);
        }

        [Test]
        public async Task TypesWhichAreEachOthersSupertypeAreRejectedByTheFluentImportAsync()
        {
            var types = new StringBuilder();
            AppendObjectType(types, 1, "ns=1;i=2");
            AppendObjectType(types, 2, "ns=1;i=1");

            await AssertStartFailsAsync(types.ToString()).ConfigureAwait(false);
        }

        private static async Task AssertStartFailsAsync(string types)
        {
            Exception exception = (await Assert.CatchAsync(
                () => RunAsync(ReadSource(CreateSeed()), types, _ => Task.CompletedTask)).ConfigureAwait(false))!;

            while (exception is not ServiceResultException { StatusCode: var code } ||
                code != StatusCodes.BadTypeDefinitionInvalid)
            {
                Assert.That(exception.InnerException, Is.Not.Null, exception.ToString());
                exception = exception.InnerException!;
            }
            Assert.That(exception.GetBaseException().Message, Does.Contain("cycle"));
        }

        private static async Task AssertLastNodeIsLoadedAsync(IServerInternal server)
        {
            int ns = server.NamespaceUris.GetIndex(kNamespaceUri);
            NodeState? node = await server.NodeManager
                .FindNodeInAddressSpaceAsync(new NodeId((uint)kDepth, (ushort)ns))
                .ConfigureAwait(false);
            Assert.That(node, Is.Not.Null);
        }

        private static async Task RunAsync(
            RuntimeNodeSetSource source,
            string? configureXml,
            Func<IServerInternal, Task> verify)
        {
            string pkiRoot = Path.Combine(
                TestContext.CurrentContext.WorkDirectory,
                "ua-hierarchy-" + Guid.NewGuid().ToString("N")[..8]);
            var options = new RuntimeNodeSetOptions
            {
                Sources = [source],
                DefaultNamespaceUri = kNamespaceUri
            };
            if (configureXml != null)
            {
                options.Configure = builder =>
                {
                    using var stream = new MemoryStream(Encoding.UTF8.GetBytes(CreateDocument(configureXml)));
                    builder.Import(UANodeSet.Read(stream)!);
                };
            }
            var fixture = new ServerFixture<HierarchyServer>(t => new HierarchyServer(t, options))
            {
                UriScheme = Utils.UriSchemeOpcTcp,
                SecurityNone = true,
                AutoAccept = true
            };
            try
            {
                HierarchyServer server = await fixture.StartAsync(pkiRoot).ConfigureAwait(false);
                await verify(server.CurrentInstance).ConfigureAwait(false);
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
                if (Directory.Exists(pkiRoot))
                {
                    Directory.Delete(pkiRoot, recursive: true);
                }
            }
        }

        private static StreamRuntimeNodeSetSource ReadSource(string items)
        {
            byte[] document = Encoding.UTF8.GetBytes(CreateDocument(items));
            return RuntimeNodeSetSource.FromStream(
                "hierarchy",
                _ => new ValueTask<Stream>(new MemoryStream(document)),
                [kNamespaceUri]);
        }

        private static string CreateDocument(string items)
        {
            return "<UANodeSet xmlns=\"http://opcfoundation.org/UA/2011/03/UANodeSet.xsd\">" +
                $"<NamespaceUris><Uri>{kNamespaceUri}</Uri></NamespaceUris>" +
                $"<Models><Model ModelUri=\"{kNamespaceUri}\" Version=\"1.0.0\" " +
                "PublicationDate=\"2024-06-01T00:00:00Z\">" +
                "<RequiredModel ModelUri=\"http://opcfoundation.org/UA/\" /></Model></Models>" +
                items +
                "</UANodeSet>";
        }

        private static string CreateSeed()
        {
            return "<UAObject NodeId=\"ns=1;i=900001\" BrowseName=\"1:Seed\"><DisplayName>Seed</DisplayName>" +
                "<References><Reference ReferenceType=\"i=40\">i=58</Reference>" +
                "<Reference ReferenceType=\"i=35\" IsForward=\"false\">i=85</Reference></References></UAObject>";
        }

        private static string CreateObjectChain()
        {
            var nodes = new StringBuilder();
            for (int ii = 1; ii <= kDepth; ii++)
            {
                string parent = ii == 1 ? "i=85" : "ns=1;i=" + (ii - 1);
                nodes.Append("<UAObject NodeId=\"ns=1;i=").Append(ii)
                    .Append("\" BrowseName=\"1:N\" ParentNodeId=\"").Append(parent)
                    .Append("\"><DisplayName>N</DisplayName><References>")
                    .Append("<Reference ReferenceType=\"i=40\">i=58</Reference><Reference ReferenceType=\"")
                    .Append(ii == 1 ? "i=35" : "i=47").Append("\" IsForward=\"false\">").Append(parent)
                    .Append("</Reference></References></UAObject>");
            }
            return nodes.ToString();
        }

        private static void AppendObjectType(StringBuilder nodes, int id, string superType)
        {
            nodes.Append("<UAObjectType NodeId=\"ns=1;i=").Append(id).Append("\" BrowseName=\"1:T").Append(id)
                .Append("\"><DisplayName>T</DisplayName><References>")
                .Append("<Reference ReferenceType=\"i=45\" IsForward=\"false\">").Append(superType)
                .Append("</Reference></References></UAObjectType>");
        }

        private sealed class HierarchyServer : ReferenceServer
        {
            public HierarchyServer(ITelemetryContext telemetry, RuntimeNodeSetOptions options)
                : base(telemetry)
            {
                AddNodeManager(new RuntimeNodeSetNodeManagerFactory(options));
            }
        }
    }
}
