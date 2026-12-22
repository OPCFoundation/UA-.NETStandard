// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;

namespace Opc.Ua.History.Tests
{
    /// <summary>
    /// Compliance tests for the Alarms and Conditions test cases of the OPC
    /// Foundation server test suite that the CTT does not run: the test cases
    /// without a CTT script (the Deviation, RateOfChange, Discrete, OffNormal and
    /// SystemOffNormal units have only initialize/cleanup scripts), the manual
    /// ones, and those whose script skips itself. They run against the CTT mode
    /// alarm simulation of the reference server (AlarmNodeManager).
    /// </summary>
    [TestFixture]
    [Category("AlarmsAndConditions")]
    [Category("Conformance")]
    [NonParallelizable]
    public class AlarmsAndConditionsComplianceTests : AlarmsAndConditionsTestFixture
    {
        private static readonly TimeSpan s_cycle = TimeSpan.FromSeconds(90);

        // ---------------------------------------------------------------
        // Type definitions (test case 000 of each unit)
        // ---------------------------------------------------------------

        [Test]
        [Property("Compliance", "A & C Discrete | 000")]
        public Task DiscreteAlarmTypeDefinitionAsync()
        {
            return AssertTypeAsync(
                ObjectTypeIds.DiscreteAlarmType, ObjectTypeIds.AlarmConditionType, [], "DiscreteAlarmType");
        }

        [Test]
        [Property("Compliance", "A & C Exclusive Deviation | 000")]
        public Task ExclusiveDeviationAlarmTypeDefinitionAsync()
        {
            return AssertTypeAsync(
                ObjectTypeIds.ExclusiveDeviationAlarmType,
                ObjectTypeIds.ExclusiveLimitAlarmType,
                [BrowseNames.SetpointNode],
                "ExclusiveDeviationAlarmType");
        }

        [Test]
        [Property("Compliance", "A & C Exclusive RateofChange | 000")]
        public Task ExclusiveRateOfChangeAlarmTypeDefinitionAsync()
        {
            return AssertTypeAsync(
                ObjectTypeIds.ExclusiveRateOfChangeAlarmType,
                ObjectTypeIds.ExclusiveLimitAlarmType,
                [],
                "ExclusiveRateOfChangeAlarmType");
        }

        [Test]
        [Property("Compliance", "A & C Non-Exclusive Deviation | 000")]
        public Task NonExclusiveDeviationAlarmTypeDefinitionAsync()
        {
            return AssertTypeAsync(
                ObjectTypeIds.NonExclusiveDeviationAlarmType,
                ObjectTypeIds.NonExclusiveLimitAlarmType,
                [BrowseNames.SetpointNode],
                "NonExclusiveDeviationAlarmType");
        }

        [Test]
        [Property("Compliance", "A & C Non-Exclusive RateofChange | 000")]
        public Task NonExclusiveRateOfChangeAlarmTypeDefinitionAsync()
        {
            return AssertTypeAsync(
                ObjectTypeIds.NonExclusiveRateOfChangeAlarmType,
                ObjectTypeIds.NonExclusiveLimitAlarmType,
                [],
                "NonExclusiveRateOfChangeAlarmType");
        }

        [Test]
        [Property("Compliance", "A & C OffNormal | 000")]
        public Task OffNormalAlarmTypeDefinitionAsync()
        {
            return AssertTypeAsync(
                ObjectTypeIds.OffNormalAlarmType,
                ObjectTypeIds.DiscreteAlarmType,
                [BrowseNames.NormalState],
                "OffNormalAlarmType");
        }

        [Test]
        [Property("Compliance", "A & C SystemOffNormal | 000")]
        public Task SystemOffNormalAlarmTypeDefinitionAsync()
        {
            return AssertTypeAsync(
                ObjectTypeIds.SystemOffNormalAlarmType, ObjectTypeIds.OffNormalAlarmType, [], "SystemOffNormalAlarmType");
        }

        /// <summary>
        /// The type is defined; the reference server has no TripAlarmType instance.
        /// </summary>
        [Test]
        [Property("Compliance", "A & C Trip | 000")]
        [Property("Compliance", "A & C Trip | 001")]
        public Task TripAlarmTypeDefinitionAsync()
        {
            return AssertTypeAsync(ObjectTypeIds.TripAlarmType, ObjectTypeIds.OffNormalAlarmType, [], null);
        }

        /// <summary>
        /// The type is defined (Part 9 §5.6); the reference server has no Dialog instance.
        /// </summary>
        [Test]
        [Property("Compliance", "A & C Dialog | 000")]
        public Task DialogConditionTypeDefinitionAsync()
        {
            return AssertTypeAsync(
                ObjectTypeIds.DialogConditionType,
                ObjectTypeIds.ConditionType,
                [
                    BrowseNames.DialogState, BrowseNames.Prompt, BrowseNames.ResponseOptionSet,
                    BrowseNames.DefaultResponse, BrowseNames.OkResponse, BrowseNames.CancelResponse,
                    BrowseNames.LastResponse, BrowseNames.Respond
                ],
                null);
        }

        /// <summary>
        /// The ConditionClass hierarchy below BaseConditionClassType (Part 9 §5.9).
        /// </summary>
        [Test]
        [Property("Compliance", "A & C ConditionClasses | 000")]
        public async Task ConditionClassTypeHierarchyAsync()
        {
            NodeId[] classes =
            [
                ObjectTypeIds.ProcessConditionClassType,
                ObjectTypeIds.MaintenanceConditionClassType,
                ObjectTypeIds.SystemConditionClassType,
                ObjectTypeIds.SafetyConditionClassType,
                ObjectTypeIds.HighlyManagedAlarmConditionClassType,
                ObjectTypeIds.TrainingConditionClassType,
                ObjectTypeIds.StatisticalConditionClassType,
                ObjectTypeIds.TestingConditionClassType
            ];
            foreach (NodeId conditionClass in classes)
            {
                Assert.That(
                    await SuperTypeAsync(conditionClass).ConfigureAwait(false),
                    Is.EqualTo(ObjectTypeIds.BaseConditionClassType),
                    $"{conditionClass} is a BaseConditionClassType subtype.");
            }
            Assert.That(
                await SuperTypeAsync(ObjectTypeIds.BaseConditionClassType).ConfigureAwait(false),
                Is.EqualTo(ObjectTypeIds.BaseObjectType));
        }

        /// <summary>
        /// Confirm and ConfirmedState are defined on AcknowledgeableConditionType;
        /// the alarm instances that support confirmation expose both.
        /// </summary>
        [Test]
        [Property("Compliance", "A & C Confirm | 000")]
        public async Task ConfirmMethodTypeDefinitionAsync()
        {
            await AssertTypeAsync(
                ObjectTypeIds.AcknowledgeableConditionType,
                ObjectTypeIds.ConditionType,
                [BrowseNames.Confirm, BrowseNames.ConfirmedState, BrowseNames.Acknowledge, BrowseNames.AckedState],
                null).ConfigureAwait(false);
            NodeId alarm = RequireCttAlarm("AlarmConditionType");
            Assert.That(
                (await TranslateBrowsePathAsync(alarm, BrowseNames.ConfirmedState).ConfigureAwait(false)).IsNull,
                Is.False,
                "The AlarmConditionType instance supports Confirm.");
        }

        /// <summary>
        /// Enable and Disable of ConditionType have no arguments and generate
        /// AuditConditionEnableEventType (Part 9 §5.5.4/5.5.5).
        /// </summary>
        [Test]
        [Property("Compliance", "A & C Enable | 000")]
        public async Task EnableDisableMethodDefinitionsAsync()
        {
            foreach (NodeId method in new[] { MethodIds.ConditionType_Enable, MethodIds.ConditionType_Disable })
            {
                BrowseResponse response = await Session.BrowseAsync(
                    null,
                    null,
                    0,
                    new[]
                    {
                        new BrowseDescription
                        {
                            NodeId = method,
                            BrowseDirection = BrowseDirection.Forward,
                            ReferenceTypeId = ReferenceTypeIds.References,
                            IncludeSubtypes = true,
                            ResultMask = (uint)BrowseResultMask.All
                        }
                    }.ToArrayOf(),
                    CancellationToken.None).ConfigureAwait(false);
                ReferenceDescription[] references = response.Results[0].References.ToArray()!;
                Assert.That(
                    references.Any(r => r.ReferenceTypeId == ReferenceTypeIds.AlwaysGeneratesEvent &&
                        ToNodeId(r.NodeId) == ObjectTypeIds.AuditConditionEnableEventType),
                    Is.True,
                    $"{method} AlwaysGeneratesEvent AuditConditionEnableEventType");
                Assert.That(
                    references.Any(r => r.BrowseName.Name is "InputArguments" or "OutputArguments"),
                    Is.False,
                    $"{method} has no arguments");
            }
        }

        /// <summary>
        /// Every Condition instance has the BaseEventType / ConditionType
        /// properties with the DataTypes of the type definition.
        /// </summary>
        [Test]
        [Property("Compliance", "A & C Instances | 000")]
        public async Task ConditionInstancePropertiesHaveTheirDataTypesAsync()
        {
            (string Name, NodeId DataType)[] properties =
            [
                (BrowseNames.EventId, DataTypeIds.ByteString),
                (BrowseNames.EventType, DataTypeIds.NodeId),
                (BrowseNames.SourceNode, DataTypeIds.NodeId),
                (BrowseNames.SourceName, DataTypeIds.String),
                (BrowseNames.Time, DataTypeIds.UtcTime),
                (BrowseNames.Message, DataTypeIds.LocalizedText),
                (BrowseNames.Severity, DataTypeIds.UInt16),
                (BrowseNames.ConditionName, DataTypeIds.String),
                (BrowseNames.Retain, DataTypeIds.Boolean),
                (BrowseNames.ConditionClassId, DataTypeIds.NodeId)
            ];
            Assert.That(AlarmInstances, Is.Not.Empty);
            foreach ((string alarmName, NodeId alarm) in AlarmInstances)
            {
                foreach ((string name, NodeId dataType) in properties)
                {
                    NodeId property = await TranslateBrowsePathAsync(alarm, name).ConfigureAwait(false);
                    Assert.That(property.IsNull, Is.False, $"{alarmName}/{name}");
                    DataValue value = await ReadAttributeAsync(property, Attributes.DataType).ConfigureAwait(false);
                    Assert.That(value.WrappedValue.TryGetValue(out NodeId actual), Is.True, $"{alarmName}/{name}");
                    Assert.That(actual, Is.EqualTo(dataType), $"DataType of {alarmName}/{name}");
                }
            }
        }

