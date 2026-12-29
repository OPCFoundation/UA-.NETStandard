// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Client;
using Opc.Ua.XRegistry;
using Opc.Ua.XRegistry.Client;

namespace Opc.Ua.WotCon.Client
{
    /// <summary>
    /// Wrapper around a single registry group object (a
    /// <c>ThingDescriptionGroupType</c> or <c>ThingModelGroupType</c>
    /// instance below the <c>WoTRegistry</c> object). Composes the
    /// generated <c>GroupTypeClient</c> proxy shared by
    /// both group subtypes.
    /// </summary>
    public sealed partial class WotRegistryGroupClient
    {
        /// <summary>
        /// Creates a TD Resource/Version from its exact ThingId using the generated typed Method.
        /// </summary>
        /// <param name="ct">The cancellation token passed to the asynchronous operation.</param>
        /// <param name="thingId">The thing ID.</param>
        /// <param name="versionId">The version ID.</param>
        /// <param name="requestFileOpen">The request-file-open flag supplied by the caller.</param>
        public ValueTask<WotRegistryResourceAllocation> CreateThingDescriptionResourceAsync(
            string thingId,
            string versionId = "",
            bool requestFileOpen = false,
            CancellationToken ct = default)
        {
            RequireKind(WoTDocumentKindEnum.ThingDescription);
            return CreateDocumentResourceAsync(thingId, versionId, requestFileOpen, ct);
        }

        /// <summary>
        /// Creates a TM Resource/Version from its exact ModelId using the generated typed Method.
        /// </summary>
        /// <param name="ct">The cancellation token passed to the asynchronous operation.</param>
        /// <param name="modelId">The model ID.</param>
        /// <param name="versionId">The version ID.</param>
        /// <param name="requestFileOpen">The request-file-open flag supplied by the caller.</param>
        public ValueTask<WotRegistryResourceAllocation> CreateThingModelResourceAsync(
            string modelId,
            string versionId = "",
            bool requestFileOpen = false,
            CancellationToken ct = default)
        {
            RequireKind(WoTDocumentKindEnum.ThingModel);
            return CreateDocumentResourceAsync(modelId, versionId, requestFileOpen, ct);
        }

        /// <summary>
        /// Resolves or creates a TD Resource/Version with independent logical and Version creation flags.
        /// </summary>
        /// <param name="ct">The cancellation token passed to the asynchronous operation.</param>
        /// <param name="thingId">The thing ID.</param>
        /// <param name="versionId">The version ID.</param>
        /// <param name="requestFileOpen">The request-file-open flag supplied by the caller.</param>
        public ValueTask<(WotRegistryResourceAllocation Resource, bool CreatedResource, bool CreatedVersion)>
            GetOrCreateThingDescriptionResourceAsync(
                string thingId,
                string versionId = "",
                bool requestFileOpen = false,
                CancellationToken ct = default)
        {
            RequireKind(WoTDocumentKindEnum.ThingDescription);
            return GetOrCreateDocumentResourceAsync(thingId, versionId, requestFileOpen, ct);
        }

        /// <summary>
        /// Resolves or creates a TM Resource/Version with independent logical and Version creation flags.
        /// </summary>
        /// <param name="ct">The cancellation token passed to the asynchronous operation.</param>
        /// <param name="modelId">The model ID.</param>
        /// <param name="versionId">The version ID.</param>
        /// <param name="requestFileOpen">The request-file-open flag supplied by the caller.</param>
        public ValueTask<(WotRegistryResourceAllocation Resource, bool CreatedResource, bool CreatedVersion)>
            GetOrCreateThingModelResourceAsync(
                string modelId,
                string versionId = "",
                bool requestFileOpen = false,
                CancellationToken ct = default)
        {
            RequireKind(WoTDocumentKindEnum.ThingModel);
            return GetOrCreateDocumentResourceAsync(modelId, versionId, requestFileOpen, ct);
        }

