// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Resolves the namespace metadata Object, typed or untyped, without awaiting, so synchronous
    /// node managers can read namespace defaults without blocking on asynchronous lookups.
    /// </summary>
    internal interface INamespaceMetadataSnapshot
    {
        /// <summary>
        /// Returns <c>true</c> when the metadata node of <paramref name="namespaceIndex"/>, or its
        /// definitive absence (<paramref name="state"/> is <c>null</c>), is known without awaiting.
        /// Returns <c>false</c> when the answer requires an asynchronous lookup.
        /// </summary>
        bool TryGetNamespaceMetadataState(ushort namespaceIndex, out NamespaceMetadataNode? state);
    }

    /// <summary>
    /// Resolves the namespace metadata Object, typed or untyped, for the asynchronous reads of
    /// <see cref="NamespaceDefaultPermissionReader"/>. A namespace metadata service without it
    /// only provides <see cref="NamespaceMetadataState"/> Objects through
    /// <see cref="INamespaceMetadataService.GetNamespaceMetadataStateAsync(ushort, CancellationToken)"/>.
    /// </summary>
    internal interface INamespaceMetadataSource
    {
        /// <summary>
        /// Gets the metadata Object of <paramref name="namespaceIndex"/>, typed or untyped, or
        /// <c>null</c> when the namespace has none.
        /// </summary>
        ValueTask<NamespaceMetadataNode?> GetNamespaceMetadataNodeAsync(
            ushort namespaceIndex,
            CancellationToken cancellationToken);
    }

    /// <summary>
    /// The single reader of the namespace defaults (<c>DefaultAccessRestrictions</c>,
    /// <c>DefaultRolePermissions</c> and <c>DefaultUserRolePermissions</c>, OPC 10000-5 6.3.13)
    /// used by permission checks. Values are read with the caller's system context, so
    /// value source callbacks see the caller. A missing property,
    /// a null value or a stored property that was never initialized (declared without a value,
    /// reporting <c>BadWaitingForInitialData</c>) is reported as absent, a configured zero/empty
    /// value as present. A failed
    /// read, a callback exception, a wrong type, unknown restriction bits or untyped metadata
    /// whose default properties are not resolved yet produce a Bad
    /// <see cref="NamespaceDefaultPermissions.Status"/>, which callers must treat as a denial and
    /// which is never cached.
    /// </summary>
    internal static class NamespaceDefaultPermissionReader
    {
        /// <summary>
        /// All AccessRestrictionType bits defined by OPC 10000-3 8.56.
        /// </summary>
        internal const ushort kKnownAccessRestrictionBits =
            (ushort)(AccessRestrictionType.SigningRequired |
                AccessRestrictionType.EncryptionRequired |
                AccessRestrictionType.SessionRequired |
                AccessRestrictionType.ApplyRestrictionsToBrowse);

        /// <summary>
        /// The current generation of namespace defaults. Any observed change of a default value,
        /// of the default properties or of the tracked metadata nodes moves it, which retires
        /// every value remembered by an <see cref="OperationContext"/>.
        /// </summary>
        /// <remarks>
        /// Read per monitored item by the permission caches on every core; a plain read where
        /// a 64-bit read is atomic avoids the locked compare-exchange of Interlocked.Read.
        /// </remarks>
        public static long Generation => IntPtr.Size == 8
            ? Volatile.Read(ref s_generation)
            : Interlocked.Read(ref s_generation);

        /// <summary>
        /// Retires all remembered namespace defaults.
        /// </summary>
        public static void Invalidate()
        {
            Interlocked.Increment(ref s_generation);
        }

        /// <summary>
        /// Reads the namespace defaults of <paramref name="namespaceIndex"/> for the caller of
        /// <paramref name="callerContext"/>, using the request cache of its operation context.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// Any of the following is true:
        /// <paramref name="callerContext"/> compares equal to <see langword="null"/>;
        /// <paramref name="server"/> compares equal to <see langword="null"/>.
        /// </exception>
        public static async ValueTask<NamespaceDefaultPermissions> ReadAsync(
            IServerInternal server,
            ServerSystemContext callerContext,
            ushort namespaceIndex,
            CancellationToken cancellationToken = default)
        {
            if (server == null)
            {
                throw new ArgumentNullException(nameof(server));
            }

            if (callerContext == null)
            {
                throw new ArgumentNullException(nameof(callerContext));
            }

            OperationContext? operationContext = callerContext.OperationContext;
            INamespaceMetadataService? configuration = server.NamespaceMetadata;
            if (TryGetCached(operationContext, configuration, namespaceIndex, out NamespaceDefaultPermissions cached))
            {
                return cached;
            }

            long generation = Generation;
            NamespaceMetadataNode? state = null;
            if (configuration != null)
            {
                try
                {
                    // a configuration node manager that is a metadata source also resolves untyped
                    // metadata Objects.
                    state = configuration is INamespaceMetadataSource source
                        ? await source.GetNamespaceMetadataNodeAsync(namespaceIndex, cancellationToken)
                            .ConfigureAwait(false)
                        : NamespaceMetadataNode.From(await configuration
                            .GetNamespaceMetadataStateAsync(namespaceIndex, cancellationToken)
                            .ConfigureAwait(false));
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception)
                {
                    return Failed(namespaceIndex, StatusCodes.BadInternalError, generation);
                }
            }

            return DecodeAndRemember(callerContext, operationContext, configuration, state, namespaceIndex, generation);
        }

        /// <summary>
        /// Returns the namespace defaults of <paramref name="namespaceIndex"/> when
        /// <see cref="ReadAsync"/> would return remembered values: without awaiting and without
        /// running a callback of the default properties.
        /// </summary>
        public static bool TryGetRemembered(
            IServerInternal server,
            ServerSystemContext callerContext,
            ushort namespaceIndex,
            out NamespaceDefaultPermissions permissions)
        {
            return TryGetCached(
                callerContext.OperationContext, server.NamespaceMetadata, namespaceIndex, out permissions);
        }

        /// <summary>
        /// Reads the namespace defaults of <paramref name="namespaceIndex"/> without awaiting.
        /// When the metadata node cannot be resolved without an asynchronous lookup the result
        /// is <see cref="StatusCodes.BadWouldBlock"/>, never an unrestricted default.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// Any of the following is true:
        /// <paramref name="callerContext"/> compares equal to <see langword="null"/>;
        /// <paramref name="server"/> compares equal to <see langword="null"/>.
        /// </exception>
        public static NamespaceDefaultPermissions Read(
            IServerInternal server,
            ServerSystemContext callerContext,
            ushort namespaceIndex)
        {
            if (server == null)
            {
                throw new ArgumentNullException(nameof(server));
            }

            if (callerContext == null)
            {
                throw new ArgumentNullException(nameof(callerContext));
            }

            OperationContext? operationContext = callerContext.OperationContext;
            INamespaceMetadataService? configuration = server.NamespaceMetadata;
            if (TryGetCached(operationContext, configuration, namespaceIndex, out NamespaceDefaultPermissions cached))
            {
                return cached;
            }

            long generation = Generation;
            NamespaceMetadataNode? state = null;
            if (configuration != null)
            {
                if (configuration is not INamespaceMetadataSnapshot snapshot)
                {
                    return Failed(namespaceIndex, StatusCodes.BadWouldBlock, generation);
                }

                try
                {
                    if (!snapshot.TryGetNamespaceMetadataState(namespaceIndex, out state))
                    {
                        return Failed(namespaceIndex, StatusCodes.BadWouldBlock, generation);
                    }
                }
                catch (Exception)
                {
                    return Failed(namespaceIndex, StatusCodes.BadInternalError, generation);
                }
            }

            return DecodeAndRemember(callerContext, operationContext, configuration, state, namespaceIndex, generation);
        }

        /// <summary>
        /// Looks the defaults up in the request cache of <paramref name="operationContext"/>, then
        /// in the server-wide cache of <paramref name="configuration"/>.
        /// </summary>
        private static bool TryGetCached(
            OperationContext? operationContext,
            INamespaceMetadataService? configuration,
            ushort namespaceIndex,
            out NamespaceDefaultPermissions permissions)
        {
            if (operationContext != null &&
                operationContext.Execution.TryGetDefaultPermissions(namespaceIndex, out permissions))
            {
                return true;
            }

            if (configuration is INamespaceDefaultPermissionCacheProvider provider &&
                provider.DefaultPermissionCache.TryGet(
                    namespaceIndex,
                    out permissions,
                    out StrongBox<NamespaceDefaultPermissions>? shared))
            {
                if (operationContext != null)
                {
                    // Defaults without role entries come in a box every request shares; a hit
                    // with role entries is a private copy: share it with the rest of this
                    // request only.
                    if (shared != null)
                    {
                        operationContext.Execution.SetDefaultPermissions(operationContext, shared);
                    }
                    else
                    {
                        operationContext.Execution.SetDefaultPermissions(operationContext, permissions);
                    }
                }
                return true;
            }

            permissions = default;
            return false;
        }

        /// <summary>
        /// Decodes the defaults, remembers them server-wide when they are static and for the
        /// rest of the service request of <paramref name="operationContext"/>.
        /// </summary>
        private static NamespaceDefaultPermissions DecodeAndRemember(
            ServerSystemContext callerContext,
            OperationContext? operationContext,
            INamespaceMetadataService? configuration,
            NamespaceMetadataNode? state,
            ushort namespaceIndex,
            long generation)
        {
            // capture the properties before reading them: a typed state reads its slots live.
            BaseVariableState? accessRestrictions = state?.DefaultAccessRestrictions;
            BaseVariableState? rolePermissions = state?.DefaultRolePermissions;
            BaseVariableState? userRolePermissions = state?.DefaultUserRolePermissions;
            // a callback that removes itself while it runs must not make its result look static.
            bool staticBeforeDecode = IsStatic(accessRestrictions) &&
                IsStatic(rolePermissions) &&
                IsStatic(userRolePermissions);
            // any assignment from here on, reported or not, makes the entry stale at once.
            var versions = DefaultPropertyVersions.Capture(
                accessRestrictions, rolePermissions, userRolePermissions);
            NamespaceDefaultPermissions result = Decode(callerContext, state, namespaceIndex, generation);
            if (configuration is INamespaceDefaultPermissionCacheProvider provider)
            {
                provider.DefaultPermissionCache.TryAdd(
                    state, accessRestrictions, rolePermissions, userRolePermissions, result,
                    staticBeforeDecode,
                    versions);
            }

            if (operationContext != null)
            {
                // A namespace without a metadata node has the same empty defaults for every
                // caller: requests share one box per namespace and generation. A context that
                // remembers nothing (a monitored item or session context, or a disabled cache)
                // is not given one, so it neither looks up nor allocates a box.
                if (state == null && operationContext.Execution.IsRemembered(operationContext, result))
                {
                    operationContext.Execution.SetDefaultPermissions(operationContext, GetUnconfigured(result));
                }
                else
                {
                    operationContext.Execution.SetDefaultPermissions(operationContext, result);
                }
            }
            return result;
        }

        /// <summary>
        /// Returns the shared box of the empty defaults of a namespace without a metadata node,
        /// for the generation of <paramref name="result"/>. The box is never changed.
        /// </summary>
        internal static StrongBox<NamespaceDefaultPermissions> GetUnconfigured(in NamespaceDefaultPermissions result)
        {
            ushort namespaceIndex = result.NamespaceIndex;
            StrongBox<NamespaceDefaultPermissions>?[] boxes = Volatile.Read(ref s_unconfigured);
            if (namespaceIndex < boxes.Length)
            {
                StrongBox<NamespaceDefaultPermissions>? box = Volatile.Read(ref boxes[namespaceIndex]);
                if (box != null && box.Value.Generation == result.Generation)
                {
                    return box;
                }
            }

            var created = new StrongBox<NamespaceDefaultPermissions>(result);
            if (namespaceIndex < kMaxUnconfiguredBoxes)
            {
                if (namespaceIndex >= boxes.Length)
                {
                    int length = boxes.Length;
                    while (length <= namespaceIndex)
                    {
                        length *= 2;
                    }

                    var grown = new StrongBox<NamespaceDefaultPermissions>?[length];
                    Array.Copy(boxes, grown, boxes.Length);
                    // a lost grow or store only costs another box later
                    boxes = Interlocked.CompareExchange(ref s_unconfigured, grown, boxes) == boxes
                        ? grown
                        : Volatile.Read(ref s_unconfigured);
                }

                if (namespaceIndex < boxes.Length)
                {
                    Volatile.Write(ref boxes[namespaceIndex], created);
                }
            }

            return created;
        }

        /// <summary>
        /// Decodes the defaults of an already resolved metadata node with the caller's context,
        /// without consulting or filling any cache.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="callerContext"/> compares equal to <see langword="null"/>.
        /// </exception>
        public static NamespaceDefaultPermissions Read(
            ServerSystemContext callerContext,
            NamespaceMetadataState? state,
            ushort namespaceIndex)
        {
            if (callerContext == null)
            {
                throw new ArgumentNullException(nameof(callerContext));
            }

            return Decode(callerContext, NamespaceMetadataNode.From(state), namespaceIndex, Generation);
        }

        /// <summary>
        /// Decodes the three default properties.
        /// </summary>
        private static NamespaceDefaultPermissions Decode(
            ServerSystemContext callerContext,
            NamespaceMetadataNode? state,
            ushort namespaceIndex,
            long generation)
        {
            if (state == null)
            {
                return new NamespaceDefaultPermissions(
                    namespaceIndex, AccessRestrictionType.None, default, default, generation);
            }

            if (state.IsIncomplete)
            {
                // an unresolved property could be a default that must be enforced.
                return Failed(namespaceIndex, StatusCodes.BadResourceUnavailable, generation);
            }

            StatusCode status = ReadValue(callerContext, state.DefaultAccessRestrictions, out Variant restrictionsValue);
            if (StatusCode.IsBad(status))
            {
                return Failed(namespaceIndex, status, generation);
            }

            bool hasRestrictions = !restrictionsValue.IsNull;
            AccessRestrictionType restrictions = AccessRestrictionType.None;
            if (hasRestrictions)
            {
                status = DecodeAccessRestrictions(restrictionsValue, out restrictions);
                if (StatusCode.IsBad(status))
                {
                    return Failed(namespaceIndex, status, generation);
                }
            }

            status = ReadRolePermissions(
                callerContext,
                state.DefaultRolePermissions,
                out bool hasRoles,
                out ArrayOf<RolePermissionType> roles);
            if (StatusCode.IsBad(status))
            {
                return Failed(namespaceIndex, status, generation);
            }

            status = ReadRolePermissions(
                callerContext,
                state.DefaultUserRolePermissions,
                out bool hasUserRoles,
                out ArrayOf<RolePermissionType> userRoles);
            if (StatusCode.IsBad(status))
            {
                return Failed(namespaceIndex, status, generation);
            }

            return new NamespaceDefaultPermissions(
                namespaceIndex,
                restrictions,
                roles,
                userRoles,
                generation,
                StatusCodes.Good,
                hasRestrictions,
                hasRoles,
                hasUserRoles);
        }

        /// <summary>
        /// Decodes a configured AccessRestrictionType from its UInt16 OptionSet encoding, or an
        /// enumeration/Int32 encoding of an in-range value.
        /// </summary>
        internal static StatusCode DecodeAccessRestrictions(Variant value, out AccessRestrictionType restrictions)
        {
            restrictions = AccessRestrictionType.None;
            int bits;
            if (value.TryGetValue(out ushort uint16))
            {
                bits = uint16;
            }
            else if (value.TryGetValue(out AccessRestrictionType enumeration))
            {
                bits = (int)enumeration;
            }
            else if (value.TryGetValue(out int int32))
            {
                bits = int32;
            }
            else
            {
                return StatusCodes.BadTypeMismatch;
            }

            if (bits < 0 || (bits & ~kKnownAccessRestrictionBits) != 0)
            {
                return StatusCodes.BadOutOfRange;
            }

            restrictions = (AccessRestrictionType)bits;
            return StatusCodes.Good;
        }

        /// <summary>
        /// Reads a role permission default property.
        /// </summary>
        private static StatusCode ReadRolePermissions(
            ServerSystemContext callerContext,
            BaseVariableState? property,
            out bool present,
            out ArrayOf<RolePermissionType> rolePermissions)
        {
            present = false;
            rolePermissions = default;
            StatusCode status = ReadValue(callerContext, property, out Variant value);
            if (StatusCode.IsBad(status) || value.IsNull)
            {
                return status;
            }

            if (!value.TryGetStructure(out rolePermissions))
            {
                rolePermissions = default;
                return StatusCodes.BadTypeMismatch;
            }

            present = true;
            return StatusCodes.Good;
        }

        /// <summary>
        /// Resolves the metadata node of <paramref name="namespaceIndex"/> without awaiting and
        /// reports whether its defaults are static (see <see cref="AreDefaultsStatic"/>). Only a
        /// change of a default value moves <see cref="Generation"/>, so callers that remember a
        /// verdict derived from dynamic defaults must re-read them on every use.
        /// </summary>
        /// <param name="server">The server.</param>
        /// <param name="namespaceIndex">The namespace index.</param>
        /// <param name="state">The metadata node, or <c>null</c> when the namespace has none.</param>
        /// <returns>
        /// <c>true</c> when the node (or its absence) is known without awaiting and its defaults
        /// are static.
        /// </returns>
        internal static bool TryGetStaticDefaults(
            IServerInternal server,
            ushort namespaceIndex,
            out NamespaceMetadataNode? state)
        {
            state = null;
            INamespaceMetadataService? configuration = server.NamespaceMetadata;
            if (configuration == null)
            {
                return true;
            }
            try
            {
                return configuration is INamespaceMetadataSnapshot snapshot &&
                    snapshot.TryGetNamespaceMetadataState(namespaceIndex, out state) &&
                    AreDefaultsStatic(state);
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Returns <c>true</c> when every default property of the metadata node is a stored value
        /// that is readable without a callback: no value read callback and no user access level
        /// callback, and current read access in both access levels. Anything else can change the
        /// outcome of a read (a callback's answer, a revoked read access) without changing a
        /// default value, which is all <see cref="Generation"/> observes.
        /// </summary>
        /// <param name="state">The metadata node, or <c>null</c>.</param>
        internal static bool AreDefaultsStatic(NamespaceMetadataNode? state)
        {
            return state == null ||
                (!state.IsIncomplete &&
                    IsStatic(state.DefaultAccessRestrictions) &&
                    IsStatic(state.DefaultRolePermissions) &&
                    IsStatic(state.DefaultUserRolePermissions));
        }

        internal static bool IsStatic(BaseVariableState? property)
        {
            return property == null ||
                (IsWithoutReadCallbacks(property) &&
                    property.OnReadUserAccessLevel == null &&
                    (property.AccessLevel & AccessLevels.CurrentRead) != 0 &&
                    (property.UserAccessLevel & AccessLevels.CurrentRead) != 0);
        }

        /// <summary>
        /// Returns <c>true</c> when the value of the property is its stored value, read without a
        /// value read callback.
        /// </summary>
        private static bool IsWithoutReadCallbacks(BaseVariableState property)
        {
            return !property.ValueSource.HasReader && property.Middleware.Count == 0;
        }

        /// <summary>
        /// Reads a property value with the caller's context; a missing property is a null value.
        /// </summary>
        private static StatusCode ReadValue(
            ServerSystemContext callerContext,
            BaseVariableState? property,
            out Variant value)
        {
            value = default;
            if (property == null)
            {
                return StatusCodes.Good;
            }

            try
            {
                DateTimeUtc sourceTimestamp = DateTimeUtc.MinValue;
                ServiceResult result = property.ReadAttribute(
                    callerContext,
                    Attributes.Value,
                    ref value,
                    ref sourceTimestamp);
                if (ServiceResult.IsBad(result))
                {
                    value = default;
                    // A property declared without a value (e.g. by a NodeSet that only
                    // declares the optional default) was never initialized: not configured.
                    // A configured value, or any callback outcome, still fails closed.
                    if (result.StatusCode == StatusCodes.BadWaitingForInitialData &&
                        property.Value.IsNull &&
                        IsWithoutReadCallbacks(property))
                    {
                        return StatusCodes.Good;
                    }

                    return result.StatusCode;
                }

                return StatusCodes.Good;
            }
            catch (Exception)
            {
                value = default;
                return StatusCodes.BadInternalError;
            }
        }

        /// <summary>
        /// Creates a failed result that carries no usable defaults.
        /// </summary>
        private static NamespaceDefaultPermissions Failed(ushort namespaceIndex, StatusCode status, long generation)
        {
            return new NamespaceDefaultPermissions(
                namespaceIndex,
                AccessRestrictionType.None,
                default,
                default,
                generation,
                status,
                false,
                false,
                false);
        }

        private static long s_generation;

        /// <summary>
        /// The namespaces whose empty defaults are kept in a shared box; requests over higher
        /// indexes allocate a box each.
        /// </summary>
        internal const int kMaxUnconfiguredBoxes = 4096;

        /// <summary>
        /// The shared boxes of the empty defaults of namespaces without a metadata node, by
        /// namespace index.
        /// </summary>
        private static StrongBox<NamespaceDefaultPermissions>?[] s_unconfigured =
            new StrongBox<NamespaceDefaultPermissions>?[16];
    }
}
