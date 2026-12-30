// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Opc.Ua;
using Opc.Ua.ISA95.Server.Builders;
using Opc.Ua.ISA95.Server.Hosting;
using Opc.Ua.ISA95.Server.Wot;
using Opc.Ua.ISA95.Wot;
using Opc.Ua.Wot;

namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>
    /// Registers the OPC 10101-6 mapping provider and initial Common model placement.
    /// </summary>
    public static class Isa95WotServerBuilderExtensions
    {
        /// <summary>
        /// Adds the default provider unless the application already supplied one.
        /// </summary>
        public static IServiceCollection AddIsa95WotMapping(this IServiceCollection services)
        {
            if (services == null)
            {
                throw new ArgumentNullException(nameof(services));
            }
            services.TryAddSingleton<IIsa95WotMappingProvider>(provider =>
                new Isa95WotMappingProvider(
                    provider.GetService<IWotNodeResolver>(),
                    currentAssignmentStart: provider.GetService<Isa95CurrentAssignmentStart>()));
            return services;
        }

        /// <summary>
        /// Captures a single initial document set and registers its verified subtree during activation.
        /// The application may dispose the input documents after registration.
        /// </summary>
        public static IIsa95ServerBuilder WithWotMapping(
            this IIsa95ServerBuilder builder,
            string instanceNamespaceUri,
            ArrayOf<Isa95WotSource> sources)
        {
            if (builder == null)
            {
                throw new ArgumentNullException(nameof(builder));
            }
            if (instanceNamespaceUri == null)
            {
                throw new ArgumentNullException(nameof(instanceNamespaceUri));
            }
            ArrayOf<(ByteString Content, Uri? Location)> captured = sources.ConvertAll(
                source => (source.Document.Utf8Json.ToByteString(), source.Location));
            builder.Services.AddIsa95WotMapping().AddSingleton<IIsa95ModelConfigurator>(provider =>
                new Configurator(
                    provider.GetRequiredService<IIsa95WotMappingProvider>(), instanceNamespaceUri, captured));
            return builder;
        }

        private sealed class Configurator(
            IIsa95WotMappingProvider provider,
            string instanceNamespaceUri,
            ArrayOf<(ByteString Content, Uri? Location)> captured) : IIsa95ModelConfigurator
        {
            /// <inheritdoc/>
            public async ValueTask ConfigureAsync(IIsa95ModelBuilder builder, CancellationToken cancellationToken)
            {
                ArrayOf<Isa95WotSource> sources = captured.ConvertAll(
                    entry => new Isa95WotSource(WotDocument.Parse(entry.Content.Memory), entry.Location));
                try
                {
                    Isa95WotMapping mapping = await provider.MapAsync(
                        builder.Context, instanceNamespaceUri, sources, cancellationToken).ConfigureAwait(false);
                    if (mapping.Identities.IsEmpty)
                    {
                        return;
                    }
                    if (builder.Root.FindChild(builder.Context, mapping.Root.BrowseName) != null)
                    {
                        throw new InvalidOperationException("The ISA-95 WoT subtree already exists.");
                    }
                    builder.Root.AddChild(mapping.Root);
                    try
                    {
                        await builder.RegisterAsync(mapping.Root, cancellationToken).ConfigureAwait(false);
                    }
                    catch
                    {
                        builder.Root.RemoveChild(mapping.Root);
                        throw;
                    }
                }
                finally
                {
                    foreach (Isa95WotSource source in sources)
                    {
                        source.Document.Dispose();
                    }
                }
            }
        }
    }
}
