// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json.Nodes;

namespace Opc.Ua.Types.Tests.Wot
{
    /// <summary>
    /// Recovered exact local inputs for captured projection probes.
    /// </summary>
    internal static class WotPureTestInputs
    {
        /// <summary>
        /// Creates the captured Thing with equal selected and original scalar values.
        /// </summary>
        internal static JsonObject CreateCapturedThing()
        {
            return new JsonObject
            {
                ["@context"] = Context(),
                ["@type"] = "Thing",
                ["id"] = SourceThingId,
                ["title"] = "Source",
                ["base"] = "https://device.invalid/runtime/",
                ["version"] = new JsonObject { ["instance"] = "7" },
                ["security"] = "anonymous",
                ["securityDefinitions"] = Security(),
                ["properties"] = new JsonObject
                {
                    [SelectedName] = new JsonObject { ["type"] = "string", ["const"] = "Pump" },
                    [OriginalName] = new JsonObject { ["type"] = "string", ["const"] = "Pump" }
                }
            };
        }

        /// <summary>
        /// Creates the host's single-source, direct-property projection plan.
        /// </summary>
        internal static JsonObject CreateCapturedProjection()
        {
            return new JsonObject
            {
                ["@context"] = Context(),
                ["@type"] = new JsonArray("Thing", "wot:projection"),
                ["id"] = "https://plan.invalid/view.td.json",
                ["title"] = "Host",
                ["base"] = "https://host.invalid/views/",
                ["security"] = "anonymous",
                ["securityDefinitions"] = Security(),
                ["wot:scenario"] = "urn:scenario:captured",
                ["wot:projects"] = new JsonArray(new JsonObject
                {
                    ["wot:sourceName"] = "captured",
                    ["href"] = SourceLocation,
                    ["type"] = "application/td+json",
                    ["wot:compatibilityLine"] = Line,
                    ["wot:minVersion"] = "6"
                }),
                ["properties"] = new JsonObject
                {
                    ["snapshot"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["readOnly"] = true,
                        ["required"] = new JsonArray("state"),
                        ["wot:sourceName"] = "captured",
                        ["properties"] = new JsonObject
                        {
                            ["state"] = new JsonObject
                            {
                                ["type"] = "string",
                                ["wot:sourceProperty"] = "/properties/selected~1state"
                            }
                        },
                        ["forms"] = new JsonArray(new JsonObject
                        {
                            ["href"] = "snapshot",
                            ["op"] = "readproperty",
                            ["contentType"] = "application/json"
                        })
                    }
                }
            };
        }

        /// <summary>
        /// Creates the selected leaf with verifiable provenance to its original property.
        /// </summary>
        internal static JsonObject CreateNestedCapturedLeaf(JsonObject source)
        {
            var leaf = (JsonObject)source.DeepClone();
            leaf["id"] = "urn:fixture:nested-leaf";
            leaf["properties"]![SelectedName]!["wot:resolvedFrom"] = "#/properties/original~1state~0%25";
            return leaf;
        }

        /// <summary>
        /// Creates the intermediate plan with a relative enumeration of the pinned leaf property.
        /// </summary>
        internal static JsonObject CreateNestedCapturedPlan(JsonObject source, string digest)
        {
            var nested = (JsonObject)source.DeepClone();
            nested["@type"] = new JsonArray("Thing", "wot:projection");
            nested["wot:scenario"] = "urn:scenario:nested-selection";
            nested["wot:projects"] = new JsonArray(ManifestEntry("leaf", "../leaf/state.td.json", digest));
            nested["properties"] = new JsonObject
            {
                [SelectedName] = new JsonObject
                {
                    ["wot:ref"] = "../leaf/./state.td.json#/properties/selected~1state"
                }
            };
            return nested;
        }

        /// <summary>
        /// Creates a manifest entry on the shared Incremental compatibility line.
        /// </summary>
        internal static JsonObject ManifestEntry(string alias, string location, string? digest)
        {
            var entry = new JsonObject
            {
                ["wot:sourceName"] = alias,
                ["href"] = location,
                ["type"] = "application/td+json",
                ["wot:compatibilityLine"] = Line,
                ["wot:minVersion"] = "6"
            };
            if (digest is not null)
            {
                entry["wot:sourceDigest"] = digest;
            }
            return entry;
        }

        /// <summary>
        /// Serializes the captured Thing with a byte-order mark and trailing whitespace.
        /// </summary>
        internal static byte[] CapturedThingBytes(JsonObject thing)
        {
            return Encoding.UTF8.GetBytes("\uFEFF\n" + thing.ToJsonString() + "\t\r\n");
        }

        private static JsonArray Context()
        {
            return new JsonArray("https://www.w3.org/2022/wot/td/v1.1",
                new JsonObject { ["wot"] = "http://opcfoundation.org/UA/WoT#" });
        }

        private static JsonObject Security()
        {
            return new JsonObject { ["anonymous"] = new JsonObject { ["scheme"] = "nosec" } };
        }

        /// <summary>
        /// The captured Thing's logical identifier.
        /// </summary>
        internal const string SourceThingId = "urn:fixture:captured-source";

        /// <summary>
        /// The captured Thing's document location.
        /// </summary>
        internal const string SourceLocation = "https://capture.invalid/doc/source.td.json";

        /// <summary>
        /// The selected nested leaf's original document location.
        /// </summary>
        internal const string NestedLeafLocation = "https://capture.invalid/leaf/state.td.json";

        /// <summary>
        /// The expected Incremental compatibility line.
        /// </summary>
        internal const string Line = "urn:fixture:compatibility-line";

        /// <summary>
        /// The property name named by the member's binding.
        /// </summary>
        internal const string SelectedName = "selected/state";

        /// <summary>
        /// The original property whose pointer must survive composition.
        /// </summary>
        internal const string OriginalName = "original/state~%";
    }
}
