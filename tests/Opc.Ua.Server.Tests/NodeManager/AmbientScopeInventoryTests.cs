// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests.NodeManager
{
    /// <summary>
    /// Keeps the ambient-slot inventory in <c>NativeLifecycleAmbientScopes.csv</c> complete: every
    /// <see cref="AsyncLocal{T}"/> field of the server and types assemblies needs a documented reason
    /// and removal disposition.
    /// </summary>
    [TestFixture]
    [Category("Server")]
    [Category("NodeManagerLifecycle")]
    [Parallelizable(ParallelScope.All)]
    public sealed class AmbientScopeInventoryTests
    {
        /// <summary>
        /// Every declared slot is inventoried, and every inventoried slot still exists.
        /// </summary>
        [Test]
        public void EveryAsyncLocalFieldIsInventoried()
        {
            List<InventoryRow> rows = ReadInventory();
            var inventoried = new HashSet<string>(rows.Select(row => row.Key), StringComparer.Ordinal);
            var declared = new HashSet<string>(
                GetAsyncLocalFields(typeof(ServerSystemContext).Assembly)
                    .Concat(GetAsyncLocalFields(typeof(NodeState).Assembly)),
                StringComparer.Ordinal);

            Assert.That(
                declared.Except(inventoried).OrderBy(key => key, StringComparer.Ordinal),
                Is.Empty,
                "Add a row with a reason and removal disposition to NativeLifecycleAmbientScopes.csv.");
            Assert.That(
                inventoried.Except(declared).OrderBy(key => key, StringComparer.Ordinal),
                Is.Empty,
                "Remove rows for slots that no longer exist.");
        }

        /// <summary>
        /// Every row states why the slot exists and when it can go.
        /// </summary>
        [Test]
        public void EveryInventoryRowHasReasonAndDisposition()
        {
            string[] dispositions = ["keep", "next breaking release", "reference"];
            foreach (InventoryRow row in ReadInventory())
            {
                Assert.That(row.Reason, Is.Not.Empty, row.Key);
                Assert.That(dispositions, Does.Contain(row.Removal), row.Key);
            }
        }

        private static IEnumerable<string> GetAsyncLocalFields(Assembly assembly)
        {
            Type[] types;
            try
            {
                types = assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException exception)
            {
                types = [.. exception.Types.Where(type => type is not null)!];
            }
            const BindingFlags kFlags =
                BindingFlags.Instance |
                BindingFlags.Static |
                BindingFlags.Public |
                BindingFlags.NonPublic |
                BindingFlags.DeclaredOnly;
            foreach (Type type in types)
            {
                if (IsCompilerGenerated(type))
                {
                    continue;
                }
                foreach (FieldInfo field in type.GetFields(kFlags))
                {
                    if (field.FieldType.IsGenericType &&
                        field.FieldType.GetGenericTypeDefinition() == typeof(AsyncLocal<>) &&
                        !field.IsDefined(typeof(CompilerGeneratedAttribute), false))
                    {
                        yield return GetTypeName(type) + "." + field.Name;
                    }
                }
            }
        }

        private static bool IsCompilerGenerated(Type type)
        {
            for (Type? current = type; current is not null; current = current.DeclaringType)
            {
                if (current.IsDefined(typeof(CompilerGeneratedAttribute), false) ||
                    (current.Name.Length != 0 && current.Name[0] == '<'))
                {
                    return true;
                }
            }
            return false;
        }

        private static string GetTypeName(Type type)
        {
            return type.Name.Split('`')[0];
        }

        private static List<InventoryRow> ReadInventory()
        {
            const string kResource = "Opc.Ua.Server.Tests.NodeManager.NativeLifecycleAmbientScopes.csv";
            using Stream stream = typeof(AmbientScopeInventoryTests).Assembly.GetManifestResourceStream(kResource) ??
                throw new InvalidOperationException("The ambient-slot inventory is not embedded.");
            using var reader = new StreamReader(stream);
            string[] header = reader.ReadLine()!.Split(',');
            int type = Array.IndexOf(header, "Type");
            int field = Array.IndexOf(header, "Field");
            int removal = Array.IndexOf(header, "Removal");
            int reason = Array.IndexOf(header, "Reason");
            Assert.That(new[] { type, field, removal, reason }, Has.All.GreaterThanOrEqualTo(0));
            var rows = new List<InventoryRow>();
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                if (line.Length == 0)
                {
                    continue;
                }
                string[] cells = line.Split(',');
                Assert.That(cells, Has.Length.EqualTo(header.Length), line);
                rows.Add(new InventoryRow(
                    cells[type] + "." + cells[field], cells[removal], cells[reason]));
            }
            return rows;
        }

        private readonly record struct InventoryRow(string Key, string Removal, string Reason);
    }
}
