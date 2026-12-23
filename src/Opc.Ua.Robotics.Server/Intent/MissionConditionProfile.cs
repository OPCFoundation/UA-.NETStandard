// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.RobotIntent.Server
{
    /// <summary>
    /// Validates mission conditions against the restricted completion-record filter profile.
    /// </summary>
    internal static class MissionConditionProfile
    {
        /// <summary>
        /// Validates every element, including elements the root condition does not reference.
        /// </summary>
        internal static Check Validate(ContentFilter? condition, NamespaceTable namespaceUris)
        {
            if (condition == null || condition.Elements.IsEmpty)
            {
                return Check.Pass;
            }
            ArrayOf<ContentFilterElement> elements = condition.Elements;
            if (elements.Count > ContentFilter.MaxElementCount)
            {
                return Check.Fail("The condition contains too many filter elements.");
            }
            NodeId completionType = ExpandedNodeId.ToNodeId(ObjectTypeIds.IntentCompletedEventType, namespaceUris);
            for (int ii = 0; ii < elements.Count; ii++)
            {
                ContentFilterElement element = elements[ii];
                if (element == null)
                {
                    return Check.Fail($"Condition element {ii} is null.");
                }
                FilterOperator op = element.FilterOperator;
                int arity = op switch
                {
                    FilterOperator.IsNull or FilterOperator.Not => 1,
                    FilterOperator.Equals or FilterOperator.GreaterThan or FilterOperator.GreaterThanOrEqual
                        or FilterOperator.LessThan or FilterOperator.LessThanOrEqual or FilterOperator.Like
                        or FilterOperator.And or FilterOperator.Or => 2,
                    FilterOperator.Between => 3,
                    FilterOperator.InList => -1,
                    _ => 0
                };
                int count = element.FilterOperands.Count;
                if (arity == 0 || (arity == -1 ? count < 2 : count != arity))
                {
                    return Check.Fail($"Condition element {ii} has an unsupported operator or operand count.");
                }

                BuiltInType firstType = BuiltInType.Null;
                for (int jj = 0; jj < count; jj++)
                {
                    if (!element.FilterOperands[jj].TryGetValue(out FilterOperand? operand) ||
                        !TryOperandType(operand, ii, elements.Count, completionType, out BuiltInType type))
                    {
                        return Check.Fail($"Condition element {ii} operand {jj} is outside the mission profile.");
                    }
                    bool typeAllowed = op switch
                    {
                        FilterOperator.IsNull => true,
                        FilterOperator.Equals or FilterOperator.InList =>
                            type != BuiltInType.Null && (jj == 0 || type == firstType),
                        FilterOperator.Like => type == BuiltInType.String,
                        FilterOperator.And or FilterOperator.Or or FilterOperator.Not => type == BuiltInType.Boolean,
                        _ => type == BuiltInType.Int32
                    };
                    if (!typeAllowed)
                    {
                        return Check.Fail($"Condition element {ii} operand {jj} has an incompatible type.");
                    }
                    if (op == FilterOperator.Like && jj == 1 && operand is LiteralOperand literal &&
                        (!literal.Value.TryGetValue(out string? pattern) || pattern == null ||
                         pattern.Length > ContentFilter.MaxLikeMatchSteps || !LikePattern.TryParse(pattern, out _)))
                    {
                        return Check.Fail($"Condition element {ii} has an invalid or oversized Like pattern.");
                    }
                    if (jj == 0)
                    {
                        firstType = type;
                    }
                }
            }
            return Check.Pass;
        }

        private static bool TryOperandType(
            FilterOperand? operand,
            int currentIndex,
            int elementCount,
            NodeId completionType,
            out BuiltInType type)
        {
            type = BuiltInType.Null;
            if (operand is LiteralOperand literal)
            {
                Variant value = literal.Value;
                if (value.IsNull)
                {
                    return true;
                }
                type = value.TypeInfo.BuiltInType;
                return value.TypeInfo.IsScalar && type is
                    BuiltInType.Boolean or BuiltInType.Int32 or BuiltInType.String or BuiltInType.NodeId;
            }
            if (operand is ElementOperand element)
            {
                type = BuiltInType.Boolean;
                return element.Index > currentIndex && element.Index < elementCount;
            }
            if (operand is not SimpleAttributeOperand attribute ||
                completionType.IsNull ||
                attribute.TypeDefinitionId != completionType ||
                attribute.AttributeId != Attributes.Value ||
                !string.IsNullOrEmpty(attribute.IndexRange) ||
                attribute.BrowsePath.Count != 1)
            {
                return false;
            }
            QualifiedName field = attribute.BrowsePath[0];
            if (field.NamespaceIndex != completionType.NamespaceIndex)
            {
                return false;
            }
            type = field.Name switch
            {
                "State" or "Failure" => BuiltInType.Int32,
                "IntentId" => BuiltInType.String,
                "IntentTypeId" or "Operation" => BuiltInType.NodeId,
                _ => BuiltInType.Null
            };
            return type != BuiltInType.Null;
        }
    }
}
