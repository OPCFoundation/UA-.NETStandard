// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.Fluent;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests.Fluent
{
    /// <summary>
    /// Verifies the single <see cref="MethodState.OnCall"/> binding across all built-in
    /// node-builder families.
    /// </summary>
    [TestFixture]
    [Parallelizable]
    public sealed class MethodCallBuilderTests
    {
        /// <summary>
        /// Verifies that the first <c>OnCall</c> binds the handler and a second one is
        /// rejected without replacing the first.
        /// </summary>
        /// <param name="family">The public builder entry point exercised by this case.</param>
        [Test]
        public void BuiltInBuildersRejectASecondOnCall(
            [Values("predefined", "instance", "reference-child", "resolved")] string family)
        {
            var root = new BaseObjectState(null)
            {
                NodeId = new NodeId("Root", kNamespace),
                BrowseName = new QualifiedName("Root", kNamespace)
            };
            INodeBuilder<MethodState> builder = CreateBuilder(family, root);
            MethodCallHandler first = s_handler;
            MethodCallHandler second = static (_, _) => new ValueTask<ServiceResult>(ServiceResult.Good);

            Assert.That(builder.OnCall(first), Is.SameAs(builder));
            ServiceResultException? error = Assert.Throws<ServiceResultException>(() => builder.OnCall(second));

            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadConfigurationError));
            Assert.That(builder.Node.OnCall, Is.SameAs(first));
        }

        /// <summary>
        /// Verifies that a handler completing the call with a full
        /// <see cref="MethodInvocationResult"/> reports its outputs and input results.
        /// </summary>
        [Test]
        public async Task OnCallCompleteAppliesOutputsAndInputResultsAsync()
        {
            var root = new BaseObjectState(null)
            {
                NodeId = new NodeId("Root", kNamespace),
                BrowseName = new QualifiedName("Root", kNamespace)
            };
            INodeBuilder<MethodState> builder = CreateBuilder("predefined", root);
            MethodState method = builder.Node;
            method.InputArguments = CreateArguments(method, BrowseNames.InputArguments, "In");
            method.OutputArguments = CreateArguments(method, BrowseNames.OutputArguments, "Out");
            builder.OnCall((_, call) => new ValueTask<ServiceResult>(call.Complete(
                new MethodInvocationResult(
                    new ServiceResult(StatusCodes.UncertainNotAllNodesAvailable),
                    [Variant.From(call.InputArguments[0].GetInt32() + 1)],
                    [new ServiceResult(StatusCodes.GoodClamped)]))));

            var argumentErrors = new List<ServiceResult>();
            var outputs = new List<Variant>();
            ServiceResult result = await method.CallAsync(
                CreateContext(), root.NodeId, [Variant.From(41)], argumentErrors, outputs).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.UncertainNotAllNodesAvailable));
            Assert.That(outputs, Has.Count.EqualTo(1));
            Assert.That(outputs[0].GetInt32(), Is.EqualTo(42));
            Assert.That(argumentErrors, Has.Count.EqualTo(1));
            Assert.That(argumentErrors[0].StatusCode, Is.EqualTo(StatusCodes.GoodClamped));
        }

        /// <summary>
        /// Verifies that every builder family binds a synchronous handler, which
        /// sets the outputs, and rejects a second binding.
        /// </summary>
        /// <param name="family">The public builder entry point exercised by this case.</param>
        [Test]
        public async Task BuiltInBuildersBindASynchronousOnCallAsync(
            [Values("predefined", "instance", "reference-child", "resolved")] string family)
        {
            var root = new BaseObjectState(null)
            {
                NodeId = new NodeId("Root", kNamespace),
                BrowseName = new QualifiedName("Root", kNamespace)
            };
            INodeBuilder<MethodState> builder = CreateBuilder(family, root);
            MethodState method = builder.Node;
            method.InputArguments = CreateArguments(method, BrowseNames.InputArguments, "In");
            method.OutputArguments = CreateArguments(method, BrowseNames.OutputArguments, "Out");

            Assert.That(builder.OnCall(static (_, call) =>
            {
                call.OutputArguments[0] = Variant.From(call.InputArguments[0].GetInt32() * 2);
                return ServiceResult.Good;
            }), Is.SameAs(builder));
            ServiceResultException? error = Assert.Throws<ServiceResultException>(
                () => builder.OnCall(static (_, _) => ServiceResult.Good));

            var argumentErrors = new List<ServiceResult>();
            var outputs = new List<Variant>();
            ServiceResult result = await method.CallAsync(
                CreateContext(), root.NodeId, [Variant.From(21)], argumentErrors, outputs).ConfigureAwait(false);

            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadConfigurationError));
            Assert.That(ServiceResult.IsGood(result), Is.True);
            Assert.That(outputs, Has.Count.EqualTo(1));
            Assert.That(outputs[0].GetInt32(), Is.EqualTo(42));
        }

        private static PropertyState<ArrayOf<Argument>> CreateArguments(
            MethodState method,
            string browseName,
            string argumentName)
        {
            return new PropertyState<ArrayOf<Argument>>.Implementation<StructureBuilder<Argument>>(method)
            {
                NodeId = new NodeId(method.BrowseName.Name + browseName, kNamespace),
                BrowseName = new QualifiedName(browseName),
                DataType = DataTypeIds.Argument,
                ValueRank = ValueRanks.OneDimension,
                Value =
                [
                    new Argument
                    {
                        Name = argumentName,
                        DataType = DataTypeIds.Int32,
                        ValueRank = ValueRanks.Scalar
                    }
                ]
            };
        }

        private static SystemContext CreateContext()
        {
            var namespaces = new NamespaceTable();
            return new SystemContext(NUnitTelemetryContext.Create())
            {
                NamespaceUris = namespaces,
                TypeTable = new TypeTable(namespaces)
            };
        }

        /// <summary>
        /// Creates each built-in builder through its public entry point.
        /// </summary>
        /// <param name="family">The public entry point to use.</param>
        /// <param name="root">The owning root of the authored method's node graph.</param>
        /// <exception cref="ArgumentOutOfRangeException">The family is not a supported test case.</exception>
        private static INodeBuilder<MethodState> CreateBuilder(string family, BaseObjectState root)
        {
            SystemContext context = CreateContext();
            var manager = new NodeManagerBuilder(
                context, FluentTestNodeManager.Create(kNamespace), kNamespace,
                _ => root, id => id == root.NodeId ? root : null!, _ => []);
            INodeBuilder parent = manager.Node(root.NodeId);
            if (family == "instance")
            {
                return parent.CreateInstance(
                    new QualifiedName("Run", kNamespace), static owner => new MethodState(owner)).AsNode();
            }
            if (family == "reference-child")
            {
                INodeBuilder<BaseObjectState> group = parent.AddObject("Group");
                var method = new MethodState(group.Node)
                {
                    NodeId = new NodeId("Run", kNamespace),
                    BrowseName = new QualifiedName("Run", kNamespace)
                };
                group.Node.AddChild(method);
                return group.Child<MethodState>(method.BrowseName);
            }
            var resolved = new MethodState(root)
            {
                NodeId = new NodeId("Run", kNamespace),
                BrowseName = new QualifiedName("Run", kNamespace),
                Executable = true,
                UserExecutable = true
            };
            root.AddChild(resolved);
            if (family == "predefined")
            {
                return manager.Node(resolved);
            }
            if (family == "resolved")
            {
                var facade = new Mock<INodeManagerBuilder>();
                facade.SetupGet(value => value.Context).Returns(context);
                facade.SetupGet(value => value.NodeManager).Returns(manager.NodeManager);
                facade.SetupGet(value => value.DefaultNamespaceIndex).Returns(kNamespace);
                return facade.Object.Node(resolved);
            }
            throw new ArgumentOutOfRangeException(nameof(family));
        }

        /// <summary>The namespace used for the authored node graph.</summary>
        private const ushort kNamespace = 2;

        /// <summary>The handler used to verify preserved registration identity.</summary>
        private static readonly MethodCallHandler s_handler =
            static (_, _) => new ValueTask<ServiceResult>(ServiceResult.Good);
    }
}
