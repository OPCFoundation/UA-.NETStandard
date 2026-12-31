// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Server;
using Opc.Ua.Server.FileSystem;
using Opc.Ua.XRegistry;
using Opc.Ua.XRegistry.Server;

namespace Opc.Ua.OpenUsd.Server
{
    public static partial class UsdAssetDelivery
    {
        /// <summary>
        /// Admits an immutable asset through the facility's configured Registry owner and adds a
        /// non-owning reference to its logical Resource. The Stage and its Assets folder must
        /// already be registered in the same facility. Use the returned exact receipt when authoring
        /// the Stage's dependency closure.
        /// </summary>
        public static async ValueTask<XRegistryLocalPayloadResult> AttachStageAssetAsync(
            XRegistryRegistrationNodeManager owner,
            OpenUsdStageState stage,
            XRegistryCollectionKey resourceCollection,
            ServedAsset asset,
            CancellationToken cancellationToken = default)
        {
            if (stage is null)
            {
                throw new ArgumentNullException(nameof(stage));
            }
            SemaphoreSlim gate = GetDeliveryGate(stage);
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (stage.ClosureManifest is not null || !string.IsNullOrEmpty(stage.ClosureId?.Value))
                {
                    return new(StatusCodes.BadInvalidState);
                }
                XRegistryLocalPayloadResult result = await AdmitStageAssetAsync(
                    owner, stage, resourceCollection, asset, cancellationToken).ConfigureAwait(false);
                if (result.Selection is not { } selected)
                {
                    return result;
                }
                try
                {
                    await owner.AddressSpace.AddReferenceAsync(
                        stage.Assets!.NodeId, ReferenceTypeIds.Organizes, false, selected.ResourceNodeId,
                        cancellationToken).ConfigureAwait(false);
                }
                catch (ServiceResultException e)
                {
                    return new(e.StatusCode, result.Decision);
                }
                catch (OperationCanceledException) when (result.Decision is not null)
                {
                    return new(StatusCodes.BadRequestCancelledByClient, result.Decision);
                }
                return result;
            }
            finally
            {
                gate.Release();
            }
        }

        private static async ValueTask<XRegistryLocalPayloadResult> AdmitStageAssetAsync(
            XRegistryRegistrationNodeManager owner,
            OpenUsdStageState stage,
            XRegistryCollectionKey resourceCollection,
            ServedAsset asset,
            CancellationToken cancellationToken)
        {
            if (owner is null)
            {
                throw new ArgumentNullException(nameof(owner));
            }
            if (stage is null)
            {
                throw new ArgumentNullException(nameof(stage));
            }
            if (resourceCollection is null)
            {
                throw new ArgumentNullException(nameof(resourceCollection));
            }
            if (asset is null)
            {
                throw new ArgumentNullException(nameof(asset));
            }
            string identifier = asset.Identifier ?? string.Empty;
            while (identifier.StartsWith("./", StringComparison.Ordinal))
            {
                identifier = identifier[2..];
            }
            if (string.IsNullOrEmpty(identifier) ||
                asset.Bytes.IsNull ||
                string.IsNullOrEmpty(asset.MediaType) ||
                !Enum.IsDefined(typeof(OpenUsdAssetKindEnum), asset.Kind))
            {
                return new(StatusCodes.BadInvalidArgument);
            }
            if (resourceCollection.Name != "usdassets" ||
                resourceCollection.Owner is not { Role: XRegistryEntityRole.Group, OwningCollection: { } family } ||
                family.Name is not ("usdassetgroups" or "usdschemaplugingroups"))
            {
                return new(StatusCodes.BadInvalidArgument);
            }
            if (stage.Parent is not FolderState { Parent: OpenUsdRootState root } stages ||
                !ReferenceEquals(root.Stages, stages) ||
                stage.Assets is not { } assets ||
                !ReferenceEquals(assets.Parent, stage) ||
                root.Artifacts is not { } registry ||
                !ReferenceEquals(registry.Parent, root) ||
                !ReferenceEquals(owner.Find(stage.NodeId), stage) ||
                !ReferenceEquals(owner.Find(assets.NodeId), assets) ||
                !ReferenceEquals(owner.Find(registry.NodeId), registry) ||
                !OwnsRegistryFile(owner, registry, registry.Capabilities) ||
                !OwnsRegistryFile(owner, registry, registry.Model))
            {
                return new(StatusCodes.BadConfigurationError);
            }

            var request = new XRegistryLocalPayloadRequest(resourceCollection, identifier, asset.MediaType,
                asset.Bytes.Copy())
            { DomainKind = (int)asset.Kind };
            NodeId groupCollectionId = await owner.FindGroupCollectionIdAsync(family, cancellationToken)
                .ConfigureAwait(false);
            ServerSystemContext context = owner.SystemContext;
            int cloud = context.NamespaceUris.GetIndex(XRegistryWellKnown.XRegistryNamespaceUri);
            if (cloud < 0 ||
                groupCollectionId.IsNull ||
                owner.Find(groupCollectionId) is not GroupCollectionState groups ||
                !ReferenceEquals(groups.Parent, registry) ||
                groups.FindChild(context, new QualifiedName(resourceCollection.Owner.Identifier, (ushort)cloud))
                    is not OpenUsdGroupState group ||
                !ReferenceEquals(group.Parent, groups) ||
                group.Xid?.Value != resourceCollection.Owner.Xid ||
                !ReferenceEquals(owner.Find(group.NodeId), group) ||
                group.FindChild(context, new QualifiedName(resourceCollection.Name, registry.BrowseName.NamespaceIndex))
                    is not OpenUsdAssetCollectionState resources ||
                !ReferenceEquals(resources.Parent, group) ||
                !ReferenceEquals(owner.Find(resources.NodeId), resources))
            {
                return new(StatusCodes.BadNotFound);
            }

            XRegistryLocalPayloadResult result = await owner.AdmitLocalPayloadAsync(request, cancellationToken)
                .ConfigureAwait(false);
            if (StatusCode.IsBad(result.StatusCode))
            {
                return result;
            }
            if (result.Selection is not { } selected ||
                selected.LogicalResource.OwningCollection != resourceCollection ||
                selected.ExactVersion.Parent != selected.LogicalResource ||
                owner.Find(selected.ResourceNodeId) is not OpenUsdAssetState logical ||
                owner.Find(selected.VersionNodeId) is not OpenUsdAssetState exact ||
                !ReferenceEquals(logical.Parent, resources) ||
                logical.Versions is not { } versions ||
                !ReferenceEquals(exact.Parent, versions) ||
                logical.VersionId?.Value != selected.ExactVersion.Identifier ||
                exact.VersionId is not null ||
                logical.Xid?.Value != selected.LogicalResource.Xid ||
                exact.Xid?.Value != selected.ExactVersion.Xid ||
                selected.Payload.Length != request.Content.Length ||
                !MatchesHostedFile(logical, selected.Payload, identifier, asset) ||
                !MatchesHostedFile(exact, selected.Payload, identifier, asset))
            {
                return new(StatusCodes.BadInvalidState, result.Decision);
            }
            return result;
        }

