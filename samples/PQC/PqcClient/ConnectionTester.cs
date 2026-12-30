// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua;
using Opc.Ua.Bindings;
using Opc.Ua.Client;
using Opc.Ua.Identity;

namespace Pqc.Samples
{
    /// <summary>
    /// The outcome of one connection test.
    /// </summary>
    /// <param name="Policy">The display name of the security policy of the endpoint.</param>
    /// <param name="Mode">The message security mode of the endpoint.</param>
    /// <param name="Identity">The user identity token type.</param>
    /// <param name="Passed">Whether the test passed.</param>
    /// <param name="Detail">What was observed, or why the test failed.</param>
    /// <param name="Duration">How long the test took.</param>
    internal sealed record ConnectionTestResult(
        string Policy,
        MessageSecurityMode Mode,
        UserTokenType Identity,
        bool Passed,
        string Detail,
        TimeSpan Duration);

    /// <summary>
    /// Tests the connection to the endpoints of a server.
    /// </summary>
    /// <remarks>
    /// One test opens a SecureChannel, creates and activates a session with one user
    /// identity, reads the current time of the server until the SecurityToken of the
    /// SecureChannel was renewed and was used for a read, and closes the session.
    /// </remarks>
    internal sealed class ConnectionTester
    {
        /// <summary>
        /// Creates the tester.
        /// </summary>
        /// <param name="configuration">The application configuration of the client.</param>
        /// <param name="userCertificateStorePath">The directory store with the user
        /// certificates and their private keys.</param>
        /// <param name="telemetry">The telemetry context.</param>
        public ConnectionTester(
            ApplicationConfiguration configuration,
            string userCertificateStorePath,
            ITelemetryContext telemetry)
        {
            m_configuration = configuration;
            m_userCertificateStorePath = userCertificateStorePath;
            m_sessionFactory = new DefaultSessionFactory(telemetry);
        }

        /// <summary>
        /// The time between two reads of the current time.
        /// </summary>
        public TimeSpan ReadInterval { get; init; } = TimeSpan.FromSeconds(1);

        /// <summary>
        /// Gets the endpoints of the server.
        /// </summary>
        /// <param name="serverUrl">The URL of the server.</param>
        /// <param name="securityPolicyUri">The security policy the endpoints shall have,
        /// or null for the endpoints of all security policies.</param>
        /// <param name="useGetEndpoints2">True to call the GetEndpoints2 service, which
        /// filters by security policy on the server; false to call GetEndpoints.</param>
        /// <param name="ct">The cancellation token.</param>
        public async Task<ArrayOf<EndpointDescription>> GetEndpointsAsync(
            Uri serverUrl,
            string? securityPolicyUri,
            bool useGetEndpoints2,
            CancellationToken ct)
        {
            using DiscoveryClient client = await DiscoveryClient.CreateAsync(
                m_configuration,
                serverUrl,
                EndpointConfiguration.Create(m_configuration),
                ct: ct).ConfigureAwait(false);

            ArrayOf<EndpointDescription> endpoints;
            if (useGetEndpoints2)
            {
                // the filter names the endpoints this tester can use and limits how
                // many are created from the configuration the server returns. The
                // client falls back to GetEndpoints itself if the server does not
                // support GetEndpoints2.
                var filter = new ServerEndpointFilter
                {
                    EndpointUrlScheme = serverUrl.Scheme,
                    SecurityPolicyUris = securityPolicyUri != null ? [securityPolicyUri] : default
                };
                endpoints = await client.GetEndpoints2Async(filter, ct).ConfigureAwait(false);
            }
            else
            {
                endpoints = await client.GetEndpointsAsync(default, ct).ConfigureAwait(false);
            }
            await client.CloseAsync(ct).ConfigureAwait(false);
            return endpoints;
        }

        /// <summary>
        /// Returns the user identity token types an endpoint supports and this tester can test.
        /// </summary>
        public static IReadOnlyList<UserTokenType> GetIdentityTypes(EndpointDescription endpoint)
        {
            var types = new List<UserTokenType>();
            foreach (UserTokenType type in s_testedIdentityTypes)
            {
                foreach (UserTokenPolicy policy in endpoint.UserIdentityTokens)
                {
                    if (policy.TokenType == type)
                    {
                        types.Add(type);
                        break;
                    }
                }
            }
            return types;
        }

