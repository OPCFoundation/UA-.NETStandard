// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Server;
using Opc.Ua.WotCon.Server.Registry;

namespace Opc.Ua.WotCon.Server
{
    /// <summary>
    /// Adapts the WoT Connectivity registry service to the shared xRegistry projection engine.
    /// </summary>
    internal sealed partial class WotRegistryProjection
    {
        /// <summary>
        /// Prepares the read image of the registry for the intended snapshot.
        /// </summary>
        /// <param name="previous">The WoT registry snapshot.</param>
        /// <param name="intended">The WoT registry snapshot.</param>
        internal INodeManagerReadImage PrepareReadImage(
            WotRegistrySnapshot previous, WotRegistrySnapshot intended)
        {
            if (m_manager.Server.TryGetNodeManager() is not INodeManagerReadImageSource)
            {
                throw new NotSupportedException("The native host cannot retain captured registry read images.");
            }
            // Requests captured before the first image must retain its predecessor after publication.
            if (Volatile.Read(ref m_initialReadImage) is null)
            {
                Interlocked.CompareExchange(ref m_initialReadImage, new RegistryReadImage(m_manager, previous), null);
            }
            return new RegistryReadImage(m_manager, intended);
        }

        /// <summary>
        /// Binds the published registry properties to read-only access.
        /// </summary>
        /// <param name="registry">The wo t registry state.</param>
        internal void BindPublishedRegistryProperties(WoTRegistryState registry)
        {
            registry.RefreshGeneration!.AccessLevel = AccessLevels.CurrentRead;
            registry.RefreshGeneration.UserAccessLevel = AccessLevels.CurrentRead;
            registry.RefreshGeneration.ValueSource = new CallbackValueSource((context, _, _) =>
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                uint generation = GetCapturedReadImage(context.SystemContext)?.RefreshGeneration ??
                    m_registry.Current.RefreshGeneration;
                return new ValueTask<ValueReadResult>(
                    new ValueReadResult(Variant.From(generation)));
            });
            registry.LastRefreshTime!.AccessLevel = AccessLevels.CurrentRead;
            registry.LastRefreshTime.UserAccessLevel = AccessLevels.CurrentRead;
            registry.LastRefreshTime.StatusCode = StatusCodes.BadWaitingForInitialData;
            registry.LastRefreshTime.ValueSource = new CallbackValueSource((valueContext, _, _) =>
            {
                valueContext.CancellationToken.ThrowIfCancellationRequested();
                WoTRefreshSummaryDataType? summary = m_manager.Coordinator.LastRefreshSummary;
                return new ValueTask<ValueReadResult>(summary is null
                    ? new ValueReadResult(Variant.Null) { Result = StatusCodes.BadWaitingForInitialData }
                    : new ValueReadResult(Variant.From(summary.EndTime)));
            });
            registry.LastRefreshSummary!.AccessLevel = AccessLevels.CurrentRead;
            registry.LastRefreshSummary.UserAccessLevel = AccessLevels.CurrentRead;
            registry.LastRefreshSummary.StatusCode = StatusCodes.BadWaitingForInitialData;
            registry.LastRefreshSummary.ValueSource = new CallbackValueSource((valueContext, _, _) =>
            {
                valueContext.CancellationToken.ThrowIfCancellationRequested();
                WoTRefreshSummaryDataType? summary = m_manager.Coordinator.LastRefreshSummary;
                return new ValueTask<ValueReadResult>(summary is null
                    ? new ValueReadResult(Variant.Null) { Result = StatusCodes.BadWaitingForInitialData }
                    : new ValueReadResult(Variant.FromStructure(summary)));
            });
        }

