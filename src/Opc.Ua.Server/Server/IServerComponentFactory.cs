// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Creates a component of the server once the server internals exist, for
    /// example the session manager, the subscription manager or the role manager.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The server resolves each of its components in one place, through
    /// <see cref="StandardServer.Services"/>:
    /// </para>
    /// <list type="number">
    /// <item>an <see cref="IServerComponentFactory{TComponent}"/>; a factory that
    /// returns <c>null</c> lets the server continue with the next step;</item>
    /// <item>a <typeparamref name="TComponent"/> instance;</item>
    /// <item>the legacy property of the server, where one exists (for example
    /// <see cref="StandardServer.SessionManagerFactory"/>);</item>
    /// <item>the built-in default.</item>
    /// </list>
    /// <para>
    /// The services the server registered itself (<see cref="ServerServices.AddComponent{TComponent}"/>)
    /// are consulted before the host's service provider (<see cref="StandardServer.UseServices"/>).
    /// </para>
    /// </remarks>
    /// <typeparam name="TComponent">The type of the component.</typeparam>
    public interface IServerComponentFactory<out TComponent>
        where TComponent : class
    {
        /// <summary>
        /// Creates the component.
        /// </summary>
        /// <param name="server">The server internals the component belongs to.</param>
        /// <param name="configuration">The configuration of the server.</param>
        /// <returns>The component, or <c>null</c> to use the next resolution step.</returns>
        TComponent? Create(IServerInternal server, ApplicationConfiguration configuration);
    }

    /// <summary>
    /// An <see cref="IServerComponentFactory{TComponent}"/> that calls a delegate.
    /// </summary>
    /// <typeparam name="TComponent">The type of the component.</typeparam>
    public sealed class ServerComponentFactory<TComponent> : IServerComponentFactory<TComponent>
        where TComponent : class
    {
        /// <summary>
        /// Creates a factory that calls <paramref name="factory"/>.
        /// </summary>
        /// <param name="factory">Creates the component, or returns <c>null</c>.</param>
        /// <exception cref="ArgumentNullException"><paramref name="factory"/> is <c>null</c>.</exception>
        public ServerComponentFactory(Func<IServerInternal, ApplicationConfiguration, TComponent?> factory)
        {
            m_factory = factory ?? throw new ArgumentNullException(nameof(factory));
        }

        /// <inheritdoc/>
        public TComponent? Create(IServerInternal server, ApplicationConfiguration configuration)
        {
            return m_factory(server, configuration);
        }

        private readonly Func<IServerInternal, ApplicationConfiguration, TComponent?> m_factory;
    }
}
