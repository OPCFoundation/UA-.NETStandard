// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using NUnit.Framework;
using Opc.Ua.Bindings;

namespace Opc.Ua.Core.Tests.Stack.Transport
{
    /// <summary>
    /// The activity a client transport channel starts for a request.
    /// </summary>
    /// <remarks>
    /// Not parallelizable: other fixtures (for example <c>ClientBaseTests</c>) register
    /// listeners for every source, which would give the source of the allocation test a
    /// listener while they run.
    /// </remarks>
    [TestFixture]
    [Category("TransportChannelDeterministic")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [NonParallelizable]
    public sealed class ClientRequestActivityTests
    {
        [Test]
        public void StartRequestActivityReturnsNullWithoutListeners()
        {
            using var source = new ActivitySource(
                "Opc.Ua.Core.Tests.ClientRequestActivity." + Guid.NewGuid().ToString("N"));
            var request = new ReadRequest();

            // warm up the first call, which may initialize static state
            Assert.That(source.StartRequestActivity(request), Is.Null);
#if NET
            long before = GC.GetAllocatedBytesForCurrentThread();
            Activity? activity = source.StartRequestActivity(request);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.That(activity, Is.Null);
            Assert.That(allocated, Is.Zero);
#endif
        }

        [Test]
        public void TagsAreCreatedOncePerRequestType()
        {
            IReadOnlyList<KeyValuePair<string, object?>> read =
                ClientRequestActivity.GetTags(typeof(ReadRequest));

            Assert.That(ClientRequestActivity.GetTags(typeof(ReadRequest)), Is.SameAs(read));
            Assert.That(
                ClientRequestActivity.GetTags(typeof(PublishRequest)),
                Is.Not.SameAs(read));
            Assert.That(read, Is.EquivalentTo(new[]
            {
                new KeyValuePair<string, object?>("rpc.system", "opc.ua"),
                new KeyValuePair<string, object?>("rpc.method", "Read"),
                new KeyValuePair<string, object?>("opc.ua.request.service", "Read")
            }));
        }

        [TestCase(typeof(PublishRequest), "Publish")]
        [TestCase(typeof(CreateMonitoredItemsRequest), "CreateMonitoredItems")]
        [TestCase(typeof(HistoryReadRequest), "HistoryRead")]
        [TestCase(typeof(RequestHeader), "RequestHeader")]
        public void ServiceNameIsTheRequestTypeNameWithoutTheSuffix(Type requestType, string expected)
        {
            Assert.That(ClientRequestActivity.GetServiceName(requestType), Is.EqualTo(expected));
        }
    }

    /// <summary>
    /// Records the <c>SendRequestAsync</c> activities started below a root
    /// activity that is current from creation until disposal. It only listens
    /// to the source of the transport channels, and activities of other tests,
    /// which run in parallel, are not sampled.
    /// </summary>
    internal sealed class RequestActivityRecorder : IDisposable
    {
        public const string ActivityName = "SendRequestAsync";

        public RequestActivityRecorder()
        {
            Root = new Activity("RequestActivityRecorder");
            Root.SetIdFormat(ActivityIdFormat.W3C);
            Root.Start();
            ActivityTraceId traceId = Root.TraceId;
            string? channelSource = typeof(ClientRequestActivity).Assembly.FullName;
            m_listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == channelSource,
                Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                {
                    if (options.Parent.TraceId != traceId ||
                        options.Name != ActivityName)
                    {
                        return ActivitySamplingResult.None;
                    }
                    m_sampledTags.Add([.. options.Tags ?? []]);
                    return ActivitySamplingResult.AllDataAndRecorded;
                },
                ActivityStopped = activity =>
                {
                    if (activity.TraceId == traceId &&
                        activity.OperationName == ActivityName)
                    {
                        m_stopped.Add(activity);
                    }
                }
            };
            ActivitySource.AddActivityListener(m_listener);
        }

        /// <summary>
        /// The root activity, the parent of the recorded activities.
        /// </summary>
        public Activity Root { get; }

        /// <summary>
        /// Asserts that exactly one request activity was recorded, that it
        /// keeps its name, kind and parent, and that the sampler already saw
        /// the tags of the service.
        /// </summary>
        public void AssertSingleRequestActivity(string service)
        {
            KeyValuePair<string, object?>[] expected = new[]
            {
                new KeyValuePair<string, object?>("rpc.system", "opc.ua"),
                new KeyValuePair<string, object?>("rpc.method", service),
                new KeyValuePair<string, object?>("opc.ua.request.service", service)
            };

            Assert.That(m_sampledTags, Has.Count.EqualTo(1));
            Assert.That(m_sampledTags.Single(), Is.SupersetOf(expected));

            Assert.That(m_stopped, Has.Count.EqualTo(1));
            Activity activity = m_stopped.Single();
            Assert.That(activity.OperationName, Is.EqualTo(ActivityName));
            Assert.That(activity.Kind, Is.EqualTo(ActivityKind.Internal));
            Assert.That(activity.ParentSpanId, Is.EqualTo(Root.SpanId));
            Assert.That(activity.TagObjects.ToList(), Is.SupersetOf(expected));
        }

        public void Dispose()
        {
            m_listener.Dispose();
            Root.Stop();
        }

        private readonly ActivityListener m_listener;
        private readonly ConcurrentBag<List<KeyValuePair<string, object?>>> m_sampledTags = [];
        private readonly ConcurrentBag<Activity> m_stopped = [];
    }
}
