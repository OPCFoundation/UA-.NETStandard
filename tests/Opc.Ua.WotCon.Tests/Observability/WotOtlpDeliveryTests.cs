// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using NUnit.Framework;
using Opc.Ua.Wot;
using Opc.Ua.WotCon.Bindings;
using Opc.Ua.WotCon.Bindings.Observability;
using Opc.Ua.WotCon.Server.Observability;
using Opc.Ua.WotCon.Server.Registry;

namespace Opc.Ua.WotCon.Tests.Observability
{
    /// <summary>
    /// Exercises live admission through to the exact bytes seen by a controlled HTTP receiver.
    /// </summary>
    [TestFixture]
    [Category("WotCon")]
    [SetCulture("en-us")]
    public sealed class WotOtlpDeliveryTests
    {
        [TestCase("https://a.example/site", true, "/site/v1/metrics")]
        [TestCase("https://a.example/site/", true, "/site/v1/metrics")]
        [TestCase("https://a.example/api/v1/otlp/v1/metrics", false, "/api/v1/otlp/v1/metrics")]
        [TestCase("https://a.example", false, "/")]
        public async Task SendsOneOrderedGzipBatchToTheApprovedService(string address, bool useBase, string path)
        {
            var fixture = new Fixture();
            await using WotOtlpHost host = await fixture.StartAsync();
            WotOtlpBinding binding = Binding(address, useBase,
                extras: ""","o:compression":"gzip","o:batchDelayMs":2000""");
            WotOtlpDelivery route = host.Activate(fixture.Owner, binding);
            Assert.That(route.TryEnqueue(Point(1)), Is.True);
            await fixture.Clock.WaitUntilArmedAsync(2000);
            fixture.Clock.Advance(1000);
            Assert.That(fixture.Calls, Is.Empty);
            Assert.That(route.TryEnqueue(Point(2)), Is.True);
            await fixture.Clock.FireAsync(2000);
            await UntilAsync(() => route.Inspect().Accepted == 2);
            Call call = fixture.Calls.Single();
            Assert.That(call.Method, Is.EqualTo(HttpMethod.Post));
            Assert.That(call.MediaType, Is.EqualTo("application/json"));
            Assert.That(call.Path.AbsolutePath, Is.EqualTo(path));
            Assert.That(call.Gzip, Is.True);
            Assert.That(call.Bearer, Is.True);
            WotCredentialReference reference = fixture.Reference!;
            Assert.That(reference.Endpoint, Is.EqualTo(call.Path.AbsoluteUri));
            Assert.That(reference.SchemeName, Is.EqualTo("outbound"));
            Assert.That(reference.BindingUri, Is.EqualTo("http://opcfoundation.org/UA/WoT-Observability/OtlpHttp"));
            Assert.That(call.Points, Is.EqualTo(["1", "2"]));
            Assert.That(call.Body, Does.Contain("org.opcfoundation.wot.observability"));
            Assert.That(call.Body, Does.Contain("org.opcfoundation.wot.subject"));
            Assert.That(route.Inspect().WaitingBytes, Is.Zero);
        }

        [TestCase("http://a.example")]
        [TestCase("https://a.example?redirect=b")]
        [TestCase("https://a.example#fragment")]
        [TestCase("https://user@a.example")]
        [TestCase("https://a.example/{model}")]
        public void RefusesUnsafeTargets(string target)
        {
            Assert.That(() => Binding(target), Throws.TypeOf<FormatException>());
        }

        [TestCase(",\"o:base\":\"https://a.example/other\"")]
        [TestCase(""","o:workers":2""")]
        [TestCase(""","o:queueAgeMs":0""")]
        [TestCase(",\"o:overflow\":\"random\"")]
        [TestCase(""","o:replayOnly":true""")]
        [TestCase(",\"o:token\":\"not-a-scheme\"")]
        public void RejectsConflictingOrUnsupportedDeclarations(string extras)
        {
            Assert.That(() => Binding(extras: extras), Throws.TypeOf<FormatException>());
        }

        [Test]
        public async Task RequiresOwnerSchemePublicationAndPinnedApprovedTarget()
        {
            Assert.That(() => Binding(extras: ""","o:security":["outbound"]"""), Throws.TypeOf<FormatException>());
            Assert.That(() => Binding(signals: "\"metrics\",\"logs\""), Throws.TypeOf<FormatException>());
            var fixture = new Fixture();
            await using WotOtlpHost host = await fixture.StartAsync();
            fixture.Authorized = false;
            Assert.That(() => host.Activate(fixture.Owner, Binding()), Throws.TypeOf<UnauthorizedAccessException>());
            fixture.Authorized = true;
            Assert.That(() => host.Activate(fixture.Owner, Binding("https://unlisted.example")),
                Throws.TypeOf<UnauthorizedAccessException>());
            WotOtlpDelivery route = host.Activate(fixture.Owner, Binding("https://a.example"));
            Assert.That(() => host.Activate(fixture.Owner, Binding("https://A.example:443/", name: "second")),
                Throws.InvalidOperationException);
            fixture.InspectAllowed = false;
            Assert.That(() => route.Inspect(), Throws.TypeOf<UnauthorizedAccessException>());
            Assert.That(fixture.Calls, Is.Empty);
        }

