// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using Microsoft.CodeAnalysis;

namespace Opc.Ua.MigrationAnalyzer.Helpers
{
    /// <summary>
    /// Shared helpers for symbol-shape queries used by multiple analyzers.
    /// Lifted out of individual analyzers to keep detection patterns consistent.
    /// </summary>
    internal static class SymbolExtensions
    {
        /// <summary>
        /// True iff <paramref name="symbol"/> carries an <c>[Obsolete]</c> attribute.
        /// </summary>
        public static bool IsObsolete(this ISymbol symbol)
        {
            if (symbol is null)
            {
                return false;
            }
            foreach (AttributeData attr in symbol.GetAttributes())
            {
                INamedTypeSymbol cls = attr.AttributeClass;
                if (cls != null && cls.ToDisplayString() == "System.ObsoleteAttribute")
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// True iff <paramref name="member"/> is declared (directly or via override)
        /// on the named type referenced by <paramref name="declaringTypeFullName"/>.
        /// </summary>
        public static bool IsDeclaredOn(this ISymbol member, string declaringTypeFullName)
        {
            INamedTypeSymbol declaring = member?.ContainingType;
            while (declaring != null)
            {
                if (declaring.ToDisplayString() == declaringTypeFullName)
                {
                    return true;
                }
                declaring = declaring.BaseType;
            }
            return false;
        }

        /// <summary>
        /// True iff <paramref name="type"/> is assignable to the named target type
        /// (walks <see cref="ITypeSymbol.BaseType"/> and <see cref="ITypeSymbol.AllInterfaces"/>).
        /// </summary>
        public static bool IsAssignableTo(this ITypeSymbol type, ITypeSymbol target)
        {
            if (type is null || target is null)
            {
                return false;
            }

            SymbolEqualityComparer eq = SymbolEqualityComparer.Default;
            ITypeSymbol current = type;
            while (current != null)
            {
                if (eq.Equals(current, target))
                {
                    return true;
                }
                current = current.BaseType;
            }
            foreach (INamedTypeSymbol iface in type.AllInterfaces)
            {
                if (eq.Equals(iface, target))
                {
                    return true;
                }
            }
            return false;
        }
    }
}
