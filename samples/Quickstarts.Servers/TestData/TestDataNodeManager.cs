// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua;
using Opc.Ua.Server;
using Quickstarts.Servers;

namespace TestData
{
    /// <summary>
    /// The node manager factory for test data.
    /// </summary>
    public class TestDataNodeManagerFactory : IAsyncNodeManagerFactory
    {
        /// <inheritdoc/>
        public ValueTask<IAsyncNodeManager> CreateAsync(
            INodeProviderContext server,
            ApplicationConfiguration configuration,
            CancellationToken cancellationToken = default)
        {
#pragma warning disable CA2000 // ownership of TestDataNodeManager transfers to the caller via the returned ValueTask<IAsyncNodeManager>
            return new ValueTask<IAsyncNodeManager>(
                new TestDataNodeManager(server, configuration, [.. NamespacesUris]));
#pragma warning restore CA2000
        }

        /// <inheritdoc/>
        public ArrayOf<string> NamespacesUris
            => [Namespaces.TestData, Namespaces.TestData + "Instance"];
    }

    /// <summary>
    /// A node manager for a variety of test data.
    /// </summary>
    public class TestDataNodeManager : AsyncCustomNodeManager, ITestDataSystemCallback
    {
        /// <summary>
        /// Initializes the node manager.
        /// </summary>
        public TestDataNodeManager(
            INodeProviderContext server,
            ApplicationConfiguration configuration,
            string[] namespaceUris)
            : base(server, configuration, server.Telemetry.CreateLogger<TestDataNodeManager>(), namespaceUris)
        {
            // ensure the namespace used by the node manager is in the server's namespace table.
            m_typeNamespaceIndex = Context.NamespaceUris.GetIndexOrAppend(Namespaces.TestData);
            m_namespaceIndex = Context.NamespaceUris
                .GetIndexOrAppend(Namespaces.TestData + "Instance");

            // counter identifiers in the instance namespace. The factory's
            // counter starts far above any authored identifier, which is
            // what NextUnusedId used to be configured for.
            NodeIdFactory = NodeIdFactory
                .WithMode(NodeIdAssignmentMode.Counter)
                .WithDefaultNamespaceIndex(m_namespaceIndex);

            Context.Factory.Builder.AddTestData().Commit();

            // get the configuration for the node manager.
            m_configuration =
                configuration.ParseExtension<TestDataNodeManagerConfiguration>()
                ?? new TestDataNodeManagerConfiguration();

            // use suitable defaults if no configuration exists.

            // create the object used to access the test system.
            m_system = new TestDataSystem(
                this,
                server.NamespaceUris,
                server.ServerUris,
                server.Telemetry,
                server.TimeProvider);

            // update the default context.
            SystemContext.SystemHandle = m_system;
        }

        /// <summary>
        /// Stops the simulation before the nodes it writes to are released.
        /// </summary>
        private async ValueTask StopSimulationAsync()
        {
#if CONDITION_SAMPLES
            m_systemStatusTimer?.Dispose();
            m_systemStatusTimer = null;
#endif
            await m_system.StopAsync().ConfigureAwait(false);
        }

        /// <summary>
        /// Releases the structures behind the variables of the static and dynamic data.
        /// </summary>
        private ValueTask ReleaseTestData()
        {
#if CONDITION_SAMPLES
            m_systemStatusCondition?.Dispose();
            m_dialog?.Dispose();

            m_systemStatusCondition = null;
            m_dialog = null;
#endif
            (m_dataStaticStructureScalarStructure as IDisposable)?.Dispose();
            (m_dataDynamicStructureScalarStructure as IDisposable)?.Dispose();
            (m_dataStaticStructureVectorStructure as IDisposable)?.Dispose();
            (m_dataDynamicStructureVectorStructure as IDisposable)?.Dispose();
            (m_dataStaticVectorScalarValue as IDisposable)?.Dispose();
            (m_dataDynamicVectorScalarValue as IDisposable)?.Dispose();

            m_dataStaticStructureScalarStructure = null;
            m_dataDynamicStructureScalarStructure = null;
            m_dataStaticStructureVectorStructure = null;
            m_dataDynamicStructureVectorStructure = null;
            m_dataStaticVectorScalarValue = null;
            m_dataDynamicVectorScalarValue = null;
            return default;
        }

