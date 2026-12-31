// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.XRegistry.Server
{
    /// <summary>
    /// Supplies the effective Model for the staged single-collection registration path. The domain
    /// must load these concrete ObjectTypes in the Registration manager's address-space definition.
    /// Collection names are supplied separately by the configured Groups and Resources attributes.
    /// </summary>
    /// <param name="RegistryType">Concrete Registry ObjectType.</param>
    /// <param name="GroupType">Concrete Group ObjectType.</param>
    /// <param name="ResourceType">Concrete Resource ObjectType for both logical and exact nodes.</param>
    /// <param name="VersionsType">Concrete Versions folder ObjectType.</param>
    public sealed record XRegistryRegistrationModel(
        ExpandedNodeId RegistryType,
        ExpandedNodeId GroupType,
        ExpandedNodeId ResourceType,
        ExpandedNodeId VersionsType);
}
