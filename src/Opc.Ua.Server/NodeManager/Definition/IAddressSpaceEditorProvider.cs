// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Server
{
    /// <summary>
    /// Capability interface implemented by node managers whose address space can
    /// be edited at runtime through an <see cref="IAddressSpaceEditor"/>.
    /// </summary>
    /// <remarks>
    /// Implemented by <see cref="AsyncCustomNodeManager"/>. Resolve it with
    /// <c>server.FindNodeManagers&lt;IAddressSpaceEditorProvider&gt;()</c> and pick
    /// the manager whose <see cref="IAddressSpaceEditor.Find"/> returns the node to
    /// edit, for example to replace a well-known instance with a generated subtype.
    /// </remarks>
    public interface IAddressSpaceEditorProvider
    {
        /// <summary>
        /// The single edit path into this manager's address space.
        /// </summary>
        IAddressSpaceEditor AddressSpace { get; }
    }
}