        /// <summary>
        /// Runs one connection test and never throws for a failed test.
        /// </summary>
        /// <param name="endpoint">The endpoint to connect to.</param>
        /// <param name="identityType">The user identity token type to activate the session with.</param>
        /// <param name="ct">The cancellation token.</param>
        public async Task<ConnectionTestResult> TestAsync(
            EndpointDescription endpoint,
            UserTokenType identityType,
            CancellationToken ct)
        {
            string policy = GetPolicyDisplayName(endpoint.SecurityPolicyUri);
            var stopwatch = Stopwatch.StartNew();
            try
            {
                string detail = await RunTestAsync(endpoint, identityType, ct).ConfigureAwait(false);
                return new ConnectionTestResult(
                    policy,
                    endpoint.SecurityMode,
                    identityType,
                    true,
                    detail,
                    stopwatch.Elapsed);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                return new ConnectionTestResult(
                    policy,
                    endpoint.SecurityMode,
                    identityType,
                    false,
                    ex.Message,
                    stopwatch.Elapsed);
            }
        }

        /// <summary>
        /// Returns the display name of a security policy, or the URI if it is not a known policy.
        /// </summary>
        public static string GetPolicyDisplayName(string? securityPolicyUri)
        {
            return securityPolicyUri is { Length: > 0 }
                ? SecurityPolicies.Default.GetDisplayName(securityPolicyUri) ?? securityPolicyUri
                : nameof(SecurityPolicies.None);
        }

        /// <summary>
        /// Runs one connection test.
        /// </summary>
        /// <returns>What was observed.</returns>
        /// <exception cref="InvalidOperationException">The test failed.</exception>
        private async Task<string> RunTestAsync(
            EndpointDescription endpointDescription,
            UserTokenType identityType,
            CancellationToken ct)
        {
            IUserIdentity identity = await CreateIdentityAsync(endpointDescription, identityType, ct)
                .ConfigureAwait(false);

            // the endpoint configuration carries the requested SecurityToken lifetime
            // (TransportQuotas.SecurityTokenLifetime of the application configuration).
            var endpoint = new ConfiguredEndpoint(
                null,
                endpointDescription,
                EndpointConfiguration.Create(m_configuration));

            // opens the SecureChannel, creates and activates the session.
            ISession session = await m_sessionFactory
                .CreateAsync(
                    m_configuration,
                    endpoint,
                    updateBeforeConnect: false,
                    checkDomain: true,
                    $"{m_configuration.ApplicationName} {identityType}",
                    kSessionTimeout,
                    identity,
                    default,
                    ct)
                .ConfigureAwait(false);
            await using (session.ConfigureAwait(false))
            {
                // the UA TCP channel reports its SecurityToken through ISecureChannel.
                ISecureChannel channel = session.TransportChannel as ISecureChannel ??
                    throw new InvalidOperationException(
                        "The transport channel of the session does not report its SecurityToken.");
                ChannelToken issuedToken = channel.CurrentToken ??
                    throw new InvalidOperationException("The SecureChannel has no SecurityToken.");
                uint channelId = issuedToken.ChannelId;
                uint issuedTokenId = issuedToken.TokenId;
                int lifetime = issuedToken.Lifetime;

                // the channel raises the event when it starts to secure its messages with
                // another token. A token of the same channel with another id is a renewal.
                var renewed = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnTokenActivated(ITransportChannel sender, ChannelToken? current, ChannelToken? previous)
                {
                    if (current != null &&
                        previous != null &&
                        current.ChannelId == channelId &&
                        current.TokenId != issuedTokenId)
                    {
                        renewed.TrySetResult(current.TokenId);
                    }
                }

                channel.OnTokenActivated += OnTokenActivated;
                int reads = 0;
                var stopwatch = Stopwatch.StartNew();
                uint renewedTokenId;
                try
                {
                    // the client renews the token after 75% of the lifetime the server
                    // issued it with, which can be much shorter than the requested
                    // lifetime. A token that is not renewed when it expired fails the test.
                    var timeout = TimeSpan.FromMilliseconds(lifetime + kRenewalGracePeriod);
                    while (!renewed.Task.IsCompleted)
                    {
                        if (stopwatch.Elapsed > timeout)
                        {
                            throw new InvalidOperationException(
                                $"The SecurityToken {issuedTokenId} of channel {channelId} with a lifetime of " +
                                $"{lifetime} ms was not renewed within {timeout.TotalSeconds:F0} s ({reads} reads).");
                        }
                        await ReadCurrentTimeAsync(session, ct).ConfigureAwait(false);
                        reads++;
                        await Task.WhenAny(renewed.Task, Task.Delay(ReadInterval, ct)).ConfigureAwait(false);
                        ct.ThrowIfCancellationRequested();
                    }
                    renewedTokenId = await renewed.Task.ConfigureAwait(false);
                }
                finally
                {
                    channel.OnTokenActivated -= OnTokenActivated;
                }
                TimeSpan renewedAfter = stopwatch.Elapsed;

                // this read is secured with the renewed token.
                ChannelToken? currentToken = channel.CurrentToken;
                if (currentToken == null ||
                    currentToken.ChannelId != channelId ||
                    currentToken.TokenId == issuedTokenId)
                {
                    throw new InvalidOperationException(
                        $"The channel {channelId} does not use a renewed SecurityToken: channel " +
                        $"{currentToken?.ChannelId}, token {currentToken?.TokenId}.");
                }
                DateTimeUtc serverTime = await ReadCurrentTimeAsync(session, ct).ConfigureAwait(false);
                reads++;

                StatusCode closed = await session.CloseAsync(kCloseTimeout, true, ct).ConfigureAwait(false);
                if (StatusCode.IsBad(closed))
                {
                    throw new InvalidOperationException($"CloseSession failed: {closed}.");
                }

                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"channel {channelId}: token {issuedTokenId} (lifetime {lifetime / 1000} s) renewed to token " +
                    $"{renewedTokenId} after {renewedAfter.TotalSeconds:F1} s, {reads} reads, " +
                    $"server time {serverTime}");
            }
        }

