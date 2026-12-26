// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Runtime.Serialization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Core.Encoders.Tests
{
    /// <summary>
    /// A generated structure creates the default value of a structure field, such as the
    /// header of a request or response, when the field is first read. Nothing but the
    /// allocation may depend on whether that has happened.
    /// </summary>
    [TestFixture]
    [Category("Encoder")]
    [NonParallelizable]
    public class LazyStructureDefaultTests
    {
        /// <summary>
        /// The ways a field can hold its default value.
        /// </summary>
        public enum DefaultState
        {
            Untouched,
            Read,
            SetToDefault,
            SetToNull,
            SetThenSetToNull
        }

        [Test]
        public void EveryDefaultStateIsEqualAndHashesTheSame(
            [Values] DefaultState left,
            [Values] DefaultState right)
        {
            // fresh instances for each check: comparing may itself create the default.
            Assert.That(Create(left).IsEqual(Create(right)), Is.True);
            bool objectEquals = Create(left).Equals((object)Create(right));
            bool operatorEquals = Create(left) == Create(right);
            Assert.That(objectEquals, Is.True);
            Assert.That(operatorEquals, Is.True);
            Assert.That(Create(left).GetHashCode(), Is.EqualTo(Create(right).GetHashCode()));
            Assert.That(Create(left).ToString(), Is.EqualTo(Create(right).ToString()));
        }

        [Test]
        public void DefaultStateDiffersFromAssignedValue([Values] DefaultState state)
        {
            Assert.That(Create(state).IsEqual(CreateAssigned()), Is.False);
            Assert.That(CreateAssigned().IsEqual(Create(state)), Is.False);
        }

        [Test]
        public void HashCodeDoesNotChangeWhenTheDefaultIsRead()
        {
            var request = new BrowseRequest();
            int before = request.GetHashCode();
            _ = request.RequestHeader;
            _ = request.View;
            Assert.That(request.GetHashCode(), Is.EqualTo(before));
        }

        [Test]
        public void PropertyIsNeverNullAndKeepsItsInstance([Values] DefaultState state)
        {
            BrowseRequest request = Create(state);
            RequestHeader header = request.RequestHeader;
            Assert.That(header, Is.Not.Null);
            Assert.That(request.RequestHeader, Is.SameAs(header));

            header.RequestHandle = 42;
            Assert.That(request.RequestHeader.RequestHandle, Is.EqualTo(42u));
        }

        [Test]
        public void SettingNullRestoresANewDefault()
        {
            BrowseRequest request = CreateAssigned();
            RequestHeader assigned = request.RequestHeader;
            request.RequestHeader = null!;
            Assert.That(request.RequestHeader, Is.Not.SameAs(assigned));
            Assert.That(request.RequestHeader.IsEqual(new RequestHeader()), Is.True);
        }

        [Test]
        public void CloneIsEqualAndIndependent([Values] DefaultState state)
        {
            BrowseRequest original = Create(state);
            var clone = (BrowseRequest)original.Clone();

            Assert.That(clone.IsEqual(original), Is.True);
            Assert.That(clone.RequestHeader, Is.Not.SameAs(original.RequestHeader));
            clone.RequestHeader.RequestHandle = 7;
            clone.View.ViewVersion = 8;
            Assert.That(original.RequestHeader.RequestHandle, Is.Zero);
            Assert.That(original.View.ViewVersion, Is.Zero);
        }

        [Test]
        public void EveryDefaultStateEncodesTheSame([Values] DefaultState state)
        {
            byte[] binary = EncodeBinary(Create(DefaultState.SetToDefault));
            string json = EncodeJson(Create(DefaultState.SetToDefault));
            string xml = EncodeXml(Create(DefaultState.SetToDefault));

            Assert.That(EncodeBinary(Create(state)), Is.EqualTo(binary));
            Assert.That(EncodeJson(Create(state)), Is.EqualTo(json));
            Assert.That(EncodeXml(Create(state)), Is.EqualTo(xml));
        }

        [Test]
        public void EveryStateRoundTripsInAllEncodings([Values] DefaultState state, [Values] bool assigned)
        {
            BrowseRequest expected = assigned ? CreateAssigned() : Create(state);

            Assert.That(DecodeBinary(EncodeBinary(expected)).IsEqual(expected), Is.True);
            Assert.That(DecodeJson(EncodeJson(expected)).IsEqual(expected), Is.True);
            Assert.That(DecodeXml(EncodeXml(expected)).IsEqual(expected), Is.True);
        }

        /// <summary>
        /// The data contract serializer reads the property, so an untouched default is written.
        /// </summary>
        [Test]
        public void DataContractWritesTheUntouchedDefault()
        {
            Assert.That(
                WriteDataContract(new MonitoredItemCreateRequest()),
                Is.EqualTo(WriteDataContract(
                    new MonitoredItemCreateRequest { RequestedParameters = new MonitoringParameters() })));
        }

        /// <summary>
        /// Binary decoding fills the instance the field already holds, as before.
        /// </summary>
        [Test]
        public void BinaryDecoderDecodesIntoTheExistingInstance()
        {
            byte[] body = EncodeBinary(CreateAssigned());
            var target = new BrowseRequest();
            RequestHeader header = target.RequestHeader;

            using var decoder = new BinaryDecoder(body, m_context);
            target.Decode(decoder);

            Assert.That(target.RequestHeader, Is.SameAs(header));
            Assert.That(target.IsEqual(CreateAssigned()), Is.True);
        }

        [Test]
        public void ReusedInstanceShowsNoStateOfThePreviousUse()
        {
            var request = (BrowseRequest)BrowseRequestActivator.Instance.CreateInstance();
            var header = new RequestHeader { RequestHandle = 99, AuditEntryId = "previous" };
            var view = new ViewDescription { ViewVersion = 5 };
            request.RequestHeader = header;
            request.View = view;
            request.Reuse();
            request.Reuse();

            var again = (BrowseRequest)BrowseRequestActivator.Instance.CreateInstance();
            var other = (BrowseRequest)BrowseRequestActivator.Instance.CreateInstance();

            Assert.That(again, Is.SameAs(request), "the pool hands the instance out again");
            Assert.That(other, Is.Not.SameAs(again), "an instance is returned only once");
            Assert.That(again.RequestHeader, Is.Not.SameAs(header));
            Assert.That(again.View, Is.Not.SameAs(view));
            Assert.That(again.RequestHeader, Is.Not.SameAs(other.RequestHeader));
            Assert.That(again.IsEqual(new BrowseRequest()), Is.True);

            // the consumer that kept the header still sees it as it was.
            Assert.That(header.RequestHandle, Is.EqualTo(99u));
        }

        /// <summary>
        /// Threads that read the default first at the same time get the same instance, so a
        /// write through one reference is seen through the other.
        /// </summary>
        [Test]
        public async Task ConcurrentFirstReadsReturnTheSameInstanceAsync()
        {
            const int readers = 4;
            const int rounds = 5000;
            var requests = new BrowseRequest[rounds];
            for (int i = 0; i < rounds; i++)
            {
                requests[i] = new BrowseRequest();
            }
            var seen = new RequestHeader[readers][];
            using var barrier = new Barrier(readers);
            var tasks = new Task[readers];
            for (int r = 0; r < readers; r++)
            {
                int reader = r;
                seen[reader] = new RequestHeader[rounds];
                tasks[reader] = Task.Factory.StartNew(
                    () =>
                    {
                        for (int i = 0; i < rounds; i++)
                        {
                            if (i % 50 == 0)
                            {
                                barrier.SignalAndWait();
                            }
                            seen[reader][i] = requests[i].RequestHeader;
                        }
                    },
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default);
            }
            await Task.WhenAll(tasks).ConfigureAwait(false);

            for (int i = 0; i < rounds; i++)
            {
                for (int r = 0; r < readers; r++)
                {
                    Assert.That(seen[r][i], Is.SameAs(requests[i].RequestHeader));
                }
            }
        }

        /// <summary>
        /// A value assigned while another thread reads the default is never lost.
        /// </summary>
        [Test]
        public async Task AssignedValueWinsOverAConcurrentFirstReadAsync()
        {
            const int rounds = 5000;
            var requests = new BrowseRequest[rounds];
            var assigned = new RequestHeader[rounds];
            for (int i = 0; i < rounds; i++)
            {
                requests[i] = new BrowseRequest();
                assigned[i] = new RequestHeader();
            }
            using var barrier = new Barrier(2);
            Task Run(Action<int> body)
            {
                return Task.Factory.StartNew(
                    () =>
                    {
                        for (int i = 0; i < rounds; i++)
                        {
                            if (i % 50 == 0)
                            {
                                barrier.SignalAndWait();
                            }
                            body(i);
                        }
                    },
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default);
            }
            await Task.WhenAll(
                Run(i => Assert.That(requests[i].RequestHeader, Is.Not.Null)),
                Run(i => requests[i].RequestHeader = assigned[i])).ConfigureAwait(false);

            for (int i = 0; i < rounds; i++)
            {
                Assert.That(requests[i].RequestHeader, Is.SameAs(assigned[i]));
            }
        }

        [Test]
        public void DerivedTypeUsesTheInheritedDefault()
        {
            var untouched = new DerivedResponse();
            var assigned = new DerivedResponse { ResponseHeader = new ResponseHeader() };

            Assert.That(untouched.IsEqual(assigned), Is.True);
            Assert.That(((DerivedResponse)new DerivedResponse().Clone()).ResponseHeader, Is.Not.Null);
            Assert.That(((IServiceResponse)new DerivedResponse()).ResponseHeader, Is.Not.Null);
        }

#if NET
        /// <summary>
        /// Recycling a message creates no header for the pooled instance, and neither does
        /// constructing one whose header is assigned.
        /// </summary>
        [Test]
        public void RecyclingCreatesNoDefault()
        {
            var header = new ResponseHeader();
            // fills the pool, so that an instance is dropped rather than retained in it.
            for (int i = 0; i < 64; i++)
            {
                new WriteResponse { ResponseHeader = header }.Reuse();
            }

            const int count = 1000;
            var responses = new WriteResponse[count];
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < count; i++)
            {
                responses[i] = new WriteResponse { ResponseHeader = header };
            }
            long constructed = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < count; i++)
            {
                responses[i].Reuse();
            }
            long reused = GC.GetAllocatedBytesForCurrentThread();
            var headers = new ResponseHeader[count];
            long beforeHeaders = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < count; i++)
            {
                headers[i] = new ResponseHeader();
            }
            long headerBytes = GC.GetAllocatedBytesForCurrentThread() - beforeHeaders;
            GC.KeepAlive(headers);

            // the pool may allocate a node per returned instance, less than a header.
            Assert.That(constructed - before, Is.LessThan(2 * headerBytes));
            Assert.That(reused - constructed, Is.LessThan(headerBytes));
            TestContext.Out.WriteLine(
                $"per instance: construct {(constructed - before) / count} B, " +
                $"reuse {(reused - constructed) / count} B, header {headerBytes / count} B");
        }
