// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using NUnit.Framework;
using Opc.Ua.AI.Inference;
using Opc.Ua.AI.Server;
using Opc.Ua.AI.Server.Hosting;
using Opc.Ua.Server;
using Opc.Ua.Server.Fluent;
using Opc.Ua.Server.Hosting;

namespace Opc.Ua.AI.Tests
{
    /// <summary>
    /// Tests for the AI hosting extensions on <see cref="IOpcUaServerBuilder"/>.
    /// </summary>
    [TestFixture]
    [Category("AI")]
    [Category("Hosting")]
    public sealed class AIHostingTests
    {
        [Test]
        public void AddAIThrowsOnNullBuilder()
        {
            Assert.Throws<ArgumentNullException>(() =>
                OpcUaServerAIBuilderExtensions.AddAI(null!));
        }

        [Test]
        public void AddAIRegistersNodeManagerFactoryAndOptions()
        {
            IServiceCollection services = new ServiceCollection();
            services.AddSingleton<IChatClientFactory>(new StubChatClientFactory());

            services.AddOpcUa()
                .AddServer(o => o.ApplicationName = "test")
                .AddAI(
                    ai => ai.PrimaryDeploymentId = "configured",
                    backend =>
                    {
                        backend.Site = InferenceSite.EdgeOffServer;
                        AIServerTestHarness.AddTestModel(backend);
                    },
                    fallback => fallback.Enabled = false);

            using ServiceProvider provider = services.BuildServiceProvider();
            AINodeManagerFactory factory = provider.GetRequiredService<AINodeManagerFactory>();
            AIOptions aiOptions = provider.GetRequiredService<IOptions<AIOptions>>().Value;
            InferenceBackendOptions backendOptions =
                provider.GetRequiredService<IOptions<InferenceBackendOptions>>().Value;
            var registrations = provider.GetServices<OpcUaServerNodeManagerRegistration>();

            Assert.Multiple(() =>
            {
                Assert.That(factory, Is.Not.Null);
                Assert.That(aiOptions.PrimaryDeploymentId, Is.EqualTo("configured"));
                Assert.That(backendOptions.Site, Is.EqualTo(InferenceSite.EdgeOffServer));
                Assert.That(registrations.Any(r => r.AsyncFactory is AINodeManagerFactory), Is.True);
            });
        }

        [Test]
        public void AddAIDefaultsToChatClientBackend()
        {
            IServiceCollection services = new ServiceCollection();
            var factory = new StubChatClientFactory();
            services.AddSingleton<IChatClientFactory>(factory);

            services.AddOpcUa()
                .AddServer(o => o.ApplicationName = "test")
                .AddAI(configureBackend: options => AIServerTestHarness.AddTestModel(options));

            using ServiceProvider provider = services.BuildServiceProvider();
            AIServiceDefinition definition = provider.GetRequiredService<AIServiceDefinition>();

            Assert.Multiple(() =>
            {
                Assert.That(definition.Primary.Provider, Is.TypeOf<ChatClientInferenceBackend>());
                Assert.That(definition.Fallback, Is.Null);
                Assert.That(factory.CreatedNames, Does.Contain(string.Empty));
                Assert.That(factory.CreatedNames, Has.Count.EqualTo(1));
            });
        }

        [Test]
        public void AddAIRegistersRestBackendWhenConfigured()
        {
            IServiceCollection services = new ServiceCollection();

            services.AddOpcUa()
                .AddServer(o => o.ApplicationName = "test")
                .AddAI(
                    configureBackend: options =>
                    {
                        options.Kind = InferenceBackendKind.RestChatCompletions;
                        options.Authentication = BackendAuthentication.Anonymous;
                        AIServerTestHarness.AddTestModel(options);
                    },
                    configureFallbackBackend: options => options.Enabled = false);

            using ServiceProvider provider = services.BuildServiceProvider();
            AIServiceDefinition definition = provider.GetRequiredService<AIServiceDefinition>();
            Assert.That(definition.Primary.Provider, Is.TypeOf<RestChatCompletionsBackend>());
        }