        /// <summary>
        /// Creates using this receiver's established document kind. Empty VersionId always
        /// requests a new Version; returned identifiers are the server's committed allocation.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        /// <param name="ct">The cancellation token passed to the asynchronous operation.</param>
        /// <param name="sourceId">The source ID.</param>
        /// <param name="versionId">The version ID.</param>
        /// <param name="requestFileOpen">The request-file-open flag supplied by the caller.</param>
        public async ValueTask<WotRegistryResourceAllocation> CreateDocumentResourceAsync(
            string sourceId,
            string versionId = "",
            bool requestFileOpen = false,
            CancellationToken ct = default)
        {
            (WotRegistryResourceAllocation allocation, _, _) = await ProvisionAsync(
                sourceId, versionId, requestFileOpen, getOrCreate: false, ct).ConfigureAwait(false);
            return allocation;
        }

        /// <summary>
        /// Resolves or creates using this receiver's kind. Empty VersionId selects an existing default.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        /// <param name="ct">The cancellation token passed to the asynchronous operation.</param>
        /// <param name="sourceId">The source ID.</param>
        /// <param name="versionId">The version ID.</param>
        /// <param name="requestFileOpen">The request-file-open flag supplied by the caller.</param>
        public ValueTask<(WotRegistryResourceAllocation Resource, bool CreatedResource, bool CreatedVersion)>
            GetOrCreateDocumentResourceAsync(
                string sourceId,
                string versionId = "",
                bool requestFileOpen = false,
                CancellationToken ct = default)
        {
            return ProvisionAsync(sourceId, versionId, requestFileOpen, getOrCreate: true, ct);
        }

        private async ValueTask<(WotRegistryResourceAllocation, bool, bool)> ProvisionAsync(
            string sourceId, string versionId, bool requestFileOpen, bool getOrCreate, CancellationToken ct)
        {
            await WotProvisioningContract.VerifyResourceAsync(Session, GroupNodeId, Kind, getOrCreate, ct)
                .ConfigureAwait(false);
            return requestFileOpen
                ? await ResourceWriteOperation.RunAsync(Proxy, AllocateAsync, ct).ConfigureAwait(false)
                : await AllocateAsync(null).ConfigureAwait(false);

            async ValueTask<(WotRegistryResourceAllocation, bool, bool)> AllocateAsync(
                ResourceWriteOperation? operation)
            {
                // The typed methods return both a logical Resource and a Version. Only the latter owns the file.
                (NodeId logical, NodeId version, string resourceId, string assignedVersion,
                    uint handle, bool createdResource, bool createdVersion) = operation is null
                    ? await RequestAsync(Proxy).ConfigureAwait(false)
                    : await operation.AcquireAsync(() => RequestAsync(BindGroup(operation.Owner)),
                        nodeIndex: 1, handleIndex: 4).ConfigureAwait(false);
                try
                {
                    WotRegistryResourceAllocation result = Allocation(
                        logical, version, resourceId, assignedVersion, handle, createdVersion);
                    if (!createdVersion &&
                        await result.Version.HasContentAsync(
                            operation?.Owner.Client as ISession ?? Session, ct).ConfigureAwait(false) == false)
                    {
                        result.Version.MarkPendingStructuralVersion();
                    }
                    operation?.Owner.Validate();
                    return (result, createdResource, createdVersion);
                }
                catch (Exception ex) when (operation != null && !version.IsNull && handle != 0)
                {
                    await operation.CloseAfterFailureAsync(version, handle, ex).ConfigureAwait(false);
                    throw;
                }
            }

            async ValueTask<(NodeId, NodeId, string, string, uint, bool, bool)> RequestAsync(GroupTypeClient group)
            {
                if (getOrCreate)
                {
                    return group switch
                    {
                        ThingModelGroupTypeClient tm => await tm
                            .GetOrCreateThingModelResourceAsync(sourceId, versionId, requestFileOpen, ct)
                            .ConfigureAwait(false),
                        ThingDescriptionGroupTypeClient td => await td
                            .GetOrCreateThingDescriptionResourceAsync(sourceId, versionId, requestFileOpen, ct)
                            .ConfigureAwait(false),
                        _ => throw new ServiceResultException(
                            StatusCodes.BadNotSupported, "A typed group proxy is required.")
                    };
                }
                (NodeId logical, NodeId version, string resourceId, string assignedVersion, uint handle) =
                    group switch
                    {
                        ThingModelGroupTypeClient tm => await tm
                            .CreateThingModelResourceAsync(sourceId, versionId, requestFileOpen, ct)
                            .ConfigureAwait(false),
                        ThingDescriptionGroupTypeClient td => await td
                            .CreateThingDescriptionResourceAsync(sourceId, versionId, requestFileOpen, ct)
                            .ConfigureAwait(false),
                        _ => throw new ServiceResultException(
                            StatusCodes.BadNotSupported, "A typed group proxy is required.")
                    };
                return (logical, version, resourceId, assignedVersion, handle, true, true);
            }
        }

