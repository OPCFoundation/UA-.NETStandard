// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server.Alarms
{
    /// <summary>
    /// Lets a function of the application update a condition for each published value of a variable.
    /// </summary>
    internal sealed class ConditionMonitor : SampleMonitor
    {
        public ConditionMonitor(
            ISystemContext context,
            ConditionState condition,
            BaseVariableState input,
            Func<DataValue, bool> update,
            TimeProvider timeProvider,
            ILogger logger,
            Action<ConditionState> onRemoved)
            : base(condition, input, null, null, timeProvider, logger, onRemoved)
        {
            m_context = context;
            m_condition = condition;
            m_update = update;
        }

        /// <inheritdoc/>
        protected override bool IsReporting => m_reports > 0;

        /// <inheritdoc/>
        protected override void Evaluate(Sample sample)
        {
            lock (SyncRoot)
            {
                m_reports++;
            }

            // Changes the condition before it returns, so in the order of the samples, and handles its own errors.
            _ = ReportAsync(sample.Input);
        }

        private async Task ReportAsync(DataValue sample)
        {
            try
            {
                await m_condition.ReportChangeAsync(m_context, () => m_update(sample), sample.SourceTimestamp)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // The condition keeps the event and delivers it with the next one.
                Logger.AlarmEvaluationFailed(ex, m_condition.NodeId);
            }
            finally
            {
                lock (SyncRoot)
                {
                    if (--m_reports == 0)
                    {
                        EndOverload();
                    }
                    CompleteDisposal();
                }
            }
        }

        private readonly ISystemContext m_context;
        private readonly ConditionState m_condition;
        private readonly Func<DataValue, bool> m_update;
        private int m_reports;
    }
}
