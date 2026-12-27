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
            NodeState? node,
            ISampledDataChangeMonitoredItem monitoredItem)
        {
            // ignore other types of monitored items.
            if (monitoredItem == null)
            {
                return false;
            }

            // only care about variables and properties.
            if (node is not BaseVariableState source)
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
            StartMonitoring(handle, monitoredItem);
        }

        /// <inheritdoc/>
        public override ValueTask OnMonitoredItemAttachedAsync(
            ServerSystemContext context,
            NodeHandle handle,
            IMonitoredItem monitoredItem,
            CancellationToken cancellationToken)
        {
            if (monitoredItem.DataChangeItem is { } dataItem)
            {
                StartMonitoring(handle, dataItem);
            }

            return default;
        }

        /// <inheritdoc/>
        public override ValueTask OnMonitoredItemDetachedAsync(
            ServerSystemContext context,
            NodeHandle handle,
            IMonitoredItem monitoredItem,
            CancellationToken cancellationToken)
        {
            if (monitoredItem.DataChangeItem is { } dataItem)
            {
                m_system.StopMonitoringValue(dataItem.Id);
            }

            return default;
        }

        /// <inheritdoc/>
        public override ValueTask OnMonitoredItemModifiedAsync(
            ServerSystemContext context,
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem,
            CancellationToken cancellationToken)
        {
            if (SystemScanRequired(handle.Node, monitoredItem) &&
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
            if (SystemScanRequired(handle.Node, monitoredItem))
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
            if (SystemScanRequired(handle.Node, monitoredItem))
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

        private void StartMonitoring(NodeHandle handle, ISampledDataChangeMonitoredItem monitoredItem)
        {
            if (SystemScanRequired(handle.Node, monitoredItem) &&
                monitoredItem.MonitoringMode != MonitoringMode.Disabled &&
                handle.Node is BaseVariableState variable)
            {
                m_system.StartMonitoringValue(
                    monitoredItem.Id,
                    monitoredItem.SamplingInterval,
                    variable);
            }
        }

        private readonly TestDataSystem m_system;
    }
}
