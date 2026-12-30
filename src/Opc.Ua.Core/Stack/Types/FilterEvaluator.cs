// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.Extensions.Logging;

namespace Opc.Ua
{
    /// <summary>
    /// This class contains functions used to evaluate a ContentFilter and report the
    /// results of the evaluation.
    /// </summary>
    public sealed class FilterEvaluator
    {
        /// <summary>
        /// Create evaluator
        /// </summary>
        /// <param name="filter"></param>
        /// <param name="context"></param>
        /// <param name="target"></param>
        public FilterEvaluator(ContentFilter filter, IFilterContext context, IFilterTarget target)
        {
            m_filter = filter;
            m_context = context;
            m_target = target;
        }

        /// <summary>
        /// Evaluates the first element in the ContentFilter. If the first or any
        /// subsequent element has dependent elements, the dependent elements are
        /// evaluated before the root element without recursive descent. Elements which
        /// are not linked (directly or indirectly) to the first element will not
        /// be evaluated (they have no influence on the result).
        /// </summary>
        /// <returns>Returns true, false or null.</returns>
        /// <exception cref="ServiceResultException"></exception>
        public bool Result
        {
            get
            {
                // check if nothing to do.
                if (m_filter.Elements.Count == 0)
                {
                    return true;
                }

                if (m_filter.Elements.Count > ContentFilter.MaxElementCount)
                {
                    throw new ServiceResultException(StatusCodes.BadContentFilterInvalid);
                }

                m_likeSteps = ContentFilter.MaxLikeMatchSteps;
                m_results = new Variant[m_filter.Elements.Count];
                m_evaluated = new bool[m_filter.Elements.Count];
                m_leftValues = new Variant[m_filter.Elements.Count];
                m_leftEvaluated = new bool[m_filter.Elements.Count];
                bool[] dependenciesResolved = new bool[m_filter.Elements.Count];
                var operandsByIndex = new FilterOperand[m_filter.Elements.Count][];
                var pending = new Stack<(int Index, int OperandIndex, bool ValueRequired)>();
                pending.Push((0, 0, true));

                // Resume each element after its higher-index dependencies. RelatedTo
                // chains share operands, but their results depend on the intermediate node.
                while (pending.Count != 0)
                {
                    (int index, int operandIndex, bool valueRequired) = pending.Pop();
                    if (m_evaluated[index] || (!valueRequired && dependenciesResolved[index]))
                    {
                        continue;
                    }
                    m_currentIndex = index;
                    ContentFilterElement element = m_filter.Elements[index] ?? throw new ServiceResultException(StatusCodes.BadContentFilterInvalid);
                    FilterOperand[] operands = operandsByIndex[index] ??= GetOperands(element, 0);
                    if (operandIndex == 1 &&
                        element.FilterOperator is FilterOperator.And or FilterOperator.Or &&
                        TryGetBoolean(GetLeftValue(operands[0]), out bool left) &&
                        (element.FilterOperator == FilterOperator.And ? !left : left))
                    {
                        operandIndex = operands.Length;
                    }
                    if (!dependenciesResolved[index] && operandIndex < operands.Length)
                    {
                        pending.Push((index, operandIndex + 1, valueRequired));
                        if (operands[operandIndex] is ElementOperand dependency)
                        {
                            bool relatedChain = element.FilterOperator == FilterOperator.RelatedTo && operandIndex == 1;
                            if (dependency.Index <= index || dependency.Index >= m_filter.Elements.Count)
                            {
                                if (!relatedChain)
                                {
                                    throw new ServiceResultException(StatusCodes.BadContentFilterInvalid);
                                }
                                continue;
                            }
                            int dependencyIndex = (int)dependency.Index;
                            bool dependencyValueRequired = !relatedChain ||
                                m_filter.Elements[dependencyIndex]?.FilterOperator != FilterOperator.RelatedTo;
                            pending.Push((dependencyIndex, 0, dependencyValueRequired));
                        }
                        continue;
                    }
                    dependenciesResolved[index] = true;
                    if (valueRequired)
                    {
                        m_results[index] = Evaluate(index);
                        m_evaluated[index] = true;
                    }
                }
                return m_results[0].TryGetValue(out bool result) && result;
            }
        }

        /// <summary>
        /// Evaluates element at the specified index.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private Variant Evaluate(int index)
        {
            if ((uint)index >= (uint)m_filter.Elements.Count)
            {
                throw ServiceResultException.Unexpected(
                    "ElementOperand references an element that does not exist.");
            }

            if (m_evaluated != null && m_evaluated[index])
            {
                return m_results![index];
            }

            // get the element to evaluate.
            ContentFilterElement element = m_filter.Elements[index];

            Variant result = element.FilterOperator switch
            {
                FilterOperator.And => And(element),
                FilterOperator.Or => Or(element),
                FilterOperator.Not => Not(element),
                FilterOperator.Equals => Equals(element),
                FilterOperator.GreaterThan => GreaterThan(element),
                FilterOperator.GreaterThanOrEqual => GreaterThanOrEqual(element),
                FilterOperator.LessThan => LessThan(element),
                FilterOperator.LessThanOrEqual => LessThanOrEqual(element),
                FilterOperator.Between => Between(element),
                FilterOperator.InList => InList(element),
                FilterOperator.Like => Like(element),
                FilterOperator.IsNull => IsNull(element),
                FilterOperator.Cast => Cast(element),
                FilterOperator.OfType => OfType(element),
                FilterOperator.InView => InView(element),
                FilterOperator.RelatedTo => RelatedTo(element),
                FilterOperator.BitwiseAnd => BitwiseAnd(element),
                FilterOperator.BitwiseOr => BitwiseOr(element),
                _ => throw ServiceResultException.Unexpected(
                    $"FilterOperator {element.FilterOperator} is not recognized.")
            };

            if (m_results != null)
            {
                m_results[index] = result;
                m_evaluated![index] = true;
            }

            return result;
        }

        /// <summary>
        /// Returns the operands for the element.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private static FilterOperand[] GetOperands(ContentFilterElement element, int expectedCount)
        {
            var operands = new FilterOperand[element.FilterOperands.Count];

            int ii = 0;

            foreach (ExtensionObject extension in element.FilterOperands)
            {
                if (extension.IsNull)
                {
                    throw ServiceResultException.Unexpected("FilterOperand is null.");
                }

                if (!extension.TryGetValue(out FilterOperand? operand))
                {
                    throw ServiceResultException.Unexpected("FilterOperand is not supported.");
                }

                operands[ii++] = operand!;
            }

            if (expectedCount > 0 && expectedCount != operands.Length)
            {
                throw ServiceResultException.Unexpected(
                    "ContentFilterElement does not have the correct number of operands.");
            }

            return operands;
        }

