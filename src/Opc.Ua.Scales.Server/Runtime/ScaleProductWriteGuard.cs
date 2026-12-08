// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Scales.Server.Runtime
{
    /// <summary>
    /// Composes product session-owner access and native cache writes without replacing application value handlers.
    /// </summary>
    internal sealed class ScaleProductWriteGuard
    {
        /// <summary>
        /// Captures the existing callbacks and watches for subsequently materialised children.
        /// </summary>
        private ScaleProductWriteGuard(
            ScaleRuntimeServices services,
            ProductState? product,
            ScaleDeviceState? scaleRoot,
            NodeState node,
            ScaleWriteGate? writeGate)
        {
            m_services = services;
            m_product = product;
            m_scaleRoot = scaleRoot;
            m_writeGate = writeGate;
            m_stateChanged = node.OnStateChanged;
            node.OnStateChanged = OnStateChanged;
            if (product != null && node is BaseVariableState variable)
            {
                m_readUserAccessLevel = variable.OnReadUserAccessLevel;
                variable.OnReadUserAccessLevel = ReadUserAccessLevel;
            }
        }

        /// <summary>
        /// Binds every product descendant in a subtree, including a separately registered optional member.
        /// </summary>
        internal static void Bind(ScaleRuntimeServices services, NodeState node, ScaleWriteGate? writeGate)
        {
            ProductState? product = null;
            ScaleDeviceState? scaleRoot = null;
            bool asynchronousChangeMaskNotifications = false;
            for (NodeState? ancestor = node; ancestor is BaseInstanceState instance; ancestor = instance.Parent)
            {
                asynchronousChangeMaskNotifications |= instance is MultiStateValueDiscreteState;
                if (instance is ProductState owner)
                {
                    product = owner;
                }
                if (instance is ScaleDeviceState scale)
                {
                    scaleRoot = scale;
                    break;
                }
            }
            Bind(services, node, product, scaleRoot, writeGate, asynchronousChangeMaskNotifications);
        }

        /// <summary>
        /// Composes request write access with the product lock while leaving the manager's own context trusted.
        /// </summary>
        private ServiceResult ReadUserAccessLevel(ISystemContext context, NodeState node, ref byte value)
        {
            ServiceResult result = m_readUserAccessLevel?.Invoke(context, node, ref value) ?? ServiceResult.Good;
            if (ServiceResult.IsBad(result) ||
                ((value & AccessLevels.CurrentWrite) != 0 &&
                    m_product is { } product &&
                    ServiceResult.IsBad(ScaleValues.CheckLock(m_services, context, product.NodeId))))
            {
                value = (byte)(value & ~AccessLevels.CurrentWrite);
            }
            return result;
        }

        /// <summary>
        /// Protects newly materialised members before forwarding their parent's change notification.
        /// </summary>
        private void OnStateChanged(ISystemContext context, NodeState node, NodeStateChangeMasks changeMasks)
        {
            if ((changeMasks & NodeStateChangeMasks.Children) != 0)
            {
                m_services.BindProductWriteGuards(node, m_writeGate);
            }
            m_stateChanged?.Invoke(context, node, changeMasks);
        }

        /// <summary>
        /// Walks a subtree while retaining its nearest product owner.
        /// </summary>
        private static void Bind(
            ScaleRuntimeServices services,
            NodeState node,
            ProductState? product,
            ScaleDeviceState? scaleRoot,
            ScaleWriteGate? writeGate,
            bool asynchronousChangeMaskNotifications)
        {
            product = node as ProductState ?? product;
            scaleRoot = node as ScaleDeviceState ?? scaleRoot;
            asynchronousChangeMaskNotifications |= node is MultiStateValueDiscreteState;
            writeGate ??= FindWriteGate(services, node, product, scaleRoot);
            if (writeGate != null)
            {
                ScaleWriteGate gate = writeGate;
                var executor = new NodeWriteOperationExecutor(
                    operation =>
                    {
                        BaseVariableState? derived = null;
                        return gate.TryExecuteWithNotifications(() =>
                            {
                                ServiceResult writeResult = operation();
                                if (ServiceResult.IsGood(writeResult))
                                {
                                    derived = services.RefreshNominalDerivedValue(node);
                                }
                                return writeResult;
                            },
                            () => derived?.ClearChangeMasks(services.Context, includeChildren: false),
                            out ServiceResult result)
                            ? result
                            : ServiceResult.Create(
                                StatusCodes.BadInvalidState,
                                "A scale write is awaiting an asynchronous state notification.");
                    },
                    (operation, cancellationToken) =>
                    {
                        BaseVariableState? derived = null;
                        return gate.ExecuteWithNotificationsAsync(async ct =>
                        {
                            ServiceResult writeResult = await operation(ct).ConfigureAwait(false);
                            if (ServiceResult.IsGood(writeResult))
                            {
                                derived = services.RefreshNominalDerivedValue(node);
                            }
                            return writeResult;
                        }, async () =>
                        {
                            if (derived != null)
                            {
                                await derived.ClearChangeMasksAsync(services.Context, includeChildren: false)
                                    .ConfigureAwait(false);
                            }
                        }, cancellationToken);
                    },
                    gate.NodeWriteExecutor.ExecuteNotificationsAsync);
                node.BindWriteOperationExecutor(
                    product is CheckweigherProductState checkweigher &&
                        ReferenceEquals(checkweigher.NominalWeight, node)
                        ? executor : gate.NodeWriteExecutor,
                    asynchronousChangeMaskNotifications);
            }
            if ((product != null || writeGate != null) &&
                (node.OnStateChanged?.Target is not ScaleProductWriteGuard guard ||
                    guard.m_services != services ||
                    guard.m_product != product ||
                    guard.m_scaleRoot != scaleRoot ||
                    guard.m_writeGate != writeGate))
            {
                _ = new ScaleProductWriteGuard(services, product, scaleRoot, node, writeGate);
            }
            var children = new List<BaseInstanceState>();
            node.GetChildren(services.Context, children);
            foreach (BaseInstanceState child in children)
            {
                if (child is ScaleDeviceState childScale &&
                    scaleRoot != null &&
                    !ReferenceEquals(childScale, scaleRoot))
                {
                    continue;
                }
                Bind(services, child, product, scaleRoot, writeGate, asynchronousChangeMaskNotifications);
            }
        }

        /// <summary>
        /// Retains an existing product gate when a manager registers an already bound subtree.
        /// </summary>
        private static ScaleWriteGate? FindWriteGate(
            ScaleRuntimeServices services,
            NodeState node,
            ProductState? product,
            ScaleDeviceState? scaleRoot)
        {
            if (product == null && scaleRoot == null)
            {
                return null;
            }

            for (NodeState? ancestor = node;
                ancestor is BaseInstanceState instance;
                ancestor = instance.Parent)
            {
                if (instance.OnStateChanged?.Target is ScaleProductWriteGuard guard &&
                    guard.m_services == services &&
                    guard.m_product == product &&
                    guard.m_scaleRoot == scaleRoot &&
                    guard.m_writeGate is { } existingGate)
                {
                    return existingGate;
                }
            }
            return null;
        }

        /// <summary>The runtime supplying the DI lock service.</summary>
        private readonly ScaleRuntimeServices m_services;

        /// <summary>The product whose lock restricts these values.</summary>
        private readonly ProductState? m_product;

        /// <summary>
        /// The scale that owns this subtree, when present.
        /// </summary>
        private readonly ScaleDeviceState? m_scaleRoot;

        /// <summary>
        /// The executor for the owning scale.
        /// </summary>
        private readonly ScaleWriteGate? m_writeGate;

        /// <summary>The existing access-level policy, which must never be broadened.</summary>
        private readonly NodeAttributeEventHandler<byte>? m_readUserAccessLevel;

        /// <summary>The existing state-change callback.</summary>
        private readonly NodeStateChangedHandler? m_stateChanged;
    }
}