        /// <summary>
        /// Binds the generated asset file to the owner's committed bytes. The domain calls this from its
        /// file factory and owns the returned binding's lifetime. This does not authorize or publish anything.
        /// </summary>
        public static IFileTypeBinding BindRegistryAssetFile(
            ISystemContext context,
            OpenUsdAssetState asset,
            XRegistryLocalPayloadRequest request,
            XRegistryPayloadReference payload,
            ByteString committedBytes,
            IFileTypeBinder binder)
        {
            if (context is null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            if (asset is null)
            {
                throw new ArgumentNullException(nameof(asset));
            }
            if (payload is null)
            {
                throw new ArgumentNullException(nameof(payload));
            }
            if (binder is null)
            {
                throw new ArgumentNullException(nameof(binder));
            }
            if (request?.DomainKind is not int kind || !Enum.IsDefined(typeof(OpenUsdAssetKindEnum), kind))
            {
                throw new ArgumentException(
                    "The selected definition must have an OpenUSD asset kind.", nameof(request));
            }
            asset.AssetIdentifier!.Value = request.SourceIdentity;
            asset.AssetKind!.Value = (OpenUsdAssetKindEnum)kind;
            asset.CreateOrReplaceMediaType(
                context, context.CreateOpenUsdAssetType_MediaType(asset, forInstance: true))
                .Value = request.ContentType;
            asset.CreateOrReplaceDigest(
                context, context.CreateOpenUsdAssetType_Digest(asset, forInstance: true)).Value = payload.Sha256;
            asset.CreateOrReplaceDigestAlgorithm(
                context, context.CreateOpenUsdAssetType_DigestAlgorithm(asset, forInstance: true))
                .Value = OpenUsdDigestAlgorithmEnum.Sha256;
            return binder.Bind(asset, context, committedBytes);
        }

        private static bool OwnsRegistryFile(
            XRegistryRegistrationNodeManager owner, OpenUsdArtifactRegistryState registry, FileState? file)
        {
            return file is not null &&
                ReferenceEquals(file.Parent, registry) &&
                ReferenceEquals(owner.Find(file.NodeId), file) &&
                file.Writable?.Value == false &&
                ((MethodState?)file.Open)?.OnCall is not null &&
                ((MethodState?)file.Read)?.OnCall is not null;
        }

        private static bool MatchesHostedFile(
            OpenUsdAssetState file, XRegistryPayloadReference payload, string identifier, ServedAsset asset)
        {
            return file.AssetIdentifier?.Value == identifier &&
                file.AssetKind?.Value == asset.Kind &&
                file.ContentType?.Value == asset.MediaType &&
                file.MediaType?.Value == asset.MediaType &&
                file.Size?.Value == (ulong)payload.Length &&
                file.Writable?.Value == false &&
                file.DigestAlgorithm?.Value == OpenUsdDigestAlgorithmEnum.Sha256 &&
                file.Digest is { } digest &&
                digest.Value == payload.Sha256;
        }
    }
}
