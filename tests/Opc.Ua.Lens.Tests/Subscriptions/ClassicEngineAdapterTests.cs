// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua;
using Opc.Ua.Client;
using UaLens.Diagnostics;
using UaLens.Subscriptions;
using UaLens.Telemetry;

#pragma warning disable CS0618 // tests exercise the obsolete classic API

namespace UaLens.Tests.Subscriptions;

[TestFixture]
public sealed partial class ClassicEngineAdapterTests
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task RealClassicSubscriptionPreservesRevisedSettingsAndTargetOwnership(bool events)
    {
        using var context = new ClassicProtocol();
        await using var adapter = new ClassicEngineAdapter(context.Session, context.Telemetry);
        await adapter.ApplySubscriptionAsync(new SubscriptionConfig
        {
            PublishingInterval = TimeSpan.FromMilliseconds(10),
            KeepAliveCount = 3,
            LifetimeCount = 1000,
            MaxNotificationsPerPublish = 88,
            Priority = 5
        }, CancellationToken.None).ConfigureAwait(false);
        CreateSubscriptionRequest create = context.Requests.OfType<CreateSubscriptionRequest>().Single();
        Assert.That(create.RequestedPublishingInterval, Is.EqualTo(10));
        Assert.That(create.Priority, Is.EqualTo(5));
        Assert.That(create.MaxNotificationsPerPublish, Is.EqualTo(88));
        Assert.That(adapter.CurrentPublishingInterval, Is.EqualTo(TimeSpan.FromMilliseconds(20)));
        Assert.That(adapter.CurrentKeepAliveCount, Is.EqualTo(5));
        var config = new MonitoredItemConfig
        {
            NodeId = new NodeId("Temperature", 2),
            DisplayName = "Temperature",
            SamplingInterval = TimeSpan.FromMilliseconds(7),
            QueueSize = 3,
            IsEvent = events,
            AttributeId = events ? Attributes.EventNotifier : Attributes.Value
        };
        int id = await adapter.AddItemAsync(config, CancellationToken.None).ConfigureAwait(false);
        Assert.That(id, Is.EqualTo(1));
        CreateMonitoredItemsRequest itemRequest = context.Requests.OfType<CreateMonitoredItemsRequest>().Single();
        Assert.That(itemRequest.ItemsToCreate[0].ItemToMonitor.NodeId, Is.EqualTo(config.NodeId));
        Assert.That(itemRequest.ItemsToCreate[0].ItemToMonitor.AttributeId, Is.EqualTo(config.AttributeId));
        Assert.That(itemRequest.ItemsToCreate[0].RequestedParameters.SamplingInterval, Is.EqualTo(7));
        Assert.That(adapter.Items[0].SamplingInterval, Is.EqualTo(TimeSpan.FromMilliseconds(9)));
        Assert.That(adapter.Items[0].QueueSize, Is.EqualTo(8));
        Assert.That(adapter.TryGetItemResult(id, out MonitoredItemResult result), Is.True);
        Assert.That(result.Created, Is.True);
        Assert.That(result.Status, Is.EqualTo(StatusCodes.Good));
        await adapter.ConfigureItemAsync(config with
        {
            Id = id,
            SamplingInterval = TimeSpan.FromMilliseconds(11),
            QueueSize = 12,
            DiscardOldest = false,
            MonitoringMode = MonitoringMode.Sampling,
            DisplayName = "Updated"
        }, CancellationToken.None).ConfigureAwait(false);
        Assert.That(context.Requests.OfType<ModifyMonitoredItemsRequest>().Single()
            .ItemsToModify[0].RequestedParameters.QueueSize, Is.EqualTo(12));
        Assert.That(adapter.Items[0].MonitoringMode, Is.EqualTo(MonitoringMode.Sampling));
        Assert.That(adapter.Items[0].DisplayName, Is.EqualTo("Updated"));
        await adapter.RemoveItemAsync(id, CancellationToken.None).ConfigureAwait(false);
        Assert.That(adapter.Items.IsEmpty, Is.True);
        Assert.That(adapter.TryGetItemStats(id, out _), Is.False);
        Assert.That(adapter.TryGetItemResult(id, out _), Is.False);
        Assert.That(context.Requests.OfType<DeleteMonitoredItemsRequest>().Single().MonitoredItemIds[0],
            Is.EqualTo(700));
        await adapter.DisposeAsync().ConfigureAwait(false);
        Assert.That(await adapter.Events.WaitToReadAsync().ConfigureAwait(false), Is.False);
        Assert.That(context.Requests.OfType<DeleteSubscriptionsRequest>().Single().SubscriptionIds[0], Is.EqualTo(500));
    }

    [TestCase(8191, 0)]
    [TestCase(8192, 0)]
    [TestCase(8193, 1)]
    public async Task ClassicDropCountEqualsActualEvictionsRatherThanQueueSaturation(int count, int dropped)
    {
        using var context = new ClassicProtocol();
        await using var adapter = new ClassicEngineAdapter(context.Session, context.Telemetry);
        await adapter.ApplySubscriptionAsync(new SubscriptionConfig(), CancellationToken.None).ConfigureAwait(false);
        Opc.Ua.Client.Subscription subscription = context.Session.Subscriptions.Single();
        for (int i = 0; i < count; i++)
        {
            adapter.OnKeepAlive(subscription);
        }
        Assert.That(adapter.Counters.KeepAlives, Is.EqualTo(count));
        Assert.That(adapter.Events.Count, Is.EqualTo(Math.Min(count, 8192)));
        Assert.That(adapter.DroppedNotificationCount, Is.EqualTo(dropped));
    }

    [Test]
    public async Task ClassicPublishStatusCountsOnlyKeepAlives()
    {
        using var context = new ClassicProtocol();
        await using var adapter = new ClassicEngineAdapter(context.Session, context.Telemetry);
        await adapter.ApplySubscriptionAsync(new SubscriptionConfig(), CancellationToken.None).ConfigureAwait(false);
        Opc.Ua.Client.Subscription subscription = context.Session.Subscriptions.Single();

        adapter.OnPublishStatus(subscription, PublishStateChangedMask.Republish);
        Assert.That(adapter.Counters.KeepAlives, Is.Zero);

        adapter.OnPublishStatus(subscription, PublishStateChangedMask.KeepAlive);
        Assert.That(adapter.Counters.KeepAlives, Is.EqualTo(1));
    }

    [Test]
    public async Task ClassicCallbacksPreserveItemIdentityValuesAndEventCounters()
    {
        using var context = new ClassicProtocol();
        var observer = new PublishLogObserver(action => action());
        await using var adapter = new ClassicEngineAdapter(context.Session, context.Telemetry, observer);
        await adapter.ApplySubscriptionAsync(new SubscriptionConfig(), CancellationToken.None).ConfigureAwait(false);
        int id = await adapter.AddItemAsync(new MonitoredItemConfig
        {
            NodeId = new NodeId("Temperature", 2),
            DisplayName = "Temperature"
        }, CancellationToken.None).ConfigureAwait(false);
        Opc.Ua.Client.Subscription subscription = context.Session.Subscriptions.Single();
        uint handle = subscription.MonitoredItems.Single().ClientHandle;
        var changes = new Opc.Ua.Client.Subscriptions.DataValueChange[]
        {
            new(null, new DataValue(Variant.From(42)), null) { ClientHandle = handle },
            new(null, new DataValue(Variant.From("text")), null) { ClientHandle = uint.MaxValue }
        };
        var events = new Opc.Ua.Client.Subscriptions.EventNotification[]
        {
            new(null, new Variant[] { Variant.From("message") }) { ClientHandle = handle }
        };
        await subscription.NotificationMessageHandler!.OnNotificationMessageAsync(
            new Opc.Ua.Client.Subscriptions.SubscriptionNotificationMessage(default, DateTime.UtcNow,
                new Opc.Ua.Client.Subscriptions.SubscriptionNotificationPayload[]
                {
                    new(Opc.Ua.Client.Subscriptions.SubscriptionNotificationKind.DataChange, changes, default, StatusCodes.Good, null),
                    new(Opc.Ua.Client.Subscriptions.SubscriptionNotificationKind.Event, default, events, StatusCodes.Good, null)
                },
                default)).ConfigureAwait(false);
        var received = new List<NotificationEvent>();
        while (adapter.Events.TryRead(out NotificationEvent notification))
        {
            received.Add(notification);
        }
        Assert.That(received, Has.Count.EqualTo(3));
        Assert.That(received[0].ItemId, Is.EqualTo(id));
        Assert.That(received[0].Value, Is.EqualTo(42));
        Assert.That(received[1].ItemId, Is.Zero);
        Assert.That(received[1].Value, Is.Null);
        Assert.That(received[2].ItemId, Is.EqualTo(id));
        Assert.That(received[2].Kind, Is.EqualTo(NotificationKind.Event));
        Assert.That(adapter.TryGetItemStats(id, out MonitoredItemLiveStats? stats), Is.True);
        Assert.That(stats!.Samples, Is.EqualTo(2));
        Assert.That(stats.LastValueText, Is.EqualTo("42"));
        Assert.That(adapter.Counters.DataMessages, Is.EqualTo(1));
        Assert.That(adapter.Counters.DataValues, Is.EqualTo(2));
        Assert.That(adapter.Counters.EventValues, Is.EqualTo(1));
        Assert.That(observer.CaptureSnapshot().Count, Is.EqualTo(2));
    }
}
