// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Server
{
    /// <summary>
    /// Keeps the <c>Server.UrisVersion</c> of a server while it is not running.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The UrisVersion shall be greater after every change of the NamespaceArray or the
    /// ServerArray (OPC 10000-5 §6.3.1). It is a VersionTime, so a server whose clock is
    /// right reports a greater value after a restart without a store. With a store it does
    /// so as well when the clock was set back, or when the previous run made more changes
    /// than seconds passed.
    /// </para>
    /// <para>
    /// A server uses the store that is registered in <see cref="StandardServer.Services"/>.
    /// The calls are not concurrent. A store that throws does not stop the server: the
    /// error is logged and the server continues with its clock.
    /// </para>
    /// </remarks>
    public interface IUrisVersionStore
    {
        /// <summary>
        /// Reads the value that was saved last. Called once while the server starts.
        /// </summary>
        /// <returns>The value, or 0 if none was saved.</returns>
        uint Load();

        /// <summary>
        /// Saves a value. Called before a Client can read it: when the server has started
        /// and after every change of the NamespaceArray or the ServerArray.
        /// </summary>
        /// <param name="urisVersion">The value.</param>
        void Save(uint urisVersion);
    }
}
