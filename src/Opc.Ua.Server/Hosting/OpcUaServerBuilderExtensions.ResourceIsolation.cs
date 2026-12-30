// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.Extensions.Configuration;
using Opc.Ua;
using Opc.Ua.Server;
using Opc.Ua.Server.Hosting;

namespace Microsoft.Extensions.DependencyInjection
{
    public static partial class OpcUaServerBuilderExtensions
    {
        /// <summary>
        /// Registers an optional custom-handler parking policy, supplementing built-in Publish parking.
        /// Selected requests reserve parked capacity before queuing even if they do not park.
        /// DecoupleHeldPublishRequests remains the global switch for worker decoupling.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// Any of the following is true:
        /// <paramref name="builder"/> compares equal to <see langword="null"/>;
        /// <paramref name="policy"/> compares equal to <see langword="null"/>.
        /// </exception>
        public static IOpcUaServerBuilder WithRequestParking(
            this IOpcUaServerBuilder builder,
            IRequestParkingPolicy policy)
        {
            if (builder == null)
            {
                throw new ArgumentNullException(nameof(builder));
            }
            if (policy == null)
            {
                throw new ArgumentNullException(nameof(policy));
            }
            builder.Services.AddSingleton(policy);
            return builder;
        }

        /// <summary>
        /// Configures server-wide resource isolation without replacing existing rate limiters.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// Any of the following is true:
        /// <paramref name="builder"/> compares equal to <see langword="null"/>;
        /// <paramref name="configure"/> compares equal to <see langword="null"/>.
        /// </exception>
        public static IOpcUaServerBuilder ConfigureResourceIsolation(
            this IOpcUaServerBuilder builder,
            Action<ServerResourceIsolationOptions> configure)
        {
            if (builder == null)
            {
                throw new ArgumentNullException(nameof(builder));
            }
            if (configure == null)
            {
                throw new ArgumentNullException(nameof(configure));
            }
            builder.Services.AddOptions<OpcUaServerOptions>()
                .Configure(options => configure(options.ResourceIsolation));
            return builder;
        }

        /// <summary>
        /// Installs an explicit trusted ingress and verified-owner mapping.
        /// </summary>
        /// <typeparam name="TClassifier">The host's trusted classification implementation.</typeparam>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="builder"/> compares equal to <see langword="null"/>.
        /// </exception>
        public static IOpcUaServerBuilder AddResourceIsolationClassifier<
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TClassifier>(
            this IOpcUaServerBuilder builder)
            where TClassifier : class, IResourceIsolationClassifier
        {
            if (builder == null)
            {
                throw new ArgumentNullException(nameof(builder));
            }
            builder.Services.AddSingleton<IResourceIsolationClassifier, TClassifier>();
            return builder;
        }

        private static void BindResourceIsolationOptions(
            ServerResourceIsolationOptions options,
            IConfiguration section)
        {
            options.Mode = ParseIsolationEnum<ServerResourceIsolationMode>(section, nameof(options.Mode), options.Mode);
            options.MaxTrackedOwners = checked((int)(ReadIsolationLong(section, nameof(options.MaxTrackedOwners)) ??
                options.MaxTrackedOwners));
            options.MaxOwnerKeyLength = checked((int)(ReadIsolationLong(section, nameof(options.MaxOwnerKeyLength)) ??
                options.MaxOwnerKeyLength));
            options.DefaultWeight = checked((int)(ReadIsolationLong(section, nameof(options.DefaultWeight)) ??
                options.DefaultWeight));
            if (section[nameof(options.DefaultOwnerShare)] is { } share)
            {
                if (!double.TryParse(share, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
                {
                    throw new ArgumentException("Resource isolation option DefaultOwnerShare must be a number.");
                }
                options.DefaultOwnerShare = value;
            }
            options.BootstrapReservedBytes = ReadIsolationLong(section, nameof(options.BootstrapReservedBytes));
            options.ReconnectReservedBytes = ReadIsolationLong(section, nameof(options.ReconnectReservedBytes));
            options.MaxRetainedMessageBytes = ReadIsolationLong(section, nameof(options.MaxRetainedMessageBytes));
            if (section[nameof(options.HandshakeTimeout)] is { } timeout)
            {
                options.HandshakeTimeout = TimeSpan.Parse(timeout, CultureInfo.InvariantCulture);
            }
            var stages = new List<ResourceIsolationStageOptions>();
            foreach (IConfigurationSection item in section.GetSection(nameof(options.Stages)).GetChildren())
            {
                stages.Add(new ResourceIsolationStageOptions
                {
                    Stage = ParseIsolationEnum<ResourceIsolationStage>(item, "Stage"),
                    Capacity = ReadIsolationLong(item, "Capacity"),
                    BootstrapReserved = ReadIsolationLong(item, "BootstrapReserved"),
                    ReconnectReserved = ReadIsolationLong(item, "ReconnectReserved"),
                    ControlReserved = ReadIsolationLong(item, "ControlReserved"),
                    OwnerHardLimit = ReadIsolationLong(item, "OwnerHardLimit")
                });
            }
            options.Stages = stages.ToArray();
            var owners = new List<TrustedResourceOwnerOptions>();
            foreach (IConfigurationSection item in section.GetSection(nameof(options.TrustedOwners)).GetChildren())
            {
                var reservations = new List<TrustedResourceReservation>();
                foreach (IConfigurationSection reservation in item.GetSection("Reservations").GetChildren())
                {
                    reservations.Add(new TrustedResourceReservation(
                        ParseIsolationEnum<ResourceIsolationStage>(reservation, "Stage"),
                        ReadIsolationLong(reservation, "Reserved") ??
                        throw new ArgumentException("A trusted reservation requires Reserved."),
                        ReadIsolationLong(reservation, "HardLimit")));
                }
                owners.Add(new TrustedResourceOwnerOptions
                {
                    Key = item["Key"] ?? throw new ArgumentException("A trusted owner requires Key."),
                    Weight = checked((int)(ReadIsolationLong(item, "Weight") ?? 1)),
                    Reservations = reservations.ToArray()
                });
            }
            options.TrustedOwners = owners.ToArray();
        }

        private static long? ReadIsolationLong(IConfiguration section, string name)
        {
            string? text = section[name];
            if (text == null)
            {
                return null;
            }
            if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long value))
            {
                throw new ArgumentException($"Resource isolation option {name} must be an Int64.");
            }
            return value;
        }

        private static TEnum ParseIsolationEnum<TEnum>(
            IConfiguration section,
            string name,
            TEnum? fallback = null)
            where TEnum : struct, Enum
        {
            string? text = section[name];
            if (text == null && fallback.HasValue)
            {
                return fallback.Value;
            }
            if (text == null || !Enum.TryParse(text, true, out TEnum value))
            {
                throw new ArgumentException($"Invalid resource isolation {name}.");
            }
#if NET8_0_OR_GREATER
            bool defined = Enum.IsDefined(value);
#else
            bool defined = Enum.IsDefined(typeof(TEnum), value);
#endif
            if (!defined)
            {
                throw new ArgumentException($"Invalid resource isolation {name}.");
            }
            return value;
        }
    }
}