        [TestCase("oldest", "2", "3", 1)]
        [TestCase("incoming", "1", "2", 3)]
        public async Task OverflowsOnlyBeyondRecordCapacity(string mode, string first, string second, int discarded)
        {
            var fixture = new Fixture();
            await using WotOtlpHost host = await fixture.StartAsync();
            WotOtlpDelivery route = host.Activate(fixture.Owner,
                Binding(extras: $",\"o:queueRecords\":2,\"o:overflow\":\"{mode}\""));
            Assert.That(route.TryEnqueue(Point(1)), Is.True);
            Assert.That(route.TryEnqueue(Point(2)), Is.True);
            Assert.That(route.Inspect().LocalDiscards, Is.Zero);
            Assert.That(route.TryEnqueue(Point(3)), Is.EqualTo(mode == "oldest"));
            await fixture.Clock.FireAsync(1000);
            await UntilAsync(() => route.Inspect().Accepted == 2);
            Assert.That(fixture.Calls.Single().Points, Is.EqualTo([first, second]));
            WotOtlpDiagnostic loss = route.Inspect().Recent.ToList().Single();
            Assert.That(loss.Reason, Is.EqualTo(WotOtlpReason.QueueRecords));
            Assert.That(loss.Sequence, Is.EqualTo(discarded));
            Assert.That(loss.Limit, Is.EqualTo(2));
        }

        [TestCase("oldest")]
        [TestCase("incoming")]
        public async Task ImpossibleOfferPreservesFlightAndWaitingRecord(string mode)
        {
            var fixture = new Fixture();
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Respond = async (_, token) =>
            {
                await release.Task.WaitAsync(token);
                return Reply();
            };
            await using WotOtlpHost host = await fixture.StartAsync();
            WotOtlpRecord one = Point(1);
            WotOtlpRecord two = Point(2);
            WotOtlpRecord larger = Point(333);
            int bytes = one.RequestBytes + two.RequestBytes;
            WotOtlpDelivery route = host.Activate(fixture.Owner, Binding(
                extras: $",\"o:queueBytes\":{bytes},\"o:overflow\":\"{mode}\""));
            route.TryEnqueue(one);
            await fixture.Clock.FireAsync(1000);
            await UntilAsync(() => fixture.Calls.Count == 1);
            Assert.That(route.TryEnqueue(two), Is.True);
            Assert.That(larger.RequestBytes, Is.LessThan(bytes));
            Assert.That(route.TryEnqueue(larger), Is.False);
            WotOtlpDiagnostics state = route.Inspect();
            Assert.That(state.WaitingBytes, Is.EqualTo(two.RequestBytes));
            Assert.That(state.InFlightBytes, Is.EqualTo(one.RequestBytes));
            Assert.That(state.LocalDiscards, Is.EqualTo(1));
            Assert.That(state.Recent.Count, Is.EqualTo(1));
            Assert.That(state.Recent[0].Reason, Is.EqualTo(WotOtlpReason.QueueBytes));
            Assert.That(state.Recent[0].Sequence, Is.EqualTo(3));
            release.SetResult(true);
            await fixture.Clock.FireAsync(2000);
            await UntilAsync(() => route.Inspect().Accepted == 2);
            Assert.That(fixture.Calls.Last().Points, Is.EqualTo(["2"]));
        }

        [Test]
        public async Task SplitsAtExactUncompressedRequestLimit()
        {
            var fixture = new Fixture();
            await using WotOtlpHost host = await fixture.StartAsync();
            int limit = Point(1).RequestBytes;
            WotOtlpDelivery route = host.Activate(fixture.Owner,
                Binding(extras: $",\"o:requestBytes\":{limit},\"o:compression\":\"gzip\""));
            Assert.That(route.TryEnqueue(Point(1)), Is.True);
            Assert.That(route.TryEnqueue(Point(222)), Is.False);
            Assert.That(route.TryEnqueue(Point(3)), Is.True);
            Assert.That(route.TryEnqueue(Point(4)), Is.True);
            await fixture.Clock.FireAsync(1000);
            await UntilAsync(() => route.Inspect().Accepted == 3);
            Assert.That(fixture.Calls.Select(call => call.Points.Single()), Is.EqualTo(["1", "3", "4"]));
            Assert.That(fixture.Calls.Select(call => Encoding.UTF8.GetByteCount(call.Body)), Is.All.EqualTo(limit));
            WotOtlpDiagnostic loss = route.Inspect().Recent.ToList().Single();
            Assert.That(loss.Reason, Is.EqualTo(WotOtlpReason.RequestBytes));
            Assert.That(loss.Limit, Is.EqualTo(limit));
            Assert.That(loss.Value, Is.EqualTo(Point(222).RequestBytes));
        }

        [TestCase(200, "{}", 2, 0, 1)]
        [TestCase(200, """{"partialSuccess":{}}""", 2, 0, 1)]
        [TestCase(200, """{"partialSuccess":{"errorMessage":"private"}}""", 2, 0, 1)]
        [TestCase(200, """{"partialSuccess":{"rejectedDataPoints":"1"}}""", 1, 1, 1)]
        [TestCase(400, "{}", 0, 0, 3)]
        [TestCase(307, "{}", 0, 0, 3)]
        public async Task DistinguishesBatchReportsFromLocalLoss(
            int status, string json, int accepted, int rejected, int discarded)
        {
            var fixture = new Fixture
            {
                Respond = (_, _) => Task.FromResult(Reply(status, json))
            };
            await using WotOtlpHost host = await fixture.StartAsync();
            WotOtlpDelivery route = host.Activate(fixture.Owner, Binding(extras: ""","o:queueRecords":2"""));
            route.TryEnqueue(Point(1));
            route.TryEnqueue(Point(2));
            route.TryEnqueue(Point(3));
            await fixture.Clock.FireAsync(1000);
            await UntilAsync(() => route.Inspect().Accepted +
                route.Inspect().ReceiverRejected +
                route.Inspect().LocalDiscards == 3);
            WotOtlpDiagnostics state = route.Inspect();
            Assert.That(state.Accepted, Is.EqualTo(accepted));
            Assert.That(state.ReceiverRejected, Is.EqualTo(rejected));
            Assert.That(state.LocalDiscards, Is.EqualTo(discarded));
            Assert.That(state.Attempts, Is.EqualTo(1));
            Assert.That(state.Unknown, Is.Zero);
            Assert.That(fixture.Calls.Single().Points, Is.EqualTo(["2", "3"]));
            if (rejected != 0)
            {
                Assert.That(state.Recent[^1].Sequence, Is.Null);
                Assert.That(state.Recent[^1].Reason, Is.EqualTo(WotOtlpReason.Rejected));
            }
            if (json.Contains("private", StringComparison.Ordinal))
            {
                Assert.That(state.Recent[^1].Reason, Is.EqualTo(WotOtlpReason.Warning));
                Assert.That(state.Recent[^1].Message, Is.EqualTo("redacted"));
            }
            if (status != 200)
            {
                Assert.That(state.Recent[^1].HttpStatus, Is.EqualTo(status));
                Assert.That(state.Recent[^1].Reason, Is.EqualTo(WotOtlpReason.PermanentFailure));
            }
        }

