// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.XRegistry.Server;

namespace Opc.Ua.OpenUsd.Server
{
    /// <summary>
    /// Supplies a host-configured native Registry owner and mounted Stage for a staged sample.
    /// Register the owner before the sample manager. The owner must have explicit Group and payload
    /// domains and the host's retained Registry store. No default mount or grant is provided.
    /// </summary>
    public interface IOpenUsdHostedStageProvider
    {
        /// <summary>
        /// Resolves the mount for a sample's stable scope, or returns null when it has no grant/configuration.
        /// </summary>
        OpenUsdHostedStageMount? FindMount(string scope);
    }

    /// <summary>
    /// Binds the sample to an existing Stage and the host's qualified Group admission request.
    /// </summary>
    public sealed record OpenUsdHostedStageMount(
        XRegistryRegistrationNodeManager Owner, OpenUsdStageState Stage, XRegistryLocalGroupRequest Group);

    /// <summary>
    /// Hosts a configured Stage's exact asset closure through the mounted native Registry.
    /// </summary>
    public static class OpenUsdHostedStageBootstrap
    {
        /// <summary>
        /// Resolves the explicit sample scope from the host-injected provider.
        /// </summary>
        public static ValueTask<(OpenUsdRootState Facility, OpenUsdStageState Stage)> PublishAsync(
            IOpenUsdHostedStageProvider? mounts,
            string scope,
            string rootIdentifier,
            ArrayOf<ServedAsset> assets,
            ArrayOf<(string Identifier, ArrayOf<string> Dependencies)> dependencyGraph,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(scope))
            {
                throw new ArgumentException("The sample scope is required.", nameof(scope));
            }
            OpenUsdHostedStageMount mount = mounts?.FindMount(scope)
                ?? throw new ServiceResultException(StatusCodes.BadConfigurationError,
                    $"The staged OpenUSD sample '{scope}' requires an explicit authorized Registry mount.");
            return PublishAsync(mount, rootIdentifier, assets, dependencyGraph, cancellationToken);
        }

        /// <summary>
        /// Admits the host's Group and publishes the Stage closure. Dependencies list the authored OpenUSD
        /// arcs and the sample's explicit composition inputs; unlisted layers have no direct dependencies.
        /// </summary>
        public static async ValueTask<(OpenUsdRootState Facility, OpenUsdStageState Stage)> PublishAsync(
            OpenUsdHostedStageMount mount,
            string rootIdentifier,
            ArrayOf<ServedAsset> assets,
            ArrayOf<(string Identifier, ArrayOf<string> Dependencies)> dependencyGraph,
            CancellationToken cancellationToken = default)
        {
            if (mount is null)
            {
                throw new ArgumentNullException(nameof(mount));
            }
            OpenUsdStageState stage = mount.Stage;
            XRegistryRegistrationNodeManager owner = mount.Owner;
            if (string.IsNullOrEmpty(rootIdentifier) ||
                stage.RootLayerIdentifier?.Value != rootIdentifier ||
                stage.Parent is not FolderState { Parent: OpenUsdRootState facility } stages ||
                !ReferenceEquals(facility.Stages, stages) ||
                facility.Artifacts is not { } registry ||
                facility.Representations is not { } representations ||
                !ReferenceEquals(owner.Find(stage.NodeId), stage) ||
                !ReferenceEquals(owner.Find(registry.NodeId), registry) ||
                !ReferenceEquals(owner.Find(representations.NodeId), representations) ||
                mount.Group.Collection.Name != "usdassetgroups" ||
                registry.RegistryId?.Value != mount.Group.Collection.Owner.Identifier)
            {
                throw new ServiceResultException(StatusCodes.BadConfigurationError,
                    "The sample requires a registered Stage and the facility's native asset Group collection.");
            }

            var dependencies = new Dictionary<string, ArrayOf<string>>(StringComparer.Ordinal);
            foreach ((string identifier, ArrayOf<string> paths) in dependencyGraph)
            {
                if (string.IsNullOrEmpty(identifier) || paths.IsNull || !dependencies.TryAdd(identifier, paths))
                {
                    throw new ServiceResultException(StatusCodes.BadConfigurationError,
                        "A sample dependency entry is empty or duplicated.");
                }
            }
            var input = new (ServedAsset Asset, ArrayOf<string> Dependencies)[assets.Count];
            var identifiers = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < input.Length; i++)
            {
                if (assets[i] is not { Identifier: { Length: > 0 } identifier, Bytes.Length: > 0 } asset)
                {
                    throw new ServiceResultException(StatusCodes.BadNotFound,
                        "A configured sample layer was not loaded.");
                }
                if (!identifiers.Add(identifier))
                {
                    throw new ServiceResultException(StatusCodes.BadConfigurationError,
                        "The sample supplies the same layer identifier twice.");
                }
                ArrayOf<string> paths = dependencies.TryGetValue(identifier, out ArrayOf<string> configured)
                    ? configured : [];
                dependencies.Remove(identifier);
                input[i] = (asset, paths);
            }
            if (dependencies.Count != 0 || !identifiers.Contains(rootIdentifier))
            {
                throw new ServiceResultException(StatusCodes.BadConfigurationError,
                    "The sample root or a dependency graph layer is missing.");
            }

            XRegistryLocalGroupResult group = await owner.AdmitLocalGroupAsync(mount.Group, cancellationToken)
                .ConfigureAwait(false);
            if (StatusCode.IsNotGood(group.StatusCode) || group.Selection is not { } selected)
            {
                throw AdmissionFailure(group.StatusCode, group.Decision, "OpenUSD sample Group admission failed.");
            }
            if (selected.ResourceCollections.Count != 1 || selected.ResourceCollections[0].Name != "usdassets")
            {
                throw new ServiceResultException(StatusCodes.BadConfigurationError,
                    "The admitted Group must have its generated usdassets collection.");
            }
            var members = new OpenUsdStageClosureMember[input.Length];
            for (int i = 0; i < members.Length; i++)
            {
                members[i] = new OpenUsdStageClosureMember(
                    selected.ResourceCollections[0], input[i].Asset, input[i].Dependencies);
            }
            OpenUsdStageClosureResult result = await UsdAssetDelivery.PublishStageClosureAsync(
                owner, stage, members, cancellationToken).ConfigureAwait(false);
            if (StatusCode.IsNotGood(result.StatusCode) || string.IsNullOrEmpty(result.ClosureId))
            {
                throw AdmissionFailure(result.StatusCode, result.AdmissionDecision,
                    "The OpenUSD sample closure was not published.");
            }
            return (facility, stage);
        }

        private static ServiceResultException AdmissionFailure(
            StatusCode status, XRegistryStateDecision? decision, string message)
        {
            return new(StatusCode.IsBad(status) ? status : StatusCodes.BadInvalidState,
                decision is null ? message :
                    $"{message} Registry decision {decision.AttemptedRevision.DecisionId}: {decision.Disposition}.");
        }
    }
}
