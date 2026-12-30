// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Xml;
using Opc.Ua.Schema.Model;

namespace Opc.Ua.SourceGeneration
{
    /// <summary>
    /// Resolves the effective method argument metadata used by generators.
    /// </summary>
    internal static class MethodDesignArgumentResolver
    {
        /// <summary>
        /// Resolves the effective input arguments for a method design.
        /// </summary>
        public static Parameter[] ResolveMethodInputs(MethodDesign method)
        {
            return ResolveMethodArguments(method).Inputs;
        }

        /// <summary>
        /// Resolves the effective output arguments for a method design.
        /// </summary>
        public static Parameter[] ResolveMethodOutputs(MethodDesign method)
        {
            return ResolveMethodArguments(method).Outputs;
        }

        /// <summary>
        /// Resolves the effective input and output arguments for a method design.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="method"/> compares equal to <see langword="null"/>.
        /// </exception>
        public static (Parameter[] Inputs, Parameter[] Outputs) ResolveMethodArguments(
            MethodDesign method)
        {
            if (method == null)
            {
                throw new ArgumentNullException(nameof(method));
            }

            MethodDesign definition = ResolveMethodDefinition(method);
            Parameter[] inputs = ResolveArguments(
                definition.InputArguments,
                definition.MethodDeclarationNode?.InputArguments,
                definition.MethodType?.InputArguments);
            Parameter[] outputs = ResolveArguments(
                definition.OutputArguments,
                definition.MethodDeclarationNode?.OutputArguments,
                definition.MethodType?.OutputArguments);
            return (inputs, outputs);
        }

        /// <summary>
        /// Returns whether a method or one of its declaration/type links defines arguments.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="method"/> compares equal to <see langword="null"/>.
        /// </exception>
        public static bool HasMethodArguments(MethodDesign method)
        {
            if (method == null)
            {
                throw new ArgumentNullException(nameof(method));
            }

            MethodDesign definition = ResolveMethodDefinition(method);
            return method.HasArguments ||
                definition.HasArguments ||
                HasDeclaredArguments(definition);
        }

        /// <summary>
        /// Returns whether the method directly declares any arguments.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="method"/> compares equal to <see langword="null"/>.
        /// </exception>
        public static bool HasDeclaredArguments(MethodDesign method)
        {
            if (method == null)
            {
                throw new ArgumentNullException(nameof(method));
            }

            return method.InputArguments is { Length: > 0 } ||
                method.OutputArguments is { Length: > 0 };
        }

        /// <summary>
        /// Resolves the method design that owns the effective method state and
        /// argument metadata.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="method"/> compares equal to <see langword="null"/>.
        /// </exception>
        public static MethodDesign ResolveMethodDefinition(MethodDesign method)
        {
            if (method == null)
            {
                throw new ArgumentNullException(nameof(method));
            }

            return ResolveMethodDefinition(method, []);
        }

        /// <summary>
        /// Resolves the qualified identity used to name the generated method
        /// state class.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="method"/> compares equal to <see langword="null"/>.
        /// </exception>
        public static XmlQualifiedName ResolveMethodStateIdentity(MethodDesign method)
        {
            if (method == null)
            {
                throw new ArgumentNullException(nameof(method));
            }

            if (method.TypeDefinition != null && method.MethodType == null)
            {
                return method.TypeDefinition;
            }

            MethodDesign definition = ResolveMethodDefinition(method);
            return definition.TypeDefinition ??
                definition.SymbolicName ??
                definition.SymbolicId ??
                method.SymbolicName ??
                method.SymbolicId;
        }

        /// <summary>
        /// Returns whether the method state of a method is a typed class that
        /// is declared by a method type, rather than the base
        /// <c>MethodState</c>.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="method"/> compares equal to <see langword="null"/>.
        /// </exception>
        /// <remarks>
        /// Typed method-state classes are only generated for method type
        /// declarations. A method that declares its own arguments inline,
        /// without a method type or a declaration that resolves to one, has
        /// no typed class; its argument properties are still generated.
        /// </remarks>
        public static bool HasTypedMethodState(MethodDesign method)
        {
            if (method == null)
            {
                throw new ArgumentNullException(nameof(method));
            }

            if (method.TypeDefinition != null && method.MethodType == null)
            {
                return true;
            }

            MethodDesign definition = ResolveMethodDefinition(method);
            if (definition.TypeDefinition != null || definition.IsMethodTypeDesign())
            {
                return true;
            }

            XmlQualifiedName identity = definition.SymbolicName ?? definition.SymbolicId;
            return identity?.Name != null &&
                identity.Name.EndsWith("MethodType", StringComparison.Ordinal);
        }

        /// <summary>
        /// Returns whether two methods have identical effective signatures.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// Any of the following is true:
        /// <paramref name="first"/> compares equal to <see langword="null"/>;
        /// <paramref name="second"/> compares equal to <see langword="null"/>.
        /// </exception>
        public static bool HaveSameMethodSignature(
            MethodDesign first,
            MethodDesign second)
        {
            if (first == null)
            {
                throw new ArgumentNullException(nameof(first));
            }
            if (second == null)
            {
                throw new ArgumentNullException(nameof(second));
            }

            return HaveSameSignature(
                ResolveMethodInputs(first),
                ResolveMethodOutputs(first),
                ResolveMethodInputs(second),
                ResolveMethodOutputs(second));
        }

