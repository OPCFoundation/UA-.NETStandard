// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Xml.Linq;
using NUnit.Framework;

#pragma warning disable CA1508 // Avoid dead conditional code

namespace Opc.Ua.Types.Tests.BuiltIn
{
    /// <summary>
    /// Tests for the BuiltIn Types.
    /// </summary>
    [TestFixture]
    [Category("BuiltInType")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public class XmlElementTests
    {
        [Test]
        public void XmlElementOuterXmlShouldReturnCorrectValue()
        {
            const string xmlString = "<root></root>";
            var xmlElement = new XmlElement(xmlString);

            Assert.That(xmlElement.OuterXml, Is.EqualTo(xmlString));
        }

        [Test]
        public void XmlElementIsEmptyShouldReturnTrueForEmptyElement()
        {
            XmlElement xmlElement = XmlElement.Empty;
            Assert.That(xmlElement.IsEmpty, Is.True);
        }

        [Test]
        public void XmlElementFromNullXmlElementShouldBeEmpty()
        {
            var xmlElement = new XmlElement((System.Xml.XmlElement?)null);
            Assert.That(xmlElement.IsEmpty, Is.True);
        }

        [Test]
        public void XmlElementFromNullXElementShouldBeEmpty()
        {
            var xmlElement = new XmlElement((XElement?)null);
            Assert.That(xmlElement.IsEmpty, Is.True);
        }

        [Test]
        public void XmlElementIsEmptyShouldReturnFalseForNonEmptyElement()
        {
            const string xmlString = "<root></root>";
            var xmlElement = new XmlElement(xmlString);

            Assert.That(xmlElement.IsEmpty, Is.False);
        }

        [Test]
        public void XmlElementEqualsBadTypeShouldBeFalse()
        {
            const string xmlString = "<root></root>";
            var xmlElement = new XmlElement(xmlString);

#pragma warning disable NUnit2010 // Use EqualConstraint for better assertion messages in case of failure
            Assert.That(xmlElement.Equals(0), Is.False);
#pragma warning restore NUnit2010 // Use EqualConstraint for better assertion messages in case of failure
        }

        [Test]
        public void XmlElementEqualsUtf8StringShouldReturnTrueForEqualStrings()
        {
            const string xmlString = "<root></root>";
            var xmlElement = new XmlElement(xmlString);

            Assert.That(xmlElement, Is.EqualTo(xmlString));
            Assert.That(xmlElement, Is.EqualTo((object)xmlString));
            Assert.That(xmlElement, Is.EqualTo(xmlString));
            Assert.That(xmlElement, Is.EqualTo(xmlString));
        }

        [Test]
        public void XmlElementEqualsUtf8StringShouldReturnFalseForDifferentStrings()
        {
            const string xmlString1 = "<root></root>";
            const string xmlString2 = "<root><child/></root>";
            var xmlElement = new XmlElement(xmlString1);

            Assert.That(xmlElement, Is.Not.EqualTo(xmlString2));
            Assert.That(xmlElement, Is.Not.EqualTo((object)xmlString2));
            Assert.That(xmlElement, Is.Not.EqualTo(xmlString2));
            Assert.That(xmlElement, Is.Not.EqualTo(xmlString2));
        }

        [Test]
        public void XmlElementEqualsStringShouldReturnTrueForEqualStrings()
        {
            const string xmlString = "<root></root>";
            var xmlElement = new XmlElement(xmlString);

            Assert.That(xmlElement, Is.EqualTo(xmlString));
            Assert.That(xmlElement, Is.EqualTo((object)xmlString));
            Assert.That(xmlElement, Is.EqualTo(xmlString));
            Assert.That(xmlElement, Is.EqualTo(xmlString));
        }

        [Test]
        public void XmlElementEqualsStringShouldReturnFalseForDifferentStrings()
        {
            const string xmlString1 = "<root></root>";
            const string xmlString2 = "<root><child/></root>";
            var xmlElement = new XmlElement(xmlString1);

            Assert.That(xmlElement, Is.Not.EqualTo(xmlString2));
            Assert.That(xmlElement, Is.Not.EqualTo((object)xmlString2));
            Assert.That(xmlElement, Is.Not.EqualTo(xmlString2));
            Assert.That(xmlElement, Is.Not.EqualTo(xmlString2));
        }

        [Test]
        public void XmlElementEqualsXmlElementNodeShouldReturnTrueForEqualNodes()
        {
            const string xmlString = "<root></root>";
            var xmlDocument = new System.Xml.XmlDocument();
#pragma warning disable CA3075 // Insecure DTD processing in XML
            xmlDocument.LoadXml(xmlString);
#pragma warning restore CA3075 // Insecure DTD processing in XML
            System.Xml.XmlElement? xmlElementNode = xmlDocument.DocumentElement;
            var xmlElement = new XmlElement(xmlElementNode);

            Assert.That(xmlElement, Is.EqualTo(xmlElementNode));
            Assert.That(xmlElement, Is.EqualTo((object?)xmlElementNode));
            Assert.That(xmlElement, Is.EqualTo(xmlElementNode));
            Assert.That(xmlElement, Is.EqualTo(xmlElementNode));
        }

        [Test]
        public void XmlElementEqualsNullXmlElementNodeShouldReturnFalse()
        {
            System.Xml.XmlElement? xmlElementNode = null;
            var xmlElement = new XmlElement("<root></root>");

            Assert.That(xmlElement, Is.Not.EqualTo(xmlElementNode));
            Assert.That(xmlElement, Is.Not.EqualTo((object?)xmlElementNode));
            Assert.That(xmlElement, Is.Not.EqualTo(xmlElementNode));
            Assert.That(xmlElement, Is.Not.EqualTo(xmlElementNode));
        }

        [Test]
        public void XmlElementEqualsXmlElementNodeShouldReturnFalseForDifferentNodes()
        {
            const string xmlString1 = "<root></root>";
            const string xmlString2 = "<root><child/></root>";
            var xmlDocument1 = new System.Xml.XmlDocument();
            var xmlDocument2 = new System.Xml.XmlDocument();
#pragma warning disable CA3075 // Insecure DTD processing in XML
            xmlDocument1.LoadXml(xmlString1);
            xmlDocument2.LoadXml(xmlString2);
#pragma warning restore CA3075 // Insecure DTD processing in XML
            System.Xml.XmlElement? xmlElementNode1 = xmlDocument1.DocumentElement;
            System.Xml.XmlElement? xmlElementNode2 = xmlDocument2.DocumentElement;
            var xmlElement = new XmlElement(xmlElementNode1);

            Assert.That(xmlElement, Is.Not.EqualTo(xmlElementNode2));
            Assert.That(xmlElement, Is.Not.EqualTo((object?)xmlElementNode2));
            Assert.That(xmlElement, Is.Not.EqualTo(xmlElementNode2));
            Assert.That(xmlElement, Is.Not.EqualTo(xmlElementNode2));
        }

        [Test]
        public void XmlElementEqualsXElementShouldReturnTrueForEqualElements()
        {
            const string xmlString = "<root></root>";
            var xElement = XElement.Parse(xmlString);
            var xmlElement = new XmlElement(xElement);

            Assert.That(xmlElement, Is.EqualTo(xElement));
            Assert.That(xmlElement, Is.EqualTo((object)xElement));
            Assert.That(xmlElement, Is.EqualTo(xElement));
            Assert.That(xmlElement, Is.EqualTo(xElement));
        }

        [Test]
        public void XmlElementEqualsXElementShouldReturnFalseForDifferentElements()
        {
            const string xmlString1 = "<root></root>";
            const string xmlString2 = "<root><child/></root>";
            var xElement1 = XElement.Parse(xmlString1);
            var xElement2 = XElement.Parse(xmlString2);
            var xmlElement = new XmlElement(xElement1);

            Assert.That(xmlElement, Is.Not.EqualTo(xElement2));
            Assert.That(xmlElement, Is.Not.EqualTo((object?)xElement2));
            Assert.That(xmlElement, Is.Not.EqualTo(xElement2));
            Assert.That(xmlElement, Is.Not.EqualTo(xElement2));
        }

        [Test]
        public void XmlElementEqualsXElementShouldReturnFalseForNull()
        {
            XElement? nullElement = null;
            var xmlElement = (XmlElement)"<root></root>";

            Assert.That(xmlElement, Is.Not.EqualTo(nullElement));
            Assert.That(xmlElement, Is.Not.EqualTo((object?)nullElement));
            Assert.That(xmlElement, Is.Not.EqualTo(nullElement));
            Assert.That(xmlElement, Is.Not.EqualTo(nullElement));
        }

        [Test]
        public void XmlElementEqualsXmlElementShouldReturnTrueForEqualElements()
        {
            const string xmlString = "<root></root>";
            var xmlElement1 = new XmlElement(xmlString);
            var xmlElement2 = new XmlElement(xmlString);

            Assert.That(xmlElement1, Is.EqualTo(xmlElement2));
            Assert.That(xmlElement1, Is.EqualTo((object)xmlElement2));
            Assert.That(xmlElement1, Is.EqualTo(xmlElement2));
            Assert.That(xmlElement1, Is.EqualTo(xmlElement2));
        }

        [Test]
        public void XmlElementEqualsXmlElementShouldReturnFalseForDifferentElements()
        {
            const string xmlString1 = "<root></root>";
            const string xmlString2 = "<root><child/></root>";
            var xmlElement1 = new XmlElement(xmlString1);
            var xmlElement2 = new XmlElement(xmlString2);

            Assert.That(xmlElement1, Is.Not.EqualTo(xmlElement2));
            Assert.That(xmlElement1, Is.Not.EqualTo((object?)xmlElement2));
            Assert.That(xmlElement1, Is.Not.EqualTo(xmlElement2));
            Assert.That(xmlElement1, Is.Not.EqualTo(xmlElement2));
        }

        [Test]
        public void XmlElementToStringShouldReturnCorrectString()
        {
            const string xmlString = "<root></root>";
            var xmlElement = new XmlElement(xmlString);

            Assert.That(xmlElement.ToString(), Is.EqualTo(xmlString));
        }

        [Test]
        public void XmlElementGetHashCodeShouldAgreeWithEquals()
        {
            // The hash used to be the hash of the raw text, which broke the
            // Equals/GetHashCode contract: Equals compares structurally, so two
            // elements that differ only in quote character or an entity are
            // equal and must hash the same.
            const string xmlString = "<root></root>";
            var xmlElement = new XmlElement(xmlString);

            Assert.Multiple(() =>
            {
                Assert.That(
                    xmlElement.GetHashCode(),
                    Is.EqualTo(new XmlElement(xmlString).GetHashCode()));
                Assert.That(
                    XmlElement.From("<a x='1'/>").GetHashCode(),
                    Is.EqualTo(XmlElement.From("<a x=\"1\"/>").GetHashCode()));
                Assert.That(
                    XmlElement.From("<root></root>").GetHashCode(),
                    Is.Not.EqualTo(XmlElement.From("<other></other>").GetHashCode()));
            });
        }

        [Test]
        public void XmlElementEqualsObjectShouldReturnTrueForEqualObjects()
        {
            const string xmlString = "<root></root>";
            var xmlElement = new XmlElement(xmlString);

            Assert.That(xmlElement, Is.EqualTo(xmlString));
            Assert.That(xmlElement, Is.EqualTo((object)xmlString));
        }

        [Test]
        public void XmlElementEqualsObjectShouldReturnFalseForDifferentObjects()
        {
            const string xmlString1 = "<root></root>";
            const string xmlString2 = "<root><child/></root>";
            var xmlElement = new XmlElement(xmlString1);

            Assert.That(xmlElement, Is.Not.EqualTo(xmlString2));
            Assert.That(xmlElement, Is.Not.EqualTo((object)xmlString2));
        }

        [Test]
        public void AsXmlElementShouldReturnXmlElementNode()
        {
            const string xmlString = "<root></root>";
            var xmlElement = new XmlElement(xmlString);

            System.Xml.XmlElement? result = xmlElement.AsXmlElement();

            Assert.That(result, Is.Not.Null);
            Assert.That(result!.OuterXml, Is.EqualTo(xmlString));
        }

        [Test]
        public void AsXmlElementShouldReturnNullForInvalidXml()
        {
            const string xmlString = "<root>";
            var xmlElement = new XmlElement(xmlString);

            System.Xml.XmlElement? result = xmlElement.AsXmlElement();

            Assert.That(result, Is.Null);
        }

        [Test]
        public void ToXmlElementShouldReturnXmlElementNode()
        {
            const string xmlString = "<root></root>";
            var xmlElement = new XmlElement(xmlString);

            var result = xmlElement.ToXmlElement();

            Assert.That(result, Is.Not.Null);
            Assert.That(result.OuterXml, Is.EqualTo(xmlString));
        }

        [Test]
        public void ToXmlElementShouldThrowXmlExceptionForInvalidXml()
        {
            const string xmlString = "<root>";
            var xmlElement = new XmlElement(xmlString);

            Assert.That(() => xmlElement.ToXmlElement(),
                Throws.TypeOf<System.Xml.XmlException>());
        }

        [Test]
        public void ToXmlElementShouldThrowXmlExceptionForWhitespace()
        {
            const string xmlString = "    ";
            var xmlElement = new XmlElement(xmlString);

            Assert.That(() => xmlElement.ToXmlElement(),
                Throws.TypeOf<System.Xml.XmlException>());
        }

        [Test]
        public void AsXElementShouldReturnXElement()
        {
            const string xmlString = "<root></root>";
            var xmlElement = new XmlElement(xmlString);

            XElement? result = xmlElement.AsXElement();

            Assert.That(result, Is.Not.Null);
            Assert.That(result!.ToString(), Is.EqualTo(xmlString));
        }

        [Test]
        public void AsXElementShouldReturnNullForInvalidXml()
        {
            const string xmlString = "<root>";
            var xmlElement = new XmlElement(xmlString);

            XElement? result = xmlElement.AsXElement();

            Assert.That(result, Is.Null);
        }

        [Test]
        public void ToXElementShouldReturnXElement()
        {
            const string xmlString = "<root></root>";
            var xmlElement = new XmlElement(xmlString);

            var result = xmlElement.ToXElement();

            Assert.That(result, Is.Not.Null);
            Assert.That(result.ToString(), Is.EqualTo(xmlString));
        }

        [Test]
        public void ToXElementShouldThrowXmlExceptionForInvalidXml()
        {
            const string xmlString = "<root>";
            var xmlElement = new XmlElement(xmlString);

            Assert.That(() => xmlElement.ToXmlElement(),
                Throws.TypeOf<System.Xml.XmlException>());
        }

        [Test]
        public void IsValidShouldReturnTrueForValidXml()
        {
            const string xmlString = "<root></root>";
            var xmlElement = new XmlElement(xmlString);

            bool result = xmlElement.IsValid;

            Assert.That(result, Is.True);
        }

        [Test]
        public void IsValidShouldReturnFalseForInvalidXml()
        {
            const string xmlString = "<root>";
            var xmlElement = new XmlElement(xmlString);

            bool result = xmlElement.IsValid;

            Assert.That(result, Is.False);
        }

        [Test]
        public void IsValidShouldReturnFalseForEmptyXml()
        {
            bool result = XmlElement.Empty.IsValid;
            Assert.That(result, Is.False);
        }

        [Test]
        public void ExplicitConversionFromUtf8StringTest()
        {
            const string str = "<root><child>value</child></root>";
            var xmlElement = (XmlElement)str;

            Assert.That(xmlElement.OuterXml,
                Is.EqualTo("<root><child>value</child></root>"));
        }

        [Test]
        public void ExplicitConversionToStringTest()
        {
            var xmlElement = new XmlElement("<root><child>value</child></root>");
            string? str = (string?)xmlElement;
            Assert.That(str, Is.EqualTo("<root><child>value</child></root>"));
        }

        [Test]
        public void ExplicitConversionFromStringTest()
        {
            const string str = "<root><child>value</child></root>";
            var xmlElement = (XmlElement)str;
            Assert.That(xmlElement.OuterXml,
                Is.EqualTo("<root><child>value</child></root>"));
        }

        [Test]
        public void ExplicitConversionToXmlElementNodeTest()
        {
            var xmlElement = new XmlElement("<root><child>value</child></root>");
            var xmlElementNode = (System.Xml.XmlElement?)xmlElement;
            Assert.That(xmlElementNode, Is.Not.Null);
            Assert.That(xmlElementNode!.OuterXml,
                Is.EqualTo("<root><child>value</child></root>"));
        }

        [Test]
        public void ExplicitConversionFromXmlElementNodeTest()
        {
            var xmlDocument = new System.Xml.XmlDocument();
#pragma warning disable CA3075 // Insecure DTD processing in XML
            xmlDocument.LoadXml("<root><child>value</child></root>");
#pragma warning restore CA3075 // Insecure DTD processing in XML
            System.Xml.XmlElement? xmlElementNode = xmlDocument.DocumentElement;
            var xmlElement = (XmlElement)xmlElementNode;
            Assert.That(xmlElement.OuterXml,
                Is.EqualTo("<root><child>value</child></root>"));
        }

        [Test]
        public void ExplicitConversionToXElementTest()
        {
            var xmlElement = new XmlElement("<root><child>value</child></root>");
            var xElement = (XElement?)xmlElement;
            Assert.That(xElement, Is.Not.Null);
            Assert.That(xmlElement, Is.EqualTo(xElement));
        }

        [Test]
        public void ExplicitConversionFromXElementTest()
        {
            var xElement = XElement.Parse(
                "<root><child>value</child></root>");
            var xmlElement = (XmlElement)xElement;
            Assert.That(xmlElement, Is.EqualTo(xElement));
        }

        [Test]
        public void EqualsAndGetHashCodeDoNotRecurseIntoDeeplyNestedElements()
        {
            // XNode.DeepEquals and XElement.Value recurse once per level; a
            // value this deep exhausted the stack and killed the process.
            string xml = CreateNestedXml(100_000);
            var first = new XmlElement(xml);
            var second = new XmlElement(new string(xml.ToCharArray()));
            var other = new XmlElement("<b>" + CreateNestedXml(99_999) + "</b>");

            bool equal = first.Equals(second);
            bool equalToOther = first.Equals(other);
            bool equalToXElement = first.Equals(new XElement("a"));

            Assert.That(equal, Is.True);
            Assert.That(first.GetHashCode(), Is.EqualTo(second.GetHashCode()));
            Assert.That(equalToOther, Is.False);
            Assert.That(equalToXElement, Is.False);
        }

        [Test]
        public void EqualsComparesShallowElementsStructurally()
        {
            var first = new XmlElement("<a><b x=\"1\"/></a>");
            var second = new XmlElement("<a>\n  <b x=\"1\" />\n</a>");

            bool equal = first.Equals(second);

            Assert.That(equal, Is.True);
            Assert.That(first.GetHashCode(), Is.EqualTo(second.GetHashCode()));
        }

        [Test]
        public void EqualsComparesStructurallyUpToTheDepthLimit()
        {
            // 257 nested elements reach depth 256, the deepest compared
            // structurally; one more level falls back to the raw text.
            string atLimit = CreateNestedXml(257);
            string overLimit = CreateNestedXml(258);

            bool equalAtLimit = new XmlElement(atLimit).Equals(
                new XmlElement(atLimit.Replace("<a><a>", "<a>\n  <a>", StringComparison.Ordinal)));
            bool equalOverLimit = new XmlElement(overLimit).Equals(
                new XmlElement(overLimit.Replace("<a><a>", "<a>\n  <a>", StringComparison.Ordinal)));

            Assert.That(equalAtLimit, Is.True);
            Assert.That(equalOverLimit, Is.False);
        }

        [Test]
        public void EqualsChecksTheDepthOfTextWithAnXmlDeclaration()
        {
            // UTF-7 (still decoded on .NET Framework) writes '<' as "+ADw-", so
            // the depth cannot be read from the '<' characters of the text.
            var builder = new System.Text.StringBuilder("<?xml version=\"1.0\" encoding=\"utf-7\"?><a>");
            for (int ii = 0; ii < 300; ii++)
            {
                builder.Append("+ADw-a+AD4-");
            }
            for (int ii = 0; ii < 300; ii++)
            {
                builder.Append("+ADw-/a+AD4-");
            }
            builder.Append("</a>");
            string xml = builder.ToString();
            var first = new XmlElement(xml);
            var second = new XmlElement(xml + " ");

            bool equal = first.Equals(second);
            int hash = first.GetHashCode();

            // never compared structurally (too deep, or no UTF-7 decoder)
            Assert.That(equal, Is.False);
            Assert.That(hash, Is.EqualTo(xml.GetHashCode(StringComparison.Ordinal)));
        }

        [Test]
        public void EqualsComparesWideShallowElementsStructurally()
        {
            // more '<' characters than the depth limit, but only two levels
            var builder = new System.Text.StringBuilder("<a>");
            for (int ii = 0; ii < 1000; ii++)
            {
                builder.Append("<b x=\"1\"/>");
            }
            builder.Append("</a>");
            string xml = builder.ToString();
            var first = new XmlElement(xml);
            var second = new XmlElement(xml.Replace("/><b", "/>\n  <b", StringComparison.Ordinal));

            bool equal = first.Equals(second);

            Assert.That(equal, Is.True);
            Assert.That(first.GetHashCode(), Is.EqualTo(second.GetHashCode()));
        }

        [TestCase("<b/>")]
        [TestCase("text")]
        [TestCase("<b>")]
        public void EqualsComparesTextWhenContentFollowsTheRootElement(string trailing)
        {
            // malformed behind more comments than the depth limit, so that the
            // depth is measured before the element is loaded.
            string comments = string.Concat(System.Linq.Enumerable.Repeat("<!---->", 300));
            var first = new XmlElement("<a/>");
            var second = new XmlElement("<a/>" + comments + trailing);

            bool equal = first.Equals(second);
            bool equalReversed = second.Equals(first);

            Assert.That(equal, Is.False);
            Assert.That(equalReversed, Is.False);
            Assert.That(
                second.GetHashCode(),
                Is.EqualTo(second.OuterXml!.GetHashCode(StringComparison.Ordinal)));
        }

        [Test]
        public void EqualsReturnsTrueForTheSameMalformedText()
        {
            var first = new XmlElement("<a><b></a>");
            var second = new XmlElement(new string("<a><b></a>".ToCharArray()));
            var other = new XmlElement("<a><c></a>");

            bool equal = first.Equals(second);
            bool equalToOther = first.Equals(other);

            Assert.That(equal, Is.True);
            Assert.That(first.GetHashCode(), Is.EqualTo(second.GetHashCode()));
            Assert.That(equalToOther, Is.False);
        }

        private static string CreateNestedXml(int depth)
        {
            var builder = new System.Text.StringBuilder(depth * 7);
            for (int ii = 0; ii < depth; ii++)
            {
                builder.Append("<a>");
            }
            for (int ii = 0; ii < depth; ii++)
            {
                builder.Append("</a>");
            }
            return builder.ToString();
        }
    }
}
