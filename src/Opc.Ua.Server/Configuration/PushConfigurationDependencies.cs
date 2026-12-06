// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Server
{
    /// <summary>
    /// The replaceable collaborators of a server's push configuration engine. A member left
    /// <see langword="null"/> is replaced by the engine's private default.
    /// </summary>
    public sealed class PushConfigurationDependencies
    {
        /// <summary>
        /// The shared PushManagement transaction coordinator (OPC 10000-12 §§7.10.2-7.10.11).
        /// The default is a private <see cref="PushConfigurationTransactionCoordinator"/>.
        /// </summary>
        public IPushConfigurationTransactionCoordinator? Coordinator { get; init; }

        /// <summary>
        /// The store for regenerated signing-request private keys (§7.10.10).
        /// The default is a private <see cref="DirectoryPendingCertificateKeyStore"/>.
        /// </summary>
        public IPendingCertificateKeyStore? PendingKeyStore { get; init; }

        /// <summary>
        /// The generator of regenerated signing-request keys, which incorporates the
        /// caller-supplied nonce entropy (§7.10.10).
        /// The default is a private <see cref="AdditionalEntropyCertificateKeyGenerator"/>.
        /// </summary>
        public IPushCertificateKeyGenerator? KeyGenerator { get; init; }

        /// <summary>
        /// Applies the post-<c>ApplyChanges</c> TrustList effects of §7.10.9.
        /// The default is a private <see cref="PushConfigurationTrustListEffectHandler"/>.
        /// </summary>
        public IPushConfigurationTrustListEffectHandler? TrustListEffectHandler { get; init; }

        /// <summary>
        /// The Optional <c>ServerConfigurationType</c> surface of §7.10.3. When
        /// <see langword="null"/>, none of the Optional members are exposed.
        /// </summary>
        public ServerConfigurationOptions? Options { get; init; }
    }
}
