// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;

namespace Opc.Ua.SourceGeneration
{
    /// <summary>
    /// Writes everything that is known about a node and its children as text,
    /// so that two graphs can be compared.
    /// </summary>
    internal static class NodeGraphDump
    {
        public static List<string> Dump(ISystemContext context, NodeState node)
        {
            var lines = new List<string>();
            AddNode(context, node, lines, string.Empty);
            return lines;
        }

        private static void AddNode(
            ISystemContext context,
            NodeState node,
            List<string> lines,
            string indent)
        {
            lines.Add(
                $"{indent}{node.NodeId} {node.GetType()} " +
                $"parent={(node as BaseInstanceState)?.Parent?.NodeId}");
            foreach (PropertyInfo property in GetProperties(node.GetType()))
            {
                if (property.Name is nameof(BaseInstanceState.Parent) or nameof(NodeState.Handle))
                {
                    continue;
                }
                string value;
                try
                {
                    value = Format(context, property.GetValue(node), 0);
                }
                catch (TargetInvocationException e)
                {
                    value = "!" + e.InnerException!.GetType().Name;
                }
                lines.Add($"{indent} {property.Name}={value}");
            }
            var references = new List<IReference>();
            node.GetReferences(context, references);
            foreach (IReference reference in references)
            {
                lines.Add(
                    $"{indent} ref {reference.ReferenceTypeId}" +
                    $"{(reference.IsInverse ? "<" : ">")}{reference.TargetId}");
            }
            var children = new List<BaseInstanceState>();
            node.GetChildren(context, children);
            foreach (BaseInstanceState child in children)
            {
                lines.Add($"{indent} child slot={node.IsExplicitlyDefinedChild(context, child)}");
                AddNode(context, child, lines, indent + "  ");
            }
        }

        private static PropertyInfo[] GetProperties(Type type)
        {
            if (!s_properties.TryGetValue(type, out PropertyInfo[]? properties))
            {
                properties =
                [
                    .. type
                        .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                        .Where(p => p.CanRead && p.GetIndexParameters().Length == 0)
                        .OrderBy(p => p.Name, StringComparer.Ordinal)
                        .ThenBy(p => p.DeclaringType!.FullName, StringComparer.Ordinal)
                ];
                s_properties.Add(type, properties);
            }
            return properties;
        }

        private static string Format(ISystemContext context, object? value, int depth)
        {
            switch (value)
            {
                case null:
                    return "null";
                case string text:
                    return "\"" + text + "\"";
                case NodeState node:
                    return "node:" + node.NodeId;
                case Variant variant:
                    return $"V({variant.TypeInfo}):" + Format(context, variant.AsBoxedObject(), depth);
                case ExtensionObject extension:
                    return $"X({extension.TypeId}):" +
                        (extension.TryGetValue(out IEncodeable? body)
                            ? Format(context, body, 0)
                            : extension.ToString());
                case LocalizedText text:
                    return $"T({text.IsNull}|{text.Locale ?? "null"}|{text.Text}|{text.TranslationInfo})";
                case Delegate callback:
                    return "delegate:" + callback.Method.Name;
                case IEncodeable encodeable:
                    return encodeable.GetType().Name + "{" + string.Join(
                        ";",
                        GetProperties(encodeable.GetType())
                            .Select(p => p.Name + "=" + Format(context, p.GetValue(encodeable), 0))) + "}";
                case IFormattable formattable:
                    return formattable.ToString(null, CultureInfo.InvariantCulture);
                case IEnumerable list when depth < 3:
                    return "[" + string.Join(
                        ",",
                        list.Cast<object?>().Select(item => Format(context, item, depth + 1))) + "]";
            }
            MethodInfo? toArray = value.GetType().GetMethod("ToArray", Type.EmptyTypes);
            return toArray != null && depth < 3
                ? value.GetType().Name + Format(context, toArray.Invoke(value, null), depth + 1)
                : value.ToString()!;
        }

        [ThreadStatic]
        private static Dictionary<Type, PropertyInfo[]>? s_propertiesOfThread;

        private static Dictionary<Type, PropertyInfo[]> s_properties => s_propertiesOfThread ??= [];
    }
}