        [TestCase(55000, 5, 60000, WotOtlpReason.QueueAgeMs)]
        [TestCase(8000, 10, 18000, WotOtlpReason.TimeoutMs)]
        public async Task RetryCannotExtendEitherClock(int delay, int retry, int due, WotOtlpReason reason)
        {
            var fixture = new Fixture
            {
                Respond = (_, _) => Task.FromResult(Reply(503, retrySeconds: retry))
            };
            await using WotOtlpHost host = await fixture.StartAsync();
            WotOtlpDelivery route = host.Activate(fixture.Owner, Binding(extras: $",\"o:batchDelayMs\":{delay}"));
            route.TryEnqueue(Point(1));
            await fixture.Clock.FireAsync(delay);
            await UntilAsync(() => route.Inspect() is { Attempts: 1, WaitingRecords: 1 });
            await fixture.Clock.FireAsync(due);
            await UntilAsync(() => route.Inspect().LocalDiscards == 1);
            Assert.That(route.Inspect().Recent.ToList().Single().Reason, Is.EqualTo(reason));
            Assert.That(fixture.Calls, Has.Count.EqualTo(1));
        }

        [Test]
        public async Task AgeCanExpireBeforeAnySend()
        {
            var fixture = new Fixture();
            await using WotOtlpHost host = await fixture.StartAsync();
            WotOtlpDelivery route = host.Activate(fixture.Owner, Binding(extras: ""","o:queueAgeMs":400"""));
            route.TryEnqueue(Point(1));
            await fixture.Clock.FireAsync(400);
            Assert.That(route.Inspect().Recent.ToList().Single().Reason, Is.EqualTo(WotOtlpReason.QueueAgeMs));
            Assert.That(fixture.Calls, Is.Empty);
        }

        [Test]
        public async Task RegroupingPreservesFirstSendAndAttemptsPerPoint()
        {
            var fixture = new Fixture();
            fixture.Respond = (_, _) => Task.FromResult(fixture.Calls.Count switch
            {
                1 => Reply(503, retrySeconds: 3),
                2 => Reply(503, retrySeconds: 7),
                _ => Reply()
            });
            await using WotOtlpHost host = await fixture.StartAsync();
            WotOtlpDelivery route = host.Activate(fixture.Owner, Binding());
            route.TryEnqueue(Point(1));
            await fixture.Clock.FireAsync(1000);
            await fixture.Clock.WaitUntilArmedAsync(4000);
            route.TryEnqueue(Point(2));
            await fixture.Clock.FireAsync(4000);
            await UntilAsync(() => route.Inspect() is { Attempts: 2, WaitingRecords: 2 });
            await fixture.Clock.FireAsync(11000);
            await UntilAsync(() => route.Inspect().Accepted == 1);
            Assert.That(fixture.Calls.ElementAt(1).Points, Is.EqualTo(["1", "2"]));
            Assert.That(fixture.Calls.Last().Points, Is.EqualTo(["2"]));
            WotOtlpDiagnostic loss = route.Inspect().Recent.ToList().Single();
            Assert.That(loss.Sequence, Is.EqualTo(1));
            Assert.That(loss.Reason, Is.EqualTo(WotOtlpReason.TimeoutMs));
        }

        [Test]
        public async Task ExhaustsExactlyFourAttemptsWithExponentialBackoff()
        {
            var fixture = new Fixture
            {
                Respond = (_, _) => Task.FromResult(Reply(503))
            };
            await using WotOtlpHost host = await fixture.StartAsync();
            WotOtlpDelivery route = host.Activate(fixture.Owner, Binding());
            route.TryEnqueue(Point(1));
            int attempts = 0;
            foreach (int due in new[] { 1000, 2000, 4000, 8000 })
            {
                await fixture.Clock.FireAsync(due);
                attempts++;
                await UntilAsync(() => route.Inspect().Attempts == attempts);
            }
            await UntilAsync(() => route.Inspect().LocalDiscards == 1);
            Assert.That(fixture.Calls, Has.Count.EqualTo(4));
            Assert.That(route.Inspect().Unknown, Is.Zero);
            WotOtlpDiagnostic loss = route.Inspect().Recent.ToList().Single();
            Assert.That(loss.Reason, Is.EqualTo(WotOtlpReason.Attempts));
            Assert.That(loss.Limit, Is.EqualTo(4));
        }

        [Test]
        public async Task RevokedApprovalStopsRetryWithoutLookingUpCredentialsAgain()
        {
            var fixture = new Fixture
            {
                Respond = (_, _) => Task.FromResult(Reply(429, retrySeconds: 2))
            };
            await using WotOtlpHost host = await fixture.StartAsync();
            WotOtlpDelivery route = host.Activate(fixture.Owner, Binding());
            route.TryEnqueue(Point(1));
            await fixture.Clock.FireAsync(1000);
            await fixture.Clock.WaitUntilArmedAsync(3000);
            fixture.Authorized = false;
            await fixture.Clock.FireAsync(3000);
            await UntilAsync(() => route.Inspect().LocalDiscards == 1);
            Assert.That(route.Inspect().Recent.ToList().Single().Reason, Is.EqualTo(WotOtlpReason.Authorization));
            Assert.That(route.TryEnqueue(Point(2)), Is.False);
            Assert.That(fixture.Lookups, Is.EqualTo(1));
            Assert.That(fixture.Calls, Has.Count.EqualTo(1));
        }

