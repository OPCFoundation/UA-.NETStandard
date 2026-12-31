// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Server;

namespace Opc.Ua.AI.Server
{
    /// <summary>
    /// Produces the AI node manager for the hosting pipeline.
    /// </summary>
    /// <remarks>
    /// The factory is what the DI container resolves, so it is where the backends,
    /// options and logging arrive. The node manager itself is constructed per Server
    /// and owned by it.
    /// </remarks>
    public sealed class AINodeManagerFactory : IAsyncNodeManagerFactory
    {
        /// <summary>
        /// Names the fallback backend's configuration section.
        /// </summary>
        public const string FallbackOptionsName = "fallback";

        /// <summary>
        /// Creates the factory.
        /// </summary>
        public AINodeManagerFactory(
            AIServiceDefinition definition,
            ILogger<AINodeManager>? logger = null)
            : this(definition, logger, null)
        {
        }

        /// <summary>
        /// Creates the factory with the optional publication registered by the application.
        /// </summary>
        public AINodeManagerFactory(
            AIServiceDefinition definition,
            ILogger<AINodeManager>? logger,
            AILocalDatasetPublication? localDataset = null)
            : this(definition, logger, localDataset, null)
        {
        }

        /// <summary>
        /// Creates the factory with the application's optional local evaluation report.
        /// </summary>
        public AINodeManagerFactory(
            AIServiceDefinition definition,
            ILogger<AINodeManager>? logger,
            AILocalDatasetPublication? localDataset,
            AILocalEvaluationPublication? evaluationPublication)
        {
            m_definition = definition ?? throw new ArgumentNullException(nameof(definition));
            m_logger = logger;
            m_localDataset = localDataset;
            m_evaluationPublication = evaluationPublication;
        }

        /// <inheritdoc/>
        public ArrayOf<string> NamespacesUris => new string[]
        {
            Opc.Ua.AI.Namespaces.AI,
            Opc.Ua.AI.Namespaces.xRegistry
        };

        /// <inheritdoc/>
        public ValueTask<IAsyncNodeManager> CreateAsync(
            INodeProviderContext server,
            ApplicationConfiguration configuration,
            CancellationToken cancellationToken = default)
        {
#pragma warning disable CA2000 // ownership transferred to the server
            IAsyncNodeManager manager = new AINodeManager(
                server,
                configuration,
                m_definition,
                m_logger,
                m_localDataset,
                m_evaluationPublication);
#pragma warning restore CA2000

            return new ValueTask<IAsyncNodeManager>(manager);
        }

        private readonly AIServiceDefinition m_definition;
        private readonly ILogger<AINodeManager>? m_logger;
        private readonly AILocalDatasetPublication? m_localDataset;
        private readonly AILocalEvaluationPublication? m_evaluationPublication;
    }
}
