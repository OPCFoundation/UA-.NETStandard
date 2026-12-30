// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// The JIT cannot start a method in tier 0 when a finally or catch block contains a loop, so it
    /// compiles the whole method with full optimization on the first call. For the large methods
    /// that run once in every server start this cost up to 24 ms each.
    /// </summary>
    [TestFixture]
    [Category("Server")]
    [Parallelizable]
    public sealed class StartupMethodCompilationTests
    {
        private const BindingFlags kDeclared = BindingFlags.DeclaredOnly |
            BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        private static readonly Dictionary<short, OpCode> s_opCodes = typeof(OpCodes)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Select(field => (OpCode)field.GetValue(null)!)
            .ToDictionary(opCode => opCode.Value);

        /// <summary>
        /// The loop belongs in a helper method that the handler calls.
        /// </summary>
        /// <param name="assemblyOf">A public type of the assembly that declares the method.</param>
        /// <param name="typeName">The full name of the declaring type.</param>
        /// <param name="methodName">The name of the method.</param>
        [TestCase(typeof(StandardServer), "Opc.Ua.Server.NodeManagerLifecycle", "CompleteChangesAsync")]
        [TestCase(typeof(StandardServer), "Opc.Ua.Server.MasterNodeManager", "CommitBatchCoreAsync")]
        [TestCase(typeof(StandardServer), "Opc.Ua.Server.MasterNodeManager", "ApplyDeferredReferenceChangesAsync")]
        [TestCase(typeof(StandardServer), "Opc.Ua.Server.GenerationReconciler+ReconciliationWork", "ExecuteAsync")]
        [TestCase(typeof(StandardServer), "Opc.Ua.Server.ConformanceUnitsManager", "ReadNodeManagerContributions")]
        [TestCase(typeof(StandardServer), "Opc.Ua.Server.ConformanceUnitsManager", "AggregateExplicitContributors")]
        [TestCase(typeof(ServerBase), "Opc.Ua.CertificateValidationCore", "InternalValidateAsync")]
        [TestCase(typeof(ServerBase), "Opc.Ua.CertificateManager", "LoadApplicationCertificatesCoreAsync")]
        [TestCase(typeof(ServerBase), "Opc.Ua.CertificateManager", "ResolveIssuerChainAsync")]
        [TestCase(typeof(ServerBase), "Opc.Ua.DirectoryCertificateStore", "Load")]
        [TestCase(typeof(ServerBase), "Opc.Ua.DirectoryCertificateStore", "TryLoadPrivateKey")]
        [TestCase(typeof(ServerBase), "Opc.Ua.DirectoryCertificateStore", "FindPrivateKeyCandidatesAsync")]
        public void StartupMethodHasNoLoopInHandler(Type assemblyOf, string typeName, string methodName)
        {
            Type type = assemblyOf.Assembly.GetType(typeName, throwOnError: true)!;
            List<MethodInfo> bodies = GetBodies(type, methodName);
            Assert.That(bodies, Is.Not.Empty, "The method was renamed or moved; update the test case.");

            Assert.That(bodies.Where(HasLoopInHandler), Is.Empty);
        }

        /// <summary>
        /// Proves that the check finds what it looks for.
        /// </summary>
        [Test]
        public void LoopInHandlerIsDetected()
        {
            MethodInfo method = GetType().GetMethod(nameof(LoopInFinally), kDeclared)!;

            Assert.That(HasLoopInHandler(method), Is.True);
        }

        private static int LoopInFinally(List<int> values)
        {
            int sum = 0;
            try
            {
                sum = values.Count;
            }
            finally
            {
                foreach (int value in values)
                {
                    sum += value;
                }
            }
            return sum;
        }

        /// <summary>
        /// The methods with the name, or the state machines when they are asynchronous.
        /// </summary>
        private static List<MethodInfo> GetBodies(Type type, string methodName)
        {
            var bodies = type.GetMethods(kDeclared).Where(method => method.Name == methodName).ToList();
            bodies.AddRange(type.GetNestedTypes(BindingFlags.NonPublic)
                .Where(nested => nested.Name.StartsWith("<" + methodName + ">d__", StringComparison.Ordinal))
                .Select(nested => nested.IsGenericTypeDefinition ? null : nested.GetMethod("MoveNext", kDeclared))
                .OfType<MethodInfo>());
            return bodies;
        }

        private static bool HasLoopInHandler(MethodInfo method)
        {
            MethodBody? body = method.GetMethodBody();
            if (body == null || body.ExceptionHandlingClauses.Count == 0)
            {
                return false;
            }
            byte[] il = body.GetILAsByteArray()!;
            int offset = 0;
            while (offset < il.Length)
            {
                int start = offset;
                short value = il[offset++];
                if (value == 0xFE)
                {
                    value = unchecked((short)(0xFE00 | il[offset++]));
                }
                OpCode opCode = s_opCodes[value];
                int target = int.MaxValue;
                switch (opCode.OperandType)
                {
                    case OperandType.InlineNone:
                        break;
                    case OperandType.ShortInlineBrTarget:
                        target = offset + 1 + (sbyte)il[offset];
                        offset++;
                        break;
                    case OperandType.ShortInlineI:
                    case OperandType.ShortInlineVar:
                        offset++;
                        break;
                    case OperandType.InlineVar:
                        offset += 2;
                        break;
                    case OperandType.InlineBrTarget:
                        target = offset + 4 + BitConverter.ToInt32(il, offset);
                        offset += 4;
                        break;
                    case OperandType.InlineI8:
                    case OperandType.InlineR:
                        offset += 8;
                        break;
                    case OperandType.InlineSwitch:
                        offset += 4 + (4 * BitConverter.ToInt32(il, offset));
                        break;
                    default:
                        offset += 4;
                        break;
                }
                if (target <= start && body.ExceptionHandlingClauses.Any(clause =>
                    start >= clause.HandlerOffset &&
                    start < clause.HandlerOffset + clause.HandlerLength))
                {
                    return true;
                }
            }
            return false;
        }
    }
}
