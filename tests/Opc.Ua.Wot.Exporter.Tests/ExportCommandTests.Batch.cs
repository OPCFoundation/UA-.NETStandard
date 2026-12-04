// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Opc.Ua.Wot.Exporter.Tests
{
    public sealed partial class ExportCommandTests
    {
        /// <summary>
        /// Reuses shared source conversions without mixing version-specific schemas or registry targets.
        /// </summary>
        [Test]
        public async Task BatchMatchesSeparateVersionSpecificExportsAsync()
        {
            string input = Path.Combine(m_folder, "input");
            string batchOutput = Path.Combine(m_folder, "batch");
            Directory.CreateDirectory(input);
            string[] names = ["Core", "ParentV1", "ParentV2", "First", "Second"];
            string[] xml =
            [
                k_nodeSet.Replace("https://test.export", "https://core.export", StringComparison.Ordinal),
                Parent("1.0", 1),
                Parent("2.0", 2),
                Child("first"),
                Child("second")
            ];
            for (int index = 0; index < names.Length; index++)
            {
                await File.WriteAllTextAsync(Path.Combine(input, names[index] + ".NodeSet2.xml"), xml[index])
                    .ConfigureAwait(false);
            }
            string plan = Path.Combine(m_folder, "batch.json");
            await File.WriteAllTextAsync(plan, /*lang=json,strict*/ """
                {"groups":[
                  {"sources":["Core.NodeSet2.xml","ParentV1.NodeSet2.xml","First.NodeSet2.xml"],
                   "targets":["Core.NodeSet2.xml","ParentV1.NodeSet2.xml","First.NodeSet2.xml"]},
                  {"sources":["Core.NodeSet2.xml","ParentV2.NodeSet2.xml","Second.NodeSet2.xml"],
                   "targets":["ParentV2.NodeSet2.xml","Second.NodeSet2.xml"]}
                ]}
                """).ConfigureAwait(false);

            int result = await m_command.RunAsync([input, batchOutput, "--batch-plan", plan]).ConfigureAwait(false);

            Assert.That(result, Is.Zero, m_error.ToString());
            Assert.That(m_output.ToString().Split("Check source preservation.", StringSplitOptions.None),
                Has.Length.EqualTo(names.Length + 1));
            for (int group = 1; group <= 2; group++)
            {
                string groupInput = Path.Combine(m_folder, "group-" + group);
                string groupOutput = Path.Combine(m_folder, "group-output-" + group);
                Directory.CreateDirectory(groupInput);
                string[] sources = ["Core", "ParentV" + group, group == 1 ? "First" : "Second"];
                foreach (string source in sources)
                {
                    File.Copy(Path.Combine(input, source + ".NodeSet2.xml"),
                        Path.Combine(groupInput, source + ".NodeSet2.xml"));
                }
                Assert.That(await m_command.RunAsync([groupInput, groupOutput]).ConfigureAwait(false),
                    Is.Zero, m_error.ToString());
                foreach (string source in sources)
                {
                    string relative = source + ".NodeSet2.xml";
                    foreach (string file in Directory.GetFiles(Path.Combine(groupOutput, relative)))
                    {
                        byte[] expected = await File.ReadAllBytesAsync(file).ConfigureAwait(false);
                        byte[] actual = await File.ReadAllBytesAsync(
                            Path.Combine(batchOutput, relative, Path.GetFileName(file))).ConfigureAwait(false);
                        Assert.That(actual, Is.EqualTo(expected), relative + "/" + Path.GetFileName(file));
                    }
                }
            }

            static string Parent(string version, int value)
            {
                return $$"""
                    <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd">
                      <NamespaceUris><Uri>https://parent.export</Uri><Uri>https://core.export</Uri></NamespaceUris>
                      <Models><Model ModelUri="https://parent.export" Version="{{version}}">
                        <RequiredModel ModelUri="https://core.export" Version="1.0" />
                      </Model></Models>
                      <UAObjectType NodeId="ns=1;i=1" BrowseName="1:ParentType">
                        <References><Reference ReferenceType="i=45" IsForward="false">ns=2;i=1</Reference></References>
                      </UAObjectType>
                      <UADataType NodeId="ns=1;i=3001" BrowseName="1:Status">
                        <References><Reference ReferenceType="i=45" IsForward="false">i=29</Reference></References>
                        <Definition Name="1:Status"><Field Name="Ready" Value="{{value}}" /></Definition>
                      </UADataType>
                    </UANodeSet>
                    """;
            }

            static string Child(string name)
            {
                return $$"""
                    <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd">
                      <NamespaceUris><Uri>https://{{name}}.export</Uri><Uri>https://parent.export</Uri></NamespaceUris>
                      <Models><Model ModelUri="https://{{name}}.export" Version="1.0" /></Models>
                      <UAObjectType NodeId="ns=1;i=1" BrowseName="1:ChildType">
                        <References><Reference ReferenceType="i=45" IsForward="false">ns=2;i=1</Reference></References>
                      </UAObjectType>
                      <UAVariable NodeId="ns=1;i=2" BrowseName="1:Status" DataType="ns=2;i=3001">
                        <References>
                          <Reference ReferenceType="i=47" IsForward="false">ns=1;i=1</Reference>
                          <Reference ReferenceType="i=40">i=63</Reference>
                        </References>
                      </UAVariable>
                    </UANodeSet>
                    """;
            }
        }

        /// <summary>
        /// Rejects registry resource collisions across separate batch contexts before writing files.
        /// </summary>
        [Test]
        public async Task BatchRejectsDuplicateResourceClaimsAcrossGroupsAsync()
        {
            string input = Path.Combine(m_folder, "input");
            string output = Path.Combine(m_folder, "out");
            string plan = Path.Combine(m_folder, "batch.json");
            Directory.CreateDirectory(input);
            string second = k_nodeSet.Replace("NodeId=\"ns=1;i=1\"", "NodeId=\"ns=1;i=3\"", StringComparison.Ordinal)
                .Replace("NodeId=\"ns=1;i=2\"", "NodeId=\"ns=1;i=4\"", StringComparison.Ordinal);
            await File.WriteAllTextAsync(Path.Combine(input, "First.NodeSet2.xml"), k_nodeSet).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(input, "Second.NodeSet2.xml"), second).ConfigureAwait(false);
            await File.WriteAllTextAsync(plan, /*lang=json,strict*/ """
                {"groups":[
                  {"sources":["First.NodeSet2.xml"],"targets":["First.NodeSet2.xml"]},
                  {"sources":["Second.NodeSet2.xml"],"targets":["Second.NodeSet2.xml"]}
                ]}
                """).ConfigureAwait(false);

            int result = await m_command.RunAsync([input, output, "--batch-plan", plan]).ConfigureAwait(false);

            Assert.That(result, Is.EqualTo(1));
            Assert.That(m_error.ToString(), Does.Contain("ambiguous"));
            Assert.That(Directory.Exists(output), Is.False);
        }

        /// <summary>
        /// Rejects incomplete, repeated, or escaping assignments before writing outputs.
        /// </summary>
        [TestCase(/*lang=json,strict*/ """{"groups":[]}""")]
        [TestCase(/*lang=json,strict*/ """{"groups":[{"sources":["Test.NodeSet2.xml"],"targets":[]}]}""")]
        [TestCase(/*lang=json,strict*/ """
            {"groups":[{"sources":["Test.NodeSet2.xml"],"targets":["Test.NodeSet2.xml"]},
                       {"sources":["Test.NodeSet2.xml"],"targets":["Test.NodeSet2.xml"]}]}
            """)]
        [TestCase(/*lang=json,strict*/ """{"groups":[{"sources":[],"targets":["Test.NodeSet2.xml"]}]}""")]
        [TestCase(/*lang=json,strict*/ """
            {"groups":[{"sources":["../Test.NodeSet2.xml"],"targets":["Test.NodeSet2.xml"]}]}
            """)]
        public async Task InvalidBatchPlanDoesNotWriteOutputsAsync(string json)
        {
            string source = Path.Combine(m_folder, "Test.NodeSet2.xml");
            string plan = Path.Combine(m_folder, "batch.json");
            string output = Path.Combine(m_folder, "out");
            await File.WriteAllTextAsync(source, k_nodeSet).ConfigureAwait(false);
            await File.WriteAllTextAsync(plan, json).ConfigureAwait(false);

            int result = await m_command.RunAsync([source, output, "--batch-plan", plan]).ConfigureAwait(false);

            Assert.That(result, Is.EqualTo(1));
            Assert.That(Directory.Exists(output), Is.False);
            Assert.That(m_error.ToString(), Does.Contain("ERROR:"));
        }

        /// <summary>
        /// Removes invocation-owned staged files after both successful and failed registry writes.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task CommandCleansStagingAfterRegistryWritesAsync(bool invalidVersion)
        {
            string source = Path.Combine(m_folder, "Test.NodeSet2.xml");
            string xml = invalidVersion
                ? k_nodeSet.Replace(" Version=\"1.0\"", string.Empty, StringComparison.Ordinal)
                : k_nodeSet;
            await File.WriteAllTextAsync(source, xml).ConfigureAwait(false);
            string? stagedDirectory = null;
            var command = new ExportCommand(m_output, m_error, getEnvironmentVariable: _ => null, stagingFactory: () =>
            {
                var staging = new ExportStaging();
                stagedDirectory = staging.DirectoryPath;
                return staging;
            });

            int result = await command.RunAsync([source]).ConfigureAwait(false);

            Assert.That(result, Is.EqualTo(invalidVersion ? 1 : 0), m_error.ToString());
            Assert.That(stagedDirectory, Is.Not.Null);
            Assert.That(Directory.Exists(stagedDirectory), Is.False);
        }

        /// <summary>
        /// Bounds warning output only when requested and never hides file errors.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task WarningSummaryIsOptInAndRetainsErrorsAsync(bool summary)
        {
            string types = string.Join(Environment.NewLine, Enumerable.Range(1, 8).Select(index => $$"""
                <UAObjectType NodeId="ns=1;i={{index}}" BrowseName="1:Type{{index}}" SymbolicName="Native{{index}}">
                  <References><Reference ReferenceType="i=45" IsForward="false">i=58</Reference></References>
                </UAObjectType>
                """));
            string xml = $$"""
                <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd">
                  <NamespaceUris><Uri>https://test.export</Uri></NamespaceUris>
                  <Models><Model ModelUri="https://test.export" Version="1.0" /></Models>
                  {{types}}
                </UANodeSet>
                """;
            string source = Path.Combine(m_folder, "Test.NodeSet2.xml");
            await File.WriteAllTextAsync(source, xml).ConfigureAwait(false);
            string[] arguments = summary ? [m_folder, "--summary-warnings"] : [m_folder];

            Assert.That(await m_command.RunAsync(arguments).ConfigureAwait(false), Is.Zero, m_error.ToString());

            string[] lines = m_error.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
            Assert.That(lines.Count(line => line.Contains("WOT3003", StringComparison.Ordinal)),
                Is.EqualTo(summary ? 1 : 8));
            Assert.That(m_error.ToString().Contains("8 warning(s)", StringComparison.Ordinal), Is.EqualTo(summary));
            Assert.That(m_error.ToString(), Does.Contain("NodeId=").Or.Contain("Reference="));
            await File.WriteAllTextAsync(Path.Combine(m_folder, "Broken.NodeSet2.xml"), "invalid")
                .ConfigureAwait(false);

            Assert.That(await m_command.RunAsync(arguments).ConfigureAwait(false), Is.EqualTo(1));
            Assert.That(m_error.ToString(), Does.Contain("ERROR: Broken.NodeSet2.xml:"));
        }
    }
}
