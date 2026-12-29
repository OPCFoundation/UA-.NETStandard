// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Client
{
    /// <summary>
    /// Invalidates a session's discovered type definitions without retiring its service binding.
    /// </summary>
    internal interface ITypeMetadataInvalidator
    {
        /// <summary>
        /// Drops the current discovery image before application observers process a model change.
        /// </summary>
        void InvalidateTypeMetadata();
    }
}
