// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The <c>NamespaceMetadataType</c> Objects under <c>Server/Namespaces</c> (OPC 10000-5 §6.3.13)
    /// and the default role permissions they carry. It is a component of the server node manager,
    /// which owns <c>Server/Namespaces</c>.
    /// </summary>
    public interface INamespaceMetadataService
    {
        /// <summary>
        /// Raised when the <c>DefaultRolePermissions</c> or <c>DefaultUserRolePermissions</c>
        /// property of any <see cref="NamespaceMetadataState"/> node changes.
        /// Subscribers should invalidate any cached role-permission validation results.
        /// </summary>
        event EventHandler DefaultPermissionsChanged;

        /// <summary>
        /// Gets or creates the <see cref="NamespaceMetadataState"/> node for the specified NamespaceUri.
        /// </summary>
        /// <remarks>
        /// An existing <c>NamespaceMetadataType</c> Object of the namespace is never duplicated. When
        /// that Object is not a <see cref="NamespaceMetadataState"/>, e.g. one created by an untyped
        /// NodeSet import, it is kept and <c>null</c> is returned. While the <c>NamespaceUri</c> of such
        /// an Object cannot be resolved yet, the Object may describe the namespace, so nothing is
        /// created and <c>null</c> is returned as well.
        /// </remarks>
        /// <returns>
        /// The metadata node, or <c>null</c> when the namespace is (or may be) described by an Object
        /// that is not a <see cref="NamespaceMetadataState"/> or when the node cannot be created.
        /// </returns>
        ValueTask<NamespaceMetadataState?> CreateNamespaceMetadataStateAsync(
            string namespaceUri,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Gets the <see cref="NamespaceMetadataState"/> node of the specified NamespaceUri.
        /// </summary>
        ValueTask<NamespaceMetadataState?> GetNamespaceMetadataStateAsync(
            string namespaceUri,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Gets the <see cref="NamespaceMetadataState"/> node of the specified namespace index.
        /// </summary>
        ValueTask<NamespaceMetadataState?> GetNamespaceMetadataStateAsync(
            ushort namespaceIndex,
            CancellationToken cancellationToken = default);
    }
}
