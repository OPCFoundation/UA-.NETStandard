// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using Opc.Ua.Server.Historian;
using Opc.Ua.Server.Historian.InMemory;

namespace Opc.Ua.Server.Fluent
{
    /// <summary>
    /// Bridges <see cref="INodeManagerBuilder"/> /
    /// <see cref="IVariableBuilder{TValue}"/> with the Part 11 historian
    /// surface so historization can be wired in the same fluent chain as
    /// <c>OnRead</c>/<c>OnWrite</c>/<c>Publish</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>Caching.</strong> Per-<see cref="INodeManagerBuilder"/>
    /// state is held in a <see cref="ConditionalWeakTable{TKey,TValue}"/>
    /// keyed by the builder instance, so a single
    /// <c>UseHistorian().UseInMemory().RegisterAsDefault()</c> at the
    /// start of <c>Configure</c> is reused by every later
    /// <c>Historize()</c> call on the same builder. The table is
    /// weak-keyed; entries vanish when the user's
    /// <c>Configure</c> delegate completes and the builder is dropped.
    /// </para>
    /// <para>
    /// <strong>"Just works" path.</strong> A bare
    /// <c>Variable&lt;double&gt;("X").Historize()</c> — without a prior
    /// <c>UseHistorian()</c> call and without a per-call
    /// <c>provider</c> argument — lazily creates an
    /// <see cref="InMemoryHistorianProvider"/> and registers it as the
    /// server-wide default. Subsequent <c>Historize()</c> calls reuse it.
    /// </para>
    /// <para>
    /// <strong>Dispatch.</strong> The extensions register variables
    /// against the server-wide <see cref="IHistorianProviderRegistry"/>;
    /// no <c>GetHistorianProvider</c> override is required on the node
    /// manager because <c>HistorianDispatcher.ResolveProvider</c> falls
    /// through from the per-manager override to the registry.
    /// </para>
    /// <para>
    /// <strong>Historian of the node manager.</strong> A node manager that
    /// brings its own historian, with
    /// <see cref="AddressSpaceDefinitionBuilder.UseHistorian(IHistorianProvider)"/> or a
    /// <c>GetHistorianProvider</c> override, serves the history of its nodes
    /// from it. <c>Historize()</c> uses the same historian, so values are
    /// captured where they are read. Another provider for one of its variables
    /// is refused, because the History services would never read it.
    /// </para>
    /// </remarks>
    public static class HistorianFluentExtensions
    {
        /// <summary>
        /// Returns the <see cref="HistorianBuilder"/> associated with this
        /// <see cref="INodeManagerBuilder"/>. The first call creates and
        /// caches a new builder bound to the manager's server; subsequent
        /// calls on the same <paramref name="builder"/> return the same
        /// instance so the fluent chain can stack
        /// <c>UseInMemory()</c>, <c>UseProvider(...)</c>,
        /// <c>RegisterAsDefault()</c>, <c>RegisterForNamespace(...)</c>,
        /// and <c>RegisterForNode(...)</c> calls in the usual way.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// Raised when <paramref name="builder"/> is <c>null</c>.
        /// </exception>
        /// <exception cref="InvalidOperationException">
        /// Raised when the underlying server does not implement
        /// <see cref="IHistorianRegistryProvider"/> (i.e., when the host
        /// is not the standard <c>ServerInternalData</c>).
        /// </exception>
        public static HistorianBuilder UseHistorian(this INodeManagerBuilder builder)
        {
            if (builder == null)
            {
                throw new ArgumentNullException(nameof(builder));
            }
            return GetOrCreateBuilder(builder);
        }

