// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#if NET10_0_OR_GREATER
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Opc.Ua.Tools.Tests.Mcp
{
    [TestFixture]
    [NonParallelizable]
    public sealed class McpServerProcessTests
    {
        private const string kHttpToken = "mcp-server-process-tests-http-token-0123456789";

        [Test]
        public async Task HelpCommandStartsAndExitsSuccessfullyAsync()
        {
            using Process process = StartMcpProcess("--help");
            Task<string> standardOutput = process.StandardOutput.ReadToEndAsync();
            Task<string> standardError = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            string output = await standardOutput.ConfigureAwait(false);
            string error = await standardError.ConfigureAwait(false);

            Assert.That(process.ExitCode, Is.Zero);
            Assert.That(error, Does.Contain("OPC UA MCP Server"));
            Assert.That(output + error, Does.Contain("--transport"));
            Assert.That(output + error, Does.Contain("--profile"));
        }

        [TestCase("http")]
        [TestCase("sse")]
        public async Task HttpTransportAliasesExposeOnlyMcpRouteAsync(string transport)
        {
            int port = GetUnusedPort();
            using Process process = StartMcpProcess(
                "--transport",
                transport,
                "--port",
                port.ToString(CultureInfo.InvariantCulture),
                "--profile",
                "core");
            Task<string> standardError = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var client = new HttpClient();
            HttpResponseMessage? mcpResponse = null;

            try
            {
                while (!process.HasExited && !timeout.IsCancellationRequested)
                {
                    try
                    {
                        using HttpRequestMessage request = CreateInitializeRequest(
                            $"http://127.0.0.1:{port}/mcp");
                        mcpResponse = await client.SendAsync(
                            request,
                            timeout.Token).ConfigureAwait(false);
                        break;
                    }
                    catch (HttpRequestException)
                    {
                        await Task.Delay(100, timeout.Token).ConfigureAwait(false);
                    }
                }

                Assert.That(
                    mcpResponse,
                    Is.Not.Null,
                    "Streamable HTTP server did not become ready.");
                using HttpResponseMessage initializedResponse = mcpResponse!;
                Assert.That(initializedResponse.IsSuccessStatusCode, Is.True);

                using HttpRequestMessage anonymousRequest = CreateInitializeRequest(
                    $"http://127.0.0.1:{port}/mcp", authorize: false);
                using HttpResponseMessage anonymousResponse = await client.SendAsync(
                    anonymousRequest,
                    timeout.Token).ConfigureAwait(false);
                Assert.That(anonymousResponse.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

                using HttpRequestMessage rootRequest = CreateInitializeRequest(
                    $"http://127.0.0.1:{port}/");
                using HttpResponseMessage rootResponse = await client.SendAsync(
                    rootRequest,
                    timeout.Token).ConfigureAwait(false);
                Assert.That(rootResponse.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(true);
                }
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }

            string error = await standardError.ConfigureAwait(false);
            Assert.That(
                error,
                Does.Contain("Starting MCP server with Streamable HTTP transport"));
        }

        [Test]
        public async Task StdioCommandStartsWithDiagnosticsEnabledAsync()
        {
            using Process process = StartMcpProcess(
                "--transport",
                "stdio",
                enableDiagnostics: true);
            Task<string> standardError = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            bool running;
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), timeout.Token).ConfigureAwait(false);
                running = !process.HasExited;
                if (running)
                {
                    process.StandardInput.Close();
                }
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(true);
                }
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }

            string error = await standardError.ConfigureAwait(false);
            Assert.That(
                running,
                Is.True,
                $"MCP server exited with code {process.ExitCode}:{Environment.NewLine}{error}");
            Assert.That(process.ExitCode, Is.Zero);
            Assert.That(error, Does.Contain("Starting MCP server with stdio transport"));
            Assert.That(error, Does.Contain("Pcap diagnostics MCP tools"));
        }

        /// <summary>
        /// Verifies that the CLI applies its packaged XML and exposes its application certificate.
        /// </summary>
        [Test]
        public async Task StdioLoadsPackagedConfigurationAndApplicationCertificateAsync()
        {
            DirectoryInfo? tempDirectory = OperatingSystem.IsLinux()
                ? Directory.CreateTempSubdirectory("opcua-mcp-")
                : null;
            string? dataFolder = tempDirectory == null ? null : Path.Combine(tempDirectory.FullName, "data");
            using Process process = StartMcpProcess(
                ["--profile", "core,administration"],
                enableDiagnostics: false,
                dataFolder: dataFolder);
            Task<string> standardError = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            try
            {
                using JsonDocument initialize = await SendRequestAsync(
                    process,
                    "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\"," +
                    "\"params\":{\"protocolVersion\":\"2025-06-18\",\"capabilities\":{}," +
                    "\"clientInfo\":{\"name\":\"Opc.Ua.Tools.Tests\",\"version\":\"1.0\"}}}",
                    1,
                    timeout.Token).ConfigureAwait(false);
                Assert.That(initialize.RootElement.TryGetProperty("result", out _), Is.True);

                await process.StandardInput.WriteLineAsync(
                    """
                    {"jsonrpc":"2.0","method":"notifications/initialized"}
                    """).ConfigureAwait(false);
                await process.StandardInput.FlushAsync(timeout.Token).ConfigureAwait(false);

                using JsonDocument configuration = await SendRequestAsync(
                    process,
                    """
                    {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"GetConfiguration","arguments":{}}}
                    """,
                    2,
                    timeout.Token).ConfigureAwait(false);
                using var values = JsonDocument.Parse(
                    configuration.RootElement.GetProperty("result").GetProperty("content")[0]
                        .GetProperty("text").GetString()!);
                JsonElement quotas = values.RootElement.GetProperty("transportQuotas");
                Assert.That(quotas.GetProperty("maxStringLength").GetInt32(), Is.EqualTo(4194304));
                Assert.That(quotas.GetProperty("channelLifetime").GetInt32(), Is.EqualTo(300000));

                using JsonDocument certificates = await SendRequestAsync(
                    process,
                    "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":" +
                    "{\"name\":\"ListCertificates\",\"arguments\":{\"store\":\"Own\"}}}",
                    3,
                    timeout.Token).ConfigureAwait(false);
                using var ownStore = JsonDocument.Parse(
                    certificates.RootElement.GetProperty("result").GetProperty("content")[0]
                        .GetProperty("text").GetString()!);
                Assert.That(
                    ownStore.RootElement.GetProperty("certificates").EnumerateArray()
                        .Select(cert => cert.GetProperty("subject").GetString()),
                    Has.Some.Contains("CN=OPC UA MCP Server"));
                if (dataFolder != null)
                {
                    Assert.That(Directory.Exists(Path.Combine(
                        dataFolder, "OPC Foundation", "OPC UA MCP Server", "pki", "own")), Is.True);
                }

                process.StandardInput.Close();
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                Assert.That(process.ExitCode, Is.Zero);
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(true);
                }
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                await standardError.ConfigureAwait(false);
                tempDirectory?.Delete(recursive: true);
            }
        }

        [Test]
        public async Task StdioProtocolProvidesActionableErrorsAndExplicitSchemasAsync()
        {
            using Process process = StartMcpProcess("--profile", "full");
            Task<string> standardError = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            try
            {
                using JsonDocument initialize = await SendRequestAsync(
                    process,
                    "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\"," +
                    "\"params\":{\"protocolVersion\":\"2025-06-18\",\"capabilities\":{}," +
                    "\"clientInfo\":{\"name\":\"Opc.Ua.Tools.Tests\",\"version\":\"1.0\"}}}",
                    1,
                    timeout.Token).ConfigureAwait(false);
                Assert.That(initialize.RootElement.TryGetProperty("result", out _), Is.True);

                await process.StandardInput.WriteLineAsync(
                    /*lang=json,strict*/
                                         """
                    {"jsonrpc":"2.0","method":"notifications/initialized"}
                    """).ConfigureAwait(false);
                await process.StandardInput.FlushAsync(timeout.Token).ConfigureAwait(false);

                using JsonDocument listTools = await SendRequestAsync(
                    process,
                    /*lang=json,strict*/
                                         """
                    {"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}
                    """,
                    2,
                    timeout.Token).ConfigureAwait(false);
                JsonElement tools = listTools.RootElement
                    .GetProperty("result")
                    .GetProperty("tools");
                Assert.That(tools.GetArrayLength(), Is.GreaterThan(25));
                foreach (JsonElement tool in tools.EnumerateArray())
                {
                    JsonElement schema = tool.GetProperty("inputSchema");
                    Assert.That(
                        schema.TryGetProperty("required", out _),
                        Is.True,
                        $"Tool {tool.GetProperty("name").GetString()} omits required.");
                }

                JsonElement startCaptureSchema = FindTool(tools, "start_capture")
                    .GetProperty("inputSchema")
                    .GetProperty("properties")
                    .GetProperty("request")
                    .GetProperty("properties")
                    .GetProperty("source");
                AssertCanonicalStringEnum(
                    startCaptureSchema,
                    ["nic", "inproc-client", "inproc-server", "replay"],
                    "inproc-client");

                JsonElement captureNowRequest = FindTool(tools, "capture_now")
                    .GetProperty("inputSchema")
                    .GetProperty("properties")
                    .GetProperty("request")
                    .GetProperty("properties");
                AssertCanonicalStringEnum(
                    captureNowRequest
                        .GetProperty("start")
                        .GetProperty("properties")
                        .GetProperty("source"),
                    ["nic", "inproc-client", "inproc-server", "replay"],
                    "inproc-client");
                AssertCanonicalStringEnum(
                    captureNowRequest.GetProperty("format"),
                    ["pcap", "pcapng", "json", "csv", "text", "service-timeline"],
                    "service-timeline");

                string[] toolNames = ["Connect", "ModifySubscription", "HistoryUpdate", "ExportNodeSet"];
                string[] requiredArguments = ["endpointUrl", "subscriptionId", "nodeId", "filePath"];
                for (int index = 0; index < toolNames.Length; index++)
                {
                    int requestId = index + 3;
                    string request = string.Format(
                        CultureInfo.InvariantCulture,
                        "{{\"jsonrpc\":\"2.0\",\"id\":{0},\"method\":\"tools/call\"," +
                        "\"params\":{{\"name\":\"{1}\",\"arguments\":{{}}}}}}",
                        requestId,
                        toolNames[index]);
                    using JsonDocument response = await SendRequestAsync(
                        process,
                        request,
                        requestId,
                        timeout.Token).ConfigureAwait(false);
                    JsonElement result = response.RootElement.GetProperty("result");
                    string errorText = result
                        .GetProperty("content")[0]
                        .GetProperty("text")
                        .GetString()!;

                    Assert.That(result.GetProperty("isError").GetBoolean(), Is.True);
                    Assert.That(errorText, Does.Contain(toolNames[index]));
                    Assert.That(errorText, Does.Contain(requiredArguments[index]));
                }
            }

            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(true);
                }
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                await standardError.ConfigureAwait(false);
            }
        }

        [Test]
        public async Task StdioProtocolAcceptsCanonicalCaptureEnumNamesAsync()
        {
            using Process process = StartMcpProcess("--profile", "full");
            Task<string> standardError = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            try
            {
                using JsonDocument initialize = await SendRequestAsync(
                    process,
                    "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\"," +
                    "\"params\":{\"protocolVersion\":\"2025-06-18\",\"capabilities\":{}," +
                    "\"clientInfo\":{\"name\":\"Opc.Ua.Tools.Tests\",\"version\":\"1.0\"}}}",
                    1,
                    timeout.Token).ConfigureAwait(false);
                Assert.That(initialize.RootElement.TryGetProperty("result", out _), Is.True);

                await process.StandardInput.WriteLineAsync(
                    /*lang=json,strict*/
                                         """
                    {"jsonrpc":"2.0","method":"notifications/initialized"}
                    """).ConfigureAwait(false);
                await process.StandardInput.FlushAsync(timeout.Token).ConfigureAwait(false);

                using JsonDocument startCapture = await SendRequestAsync(
                    process,
                    "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\"," +
                    "\"params\":{\"name\":\"start_capture\",\"arguments\":{\"request\":" +
                    "{\"source\":\"inproc-client\",\"maxDurationSeconds\":1}}}}",
                    2,
                    timeout.Token).ConfigureAwait(false);
                JsonElement startResult = startCapture.RootElement.GetProperty("result");
                Assert.That(
                    startResult.TryGetProperty("isError", out JsonElement startIsError) &&
                    startIsError.GetBoolean(),
                    Is.False);
                string startText = startResult
                    .GetProperty("content")[0]
                    .GetProperty("text")
                    .GetString()!;
                Assert.That(startText, Does.Contain("inproc-client"));

                using JsonDocument captureNow = await SendRequestAsync(
                    process,
                    "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\"," +
                    "\"params\":{\"name\":\"capture_now\",\"arguments\":{\"request\":" +
                    "{\"start\":{\"source\":\"inproc-client\"},\"durationSeconds\":0," +
                    "\"format\":\"service-timeline\"}}}}",
                    3,
                    timeout.Token).ConfigureAwait(false);
                JsonElement captureNowResult = captureNow.RootElement.GetProperty("result");
                Assert.That(captureNowResult.GetProperty("isError").GetBoolean(), Is.True);
                string errorText = captureNowResult
                    .GetProperty("content")[0]
                    .GetProperty("text")
                    .GetString()!;
                Assert.That(errorText, Does.Contain("Service timeline requires"));
                Assert.That(errorText, Does.Not.Contain("could not be converted"));

                using JsonDocument missingInterface = await SendRequestAsync(
                    process,
                    "{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"tools/call\"," +
                    "\"params\":{\"name\":\"start_capture\",\"arguments\":" +
                    "{\"request\":{\"source\":\"nic\"}}}}",
                    4,
                    timeout.Token).ConfigureAwait(false);
                JsonElement missingInterfaceResult =
                    missingInterface.RootElement.GetProperty("result");
                Assert.That(missingInterfaceResult.GetProperty("isError").GetBoolean(), Is.True);
                string missingInterfaceText = missingInterfaceResult
                    .GetProperty("content")[0]
                    .GetProperty("text")
                    .GetString()!;
                Assert.That(missingInterfaceText, Does.Contain("NIC capture requires 'interfaceName'"));
                Assert.That(missingInterfaceText, Does.Not.Contain("An error occurred invoking"));
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(true);
                }
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                await standardError.ConfigureAwait(false);
            }
        }

        [Test]
        public async Task PubSubProfileSurfacesDiagnosticsErrorsAsync()
        {
            using Process process = StartMcpProcess("--profile", "pubsub");
            Task<string> standardError = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            try
            {
                using JsonDocument initialize = await SendRequestAsync(
                    process,
                    "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\"," +
                    "\"params\":{\"protocolVersion\":\"2025-06-18\",\"capabilities\":{}," +
                    "\"clientInfo\":{\"name\":\"Opc.Ua.Tools.Tests\",\"version\":\"1.0\"}}}",
                    1,
                    timeout.Token).ConfigureAwait(false);
                Assert.That(initialize.RootElement.TryGetProperty("result", out _), Is.True);

                await process.StandardInput.WriteLineAsync(
                    /*lang=json,strict*/
                                         """
                    {"jsonrpc":"2.0","method":"notifications/initialized"}
                    """).ConfigureAwait(false);
                await process.StandardInput.FlushAsync(timeout.Token).ConfigureAwait(false);

                using JsonDocument response = await SendRequestAsync(
                    process,
                    "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\"," +
                    "\"params\":{\"name\":\"pubsub_write_pcap\",\"arguments\":" +
                    "{\"filePath\":\"missing.pcap\"}}}",
                    2,
                    timeout.Token).ConfigureAwait(false);
                JsonElement result = response.RootElement.GetProperty("result");
                Assert.That(result.GetProperty("isError").GetBoolean(), Is.True);
                string errorText = result
                    .GetProperty("content")[0]
                    .GetProperty("text")
                    .GetString()!;
                Assert.That(errorText, Does.Contain("No stopped PubSub capture"));
                Assert.That(errorText, Does.Not.Contain("An error occurred invoking"));
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(true);
                }
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                await standardError.ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Proves the composition primitive holds at the wire level: running
        /// the shipped server with two bounded profiles surfaces the union of
        /// their catalogues, and the shared connection tools appear once
        /// rather than twice. A duplicate would slip past a
        /// <see cref="HashSet{T}"/> of names, so this assertion compares the
        /// total tool count against the unique count directly.
        /// </summary>
        [Test]
        public async Task StdioComposesVisionAndRoboticsProfilesWithoutDuplicatesAsync()
        {
            using Process process = StartMcpProcess("--profile", "vision,robotics");
            Task<string> standardError = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            try
            {
                using JsonDocument initialize = await SendRequestAsync(
                    process,
                    "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\"," +
                    "\"params\":{\"protocolVersion\":\"2025-06-18\",\"capabilities\":{}," +
                    "\"clientInfo\":{\"name\":\"Opc.Ua.Tools.Tests\",\"version\":\"1.0\"}}}",
                    1,
                    timeout.Token).ConfigureAwait(false);
                Assert.That(initialize.RootElement.TryGetProperty("result", out _), Is.True);

                await process.StandardInput.WriteLineAsync(
                    /*lang=json,strict*/
                                         """
                    {"jsonrpc":"2.0","method":"notifications/initialized"}
                    """).ConfigureAwait(false);
                await process.StandardInput.FlushAsync(timeout.Token).ConfigureAwait(false);

                using JsonDocument listTools = await SendRequestAsync(
                    process,
                    /*lang=json,strict*/
                                         """
                    {"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}
                    """,
                    2,
                    timeout.Token).ConfigureAwait(false);
                JsonElement tools = listTools.RootElement
                    .GetProperty("result")
                    .GetProperty("tools");

                var names = new System.Collections.Generic.List<string>(tools.GetArrayLength());
                foreach (JsonElement tool in tools.EnumerateArray())
                {
                    names.Add(tool.GetProperty("name").GetString()!);
                }

                var unique = new System.Collections.Generic.HashSet<string>(names, StringComparer.Ordinal);
                Assert.That(names, Has.Count.EqualTo(83),
                    "Vision + Robotics must publish 83 tools (45 + 44 - 6 shared connection tools).");
                Assert.That(unique, Has.Count.EqualTo(names.Count),
                    "The wire-level catalogue must not contain duplicate tool names.");
                Assert.That(names, Does.Contain("vision_machine_capabilities"));
                Assert.That(names, Does.Contain("vision_machine_relationships"));
                Assert.That(names, Does.Contain("vision_machine_observe"));
                Assert.That(names, Does.Contain("vision_machine_upload_recipe"));
                Assert.That(names, Does.Contain("vision_machine_upload_configuration"));
                Assert.That(names, Does.Contain("vision_machine_download_result"));
                Assert.That(
                    names.FindAll(n => string.Equals(n, "Connect", StringComparison.Ordinal)),
                    Has.Count.EqualTo(1),
                    "Connect must be exposed exactly once when Vision and Robotics are composed.");
                Assert.That(unique, Does.Contain("vision_run_inference"));
                Assert.That(unique, Does.Contain("robotics_submit_joint_move"));
                Assert.That(unique, Does.Contain("robotics_vision_pick"));
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(true);
                }
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                await standardError.ConfigureAwait(false);
            }
        }

        [TestCase("--transport", "unknown")]
        [TestCase("--profile", "unknown")]
        public async Task InvalidOptionValueExitsWithFailureAsync(string option, string value)
        {
            using Process process = StartMcpProcess(option, value);
            Task<string> standardError = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            string error = await standardError.ConfigureAwait(false);

            Assert.That(process.ExitCode, Is.Not.Zero);
            Assert.That(error, Does.Contain("unknown").IgnoreCase);
        }

        private static Process StartMcpProcess(params string[] arguments)
        {
            return StartMcpProcess(arguments, false);
        }

        private static Process StartMcpProcess(
            string firstArgument,
            string secondArgument,
            bool enableDiagnostics)
        {
            return StartMcpProcess(
                [firstArgument, secondArgument],
                enableDiagnostics);
        }

        private static Process StartMcpProcess(
            string[] arguments,
            bool enableDiagnostics,
            string? dataFolder = null)
        {
            string assemblyPath = Path.Combine(
                AppContext.BaseDirectory,
                "Opc.Ua.Mcp.dll");
            var startInfo = new ProcessStartInfo
            {
                FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH")
                    ?? "dotnet",
                WorkingDirectory = AppContext.BaseDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                UseShellExecute = false
            };
            // Override both token sources so an ambient developer token cannot win.
            startInfo.Environment["McpServer__Http__Token"] = kHttpToken;
            startInfo.Environment["OPCUA_MCP_HTTP_TOKEN"] = kHttpToken;
            if (dataFolder != null)
            {
                startInfo.Environment["XDG_DATA_HOME"] = dataFolder;
            }
            if (enableDiagnostics)
            {
                startInfo.Environment["OPCUA_PCAP_ENABLE_DIAGNOSTICS"] = "true";
            }
            startInfo.ArgumentList.Add(assemblyPath);
            foreach (string argument in arguments)
            {
                startInfo.ArgumentList.Add(argument);
            }

            return Process.Start(startInfo)
                ?? throw new InvalidOperationException("Unable to start the MCP server process.");
        }

        private static HttpRequestMessage CreateInitializeRequest(string requestUri, bool authorize = true)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, requestUri)
            {
                Content = new StringContent(
                    "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\"," +
                    "\"params\":{\"protocolVersion\":\"2025-06-18\",\"capabilities\":{}," +
                    "\"clientInfo\":{\"name\":\"Opc.Ua.Tools.Tests\",\"version\":\"1.0\"}}}",
                    Encoding.UTF8,
                    "application/json")
            };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            if (authorize)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", kHttpToken);
            }
            return request;
        }

        private static JsonElement FindTool(JsonElement tools, string name)
        {
            foreach (JsonElement tool in tools.EnumerateArray())
            {
                if (string.Equals(
                    tool.GetProperty("name").GetString(),
                    name,
                    StringComparison.Ordinal))
                {
                    return tool;
                }
            }

            throw new AssertionException($"Tool '{name}' was not returned by tools/list.");
        }

        private static void AssertCanonicalStringEnum(
            JsonElement schema,
            string[] expectedValues,
            string expectedDefault)
        {
            Assert.That(schema.GetProperty("type").GetString(), Is.EqualTo("string"));
            string?[] actualValues = [.. schema.GetProperty("enum")
                .EnumerateArray()
                .Select(static value => value.GetString())];
            Assert.That(actualValues, Is.EqualTo(expectedValues));
            Assert.That(schema.GetProperty("default").GetString(), Is.EqualTo(expectedDefault));
        }

        private static async Task<JsonDocument> SendRequestAsync(
            Process process,
            string request,
            int requestId,
            CancellationToken ct)
        {
            await process.StandardInput.WriteLineAsync(request).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(ct).ConfigureAwait(false);

            while (true)
            {
                string? response = await process.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false) ??
                    throw new InvalidOperationException(
                        $"MCP server exited before responding to request {requestId}.");

                var document = JsonDocument.Parse(response);
                if (document.RootElement.TryGetProperty("id", out JsonElement id) &&
                    id.TryGetInt32(out int responseId) &&
                    responseId == requestId)
                {
                    return document;
                }

                document.Dispose();
            }
        }

        private static int GetUnusedPort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                return ((IPEndPoint)listener.LocalEndpoint).Port;
            }
            finally
            {
                listener.Stop();
            }
        }
    }
}
#endif