        /// <summary>
        /// Updates the variable after receiving a notification that it has changed in the underlying system.
        /// </summary>
        public void OnDataChange(
            BaseVariableState variable,
            Variant value,
            StatusCode statusCode,
            DateTime timestamp)
        {
            lock (m_lock)
            {
                variable.Value = value;
                variable.StatusCode = statusCode;
                variable.Timestamp = timestamp;

                // notifies any monitored items that the value has changed.
                variable.ClearChangeMasks(SystemContext, false);
            }
        }

        /// <summary>
        /// Generates values for variables with properties.
        /// </summary>
        public void OnGenerateValues(BaseVariableState variable)
        {
            lock (m_lock)
            {
                if (variable is ITestDataSystemValuesGenerator generator)
                {
                    generator.OnGenerateValues(SystemContext);
                }
            }
        }

        /// <summary>
        /// Does any initialization required before the address space can be used.
        /// </summary>
        /// <param name="activation">The activation.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        private ValueTask InitializeTestDataAsync(
            AddressSpaceActivationContext activation,
            CancellationToken cancellationToken)
        {

#if CONDITION_SAMPLES
            // start monitoring the system status.
            m_systemStatusCondition = FindPredefinedNode<TestSystemConditionState>(
                new NodeId(Objects.Data_Conditions_SystemStatus, m_typeNamespaceIndex));

            if (m_systemStatusCondition != null)
            {
                m_systemStatusTimer?.Dispose();
                m_systemStatusTimer = new Timer(OnCheckSystemStatus, null, 5000, 5000);
                m_systemStatusCondition.Retain.Value = true;
            }
#endif
            // link all conditions to the conditions folder.
            NodeState? conditionsFolder = FindPredefinedNode<NodeState>(
                new NodeId(Objects.Data_Conditions, m_typeNamespaceIndex));

            foreach (NodeState node in PredefinedNodes.Values)
            {
                if (node is ConditionState condition &&
                    !ReferenceEquals(condition.Parent, conditionsFolder))
                {
                    condition.AddNotifier(SystemContext, default, true, conditionsFolder);
                    conditionsFolder!.AddNotifier(SystemContext, default, false, condition);
                }
            }

            // enable history for all numeric scalar values.
            ScalarValueObjectState? scalarValues = FindPredefinedNode<ScalarValueObjectState>(
                new NodeId(Objects.Data_Dynamic_Scalar, m_typeNamespaceIndex));

            BaseDataVariableState<int> int32Value = scalarValues!.Int32Value!;
            int32Value.Historizing = true;
            int32Value.AccessLevel = (byte)(
                int32Value.AccessLevel | AccessLevels.HistoryRead);
            int32Value.UserAccessLevel = (byte)(
                int32Value.UserAccessLevel | AccessLevels.HistoryRead);

            m_system.EnableHistoryArchiving(SystemContext, int32Value);

            // Initialize Root Variable for structures with variables
            {
                ScalarStructureVariableState variable
                    = FindTypeState<ScalarStructureVariableState>(
                    Variables.Data_Static_Structure_ScalarStructure)!;
                m_dataStaticStructureScalarStructure = new ScalarStructureVariableValue(
                    variable,
                    m_system.GetRandomScalarStructureDataType(),
                    null!);
            }
            {
                ScalarStructureVariableState variable
                    = FindTypeState<ScalarStructureVariableState>(
                    Variables.Data_Dynamic_Structure_ScalarStructure)!;
                m_dataDynamicStructureScalarStructure = new ScalarStructureVariableValue(
                    variable,
                    m_system.GetRandomScalarStructureDataType(),
                    null!);
            }
            {
                VectorVariableState variable = FindTypeState<VectorVariableState>(
                    Variables.Data_Static_Structure_VectorStructure)!;
                m_dataStaticStructureVectorStructure = new VectorVariableValue(
                    variable,
                    m_system.GetRandomVector(),
                    null!);
            }
            {
                VectorVariableState variable = FindTypeState<VectorVariableState>(
                    Variables.Data_Dynamic_Structure_VectorStructure)!;
                m_dataDynamicStructureVectorStructure = new VectorVariableValue(
                    variable,
                    m_system.GetRandomVector(),
                    null!);
            }
            {
                VectorVariableState variable = FindTypeState<VectorVariableState>(
                    Variables.Data_Static_Scalar_VectorValue)!;
                m_dataStaticVectorScalarValue = new VectorVariableValue(
                    variable,
                    m_system.GetRandomVector(),
                    null!);
            }
            {
                VectorVariableState variable = FindTypeState<VectorVariableState>(
                    Variables.Data_Dynamic_Scalar_VectorValue)!;
                m_dataDynamicVectorScalarValue = new VectorVariableValue(
                    variable,
                    m_system.GetRandomVector(),
                    null!);
            }
            return default;
        }