        /// <summary>
        /// Registers the wrapped variable for historical access
        /// with the per-manager <see cref="HistorianBuilder"/>. When no
        /// builder has been bound yet (and no <paramref name="provider"/>
        /// is supplied) the call lazily creates an
        /// <see cref="InMemoryHistorianProvider"/> and installs it as the
        /// server-wide default.
        /// </summary>
        /// <typeparam name="TValue">CLR value type carried by the variable.</typeparam>
        /// <param name="variable">The variable builder to historize.</param>
        /// <param name="historyAccessLevel">
        /// Access-level bits OR-ed onto <c>AccessLevel</c> and
        /// <c>UserAccessLevel</c>. Defaults to <c>HistoryRead</c> so the
        /// history is read-only; pass <c>HistoryRead | HistoryWrite</c>
        /// (ideally together with RolePermissions) to allow HistoryUpdate.
        /// </param>
        /// <param name="capabilities">
        /// Optional per-node capability set passed to
        /// <c>HistorianBuilder.Historize</c>. Defaults to the underlying
        /// provider's default (typically <c>ReadWrite</c> for the
        /// in-memory engine).
        /// </param>
        /// <param name="provider">
        /// Optional per-call override. When supplied, the call binds the
        /// variable to <paramref name="provider"/> exclusively via
        /// <c>RegisterForNode</c>; the cached per-manager builder is left
        /// untouched.
        /// </param>
        /// <param name="autoCapture">
        /// When <c>true</c> (the default), the call wires a
        /// <see cref="NodeState.StateChanged"/> handler that forwards
        /// every <c>Value</c>-mask change on the variable into a
        /// per-manager <see cref="HistorianCaptureSink"/>, which batches
        /// samples and flushes them to the historian. Pass <c>false</c>
        /// to disable automatic capture — only explicit
        /// <c>HistoryUpdate</c> Insert calls will populate the archive
        /// in that case.
        /// </param>
        /// <param name="captureOptions">
        /// Optional buffering / batching tuning for the per-manager
        /// capture sink. Only the first <c>Historize(autoCapture: true)</c>
        /// call on a builder takes effect; subsequent calls share the
        /// same sink with its original options. <c>null</c> uses the
        /// defaults in <see cref="HistorianCaptureOptions"/>.
        /// </param>
        /// <exception cref="ArgumentNullException"><paramref name="variable"/> is <c>null</c>.</exception>
        public static IVariableBuilder<TValue> Historize<TValue>(
            IVariableBuilder<TValue> variable,
            byte historyAccessLevel = AccessLevels.HistoryRead,
            HistorianNodeCapabilities? capabilities = null,
            IHistorianProvider? provider = null,
            bool autoCapture = true,
            HistorianCaptureOptions? captureOptions = null)
        {
            return HistorianStateFluentExtensions.Historize(
                variable,
                historyAccessLevel,
                capabilities,
                provider,
                autoCapture,
                captureOptions,
                historizing: true);
        }

        /// <summary>
        /// Untyped overload of
        /// <see cref="Historize{TValue}(IVariableBuilder{TValue}, byte, HistorianNodeCapabilities, IHistorianProvider, bool, HistorianCaptureOptions)"/>
        /// for callers that already hold an
        /// <see cref="INodeBuilder{TState}"/> view of a
        /// <see cref="BaseVariableState"/>.
        /// </summary>
        /// <param name="variable">The variable builder to register.</param>
        /// <param name="historyAccessLevel">
        /// History access bits added to the variable.
        /// </param>
        /// <param name="capabilities">Optional per-node capabilities.</param>
        /// <param name="provider">Optional per-node provider.</param>
        /// <param name="autoCapture">Whether live values are captured.</param>
        /// <param name="captureOptions">Optional capture tuning.</param>
        /// <exception cref="ArgumentNullException"><paramref name="variable"/> is <c>null</c>.</exception>
        public static INodeBuilder<BaseVariableState> Historize(
            INodeBuilder<BaseVariableState> variable,
            byte historyAccessLevel = AccessLevels.HistoryRead,
            HistorianNodeCapabilities? capabilities = null,
            IHistorianProvider? provider = null,
            bool autoCapture = true,
            HistorianCaptureOptions? captureOptions = null)
        {
            return HistorianStateFluentExtensions.Historize(
                variable,
                historyAccessLevel,
                capabilities,
                provider,
                autoCapture,
                captureOptions,
                historizing: true);
        }

        /// <summary>
        /// Binds <paramref name="provider"/> to the wrapped variable's
        /// <c>NodeId</c> in the server-wide registry. The next
        /// <see cref="Historize{TValue}(IVariableBuilder{TValue}, byte, HistorianNodeCapabilities, IHistorianProvider, bool, HistorianCaptureOptions)"/>
        /// call without an explicit <c>provider</c> argument will dispatch
        /// through this binding instead of the per-manager default.
        /// </summary>
        /// <remarks>
        /// Useful when a single node manager spans many historized
        /// variables that each live in a different time-series store
        /// (e.g., one provider per signal vendor).
        /// </remarks>
        /// <typeparam name="TValue">The CLR value type of the historized variable.</typeparam>
        /// <exception cref="ArgumentNullException"><paramref name="variable"/> is <c>null</c>.</exception>
        /// <exception cref="InvalidOperationException">
        /// The node manager of the variable has another historian.
        /// </exception>
        public static IVariableBuilder<TValue> WithHistorian<TValue>(
            this IVariableBuilder<TValue> variable,
            IHistorianProvider provider)
        {
            if (variable == null)
            {
                throw new ArgumentNullException(nameof(variable));
            }
            if (provider == null)
            {
                throw new ArgumentNullException(nameof(provider));
            }
            IServerInternal server = GetServer(variable.Builder);
            IHistorianRegistryProvider registryHost = RequireRegistryHost(server);
            if (SelectManagerHistorian(variable.Builder, variable.Node, provider) == null)
            {
                registryHost.HistorianRegistry.RegisterForNode(variable.Node.NodeId, provider);
            }
            return variable;
        }

