// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Schema;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Supplies server state and schema publication services to the lifecycle's single generation owner.
    /// </summary>
    internal interface INodeManagerLifecycleHost
    {
        /// <summary>
        /// Gets the active server internals, rejecting access when the server is halted.
        /// </summary>
        IServerInternal CurrentInstance { get; }

        /// <summary>
        /// Gets the dynamic NodeManager host the server bound when it created the master NodeManager
        /// of <see cref="CurrentInstance"/>, or null when that master does not support live lifecycle
        /// operations. The lifecycle validates the binding against the current instance before use.
        /// </summary>
        IDynamicNodeManagerHost? CurrentNodeManagerHost { get; }

        /// <summary>
        /// Gets the active application configuration.
        /// </summary>
        ApplicationConfiguration CurrentConfiguration { get; }

        /// <summary>
        /// Prepares a resolver against the candidate's private type image without publishing it.
        /// </summary>
        /// <param name="server">The candidate's staging server.</param>
        /// <param name="manager">The additional manager whose types are loaded.</param>
        /// <param name="cancellationToken">Cancels preparation before publication.</param>
        /// <returns>The prepared resolver, or null when complex-type loading is disabled.</returns>
        ValueTask<IDataTypeDefinitionResolver?> PrepareComplexTypesAsync(
            IServerInternal server,
            IAsyncNodeManager manager,
            CancellationToken cancellationToken);

        /// <summary>
        /// Updates the resolver holder after the candidate's type image has been published.
        /// </summary>
        /// <param name="resolver">The committed resolver.</param>
        void PublishComplexTypeResolver(IDataTypeDefinitionResolver resolver);
    }
}