        /// <summary>
        /// Loads the TestData model and upgrades its passive instances to the model's
        /// active node classes, and connects the test system.
        /// </summary>
        /// <param name="definition">The definition builder.</param>
        protected override void DefineAddressSpace(AddressSpaceDefinitionBuilder definition)
        {
            base.DefineAddressSpace(definition);
            definition.AddNodes(static context => new NodeStateCollection().AddTestData(context));
            Upgrade(definition, ObjectTypes.TestSystemConditionType, static parent => new TestSystemConditionState(parent));
            Upgrade(definition, ObjectTypes.ScalarValueObjectType, static parent => new ScalarValueObjectState(parent));
            Upgrade(definition, ObjectTypes.StructureValueObjectType, static parent => new StructureValueObjectState(parent));
            Upgrade(definition, ObjectTypes.AnalogScalarValueObjectType, static parent => new AnalogScalarValueObjectState(parent));
            Upgrade(definition, ObjectTypes.ArrayValueObjectType, static parent => new ArrayValueObjectState(parent));
            Upgrade(definition, ObjectTypes.AnalogArrayValueObjectType, static parent => new AnalogArrayValueObjectState(parent));
            Upgrade(definition, ObjectTypes.UserScalarValueObjectType, static parent => new UserScalarValueObjectState(parent));
            Upgrade(definition, ObjectTypes.UserArrayValueObjectType, static parent => new UserArrayValueObjectState(parent));
            Upgrade(definition, ObjectTypes.MethodTestType, static parent => new MethodTestState(parent));
            Upgrade(definition, VariableTypes.ScalarStructureVariableType, static parent => new ScalarStructureVariableState(parent));
            Upgrade(definition, VariableTypes.VectorVariableType, static parent => new VectorVariableState(parent));
            definition.Configure(InitializeTestDataAsync);

            // the archive stays private to this manager, so it does not compete with other
            // node managers (e.g. ReferenceNodeManager) that register a default provider with
            // the server in the same process.
            definition.UseHistorian(m_system.Historian);

            // the test system only generates values somebody monitors.
            definition.Observe(new TestDataMonitoringObserver(m_system));

            definition.OnDeactivating(StopSimulationAsync);
            definition.OnDispose(ReleaseTestData);
        }

        private static void Upgrade<TState>(
            AddressSpaceDefinitionBuilder definition,
            uint typeId,
            Func<NodeState?, TState> create)
            where TState : NodeState
        {
            definition.OnInstanceOf<TState>(
                new ExpandedNodeId(typeId, Namespaces.TestData),
                static (_, _) => { },
                create,
                includeSubtypes: false);
        }

