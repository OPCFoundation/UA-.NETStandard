// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.OpenUsd.Server.PubSub;
using Opc.Ua.PubSub.Diagnostics;
using Opc.Ua.PubSub.Encoding;
using Opc.Ua.PubSub.MetaData;
using Opc.Ua.PubSub.Mqtt;
using PubSubJsonDataSetMessage = Opc.Ua.PubSub.Encoding.Json.JsonDataSetMessage;

namespace Opc.Ua.OpenUsd.Tests.PubSub
{
    /// <summary>
    /// Exercises the no-I/O JSON-Minimal keyframe path with independent bytes and payload-shape assertions.
    /// </summary>
    [TestFixture]
    public sealed class OpenUsdMinimalDataSetPublicationTests
    {
        [Test]
        public async Task EncodesBareKeyframeAndExactMqtt5Context()
        {
            OpenUsdMinimalDataSetPublication publication = s_publication with { Subject = "bearing 2" };
            PubSubJsonDataSetMessage frame = s_frame with
            {
                SequenceNumber = uint.MaxValue,
                Timestamp = new DateTimeUtc(new DateTime(2030, 2, 3, 4, 5, 6, 120, DateTimeKind.Utc)),
                Status = new StatusCode(0x40000403)
            };

            MqttMessage message = await EncodeAsync(publication, frame).ConfigureAwait(false);

            Assert.That(message.Topic, Is.EqualTo("plant/east/vibration"));
            Assert.That(message.Qos, Is.EqualTo(MqttQualityOfService.ExactlyOnce));
            Assert.That(message.Retain, Is.False);
            Assert.That(message.ResponseTopic, Is.Null);
            Assert.That(message.ContentType, Is.EqualTo("application/json"));
            Assert.That(message.UserProperties, Is.EquivalentTo(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["specversion"] = "1.0",
                ["id"] = "reading-42",
                ["source"] = "https://edge.example.test/east?bay=B%2f2;line=3",
                ["type"] = "test.example.Vibration.v3",
                ["describedby"] = "https://metadata.example.test/descriptors/bearing/versions/2",
                ["dataschema"] = "https://schemas.example.test/vibration/versions/3",
                ["opcuamessagetype"] = "ua-keyframe",
                ["opcuasequence"] = "4294967295",
                ["opcuastatus"] = "1073742851",
                ["subject"] = "bearing 2",
                ["time"] = "2030-02-03T04:05:06.12Z"
            }));
            AssertPayloadBytes(message, """{"Cycles":"9007199254740993","Armed":true,"Annotation":null}""");
            using var payload = JsonDocument.Parse(message.Payload);
            JsonElement root = payload.RootElement;
            AssertProperties(root, "Cycles", "Armed", "Annotation");
            JsonElement cycles = root.GetProperty("Cycles");
            Assert.That(cycles.ValueKind, Is.EqualTo(JsonValueKind.String));
            Assert.That(cycles.GetString(), Does.Match("^[0-9]+$"));
            Assert.That(root.GetProperty("Armed").ValueKind,
                Is.EqualTo(JsonValueKind.True).Or.EqualTo(JsonValueKind.False));
            Assert.That(root.GetProperty("Annotation").ValueKind,
                Is.EqualTo(JsonValueKind.String).Or.EqualTo(JsonValueKind.Null));
        }

        [Test]
        public async Task PreservesZeroSequenceAndAuthoredIdentityOnRetry()
        {
            MqttMessage first = await EncodeAsync(s_publication, s_frame).ConfigureAwait(false);
            MqttMessage retry = await EncodeAsync(s_publication, s_frame).ConfigureAwait(false);
            MqttMessage next = await EncodeAsync(
                s_publication, s_frame with { SequenceNumber = 1 }, "reading-43").ConfigureAwait(false);

            Dictionary<string, string> properties = ToProperties(first);
            Assert.That(properties["id"], Is.EqualTo("reading-42"));
            Assert.That(properties["opcuasequence"], Is.EqualTo("0"));
            Assert.That(retry.UserProperties, Is.EquivalentTo(properties));
            Assert.That(retry.Payload.ToArray(), Is.EqualTo(first.Payload.ToArray()));
            Assert.That(ToProperties(next)["id"], Is.EqualTo("reading-43"));
            Assert.That(ToProperties(next)["opcuasequence"], Is.EqualTo("1"));
            Assert.That(properties.Keys, Does.Not.Contain("sequence"));
            Assert.That(properties.Keys, Does.Not.Contain("opcuastatus"));
            Assert.That(properties.Keys, Does.Not.Contain("time"));
            Assert.That(properties.Keys, Does.Not.Contain("subject"));
        }

