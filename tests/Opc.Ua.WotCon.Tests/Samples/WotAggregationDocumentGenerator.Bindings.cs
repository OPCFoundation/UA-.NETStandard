// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Export;
using Opc.Ua.Wot;

namespace Opc.Ua.WotCon.Tests.Samples
{
    internal static partial class WotAggregationDocumentGenerator
    {
        public static ArrayOf<PropertyBinding> PropertyBindings => s_propertyBindings;

        /// <summary>
        /// Enriches only source-declared affordances, found by portable local
        /// identity. A missing declaration is an error, never an implicit node.
        /// </summary>
        /// <exception cref="InvalidOperationException"></exception>
        /// <param name="documents">The sample documents to bind.</param>
        /// <param name="cancellationToken">The cancellation token passed to the asynchronous operation.</param>
        public static async Task<ArrayOf<SampleDocument>> BindPumpDocumentsAsync(
            ArrayOf<SampleDocument> documents,
            CancellationToken cancellationToken = default)
        {
            Dictionary<string, JsonObject> roots = ParseRoots(documents);
            Dictionary<string, BindingNode> bindingNodes =
                roots.Values.Any(root => root.ContainsKey("uav:nodes") || root.ContainsKey("uav:nodeSet"))
                    ? await ReadBindingNodesAsync(documents, cancellationToken).ConfigureAwait(false)
                    : new Dictionary<string, BindingNode>(StringComparer.Ordinal);
            foreach (string pumpName in s_pumpNames)
            {
                for (int bindingIndex = 0; bindingIndex < PropertyBindings.Count; bindingIndex++)
                {
                    PropertyBinding binding = PropertyBindings[bindingIndex];
                    AffordanceLocation location = FindAffordance(
                        roots, "properties", LocalNodeId(pumpName, binding.LocalPath));
                    RequireBindingOwner(location, bindingNodes, WotAffordanceKind.Property);
                    JsonObject property = location.Affordance;
                    property["uav:mapToNodeId"] = LocalNodeId(pumpName, binding.LocalPath);
                    var form = new JsonObject
                    {
                        ["href"] = SourceEndpoint(binding.Source),
                        ["op"] = binding.IsIdentity
                            ? new JsonArray("readproperty")
                            : new JsonArray("readproperty", "observeproperty"),
                        ["uav:id"] = $"nsu={SourceNamespace(binding.Source)};s={pumpName}.{binding.SourcePath}"
                    };
                    if (binding.IdentityReadSerialization is { } serialization)
                    {
                        form["contentType"] = serialization switch
                        {
                            SourceReadSerialization.ServerDefault => "application/octet-stream",
                            SourceReadSerialization.ExplicitUaBinary => Profiles.OpcUaBinaryContentType,
                            _ => throw new InvalidOperationException(
                                $"Unknown source Read serialization '{serialization}' for '{binding.Name}'.")
                        };
                    }
                    property["forms"] = new JsonArray(form);
                    AddSourceSecurity(location.Root);
                }

                foreach (string source in s_sourceNames)
                {
                    foreach (string operation in s_controlOperations)
                    {
                        AffordanceLocation location = FindAffordance(
                            roots, "actions", LocalNodeId(pumpName, source + operation));
                        RequireBindingOwner(location, bindingNodes, WotAffordanceKind.Action);
                        location.Affordance["forms"] = new JsonArray
                        {
                            CreateOwnedActionForm(source, pumpName, operation)
                        };
                        AddSourceSecurity(location.Root);
                    }
                }

                foreach ((string alarm, string source) in s_alarmSources)
                {
                    AffordanceLocation location = FindAffordance(
                        roots, "events", LocalNodeId(pumpName, alarm + "Alarm"));
                    RequireBindingOwner(location, bindingNodes, WotAffordanceKind.Event);
                    await BindAlarmEventAsync(
                        documents, location, pumpName, alarm, source, cancellationToken).ConfigureAwait(false);
                    AddSourceSecurity(location.Root);
                    foreach (string operation in s_conditionOperations)
                    {
                        AffordanceLocation action = FindAffordance(
                            roots, "actions", LocalNodeId(pumpName, alarm + operation));
                        RequireBindingOwner(action, bindingNodes, WotAffordanceKind.Action);
                        if (!string.Equals(action.ResourceId, location.ResourceId, StringComparison.Ordinal))
                        {
                            throw new InvalidOperationException(
                                $"'{action.ResourceId}' does not contain its '{location.Name}' Condition event.");
                        }
                        JsonObject input = action.Affordance["input"]?.AsObject()
                            ?? throw new InvalidOperationException("The source Condition method has no arguments.");
                        input["uav:fieldOrder"] = new JsonArray("EventId", "Comment");
                        input["required"] = new JsonArray("EventId");
                        action.Affordance["uav:conditionAction"] = operation;
                        action.Affordance["uav:actsOn"] = location.Name;
                        action.Affordance["forms"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["href"] = SourceEndpoint(source),
                                ["op"] = new JsonArray("invokeaction"),
                                ["uav:callObjectId"] =
                                    $"nsu={SourceNamespace(source)};s={pumpName}.{AlarmConditionPath(alarm)}",
                                ["uav:id"] = operation == "Acknowledge" ? "i=9111" : "i=9113"
                            }
                        };
                    }
                }
            }

