// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Export;

namespace Opc.Ua.Wot.Exporter.Tests
{
    /// <summary>
    /// Tests command input, file output, and fault reports.
    /// </summary>
    [TestFixture]
    public sealed partial class ExportCommandTests
    {
        /// <summary>
        /// Creates isolated input and output folders.
        /// </summary>
        [SetUp]
        public void SetUp()
        {
            m_folder = Path.Combine(Path.GetTempPath(), "wot-export-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(m_folder);
            m_output = new StringWriter(CultureInfo.InvariantCulture);
            m_error = new StringWriter(CultureInfo.InvariantCulture);
            m_command = new ExportCommand(m_output, m_error, getEnvironmentVariable: _ => null);
        }

        /// <summary>
        /// Removes files made by this test only.
        /// </summary>
        [TearDown]
        public void TearDown()
        {
            m_output.Dispose();
            m_error.Dispose();
            Directory.Delete(m_folder, recursive: true);
        }

        /// <summary>
        /// Rejects missing or extra arguments.
        /// </summary>
        [Test]
        public async Task InvalidArgumentsReturnUsageErrorAsync()
        {
            foreach (string[] args in (string[][])[[], ["one", "two", "three"], ["--unknown"]])
            {
                int code = await m_command.RunAsync(args).ConfigureAwait(false);
                Assert.That(code, Is.EqualTo(2));
            }
            Assert.That(m_error.ToString(), Does.Contain("ERROR:"));
        }

        /// <summary>
        /// Shows help without a required source.
        /// </summary>
        [Test]
        public async Task HelpReturnsSuccessAsync()
        {
            int code = await m_command.RunAsync(["--help"]).ConfigureAwait(false);
            Assert.That(code, Is.Zero);
            Assert.That(m_output.ToString(), Does.Contain("Usage:"));
            Assert.That(Directory.EnumerateFileSystemEntries(m_folder), Is.Empty);
        }

        /// <summary>
        /// Uses one verified conversion rather than repeating provider work during output.
        /// </summary>
        [Test]
        public async Task ExportConvertsEachSourceOnlyOnceAsync()
        {
            const string xml = """
                <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd">
                  <NamespaceUris><Uri>https://test.export</Uri></NamespaceUris>
                  <Models><Model ModelUri="https://test.export" Version="1.0" /></Models>
                  <UAObjectType NodeId="ns=1;i=1" BrowseName="1:PumpType">
                    <References><Reference ReferenceType="i=45" IsForward="false">i=58</Reference></References>
                  </UAObjectType>
                  <UAVariable NodeId="ns=1;i=2" BrowseName="1:Speed" DataType="i=11">
                    <References>
                      <Reference ReferenceType="i=47" IsForward="false">ns=1;i=1</Reference>
                      <Reference ReferenceType="i=46">ns=1;i=3</Reference>
                      <Reference ReferenceType="i=40">i=2368</Reference>
                    </References>
                  </UAVariable>
                  <UAVariable NodeId="ns=1;i=3" BrowseName="EngineeringUnits" DataType="i=887">
                    <References>
                      <Reference ReferenceType="i=46" IsForward="false">ns=1;i=2</Reference>
                      <Reference ReferenceType="i=40">i=68</Reference>
                    </References>
                    <Value>
                      <ExtensionObject xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                        <TypeId><Identifier>i=888</Identifier></TypeId>
                        <Body><EUInformation>
                          <NamespaceUri>http://www.opcfoundation.org/UA/units/un/cefact</NamespaceUri>
                          <UnitId>4405559</UnitId><DisplayName><Text>Hz</Text></DisplayName>
                          <Description><Text>hertz</Text></Description>
                        </EUInformation></Body>
                      </ExtensionObject>
                    </Value>
                  </UAVariable>
                </UANodeSet>
                """;
            var provider = new CountingUnitMappingProvider();
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml));
            UANodeSet source = UANodeSet.Read(stream)!;
            WotConversionResult<WotDocumentSet> result = await WotNodeSetConverter.FromNodeSetDocumentsAsync(
                source, "model.TM.json",
                options: new WotNodeSetConverterOptions { UnitMappingProvider = provider },
                nodeResolver: WotDocumentNodeResolver.FromNodeSets([source])).ConfigureAwait(false);
            using WotDocumentSet? documents = result.Value;
            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            int oneConversionCalls = provider.Calls;
            Assert.That(oneConversionCalls, Is.GreaterThan(0));
            provider.Calls = 0;
            string path = Path.Combine(m_folder, "Test.NodeSet2.xml");
            await File.WriteAllTextAsync(path, xml).ConfigureAwait(false);
            var command = new ExportCommand(
                m_output, m_error, unitMappingProvider: provider, getEnvironmentVariable: _ => null);

            int exitCode = await command.RunAsync([path]).ConfigureAwait(false);

            Assert.That(exitCode, Is.Zero, m_error.ToString());
            Assert.That(provider.Calls, Is.EqualTo(oneConversionCalls),
                "Writing registry links must reuse the already verified conversion.");
        }