        /// <summary>
        /// The historian the node manager selects for a variable, which the History services prefer
        /// to the registry; null when it leaves the choice to the registry.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// The caller asks for another provider, from which the history would never be read.
        /// </exception>
        private static IHistorianProvider? SelectManagerHistorian(
            INodeManagerBuilder builder,
            BaseVariableState variable,
            IHistorianProvider? requested)
        {
            IHistorianProvider? historian =
                (builder.NodeManager as AsyncCustomNodeManager)?.SelectHistorianProvider(variable);
            if (historian != null && requested != null && !ReferenceEquals(historian, requested))
            {
                throw new InvalidOperationException(
                    $"The node manager of variable '{variable.NodeId}' has its own historian, " +
                    "so the variable cannot use another one.");
            }
            return historian;
        }

        /// <summary>
        /// Configures a variable's history access, provider binding, and optional automatic capture.
        /// </summary>
        internal static void ApplyHistorization(
            INodeManagerBuilder nodeManagerBuilder,
            BaseVariableState variable,
            byte historyAccessLevel,
            HistorianNodeCapabilities? capabilities,
            IHistorianProvider? perCallProvider,
            bool autoCapture,
            HistorianCaptureOptions? captureOptions,
            bool? historizing)
        {
            IHistorianProvider? managerHistorian = SelectManagerHistorian(
                nodeManagerBuilder, variable, perCallProvider);
            if (perCallProvider != null && managerHistorian == null)
            {
                IServerInternal serverForBinding = GetServer(nodeManagerBuilder);
                IHistorianRegistryProvider registryHost = RequireRegistryHost(serverForBinding);
                IHistorianProviderRegistry providerRegistry = registryHost.HistorianRegistry;
                IHistorianNodeReplacement? replacement =
                    BeginReplacement(providerRegistry, variable, perCallProvider);
                HistorianBuilder? scope = null;
                try
                {
                    // The server lifecycle owns this builder and drains its
                    // capture pipeline during shutdown. A dedicated builder keeps
                    // the per-call provider isolated from the cached manager-wide
                    // default, so reads and automatic capture use the same adapter.
#pragma warning disable CA2000
                    scope = new HistorianBuilder(serverForBinding)
                        .UseProvider(perCallProvider);
#pragma warning restore CA2000
                    if (historizing == false)
                    {
                        variable.Historizing = false;
                    }
                    scope.Historize(
                        variable,
                        historyAccessLevel,
                        setHistorizing: historizing == true,
                        systemContext: nodeManagerBuilder.Context,
                        capabilities: capabilities,
                        autoCapture: autoCapture,
                        captureOptions: captureOptions);
                    if (replacement == null)
                    {
                        providerRegistry.RegisterForNode(variable.NodeId, perCallProvider);
                    }
                    else
                    {
                        replacement.Commit();
                    }
                }
                catch (Exception failure)
                {
                    List<Exception> failures = [failure];
                    try
                    {
                        scope?.AbortRawCapture();
                    }
                    catch (Exception cleanupFailure)
                    {
                        failures.Add(cleanupFailure);
                    }
                    try
                    {
                        replacement?.Dispose();
                    }
                    catch (Exception rollbackFailure)
                    {
                        failures.Add(rollbackFailure);
                    }
                    if (failures.Count > 1)
                    {
                        throw new AggregateException(
                            "Historian setup and cleanup failed.", failures);
                    }
                    throw;
                }
                replacement?.Dispose();
                return;
            }

            if (historizing == false)
            {
                variable.Historizing = false;
            }

            IServerInternal server = GetServer(nodeManagerBuilder);
            IHistorianRegistryProvider registry = RequireRegistryHost(server);
            HistorianBuilder managerBuilder = GetOrCreateBuilder(nodeManagerBuilder);
            IHistorianProvider? resolved = managerHistorian ??
                (registry.HistorianRegistry is StagedHistorianProviderRegistry candidateRegistry
                    ? candidateRegistry.ResolveForHistorization(variable.NodeId)
                    : registry.HistorianRegistry.Resolve(variable.NodeId));
            if (resolved != null &&
                !ReferenceEquals(resolved, managerBuilder.Provider))
            {
#pragma warning disable CA2000
                HistorianBuilder scope = managerHistorian != null
                    ? GetOrCreateBuilder(nodeManagerBuilder, managerHistorian)
                    : new HistorianBuilder(server).UseProvider(resolved);
#pragma warning restore CA2000
                scope.Historize(
                    variable,
                    historyAccessLevel,
                    setHistorizing: historizing == true,
                    systemContext: nodeManagerBuilder.Context,
                    capabilities: capabilities,
                    autoCapture: autoCapture,
                    captureOptions: captureOptions);
                return;
            }

            // Default path — share the per-manager HistorianBuilder.
            if (managerBuilder.Provider == null)
            {
                // Lazy default — install an in-memory engine and make it
                // the server-wide default so dispatch picks it up.
                managerBuilder.UseInMemory();
                managerBuilder.RegisterAsDefault();
            }

            managerBuilder.Historize(
                variable,
                historyAccessLevel: historyAccessLevel,
                setHistorizing: historizing == true,
                systemContext: nodeManagerBuilder.Context,
                capabilities: capabilities,
                autoCapture: autoCapture,
                captureOptions: captureOptions);
        }