        private async Task AssertTypeAsync(NodeId type, NodeId superType, string[] children, string? instancePrefix)
        {
            Assert.That(await SuperTypeAsync(type).ConfigureAwait(false), Is.EqualTo(superType), $"Supertype of {type}");
            DataValue isAbstract = await ReadAttributeAsync(type, Attributes.IsAbstract).ConfigureAwait(false);
            Assert.That(isAbstract.WrappedValue.TryGetValue(out bool _), Is.True, "IsAbstract");

            BrowseResult result = await BrowseForwardAsync(type).ConfigureAwait(false);
            string?[] names = [.. result.References.ToArray()!.Select(r => r.BrowseName.Name)];
            foreach (string child in children)
            {
                Assert.That(names, Does.Contain(child), $"{type} declares {child}");
            }

            if (instancePrefix != null)
            {
                NodeId instance = RequireCttAlarm(instancePrefix);
                BrowseResponse response = await Session.BrowseAsync(
                    null,
                    null,
                    0,
                    new[]
                    {
                        new BrowseDescription
                        {
                            NodeId = instance,
                            BrowseDirection = BrowseDirection.Forward,
                            ReferenceTypeId = ReferenceTypeIds.HasTypeDefinition,
                            IncludeSubtypes = false,
                            ResultMask = (uint)BrowseResultMask.All
                        }
                    }.ToArrayOf(),
                    CancellationToken.None).ConfigureAwait(false);
                Assert.That(response.Results[0].References.Count, Is.EqualTo(1));
                Assert.That(ToNodeId(response.Results[0].References[0].NodeId), Is.EqualTo(type),
                    $"TypeDefinition of {instance}");
                foreach (string child in children)
                {
                    Assert.That(
                        (await TranslateBrowsePathAsync(instance, child).ConfigureAwait(false)).IsNull,
                        Is.False,
                        $"{instance} has {child}");
                }
            }
        }

