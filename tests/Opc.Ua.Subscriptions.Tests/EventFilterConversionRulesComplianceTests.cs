// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client.TestFramework;

namespace Opc.Ua.Subscriptions.Tests
{
    /// <summary>
    /// Compliance test of the operand conversion rules of event filters (OPC 10000-4 7.7.3,
    /// tables "Conversion rules" and "Data Precedence rules"). For every operator that takes
    /// typed operands, the where clause of one event MonitoredItem per table cell is evaluated
    /// by the server for a real event.
    /// </summary>
    /// <remarks>
    /// The test case asks for Bad_MonitoredItemFilterInvalid for a cell without a conversion.
    /// OPC 10000-4 defines a result for these operands instead: the comparison operators
    /// "resolve to FALSE if no implicit conversion is available", the others to NULL. Both a
    /// rejected filter and a filter that matches no event are therefore accepted.
    /// </remarks>
    [TestFixture]
    [Category("Conformance")]
    [Category("MonitoredItem")]
    [NonParallelizable]
    public class EventFilterConversionRulesComplianceTests : TestFixture
    {
        private static readonly BuiltInType[] s_types =
        [
            BuiltInType.Boolean, BuiltInType.Byte, BuiltInType.ByteString, BuiltInType.DateTime,
            BuiltInType.Double, BuiltInType.ExpandedNodeId, BuiltInType.Float, BuiltInType.Guid,
            BuiltInType.Int16, BuiltInType.Int32, BuiltInType.Int64, BuiltInType.NodeId,
            BuiltInType.SByte, BuiltInType.StatusCode, BuiltInType.String, BuiltInType.LocalizedText,
            BuiltInType.QualifiedName, BuiltInType.UInt16, BuiltInType.UInt32, BuiltInType.UInt64,
            BuiltInType.XmlElement
        ];

        /// <summary>
        /// Rows are the source types and columns the target types, both in the order of s_types.
        /// I: implicit conversion, E: explicit conversion (Cast), X: no conversion.
        /// </summary>
        private static readonly string[] s_conversions =
        [
            "-IXXIXIXIIIXIXEXXIIIX", // Boolean
            "E-XXIXIXIIIXIXEXXIIIX", // Byte
            "XX-XXXXEXXXXXXXXXXXXX", // ByteString
            "XXX-XXXXXXXXXXEXXXXXX", // DateTime
            "EEXX-XEXEEEXEXEXXEEEX", // Double
            "XXXXX-XXXXXEXXIXXXXXX", // ExpandedNodeId
            "EEXXIX-XEEEXEXEXXEEEX", // Float
            "XXEXXXX-XXXXXXEXXXXXX", // Guid
            "EEXXIXIX-IIXEXEXXEIIX", // Int16
            "EEXXIXIXE-IXEEEXXEEIX", // Int32
            "EEXXIXIXEE-XEEEXXEEEX", // Int64
            "XXXXXIXXXXX-XXIXXXXXX", // NodeId
            "EEXXIXIXIIIX-XEXXIIIX", // SByte
            "XXXXXXXXXEEXX-XXXEEEX", // StatusCode
            "IIXEIEIIIIIEIX-EEIIIX", // String
            "XXXXXXXXXXXXXXI-XXXXX", // LocalizedText
            "XXXXXXXXXXXXXXII-XXXX", // QualifiedName
            "EEXXIXIXIIIXEIEXX-IIX", // UInt16
            "EEXXIXIXEIIXEEEXXE-IX", // UInt32
            "EEXXIXIXEEIXEEEXXEE-X", // UInt64
            "XXXXXXXXXXXXXXXXXXXX-"  // XmlElement
        ];

        private static readonly BuiltInType[] s_integers =
        [
            BuiltInType.SByte, BuiltInType.Byte, BuiltInType.Int16, BuiltInType.UInt16,
            BuiltInType.Int32, BuiltInType.UInt32, BuiltInType.Int64, BuiltInType.UInt64
        ];

        private static readonly Uuid s_guid = new("72962b91-fa75-4ae6-8d28-b404dc7daf63");

