// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Server
{
    /// <summary>
    /// A NodeManager factory that was built for one exact registration and must not be used for another.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A factory often captures state derived from the generation it succeeds, such as a predecessor's
    /// address-space image. Implement this interface to let the lifecycle verify, before the factory
    /// runs, that the prepared change targets that exact predecessor.
    /// </para>
    /// <para>
    /// Preparation rejects the change with an <see cref="System.ArgumentException"/> when
    /// <see cref="ExpectedRegistration"/> is not the registration the change targets: a non-null
    /// value requires a <see cref="LifecycleChange.Replace"/> or <see cref="LifecycleChange.Reload"/>
    /// of that registration's current generation, and null requires a <see cref="LifecycleChange.Add"/>.
    /// The factory is not invoked when the check fails.
    /// </para>
    /// </remarks>
    internal interface IRegistrationBoundNodeManagerFactory : IAsyncNodeManagerFactory
    {
        /// <summary>
        /// Gets the exact registration this factory replaces, or null when it only creates an addition.
        /// </summary>
        NodeManagerRegistration? ExpectedRegistration { get; }
    }
}