        [Test]
        public async Task EncodesAdmittedBadFieldAsVerboseStatusInsteadOfValue()
        {
            PubSubJsonDataSetMessage frame = s_frame with
            {
                Fields =
                [
                    s_frame.Fields[0] with { StatusCode = new StatusCode(0x803C0403, "BadOutOfRange") }
                ]
            };

            MqttMessage message = await EncodeAsync(s_publication, frame).ConfigureAwait(false);

            Assert.That(ToProperties(message).Keys, Does.Not.Contain("opcuastatus"));
            AssertPayloadBytes(message, """{"Cycles":{"Code":2151416835,"Symbol":"BadOutOfRange"}}""");
            using var payload = JsonDocument.Parse(message.Payload);
            JsonElement root = payload.RootElement;
            AssertProperties(root, "Cycles");
            JsonElement status = root.GetProperty("Cycles");
            AssertProperties(status, "Code", "Symbol");
            JsonElement code = status.GetProperty("Code");
            Assert.That(code.ValueKind, Is.EqualTo(JsonValueKind.Number));
            Assert.That(code.TryGetUInt32(out uint value), Is.True);
            Assert.That(value, Is.GreaterThanOrEqualTo(0x80000000U));
            Assert.That(status.GetProperty("Symbol").ValueKind, Is.EqualTo(JsonValueKind.String));
        }

        [Test]
        public async Task UsesAuthoredMessageQualityForUncertainRawField()
        {
            PubSubJsonDataSetMessage frame = s_frame with
            {
                Status = new StatusCode(0x40950001),
                Fields = [s_frame.Fields[1] with { StatusCode = new StatusCode(0x40000000) }]
            };

            MqttMessage message = await EncodeAsync(s_publication, frame).ConfigureAwait(false);

            Assert.That(ToProperties(message)["opcuastatus"], Is.EqualTo("1083506689"));
            AssertPayloadBytes(message, """{"Armed":true}""");
        }

        [TestCase(0x00000403U, "1027")]
        [TestCase(0x7FFFFFFFU, "2147483647")]
        public async Task PreservesRepresentableNonzeroMessageStatus(uint code, string expected)
        {
            MqttMessage message = await EncodeAsync(
                s_publication, s_frame with { Status = new StatusCode(code) }).ConfigureAwait(false);

            Assert.That(ToProperties(message)["opcuastatus"], Is.EqualTo(expected));
        }

        [TestCase(0x80000000U)]
        [TestCase(0xFFFFFFFFU)]
        public async Task RejectsUnrepresentableMessageStatusWithoutTruncating(uint code)
        {
            await Assert.ThatAsync(
                () => EncodeAsync(s_publication, s_frame with { Status = new StatusCode(code) }),
                Throws.TypeOf<InvalidOperationException>().With.Message.Contains("CloudEvents Integer"))
                .ConfigureAwait(false);
        }

        [Test]
        public async Task RejectsUncertainFieldWithoutUncertainMessageStatus()
        {
            PubSubJsonDataSetMessage frame = s_frame with
            {
                Fields = [s_frame.Fields[1] with { StatusCode = new StatusCode(0x40000000) }]
            };

            await Assert.ThatAsync(
                () => EncodeAsync(s_publication, frame),
                Throws.TypeOf<InvalidOperationException>().With.Message.Contains("Uncertain message status"))
                .ConfigureAwait(false);
        }

        [TestCase(PubSubDataSetMessageType.Event)]
        [TestCase(PubSubDataSetMessageType.DeltaFrame)]
        [TestCase(PubSubDataSetMessageType.KeepAlive)]
        public async Task RejectsOtherNativeFrameKinds(PubSubDataSetMessageType kind)
        {
            await Assert.ThatAsync(
                () => EncodeAsync(s_publication, s_frame with { MessageType = kind }),
                Throws.ArgumentException.With.Message.Contains("keyframe")).ConfigureAwait(false);
        }

        [TestCase("", PubSubFieldEncoding.RawData)]
        [TestCase("Armed", PubSubFieldEncoding.RawData)]
        [TestCase("Another", PubSubFieldEncoding.DataValue)]
        public async Task RejectsUnnamedDuplicateOrNonRawFields(string name, PubSubFieldEncoding encoding)
        {
            PubSubJsonDataSetMessage frame = s_frame with
            {
                Fields = [s_frame.Fields[1], s_frame.Fields[0] with { Name = name, Encoding = encoding }]
            };

            await Assert.ThatAsync(
                () => EncodeAsync(s_publication, frame),
                Throws.ArgumentException.With.Message.Contains("RawData fields")).ConfigureAwait(false);
        }

        [Test]
        public async Task RejectsDifferentWriterAndNumericallyEqualPublisherOfAnotherType()
        {
            await Assert.ThatAsync(
                () => EncodeAsync(s_publication, s_frame with { DataSetWriterId = 63 }),
                Throws.ArgumentException.With.Message.Contains("selected typed publisher and writer"))
                .ConfigureAwait(false);
            await Assert.ThatAsync(
                () => EncodeAsync(s_publication, s_frame with { PublisherId = PublisherId.FromUInt16(19) }),
                Throws.ArgumentException.With.Message.Contains("selected typed publisher and writer"))
                .ConfigureAwait(false);
        }

