// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.WotCon.Bindings.Observability
{
    /// <summary>
    /// A single dispatch result. Missing acknowledgement does not imply receiver rejection.
    /// </summary>
    internal readonly record struct WotOtlpResponse(
        int Status,
        bool Retry = false,
        bool Unknown = false,
        TimeSpan? RetryAfter = null,
        int Rejected = 0,
        string? Message = null);

    /// <summary>
    /// OTLP/HTTP JSON transport. The host owns the client and the authorization lifetime.
    /// </summary>
    internal static class WotOtlpHttp
    {
        /// <summary>
        /// Creates an isolated client without automatic redirects, cookies or ambient credentials.
        /// </summary>
        internal static HttpClient CreateClient()
        {
            HttpClientHandler? handler = new();
            try
            {
                handler.AllowAutoRedirect = false;
                handler.UseCookies = false;
                handler.CheckCertificateRevocationList = true;
                var client = new HttpClient(handler, disposeHandler: true)
                {
                    Timeout = Timeout.InfiniteTimeSpan
                };
                handler = null;
                return client;
            }
            finally
            {
                handler?.Dispose();
            }
        }

        /// <summary>
        /// Resolves only the declared export credential, never an upstream form's identity.
        /// </summary>
        internal static async ValueTask<AuthenticationHeaderValue?> ResolveAsync(
            IWotCredentialProvider provider,
            WotOtlpBinding binding,
            Uri endpoint,
            CancellationToken cancellationToken)
        {
            var reference = new WotCredentialReference(
                binding.Receiver.CredentialReference, WotSecurityScheme.Bearer,
                WotOtlpBinding.Vocabulary + "OtlpHttp", endpoint.AbsoluteUri, "header", null);
            WotCredential? credential = await provider.ResolveAsync(reference, cancellationToken)
                .ConfigureAwait(false);
            if (credential is null ||
                credential.Scheme != WotSecurityScheme.Bearer ||
                credential.Headers.Count != 1 ||
                credential.QueryParameters.Count != 0 ||
                credential.Properties.Count != 0 ||
                credential.ClientCertificate is not null ||
                !credential.TrustedCertificates.IsEmpty ||
                !credential.Headers.TryGetValue("Authorization", out string? header) ||
                !AuthenticationHeaderValue.TryParse(header, out AuthenticationHeaderValue? authorization) ||
                !string.Equals(authorization.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(authorization.Parameter))
            {
                return null;
            }
            return authorization;
        }

        /// <summary>
        /// Serializes the already authorized subset into one POST. Caller owns the returned request.
        /// </summary>
        internal static HttpRequestMessage CreateRequest(
            Uri endpoint,
            AuthenticationHeaderValue authorization,
            List<WotOtlpRecord> batch,
            WotOtlpBinding binding)
        {
            byte[] bytes = WotOtlpRecord.Encode(batch);
            if (binding.Gzip)
            {
                using var compressed = new MemoryStream();
                using (var compressor = new GZipStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
                {
                    compressor.Write(bytes, 0, bytes.Length);
                }
                bytes = compressed.ToArray();
            }
            var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new ByteArrayContent(bytes)
            };
            request.Headers.Authorization = authorization;
            foreach (KeyValuePair<string, string> header in binding.Receiver.Headers)
            {
                request.Headers.Add(header.Key, header.Value);
            }
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            if (binding.Gzip)
            {
                request.Content.Headers.ContentEncoding.Add("gzip");
            }
            return request;
        }

        /// <summary>
        /// Sends once and reads a bounded OTLP acknowledgement. Receiver text is untrusted.
        /// </summary>
        internal static async Task<WotOtlpResponse> SendAsync(
            HttpClient client,
            HttpRequestMessage request,
            WotOtlpSignal signal,
            int count,
            TimeProvider clock,
            CancellationToken cancellationToken)
        {
            using HttpResponseMessage response = await client.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            int status = (int)response.StatusCode;
            if (status is 429 or 502 or 503 or 504)
            {
                RetryConditionHeaderValue? after = response.Headers.RetryAfter;
                TimeSpan? delay = after?.Delta ?? (after?.Date - clock.GetUtcNow());
                return new WotOtlpResponse(status, Retry: true,
                    RetryAfter: delay < TimeSpan.Zero ? TimeSpan.Zero : delay);
            }
            if (response.StatusCode != HttpStatusCode.OK)
            {
                return new WotOtlpResponse(status);
            }
            HttpContent? content = response.Content;
            if (content is null ||
                content.Headers.ContentLength > kMaxResponseBytes ||
                !string.Equals(content.Headers.ContentType?.MediaType, "application/json",
                    StringComparison.OrdinalIgnoreCase))
            {
                return new WotOtlpResponse(status, Retry: true, Unknown: true);
            }
            try
            {
#if NET6_0_OR_GREATER
                Stream body = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
#else
                Stream body = await content.ReadAsStreamAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
#endif
                // Most successful acknowledgements are just {}. Reserve one byte to detect excess data.
                long? declared = content.Headers.ContentLength;
                byte[] buffer = new byte[(int)(declared ?? kMaxResponseBytes) + 1];
                int length = 0;
                while (length < buffer.Length)
                {
#if NET6_0_OR_GREATER
                    int read = await body.ReadAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false);
#else
                    int read = await body.ReadAsync(buffer, length, buffer.Length - length, cancellationToken)
                        .WaitAsync(cancellationToken).ConfigureAwait(false);
#endif
                    if (read == 0)
                    {
                        if (declared.HasValue && length != declared.Value)
                        {
                            break;
                        }
                        using var document = JsonDocument.Parse(buffer.AsMemory(0, length));
                        return Decode(document.RootElement, signal, count);
                    }
                    length += read;
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or HttpRequestException or
                OperationCanceledException)
            {
                // Headers were received but the response did not acknowledge the batch.
                return new WotOtlpResponse(status, Retry: true, Unknown: true);
            }
            return new WotOtlpResponse(status, Retry: true, Unknown: true);
        }

        private static WotOtlpResponse Decode(JsonElement reply, WotOtlpSignal signal, int count)
        {
            if (reply.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException();
            }
            if (!reply.TryGetProperty("partialSuccess", out JsonElement partial))
            {
                return new WotOtlpResponse(200);
            }
            string key = signal switch
            {
                WotOtlpSignal.Metrics => "rejectedDataPoints",
                WotOtlpSignal.Logs => "rejectedLogRecords",
                _ => "rejectedSpans"
            };
            int rejected = 0;
            if (partial.ValueKind != JsonValueKind.Object ||
                (partial.TryGetProperty(key, out JsonElement value) &&
                    !(value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out rejected)) &&
                    !(value.ValueKind == JsonValueKind.String &&
                        int.TryParse(value.GetString(), NumberStyles.None,
                            CultureInfo.InvariantCulture, out rejected))) ||
                rejected < 0 ||
                rejected > count)
            {
                throw new JsonException();
            }
            string? message = null;
            if (partial.TryGetProperty("errorMessage", out JsonElement text))
            {
                message = text.ValueKind == JsonValueKind.String ? text.GetString() : throw new JsonException();
            }
            return new WotOtlpResponse(200, Rejected: rejected, Message: message);
        }

        private const int kMaxResponseBytes = 65536;
    }
}