        private void BindPublishedResourceProperties(
            WoTDocumentState document, WotResource resource, string versionId)
        {
            (string, string) identity = (resource.GroupId, resource.ResourceId);
            ResourceReadImage initial = ResourceReadImage.Capture(resource);
            document.ActiveVersionId!.ValueSource = new CallbackValueSource((context, _, _) =>
                ReadPublishedResourcePropertyAsync(context.SystemContext, identity, initial,
                    static image => Variant.From(image.ActiveVersionId ?? string.Empty), context.CancellationToken));
            document.MaterializedNodeCount!.ValueSource = new CallbackValueSource((context, _, _) =>
                ReadPublishedResourcePropertyAsync(context.SystemContext, identity, initial,
                    static image => Variant.From(image.MaterializedNodeCount), context.CancellationToken));
            document.RootNodeId!.ValueSource = new CallbackValueSource((context, _, _) =>
                ReadPublishedResourcePropertyAsync(context.SystemContext, identity, initial,
                    static image => Variant.From(image.RootNodeId), context.CancellationToken));
            document.RefreshGeneration!.ValueSource = new CallbackValueSource((context, _, _) =>
                ReadPublishedResourcePropertyAsync(context.SystemContext, identity, initial,
                    static image => Variant.From(image.RefreshGeneration), context.CancellationToken));
            document.LastRefreshTime!.ValueSource = new CallbackValueSource((context, _, _) =>
                ReadPublishedResourcePropertyAsync(context.SystemContext, identity, initial,
                    static image => Variant.From(image.LastRefreshTime), context.CancellationToken));
            if (document.LoadState is { } loadState)
            {
                loadState.ValueSource = new CallbackValueSource((context, _, _) =>
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    if (!string.IsNullOrEmpty(versionId) &&
                        m_registry.Current.FindResource(resource.GroupId, resource.ResourceId)?
                            .FindVersion(versionId)?.HasValidationFailure == true)
                    {
                        return new ValueTask<ValueReadResult>(
                            new ValueReadResult(Variant.From((int)WoTLoadStateEnum.Failed)));
                    }
                    return ReadPublishedResourcePropertyAsync(context.SystemContext, identity, initial,
                        static image => Variant.From((int)image.LoadState), context.CancellationToken);
                });
            }
        }

        private ValueTask<ValueReadResult> ReadPublishedResourcePropertyAsync(
            ISystemContext context,
            (string GroupId, string ResourceId) identity,
            ResourceReadImage initial,
            Func<ResourceReadImage, Variant> select,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RegistryReadImage? captured = GetCapturedReadImage(context);
            ResourceReadImage resource;
            bool found;
            if (captured is not null)
            {
                found = captured.TryGetResource(identity, out resource);
            }
            else
            {
                WotResource? current = m_registry.Current.FindResource(identity.GroupId, identity.ResourceId);
                found = current is not null;
                resource = current is null ? default : ResourceReadImage.Capture(current);
            }
            if (!found)
            {
                if (initial.ActiveVersionId is not null)
                {
                    return new ValueTask<ValueReadResult>(
                        new ValueReadResult(Variant.Null) { Result = StatusCodes.BadWaitingForInitialData });
                }
                resource = initial;
            }
            return new ValueTask<ValueReadResult>(
                new ValueReadResult(select(resource)));
        }

        private RegistryReadImage? GetCapturedReadImage(ISystemContext context)
        {
            if (context is not ServerSystemContext { OperationContext: { } operation } ||
                m_manager.Server.TryGetNodeManager() is not INodeManagerReadImageSource images)
            {
                return null;
            }
            return images.GetReadImage(operation, m_manager) switch
            {
                RegistryReadImage current => current,
                null => Volatile.Read(ref m_initialReadImage),
                _ => throw new InvalidOperationException("The registry has an incompatible native read image.")
            };
        }

        private RegistryReadImage? m_initialReadImage;

        private sealed class RegistryReadImage(IAsyncNodeManager owner, WotRegistrySnapshot snapshot)
            : INodeManagerReadImage
        {
            /// <summary>
            /// Gets the async node manager for <c>RegistryReadImage</c>.
            /// </summary>
            public IAsyncNodeManager Owner { get; } = owner;

            /// <summary>
            /// Gets the refresh generation for <c>RegistryReadImage</c>.
            /// </summary>
            public uint RefreshGeneration { get; } = snapshot.RefreshGeneration;

            /// <summary>
            /// Tries to get the read image of a resource by its group and resource identity.
            /// </summary>
            /// <param name="identity">The group and resource identifiers.</param>
            /// <param name="resource">The resource read image.</param>
            public bool TryGetResource((string, string) identity, out ResourceReadImage resource)
            {
                return m_resources.TryGetValue(identity, out resource);
            }

            private readonly Dictionary<(string, string), ResourceReadImage> m_resources = snapshot.AllResources()
                .ToDictionary(resource => (resource.GroupId, resource.ResourceId), ResourceReadImage.Capture);
        }

        private readonly record struct ResourceReadImage(
            string? ActiveVersionId,
            uint RefreshGeneration,
            uint MaterializedNodeCount,
            NodeId RootNodeId,
            WoTLoadStateEnum LoadState,
            DateTimeUtc LastRefreshTime)
        {
            /// <summary>
            /// Captures an immutable read image of a resource.
            /// </summary>
            /// <param name="resource">The WoT resource.</param>
            public static ResourceReadImage Capture(WotResource resource)
            {
                return new ResourceReadImage(
                    resource.ActiveVersionId, resource.RefreshGeneration, (uint)resource.MaterializedNodeCount,
                    resource.RootNodeId, resource.LoadState, (DateTimeUtc)resource.LastRefreshTime);
            }
        }
    }
}