        /// <summary>
        /// Returns the value for the element.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private Variant GetValue(FilterOperand operand)
        {
            // return the contained value for literal operands.

            if (operand is LiteralOperand literal)
            {
                return literal.Value;
            }

            // must query the filter target for simple attribute operands.

            if (operand is SimpleAttributeOperand simpleAttribute)
            {
                return m_target.GetAttributeValue(
                    m_context,
                    simpleAttribute.TypeDefinitionId,
                    simpleAttribute.BrowsePath,
                    simpleAttribute.AttributeId,
                    simpleAttribute.ParsedIndexRange);
            }

            // must query the filter target for attribute operands.

            if (operand is AttributeOperand attribute)
            {
                // AttributeOperands only supported in advanced filter targets.

                if (m_target is not IAdvancedFilterTarget advancedTarget)
                {
                    return false;
                }

                return advancedTarget.GetRelatedAttributeValue(
                    m_context,
                    attribute.NodeId,
                    attribute.BrowsePath,
                    attribute.AttributeId,
                    attribute.ParsedIndexRange);
            }

            if (operand is ElementOperand element)
            {
                if (element.Index <= m_currentIndex ||
                    element.Index >= m_filter.Elements.Count ||
                    m_evaluated == null ||
                    !m_evaluated[(int)element.Index])
                {
                    throw new ServiceResultException(StatusCodes.BadContentFilterInvalid);
                }
                return m_results![(int)element.Index];
            }

            // oops - Validate() was not called.
            throw ServiceResultException.Unexpected("FilterOperand is not supported.");
        }

        private Variant GetLeftValue(FilterOperand operand)
        {
            if (!m_leftEvaluated![m_currentIndex])
            {
                m_leftValues![m_currentIndex] = GetValue(operand);
                m_leftEvaluated[m_currentIndex] = true;
            }
            return m_leftValues![m_currentIndex];
        }

        /// <summary>
        /// Returns true if the operand value is a null value (OPC 10000-4
        /// 1.05.07 §7.7.3: "values which do not exist").
        /// </summary>
        /// <remarks>
        /// OPC 10000-6 1.05.07 Table 1 decides which built-in types have a null
        /// value: String, DateTime (MinValue), Guid (all zeros), ByteString,
        /// XmlElement, NodeId, ExpandedNodeId, QualifiedName, LocalizedText,
        /// ExtensionObject, DataValue, Variant and DiagnosticInfo. Boolean, the
        /// numbers, StatusCode and enumerations are not nullable, so false or 0
        /// is a value. Null, empty and zero-length arrays are the same (§5.1.11).
        /// </remarks>
        internal static bool IsNullValue(Variant value)
        {
            if (value.IsNull)
            {
                return true;
            }

            if (!value.TypeInfo.IsScalar)
            {
                return value.IsEmptyArray;
            }

            switch (value.TypeInfo.BuiltInType)
            {
                case BuiltInType.Boolean:
                case BuiltInType.SByte:
                case BuiltInType.Byte:
                case BuiltInType.Int16:
                case BuiltInType.UInt16:
                case BuiltInType.Int32:
                case BuiltInType.UInt32:
                case BuiltInType.Int64:
                case BuiltInType.UInt64:
                case BuiltInType.Float:
                case BuiltInType.Double:
                case BuiltInType.StatusCode:
                case BuiltInType.Enumeration:
                case BuiltInType.Number:
                case BuiltInType.Integer:
                case BuiltInType.UInteger:
                    return false;
                default:
                    return value.ValueIsDefaultOrNull;
            }
        }

        /// <summary>
        /// And FilterOperator
        /// </summary>
        private Variant And(ContentFilterElement element)
        {
            FilterOperand[] operands = GetOperands(element, 2);

            // no need for further processing if first operand is false.
            bool lhsNil = !TryGetBoolean(GetLeftValue(operands[0]), out bool lhs);
            if (!lhsNil && !lhs)
            {
                return false;
            }

            bool rhsNil = !TryGetBoolean(GetValue(operands[1]), out bool rhs);

            if (lhsNil)
            {
                if (rhsNil || rhs)
                {
                    return default;
                }
                return false;
            }

            if (rhsNil)
            {
                if (lhs)
                {
                    return default;
                }

                return false;
            }

            return lhs && rhs;
        }

        /// <summary>
        /// Or FilterOperator
        /// </summary>
        private Variant Or(ContentFilterElement element) // bool?
        {
            FilterOperand[] operands = GetOperands(element, 2);

            bool lhsNil = !TryGetBoolean(GetLeftValue(operands[0]), out bool lhs);

            // no need for further processing if first operand is true.
            if (lhs)
            {
                return true;
            }

            bool rhsNil = !TryGetBoolean(GetValue(operands[1]), out bool rhs);

            if (lhsNil)
            {
                if (rhsNil || !rhs)
                {
                    return default;
                }

                return true;
            }

            if (rhsNil)
            {
                if (!lhs)
                {
                    return default;
                }

                return true;
            }

            return lhs || rhs;
        }

        /// <summary>
        /// Not FilterOperator
        /// </summary>
        private Variant Not(ContentFilterElement element) // bool?
        {
            FilterOperand[] operands = GetOperands(element, 1);

            bool rhsNil = !TryGetBoolean(GetValue(operands[0]), out bool rhs);

            if (rhsNil)
            {
                return default;
            }

            return !rhs;
        }

        /// <summary>
        /// BitwiseAnd FilterOperator
        /// </summary>
        private Variant BitwiseAnd(ContentFilterElement element)
        {
            FilterOperand[] operands = GetOperands(element, 2);

            // the operands must resolve to integers, anything else is NULL.
            if (!TryGetBitwiseOperands(operands, out Variant lhs, out Variant rhs))
            {
                return default;
            }

            return lhs & rhs;
        }

        /// <summary>
        /// BitwiseOr FilterOperator
        /// </summary>
        private Variant BitwiseOr(ContentFilterElement element)
        {
            FilterOperand[] operands = GetOperands(element, 2);

            // the operands must resolve to integers, anything else is NULL.
            if (!TryGetBitwiseOperands(operands, out Variant lhs, out Variant rhs))
            {
                return default;
            }

            return lhs | rhs;
        }

        /// <summary>
        /// Resolves the two bitwise operands to integers (OPC 10000-4 7.7.3).
        /// A one element array is used as its scalar, and Boolean and String
        /// operands are implicitly converted (Table 121) to the type of the
        /// other operand when that is an integer (Table 122 precedence), else
        /// Boolean to Byte and String to Int64. Operands without an implicit
        /// integer conversion (e.g. Float, Double, StatusCode) or a failing
        /// conversion make the element NULL.
        /// </summary>
        private bool TryGetBitwiseOperands(
            FilterOperand[] operands,
            out Variant lhs,
            out Variant rhs)
        {
            lhs = ToScalarIfSingleElement(GetValue(operands[0]));
            rhs = ToScalarIfSingleElement(GetValue(operands[1]));
            bool lhsInteger = IsIntegerOperand(lhs);
            bool rhsInteger = IsIntegerOperand(rhs);
            return (lhsInteger || TryConvertToInteger(ref lhs, rhsInteger ? rhs : default)) &&
                (rhsInteger || TryConvertToInteger(ref rhs, lhsInteger ? lhs : default));
        }

