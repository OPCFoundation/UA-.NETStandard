// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Di;
using Opc.Ua.Di.Server;
using Opc.Ua.Di.Server.Builders;
using Opc.Ua.Server;

namespace Opc.Ua.PADIM.Server
{
    /// <summary>
    /// Composes source-generated PA-DIM devices with the shared DI hosting infrastructure.
    /// </summary>
    public static class PadimServerExtensions
    {
        /// <summary>
        /// Creates any standard device or analyser family using its compiled model factory.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="manager"/> compares equal to <see langword="null"/>.
        /// </exception>
        public static ValueTask<IDeviceBuilder<PADIMState>> CreatePadimDeviceAsync(
            this DiNodeManager manager,
            QualifiedName browseName,
            PadimDeviceKind kind,
            NodeState? parent = null,
            CancellationToken cancellationToken = default)
        {
            if (manager == null)
            {
                throw new ArgumentNullException(nameof(manager));
            }
            return manager.CreateDeviceAsync(
                browseName,
                ExpandedNodeId.ToNodeId(PadimFactories.DeviceType(kind), manager.SystemContext.NamespaceUris),
                owner => PadimFactories.CreateDevice(manager.SystemContext, owner, browseName, kind),
                parent,
                cancellationToken);
        }

        /// <summary>
        /// Creates a base PA-DIM device with generated mandatory nameplate and health members.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="manager"/> compares equal to <see langword="null"/>.
        /// </exception>
        public static ValueTask<IDeviceBuilder<PADIMState>> CreatePadimDeviceAsync(
            this DiNodeManager manager,
            QualifiedName browseName,
            NodeState? parent = null,
            CancellationToken cancellationToken = default)
        {
            if (manager == null)
            {
                throw new ArgumentNullException(nameof(manager));
            }
            return manager.CreatePadimDeviceAsync(
                browseName,
                ObjectTypeIds.PADIMType,
                static (context, owner, name) => context.CreateInstanceOfPADIMType(owner, name),
                parent,
                cancellationToken);
        }

        /// <summary>
        /// Creates an analyser or vendor subtype using its generated, AOT-compatible instance factory.
        /// </summary>
        /// <typeparam name="TDevice">The generated device state type.</typeparam>
        /// <exception cref="ArgumentNullException">
        /// Any of the following is true:
        /// <paramref name="factory"/> compares equal to <see langword="null"/>;
        /// <paramref name="manager"/> compares equal to <see langword="null"/>.
        /// </exception>
        public static ValueTask<IDeviceBuilder<TDevice>> CreatePadimDeviceAsync<TDevice>(
            this DiNodeManager manager,
            QualifiedName browseName,
            ExpandedNodeId typeId,
            Func<ISystemContext, NodeState, QualifiedName, TDevice> factory,
            NodeState? parent = null,
            CancellationToken cancellationToken = default)
            where TDevice : ComponentState
        {
            if (manager == null)
            {
                throw new ArgumentNullException(nameof(manager));
            }
            if (factory == null)
            {
                throw new ArgumentNullException(nameof(factory));
            }
            ServerSystemContext context = manager.SystemContext;
            var typeDefinition = ExpandedNodeId.ToNodeId(typeId, context.NamespaceUris);
            var padimType = ExpandedNodeId.ToNodeId(ObjectTypeIds.PADIMType, context.NamespaceUris);
            if (!context.TypeTable.IsTypeOf(typeDefinition, padimType))
            {
                throw new ArgumentException("The selected type must derive from PADIMType.", nameof(typeId));
            }
            return manager.CreateDeviceAsync(
                browseName,
                typeDefinition,
                owner => factory(context, owner, browseName),
                parent,
                cancellationToken);
        }

        /// <summary>
        /// Binds an existing generated device without requiring a standalone server or Machinery.
        /// </summary>
        /// <typeparam name="TDevice">The generated device state type.</typeparam>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="builder"/> compares equal to <see langword="null"/>.
        /// </exception>
        public static PadimDevice BindPadim<TDevice>(this IDeviceBuilder<TDevice> builder)
            where TDevice : ComponentState
        {
            if (builder == null)
            {
                throw new ArgumentNullException(nameof(builder));
            }
            if (PadimDevice.TryGetHandle(builder.Device, out PadimDevice? existing))
            {
                return existing;
            }
            return new PadimDevice(builder.Manager, builder.Device);
        }
    }
}