        /// <summary>
        /// Reserves replacement ownership without excluding unrelated nodes on a scoped custom registry.
        /// </summary>
        private static IHistorianNodeReplacement? BeginReplacement(
            IHistorianProviderRegistry registry,
            BaseVariableState variable,
            IHistorianProvider provider)
        {
            if (registry is IHistorianNodeReplacementRegistry replacements)
            {
                return replacements.BeginNodeReplacement(variable, provider);
            }
            if (registry is not IHistorianNodeBindingRegistry scoped)
            {
                return null;
            }
            if (!scoped.TryRegisterForNode(variable, provider, out IDisposable? binding))
            {
                throw new NotSupportedException(
                    "Replacing an existing exact-node binding on this scoped registry requires " +
                    "IHistorianNodeReplacementRegistry. Configure the binding directly or provide that capability.");
            }
            return new NewNodeReplacement(binding ??
                throw new InvalidOperationException(
                    "The scoped registry returned a successful binding without ownership."));
        }

        private static HistorianBuilder GetOrCreateBuilder(INodeManagerBuilder builder)
        {
            return s_builders.GetValue(
                builder,
                static b =>
                {
                    IServerInternal server = GetServer(b);
                    return new HistorianBuilder(server);
                });
        }

        /// <summary>
        /// The builder that captures variables into a historian the node manager selected for them. The
        /// variables share it, so their samples are written together. It is not the builder of
        /// <see cref="UseHistorian"/>, whose provider is the default for the variables the node manager
        /// selects no historian for. Historians that are equal are still different ones.
        /// </summary>
        private static HistorianBuilder GetOrCreateBuilder(INodeManagerBuilder builder, IHistorianProvider historian)
        {
            return s_managerHistorianBuilders
                .GetValue(
                    builder,
                    static _ => new ConcurrentDictionary<IHistorianProvider, HistorianBuilder>(
                        RefEqualityComparer.Default))
                .GetOrAdd(historian, selected => new HistorianBuilder(GetServer(builder)).UseProvider(selected));
        }

        private static IServerInternal GetServer(INodeManagerBuilder builder)
        {
            if (builder.Context is ServerSystemContext serverContext && serverContext.Server != null)
            {
                return serverContext.Server;
            }
            throw new InvalidOperationException(
                "INodeManagerBuilder.Context does not expose an IServerInternal — " +
                "the fluent historian extensions require the standard ServerSystemContext host.");
        }

        private static IHistorianRegistryProvider RequireRegistryHost(IServerInternal server)
        {
            if (server is IHistorianRegistryProvider registryHost)
            {
                return registryHost;
            }
            throw new InvalidOperationException(
                "The server does not implement IHistorianRegistryProvider; " +
                "the fluent historian extensions require the standard ServerInternalData host.");
        }