        /// <summary>
        /// Implicitly converts a Boolean or String operand to an integer.
        /// </summary>
        private bool TryConvertToInteger(ref Variant value, Variant other)
        {
            if (!value.TypeInfo.IsScalar ||
                value.TypeInfo.BuiltInType is not (BuiltInType.Boolean or BuiltInType.String) ||
                IsNullValue(value))
            {
                return false;
            }

            BuiltInType targetType = other.TypeInfo.BuiltInType switch
            {
                BuiltInType.Null => value.TypeInfo.BuiltInType == BuiltInType.Boolean
                    ? BuiltInType.Byte
                    : BuiltInType.Int64,
                BuiltInType.Enumeration => BuiltInType.Int32,
                BuiltInType targetInteger => targetInteger
            };

            value = ConvertValue(value, targetType);
            return !value.IsNull;
        }

        /// <summary>
        /// Arrays of length 1 can be implicitly converted to a scalar of the
        /// element type (OPC 10000-4 7.7.3).
        /// </summary>
        private static Variant ToScalarIfSingleElement(Variant value)
        {
            if (!value.TypeInfo.IsArray)
            {
                return value;
            }

            switch (value.TypeInfo.BuiltInType)
            {
                case BuiltInType.Boolean:
                    return value.TryGetValue(out ArrayOf<bool> bools) && bools.Count == 1
                        ? Variant.From(bools[0])
                        : value;
                case BuiltInType.SByte:
                    return value.TryGetValue(out ArrayOf<sbyte> sbytes) && sbytes.Count == 1
                        ? Variant.From(sbytes[0])
                        : value;
                case BuiltInType.Byte:
                    return value.TryGetValue(out ArrayOf<byte> bytes) && bytes.Count == 1
                        ? Variant.From(bytes[0])
                        : value;
                case BuiltInType.Int16:
                    return value.TryGetValue(out ArrayOf<short> int16s) && int16s.Count == 1
                        ? Variant.From(int16s[0])
                        : value;
                case BuiltInType.UInt16:
                    return value.TryGetValue(out ArrayOf<ushort> uint16s) && uint16s.Count == 1
                        ? Variant.From(uint16s[0])
                        : value;
                case BuiltInType.Int32:
                    return value.TryGetValue(out ArrayOf<int> int32s) && int32s.Count == 1
                        ? Variant.From(int32s[0])
                        : value;
                case BuiltInType.UInt32:
                    return value.TryGetValue(out ArrayOf<uint> uint32s) && uint32s.Count == 1
                        ? Variant.From(uint32s[0])
                        : value;
                case BuiltInType.Int64:
                    return value.TryGetValue(out ArrayOf<long> int64s) && int64s.Count == 1
                        ? Variant.From(int64s[0])
                        : value;
                case BuiltInType.UInt64:
                    return value.TryGetValue(out ArrayOf<ulong> uint64s) && uint64s.Count == 1
                        ? Variant.From(uint64s[0])
                        : value;
                case BuiltInType.String:
                    return value.TryGetValue(out ArrayOf<string> strings) && strings.Count == 1
                        ? Variant.From(strings[0])
                        : value;
                default:
                    return value;
            }
        }

        /// <summary>
        /// Whether a bitwise operand is an integer scalar (OPC 10000-4 7.7.3).
        /// </summary>
        private static bool IsIntegerOperand(Variant value)
        {
            return value.TypeInfo.IsScalar &&
                value.TypeInfo.BuiltInType is
                    BuiltInType.SByte or BuiltInType.Byte or
                    BuiltInType.Int16 or BuiltInType.UInt16 or
                    BuiltInType.Int32 or BuiltInType.UInt32 or
                    BuiltInType.Int64 or BuiltInType.UInt64 or
                    BuiltInType.Enumeration;
        }

        /// <summary>
        /// Resolves an operand to a Boolean; a String has an implicit
        /// conversion (OPC 10000-4 Table 121).
        /// </summary>
        private bool TryGetBoolean(Variant value, out bool result)
        {
            return value.TryGetValue(out result) ||
                (value.TypeInfo.IsScalar &&
                    value.TypeInfo.BuiltInType == BuiltInType.String &&
                    !IsNullValue(value) &&
                    ConvertValue(value, BuiltInType.Boolean).TryGetValue(out result));
        }

        /// <summary>
        /// Resolves a Like operand to a string, or returns null if its type has
        /// no implicit conversion to String (OPC 10000-4 Table 121).
        /// </summary>
        private string? GetLikeString(Variant value)
        {
            if (value.TryGetValue(out LocalizedText localizedText))
            {
                return localizedText.Text;
            }
            if (value.TypeInfo.IsScalar &&
                value.TypeInfo.BuiltInType is not BuiltInType.String &&
                IsImplicitConversion(value.TypeInfo.BuiltInType, BuiltInType.String))
            {
                value = ConvertValue(value, BuiltInType.String);
            }
            return value.GetString();
        }

        /// <summary>
        /// Compares two operands that must resolve to ordered values. Returns
        /// <see cref="int.MinValue"/> if they cannot be compared.
        /// </summary>
        private int CompareOrdered(Variant lhs, Variant rhs)
        {
            // only the conversions to a number have an ordered result.
            if ((IsNumeric(lhs) || IsNumeric(rhs)) && !TryConvertToCommonType(ref lhs, ref rhs))
            {
                return int.MinValue;
            }
            return lhs.CompareTo(rhs);
        }

        /// <summary>
        /// Implicitly converts one of two scalars, or of two arrays, of different types to the
        /// type of the other one (OPC 10000-4 7.7.3 Tables 121 and 122). Numbers are left
        /// as they are because Variant compares them without loss of precision, and
        /// so are types without an implicit conversion, which never compare equal.
        /// </summary>
        /// <returns>False if the value of an operand cannot be converted.</returns>
        private bool TryConvertToCommonType(ref Variant lhs, ref Variant rhs)
        {
            BuiltInType lhsType = lhs.TypeInfo.BuiltInType;
            BuiltInType rhsType = rhs.TypeInfo.BuiltInType;
            if (lhsType == rhsType || lhs.TypeInfo.IsScalar != rhs.TypeInfo.IsScalar)
            {
                return true;
            }
            if (IsImplicitConversion(lhsType, rhsType))
            {
                lhs = ConvertValue(lhs, rhsType == BuiltInType.Enumeration ? BuiltInType.Int32 : rhsType);
                return !lhs.IsNull;
            }
            if (IsImplicitConversion(rhsType, lhsType))
            {
                rhs = ConvertValue(rhs, lhsType == BuiltInType.Enumeration ? BuiltInType.Int32 : lhsType);
                return !rhs.IsNull;
            }
            return true;
        }

