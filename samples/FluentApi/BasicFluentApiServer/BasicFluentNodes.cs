// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using Opc.Ua;
using Opc.Ua.Server.Fluent;

namespace BasicFluentApiServer
{
    /// <summary>
    /// The address space of the sample, authored with the fluent builder that
    /// <c>AddNodeManager(namespaceUri, build)</c> passes to <see cref="Build"/>. A node
    /// manager class is not needed for it.
    /// </summary>
    internal static class BasicFluentNodes
    {
        public const string NamespaceUri = "urn:localhost:OPCFoundation:BasicFluentApiServer";

        /// <summary>
        /// Adds a folder with a variable and two methods that store their result in it.
        /// </summary>
        public static void Build(INodeManagerBuilder builder)
        {
            FolderState devices = builder.AddFolder("Devices").Node;

            BaseVariableState lastResult = builder
                .AddVariable<int>("LastResult", devices.NodeId)
                .Writable()
                .OnWrite(OnWriteLastResult)
                .AsVariable<int>().Node;

            builder
                .AddMethod("Add", devices.NodeId)
                .OnCall((context, _, _, inputArguments, outputArguments) =>
                    Calculate(context, lastResult, static (a, b) => a + b, inputArguments, outputArguments))
                .AddInputArguments(args => args
                    .Add(arg => arg
                        .WithName("a")
                        .WithDataType(DataTypeIds.Int32)
                        .WithValueRank(ValueRanks.Scalar)
                        .WithDescription("The first integer to add."))
                    .Add(arg => arg
                        .WithName("b")
                        .WithDataType(DataTypeIds.Int32)
                        .WithValueRank(ValueRanks.Scalar)
                        .WithDescription("The second integer to add."))
                )
                .AddOutputArguments(arg => arg
                    .WithName("sum")
                    .WithDataType<int>(builder.Context)
                    .WithValueRank(ValueRanks.Scalar)
                    .WithDescription("The sum of the two integers.")
                );

            builder
                .AddMethod("Multiply", devices.NodeId)
                .OnCall((context, _, _, inputArguments, outputArguments) =>
                    Calculate(context, lastResult, static (a, b) => a * b, inputArguments, outputArguments))
                .AddInputArguments(
                    arg => arg
                        .WithName("a")
                        .WithDataType(DataTypeIds.Int32)
                        .WithValueRank(ValueRanks.Scalar)
                        .WithDescription("The first integer to multiply."),
                    arg => arg
                        .WithName("b")
                        .WithDataType(DataTypeIds.Int32)
                        .WithValueRank(ValueRanks.Scalar)
                        .WithDescription("The second integer to multiply.")
                )
                .AddOutputArguments(arg => arg
                    .WithName("product")
                    .WithDataType<int>(builder.Context)
                    .WithValueRank(ValueRanks.Scalar)
                    .WithDescription("The product of the two integers.")
                );
        }

        private static ServiceResult Calculate(
            ISystemContext context,
            BaseVariableState lastResult,
            Func<int, int, int> operation,
            ArrayOf<Variant> inputArguments,
            List<Variant> outputArguments)
        {
            if (inputArguments.Count < 2 ||
                !inputArguments[0].TryGetValue(out int a) ||
                !inputArguments[1].TryGetValue(out int b))
            {
                return StatusCodes.BadInvalidArgument;
            }

            int result = operation(a, b);
            outputArguments[0] = result;

            lastResult.Value = result;
            lastResult.Timestamp = DateTime.UtcNow;
            lastResult.StatusCode = StatusCodes.Good;

            // reports the new value to subscribers.
            lastResult.ClearChangeMasks(context, false);

            return ServiceResult.Good;
        }

        private static ServiceResult OnWriteLastResult(
            ISystemContext context,
            NodeState node,
            ref Variant value)
        {
            return value.TryGetValue(out int lastResult) && lastResult != 0
                ? ServiceResult.Good
                : StatusCodes.BadOutOfRange;
        }
    }
}
