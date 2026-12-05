// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Robotics;

namespace Opc.Ua.Robotics.Client.Tests
{
    /// <summary>
    /// Verifies the public method-state APIs generated from the Robotics NodeSet.
    /// </summary>
    [TestFixture]
    [Category("Robotics")]
    public sealed class GeneratedMethodSignatureTests
    {
        [Test]
        public void LoadByNameCarriesNameAndStatus()
        {
            MethodInfo invoke = GetInvoke("LoadByNameMethodStateMethodCallHandler");
            Type resultType = GetRoboticsType("LoadByNameMethodStateResult");

            Assert.Multiple(() =>
            {
                Assert.That(invoke.GetParameters(), Has.Length.EqualTo(4));
                AssertCallContext(invoke);
                Assert.That(invoke.GetParameters()[3].ParameterType, Is.EqualTo(typeof(string)));
                Assert.That(invoke.GetParameters()[3].Name, Is.EqualTo("name"));
                Assert.That(GetRoboticsType("LoadByNameMethodStateMethodAsyncCallHandler", false), Is.Null);
                AssertAsyncResult(invoke.ReturnType, resultType);
                Assert.That(resultType.GetProperty("ServiceResult"), Is.Not.Null);
                Assert.That(resultType.GetProperty("Status")?.PropertyType, Is.EqualTo(typeof(int)));
            });
        }

        [Test]
        public void StopCarriesModeAndStatus()
        {
            MethodInfo invoke = GetInvoke("StopMethodStateMethodCallHandler");
            Type resultType = GetRoboticsType("StopMethodStateResult");

            Assert.Multiple(() =>
            {
                Assert.That(invoke.GetParameters(), Has.Length.EqualTo(4));
                AssertCallContext(invoke);
                Assert.That(invoke.GetParameters()[3].ParameterType, Is.EqualTo(typeof(long)));
                Assert.That(invoke.GetParameters()[3].Name, Is.EqualTo("stopMode"));
                Assert.That(GetRoboticsType("StopMethodStateMethodAsyncCallHandler", false), Is.Null);
                AssertAsyncResult(invoke.ReturnType, resultType);
                Assert.That(resultType.GetProperty("Status")?.PropertyType, Is.EqualTo(typeof(int)));
            });
        }

        [Test]
        public void GetReadyCarriesStatus()
        {
            MethodInfo invoke = GetInvoke("GetReadyMethodStateMethodCallHandler");
            Type resultType = GetRoboticsType("GetReadyMethodStateResult");

            Assert.Multiple(() =>
            {
                Assert.That(invoke.GetParameters(), Has.Length.EqualTo(3));
                AssertCallContext(invoke);
                Assert.That(GetRoboticsType("GetReadyMethodStateMethodAsyncCallHandler", false), Is.Null);
                AssertAsyncResult(invoke.ReturnType, resultType);
                Assert.That(resultType.GetProperty("Status")?.PropertyType, Is.EqualTo(typeof(int)));
            });
        }

        [Test]
        public void DiGetUpdateBehaviorOverloadsRemainDistinct()
        {
            MethodInfo cachedInvoke = GetDiInvoke(
                "GetUpdateBehaviorCachedLoadingMethodStateMethodCallHandler");
            MethodInfo fileSystemInvoke = GetDiInvoke(
                "GetUpdateBehaviorFileSystemMethodStateMethodCallHandler");
            Type cachedState = GetDiType("CachedLoadingState");
            Type fileSystemState = GetDiType("FileSystemLoadingState");

            ParameterInfo[] cachedParameters = cachedInvoke.GetParameters();
            ParameterInfo[] fileSystemParameters = fileSystemInvoke.GetParameters();
            Assert.Multiple(() =>
            {
                Assert.That(cachedParameters, Has.Length.EqualTo(6));
                Assert.That(cachedParameters[3].ParameterType, Is.EqualTo(typeof(string)));
                Assert.That(cachedParameters[4].ParameterType, Is.EqualTo(typeof(string)));
                Assert.That(
                    cachedParameters[5].ParameterType.GetGenericArguments()[0],
                    Is.EqualTo(typeof(string)));
                Assert.That(fileSystemParameters, Has.Length.EqualTo(4));
                Assert.That(
                    fileSystemParameters[3].ParameterType.GetGenericArguments()[0].FullName,
                    Is.EqualTo("Opc.Ua.NodeId"));
                Assert.That(
                    cachedInvoke.ReturnType.GetGenericArguments()[0].Name,
                    Is.EqualTo("GetUpdateBehaviorCachedLoadingMethodStateResult"));
                Assert.That(
                    fileSystemInvoke.ReturnType.GetGenericArguments()[0].Name,
                    Is.EqualTo("GetUpdateBehaviorFileSystemMethodStateResult"));
                Assert.That(
                    cachedState.GetProperty("GetUpdateBehavior")?.PropertyType.Name,
                    Is.EqualTo("GetUpdateBehaviorCachedLoadingMethodState"));
                Assert.That(
                    fileSystemState.GetProperty("GetUpdateBehavior")?.PropertyType.Name,
                    Is.EqualTo("GetUpdateBehaviorFileSystemMethodState"));
            });
        }

        private static Type GetRoboticsType(string name)
        {
            return GetRoboticsType(name, true)!;
        }

        private static Type? GetRoboticsType(string name, bool throwOnError)
        {
            return typeof(RoboticsModel).Assembly.GetType(
                "Opc.Ua.Robotics." + name,
                throwOnError);
        }

        /// <summary>
        /// The typed handler takes the call context first and no cancellation token:
        /// the token travels on the context.
        /// </summary>
        private static void AssertCallContext(MethodInfo invoke)
        {
            ParameterInfo[] parameters = invoke.GetParameters();
            Assert.That(parameters[0].ParameterType, Is.EqualTo(typeof(NodeCallbackContext)));
            Assert.That(parameters[2].ParameterType, Is.EqualTo(typeof(NodeId)));
            Assert.That(
                Array.Exists(parameters, parameter => parameter.ParameterType == typeof(CancellationToken)),
                Is.False);
        }

        private static Type GetDiType(string name)
        {
            return typeof(Opc.Ua.Di.Namespaces).Assembly.GetType(
                "Opc.Ua.Di." + name,
                throwOnError: true)!;
        }

        private static MethodInfo GetInvoke(string delegateName)
        {
            return GetRoboticsType(delegateName).GetMethod("Invoke")!;
        }

        private static MethodInfo GetDiInvoke(string delegateName)
        {
            return GetDiType(delegateName).GetMethod("Invoke")!;
        }

        private static void AssertAsyncResult(Type returnType, Type resultType)
        {
            Assert.Multiple(() =>
            {
                Assert.That(returnType.IsGenericType, Is.True);
                Assert.That(
                    returnType.GetGenericTypeDefinition(),
                    Is.EqualTo(typeof(ValueTask<>)));
                Assert.That(returnType.GetGenericArguments()[0], Is.EqualTo(resultType));
            });
        }
    }
}