        /// <summary>
        /// Reads the current time of the server.
        /// </summary>
        /// <exception cref="InvalidOperationException">The read failed.</exception>
        private static async Task<DateTimeUtc> ReadCurrentTimeAsync(ISession session, CancellationToken ct)
        {
            ReadResponse response = await session.ReadAsync(
                null,
                0,
                TimestampsToReturn.Neither,
                new ReadValueId[]
                {
                    new()
                    {
                        NodeId = VariableIds.Server_ServerStatus_CurrentTime,
                        AttributeId = Attributes.Value
                    }
                },
                ct).ConfigureAwait(false);

            if (response.Results.Count != 1)
            {
                throw new InvalidOperationException(
                    $"Read of Server_ServerStatus_CurrentTime returned {response.Results.Count} results.");
            }
            DataValue value = response.Results[0];
            if (StatusCode.IsBad(value.StatusCode) || !value.WrappedValue.TryGetValue(out DateTimeUtc serverTime))
            {
                throw new InvalidOperationException(
                    $"Read of Server_ServerStatus_CurrentTime failed: {value.StatusCode} {value.WrappedValue}.");
            }
            return serverTime;
        }

        /// <summary>
        /// Creates the user identity of a token type for an endpoint.
        /// </summary>
        /// <exception cref="InvalidOperationException">No identity of the type is available.</exception>
        private async Task<IUserIdentity> CreateIdentityAsync(
            EndpointDescription endpoint,
            UserTokenType identityType,
            CancellationToken ct)
        {
            IClientIdentityProvider provider;
            switch (identityType)
            {
                case UserTokenType.Anonymous:
                    provider = new AnonymousIdentityProvider();
                    break;
                case UserTokenType.UserName:
                    var passwordStore = new InMemorySecretStore();
                    var passwordId = new SecretIdentifier("pqc-client-password", passwordStore.StoreType);
                    await passwordStore
                        .SetAsync(passwordId, new UTF8Encoding(false).GetBytes(PqcSampleDefaults.UserPassword), ct)
                        .ConfigureAwait(false);
                    provider = new UserNamePasswordIdentityProvider(
                        PqcSampleDefaults.UserName,
                        new SecretRegistry(passwordStore),
                        passwordId);
                    break;
                case UserTokenType.Certificate:
                    // the user certificate has the key algorithm of the application
                    // certificates of the security policy of the endpoint.
                    PqcProfile profile = PqcSampleDefaults.FindProfile(endpoint.SecurityPolicyUri) ??
                        throw new InvalidOperationException(
                            "The samples have no user certificate for the security policy " +
                            $"{endpoint.SecurityPolicyUri}.");
                    provider = new X509ClientIdentityProvider(
                        new CertificateIdentifier
                        {
                            StoreType = CertificateStoreType.Directory,
                            StorePath = m_userCertificateStorePath,
                            SubjectName = PqcSampleDefaults.GetUserSubjectName(profile.CertificateAlgorithm)
                        },
                        new CertificatePasswordProvider(),
                        m_configuration.CertificateManager.CertificateProvider);
                    break;
                default:
                    throw new InvalidOperationException($"The identity type {identityType} is not supported.");
            }

            return await provider
                .AcquireIdentityAsync(endpoint, m_configuration.CreateMessageContext(), ct)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// The session timeout in milliseconds.
        /// </summary>
        private const uint kSessionTimeout = 120_000;

        /// <summary>
        /// The time in milliseconds to wait for the CloseSession response.
        /// </summary>
        private const int kCloseTimeout = 10_000;

        /// <summary>
        /// The time in milliseconds a renewal may be late after the token expired.
        /// </summary>
        private const int kRenewalGracePeriod = 15_000;

        private static readonly UserTokenType[] s_testedIdentityTypes =
        [
            UserTokenType.Anonymous,
            UserTokenType.UserName,
            UserTokenType.Certificate
        ];

        private readonly ApplicationConfiguration m_configuration;
        private readonly string m_userCertificateStorePath;
        private readonly DefaultSessionFactory m_sessionFactory;
    }
}