        /// <summary>
        /// Implicitly converts the operands that are not numbers to the number type with the
        /// highest precedence of the three operands (OPC 10000-4 7.7.3 Tables 121 and 122),
        /// so that both bounds are compared with the same value.
        /// </summary>
        /// <returns>False if the value of an operand cannot be converted.</returns>
        private bool TryConvertToCommonNumber(ref Variant first, ref Variant second, ref Variant third)
        {
            BuiltInType commonType = HigherPrecedence(
                HigherPrecedence(NumberType(first), NumberType(second)),
                NumberType(third));
            return commonType == BuiltInType.Null ||
                (TryConvert(ref first) && TryConvert(ref second) && TryConvert(ref third));

            bool TryConvert(ref Variant value)
            {
                if (!value.TypeInfo.IsScalar || !IsImplicitConversion(value.TypeInfo.BuiltInType, commonType))
                {
                    return true;
                }
                value = ConvertValue(value, commonType);
                return !value.IsNull;
            }

            static BuiltInType NumberType(Variant value)
            {
                if (!IsNumeric(value))
                {
                    return BuiltInType.Null;
                }
                BuiltInType type = value.TypeInfo.BuiltInType;
                return type == BuiltInType.Enumeration ? BuiltInType.Int32 : type;
            }

            static BuiltInType HigherPrecedence(BuiltInType lhs, BuiltInType rhs)
            {
                return NumberPrecedence(lhs) >= NumberPrecedence(rhs) ? lhs : rhs;
            }
        }

        /// <summary>
        /// The order of the number types in OPC 10000-4 Table 122; 0 for other types.
        /// </summary>
        private static int NumberPrecedence(BuiltInType type)
        {
            return type switch
            {
                BuiltInType.Double => 10,
                BuiltInType.Float => 9,
                BuiltInType.Int64 => 8,
                BuiltInType.UInt64 => 7,
                BuiltInType.Int32 => 6,
                BuiltInType.UInt32 => 5,
                BuiltInType.Int16 => 4,
                BuiltInType.UInt16 => 3,
                BuiltInType.SByte => 2,
                BuiltInType.Byte => 1,
                _ => 0
            };
        }

        /// <summary>
        /// Whether a type is implicitly converted to another type that has
        /// precedence over it (OPC 10000-4 Tables 121 and 122). Conversions
        /// between two numbers are not included.
        /// </summary>
        private static bool IsImplicitConversion(BuiltInType sourceType, BuiltInType targetType)
        {
            return targetType switch
            {
                BuiltInType.Boolean or BuiltInType.Guid => sourceType is BuiltInType.String,
                BuiltInType.StatusCode => sourceType is BuiltInType.UInt16,
                BuiltInType.String => sourceType is
                    BuiltInType.NodeId or BuiltInType.ExpandedNodeId or
                    BuiltInType.LocalizedText or BuiltInType.QualifiedName,
                BuiltInType.ExpandedNodeId => sourceType is BuiltInType.NodeId,
                BuiltInType.LocalizedText => sourceType is BuiltInType.QualifiedName,
                _ => IsNumeric(targetType) &&
                    sourceType is (BuiltInType.Boolean or BuiltInType.String)
            };
        }

        private static bool IsNumeric(Variant value)
        {
            return value.TypeInfo.IsScalar && IsNumeric(value.TypeInfo.BuiltInType);
        }

        private static bool IsNumeric(BuiltInType type)
        {
            return type is
                BuiltInType.SByte or BuiltInType.Byte or
                BuiltInType.Int16 or BuiltInType.UInt16 or
                BuiltInType.Int32 or BuiltInType.UInt32 or
                BuiltInType.Int64 or BuiltInType.UInt64 or
                BuiltInType.Float or BuiltInType.Double or
                BuiltInType.Enumeration;
        }

        /// <summary>
        /// Equals FilterOperator
        /// </summary>
        private Variant Equals(ContentFilterElement element)
        {
            FilterOperand[] operands = GetOperands(element, 2);

            Variant lhs = GetValue(operands[0]);
            Variant rhs = GetValue(operands[1]);

            // null and empty arrays of the same DataType are equal (§7.7.3).
            if (AreEmptyArraysOfSameType(lhs, rhs))
            {
                return true;
            }

            // an element with a null operand evaluates to NULL (§7.7.3).
            if (IsNullValue(lhs) || IsNullValue(rhs))
            {
                return default;
            }

            // FALSE if the implicit conversion fails (§7.7.3).
            if (!CanBeEqual(lhs, rhs) || !TryConvertToCommonType(ref lhs, ref rhs))
            {
                return false;
            }

            return AreEqual(lhs, rhs);
        }

