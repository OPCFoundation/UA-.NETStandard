// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.Fluent;

namespace Opc.Ua.Server.Tests.Alarms
{
    /// <summary>
    /// The fields of a reported alarm event.
    /// </summary>
    internal sealed record AlarmEvent(
        ByteString EventId,
        NodeId BranchId,
        bool Active,
        bool Acked,
        bool? Confirmed,
        bool Retain,
        ushort Severity,
        StatusCode Quality,
        DateTimeUtc Time,
        string? Message)
    {
        /// <summary>
        /// The states in the notation of Part 9 Table B.2: branch, Active, Acked, Confirmed, Retain.
        /// </summary>
        public string States =>
            $"{(BranchId.IsNull ? "trunk" : "branch")} {Flag(Active)}{Flag(Acked)}{Flag(Confirmed)}{Flag(Retain)}";

        private static char Flag(bool? value)
        {
            return value switch
            {
                true => 'T',
                false => 'F',
                _ => '-'
            };
        }
    }

    /// <summary>
    /// A fluent node manager with an object, two variables and a fake clock that records the reported events.
    /// </summary>
    internal sealed class AlarmTestManager : FluentNodeManagerBase
    {
        public const string NamespaceUri = "urn:test:alarm-evaluation";

        public AlarmTestManager(FakeTimeProvider clock)
            : base(CreateServer(clock).AsNodeProviderContext(), NamespaceUri)
        {
            Clock = clock;
            Root = new BaseObjectState(null)
            {
                NodeId = new NodeId("Root", 1),
                BrowseName = new QualifiedName("Root", 1),
                DisplayName = new LocalizedText("Root")
            };
            Input = CreateVariable("Input");
            Reference = CreateVariable("Reference");
            PredefinedNodes.Add(Root.NodeId, Root);
            PredefinedNodes.Add(Input.NodeId, Input);
            PredefinedNodes.Add(Reference.NodeId, Reference);
            Root.OnReportEvent = (_, _, e) =>
            {
                BeforeReport?.Invoke();
                if (Read(e) is { } alarmEvent)
                {
                    Events.Add(alarmEvent);
                }
            };
            Builder = CreateFluentBuilder(1);
        }

        public FakeTimeProvider Clock { get; }

        public BaseObjectState Root { get; }

        public BaseDataVariableState Input { get; }

        public BaseDataVariableState Reference { get; }

        public NodeManagerBuilder Builder { get; }

        public List<AlarmEvent> Events { get; } = [];

        /// <summary>
        /// The states of the reported events.
        /// </summary>
        public string ReportedStates => string.Join(", ", Events.Select(e => e.States));

        /// <summary>
        /// Runs before an event is recorded and may throw to reject it.
        /// </summary>
        public Action? BeforeReport { get; set; }

        /// <summary>
        /// Starts the evaluations.
        /// </summary>
        public async Task StartAsync()
        {
            await Builder.SealAsync().ConfigureAwait(false);
            await ActivateNodeBehaviorsAsync(CancellationToken.None).ConfigureAwait(false);
        }

        /// <summary>
        /// Publishes a value of a variable.
        /// </summary>
        public void Write(BaseDataVariableState variable, Variant value, StatusCode quality = default)
        {
            variable.WrappedValue = value;
            variable.StatusCode = quality;
            variable.Timestamp = Clock.GetUtcNow().UtcDateTime;
            variable.ClearChangeMasks(SystemContext, false);
        }

        private static BaseDataVariableState CreateVariable(string name)
        {
            return new BaseDataVariableState(null)
            {
                NodeId = new NodeId(name, 1),
                BrowseName = new QualifiedName(name, 1),
                DisplayName = new LocalizedText(name),
                DataType = DataTypeIds.Double,
                ValueRank = ValueRanks.Scalar,
                StatusCode = StatusCodes.Good,
                WrappedValue = new Variant(0.0)
            };
        }

        /// <summary>
        /// Reads the fields of a condition event, or returns null for another event such as an audit event.
        /// </summary>
        private AlarmEvent? Read(IFilterTarget e)
        {
            var context = new FilterContext(
                SystemContext.NamespaceUris, SystemContext.TypeTable, SystemContext.Telemetry);
            Variant Get(params QualifiedName[] path)
            {
                return e.GetAttributeValue(context, NodeId.Null, path, Attributes.Value, default);
            }

            if (!Get(QualifiedName.From(BrowseNames.Retain)).TryGetValue(out bool retain))
            {
                return null;
            }
            var id = QualifiedName.From(BrowseNames.Id);
            Assert.That(Get(QualifiedName.From(BrowseNames.EventId)).TryGetValue(out ByteString eventId), Is.True);
            Get(QualifiedName.From(BrowseNames.BranchId)).TryGetValue(out NodeId branchId);
            Get(QualifiedName.From(BrowseNames.ActiveState), id).TryGetValue(out bool active);
            Get(QualifiedName.From(BrowseNames.AckedState), id).TryGetValue(out bool acked);
            Variant confirmedState = Get(QualifiedName.From(BrowseNames.ConfirmedState), id);
            bool? confirmed = confirmedState.TryGetValue(out bool c) ? c : null;
            Get(QualifiedName.From(BrowseNames.Severity)).TryGetValue(out ushort severity);
            Get(QualifiedName.From(BrowseNames.Quality)).TryGetValue(out StatusCode quality);
            Get(QualifiedName.From(BrowseNames.Time)).TryGetValue(out DateTimeUtc time);
            Get(QualifiedName.From(BrowseNames.Message)).TryGetValue(out LocalizedText message);
            return new AlarmEvent(
                eventId, branchId, active, acked, confirmed, retain, severity, quality, time, message.Text);
        }

        public static IServerInternal CreateServer(TimeProvider clock)
        {
            var namespaceUris = new NamespaceTable();
            namespaceUris.Append(NamespaceUri);
            var telemetry = new Mock<ITelemetryContext>();
            var server = new Mock<IServerInternal>();
            server.SetupGet(s => s.NamespaceUris).Returns(namespaceUris);
            server.SetupGet(s => s.ServerUris).Returns(new StringTable());
            server.SetupGet(s => s.TypeTree).Returns(new TypeTable(namespaceUris));
            server.SetupGet(s => s.NodeManager).Returns(Mock.Of<IMasterNodeManager>());
            server.SetupGet(s => s.Telemetry).Returns(telemetry.Object);
            server.SetupGet(s => s.MessageContext).Returns(ServiceMessageContext.Create(telemetry.Object));
            server.As<ITimeProviderProvider>().SetupGet(s => s.TimeProvider).Returns(clock);
            server.SetupGet(s => s.DefaultSystemContext).Returns(() => new ServerSystemContext(server.Object));
            return server.Object;
        }
    }
}
