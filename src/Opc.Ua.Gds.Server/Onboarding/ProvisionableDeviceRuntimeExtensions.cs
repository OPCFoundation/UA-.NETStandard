// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Gds.Server.Onboarding
{
    /// <summary>
    /// Binds an existing generated ProvisionableDevice without creating or claiming ownership of Resources.
    /// </summary>
    public static class ProvisionableDeviceRuntimeExtensions
    {
        /// <summary>
        /// Validates singleton layout and binds asynchronous device methods before the host publishes its nodes.
        /// The owning node manager remains responsible for placement under the shared Resources infrastructure.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// Any of the following is true:
        /// <paramref name="context"/> compares equal to <see langword="null"/>;
        /// <paramref name="device"/> compares equal to <see langword="null"/>;
        /// <paramref name="runtime"/> compares equal to <see langword="null"/>.
        /// </exception>
        public static void BindToRuntime(
            this ProvisionableDeviceState device,
            ISystemContext context,
            IProvisionableDeviceRuntime runtime)
        {
            if (device == null)
            {
                throw new ArgumentNullException(nameof(device));
            }
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            if (runtime == null)
            {
                throw new ArgumentNullException(nameof(runtime));
            }
            if (device.IsSingleton == null || device.RequestTickets == null)
            {
                throw new ServiceResultException(StatusCodes.BadNodeIdUnknown);
            }
            if (device.SetRegistrarEndpoints is { } registrarMethod &&
                (registrarMethod.OnReadRolePermissions != null ||
                    registrarMethod.OnReadUserRolePermissions != null))
            {
                throw new ServiceResultException(
                    StatusCodes.BadInvalidState, "Registrar configuration already has dynamic role permissions.");
            }
            var children = new List<BaseInstanceState>();
            device.GetChildren(context, children);
            if (runtime.IsSingleton)
            {
                foreach (BaseInstanceState child in children)
                {
                    if (child is BaseObjectState instance &&
                        (instance is ApplicationConfigurationState ||
                            instance.TypeDefinitionId == Opc.Ua.ObjectTypeIds.ApplicationConfigurationType ||
                            context.TypeTable?.IsTypeOf(
                                instance.TypeDefinitionId, Opc.Ua.ObjectTypeIds.ApplicationConfigurationType) == true))
                    {
                        throw new ServiceResultException(
                            StatusCodes.BadConfigurationError,
                            "A singleton device cannot expose separate ApplicationConfiguration components.");
                    }
                }
            }
            device.IsSingleton.Value = runtime.IsSingleton;
            ((MethodState)device.RequestTickets).OnCall = (context, call) =>
                RequestTicketsAsync(runtime, call.InputArguments, call.OutputArguments, context.CancellationToken);
            if (device.SetRegistrarEndpoints != null)
            {
                device.SetRegistrarEndpoints.RolePermissions =
                [
                    new RolePermissionType
                    {
                        RoleId = Opc.Ua.ObjectIds.WellKnownRole_SecurityAdmin,
                        Permissions = (uint)(PermissionType.Browse | PermissionType.Call)
                    }
                ];
                device.SetRegistrarEndpoints.UserRolePermissions = device.SetRegistrarEndpoints.RolePermissions;
                ((MethodState)device.SetRegistrarEndpoints).OnCall = (callContext, call) => SetRegistrarEndpointsAsync(
                    runtime, callContext.SystemContext, call.InputArguments, callContext.CancellationToken);
            }
        }

        /// <summary>
        /// Returns signed String-subtype tickets through the generated method's existing output slot.
        /// </summary>
        private static async ValueTask<ServiceResult> RequestTicketsAsync(
            IProvisionableDeviceRuntime runtime,
            ArrayOf<Variant> inputs,
            Variant[] outputs,
            CancellationToken cancellationToken)
        {
            if (inputs.Count != 0)
            {
                return StatusCodes.BadTooManyArguments;
            }
            if (outputs.Length < 1)
            {
                return StatusCodes.BadInternalError;
            }
            ArrayOf<string> tickets = await runtime.RequestTicketsAsync(cancellationToken).ConfigureAwait(false);
            outputs[0] = Variant.From(tickets);
            return ServiceResult.Good;
        }

        /// <summary>
        /// Accepts only the standard ApplicationDescription array, leaving authorization to the runtime.
        /// </summary>
        private static async ValueTask<ServiceResult> SetRegistrarEndpointsAsync(
            IProvisionableDeviceRuntime runtime,
            ISystemContext context,
            ArrayOf<Variant> inputs,
            CancellationToken cancellationToken)
        {
            if (inputs.Count != 1)
            {
                return inputs.Count == 0 ? StatusCodes.BadArgumentsMissing : StatusCodes.BadTooManyArguments;
            }
            if (!inputs[0].TryGetStructure(out ArrayOf<ApplicationDescription> registrars))
            {
                return StatusCodes.BadTypeMismatch;
            }
            await runtime.SetRegistrarEndpointsAsync(context, registrars, cancellationToken).ConfigureAwait(false);
            return ServiceResult.Good;
        }
    }
}