        [TestCase(429)]
        [TestCase(503)]
        public async Task ReauthorizesEachSurvivorAfterThrottle(int status)
        {
            var fixture = new Fixture();
            fixture.Respond = (_, _) => Task.FromResult(fixture.Calls.Count == 1
                ? Reply(status, retrySeconds: 3)
                : Reply());
            await using WotOtlpHost host = await fixture.StartAsync();
            WotOtlpDelivery route = host.Activate(fixture.Owner, Binding());
            route.TryEnqueue(Point(1, optional: true));
            route.TryEnqueue(Point(2));
            await fixture.Clock.FireAsync(1000);
            await fixture.Clock.WaitUntilArmedAsync(4000);
            fixture.OptionalAllowed = false;
            fixture.Clock.Advance(3999);
            Assert.That(fixture.Calls, Has.Count.EqualTo(1));
            await fixture.Clock.FireAsync(4000);
            await UntilAsync(() => route.Inspect().Accepted == 1);
            Assert.That(fixture.Calls.First().Points, Is.EqualTo(["1", "2"]));
            Assert.That(fixture.Calls.Last().Points, Is.EqualTo(["2"]));
            Assert.That(route.Inspect().Recent.ToList().Single().Reason, Is.EqualTo(WotOtlpReason.Authorization));
            Assert.That(fixture.Lookups, Is.EqualTo(2));
        }

        [Test]
        public async Task MalformedAcknowledgementsDoNotCreditRecordsOrLoseTheHttpStatus()
        {
            var fixture = new Fixture();
            fixture.Respond = (_, _) => Task.FromResult(fixture.Calls.Count switch
            {
                1 => Reply(json: """{"partialSuccess":{"rejectedDataPoints":"2"}}"""),
                2 => Reply(json: """{"partialSuccess":{"errorMessage":7}}"""),
                3 => Reply(json: new string(' ', 65535) + "{}"),
                _ => Reply(json: new string(' ', 65534) + "{}")
            });
            await using WotOtlpHost host = await fixture.StartAsync();
            WotOtlpDelivery route = host.Activate(fixture.Owner, Binding(extras: ""","o:maxRetries":0"""));
            for (int i = 1; i <= 4; i++)
            {
                Assert.That(route.TryEnqueue(Point(i)), Is.True);
                await fixture.Clock.FireAsync(i * 1000);
                await UntilAsync(() => route.Inspect() is { WaitingRecords: 0, InFlightRecords: 0 });
            }
            WotOtlpDiagnostics state = route.Inspect();
            Assert.That(state.Attempts, Is.EqualTo(4));
            Assert.That(state.Accepted, Is.EqualTo(1));
            Assert.That(state.ReceiverRejected, Is.Zero);
            Assert.That(state.Unknown, Is.EqualTo(3));
            Assert.That(state.LocalDiscards, Is.EqualTo(3));
            Assert.That(state.Recent.ToList().Select(item => item.Sequence), Is.EqualTo(new long?[] { 1, 2, 3 }));
            Assert.That(state.Recent.ToList().Select(item => item.HttpStatus), Is.All.EqualTo(200));
        }

        [Test]
        public async Task FinalMissingAcknowledgementIsUnknownOncePerRecord()
        {
            var fixture = new Fixture
            {
                Respond = (_, _) => throw new HttpRequestException()
            };
            await using WotOtlpHost host = await fixture.StartAsync();
            WotOtlpDelivery route = host.Activate(fixture.Owner,
                Binding(extras: ""","o:queueRecords":2,"o:maxRetries":1"""));
            route.TryEnqueue(Point(1));
            route.TryEnqueue(Point(2));
            route.TryEnqueue(Point(3));
            await fixture.Clock.FireAsync(1000);
            await UntilAsync(() => route.Inspect() is { Attempts: 1, WaitingRecords: 2, InFlightRecords: 0 });
            await fixture.Clock.FireAsync(2000);
            await UntilAsync(() => route.Inspect().LocalDiscards == 3);
            WotOtlpDiagnostics state = route.Inspect();
            Assert.That(state.Unknown, Is.EqualTo(2));
            Assert.That(state.ReceiverRejected, Is.Zero);
            Assert.That(state.Attempts, Is.EqualTo(2));
            Assert.That(fixture.Calls.First().Body, Is.EqualTo(fixture.Calls.Last().Body));
            Assert.That(state.Counts.ToList().Single(entry => entry.Reason == WotOtlpReason.Attempts).Count,
                Is.EqualTo(2));
        }

        [Test]
        public async Task BlockedRouteDoesNotDelayAnotherRouteOrRegistryRetirement()
        {
            var fixture = new Fixture();
            var block = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Respond = async (call, token) =>
            {
                if (call.Path.Host == "b.example")
                {
                    await block.Task.WaitAsync(token);
                }
                return Reply();
            };
            await using WotOtlpHost host = await fixture.StartAsync();
            WotOtlpDelivery blocked = host.Activate(fixture.Owner,
                Binding("https://b.example", name: "B", extras: ""","o:queueRecords":1"""));
            WotOtlpDelivery other = host.Activate(fixture.Owner, Binding());
            WotOtlpRecord item = Point(1);
            blocked.TryEnqueue(item);
            await fixture.Clock.FireAsync(1000);
            await UntilAsync(() => fixture.Calls.Count == 1);
            Assert.That(blocked.TryEnqueue(Point(2)), Is.False);
            Assert.That(blocked.Inspect().InFlightRecords, Is.EqualTo(1));
            Assert.That(other.TryEnqueue(item), Is.True);
            await fixture.Clock.FireAsync(2000);
            await UntilAsync(() => other.Inspect().Accepted == 1);
            Assert.That(fixture.Calls.Last().Path.Host, Is.EqualTo("a.example"));
            Assert.That(blocked.Inspect().LocalDiscards, Is.EqualTo(1));
            fixture.Unload();
            Assert.That(blocked.TryEnqueue(item), Is.False);
            await blocked.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(blocked.Inspect().Unknown, Is.EqualTo(1));
            Assert.That(blocked.Inspect().Recent[^1].Reason, Is.EqualTo(WotOtlpReason.Retired));
            Assert.That(other.Inspect().LocalDiscards, Is.Zero);
            Assert.That(() => host.Activate(fixture.Owner, Binding()), Throws.TypeOf<UnauthorizedAccessException>());
        }

