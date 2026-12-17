// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Opc.Ua.Bindings
{
    /// <summary>
    /// Starts the activity of a service request that a client transport channel
    /// sends. The activity is tagged with the service when it starts, so that a
    /// sampler, which only sees the name, kind, tags and parent of an activity,
    /// can tell a Publish from a Read, Write or Call.
    /// </summary>
    internal static class ClientRequestActivity
    {
        /// <summary>
        /// The <c>rpc.system</c> tag of the OpenTelemetry RPC conventions.
        /// </summary>
        public const string RpcSystemTag = "rpc.system";

        /// <summary>
        /// The <c>rpc.method</c> tag of the OpenTelemetry RPC conventions.
        /// </summary>
        public const string RpcMethodTag = "rpc.method";

        /// <summary>
        /// The service tag, named like the tag of the client request duration metric.
        /// </summary>
        public const string ServiceTag = "opc.ua.request.service";

        /// <summary>
        /// The value of the <see cref="RpcSystemTag"/>.
        /// </summary>
        public const string RpcSystem = "opc.ua";

        /// <summary>
        /// Starts the activity of a request. Nothing is allocated and <c>null</c>
        /// is returned when nobody listens to the source.
        /// </summary>
        /// <param name="activitySource">The activity source of the channel.</param>
        /// <param name="request">The request that is sent.</param>
        /// <param name="name">The name of the activity, the caller by default.</param>
        /// <returns>The started activity, or <c>null</c>.</returns>
        public static Activity? StartRequestActivity(
            this ActivitySource activitySource,
            IServiceRequest? request,
            [CallerMemberName] string name = "")
        {
            if (!activitySource.HasListeners())
            {
                return null;
            }
            return activitySource.StartActivity(
                name,
                ActivityKind.Internal,
                parentContext: default,
                tags: request == null ? null : GetTags(request.GetType()));
        }

        /// <summary>
        /// Gets the tags of a request type. They are created once per type and
        /// shared by all activities of that type, so they must not be changed.
        /// </summary>
        /// <param name="requestType">The type of the request.</param>
        /// <returns>The tags.</returns>
        public static IReadOnlyList<KeyValuePair<string, object?>> GetTags(Type requestType)
        {
            return s_tags.GetOrAdd(requestType, s_createTags);
        }

        /// <summary>
        /// Gets the service name of a request type, the type name without the
        /// <c>Request</c> suffix (for example <c>Publish</c> for a
        /// <see cref="PublishRequest"/>).
        /// </summary>
        /// <param name="requestType">The type of the request.</param>
        /// <returns>The service name.</returns>
        public static string GetServiceName(Type requestType)
        {
            const string suffix = "Request";
            string name = requestType.Name;
            if (name.Length > suffix.Length &&
                name.EndsWith(suffix, StringComparison.Ordinal))
            {
                return name.Substring(0, name.Length - suffix.Length);
            }
            return name;
        }

        private static KeyValuePair<string, object?>[] CreateTags(Type requestType)
        {
            string service = GetServiceName(requestType);
            return
            [
                new KeyValuePair<string, object?>(RpcSystemTag, RpcSystem),
                new KeyValuePair<string, object?>(RpcMethodTag, service),
                new KeyValuePair<string, object?>(ServiceTag, service)
            ];
        }

        private static readonly Func<Type, KeyValuePair<string, object?>[]> s_createTags = CreateTags;
        private static readonly ConcurrentDictionary<Type, KeyValuePair<string, object?>[]> s_tags = new();
    }
}
