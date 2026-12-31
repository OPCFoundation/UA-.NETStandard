// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Immutable;
using System.Net;
#if NETFRAMEWORK
using System.Net.Security;
using System.Security.Cryptography;
#endif
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
#if NETFRAMEWORK
using MQTTnet.Client;
using Opc.Ua.Security.Certificates;
#else
using MQTTnet;
using MQTTnet.Channel;
#endif
using MQTTnet.Formatter;

namespace Opc.Ua.WotCon.Bindings.Mqtt
{
    /// <summary>
    /// Builds the transport-security-aware MQTT client options for a compiled WoT
    /// form. The <c>mqtts</c> scheme always enables TLS (defaulting to port 8883)
    /// and applies the trust anchors and client certificate resolved through the
    /// credential provider; the <c>mqtt</c> scheme stays explicit plaintext
    /// (port 1883). The builder fails closed: a declared security scheme that
    /// resolves to no credential, or username / password material that would be
    /// sent over a plaintext connection, throws instead of downgrading silently.
    /// </summary>
    internal static class MqttWotConnection
    {
        internal const int DefaultTlsPort = 8883;
        internal const int DefaultPlaintextPort = 1883;

        /// <summary>
        /// The result of preparing an MQTT connection for a compiled form.
        /// </summary>
        internal sealed class MqttWotConnectPlan
        {
            public MqttWotConnectPlan(
                MqttClientOptions options,
                string host,
                int port,
                bool useTls,
                bool hasCredentials)
            {
                Options = options;
                Host = host;
                Port = port;
                UseTls = useTls;
                HasCredentials = hasCredentials;
            }

            /// <summary>
            /// Gets the built MQTT client options.
            /// </summary>
            public MqttClientOptions Options { get; }

            /// <summary>
            /// Gets the resolved broker host.
            /// </summary>
            public string Host { get; }

            /// <summary>
            /// Gets the resolved broker port.
            /// </summary>
            public int Port { get; }

            /// <summary>
            /// Gets whether TLS is enabled for the connection.
            /// </summary>
            public bool UseTls { get; }

            /// <summary>
            /// Gets whether username / password credentials were applied.
            /// </summary>
            public bool HasCredentials { get; }
        }

