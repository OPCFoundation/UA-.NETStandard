// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using Microsoft.Extensions.Logging;
using Opc.Ua.Redaction;

namespace Opc.Ua.OpenUsd.Client
{
    /// <summary>
    /// Source-generated log messages for the <see cref="OpenUsdConnector"/>.
    /// </summary>
    internal static partial class OpenUsdConnectorLog
    {
        /// <summary>
        /// Reports a binding left unresolved because its source or conversion metadata is invalid.
        /// </summary>
        [LoggerMessage(EventId = OpenUsdEventIds.Connector + 23, Level = LogLevel.Warning,
            Message = "OpenUSD telemetry binding {DescriptorId} has invalid activation or binding metadata " +
                "({StatusCode}).")]
        public static partial void BindingMetadataRejected(
            this ILogger logger, NodeId descriptorId, StatusCode statusCode);

        [LoggerMessage(EventId = OpenUsdEventIds.Connector + 0, Level = LogLevel.Debug,
            Message = "Composed {Count} component(s) for '{TargetPrimPath}'.")]
        public static partial void ComponentsResolved(this ILogger logger, int count, string targetPrimPath);

        [LoggerMessage(EventId = OpenUsdEventIds.Connector + 1, Level = LogLevel.Debug,
            Message = "Subscribed to OpenUSD model-change events on {EventSource}.")]
        public static partial void ModelChangeSubscribed(this ILogger logger, NodeId eventSource);

        [LoggerMessage(EventId = OpenUsdEventIds.Connector + 2, Level = LogLevel.Error,
            Message = "OpenUSD recompose failed; the next model-change event will retry.")]
        public static partial void RecomposeFailed(this ILogger logger, Exception exception);

        [LoggerMessage(EventId = OpenUsdEventIds.Connector + 3, Level = LogLevel.Information,
            Message = "Federated cross-server component to {EndpointUrl}.")]
        public static partial void CrossServerFederated(this ILogger logger, [NetworkAddress] string endpointUrl);

        [LoggerMessage(EventId = OpenUsdEventIds.Connector + 6, Level = LogLevel.Warning,
            Message = "OpenUSD remote component at {EndpointUrl} is Unresolved.")]
        public static partial void CrossServerFederationFailed(
            this ILogger logger, [NetworkAddress] string endpointUrl, Exception exception);

        /// <summary>
        /// Reports a remote placement that can no longer receive verified live values.
        /// </summary>
        [LoggerMessage(EventId = OpenUsdEventIds.Connector + 24, Level = LogLevel.Warning,
            Message = "OpenUSD remote component at {TargetPrimPath} is inactive; live updates were rejected.")]
        public static partial void RemoteComponentInactive(
            this ILogger logger, [SensitiveText] string targetPrimPath, Exception exception);

        [LoggerMessage(EventId = OpenUsdEventIds.Connector + 4, Level = LogLevel.Warning,
            Message = "Closing connector-owned remote session failed.")]
        public static partial void RemoteSessionCloseFailed(this ILogger logger, Exception exception);

        [LoggerMessage(EventId = OpenUsdEventIds.Connector + 5, Level = LogLevel.Warning,
            Message = "Refusing OpenUSD command: the session does not hold the write/Call " +
                "authorization required by {TargetNodeId}.")]
        public static partial void CommandRefusedUnauthorized(this ILogger logger, string targetNodeId);

        [LoggerMessage(EventId = OpenUsdEventIds.Connector + 7, Level = LogLevel.Information,
            Message = "OpenUSD live stream bound {BindingCount} binding(s) across " +
                "{RepresentationCount} representation(s) and is monitoring {MonitoredCount} item(s).")]
        public static partial void LiveBindingsSubscribed(
            this ILogger logger, int bindingCount, int representationCount, int monitoredCount);

        [LoggerMessage(EventId = OpenUsdEventIds.Connector + 8, Level = LogLevel.Debug,
            Message = "OpenUSD live update: {PrimPath}.{PropertyName} resolved from {SourceNodeId}.")]
        public static partial void LiveUpdateApplied(
            this ILogger logger, string primPath, string propertyName, string sourceNodeId);

        [LoggerMessage(EventId = OpenUsdEventIds.Connector + 9, Level = LogLevel.Warning,
            Message = "OpenUSD live update left {PrimPath}.{PropertyName} unresolved: the value from " +
                "{SourceNodeId} is not one the {Kind} profile accepts, so the prim will not follow it.")]
        public static partial void LiveUpdateUnresolved(
            this ILogger logger, string primPath, string propertyName, string sourceNodeId, string kind);

        /// <summary>
        /// Reports an invalid or unsupported local component selector.
        /// </summary>
        [LoggerMessage(EventId = OpenUsdEventIds.Connector + 15, Level = LogLevel.Error,
            Message = "OpenUSD component descriptor {DescriptorId} was not composed ({StatusCode}): {Reason}")]
        public static partial void ComponentSelectorRejected(
            this ILogger logger, NodeId descriptorId, StatusCode statusCode, string reason);

        /// <summary>
        /// Reports a static Many descriptor whose local container cannot be resolved.
        /// </summary>
        [LoggerMessage(EventId = OpenUsdEventIds.Connector + 18, Level = LogLevel.Warning,
            Message = "OpenUSD component descriptor {DescriptorId} is unresolved: no local component container.")]
        public static partial void ComponentContainerUnresolved(this ILogger logger, NodeId descriptorId);

        /// <summary>
        /// Reports a remote descriptor that did not pass configuration checks.
        /// </summary>
        [LoggerMessage(EventId = OpenUsdEventIds.Connector + 10, Level = LogLevel.Warning,
            Message = "OpenUSD remote component {ComponentId} has a configuration error.")]
        public static partial void RemoteConfigurationInvalid(this ILogger logger, NodeId componentId, Exception error);

        /// <summary>
        /// Reports a static One descriptor with no matching local component.
        /// </summary>
        [LoggerMessage(EventId = OpenUsdEventIds.Connector + 19, Level = LogLevel.Warning,
            Message = "OpenUSD component descriptor {DescriptorId} is unresolved: no matching local component.")]
        public static partial void ComponentOneUnresolved(this ILogger logger, NodeId descriptorId);

        /// <summary>
        /// Identifies the selected Object and any named AddIn after authoring a static One component.
        /// </summary>
        [LoggerMessage(EventId = OpenUsdEventIds.Connector + 20, Level = LogLevel.Debug,
            Message = "OpenUSD component descriptor {DescriptorId} composed {ComponentId} " +
                "with direct representation selector {RepresentationId}.")]
        public static partial void ComponentOneComposed(
            this ILogger logger, NodeId descriptorId, NodeId componentId, NodeId representationId);
    }
}
