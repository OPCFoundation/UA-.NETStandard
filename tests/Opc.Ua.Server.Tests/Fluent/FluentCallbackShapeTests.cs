// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Server.Fluent;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests.Fluent
{
    /// <summary>
    /// Binds every fluent callback shape with an implicitly typed lambda or a method
    /// group, without a cast or an explicitly typed parameter, and checks that each
    /// shape reaches its handler. A shape that became ambiguous fails to compile.
    /// </summary>
    [TestFixture]
    [Parallelizable]
    public sealed class FluentCallbackShapeTests
    {
        private static readonly int[] s_initial = [1, 2, 3];
        private static readonly int[] s_written = [9];
        private static readonly int[] s_merged = [1, 9, 3];

        [Test]
        public async Task ReadShapesBindWithoutCastsAsync()
        {
            Fixture fixture = new();

            fixture.Node("SimpleSync").OnRead((context, node, ref value) =>
            {
                value = Variant.From(1);
                return ServiceResult.Good;
            });
            fixture.Node("FullSync").OnRead(
                (context, node, indexRange, dataEncoding, ref value, ref statusCode, ref timestamp) =>
                {
                    value = Variant.From(2);
                    statusCode = StatusCodes.UncertainLastUsableValue;
                    return ServiceResult.Good;
                });
            fixture.Node("SimpleAsync").OnRead(async (context, node, ct) =>
            {
                await Task.Yield();
                return new AttributeSimpleReadResult(ServiceResult.Good, Variant.From(3));
            });
            fixture.Node("FullAsync").OnRead((context, node, indexRange, dataEncoding, ct) =>
                new ValueTask<AttributeReadResult>(new AttributeReadResult(
                    ServiceResult.Good, Variant.From(4), StatusCodes.Good, DateTimeUtc.MinValue)));
            fixture.Node("Master").OnRead((context, node, request) =>
                new ValueTask<ValueReadResult>(new ValueReadResult(Variant.From(5))));
            fixture.Node("MethodGroup").OnRead(ReadSix);

            Assert.That((await fixture.ReadAsync("SimpleSync").ConfigureAwait(false)).WrappedValue.GetInt32(), Is.EqualTo(1));
            DataValue full = await fixture.ReadAsync("FullSync").ConfigureAwait(false);
            Assert.That(full.WrappedValue.GetInt32(), Is.EqualTo(2));
            Assert.That(full.StatusCode, Is.EqualTo(StatusCodes.UncertainLastUsableValue));
            Assert.That((await fixture.ReadAsync("SimpleAsync").ConfigureAwait(false)).WrappedValue.GetInt32(), Is.EqualTo(3));
            Assert.That((await fixture.ReadAsync("FullAsync").ConfigureAwait(false)).WrappedValue.GetInt32(), Is.EqualTo(4));
            Assert.That((await fixture.ReadAsync("Master").ConfigureAwait(false)).WrappedValue.GetInt32(), Is.EqualTo(5));
            Assert.That((await fixture.ReadAsync("MethodGroup").ConfigureAwait(false)).WrappedValue.GetInt32(), Is.EqualTo(6));
        }

        [Test]
        public async Task WriteShapesBindWithoutCastsAsync()
        {
            Fixture fixture = new();
            var written = new Dictionary<string, Variant>();

            fixture.Node("SimpleSync").OnWrite((context, node, ref value) =>
            {
                written["SimpleSync"] = value;
                return ServiceResult.Good;
            });
            fixture.Node("FullSync").OnWrite(
                (context, node, indexRange, dataEncoding, ref value, ref statusCode, ref timestamp) =>
                {
                    written["FullSync"] = value;
                    return ServiceResult.Good;
                });
            fixture.Node("SimpleAsync").OnWrite(async (context, node, value, ct) =>
            {
                await Task.Yield();
                written["SimpleAsync"] = value;
                return new AttributeWriteResult(ServiceResult.Good);
            });
            fixture.Node("FullAsync").OnWrite((context, node, indexRange, value, ct) =>
            {
                written["FullAsync"] = value;
                return new ValueTask<AttributeWriteResult>(new AttributeWriteResult(ServiceResult.Good));
            });
            fixture.Node("Master").OnWrite((context, node, request) =>
            {
                written["Master"] = request.Value;
                return new ValueTask<AttributeWriteResult>(new AttributeWriteResult(ServiceResult.Good));
            });
            fixture.Node("MethodGroup").OnWrite(WriteRejectsNegative);

            foreach (string name in new[] { "SimpleSync", "FullSync", "SimpleAsync", "FullAsync", "Master" })
            {
                ServiceResult result = await fixture.WriteAsync(name, Variant.From(7)).ConfigureAwait(false);
                Assert.That(ServiceResult.IsGood(result), Is.True, name);
                Assert.That(written[name].GetInt32(), Is.EqualTo(7), name);
                Assert.That((await fixture.ReadAsync(name).ConfigureAwait(false)).WrappedValue.GetInt32(), Is.EqualTo(7), name);
            }
            Assert.That(
                (await fixture.WriteAsync("MethodGroup", Variant.From(-1)).ConfigureAwait(false)).StatusCode,
                Is.EqualTo(StatusCodes.BadOutOfRange));
        }

        [Test]
        public async Task CallShapesBindWithoutCastsAsync()
        {
            Fixture fixture = new();

            fixture.Method("Sync2").OnCall((context, method, objectId, inputArguments, outputArguments) =>
            {
                outputArguments[0] = Variant.From(inputArguments[0].GetInt32() + 1);
                return ServiceResult.Good;
            });
            fixture.Method("Async2").OnCall(async (context, method, objectId, inputArguments, outputArguments, ct) =>
            {
                await Task.Yield();
                outputArguments[0] = Variant.From(inputArguments[0].GetInt32() + 2);
                return ServiceResult.Good;
            });
            fixture.Method("Sync").OnCall((context, call) =>
            {
                call.OutputArguments[0] = Variant.From(call.InputArguments[0].GetInt32() + 3);
                return ServiceResult.Good;
            });
            fixture.Method("Master").OnCall(async (context, call) =>
            {
                await Task.Yield();
                call.OutputArguments[0] = Variant.From(call.InputArguments[0].GetInt32() + 4);
                return ServiceResult.Good;
            });
            fixture.Method("WithResult").OnCallWithResult((context, method, objectId, inputArguments, ct) =>
                new ValueTask<MethodInvocationResult>(new MethodInvocationResult(
                    ServiceResult.Good, [Variant.From(inputArguments[0].GetInt32() + 5)], [])));
            fixture.Method("MethodGroup").OnCall(AddSix);

            int offset = 0;
            foreach (string name in new[] { "Sync2", "Async2", "Sync", "Master", "WithResult", "MethodGroup" })
            {
                offset++;
                (ServiceResult result, List<Variant> outputs) = await fixture.CallAsync(name, 10).ConfigureAwait(false);
                Assert.That(ServiceResult.IsGood(result), Is.True, name);
                Assert.That(outputs[0].GetInt32(), Is.EqualTo(10 + offset), name);
            }
        }

        [Test]
        public async Task TypedVariableShapesBindWithoutCastsAsync()
        {
            Fixture fixture = new();
            int set = 0;

            fixture.Node("Getter").AsVariable<int>().OnRead(() => 1);
            fixture.Node("ContextGetter").AsVariable<int>().OnRead(context => context.NamespaceUris == null ? 0 : 2);
            fixture.Node("AsyncGetter").AsVariable<int>().OnRead(async ct =>
            {
                await Task.Yield();
                return 3;
            });
            fixture.Node("AsyncContextGetter").AsVariable<int>().OnRead((context, ct) => new ValueTask<int>(4));
            fixture.Node("Setter").AsVariable<int>().OnWrite(value => set += value);
            fixture.Node("ContextSetter").AsVariable<int>().OnWrite((context, value) => set += value);
            fixture.Node("AsyncSetter").AsVariable<int>().OnWrite((value, ct) =>
            {
                set += value;
                return default;
            });
            fixture.Node("AsyncContextSetter").AsVariable<int>().OnWrite(async (context, value, ct) =>
            {
                await Task.Yield();
                set += value;
            });

            Assert.That((await fixture.ReadAsync("Getter").ConfigureAwait(false)).WrappedValue.GetInt32(), Is.EqualTo(1));
            Assert.That((await fixture.ReadAsync("ContextGetter").ConfigureAwait(false)).WrappedValue.GetInt32(), Is.EqualTo(2));
            Assert.That((await fixture.ReadAsync("AsyncGetter").ConfigureAwait(false)).WrappedValue.GetInt32(), Is.EqualTo(3));
            Assert.That((await fixture.ReadAsync("AsyncContextGetter").ConfigureAwait(false)).WrappedValue.GetInt32(), Is.EqualTo(4));
            foreach (string name in new[] { "Setter", "ContextSetter", "AsyncSetter", "AsyncContextSetter" })
            {
                Assert.That(ServiceResult.IsGood(
                    await fixture.WriteAsync(name, Variant.From(1)).ConfigureAwait(false)), Is.True, name);
            }
            Assert.That(set, Is.EqualTo(4));
        }

        [Test]
        public async Task FullWriteShapesReceiveIndexRangeWritesAsync()
        {
            Fixture fixture = new();
            NumericRange seen = NumericRange.Null;
            fixture.Node("Array", array: true).OnWrite(
                (context, node, indexRange, dataEncoding, ref value, ref statusCode, ref timestamp) =>
                {
                    seen = indexRange;
                    return ServiceResult.Good;
                });

            ServiceResult result = await fixture.WriteAsync(
                "Array", Variant.From(s_written), NumericRange.Parse("1")).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(result), Is.True);
            Assert.That(seen.IsNull, Is.False);
            Assert.That((await fixture.ReadAsync("Array").ConfigureAwait(false)).WrappedValue.GetInt32Array(),
                Is.EqualTo(s_merged));
        }

        private static ServiceResult ReadSix(ISystemContext context, NodeState node, ref Variant value)
        {
            value = Variant.From(6);
            return ServiceResult.Good;
        }

        private static ServiceResult WriteRejectsNegative(ISystemContext context, NodeState node, ref Variant value)
        {
            return value.GetInt32() < 0 ? StatusCodes.BadOutOfRange : ServiceResult.Good;
        }

        private static ServiceResult AddSix(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            ArrayOf<Variant> inputArguments,
            List<Variant> outputArguments)
        {
            outputArguments[0] = Variant.From(inputArguments[0].GetInt32() + 6);
            return ServiceResult.Good;
        }

        /// <summary>
        /// A manager builder over an object with variables and methods created on demand.
        /// </summary>
        private sealed class Fixture
        {
            public Fixture()
            {
                var namespaces = new NamespaceTable();
                m_context = new SystemContext(NUnitTelemetryContext.Create())
                {
                    NamespaceUris = namespaces,
                    TypeTable = new TypeTable(namespaces)
                };
                m_root = new BaseObjectState(null)
                {
                    NodeId = new NodeId("Root", kNamespace),
                    BrowseName = new QualifiedName("Root", kNamespace)
                };
                m_manager = new NodeManagerBuilder(
                    m_context, FluentTestNodeManager.Create(kNamespace), kNamespace,
                    _ => m_root, id => id == m_root.NodeId ? m_root : null!, _ => []);
            }

            public INodeBuilder Node(string name, bool array = false)
            {
                var variable = new BaseDataVariableState(m_root)
                {
                    NodeId = new NodeId(name, kNamespace),
                    BrowseName = new QualifiedName(name, kNamespace),
                    DataType = DataTypeIds.Int32,
                    ValueRank = array ? ValueRanks.OneDimension : ValueRanks.Scalar,
                    AccessLevel = AccessLevels.CurrentReadOrWrite,
                    UserAccessLevel = AccessLevels.CurrentReadOrWrite,
                    Value = array ? Variant.From(s_initial) : Variant.From(0),
                    StatusCode = StatusCodes.Good
                };
                m_root.AddChild(variable);
                m_variables[name] = variable;
                return m_manager.Node(variable);
            }

            public INodeBuilder<MethodState> Method(string name)
            {
                var method = new MethodState(m_root)
                {
                    NodeId = new NodeId(name, kNamespace),
                    BrowseName = new QualifiedName(name, kNamespace),
                    Executable = true,
                    UserExecutable = true
                };
                method.InputArguments = Arguments(method, BrowseNames.InputArguments, "In");
                method.OutputArguments = Arguments(method, BrowseNames.OutputArguments, "Out");
                m_root.AddChild(method);
                m_methods[name] = method;
                return m_manager.Node(method);
            }

            public async Task<DataValue> ReadAsync(string name)
            {
                (ServiceResult result, DataValue value) = await m_variables[name].ReadAttributeAsync(
                    m_context, Attributes.Value, NumericRange.Null, QualifiedName.Null, new DataValue())
                    .ConfigureAwait(false);
                Assert.That(ServiceResult.IsGood(result) || ServiceResult.IsUncertain(result), Is.True, name);
                return value;
            }

            public ValueTask<ServiceResult> WriteAsync(string name, Variant value, NumericRange indexRange = default)
            {
                return m_variables[name].WriteAttributeAsync(
                    m_context, Attributes.Value, indexRange, new DataValue(value));
            }

            public async Task<(ServiceResult, List<Variant>)> CallAsync(string name, int input)
            {
                var errors = new List<ServiceResult>();
                var outputs = new List<Variant>();
                ServiceResult result = await m_methods[name].CallAsync(
                    m_context, m_root.NodeId, [Variant.From(input)], errors, outputs).ConfigureAwait(false);
                return (result, outputs);
            }

            private static PropertyState<ArrayOf<Argument>> Arguments(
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

            private const ushort kNamespace = 2;
            private readonly SystemContext m_context;
            private readonly BaseObjectState m_root;
            private readonly NodeManagerBuilder m_manager;
            private readonly Dictionary<string, BaseVariableState> m_variables = [];
            private readonly Dictionary<string, MethodState> m_methods = [];
        }
    }
}
