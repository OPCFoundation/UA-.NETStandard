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
    internal sealed class ConditionMonitor : ReportingMonitor<DataValue>
    {
        public ConditionMonitor(
            ISystemContext context,
            ConditionState condition,
            BaseVariableState input,
            Func<DataValue, bool> update,
            TimeProvider timeProvider,
            ILogger logger,
            Action<ConditionState> onRemoved)
            : base(context, condition, input, null, null, timeProvider, logger, onRemoved)
        {
            m_condition = condition;
            m_update = update;
        }

        /// <inheritdoc/>
        protected override void Evaluate(Sample sample)
        {
            Enqueue(sample.Input);
        }

        /// <inheritdoc/>
        protected override ValueTask UpdateAsync(DataValue change)
        {
            return m_condition.QueueChangeAsync(Context, () => m_update(change), change.SourceTimestamp);
        }

        private readonly ConditionState m_condition;
        private readonly Func<DataValue, bool> m_update;
    }
}
