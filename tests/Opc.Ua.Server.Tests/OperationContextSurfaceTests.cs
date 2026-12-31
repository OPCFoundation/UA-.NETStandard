// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Reflection;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Keeps <see cref="OperationContext"/> a request descriptor: what node managers and
    /// extensions read about a request. The state the server keeps while it executes the
    /// request is the internal <see cref="RequestExecutionState"/>, never a public member
    /// of the context.
    /// </summary>
    [TestFixture]
    [Category("OperationContext")]
    [Parallelizable]
    public class OperationContextSurfaceTests
    {
        private static readonly string[] s_descriptorMembers =
        [
            ".ctor(IMonitoredItem)",
            ".ctor(ISession, DiagnosticsMasks)",
            ".ctor(RequestHeader, SecureChannelContext, RequestType, RequestLifetime, ISession)",
            ".ctor(RequestHeader, SecureChannelContext, RequestType, RequestLifetime, IUserIdentity)",
            "M:CreateServerInitiated",
            "M:Dispose()",
            "M:Dispose(Boolean)",
            "M:InheritNodeManagerAdmission(OperationContext)",
            "P:AuditEntryId",
            "P:CancellationToken",
            "P:ChannelContext",
            "P:ClientHandle",
            "P:ClientUserId",
            "P:DiagnosticsMask",
            "P:IsServerInitiated",
            "P:OperationDeadline",
            "P:OperationStatus",
            "P:PreferredLocales",
            "P:RequestId",
            "P:RequestLifetime",
            "P:RequestType",
            "P:SecurityPolicyUri",
            "P:Session",
            "P:SessionId",
            "P:StringTable",
            "P:UserIdentity"
        ];

        [Test]
        public void PublicSurfaceIsTheRequestDescriptor()
        {
            const BindingFlags all = BindingFlags.Public |
                BindingFlags.NonPublic |
                BindingFlags.Instance |
                BindingFlags.Static |
                BindingFlags.DeclaredOnly;
            Type type = typeof(OperationContext);

            string[] members = type.GetConstructors(all)
                .Where(c => c.IsPublic || c.IsFamily || c.IsFamilyOrAssembly)
                .Select(c => ".ctor(" + Parameters(c) + ")")
                .Concat(type.GetMethods(all)
                    .Where(m => !m.IsSpecialName && (m.IsPublic || m.IsFamily || m.IsFamilyOrAssembly))
                    .Select(m => m.IsStatic ? "M:" + m.Name : "M:" + m.Name + "(" + Parameters(m) + ")"))
                .Concat(type.GetProperties(all)
                    .Where(p => p.GetAccessors(true).Any(a => a.IsPublic || a.IsFamily || a.IsFamilyOrAssembly))
                    .Select(p => "P:" + p.Name))
                .Concat(type.GetFields(all)
                    .Where(f => f.IsPublic || f.IsFamily || f.IsFamilyOrAssembly)
                    .Select(f => "F:" + f.Name))
                .Concat(type.GetEvents(all)
                    .Where(e => e.AddMethod is { } add && (add.IsPublic || add.IsFamily || add.IsFamilyOrAssembly))
                    .Select(e => "E:" + e.Name))
                .Concat(type.GetNestedTypes(all)
                    .Where(t => t.IsNestedPublic || t.IsNestedFamily || t.IsNestedFamORAssem)
                    .Select(t => "T:" + t.Name))
                .OrderBy(m => m, StringComparer.Ordinal)
                .ToArray();

            Assert.That(
                members,
                Is.EqualTo(s_descriptorMembers.OrderBy(m => m, StringComparer.Ordinal).ToArray()),
                "Add request execution state to RequestExecutionState, not to the public OperationContext.");
        }

        [Test]
        public void ExecutionStateIsInternal()
        {
            Assert.That(typeof(RequestExecutionState).IsNotPublic, Is.True);
            Assert.That(typeof(RequestExecutionState).IsValueType, Is.True,
                "the execution state is a field of the context, not a second allocation");
        }

        private static string Parameters(MethodBase method)
        {
            return string.Join(", ", method.GetParameters().Select(p => p.ParameterType.Name));
        }
    }
}
