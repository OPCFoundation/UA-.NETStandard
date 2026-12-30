// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;

namespace Opc.Ua
{
    /// <summary>
    /// Extension methods for encodeable factories.
    /// </summary>
    public static class EncodeableFactoryExtensions
    {
        extension(EncodeableFactory)
        {
            /// <summary>
            /// Create a new encodeble factory initialized with all known types.
            /// </summary>
            /// <returns></returns>
            public static IEncodeableFactory Create()
            {
                return GetRoot().Fork();
            }

            /// <summary>
            /// Lazy create a root encodeable factory with the OPC UA types
            /// loaded.
            /// </summary>
            /// <returns></returns>
            private static EncodeableFactory GetRoot()
            {
                EncodeableFactory root = EncodeableFactory.Root.Value;
                // Test the content, because a service message context can
                // have created the root without the types.
                if (!root.ContainsEncodeableType(DataTypeIds.ServiceFault))
                {
                    // Callers on other threads wait for the types instead
                    // of registering all of them again.
                    lock (s_rootLock)
                    {
                        if (!root.ContainsEncodeableType(DataTypeIds.ServiceFault))
                        {
                            root.Builder.AddOpcUa().Commit();
                        }
                    }
                }
                return root;
            }
        }

        /// <summary>
        /// Held while the OPC UA types are added to the root factory.
        /// </summary>
        private static readonly Lock s_rootLock = new();
    }
}
