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
            "Uses ModuleBuilder.GetTypes which requires unreferenced code.")]
        public Type[] GetTypes()
        {
            Type[] types = m_moduleBuilder.GetTypes();
            lock (m_runtimeTypesLock)
            {
                return m_discardedNames == null
                    ? types
                    : Array.FindAll(types, type => !m_discardedNames.Contains(type.FullName!));
            }
        }

        /// <summary>
        /// Reflection.Emit cannot remove a type from the module. Hide discarded types and
        /// reserve a different CLR namespace for replacements, keeping the wire name intact.
        /// </summary>
        internal void CompleteType(QualifiedName name, IEncodeableType? type, bool discard)
        {
            lock (m_runtimeTypesLock)
            {
                if (m_pendingRuntimeTypes.TryGetValue(name, out IType? runtimeType) &&
                    (type == null || ReferenceEquals(type, runtimeType)))
                {
                    m_pendingRuntimeTypes.Remove(name);
                    if (discard)
                    {
                        m_runtimeTypes.Remove(runtimeType);
                    }
                    return;
                }
                if (m_pendingNames.TryGetValue(name, out string? fullName) &&
                    (type == null || type.Type.FullName == fullName))
                {
                    m_pendingNames.Remove(name);
                    if (discard)
                    {
                        (m_discardedNames ??= new(StringComparer.Ordinal)).Add(fullName);
                        (m_retryNames ??= [])[name] = m_discardedNames.Count;
                    }
                }
            }
        }

        /// <summary>
        /// Track the reserved name before attributes or fields can fail to emit.
        /// </summary>
        internal TypeBuilder DefineStructure(
            string fullName,
            QualifiedName name,
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] Type baseType)
        {
            lock (m_runtimeTypesLock)
            {
                if (m_retryNames != null && m_retryNames.TryGetValue(name, out int attempt))
                {
                    fullName = $"Retry{attempt}.{fullName}";
                }
                TypeBuilder builder = m_moduleBuilder.DefineType(fullName, TypeAttributes.Public, baseType);
                m_pendingNames[name] = builder.FullName!;
                return builder;
            }
        }

        /// <summary>
        /// Register a type that is created without Reflection.Emit,
        /// e.g. a Structure-backed OptionSet sub-type.
        /// </summary>
        internal void AddRuntimeType(QualifiedName name, IType type)
        {
            lock (m_runtimeTypesLock)
            {
                m_runtimeTypes.Add(type);
                m_pendingRuntimeTypes[name] = type;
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
        private readonly Dictionary<QualifiedName, string> m_pendingNames = [];
        private readonly Dictionary<QualifiedName, IType> m_pendingRuntimeTypes = [];
        private HashSet<string>? m_discardedNames;
        private Dictionary<QualifiedName, int>? m_retryNames;
        private const string kOpcTypesModuleName = "Opc.Ua.ComplexTypes.Module";
    }
}