        private GroupTypeClient BindGroup(CallOwner owner)
        {
            return Proxy switch
            {
                ThingModelGroupTypeClient => new ThingModelGroupTypeClient(owner.Client, GroupNodeId, Telemetry)
                {
                    ValidateOwner = owner.IsCurrent
                },
                ThingDescriptionGroupTypeClient => new ThingDescriptionGroupTypeClient(
                    owner.Client, GroupNodeId, Telemetry)
                {
                    ValidateOwner = owner.IsCurrent
                },
                _ => throw new ServiceResultException(StatusCodes.BadNotSupported, "A typed group proxy is required.")
            };
        }

        private WotRegistryResourceAllocation Allocation(
            NodeId logical,
            NodeId version,
            string resourceId,
            string versionId,
            uint fileHandle,
            bool pending)
        {
            if (logical.IsNull ||
                version.IsNull ||
                logical == version ||
                string.IsNullOrEmpty(resourceId) ||
                string.IsNullOrEmpty(versionId))
            {
                throw new ServiceResultException(
                    StatusCodes.BadUnexpectedError, "Typed provisioning returned invalid Resource/Version identities.");
            }
            return new WotRegistryResourceAllocation(
                OpenResourceClient(logical, resourceId, string.Empty, pendingStructuralVersion: false),
                OpenResourceClient(version, resourceId, versionId, pending),
                fileHandle);
        }

        private void RequireKind(WoTDocumentKindEnum kind)
        {
            if (Kind != kind)
            {
                throw new ServiceResultException(
                    StatusCodes.BadInvalidArgument, "The typed resource Method does not match this group's kind.");
            }
        }
    }

    /// <summary>
    /// The server-assigned logical Resource, exact Version and optional session-owned write handle.
    /// Close a nonzero FileHandle on Version; it is not a logical-default file handle.
    /// </summary>
    public sealed class WotRegistryResourceAllocation
    {
        /// <summary>
        /// Initializes a new <c>WotRegistryResourceAllocation</c> instance.
        /// </summary>
        /// <param name="logicalResource">The logical resource used to initialize the instance.</param>
        /// <param name="version">The version used to initialize the instance.</param>
        /// <param name="fileHandle">The file handle used to initialize the instance.</param>
        internal WotRegistryResourceAllocation(
            WotRegistryResourceClient logicalResource,
            WotRegistryResourceClient version,
            uint fileHandle)
        {
            LogicalResource = logicalResource;
            Version = version;
            FileHandle = fileHandle;
        }

        /// <summary>
        /// Gets the stable logical Resource wrapper.
        /// </summary>
        public WotRegistryResourceClient LogicalResource { get; }

        /// <summary>
        /// Gets the exact Version wrapper.
        /// </summary>
        public WotRegistryResourceClient Version { get; }

        /// <summary>
        /// Gets the exact-Version write handle, or zero when no file was requested.
        /// </summary>
        public uint FileHandle { get; }
    }
}