        [Test]
        public void AddAICreatesFallbackFromNamedOptions()
        {
            IServiceCollection services = new ServiceCollection();
            var factory = new StubChatClientFactory();
            services.AddSingleton<IChatClientFactory>(factory);

            services.AddOpcUa()
                .AddServer(o => o.ApplicationName = "test")
                .AddAI(
                    configureBackend: options => AIServerTestHarness.AddTestModel(options, "primary-model"),
                    configureFallbackBackend: options =>
                    {
                        options.Enabled = true;
                        options.Site = InferenceSite.OnServer;
                        AIServerTestHarness.AddTestModel(options, "fallback-model");
                    });

            using ServiceProvider provider = services.BuildServiceProvider();
            AIServiceDefinition definition = provider.GetRequiredService<AIServiceDefinition>();
            InferenceBackendOptions fallbackOptions = provider
                .GetRequiredService<IOptionsMonitor<InferenceBackendOptions>>()
                .Get(AINodeManagerFactory.FallbackOptionsName);

            Assert.Multiple(() =>
            {
                Assert.That(definition.Fallback?.Provider, Is.TypeOf<ChatClientInferenceBackend>());
                Assert.That(definition.Fallback?.Model.Name, Is.EqualTo("fallback-model"));
                Assert.That(fallbackOptions.Site, Is.EqualTo(InferenceSite.OnServer));
                Assert.That(factory.CreatedNames, Does.Contain(AINodeManagerFactory.FallbackOptionsName));
            });
        }

        [Test]
        public void AddAIRequiresChatClientFactoryForDefaultBackend()
        {
            IServiceCollection services = new ServiceCollection();

            services.AddOpcUa()
                .AddServer(o => o.ApplicationName = "test")
                .AddAI(configureBackend: options => AIServerTestHarness.AddTestModel(options));

            using ServiceProvider provider = services.BuildServiceProvider();

            InvalidOperationException error = Assert.Throws<InvalidOperationException>(() =>
                provider.GetRequiredService<AINodeManagerFactory>())!;
            Assert.That(error.Message, Does.Contain("No chat client provider"));
        }

        [Test]
        public async Task DirectAndInjectedDefinitionsPublishTheSameFrozenBindingAsync()
        {
            var actor = new FakeInferenceBackend("local");
            var options = new AIOptions { PrimaryDeploymentId = "admitted", EnableFallback = false };
            byte[] digest = [1, 2, 3];
            string[] declaredCapabilities = ["chat"];
            var backend = new InferenceBackendOptions { MaxInlinePayloadSize = 128 };
            backend.Models.Add(new BackendModel
            {
                Publisher = "test",
                Name = "admitted-model",
                Version = "2",
                Digest = digest,
                DigestAlgorithm = "SHA-256",
                Capabilities = declaredCapabilities
            });
            using var definition = new AIServiceDefinition(new InferenceBackends(actor), options, backend);
            options.PrimaryDeploymentId = "changed";
            backend.MaxInlinePayloadSize = 1;
            backend.Models.Clear();
            digest[0] = 9;
            declaredCapabilities[0] = "changed";

            IServiceCollection services = new ServiceCollection().AddSingleton(definition);
            services.AddOpcUa().AddServer(o => o.ApplicationName = "test").AddAI();
            using ServiceProvider provider = services.BuildServiceProvider();
            using AINodeManager direct = await AIServerTestHarness.CreateAsync(definition).ConfigureAwait(false);
            using AINodeManager hosted = await CreateHostedManagerAsync(provider).ConfigureAwait(false);

            Assert.That(provider.GetRequiredService<AIServiceDefinition>(), Is.SameAs(definition));
            Assert.That(definition.Primary.Provider, Is.SameAs(actor));
            AssertDeployment(direct, "admitted", 128);
            AssertDeployment(hosted, "admitted", 128);
            Assert.That(definition.Primary.Model.Name, Is.EqualTo("admitted-model"));
            Assert.That(definition.Primary.Model.Digest.ToArray(), Is.EqualTo(new byte[] { 1, 2, 3 }));
            Assert.That(definition.Primary.Model.Capabilities, Is.EqualTo(s_boundCapabilities));

            var unknown = new NodeId("unbound", 0);
            InvokeMethodStateResult refused = await InvokeAsync(hosted, unknown).ConfigureAwait(false);
            Assert.That(
                (StatusCode)refused.ServiceResult.StatusCode,
                Is.EqualTo((StatusCode)StatusCodes.BadNodeIdUnknown));
            Assert.That(actor.Requests, Is.Empty);

            await InvokeAsync(direct, direct.PrimaryDeploymentId).ConfigureAwait(false);
            await InvokeAsync(hosted, hosted.PrimaryDeploymentId).ConfigureAwait(false);
            Assert.That(actor.Requests.Select(request => request.Model), Is.EqualTo(s_boundDispatches));
        }

