// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;

namespace Opc.Ua.Client.ComplexTypes
{
    /// <summary>
    /// Use a single assembly and module builder instance to build the type system.
    /// </summary>
    public class AssemblyModule
    {
        /// <summary>
        /// Initializes the object with default values.
        /// </summary>
        [UnconditionalSuppressMessage("AOT", "IL3050",
            Justification = "Dynamic assembly creation is fundamental to ComplexTypes.")]
        public AssemblyModule(string? assemblyName = null)
        {
            m_assemblyBuilder = AssemblyBuilder.DefineDynamicAssembly(
                new AssemblyName(assemblyName ?? Guid.NewGuid().ToString()),
                AssemblyBuilderAccess.RunAndCollect);
            m_moduleBuilder = m_assemblyBuilder.DefineDynamicModule(kOpcTypesModuleName);
        }

        /// <summary>
        /// Get the module builder instance.
        /// </summary>
        public ModuleBuilder GetModuleBuilder()
        {
            return m_moduleBuilder;
        }

        /// <summary>
        /// Get the types defined in this assembly.
        /// </summary>
        [RequiresUnreferencedCode(
            "Uses Assembly.GetTypes which requires unreferenced code.")]
        public Type[] GetTypes()
        {
            Type[] types = m_assemblyBuilder.GetTypes();
            lock (m_runtimeTypesLock)
            {
                return m_discardedTypes == null
                    ? types
                    : Array.FindAll(types, type => !m_discardedTypes.Contains(type));
            }
        }

        /// <summary>
        /// Reflection.Emit cannot remove a type from the module. Hide discarded types and
        /// reserve a different CLR namespace for replacements, keeping the wire name intact.
        /// </summary>
        internal void DiscardType(QualifiedName name, IEncodeableType type)
        {
            lock (m_runtimeTypesLock)
            {
                if (!m_runtimeTypes.Remove(type))
                {
                    (m_discardedTypes ??= []).Add(type.Type);
                    (m_retryNames ??= [])[name] = m_discardedTypes.Count;
                }
            }
        }

        /// <summary>
        /// Returns the original CLR name unless an earlier emission for this type was discarded.
        /// </summary>
        internal string GetAvailableTypeName(string fullName, QualifiedName name)
        {
            lock (m_runtimeTypesLock)
            {
                return m_retryNames != null && m_retryNames.TryGetValue(name, out int attempt)
                    ? $"Retry{attempt}.{fullName}"
                    : fullName;
            }
        }

        /// <summary>
        /// Register a type that is created without Reflection.Emit,
        /// e.g. a Structure-backed OptionSet sub-type.
        /// </summary>
        internal void AddRuntimeType(IType type)
        {
            lock (m_runtimeTypesLock)
            {
                m_runtimeTypes.Add(type);
            }
        }

        /// <summary>
        /// Get the types created without Reflection.Emit.
        /// </summary>
        internal IReadOnlyList<IType> GetRuntimeTypes()
        {
            lock (m_runtimeTypesLock)
            {
                return [.. m_runtimeTypes];
            }
        }

        private readonly AssemblyBuilder m_assemblyBuilder;
        private readonly ModuleBuilder m_moduleBuilder;
        private readonly List<IType> m_runtimeTypes = [];
        private readonly Lock m_runtimeTypesLock = new();
        private HashSet<Type>? m_discardedTypes;
        private Dictionary<QualifiedName, int>? m_retryNames;
        private const string kOpcTypesModuleName = "Opc.Ua.ComplexTypes.Module";
    }
}