        private async Task<NodeId> SuperTypeAsync(NodeId type)
        {
            BrowseResponse response = await Session.BrowseAsync(
                null,
                null,
                0,
                new[]
                {
                    new BrowseDescription
                    {
                        NodeId = type,
                        BrowseDirection = BrowseDirection.Inverse,
                        ReferenceTypeId = ReferenceTypeIds.HasSubtype,
                        IncludeSubtypes = false,
                        ResultMask = (uint)BrowseResultMask.All
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(response.Results[0].References.Count, Is.EqualTo(1), $"{type} has one supertype");
            return ToNodeId(response.Results[0].References[0].NodeId);
        }

        // ---------------------------------------------------------------
        // All fields of a type (test case 001)
        // ---------------------------------------------------------------

        /// <summary>
        /// An event filter selecting every Variable declared by the alarm type and
        /// its supertypes (plus the Id of each state variable) is accepted, and
        /// ConditionRefresh delivers the condition with every selected field.
        /// </summary>
        [TestCase("DiscreteAlarmType", ObjectTypes.DiscreteAlarmType)]
        [TestCase("ExclusiveDeviationAlarmType", ObjectTypes.ExclusiveDeviationAlarmType)]
        [TestCase("ExclusiveRateOfChangeAlarmType", ObjectTypes.ExclusiveRateOfChangeAlarmType)]
        [TestCase("NonExclusiveDeviationAlarmType", ObjectTypes.NonExclusiveDeviationAlarmType)]
        [TestCase("NonExclusiveRateOfChangeAlarmType", ObjectTypes.NonExclusiveRateOfChangeAlarmType)]
        [TestCase("OffNormalAlarmType", ObjectTypes.OffNormalAlarmType)]
        [TestCase("SystemOffNormalAlarmType", ObjectTypes.SystemOffNormalAlarmType)]
        [Property("Compliance", "A & C Discrete | 001")]
        [Property("Compliance", "A & C Exclusive Deviation | 001")]
        [Property("Compliance", "A & C Exclusive RateofChange | 001")]
        [Property("Compliance", "A & C Non-Exclusive Deviation | 001")]
        [Property("Compliance", "A & C Non-Exclusive RateofChange | 001")]
        [Property("Compliance", "A & C OffNormal | 001")]
        [Property("Compliance", "A & C SystemOffNormal | 001")]
        public async Task FilterWithAllFieldsOfTheTypeDeliversEveryFieldAsync(string instancePrefix, uint typeIdentifier)
        {
            var type = new NodeId(typeIdentifier);
            NodeId instance = RequireCttAlarm(instancePrefix);
            List<SimpleAttributeOperand> selects = await AllFieldsAsync(type).ConfigureAwait(false);
            selects.Insert(0, AlarmsAndConditionsEventProbe.SelectConditionId());

            var filter = new EventFilter { SelectClauses = selects.ToArrayOf(), WhereClause = OfType(type) };
            await using AlarmsAndConditionsEventProbe probe =
                await AlarmsAndConditionsEventProbe.CreateAsync(Session, filter).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(probe.Results[0].StatusCode), Is.True, $"{probe.Results[0].StatusCode}");
            AssertNoSelectClauseErrors(probe.Results[0]);

            Assert.That(StatusCode.IsGood(await probe.ConditionRefreshAsync().ConfigureAwait(false)), Is.True);
            bool received = await probe.WaitForAsync(
                p => p.Events(0).Any(e => ConditionIdOf(e, 0) == instance), s_cycle).ConfigureAwait(false);
            Assert.That(received, Is.True, $"ConditionRefresh delivers {instance}.");

            ArrayOf<Variant> fields = probe.Events(0).First(e => ConditionIdOf(e, 0) == instance);
            Assert.That(fields.Count, Is.EqualTo(selects.Count), "One field per select clause.");
            string[] mandatory =
            [
                BrowseNames.EventId, BrowseNames.EventType, BrowseNames.SourceNode, BrowseNames.Time,
                BrowseNames.Message, BrowseNames.Severity, BrowseNames.ConditionName, BrowseNames.Retain,
                BrowseNames.InputNode
            ];
            for (int i = 1; i < selects.Count; i++)
            {
                string path = string.Join("/", selects[i].BrowsePath.ToArray()!.Select(q => q.Name));
                if (mandatory.Contains(path) || path is "ActiveState/Id" or "EnabledState/Id" or "AckedState/Id")
                {
                    Assert.That(fields[i].IsNull, Is.False, $"Mandatory field {path} of {instancePrefix}");
                }
            }
        }

        private async Task<List<SimpleAttributeOperand>> AllFieldsAsync(NodeId type)
        {
            var selects = new List<SimpleAttributeOperand>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            NodeId current = type;
            while (!current.IsNull && current != ObjectTypeIds.BaseObjectType)
            {
                BrowseResult result = await BrowseForwardAsync(current).ConfigureAwait(false);
                foreach (ReferenceDescription r in result.References.ToArray()!)
                {
                    if (r.NodeClass != NodeClass.Variable || r.BrowseName.Name == null ||
                        !seen.Add(r.BrowseName.Name))
                    {
                        continue;
                    }
                    selects.Add(AlarmsAndConditionsEventProbe.Select(current, r.BrowseName.Name));
                    if (r.BrowseName.Name.EndsWith("State", StringComparison.Ordinal))
                    {
                        selects.Add(AlarmsAndConditionsEventProbe.Select(current, r.BrowseName.Name, BrowseNames.Id));
                    }
                }
                current = current == ObjectTypeIds.BaseEventType
                    ? NodeId.Null
                    : await SuperTypeAsync(current).ConfigureAwait(false);
            }
            return selects;
        }

        // ---------------------------------------------------------------
        // Limit state filters (test cases 003-006)
        // ---------------------------------------------------------------

        /// <summary>
        /// A where clause on the limit state (LimitState/CurrentState/Id for the
        /// exclusive types, &lt;Limit&gt;State/Id for the non-exclusive types)
        /// restricts the events to that state. The alarm simulation sweeps every
        /// limit within one cycle, so each of the 16 filters receives events.
        /// </summary>
        [Test]
        [Property("Compliance", "A & C Exclusive Deviation | 003")]
        [Property("Compliance", "A & C Exclusive Deviation | 004")]
        [Property("Compliance", "A & C Exclusive Deviation | 005")]
        [Property("Compliance", "A & C Exclusive Deviation | 006")]
        [Property("Compliance", "A & C Exclusive RateofChange | 003")]
        [Property("Compliance", "A & C Exclusive RateofChange | 004")]
        [Property("Compliance", "A & C Exclusive RateofChange | 005")]
        [Property("Compliance", "A & C Exclusive RateofChange | 006")]
        [Property("Compliance", "A & C Non-Exclusive Deviation | 003")]
        [Property("Compliance", "A & C Non-Exclusive Deviation | 004")]
        [Property("Compliance", "A & C Non-Exclusive Deviation | 005")]
        [Property("Compliance", "A & C Non-Exclusive Deviation | 006")]
        [Property("Compliance", "A & C Non-Exclusive RateofChange | 003")]
        [Property("Compliance", "A & C Non-Exclusive RateofChange | 004")]
        [Property("Compliance", "A & C Non-Exclusive RateofChange | 005")]
        [Property("Compliance", "A & C Non-Exclusive RateofChange | 006")]
        public async Task LimitStateFilterDeliversOnlyEventsOfThatStateAsync()
        {
            (NodeId Type, bool Exclusive)[] types =
            [
                (ObjectTypeIds.ExclusiveDeviationAlarmType, true),
                (ObjectTypeIds.ExclusiveRateOfChangeAlarmType, true),
                (ObjectTypeIds.NonExclusiveDeviationAlarmType, false),
                (ObjectTypeIds.NonExclusiveRateOfChangeAlarmType, false)
            ];
            (string Name, NodeId ExclusiveState)[] states =
            [
                ("HighHigh", ObjectIds.ExclusiveLimitStateMachineType_HighHigh),
                ("High", ObjectIds.ExclusiveLimitStateMachineType_High),
                ("Low", ObjectIds.ExclusiveLimitStateMachineType_Low),
                ("LowLow", ObjectIds.ExclusiveLimitStateMachineType_LowLow)
            ];
            var filters = new List<EventFilter>();
            var labels = new List<string>();
            foreach ((NodeId type, bool exclusive) in types)
            {
                foreach ((string name, NodeId exclusiveState) in states)
                {
                    SimpleAttributeOperand stateField = exclusive
                        ? AlarmsAndConditionsEventProbe.Select(
                            ObjectTypeIds.ExclusiveLimitAlarmType,
                            BrowseNames.LimitState, BrowseNames.CurrentState, BrowseNames.Id)
                        : AlarmsAndConditionsEventProbe.Select(
                            ObjectTypeIds.NonExclusiveLimitAlarmType, name + "State", BrowseNames.Id);
                    filters.Add(new EventFilter
                    {
                        SelectClauses = [AlarmsAndConditionsEventProbe.SelectConditionId(), stateField],
                        WhereClause = OfTypeAnd(
                            type,
                            FilterOperator.Equals,
                            stateField,
                            exclusive ? new Variant(exclusiveState) : new Variant(true))
                    });
                    labels.Add($"{type}/{name}");
                }
            }

            await using AlarmsAndConditionsEventProbe probe =
                await AlarmsAndConditionsEventProbe.CreateAsync(Session, [.. filters]).ConfigureAwait(false);
            for (int i = 0; i < filters.Count; i++)
            {
                Assert.That(StatusCode.IsGood(probe.Results[i].StatusCode), Is.True,
                    $"{labels[i]}: {probe.Results[i].StatusCode}");
            }

            bool all = await probe.WaitForAsync(
                p => Enumerable.Range(0, filters.Count).All(i => p.Events(i).Count > 0),
                TimeSpan.FromSeconds(120)).ConfigureAwait(false);
            Assert.That(
                all,
                Is.True,
                "Every limit state filter receives events within an alarm cycle; missing: " +
                string.Join(", ", Enumerable.Range(0, filters.Count).Where(i => probe.Events(i).Count == 0)
                    .Select(i => labels[i])));

            for (int i = 0; i < filters.Count; i++)
            {
                bool exclusive = types[i / states.Length].Exclusive;
                NodeId expectedState = states[i % states.Length].ExclusiveState;
                foreach (ArrayOf<Variant> e in probe.Events(i))
                {
                    if (exclusive)
                    {
                        Assert.That(e[1].TryGetValue(out NodeId state) && state == expectedState, Is.True,
                            $"{labels[i]} delivered an event in state {e[1]}");
                    }
                    else
                    {
                        Assert.That(e[1].TryGetValue(out bool inState) && inState, Is.True,
                            $"{labels[i]} delivered an event outside the state");
                    }
                }
            }
        }

        // ---------------------------------------------------------------
        // State changes of the discrete alarms (test case 002)
        // ---------------------------------------------------------------

        /// <summary>
        /// The discrete alarms of the simulation go active and back to normal
        /// with their boolean source; the events alternate ActiveState.
        /// </summary>
        [TestCase("DiscreteAlarmType")]
        [TestCase("OffNormalAlarmType")]
        [TestCase("SystemOffNormalAlarmType")]
        [Property("Compliance", "A & C Discrete | 002")]
        [Property("Compliance", "A & C Discrete | 004")]
        [Property("Compliance", "A & C OffNormal | 002")]
        [Property("Compliance", "A & C SystemOffNormal | 002")]
        public async Task DiscreteAlarmReportsActiveAndNormalOnStateChangeAsync(string instancePrefix)
        {
            NodeId alarm = RequireCttAlarm(instancePrefix);
            await using AlarmEventCollector collector = await AlarmEventCollector.CreateAsync(Session)
                .ConfigureAwait(false);
            collector.Reset();
            await collector.WaitForEventAsync(alarm, e => IsActive(e) == true, s_cycle).ConfigureAwait(false);
            await collector.WaitForEventAsync(alarm, e => IsActive(e) == false, s_cycle).ConfigureAwait(false);

            List<EventFieldList> events = collector.EventLog[alarm];
            bool?[] active = [.. events.Select(IsActive).Where(a => a != null)];
            Assert.That(active, Does.Contain(true).And.Contain(false));
        }

        // ---------------------------------------------------------------
        // Acknowledge, Confirm and Comment error cases
        // ---------------------------------------------------------------

        /// <summary>
        /// Two Sessions receive the same event; the second Acknowledge of the same
        /// EventId fails with Bad_ConditionBranchAlreadyAcked.
        /// </summary>
        [Test]
        [Property("Compliance", "A & C Acknowledge | Err-001")]
        public async Task AcknowledgeFromSecondSessionAfterFirstReturnsAlreadyAckedAsync()
        {
            NodeId alarm = RequireCttAlarm("AlarmConditionType");
            await NormalizeAlarmAsync(alarm).ConfigureAwait(false);
            ISession other = await OpenAuxSessionAsync().ConfigureAwait(false);
            try
            {
                await using AlarmEventCollector first = await AlarmEventCollector.CreateAsync(Session)
                    .ConfigureAwait(false);
                await using AlarmEventCollector second = await AlarmEventCollector.CreateAsync(other)
                    .ConfigureAwait(false);
                ByteString eventId = await ActivateUnackedAsync(alarm, first).ConfigureAwait(false);
                await second.WaitForEventAsync(alarm, e => EventIdOf(e) == eventId, s_cycle).ConfigureAwait(false);

                CallMethodResult ack = await CallMethodOnAlarmAsync(
                    alarm, MethodIds.AcknowledgeableConditionType_Acknowledge,
                    new Variant(eventId), new Variant(new LocalizedText("en", "first session"))).ConfigureAwait(false);
                InconclusiveOnRace(ack.StatusCode);
                Assert.That(ack.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good));
                await second.WaitForEventAsync(alarm, e => IsAcked(e) == true, s_cycle).ConfigureAwait(false);

                CallMethodResult again = await CallMethodOnSessionAsync(
                    other, alarm, MethodIds.AcknowledgeableConditionType_Acknowledge,
                    new Variant(eventId), new Variant(new LocalizedText("en", "second session"))).ConfigureAwait(false);
                Assert.That(again.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadConditionBranchAlreadyAcked));
            }
            finally
            {
                await other.CloseAsync(2000, true, CancellationToken.None).ConfigureAwait(false);
                other.Dispose();
                await NormalizeAlarmAsync(alarm).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "A & C Acknowledge | Err-002")]
        public async Task AcknowledgeTwiceWithTheSameEventIdReturnsAlreadyAckedAsync()
        {
            NodeId alarm = RequireCttAlarm("AlarmConditionType");
            await NormalizeAlarmAsync(alarm).ConfigureAwait(false);
            await using AlarmEventCollector collector = await AlarmEventCollector.CreateAsync(Session)
                .ConfigureAwait(false);
            try
            {
                ByteString eventId = await ActivateUnackedAsync(alarm, collector).ConfigureAwait(false);
                CallMethodResult ack = await CallMethodOnAlarmAsync(
                    alarm, MethodIds.AcknowledgeableConditionType_Acknowledge,
                    new Variant(eventId), new Variant(LocalizedText.Null)).ConfigureAwait(false);
                InconclusiveOnRace(ack.StatusCode);
                Assert.That(ack.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good), "Acknowledge with NULL comment");
                await collector.WaitForEventAsync(alarm, e => IsAcked(e) == true, s_cycle).ConfigureAwait(false);

                CallMethodResult again = await CallMethodOnAlarmAsync(
                    alarm, MethodIds.AcknowledgeableConditionType_Acknowledge,
                    new Variant(eventId), new Variant(new LocalizedText("en", "again"))).ConfigureAwait(false);
                Assert.That(again.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadConditionBranchAlreadyAcked));
            }
            finally
            {
                await NormalizeAlarmAsync(alarm).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "A & C Acknowledge | Err-003")]
        [Property("Compliance", "A & C Confirm | Err-006")]
        public async Task AcknowledgeOrConfirmWithUnknownEventIdReturnsEventIdUnknownAsync()
        {
            NodeId alarm = RequireCttAlarm("AlarmConditionType");
            var random = new Random(4130);
            foreach (NodeId method in new[]
            {
                MethodIds.AcknowledgeableConditionType_Acknowledge,
                MethodIds.AcknowledgeableConditionType_Confirm
            })
            {
                for (int i = 0; i < 3; i++)
                {
                    byte[] unknown = new byte[16];
                    random.NextBytes(unknown);
                    CallMethodResult result = await CallMethodOnAlarmAsync(
                        alarm, method, new Variant(ByteString.From(unknown)),
                        new Variant(new LocalizedText("en", "unknown event"))).ConfigureAwait(false);
                    Assert.That(result.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadEventIdUnknown), $"{method}");
                }
            }
        }

        /// <summary>
        /// Confirm with the EventId of a condition but the ConditionId of another
        /// condition, and AddComment the same way: Bad_EventIdUnknown (Part 9 §5.5.6).
        /// </summary>
        [Test]
        [Property("Compliance", "A & C Comment | Err-006")]
        public async Task AddCommentWithEventIdOfAnotherConditionReturnsEventIdUnknownAsync()
        {
            NodeId[] alarms = [.. AlarmInstances.Values.Take(2)];
            Assert.That(alarms, Has.Length.EqualTo(2));
            ByteString eventIdOfFirst = await WaitForEventIdAsync(alarms[0]).ConfigureAwait(false);
            Assert.That(eventIdOfFirst.IsNull, Is.False);

            CallMethodResult result = await CallMethodOnAlarmAsync(
                alarms[1], MethodIds.ConditionType_AddComment,
                new Variant(eventIdOfFirst), new Variant(new LocalizedText("en", "wrong condition"))).ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadEventIdUnknown));
        }

        /// <summary>
        /// Confirm of an already confirmed event with another comment:
        /// Bad_ConditionBranchAlreadyConfirmed and the comment is unchanged.
        /// </summary>
        [Test]
        [Property("Compliance", "A & C Confirm | Err-001")]
        [Property("Compliance", "A & C Confirm | Err-005")]
        public async Task ConfirmAlreadyConfirmedEventKeepsCommentAndReturnsAlreadyConfirmedAsync()
        {
            NodeId alarm = RequireCttAlarm("AlarmConditionType");
            await NormalizeAlarmAsync(alarm).ConfigureAwait(false);
            await using AlarmEventCollector collector = await AlarmEventCollector.CreateAsync(Session)
                .ConfigureAwait(false);
            try
            {
                ByteString confirmEventId = await ActivateAndAcknowledgeAsync(alarm, collector).ConfigureAwait(false);
                string comment = "confirm-" + Guid.NewGuid().ToString("N");
                CallMethodResult confirm = await CallMethodOnAlarmAsync(
                    alarm, MethodIds.AcknowledgeableConditionType_Confirm,
                    new Variant(confirmEventId), new Variant(LocalizedText.Null)).ConfigureAwait(false);
                InconclusiveOnRace(confirm.StatusCode);
                Assert.That(confirm.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good), "Confirm with NULL comment");
                EventFieldList confirmed = await collector.WaitForEventAsync(
                    alarm, e => IsConfirmed(e) == true, s_cycle).ConfigureAwait(false);
                AlarmEventCollector.TryGetLocalizedText(
                    confirmed, AlarmEventCollector.FieldIndex.Comment, out LocalizedText before);

                for (int i = 0; i < 2; i++)
                {
                    CallMethodResult again = await CallMethodOnAlarmAsync(
                        alarm, MethodIds.AcknowledgeableConditionType_Confirm,
                        new Variant(confirmEventId), new Variant(new LocalizedText("en", comment))).ConfigureAwait(false);
                    Assert.That(again.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadConditionBranchAlreadyConfirmed));
                }
                DataValue after = await ReadChildValueAsync(alarm, BrowseNames.Comment).ConfigureAwait(false);
                Assert.That(after.WrappedValue.TryGetValue(out LocalizedText afterText), Is.True);
                Assert.That(afterText.Text, Is.Not.EqualTo(comment), "The rejected comment is ignored.");
                Assert.That(afterText.Text, Is.EqualTo(before.Text));
            }
            finally
            {
                await NormalizeAlarmAsync(alarm).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "A & C Confirm | Err-002")]
        [Property("Compliance", "A & C Confirm | Err-007")]
        public async Task ConfirmWithUnknownConditionIdReturnsNodeIdUnknownAsync()
        {
            NodeId alarm = RequireCttAlarm("AlarmConditionType");
            ByteString eventId = await WaitForEventIdAsync(alarm).ConfigureAwait(false);
            NodeId unknown = new NodeId("Alarms.NoSuchCondition." + Guid.NewGuid().ToString("N"), alarm.NamespaceIndex);
            CallMethodResult result = await CallMethodOnAlarmAsync(
                unknown, MethodIds.AcknowledgeableConditionType_Confirm,
                new Variant(eventId), new Variant(new LocalizedText("en", "unknown condition"))).ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadNodeIdUnknown));
        }

        /// <summary>
        /// Err-003: the ObjectId is a Node that is no Condition (the Server object):
        /// Bad_NodeIdUnknown or Bad_MethodInvalid (Err-009). Err-008: the ObjectId
        /// is the ConditionType node: Bad_NodeIdInvalid (Part 9 Table 31).
        /// </summary>
        [Test]
        [Property("Compliance", "A & C Confirm | Err-003")]
        [Property("Compliance", "A & C Confirm | Err-008")]
        [Property("Compliance", "A & C Confirm | Err-009")]
        public async Task ConfirmOnANodeThatIsNoConditionIsRejectedAsync()
        {
            NodeId alarm = RequireCttAlarm("AlarmConditionType");
            ByteString eventId = await WaitForEventIdAsync(alarm).ConfigureAwait(false);
            var comment = new Variant(new LocalizedText("en", "no condition"));

            CallMethodResult onServer = await CallMethodOnAlarmAsync(
                ObjectIds.Server, MethodIds.AcknowledgeableConditionType_Confirm,
                new Variant(eventId), comment).ConfigureAwait(false);
            Assert.That(
                onServer.StatusCode,
                Is.AnyOf((StatusCode)StatusCodes.BadNodeIdUnknown, (StatusCode)StatusCodes.BadMethodInvalid));

            CallMethodResult onType = await CallMethodOnAlarmAsync(
                ObjectTypeIds.ConditionType, MethodIds.AcknowledgeableConditionType_Confirm,
                new Variant(eventId), comment).ConfigureAwait(false);
            Assert.That(onType.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadNodeIdInvalid));
        }

        /// <summary>
        /// 002: AddComment, then Confirm with a NULL comment keeps the comment.
        /// 003: Confirm with an empty comment sets an empty comment.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        [Property("Compliance", "A & C Confirm | 002")]
        [Property("Compliance", "A & C Confirm | 003")]
        public async Task ConfirmCommentHandlingAsync(bool nullComment)
        {
            NodeId alarm = RequireCttAlarm("AlarmConditionType");
            await NormalizeAlarmAsync(alarm).ConfigureAwait(false);
            await using AlarmEventCollector collector = await AlarmEventCollector.CreateAsync(Session)
                .ConfigureAwait(false);
            try
            {
                ByteString confirmEventId = await ActivateAndAcknowledgeAsync(alarm, collector).ConfigureAwait(false);
                string comment = "before-confirm-" + Guid.NewGuid().ToString("N");
                if (nullComment)
                {
                    CallMethodResult added = await CallMethodOnAlarmAsync(
                        alarm, MethodIds.ConditionType_AddComment,
                        new Variant(confirmEventId), new Variant(new LocalizedText("en", comment))).ConfigureAwait(false);
                    InconclusiveOnRace(added.StatusCode);
                    Assert.That(added.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good));
                    EventFieldList commented = await collector.WaitForEventAsync(
                        alarm,
                        e => AlarmEventCollector.TryGetLocalizedText(e, AlarmEventCollector.FieldIndex.Comment, out LocalizedText c) &&
                            c.Text == comment,
                        s_cycle).ConfigureAwait(false);
                    confirmEventId = EventIdOf(commented);
                }

                collector.Reset();
                CallMethodResult confirm = await CallMethodOnAlarmAsync(
                    alarm, MethodIds.AcknowledgeableConditionType_Confirm,
                    new Variant(confirmEventId),
                    new Variant(nullComment ? LocalizedText.Null : new LocalizedText("en", string.Empty)))
                    .ConfigureAwait(false);
                InconclusiveOnRace(confirm.StatusCode);
                Assert.That(confirm.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good));
                EventFieldList confirmed = await collector.WaitForEventAsync(
                    alarm, e => IsConfirmed(e) == true, s_cycle).ConfigureAwait(false);
                AlarmEventCollector.TryGetLocalizedText(
                    confirmed, AlarmEventCollector.FieldIndex.Comment, out LocalizedText text);
                Assert.That(text.Text ?? string.Empty, Is.EqualTo(nullComment ? comment : string.Empty));
            }
            finally
            {
                await NormalizeAlarmAsync(alarm).ConfigureAwait(false);
            }
        }

        // ---------------------------------------------------------------
        // Enable / Disable
        // ---------------------------------------------------------------

        /// <summary>
        /// Disabling an active condition reports EnabledState FALSE with Retain
        /// FALSE; ConditionRefresh then omits it, and it returns after Enable.
        /// </summary>
        [Test]
        [Property("Compliance", "A & C Enable | 004")]
        public async Task DisabledActiveConditionLeavesTheRefreshUntilEnabledAsync()
        {
            NodeId alarm = RequireCttAlarm("AlarmConditionType");
            await NormalizeAlarmAsync(alarm).ConfigureAwait(false);
            await using AlarmEventCollector collector = await AlarmEventCollector.CreateAsync(Session)
                .ConfigureAwait(false);
            try
            {
                await ActivateUnackedAsync(alarm, collector).ConfigureAwait(false);
                collector.Reset();
                await AssertCallGoodAsync(alarm, MethodIds.ConditionType_Disable).ConfigureAwait(false);
                EventFieldList disabled = await collector.WaitForEventAsync(
                    alarm, e => IsEnabled(e) == false, s_cycle).ConfigureAwait(false);
                Assert.That(Bool(disabled, AlarmEventCollector.FieldIndex.Retain), Is.False, "Retain of a disabled condition");

                collector.Reset();
                await collector.ConditionRefreshAsync().ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                Assert.That(collector.HasEvents(alarm), Is.False, "A disabled condition is not refreshed.");

                await AssertCallGoodAsync(alarm, MethodIds.ConditionType_Enable).ConfigureAwait(false);
                await collector.WaitForEventAsync(alarm, e => IsEnabled(e) == true, s_cycle).ConfigureAwait(false);
            }
            finally
            {
                await NormalizeAlarmAsync(alarm).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "A & C Enable | 005")]
        [Property("Compliance", "A & C Enable | 014")]
        public async Task DisableAnAlreadyDisabledConditionIsRejectedAsync()
        {
            NodeId alarm = RequireCttAlarm("ExclusiveLevelAlarmType");
            try
            {
                await CallMethodOnAlarmAsync(alarm, MethodIds.ConditionType_Disable).ConfigureAwait(false);
                CallMethodResult again = await CallMethodOnAlarmAsync(alarm, MethodIds.ConditionType_Disable)
                    .ConfigureAwait(false);
                Assert.That(again.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadConditionAlreadyDisabled));
            }
            finally
            {
                await CallMethodOnAlarmAsync(alarm, MethodIds.ConditionType_Enable).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "A & C Enable | 006")]
        [Property("Compliance", "A & C Enable | 015")]
        public async Task EnableAnAlreadyEnabledConditionIsRejectedAsync()
        {
            NodeId alarm = RequireCttAlarm("ExclusiveLevelAlarmType");
            await CallMethodOnAlarmAsync(alarm, MethodIds.ConditionType_Enable).ConfigureAwait(false);
            CallMethodResult again = await CallMethodOnAlarmAsync(alarm, MethodIds.ConditionType_Enable)
                .ConfigureAwait(false);
            Assert.That(again.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadConditionAlreadyEnabled));
        }

        /// <summary>
        /// One Call with Enable, Disable, Disable, Enable on four conditions whose
        /// states were prepared to make every call valid.
        /// </summary>
        [Test]
        [Property("Compliance", "A & C Enable | 008")]
        [Property("Compliance", "A & C Enable | 009")]
        [Property("Compliance", "A & C Enable | 013")]
        public async Task EnableAndDisableSeveralConditionsInOneCallAsync()
        {
            NodeId[] alarms = [.. AlarmInstances.Values.Take(4)];
            Assert.That(alarms, Has.Length.EqualTo(4));
            try
            {
                await CallMethodOnAlarmAsync(alarms[0], MethodIds.ConditionType_Disable).ConfigureAwait(false);
                await CallMethodOnAlarmAsync(alarms[1], MethodIds.ConditionType_Enable).ConfigureAwait(false);
                await CallMethodOnAlarmAsync(alarms[2], MethodIds.ConditionType_Enable).ConfigureAwait(false);
                await CallMethodOnAlarmAsync(alarms[3], MethodIds.ConditionType_Disable).ConfigureAwait(false);

                NodeId[] methods =
                [
                    MethodIds.ConditionType_Enable,
                    MethodIds.ConditionType_Disable,
                    MethodIds.ConditionType_Disable,
                    MethodIds.ConditionType_Enable
                ];
                CallResponse response = await Session.CallAsync(
                    null,
                    alarms.Select((a, i) => new CallMethodRequest { ObjectId = a, MethodId = methods[i] })
                        .ToArray().ToArrayOf(),
                    CancellationToken.None).ConfigureAwait(false);
                Assert.That(response.Results.Count, Is.EqualTo(4));
                for (int i = 0; i < 4; i++)
                {
                    Assert.That(response.Results[i].StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good), $"Call {i}");
                }
                Assert.That(await ReadStateBoolAsync(alarms[0], BrowseNames.EnabledState).ConfigureAwait(false), Is.True);
                Assert.That(await ReadStateBoolAsync(alarms[1], BrowseNames.EnabledState).ConfigureAwait(false), Is.False);
                Assert.That(await ReadStateBoolAsync(alarms[2], BrowseNames.EnabledState).ConfigureAwait(false), Is.False);
                Assert.That(await ReadStateBoolAsync(alarms[3], BrowseNames.EnabledState).ConfigureAwait(false), Is.True);
            }
            finally
            {
                foreach (NodeId alarm in alarms)
                {
                    await CallMethodOnAlarmAsync(alarm, MethodIds.ConditionType_Enable).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Disable and Enable every configured condition through the method of the
        /// type definition; EnabledState, Retain and the TransitionTime follow.
        /// </summary>
        [Test]
        [Property("Compliance", "A & C Enable | 010")]
        public async Task DisableAndEnableEveryConditionThroughTheTypeDefinitionMethodAsync()
        {
            foreach ((string name, NodeId alarm) in AlarmInstances)
            {
                try
                {
                    DateTime before = DateTime.UtcNow.AddSeconds(-1);
                    await AssertCallGoodAsync(alarm, MethodIds.ConditionType_Disable).ConfigureAwait(false);
                    Assert.That(await ReadStateBoolAsync(alarm, BrowseNames.EnabledState).ConfigureAwait(false), Is.False, name);
                    DataValue retain = await ReadChildValueAsync(alarm, BrowseNames.Retain).ConfigureAwait(false);
                    Assert.That(retain.WrappedValue.TryGetValue(out bool r) && !r, Is.True, $"Retain of disabled {name}");
                    await AssertTransitionTimeAsync(alarm, before, name).ConfigureAwait(false);

                    before = DateTime.UtcNow.AddSeconds(-1);
                    await AssertCallGoodAsync(alarm, MethodIds.ConditionType_Enable).ConfigureAwait(false);
                    Assert.That(await ReadStateBoolAsync(alarm, BrowseNames.EnabledState).ConfigureAwait(false), Is.True, name);
                    await AssertTransitionTimeAsync(alarm, before, name).ConfigureAwait(false);
                }
                finally
                {
                    await CallMethodOnAlarmAsync(alarm, MethodIds.ConditionType_Enable).ConfigureAwait(false);
                }
            }
        }

        private async Task AssertTransitionTimeAsync(NodeId alarm, DateTime notBefore, string name)
        {
            DataValue value = await ReadChildValueAsync(alarm, BrowseNames.EnabledState, BrowseNames.TransitionTime)
                .ConfigureAwait(false);
            if (value.StatusCode == StatusCodes.BadNodeIdUnknown)
            {
                return; // TransitionTime is optional (Part 9 §5.5.2)
            }
            Assert.That(value.WrappedValue.TryGetValue(out DateTimeUtc utc), Is.True,
                $"EnabledState/TransitionTime of {name}: '{value.WrappedValue}' {value.StatusCode}");
            DateTime t = utc.ToDateTime();
            Assert.That(t, Is.InRange(notBefore, DateTime.UtcNow.AddSeconds(1)), $"EnabledState/TransitionTime of {name}");
        }

        /// <summary>
        /// 011: a disabled condition is not raised while its source keeps moving.
        /// 012: once enabled it is raised again.
        /// </summary>
        [Test]
        [Property("Compliance", "A & C Enable | 011")]
        [Property("Compliance", "A & C Enable | 012")]
        public async Task DisabledConditionIsNotRaisedAndEnabledConditionIsAsync()
        {
            NodeId alarm = RequireCttAlarm("ExclusiveLevelAlarmType");
            await using AlarmEventCollector collector = await AlarmEventCollector.CreateAsync(Session)
                .ConfigureAwait(false);
            try
            {
                await CallMethodOnAlarmAsync(alarm, MethodIds.ConditionType_Disable).ConfigureAwait(false);
                await collector.WaitForEventAsync(alarm, e => IsEnabled(e) == false, s_cycle).ConfigureAwait(false);
                collector.Reset();
                await WriteAlarmSourceValueAsync(alarm, new Variant(95)).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                Assert.That(collector.HasEvents(alarm), Is.False, "A disabled condition is not raised.");

                await AssertCallGoodAsync(alarm, MethodIds.ConditionType_Enable).ConfigureAwait(false);
                await collector.WaitForEventAsync(alarm, e => IsEnabled(e) == true, s_cycle).ConfigureAwait(false);
                collector.Reset();
                await collector.WaitForEventAsync(alarm, e => IsActive(e) != null, s_cycle).ConfigureAwait(false);
            }
            finally
            {
                await CallMethodOnAlarmAsync(alarm, MethodIds.ConditionType_Enable).ConfigureAwait(false);
            }
        }

        // ---------------------------------------------------------------
        // Shelving
        // ---------------------------------------------------------------
        /// <summary>
        /// OneShotShelved to TimedShelved (Part 9 §5.8.10, transition
        /// OneShotShelvedToTimedShelved). The alarm instances expose no
        /// ShelvingState node, so the methods are called on the Condition (as the
        /// CTT does) and the state is read from the events.
        /// </summary>
        [Test]
        [Property("Compliance", "A & C Shelving | 015")]
        public async Task OneShotShelvedAlarmCanBeTimedShelvedAsync()
        {
            NodeId alarm = await FindShelvableAlarmAsync().ConfigureAwait(false);
            SimpleAttributeOperand state = AlarmsAndConditionsEventProbe.Select(
                ObjectTypeIds.AlarmConditionType, BrowseNames.ShelvingState, BrowseNames.CurrentState, BrowseNames.Id);
            SimpleAttributeOperand transition = AlarmsAndConditionsEventProbe.Select(
                ObjectTypeIds.AlarmConditionType, BrowseNames.ShelvingState, BrowseNames.LastTransition, BrowseNames.Id);
            await using AlarmsAndConditionsEventProbe probe = await AlarmsAndConditionsEventProbe.CreateAsync(
                Session,
                new EventFilter
                {
                    SelectClauses = [AlarmsAndConditionsEventProbe.SelectConditionId(), state, transition],
                    WhereClause = new ContentFilter()
                }).ConfigureAwait(false);
            try
            {
                await CallMethodOnAlarmAsync(alarm, MethodIds.ShelvedStateMachineType_Unshelve).ConfigureAwait(false);
                await AssertCallGoodAsync(alarm, MethodIds.ShelvedStateMachineType_OneShotShelve).ConfigureAwait(false);
                Assert.That(
                    await probe.WaitForAsync(p => p.Events(0).Any(e => IsShelvingEvent(e, alarm, ObjectIds.ShelvedStateMachineType_OneShotShelved)), s_cycle)
                        .ConfigureAwait(false),
                    Is.True,
                    "OneShotShelve reports OneShotShelved.");

                await AssertCallGoodAsync(alarm, MethodIds.ShelvedStateMachineType_TimedShelve, new Variant(30000.0))
                    .ConfigureAwait(false);
                Assert.That(
                    await probe.WaitForAsync(p => p.Events(0).Any(e => IsShelvingEvent(e, alarm, ObjectIds.ShelvedStateMachineType_TimedShelved)), s_cycle)
                        .ConfigureAwait(false),
                    Is.True,
                    "TimedShelve of a OneShotShelved alarm reports TimedShelved.");
                ArrayOf<Variant> timed = probe.Events(0).Last(e => IsShelvingEvent(e, alarm, ObjectIds.ShelvedStateMachineType_TimedShelved));
                Assert.That(timed[2].TryGetValue(out NodeId lastTransition), Is.True, "ShelvingState/LastTransition/Id");
                Assert.That(lastTransition, Is.EqualTo(ObjectIds.ShelvedStateMachineType_OneShotShelvedToTimedShelved));
            }
            finally
            {
                await CallMethodOnAlarmAsync(alarm, MethodIds.ShelvedStateMachineType_Unshelve).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// MaxTimeShelved bounds TimedShelve: a longer ShelvingTime is rejected
        /// with Bad_ShelvingTimeOutOfRange (Part 9 §5.8.10.3).
        /// </summary>
        [Test]
        [Property("Compliance", "Best Practice – Alarm Handling | 003")]
        public async Task TimedShelveLongerThanMaxTimeShelvedIsRejectedAsync()
        {
            NodeId alarm = await FindShelvableAlarmAsync().ConfigureAwait(false);
            DataValue max = await ReadChildByBrowseAsync(alarm, BrowseNames.MaxTimeShelved).ConfigureAwait(false);
            Assert.That(max.WrappedValue.TryGetValue(out double maxTimeShelved), Is.True, "MaxTimeShelved is set.");
            Assert.That(maxTimeShelved, Is.GreaterThan(0).And.LessThan(double.MaxValue));
            try
            {
                await CallMethodOnAlarmAsync(alarm, MethodIds.ShelvedStateMachineType_Unshelve).ConfigureAwait(false);
                CallMethodResult result = await CallMethodOnAlarmAsync(
                    alarm, MethodIds.ShelvedStateMachineType_TimedShelve, new Variant(maxTimeShelved * 2))
                    .ConfigureAwait(false);
                Assert.That(result.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadShelvingTimeOutOfRange));
            }
            finally
            {
                await CallMethodOnAlarmAsync(alarm, MethodIds.ShelvedStateMachineType_Unshelve).ConfigureAwait(false);
            }
        }

        private static bool IsShelvingEvent(ArrayOf<Variant> e, NodeId alarm, NodeId expectedState)
        {
            return ConditionIdOf(e, 0) == alarm && e[1].TryGetValue(out NodeId s) && s == expectedState;
        }

        private async Task<NodeId> FindShelvableAlarmAsync()
        {
            foreach (NodeId alarm in AlarmInstances.Values)
            {
                BrowseResult children = await BrowseForwardAsync(alarm).ConfigureAwait(false);
                if (children.References.ToArray()!.Any(r => r.BrowseName.Name == BrowseNames.MaxTimeShelved))
                {
                    return alarm;
                }
            }
            Assert.Fail("No alarm of the simulation supports shelving (MaxTimeShelved).");
            return default;
        }

        private async Task<DataValue> ReadChildByBrowseAsync(NodeId parent, string name)
        {
            BrowseResult children = await BrowseForwardAsync(parent).ConfigureAwait(false);
            ReferenceDescription? child = children.References.ToArray()!.FirstOrDefault(r => r.BrowseName.Name == name);
            Assert.That(child, Is.Not.Null, $"{parent} has {name}");
            return await ReadAttributeAsync(ToNodeId(child!.NodeId), Attributes.Value).ConfigureAwait(false);
        }

        // ---------------------------------------------------------------
        // Select clauses (Shelving 001, Monitor Events 012)
        // ---------------------------------------------------------------

        /// <summary>
        /// Several MonitoredItems with a growing list of select clauses (starting
        /// with EventId, three fields more per item); each event carries exactly
        /// the requested fields.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        [Property("Compliance", "A & C Shelving | 001")]
        [Property("Compliance", "Monitor Events (Base Events) | 012")]
        public async Task GrowingSelectClausesDeliverExactlyTheRequestedFieldsAsync(bool shelvingFields)
        {
            List<SimpleAttributeOperand> fields =
            [
                AlarmsAndConditionsEventProbe.Select(ObjectTypeIds.BaseEventType, BrowseNames.EventId),
                AlarmsAndConditionsEventProbe.Select(ObjectTypeIds.BaseEventType, BrowseNames.EventType),
                AlarmsAndConditionsEventProbe.Select(ObjectTypeIds.BaseEventType, BrowseNames.SourceNode),
                AlarmsAndConditionsEventProbe.Select(ObjectTypeIds.BaseEventType, BrowseNames.SourceName),
                AlarmsAndConditionsEventProbe.Select(ObjectTypeIds.BaseEventType, BrowseNames.Time),
                AlarmsAndConditionsEventProbe.Select(ObjectTypeIds.BaseEventType, BrowseNames.ReceiveTime),
                AlarmsAndConditionsEventProbe.Select(ObjectTypeIds.BaseEventType, BrowseNames.LocalTime),
                AlarmsAndConditionsEventProbe.Select(ObjectTypeIds.BaseEventType, BrowseNames.Message),
                AlarmsAndConditionsEventProbe.Select(ObjectTypeIds.BaseEventType, BrowseNames.Severity)
            ];
            int conditionNameIndex = fields.Count;
            if (shelvingFields)
            {
                fields.AddRange(
                [
                    AlarmsAndConditionsEventProbe.Select(ObjectTypeIds.ConditionType, BrowseNames.ConditionName),
                    AlarmsAndConditionsEventProbe.Select(ObjectTypeIds.ConditionType, BrowseNames.Retain),
                    AlarmsAndConditionsEventProbe.Select(ObjectTypeIds.AlarmConditionType, BrowseNames.ActiveState, BrowseNames.Id),
                    AlarmsAndConditionsEventProbe.Select(ObjectTypeIds.AlarmConditionType, BrowseNames.SuppressedOrShelved),
                    AlarmsAndConditionsEventProbe.Select(ObjectTypeIds.AlarmConditionType, BrowseNames.MaxTimeShelved),
                    AlarmsAndConditionsEventProbe.Select(
                        ObjectTypeIds.AlarmConditionType, BrowseNames.ShelvingState, BrowseNames.CurrentState),
                    AlarmsAndConditionsEventProbe.Select(
                        ObjectTypeIds.AlarmConditionType, BrowseNames.ShelvingState, BrowseNames.CurrentState, BrowseNames.Id),
                    AlarmsAndConditionsEventProbe.Select(
                        ObjectTypeIds.AlarmConditionType, BrowseNames.ShelvingState, BrowseNames.UnshelveTime)
                ]);
            }

            ContentFilter where = shelvingFields ? OfType(ObjectTypeIds.AlarmConditionType) : new ContentFilter();
            var filters = new List<EventFilter>();
            for (int count = 1; ; count = Math.Min(count + 3, fields.Count))
            {
                filters.Add(new EventFilter { SelectClauses = fields.Take(count).ToArray().ToArrayOf(), WhereClause = where });
                if (count == fields.Count)
                {
                    break;
                }
            }

            await using AlarmsAndConditionsEventProbe probe =
                await AlarmsAndConditionsEventProbe.CreateAsync(Session, [.. filters]).ConfigureAwait(false);
            for (int i = 0; i < filters.Count; i++)
            {
                Assert.That(StatusCode.IsGood(probe.Results[i].StatusCode), Is.True, $"Item {i}: {probe.Results[i].StatusCode}");
                AssertNoSelectClauseErrors(probe.Results[i]);
            }
            // No ConditionRefresh: RefreshStart/RefreshEnd bypass the where clause
            // (Part 9 §5.5.7) and would satisfy the checks without one alarm event,
            // so wait for the events of the alarm simulation instead.
            bool all = await probe.WaitForAsync(
                p => Enumerable.Range(0, filters.Count).All(i => p.Events(i).Count > 0), s_cycle).ConfigureAwait(false);
            Assert.That(all, Is.True, "Every MonitoredItem receives events.");
            for (int i = 0; i < filters.Count; i++)
            {
                int expected = filters[i].SelectClauses.Count;
                Assert.That(probe.Events(i).All(e => e.Count == expected), Is.True, $"Item {i} gets {expected} fields.");
                Assert.That(probe.Events(i).All(e => e[0].TryGetValue(out ByteString id) && !id.IsEmpty), Is.True,
                    "The first field is the EventId.");
                if (expected > 1)
                {
                    Assert.That(probe.Events(i).Any(e => !IsRefreshType(e[1])), Is.True, $"Item {i} gets an ordinary event.");
                }
                if (shelvingFields && expected > conditionNameIndex)
                {
                    Assert.That(
                        probe.Events(i).All(e => e[conditionNameIndex].TryGetValue(out string? name) && !string.IsNullOrEmpty(name)),
                        Is.True,
                        $"Item {i} gets AlarmConditionType events (ConditionName set).");
                }
            }

            static bool IsRefreshType(Variant eventType)
            {
                return eventType.TryGetValue(out NodeId t) &&
                    (t == ObjectTypeIds.RefreshStartEventType || t == ObjectTypeIds.RefreshEndEventType);
            }
        }

        // ---------------------------------------------------------------
        // Where clauses (Monitor Events 002, 003, 007, 008, 009, 010)
        // ---------------------------------------------------------------

        /// <summary>
        /// Three operands combined with AND (002) and two with OR (003), on a
        /// numeric (Severity, UInt16), a Float literal and a String (SourceName)
        /// operand: every delivered event satisfies the filter.
        /// </summary>
        [Test]
        [Property("Compliance", "Monitor Events (Base Events) | 002")]
        [Property("Compliance", "Monitor Events (Base Events) | 003")]
        public async Task AndAndOrWhereClausesDeliverOnlyMatchingEventsAsync()
        {
            NodeId alarm = RequireCttAlarm("AlarmConditionType");
            DataValue sourceNameValue = await ReadChildValueAsync(alarm, BrowseNames.SourceName).ConfigureAwait(false);
            Assert.That(sourceNameValue.WrappedValue.TryGetValue(out string? sourceName), Is.True);

            SimpleAttributeOperand severity = AlarmsAndConditionsEventProbe.Select(ObjectTypeIds.BaseEventType, BrowseNames.Severity);
            SimpleAttributeOperand source = AlarmsAndConditionsEventProbe.Select(ObjectTypeIds.BaseEventType, BrowseNames.SourceName);
            SimpleAttributeOperand type = AlarmsAndConditionsEventProbe.Select(ObjectTypeIds.BaseEventType, BrowseNames.EventType);

            // (Severity >= 1) AND (Severity <= 1000.5f) AND (SourceName == sourceName)
            var and3 = new ContentFilter
            {
                Elements =
                [
                    Element(FilterOperator.And, new ElementOperand { Index = 1 }, new ElementOperand { Index = 2 }),
                    Element(FilterOperator.And, new ElementOperand { Index = 3 }, new ElementOperand { Index = 4 }),
                    Element(FilterOperator.Equals, source, new LiteralOperand(new Variant(sourceName))),
                    Element(FilterOperator.GreaterThanOrEqual, severity, new LiteralOperand(new Variant((ushort)1))),
                    Element(FilterOperator.LessThanOrEqual, severity, new LiteralOperand(new Variant(1000.5f)))
                ]
            };
            // (SourceName == sourceName) OR (SourceName == otherName): two ordinary
            // event branches, so each has to match on its own.
            string otherName = (await DistinctAlarmValuesAsync(BrowseNames.SourceName, 2, sourceName).ConfigureAwait(false))[1];
            var or2 = new ContentFilter
            {
                Elements =
                [
                    Element(FilterOperator.Or, new ElementOperand { Index = 1 }, new ElementOperand { Index = 2 }),
                    Element(FilterOperator.Equals, source, new LiteralOperand(new Variant(sourceName))),
                    Element(FilterOperator.Equals, source, new LiteralOperand(new Variant(otherName)))
                ]
            };
            await using AlarmsAndConditionsEventProbe probe = await AlarmsAndConditionsEventProbe.CreateAsync(
                Session,
                new EventFilter { SelectClauses = [type, severity, source], WhereClause = and3 },
                new EventFilter { SelectClauses = [type, severity, source], WhereClause = or2 }).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(probe.Results[0].StatusCode), Is.True, $"AND: {probe.Results[0].StatusCode}");
            Assert.That(StatusCode.IsGood(probe.Results[1].StatusCode), Is.True, $"OR: {probe.Results[1].StatusCode}");

            await probe.ConditionRefreshAsync().ConfigureAwait(false);
            bool both = await probe.WaitForAsync(
                p => p.Events(0).Any(e => !IsRefresh(e)) &&
                    p.Events(1).Any(e => !IsRefresh(e) && HasSource(e, sourceName)) &&
                    p.Events(1).Any(e => !IsRefresh(e) && HasSource(e, otherName)),
                s_cycle).ConfigureAwait(false);
            Assert.That(both, Is.True, "Both filters deliver events.");
            // RefreshStart/RefreshEnd are queued for every notifier item whatever its
            // filter (Part 9 §5.5.7 steps 1 and 4), so they are not checked here.
            foreach (ArrayOf<Variant> e in probe.Events(0).Where(e => !IsRefresh(e)))
            {
                Assert.That(e[2].TryGetValue(out string? s) && s == sourceName, Is.True, "AND: SourceName");
                Assert.That(e[1].TryGetValue(out ushort sev) && sev >= 1, Is.True, "AND: Severity");
            }
            foreach (ArrayOf<Variant> e in probe.Events(1).Where(e => !IsRefresh(e)))
            {
                Assert.That(HasSource(e, sourceName) || HasSource(e, otherName), Is.True, "OR");
            }

            static bool HasSource(ArrayOf<Variant> e, string? name)
            {
                return e[2].TryGetValue(out string? s) && s == name;
            }
        }

        /// <summary>
        /// Filters that can never be true (Severity == 5 AND Severity == 6,
        /// Severity &gt;= 5 AND Severity &lt;= 0) and a Like pattern on a number
        /// are either rejected with Bad_MonitoredItemFilterInvalid or accepted
        /// and deliver nothing.
        /// </summary>
        [Test]
        [Property("Compliance", "Monitor Events (Base Events) | 007")]
        [Property("Compliance", "Monitor Events (Base Events) | 009")]
        [Property("Compliance", "Monitor Events (Base Events) | 010")]
        public async Task ContradictoryWhereClausesAreRejectedOrMatchNothingAsync()
        {
            SimpleAttributeOperand severity = AlarmsAndConditionsEventProbe.Select(ObjectTypeIds.BaseEventType, BrowseNames.Severity);
            ContentFilter Both(FilterOperator a, ushort va, FilterOperator b, ushort vb)
            {
                return new ContentFilter
                {
                    Elements =
                    [
                        Element(FilterOperator.And, new ElementOperand { Index = 1 }, new ElementOperand { Index = 2 }),
                        Element(a, severity, new LiteralOperand(new Variant(va))),
                        Element(b, severity, new LiteralOperand(new Variant(vb)))
                    ]
                };
            }
            ContentFilter[] filters =
            [
                Both(FilterOperator.Equals, 5, FilterOperator.Equals, 6),
                Both(FilterOperator.GreaterThanOrEqual, 5, FilterOperator.LessThanOrEqual, 0),
                new ContentFilter
                {
                    Elements = [Element(FilterOperator.Like, severity, new LiteralOperand(new Variant("%abc")))]
                }
            ];
            SimpleAttributeOperand type = AlarmsAndConditionsEventProbe.Select(ObjectTypeIds.BaseEventType, BrowseNames.EventType);
            await using AlarmsAndConditionsEventProbe probe = await AlarmsAndConditionsEventProbe.CreateAsync(
                Session,
                [.. filters.Select(w => new EventFilter { SelectClauses = [type, severity], WhereClause = w })])
                .ConfigureAwait(false);
            await probe.ConditionRefreshAsync().ConfigureAwait(false);
            await probe.CollectAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            for (int i = 0; i < filters.Length; i++)
            {
                StatusCode code = probe.Results[i].StatusCode;
                Assert.That(
                    code,
                    Is.AnyOf((StatusCode)StatusCodes.Good, (StatusCode)StatusCodes.BadMonitoredItemFilterInvalid),
                    $"Filter {i}");
                if (StatusCode.IsGood(code))
                {
                    // RefreshStart/RefreshEnd bypass the where clause (Part 9 §5.5.7).
                    Assert.That(probe.Events(i).Where(e => !IsRefresh(e)), Is.Empty, $"Filter {i} matches no event.");
                }
            }
        }

        /// <summary>
        /// Three operands all combined with OR (004), AND and OR mixed (005) and a
        /// duplicated criterion (006): every delivered event satisfies the filter.
        /// </summary>
        [Test]
        [Property("Compliance", "Monitor Events (Base Events) | 004")]
        [Property("Compliance", "Monitor Events (Base Events) | 005")]
        [Property("Compliance", "Monitor Events (Base Events) | 006")]
        public async Task OrMixedAndDuplicateWhereClausesDeliverOnlyMatchingEventsAsync()
        {
            NodeId alarm = RequireCttAlarm("AlarmConditionType");
            DataValue sourceNameValue = await ReadChildValueAsync(alarm, BrowseNames.SourceName).ConfigureAwait(false);
            Assert.That(sourceNameValue.WrappedValue.TryGetValue(out string? sourceName), Is.True);
            SimpleAttributeOperand severity = AlarmsAndConditionsEventProbe.Select(ObjectTypeIds.BaseEventType, BrowseNames.Severity);
            SimpleAttributeOperand source = AlarmsAndConditionsEventProbe.Select(ObjectTypeIds.BaseEventType, BrowseNames.SourceName);
            SimpleAttributeOperand type = AlarmsAndConditionsEventProbe.Select(ObjectTypeIds.BaseEventType, BrowseNames.EventType);
            SimpleAttributeOperand condition = AlarmsAndConditionsEventProbe.Select(ObjectTypeIds.ConditionType, BrowseNames.ConditionName);
            DataValue conditionNameValue = await ReadChildValueAsync(alarm, BrowseNames.ConditionName).ConfigureAwait(false);
            Assert.That(conditionNameValue.WrappedValue.TryGetValue(out string? conditionName), Is.True);
            // The sample has fewer distinct SourceNames than OR branches, so 004 and
            // 005 tell the branches apart by ConditionName: every branch matches
            // ordinary condition events of its own, none relies on refresh markers.
            string[] names = await DistinctAlarmValuesAsync(BrowseNames.ConditionName, 3, conditionName).ConfigureAwait(false);
            var isSource = new LiteralOperand(new Variant(sourceName));
            var isFirst = new LiteralOperand(new Variant(names[0]));
            var isSecond = new LiteralOperand(new Variant(names[1]));
            var isThird = new LiteralOperand(new Variant(names[2]));

            // 004: (ConditionName == first) OR (ConditionName == second) OR (ConditionName == third)
            var or3 = new ContentFilter
            {
                Elements =
                [
                    Element(FilterOperator.Or, new ElementOperand { Index = 1 }, new ElementOperand { Index = 2 }),
                    Element(FilterOperator.Or, new ElementOperand { Index = 3 }, new ElementOperand { Index = 4 }),
                    Element(FilterOperator.Equals, condition, isFirst),
                    Element(FilterOperator.Equals, condition, isSecond),
                    Element(FilterOperator.Equals, condition, isThird)
                ]
            };
            // 005: ((ConditionName == first) AND (Severity >= 1)) OR (ConditionName == second)
            var mixed = new ContentFilter
            {
                Elements =
                [
                    Element(FilterOperator.Or, new ElementOperand { Index = 1 }, new ElementOperand { Index = 2 }),
                    Element(FilterOperator.And, new ElementOperand { Index = 3 }, new ElementOperand { Index = 4 }),
                    Element(FilterOperator.Equals, condition, isSecond),
                    Element(FilterOperator.Equals, condition, isFirst),
                    Element(FilterOperator.GreaterThanOrEqual, severity, new LiteralOperand(new Variant((ushort)1)))
                ]
            };
            // 006: (SourceName == source) AND (SourceName == source)
            var duplicate = new ContentFilter
            {
                Elements =
                [
                    Element(FilterOperator.And, new ElementOperand { Index = 1 }, new ElementOperand { Index = 2 }),
                    Element(FilterOperator.Equals, source, isSource),
                    Element(FilterOperator.Equals, source, isSource)
                ]
            };
            Func<ArrayOf<Variant>, bool>[] accepts =
            [
                e => names.Any(n => HasCondition(e, n)),
                e => (HasCondition(e, names[0]) && e[1].TryGetValue(out ushort sev) && sev >= 1) || HasCondition(e, names[1]),
                IsSource
            ];
            await using AlarmsAndConditionsEventProbe probe = await AlarmsAndConditionsEventProbe.CreateAsync(
                Session,
                new EventFilter { SelectClauses = [type, severity, source, condition], WhereClause = or3 },
                new EventFilter { SelectClauses = [type, severity, source, condition], WhereClause = mixed },
                new EventFilter { SelectClauses = [type, severity, source, condition], WhereClause = duplicate }).ConfigureAwait(false);
            for (int i = 0; i < 3; i++)
            {
                Assert.That(StatusCode.IsGood(probe.Results[i].StatusCode), Is.True, $"Filter {i}: {probe.Results[i].StatusCode}");
            }
            await probe.ConditionRefreshAsync().ConfigureAwait(false);
            bool all = await probe.WaitForAsync(
                p => names.All(n => p.Events(0).Any(e => !IsRefresh(e) && HasCondition(e, n))) &&
                    p.Events(1).Any(e => !IsRefresh(e) && HasCondition(e, names[0])) &&
                    p.Events(1).Any(e => !IsRefresh(e) && HasCondition(e, names[1])) &&
                    p.Events(2).Any(e => !IsRefresh(e) && IsSource(e)),
                s_cycle).ConfigureAwait(false);
            Assert.That(all, Is.True, "Every filter delivers events.");
            for (int i = 0; i < 3; i++)
            {
                Assert.That(
                    probe.Events(i).Where(e => !IsRefresh(e)).All(accepts[i]),
                    Is.True,
                    $"Filter {i} delivered an event it excludes.");
            }

            bool IsSource(ArrayOf<Variant> e)
            {
                return HasSource(e, sourceName);
            }

            static bool HasCondition(ArrayOf<Variant> e, string name)
            {
                return e[3].TryGetValue(out string? s) && s == name;
            }

            static bool HasSource(ArrayOf<Variant> e, string? name)
            {
                return e[2].TryGetValue(out string? s) && s == name;
            }
        }

        // ---------------------------------------------------------------
        // Suppression (003-004)
        // ---------------------------------------------------------------

        /// <summary>
        /// A where clause SuppressedOrShelved == TRUE delivers only suppressed
        /// alarms (003), one on SuppressedOrShelved == FALSE none of them (004).
        /// The simulation suppresses the analog alarm group while its
        /// MaintenanceMode variable is TRUE (the CTT scripts ask an operator to
        /// suppress, so they cannot run headless).
        /// </summary>
        [Test]
        [Property("Compliance", "A & C Suppression | 003")]
        [Property("Compliance", "A & C Suppression | 004")]
        public async Task SuppressedOrShelvedFilterSeparatesSuppressedAlarmsAsync()
        {
            NodeId maintenanceMode = NodeId.Null;
            foreach (ReferenceDescription r in (await BrowseForwardAsync(AlarmsFolderId).ConfigureAwait(false)).References.ToArray()!)
            {
                if (r.BrowseName.Name == "MaintenanceMode")
                {
                    maintenanceMode = ToNodeId(r.NodeId);
                }
            }
            Assert.That(maintenanceMode.IsNull, Is.False, "The simulation's MaintenanceMode suppression trigger.");

            SimpleAttributeOperand suppressedOrShelved = AlarmsAndConditionsEventProbe.Select(
                ObjectTypeIds.AlarmConditionType, BrowseNames.SuppressedOrShelved);
            SimpleAttributeOperand suppressed = AlarmsAndConditionsEventProbe.Select(
                ObjectTypeIds.AlarmConditionType, BrowseNames.SuppressedState, BrowseNames.Id);
            EventFilter Filter(bool value)
            {
                return new EventFilter
                {
                    SelectClauses = [AlarmsAndConditionsEventProbe.SelectConditionId(), suppressedOrShelved, suppressed],
                    WhereClause = OfTypeAnd(
                        ObjectTypeIds.AlarmConditionType, FilterOperator.Equals, suppressedOrShelved, new Variant(value))
                };
            }
            await using AlarmsAndConditionsEventProbe probe = await AlarmsAndConditionsEventProbe.CreateAsync(
                Session, Filter(true), Filter(false)).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(probe.Results[0].StatusCode), Is.True);
            Assert.That(StatusCode.IsGood(probe.Results[1].StatusCode), Is.True);
            try
            {
                await WriteValueAsync(maintenanceMode, new Variant(true)).ConfigureAwait(false);
                bool got = await probe.WaitForAsync(
                    p => p.Events(0).Any(e => !ConditionIdOf(e, 0).IsNull), s_cycle).ConfigureAwait(false);
                Assert.That(got, Is.True, "Suppressed alarms are reported through the SuppressedOrShelved == TRUE filter.");
                await probe.CollectAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);

                var suppressedIds = new HashSet<NodeId>();
                foreach (ArrayOf<Variant> e in probe.Events(0).Where(e => !ConditionIdOf(e, 0).IsNull))
                {
                    Assert.That(e[1].TryGetValue(out bool s) && s, Is.True, "Filter TRUE delivered an unsuppressed alarm.");
                    suppressedIds.Add(ConditionIdOf(e, 0));
                }
                foreach (ArrayOf<Variant> e in probe.Events(1).Where(e => !ConditionIdOf(e, 0).IsNull))
                {
                    Assert.That(e[1].TryGetValue(out bool s) && !s, Is.True, "Filter FALSE delivered a suppressed alarm.");
                }
            }
            finally
            {
                await WriteValueAsync(maintenanceMode, new Variant(false)).ConfigureAwait(false);
            }
        }

        private async Task WriteValueAsync(NodeId node, Variant value)
        {
            WriteResponse response = await Session.WriteAsync(
                null,
                new[] { new WriteValue { NodeId = node, AttributeId = Attributes.Value, Value = new DataValue(value) } }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(response.Results[0]), Is.True, $"Write {node}: {response.Results[0]}");
        }
        // ---------------------------------------------------------------
        // ConditionClasses (001-003)
        // ---------------------------------------------------------------

        /// <summary>
        /// A where clause on ConditionClassId delivers only conditions of that
        /// class; the simulation has Process, Maintenance and System conditions.
        /// </summary>
        [Test]
        [Property("Compliance", "A & C ConditionClasses | 001")]
        [Property("Compliance", "A & C ConditionClasses | 002")]
        [Property("Compliance", "A & C ConditionClasses | 003")]
        public async Task ConditionClassFilterDeliversOnlyConditionsOfThatClassAsync()
        {
            NodeId[] classes =
            [
                ObjectTypeIds.ProcessConditionClassType,
                ObjectTypeIds.MaintenanceConditionClassType,
                ObjectTypeIds.SystemConditionClassType
            ];
            SimpleAttributeOperand classId = AlarmsAndConditionsEventProbe.Select(
                ObjectTypeIds.ConditionType, BrowseNames.ConditionClassId);
            await using AlarmsAndConditionsEventProbe probe = await AlarmsAndConditionsEventProbe.CreateAsync(
                Session,
                [.. classes.Select(c => new EventFilter
                {
                    SelectClauses = [AlarmsAndConditionsEventProbe.SelectConditionId(), classId],
                    WhereClause = OfTypeAnd(ObjectTypeIds.ConditionType, FilterOperator.Equals, classId, new Variant(c))
                })]).ConfigureAwait(false);
            for (int i = 0; i < classes.Length; i++)
            {
                Assert.That(StatusCode.IsGood(probe.Results[i].StatusCode), Is.True, $"{classes[i]}: {probe.Results[i].StatusCode}");
            }
            await probe.ConditionRefreshAsync().ConfigureAwait(false);
            bool all = await probe.WaitForAsync(
                p => Enumerable.Range(0, classes.Length).All(i => p.Events(i).Any(e => !ConditionIdOf(e, 0).IsNull)),
                s_cycle).ConfigureAwait(false);
            Assert.That(all, Is.True,
                "Conditions of every class arrive; missing: " + string.Join(", ",
                    Enumerable.Range(0, classes.Length).Where(i => probe.Events(i).All(e => ConditionIdOf(e, 0).IsNull)).Select(i => classes[i])));
            for (int i = 0; i < classes.Length; i++)
            {
                Assert.That(
                    probe.Events(i).Where(e => !ConditionIdOf(e, 0).IsNull)
                        .All(e => e[1].TryGetValue(out NodeId c) && c == classes[i]),
                    Is.True,
                    $"Filter {classes[i]} delivered a condition of another class.");
            }
        }
        // ---------------------------------------------------------------
        // Basic
        // ---------------------------------------------------------------

        /// <summary>
        /// Every condition event has a concrete (non-abstract) EventType.
        /// </summary>
        [Test]
        [Property("Compliance", "A & C Basic | 003")]
        public async Task ConditionEventsHaveNonAbstractTypesAsync()
        {
            await using AlarmEventCollector collector = await AlarmEventCollector.CreateAsync(Session).ConfigureAwait(false);
            await collector.ConditionRefreshAsync().ConfigureAwait(false);
            NodeId first = AlarmInstances.Values.First();
            await collector.WaitForEventAsync(first, _ => true, s_cycle).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);

            var types = new HashSet<NodeId>();
            foreach (List<EventFieldList> events in collector.EventLog.Values)
            {
                foreach (EventFieldList e in events)
                {
                    if (e.EventFields[(int)AlarmEventCollector.FieldIndex.EventType].TryGetValue(out NodeId t))
                    {
                        types.Add(t);
                    }
                }
            }
            Assert.That(types, Is.Not.Empty);
            foreach (NodeId t in types)
            {
                DataValue isAbstract = await ReadAttributeAsync(t, Attributes.IsAbstract).ConfigureAwait(false);
                Assert.That(isAbstract.WrappedValue.TryGetValue(out bool a) && !a, Is.True, $"{t} is not abstract");
            }
        }

        // ---------------------------------------------------------------
        // Helpers
        // ---------------------------------------------------------------

        private async Task<ByteString> ActivateUnackedAsync(NodeId alarm, AlarmEventCollector collector)
        {
            collector.Reset();
            await WriteAlarmSourceValueAsync(alarm, new Variant(90)).ConfigureAwait(false);
            EventFieldList active = await collector.WaitForEventAsync(
                alarm, e => IsActive(e) == true && IsAcked(e) == false, s_cycle).ConfigureAwait(false);
            ByteString latest = await ReadEventIdAsync(alarm).ConfigureAwait(false);
            return latest.IsNull ? EventIdOf(active) : latest;
        }

        private async Task<ByteString> ActivateAndAcknowledgeAsync(NodeId alarm, AlarmEventCollector collector)
        {
            ByteString eventId = await ActivateUnackedAsync(alarm, collector).ConfigureAwait(false);
            collector.Reset();
            CallMethodResult ack = await CallMethodOnAlarmAsync(
                alarm, MethodIds.AcknowledgeableConditionType_Acknowledge,
                new Variant(eventId), new Variant(new LocalizedText("en", "ack before confirm"))).ConfigureAwait(false);
            InconclusiveOnRace(ack.StatusCode);
            Assert.That(ack.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good));
            EventFieldList acked = await collector.WaitForEventAsync(
                alarm, e => IsAcked(e) == true && IsConfirmed(e) == false, s_cycle).ConfigureAwait(false);
            ByteString latest = await ReadEventIdAsync(alarm).ConfigureAwait(false);
            return latest.IsNull ? EventIdOf(acked) : latest;
        }

        private async Task AssertCallGoodAsync(NodeId objectId, NodeId method, params Variant[] args)
        {
            CallMethodResult result = await CallMethodOnAlarmAsync(objectId, method, args).ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good), $"{method} on {objectId}");
        }

        /// <summary>
        /// The simulation replaced the EventId between read and call (CI load).
        /// </summary>
        private static void InconclusiveOnRace(StatusCode code)
        {
            if (code == StatusCodes.BadEventIdUnknown)
            {
                Assert.Inconclusive("The EventId raced with a newer event of the alarm simulation.");
            }
        }

        private static bool? IsActive(EventFieldList e) => Bool(e, AlarmEventCollector.FieldIndex.ActiveStateId);

        private static bool? IsAcked(EventFieldList e) => Bool(e, AlarmEventCollector.FieldIndex.AckedStateId);

        private static bool? IsConfirmed(EventFieldList e) => Bool(e, AlarmEventCollector.FieldIndex.ConfirmedStateId);

        private static bool? IsEnabled(EventFieldList e) => Bool(e, AlarmEventCollector.FieldIndex.EnabledStateId);

        private static bool? Bool(EventFieldList e, AlarmEventCollector.FieldIndex index)
        {
            return AlarmEventCollector.TryGetBoolean(e, index, out bool value) ? value : null;
        }

        private static ByteString EventIdOf(EventFieldList e)
        {
            return AlarmEventCollector.TryGetByteString(e, AlarmEventCollector.FieldIndex.EventId, out ByteString id)
                ? id
                : default;
        }

        /// <summary>
        /// The first field is the EventType: a RefreshStart or RefreshEnd event.
        /// </summary>
        private static bool IsRefresh(ArrayOf<Variant> e)
        {
            return e.Count > 0 && e[0].TryGetValue(out NodeId t) &&
                (t == ObjectTypeIds.RefreshStartEventType || t == ObjectTypeIds.RefreshEndEventType);
        }

        /// <summary>
        /// Returns <paramref name="count"/> distinct string values of the
        /// <paramref name="browseName"/> property of the CTT alarm instances,
        /// <paramref name="first"/> first, or marks the test inconclusive when the
        /// server exposes fewer.
        /// </summary>
        private async Task<string[]> DistinctAlarmValuesAsync(string browseName, int count, string? first)
        {
            var names = new List<string>();
            if (!string.IsNullOrEmpty(first))
            {
                names.Add(first);
            }
            foreach (NodeId alarm in AlarmInstances.Values)
            {
                if (names.Count >= count)
                {
                    break;
                }
                DataValue value = await ReadChildValueAsync(alarm, browseName).ConfigureAwait(false);
                if (value.WrappedValue.TryGetValue(out string? name) &&
                    !string.IsNullOrEmpty(name) &&
                    !names.Contains(name))
                {
                    names.Add(name);
                }
            }
            if (names.Count < count)
            {
                Assert.Inconclusive($"The alarm instances have only {names.Count} distinct {browseName} values; {count} are needed.");
            }
            return [.. names];
        }

        private static NodeId ConditionIdOf(ArrayOf<Variant> fields, int index)
        {
            return index < fields.Count && fields[index].TryGetValue(out NodeId id) ? id : NodeId.Null;
        }

        private static void AssertNoSelectClauseErrors(MonitoredItemCreateResult result)
        {
            if (result.FilterResult.TryGetValue(out EventFilterResult? filterResult) && filterResult != null)
            {
                Assert.That(
                    filterResult.SelectClauseResults.ToArray()!.All(StatusCode.IsGood),
                    Is.True,
                    "Select clause results: " + string.Join(", ", filterResult.SelectClauseResults.ToArray()!));
            }
        }

        private static ContentFilter OfType(NodeId type)
        {
            return new ContentFilter { Elements = [Element(FilterOperator.OfType, new LiteralOperand(new Variant(type)))] };
        }

        private static ContentFilter OfTypeAnd(NodeId type, FilterOperator op, SimpleAttributeOperand field, Variant value)
        {
            return new ContentFilter
            {
                Elements =
                [
                    Element(FilterOperator.And, new ElementOperand { Index = 1 }, new ElementOperand { Index = 2 }),
                    Element(FilterOperator.OfType, new LiteralOperand(new Variant(type))),
                    Element(op, field, new LiteralOperand(value))
                ]
            };
        }

        private static ContentFilterElement Element(FilterOperator op, params FilterOperand[] operands)
        {
            return new ContentFilterElement
            {
                FilterOperator = op,
                FilterOperands = operands.Select(o => new ExtensionObject(o)).ToArray().ToArrayOf()
            };
        }
    }
}