        [Test]
        public async Task FluentFactoryDoesNotRereadOptionsAfterProviderAdmissionAsync()
        {
            IServiceCollection services = new ServiceCollection();
            var actorFactory = new StubChatClientFactory();
            services.AddSingleton<IChatClientFactory>(actorFactory);
            services.AddOpcUa().AddServer(o => o.ApplicationName = "test").AddAI(
                options => options.PrimaryDeploymentId = "configured",
                backend =>
                {
                    backend.MaxInlinePayloadSize = 256;
                    AIServerTestHarness.AddTestModel(backend);
                });
            using ServiceProvider provider = services.BuildServiceProvider();
            AIServiceDefinition definition = provider.GetRequiredService<AIServiceDefinition>();
            provider.GetRequiredService<IOptions<AIOptions>>().Value.PrimaryDeploymentId = "changed";
            InferenceBackendOptions publishedOptions = provider
                .GetRequiredService<IOptionsMonitor<InferenceBackendOptions>>().CurrentValue;
            publishedOptions.MaxInlinePayloadSize = 1;
            publishedOptions.Models.Clear();

            using AINodeManager first = await CreateHostedManagerAsync(provider).ConfigureAwait(false);
            using AINodeManager second = await CreateHostedManagerAsync(provider).ConfigureAwait(false);

            AssertDeployment(first, "configured", 256);
            AssertDeployment(second, "configured", 256);
            Assert.That(definition.Primary.Model.Name, Is.EqualTo("test-model"));
            Assert.That(actorFactory.CreatedNames, Has.Count.EqualTo(1));
        }

        [Test]
        public void HostedAdmissionRejectsMissingModelBeforeCreatingActor()
        {
            IServiceCollection services = new ServiceCollection();
            var factory = new StubChatClientFactory();
            services.AddSingleton<IChatClientFactory>(factory);
            services.AddOpcUa().AddServer(o => o.ApplicationName = "test").AddAI();
            using ServiceProvider provider = services.BuildServiceProvider();

            InvalidOperationException error = Assert.Throws<InvalidOperationException>(() =>
                provider.GetRequiredService<AINodeManagerFactory>())!;
            Assert.That(error.Message, Does.Contain("configured model"));
            Assert.That(factory.CreatedNames, Is.Empty);
        }

        [Test]
        public async Task HostedOptionsAdmitTheApplicationProviderWithoutAChatClientFactoryAsync()
        {
            var actor = new FakeInferenceBackend("local");
            IServiceCollection services = new ServiceCollection().AddSingleton(new InferenceBackends(actor));
            services.AddOpcUa().AddServer(o => o.ApplicationName = "test").AddAI(
                options => options.PrimaryDeploymentId = "app-provider",
                backend =>
                {
                    backend.MaxInlinePayloadSize = 512;
                    AIServerTestHarness.AddTestModel(backend);
                });
            using ServiceProvider provider = services.BuildServiceProvider();
            using AINodeManager manager = await CreateHostedManagerAsync(provider).ConfigureAwait(false);

            AssertDeployment(manager, "app-provider", 512);
            Assert.That(provider.GetRequiredService<AIServiceDefinition>().Primary.Provider, Is.SameAs(actor));
        }

