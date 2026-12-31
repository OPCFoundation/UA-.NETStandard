// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Threading;
using Opc.Ua.AI.Inference;

namespace Opc.Ua.AI.Server
{
    /// <summary>
    /// Admits the inference providers and deployment settings for one AI node manager definition.
    /// </summary>
    /// <remarks>
    /// The first configured model of each enabled backend is its deployment target.
    /// Options are captured at construction; a new definition is required to change a binding.
    /// </remarks>
    public sealed class AIServiceDefinition : IDisposable
    {
        /// <summary>
        /// Creates a definition from application-supplied providers without a service container.
        /// </summary>
        /// <remarks>
        /// The application retains ownership of its providers.
        /// </remarks>
        public AIServiceDefinition(
            InferenceBackends backends,
            AIOptions options,
            InferenceBackendOptions primaryOptions,
            InferenceBackendOptions? fallbackOptions = null)
            : this(backends, options, primaryOptions, fallbackOptions, null)
        {
        }

        /// <summary>
        /// Creates a definition with a dependent consumer admitted from the same service container.
        /// </summary>
        public AIServiceDefinition(
            InferenceBackends backends,
            AIOptions options,
            InferenceBackendOptions primaryOptions,
            InferenceBackendOptions? fallbackOptions,
            IRetainedInferenceModelConsumer? retainedModelConsumer)
            : this(options, primaryOptions, fallbackOptions, GetProviderResolver(backends),
                retainedModelConsumer: retainedModelConsumer)
        {
            if (Settings.EnableFallback && backends.Fallback is not null && fallbackOptions is null)
            {
                throw new InvalidOperationException("The fallback provider requires its own backend options.");
            }
        }

        /// <summary>
        /// Creates a definition from the same frozen inputs used to construct the hosted adapters.
        /// </summary>
        internal AIServiceDefinition(
            AIOptions options,
            InferenceBackendOptions primaryOptions,
            InferenceBackendOptions? fallbackOptions,
            Func<bool, InferenceBackendOptions, IInferenceBackend?> resolveProvider,
            bool ownsProviders = false,
            IRetainedInferenceModelConsumer? retainedModelConsumer = null)
        {
            ArgumentNullException.ThrowIfNull(options);
            ArgumentNullException.ThrowIfNull(primaryOptions);
            Settings = options.Snapshot();
            bool useFallback = Settings.EnableFallback && fallbackOptions?.Enabled == true;
            if (useFallback &&
                string.Equals(Settings.PrimaryDeploymentId, Settings.FallbackDeploymentId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "The primary and fallback deployment identifiers must be distinct.");
            }

            m_ownsProviders = ownsProviders;
            RetainedModelConsumer = retainedModelConsumer;
            IInferenceBackend? primaryProvider = null;
            IInferenceBackend? fallbackProvider = null;
            bool admitted = false;
            try
            {
                Primary = Admit(
                    Settings.PrimaryDeploymentId,
                    primaryOptions,
                    settings => primaryProvider = resolveProvider(false, settings));
                if (useFallback)
                {
                    Fallback = Admit(
                        Settings.FallbackDeploymentId,
                        fallbackOptions!,
                        settings => fallbackProvider = resolveProvider(true, settings));
                    if (ReferenceEquals(Primary.Provider, Fallback.Provider))
                    {
                        throw new InvalidOperationException(
                            "A fallback must not reuse the primary inference provider.");
                    }
                }
                if (Settings.ExactInlineFallbackJurisdiction is { } jurisdiction)
                {
                    if (Primary.Provider is not IInlineFallbackPrimary ||
                        Fallback is not { Provider: IInlineFallbackTarget } alternate ||
                        string.IsNullOrWhiteSpace(jurisdiction) ||
                        jurisdiction != jurisdiction.Trim() ||
                        string.Equals(jurisdiction, "unknown", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(jurisdiction, "on-premises", StringComparison.OrdinalIgnoreCase) ||
                        !IsLocalExactBinding(Primary, jurisdiction) ||
                        !IsLocalExactBinding(alternate, jurisdiction) ||
                        (!Primary.Options.RetainsInput && alternate.Options.RetainsInput) ||
                        alternate.Options.MaxInlinePayloadSize < Primary.Options.MaxInlinePayloadSize)
                    {
                        throw new ServiceResultException(StatusCodes.BadConfigurationError,
                            "Exact inline fallback requires two compatible local providers and a known jurisdiction.");
                    }
                    SupportsExactInlineFallback = true;
                }
                admitted = true;
            }
            finally
            {
                if (!admitted && ownsProviders)
                {
                    DisposeProviders(primaryProvider, fallbackProvider);
                }
            }
        }

        /// <summary>
        /// Captured node manager configuration.
        /// </summary>
        internal AIOptions Settings { get; }

        /// <summary>
        /// Binding used for the primary deployment.
        /// </summary>
        internal AIInferenceBinding Primary { get; }

        /// <summary>
        /// Binding used for the fallback deployment, if configured and enabled.
        /// </summary>
        internal AIInferenceBinding? Fallback { get; }

        /// <summary>
        /// Whether the definition admitted an exact local inline fallback pair.
        /// </summary>
        internal bool SupportsExactInlineFallback { get; }

        /// <summary>
        /// Gets the optional same-server dependent admitted after an exact invocation.
        /// </summary>
        internal IRetainedInferenceModelConsumer? RetainedModelConsumer { get; }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (m_ownsProviders && Interlocked.Exchange(ref m_disposed, 1) == 0)
            {
                DisposeProviders(Primary.Provider, Fallback?.Provider);
            }
        }

