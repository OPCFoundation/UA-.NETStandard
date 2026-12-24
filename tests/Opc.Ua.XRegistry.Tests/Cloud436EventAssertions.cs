// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#if XREGISTRY_CLOUD436_REGISTRATION
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;

namespace Opc.Ua.XRegistry.Tests
{
    /// <summary>
    /// Checks the retired field in actual generated state and UA event paths, not only the CLR surface.
    /// </summary>
    internal static class Cloud436EventAssertions
    {
        /// <summary>
        /// Verifies an emitted event has no native Changed property.
        /// </summary>
        public static void HasNoChangedChild(ISystemContext context, BaseEventState evt)
        {
            var children = new List<BaseInstanceState>();
            evt.GetChildren(context, children);
            Assert.That(children.Select(node => node.BrowseName.Name), Does.Not.Contain("Changed"));
        }

        /// <summary>
        /// Verifies the generated layout does not request the retired field.
        /// </summary>
        public static void HasNoChangedField(IEnumerable<QualifiedName[]> paths)
        {
            Assert.That(paths.SelectMany(path => path).Select(name => name.Name), Does.Not.Contain("Changed"));
        }
    }
}
#endif