        /// <summary>
        /// Resolves credentials / trust through the provider and builds the MQTT
        /// client options for the supplied compiled form, enforcing the transport
        /// security rules described on the type.
        /// </summary>
        /// <exception cref="InvalidOperationException"></exception>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="form"/>, <paramref name="context"/>, or <paramref name="options"/> is null.
        /// </exception>
        /// <exception cref="ServiceResultException">
        /// The MQTT destination has an invalid host or scheme, or is rejected by the endpoint policy.
        /// </exception>
        public static async ValueTask<MqttWotConnectPlan> PrepareAsync(
            WotCompiledForm form,
            WotExecutorContext context,
            MqttWotBindingOptions options,
            string clientId,
            CancellationToken cancellationToken)
        {
            if (form is null)
            {
                throw new ArgumentNullException(nameof(form));
            }
            if (context is null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            if (options is null)
            {
                throw new ArgumentNullException(nameof(options));
            }
            if (string.IsNullOrWhiteSpace(form.Endpoint.Host))
            {
                throw new ServiceResultException(StatusCodes.BadInvalidArgument, "The MQTT broker host is required.");
            }
            if (!string.Equals(form.Endpoint.Scheme, "mqtt", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(form.Endpoint.Scheme, "mqtts", StringComparison.OrdinalIgnoreCase))
            {
                throw new ServiceResultException(
                    StatusCodes.BadInvalidArgument, "The MQTT endpoint scheme is invalid.");
            }
            bool useTls = string.Equals(form.Endpoint.Scheme, "mqtts", StringComparison.OrdinalIgnoreCase);
            int port = form.Endpoint.Port > 0
                ? form.Endpoint.Port
                : (useTls ? DefaultTlsPort : DefaultPlaintextPort);

            // BaseUri can differ on a hand-built form; validate the actual connector destination.
            Uri destination = new UriBuilder(form.Endpoint.Scheme, form.Endpoint.Host, port).Uri;
            ServiceResult validation = WotEndpointValidator.Validate(
                destination.AbsoluteUri, context.EndpointPolicy, out _);
            if (ServiceResult.IsBad(validation))
            {
                throw new ServiceResultException(validation);
            }
            string host = WotEndpointValidator.ToAsciiHost(destination);
            port = destination.Port;

            Func<string, int, CancellationToken, ValueTask<IPAddress>>? addressResolver = options.PinnedAddressResolver;
#if !NETFRAMEWORK
            IMqttClientStreamProvider? streamProvider = options.StreamProvider;
            if (addressResolver is not null && streamProvider is not null)
            {
                throw new InvalidOperationException(
                    "The MQTT address resolver and stream provider cannot be combined.");
            }
#endif
            IPEndPoint? pinned = addressResolver is null
                ? null
                : await ResolvePinnedEndpointAsync(addressResolver, destination, host, context.EndpointPolicy,
                    cancellationToken).ConfigureAwait(false);

            WotCredential? credential = await ResolveRequiredCredentialAsync(form, context, cancellationToken)
                .ConfigureAwait(false);

            MqttClientOptionsBuilder builder = new MqttClientOptionsBuilder()
                .WithClientId(clientId)
                .WithProtocolVersion(MqttProtocolVersion.V500);
            builder = pinned is null ? builder.WithTcpServer(host, port) : builder.WithEndPoint(pinned);
#if !NETFRAMEWORK
            if (streamProvider is not null)
            {
                builder.WithStreamProvider(streamProvider);
            }
#endif
            if (options.MaximumPacketSize > 0)
            {
                builder.WithMaximumPacketSize(options.MaximumPacketSize);
            }

            string? username = null;
            byte[] password = [];
            if (credential is not null)
            {
                if (credential.Properties.TryGetValue("username", out string? user))
                {
                    username = user;
                }
                if (credential.Properties.TryGetValue("password", out string? pass) && pass is not null)
                {
                    password = Encoding.UTF8.GetBytes(pass);
                }
            }

            bool hasCredentials = !string.IsNullOrEmpty(username);
            if (hasCredentials && !useTls && !options.AllowCredentialsOverPlaintext)
            {
                throw new InvalidOperationException(
                    "MQTT username / password credentials require TLS. Use an mqtts:// href, or set " +
                    "MqttWotBindingOptions.AllowCredentialsOverPlaintext for explicitly accepted " +
                    "plaintext deployments.");
            }
            if (hasCredentials)
            {
                builder = builder.WithCredentials(username, password);
            }

            if (useTls)
            {
                X509Certificate2? clientCertificate = credential?.ClientCertificate;
                ImmutableArray<X509Certificate2> trust = credential is null
                    ? []
                    : credential.TrustedCertificates;
                bool validate = options.ValidateServerCertificate;
                builder = builder.WithTlsOptions(tls =>
                {
                    tls.UseTls().WithAllowUntrustedCertificates(!validate);
                    if (pinned is not null)
                    {
                        tls.WithTargetHost(host);
                    }
                    if (clientCertificate is not null)
                    {
                        tls.WithClientCertificates(new X509Certificate2Collection(clientCertificate));
                    }
                    if (!trust.IsDefaultOrEmpty)
                    {
                        var chain = new X509Certificate2Collection();
                        foreach (X509Certificate2 anchor in trust)
                        {
                            chain.Add(anchor);
                        }
#if NETFRAMEWORK
                        if (validate)
                        {
                            tls.WithCertificateValidationHandler(context => ValidateTrustAnchors(context, chain));
                        }
#else
                        tls.WithTrustChain(chain);
#endif
                    }
                });
            }

            return new MqttWotConnectPlan(builder.Build(), host, port, useTls, hasCredentials);
        }

        private static async ValueTask<IPEndPoint> ResolvePinnedEndpointAsync(
            Func<string, int, CancellationToken, ValueTask<IPAddress>> resolveAddress,
            Uri destination,
            string host,
            WotEndpointPolicy policy,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IPAddress approved = await resolveAddress(host, destination.Port, cancellationToken).ConfigureAwait(false)
                ?? throw new ServiceResultException(
                    StatusCodes.BadInvalidArgument, "The MQTT address resolver returned no address.");
            cancellationToken.ThrowIfCancellationRequested();
            IPAddress address = approved.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
                ? new IPAddress(approved.GetAddressBytes(), approved.ScopeId)
                : new IPAddress(approved.GetAddressBytes());
            IPAddress ip = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
            if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.Broadcast))
            {
                throw new ServiceResultException(
                    StatusCodes.BadInvalidArgument, "The pinned MQTT address must identify a single destination.");
            }
            if (IPAddress.TryParse(host, out IPAddress? literal) && !literal.Equals(address))
            {
                throw new ServiceResultException(
                    StatusCodes.BadSecurityChecksFailed,
                    "The pinned MQTT address differs from the literal broker host.");
            }
            Uri pinnedUri = new UriBuilder(destination.Scheme, address.ToString(), destination.Port).Uri;
            ServiceResult validation = WotEndpointValidator.Validate(pinnedUri.AbsoluteUri, policy, out _);
            if (ServiceResult.IsBad(validation))
            {
                throw new ServiceResultException(validation);
            }
            return new IPEndPoint(address, destination.Port);
        }

#if NETFRAMEWORK
        private static bool ValidateTrustAnchors(
            MqttClientCertificateValidationEventArgs context, X509Certificate2Collection trustAnchors)
        {
            if (context.Certificate is null || context.Chain is not { } platformChain ||
                (context.SslPolicyErrors & ~SslPolicyErrors.RemoteCertificateChainErrors) != SslPolicyErrors.None ||
                !HasOnlyTrustAnchorErrors(platformChain))
            {
                return false;
            }

            using var certificate = new X509Certificate2(context.Certificate);
            using var chain = new X509Chain();
            chain.ChainPolicy.RevocationMode = platformChain.ChainPolicy.RevocationMode;
            chain.ChainPolicy.RevocationFlag = platformChain.ChainPolicy.RevocationFlag;
            chain.ChainPolicy.VerificationFlags = X509VerificationFlags.AllowUnknownCertificateAuthority;
            chain.ChainPolicy.ApplicationPolicy.Add(new Oid(Oids.ServerAuthentication));
            chain.ChainPolicy.ExtraStore.AddRange(trustAnchors);
            for (int i = 1; i < platformChain.ChainElements.Count; i++)
            {
                chain.ChainPolicy.ExtraStore.Add(platformChain.ChainElements[i].Certificate);
            }

            // Framework has no custom root store; build the chain and require an exact configured anchor in it.
            _ = chain.Build(certificate);
            if (!HasOnlyTrustAnchorErrors(chain))
            {
                return false;
            }
            foreach (X509ChainElement element in chain.ChainElements)
            {
                // X509Certificate.Equals on .NET Framework checks only issuer and serial number.
                ReadOnlySpan<byte> encoded = element.Certificate.RawData;
                foreach (X509Certificate2 anchor in trustAnchors)
                {
                    if (encoded.SequenceEqual(anchor.RawData))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private static bool HasOnlyTrustAnchorErrors(X509Chain chain)
        {
            const X509ChainStatusFlags trustErrors = X509ChainStatusFlags.UntrustedRoot |
                X509ChainStatusFlags.PartialChain;
            foreach (X509ChainStatus status in chain.ChainStatus)
            {
                if ((status.Status & ~trustErrors) != X509ChainStatusFlags.NoError)
                {
                    return false;
                }
            }
            return true;
        }
#endif

        private static async ValueTask<WotCredential?> ResolveRequiredCredentialAsync(
            WotCompiledForm form, WotExecutorContext context, CancellationToken cancellationToken)
        {
            if (form.Security.IsDefaultOrEmpty)
            {
                return null;
            }
            foreach (WotCredentialReference reference in form.Security)
            {
                if (reference.Scheme == WotSecurityScheme.NoSecurity)
                {
                    continue;
                }
                // Fail closed: a form that declares a security scheme must have
                // its credential resolved or the connection is refused rather
                // than silently opened without the required authentication.
                return (WotCredential?)(await context.Credentials
                .ResolveAsync(reference, cancellationToken).ConfigureAwait(false) ??
                    throw new InvalidOperationException(
                        $"The MQTT binding requires a credential for security scheme '{reference.SchemeName}' " +
                        "but the credential provider resolved none; refusing to connect."));
            }
            return null;
        }
    }
}
