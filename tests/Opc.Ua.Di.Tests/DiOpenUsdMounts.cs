// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Opc.Ua.OpenUsd;
using Opc.Ua.OpenUsd.Server;
using Opc.Ua.OpenUsd.Tests;
using Opc.Ua.Server;
using Opc.Ua.Server.Hosting;

namespace Opc.Ua.Di.Tests
{
    /// <summary>
    /// Mounts only the embedded assets owned by the selected DI sample fixture.
    /// </summary>
    internal static class DiOpenUsdMounts
    {
        /// <summary>
        /// Initializes the isolated Pump registry.
        /// </summary>
        public static Task<StagedOpenUsdHost> CreatePumpAsync()
        {
            return CreateAsync("pumps", typeof(global::Pumps.PumpNodeManager).Assembly, "Plant.usda", "pump.usda");
        }

        /// <summary>
        /// Initializes the isolated Robot registry.
        /// </summary>
        public static Task<StagedOpenUsdHost> CreateRobotAsync()
        {
            return CreateAsync("robots", typeof(global::Robotics.RobotCell).Assembly,
                "Cell.usda", "robot.usda", "tool.usda");
        }

        /// <summary>
        /// Initializes the isolated Site registry.
        /// </summary>
        public static Task<StagedOpenUsdHost> CreateSiteAsync()
        {
            return CreateAsync("site", typeof(global::SiteComposition.SiteNodeManagerFactory).Assembly, "Site.usda");
        }

        /// <summary>
        /// Registers the caller-owned mount before the sample manager is registered.
        /// </summary>
        public static IOpcUaServerBuilder AddDiOpenUsdMount(
            this IOpcUaServerBuilder builder, StagedOpenUsdHost mount)
        {
            builder.Services.AddSingleton<IOpenUsdHostedStageProvider>(mount);
            return builder.AddNodeManager(mount);
        }

        private static async Task<StagedOpenUsdHost> CreateAsync(
            string scope, Assembly assembly, string root, params string[] layers)
        {
            ServedAsset[] assets = new ServedAsset[layers.Length + 1];
            assets[0] = ReadAsset(assembly, root, OpenUsdAssetKindEnum.RootLayer);
            for (int i = 0; i < layers.Length; i++)
            {
                assets[i + 1] = ReadAsset(assembly, layers[i], OpenUsdAssetKindEnum.Reference);
            }
            var mount = new StagedOpenUsdHost([new HostedStage(root, assets.ToArrayOf())], scope);
            try
            {
                await mount.InitializeAsync().ConfigureAwait(false);
                return mount;
            }
            catch
            {
                await mount.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        private static ServedAsset ReadAsset(Assembly assembly, string name, OpenUsdAssetKindEnum kind)
        {
            using Stream source = assembly.GetManifestResourceStream(name) ??
                throw new InvalidOperationException($"The embedded sample layer '{name}' is missing.");
            using var bytes = new MemoryStream();
            source.CopyTo(bytes);
            return new ServedAsset(name, kind, ByteString.From(bytes.ToArray()));
        }
    }
}
