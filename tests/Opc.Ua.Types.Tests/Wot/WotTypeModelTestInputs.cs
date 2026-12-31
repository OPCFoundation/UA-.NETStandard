// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using Opc.Ua.Export;

namespace Opc.Ua.Types.Tests.Wot
{
    /// <summary>
    /// Supplies a type NodeSet whose dependency is listed before its owning model.
    /// </summary>
    internal static class WotTypeModelTestInputs
    {
        /// <summary>
        /// Creates a type declaration with an unrelated model and an explicit owning model.
        /// </summary>
        internal static UANodeSet CreateNodeSet(string nodeId)
        {
            return new UANodeSet
            {
                NamespaceUris = [Other, Pump],
                Models =
                [
                    new ModelTableEntry
                    {
                        ModelUri = Other,
                        Version = "unrelated",
                        RequiredModel = [new ModelTableEntry { ModelUri = Pump, Version = "dependency" }]
                    },
                    new ModelTableEntry { ModelUri = Pump, Version = "release A", ModelVersion = "1.2.3" }
                ],
                Items = [new UAObjectType { NodeId = nodeId, BrowseName = "1:Device" }]
            };
        }

        /// <summary>
        /// The unrelated model namespace.
        /// </summary>
        internal const string Other = "urn:example:other";

        /// <summary>
        /// The direct owner namespace.
        /// </summary>
        internal const string Pump = "urn:example:pump";
    }
}