        [Test]
        public async Task ReceiverRejectionStaysWithTheOriginatingOwner()
        {
            var fixture = new Fixture
            {
                Respond = (call, _) => Task.FromResult(call.Points[0] == "1"
                    ? Reply(json: """{"partialSuccess":{"rejectedDataPoints":"1"}}""")
                    : Reply())
            };
            await using WotOtlpHost host = await fixture.StartAsync();
            WotOtlpBinding binding = Binding();
            WotOtlpDelivery first = host.Activate(fixture.Owner, binding);
            WotOtlpDelivery second = host.Activate(fixture.OtherOwner, binding);
            first.TryEnqueue(Point(1));
            first.TryEnqueue(Point(2));
            second.TryEnqueue(Point(3));
            second.TryEnqueue(Point(4));
            await fixture.Clock.WaitUntilArmedAsync(1000, count: 2);
            fixture.Clock.Advance(1000);
            await UntilAsync(() => first.Inspect().ReceiverRejected == 1 && second.Inspect().Accepted == 2);
            Assert.That(fixture.Calls.Select(call => string.Join(",", call.Points)), Is.EquivalentTo(
                ["1,2", "3,4"]));
            Assert.That(second.Inspect().ReceiverRejected, Is.Zero);
            Assert.That(first.Inspect().Period, Is.Not.EqualTo(second.Inspect().Period));
            Assert.That(first.Inspect().Recent.ToList().Single().Sequence, Is.Null);
        }

        [Test]
        public async Task SeparatesLogsAndSpansAndReadsTheirRejectionUnits()
        {
            var fixture = new Fixture
            {
                Respond = (call, _) => Task.FromResult(call.Path.AbsolutePath == "/site/v1/logs"
                    ? Reply(json: """{"partialSuccess":{"rejectedLogRecords":"1"}}""")
                    : Reply(json: """{"partialSuccess":{"rejectedSpans":1}}"""))
            };
            await using WotOtlpHost host = await fixture.StartAsync();
            WotOtlpDelivery route = host.Activate(fixture.Owner,
                Binding(useBase: true, signals: "\"logs\",\"traces\""));
            using var log = JsonDocument.Parse("""
                {"timeUnixNano":"10","body":{"stringValue":"event"},"attributes":[
                  {"key":"org.opcfoundation.wot.source","value":{"stringValue":"urn:asset#/events/change"}}]}
                """);
            using var span = JsonDocument.Parse("""
                {"traceId":"01010101010101010101010101010101","spanId":"0202020202020202",
                 "name":"operation","startTimeUnixNano":"20","endTimeUnixNano":"30","attributes":[
                  {"key":"org.opcfoundation.wot.source","value":{"stringValue":"urn:asset#/actions/run"}}]}
                """);
            JsonElement resource = Point(1).Resource;
            route.TryEnqueue(new WotOtlpRecord("event", WotOtlpSignal.Logs, resource, log.RootElement));
            route.TryEnqueue(new WotOtlpRecord("operation", WotOtlpSignal.Traces, resource, span.RootElement));
            await UntilAsync(() => route.Inspect().ReceiverRejected == 1);
            await fixture.Clock.FireAsync(1000);
            await UntilAsync(() => route.Inspect().ReceiverRejected == 2);
            Assert.That(fixture.Calls.First().Path.AbsolutePath, Is.EqualTo("/site/v1/logs"));
            Assert.That(fixture.Calls.First().Body, Does.Contain("\"logRecords\""));
            Assert.That(fixture.Calls.Last().Path.AbsolutePath, Is.EqualTo("/site/v1/traces"));
            Assert.That(fixture.Calls.Last().Body, Does.Contain("\"spans\""));
            Assert.That(route.Inspect().LocalDiscards, Is.Zero);
        }

        [Test]
        public async Task RegistrationIsOptInAndStopsWithHost()
        {
            var fixture = new Fixture();
            var services = new ServiceCollection();
            services.AddSingleton(fixture.Registry.Object);
            services.AddSingleton<IWotOtlpPolicy>(fixture);
            IOpcUaBuilder builder = services.AddOpcUa().AddWotEndpointPolicy(fixture.Endpoints);
            Assert.That(services.Any(service => service.ServiceType == typeof(WotOtlpHost)), Is.False);
            builder.AddWotOtlpDelivery("plant");
            await using ServiceProvider provider = services.BuildServiceProvider();
            WotOtlpHost host = provider.GetRequiredService<WotOtlpHost>();
            Assert.That(provider.GetServices<IHostedService>().OfType<WotOtlpHost>().Single(), Is.SameAs(host));
            Assert.That(() => host.Activate(fixture.Owner, Binding()), Throws.InvalidOperationException);
            await host.StartAsync();
            WotOtlpDelivery route = host.Activate(fixture.Owner, Binding());
            await host.StopAsync();
            Assert.That(route.TryEnqueue(Point(1)), Is.False);
        }

