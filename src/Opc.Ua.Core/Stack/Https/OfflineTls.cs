// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#if NET
using System;
using System.Net.Http;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Bindings
{
    /// <summary>
    /// TLS settings for connections whose peer certificate is validated by the OPC UA
    /// certificate validator. The TLS stack builds a chain before it calls the validation
    /// callback; with these settings it only uses locally available certificates.
    /// .NET Framework has no equivalent setting.
    /// </summary>
    internal static class OfflineTls
    {
        /// <summary>
        /// Creates the chain policy for the TLS handshake. Revocation is checked
        /// by the OPC UA certificate validator.
        /// </summary>
        public static X509ChainPolicy CreateChainPolicy()
        {
            return new X509ChainPolicy
            {
                RevocationMode = X509RevocationMode.NoCheck,
                DisableCertificateDownloads = true
            };
        }

        /// <summary>
        /// Creates an HTTP handler that does not follow redirects.
        /// </summary>
        /// <param name="validateServer">Validates the server certificate.</param>
        /// <param name="clientCertificate">
        /// The client certificate, which must outlive the handler. As with
        /// <see cref="HttpClientHandler"/> it is only sent if it allows client authentication.
        /// </param>
        public static SocketsHttpHandler CreateHttpHandler(
            RemoteCertificateValidationCallback? validateServer,
            X509Certificate2? clientCertificate)
        {
            var handler = new SocketsHttpHandler { AllowAutoRedirect = false };
            handler.SslOptions.CertificateChainPolicy = CreateChainPolicy();
            handler.SslOptions.RemoteCertificateValidationCallback = validateServer;
            if (clientCertificate != null && AllowsClientAuthentication(clientCertificate))
            {
                handler.SslOptions.LocalCertificateSelectionCallback =
                    (_, _, _, _, _) => clientCertificate;
            }
            return handler;
        }

        /// <summary>
        /// Connects <paramref name="socket"/> with the TLS options set on it.
        /// </summary>
        public static async Task ConnectAsync(ClientWebSocket socket, Uri url, CancellationToken ct)
        {
            // the same handler settings that ClientWebSocket uses.
            using var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                PooledConnectionLifetime = TimeSpan.Zero
            };
            handler.SslOptions.CertificateChainPolicy = CreateChainPolicy();
            handler.SslOptions.RemoteCertificateValidationCallback =
                socket.Options.RemoteCertificateValidationCallback;
            X509CertificateCollection socketCertificates = socket.Options.ClientCertificates;
            var clientCertificates = new X509CertificateCollection(socketCertificates);
            if (clientCertificates.Count > 0)
            {
                handler.SslOptions.ClientCertificates = clientCertificates;
            }

            // ClientWebSocket rejects TLS options next to a caller supplied handler.
            socket.Options.RemoteCertificateValidationCallback = null;
            socketCertificates.Clear();
            try
            {
                // Disposing the handler does not affect the connected WebSocket.
                using var invoker = new HttpMessageInvoker(handler, disposeHandler: false);
                await socket.ConnectAsync(url, invoker, ct).ConfigureAwait(false);
            }
            finally
            {
                // The owner of the socket disposes the certificates in its options.
                socketCertificates.AddRange(clientCertificates);
            }
        }

        private static bool AllowsClientAuthentication(X509Certificate2 certificate)
        {
            if (!certificate.HasPrivateKey)
            {
                return false;
            }
            foreach (X509Extension extension in certificate.Extensions)
            {
                if (extension is X509EnhancedKeyUsageExtension enhancedKeyUsage)
                {
                    bool found = false;
                    foreach (System.Security.Cryptography.Oid usage in enhancedKeyUsage.EnhancedKeyUsages)
                    {
                        found |= usage.Value == kClientAuthentication;
                    }
                    if (!found)
                    {
                        return false;
                    }
                }
                else if (extension is X509KeyUsageExtension keyUsage &&
                    (keyUsage.KeyUsages & X509KeyUsageFlags.DigitalSignature) == 0)
                {
                    return false;
                }
            }
            return true;
        }

        private const string kClientAuthentication = "1.3.6.1.5.5.7.3.2";
    }
}
#endif