        private TS? FindTypeState<TS>(uint nodeId)
            where TS : NodeState
        {
            var expandedNodeId = new ExpandedNodeId(nodeId, Namespaces.TestData);
            return FindPredefinedNode<TS>(
                ExpandedNodeId.ToNodeId(expandedNodeId, Context.NamespaceUris));
        }

#if CONDITION_SAMPLES
        /// <summary>
        /// Peridically checks the system state.
        /// </summary>
        private void OnCheckSystemStatus(object state)
        {
            lock (m_lock)
            {
                try
                {
                    // create the dialog.
                    if (m_dialog == null)
                    {
                        m_dialog = new DialogConditionState(null);

                        CreateNode(
                            SystemContext,
                            ExpandedNodeId.ToNodeId(ObjectIds.Data_Conditions, SystemContext.NamespaceUris),
                            ReferenceTypeIds.HasComponent,
                            new QualifiedName("ResetSystemDialog", m_namespaceIndex),
                            m_dialog);

                        m_dialog.OnAfterResponse = OnDialogComplete;
                    }

                    StatusCode systemStatus = m_system.SystemStatus;
                    m_systemStatusCondition.UpdateStatus(systemStatus);

                    // cycle through different status codes in order to simulate a real system.
                    if (StatusCode.IsGood(systemStatus))
                    {
                        m_systemStatusCondition.UpdateSeverity((ushort)EventSeverity.Low);
                        m_system.SystemStatus = StatusCodes.Uncertain;
                    }
                    else if (StatusCode.IsUncertain(systemStatus))
                    {
                        m_systemStatusCondition.UpdateSeverity((ushort)EventSeverity.Medium);
                        m_system.SystemStatus = StatusCodes.Bad;
                    }
                    else
                    {
                        m_systemStatusCondition.UpdateSeverity((ushort)EventSeverity.High);
                        m_system.SystemStatus = StatusCodes.Good;
                    }

                    // request a reset if status is bad.
                    if (StatusCode.IsBad(systemStatus))
                    {
                        m_dialog.RequestResponse(
                            SystemContext,
                            "Reset the test system?",
                            (uint)(int)(DialogConditionChoice.Ok | DialogConditionChoice.Cancel),
                            (ushort)EventSeverity.MediumHigh);
                    }

                    // report the event.
                    TranslationInfo info = new TranslationInfo(
                        "TestSystemStatusChange",
                        "en-US",
                        "The TestSystem status is now {0}.",
                        systemStatus);

                    m_systemStatusCondition.ReportConditionChange(SystemContext, null, new LocalizedText(info), false);
                }
                catch (Exception e)
                {
                    m_logger.UnexpectedErrorMonitoringSystemStatus(e);
                }
            }
        }

        /// <summary>
        /// Handles a user response to a dialog.
        /// </summary>
        private ServiceResult OnDialogComplete(
            ISystemContext context,
            DialogConditionState dialog,
            DialogConditionChoice response)
        {
            if (m_dialog != null)
            {
                DeleteNode(SystemContext, m_dialog.NodeId);
                m_dialog = null;
            }

            return ServiceResult.Good;
        }
#endif
        private readonly TestDataNodeManagerConfiguration m_configuration;
        private readonly Lock m_lock = new();
        private ushort m_namespaceIndex;
        private ushort m_typeNamespaceIndex;
        private readonly TestDataSystem m_system;
#if CONDITION_SAMPLES
        private Timer m_systemStatusTimer;
        private TestSystemConditionState m_systemStatusCondition;
        private DialogConditionState m_dialog;
#endif
        private ScalarStructureVariableValue? m_dataStaticStructureScalarStructure;
        private ScalarStructureVariableValue? m_dataDynamicStructureScalarStructure;
        private VectorVariableValue? m_dataStaticStructureVectorStructure;
        private VectorVariableValue? m_dataDynamicStructureVectorStructure;
        private VectorVariableValue? m_dataStaticVectorScalarValue;
        private VectorVariableValue? m_dataDynamicVectorScalarValue;
    }

    internal static partial class TestDataNodeManagerLog
    {
        [LoggerMessage(
            EventId = QuickstartsServersEventIds.TestDataNodeManager + 0, Level = LogLevel.Error,
            Message = "Unexpected error monitoring system status.")]
        public static partial void UnexpectedErrorMonitoringSystemStatus(this ILogger logger, Exception exception);
    }

}
