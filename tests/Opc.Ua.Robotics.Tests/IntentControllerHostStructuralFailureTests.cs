// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Robotics.Server;
using Opc.Ua.RobotIntent;
using Opc.Ua.RobotIntent.Server;
using Opc.Ua.Tests;
using RiDataTypeIds = Opc.Ua.RobotIntent.DataTypeIds;
using RiNamespaces = Opc.Ua.RobotIntent.Namespaces;
using RiObjectTypeIds = Opc.Ua.RobotIntent.ObjectTypeIds;

namespace Opc.Ua.Robotics.Tests
{
    /// <summary>
    /// Verifies host refusals that protect narrowed Robot Intent interoperability claims.
    /// </summary>
    [TestFixture]
    public class IntentControllerHostStructuralFailureTests
    {
        [SetUp]
        public void SetUp()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create(true);
            ServiceMessageContext messageContext = ServiceMessageContext.Create(telemetry);
            messageContext.NamespaceUris.Append("urn:tests:robot-intent:instance");
            messageContext.NamespaceUris.Append(RiNamespaces.RobotIntent);
            m_context = new SystemContext(telemetry)
            {
                NamespaceUris = messageContext.NamespaceUris,
                EncodeableFactory = messageContext.Factory
            };
            m_executor = new RecordingExecutor();
        }

        [Test]
        public void SubmitIntentRejectsFastenJointNarrowingBeforeExecution()
        {
            using IntentControllerHost host = NewHost();

            IntentAdmission admission = host.SubmitIntent(m_context, null, new FastenIntentDataType
            {
                Joint = new NodeId("joint", 1),
                TargetTorque = 1.0
            });

            Assert.Multiple(() =>
            {
                Assert.That(admission.Accepted, Is.False);
                Assert.That(admission.Failure, Is.EqualTo(IntentFailureEnum.CapabilityNotSupported));
                Assert.That(admission.Message, Does.Contain("OPC 40450/40451"));
                Assert.That(m_executor.Started.ToArray(), Is.Empty);
            });
        }