        /// <summary>
        /// Reports missing modelling rules without changing the emitted Thing Model.
        /// </summary>
        /// <param name="summary">Whether warning summaries are enabled.</param>
        [TestCase(false)]
        [TestCase(true)]
        public async Task UnruledTypePropertiesAreReportedByExporterAsync(bool summary)
        {
            const string xml = """
                <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd">
                  <NamespaceUris><Uri>http://opcfoundation.org/UA/AMLLibs/</Uri></NamespaceUris>
                  <Models><Model ModelUri="http://opcfoundation.org/UA/AMLLibs/" Version="1.00" /></Models>
                  <UAObjectType NodeId="ns=1;i=263" BrowseName="AGV">
                    <References>
                      <Reference ReferenceType="i=45" IsForward="false">i=58</Reference>
                      <Reference ReferenceType="i=46">ns=1;i=264</Reference>
                      <Reference ReferenceType="i=46">ns=1;i=265</Reference>
                    </References>
                  </UAObjectType>
                  <UAVariable NodeId="ns=1;i=264" BrowseName="ID" ParentNodeId="ns=1;i=263">
                    <References><Reference ReferenceType="i=40">i=68</Reference></References>
                  </UAVariable>
                  <UAVariable NodeId="ns=1;i=265" BrowseName="Version" ParentNodeId="ns=1;i=263">
                    <References><Reference ReferenceType="i=40">i=68</Reference></References>
                  </UAVariable>
                </UANodeSet>
                """;
            string path = Path.Combine(m_folder, "AGV.NodeSet2.xml");
            await File.WriteAllTextAsync(path, xml).ConfigureAwait(false);
            string[] arguments = summary ? [path, "--summary-warnings"] : [path];

            int code = await m_command.RunAsync(arguments).ConfigureAwait(false);

            Assert.That(code, Is.Zero, m_error.ToString());
            string diagnostics = m_error.ToString();
            Assert.That(diagnostics, Does.Contain("WOT6066"));
            if (summary)
            {
                Assert.That(diagnostics, Does.Contain("2 warning(s) for UnruledTypeAffordance"));
            }
            else
            {
                Assert.That(diagnostics, Does.Contain("NodeId=ns=1;i=264"));
                Assert.That(diagnostics, Does.Contain("NodeId=ns=1;i=265"));
            }
            string target = Path.Combine(m_folder, "out", "AGV.NodeSet2.xml", "model.TM.json");
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(target).ConfigureAwait(false));
            Assert.Multiple(() =>
            {
                Assert.That(document.RootElement.GetProperty("properties").TryGetProperty("ID", out _), Is.True);
                Assert.That(document.RootElement.GetProperty("properties").TryGetProperty("Version", out _), Is.True);
                Assert.That(document.RootElement.TryGetProperty("tm:optional", out _), Is.False);
            });
        }

        /// <summary>
        /// Exposes required fields of BACnet structure array arguments in the final exported payload schema.
        /// </summary>
        [TestCase("InputArguments", "input", false)]
        [TestCase("InputArguments", "input", true)]
        [TestCase("OutputArguments", "output", false)]
        [TestCase("OutputArguments", "output", true)]
        public async Task BacnetStructureArrayArgumentsRetainNestedRequiredFieldsAsync(
            string argumentProperty, string member, bool optionalAddress)
        {
            string optionalAttribute = optionalAddress ? " IsOptional=\"true\"" : string.Empty;
            string source = $$"""
                <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd">
                  <NamespaceUris><Uri>http://opcfoundation.org/UA/BACnet_V2/</Uri></NamespaceUris>
                  <Models>
                    <Model ModelUri="http://opcfoundation.org/UA/BACnet_V2/" Version="2.00.1" />
                  </Models>
                  <Aliases>
                    <Alias Alias="BACnetObjectIdentifier">ns=1;i=3020</Alias>
                    <Alias Alias="BACnetAddress">ns=1;i=3022</Alias>
                    <Alias Alias="UInt16">i=5</Alias>
                    <Alias Alias="ByteString">i=15</Alias>
                    <Alias Alias="HasSubtype">i=45</Alias>
                  </Aliases>
                  <UAObjectType NodeId="ns=1;i=1011" BrowseName="1:BACnetDeviceType">
                    <References><Reference ReferenceType="HasSubtype" IsForward="false">i=58</Reference></References>
                  </UAObjectType>
                  <UADataType NodeId="ns=1;i=3020" BrowseName="1:BACnetObjectIdentifier">
                    <References><Reference ReferenceType="HasSubtype" IsForward="false">i=7</Reference></References>
                  </UADataType>
                  <UADataType NodeId="ns=1;i=3022" BrowseName="1:BACnetAddress">
                    <References><Reference ReferenceType="HasSubtype" IsForward="false">i=22</Reference></References>
                    <Definition Name="1:BACnetAddress">
                      <Field Name="NetworkNumber" DataType="UInt16" />
                      <Field Name="MacAddress" DataType="ByteString" />
                    </Definition>
                  </UADataType>
                  <UADataType NodeId="ns=1;i=103015" BrowseName="1:BACnetAddressBinding">
                    <References><Reference ReferenceType="HasSubtype" IsForward="false">i=22</Reference></References>
                    <Definition Name="1:BACnetAddressBinding">
                      <Field Name="DeviceObjectIdentifier" DataType="BACnetObjectIdentifier" />
                      <Field Name="DeviceAddress" DataType="BACnetAddress"{{optionalAttribute}} />
                    </Definition>
                  </UADataType>
                  <UAMethod NodeId="ns=1;i=7024" BrowseName="1:AddDeviceAddressBindings" ParentNodeId="ns=1;i=1011">
                    <References>
                      <Reference ReferenceType="i=47" IsForward="false">ns=1;i=1011</Reference>
                      <Reference ReferenceType="i=46">ns=1;i=6271</Reference>
                    </References>
                  </UAMethod>
                  <UAVariable NodeId="ns=1;i=6271" BrowseName="{{argumentProperty}}"
                    ParentNodeId="ns=1;i=7024" DataType="i=296" ValueRank="1" ArrayDimensions="1">
                    <References>
                      <Reference ReferenceType="i=40">i=68</Reference>
                      <Reference ReferenceType="i=46" IsForward="false">ns=1;i=7024</Reference>
                    </References>
                    <Value>
                      <ListOfExtensionObject xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                        <ExtensionObject><TypeId><Identifier>i=297</Identifier></TypeId><Body>
                          <Argument><Name>AddressBindings</Name>
                            <DataType><Identifier>ns=1;i=103015</Identifier></DataType>
                            <ValueRank>1</ValueRank><ArrayDimensions /><Description />
                          </Argument>
                        </Body></ExtensionObject>
                      </ListOfExtensionObject>
                    </Value>
                  </UAVariable>
                </UANodeSet>
                """;
            string path = Path.Combine(m_folder, "BACnet.NodeSet2.xml");
            await File.WriteAllTextAsync(path, source).ConfigureAwait(false);

            int code = await m_command.RunAsync([path]).ConfigureAwait(false);

            Assert.That(code, Is.Zero, m_error.ToString());
            Assert.That(m_error.ToString(), Does.Not.Contain("Incomplete generic WoT schema"));
            string target = Path.Combine(m_folder, "out", "BACnet.NodeSet2.xml", "model.TM.json");
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(target).ConfigureAwait(false));
            JsonElement payload = document.RootElement.GetProperty("actions").GetProperty("AddDeviceAddressBindings")
                .GetProperty(member);
            JsonElement argument = payload.GetProperty("properties").GetProperty("AddressBindings");
            JsonElement item = argument.GetProperty("items");
            Assert.That(item.TryGetProperty("required", out JsonElement required), Is.True,
                "A native type annotation cannot replace the ordinary item schema's required fields.");
            string[] expectedRequired = optionalAddress
                ? ["DeviceObjectIdentifier"]
                : ["DeviceObjectIdentifier", "DeviceAddress"];
            Assert.That(required.EnumerateArray().Select(value => value.GetString()),
                Is.EquivalentTo(expectedRequired));
            JsonElement properties = item.GetProperty("properties");
            Assert.That(properties.GetProperty("DeviceObjectIdentifier").GetProperty("type").GetString(),
                Is.EqualTo("integer"));
            JsonElement address = properties.GetProperty("DeviceAddress");
            Assert.That(address.GetProperty("required").EnumerateArray().Select(value => value.GetString()),
                Is.EquivalentTo(["NetworkNumber", "MacAddress"]));
            Assert.That(address.GetProperty("properties").GetProperty("MacAddress")
                .GetProperty("contentEncoding").GetString(), Is.EqualTo("base64"));
        }

        /// <summary>
        /// Exposes cross-model enum properties and arguments independently of source file order.
        /// </summary>
        [TestCase("A", "Z", -1)]
        [TestCase("Z", "A", -1)]
        [TestCase("A", "Z", 1)]
        [TestCase("Z", "A", 1)]
        public async Task EnumOutputsExposeOrdinaryValueSchemasAsync(
            string methodPrefix, string dataPrefix, int valueRank)
        {
            string method = k_nodeSet.Replace("</NamespaceUris>",
                "<Uri>http://opcfoundation.org/UA/FX/Data/</Uri></NamespaceUris>", StringComparison.Ordinal)
                .Replace("</UANodeSet>", $$"""
                <UAMethod NodeId="ns=1;i=301" BrowseName="1:Verify" ParentNodeId="ns=1;i=1">
                  <References>
                    <Reference ReferenceType="i=47" IsForward="false">ns=1;i=1</Reference>
                    <Reference ReferenceType="i=46">ns=1;i=1359</Reference>
                  </References>
                </UAMethod>
                <UAVariable NodeId="ns=1;i=1359" BrowseName="OutputArguments"
                  ParentNodeId="ns=1;i=301" DataType="i=296" ValueRank="1" ArrayDimensions="1">
                  <References>
                    <Reference ReferenceType="i=40">i=68</Reference>
                    <Reference ReferenceType="i=46" IsForward="false">ns=1;i=301</Reference>
                  </References>
                  <Value>
                    <ListOfExtensionObject xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                      <ExtensionObject><TypeId><Identifier>i=297</Identifier></TypeId><Body>
                        <Argument><Name>VerificationResult</Name>
                          <DataType><Identifier>ns=2;i=3002</Identifier></DataType>
                          <ValueRank>{{valueRank.ToString(CultureInfo.InvariantCulture)}}</ValueRank>
                          <ArrayDimensions /><Description />
                        </Argument>
                      </Body></ExtensionObject>
                    </ListOfExtensionObject>
                  </Value>
                </UAVariable>
                <UAVariable NodeId="ns=1;i=1360" BrowseName="1:VerificationMethod" DataType="ns=2;i=3002">
                  <References>
                    <Reference ReferenceType="i=47" IsForward="false">ns=1;i=1</Reference>
                    <Reference ReferenceType="i=40">i=63</Reference>
                  </References>
                </UAVariable>
                </UANodeSet>
                """, StringComparison.Ordinal);
            const string data = """
                <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd">
                  <NamespaceUris><Uri>http://opcfoundation.org/UA/FX/Data/</Uri></NamespaceUris>
                  <Models><Model ModelUri="http://opcfoundation.org/UA/FX/Data/" Version="1.00.04" /></Models>
                  <UADataType NodeId="ns=1;i=3002" BrowseName="1:FunctionalEntityVerificationResultEnum">
                    <References><Reference ReferenceType="i=45" IsForward="false">i=29</Reference></References>
                    <Definition Name="1:FunctionalEntityVerificationResultEnum">
                      <Field Name="NotSet" Value="0" /><Field Name="Match" Value="1" />
                      <Field Name="Mismatch" Value="2" />
                    </Definition>
                  </UADataType>
                </UANodeSet>
                """;
            string methodName = methodPrefix + ".Method.NodeSet2.xml";
            await File.WriteAllTextAsync(Path.Combine(m_folder, methodName), method).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(m_folder, dataPrefix + ".Data.NodeSet2.xml"), data)
                .ConfigureAwait(false);

            int code = await m_command.RunAsync([m_folder]).ConfigureAwait(false);

            Assert.That(code, Is.Zero, m_error.ToString());
            string target = Path.Combine(m_folder, "out", methodName, "model.TM.json");
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(target).ConfigureAwait(false));
            JsonElement output = document.RootElement.GetProperty("actions").GetProperty("Verify").GetProperty("output");
            JsonElement argument = output.GetProperty("properties").GetProperty("VerificationResult");
            Assert.That(argument.GetProperty("uav:mapToType").GetString(),
                Is.EqualTo("nsu=http://opcfoundation.org/UA/FX/Data/;i=3002"));
            Assert.That(argument.GetProperty("uav:valueRank").GetInt32(), Is.EqualTo(valueRank));
            JsonElement scalar = argument;
            if (valueRank == 1)
            {
                Assert.That(argument.GetProperty("type").GetString(), Is.EqualTo("array"));
                scalar = argument.GetProperty("items");
            }
            Assert.That(scalar.GetProperty("type").GetString(), Is.EqualTo("integer"));
            Assert.That(scalar.GetProperty("oneOf").EnumerateArray()
                .Select(branch => branch.GetProperty("const").GetInt32()), Is.EqualTo([0, 1, 2]));
            Assert.That(scalar.GetProperty("oneOf").EnumerateArray()
                .Select(branch => branch.GetProperty("uav:enumName").GetString()),
                Is.EqualTo(["NotSet", "Match", "Mismatch"]));
            Assert.That(scalar.TryGetProperty("minimum", out _), Is.False);
            Assert.That(scalar.TryGetProperty("maximum", out _), Is.False);
            JsonElement property = document.RootElement.GetProperty("properties").GetProperty("VerificationMethod");
            Assert.That(property.GetProperty("minimum").GetInt32(), Is.EqualTo(int.MinValue));
            Assert.That(property.GetProperty("maximum").GetInt32(), Is.EqualTo(int.MaxValue));
            Assert.That(property.GetProperty("oneOf").EnumerateArray()
                .Select(branch => branch.GetProperty("const").GetInt32()), Is.EqualTo([0, 1, 2]));
        }

        /// <summary>
        /// Exposes AutoID unit properties as EUInformation objects regardless of dependency file order.
        /// </summary>
        [TestCase("A", "Z")]
        [TestCase("Z", "A")]
        public async Task AutoIdRotationalUnitExposesStructureSchemaAsync(string modelPrefix, string corePrefix)
        {
            const string model = """
                <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd">
                  <NamespaceUris><Uri>http://opcfoundation.org/UA/AutoID/</Uri></NamespaceUris>
                  <Models><Model ModelUri="http://opcfoundation.org/UA/AutoID/" Version="1.01" /></Models>
                  <Aliases><Alias Alias="EUInformation">i=887</Alias></Aliases>
                  <UAObjectType NodeId="ns=1;i=1012" BrowseName="1:RtlsDeviceType">
                    <References>
                      <Reference ReferenceType="i=45" IsForward="false">i=58</Reference>
                      <Reference ReferenceType="i=46">ns=1;i=6216</Reference>
                    </References>
                  </UAObjectType>
                  <UAVariable NodeId="ns=1;i=6216" BrowseName="1:RotationalUnit"
                    ParentNodeId="ns=1;i=1012" DataType="EUInformation" AccessLevel="3" UserAccessLevel="3">
                    <DisplayName>RotationalUnit</DisplayName>
                    <References>
                      <Reference ReferenceType="i=37">i=78</Reference>
                      <Reference ReferenceType="i=40">i=68</Reference>
                      <Reference ReferenceType="i=46" IsForward="false">ns=1;i=1012</Reference>
                    </References>
                  </UAVariable>
                </UANodeSet>
                """;
            const string core = """
                <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd">
                  <Models><Model ModelUri="http://opcfoundation.org/UA/" Version="1.05.07" /></Models>
                  <UADataType NodeId="i=887" BrowseName="EUInformation">
                    <DisplayName>EUInformation</DisplayName>
                    <References><Reference ReferenceType="i=45" IsForward="false">i=22</Reference></References>
                    <Definition Name="EUInformation">
                      <Field Name="NamespaceUri" DataType="i=12" />
                      <Field Name="UnitId" DataType="i=6" />
                      <Field Name="DisplayName" DataType="i=21" />
                      <Field Name="Description" DataType="i=21" />
                    </Definition>
                  </UADataType>
                </UANodeSet>
                """;
            string modelName = modelPrefix + ".AutoID.NodeSet2.xml";
            await File.WriteAllTextAsync(Path.Combine(m_folder, modelName), model).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(m_folder, corePrefix + ".Core.NodeSet2.xml"), core)
                .ConfigureAwait(false);

            int code = await m_command.RunAsync([m_folder]).ConfigureAwait(false);

            Assert.That(code, Is.Zero, m_error.ToString());
            string target = Path.Combine(m_folder, "out", modelName, "model.TM.json");
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(target).ConfigureAwait(false));
            JsonElement property = document.RootElement.GetProperty("properties").GetProperty("RotationalUnit");
            Assert.That(property.GetProperty("type").GetString(), Is.EqualTo("object"));
            Assert.That(property.GetProperty("title").GetString(), Is.EqualTo("RotationalUnit"));
            Assert.That(property.GetProperty("uav:mapToType").GetString(), Is.EqualTo("i=887"));
            string[] expectedFields = ["NamespaceUri", "UnitId", "DisplayName", "Description"];
            Assert.That(property.GetProperty("required").EnumerateArray().Select(value => value.GetString()),
                Is.EquivalentTo(expectedFields));
            JsonElement fields = property.GetProperty("properties");
            Assert.That(fields.EnumerateObject().Select(field => field.Name),
                Is.EquivalentTo(expectedFields));
            Assert.That(fields.GetProperty("NamespaceUri").GetProperty("type").GetString(), Is.EqualTo("string"));
            Assert.That(fields.GetProperty("UnitId").GetProperty("type").GetString(), Is.EqualTo("integer"));
            Assert.That(fields.GetProperty("DisplayName").GetProperty("type").GetString(), Is.EqualTo("string"));
            Assert.That(fields.GetProperty("Description").GetProperty("type").GetString(), Is.EqualTo("string"));
            Assert.That(m_error.ToString(), Does.Not.Contain("No ordinary value schema"));
        }

        /// <summary>
        /// Rejects missing option values, duplicate options and registry URLs with ambiguous components.
        /// </summary>
        [TestCase("--registry-base-url")]
        [TestCase("--group-id")]
        [TestCase("--registry-base-url", "urn:registry")]
        [TestCase("--registry-base-url", "https://example.test?query")]
        [TestCase("--registry-base-url", "https://example.test/#fragment")]
        [TestCase("--registry-base-url", "https://user@example.test")]
        [TestCase("--registry-base-url", "https://one.test", "--registry-base-url", "https://two.test")]
        [TestCase("--group-id", "..")]
        [TestCase("--group-id", "")]
        [TestCase("--metadata")]
        [TestCase("--metadata", "one.json", "--metadata", "two.json")]
        [TestCase("--identifier-safe-keys", "--identifier-safe-keys")]
        public async Task InvalidRegistryOptionsReturnUsageErrorAsync(params string[] options)
        {
            int code = await m_command.RunAsync([m_folder, .. options]).ConfigureAwait(false);
            Assert.That(code, Is.EqualTo(2));
            Assert.That(Directory.EnumerateFileSystemEntries(m_folder), Is.Empty);
        }

        /// <summary>
        /// Applies publisher metadata, safe keys, optionality, bounds and locale rules through the command.
        /// </summary>
        [Test]
        public async Task PublisherMetadataAndIdentifierKeysAreAppliedTogetherAsync()
        {
            string source = Path.Combine(m_folder, "Test.NodeSet2.xml");
            string metadata = Path.Combine(m_folder, "publisher.json");
            string xml = k_nodeSet.Replace("</UANodeSet>", """
                <UAVariable NodeId="ns=1;i=10" BrowseName="1:&lt;Link&gt;" SymbolicName="Link" DataType="i=5">
                  <DisplayName Locale="de">Anzahl</DisplayName>
                  <References>
                    <Reference ReferenceType="i=47" IsForward="false">ns=1;i=1</Reference>
                    <Reference ReferenceType="i=37">i=11510</Reference>
                  </References>
                </UAVariable>
                </UANodeSet>
                """, StringComparison.Ordinal);
            await File.WriteAllTextAsync(source, xml).ConfigureAwait(false);
            await File.WriteAllTextAsync(metadata, /*lang=json,strict*/ """
                {
                  "nsu=https://test.export;i=1":{"isStandalone":true},
                  "nsu=https://test.export;i=10":{
                    "name":"export.test.PumpType.Link","eventContractType":["plant.Count.v1"]}
                }
                """).ConfigureAwait(false);
            int code = await m_command.RunAsync([source, "--metadata", metadata, "--identifier-safe-keys"])
                .ConfigureAwait(false);
            Assert.That(code, Is.Zero, m_error.ToString());
            string target = Path.Combine(m_folder, "out", "Test.NodeSet2.xml", "model.TM.json");
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(target).ConfigureAwait(false));
            JsonElement root = document.RootElement;
            Assert.That(root.GetProperty("uav:isStandalone").GetBoolean(), Is.True);
            Assert.That(root.GetProperty("tm:optional")[0].GetString(), Is.EqualTo("/properties/Link"));
            JsonElement property = root.GetProperty("properties").GetProperty("Link");
            Assert.That(property.GetProperty("uav:fullName").GetString(), Is.EqualTo("export.test.PumpType.Link"));
            Assert.That(property.GetProperty("uav:browseName").GetString(), Is.EqualTo("ns1:<Link>"));
            Assert.That(property.GetProperty("maximum").GetInt32(), Is.EqualTo(65535));
            Assert.That(property.GetProperty("@context").GetProperty("title").GetProperty("@language").GetString(),
                Is.EqualTo("de"));
            Assert.That(property.GetProperty("uav:eventContractType")[0].GetString(), Is.EqualTo("plant.Count.v1"));
            Assert.That(m_error.ToString(), Does.Contain("Incomplete WoT inheritance"));
        }

        /// <summary>
        /// Resolves cross-file inheritance and instance type links using the target's actual namespace version.
        /// </summary>
        [TestCase("A", "Z", "42")]
        [TestCase("Z", "A", "42")]
        [TestCase("A", "Z", null)]
        public async Task RegistryLinksUseTargetNamespaceVersionAsync(
            string childPrefix, string parentPrefix, string? parentVersion)
        {
            const string child = """
            <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd">
              <NamespaceUris>
                <Uri>https://child.export</Uri><Uri>http://opcfoundation.org/UA/ADI/</Uri>
              </NamespaceUris>
              <Models><Model ModelUri="https://child.export" Version="1.0">
                <RequiredModel ModelUri="http://opcfoundation.org/UA/ADI/" Version="41" />
              </Model></Models>
              <UAObjectType NodeId="ns=1;i=1" BrowseName="1:ChildType">
                <References><Reference ReferenceType="i=45" IsForward="false">ns=2;i=1</Reference></References>
              </UAObjectType>
              <UAObject NodeId="ns=1;i=2" BrowseName="1:Instance">
                <References><Reference ReferenceType="i=40">ns=2;i=1</Reference></References>
              </UAObject>
            </UANodeSet>
            """;
            string parent = k_nodeSet
                .Replace("https://test.export", "http://opcfoundation.org/UA/ADI/", StringComparison.Ordinal)
                .Replace("PumpType", "AccessorySlotStateMachineType", StringComparison.Ordinal)
                .Replace("Version=\"1.0\"", parentVersion is null ? string.Empty : $"Version=\"{parentVersion}\"",
                    StringComparison.Ordinal);
            string childName = childPrefix + ".Child.NodeSet2.xml";
            string parentName = parentPrefix + ".Parent.NodeSet2.xml";
            await File.WriteAllTextAsync(Path.Combine(m_folder, childName), child).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(m_folder, parentName), parent).ConfigureAwait(false);

            int code = await m_command.RunAsync([m_folder]).ConfigureAwait(false);

            if (parentVersion is null)
            {
                Assert.That(code, Is.EqualTo(1));
                Assert.That(m_error.ToString(), Does.Contain("No valid Model Version")
                    .And.Contain("http://opcfoundation.org/UA/ADI/"));
                Assert.That(Directory.Exists(Path.Combine(m_folder, "out")), Is.False);
                return;
            }
            Assert.That(code, Is.Zero, m_error.ToString());
            const string expectedHref = "https://opcfoundation.org/thingmodelgroups/opcua/thingmodels/" +
                "aacc8e0db1e57bb41a53019c162369a4f63680be6ee5c292d67f70f613274d26/versions/42";
            string[] childPaths = Directory.GetFiles(Path.Combine(m_folder, "out", childName));
            Assert.That(childPaths, Has.Length.EqualTo(2));
            foreach (string path in childPaths)
            {
                using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path).ConfigureAwait(false));
                JsonElement root = document.RootElement;
                bool type = root.GetProperty("uav:id").GetString() == "nsu=https://child.export;i=1";
                JsonElement link = root.GetProperty("links").EnumerateArray().Single(link =>
                    link.GetProperty("rel").GetString() == (type ? "tm:extends" : "ua:HasTypeDefinition"));
                Assert.That(link.GetProperty("href").GetString(), Is.EqualTo(expectedHref));
                Assert.That(link.GetProperty("type").GetString(), Is.EqualTo("application/tm+json"));
                Assert.That(link.GetProperty("rel").GetString(),
                    Is.EqualTo(type ? "tm:extends" : "ua:HasTypeDefinition"));
                if (type)
                {
                    Assert.That(root.GetProperty("links").EnumerateArray().Any(link =>
                        link.GetProperty("rel").GetString() == "ua:HasSupertype" &&
                        link.GetProperty("href").GetString() == "nsu=http://opcfoundation.org/UA/ADI/;i=1"),
                        Is.True);
                    Assert.That(root.GetProperty("version").GetProperty("model").GetString(), Is.EqualTo("1.0"));
                }
            }
            using var target = JsonDocument.Parse(await File.ReadAllTextAsync(
                Path.Combine(m_folder, "out", parentName, "model.TM.json")).ConfigureAwait(false));
            Assert.That(target.RootElement.GetProperty("id").GetString(),
                Is.EqualTo("urn:org.opcfoundation.UA.ADI.AccessorySlotStateMachineType"));
            Assert.That(target.RootElement.GetProperty("version").GetProperty("model").GetString(), Is.EqualTo("42"));
            using var exported = new WotDocumentSet("model.TM.json", [
                new WotDocumentSetEntry("model.TM.json", WotDocument.Parse(await File.ReadAllBytesAsync(
                    Path.Combine(m_folder, "out", childName, "model.TM.json")).ConfigureAwait(false)))
            ]);
            WotConversionResult<UANodeSet> restored = await WotNodeSetConverter.ToNodeSetAsync(exported)
                .ConfigureAwait(false);
            Assert.That(restored.Success, Is.True,
                string.Join(Environment.NewLine, restored.Diagnostics.Select(diagnostic => diagnostic.ToString())));
            UAObjectType restoredType = restored.Value!.Items!.OfType<UAObjectType>().Single();
            Assert.That(restoredType.References!.Any(reference => !reference.IsForward &&
                reference.ReferenceType is "HasSubtype" or "i=45" &&
                reference.Value == "ns=2;i=1"), Is.True);
        }

        /// <summary>
        /// Applies environment configuration and CLI overrides to sibling models and encodes path components.
        /// </summary>
        /// <exception cref="InvalidOperationException"></exception>
        [TestCase("https://example.test/registry/", false)]
        [TestCase("https://ignored.test", true)]
        [TestCase("not a URL", true)]
        public async Task RegistryOptionsApplyToLocalModelLinksAsync(string environmentUrl, bool useCli)
        {
            string source = Path.Combine(m_folder, "Test.NodeSet2.xml");
            using (var input = new MemoryStream(Encoding.UTF8.GetBytes(k_nodeSet)))
            {
                UANodeSet nodeSet = UANodeSet.Read(input) ??
                    throw new InvalidOperationException("The test NodeSet could not be read.");
                nodeSet.Items![1].References![0].Value = "ns=1;i=1";
                using var buffer = new MemoryStream();
                nodeSet.Write(buffer);
                await File.WriteAllBytesAsync(source, buffer.ToArray()).ConfigureAwait(false);
            }

            var command = new ExportCommand(m_output, m_error, getEnvironmentVariable:
                name => name == "OPCUA_WOT_REGISTRY_BASE_URL" ? environmentUrl : null);
            string[] args = useCli
                ? ["--registry-base-url", "https://example.test/registry/", source, "--group-id", "OPC UA/models"]
                : [source, "--group-id", "OPC UA/models"];
            int code = await command.RunAsync(args).ConfigureAwait(false);

            Assert.That(code, Is.Zero, m_error.ToString());
            string target = Path.Combine(m_folder, "out", "Test.NodeSet2.xml", "model.TM.json-valvetype");
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(target).ConfigureAwait(false));
            JsonElement link = document.RootElement.GetProperty("links").EnumerateArray().Single(link =>
                link.GetProperty("rel").GetString() == "tm:extends");
            Assert.That(link.GetProperty("href").GetString(),
                Does.StartWith("https://example.test/registry/thingmodelgroups/OPC%20UA%2Fmodels/thingmodels/")
                    .And.EndsWith("/versions/1.0"));
            Assert.That(link.GetProperty("rel").GetString(), Is.EqualTo("tm:extends"));
        }

        /// <summary>
        /// Rejects an invalid environment URL when no CLI override is supplied.
        /// </summary>
        [Test]
        public async Task InvalidRegistryEnvironmentReturnsUsageErrorAsync()
        {
            var command = new ExportCommand(m_output, m_error, getEnvironmentVariable: _ => "not a URL");

            int code = await command.RunAsync([m_folder]).ConfigureAwait(false);

            Assert.That(code, Is.EqualTo(2));
            Assert.That(Directory.EnumerateFileSystemEntries(m_folder), Is.Empty);
        }

        /// <summary>
        /// Rejects different types from separate sources that claim the same registry resources.
        /// </summary>
        [Test]
        public async Task DuplicateResourceClaimsAcrossSourcesWriteNoFilesAsync()
        {
            string second = k_nodeSet.Replace("NodeId=\"ns=1;i=1\"", "NodeId=\"ns=1;i=3\"", StringComparison.Ordinal)
                .Replace("NodeId=\"ns=1;i=2\"", "NodeId=\"ns=1;i=4\"", StringComparison.Ordinal);
            await File.WriteAllTextAsync(Path.Combine(m_folder, "First.NodeSet2.xml"), k_nodeSet).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(m_folder, "Second.NodeSet2.xml"), second).ConfigureAwait(false);

            int code = await m_command.RunAsync([m_folder]).ConfigureAwait(false);

            Assert.That(code, Is.EqualTo(1));
            Assert.That(m_error.ToString(), Does.Contain("ambiguous"));
            Assert.That(Directory.Exists(Path.Combine(m_folder, "out")), Is.False);
        }

        /// <summary>
        /// Rejects a missing path and a folder with no input files.
        /// </summary>
        [Test]
        public async Task MissingSourceAndEmptySourceReturnInputErrorAsync()
        {
            int missing = await m_command.RunAsync([Path.Combine(m_folder, "missing")]).ConfigureAwait(false);
            Assert.That(missing, Is.EqualTo(2));
            Assert.That(await m_command.RunAsync([m_folder]).ConfigureAwait(false), Is.EqualTo(2));
        }

        /// <summary>
        /// Writes each model, reports progress, and does not read the output tree.
        /// </summary>
        [Test]
        public async Task RecursiveExportUsesDefaultOutputAndIsStableAsync()
        {
            string child = Path.Combine(m_folder, "child");
            Directory.CreateDirectory(child);
            await File.WriteAllTextAsync(Path.Combine(child, "Test.NodeSet2.xml"), k_nodeSet).ConfigureAwait(false);
            string excluded = Path.Combine(m_folder, "out");
            Directory.CreateDirectory(excluded);
            await File.WriteAllTextAsync(Path.Combine(excluded, "Bad.NodeSet2.xml"), "invalid").ConfigureAwait(false);

            Assert.That(await m_command.RunAsync([m_folder]).ConfigureAwait(false), Is.Zero, m_error.ToString());
            string target = Path.Combine(excluded, "child", "Test.NodeSet2.xml");
            string[] paths = Directory.GetFiles(target);
            Assert.That(paths, Has.Length.EqualTo(2));
            string[] first = await Task.WhenAll(paths.Select(path => File.ReadAllTextAsync(path)))
                .ConfigureAwait(false);
            foreach (string json in first)
            {
                using var document = JsonDocument.Parse(json);
                Assert.That(document.RootElement.GetProperty("@type").EnumerateArray()
                    .Any(type => type.GetString() == "tm:ThingModel"), Is.True);
            }
            Assert.That(m_output.ToString(), Does.Contain("[1/1]").And.Contain("Wrote 2 Thing Models"));
            Assert.That(await m_command.RunAsync([m_folder]).ConfigureAwait(false), Is.Zero, m_error.ToString());
            string[] second = await Task.WhenAll(paths.Select(path => File.ReadAllTextAsync(path)))
                .ConfigureAwait(false);
            Assert.That(second, Is.EqualTo(first));
            Assert.That(Directory.GetFiles(target, "*.tmp"), Is.Empty);
        }

        /// <summary>
        /// Resolves event ancestry across required models regardless of file order.
        /// </summary>
        [TestCase("i=2041", "uav:eventType", false)]
        [TestCase("i=2782", "uav:eventType", false)]
        [TestCase("i=2782", "uav:eventType", true)]
        [TestCase("i=2915", "uav:eventType", true)]
        [TestCase("i=58", "uav:objectType", false)]
        [TestCase("i=999999", "uav:objectType", false)]
        [TestCase("ns=1;i=1", "uav:objectType", false)]
        public async Task ExportResolvesRequiredModelEventAncestryAsync(
            string ancestorId,
            string expectedType,
            bool additionalRoot)
        {
            string child = """
            <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd">
              <NamespaceUris><Uri>https://child.export</Uri><Uri>https://parent.export</Uri></NamespaceUris>
              <Models><Model ModelUri="https://child.export" Version="1.0">
                <RequiredModel ModelUri="https://parent.export" Version="1.0" />
              </Model></Models>
              <UAObjectType NodeId="ns=1;i=1" BrowseName="1:ChildType">
                <DisplayName>ChildType</DisplayName>
                <References><Reference ReferenceType="i=45" IsForward="false">ns=2;i=1</Reference></References>
              </UAObjectType>
            </UANodeSet>
            """;
            if (additionalRoot)
            {
                child = child.Replace("</UANodeSet>", """
                  <UAObjectType NodeId="ns=1;i=2" BrowseName="1:OtherType">
                    <DisplayName>OtherType</DisplayName>
                    <References><Reference ReferenceType="i=45" IsForward="false">i=58</Reference></References>
                  </UAObjectType>
                </UANodeSet>
                """, StringComparison.Ordinal);
            }
            string parent = $$"""
            <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd">
              <NamespaceUris><Uri>https://parent.export</Uri></NamespaceUris>
              <Models><Model ModelUri="https://parent.export" Version="1.0" /></Models>
              <UAObjectType NodeId="ns=1;i=1" BrowseName="1:ParentType">
                <DisplayName>ParentType</DisplayName>
                <References>
                  <Reference ReferenceType="i=45" IsForward="false">{{ancestorId}}</Reference>
                </References>
              </UAObjectType>
            </UANodeSet>
            """;
            await File.WriteAllTextAsync(Path.Combine(m_folder, "A.Child.NodeSet2.xml"), child).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(m_folder, "Z.Parent.NodeSet2.xml"), parent).ConfigureAwait(false);

            int code = await m_command.RunAsync([m_folder]).ConfigureAwait(false);
            Assert.That(code, Is.Zero, m_error.ToString());

            string target = Path.Combine(m_folder, "out", "A.Child.NodeSet2.xml");
            string[] paths = Directory.GetFiles(target);
            Assert.That(paths, Has.Length.EqualTo(additionalRoot ? 2 : 1),
                "Dependency nodes must not become source documents.");
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(
                Path.Combine(target, "model.TM.json")).ConfigureAwait(false));
            JsonElement root = document.RootElement;
            Assert.That(root.GetProperty("@type").EnumerateArray().Select(t => t.GetString()),
                Does.Contain(expectedType));
            if (expectedType == "uav:eventType")
            {
                JsonElement data = root.GetProperty("data");
                Assert.That(data.GetProperty("properties").TryGetProperty("EventId", out _), Is.True);
                if (ancestorId is "i=2782" or "i=2915")
                {
                    Assert.That(data.GetProperty("properties").TryGetProperty("ConditionId", out _), Is.True);
                    Assert.That(data.GetProperty("properties").TryGetProperty("Retain", out _), Is.True);
                    Assert.That(data.GetProperty("required").EnumerateArray().Select(field => field.GetString()),
                        Does.Contain("ConditionId").And.Contain("Retain"));
                }
            }
            else
            {
                Assert.That(root.TryGetProperty("data", out _), Is.False);
            }
        }

        /// <summary>
        /// Resolves shared argument properties through forward references without importing dependency nodes.
        /// </summary>
        /// <exception cref="InvalidOperationException"></exception>
        [TestCase("A", "Z", "valid")]
        [TestCase("Z", "A", "valid")]
        [TestCase("A", "Z", "missing")]
        [TestCase("A", "Z", "invalid")]
        [TestCase("A", "Z", "empty")]
        public async Task ExportResolvesRequiredModelMethodArgumentsAsync(
            string sourcePrefix,
            string dependencyPrefix,
            string metadata)
        {
            const string source = """
            <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd">
              <NamespaceUris><Uri>https://child.export</Uri><Uri>https://arguments.export</Uri></NamespaceUris>
              <Models><Model ModelUri="https://child.export" Version="1.0">
                <RequiredModel ModelUri="https://arguments.export" Version="1.0" />
              </Model></Models>
              <UAObjectType NodeId="ns=1;i=1" BrowseName="1:AssetType">
                <DisplayName>AssetType</DisplayName>
                <References>
                  <Reference ReferenceType="i=45" IsForward="false">i=58</Reference>
                  <Reference ReferenceType="i=47">ns=1;i=7000</Reference>
                </References>
              </UAObjectType>
              <UAMethod NodeId="ns=1;i=7000" BrowseName="2:VerifyAsset" ParentNodeId="ns=1;i=1">
                <DisplayName>VerifyAsset</DisplayName>
                <References>
                  <Reference ReferenceType="i=46">ns=2;i=1422</Reference>
                  <Reference ReferenceType="i=46">ns=2;i=1423</Reference>
                  <Reference ReferenceType="i=47" IsForward="false">ns=1;i=1</Reference>
                </References>
              </UAMethod>
            </UANodeSet>
            """;
            const string dependency = """
            <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd"
                       xmlns:uax="http://opcfoundation.org/UA/2008/02/Types.xsd">
              <NamespaceUris><Uri>https://arguments.export</Uri></NamespaceUris>
              <Models><Model ModelUri="https://arguments.export" Version="1.0" /></Models>
              <UAObjectType NodeId="ns=1;i=1" BrowseName="1:SharedAssetType">
                <DisplayName>SharedAssetType</DisplayName>
                <References><Reference ReferenceType="i=47">ns=1;i=1476</Reference></References>
              </UAObjectType>
              <UAMethod NodeId="ns=1;i=1476" BrowseName="1:VerifyAsset" ParentNodeId="ns=1;i=1">
                <References>
                  <Reference ReferenceType="i=46">ns=1;i=1422</Reference>
                  <Reference ReferenceType="i=46">ns=1;i=1423</Reference>
                </References>
              </UAMethod>
              <UAVariable NodeId="ns=1;i=1422" BrowseName="InputArguments" ParentNodeId="ns=1;i=1476"
                          DataType="i=296" ValueRank="1" ArrayDimensions="1">
                <References><Reference ReferenceType="i=40">i=68</Reference></References>
                <Value><uax:ListOfExtensionObject><uax:ExtensionObject>
                  <uax:TypeId><uax:Identifier>i=297</uax:Identifier></uax:TypeId>
                  <uax:Body><uax:Argument>
                    <uax:Name>VerificationMode</uax:Name>
                    <uax:DataType><uax:Identifier>ns=1;i=3001</uax:Identifier></uax:DataType>
                    <uax:ValueRank>-1</uax:ValueRank><uax:ArrayDimensions />
                  </uax:Argument></uax:Body>
                </uax:ExtensionObject></uax:ListOfExtensionObject></Value>
              </UAVariable>
              <UAVariable NodeId="ns=1;i=1423" BrowseName="OutputArguments" ParentNodeId="ns=1;i=1476"
                          DataType="i=296" ValueRank="1" ArrayDimensions="1">
                <References><Reference ReferenceType="i=40">i=68</Reference></References>
                <Value><uax:ListOfExtensionObject><uax:ExtensionObject>
                  <uax:TypeId><uax:Identifier>i=297</uax:Identifier></uax:TypeId>
                  <uax:Body><uax:Argument>
                    <uax:Name>VerificationErrors</uax:Name>
                    <uax:DataType><uax:Identifier>i=19</uax:Identifier></uax:DataType>
                    <uax:ValueRank>1</uax:ValueRank>
                    <uax:ArrayDimensions><uax:UInt32>0</uax:UInt32></uax:ArrayDimensions>
                  </uax:Argument></uax:Body>
                </uax:ExtensionObject></uax:ListOfExtensionObject></Value>
              </UAVariable>
              <UADataType NodeId="ns=1;i=3001" BrowseName="1:VerificationModeEnum">
                <References><Reference ReferenceType="i=45" IsForward="false">i=29</Reference></References>
                <Definition Name="1:VerificationModeEnum"><Field Name="Identity" Value="0" /></Definition>
              </UADataType>
            </UANodeSet>
            """;
            string sourceName = sourcePrefix + ".Child.NodeSet2.xml";
            await File.WriteAllTextAsync(Path.Combine(m_folder, sourceName), source).ConfigureAwait(false);
            if (metadata != "missing")
            {
                string dependencyText = metadata == "invalid"
                    ? dependency.Replace(
                        "<uax:Identifier>i=297</uax:Identifier>",
                        "<uax:Identifier>i=999</uax:Identifier>", StringComparison.Ordinal)
                    : dependency;
                if (metadata == "empty")
                {
                    var xml = new System.Xml.XmlDocument();
                    xml.LoadXml(dependency);
                    foreach (System.Xml.XmlElement arguments in xml.GetElementsByTagName(
                        "ListOfExtensionObject", "http://opcfoundation.org/UA/2008/02/Types.xsd"))
                    {
                        arguments.RemoveAll();
                    }
                    dependencyText = xml.OuterXml;
                }
                await File.WriteAllTextAsync(
                    Path.Combine(m_folder, dependencyPrefix + ".Arguments.NodeSet2.xml"), dependencyText)
                    .ConfigureAwait(false);
            }

            int code = await m_command.RunAsync([m_folder]).ConfigureAwait(false);
            if (metadata is "missing" or "invalid")
            {
                Assert.That(code, Is.EqualTo(1));
                Assert.That(m_error.ToString(),
                    Does.Contain("argument metadata").And.Contain("nsu=https://arguments.export;i=1422"));
                Assert.That(Directory.Exists(Path.Combine(m_folder, "out", sourceName)), Is.False);
                return;
            }
            Assert.That(code, Is.Zero, m_error.ToString());

            string[] paths = Directory.GetFiles(Path.Combine(m_folder, "out", sourceName));
            Assert.That(paths, Has.Length.EqualTo(1), "Dependency nodes must remain in their own source partition.");
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(paths[0]).ConfigureAwait(false));
            JsonElement action = document.RootElement.GetProperty("actions").GetProperty("VerifyAsset");
            if (metadata == "empty")
            {
                Assert.That(action.TryGetProperty("input", out _), Is.False);
                Assert.That(action.TryGetProperty("output", out _), Is.False);
                return;
            }
            Assert.That(action.TryGetProperty("input", out JsonElement input), Is.True);
            Assert.That(action.TryGetProperty("output", out JsonElement output), Is.True);
            Assert.That(input.GetProperty("uav:argumentLayout").GetString(), Is.EqualTo("named"));
            Assert.That(input.GetProperty("uav:fieldOrder")[0].GetString(), Is.EqualTo("VerificationMode"));
            JsonElement mode = input.GetProperty("properties").GetProperty("VerificationMode");
            Assert.That(mode.GetProperty("type").GetString(), Is.EqualTo("integer"));
            Assert.That(mode.GetProperty("uav:mapToType").GetString(),
                Is.EqualTo("nsu=https://arguments.export;i=3001"));
            Assert.That(output.GetProperty("uav:argumentLayout").GetString(), Is.EqualTo("named"));
            Assert.That(output.GetProperty("uav:fieldOrder")[0].GetString(), Is.EqualTo("VerificationErrors"));
            JsonElement errors = output.GetProperty("properties").GetProperty("VerificationErrors");
            Assert.That(errors.GetProperty("type").GetString(), Is.EqualTo("array"));
            Assert.That(errors.GetProperty("uav:valueRank").GetInt32(), Is.EqualTo(1));
            Assert.That(errors.GetProperty("uav:mapToType").GetString(), Is.EqualTo("i=19"));

            using var dependencyXml = new MemoryStream(Encoding.UTF8.GetBytes(dependency));
            UANodeSet dependencyNodeSet = UANodeSet.Read(dependencyXml) ??
                throw new InvalidOperationException("The dependency NodeSet could not be read.");
            var resolver = WotDocumentNodeResolver.FromNodeSets([dependencyNodeSet]);
            foreach (string argumentName in (string[])["VerificationMode", "VerificationErrors"])
            {
                string changed = document.RootElement.GetRawText().Replace(
                    "\"" + argumentName + "\"", "\"ChangedArgument\"", StringComparison.Ordinal);
                using var tampered = WotDocument.Parse(Encoding.UTF8.GetBytes(changed));
                WotConversionResult<UANodeSet> restored = await WotNodeSetConverter.ToNodeSetResultAsync(
                    tampered, null, null, null, resolver).ConfigureAwait(false);
                Assert.That(restored.Success, Is.False);
                Assert.That(restored.Diagnostics.Any(
                    diagnostic => diagnostic.Code == WotDiagnosticCode.NativeProjectionConflict), Is.True);
            }
        }

        /// <summary>
        /// Matches catalogue URNs without deriving identity from display text or the BrowseName namespace.
        /// </summary>
        [TestCase("http://opcfoundation.org/UA/ADI/", "1:PumpType", "urn:org.opcfoundation.UA.ADI.PumpType")]
        [TestCase("http://opcfoundation.org/UA/ADI/", "PumpType", "urn:org.opcfoundation.UA.ADI.PumpType")]
        [TestCase("http://opcfoundation.org/UA/ADI/", "1:AccessorySlotStateMachineType",
            "urn:org.opcfoundation.UA.ADI.AccessorySlotStateMachineType")]
        [TestCase("http://opcfoundation.org/UA/", "PumpType", "urn:org.opcfoundation.UA.PumpType")]
        [TestCase("https://opcfoundation.org/UA/MTConnect/v2/", "1:PumpType",
            "urn:org.opcfoundation.UA.MTConnect.v2.PumpType")]
        [TestCase("http://www.opcfoundation.org/UA/2013/01/ISA95", "1:PumpType",
            "urn:org.opcfoundation.www.UA.2013.01.ISA95.PumpType")]
        [TestCase("http://fdi-cooperation.com/OPCUA/FDI5/", "1:PumpType",
            "urn:com.fdi-cooperation.OPCUA.FDI5.PumpType")]
        [TestCase("https://test.export", "1:PumpType", "urn:export.test.PumpType")]
        public async Task ExportGeneratesBaselineModelIdsAsync(
            string namespaceUri, string browseName, string expectedId)
        {
            string source = Path.Combine(m_folder, "Test.NodeSet2.xml");
            string xml = k_nodeSet.Replace("https://test.export", namespaceUri, StringComparison.Ordinal)
                .Replace("BrowseName=\"1:PumpType\"", $"BrowseName=\"{browseName}\"", StringComparison.Ordinal)
                .Replace("<DisplayName>PumpType</DisplayName>", "<DisplayName>A pump</DisplayName>",
                    StringComparison.Ordinal);
            if (namespaceUri == Types.Namespaces.OpcUa)
            {
                xml = xml.Replace("ns=1;i=", "i=100000", StringComparison.Ordinal)
                    .Replace("BrowseName=\"1:", "BrowseName=\"0:", StringComparison.Ordinal);
            }
            await File.WriteAllTextAsync(source, xml).ConfigureAwait(false);

            string metadata = Path.Combine(m_folder, "metadata.json");
            string firstId = namespaceUri == Types.Namespaces.OpcUa ? "i=1000001" : $"nsu={namespaceUri};i=1";
            string secondId = namespaceUri == Types.Namespaces.OpcUa ? "i=1000002" : $"nsu={namespaceUri};i=2";
            await File.WriteAllTextAsync(metadata,
                $$"""
                {
                  "{{firstId}}": {"name": "test.models.PumpType"},
                  "{{secondId}}": {"name": "test.models.ValveType"}
                }
                """).ConfigureAwait(false);
            Assert.That(await m_command.RunAsync([source, "--metadata", metadata]).ConfigureAwait(false),
                Is.Zero, m_error.ToString());

            string target = Path.Combine(m_folder, "out", "Test.NodeSet2.xml", "model.TM.json");
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(target).ConfigureAwait(false));
            Assert.That(document.RootElement.GetProperty("id").GetString(), Is.EqualTo(expectedId));
            Assert.That(document.RootElement.GetProperty("title").GetString(), Is.EqualTo("A pump"));
            string nativeId = namespaceUri == Types.Namespaces.OpcUa ? "i=1000001" : $"nsu={namespaceUri};i=1";
            Assert.That(document.RootElement.GetProperty("uav:id").GetString(), Is.EqualTo(nativeId));
        }

        /// <summary>
        /// Gives every supported type-root kind its own document identity.
        /// </summary>
        [TestCase("UAVariableType", "i=62")]
        [TestCase("UADataType", "i=12")]
        [TestCase("UAReferenceType", "i=31")]
        public async Task ExportGeneratesIdsForOtherTypeKindsAsync(string nodeClass, string parentId)
        {
            string source = Path.Combine(m_folder, "Test.NodeSet2.xml");
            string xml = k_nodeSet.Replace("UAObjectType", nodeClass, StringComparison.Ordinal)
                .Replace(">i=58<", $">{parentId}<", StringComparison.Ordinal);
            await File.WriteAllTextAsync(source, xml).ConfigureAwait(false);

            Assert.That(await m_command.RunAsync([source]).ConfigureAwait(false), Is.Zero, m_error.ToString());

            string target = Path.Combine(m_folder, "out", "Test.NodeSet2.xml", "model.TM.json");
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(target).ConfigureAwait(false));
            Assert.That(document.RootElement.GetProperty("id").GetString(),
                Is.EqualTo("urn:export.test.PumpType"));
        }

        /// <summary>
        /// Registers fallback model roots without discarding the native view or method.
        /// </summary>
        [TestCase("UAView")]
        [TestCase("UAMethod")]
        public async Task FallbackRootModelsAreExportedAsync(string nodeClass)
        {
            string source = Path.Combine(m_folder, "Test.NodeSet2.xml");
            string xml = $$"""
            <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd">
              <NamespaceUris><Uri>https://test.export</Uri></NamespaceUris>
              <Models><Model ModelUri="https://test.export" Version="1.0" /></Models>
              <{{nodeClass}} NodeId="ns=1;i=1" BrowseName="1:Standalone">
                <DisplayName>Standalone</DisplayName>
              </{{nodeClass}}>
            </UANodeSet>
            """;
            await File.WriteAllTextAsync(source, xml).ConfigureAwait(false);

            Assert.That(await m_command.RunAsync([source]).ConfigureAwait(false), Is.Zero, m_error.ToString());

            using var documents = new WotDocumentSet("model.TM.json", [
                new WotDocumentSetEntry("model.TM.json", WotDocument.Parse(await File.ReadAllBytesAsync(
                    Path.Combine(m_folder, "out", "Test.NodeSet2.xml", "model.TM.json")).ConfigureAwait(false)))
            ]);
            JsonElement root = documents.Entries[0].Document.RootElement;
            Assert.That(root.GetProperty("id").GetString(), Is.EqualTo("urn:export.test.Standalone"));
            Assert.That(root.GetProperty("version").GetProperty("model").GetString(), Is.EqualTo("1.0"));
            Assert.That(root.GetProperty("uav:id").GetString(), Is.EqualTo("nsu=https://test.export;i=1"));
            WotConversionResult<UANodeSet> restored = await WotNodeSetConverter.ToNodeSetAsync(documents)
                .ConfigureAwait(false);
            Assert.That(restored.Success, Is.True,
                string.Join(Environment.NewLine, restored.Diagnostics.Select(diagnostic => diagnostic.ToString())));
            Assert.That(restored.Value!.Items, Has.Length.EqualTo(1));
            Assert.That(restored.Value.Items![0].GetType().Name, Is.EqualTo(nodeClass));
        }

        /// <summary>
        /// Keeps a DataType's catalogue identity when dictionary descriptions share its BrowseName.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task DataTypeModelIdIgnoresDictionaryDescriptionNamesAsync(bool descriptionsFirst)
        {
            const string dataType = """
              <UADataType NodeId="ns=1;i=3023" BrowseName="1:DhcpGeoConfCoordinate">
                <DisplayName>DhcpGeoConfCoordinate</DisplayName>
                <References>
                  <Reference ReferenceType="i=45" IsForward="false">i=22</Reference>
                </References>
                <Definition Name="1:DhcpGeoConfCoordinate">
                  <Field Name="LatitudeInteger" DataType="i=4" />
                </Definition>
              </UADataType>
            """;
            const string descriptions = """
              <UAVariable NodeId="ns=1;i=6016" BrowseName="1:BinarySchema" DataType="i=15">
                <References><Reference ReferenceType="i=40">i=72</Reference></References>
              </UAVariable>
              <UAVariable NodeId="ns=1;i=6018" BrowseName="1:XmlSchema" DataType="i=15">
                <References><Reference ReferenceType="i=40">i=72</Reference></References>
              </UAVariable>
              <UAVariable NodeId="ns=1;i=6189" BrowseName="1:DhcpGeoConfCoordinate"
                  ParentNodeId="ns=1;i=6016" DataType="i=12">
                <References>
                  <Reference ReferenceType="i=40">i=69</Reference>
                  <Reference ReferenceType="i=47" IsForward="false">ns=1;i=6016</Reference>
                </References>
              </UAVariable>
              <UAVariable NodeId="ns=1;i=6190" BrowseName="1:DhcpGeoConfCoordinate"
                  ParentNodeId="ns=1;i=6018" DataType="i=12">
                <References>
                  <Reference ReferenceType="i=40">i=69</Reference>
                  <Reference ReferenceType="i=47" IsForward="false">ns=1;i=6018</Reference>
                </References>
              </UAVariable>
            """;
            string xml = $$"""
            <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd">
              <NamespaceUris><Uri>http://opcfoundation.org/UA/AutoID/</Uri></NamespaceUris>
              <Models><Model ModelUri="http://opcfoundation.org/UA/AutoID/" Version="1.01" /></Models>
              {{(descriptionsFirst ? descriptions + dataType : dataType + descriptions)}}
            </UANodeSet>
            """;
            string source = Path.Combine(m_folder, "AutoID.NodeSet2.xml");
            await File.WriteAllTextAsync(source, xml).ConfigureAwait(false);
            string metadata = Path.Combine(m_folder, "metadata.json");
            await File.WriteAllTextAsync(metadata, /*lang=json,strict*/ """
                {
                  "i=69": {"name": "org.opcfoundation.UA.DataTypeDescriptionType"},
                  "i=72": {"name": "org.opcfoundation.UA.DataTypeDictionaryType"},
                  "nsu=http://opcfoundation.org/UA/AutoID/;i=6189": {"name": "AutoID.BinarySchema.Coordinate"},
                  "nsu=http://opcfoundation.org/UA/AutoID/;i=6190": {"name": "AutoID.XmlSchema.Coordinate"}
                }
                """).ConfigureAwait(false);

            Assert.That(await m_command.RunAsync([source, "--metadata", metadata]).ConfigureAwait(false),
                Is.Zero, m_error.ToString());

            string target = Path.Combine(m_folder, "out", "AutoID.NodeSet2.xml");
            var ids = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (string path in Directory.GetFiles(target))
            {
                using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path).ConfigureAwait(false));
                JsonElement root = document.RootElement;
                if (root.TryGetProperty("id", out JsonElement id))
                {
                    ids.Add(root.GetProperty("uav:id").GetString()!, id.GetString());
                }
            }
            Assert.That(ids["nsu=http://opcfoundation.org/UA/AutoID/;i=3023"],
                Is.EqualTo("urn:org.opcfoundation.UA.AutoID.DhcpGeoConfCoordinate"));
        }

        /// <summary>
        /// Disambiguates actual model roots in source order without counting instance names.
        /// </summary>
        [Test]
        public async Task DuplicateModelNamesReceiveBaselineSuffixesAsync()
        {
            const string xml = """
            <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd">
              <NamespaceUris><Uri>http://opcfoundation.org/UA/AMLLibs/</Uri></NamespaceUris>
              <Models><Model ModelUri="http://opcfoundation.org/UA/AMLLibs/" Version="1.0" /></Models>
              <UAObject NodeId="ns=1;i=100" BrowseName="Communication">
                <DisplayName>Communication</DisplayName>
                <References><Reference ReferenceType="i=40">i=58</Reference></References>
              </UAObject>
              <UAObjectType NodeId="ns=1;i=40" BrowseName="Communication">
                <DisplayName>Communication</DisplayName>
                <References><Reference ReferenceType="i=45" IsForward="false">i=58</Reference></References>
              </UAObjectType>
              <UAObjectType NodeId="ns=1;i=179" BrowseName="Communication">
                <DisplayName>Communication</DisplayName>
                <References><Reference ReferenceType="i=45" IsForward="false">i=58</Reference></References>
              </UAObjectType>
            </UANodeSet>
            """;
            string source = Path.Combine(m_folder, "Test.NodeSet2.xml");
            await File.WriteAllTextAsync(source, xml).ConfigureAwait(false);

            string metadata = Path.Combine(m_folder, "metadata.json");
            await File.WriteAllTextAsync(metadata, /*lang=json,strict*/ """
                {
                  "nsu=http://opcfoundation.org/UA/AMLLibs/;i=40": {"name": "test.models.FirstCommunication"},
                  "nsu=http://opcfoundation.org/UA/AMLLibs/;i=179": {"name": "test.models.SecondCommunication"}
                }
                """).ConfigureAwait(false);
            Assert.That(await m_command.RunAsync([source, "--metadata", metadata]).ConfigureAwait(false),
                Is.Zero, m_error.ToString());

            var ids = new Dictionary<string, string?>(StringComparer.Ordinal);
            string target = Path.Combine(m_folder, "out", "Test.NodeSet2.xml");
            foreach (string path in Directory.GetFiles(target))
            {
                using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path).ConfigureAwait(false));
                JsonElement root = document.RootElement;
                if (root.TryGetProperty("id", out JsonElement id))
                {
                    ids.Add(root.GetProperty("uav:id").GetString()!, id.GetString());
                }
            }
            Assert.That(ids, Has.Count.EqualTo(2));
            Assert.That(ids["nsu=http://opcfoundation.org/UA/AMLLibs/;i=40"],
                Is.EqualTo("urn:org.opcfoundation.UA.AMLLibs.Communication_1"));
            Assert.That(ids["nsu=http://opcfoundation.org/UA/AMLLibs/;i=179"],
                Is.EqualTo("urn:org.opcfoundation.UA.AMLLibs.Communication_2"));
        }

        /// <summary>
        /// Keeps an authored document identity carried through native residue.
        /// </summary>
        [Test]
        public async Task ExportPreservesAuthoredModelIdAsync()
        {
            using var original = WotDocument.Parse(Encoding.UTF8.GetBytes(
                /*lang=json,strict*/
                """
            {
              "@context": ["https://www.w3.org/2022/wot/td/v1.1"],
              "@type": ["tm:ThingModel", "uav:objectType"],
              "id": "urn:catalogue:authored:pump",
              "title": "Pump",
              "uav:id": "nsu=https://test.export;i=1",
              "uav:browseName": "nsu=https://test.export;PumpType"
            }
            """));
            UANodeSet nodeSet = WotNodeSetConverter.ToNodeSet(original);
            nodeSet.Models = [new ModelTableEntry { ModelUri = "https://test.export", Version = "2.3" }];
            string source = Path.Combine(m_folder, "Test.NodeSet2.xml");
            using (var buffer = new MemoryStream())
            {
                nodeSet.Write(buffer);
                await File.WriteAllBytesAsync(source, buffer.ToArray()).ConfigureAwait(false);
            }

            Assert.That(await m_command.RunAsync([source]).ConfigureAwait(false), Is.Zero, m_error.ToString());

            string target = Path.Combine(m_folder, "out", "Test.NodeSet2.xml", "model.TM.json");
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(target).ConfigureAwait(false));
            Assert.That(document.RootElement.GetProperty("id").GetString(), Is.EqualTo(original.Id));
        }

        /// <summary>
        /// Keeps processing after a malformed source and returns a failing exit code.
        /// </summary>
        [Test]
        public async Task InvalidFileDoesNotStopOtherFilesAsync()
        {
            await File.WriteAllTextAsync(Path.Combine(m_folder, "A.NodeSet2.xml"), "<broken>").ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(m_folder, "B.NodeSet2.xml"), k_nodeSet).ConfigureAwait(false);
            Assert.That(await m_command.RunAsync(
                [Path.Combine(m_folder, "A.NodeSet2.xml"), Path.GetPathRoot(m_folder)!]).ConfigureAwait(false),
                Is.EqualTo(2));
            string target = Path.Combine(m_folder, "result");
            int code = await m_command.RunAsync([m_folder, target]).ConfigureAwait(false);
            Assert.That(code, Is.EqualTo(1));
            Assert.That(m_error.ToString(), Does.Contain("A.NodeSet2.xml").And.Contain("ERROR:"));
            Assert.That(Directory.GetFiles(target, "*", SearchOption.AllDirectories), Has.Length.EqualTo(2));
        }

        /// <summary>
        /// Excludes an invalid native type context without preventing valid models from being exported.
        /// </summary>
        [Test]
        public async Task InvalidTypeContextDoesNotStopOtherFilesAsync()
        {
            string duplicate = k_nodeSet.Replace(
                "NodeId=\"ns=1;i=2\"", "NodeId=\"ns=1;i=1\"", StringComparison.Ordinal);
            await File.WriteAllTextAsync(Path.Combine(m_folder, "A.NodeSet2.xml"), duplicate).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(m_folder, "B.NodeSet2.xml"), k_nodeSet).ConfigureAwait(false);

            int code = await m_command.RunAsync([m_folder]).ConfigureAwait(false);

            Assert.That(code, Is.EqualTo(1));
            Assert.That(m_error.ToString(), Does.Contain("A.NodeSet2.xml").And.Contain("ERROR:"));
            Assert.That(Directory.GetFiles(Path.Combine(m_folder, "out"), "*", SearchOption.AllDirectories),
                Has.Length.EqualTo(2));
        }

        /// <summary>
        /// Accepts an individual file and rejects output that contains the source.
        /// </summary>
        [Test]
        public async Task FileSourceUsesItsParentForDefaultOutputAsync()
        {
            string source = Path.Combine(m_folder, "Test.NodeSet2.xml");
            await File.WriteAllTextAsync(source, k_nodeSet).ConfigureAwait(false);
            Assert.That(await m_command.RunAsync([source, m_folder]).ConfigureAwait(false), Is.EqualTo(2));
            Assert.That(await m_command.RunAsync([source]).ConfigureAwait(false), Is.Zero, m_error.ToString());
            Assert.That(Directory.GetFiles(Path.Combine(m_folder, "out"), "*", SearchOption.AllDirectories),
                Has.Length.EqualTo(2));
        }

        /// <summary>
        /// Stops before output when the caller cancels.
        /// </summary>
        [Test]
        public async Task CancellationReturnsDistinctExitCodeAsync()
        {
            using var cancellation = new CancellationTokenSource();
            await cancellation.CancelAsync().ConfigureAwait(false);
            int code = await m_command.RunAsync([m_folder], cancellation.Token).ConfigureAwait(false);
            Assert.That(code, Is.EqualTo(130));
            Assert.That(m_error.ToString(), Does.Contain("stopped"));
            Assert.That(Directory.EnumerateFileSystemEntries(m_folder), Is.Empty);
        }

        /// <summary>
        /// Stops discovery when cancellation arrives after enumeration has begun.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task CancellationInterruptsDiscoveryAsync(bool nested)
        {
            await File.WriteAllTextAsync(Path.Combine(m_folder, "A.NodeSet2.xml"), k_nodeSet).ConfigureAwait(false);
            string remaining = nested ? Path.Combine(m_folder, "child") : m_folder;
            Directory.CreateDirectory(remaining);
            await File.WriteAllTextAsync(Path.Combine(remaining, "B.NodeSet2.xml"), k_nodeSet).ConfigureAwait(false);
            using var cancellation = new CancellationTokenSource();
            using IEnumerator<string> files = ExportCommand.FindNodeSets(
                m_folder, Path.Combine(m_folder, "out"), cancellation.Token).GetEnumerator();
            Assert.That(files.MoveNext(), Is.True);

            await cancellation.CancelAsync().ConfigureAwait(false);

            Assert.That(files.MoveNext, Throws.InstanceOf<OperationCanceledException>());
            Assert.That(Directory.Exists(Path.Combine(m_folder, "out")), Is.False);
        }

        /// <summary>
        /// Counts semantic mapping work performed by actual conversions.
        /// </summary>
        private sealed class CountingUnitMappingProvider : IWotUnitMappingProvider
        {
            /// <summary>
            /// Gets or sets the number of mapping requests.
            /// </summary>
            public int Calls { get; set; }

            /// <inheritdoc/>
            public bool TryGetMapping(
                string namespaceUri, int unitId, out string unitIri, out string? quantityKindIri)
            {
                Calls++;
                unitIri = "urn:test:unit";
                quantityKindIri = null;
                return true;
            }
        }

        /// <summary>
        /// Contains two independent type roots.
        /// </summary>
        private const string k_nodeSet = """
        <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd">
          <NamespaceUris><Uri>https://test.export</Uri></NamespaceUris>
          <Models><Model ModelUri="https://test.export" Version="1.0" /></Models>
          <UAObjectType NodeId="ns=1;i=1" BrowseName="1:PumpType">
            <DisplayName>PumpType</DisplayName>
            <References><Reference ReferenceType="i=45" IsForward="false">i=58</Reference></References>
          </UAObjectType>
          <UAObjectType NodeId="ns=1;i=2" BrowseName="1:ValveType">
            <DisplayName>ValveType</DisplayName>
            <References><Reference ReferenceType="i=45" IsForward="false">i=58</Reference></References>
          </UAObjectType>
        </UANodeSet>
        """;

        /// <summary>Stores this test's files.</summary>
        private string m_folder = null!;

        /// <summary>Captures progress messages.</summary>
        private StringWriter m_output = null!;

        /// <summary>Captures diagnostics.</summary>
        private StringWriter m_error = null!;

        /// <summary>Runs this test's command.</summary>
        private ExportCommand m_command = null!;
    }
}
