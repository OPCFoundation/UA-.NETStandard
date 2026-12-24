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
        /// Gets whether new allocations use the qualified staged model.
        /// </summary>
#if XREGISTRY_CLOUD436_REGISTRATION
        internal const bool QualifyNewAllocations = true;
#else
        internal const bool QualifyNewAllocations = false;
#endif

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
        /// Gets the Group Xid in its admitted identity format.
        /// </summary>
        internal static string Group(string groupId, WoTDocumentKindEnum kind, bool qualified)
        {
            return qualified ? $"/{GroupCollection(kind)}/{groupId}" : $"/groups/{groupId}";
        }

        /// <summary>
        /// Gets the logical Resource Xid in its admitted identity format.
        /// </summary>
        internal static string Resource(string groupId, string resourceId, WoTDocumentKindEnum kind, bool qualified)
        {
            return qualified
                ? $"{Group(groupId, kind, qualified)}/{ResourceCollection(kind)}/{resourceId}"
                : $"/groups/{groupId}/resources/{resourceId}";
        }

        /// <summary>
        /// Refuses to project legacy identities as native collection members without a migration.
        /// </summary>
        internal static void EnsureProjectionCompatible(WotRegistrySnapshot snapshot)
        {
#if XREGISTRY_CLOUD436_REGISTRATION
            foreach (WotResourceGroup group in snapshot.Groups.Values)
            {
                if (!group.UsesCollectionQualifiedXid)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadConfigurationError,
                        "WoT Group '{0}' has a legacy Xid and requires an explicit identity migration.", group.Xid);
                }
            }
#endif
        }
    }
}