        [Test]
        public void HostedAdmissionDisposesCreatedProviderWhenFallbackIsUnavailable()
        {
            IServiceCollection services = new ServiceCollection();
            var factory = new StubChatClientFactory();
            services.AddSingleton<IChatClientFactory>(factory);
            services.AddOpcUa().AddServer(o => o.ApplicationName = "test").AddAI(
                configureBackend: backend => AIServerTestHarness.AddTestModel(backend),
                configureFallbackBackend: fallback => fallback.Enabled = true);
            using ServiceProvider provider = services.BuildServiceProvider();

            Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<AINodeManagerFactory>());
            Assert.That(factory.CreatedNames, Is.EqualTo(new[] { string.Empty }));
            factory.CreatedClients.Single().Verify(client => client.Dispose(), Times.Once);
        }

        [TestCase("missing-provider", "No inference provider")]
        [TestCase("duplicate-deployment", "must be distinct")]
        [TestCase("shared-provider", "must not reuse")]
        [TestCase("wrong-site", "site does not match")]
        public void DirectAdmissionRejectsConflictingBindings(string invalid, string diagnostic)
        {
            var actor = new FakeInferenceBackend("primary");
            var secondary = new FakeInferenceBackend("fallback");
            var options = new AIOptions();
            var primaryOptions = new InferenceBackendOptions();
            var fallbackOptions = new InferenceBackendOptions();
            AIServerTestHarness.AddTestModel(primaryOptions, "primary-model");
            AIServerTestHarness.AddTestModel(fallbackOptions, "fallback-model");
            if (invalid == "duplicate-deployment")
            {
                options.FallbackDeploymentId = options.PrimaryDeploymentId;
            }
            if (invalid == "wrong-site")
            {
                fallbackOptions.Site = InferenceSite.Cloud;
                fallbackOptions.EgressPermitted = true;
            }
            IInferenceBackend? fallback = invalid switch
            {
                "missing-provider" => null,
                "shared-provider" => actor,
                _ => secondary
            };

            InvalidOperationException error = Assert.Throws<InvalidOperationException>(() =>
            {
                using var definition = new AIServiceDefinition(
                    new InferenceBackends(actor, fallback), options, primaryOptions, fallbackOptions);
            })!;
            Assert.That(error.Message, Does.Contain(diagnostic));
            Assert.That(actor.Requests, Is.Empty);
            Assert.That(secondary.Requests, Is.Empty);
        }

