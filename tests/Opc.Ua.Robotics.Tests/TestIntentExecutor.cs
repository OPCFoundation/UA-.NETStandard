// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.RobotIntent;
using Opc.Ua.RobotIntent.Server;
using RiDataTypeIds = Opc.Ua.RobotIntent.DataTypeIds;

namespace Opc.Ua.Robotics.Tests
{
    internal sealed class TestIntentExecutor : IIntentExecutor, IRobotIntentCapabilityProvider
    {
        public ValueTask<RobotIntentProviderCapabilities> GetCapabilitiesAsync(
            string controllerName,
            CancellationToken cancellationToken)
        {
            return AttestFixtureCapabilitiesAsync(cancellationToken);
        }

        internal static ValueTask<RobotIntentProviderCapabilities> AttestFixtureCapabilitiesAsync(
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new ValueTask<RobotIntentProviderCapabilities>(new RobotIntentProviderCapabilities
            {
                Intents =
                [
                    FixtureIntent(RiDataTypeIds.WaitIntentDataType),
                    FixtureIntent(RiDataTypeIds.ToolChangeIntentDataType),
                    FixtureIntent(RiDataTypeIds.JointMoveIntentDataType),
                    FixtureIntent(RiDataTypeIds.LinearMoveIntentDataType),
                    FixtureIntent(RiDataTypeIds.TrajectoryIntentDataType),
                    FixtureIntent(RiDataTypeIds.ForceIntentDataType)
                ],
                BlendingSupported = true,
                TrajectorySupported = true,
                ForceControlSupported = true,
                Facets = ["RI-Base", "RI-Wait", "RI-Trajectory", "RI-Safety", "RI-ToolChange", "RI-Queue"]
            });
        }

        public ValueTask<IntentOutcome> ExecuteAsync(
            IntentExecution execution,
            CancellationToken cancellationToken)
        {
            return new ValueTask<IntentOutcome>(IntentOutcome.Success);
        }

        public bool CanCancel(IntentExecution execution)
        {
            return true;
        }

        private static DeclaredCapability FixtureIntent(ExpandedNodeId type)
        {
            return new DeclaredCapability
            {
                IntentType = type,
                PauseSupported = true,
                RetrySupported = true
            };
        }
    }
}
