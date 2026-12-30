// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using NUnit.Framework;
using NUnit.Framework.Interfaces;
using NUnit.Framework.Internal;
using NUnitTest = NUnit.Framework.Internal.Test;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Combines the values of the parameters like <see cref="CombinatorialAttribute"/> and runs every
    /// case on its own. <see cref="NonParallelizableAttribute"/> on a test with parameters only reaches
    /// the group of its cases; in a fixture whose tests run in parallel, the cases still do.
    /// </summary>
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
    internal sealed class NonParallelizableCasesAttribute : CombinatorialAttribute, ITestBuilder
    {
        /// <inheritdoc/>
        IEnumerable<TestMethod> ITestBuilder.BuildFrom(IMethodInfo method, NUnitTest? suite)
        {
            foreach (TestMethod test in BuildFrom(method, suite))
            {
                test.Properties.Set(PropertyNames.ParallelScope, ParallelScope.None);
                yield return test;
            }
        }
    }
}