        [Test]
        [Category("CTT-WOTOB-VIEW-004")]
        public void OnlyExplicitLiveDeliveryCanSupplyAnOtlpRoute()
        {
            Assert.That(Binding().Name, Is.EqualTo("A"));
            foreach (string declaration in new[]
            {
                string.Empty, "\"o:mode\":\"mapping\",", "\"o:mode\":\"minimal\",", "\"o:mode\":\"full\",",
                "\"o:acquisition\":{\"o:mode\":\"delivery\"},", "\"o:mode\":\"delivery\",\"o:record\":{},",
                "\"o:mode\":\"delivery\",\"o:replay\":{},",
                "\"o:mode\":\"delivery\",\"http://opcfoundation.org/UA/WoT-Observability/mode\":\"delivery\","
            })
            {
                Assert.That(() => Binding(mode: declaration), Throws.TypeOf<FormatException>(), declaration);
            }
            Assert.That(() => Binding(extras: ""","o:replayOnly":false"""), Throws.TypeOf<FormatException>());
            Assert.That(() => Binding(extraExport: """,{"@type":"o:OtlpHttp","o:name":"B"}"""),
                Throws.TypeOf<FormatException>());
            Assert.That(() => Binding(scenario: "urn:not-export"), Throws.TypeOf<FormatException>());
            Assert.That(() => Binding(kind: "\"Thing\",\"wot:projection\""), Throws.TypeOf<FormatException>());
            Assert.That(() => Binding(kind: "\"tm:ThingModel\""), Throws.TypeOf<FormatException>());
        }

        [Test]
        [Category("CTT-WOTOB-VIEW-004")]
        public async Task RestartDiscardsWaitingRecordsBeforeDispatch()
        {
            var fixture = new Fixture();
            WotOtlpBinding binding = Binding();
            await using (WotOtlpHost first = await fixture.StartAsync())
            {
                WotOtlpDelivery route = first.Activate(fixture.Owner, binding);
                Assert.That(route.TryEnqueue(Point(1)), Is.True);
                await fixture.Clock.WaitUntilArmedAsync(1000);
                Assert.That(route.Inspect().WaitingRecords, Is.EqualTo(1));
            }
            await using WotOtlpHost second = await fixture.StartAsync();
            WotOtlpDelivery replacement = second.Activate(fixture.Owner, binding);
            Assert.That(replacement.Inspect().WaitingRecords, Is.Zero);
            Assert.That(replacement.TryEnqueue(Point(2)), Is.True);
            await fixture.Clock.FireAsync(1000);
            await UntilAsync(() => replacement.Inspect().Accepted == 1);
            Assert.That(fixture.Calls.Single().Points, Is.EqualTo(["2"]));
        }

        [Test]
        [Category("CTT-WOTOB-DELIVERY-002")]
        public async Task ReceiverNameSelectsExactlyOneApprovedConfiguration()
        {
            var fixture = new Fixture { ApprovedOwnerOnly = true };
            await using WotOtlpHost host = await fixture.StartAsync();
            var receiver = new WotOtlpReceiver("local", "r1", "https://a.example/path", false, "receiver-auth",
                [new KeyValuePair<string, string>("X-Plant", "test")]);
            var different = new WotOtlpReceiver("Local", "r1", "https://b.example", false, "other");
            Assert.That(() => Binding(receivers: [different]),
                Throws.TypeOf<FormatException>().With.Message.Contains("local"));
            Assert.That(() => Binding(receivers: [receiver, receiver]),
                Throws.TypeOf<FormatException>().With.Message.Contains("local"));
            Assert.That(() => Binding(extras: ""","o:endpoint":"https://b.example" """),
                Throws.TypeOf<FormatException>());
            WotOtlpBinding binding = Binding(receivers: [different, receiver]);
            Assert.That(binding.Receiver, Is.SameAs(receiver));
            Assert.That(() => host.Activate(fixture.OtherOwner, binding),
                Throws.TypeOf<UnauthorizedAccessException>().With.Message.Contains("local"));
            Assert.That(fixture.Lookups, Is.Zero);
            Assert.That(fixture.Calls, Is.Empty);
            WotOtlpDelivery route = host.Activate(fixture.Owner, binding);
            Assert.That(route.TryEnqueue(Point(1)), Is.True);
            await fixture.Clock.FireAsync(1000);
            await UntilAsync(() => route.Inspect().Accepted == 1);
            Assert.That(fixture.Calls.Single().Path.AbsoluteUri, Is.EqualTo("https://a.example/path"));
            Assert.That(fixture.Calls.Single().Plant, Is.EqualTo("test"));
            Assert.That(fixture.Reference!.SchemeName, Is.EqualTo("receiver-auth"));
            fixture.ApprovedRevision = "r2";
            Assert.That(route.TryEnqueue(Point(2)), Is.False);
            Assert.That(fixture.Lookups, Is.EqualTo(1));
        }

        [Test]
        [Category("CTT-WOTOB-DELIVERY-002")]
        public void AdditionalHeadersCannotSupplyCredentialsOrChangeAuthority()
        {
            foreach (string header in new[] { "Authorization", "proxy-AUTHORIZATION", "COokie", "Host" })
            {
                Assert.That(() => new WotOtlpReceiver("local", "r1", "https://a.example", true, "ref",
                    [new KeyValuePair<string, string>(header, "invalid")]), Throws.TypeOf<FormatException>(), header);
            }
        }