        [Test]
        public async Task CapabilitiesDescribeOnlyTheBoundModelAndAvailableMethodsAsync()
        {
            var actor = new FakeInferenceBackend("local") { Site = InferenceSite.EdgeOffServer };
            var backend = new InferenceBackendOptions
            {
                MaxInlinePayloadSize = 0,
                Site = InferenceSite.EdgeOffServer
            };
            AIServerTestHarness.AddTestModel(backend);
            actor.Models.Add(backend.Models[0] with { Capabilities = ["chat", "inline-payload"] });
            actor.Models.Add(backend.Models[0] with { Version = "2", Capabilities = ["embeddings"] });
            using var definition = new AIServiceDefinition(new InferenceBackends(actor), new AIOptions(), backend);
            using AINodeManager manager = await AIServerTestHarness.CreateAsync(definition).ConfigureAwait(false);
            var deployment = manager.FindPredefinedNode<DeploymentState>(manager.PrimaryDeploymentId);
            GetCapabilitiesMethodState method = deployment.GetCapabilities!;

            var context = new NodeCallbackContext(manager.SystemContext, CancellationToken.None);
            GetCapabilitiesMethodStateResult result = await method.OnCall!(
                context, method, deployment.NodeId).ConfigureAwait(false);
            Dictionary<string, bool> capabilities =
                result.Capabilities.ToList().ToDictionary(item => item.Name!, item => item.Supported);
            GetCapabilitiesMethodStateResult denied = await method.OnCall!(
                context, method, new NodeId("unbound", 0)).ConfigureAwait(false);
            actor.Reachable = false;
            GetCapabilitiesMethodStateResult unreachable = await method.OnCall!(
                context, method, deployment.NodeId).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(deployment.Invoke, Is.Null);
                Assert.That(deployment.InvokeAsync, Is.Null);
                Assert.That(deployment.InferenceLocation!.Value, Is.EqualTo(InferenceLocationEnum.EdgeOffServer));
                Assert.That(manager.FallbackDeploymentId.IsNull, Is.True);
                Assert.That(capabilities["chat"], Is.True);
                Assert.That(capabilities["inline-payload"], Is.False);
                Assert.That(capabilities["async-inference"], Is.False);
                Assert.That(capabilities["chunked-transfer"], Is.True);
                Assert.That(capabilities.ContainsKey("embeddings"), Is.False);
                Assert.That(unreachable.Capabilities.ToList().Any(item => item.Name == "chat"), Is.False);
                Assert.That(
                    (StatusCode)denied.ServiceResult.StatusCode,
                    Is.EqualTo((StatusCode)StatusCodes.BadNodeIdUnknown));
                Assert.That(actor.Requests, Is.Empty);
            });
        }

        private static async Task<AINodeManager> CreateHostedManagerAsync(ServiceProvider provider)
        {
            OpcUaServerNodeManagerRegistration registration = provider.GetServices<OpcUaServerNodeManagerRegistration>()
                .Single(item => item.AsyncFactory is AINodeManagerFactory);
            Mock<IServerInternal> server = AIServerTestHarness.CreateServer();
            var manager = (AINodeManager)await registration.AsyncFactory!
                .CreateAsync(server.Object.AsNodeProviderContext(), null!).ConfigureAwait(false);
            await manager.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            return manager;
        }

        private static void AssertDeployment(AINodeManager manager, string id, uint inlineLimit)
        {
            var deployment = manager.FindPredefinedNode<DeploymentState>(manager.PrimaryDeploymentId);
            Assert.Multiple(() =>
            {
                Assert.That(deployment.DeploymentId!.Value, Is.EqualTo(id));
                Assert.That(deployment.MaxInlinePayloadSize!.Value, Is.EqualTo(inlineLimit));
                Assert.That(deployment.Invoke?.OnCall, Is.Not.Null);
                Assert.That(manager.FallbackDeploymentId.IsNull, Is.True);
            });
        }

        private static ValueTask<InvokeMethodStateResult> InvokeAsync(AINodeManager manager, NodeId objectId)
        {
            var deployment = manager.FindPredefinedNode<DeploymentState>(manager.PrimaryDeploymentId);
            InvokeMethodState method = deployment.Invoke!;
            return method.OnCall!(
                new NodeCallbackContext(manager.SystemContext, CancellationToken.None),
                method,
                objectId,
                ByteString.Empty,
                string.Empty,
                "application/json",
                [],
                1000);
        }

        private static readonly string[] s_boundCapabilities = ["chat"];
        private static readonly string[] s_boundDispatches = ["admitted-model", "admitted-model"];

        private sealed class StubChatClientFactory : IChatClientFactory
        {
            public List<string> CreatedNames { get; } = [];

            public List<Mock<IChatClient>> CreatedClients { get; } = [];

            public IChatClient CreateChatClient(
                string backendName,
                InferenceBackendOptions options)
            {
                CreatedNames.Add(backendName);
                var client = new Mock<IChatClient>();
                CreatedClients.Add(client);
                return client.Object;
            }
        }
    }
}
