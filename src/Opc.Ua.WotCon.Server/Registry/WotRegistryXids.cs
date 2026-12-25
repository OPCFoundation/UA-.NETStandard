// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.WotCon.Server.Registry
{
    /// <summary>
    /// Names the declared model collections used by admitted WoT identities.
    /// </summary>
    internal static class WotRegistryXids
    {
        /// <summary>
        /// Gets the declared Group collection key for the document kind.
        /// </summary>
        internal static string GroupCollection(WoTDocumentKindEnum kind)
        {
            return WotDocumentKinds.RequireDocument(kind, nameof(kind)) == WoTDocumentKindEnum.ThingModel
                ? "thingmodelgroups" : "thingdescriptiongroups";
        }

        /// <summary>
        /// Gets the declared Resource collection key for the document kind.
        /// </summary>
        internal static string ResourceCollection(WoTDocumentKindEnum kind)
        {
            return WotDocumentKinds.RequireDocument(kind, nameof(kind)) == WoTDocumentKindEnum.ThingModel
                ? "thingmodels" : "thingdescriptions";
        }

        /// <summary>
        /// Gets the Group Xid using the declared collection name.
        /// </summary>
        internal static string Group(string groupId, WoTDocumentKindEnum kind)
        {
            return $"/{GroupCollection(kind)}/{groupId}";
        }

        /// <summary>
        /// Gets the logical Resource Xid using the declared collection names.
        /// </summary>
        internal static string Resource(string groupId, string resourceId, WoTDocumentKindEnum kind)
        {
            return $"{Group(groupId, kind)}/{ResourceCollection(kind)}/{resourceId}";
        }
    }
}