        [Test]
        [Category("CTT-WOTOB-SUBJECT-001")]
        public void MetricPointMustMatchTheResourceSubjectAndIdentifyItsSource()
        {
            WotOtlpRecord valid = Point(1);
            string original = valid.Resource.GetRawText();
            foreach (string key in new[] { "service.name", "service.instance.id", "org.opcfoundation.wot.subject" })
            {
                using var missing = JsonDocument.Parse(original.Replace(key, "missing", StringComparison.Ordinal));
                Assert.That(() => new WotOtlpRecord("value", valid.Signal, missing.RootElement, valid.Item),
                    Throws.ArgumentException, key);
            }
            foreach (string invalid in new[]
            {
                original.Replace("service.name", "service.instance.id", StringComparison.Ordinal),
                original.Replace("urn:asset", "urn:other", StringComparison.Ordinal)
            })
            {
                using var resource = JsonDocument.Parse(invalid);
                Assert.That(() => new WotOtlpRecord("value", valid.Signal, resource.RootElement, valid.Item),
                    Throws.ArgumentException);
            }
            using var noPointer = JsonDocument.Parse(valid.Item.GetRawText()
                .Replace("#/properties/p", string.Empty, StringComparison.Ordinal));
            Assert.That(() => new WotOtlpRecord("value", valid.Signal, valid.Resource, noPointer.RootElement),
                Throws.ArgumentException.With.Message.Contains("affordance pointer"));
        }

        private static WotOtlpBinding Binding(
            string address = "https://a.example/site",
            bool useBase = false,
            string name = "A",
            string extras = "",
            ArrayOf<WotOtlpReceiver> receivers = default,
            string signals = "\"metrics\"",
            string mode = "\"o:mode\":\"delivery\",",
            string extraExport = "",
            string kind = "\"Thing\"",
            string scenario = "http://opcfoundation.org/UA/WoT-Observability/Export")
        {
            if (receivers.IsNull)
            {
                receivers = [new WotOtlpReceiver("local", "r1", address, useBase, "outbound")];
            }
            string json = $$$"""
                {
                  "@context":{"o":"http://opcfoundation.org/UA/WoT-Observability/"},
                  "@type":[{{{kind}}}],"wot:scenario":"{{{scenario}}}",{{{mode}}}
                  "o:settings":{"o:queueRecords":5,"o:maxRetries":3},
                  "o:exports":[{
                    "@type":"o:OtlpHttp","o:name":"{{{name}}}","o:receiver":"local",
                    "o:signals":[{{{signals}}}],"o:encoding":"json"{{{extras}}}
                  }{{{extraExport}}}]
                }
                """;
            using var view = WotDocument.Parse(Encoding.UTF8.GetBytes(json));
            return WotOtlpBinding.FromView(view, name, receivers);
        }

        private static WotOtlpRecord Point(int time, bool optional = false)
        {
            string attribute = optional
                ? """,{"key":"extra","value":{"stringValue":"restricted"}}"""
                : string.Empty;
            using var resource = JsonDocument.Parse("""
                {"attributes":[
                  {"key":"service.name","value":{"stringValue":"line"}},
                  {"key":"service.instance.id","value":{"stringValue":"exporter-1"}},
                  {"key":"org.opcfoundation.wot.subject","value":{"stringValue":"urn:asset"}}]}
                """);
            using var metric = JsonDocument.Parse($$$"""
                {"name":"pressure","gauge":{"dataPoints":[{
                  "attributes":[
                    {"key":"org.opcfoundation.wot.subject","value":{"stringValue":"urn:asset"}},
                    {"key":"org.opcfoundation.wot.source","value":{"stringValue":"urn:asset#/properties/p"}}
                    {{{attribute}}}],
                  "timeUnixNano":"{{{time}}}","asInt":"{{{time}}}"
                }]}}
                """);
            return new WotOtlpRecord("pressure", WotOtlpSignal.Metrics, resource.RootElement, metric.RootElement);
        }

        private static HttpResponseMessage Reply(int status = 200, string json = "{}", int? retrySeconds = null)
        {
            var reply = new HttpResponseMessage((HttpStatusCode)status)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            if (retrySeconds is int seconds)
            {
                reply.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
            }
            if (status == 307)
            {
                reply.Headers.Location = new Uri("https://b.example/redirected");
            }
            return reply;
        }

        private static async Task UntilAsync(Func<bool> reached)
        {
            using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!reached())
            {
                await Task.Delay(1, watchdog.Token);
            }
        }

        private sealed class Fixture : IWotOtlpPolicy, IWotCredentialProvider
        {
            public Fixture()
            {
                const WoTDocumentKindEnum kind = WoTDocumentKindEnum.ThingDescription;
                var version = new WotResourceVersion("r1", WotContentDigest.Compute("data"u8), 4, "application/json",
                    "WoT-TD/1.1", default, default);
                var resource = new WotResource("devices", "pump", kind, [version],
                    activeVersionId: "r1", refreshGeneration: 7);
                var other = new WotResource("devices", "compressor", kind, [version],
                    activeVersionId: "r1", refreshGeneration: 7);
                var group = new WotResourceGroup("devices", kind,
                    ImmutableDictionary<string, WotResource>.Empty.Add("pump", resource).Add("compressor", other));
                m_snapshot = new WotRegistrySnapshot(11,
                    ImmutableDictionary<string, WotResourceGroup>.Empty.Add("devices", group));
                Registry.SetupGet(registry => registry.Current).Returns(() => m_snapshot);
                Owner = new WotOtlpPublication("plant", resource, "view-1");
                OtherOwner = new WotOtlpPublication("plant", other, "view-1");
                Endpoints.AllowedHosts.UnionWith(["a.example", "b.example"]);
            }

            public Mock<IWotRegistryService> Registry { get; } = new();
            public WotOtlpPublication Owner { get; }
            public WotOtlpPublication OtherOwner { get; }
            public WotEndpointPolicy Endpoints { get; } = new();
            public TestClock Clock { get; } = new();
            public ConcurrentQueue<Call> Calls { get; } = new();

            public Func<Call, CancellationToken, Task<HttpResponseMessage>> Respond { get; set; } =
                (_, _) => Task.FromResult(Reply());

