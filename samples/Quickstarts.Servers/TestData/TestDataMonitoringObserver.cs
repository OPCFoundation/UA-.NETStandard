// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;
using Opc.Ua;
using Opc.Ua.Server;

namespace TestData
{
    /// <summary>
    /// Tells the test system which simulated variables are monitored, so it generates
    /// values for those only.
    /// </summary>
    internal sealed class TestDataMonitoringObserver : NodeManagerObserver
    {
        /// <summary>
        /// Creates an observer for the test system.
        /// </summary>
        public TestDataMonitoringObserver(TestDataSystem system)
        {
            m_system = system;
        }

        /// <summary>
        /// Returns true if the system must be scanning to provide updates for the monitored item.
        /// </summary>
        private static bool SystemScanRequired(
            MonitoredNode2 monitoredNode,
            ISampledDataChangeMonitoredItem monitoredItem)
        {
            // ignore other types of monitored items.
            if (monitoredItem == null)
            {
                return false;
            }

            // only care about variables and properties.
            if (monitoredNode.Node is not BaseVariableState source)
            {
                return false;
            }

            // check for variables that need to be scanned.
            if (monitoredItem.AttributeId == Attributes.Value)
            {
                if (source.Parent is TestDataObjectState test && test.SimulationActive!.Value)
                {
                    return true;
                }

                var sourcesource = source.Parent as BaseVariableState;
                if (sourcesource?.Parent is TestDataObjectState testtest &&
                    testtest.SimulationActive!.Value)
                {
                    return true;
                }
            }

            return false;
        }

        /// <inheritdoc/>
        public override void OnMonitoredItemCreated(
            ServerSystemContext context,
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem)
        {
            if (SystemScanRequired(handle.MonitoredNode, monitoredItem) &&
                monitoredItem.MonitoringMode != MonitoringMode.Disabled &&
                handle.Node is BaseVariableState variable)
            {
                m_system.StartMonitoringValue(
                    monitoredItem.Id,
                    monitoredItem.SamplingInterval,
                    variable);
            }
        }

        /// <inheritdoc/>
        public override ValueTask OnMonitoredItemModifiedAsync(
            ServerSystemContext context,
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem,
            CancellationToken cancellationToken)
        {
            if (SystemScanRequired(handle.MonitoredNode, monitoredItem) &&
                monitoredItem.MonitoringMode != MonitoringMode.Disabled)
            {
                var source = handle.Node as BaseVariableState;
                m_system.StopMonitoringValue(monitoredItem.Id);
                m_system.StartMonitoringValue(
                    monitoredItem.Id,
                    monitoredItem.SamplingInterval,
                    source!);
            }

            return default;
        }

        /// <inheritdoc/>
        public override ValueTask OnMonitoredItemDeletedAsync(
            ServerSystemContext context,
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem,
            CancellationToken cancellationToken)
        {
            // check for variables that need to be scanned.
            if (SystemScanRequired(handle.MonitoredNode, monitoredItem))
            {
                m_system.StopMonitoringValue(monitoredItem.Id);
            }

            return default;
        }

        /// <inheritdoc/>
        public override ValueTask OnMonitoringModeChangedAsync(
            ServerSystemContext context,
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem,
            MonitoringMode previousMode,
            MonitoringMode monitoringMode,
            CancellationToken cancellationToken)
        {
            if (SystemScanRequired(handle.MonitoredNode, monitoredItem))
            {
                var source = handle.Node as BaseVariableState;

                if (previousMode != MonitoringMode.Disabled &&
                    monitoredItem.MonitoringMode == MonitoringMode.Disabled)
                {
                    m_system.StopMonitoringValue(monitoredItem.Id);
                }

                if (previousMode == MonitoringMode.Disabled &&
                    monitoredItem.MonitoringMode != MonitoringMode.Disabled)
                {
                    m_system.StartMonitoringValue(
                        monitoredItem.Id,
                        monitoredItem.SamplingInterval,
                        source!);
                }
            }

            return default;
        }

        private readonly TestDataSystem m_system;
    }
}
