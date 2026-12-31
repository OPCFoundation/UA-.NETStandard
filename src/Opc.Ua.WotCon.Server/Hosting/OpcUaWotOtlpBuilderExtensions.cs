// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Opc.Ua;
using Opc.Ua.WotCon.Bindings;
using Opc.Ua.WotCon.Server.Observability;
using Opc.Ua.WotCon.Server.Registry;

namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>
    /// Adds a delivery host to an existing WoT Connectivity registry.
    /// </summary>
    public static class OpcUaWotOtlpBuilderExtensions
    {
        /// <summary>
        /// Registers the isolated delivery runtime. Requires a registry, a WoT endpoint policy
        /// and an explicit <see cref="IWotOtlpPolicy"/>. No document starts an export by itself.
        /// </summary>
        public static IOpcUaBuilder AddWotOtlpDelivery(this IOpcUaBuilder builder, string registryId)
        {
            if (builder is null)
            {
                throw new ArgumentNullException(nameof(builder));
            }
            if (string.IsNullOrWhiteSpace(registryId))
            {
                throw new ArgumentException("An origin registry is required.", nameof(registryId));
            }
            builder.Services.TryAddSingleton(sp => new WotOtlpHost(
                registryId,
                sp.GetRequiredService<IWotRegistryService>(),
                sp.GetRequiredService<IWotOtlpPolicy>(),
                sp.GetRequiredService<WotEndpointPolicy>(),
                sp.GetService<TimeProvider>()));
            builder.Services.AddHostedService(sp => sp.GetRequiredService<WotOtlpHost>());
            return builder;
        }
    }
}
