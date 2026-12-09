// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using NUnit.Framework;

namespace Opc.Ua.MigrationAnalyzer.Core.Tests
{
    [TestFixture]
    [Category("MigrationShim")]
    [Parallelizable]
    public class BuiltInTypeShimTests
    {
        [Test]
        public void NodeIdIdentifierReturnsBoxedIdentifier()
        {
            Assert.That(new NodeId(42u, 2).Identifier, Is.EqualTo(42u));
            Assert.That(new NodeId("abc", 2).Identifier, Is.EqualTo("abc"));
            var guid = Guid.NewGuid();
            Assert.That(new NodeId(guid, 2).Identifier, Is.EqualTo(guid));
        }

        [Test]
        public void NodeIdSetNamespaceIndexReturnsCopy()
        {
            var nodeId = new NodeId(42u, 1);
            NodeId moved = nodeId.SetNamespaceIndex(3);

            Assert.That(moved.NamespaceIndex, Is.EqualTo(3));
            Assert.That(nodeId.NamespaceIndex, Is.EqualTo(1));
        }

        [Test]
        public void NodeIdCreateFromObjectResolvesNamespace()
        {
            var table = new NamespaceTable();
            table.Append("urn:test");

            NodeId nodeId = NodeId.Create((object)7u, "urn:test", table);

            Assert.That(nodeId, Is.EqualTo(new NodeId(7u, 1)));
            Assert.Throws<ServiceResultException>(
                () => NodeId.Create((object)1.5, "urn:test", table));
        }

        [Test]
        public void ExpandedNodeIdIdentifierReturnsInnerIdentifier()
        {
            var nodeId = new ExpandedNodeId(new NodeId("abc", 2));

            Assert.That(nodeId.Identifier, Is.EqualTo("abc"));
        }

        [Test]
        public void VariantValueReturnsBoxedValue()
        {
            Variant variant = 5;

            Assert.That(variant.Value, Is.EqualTo(5));
            Assert.That(Variant.Null.Value, Is.Null);
        }

        [Test]
        public void DataValueValueReturnsBoxedValue()
        {
            var dataValue = new DataValue(new Variant("text"));

            Assert.That(dataValue.Value, Is.EqualTo("text"));
        }

        [Test]
        public void DataValueGetValueOrDefaultReturnsTypedValue()
        {
            var dataValue = new DataValue(new Variant(12));

            Assert.That(dataValue.GetValueOrDefault<int>(), Is.EqualTo(12));
        }

        [Test]
        public void DataValueGetValueOrDefaultReturnsDefaultForBadStatus()
        {
            var dataValue = new DataValue(new Variant(12), StatusCodes.BadNodeIdUnknown);

            Assert.That(dataValue.GetValueOrDefault<int>(), Is.Zero);
        }

        [Test]
        public void DataValueGetValueOrDefaultThrowsForWrongType()
        {
            var dataValue = new DataValue(new Variant("text"));

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => dataValue.GetValueOrDefault<NodeId>());
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadTypeMismatch));
        }

        [Test]
        public void ExtensionObjectBodyReturnsEncodeable()
        {
            var argument = new Argument { Name = "x" };
            var extensionObject = new ExtensionObject(argument);

            Assert.That(extensionObject.Body, Is.SameAs(argument));
        }

        [Test]
        public void LookupSymbolicIdReturnsName()
        {
            Assert.That(
                StatusCode.LookupSymbolicId(StatusCodes.BadNodeIdUnknown.Code),
                Is.EqualTo("BadNodeIdUnknown"));
            Assert.That(
                ServiceResult.LookupSymbolicId(StatusCodes.BadTimeout.Code),
                Is.EqualTo("BadTimeout"));
        }

        [Test]
        public void GetBrowseNamesListsWellKnownNames()
        {
            Assert.That(Attributes.GetBrowseNames(), Does.Contain("Value"));
            Assert.That(Attributes.GetIdentifiers(), Does.Contain(Attributes.Value));
            Assert.That(DataTypes.GetBrowseNames(), Does.Contain("Int32"));
            Assert.That(ReferenceTypes.GetBrowseNames(), Does.Contain("HasComponent"));
        }

        [Test]
        public void ServiceMessageContextGlobalContextIsShared()
        {
            Assert.That(ServiceMessageContext.GlobalContext, Is.Not.Null);
            Assert.That(
                ServiceMessageContext.GlobalContext,
                Is.SameAs(ServiceMessageContext.GlobalContext));
            Assert.That(
                ServiceMessageContext.ThreadContext,
                Is.SameAs(ServiceMessageContext.GlobalContext));
        }
    }
}