        /// <summary>
        /// Whether two operands are equal after their implicit conversion.
        /// </summary>
        private static bool AreEqual(Variant lhs, Variant rhs)
        {
            if (lhs.TryGetValue(out string lhsString) && rhs.TryGetValue(out string rhsString))
            {
                return string.Equals(
                    lhsString,
                    rhsString,
                    ContentFilter.EqualsOperatorDefaultStringComparison);
            }

            BuiltInType lhsType = lhs.TypeInfo.BuiltInType;
            BuiltInType rhsType = rhs.TypeInfo.BuiltInType;
            if (lhsType == rhsType ||
                lhs.TypeInfo.IsScalar ||
                rhs.TypeInfo.IsScalar ||
                !IsNumeric(lhsType) ||
                !IsNumeric(rhsType))
            {
                return lhs.ValueEquals(rhs);
            }

            // arrays of different number types are compared like scalars, without loss of
            // precision.
            ReadOnlySpan<Variant> lhsElements = lhs.Expand().Span;
            ReadOnlySpan<Variant> rhsElements = rhs.Expand().Span;
            for (int ii = 0; ii < lhsElements.Length; ii++)
            {
                if (!lhsElements[ii].ValueEquals(rhsElements[ii]))
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Arrays of a different shape are never equal. This is checked before their
        /// elements are converted: it is cheap, the conversion is not.
        /// </summary>
        private static bool CanBeEqual(Variant lhs, Variant rhs)
        {
            if (lhs.TypeInfo.IsScalar || rhs.TypeInfo.IsScalar)
            {
                return true;
            }
            if (lhs.Raw is not IElementContainer lhsContainer ||
                rhs.Raw is not IElementContainer rhsContainer ||
                lhsContainer.Count != rhsContainer.Count)
            {
                return false;
            }
            var lhsMatrix = lhsContainer as IMatrixOf;
            var rhsMatrix = rhsContainer as IMatrixOf;
            return lhsMatrix == null || rhsMatrix == null
                ? lhsMatrix == rhsMatrix
                : lhsMatrix.Dimensions.AsSpan().SequenceEqual(rhsMatrix.Dimensions);
        }

        /// <summary>
        /// Whether both operands are null or empty arrays or matrices of the
        /// same DataType, which the Equals and InList operators treat as equal
        /// (OPC 10000-4 7.7.3: "a Server shall treat null and empty arrays of
        /// the same DataType as equal"). Variant.ValueEquals also compares the
        /// dimensions of a matrix, so empty matrices of different shape (or an
        /// empty matrix and an empty array) are only equal here.
        /// </summary>
        private static bool AreEmptyArraysOfSameType(Variant lhs, Variant rhs)
        {
            return !lhs.TypeInfo.IsUnknown &&
                !rhs.TypeInfo.IsUnknown &&
                !lhs.TypeInfo.IsScalar &&
                !rhs.TypeInfo.IsScalar &&
                lhs.TypeInfo.BuiltInType == rhs.TypeInfo.BuiltInType &&
                IsNullOrEmptyArray(lhs) &&
                IsNullOrEmptyArray(rhs);
        }

        private static bool IsNullOrEmptyArray(Variant value)
        {
            return value.AsBoxedObject(Variant.BoxingBehavior.Legacy) is not Array array ||
                array.Length == 0;
        }

        /// <summary>
        /// GreaterThan FilterOperator
        /// </summary>
        private Variant GreaterThan(ContentFilterElement element) // bool?
        {
            FilterOperand[] operands = GetOperands(element, 2);

            Variant lhs = GetValue(operands[0]);
            Variant rhs = GetValue(operands[1]);

            // an element with a null operand evaluates to NULL (§7.7.3).
            if (IsNullValue(lhs) || IsNullValue(rhs))
            {
                return default;
            }

            // types that cannot be compared evaluate to FALSE.
            int compareResult = CompareOrdered(lhs, rhs);
            return compareResult is not int.MinValue and > 0;
        }

        /// <summary>
        /// GreaterThanOrEqual FilterOperator
        /// </summary>
        private Variant GreaterThanOrEqual(ContentFilterElement element)
        {
            FilterOperand[] operands = GetOperands(element, 2);

            Variant lhs = GetValue(operands[0]);
            Variant rhs = GetValue(operands[1]);

            // an element with a null operand evaluates to NULL (§7.7.3).
            if (IsNullValue(lhs) || IsNullValue(rhs))
            {
                return default;
            }

            // types that cannot be compared evaluate to FALSE.
            int compareResult = CompareOrdered(lhs, rhs);
            return compareResult is not int.MinValue and >= 0;
        }

        /// <summary>
        /// LessThan FilterOperator
        /// </summary>
        private Variant LessThan(ContentFilterElement element)
        {
            FilterOperand[] operands = GetOperands(element, 2);

            Variant lhs = GetValue(operands[0]);
            Variant rhs = GetValue(operands[1]);

            // an element with a null operand evaluates to NULL (§7.7.3).
            if (IsNullValue(lhs) || IsNullValue(rhs))
            {
                return default;
            }

            // types that cannot be compared evaluate to FALSE.
            int compareResult = CompareOrdered(lhs, rhs);
            return compareResult is not int.MinValue and < 0;
        }

        /// <summary>
        /// LessThanOrEqual FilterOperator
        /// </summary>
        private Variant LessThanOrEqual(ContentFilterElement element)
        {
            FilterOperand[] operands = GetOperands(element, 2);

            Variant lhs = GetValue(operands[0]);
            Variant rhs = GetValue(operands[1]);

            // an element with a null operand evaluates to NULL (§7.7.3).
            if (IsNullValue(lhs) || IsNullValue(rhs))
            {
                return default;
            }

            // types that cannot be compared evaluate to FALSE.
            int compareResult = CompareOrdered(lhs, rhs);
            return compareResult is not int.MinValue and <= 0;
        }

        /// <summary>
        /// Between FilterOperator
        /// </summary>
        private Variant Between(ContentFilterElement element)
        {
            FilterOperand[] operands = GetOperands(element, 3);

            Variant value = GetValue(operands[0]);
            Variant min = GetValue(operands[1]);
            Variant max = GetValue(operands[2]);

            // an element with a null operand evaluates to NULL (§7.7.3).
            if (IsNullValue(value) || IsNullValue(min) || IsNullValue(max))
            {
                return default;
            }

            // FALSE if the implicit conversion of an operand fails (§7.7.3).
            if (!TryConvertToCommonNumber(ref value, ref min, ref max))
            {
                return false;
            }

            // check if never in range no matter what happens with the upper bound.
            int minCompareResult = CompareOrdered(value, min);
            if (minCompareResult == int.MinValue)
            {
                // operands of types that cannot be compared evaluate to FALSE.
                return false;
            }

            if (minCompareResult < 0)
            {
                return false;
            }

            // check if never in range no matter what happens with the lower bound.
            int maxCompareResult = CompareOrdered(value, max);
            if (maxCompareResult == int.MinValue)
            {
                // operands of types that cannot be compared evaluate to FALSE.
                return false;
            }

            return maxCompareResult <= 0;
        }

        /// <summary>
        /// InList FilterOperator
        /// </summary>
        private Variant InList(ContentFilterElement element)
        {
            FilterOperand[] operands = GetOperands(element, 0);

            Variant value = GetValue(operands[0]);
            if (IsNullValue(value) && !value.IsEmptyArray)
            {
                return default;
            }

            // InList is TRUE if any Equals is TRUE (§7.7.3). A null list operand
            // makes its Equals NULL, so without a match the element is NULL.
            bool nullOperand = false;
            Dictionary<BuiltInType, Variant>? converted = null;
            for (int ii = 1; ii < operands.Length; ii++)
            {
                Variant rhs = GetValue(operands[ii]);
                if (AreEmptyArraysOfSameType(value, rhs))
                {
                    return true;
                }

                if (IsNullValue(rhs))
                {
                    nullOperand = true;
                    continue;
                }

                if (!CanBeEqual(value, rhs))
                {
                    continue;
                }

                Variant lhs = value;
                BuiltInType rhsType = rhs.TypeInfo.BuiltInType;
                if (value.TypeInfo.IsScalar == rhs.TypeInfo.IsScalar &&
                    IsImplicitConversion(value.TypeInfo.BuiltInType, rhsType))
                {
                    // convert the value once per type, not once per operand of the list.
                    converted ??= [];
                    if (!converted.TryGetValue(rhsType, out lhs))
                    {
                        lhs = value;
                        if (!TryConvertToCommonType(ref lhs, ref rhs))
                        {
                            lhs = default;
                        }
                        converted.Add(rhsType, lhs);
                    }
                    if (lhs.IsNull)
                    {
                        continue;
                    }
                }
                else if (!TryConvertToCommonType(ref lhs, ref rhs))
                {
                    continue;
                }

                if (AreEqual(lhs, rhs))
                {
                    return true;
                }
            }

            if (nullOperand || IsNullValue(value))
            {
                return default;
            }

            return false;
        }

        /// <summary>
        /// Like FilterOperator (OPC 10000-4 §7.7.3). The pattern syntax and the
        /// whole-string, case-sensitive match are implemented by
        /// <see cref="LikePattern"/>.
        /// </summary>
        /// <remarks>
        /// A NULL operand makes the element NULL; otherwise the operator
        /// resolves to FALSE if an operand cannot be resolved to a
        /// string. A pattern that is not a valid search string is treated the
        /// same way: it matches nothing. A literal pattern operand is already
        /// rejected with Bad_FilterOperandInvalid when the filter is validated
        /// (<see cref="ContentFilterElement.Validate"/>); patterns that are only
        /// known at evaluation time (for example from an AttributeOperand)
        /// can only be handled here.
        /// </remarks>
        private Variant Like(ContentFilterElement element)
        {
            FilterOperand[] operands = GetOperands(element, 2);

            Variant firstOperand = GetValue(operands[0]);
            Variant secondOperand = GetValue(operands[1]);

            // an element with a null operand evaluates to NULL (§7.7.3).
            if (IsNullValue(firstOperand) || IsNullValue(secondOperand))
            {
                return default;
            }

            string? lhs = GetLikeString(firstOperand);
            string? rhs = GetLikeString(secondOperand);

            // this operator requires strings.
            if (lhs == null || rhs == null)
            {
                return false;
            }

            // a literal pattern is parsed once and kept with its operand; any other pattern
            // is parsed for this evaluation, which costs one step per pattern character.
            var literal = operands[1] as LiteralOperand;
            LikePattern? likePattern = literal?.GetCachedLikePattern(rhs);
            if (likePattern == null)
            {
                if (rhs.Length > m_likeSteps)
                {
                    m_likeSteps = 0;
                    return default;
                }
                m_likeSteps -= rhs.Length;
                if (literal != null
                    ? !literal.TryGetLikePattern(rhs, out likePattern)
                    : !LikePattern.TryParse(rhs, out likePattern))
                {
                    return false;
                }
            }

            // the Like elements of one evaluation share a budget of matching steps; an
            // element that runs out of it is NULL, like an element that cannot be evaluated.
            if (!likePattern.TryMatch(lhs, ref m_likeSteps, out bool isMatch))
            {
                return default;
            }
            return isMatch;
        }

        /// <summary>
        /// IsNull FilterOperator
        /// </summary>
        private Variant IsNull(ContentFilterElement element)
        {
            FilterOperand[] operands = GetOperands(element, 1);

            Variant rhs = GetValue(operands[0]);

            return IsNullValue(rhs);
        }

        /// <summary>
        /// Cast FilterOperator
        /// </summary>
        private Variant Cast(
            ContentFilterElement element)
        {
            FilterOperand[] operands = GetOperands(element, 2);

            // get the value to cast.
            Variant value = GetValue(operands[0]);

            // a NULL operand makes the element NULL (OPC 10000-4 7.7.3).
            if (IsNullValue(value))
            {
                return default;
            }

            // get the datatype to cast to.
            if (!GetValue(operands[1]).TryGetValue(out NodeId datatype))
            {
                return default;
            }

            BuiltInType targetType = TypeInfo.GetBuiltInType(datatype);

            if (targetType == BuiltInType.Null)
            {
                return default; // not supported
            }

            if (!IsTable121Conversion(value.TypeInfo.BuiltInType, targetType))
            {
                return default;
            }

            return ConvertValue(value, targetType);
        }

        /// <summary>
        /// Whether OPC 10000-4 Table 121 allows an (implicit or explicit)
        /// conversion. <see cref="Variant.ConvertTo(BuiltInType)"/> is general
        /// purpose and also converts pairs the table marks X; those are
        /// rejected here so the Cast operator evaluates to NULL for them.
        /// </summary>
        private static bool IsTable121Conversion(BuiltInType sourceType, BuiltInType targetType)
        {
            if (sourceType == targetType || targetType == BuiltInType.Variant)
            {
                return true;
            }

            return (sourceType, targetType) switch
            {
                (BuiltInType.StatusCode, BuiltInType.String) or
                (BuiltInType.String, BuiltInType.StatusCode) or
                (BuiltInType.String, BuiltInType.XmlElement) or
                (BuiltInType.String, BuiltInType.ByteString) or
                (BuiltInType.XmlElement, _) or
                (BuiltInType.ExtensionObject, _) or
                (BuiltInType.DataValue, _) or
                (BuiltInType.DiagnosticInfo, _) => false,
                _ => true
            };
        }

        /// <summary>
        /// Converts a value by the rules of OPC 10000-4 7.7.3, or returns a null value
        /// if the conversion fails.
        /// </summary>
        private Variant ConvertValue(Variant value, BuiltInType targetType)
        {
            if (value.TypeInfo.BuiltInType == targetType)
            {
                return value;
            }

            if (!value.TypeInfo.IsScalar && targetType != BuiltInType.Variant)
            {
                return ConvertElements(value, targetType);
            }

            if (value.TypeInfo.BuiltInType == BuiltInType.String &&
                TryParse(value.GetString(), targetType, out Variant parsed))
            {
                return parsed;
            }

            try
            {
                return (value.TypeInfo.BuiltInType, targetType) switch
                {
                    // the NamespaceIndex is dropped (OPC 10000-4 7.7.3).
                    (BuiltInType.QualifiedName, BuiltInType.String) =>
                        Variant.From(value.GetQualifiedName().Name!),
                    _ => value.ConvertTo(targetType)
                };
            }
            catch (Exception ex) when (
                ex is InvalidCastException or
                FormatException or
                OverflowException or
                ServiceResultException or
                ArgumentException or
                NullReferenceException)
            {
                Logger.ConversionFailed(ex, targetType);
                return default;
            }
        }

        /// <summary>
        /// Converts each element of an array or matrix. The conversion fails if it fails
        /// for any element (OPC 10000-4 7.7.3).
        /// </summary>
        private Variant ConvertElements(Variant value, BuiltInType targetType)
        {
            ArrayOf<Variant> elements = value.Expand();
            if (elements.IsEmpty)
            {
                return default;
            }

            var converted = new Variant[elements.Count];
            for (int ii = 0; ii < converted.Length; ii++)
            {
                Variant element = elements[ii];
                // the elements of a Variant array have their own types.
                converted[ii] = IsTable121Conversion(element.TypeInfo.BuiltInType, targetType)
                    ? ConvertValue(element, targetType)
                    : default;
                if (converted[ii].TypeInfo.IsUnknown)
                {
                    return default;
                }
            }

            Variant array = Variant.Collapse(converted, BuiltInType.Variant);
            return value.Raw is IMatrixOf matrix ? ToMatrix(array, matrix.Dimensions) : array;
        }

        /// <summary>
        /// Gives an array the shape of a matrix.
        /// </summary>
        private static Variant ToMatrix(Variant array, int[] dimensions)
        {
            return array.TypeInfo.BuiltInType switch
            {
                BuiltInType.Boolean => Variant.From(array.GetBooleanArray().ToMatrix(dimensions)),
                BuiltInType.SByte => Variant.From(array.GetSByteArray().ToMatrix(dimensions)),
                BuiltInType.Byte => Variant.From(array.GetByteArray().ToMatrix(dimensions)),
                BuiltInType.Int16 => Variant.From(array.GetInt16Array().ToMatrix(dimensions)),
                BuiltInType.UInt16 => Variant.From(array.GetUInt16Array().ToMatrix(dimensions)),
                BuiltInType.Int32 => Variant.From(array.GetInt32Array().ToMatrix(dimensions)),
                BuiltInType.UInt32 => Variant.From(array.GetUInt32Array().ToMatrix(dimensions)),
                BuiltInType.Int64 => Variant.From(array.GetInt64Array().ToMatrix(dimensions)),
                BuiltInType.UInt64 => Variant.From(array.GetUInt64Array().ToMatrix(dimensions)),
                BuiltInType.Float => Variant.From(array.GetFloatArray().ToMatrix(dimensions)),
                BuiltInType.Double => Variant.From(array.GetDoubleArray().ToMatrix(dimensions)),
                BuiltInType.String => Variant.From(array.GetStringArray().ToMatrix(dimensions)),
                BuiltInType.DateTime => Variant.From(array.GetDateTimeArray().ToMatrix(dimensions)),
                BuiltInType.Guid => Variant.From(array.GetGuidArray().ToMatrix(dimensions)),
                BuiltInType.ByteString => Variant.From(array.GetByteStringArray().ToMatrix(dimensions)),
                BuiltInType.NodeId => Variant.From(array.GetNodeIdArray().ToMatrix(dimensions)),
                BuiltInType.ExpandedNodeId => Variant.From(array.GetExpandedNodeIdArray().ToMatrix(dimensions)),
                BuiltInType.StatusCode => Variant.From(array.GetStatusCodeArray().ToMatrix(dimensions)),
                BuiltInType.QualifiedName => Variant.From(array.GetQualifiedNameArray().ToMatrix(dimensions)),
                BuiltInType.LocalizedText => Variant.From(array.GetLocalizedTextArray().ToMatrix(dimensions)),
                BuiltInType.XmlElement => Variant.From(array.GetXmlElementArray().ToMatrix(dimensions)),
                _ => Variant.From(array.Expand().ToMatrix(dimensions))
            };
        }

        /// <summary>
        /// Converts a String without an exception if the text is not valid: a client
        /// chooses the operands, and they are converted again for every event.
        /// </summary>
        /// <returns>False if the target type is not handled here.</returns>
        private static bool TryParse(string? text, BuiltInType targetType, out Variant result)
        {
            const NumberStyles integer = NumberStyles.Integer;
            CultureInfo culture = CultureInfo.InvariantCulture;
            result = default;
            switch (targetType)
            {
                case BuiltInType.Boolean:
                    ReadOnlySpan<char> boolean = text.AsSpan().Trim();
                    if (boolean.Equals("true".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                        boolean.Equals("1".AsSpan(), StringComparison.Ordinal))
                    {
                        result = Variant.From(true);
                    }
                    else if (boolean.Equals("false".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                        boolean.Equals("0".AsSpan(), StringComparison.Ordinal))
                    {
                        result = Variant.From(false);
                    }
                    return true;
                case BuiltInType.SByte:
                    result = sbyte.TryParse(text, integer, culture, out sbyte int8) ? Variant.From(int8) : default;
                    return true;
                case BuiltInType.Byte:
                    result = byte.TryParse(text, integer, culture, out byte uint8) ? Variant.From(uint8) : default;
                    return true;
                case BuiltInType.Int16:
                    result = short.TryParse(text, integer, culture, out short int16) ? Variant.From(int16) : default;
                    return true;
                case BuiltInType.UInt16:
                    result = ushort.TryParse(text, integer, culture, out ushort uint16) ? Variant.From(uint16) : default;
                    return true;
                case BuiltInType.Int32:
                    result = int.TryParse(text, integer, culture, out int int32) ? Variant.From(int32) : default;
                    return true;
                case BuiltInType.UInt32:
                    result = uint.TryParse(text, integer, culture, out uint uint32) ? Variant.From(uint32) : default;
                    return true;
                case BuiltInType.Int64:
                    result = long.TryParse(text, integer, culture, out long int64) ? Variant.From(int64) : default;
                    return true;
                case BuiltInType.UInt64:
                    result = ulong.TryParse(text, integer, culture, out ulong uint64) ? Variant.From(uint64) : default;
                    return true;
                case BuiltInType.Float:
                    result = float.TryParse(NormalizeInfinity(text), kReal, culture, out float real)
                        ? Variant.From(real)
                        : default;
                    return true;
                case BuiltInType.Double:
                    result = double.TryParse(NormalizeInfinity(text), kReal, culture, out double number)
                        ? Variant.From(number)
                        : default;
                    return true;
                case BuiltInType.Guid:
                    result = Guid.TryParse(text, out Guid guid) ? Variant.From(new Uuid(guid)) : default;
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Replaces the XML names of the infinities with those of the invariant culture.
        /// </summary>
        private static string? NormalizeInfinity(string? text)
        {
            ReadOnlySpan<char> trimmed = text.AsSpan().Trim();
            if (trimmed.SequenceEqual("INF".AsSpan()))
            {
                return "Infinity";
            }
            return trimmed.SequenceEqual("-INF".AsSpan()) ? "-Infinity" : text;
        }

        private const NumberStyles kReal =
            NumberStyles.AllowLeadingSign |
            NumberStyles.AllowDecimalPoint |
            NumberStyles.AllowExponent |
            NumberStyles.AllowLeadingWhite |
            NumberStyles.AllowTrailingWhite;

        /// <summary>
        /// OfType FilterOperator
        /// </summary>
        private Variant OfType(ContentFilterElement element)
        {
            FilterOperand[] operands = GetOperands(element, 1);

            // get the desired type.
            if (!GetValue(operands[0]).TryGetValue(out NodeId typeDefinitionId) ||
                m_target == null)
            {
                return false;
            }
            // check the type.
            try
            {
                return m_target.IsTypeOf(m_context, typeDefinitionId);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// InView FilterOperator
        /// </summary>
        private Variant InView(ContentFilterElement element)
        {
            // views only supported in advanced filter targets.

            if (m_target is not IAdvancedFilterTarget advancedFilter)
            {
                return false;
            }

            FilterOperand[] operands = GetOperands(element, 1);

            // get the desired type.
            if (!GetValue(operands[0]).TryGetValue(out NodeId viewId) ||
                m_target == null)
            {
                return false;
            }

            // check the m_target.
            try
            {
                return advancedFilter.IsInView(m_context, viewId);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// RelatedTo FilterOperator
        /// </summary>
        private Variant RelatedTo(ContentFilterElement element)
        {
            if (m_target is not IAdvancedFilterTarget advancedTarget)
            {
                return false;
            }

            int rootIndex = m_currentIndex;
            var pending = new Stack<(int Index, NodeId IntermediateNodeId)>();
            var visited = new HashSet<(int Index, NodeId IntermediateNodeId)>();
            pending.Push((rootIndex, default));
            try
            {
                while (pending.Count != 0)
                {
                    (int index, NodeId intermediateNodeId) = pending.Pop();
                    if (!visited.Add((index, intermediateNodeId)))
                    {
                        continue;
                    }
                    m_currentIndex = index;
                    FilterOperand[] operands = GetOperands(m_filter.Elements[index], 6);
                    if (!GetValue(operands[0]).TryGetValue(out NodeId sourceTypeId) ||
                        !GetValue(operands[2]).TryGetValue(out NodeId referenceTypeId))
                    {
                        continue;
                    }

                    Variant hopsValue = GetValue(operands[3]);
                    Variant typeSubtypesValue = GetValue(operands[4]);
                    Variant referenceSubtypesValue = GetValue(operands[5]);
                    // Part 4 7.7.4: the optional subtype operands both default to true.
                    int hops = 1;
                    bool typeSubtypes = true;
                    bool referenceSubtypes = true;
                    if ((!hopsValue.IsNull &&
                        !ConvertValue(hopsValue, BuiltInType.Int32).TryGetValue(out hops)) ||
                        (!typeSubtypesValue.IsNull &&
                            !ConvertValue(typeSubtypesValue, BuiltInType.Boolean).TryGetValue(out typeSubtypes)) ||
                        (!referenceSubtypesValue.IsNull &&
                            !ConvertValue(referenceSubtypesValue, BuiltInType.Boolean).TryGetValue(out referenceSubtypes)))
                    {
                        continue;
                    }

                    if (operands[1] is ElementOperand chained)
                    {
                        if (chained.Index <= index || chained.Index >= m_filter.Elements.Count)
                        {
                            continue;
                        }
                        int chainedIndex = (int)chained.Index;
                        ContentFilterElement chainedElement = m_filter.Elements[chainedIndex];
                        if (chainedElement.FilterOperator == FilterOperator.RelatedTo)
                        {
                            FilterOperand[] chainedOperands = GetOperands(chainedElement, 6);
                            if (!GetValue(chainedOperands[0]).TryGetValue(out NodeId chainedTypeId) ||
                                chainedTypeId.IsNull)
                            {
                                continue;
                            }
                            IList<NodeId> nodeIds = advancedTarget.GetRelatedNodes(
                                m_context, intermediateNodeId, sourceTypeId, chainedTypeId,
                                referenceTypeId, hops, typeSubtypes, referenceSubtypes);
                            if (nodeIds != null)
                            {
                                for (int ii = nodeIds.Count - 1; ii >= 0; ii--)
                                {
                                    pending.Push((chainedIndex, nodeIds[ii]));
                                }
                            }
                            continue;
                        }
                    }

                    if (GetValue(operands[1]).TryGetValue(out NodeId targetTypeId) &&
                        !targetTypeId.IsNull &&
                        advancedTarget.IsRelatedTo(
                            m_context, intermediateNodeId, sourceTypeId, targetTypeId,
                            referenceTypeId, hops, typeSubtypes, referenceSubtypes))
                    {
                        return true;
                    }
                }
                return false;
            }
            catch (Exception ex) when (
                ex is not OutOfMemoryException and not StackOverflowException and
                    not AccessViolationException and not OperationCanceledException)
            {
                Logger.TargetEvaluationFailed(ex);
                return false;
            }
            finally
            {
                m_currentIndex = rootIndex;
            }
        }

        /// <summary>
        /// The logger, created when a failure is logged: a filter is evaluated for every
        /// event and monitored item, and creating a logger each time is not free.
        /// </summary>
        private ILogger Logger => m_logger ??= m_context.Telemetry.CreateLogger<FilterEvaluator>();

        private readonly ContentFilter m_filter;
        private readonly IFilterContext m_context;
        private readonly IFilterTarget m_target;
        private ILogger? m_logger;
        private Variant[]? m_results;
        private bool[]? m_evaluated;
        private Variant[]? m_leftValues;
        private bool[]? m_leftEvaluated;
        private int m_currentIndex;
        private int m_likeSteps;
    }

    /// <summary>
    /// Content filter extensions
    /// </summary>
    public static class ContentFilterExtensions
    {
        /// <summary>
        /// Evaluates the first element in the ContentFilter. If the first or any
        /// subsequent element has dependent elements, the dependent elements are
        /// evaluated before the root element without recursive descent. Elements which
        /// are not linked (directly or indirectly) to the first element will not
        /// be evaluated (they have no influence on the result).
        /// </summary>
        /// <param name="filter"></param>
        /// <param name="context">The context to use when evaluating the filter.
        /// </param>
        /// <param name="target">The target to use when evaluating elements that
        /// reference the type model.</param>
        /// <returns>Returns true, false or null.</returns>
        public static bool Evaluate(
            this ContentFilter filter,
            IFilterContext context,
            IFilterTarget target)
        {
            // check if nothing to do: an empty filter passes every target.
            if (filter.Elements.Count == 0)
            {
                return true;
            }

            var evaluator = new FilterEvaluator(filter, context, target);
            return evaluator.Result;
        }
    }

    internal static partial class FilterEvaluatorLog
    {
        [LoggerMessage(EventId = CoreEventIds.FilterEvaluator + 0, Level = LogLevel.Debug,
            Message = "Content filter conversion to {TargetType} failed.")]
        public static partial void ConversionFailed(this ILogger logger, Exception exception, BuiltInType targetType);

        [LoggerMessage(EventId = CoreEventIds.FilterEvaluator + 1, Level = LogLevel.Warning,
            Message = "Content filter target evaluation failed.")]
        public static partial void TargetEvaluationFailed(this ILogger logger, Exception exception);
    }
}
