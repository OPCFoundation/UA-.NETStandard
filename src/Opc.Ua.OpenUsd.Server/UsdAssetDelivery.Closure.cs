// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Server;
using Opc.Ua.XRegistry;
using Opc.Ua.XRegistry.Server;

namespace Opc.Ua.OpenUsd.Server
{
    /// <summary>
    /// One explicitly configured hosted layer and its direct authored dependency paths, relative to
    /// that layer's directory. Supply an explicit empty array for a leaf.
    /// </summary>
    public sealed record OpenUsdStageClosureMember(
        XRegistryCollectionKey Collection,
        ServedAsset Asset,
        ArrayOf<string> Dependencies);

    /// <summary>
    /// Result of a Stage closure publication. A nonempty identity is returned only after the complete
    /// snapshot is visible. An uncertain member decision is returned without publishing the closure.
    /// </summary>
    public sealed record OpenUsdStageClosureResult(
        StatusCode StatusCode, string? ClosureId = null, XRegistryStateDecision? AdmissionDecision = null);

    public static partial class UsdAssetDelivery
    {
        /// <summary>
        /// Publishes an initial Stage closure from an explicitly evaluated, root-relative set of hosted
        /// layers. This bounded route resolves slash-delimited relative paths; it does not parse USD,
        /// evaluate a resolver, handle session layers, or replace a published snapshot.
        /// </summary>
        public static async ValueTask<OpenUsdStageClosureResult> PublishStageClosureAsync(
            XRegistryRegistrationNodeManager owner,
            OpenUsdStageState stage,
            ArrayOf<OpenUsdStageClosureMember> members,
            CancellationToken cancellationToken = default)
        {
            if (owner is null)
            {
                throw new ArgumentNullException(nameof(owner));
            }
            if (stage is null)
            {
                throw new ArgumentNullException(nameof(stage));
            }
            SemaphoreSlim gate = GetDeliveryGate(stage);
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (stage.ClosureManifest is not null ||
                    stage.ClosureId is not null ||
                    !string.IsNullOrEmpty(stage.SessionLayerIdentifier?.Value))
                {
                    return new(StatusCodes.BadNotSupported);
                }
                if (stage.Assets is not { } assets || stage.RootLayerIdentifier?.Value is not { Length: > 0 } root)
                {
                    return new(StatusCodes.BadConfigurationError);
                }
                string? resolver = stage.ResolverContext?.Value;
                StatusCode status = PrepareClosure(root, members, out Dictionary<string, ClosureMember> closure);
                if (StatusCode.IsBad(status))
                {
                    return new(status);
                }

                var ids = new HashSet<NodeId>();
                foreach (ClosureMember member in closure.Values)
                {
                    XRegistryLocalPayloadResult result = await AdmitStageAssetAsync(
                        owner, stage, member.Collection, member.Asset, cancellationToken).ConfigureAwait(false);
                    if (StatusCode.IsBad(result.StatusCode))
                    {
                        return new(result.StatusCode, AdmissionDecision: result.Decision);
                    }
                    if (result.Selection is not { } receipt || !ids.Add(receipt.ResourceNodeId))
                    {
                        return new(StatusCodes.BadInvalidState, AdmissionDecision: result.Decision);
                    }
                    member.Receipt = receipt;
                }

                if (stage.RootLayerIdentifier.Value != root ||
                    stage.ResolverContext?.Value != resolver ||
                    !ReferenceEquals(stage.Assets, assets) ||
                    !MatchesAssetsView(owner.SystemContext, assets, ids, requireAll: false) ||
                    !MatchesRootDigest(stage, closure[root].Receipt!.Payload))
                {
                    return new(StatusCodes.BadInvalidState);
                }

                return await PublishClosureAsync(owner, stage, assets, closure, ids, root, resolver, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }

        private static SemaphoreSlim GetDeliveryGate(OpenUsdStageState stage)
        {
            return s_deliveryGates.GetValue(stage, static _ => new SemaphoreSlim(1, 1));
        }

        private static StatusCode PrepareClosure(
            string root,
            ArrayOf<OpenUsdStageClosureMember> members,
            out Dictionary<string, ClosureMember> closure)
        {
            closure = new(StringComparer.Ordinal);
            foreach (OpenUsdStageClosureMember member in members)
            {
                if (member?.Asset is not { Identifier: { Length: > 0 } identifier, Bytes.IsNull: false } asset ||
                    member.Collection is null ||
                    member.Dependencies.IsNull ||
                    AnchorDependency(string.Empty, identifier) != identifier)
                {
                    return StatusCodes.BadInvalidArgument;
                }
                var dependencies = new string[member.Dependencies.Count];
                for (int i = 0; i < dependencies.Length; i++)
                {
                    string? path = AnchorDependency(identifier, member.Dependencies[i]);
                    if (path is null)
                    {
                        return StatusCodes.BadInvalidArgument;
                    }
                    dependencies[i] = path;
                }
                if (!closure.TryAdd(identifier, new ClosureMember(member.Collection,
                    new ServedAsset(identifier, asset.Kind, asset.Bytes.Copy(), asset.MediaType), dependencies)))
                {
                    return StatusCodes.BadInvalidArgument;
                }
            }

            var pending = new Stack<string>();
            var reached = new HashSet<string>(StringComparer.Ordinal);
            pending.Push(root);
            while (pending.Count != 0)
            {
                string next = pending.Pop();
                if (!reached.Add(next))
                {
                    continue;
                }
                if (!closure.TryGetValue(next, out ClosureMember? member))
                {
                    return StatusCodes.BadNotFound;
                }
                foreach (string dependency in member.Dependencies)
                {
                    pending.Push(dependency);
                }
            }
            return reached.Count == closure.Count ? StatusCodes.Good : StatusCodes.BadInvalidArgument;
        }

        private static string? AnchorDependency(string layer, string path)
        {
            if (string.IsNullOrEmpty(path) || path[0] == '/')
            {
                return null;
            }
            foreach (char character in path)
            {
                if (character is '\\' or ':' or '?' or '#' or '[' or ']' || char.IsControl(character))
                {
                    return null;
                }
            }
            int anchor = layer.AsSpan().LastIndexOf('/');
            string relative = anchor < 0 ? path : layer[..(anchor + 1)] + path;
            var parts = new List<string>();
            foreach (string part in relative.Split('/'))
            {
                if (part.Length == 0)
                {
                    return null;
                }
                if (part == ".")
                {
                    continue;
                }
                if (part == "..")
                {
                    if (parts.Count == 0)
                    {
                        return null;
                    }
                    parts.RemoveAt(parts.Count - 1);
                    continue;
                }
                parts.Add(part);
            }
            return parts.Count == 0 ? null : string.Join("/", parts);
        }

        private static bool MatchesAssetsView(
            ServerSystemContext context, FolderState assets, HashSet<NodeId> selected, bool requireAll)
        {
            var children = new List<BaseInstanceState>();
            assets.GetChildren(context, children);
            if (children.Count != 0)
            {
                return false;
            }
            var references = new List<IReference>();
            assets.GetReferences(context, references);
            int matches = 0;
            foreach (IReference reference in references)
            {
                if (!reference.IsInverse && reference.ReferenceTypeId == ReferenceTypeIds.Organizes)
                {
                    if (!selected.Contains(ExpandedNodeId.ToNodeId(reference.TargetId, context.NamespaceUris)))
                    {
                        return false;
                    }
                    matches++;
                }
            }
            return !requireAll || matches == selected.Count;
        }

        private static bool MatchesRootDigest(OpenUsdStageState stage, XRegistryPayloadReference payload)
        {
            return stage.RootLayerDigest is not { } digest ||
                (digest.Value == payload.Sha256 &&
                    (stage.RootLayerDigestAlgorithm?.Value ?? OpenUsdDigestAlgorithmEnum.Sha256) ==
                        OpenUsdDigestAlgorithmEnum.Sha256);
        }

        private static async ValueTask<OpenUsdStageClosureResult> PublishClosureAsync(
            XRegistryRegistrationNodeManager owner,
            OpenUsdStageState stage,
            FolderState assets,
            Dictionary<string, ClosureMember> closure,
            HashSet<NodeId> ids,
            string root,
            string? resolver,
            CancellationToken ct)
        {
            ServerSystemContext context = owner.SystemContext;
            ushort ns = stage.BrowseName.NamespaceIndex;
            OpenUsdClosureManifestState manifest = context.CreateInstanceOfOpenUsdClosureManifestType(
                stage, new QualifiedName("ClosureManifest", ns));
            manifest.ReferenceTypeId = ReferenceTypeIds.HasComponent;
            var receipts = new List<XRegistryLocalPayloadSelection>(closure.Count);
            int ordinal = 0;
            foreach (ClosureMember member in closure.Values)
            {
                string name = "Entry" + ordinal.ToString(CultureInfo.InvariantCulture);
                ordinal++;
                OpenUsdClosureEntryState entry = context.CreateInstanceOfOpenUsdClosureEntryType(
                    manifest, new QualifiedName(name, ns));
                entry.ReferenceTypeId = ReferenceTypeIds.Organizes;
                XRegistryLocalPayloadSelection selected = member.Receipt!;
                receipts.Add(selected);
                entry.AssetNodeId!.Value = selected.ResourceNodeId;
                entry.VersionId!.Value = selected.ExactVersion.Identifier;
                entry.Digest!.Value = selected.Payload.Sha256;
                entry.DigestAlgorithm!.Value = OpenUsdDigestAlgorithmEnum.Sha256;
                entry.DependsOn!.Value = new ArrayOf<string>(member.Dependencies);
                var targets = new NodeId[member.Dependencies.Length];
                for (int i = 0; i < targets.Length; i++)
                {
                    targets[i] = closure[member.Dependencies[i]].Receipt!.ResourceNodeId;
                }
                entry.DependencyTargets!.Value = new ArrayOf<NodeId>(targets);
                manifest.AddChild(entry);
            }

            try
            {
                IAsyncDisposable lease = await owner.RetainLocalPayloadsAsync(receipts, ct).ConfigureAwait(false);
                await using ConfiguredAsyncDisposable releaseSnapshot = lease.ConfigureAwait(false);
                foreach (XRegistryLocalPayloadSelection receipt in receipts)
                {
                    await owner.AddressSpace.AddReferenceAsync(assets.NodeId, ReferenceTypeIds.Organizes, false,
                        receipt.ResourceNodeId, ct).ConfigureAwait(false);
                }
                stage.CreateOrReplaceClosureManifest(context, manifest);
                await owner.AddressSpace.AddNodeAsync(manifest, ct).ConfigureAwait(false);
                PropertyState<string> marker = stage.CreateOrReplaceClosureId(
                    context, context.CreateOpenUsdStageType_ClosureId(stage, forInstance: true));
                marker.StatusCode = StatusCodes.BadWaitingForInitialData;
                marker.Value = string.Empty;
                await owner.AddressSpace.AddNodeAsync(marker, ct).ConfigureAwait(false);
                if (stage.RootLayerIdentifier?.Value != root ||
                    stage.ResolverContext?.Value != resolver ||
                    !string.IsNullOrEmpty(stage.SessionLayerIdentifier?.Value) ||
                    !ReferenceEquals(stage.Assets, assets) ||
                    !MatchesAssetsView(context, assets, ids, requireAll: true) ||
                    !MatchesRootDigest(stage, closure[root].Receipt!.Payload))
                {
                    return new(StatusCodes.BadInvalidState);
                }

                // A failed or interrupted installation never advertises a completed snapshot.
                string id = Guid.NewGuid().ToString("N");
                marker.Value = id;
                marker.StatusCode = StatusCodes.Good;
                await marker.ClearChangeMasksAsync(context, false, CancellationToken.None).ConfigureAwait(false);
                return new(StatusCodes.Good, id);
            }
            catch (ServiceResultException e)
            {
                return new(e.StatusCode);
            }
        }

        private sealed record ClosureMember(
            XRegistryCollectionKey Collection, ServedAsset Asset, string[] Dependencies)
        {
            public XRegistryLocalPayloadSelection? Receipt { get; set; }
        }

        private static readonly ConditionalWeakTable<OpenUsdStageState, SemaphoreSlim> s_deliveryGates = new();
    }
}