#endif

        [SetUp]
        public void SetUp()
        {
            m_context = ServiceMessageContext.Create(NUnitTelemetryContext.Create());
        }

        private static BrowseRequest Create(DefaultState state)
        {
            var request = new BrowseRequest { RequestedMaxReferencesPerNode = 3 };
            switch (state)
            {
                case DefaultState.Read:
                    _ = request.RequestHeader;
                    _ = request.View;
                    break;
                case DefaultState.SetToDefault:
                    request.RequestHeader = new RequestHeader();
                    request.View = new ViewDescription();
                    break;
                case DefaultState.SetToNull:
                    request.RequestHeader = null!;
                    request.View = null!;
                    break;
                case DefaultState.SetThenSetToNull:
                    request.RequestHeader = new RequestHeader { RequestHandle = 1 };
                    request.View = new ViewDescription { ViewVersion = 1 };
                    request.RequestHeader = null!;
                    request.View = null!;
                    break;
                default:
                    break;
            }
            return request;
        }

        private static BrowseRequest CreateAssigned()
        {
            return new BrowseRequest
            {
                RequestedMaxReferencesPerNode = 3,
                RequestHeader = new RequestHeader { RequestHandle = 12, AuditEntryId = "audit" },
                View = new ViewDescription { ViewId = new NodeId(5), ViewVersion = 2 }
            };
        }

        private byte[] EncodeBinary(BrowseRequest request)
        {
            using var encoder = new BinaryEncoder(m_context);
            request.Encode(encoder);
            return encoder.CloseAndReturnBuffer()!;
        }

        private BrowseRequest DecodeBinary(byte[] body)
        {
            using var decoder = new BinaryDecoder(body, m_context);
            var request = new BrowseRequest();
            request.Decode(decoder);
            return request;
        }

        private string EncodeJson(BrowseRequest request)
        {
            using var encoder = new JsonEncoder(m_context, JsonEncoderOptions.Verbose);
            encoder.WriteEncodeable("Message", request);
            return encoder.CloseAndReturnText();
        }

        private BrowseRequest DecodeJson(string json)
        {
            using var decoder = new JsonDecoder(json, m_context);
            return decoder.ReadEncodeable<BrowseRequest>("Message");
        }

        private string EncodeXml(BrowseRequest request)
        {
            using var encoder = new XmlEncoder(
                new XmlQualifiedName("Root", Namespaces.OpcUaXsd),
                null!,
                m_context);
            encoder.PushNamespace(Namespaces.OpcUaXsd);
            encoder.WriteEncodeable("Message", request);
            encoder.PopNamespace();
            return encoder.CloseAndReturnText()!;
        }

        private BrowseRequest DecodeXml(string xml)
        {
            using var stringReader = new StringReader(xml);
            using var reader = XmlReader.Create(stringReader, CoreUtils.DefaultXmlReaderSettings());
            using var decoder = new XmlDecoder(null, reader, m_context);
            decoder.PushNamespace(Namespaces.OpcUaXsd);
            return decoder.ReadEncodeable<BrowseRequest>("Message");
        }

        private static string WriteDataContract(MonitoredItemCreateRequest value)
        {
            var serializer = new DataContractSerializer(typeof(MonitoredItemCreateRequest));
            using var stream = new MemoryStream();
            serializer.WriteObject(stream, value);
            return Encoding.UTF8.GetString(stream.ToArray());
        }

        private sealed class DerivedResponse : ReadResponse;

        private ServiceMessageContext m_context;
    }
}
