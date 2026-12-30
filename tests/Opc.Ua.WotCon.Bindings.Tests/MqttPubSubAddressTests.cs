// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Text;
using NUnit.Framework;
using Opc.Ua.WotCon.Bindings.Mqtt;
using Opc.Ua.WotCon.Bindings.Planners;

namespace Opc.Ua.WotCon.Bindings.Tests
{
    /// <summary>
    /// Consumer-side OPC 10101-4 destinations, independent of W3C raw MQTT payloads.
    /// </summary>
    [TestFixture]
    [Category("CTT-WOTB-MQTT-001")]
    public sealed class MqttPubSubAddressTests
    {
        [Test]
        public void ClassifiedAndHrefFormsResolveTheSameBrokerWithoutChangingTheTopic()
        {
            WotCompiledForm classified = Prepare("""
                "@type":"uav:MqttForm","href":"https://example.org/descriptive",
                "wot:brokerUrl":"MqTtS://BROKER.example:8883/",
                "mqv:hasTopicFilters":"/a//b%23","mqv:hasQoSFlag":"1"
                """).CompiledForms[0];
            WotCompiledForm direct = Prepare("""
                "href":"mqtts://broker.example","mqv:hasTopicFilters":"/a//b%23","mqv:hasQoSFlag":"1"
                """).CompiledForms[0];
            WotCompiledForm inherited = Prepare("""
                "@type":["http://opcfoundation.org/UA/WoT-Binding/MqttForm"],
                "mqv:hasTopicFilters":"/a//b%23","mqv:hasQoSFlag":"1"
                """).CompiledForms[0];
            Assert.That(classified.Endpoint.Host, Is.EqualTo("broker.example"));
            Assert.That(classified.Endpoint.Port, Is.EqualTo(8883));
            Assert.That(direct.Endpoint.BaseUri, Is.EqualTo(classified.Endpoint.BaseUri));
            Assert.That(inherited.Endpoint.BaseUri, Is.EqualTo(classified.Endpoint.BaseUri));
            Assert.That(classified.Addressing.Target, Is.EqualTo("/a//b%23"));
            Assert.That(inherited.Addressing.Target, Is.EqualTo(classified.Addressing.Target));
            Assert.That(direct.OperationInfo.Method, Is.EqualTo("subscribe"));
            Assert.That(classified.IsExecutable, Is.False);
            Assert.That(new MqttWotBindingExecutor().CanExecute(classified), Is.False);
        }

        [Test]
        public void SubscriptionAndActionPublishToExactNames()
        {
            WotCompiledForm write = Prepare("""
                "href":"mqtt://broker.example","mqv:hasTopicName":"in/Set","mqv:hasQoSFlag":"0"
                """, "writeproperty").CompiledForms[0];
            WotCompiledForm action = Prepare("""
                "href":"mqtt://broker.example:2883","mqv:hasTopicName":"in/set","mqv:hasQoSFlag":"2"
                """, "invokeaction").CompiledForms[0];
            Assert.That(write.Endpoint.Port, Is.EqualTo(1883));
            Assert.That(action.Endpoint.Port, Is.EqualTo(2883));
            Assert.That(action.Endpoint.BaseUri, Is.Not.EqualTo(write.Endpoint.BaseUri));
            Assert.That(write.Addressing.Target, Is.EqualTo("in/Set"));
            Assert.That(action.Addressing.Target, Is.EqualTo("in/set"));
            Assert.That(write.OperationInfo.Method, Is.EqualTo("publish"));
            Assert.That(action.OperationInfo.Method, Is.EqualTo("publish"));
            Assert.That(write.Addressing.Metadata["qos"], Is.EqualTo("0"));
            Assert.That(action.Addressing.Metadata["qos"], Is.EqualTo("2"));
        }