            var bound = documents.ToArrayOf(document => document with
            {
                Json = FormatJson(roots[document.ResourceId])
            });
            if (roots.Values.Any(root => root.ContainsKey("uav:nodes") || root.ContainsKey("uav:nodeSet")))
            {
                await ReadPumpDocumentSetAsync(bound, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            return bound;
        }

        public static string AffordanceReference(
            ArrayOf<SampleDocument> documents,
            string mapName,
            string localNodeId)
        {
            AffordanceLocation location = FindAffordance(ParseRoots(documents), mapName, localNodeId);
            return location.ResourceId + "#" + location.Pointer;
        }

        private static async Task BindAlarmEventAsync(
            ArrayOf<SampleDocument> documents,
            AffordanceLocation location,
            string pumpName,
            string alarm,
            string source,
            CancellationToken cancellationToken)
        {
            SampleDocument original = documents.ToList().Single(
                document => document.ResourceId == location.ResourceId);
            using var generated = WotDocument.Parse(original.Json.ToArray(), CreateLargeDocumentOptions());
            var resolver = new WotEventSelectionResolver(
                new SampleThingResolver(documents), CreateLargeDocumentOptions());
            WotEventSelectionCatalog catalog = RequireValue(
                await resolver.ResolveAsync(generated, cancellationToken: cancellationToken).ConfigureAwait(false),
                location.ResourceId);
            if (!catalog.TryGetSelection(location.Name, out ArrayOf<WotResolvedEventSelectClause> clauses))
            {
                throw new InvalidOperationException($"'{location.Name}' has no generated event selection.");
            }

            var paths = new HashSet<string>(
                clauses.ToList().Select(clause => clause.BrowsePath), StringComparer.Ordinal);
            foreach (string required in s_requiredAlarmPaths)
            {
                if (!paths.Contains(required))
                {
                    throw new InvalidOperationException(
                        $"'{location.Name}' omits required Condition field '{required}'.");
                }
            }

            JsonNode data = location.Affordance["data"]?.DeepClone()
                ?? (catalog.TryGetLinkedData(location.Name, out ReadOnlyMemory<byte> linkedData)
                    ? JsonNode.Parse(linkedData.Span)!
                    : throw new InvalidOperationException($"'{location.Name}' has no generated event schema."));
            RequireSelectedAlarmStates(data.AsObject());
            string definitionName = alarm + "ConditionType";
            if (location.Root["schemaDefinitions"] is not JsonObject definitions)
            {
                definitions = [];
                location.Root["schemaDefinitions"] = definitions;
            }
            // These local EventTypes declare no additional fields. Their
            // inherited schema also describes the upstream AlarmConditionType;
            // using that standard anchor avoids selecting against a local-only
            // EventType NodeId that the upstream AddressSpace does not contain.
            definitions[definitionName] = new JsonObject
            {
                ["@type"] = new JsonArray("tm:ThingModel", "uav:eventType"),
                ["uav:id"] = "i=2915",
                ["uav:browseName"] = "AlarmConditionType",
                ["data"] = data
            };
            var selection = new JsonArray();
            for (int clauseIndex = 0; clauseIndex < clauses.Count; clauseIndex++)
            {
                WotResolvedEventSelectClause clause = clauses[clauseIndex];
                selection.Add(new JsonObject
                {
                    ["tm:ref"] = location.ResourceId + "#/schemaDefinitions/" + definitionName,
                    ["uav:browsePath"] = string.Join("/", clause.PathElements.ToList()
                        .Select(element => "ua:" + element))
                });
            }
            location.Affordance["uav:eventSelectClauses"] = selection;
            location.Affordance["uav:conditionType"] = "ua:AlarmConditionType";
            location.Affordance["uav:conditionTypeId"] = "i=2915";
            location.Affordance["forms"] = new JsonArray
            {
                new JsonObject
                {
                    ["href"] = SourceEndpoint(source),
                    ["op"] = new JsonArray("subscribeevent", "unsubscribeevent"),
                    ["uav:id"] = $"nsu={SourceNamespace(source)};s={pumpName}"
                }
            };
        }

        private static void RequireSelectedAlarmStates(JsonObject data)
        {
            IEnumerable<string> required = data["required"] is JsonArray declared
                ? declared.Select(value => value!.GetValue<string>())
                : [];
            data["required"] = StringArray(required.Concat(s_requiredAlarmPaths
                .Where(path => !path.Contains('/', StringComparison.Ordinal))
                .Select(path => path.Length == 0 ? "ConditionId" : path))
                .Distinct(StringComparer.Ordinal));
            JsonObject properties = data["properties"]!.AsObject();
            foreach (string state in s_alarmStateNames)
            {
                JsonObject schema = properties[state]?.AsObject()
                    ?? throw new InvalidOperationException($"The generated alarm schema has no '{state}'.");
                schema["required"] = new JsonArray("Id", "Name");
            }
        }

        private static JsonObject CreateOwnedActionForm(string source, string pumpName, string operation)
        {
            return new JsonObject
            {
                ["href"] = SourceEndpoint(source),
                ["op"] = new JsonArray("invokeaction"),
                ["uav:callObjectId"] = $"nsu={SourceNamespace(source)};s={pumpName}",
                ["uav:id"] = $"nsu={SourceNamespace(source)};s={pumpName}.{operation}"
            };
        }

        private static void AddSourceSecurity(JsonObject root)
        {
            root["securityDefinitions"] ??= new JsonObject
            {
                ["nosec_sc"] = new JsonObject { ["scheme"] = "nosec" }
            };
            root["security"] ??= "nosec_sc";
        }

        private static Dictionary<string, JsonObject> ParseRoots(ArrayOf<SampleDocument> documents)
        {
            return documents.ToList().ToDictionary(
                document => document.ResourceId,
                document => JsonNode.Parse(document.Json.Span)!.AsObject(),
                StringComparer.Ordinal);
        }

        private static AffordanceLocation FindAffordance(
            Dictionary<string, JsonObject> roots,
            string mapName,
            string nodeId)
        {
            var matches = new List<AffordanceLocation>();
            foreach ((string resourceId, JsonObject root) in roots)
            {
                // A pump raises the events its own type declares, so the
                // type's Thing Model states the same EventType as the pump's
                // Thing Description. The binding belongs on the instance, and
                // a Thing Model never stands in for a declaration the instance
                // lacks.
                if (root[mapName] is JsonObject map && !IsThingModel(root))
                {
                    VisitMap(map, "/" + mapName, resourceId, root);
                }
            }
            if (matches.Count != 1)
            {
                throw new InvalidOperationException(
                    $"Expected exactly one '{mapName}' declaration for '{nodeId}'; found {matches.Count}.");
            }
            return matches[0];

            static bool IsThingModel(JsonObject root)
            {
                return root["@type"] switch
                {
                    JsonArray types => types.Any(type =>
                        type?.GetValue<string>() == "tm:ThingModel"),
                    JsonValue type => type.GetValue<string>() == "tm:ThingModel",
                    _ => false
                };
            }

            void VisitMap(JsonObject map, string pointer, string resourceId, JsonObject root)
            {
                foreach ((string name, JsonNode? value) in map)
                {
                    if (value is not JsonObject affordance)
                    {
                        continue;
                    }
                    string memberPointer = pointer +
                        "/" +
                        name.Replace("~", "~0", StringComparison.Ordinal)
                            .Replace("/", "~1", StringComparison.Ordinal);
                    if (string.Equals(
                        affordance["uav:id"]?.GetValue<string>(), nodeId, StringComparison.Ordinal))
                    {
                        matches.Add(new AffordanceLocation(resourceId, root, name, affordance, memberPointer));
                    }
                    if (mapName == "properties" && affordance["properties"] is JsonObject nested)
                    {
                        VisitMap(nested, memberPointer + "/properties", resourceId, root);
                    }
                }
            }
        }

        private static async Task<Dictionary<string, BindingNode>> ReadBindingNodesAsync(
            ArrayOf<SampleDocument> documents,
            CancellationToken cancellationToken)
        {
            var nodes = new Dictionary<string, BindingNode>(StringComparer.Ordinal);
            var thingResolver = new SampleThingResolver(documents);
            var parsedDocuments = new List<WotDocument>();
            var nativePartitions = new Dictionary<int, UANodeSet>();
            try
            {
                for (int documentIndex = 0; documentIndex < documents.Count; documentIndex++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var parsed = WotDocument.Parse(documents[documentIndex].Json.Memory,
                        CreateLargeDocumentOptions());
                    parsedDocuments.Add(parsed);
                    if (parsed.RootElement.TryGetProperty("uav:nodes", out _) ||
                        parsed.RootElement.TryGetProperty("uav:nodeSet", out _))
                    {
                        nativePartitions.Add(documentIndex, ReadOwnedPartition(
                            parsed, documents[documentIndex].ResourceId));
                    }
                }
                var nodeResolver = new WotDocumentNodeResolver(parsedDocuments);
                for (int documentIndex = 0; documentIndex < documents.Count; documentIndex++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    SampleDocument document = documents[documentIndex];
                    WotDocument parsed = parsedDocuments[documentIndex];
                    bool native = parsed.RootElement.TryGetProperty("uav:nodes", out _);
                    bool archived = parsed.RootElement.TryGetProperty("uav:nodeSet", out _);
                    // A fully readable type partition can still own an EventType used by a native instance.
                    if (parsed.Kind != WotDocumentKind.ThingModel && !native && !archived)
                    {
                        continue;
                    }
                    UANodeSet partition = nativePartitions.TryGetValue(documentIndex, out UANodeSet? nativePartition)
                        ? nativePartition
                        : RequireValue(await WotNodeSetConverter.ToNodeSetResultAsync(
                            parsed, CreateLargeDocumentOptions(), thingResolver, null, nodeResolver, cancellationToken)
                            .ConfigureAwait(false), document.ResourceId);
                    var namespaceUris = new NamespaceTable();
                    foreach (string uri in partition.NamespaceUris ?? [])
                    {
                        namespaceUris.Append(uri);
                    }
                    foreach (UANode node in partition.Items ?? [])
                    {
                        string localId = node.NodeId ??
                            throw new InvalidOperationException("A converted NodeId is missing.");
                        string id = NodeId.ToExpandedNodeId(
                            NodeId.Parse(localId),
                            namespaceUris).ToString();
                        if (!nodes.TryAdd(id, new BindingNode(document.ResourceId, node)))
                        {
                            throw new InvalidOperationException($"Multiple converted partitions own '{id}'.");
                        }
                    }
                }
                return nodes;
            }
            finally
            {
                foreach (WotDocument document in parsedDocuments)
                {
                    document.Dispose();
                }
            }
        }

        /// <summary>
        /// Reads partition ownership without treating linked readable claims as
        /// self-contained. The complete document set validates those claims.
        /// </summary>
        /// <param name="document">The WoT document.</param>
        /// <param name="origin">The origin identifier of the owned partition.</param>
        public static UANodeSet ReadOwnedPartition(WotDocument document, string origin)
        {
            bool native = document.RootElement.TryGetProperty("uav:nodes", out JsonElement projection);
            bool archived = document.RootElement.TryGetProperty("uav:nodeSet", out JsonElement archive);
            if (!native && !archived)
            {
                return RequireValue(
                    WotNodeSetConverter.ToNodeSetResult(document, CreateLargeDocumentOptions()), origin);
            }
            var preserved = new JsonObject();
            if (native)
            {
                preserved["uav:nodes"] = JsonNode.Parse(projection.GetRawText());
            }
            if (archived)
            {
                preserved["uav:nodeSet"] = JsonNode.Parse(archive.GetRawText());
            }
            using var carrier = WotDocument.Parse(FormatJson(preserved).Memory, CreateLargeDocumentOptions());
            return RequireValue(
                WotNodeSetConverter.ToNodeSetResult(carrier, CreateLargeDocumentOptions()), origin);
        }

        private static void RequireBindingOwner(
            AffordanceLocation location,
            Dictionary<string, BindingNode> bindingNodes,
            WotAffordanceKind kind)
        {
            if (!location.Root.ContainsKey("uav:nodes") && !location.Root.ContainsKey("uav:nodeSet"))
            {
                return;
            }
            string id = location.Affordance["uav:id"]!.GetValue<string>();
            if (!bindingNodes.TryGetValue(id, out BindingNode? native) ||
                (kind != WotAffordanceKind.Event && native.ResourceId != location.ResourceId) ||
                !(kind switch
                {
                    WotAffordanceKind.Property => native.Node is UAVariable,
                    WotAffordanceKind.Action => native.Node is UAMethod,
                    WotAffordanceKind.Event => native.Node is UAObjectType,
                    _ => false
                }))
            {
                throw new InvalidOperationException(
                    $"'{location.ResourceId}' cannot overlay undeclared {kind} '{id}' onto a native partition.");
            }
        }

        private static string AlarmConditionPath(string alarm)
        {
            return alarm switch
            {
                "Cavitation" => "Events.SupervisionProcessFluid.Cavitation.Alarm",
                "MotorOverheat" => "Events.SupervisionPumpOperation.MotorOverheat.Alarm",
                _ => throw new ArgumentOutOfRangeException(nameof(alarm), alarm, null)
            };
        }

        /// <summary>
        /// Serialization intent configured by the sample author for a source identity Read.
        /// </summary>
        internal enum SourceReadSerialization
        {
            /// <summary>
            /// Use the source server's default serialization.
            /// </summary>
            ServerDefault,

            /// <summary>
            /// Explicitly describe the source server's native OPC UA Binary serialization.
            /// </summary>
            ExplicitUaBinary
        }

        /// <summary>
        /// A pump property and its source declaration.
        /// </summary>
        internal sealed record PropertyBinding(
            string Name,
            string LocalPath,
            string Source,
            string SourcePath,
            SourceReadSerialization? IdentityReadSerialization = null)
        {
            /// <summary>
            /// Gets whether the source property is used only for identity Reads.
            /// </summary>
            public bool IsIdentity => IdentityReadSerialization.HasValue;
        }

        private sealed record AffordanceLocation(
            string ResourceId,
            JsonObject Root,
            string Name,
            JsonObject Affordance,
            string Pointer);

        private sealed record BindingNode(string ResourceId, UANode Node);

        private static readonly string[] s_pumpNames = ["Pump1", "Pump2"];
        private static readonly string[] s_conditionOperations = ["Acknowledge", "Confirm"];

        private static readonly string[] s_alarmStateNames =
        [
            "EnabledState", "AckedState", "ConfirmedState", "ActiveState"
        ];

        private static readonly string[] s_requiredAlarmPaths =
        [
            "EventId", "EventType", "SourceNode", "SourceName", "Time", "ReceiveTime", "Message", "Severity",
            string.Empty, "ConditionName", "BranchId", "Retain", "EnabledState", "EnabledState/Id",
            "AckedState", "AckedState/Id", "ConfirmedState", "ConfirmedState/Id", "ActiveState", "ActiveState/Id"
        ];

        private static readonly ArrayOf<PropertyBinding> s_propertyBindings = new PropertyBinding[]
        {
            new("DifferentialPressure", "Operational.Measurements.DifferentialPressure", "SourceA",
                "Operational.Measurements.DifferentialPressure"),
            new("FluidTemperature", "Operational.Measurements.FluidTemperature", "SourceA",
                "Operational.Measurements.FluidTemperature"),
            new("MassFlow", "Operational.Measurements.MassFlow", "SourceA", "Operational.Measurements.MassFlow"),
            new("Level", "Operational.Measurements.Level", "SourceA", "Operational.Measurements.Level"),
            new("BearingTemperature", "Operational.Measurements.BearingTemperature", "SourceB",
                "Operational.Measurements.BearingTemperature"),
            new("PumpPowerInput", "Operational.Measurements.PumpPowerInput", "SourceB",
                "Operational.Measurements.PumpPowerInput"),
            new("PumpEfficiency", "Operational.Measurements.PumpEfficiency", "SourceB",
                "Operational.Measurements.PumpEfficiency"),
            new("NumberOfStarts", "Operational.Measurements.NumberOfStarts", "SourceB",
                "Operational.Measurements.NumberOfStarts"),
            new("Cavitation", "Events.SupervisionProcessFluid.Cavitation", "SourceA",
                "Events.SupervisionProcessFluid.Cavitation"),
            new("MotorOverheat", "Events.SupervisionPumpOperation.MotorOverheat", "SourceB",
                "Events.SupervisionPumpOperation.MotorOverheat"),
            new("Manufacturer", "Identification.Manufacturer", "SourceA", "Identification.Manufacturer",
                SourceReadSerialization.ExplicitUaBinary),
            new("SerialNumber", "Identification.SerialNumber", "SourceA", "Identification.SerialNumber",
                SourceReadSerialization.ServerDefault),
            new("ProductInstanceUri", "Identification.ProductInstanceUri", "SourceA",
                "Identification.ProductInstanceUri", SourceReadSerialization.ServerDefault),
            new("SourceARunning", "SourceARunning", "SourceA", "Running"),
            new("SourceBRunning", "SourceBRunning", "SourceB", "Running")
        };
    }
}