        /// <summary>
        /// Returns whether two methods directly declare identical signatures.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// Any of the following is true:
        /// <paramref name="first"/> compares equal to <see langword="null"/>;
        /// <paramref name="second"/> compares equal to <see langword="null"/>.
        /// </exception>
        public static bool HaveSameDeclaredSignature(
            MethodDesign first,
            MethodDesign second)
        {
            if (first == null)
            {
                throw new ArgumentNullException(nameof(first));
            }
            if (second == null)
            {
                throw new ArgumentNullException(nameof(second));
            }

            return HaveSameSignature(
                first.InputArguments ?? [],
                first.OutputArguments ?? [],
                second.InputArguments ?? [],
                second.OutputArguments ?? []);
        }

        private static MethodDesign ResolveMethodDefinition(
            MethodDesign method,
            List<MethodDesign> visited)
        {
            if (ContainsReference(visited, method))
            {
                return method;
            }
            visited.Add(method);

            bool hasDeclaredArguments = HasDeclaredArguments(method);
            if (method.MethodType != null &&
                DelegatesTo(method, method.MethodType, hasDeclaredArguments))
            {
                return ResolveMethodDefinition(method.MethodType, visited);
            }

            if (method.MethodDeclarationNode != null &&
                !ReferenceEquals(method.MethodDeclarationNode, method) &&
                DelegatesTo(method, method.MethodDeclarationNode, hasDeclaredArguments))
            {
                return ResolveMethodDefinition(method.MethodDeclarationNode, visited);
            }

            return method;
        }

        /// <summary>
        /// Returns whether <paramref name="method"/> takes its signature from
        /// <paramref name="target"/>, which is the case when it declares no
        /// arguments of its own or declares exactly the target's effective
        /// signature.
        /// </summary>
        /// <remarks>
        /// The target is resolved once here rather than through
        /// <see cref="ResolveMethodInputs"/> and
        /// <see cref="ResolveMethodOutputs"/>, which would each walk the target
        /// chain again from scratch with their own visited list. The resolution
        /// is deliberately not cached across calls: the model is still being
        /// mutated while it is validated, and a generator that carried state
        /// between passes would stop being deterministic.
        /// </remarks>
        private static bool DelegatesTo(
            MethodDesign method,
            MethodDesign target,
            bool hasDeclaredArguments)
        {
            if (!hasDeclaredArguments)
            {
                return true;
            }

            MethodDesign targetDefinition = ResolveMethodDefinition(target, []);
            return HaveSameSignature(
                method.InputArguments ?? [],
                method.OutputArguments ?? [],
                targetDefinition.InputArguments ?? [],
                targetDefinition.OutputArguments ?? []);
        }

        private static Parameter[] ResolveArguments(
            Parameter[] methodArguments,
            Parameter[]? declarationArguments,
            Parameter[]? methodTypeArguments)
        {
            if (methodArguments is { Length: > 0 })
            {
                return methodArguments;
            }

            if (declarationArguments is { Length: > 0 })
            {
                return declarationArguments;
            }

            if (methodTypeArguments is { Length: > 0 })
            {
                return methodTypeArguments;
            }

            return [];
        }

        private static bool HaveSameSignature(
            Parameter[] firstInputs,
            Parameter[] firstOutputs,
            Parameter[] secondInputs,
            Parameter[] secondOutputs)
        {
            return HaveSameParameters(firstInputs, secondInputs) &&
                HaveSameParameters(firstOutputs, secondOutputs);
        }

        private static bool HaveSameParameters(
            Parameter[] first,
            Parameter[] second)
        {
            if (first.Length != second.Length)
            {
                return false;
            }

            for (int ii = 0; ii < first.Length; ii++)
            {
                Parameter left = first[ii];
                Parameter right = second[ii];
                if (left == null || right == null)
                {
                    if (!ReferenceEquals(left, right))
                    {
                        return false;
                    }
                    continue;
                }

                if (!string.Equals(left.Name, right.Name, StringComparison.Ordinal) ||
                    !XmlQualifiedNameEquals(left.DataType, right.DataType) ||
                    left.ValueRank != right.ValueRank ||
                    !string.Equals(
                        left.ArrayDimensions,
                        right.ArrayDimensions,
                        StringComparison.Ordinal) ||
                    left.AllowSubTypes != right.AllowSubTypes ||
                    left.IsOptional != right.IsOptional)
                {
                    return false;
                }
            }

            return true;
        }

        private static bool XmlQualifiedNameEquals(
            XmlQualifiedName first,
            XmlQualifiedName second)
        {
            if (ReferenceEquals(first, second))
            {
                return true;
            }
            if (first == null || second == null)
            {
                return false;
            }
            return string.Equals(first.Name, second.Name, StringComparison.Ordinal) &&
                string.Equals(first.Namespace, second.Namespace, StringComparison.Ordinal);
        }

        private static bool ContainsReference(
            List<MethodDesign> methods,
            MethodDesign candidate)
        {
            foreach (MethodDesign method in methods)
            {
                if (ReferenceEquals(method, candidate))
                {
                    return true;
                }
            }
            return false;
        }
    }
}
