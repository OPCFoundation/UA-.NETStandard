// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua
{
    /// <summary>
    /// Sets the read or the write direction of the value source of a variable.
    /// </summary>
    /// <remarks>
    /// A variable has one <see cref="BaseVariableState.ValueSource"/>. These methods
    /// replace one direction of it and keep the other: a stored variable gets a
    /// <see cref="CallbackValueSource"/>, and a callback source keeps the delegate of
    /// the other direction. An <see cref="ExternalValueSource"/> serves both directions
    /// and is not split; assign <see cref="BaseVariableState.ValueSource"/> instead.
    /// </remarks>
    public static class VariableValueSourceExtensions
    {
        /// <summary>
        /// Reads the value of the variable through <paramref name="handler"/>.
        /// </summary>
        /// <typeparam name="TVariable">The type of the variable.</typeparam>
        /// <param name="variable">The variable.</param>
        /// <param name="handler">The read handler.</param>
        /// <returns>The variable.</returns>
        /// <exception cref="ArgumentNullException">An argument is <c>null</c>.</exception>
        /// <exception cref="InvalidOperationException">The variable has an external source.</exception>
        public static TVariable OnRead<TVariable>(this TVariable variable, ValueReadHandler handler)
            where TVariable : BaseVariableState
        {
            if (handler == null)
            {
                throw new ArgumentNullException(nameof(handler));
            }
            return variable.OnRead(CallbackValueSource.FromHandlers(handler).Read!);
        }

        /// <summary>
        /// Reads the value of the variable through the asynchronous <paramref name="handler"/>.
        /// </summary>
        /// <typeparam name="TVariable">The type of the variable.</typeparam>
        /// <param name="variable">The variable.</param>
        /// <param name="handler">The read callback.</param>
        /// <returns>The variable.</returns>
        /// <exception cref="ArgumentNullException">An argument is <c>null</c>.</exception>
        /// <exception cref="InvalidOperationException">The variable has an external source.</exception>
        public static TVariable OnRead<TVariable>(this TVariable variable, ValueReadCallback handler)
            where TVariable : BaseVariableState
        {
            if (handler == null)
            {
                throw new ArgumentNullException(nameof(handler));
            }
            CallbackValueSource? callback = Callback(variable);
            variable.ValueSource = new CallbackValueSource(handler, callback?.Write)
            {
                SupportsIndexRangeWrites = callback?.SupportsIndexRangeWrites ?? false
            };
            return variable;
        }

        /// <summary>
        /// Passes written values to <paramref name="handler"/> before the variable
        /// stores them.
        /// </summary>
        /// <typeparam name="TVariable">The type of the variable.</typeparam>
        /// <param name="variable">The variable.</param>
        /// <param name="handler">The write handler.</param>
        /// <returns>The variable.</returns>
        /// <exception cref="ArgumentNullException">An argument is <c>null</c>.</exception>
        /// <exception cref="InvalidOperationException">The variable has an external source.</exception>
        public static TVariable OnWrite<TVariable>(this TVariable variable, ValueWriteHandler handler)
            where TVariable : BaseVariableState
        {
            if (handler == null)
            {
                throw new ArgumentNullException(nameof(handler));
            }
            return variable.OnWrite(CallbackValueSource.FromHandlers(null, handler).Write!);
        }

        /// <summary>
        /// Passes written values to the asynchronous <paramref name="handler"/> before
        /// the variable stores them.
        /// </summary>
        /// <typeparam name="TVariable">The type of the variable.</typeparam>
        /// <param name="variable">The variable.</param>
        /// <param name="handler">The write callback.</param>
        /// <returns>The variable.</returns>
        /// <exception cref="ArgumentNullException">An argument is <c>null</c>.</exception>
        /// <exception cref="InvalidOperationException">The variable has an external source.</exception>
        public static TVariable OnWrite<TVariable>(this TVariable variable, ValueWriteCallback handler)
            where TVariable : BaseVariableState
        {
            if (handler == null)
            {
                throw new ArgumentNullException(nameof(handler));
            }
            CallbackValueSource? callback = Callback(variable);
            variable.ValueSource = new CallbackValueSource(callback?.Read, handler)
            {
                SupportsIndexRangeWrites = callback?.SupportsIndexRangeWrites ?? false
            };
            return variable;
        }

        /// <summary>
        /// The callback source of the variable, or <c>null</c> when it stores its value.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="variable"/> compares equal to <see langword="null"/>.
        /// </exception>
        private static CallbackValueSource? Callback(BaseVariableState variable)
        {
            if (variable == null)
            {
                throw new ArgumentNullException(nameof(variable));
            }
            return variable.ValueSource switch
            {
                CallbackValueSource callback => callback,
                ExternalValueSource => throw new InvalidOperationException(
                    "The variable has an external value source; assign ValueSource to replace it."),
                _ => null
            };
        }
    }
}
