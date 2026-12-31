// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Diagnostics;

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
                    if (op == FilterOperator.Like &&
                        jj == 1 &&
                        operand is LiteralOperand literal &&
                        (!literal.Value.TryGetValue(out string? pattern) ||
                            pattern == null ||
                            pattern.Length > ContentFilter.MaxLikeMatchSteps ||
                            !LikePattern.TryParse(pattern, out _)))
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

        /// <summary>
        /// Evaluates only the elements reachable from the root against one terminal completion record.
        /// </summary>
        internal static (bool Matches, string? Error) Evaluate(
            ContentFilter? condition, NamespaceTable namespaceUris, in MissionCompletionRecord completion)
        {
            if (condition == null || condition.Elements.IsEmpty)
            {
                return (true, null);
            }
            Check validation = Validate(condition, namespaceUris);
            if (!validation.Ok)
            {
                return (false, validation.Message ?? "The condition is outside the mission profile.");
            }
            ArrayOf<ContentFilterElement> elements = condition.Elements;
            var needed = new bool[elements.Count];
            needed[0] = true;
            int maxOperands = 0;
            for (int ii = 0; ii < elements.Count; ii++)
            {
                if (!needed[ii])
                {
                    continue;
                }
                ArrayOf<ExtensionObject> operands = elements[ii].FilterOperands;
                maxOperands = Math.Max(maxOperands, operands.Count);
                foreach (ExtensionObject operand in operands)
                {
                    if (operand.TryGetValue(out ElementOperand? reference))
                    {
                        needed[(int)reference.Index] = true;
                    }
                }
            }

            var results = new bool[elements.Count];
            var values = new Variant[maxOperands];
            Stopwatch? likeTime = null;
            // ElementOperand may only refer forward, so every dependency is evaluated first.
            for (int ii = elements.Count - 1; ii >= 0; ii--)
            {
                if (!needed[ii])
                {
                    continue;
                }
                ContentFilterElement element = elements[ii];
                for (int jj = 0; jj < element.FilterOperands.Count; jj++)
                {
                    if (!element.FilterOperands[jj].TryGetValue(out FilterOperand? operand) ||
                        !TryReadOperand(operand, results, completion, out values[jj]))
                    {
                        return (false, $"Condition element {ii} could not resolve operand {jj}.");
                    }
                }
                bool? result = EvaluateOperator(
                    element.FilterOperator, values.AsSpan(0, element.FilterOperands.Count), ref likeTime);
                if (result == null)
                {
                    return (false, $"Condition element {ii} ({element.FilterOperator}) could not be evaluated.");
                }
                results[ii] = result.Value;
            }
            return (results[0], null);
        }

        private static bool TryReadOperand(
            FilterOperand? operand, bool[] results, in MissionCompletionRecord completion, out Variant value)
        {
            switch (operand)
            {
                case LiteralOperand literal:
                    value = literal.Value;
                    return true;
                case ElementOperand element:
                    value = Variant.From(results[(int)element.Index]);
                    return true;
                case SimpleAttributeOperand attribute:
                    value = attribute.BrowsePath[0].Name switch
                    {
                        "State" => Variant.From((int)completion.State),
                        "Failure" => Variant.From((int)completion.Failure),
                        "IntentId" => Variant.From(completion.IntentId),
                        "IntentTypeId" => Variant.From(completion.IntentTypeId),
                        "Operation" => Variant.From(completion.Operation),
                        _ => Variant.Null
                    };
                    return !IsNull(value);
                default:
                    value = Variant.Null;
                    return false;
            }
        }

        private static bool? EvaluateOperator(
            FilterOperator op, ReadOnlySpan<Variant> operands, ref Stopwatch? likeTime)
        {
            Variant first = operands[0];
            switch (op)
            {
                case FilterOperator.IsNull:
                    return IsNull(first);
                case FilterOperator.Equals:
                    return Equal(first, operands[1]);
                case FilterOperator.InList:
                    foreach (Variant value in operands[1..])
                    {
                        if (Equal(first, value))
                        {
                            return true;
                        }
                    }
                    return false;
                case FilterOperator.Not:
                    return first.TryGetValue(out bool invert) ? !invert : null;
                case FilterOperator.And:
                case FilterOperator.Or:
                    if (first.TryGetValue(out bool left) && operands[1].TryGetValue(out bool right))
                    {
                        return op == FilterOperator.And ? left && right : left || right;
                    }
                    return null;
                case FilterOperator.Like:
                    return EvaluateLike(first, operands[1], ref likeTime);
                default:
                    if (!first.TryGetValue(out int number) || !operands[1].TryGetValue(out int second))
                    {
                        return null;
                    }
                    return op switch
                    {
                        FilterOperator.GreaterThan => number > second,
                        FilterOperator.GreaterThanOrEqual => number >= second,
                        FilterOperator.LessThan => number < second,
                        FilterOperator.LessThanOrEqual => number <= second,
                        FilterOperator.Between when operands[2].TryGetValue(out int last) =>
                            number >= second && number <= last,
                        _ => null
                    };
            }
        }

        private static bool IsNull(Variant value)
        {
            TypeInfo type = value.TypeInfo;
            return value.IsNull ||
                (type.IsScalar &&
                    (type.BuiltInType is BuiltInType.NodeId or BuiltInType.String) &&
                    value.ValueIsDefaultOrNull);
        }

        private static bool Equal(Variant left, Variant right)
        {
            return left.TryGetValue(out string? leftText) && right.TryGetValue(out string? rightText)
                ? string.Equals(leftText, rightText, StringComparison.Ordinal)
                : left.ValueEquals(right);
        }

        private static bool? EvaluateLike(Variant target, Variant pattern, ref Stopwatch? likeTime)
        {
            likeTime ??= Stopwatch.StartNew();
            if (!target.TryGetValue(out string? text) ||
                !pattern.TryGetValue(out string? search) ||
                search == null ||
                search.Length > ContentFilter.MaxLikeMatchSteps ||
                !LikePattern.TryParse(search, out LikePattern? like))
            {
                return null;
            }
            TimeSpan remaining = s_likeEvaluationBudget - likeTime.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                return null;
            }
            try
            {
                return like.IsMatch(text, remaining);
            }
            catch (TimeoutException)
            {
                return null;
            }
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
                if (IsNull(value))
                {
                    return true;
                }
                type = value.TypeInfo.BuiltInType;
                return value.TypeInfo.IsScalar &&
                    type is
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

        private static readonly TimeSpan s_likeEvaluationBudget = TimeSpan.FromMilliseconds(100);
    }

    /// <summary>
    /// Captures the condition fields of one completed intent attempt without reading the address space.
    /// </summary>
    internal readonly record struct MissionCompletionRecord(
        ExecutionStateEnum State,
        IntentFailureEnum Failure,
        string IntentId,
        NodeId IntentTypeId,
        NodeId Operation);
}
