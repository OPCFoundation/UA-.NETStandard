// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Client
{
    /// <summary>
    /// Provides the local client and identity check for generation-bound request contexts.
    /// </summary>
    public partial class Session
    {
        /// <summary>
        /// Signals identity replacement before a request context can capture the new generation.
        /// </summary>
        internal event Action? RequestContextChanged;

        /// <summary>
        /// Identifies the non-owning local session returned by a request context.
        /// </summary>
        internal bool IsGenerationBound => this is RequestContextSession;

        /// <summary>
        /// Borrows a metadata-only session under the identity guard. Ownership transfers to
        /// the generation's cache; no metadata fetch can follow a replacement.
        /// </summary>
        internal async ValueTask<SessionRequestContext> CaptureTypeMetadataAsync(
            ComplexTypeCoordinator expected, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (m_complexTypeOwner != null)
            {
                return await m_complexTypeOwner.CaptureMetadataAsync(expected, ct).ConfigureAwait(false);
            }
            return CaptureMetadata(expected, null);
        }

        /// <summary>
        /// Verifies the selected generation before creating its private metadata client.
        /// </summary>
        internal SessionRequestContext CaptureMetadata(ComplexTypeCoordinator expected, ManagedSession? owner)
        {
            lock (m_requestContextIdentity)
            {
                if (!ReferenceEquals(m_complexTypes, expected) || !expected.IsCurrent)
                {
                    throw new ServiceResultException(StatusCodes.BadInvalidState);
                }
                return CreateRequestContext(owner, metadataOwner: expected);
            }
        }

        /// <summary>
        /// Captures one identity consistently, including when recovery recreates this object in place.
        /// </summary>
        internal SessionRequestContext CreateRequestContext(
            ManagedSession? owner, bool requireConfidentiality = false, ComplexTypeCoordinator? metadataOwner = null,
            bool applicationClient = false, bool handleOwner = false)
        {
            lock (m_requestContextIdentity)
            {
                return new SessionRequestContext(
                    owner, this, m_requestContextGeneration, requireConfidentiality, metadataOwner, applicationClient,
                    handleOwner);
            }
        }

        /// <summary>
        /// Begins dispatch before another session identity can replace the captured one.
        /// </summary>
        internal ValueTask<IServiceResponse> SendRequestContextAsync(
            SessionRequestContext context,
            IServiceRequest request,
            CancellationToken ct,
            IResponseContextFactory? responseContextFactory = null)
        {
            lock (m_requestContextIdentity)
            {
                return context.SendAsync(
                    this, m_requestContextGeneration, AuthenticationToken, request, ct, responseContextFactory);
            }
        }

        /// <summary>
        /// Reuses the generated Session services with independent local metadata and no connection ownership.
        /// </summary>
        internal Session CreateRequestContextSession(ITransportChannel channel, SessionConfiguration configuration)
        {
            return new RequestContextSession(channel, this, configuration);
        }

        private void CopyOperationLimitsFrom(Session original)
        {
            OperationLimits target = OperationLimits;
            OperationLimits source = original.OperationLimits;
            target.MaxNodesPerRead = source.MaxNodesPerRead;
            target.MaxNodesPerHistoryReadData = source.MaxNodesPerHistoryReadData;
            target.MaxNodesPerHistoryReadEvents = source.MaxNodesPerHistoryReadEvents;
            target.MaxNodesPerWrite = source.MaxNodesPerWrite;
            target.MaxNodesPerHistoryUpdateData = source.MaxNodesPerHistoryUpdateData;
            target.MaxNodesPerHistoryUpdateEvents = source.MaxNodesPerHistoryUpdateEvents;
            target.MaxNodesPerMethodCall = source.MaxNodesPerMethodCall;
            target.MaxNodesPerBrowse = source.MaxNodesPerBrowse;
            target.MaxNodesPerRegisterNodes = source.MaxNodesPerRegisterNodes;
            target.MaxNodesPerTranslateBrowsePathsToNodeIds = source.MaxNodesPerTranslateBrowsePathsToNodeIds;
            target.MaxNodesPerNodeManagement = source.MaxNodesPerNodeManagement;
            target.MaxMonitoredItemsPerCall = source.MaxMonitoredItemsPerCall;
            ServerCapabilities.MaxBrowseContinuationPoints = original.ServerCapabilities.MaxBrowseContinuationPoints;
        }

        /// <summary>
        /// A local Session implementation whose channel is a generation-checked, non-owning adapter.
        /// </summary>
        private sealed class RequestContextSession : Session
        {
            /// <summary>
            /// Initializes only local client infrastructure, not a connection or subscription copy.
            /// </summary>
            internal RequestContextSession(
                ITransportChannel channel, Session original, SessionConfiguration configuration)
                : base(
                    channel,
                    original.m_configuration,
                    new ConfiguredEndpoint(null,
                        SessionRequestContext.SnapshotEndpoint(original.ConfiguredEndpoint.Description),
                        SessionRequestContext.SnapshotEndpointConfiguration(
                            original.ConfiguredEndpoint.Configuration)),
                    channel.MessageContext,
                    original.SubscriptionEngineFactory,
                    original.m_timeProvider,
                    original.m_securityPolicies)
            {
                m_identity = original.m_identity;
                m_sessionName = original.m_sessionName;
                m_sessionTimeout = original.m_sessionTimeout;
                m_preferredLocales = original.m_preferredLocales;
                ReturnDiagnostics = original.ReturnDiagnostics;
                DefaultTimeoutHint = original.DefaultTimeoutHint;
                CopyOperationLimitsFrom(original);
                ServerCapabilities.MaxQueryContinuationPoints = original.ServerCapabilities.MaxQueryContinuationPoints;
                ServerCapabilities.MaxHistoryContinuationPoints =
                    original.ServerCapabilities.MaxHistoryContinuationPoints;
                ServerCapabilities.MinSupportedSampleRate = original.ServerCapabilities.MinSupportedSampleRate;
                ServerCapabilities.MaxArrayLength = original.ServerCapabilities.MaxArrayLength;
                ServerCapabilities.MaxStringLength = original.ServerCapabilities.MaxStringLength;
                ServerCapabilities.MaxByteStringLength = original.ServerCapabilities.MaxByteStringLength;
                ServerCapabilities.MaxSessions = original.ServerCapabilities.MaxSessions;
                ServerCapabilities.MaxSubscriptions = original.ServerCapabilities.MaxSubscriptions;
                ServerCapabilities.MaxMonitoredItems = original.ServerCapabilities.MaxMonitoredItems;
                ServerCapabilities.MaxSubscriptionsPerSession = original.ServerCapabilities.MaxSubscriptionsPerSession;
                ServerCapabilities.MaxMonitoredItemsPerSubscription =
                    original.ServerCapabilities.MaxMonitoredItemsPerSubscription;
                ServerCapabilities.MaxSelectClauseParameters = original.ServerCapabilities.MaxSelectClauseParameters;
                ServerCapabilities.MaxWhereClauseParameters = original.ServerCapabilities.MaxWhereClauseParameters;
                ServerCapabilities.MaxMonitoredItemsQueueSize = original.ServerCapabilities.MaxMonitoredItemsQueueSize;
                NodeId sessionId = SessionRequestContext.SnapshotNodeId(configuration.SessionId);
                SessionCreated(sessionId, SessionRequestContext.SnapshotNodeId(configuration.AuthenticationToken));
                m_systemContext.SessionId = sessionId;
                m_systemContext.UserIdentity = configuration.Identity;
            }

            /// <inheritdoc/>
            public override async Task<StatusCode> CloseAsync(
                int timeout, bool closeChannel, CancellationToken ct = default)
            {
                await DisposeAsync().ConfigureAwait(false);
                return StatusCodes.Good;
            }

            /// <inheritdoc/>
            protected override ValueTask DisposeAsyncCore(bool disposing)
            {
                AbandonServerSession();
                return base.DisposeAsyncCore(disposing);
            }
        }

        /// <summary>Serializes the short identity-validation and send-start operation with SessionCreated.</summary>
        private readonly Lock m_requestContextIdentity = new();

        /// <summary>Changes even when a server reuses a public identifier during recreation.</summary>
        private long m_requestContextGeneration;
    }
}