        /// <summary>
        /// Releases a newly acquired scoped binding only if setup did not commit it.
        /// </summary>
        private sealed class NewNodeReplacement : IHistorianNodeReplacement
        {
            /// <summary>
            /// Owns the newly added exact-node binding until setup succeeds.
            /// </summary>
            public NewNodeReplacement(IDisposable binding)
            {
                m_binding = binding;
            }

            /// <inheritdoc/>
            public void Commit()
            {
                Interlocked.Exchange(ref m_binding, null);
            }

            /// <inheritdoc/>
            public void Dispose()
            {
                Interlocked.Exchange(ref m_binding, null)?.Dispose();
            }

            /// <summary>The uncommitted registration, or null once setup has completed.</summary>
            private IDisposable? m_binding;
        }

        // IDE0028 (collection expression) is suppressed: ConditionalWeakTable does not
        // support collection-expression construction on net48 (CS9174).
#pragma warning disable IDE0028
        private static readonly ConditionalWeakTable<INodeManagerBuilder, HistorianBuilder> s_builders
            = new();

        private static readonly ConditionalWeakTable<
            INodeManagerBuilder,
            ConcurrentDictionary<IHistorianProvider, HistorianBuilder>> s_managerHistorianBuilders = new();
#pragma warning restore IDE0028
    }

    /// <summary>
    /// Adds provider-aware control of the <see cref="BaseVariableState.Historizing"/>
    /// attribute without changing the legacy fluent method signatures.
    /// </summary>
    public static class HistorianStateFluentExtensions
    {
        /// <summary>
        /// Registers the wrapped variable for historical access and controls
        /// the <see cref="BaseVariableState.Historizing"/> attribute.
        /// </summary>
        /// <typeparam name="TValue">CLR value type carried by the variable.</typeparam>
        /// <param name="variable">The variable builder to register.</param>
        /// <param name="historyAccessLevel">History access bits added to the variable.</param>
        /// <param name="capabilities">Optional per-node capabilities.</param>
        /// <param name="provider">Optional per-node provider.</param>
        /// <param name="autoCapture">Whether live values are captured.</param>
        /// <param name="captureOptions">Optional capture tuning.</param>
        /// <param name="historizing">
        /// <c>true</c> sets the attribute, <c>false</c> clears it, and
        /// <c>null</c> preserves the existing provider- or application-owned value.
        /// </param>
        /// <returns>The same variable builder.</returns>
        public static IVariableBuilder<TValue> Historize<TValue>(
            this IVariableBuilder<TValue> variable,
            byte historyAccessLevel = AccessLevels.HistoryRead,
            HistorianNodeCapabilities? capabilities = null,
            IHistorianProvider? provider = null,
            bool autoCapture = true,
            HistorianCaptureOptions? captureOptions = null,
            bool? historizing = true)
        {
            if (variable == null)
            {
                throw new ArgumentNullException(nameof(variable));
            }
            HistorianFluentExtensions.ApplyHistorization(
                variable.Builder,
                variable.Node,
                historyAccessLevel,
                capabilities,
                provider,
                autoCapture,
                captureOptions,
                historizing);
            return variable;
        }

        /// <summary>
        /// Registers an untyped variable builder for historical access and
        /// controls the <see cref="BaseVariableState.Historizing"/> attribute.
        /// </summary>
        /// <param name="variable">The variable builder to register.</param>
        /// <param name="historyAccessLevel">History access bits added to the variable.</param>
        /// <param name="capabilities">Optional per-node capabilities.</param>
        /// <param name="provider">Optional per-node provider.</param>
        /// <param name="autoCapture">Whether live values are captured.</param>
        /// <param name="captureOptions">Optional capture tuning.</param>
        /// <param name="historizing">
        /// <c>true</c> sets the attribute, <c>false</c> clears it, and
        /// <c>null</c> preserves the existing value.
        /// </param>
        /// <returns>The same variable builder.</returns>
        public static INodeBuilder<BaseVariableState> Historize(
            this INodeBuilder<BaseVariableState> variable,
            byte historyAccessLevel = AccessLevels.HistoryRead,
            HistorianNodeCapabilities? capabilities = null,
            IHistorianProvider? provider = null,
            bool autoCapture = true,
            HistorianCaptureOptions? captureOptions = null,
            bool? historizing = true)
        {
            if (variable == null)
            {
                throw new ArgumentNullException(nameof(variable));
            }
            HistorianFluentExtensions.ApplyHistorization(
                variable.Builder,
                variable.Node,
                historyAccessLevel,
                capabilities,
                provider,
                autoCapture,
                captureOptions,
                historizing);
            return variable;
        }
    }
}
