// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua;
using Range = Opc.Ua.Range;

namespace TestData
{
    public partial class TestDataObjectState
    {
        /// <summary>
        /// Initializes the object as a collection of counters which change value on read.
        /// </summary>
        protected override void OnAfterCreate(ISystemContext context, NodeState node, CancellationToken ct = default)
        {
            base.OnAfterCreate(context, node, ct);

            GenerateValues!.OnCall = (context, method, objectId, count) =>
                new ValueTask<GenerateValuesMethodStateResult>(
                    OnGenerateValues(context.SystemContext, method, objectId, count));
        }

        /// <summary>
        /// Initialzies the variable as a counter.
        /// </summary>
        protected void InitializeVariable(
            ISystemContext context,
            BaseVariableState variable,
            uint numericId)
        {
            variable.NumericId = numericId;
            ValueReadCallback? read = null;
            ValueWriteHandler? write = null;

            // provide an implementation that produces a random value on each read.
            if (SimulationActive!.Value)
            {
                read = DoDeviceReadAsync;
                // Skip expensive initial value generation for simulated variables.
                // DoDeviceRead produces fresh values on demand; the initial value
                // from the generated code or a null is sufficient here.
            }
            else if (context.SystemHandle is TestDataSystem system)
            {
                // Generate initial values only for non-simulated (static) variables
                // that don't have a DoDeviceRead callback. Use reduced complexity
                // to speed up address space creation.
                int savedMaxArrayLength = system.Generator.MaxArrayLength;
                int savedMaxStringLength = system.Generator.MaxStringLength;
                int savedMaxXmlElementCount = system.Generator.MaxXmlElementCount;
                int savedMaxXmlAttributeCount = system.Generator.MaxXmlAttributeCount;
                system.Generator.MaxArrayLength = 5;
                system.Generator.MaxStringLength = 10;
                system.Generator.MaxXmlElementCount = 2;
                system.Generator.MaxXmlAttributeCount = 2;
                try
                {
                    GenerateValue(system, variable);
                }
                finally
                {
                    system.Generator.MaxArrayLength = savedMaxArrayLength;
                    system.Generator.MaxStringLength = savedMaxStringLength;
                    system.Generator.MaxXmlElementCount = savedMaxXmlElementCount;
                    system.Generator.MaxXmlAttributeCount = savedMaxXmlAttributeCount;
                }
            }

            // allow writes if the simulation is not active.
            if (!SimulationActive.Value)
            {
                variable.AccessLevel = AccessLevels.CurrentReadOrWrite;
                variable.UserAccessLevel = AccessLevels.CurrentReadOrWrite;

                var children = new List<BaseInstanceState>();
                variable.GetChildren(context, children);
                foreach (BaseInstanceState child in children)
                {
                    if (child is BaseVariableState variableChild)
                    {
                        variableChild.AccessLevel = AccessLevels.CurrentReadOrWrite;
                        variableChild.UserAccessLevel = AccessLevels.CurrentReadOrWrite;
                    }
                }
            }

            // set the EU range.

            if (variable.FindChild(
                context,
                QualifiedName.From(Opc.Ua.BrowseNames.EURange)) is BaseVariableState euRange)
            {
                if (context.TypeTable.IsTypeOf(variable.DataType, Opc.Ua.DataTypeIds.UInteger))
                {
                    euRange.Value = Variant.FromStructure(new Range(250, 50));
                }
                else
                {
                    euRange.Value = Variant.FromStructure(new Range(100, -100));
                }
                write = OnWriteAnalogValue;
            }

            if (read != null || write != null)
            {
                variable.ValueSource = new CallbackValueSource(
                    read,
                    write != null ? CallbackValueSource.FromHandlers(null, write).Write : null);
            }
        }

        /// <summary>
        /// Validates a written value.
        /// </summary>
        public ServiceResult OnWriteAnalogValue(
            NodeCallbackContext callContext,
            BaseVariableState node,
            ref Variant value)
        {
            ISystemContext context = callContext.SystemContext;

            try
            {
                if (node.FindChild(
                    context,
                    QualifiedName.From(Opc.Ua.BrowseNames.EURange)) is not BaseVariableState euRange)
                {
                    return ServiceResult.Good;
                }

                Range? range;
                if (!euRange.Value.TryGetStructure<Range>(out range!))
                {
                    return ServiceResult.Good;
                }

                if (value.AsBoxedObject() is Array array)
                {
                    for (int ii = 0; ii < array.Length; ii++)
                    {
                        object? element = array.GetValue(ii);

                        if (typeof(Variant).IsInstanceOfType(element))
                        {
                            element = ((Variant)element!).AsBoxedObject();
                        }

                        double elementNumber = Convert.ToDouble(
                            element,
                            CultureInfo.InvariantCulture);

                        if (elementNumber > range.High || elementNumber < range.Low)
                        {
                            return StatusCodes.BadOutOfRange;
                        }
                    }

                    return ServiceResult.Good;
                }

                double number = value.GetDouble();

                if (number > range.High || number < range.Low)
                {
                    return StatusCodes.BadOutOfRange;
                }

                return ServiceResult.Good;
            }
            catch (Exception)
            {
                throw;
            }
        }

        /// <summary>
        /// Generates a new value for the variable.
        /// </summary>
        protected void GenerateValue(TestDataSystem system, BaseVariableState variable)
        {
            variable.Value = system.ReadValue(variable);
            variable.Timestamp = DateTime.UtcNow;
            variable.StatusCode = StatusCodes.Good;
        }

        /// <summary>
        /// Handles the generate values method.
        /// </summary>
        protected virtual ServiceResult OnGenerateValues(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            uint count)
        {
            ClearChangeMasks(context, true);

            if (AreEventsMonitored)
            {
                var e = new GenerateValuesEventState(null);

                var message = new TranslationInfo(
                    "GenerateValuesEventType",
                    "en-US",
                    "New values generated for test source '{0}'.",
                    DisplayName);

                e.Initialize(context, this, EventSeverity.MediumLow, new LocalizedText(message));

                e.Iterations = PropertyState<uint>.With<VariantBuilder>(e, count);

                e.NewValueCount = PropertyState<uint>.With<VariantBuilder>(e, 10);

                ReportEvent(context, e);
            }

#if CONDITION_SAMPLES
            this.CycleComplete.RequestAcknowledgement(context, (ushort)EventSeverity.Low);
#endif

            return ServiceResult.Good;
        }

        /// <summary>
        /// Generates a new value each time the value is read.
        /// </summary>
        /// <remarks>
        /// The framework applies the index range and data encoding of the
        /// request to the returned value.
        /// </remarks>
        private ValueTask<ValueReadResult> DoDeviceReadAsync(
            NodeCallbackContext context,
            BaseVariableState variable,
            ValueReadRequest request)
        {
            if (!SimulationActive!.Value)
            {
                return new ValueTask<ValueReadResult>(new ValueReadResult(request.CachedValue));
            }

            if (context.SystemContext.SystemHandle is not TestDataSystem system)
            {
                return new ValueTask<ValueReadResult>(ValueReadResult.FromError(StatusCodes.BadOutOfService));
            }

            ValueReadResult result;
            try
            {
                result = new ValueReadResult(system.ReadValue(variable), StatusCodes.Good, DateTimeUtc.Now);
            }
            catch (Exception e)
            {
                result = ValueReadResult.FromError(new ServiceResult(e));
            }
            return new ValueTask<ValueReadResult>(result);
        }
    }
}