        [TestCase("plant/+")]
        [TestCase("plant/#")]
        public async Task RejectsNonConcreteMqttTopic(string topic)
        {
            await Assert.ThatAsync(
                () => EncodeAsync(s_publication with { Topic = topic }, s_frame),
                Throws.ArgumentException.With.Message.Contains("concrete MQTT topic")).ConfigureAwait(false);
        }

        [TestCase("ua-keyframe")]
        [TestCase("test.bearing.v01")]
        [TestCase("test..bearing.v3")]
        public async Task RejectsNonSemanticTypesWithoutInventingADefault(string type)
        {
            await Assert.ThatAsync(
                () => EncodeAsync(s_publication with { SemanticType = type }, s_frame),
                Throws.ArgumentException.With.Message.Contains("invalid CloudEvents context")).ConfigureAwait(false);
        }

        [Test]
        public async Task RejectsMissingDescriptorSchemaAndAuthoredIdentity()
        {
            await Assert.ThatAsync(
                () => EncodeAsync(s_publication with { DescriptorUrl = string.Empty }, s_frame),
                Throws.ArgumentException.With.Message.Contains("invalid CloudEvents context")).ConfigureAwait(false);
            await Assert.ThatAsync(
                () => EncodeAsync(s_publication with { MessageSchema = "schema" }, s_frame),
                Throws.ArgumentException.With.Message.Contains("invalid CloudEvents context")).ConfigureAwait(false);
            await Assert.ThatAsync(
                () => EncodeAsync(s_publication, s_frame, string.Empty),
                Throws.ArgumentException.With.Message.Contains("authored CloudEvents message ID"))
                .ConfigureAwait(false);
        }

        [Test]
        public async Task RejectsMqtt311RatherThanDroppingCloudEventsProperties()
        {
            await Assert.ThatAsync(
                () => EncodeAsync(s_publication, s_frame, version: MqttProtocolVersion.V311),
                Throws.TypeOf<NotSupportedException>().With.Message.Contains("require MQTT 5"))
                .ConfigureAwait(false);
        }

        private static Task<MqttMessage> EncodeAsync(
            OpenUsdMinimalDataSetPublication publication,
            PubSubJsonDataSetMessage frame,
            string messageId = "reading-42",
            MqttProtocolVersion version = MqttProtocolVersion.V500)
        {
            var context = new PubSubNetworkMessageContext(
                ServiceMessageContext.CreateEmpty(null!),
                new DataSetMetaDataRegistry(),
                new PubSubDiagnostics(PubSubDiagnosticsLevel.High),
                TimeProvider.System);
            return publication.EncodeAsync(version, messageId, frame, context).AsTask();
        }

        private static Dictionary<string, string> ToProperties(MqttMessage message)
        {
            return message.UserProperties!.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        }

        private static void AssertPayloadBytes(MqttMessage message, string expectedJson)
        {
            Assert.That(message.Payload.ToArray(), Is.EqualTo(Encoding.UTF8.GetBytes(expectedJson)));
        }

        private static void AssertProperties(JsonElement value, params string[] names)
        {
            Assert.That(value.ValueKind, Is.EqualTo(JsonValueKind.Object));
            Assert.That(value.EnumerateObject().Select(property => property.Name), Is.EqualTo(names));
        }

        private static readonly OpenUsdMinimalDataSetPublication s_publication = new(
            Topic: "plant/east/vibration",
            Qos: MqttQualityOfService.ExactlyOnce,
            Source: "https://edge.example.test/east?bay=B%2f2;line=3",
            SemanticType: "test.example.Vibration.v3",
            DescriptorUrl: "https://metadata.example.test/descriptors/bearing/versions/2",
            MessageSchema: "https://schemas.example.test/vibration/versions/3",
            PublisherId: PublisherId.FromUInt32(19),
            DataSetWriterId: 62);

        private static readonly PubSubJsonDataSetMessage s_frame = new()
        {
            PublisherId = PublisherId.FromUInt32(19),
            DataSetWriterId = 62,
            MessageType = PubSubDataSetMessageType.KeyFrame,
            FieldContentMask = DataSetFieldContentMask.RawData,
            Fields =
            [
                new DataSetField
                {
                    Name = "Cycles",
                    Encoding = PubSubFieldEncoding.RawData,
                    Value = new Variant(9007199254740993UL)
                },
                new DataSetField { Name = "Armed", Encoding = PubSubFieldEncoding.RawData, Value = new Variant(true) },
                new DataSetField { Name = "Annotation", Encoding = PubSubFieldEncoding.RawData, Value = Variant.Null }
            ]
        };
    }
}
