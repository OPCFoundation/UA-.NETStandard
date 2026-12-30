// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.PubSub.Security.Sks
{
    /// <summary>
    /// Adapts an <see cref="IPubSubKeyServiceServer"/> to the
    /// OPC UA NodeManager method-handler signatures so it can be mounted on the
    /// <c>PubSubKeyServiceType.GetSecurityKeys</c> method node.
    /// </summary>
    /// <remarks>
    /// Implements
    /// <see href="https://reference.opcfoundation.org/specs/OPC-10000-14/v1.05.06/8.3.2">
    /// Part 14 §8.3.2 GetSecurityKeys</see>. The adapter and its
    /// tests are provided so the pipeline can be wired onto the
    /// address-space node without further changes to this class.
    /// </remarks>
    public sealed class SksMethodHandler
    {
        private readonly IPubSubKeyServiceServer m_keyService;
        private readonly ILogger m_logger;

        /// <summary>
        /// Initializes a new <see cref="SksMethodHandler"/>.
        /// </summary>
        /// <param name="keyService">Key-service implementation.</param>
        /// <param name="telemetry">Telemetry context.</param>
        /// <exception cref="ArgumentNullException">
        /// Any of the following is true:
        /// <paramref name="keyService"/> is <see langword="null"/>;
        /// <paramref name="telemetry"/> is <see langword="null"/>.
        /// </exception>
        public SksMethodHandler(
            IPubSubKeyServiceServer keyService,
            ITelemetryContext telemetry)
        {
            if (keyService is null)
            {
                throw new ArgumentNullException(nameof(keyService));
            }
            if (telemetry is null)
            {
                throw new ArgumentNullException(nameof(telemetry));
            }
            m_keyService = keyService;
            m_logger = telemetry.CreateLogger<SksMethodHandler>();
        }

        /// <summary>
        /// Synchronously invokes
        /// <see cref="IPubSubKeyServiceServer.GetSecurityKeysAsync"/>
        /// and projects the result onto the spec-defined output
        /// argument vector
        /// <c>[SecurityPolicyUri, FirstTokenId, Keys, TimeToNextKey, KeyLifetime]</c>.
        /// </summary>
        /// <remarks>
        /// Retained for process-local SKS bindings using the legacy synchronous contract.
        /// Bind <see cref="HandleGetSecurityKeysAsync"/> when using a coordinated store.
        /// </remarks>
        /// <param name="context">System context.</param>
        /// <param name="objectId">
        /// NodeId of the Object the method is being called on.
        /// </param>
        /// <param name="inputArguments">Input argument list.</param>
        /// <param name="outputArguments">Output argument list.</param>
        /// <returns>Service result.</returns>
        /// <exception cref="ArgumentNullException"></exception>
        public ServiceResult HandleGetSecurityKeys(
            ISystemContext context,
            NodeId objectId,
            IList<Variant> inputArguments,
            IList<Variant> outputArguments)
        {
            if (inputArguments is null)
            {
                throw new ArgumentNullException(nameof(inputArguments));
            }
            if (m_keyService is InMemoryPubSubKeyServiceServer { UsesRemoteStore: true })
            {
                return new ServiceResult(StatusCodes.BadNotSupported);
            }
            return HandleGetSecurityKeysAsync(context, objectId, [.. inputArguments], outputArguments)
                .AsTask().GetAwaiter().GetResult();
        }

        /// <summary>
        /// Asynchronously invokes the SKS and projects its reply onto the GetSecurityKeys output arguments.
        /// </summary>
        /// <param name="context">System context.</param>
        /// <param name="objectId">NodeId of the object the method is called on.</param>
        /// <param name="inputArguments">Input arguments.</param>
        /// <param name="outputArguments">Output argument list.</param>
        /// <param name="cancellationToken">Cancellation token of the method call.</param>
        /// <returns>Service result.</returns>
        /// <exception cref="ArgumentNullException">
        /// Any of the following is true:
        /// <paramref name="context"/> is <see langword="null"/>;
        /// <paramref name="outputArguments"/> is <see langword="null"/>.
        /// </exception>
        public async ValueTask<ServiceResult> HandleGetSecurityKeysAsync(
            ISystemContext context,
            NodeId objectId,
            ArrayOf<Variant> inputArguments,
            IList<Variant> outputArguments,
            CancellationToken cancellationToken = default)
        {
            if (context is null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            if (outputArguments is null)
            {
                throw new ArgumentNullException(nameof(outputArguments));
            }
            _ = objectId;

            if (inputArguments.Count < 3)
            {
                return new ServiceResult(
                    StatusCodes.BadInvalidArgument,
                    new LocalizedText($"GetSecurityKeys expects 3 input arguments; got {inputArguments.Count}."));
            }
            if (!inputArguments[0].TryGetValue(out string? securityGroupId) ||
                string.IsNullOrEmpty(securityGroupId))
            {
                return new ServiceResult(
                    StatusCodes.BadInvalidArgument,
                    new LocalizedText("GetSecurityKeys argument 0 (SecurityGroupId) is missing or not a String."));
            }
            if (!inputArguments[1].TryGetValue(out uint startingTokenId))
            {
                return new ServiceResult(
                    StatusCodes.BadInvalidArgument,
                    new LocalizedText("GetSecurityKeys argument 1 (StartingTokenId) is missing or not a UInt32."));
            }
            if (!inputArguments[2].TryGetValue(out uint requestedKeyCount))
            {
                return new ServiceResult(
                    StatusCodes.BadInvalidArgument,
                    new LocalizedText("GetSecurityKeys argument 2 (RequestedKeyCount) is missing or not a UInt32."));
            }

            string? callerIdentity = context.UserId;
            ArrayOf<NodeId> callerRoleIds = GetCallerRoleIds(context);
            var request = new SksKeyRequest(securityGroupId, startingTokenId, requestedKeyCount);

            SksKeyResponse response;
            try
            {
                response = await m_keyService
                    .GetSecurityKeysAsync(callerIdentity ?? string.Empty, request, callerRoleIds, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OpcUaSksException ex)
            {
                m_logger.GetSecurityKeysReturned(ex, securityGroupId, ex.Status);
                return new ServiceResult(ex.Status, new LocalizedText(ex.Message));
            }
            catch (ServiceResultException ex)
            {
                m_logger.GetSecurityKeysReturned(ex, securityGroupId, ex.StatusCode);
                return new ServiceResult(ex.StatusCode);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                m_logger.GetSecurityKeysThrewUnexpectedly(ex, securityGroupId);
                return new ServiceResult(
                    StatusCodes.BadInternalError,
                    new LocalizedText(ex.Message));
            }

            var keys = new ByteString[response.Keys.Count];
            for (int i = 0; i < response.Keys.Count; i++)
            {
                byte[] entry = response.Keys[i] ?? [];
                keys[i] = new ByteString(entry);
            }
            outputArguments.Add(Variant.From(response.SecurityPolicyUri));
            outputArguments.Add(Variant.From(response.FirstTokenId));
            outputArguments.Add(Variant.From((ArrayOf<ByteString>)keys));
            outputArguments.Add(Variant.From(response.TimeToNextKey.TotalMilliseconds));
            outputArguments.Add(Variant.From(response.KeyLifetime.TotalMilliseconds));
            return ServiceResult.Good;
        }

        private static ArrayOf<NodeId> GetCallerRoleIds(ISystemContext context)
        {
            if (context is ISessionSystemContext sessionSystemContext &&
                sessionSystemContext.UserIdentity is not null)
            {
                return sessionSystemContext.UserIdentity.GrantedRoleIds;
            }

            if (context is ISessionOperationContext sessionOperationContext)
            {
                return sessionOperationContext.UserIdentity.GrantedRoleIds;
            }

            return [];
        }
    }

    /// <summary>
    /// Source-generated log messages for <see cref="SksMethodHandler"/>.
    /// </summary>
    internal static partial class SksMethodHandlerLog
    {
        [LoggerMessage(EventId = PubSubEventIds.SksMethodHandler + 0, Level = LogLevel.Debug,
            Message = "GetSecurityKeys for group {GroupId} returned {Status}.")]
        public static partial void GetSecurityKeysReturned(
            this ILogger logger,
            Exception exception,
            string groupId,
            StatusCode status);

        [LoggerMessage(EventId = PubSubEventIds.SksMethodHandler + 1, Level = LogLevel.Error,
            Message = "GetSecurityKeys for group {GroupId} threw unexpectedly.")]
        public static partial void GetSecurityKeysThrewUnexpectedly(
            this ILogger logger,
            Exception exception,
            string groupId);
    }
}