            public bool Authorized { get; set; } = true;
            public bool ApprovedOwnerOnly { get; set; }
            public string ApprovedRevision { get; set; } = "r1";
            public bool OptionalAllowed { get; set; } = true;
            public bool InspectAllowed { get; set; } = true;
            public int Lookups => Volatile.Read(ref m_lookups);
            public WotCredentialReference? Reference { get; private set; }

            public async Task<WotOtlpHost> StartAsync()
            {
                var host = new WotOtlpHost("plant", Registry.Object, this, Endpoints, Clock)
                {
                    CreateClient = () => new HttpClient(new Receiver(this)) { Timeout = Timeout.InfiniteTimeSpan }
                };
                await host.StartAsync();
                return host;
            }

            public void Unload()
            {
                WotRegistrySnapshot previous = m_snapshot;
                m_snapshot = WotRegistrySnapshot.Empty;
                Registry.Raise(registry => registry.Changed += null,
                    new WotRegistryChangedEventArgs(previous, m_snapshot, [Owner.ResourceXid], true));
            }

            public IWotCredentialProvider? Authorize(WotOtlpPublication publication, WotOtlpBinding binding)
            {
                return Authorized &&
                    publication.Generation == 7 &&
                    publication.ViewRevision == "view-1" &&
                    binding.Receiver.Revision == ApprovedRevision &&
                    (!ApprovedOwnerOnly || publication == Owner)
                    ? this : null;
            }

            public bool CanSend(WotOtlpPublication publication, WotOtlpBinding binding, WotOtlpRecord record)
            {
                return OptionalAllowed || !record.Item.GetRawText().Contains("restricted", StringComparison.Ordinal);
            }

            public bool CanInspect(WotOtlpPublication publication, WotOtlpBinding binding)
            {
                return InspectAllowed;
            }

            public string RedactReceiverMessage(string message)
            {
                return "redacted";
            }

            public ValueTask<WotCredential?> ResolveAsync(
                WotCredentialReference reference, CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Reference = reference;
                Interlocked.Increment(ref m_lookups);
                return new ValueTask<WotCredential?>(new WotCredential(WotSecurityScheme.Bearer,
                    ImmutableDictionary<string, string>.Empty.Add("Authorization",
                        "Bearer " + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture))));
            }

            private WotRegistrySnapshot m_snapshot;
            private int m_lookups;
        }

        private sealed record Call(Uri Path, HttpMethod Method, string? MediaType, bool Bearer, bool Gzip, string Body)
        {
            public string? Plant { get; init; }

            public string?[] Points
            {
                get
                {
                    using var request = JsonDocument.Parse(Body);
                    JsonElement metric = request.RootElement.GetProperty("resourceMetrics")[0]
                        .GetProperty("scopeMetrics")[0].GetProperty("metrics")[0];
                    return metric.GetProperty("gauge").GetProperty("dataPoints").EnumerateArray()
                        .Select(point => point.GetProperty("timeUnixNano").GetString()).ToArray();
                }
            }
        }

        private sealed class Receiver(Fixture fixture) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request, CancellationToken cancellationToken)
            {
                HttpContent content = request.Content!;
#if NETFRAMEWORK
                byte[] bytes = await content.ReadAsByteArrayAsync().WaitAsync(cancellationToken);
#else
                byte[] bytes = await content.ReadAsByteArrayAsync(cancellationToken);
#endif
                bool gzip = content.Headers.ContentEncoding.Contains("gzip");
                if (gzip)
                {
                    using var source = new MemoryStream(bytes);
                    using var decompressor = new GZipStream(source, CompressionMode.Decompress);
                    using var destination = new MemoryStream();
                    await decompressor.CopyToAsync(destination, 8192, cancellationToken);
                    bytes = destination.ToArray();
                }
                var call = new Call(request.RequestUri!, request.Method, content.Headers.ContentType?.MediaType,
                    request.Headers.Authorization?.Scheme == "Bearer", gzip, Encoding.UTF8.GetString(bytes))
                {
                    Plant = request.Headers.TryGetValues("X-Plant", out IEnumerable<string>? values)
                        ? values.Single() : null
                };
                fixture.Calls.Enqueue(call);
                return await fixture.Respond(call, cancellationToken);
            }
        }

        private sealed class TestClock : TimeProvider
        {
            public override long TimestampFrequency => 1000;

            public override long GetTimestamp()
            {
                return Interlocked.Read(ref m_now);
            }

            public override ITimer CreateTimer(
                TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            {
                var timer = new Deadline(this, callback, state);
                timer.Change(dueTime, period);
                return timer;
            }

            public async Task FireAsync(long milliseconds)
            {
                await WaitUntilArmedAsync(milliseconds);
                Advance(milliseconds);
            }

            public Task WaitUntilArmedAsync(long milliseconds, int count = 1)
            {
                return UntilAsync(() => m_timers.Values.Count(due => due == milliseconds) >= count);
            }

            public void Advance(long milliseconds)
            {
                Interlocked.Exchange(ref m_now, milliseconds);
                foreach (KeyValuePair<Deadline, long> timer in m_timers)
                {
                    if (timer.Value <= milliseconds && m_timers.TryRemove(timer.Key, out _))
                    {
                        timer.Key.Fire();
                    }
                }
            }

            private sealed class Deadline(TestClock clock, TimerCallback callback, object? state) : ITimer
            {
                public bool Change(TimeSpan dueTime, TimeSpan period)
                {
                    clock.m_timers[this] = dueTime == Timeout.InfiniteTimeSpan
                        ? long.MaxValue
                        : clock.GetTimestamp() + (long)dueTime.TotalMilliseconds;
                    return true;
                }

                public void Fire()
                {
                    callback(state);
                }

                public void Dispose()
                {
                    clock.m_timers.TryRemove(this, out _);
                }

                public ValueTask DisposeAsync()
                {
                    Dispose();
                    return default;
                }
            }

            private readonly ConcurrentDictionary<Deadline, long> m_timers = new();
            private long m_now;
        }
    }
}
