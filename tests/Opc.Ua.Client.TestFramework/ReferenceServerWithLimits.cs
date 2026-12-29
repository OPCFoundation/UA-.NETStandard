// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Server;
using Quickstarts.ReferenceServer;

namespace Opc.Ua.Client.TestFramework
{
    /// <summary>
    /// <para>
    /// Reference Server modification which allows to change the maximum number
    /// of (browse) continuation points during the execution of a test.
    /// This makes it easier to compare browse results without any restriction
    /// with results where the server may allocate only a limited number of
    /// continuation points.
    /// To make this work some other classes must be derived and modified, as
    /// well (see the SessionManagerWithLimits and
    /// MasterNodeManagerWithLimits classes).
    /// </para>
    /// <para>
    /// Use with care. This class and especially its dedicated functionality
    /// should be used for test purposes only.
    /// </para>
    /// </summary>
    public class ReferenceServerWithLimits : ReferenceServer
    {
        public ReferenceServerWithLimits(ITelemetryContext telemetry)
            : base(telemetry)
        {
            Services.AddComponent<ISessionManager>(
                (server, configuration) => SessionManagerForTest =
                    new SessionManagerWithLimits(server, configuration));
        }

        public uint TestMaxBrowseReferencesPerNode { get; set; } = 10u;
        private MasterNodeManager MasterNodeManagerReference { get; set; } = null!;
        private SessionManagerWithLimits SessionManagerForTest { get; set; } = null!;

        public override ValueTask<BrowseResponse> BrowseAsync(
            SecureChannelContext secureChannelContext,
            RequestHeader? requestHeader,
            ViewDescription? view,
            uint requestedMaxReferencesPerNode,
            ArrayOf<BrowseDescription> nodesToBrowse,
            RequestLifetime requestLifetime)
        {
            return base.BrowseAsync(
                secureChannelContext,
                requestHeader,
                view,
                TestMaxBrowseReferencesPerNode,
                nodesToBrowse,
                requestLifetime);
        }

        public void SetMaxNumberOfContinuationPoints(uint maxNumberOfContinuationPoints)
        {
            Configuration!.ServerConfiguration!.MaxBrowseContinuationPoints
                = (int)maxNumberOfContinuationPoints;
            ((MasterNodeManagerWithLimits)MasterNodeManagerReference)
                .MaxContinuationPointsPerBrowseForUnitTest =
                maxNumberOfContinuationPoints;
            foreach (Server.ISession session in SessionManagerForTest.GetSessions().ToList())
            {
                if (Server.Session.Resolve(session) is { } serverSession)
                {
                    serverSession.MaxBrowseContinuationPoints = (int)maxNumberOfContinuationPoints;
                }
            }
        }

        protected override ValueTask<IMasterNodeManager> CreateMasterNodeManagerAsync(
            IServerInternal server,
            ApplicationConfiguration configuration,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            MasterNodeManagerReference = new MasterNodeManagerWithLimits(
                server,
                configuration,
                GetReferenceInitialNodeManagerFactories());
            return new ValueTask<IMasterNodeManager>(MasterNodeManagerReference);
        }

    }

    /// <summary>
    /// The session manager of the reference server with limits.
    /// </summary>
    public class SessionManagerWithLimits : SessionManager
    {
        public SessionManagerWithLimits(
            IServerInternal server,
            ApplicationConfiguration configuration)
            : base(server, configuration)
        {
        }
    }

    /// <summary>
    /// Hack which ensures the injected maximum number of browse continuation points
    /// is really used when the browse service call is executed.
    /// </summary>
    public class MasterNodeManagerWithLimits : MasterNodeManager
    {
        /// <summary>
        /// Creates the system manager roles for a factory-configured reference server.
        /// </summary>
        public MasterNodeManagerWithLimits(
            IServerInternal server,
            ApplicationConfiguration configuration)
            : this(server, configuration, ArrayOf<IAsyncNodeManagerFactory>.Empty)
        {
        }

        /// <summary>
        /// Creates system roles after the configured application namespace declarations.
        /// </summary>
        public MasterNodeManagerWithLimits(
            IServerInternal server,
            ApplicationConfiguration configuration,
            ArrayOf<IAsyncNodeManagerFactory> initialFactories)
            : base(server, configuration, initialFactories)
        {
        }

        public uint MaxContinuationPointsPerBrowseForUnitTest { get; set; }

        /// <summary>
        /// Browses the nodes and lets only the first
        /// <see cref="MaxContinuationPointsPerBrowseForUnitTest"/> of them keep a continuation point.
        /// </summary>
        public override async ValueTask<(ArrayOf<BrowseResult> results, ArrayOf<DiagnosticInfo> diagnosticInfos)> BrowseAsync(
            OperationContext context,
            ViewDescription view,
            uint maxReferencesPerNode,
            ArrayOf<BrowseDescription> nodesToBrowse,
            CancellationToken cancellationToken = default)
        {
            (ArrayOf<BrowseResult> results, ArrayOf<DiagnosticInfo> diagnosticInfos) = await base.BrowseAsync(
                context, view, maxReferencesPerNode, nodesToBrowse, cancellationToken).ConfigureAwait(false);

            if (MaxContinuationPointsPerBrowseForUnitTest > 0)
            {
                uint continuationPointsAssigned = 0;
                foreach (BrowseResult result in results)
                {
                    if (result.ContinuationPoint.IsEmpty ||
                        ++continuationPointsAssigned <= MaxContinuationPointsPerBrowseForUnitTest)
                    {
                        continue;
                    }
                    context.Session!.ContinuationPoints.RestoreBrowse(result.ContinuationPoint)?.Dispose();
                    result.ContinuationPoint = default;
                    result.References = default;
                    result.StatusCode = StatusCodes.BadNoContinuationPoints;
                }
            }
            return (results, diagnosticInfos);
        }
    }
}
