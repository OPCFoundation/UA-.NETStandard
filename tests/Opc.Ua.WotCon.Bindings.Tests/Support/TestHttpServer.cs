// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.WotCon.Bindings.Tests.Support
{
    /// <summary>
    /// A single response returned by the in-process test HTTP server.
    /// </summary>
    public sealed class TestHttpResponse
    {
        public TestHttpResponse(
            int status, string contentType, byte[] body,
            IReadOnlyDictionary<string, string>? headers = null)
        {
            Status = status;
            ContentType = contentType;
            Body = body;
            Headers = headers;
        }

        public int Status { get; }

        public string ContentType { get; }

        public byte[] Body { get; }

        /// <summary>
        /// Gets optional extra response headers (for example <c>Location</c>).
        /// </summary>
        public IReadOnlyDictionary<string, string>? Headers { get; }

        /// <summary>
        /// Delimits the body by closing the connection instead of declaring its length.
        /// </summary>
        public bool OmitContentLength { get; init; }

        /// <summary>
        /// Optionally pauses the response after headers are sent and before the body is written.
        /// </summary>
        public Func<Task>? BeforeBodyAsync { get; init; }

        public static TestHttpResponse Json(int status, string json)
        {
            return new TestHttpResponse(status, "application/json", Encoding.UTF8.GetBytes(json));
        }

        /// <summary>
        /// Creates a redirect response (default 302) carrying a <c>Location</c> header.
        /// </summary>
        public static TestHttpResponse Redirect(string location, int status = 302)
        {
            return new TestHttpResponse(status, "text/plain", [],
                        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Location"] = location });
        }
    }

    /// <summary>
    /// A parsed request handed to the richer test-server handler.
    /// </summary>
    public sealed class TestHttpRequest
    {
        public TestHttpRequest(string method, string path, byte[] body, IReadOnlyDictionary<string, string> headers)
        {
            Method = method;
            Path = path;
            Body = body;
            Headers = headers;
        }

        public string Method { get; }

        public string Path { get; }

        public byte[] Body { get; }

        public IReadOnlyDictionary<string, string> Headers { get; }
    }

    /// <summary>
    /// A minimal in-process HTTP/1.1 server built on <see cref="TcpListener"/>
    /// (avoiding <c>HttpListener</c> URL-ACL requirements). It routes each request
    /// to a supplied handler and is used for the HTTP executor end-to-end tests.
    /// </summary>
    public sealed class TestHttpServer : IDisposable
    {
        public TestHttpServer(Func<string, string, byte[], TestHttpResponse> handler)
            : this(request => handler(request.Method, request.Path, request.Body))
        {
        }

        public TestHttpServer(Func<TestHttpRequest, TestHttpResponse> handler)
        {
            m_handler = handler;
            m_listener = new TcpListener(IPAddress.Loopback, 0);
            m_listener.Start();
            Port = ((IPEndPoint)m_listener.LocalEndpoint).Port;
            BaseUrl = $"http://127.0.0.1:{Port}";
            m_loop = Task.Run(AcceptLoopAsync);
            ObserveLoopFaults(m_loop);
        }

        public string BaseUrl { get; }

        public int Port { get; }

        public void Dispose()
        {
            Volatile.Write(ref m_stopped, 1);
#if NETFRAMEWORK
            m_listener.Stop();
#else
            m_listener.Dispose();
#endif
        }

        private async Task AcceptLoopAsync()
        {
            while (!IsStopped)
            {
                TcpClient client;
                try
                {
                    client = await m_listener.AcceptTcpClientAsync().ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (SocketException)
                {
                    return;
                }
                _ = Task.Run(() => HandleAsync(client));
            }
        }

        private bool IsStopped => Volatile.Read(ref m_stopped) != 0;

        private static void ObserveLoopFaults(Task loop)
        {
            _ = loop.ContinueWith(
                static task => _ = task.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        private async Task HandleAsync(TcpClient client)
        {
            using (client)
            using (NetworkStream stream = client.GetStream())
            {
                try
                {
                    TestHttpRequest? request = await ReadRequestAsync(stream).ConfigureAwait(false);
                    if (request is null)
                    {
                        return;
                    }
                    TestHttpResponse response = m_handler(request);
                    await WriteResponseAsync(stream, response).ConfigureAwait(false);
                }
                catch (IOException)
                {
                    // Client disconnected.
                }
            }
        }

        private static async Task<TestHttpRequest?> ReadRequestAsync(NetworkStream stream)
        {
            using var header = new MemoryStream();
            byte[] one = new byte[1];
            int matched = 0;
            byte[] terminator = Encoding.ASCII.GetBytes("\r\n\r\n");
            while (matched < terminator.Length)
            {
                int read = await ReadAsync(stream, one, 0).ConfigureAwait(false);
                if (read == 0)
                {
                    return null;
                }
                header.WriteByte(one[0]);
                matched = one[0] == terminator[matched] ? matched + 1 : (one[0] == terminator[0] ? 1 : 0);
            }

            string[] lines = Encoding.ASCII.GetString(header.ToArray()).Split(["\r\n"], StringSplitOptions.None);
            string[] requestLine = lines[0].Split(' ');
            string method = requestLine.Length > 0 ? requestLine[0] : "GET";
            string path = requestLine.Length > 1 ? requestLine[1] : "/";
            int contentLength = 0;
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < lines.Length; i++)
            {
                string line = lines[i];
                int colon = line.IndexOf(':', StringComparison.Ordinal);
                if (colon <= 0)
                {
                    continue;
                }
                string name = line[..colon].Trim();
                string value = line[(colon + 1)..].Trim();
                headers[name] = value;
                if (string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase) &&
                    !int.TryParse(value, out contentLength))
                {
                    contentLength = 0;
                }
            }

            byte[] body = [];
            if (contentLength > 0)
            {
                body = new byte[contentLength];
                int offset = 0;
                while (offset < contentLength)
                {
                    int read = await ReadAsync(stream, body, offset).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }
                    offset += read;
                }
            }
            return new TestHttpRequest(method, path, body, headers);
        }

        private static async Task WriteResponseAsync(NetworkStream stream, TestHttpResponse response)
        {
            byte[] body = response.Body ?? [];
            var builder = new StringBuilder();
            builder.Append("HTTP/1.1 ").Append(response.Status).Append(' ')
                .Append(Reason(response.Status)).Append("\r\n")
                .Append("Content-Type: ").Append(response.ContentType).Append("\r\n");
            if (!response.OmitContentLength)
            {
                builder.Append("Content-Length: ").Append(body.Length).Append("\r\n");
            }
            if (response.Headers is { Count: > 0 })
            {
                foreach (KeyValuePair<string, string> extra in response.Headers)
                {
                    builder.Append(extra.Key).Append(": ").Append(extra.Value).Append("\r\n");
                }
            }
            builder.Append("Connection: close\r\n\r\n");
            byte[] head = Encoding.ASCII.GetBytes(builder.ToString());
            await WriteAsync(stream, head).ConfigureAwait(false);
            if (response.BeforeBodyAsync is { } beforeBody)
            {
                await stream.FlushAsync().ConfigureAwait(false);
                await beforeBody().ConfigureAwait(false);
            }
            if (body.Length > 0)
            {
                await WriteAsync(stream, body).ConfigureAwait(false);
            }
            await stream.FlushAsync().ConfigureAwait(false);
        }

        private static ValueTask<int> ReadAsync(NetworkStream stream, byte[] buffer, int offset)
        {
#if NETFRAMEWORK
            return new ValueTask<int>(stream.ReadAsync(buffer, offset, buffer.Length - offset));
#else
            return stream.ReadAsync(buffer.AsMemory(offset));
#endif
        }

        private static ValueTask WriteAsync(NetworkStream stream, byte[] buffer)
        {
#if NETFRAMEWORK
            return new ValueTask(stream.WriteAsync(buffer, 0, buffer.Length));
#else
            return stream.WriteAsync(buffer);
#endif
        }

        private static string Reason(int status)
        {
            return status switch
            {
                200 => "OK",
                204 => "No Content",
                301 => "Moved Permanently",
                302 => "Found",
                303 => "See Other",
                307 => "Temporary Redirect",
                308 => "Permanent Redirect",
                400 => "Bad Request",
                404 => "Not Found",
                500 => "Internal Server Error",
                _ => "Status"
            };
        }

        private readonly Func<TestHttpRequest, TestHttpResponse> m_handler;
        private readonly TcpListener m_listener;
        private readonly Task m_loop;
        private int m_stopped;
    }
}
