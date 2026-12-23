// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.Server.Tests.NodeManager
{
    /// <summary>
    /// Verifies completed results and input validation on the node manager Call path.
    /// </summary>
    [TestFixture]
    [Category("NodeManager")]
    public sealed class SynchronousCallRegressionTests
    {
        /// <summary>
        /// Verifies that the Call surface returns the successful method output and argument results.
        /// </summary>
        [Test]
        public async Task MethodArgumentsAndResultsRemainConsistentAcrossCallSurfacesAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            using (var manager = new CallHooks(server.Object))
            using (var call = new CallCase(manager))
            {
                await manager.InitializeAsync().ConfigureAwait(false);
                await call.ExecuteAsync(manager).ConfigureAwait(false);
                call.AssertOutput();
                Assert.That(call.Results[0].InputArgumentResults.Count, Is.Zero);
            }
        }

        /// <summary>
        /// Verifies matching input-type errors and successful calls.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task InputArgumentValidationIsPreservedAsync(bool invalid)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            using (var manager = new CallHooks(server.Object))
            {
                await manager.InitializeAsync().ConfigureAwait(false);
                manager.Method.InputArguments!.Value =
                [
                    new Argument { Name = "Input", DataType = DataTypeIds.Int32, ValueRank = ValueRanks.Scalar }
                ];
                using var call = new CallCase(
                    manager, [invalid ? new Variant("wrong type") : new Variant(1)]);
                await call.ExecuteAsync(manager).ConfigureAwait(false);
                if (invalid)
                {
                    call.AssertFailure(StatusCodes.BadInvalidArgument);
                    Assert.That(call.Results[0].InputArgumentResults, Has.Count.EqualTo(1));
                    Assert.That(call.Results[0].InputArgumentResults[0], Is.EqualTo(StatusCodes.BadTypeMismatch));
                }
                else
                {
                    call.AssertOutput();
                    Assert.That(call.Results[0].InputArgumentResults.Count, Is.Zero);
                }
            }
        }

        /// <summary>
        /// Owns a method request and operation context with shared result assertions.
        /// </summary>
        private sealed class CallCase : IDisposable
        {
            /// <summary>
            /// Creates a request for the harness method with the supplied input arguments.
            /// </summary>
            public CallCase(CallHooks manager, ArrayOf<Variant> arguments = default)
            {
                m_context = new OperationContext(new RequestHeader(), null, RequestType.Call, RequestLifetime.None);
                m_request = new CallMethodRequest
                {
                    ObjectId = manager.Parent.NodeId,
                    MethodId = manager.Method.NodeId,
                    InputArguments = arguments
                };
            }

            /// <summary>
            /// Gets the result slot populated by method dispatch.
            /// </summary>
            public List<CallMethodResult> Results { get; } = [null!];

            /// <summary>
            /// Dispatches the request through the asynchronous surface.
            /// </summary>
            public ValueTask ExecuteAsync(CallHooks manager)
            {
                return manager.CallAsync(m_context, [m_request], Results, m_errors);
            }

            /// <summary>
            /// Requires a successful status and the expected Int32 output.
            /// </summary>
            public void AssertOutput()
            {
                Assert.That(m_errors[0], Is.Not.Null);
                Assert.That(Results[0], Is.Not.Null);
                Assert.That(m_errors[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(Results[0].OutputArguments, Has.Count.EqualTo(1));
                Assert.That(Results[0].OutputArguments[0].TryGetValue(out int output), Is.True);
                Assert.That(output, Is.EqualTo(42));
            }

            /// <summary>
            /// Requires the expected service failure without any method output arguments.
            /// </summary>
            public void AssertFailure(StatusCode expected)
            {
                Assert.That(m_errors[0].StatusCode, Is.EqualTo(expected));
                Assert.That(Results[0].OutputArguments.Count, Is.Zero);
            }

            /// <summary>
            /// Releases the request's operation context.
            /// </summary>
            public void Dispose()
            {
                m_context.Dispose();
            }

            /// <summary>
            /// Retains request authorization and lifetime state for dispatch.
            /// </summary>
            private readonly OperationContext m_context;

            /// <summary>
            /// Identifies the object, method, and arguments supplied to the Call surface.
            /// </summary>
            private readonly CallMethodRequest m_request;

            /// <summary>
            /// Receives the per-operation status independently of the method output.
            /// </summary>
            private readonly List<ServiceResult> m_errors = [null!];
        }

        /// <summary>
        /// Exposes a callable method returning a fixed result.
        /// </summary>
        private sealed class CallHooks : AsyncCustomNodeManager
        {
            /// <summary>
            /// Creates an executable method returning the fixed result used by the Call assertions.
            /// </summary>
            public CallHooks(IServerInternal server)
                : base(server.AsNodeProviderContext(), NullLogger.Instance, "urn:tests:synchronous-call")
            {
                Parent = new BaseObjectState(null)
                {
                    NodeId = new NodeId(1, NamespaceIndex),
                    BrowseName = new QualifiedName("Parent", NamespaceIndex)
                };
                Method = new MethodState(Parent)
                {
                    NodeId = new NodeId(2, NamespaceIndex),
                    BrowseName = new QualifiedName("Method", NamespaceIndex),
                    Executable = true,
                    UserExecutable = true
                };
                Method.InputArguments =
                    new PropertyState<ArrayOf<Argument>>.Implementation<StructureBuilder<Argument>>(Method)
                    {
                        Value = []
                    };
                Method.OutputArguments =
                    new PropertyState<ArrayOf<Argument>>.Implementation<StructureBuilder<Argument>>(Method)
                    {
                        Value = [new Argument
                        {
                            Name = "Result",
                            DataType = DataTypeIds.Int32,
                            ValueRank = ValueRanks.Scalar
                        }]
                    };
                Method.OnCall = MethodCall.FromSync((_, call) =>
                {
                    Variant[] output = call.OutputArguments;
                    output[0] = new Variant(42);
                    return ServiceResult.Good;
                });
                Parent.AddChild(Method);
            }

            /// <summary>
            /// Gets the object owning the callable method.
            /// </summary>
            public BaseObjectState Parent { get; }

            /// <summary>
            /// Gets the registered method whose arguments and callback can be configured by a test.
            /// </summary>
            public MethodState Method { get; }

            /// <summary>
            /// Registers the method's parent object in the manager's address space.
            /// </summary>
            public async ValueTask InitializeAsync()
            {
                await AddressSpace.AddNodeAsync(Parent).ConfigureAwait(false);
            }
        }
    }
}