        [Test]
        public void NoClassifiedInteractionFallsBackToHttpOrBase()
        {
            foreach (string broker in new[]
            {
                "http://broker.example", "mqtt://broker.example/topic", "mqtt://broker.example/../",
                "mqtt://user@broker.example", "mqtt://broker.example?query", "mqtt://broker.example#fragment",
                "mqtt://broker.example:0", "mqtt://", string.Empty
            })
            {
                WotBindingPlan plan = Prepare($$"""
                    "@type":"uav:MqttForm","href":"https://example.org/http","wot:brokerUrl":"{{broker}}",
                    "mqv:hasTopicFilters":"data","mqv:hasQoSFlag":"1"
                    """);
                Assert.That(plan.CompiledForms, Is.Empty, broker);
                Assert.That(plan.UnsupportedForms, Has.Length.EqualTo(1), broker);
            }
            WotBindingPlan noPlanner = Prepare("""
                "@type":"uav:MqttForm","href":"https://example.org/http","wot:brokerUrl":"mqtt://broker.example",
                "mqv:hasTopicFilters":"data","mqv:hasQoSFlag":"1"
                """, httpOnly: true);
            Assert.That(noPlanner.CompiledForms, Is.Empty);
            Assert.That(noPlanner.UnsupportedForms, Has.Length.EqualTo(1));
            WotBindingPlan unsupported = Prepare("""
                "@type":"uav:KafkaForm","href":"https://example.org/http","wot:kafkaTopic":"data"
                """);
            Assert.That(unsupported.CompiledForms, Is.Empty);
            Assert.That(unsupported.UnsupportedForms, Has.Length.EqualTo(1));
        }

        [Test]
        public void RejectsMissingAmbiguousAndNonConcreteTopicsForEachDirection()
        {
            foreach (string op in new[] { "observeproperty", "writeproperty", "invokeaction" })
            {
                string member = op == "observeproperty" ? "mqv:hasTopicFilters" : "mqv:hasTopicName";
                string wrong = op == "observeproperty" ? "mqv:hasTopicName" : "mqv:hasTopicFilters";
                foreach (string fields in new[]
                {
                    $"\"{wrong}\":\"data\"", $"\"{member}\":\"data\",\"{wrong}\":\"data\"",
                    $"\"{member}\":[\"data\"]", $"\"{member}\":\"a/+\"", $"\"{member}\":\"a/#\"",
                    $"\"{member}\":\"\"", "\"mqv:topic\":\"data\"", "\"mqv:filter\":\"data\"",
                    $"\"{member}\":\"data\",\"wot:kafkaTopic\":\"data\""
                })
                {
                    WotBindingPlan invalid = Prepare($$"""
                        "href":"mqtt://broker.example","mqv:hasQoSFlag":"1",{{fields}}
                        """, op);
                    Assert.That(invalid.CompiledForms, Is.Empty, op + ": " + fields);
                    Assert.That(invalid.UnsupportedForms, Has.Length.EqualTo(1));
                }
                if (op != "invokeaction")
                {
                    WotBindingPlan shared = Prepare($$"""
                        "href":"mqtt://broker.example","mqv:hasQoSFlag":"0","{{member}}":"$share/g/data"
                        """, op);
                    Assert.That(shared.CompiledForms, Is.Empty, op);
                }
            }
        }

        [Test]
        public void ActionsRequireAcknowledgedStringQos()
        {
            foreach (string qos in new[] { "\"mqv:hasQoSFlag\":\"0\"", "\"mqv:hasQoSFlag\":1", "\"mqv:qos\":1" })
            {
                WotBindingPlan plan = Prepare($$"""
                    "href":"mqtts://broker.example","mqv:hasTopicName":"request",{{qos}}
                    """, "invokeaction");
                Assert.That(plan.CompiledForms, Is.Empty, qos);
                Assert.That(plan.UnsupportedForms, Has.Length.EqualTo(1));
            }
        }

        private static WotBindingPlan Prepare(string address, string op = "observeproperty", bool httpOnly = false)
        {
            string group = op == "invokeaction" ? "actions" : "properties";
            string document = $$$"""
                {
                  "base":"mqtts://broker.example",
                  "{{{group}}}":{
                    "point":{
                      "forms":[{
                        "op":"{{{op}}}","contentType":"application/json","uav:dataSetWriterId":7,{{{address}}}
                      }]
                    }
                  }
                }
                """;
            var registry = new WotProtocolBinderRegistry(httpOnly
                ? [new HttpBindingPlanner()]
                : [new HttpBindingPlanner(), new OpcUaBindingPlanner(), new MqttBindingPlanner()]);
            return registry.Prepare(WotBindingPlanRequest.FromDocument(
                "plant", WoTDocumentKindEnum.ThingDescription, Encoding.UTF8.GetBytes(document)));
        }
    }
}
