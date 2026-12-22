// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Opc.Ua.AI;
using Opc.Ua.AI.Inference;
using Opc.Ua.AI.Server;
using Opc.Ua.AI.Server.Hosting;
using Opc.Ua.Server.Hosting;

namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>
    /// Hosting extensions for OPC UA AI Model Management servers.
    /// </summary>
    public static class OpcUaServerAIBuilderExtensions
    {
        /// <summary>
        /// Registers the AI node manager, its options and the configured inference
        /// backends.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <c>null</c>.</exception>
        public static IOpcUaServerBuilder AddAI(
            this IOpcUaServerBuilder builder,
            Action<AIOptions>? configure = null,
            Action<InferenceBackendOptions>? configureBackend = null,
            Action<InferenceBackendOptions>? configureFallbackBackend = null)
        {
            if (builder == null)
            {
                throw new ArgumentNullException(nameof(builder));
            }
            builder.Services.AddOptions<AIOptions>();
            builder.Services.AddOptions<InferenceBackendOptions>();
            builder.Services.AddOptions<InferenceBackendOptions>(AINodeManagerFactory.FallbackOptionsName)
                .Configure(options => options.Enabled = false);
            if (configure != null)
            {
                builder.Services.Configure(configure);
            }
            if (configureBackend != null)
            {
                builder.Services.Configure(configureBackend);
            }
            if (configureFallbackBackend != null)
            {
                builder.Services.Configure(
                    AINodeManagerFactory.FallbackOptionsName,
                    configureFallbackBackend);
            }
            builder.Services.TryAddSingleton(CreateDefinition);
            builder.Services.TryAddSingleton(services =>
                new AINodeManagerFactory(
                    services.GetRequiredService<AIServiceDefinition>(),
                    services.GetService<ILogger<AINodeManager>>(),
                    services.GetService<AILocalDatasetPublication>(),
                    services.GetService<AILocalEvaluationPublication>()));
            builder.Services.AddSingleton(services =>
                new OpcUaServerNodeManagerRegistration(services.GetRequiredService<AINodeManagerFactory>()));
            return builder;
        }

        private static AIServiceDefinition CreateDefinition(IServiceProvider services)
        {
            IOptionsMonitor<InferenceBackendOptions> monitor =
                services.GetRequiredService<IOptionsMonitor<InferenceBackendOptions>>();

            AIOptions settings = services.GetRequiredService<IOptions<AIOptions>>().Value;
            InferenceBackendOptions primary = monitor.CurrentValue;
            InferenceBackendOptions fallback = monitor.Get(AINodeManagerFactory.FallbackOptionsName);
            if (services.GetService<InferenceBackends>() is { } applicationProviders)
            {
                return new AIServiceDefinition(
                    applicationProviders,
                    settings,
                    primary,
                    fallback,
                    services.GetService<IRetainedInferenceModelConsumer>());
            }

            return new AIServiceDefinition(
                settings,
                primary,
                fallback,
                (isFallback, options) => CreateBackend(
                    services,
                    isFallback ? AINodeManagerFactory.FallbackOptionsName : string.Empty,
                    options),
                ownsProviders: true,
                retainedModelConsumer: services.GetService<IRetainedInferenceModelConsumer>());
        }

        private static IInferenceBackend CreateBackend(
            IServiceProvider services,
            string backendName,
            InferenceBackendOptions options)
        {
            return options.Kind switch
            {
                InferenceBackendKind.ChatClient => new ChatClientInferenceBackend(
                    services.GetService<IChatClientFactory>()?.CreateChatClient(backendName, options)
                        ?? throw new InvalidOperationException(
                            "No chat client provider is available for AI inference."),
                    options.Site,
                    [.. options.Models]),
                InferenceBackendKind.RestChatCompletions => new RestChatCompletionsBackend(
                    options,
                    CredentialResolverFor(options),
                    services.GetService<ILogger<RestChatCompletionsBackend>>() ??
                    NullLogger<RestChatCompletionsBackend>.Instance),
                _ => throw new InvalidOperationException(
                    "Unsupported inference backend kind '" + options.Kind + "'.")
            };
        }

        private static ICredentialResolver CredentialResolverFor(InferenceBackendOptions options)
        {
            return options.Authentication switch
            {
                BackendAuthentication.Anonymous => NullCredentialResolver.Instance,
                BackendAuthentication.WorkloadIdentity =>
                    new WorkloadIdentityCredentialResolver(options.TokenAudience),
                _ => new FileCredentialResolver(options.CredentialDirectory)
            };
        }
    }
}