        /// <summary>
        /// The filter of each table cell matches the event exactly when the table has the
        /// conversion that the operator needs.
        /// </summary>
        [TestCase(FilterOperator.Equals)]
        [TestCase(FilterOperator.GreaterThan)]
        [TestCase(FilterOperator.LessThan)]
        [TestCase(FilterOperator.GreaterThanOrEqual)]
        [TestCase(FilterOperator.LessThanOrEqual)]
        [TestCase(FilterOperator.Like)]
        [TestCase(FilterOperator.Not)]
        [TestCase(FilterOperator.Between)]
        [TestCase(FilterOperator.InList)]
        [TestCase(FilterOperator.And)]
        [TestCase(FilterOperator.Or)]
        [TestCase(FilterOperator.Cast)]
        [TestCase(FilterOperator.BitwiseAnd)]
        [TestCase(FilterOperator.BitwiseOr)]
        [Property("Compliance", "Monitor Events (Base Events) | 011")]
        public async Task OperandsAreConvertedOnlyAsTheConversionTableAllowsAsync(FilterOperator filterOperator)
        {
            var cells = new List<Cell>();
            foreach (BuiltInType source in s_types)
            {
                foreach (BuiltInType target in s_types)
                {
                    Cell? cell = CreateCell(filterOperator, source, target);
                    if (cell != null)
                    {
                        cells.Add(cell);
                    }
                }
            }
            Assert.That(cells.Any(c => c.Matches), Is.True, "Some cells must match.");
            Assert.That(cells.Any(c => !c.Matches), Is.True, "Some cells must not match.");

            CreateSubscriptionResponse subscription = await Session.CreateSubscriptionAsync(
                null, 100, 1200, 5, 0, true, 0, CancellationToken.None).ConfigureAwait(false);
            try
            {
                // the last item has no where clause: it shows which events were reported.
                int control = cells.Count;
                IEnumerable<MonitoredItemCreateRequest> requests = cells
                    .Select(c => c.Filter)
                    .Append(new ContentFilter())
                    .Select(CreateRequest);
                CreateMonitoredItemsResponse created = await Session.CreateMonitoredItemsAsync(
                    null,
                    subscription.SubscriptionId,
                    TimestampsToReturn.Neither,
                    requests.ToArray().ToArrayOf(),
                    CancellationToken.None).ConfigureAwait(false);
                Assert.That(created.Results.Count, Is.EqualTo(cells.Count + 1));
                Assert.That(created.Results[control].StatusCode, Is.EqualTo(StatusCodes.Good));

                var failures = new List<string>();
                for (int ii = 0; ii < cells.Count; ii++)
                {
                    StatusCode status = created.Results[ii].StatusCode;
                    if (StatusCode.IsBad(status) &&
                        (cells[ii].Matches || status != StatusCodes.BadMonitoredItemFilterInvalid))
                    {
                        failures.Add($"{cells[ii].Name}: filter rejected with {status}");
                    }
                }

                // every item has evaluated the first event before the second one is reported.
                string marker = "ConversionRules_" + Guid.NewGuid().ToString("N");
                await ReportEventAsync(marker).ConfigureAwait(false);
                await ReportEventAsync(marker + "_End").ConfigureAwait(false);
                HashSet<int> matched = await CollectAsync(
                    subscription.SubscriptionId, marker, control).ConfigureAwait(false);

                for (int ii = 0; ii < cells.Count; ii++)
                {
                    if (StatusCode.IsGood(created.Results[ii].StatusCode) && matched.Contains(ii) != cells[ii].Matches)
                    {
                        failures.Add($"{cells[ii].Name}: must {(cells[ii].Matches ? string.Empty : "not ")}match");
                    }
                }
                Assert.That(
                    failures,
                    Is.Empty,
                    $"{failures.Count} of {cells.Count} cells: " + string.Join("; ", failures));
            }
            finally
            {
                await Session.DeleteSubscriptionsAsync(
                    null, [subscription.SubscriptionId], CancellationToken.None).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Builds the filter of one cell, or returns null when the operator does not define a
        /// result for the pair of types.
        /// </summary>
        private static Cell? CreateCell(FilterOperator filterOperator, BuiltInType source, BuiltInType target)
        {
            char conversion = Conversion(source, target);
            bool comparable = conversion is '-' or 'I' || Conversion(target, source) == 'I';
            Variant low = Value(source, target, high: false);
            Variant high = Value(source, target, high: true);
            Variant otherLow = Value(target, source, high: false);
            Variant otherHigh = Value(target, source, high: true);
            string name = $"{filterOperator}({source}, {target}) [{conversion}]";

            switch (filterOperator)
            {
                case FilterOperator.Equals:
                    return new Cell(name, comparable, Filter(Element(filterOperator, high, otherHigh)));
                case FilterOperator.InList:
                    return new Cell(name, comparable, Filter(Element(filterOperator, high, otherLow, otherHigh)));
                case FilterOperator.GreaterThan:
                    return Ordered(Element(filterOperator, high, otherLow));
                case FilterOperator.LessThan:
                    return Ordered(Element(filterOperator, low, otherHigh));
                case FilterOperator.GreaterThanOrEqual:
                case FilterOperator.LessThanOrEqual:
                    return Ordered(Element(filterOperator, high, otherHigh));
                case FilterOperator.Between:
                    return Ordered(Element(filterOperator, high, otherLow, otherHigh));
                case FilterOperator.Cast:
                    // Cast is NULL without a conversion.
                    return new Cell(name, conversion != 'X', Filter(
                        new ContentFilterElement
                        {
                            FilterOperator = FilterOperator.Not,
                            FilterOperands = [new ExtensionObject(new ElementOperand { Index = 1 })]
                        },
                        new ContentFilterElement
                        {
                            FilterOperator = FilterOperator.IsNull,
                            FilterOperands = [new ExtensionObject(new ElementOperand { Index = 2 })]
                        },
                        Element(filterOperator, high, new Variant(new NodeId((uint)target)))));
                case FilterOperator.Like when target == BuiltInType.String:
                    return new Cell(name, conversion is '-' or 'I', Filter(
                        Element(filterOperator, high, new Variant("%"))));
                case FilterOperator.And when target == BuiltInType.Boolean:
                    return new Cell(name, conversion is '-' or 'I', Filter(
                        Element(filterOperator, high, new Variant(true))));
                case FilterOperator.Or when target == BuiltInType.Boolean:
                    return new Cell(name, conversion is '-' or 'I', Filter(
                        Element(filterOperator, new Variant(false), high)));
                case FilterOperator.Not when target == BuiltInType.Boolean:
                    return new Cell(name, conversion is '-' or 'I', Filter(Element(filterOperator, low)));
                case FilterOperator.BitwiseAnd when s_integers.Contains(target):
                case FilterOperator.BitwiseOr when s_integers.Contains(target):
                    // two integers of any size are extended to the larger one.
                    bool integers = s_integers.Contains(source) || conversion == 'I';
                    return new Cell(name, integers, Filter(
                        new ContentFilterElement
                        {
                            FilterOperator = FilterOperator.Equals,
                            FilterOperands =
                            [
                                new ExtensionObject(new ElementOperand { Index = 1 }),
                                new ExtensionObject(new LiteralOperand(new Variant(1)))
                            ]
                        },
                        Element(filterOperator, high, otherHigh)));
                default:
                    return null;
            }

            // The operands of these operators are restricted to ordered values. Types that
            // only convert to an unordered type (e.g. NodeId and String) have no defined result.
            Cell? Ordered(ContentFilterElement element)
            {
                bool ordered = IsOrdered(source) || IsOrdered(target);
                return comparable && !(ordered && source != BuiltInType.StatusCode && target != BuiltInType.StatusCode)
                    ? null
                    : new Cell(name, comparable, Filter(element));
            }
        }

        private static bool IsOrdered(BuiltInType type)
        {
            return s_integers.Contains(type) ||
                type is BuiltInType.Float or BuiltInType.Double or BuiltInType.DateTime;
        }

        private static char Conversion(BuiltInType source, BuiltInType target)
        {
            return s_conversions[Array.IndexOf(s_types, source)][Array.IndexOf(s_types, target)];
        }

        /// <summary>
        /// A value of the type that equals the value of the other type with the same
        /// <paramref name="high"/> once the table converts one to the other.
        /// </summary>
        private static Variant Value(BuiltInType type, BuiltInType other, bool high)
        {
            int number = high ? 1 : 0;
            string name = high ? "Name1" : "Name0";
            var nodeId = new NodeId(high ? 1001u : 1000u);
            Uuid guid = high ? s_guid : new Uuid("00000000-0000-0000-0000-000000000001");
            var time = new DateTime(2026, 1, high ? 2 : 1, 0, 0, 0, DateTimeKind.Utc);
            switch (type)
            {
                case BuiltInType.Boolean:
                    return new Variant(high);
                case BuiltInType.SByte:
                    return new Variant((sbyte)number);
                case BuiltInType.Byte:
                    return new Variant((byte)number);
                case BuiltInType.Int16:
                    return new Variant((short)number);
                case BuiltInType.UInt16:
                    return new Variant((ushort)number);
                case BuiltInType.Int32:
                    return new Variant(number);
                case BuiltInType.UInt32:
                    return new Variant((uint)number);
                case BuiltInType.Int64:
                    return new Variant((long)number);
                case BuiltInType.UInt64:
                    return new Variant((ulong)number);
                case BuiltInType.Float:
                    return new Variant((float)number);
                case BuiltInType.Double:
                    return new Variant((double)number);
                case BuiltInType.StatusCode:
                    // a UInt16 holds the top 16 bits of a StatusCode.
                    return new Variant(new StatusCode(
                        other == BuiltInType.UInt16 ? (uint)number << 16 : (uint)number));
                case BuiltInType.DateTime:
                    return new Variant((DateTimeUtc)time);
                case BuiltInType.Guid:
                    return new Variant(guid);
                case BuiltInType.ByteString:
                    return new Variant(guid.ToByteString());
                case BuiltInType.NodeId:
                    return new Variant(nodeId);
                case BuiltInType.ExpandedNodeId:
                    return new Variant(new ExpandedNodeId(nodeId));
                case BuiltInType.LocalizedText:
                    return new Variant(new LocalizedText(name));
                case BuiltInType.QualifiedName:
                    return new Variant(new QualifiedName(name));
                case BuiltInType.XmlElement:
                    return new Variant(XmlElement.From($"<{name}/>"));
                default:
                    return new Variant(other switch
                    {
                        BuiltInType.DateTime => time.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                        BuiltInType.Guid => guid.ToString(),
                        BuiltInType.NodeId or BuiltInType.ExpandedNodeId => nodeId.ToString(),
                        BuiltInType.LocalizedText or BuiltInType.QualifiedName => name,
                        _ => number.ToString(CultureInfo.InvariantCulture)
                    });
            }
        }

        private static ContentFilter Filter(params ContentFilterElement[] elements)
        {
            return new ContentFilter { Elements = elements.ToArrayOf() };
        }

        private static ContentFilterElement Element(FilterOperator filterOperator, params Variant[] operands)
        {
            return new ContentFilterElement
            {
                FilterOperator = filterOperator,
                FilterOperands = operands
                    .Select(o => new ExtensionObject(new LiteralOperand(o)))
                    .ToArray()
                    .ToArrayOf()
            };
        }

        private static MonitoredItemCreateRequest CreateRequest(ContentFilter where, int index)
        {
            return new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId
                {
                    NodeId = ObjectIds.Server,
                    AttributeId = Attributes.EventNotifier
                },
                MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters
                {
                    ClientHandle = (uint)index,
                    QueueSize = 100,
                    DiscardOldest = true,
                    Filter = new ExtensionObject(new EventFilter
                    {
                        SelectClauses =
                        [
                            new SimpleAttributeOperand
                            {
                                TypeDefinitionId = ObjectTypeIds.BaseEventType,
                                BrowsePath = [new QualifiedName(BrowseNames.SourceName)],
                                AttributeId = Attributes.Value
                            }
                        ],
                        WhereClause = where
                    })
                }
            };
        }

        private async Task ReportEventAsync(string sourceName)
        {
            Server.IServerInternal server = ReferenceServer.CurrentInstance;
            var e = new BaseEventState(null);
            e.Initialize(
                server.DefaultSystemContext,
                null!,
                EventSeverity.Medium,
                new LocalizedText("Conversion rules"));
            e.SetChildValue(server.DefaultSystemContext, BrowseNames.SourceNode, ObjectIds.Server, false);
            e.SetChildValue(server.DefaultSystemContext, BrowseNames.SourceName, sourceName, false);
            await server.ReportEventAsync(server.DefaultSystemContext, e).ConfigureAwait(false);
        }

        /// <summary>
        /// Publishes until the control item has the end event and a keep-alive shows that nothing is left.
        /// Returns the items that reported the marker event.
        /// </summary>
        private async Task<HashSet<int>> CollectAsync(uint subscriptionId, string marker, int control)
        {
            var matched = new HashSet<int>();
            ArrayOf<SubscriptionAcknowledgement> acknowledgements = [];
            bool done = false;
            bool endSeen = false;
            DateTime deadline = DateTime.UtcNow.AddSeconds(60);
            while (!done)
            {
                Assert.That(DateTime.UtcNow, Is.LessThan(deadline), "The end event must be published.");
                PublishResponse response = await Session.PublishAsync(
                    null, acknowledgements, CancellationToken.None).ConfigureAwait(false);
                acknowledgements = [];
                if (response.SubscriptionId != subscriptionId)
                {
                    continue;
                }
                NotificationMessage message = response.NotificationMessage;
                if (message.NotificationData.Count > 0)
                {
                    acknowledgements =
                    [
                        new SubscriptionAcknowledgement
                        {
                            SubscriptionId = subscriptionId,
                            SequenceNumber = message.SequenceNumber
                        }
                    ];
                }
                foreach (ExtensionObject data in message.NotificationData)
                {
                    if (!data.TryGetValue(out EventNotificationList? list) || list == null)
                    {
                        continue;
                    }
                    foreach (EventFieldList fields in list.Events)
                    {
                        if (!fields.EventFields[0].TryGetValue(out string? sourceName))
                        {
                            continue;
                        }
                        if (sourceName == marker)
                        {
                            matched.Add((int)fields.ClientHandle);
                        }
                        endSeen |= sourceName == marker + "_End" && fields.ClientHandle == control;
                    }
                }
                done = endSeen && message.NotificationData.Count == 0;
            }
            Assert.That(matched, Does.Contain(control), "The control item must report the event.");
            return matched;
        }

        private sealed record Cell(string Name, bool Matches, ContentFilter Filter);
    }
}