        private static Func<bool, InferenceBackendOptions, IInferenceBackend?> GetProviderResolver(
            InferenceBackends backends)
        {
            ArgumentNullException.ThrowIfNull(backends);
            return (isFallback, _) => isFallback ? backends.Fallback : backends.Primary;
        }

        private static AIInferenceBinding Admit(
            string deploymentId,
            InferenceBackendOptions sourceOptions,
            Func<InferenceBackendOptions, IInferenceBackend?> resolveProvider)
        {
            if (string.IsNullOrWhiteSpace(deploymentId))
            {
                throw new InvalidOperationException("An enabled AI deployment requires a nonempty identifier.");
            }
            InferenceBackendOptions options = sourceOptions.Snapshot();
            if (!options.Enabled)
            {
                throw new InvalidOperationException($"The backend for AI deployment '{deploymentId}' is disabled.");
            }
            if (options.Site == InferenceSite.Cloud && !options.EgressPermitted)
            {
                throw new ServiceResultException(StatusCodes.BadConfigurationError,
                    $"Cloud AI deployment '{deploymentId}' requires EgressPermitted to be explicitly enabled.");
            }
            if (options.Models.Count == 0 ||
                string.IsNullOrWhiteSpace(options.Models[0].Publisher) ||
                string.IsNullOrWhiteSpace(options.Models[0].Name) ||
                string.IsNullOrWhiteSpace(options.Models[0].Version))
            {
                throw new InvalidOperationException(
                    $"AI deployment '{deploymentId}' requires a configured model publisher, name and version.");
            }

            if (options.AcceptedModelAliases.Any(string.IsNullOrWhiteSpace))
            {
                throw new InvalidOperationException(
                    $"AI deployment '{deploymentId}' cannot accept an empty reported model name.");
            }

            IInferenceBackend provider = resolveProvider(options.Snapshot())
                ?? throw new InvalidOperationException($"No inference provider is available for '{deploymentId}'.");
            if (options.Site is not (InferenceSite.OnServer or InferenceSite.EdgeOffServer or InferenceSite.Cloud) ||
                provider.Site != options.Site)
            {
                throw new InvalidOperationException(
                    $"The inference provider site does not match AI deployment '{deploymentId}'.");
            }
            return new AIInferenceBinding(deploymentId, provider, options, options.Models[0]);
        }

        private static bool IsLocalExactBinding(AIInferenceBinding binding, string jurisdiction)
        {
            return binding.Options.Site == InferenceSite.OnServer &&
                binding.Provider.Site == InferenceSite.OnServer &&
                !binding.Options.EgressPermitted &&
                binding.Options.MaxInlinePayloadSize != 0 &&
                string.Equals(binding.Options.DataJurisdiction, jurisdiction, StringComparison.Ordinal);
        }

        private static void DisposeProviders(IInferenceBackend? primary, IInferenceBackend? fallback)
        {
            try
            {
                if (!ReferenceEquals(primary, fallback))
                {
                    (fallback as IDisposable)?.Dispose();
                }
            }
            finally
            {
                (primary as IDisposable)?.Dispose();
            }
        }

        private readonly bool m_ownsProviders;
        private int m_disposed;
    }

    /// <summary>
    /// Startup binding between a published deployment and its admitted provider and model.
    /// </summary>
    internal sealed record AIInferenceBinding(
        string DeploymentId,
        IInferenceBackend Provider,
        InferenceBackendOptions Options,
        BackendModel Model);
}
