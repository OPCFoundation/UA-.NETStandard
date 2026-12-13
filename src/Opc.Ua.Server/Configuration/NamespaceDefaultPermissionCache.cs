// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Provides the server-wide cache of decoded namespace defaults.
    /// </summary>
    internal interface INamespaceDefaultPermissionCacheProvider
    {
        /// <summary>
        /// The cache of the server the provider belongs to.
        /// </summary>
        NamespaceDefaultPermissionCache DefaultPermissionCache { get; }
    }

    /// <summary>
    /// The <see cref="BaseVariableState.ValueVersion"/> of the three default properties, taken
    /// before a decode. Any later assignment of a value or status moves it, including one equal
    /// to the current value and one not reported yet, so an entry whose versions still match was
    /// decoded from the values the properties hold now.
    /// </summary>
    internal readonly struct DefaultPropertyVersions
    {
        private DefaultPropertyVersions(long accessRestrictions, long rolePermissions, long userRolePermissions)
        {
            m_accessRestrictions = accessRestrictions;
            m_rolePermissions = rolePermissions;
            m_userRolePermissions = userRolePermissions;
        }

        /// <summary>
        /// Takes the versions of the given properties.
        /// </summary>
        public static DefaultPropertyVersions Capture(
            BaseVariableState? accessRestrictions,
            BaseVariableState? rolePermissions,
            BaseVariableState? userRolePermissions)
        {
            return new DefaultPropertyVersions(
                accessRestrictions?.ValueVersion ?? 0,
                rolePermissions?.ValueVersion ?? 0,
                userRolePermissions?.ValueVersion ?? 0);
        }

        /// <summary>
        /// Returns <c>true</c> when no value of the given properties was assigned since the capture.
        /// </summary>
        public bool Matches(
            BaseVariableState? accessRestrictions,
            BaseVariableState? rolePermissions,
            BaseVariableState? userRolePermissions)
        {
            return (accessRestrictions?.ValueVersion ?? 0) == m_accessRestrictions &&
                (rolePermissions?.ValueVersion ?? 0) == m_rolePermissions &&
                (userRolePermissions?.ValueVersion ?? 0) == m_userRolePermissions;
        }

        private readonly long m_accessRestrictions;
        private readonly long m_rolePermissions;
        private readonly long m_userRolePermissions;
    }

    /// <summary>
    /// Server-wide cache of the decoded namespace defaults of every namespace whose defaults are
    /// static: stored values readable without a callback, so the decoded value does not depend on
    /// the caller. Long-lived operation contexts (monitored items, subscribers) read through it
    /// without taking the lock of the metadata properties, and service requests no longer decode
    /// a namespace's defaults once per request.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An entry is the result of one decode, stamped with the
    /// <see cref="NamespaceDefaultPermissionReader.Generation"/> it was read in. It is used only
    /// while all of the following hold, each checked on every hit without a lock:
    /// </para>
    /// <list type="bullet">
    /// <item>The generation is unchanged. The <see cref="NamespaceMetadataRegistry"/> moves it
    /// whenever a default value is reported changed (<c>ClearChangeMasks</c>), a default
    /// property is added, replaced or removed, and a metadata node is linked, relinked or
    /// removed, which includes a node manager's namespace going away through the lifecycle.</item>
    /// <item>No default property has a pending, not yet reported value change. A value assigned
    /// in process without <c>ClearChangeMasks</c> therefore applies to the very next check, as it
    /// did before the cache, and such a namespace is read live until the change is reported.</item>
    /// <item>The metadata node still exposes the same default properties, and each of them is
    /// still static (no read callback, read access in both access levels).</item>
    /// <item>The role entries stored in the role permission properties are the same objects
    /// with the same role and permissions as when they were decoded. A stored entry changed in
    /// place raises no notification; such a namespace is read live from then on.</item>
    /// </list>
    /// <para>
    /// An entry is only added while the registry is subscribed to each property it was decoded
    /// from, so that a reported change of any of them moves the generation. A property replaced
    /// in a typed state is read live until the change of the node's children is reported.
    /// </para>
    /// <para>
    /// Entries are indexed by namespace index in an array that only grows, so a hit is one array
    /// load and a few field reads.
    /// </para>
    /// </remarks>
    internal sealed class NamespaceDefaultPermissionCache
    {
        /// <summary>
        /// Creates a cache.
        /// </summary>
        /// <param name="isTracked">Returns whether the owner is subscribed to the value changes
        /// of the given default properties of a metadata node; <c>null</c> treats every property
        /// as tracked.</param>
        public NamespaceDefaultPermissionCache(
            Func<NamespaceMetadataNode, BaseVariableState?, BaseVariableState?, BaseVariableState?, bool>? isTracked = null)
        {
            m_isTracked = isTracked;
        }

        /// <summary>
        /// Returns the cached defaults of <paramref name="namespaceIndex"/> when they are current.
        /// </summary>
        public bool TryGet(ushort namespaceIndex, out NamespaceDefaultPermissions permissions)
        {
            return TryGet(namespaceIndex, out permissions, out _);
        }

        /// <summary>
        /// Returns the cached defaults of <paramref name="namespaceIndex"/> when they are current.
        /// Defaults without role entries hold nothing a caller can change, so they also come in
        /// <paramref name="shared"/>, a box shared by every request that must not be changed;
        /// otherwise <paramref name="shared"/> is <c>null</c> and the role entries are copied.
        /// </summary>
        public bool TryGet(
            ushort namespaceIndex,
            out NamespaceDefaultPermissions permissions,
            out StrongBox<NamespaceDefaultPermissions>? shared)
        {
            Entry?[] entries = Volatile.Read(ref m_entries);
            if (namespaceIndex < entries.Length)
            {
                Entry? entry = Volatile.Read(ref entries[namespaceIndex]);
                if (entry != null &&
                    entry.Value.Generation == NamespaceDefaultPermissionReader.Generation &&
                    entry.IsCurrent())
                {
                    shared = entry.Shared;
                    permissions = shared != null ? shared.Value : Copy(entry.Value);
                    return true;
                }
            }

            permissions = default;
            shared = null;
            return false;
        }

        /// <summary>
        /// Remembers <paramref name="permissions"/>, decoded from <paramref name="metadata"/>, when
        /// they are good, of the current generation, and the defaults are static.
        /// </summary>
        /// <param name="metadata">The metadata node the defaults were decoded from.</param>
        /// <param name="accessRestrictions">The DefaultAccessRestrictions property that was read.</param>
        /// <param name="rolePermissions">The DefaultRolePermissions property that was read.</param>
        /// <param name="userRolePermissions">The DefaultUserRolePermissions property that was read.</param>
        /// <param name="permissions">The decoded defaults.</param>
        /// <param name="staticBeforeDecode">Whether the three properties were static before the
        /// decode; a callback that removed itself while it ran produced a caller-specific result.</param>
        /// <param name="versionsBeforeDecode">The versions of the three properties taken before the
        /// decode.</param>
        public void TryAdd(
            NamespaceMetadataNode? metadata,
            BaseVariableState? accessRestrictions,
            BaseVariableState? rolePermissions,
            BaseVariableState? userRolePermissions,
            NamespaceDefaultPermissions permissions,
            bool staticBeforeDecode,
            DefaultPropertyVersions versionsBeforeDecode)
        {
            // a namespace without metadata is not cached: the registry answers that from its own
            // miss cache, which also observes unreported changes of Server/Namespaces.
            if (metadata == null ||
                !staticBeforeDecode ||
                metadata.IsIncomplete ||
                !StatusCode.IsGood(permissions.Status) ||
                permissions.Generation != NamespaceDefaultPermissionReader.Generation ||
                !NamespaceDefaultPermissionReader.IsStatic(accessRestrictions) ||
                !NamespaceDefaultPermissionReader.IsStatic(rolePermissions) ||
                !NamespaceDefaultPermissionReader.IsStatic(userRolePermissions) ||
                !IsStackType(accessRestrictions) ||
                !IsStackType(rolePermissions) ||
                !IsStackType(userRolePermissions) ||
                (m_isTracked != null &&
                    !m_isTracked(metadata, accessRestrictions, rolePermissions, userRolePermissions)))
            {
                return;
            }

            NamespaceDefaultPermissions snapshot = Copy(permissions);
            if (!StoredRoles.TryCapture(rolePermissions, snapshot.DefaultRolePermissions, out StoredRoles? roles) ||
                !StoredRoles.TryCapture(userRolePermissions, snapshot.DefaultUserRolePermissions, out StoredRoles? userRoles))
            {
                return;
            }

            var entry = new Entry(
                metadata, accessRestrictions, rolePermissions, userRolePermissions, versionsBeforeDecode, roles, userRoles,
                snapshot);
            if (!entry.IsCurrent())
            {
                return;
            }

            ushort namespaceIndex = permissions.NamespaceIndex;
            Entry?[] entries = Volatile.Read(ref m_entries);
            if (namespaceIndex >= entries.Length)
            {
                lock (m_lock)
                {
                    entries = m_entries;
                    if (namespaceIndex >= entries.Length)
                    {
                        int length = Math.Max(16, entries.Length);
                        while (length <= namespaceIndex)
                        {
                            length *= 2;
                        }

                        var grown = new Entry?[Math.Min(length, ushort.MaxValue + 1)];
                        for (int ii = 0; ii < entries.Length; ii++)
                        {
                            grown[ii] = Volatile.Read(ref entries[ii]);
                        }

                        Volatile.Write(ref m_entries, grown);
                        entries = grown;
                    }
                }
            }

            // a store into an array that a concurrent grow just replaced is lost; that only
            // costs a second decode.
            Volatile.Write(ref entries[namespaceIndex], entry);
        }

        /// <summary>
        /// Returns <c>true</c> for a property whose type is defined by the stack. Such a type reads
        /// its stored value unless a callback is set, which <see cref="NamespaceDefaultPermissionReader.IsStatic"/>
        /// rules out. A subclass from another assembly can override the read and return a
        /// caller-specific value without a callback, so its defaults are read live as before.
        /// </summary>
        private static bool IsStackType(BaseVariableState? property)
        {
            if (property == null)
            {
                return true;
            }

            Assembly assembly = property.GetType().Assembly;
            return assembly == s_typesAssembly || assembly == s_coreAssembly;
        }

        /// <summary>
        /// Drops every entry.
        /// </summary>
        public void Clear()
        {
            lock (m_lock)
            {
                Volatile.Write(ref m_entries, []);
            }
        }

        /// <summary>
        /// Copies the role permission entries, which are mutable: callers receive them through
        /// public <see cref="NodeMetadata"/>, and a caller that changes them must not change the
        /// defaults of later requests. A service request shares one copy across its nodes.
        /// </summary>
        private static NamespaceDefaultPermissions Copy(NamespaceDefaultPermissions permissions)
        {
            return new NamespaceDefaultPermissions(
                permissions.NamespaceIndex,
                permissions.DefaultAccessRestrictions,
                Copy(permissions.DefaultRolePermissions),
                Copy(permissions.DefaultUserRolePermissions),
                permissions.Generation,
                permissions.Status,
                permissions.HasDefaultAccessRestrictions,
                permissions.HasDefaultRolePermissions,
                permissions.HasDefaultUserRolePermissions);
        }

        private static ArrayOf<RolePermissionType> Copy(ArrayOf<RolePermissionType> roles)
        {
            if (roles.IsNull || roles.Count == 0)
            {
                return roles;
            }

            var copy = new RolePermissionType[roles.Count];
            for (int ii = 0; ii < copy.Length; ii++)
            {
                copy[ii] = (RolePermissionType)roles[ii]?.Clone()!;
            }

            return copy;
        }

        /// <summary>
        /// The role entries stored in a role permission property when it was decoded, with the
        /// role and permissions each had. Role entries are mutable, and a change made in place
        /// raises no notification, so every hit compares them with the decoded snapshot.
        /// </summary>
        private sealed class StoredRoles
        {
            private StoredRoles(ArrayOf<RolePermissionType> stored, RolePermissionType?[] elements)
            {
                m_stored = stored;
                m_elements = elements;
            }

            /// <summary>
            /// Captures the role entries stored in <paramref name="property"/>; fails when they
            /// differ from <paramref name="snapshot"/>, i.e. they changed since the decode.
            /// </summary>
            public static bool TryCapture(
                BaseVariableState? property,
                ArrayOf<RolePermissionType> snapshot,
                out StoredRoles? roles)
            {
                roles = null;
                if (property == null)
                {
                    return true;
                }

                Variant value = property.Value;
                if (value.IsNull)
                {
                    return snapshot.IsNull;
                }

                if (!value.TryGetStructure(out ArrayOf<RolePermissionType> stored) ||
                    stored.Count != snapshot.Count)
                {
                    return false;
                }

                var elements = new RolePermissionType?[stored.Count];
                for (int ii = 0; ii < elements.Length; ii++)
                {
                    elements[ii] = stored[ii];
                    if (!AreEqual(elements[ii], snapshot[ii]))
                    {
                        return false;
                    }
                }

                roles = new StoredRoles(stored, elements);
                return true;
            }

            /// <summary>
            /// Lock-free check that the stored entries are the captured objects and still match
            /// <paramref name="snapshot"/>.
            /// </summary>
            public bool IsUnchanged(ArrayOf<RolePermissionType> snapshot)
            {
                for (int ii = 0; ii < m_elements.Length; ii++)
                {
                    RolePermissionType? element = m_elements[ii];
                    if (!ReferenceEquals(m_stored[ii], element) || !AreEqual(element, snapshot[ii]))
                    {
                        return false;
                    }
                }

                return true;
            }

            private static bool AreEqual(RolePermissionType? stored, RolePermissionType? snapshot)
            {
                if (stored == null || snapshot == null)
                {
                    return ReferenceEquals(stored, snapshot);
                }

                return stored.Permissions == snapshot.Permissions && stored.RoleId == snapshot.RoleId;
            }

            private readonly ArrayOf<RolePermissionType> m_stored;
            private readonly RolePermissionType?[] m_elements;
        }

        /// <summary>
        /// A decoded result and the properties it was decoded from.
        /// </summary>
        private sealed class Entry
        {
            public Entry(
                NamespaceMetadataNode metadata,
                BaseVariableState? accessRestrictions,
                BaseVariableState? rolePermissions,
                BaseVariableState? userRolePermissions,
                DefaultPropertyVersions versions,
                StoredRoles? roles,
                StoredRoles? userRoles,
                NamespaceDefaultPermissions value)
            {
                m_metadata = metadata;
                m_accessRestrictions = accessRestrictions;
                m_rolePermissions = rolePermissions;
                m_userRolePermissions = userRolePermissions;
                m_versions = versions;
                m_roles = roles;
                m_userRoles = userRoles;
                Value = value;
                if (value.DefaultRolePermissions.Count == 0 && value.DefaultUserRolePermissions.Count == 0)
                {
                    Shared = new StrongBox<NamespaceDefaultPermissions>(value);
                }
            }

            public NamespaceDefaultPermissions Value { get; }

            /// <summary>
            /// The value in a box shared by every request, when it has no role entries that a
            /// caller could change; otherwise <c>null</c>.
            /// </summary>
            public StrongBox<NamespaceDefaultPermissions>? Shared { get; }

            /// <summary>
            /// Lock-free check that the properties the value was decoded from are still the
            /// default properties, are static, have no unreported value change, were assigned
            /// no value since the decode, and hold the same role entries as when they were decoded.
            /// </summary>
            public bool IsCurrent()
            {
                return ReferenceEquals(m_metadata.DefaultAccessRestrictions, m_accessRestrictions) &&
                    ReferenceEquals(m_metadata.DefaultRolePermissions, m_rolePermissions) &&
                    ReferenceEquals(m_metadata.DefaultUserRolePermissions, m_userRolePermissions) &&
                    m_versions.Matches(m_accessRestrictions, m_rolePermissions, m_userRolePermissions) &&
                    IsUnchanged(m_accessRestrictions) &&
                    IsUnchanged(m_rolePermissions) &&
                    IsUnchanged(m_userRolePermissions) &&
                    (m_roles == null || m_roles.IsUnchanged(Value.DefaultRolePermissions)) &&
                    (m_userRoles == null || m_userRoles.IsUnchanged(Value.DefaultUserRolePermissions));
            }

            private static bool IsUnchanged(BaseVariableState? property)
            {
                return property == null ||
                    ((property.ChangeMasks & NodeStateChangeMasks.Value) == 0 &&
                        NamespaceDefaultPermissionReader.IsStatic(property));
            }

            private readonly NamespaceMetadataNode m_metadata;
            private readonly BaseVariableState? m_accessRestrictions;
            private readonly BaseVariableState? m_rolePermissions;
            private readonly BaseVariableState? m_userRolePermissions;
            private readonly DefaultPropertyVersions m_versions;
            private readonly StoredRoles? m_roles;
            private readonly StoredRoles? m_userRoles;
        }

        private readonly Func<NamespaceMetadataNode, BaseVariableState?, BaseVariableState?, BaseVariableState?, bool>? m_isTracked;
        private static readonly Assembly s_typesAssembly = typeof(BaseVariableState).Assembly;
        private static readonly Assembly s_coreAssembly = typeof(NamespaceMetadataState).Assembly;
        private readonly Lock m_lock = new();
        private Entry?[] m_entries = [];
    }
}