        [Test]
        public void SubmitMissionRejectsFastenJointNarrowingBeforeCreatingMission()
        {
            using IntentControllerHost host = NewHost();

            MissionAdmission admission = host.SubmitMission(m_context, null, new MissionDataType
            {
                MissionId = "m1",
                Steps = new[]
                {
                    Step("s1", 1, new FastenIntentDataType
                    {
                        Joint = new NodeId("joint", 1),
                        TargetTorque = 1.0
                    })
                }
            });

            Assert.Multiple(() =>
            {
                Assert.That(admission.Accepted, Is.False);
                Assert.That(admission.Failure, Is.EqualTo(IntentFailureEnum.CapabilityNotSupported));
                Assert.That(admission.Message, Does.Contain("OPC 40450/40451"));
                Assert.That(m_executor.Started.ToArray(), Is.Empty);
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void MissionRejectsCyclesInNormalAndRecoveryEdges(bool useRecoveryEdge)
        {
            using var gate = new SemaphoreSlim(0);
            m_executor.Gate = gate;
            using IntentControllerHost host = NewHost();
            MissionStepDataType branch = Step("branch", 2, Move("branch"));
            if (useRecoveryEdge)
            {
                branch.ErrorPolicy = ErrorPolicyEnum.Fallback;
                branch.FallbackStepId = "target";
            }

            MissionAdmission admission = host.SubmitMission(m_context, null, new MissionDataType
            {
                MissionId = "cyclic",
                Steps = [Step("entry", 1, Move("entry")), branch, Step("target", 3, Move("target"))],
                Transitions = useRecoveryEdge
                    ? [Transition("entry", "branch"), Transition("target", "branch")]
                    : [Transition("entry", "branch"), Transition("target", "branch"), Transition("branch", "target")]
            });

            AssertInvalidGraph(admission);
        }

        [TestCase("entry")]
        [TestCase("recovery")]
        public void MissionRejectsNormalTransitionsIntoEntryOrRecovery(string target)
        {
            using IntentControllerHost host = NewHost();
            MissionStepDataType branch = Step("branch", 2, Move("branch"));
            branch.ErrorPolicy = ErrorPolicyEnum.Fallback;
            branch.FallbackStepId = "recovery";

            MissionAdmission admission = host.SubmitMission(m_context, null, new MissionDataType
            {
                MissionId = "incoming",
                Steps = [Step("entry", 1, Move("entry")), branch, Step("recovery", 3, Move("recovery"))],
                Transitions = [Transition("branch", target)]
            });

            AssertInvalidGraph(admission);
        }

        [Test]
        public void MissionRejectsSharedRecoveryTarget()
        {
            using IntentControllerHost host = NewHost();
            MissionStepDataType first = Step("first", 1, Move("first"));
            first.ErrorPolicy = ErrorPolicyEnum.Fallback;
            first.FallbackStepId = "recovery";
            MissionStepDataType second = Step("second", 2, Move("second"));
            second.ErrorPolicy = ErrorPolicyEnum.Compensate;
            second.FallbackStepId = "recovery";

            MissionAdmission admission = host.SubmitMission(m_context, null, new MissionDataType
            {
                MissionId = "shared",
                Steps = [first, second, Step("recovery", 3, Move("recovery"))]
            });

            AssertInvalidGraph(admission);
        }

        [TestCase(FilterOperator.Cast)]
        [TestCase(FilterOperator.Equals)]
        [TestCase(FilterOperator.InList)]
        [TestCase(FilterOperator.Like)]
        public void MissionValidatesEveryConditionElement(FilterOperator invalidOperator)
        {
            using IntentControllerHost host = NewHost();
            var condition = new ContentFilter();
            switch (invalidOperator)
            {
                case FilterOperator.Cast:
                    condition.Push(invalidOperator, Variant.From(1), Variant.From(global::Opc.Ua.DataTypeIds.String));
                    break;
                case FilterOperator.Equals:
                    condition.Push(invalidOperator, Variant.From(1), Variant.From("1"));
                    break;
                case FilterOperator.InList:
                    condition.Push(invalidOperator, Variant.From(new NodeId(42)), Variant.From(NodeId.Null));
                    break;
                case FilterOperator.Like:
                    condition.Push(invalidOperator, Variant.From("part"), Variant.From("["));
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(invalidOperator));
            }
            condition.Push(FilterOperator.IsNull, Variant.Null);

            AssertInvalidGraph(SubmitConditionalMission(host, condition));
        }

        [TestCase(true, true, true)]
        [TestCase(true, false, false)]
        [TestCase(false, true, false)]
        public void MissionConditionsSelectOnlyModelQualifiedCompletionFields(
            bool simpleAttribute,
            bool modelNamespace,
            bool expectedAccepted)
        {
            using IntentControllerHost host = NewHost();
            NamespaceTable namespaces = m_context.NamespaceUris;
            ushort fieldNamespace = modelNamespace
                ? (ushort)namespaces.GetIndex(RiNamespaces.RobotIntent)
                : (ushort)1;
            FilterOperand field = simpleAttribute
                ? CompletionField("Failure", fieldNamespace)
                : new AttributeOperand { AttributeId = Attributes.Value };
            var condition = new ContentFilter();
            condition.Push(FilterOperator.Equals, Variant.FromStructure(field), Variant.From(0));

            MissionAdmission admission = SubmitConditionalMission(host, condition);
            if (expectedAccepted)
            {
                Assert.That(admission.Accepted, Is.True, admission.Message);
            }
            else
            {
                AssertInvalidGraph(admission);
            }
        }

        [TestCase("s%", "s2")]
        [TestCase("S%", "s3")]
        public async Task MissionConditionsReadTypedCompletionFields(string pattern, string selected)
        {
            using IntentControllerHost host = NewHost();
            var condition = new ContentFilter();
            ContentFilterElement failure = condition.Push(FilterOperator.Equals,
                Variant.FromStructure(CompletionField("Failure")), Variant.From(0));
            ContentFilterElement attempt = condition.Push(FilterOperator.Like,
                Variant.FromStructure(CompletionField("IntentId")), Variant.From(pattern));
            condition.Push(FilterOperator.And, Variant.FromStructure(failure), Variant.FromStructure(attempt));
            MissionAdmission admission = host.SubmitMission(m_context, null, new MissionDataType
            {
                MissionId = "completion-record",
                Steps = [Step("s1", 1, Move("s1")), Step("s2", 2, Move("s2")), Step("s3", 3, Move("s3"))],
                Transitions = [Transition("s1", "s2", condition), Transition("s1", "s3")]
            });

            Assert.That(admission.Accepted, Is.True, admission.Message);
            await WaitAsync(() => MissionReached(ExecutionStateEnum.Succeeded)).ConfigureAwait(false);
            Assert.That(m_executor.Started.ToArray(), Is.EqualTo(new[] { "s1", selected }));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task InvalidDynamicConditionStopsOnlyWhenTheElementIsNeeded(bool unused)
        {
            using IntentControllerHost host = NewHost();
            var condition = new ContentFilter();
            condition.Push(FilterOperator.Like, Variant.From("subject"),
                Variant.FromStructure(CompletionField("IntentId")));
            if (unused)
            {
                condition.Push(FilterOperator.IsNull, Variant.Null);
            }
            MissionStepDataType first = Step("s1", 1, Move("s1"));
            first.Intent!.IntentId = "[";
            MissionAdmission admission = host.SubmitMission(m_context, null, new MissionDataType
            {
                MissionId = "dynamic-condition",
                Steps = [first, Step("s2", 2, Move("s2")), Step("s3", 3, Move("s3"))],
                Transitions = [Transition("s1", "s2", condition), Transition("s1", "s3")]
            });

            Assert.That(admission.Accepted, Is.True, admission.Message);
            await WaitAsync(() => MissionReached(ExecutionStateEnum.Succeeded) ||
                MissionReached(ExecutionStateEnum.Failed)).ConfigureAwait(false);
            MissionObjectState mission = m_executor.Added.OfType<MissionObjectState>().Single();
            Assert.Multiple(() =>
            {
                Assert.That(mission.ExecutionState!.Value,
                    Is.EqualTo(unused ? ExecutionStateEnum.Succeeded : ExecutionStateEnum.Failed));
                Assert.That(MissionFailure(mission),
                    Is.EqualTo(unused ? IntentFailureEnum.None : IntentFailureEnum.ConditionEvaluationFailed));
                Assert.That(m_executor.Started.ToArray(),
                    Is.EqualTo(unused ? s_unusedPatternPath : s_invalidPatternPath));
            });
        }

        [Test]
        public async Task MissionFailsWithNoTransitionWhenSelectedTransitionTargetsMissingStep()
        {
            IntentControllerHostOptions options = Options();
            options.MissionBranchingSupported = true;
            using IntentControllerHost host = NewHost(options);

            m_executor.Gate = new SemaphoreSlim(0);
            var missionData = new MissionDataType
            {
                MissionId = "m1",
                Steps = new[] { Step("s1", 1, Move("s1")), Step("s2", 2, Move("s2")) },
                Transitions = new[] { Transition("s1", "s2") }
            };

            MissionAdmission admission = host.SubmitMission(m_context, null, missionData);

            Assert.That(admission.Accepted, Is.True, admission.Message);
            await WaitAsync(() => !m_executor.Started.IsEmpty).ConfigureAwait(false);
            missionData.Steps = new[] { missionData.Steps[0] }.ToArrayOf();
            m_executor.Gate.Release();
            await WaitAsync(() => MissionReached(ExecutionStateEnum.Failed)).ConfigureAwait(false);

            MissionObjectState mission = m_executor.Added.OfType<MissionObjectState>().Single();
            Assert.Multiple(() =>
            {
                Assert.That(m_executor.Started.ToArray(), Is.EqualTo(s_stringValues1));
                Assert.That(mission.ExecutionState!.Value, Is.EqualTo(ExecutionStateEnum.Failed));
                Assert.That(MissionFailure(mission), Is.EqualTo(IntentFailureEnum.NoTransition));
            });
        }

        [Test]
        public async Task GraphedMissionSucceedsWhenFinalStepHasNoOutgoingTransition()
        {
            IntentControllerHostOptions options = Options();
            options.MissionBranchingSupported = true;
            using IntentControllerHost host = NewHost(options);

            MissionAdmission admission = host.SubmitMission(m_context, null, new MissionDataType
            {
                MissionId = "m1",
                Steps = new[] { Step("s1", 1, Move("s1")), Step("s2", 2, Move("s2")) },
                Transitions = new[] { Transition("s1", "s2") }
            });

            Assert.That(admission.Accepted, Is.True, admission.Message);
            await WaitAsync(() => MissionReached(ExecutionStateEnum.Succeeded)).ConfigureAwait(false);

            MissionObjectState mission = m_executor.Added.OfType<MissionObjectState>().Single();
            Assert.Multiple(() =>
            {
                Assert.That(m_executor.Started.ToArray(), Is.EqualTo(s_stringValues2));
                Assert.That(mission.ExecutionState!.Value, Is.EqualTo(ExecutionStateEnum.Succeeded));
                Assert.That(MissionFailure(mission), Is.EqualTo(IntentFailureEnum.None));
            });
        }

        [Test]
        public async Task BranchPointFailsWithNoTransitionWhenNoConditionMatches()
        {
            IntentControllerHostOptions options = Options();
            options.MissionBranchingSupported = true;
            using IntentControllerHost host = NewHost(options);

            MissionAdmission admission = host.SubmitMission(m_context, null, new MissionDataType
            {
                MissionId = "m1",
                Steps = new[] { Step("s1", 1, Move("s1")), Step("s2", 2, Move("s2")) },
                Transitions = new[] { Transition("s1", "s2", NonEmptyFilter()) }
            });

            Assert.That(admission.Accepted, Is.True, admission.Message);
            await WaitAsync(() => MissionReached(ExecutionStateEnum.Failed)).ConfigureAwait(false);

            MissionObjectState mission = m_executor.Added.OfType<MissionObjectState>().Single();
            Assert.Multiple(() =>
            {
                Assert.That(m_executor.Started.ToArray(), Is.EqualTo(s_stringValues1));
                Assert.That(mission.ExecutionState!.Value, Is.EqualTo(ExecutionStateEnum.Failed));
                Assert.That(MissionFailure(mission), Is.EqualTo(IntentFailureEnum.NoTransition));
            });
        }

        [Test]
        public async Task UngraphedMissionStillSucceedsSequentially()
        {
            using IntentControllerHost host = NewHost();

            MissionAdmission admission = host.SubmitMission(m_context, null, new MissionDataType
            {
                MissionId = "m1",
                Steps = new[] { Step("s1", 1, Move("s1")), Step("s2", 2, Move("s2")) }
            });

            Assert.That(admission.Accepted, Is.True, admission.Message);
            await WaitAsync(() => MissionReached(ExecutionStateEnum.Succeeded)).ConfigureAwait(false);

            MissionObjectState mission = m_executor.Added.OfType<MissionObjectState>().Single();
            Assert.Multiple(() =>
            {
                Assert.That(m_executor.Started.ToArray(), Is.EqualTo(s_stringValues2));
                Assert.That(mission.ExecutionState!.Value, Is.EqualTo(ExecutionStateEnum.Succeeded));
                Assert.That(MissionFailure(mission), Is.EqualTo(IntentFailureEnum.None));
            });
        }

        private IntentControllerHost NewHost(IntentControllerHostOptions? options = null)
        {
            var controller = new IntentControllerState(null);
            controller.Create(
                m_context,
                new NodeId(Guid.NewGuid().ToString(), 1),
                new QualifiedName("Controller", 1),
                new LocalizedText("Controller"),
                true);
            var host = new IntentControllerHost(
                controller,
                m_executor,
                (node, _) =>
                {
                    m_executor.Added.Enqueue(node);
                    return default;
                },
                options ?? Options());
            host.Start(m_context);
            return host;
        }

        private bool MissionReached(ExecutionStateEnum state)
        {
            return m_executor.Added
                .OfType<MissionObjectState>()
                .Any(mission => mission.ExecutionState?.Value == state);
        }

        private static void AssertInvalidGraph(MissionAdmission admission)
        {
            Assert.Multiple(() =>
            {
                Assert.That(admission.Accepted, Is.False);
                Assert.That(admission.Failure, Is.EqualTo(IntentFailureEnum.ParameterInvalid));
                Assert.That(admission.Operation.IsNull, Is.True);
            });
        }

        private MissionAdmission SubmitConditionalMission(IntentControllerHost host, ContentFilter condition)
        {
            return host.SubmitMission(m_context, null, new MissionDataType
            {
                MissionId = "condition",
                Steps = [Step("s1", 1, Move("s1")), Step("s2", 2, Move("s2"))],
                Transitions = [Transition("s1", "s2", condition)]
            });
        }

        private SimpleAttributeOperand CompletionField(string name, ushort? fieldNamespace = null)
        {
            NamespaceTable namespaces = m_context.NamespaceUris;
            ushort ns = fieldNamespace ?? (ushort)namespaces.GetIndex(RiNamespaces.RobotIntent);
            return new SimpleAttributeOperand
            {
                TypeDefinitionId = ExpandedNodeId.ToNodeId(RiObjectTypeIds.IntentCompletedEventType, namespaces),
                BrowsePath = [new QualifiedName(name, ns)],
                AttributeId = Attributes.Value
            };
        }

        private static IntentControllerHostOptions Options()
        {
            var options = new IntentControllerHostOptions
            {
                RequireControlAuthority = false,
                AxisCount = 6,
                MaxQueueDepth = 8
            };
            options.Accept(RiDataTypeIds.LinearMoveIntentDataType);
            options.Accept(RiDataTypeIds.FastenIntentDataType);
            return options;
        }

        private static MissionStepDataType Step(string id, uint sequence, IntentDataType intent)
        {
            intent.IntentId = id;
            return new MissionStepDataType
            {
                StepId = id,
                SequenceId = sequence,
                Released = true,
                Intent = intent
            };
        }

        private static LinearMoveIntentDataType Move(string id)
        {
            return new LinearMoveIntentDataType
            {
                IntentId = id,
                Target = new Pose3DDataType
                {
                    FrameId = "base",
                    Position = new[] { 1.0, 0.0, 0.0 },
                    Orientation = new[] { 0.0, 0.0, 0.0, 1.0 }
                }
            };
        }

        private static MissionTransitionDataType Transition(
            string from,
            string to,
            ContentFilter? condition = null)
        {
            return new MissionTransitionDataType
            {
                FromStepId = from,
                ToStepId = to,
                DivergenceKind = DivergenceKindEnum.Alternative,
                Condition = condition ?? new ContentFilter()
            };
        }

        private IntentFailureEnum MissionFailure(MissionObjectState mission)
        {
            Assert.That(mission.FinalResultData, Is.Not.Null);
            NodeState? child = mission.FinalResultData!.FindChild(
                m_context,
                new QualifiedName(nameof(IntentResultDataType.Failure), mission.BrowseName.NamespaceIndex));
            Assert.That(child, Is.InstanceOf<BaseDataVariableState>());
            BaseDataVariableState failure = (BaseDataVariableState)child!;
            Assert.That(failure, Is.Not.Null);
            Assert.That(failure.Value, Is.TypeOf<Variant>());
            var value = (Variant)failure.Value;
            Assert.That(value.TryGetValue(out int result), Is.True);
            return (IntentFailureEnum)result;
        }

        private static ContentFilter NonEmptyFilter()
        {
            var condition = new ContentFilter();
            condition.Push(FilterOperator.IsNull, Variant.From(false));
            return condition;
        }

        private static async Task WaitAsync(Func<bool> condition)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                if (condition())
                {
                    return;
                }
                await Task.Delay(10).ConfigureAwait(false);
            }
            Assert.Fail("timed out waiting for the expected condition");
        }

        private SystemContext m_context = null!;
        private RecordingExecutor m_executor = null!;

        private sealed class RecordingExecutor : IIntentExecutor
        {
            public ConcurrentQueue<NodeState> Added { get; } = new();
            public ConcurrentQueue<string> Started { get; } = new();
            public SemaphoreSlim? Gate { get; set; }

            public ValueTask<IntentOutcome> ExecuteAsync(
                IntentExecution execution,
                CancellationToken cancellationToken)
            {
                Started.Enqueue(execution.Intent.IntentId ?? execution.IntentId);
                if (Gate != null)
                {
                    return AwaitGateAsync(Gate, cancellationToken);
                }
                return new ValueTask<IntentOutcome>(IntentOutcome.Success);
            }

            private static async ValueTask<IntentOutcome> AwaitGateAsync(
                SemaphoreSlim gate,
                CancellationToken cancellationToken)
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                return IntentOutcome.Success;
            }

            public bool CanCancel(IntentExecution execution)
            {
                return true;
            }
        }

        private static readonly string[] s_stringValues1 = ["s1"];
        private static readonly string[] s_stringValues2 = ["s1", "s2"];
        private static readonly string[] s_invalidPatternPath = ["["];
        private static readonly string[] s_unusedPatternPath = ["[", "s2"];
    }
}
