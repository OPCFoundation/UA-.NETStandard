// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Onboarding;

namespace Opc.Ua.Gds.Server.Onboarding
{
    /// <summary>
    /// Binds generated DeviceRegistrarState methods to the registrar runtime.
    /// </summary>
    public static class DeviceRegistrarRuntimeExtensions
    {
        /// <summary>
        /// Wires the registrar runtime methods, including identity selection and candidate registration.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// Any of the following is true:
        /// <paramref name="registrar"/> compares equal to <see langword="null"/>;
        /// <paramref name="runtime"/> compares equal to <see langword="null"/>.
        /// </exception>
        public static void BindToRuntime(this DeviceRegistrarState registrar, IDeviceRegistrarRuntime runtime)
        {
            if (registrar == null)
            {
                throw new ArgumentNullException(nameof(registrar));
            }
            if (runtime == null)
            {
                throw new ArgumentNullException(nameof(runtime));
            }
            if (registrar.ProvideIdentities == null ||
                registrar.UpdateSoftwareStatus == null ||
                registrar.RegisterDeviceEndpoint == null ||
                registrar.GetManagers == null ||
                registrar.RegisterManagedApplication == null)
            {
                throw new ServiceResultException(StatusCodes.BadNodeIdUnknown);
            }

            // The raw handlers replace the generated typed bindings (a method has one OnCall slot).
            ((MethodState)registrar.ProvideIdentities).OnCall = (context, call) => ProvideIdentitiesAsync(
                runtime, context.SystemContext, call.InputArguments, call.OutputArguments, context.CancellationToken);
            ((MethodState)registrar.UpdateSoftwareStatus).OnCall = (context, call) =>
                UpdateSoftwareStatusAsync(runtime, context.SystemContext, call.InputArguments, context.CancellationToken);
            ((MethodState)registrar.RegisterDeviceEndpoint).OnCall = (context, call) =>
                RegisterDeviceEndpointAsync(runtime, context.SystemContext, call.InputArguments, context.CancellationToken);
            ((MethodState)registrar.GetManagers).OnCall = (context, call) => GetManagersAsync(
                runtime, context.SystemContext, call.InputArguments, call.OutputArguments, context.CancellationToken);
            ((MethodState)registrar.RegisterManagedApplication).OnCall = (context, call) => RegisterManagedApplicationAsync(
                runtime, context.SystemContext, call.InputArguments, call.OutputArguments, context.CancellationToken);
        }

        private static async ValueTask<ServiceResult> ProvideIdentitiesAsync(
            IDeviceRegistrarRuntime runtime,
            ISystemContext context,
            ArrayOf<Variant> inputs,
            Variant[] outputs,
            CancellationToken cancellationToken)
        {
            ServiceResult count = CheckCount(inputs.Count, 3);
            if (ServiceResult.IsBad(count))
            {
                return count;
            }
            if (!inputs[0].TryGetValue(out ArrayOf<ByteString> identities))
            {
                return StatusCodes.BadTypeMismatch;
            }
            ArrayOf<ByteString> issuers = default;
            ArrayOf<string> tickets = default;
            if ((!inputs[1].IsNull && !inputs[1].TryGetValue(out issuers)) ||
                (!inputs[2].IsNull && !inputs[2].TryGetValue(out tickets)))
            {
                return StatusCodes.BadTypeMismatch;
            }
            if (outputs.Length < 4)
            {
                return StatusCodes.BadInternalError;
            }
            DeviceRegistrarIdentityResult result = await runtime.ProvideIdentitiesAsync(
                context, identities, issuers, tickets, cancellationToken).ConfigureAwait(false);
            outputs[0] = result.SelectedIdentity;
            outputs[1] = Variant.FromStructure(result.MatchingTicket);
            outputs[2] = result.ApplicationId;
            outputs[3] = Variant.FromStructure(result.SoftwareUpdateManager!);
            return ServiceResult.Good;
        }

        private static async ValueTask<ServiceResult> UpdateSoftwareStatusAsync(
            IDeviceRegistrarRuntime runtime,
            ISystemContext context,
            ArrayOf<Variant> inputs,
            CancellationToken cancellationToken)
        {
            ServiceResult count = CheckCount(inputs.Count, 3);
            if (ServiceResult.IsBad(count))
            {
                return count;
            }
            if (!inputs[0].TryGetValue(out string productInstanceUri) ||
                !inputs[1].TryGetValue(out bool status) ||
                !inputs[2].TryGetValue(out string softwareRevision))
            {
                return StatusCodes.BadTypeMismatch;
            }
            await runtime.UpdateSoftwareStatusAsync(
                context, productInstanceUri, status, softwareRevision, cancellationToken).ConfigureAwait(false);
            return ServiceResult.Good;
        }

        private static async ValueTask<ServiceResult> RegisterDeviceEndpointAsync(
            IDeviceRegistrarRuntime runtime,
            ISystemContext context,
            ArrayOf<Variant> inputs,
            CancellationToken cancellationToken)
        {
            ServiceResult count = CheckCount(inputs.Count, 1);
            if (ServiceResult.IsBad(count))
            {
                return count;
            }
            if (!inputs[0].TryGetStructure<ApplicationDescription>(out ApplicationDescription? application) ||
                application == null)
            {
                return StatusCodes.BadTypeMismatch;
            }
            await runtime.RegisterDeviceEndpointAsync(context, application, cancellationToken).ConfigureAwait(false);
            return ServiceResult.Good;
        }

        private static async ValueTask<ServiceResult> GetManagersAsync(
            IDeviceRegistrarRuntime runtime,
            ISystemContext context,
            ArrayOf<Variant> inputs,
            Variant[] outputs,
            CancellationToken cancellationToken)
        {
            ServiceResult count = CheckCount(inputs.Count, 0);
            if (ServiceResult.IsBad(count))
            {
                return count;
            }
            if (outputs.Length < 1)
            {
                return StatusCodes.BadInternalError;
            }
            ArrayOf<ManagerDescription> managers = await runtime.GetManagersAsync(
                context, cancellationToken).ConfigureAwait(false);
            outputs[0] = Variant.FromStructure(managers);
            return ServiceResult.Good;
        }

        private static async ValueTask<ServiceResult> RegisterManagedApplicationAsync(
            IDeviceRegistrarRuntime runtime,
            ISystemContext context,
            ArrayOf<Variant> inputs,
            Variant[] outputs,
            CancellationToken cancellationToken)
        {
            ServiceResult count = CheckCount(inputs.Count, 2);
            if (ServiceResult.IsBad(count))
            {
                return count;
            }
            if (!inputs[0].TryGetStructure<ApplicationRecordDataType>(out ApplicationRecordDataType? application) ||
                application == null ||
                !inputs[1].TryGetValue(out string protocolUri))
            {
                return StatusCodes.BadTypeMismatch;
            }
            if (outputs.Length < 1)
            {
                return StatusCodes.BadInternalError;
            }
            NodeId applicationId = await runtime.RegisterManagedApplicationAsync(
                context, application, protocolUri, cancellationToken).ConfigureAwait(false);
            outputs[0] = applicationId;
            return ServiceResult.Good;
        }

        private static ServiceResult CheckCount(int actual, int expected)
        {
            if (actual < expected)
            {
                return StatusCodes.BadArgumentsMissing;
            }
            return actual > expected ? StatusCodes.BadTooManyArguments : ServiceResult.Good;
        }
    }
}
