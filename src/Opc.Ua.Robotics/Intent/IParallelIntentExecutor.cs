// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.RobotIntent
{
    /// <summary>
    /// An executor that can run mission steps concurrently when their exclusive resource claims are disjoint.
    /// </summary>
    public interface IParallelIntentExecutor : IIntentExecutor
    {
        /// <summary>
        /// Gets the maximum number of intents that the executor can run at once on one controller.
        /// </summary>
        uint MaxConcurrentIntents { get; }

        /// <summary>
        /// Gets the stable resource claims for the intent on this controller.
        /// </summary>
        /// <remarks>
        /// An empty result requires exclusive execution. Names are compared ordinally and must describe all
        /// shared actuators, tools, interlocks and other resources used until execution has returned.
        /// This method must not perform I/O or start work.
        /// </remarks>
        ArrayOf<string> GetParallelResourceClaims(IntentDataType intent);
    }
}
