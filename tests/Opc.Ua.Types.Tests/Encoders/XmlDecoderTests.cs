// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Text;
using System.Xml;
using Moq;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Types.Tests.Encoders
{
    [TestFixture]
    [Category("Encoders")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public class XmlDecoderTests
    {
        [Test]
        public void ConstructorWithReaderValidContextCreatesInstance()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = "<Root></Root>";
            using var reader = XmlReader.Create(new StringReader(xml));

            // Act
            using var decoder = new XmlDecoder(reader, messageContext);

            // Assert
            Assert.That(decoder, Is.Not.Null);
            Assert.That(decoder.Context, Is.EqualTo(messageContext));
        }

        [Test]
        public void ConstructorWithReaderNullContextThrowsArgumentNullException()
        {
            // Arrange
            const string xml = "<Root></Root>";
            using var reader = XmlReader.Create(new StringReader(xml));

            // Act & Assert
            ArgumentNullException ex = Assert.Throws<ArgumentNullException>(() => new XmlDecoder(reader, null!));
            Assert.That(ex.ParamName, Is.EqualTo("context"));
        }

        [Test]
        public void ConstructorWithReaderNullReaderCreatesInstance()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();

            // Act
            using var decoder = new XmlDecoder((XmlReader)null!, messageContext);

            // Assert
            Assert.That(decoder, Is.Not.Null);
            Assert.That(decoder.Context, Is.EqualTo(messageContext));
        }

        [Test]
        public void ConstructorWithOpcUaXmlElementValidContextCreatesInstance()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xmlContent = "<Root>Content</Root>";
            var xmlElement = XmlElement.From(xmlContent);

            // Act
            using var decoder = new XmlDecoder(xmlElement, messageContext);

            // Assert
            Assert.That(decoder, Is.Not.Null);
            Assert.That(decoder.Context, Is.EqualTo(messageContext));
        }

        [Test]
        public void ConstructorWithOpcUaXmlElementNullContextThrowsArgumentNullException()
        {
            // Arrange
            const string xmlContent = "<Root>Content</Root>";
            var xmlElement = XmlElement.From(xmlContent);

            // Act & Assert
            ArgumentNullException ex = Assert.Throws<ArgumentNullException>(() => new XmlDecoder(xmlElement, null!));
            Assert.That(ex.ParamName, Is.EqualTo("context"));
        }

        [Test]
        public void ConstructorWithSystemXmlElementValidContextCreatesInstance()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            var doc = new XmlDocument();
#pragma warning disable CA3075 // Insecure DTD processing in XML
            doc.LoadXml("<Root>Content</Root>");
#pragma warning restore CA3075 // Insecure DTD processing in XML
            System.Xml.XmlElement xmlElement = doc.DocumentElement!;

            // Act
            using var decoder = new XmlDecoder(xmlElement!, messageContext);

            // Assert
            Assert.That(decoder, Is.Not.Null);
            Assert.That(decoder.Context, Is.EqualTo(messageContext));
        }

        [Test]
        public void ConstructorWithSystemXmlElementNullContextThrowsArgumentNullException()
        {
            // Arrange
            var doc = new XmlDocument();
#pragma warning disable CA3075 // Insecure DTD processing in XML
            doc.LoadXml("<Root>Content</Root>");
#pragma warning restore CA3075 // Insecure DTD processing in XML
            System.Xml.XmlElement xmlElement = doc.DocumentElement!;

            // Act & Assert
            ArgumentNullException ex = Assert.Throws<ArgumentNullException>(() => new XmlDecoder(xmlElement!, null!));
            Assert.That(ex.ParamName, Is.EqualTo("context"));
        }

        [Test]
        public void ConstructorWithSystemXmlElementMinimalXmlCreatesInstance()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            var doc = new XmlDocument();
#pragma warning disable CA3075 // Insecure DTD processing in XML
            doc.LoadXml("<Root/>");
#pragma warning restore CA3075 // Insecure DTD processing in XML
            System.Xml.XmlElement xmlElement = doc.DocumentElement!;

            // Act
            using var decoder = new XmlDecoder(xmlElement!, messageContext);

            // Assert
            Assert.That(decoder, Is.Not.Null);
        }

        [Test]
        public void ConstructorWithTypeAndReaderValidParametersCreatesInstance()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <TestEncodeable xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <Value>Test</Value>
            </TestEncodeable>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));

            // Act
            using var decoder = new XmlDecoder(typeof(TestEncodeable), reader, messageContext);

            // Assert
            Assert.That(decoder, Is.Not.Null);
            Assert.That(decoder.Context, Is.EqualTo(messageContext));
        }

        [Test]
        public void ConstructorWithTypeAndReaderNullTypeCreatesInstance()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = "<Root><Value>Test</Value></Root>";
            using var reader = XmlReader.Create(new StringReader(xml));

            // Act
            using var decoder = new XmlDecoder(null, reader, messageContext);

            // Assert
            Assert.That(decoder, Is.Not.Null);
            Assert.That(decoder.Context, Is.EqualTo(messageContext));
        }

        [Test]
        public void ConstructorWithTypeAndReaderWithNamespacePrefixStripsPrefix()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <ns:Root xmlns:ns="http://test.namespace">
                <Value>Test</Value>
            </ns:Root>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));

            // Act
            using var decoder = new XmlDecoder(null, reader, messageContext);

            // Assert
            Assert.That(decoder, Is.Not.Null);
        }

        [Test]
        public void LoadStringTableValidTableReturnsTrue()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <NamespaceUris xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <Uri>http://namespace1.com</Uri>
                <Uri>http://namespace2.com</Uri>
                <Uri>http://namespace3.com</Uri>
            </NamespaceUris>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            var stringTable = new StringTable();

            // Act
            bool result = decoder.LoadStringTable("NamespaceUris", "Uri", stringTable);

            // Assert
            Assert.That(result, Is.True);
            Assert.That(stringTable.Count, Is.EqualTo(3));
            Assert.That(stringTable.GetString(0), Is.EqualTo("http://namespace1.com"));
            Assert.That(stringTable.GetString(1), Is.EqualTo("http://namespace2.com"));
            Assert.That(stringTable.GetString(2), Is.EqualTo("http://namespace3.com"));
        }

        [Test]
        public void LoadStringTableEmptyTableReturnsTrue()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <NamespaceUris xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
            </NamespaceUris>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            var stringTable = new StringTable();

            // Act
            bool result = decoder.LoadStringTable("NamespaceUris", "Uri", stringTable);

            // Assert
            Assert.That(result, Is.True);
            Assert.That(stringTable.Count, Is.Zero);
        }

        [Test]
        public void LoadStringTableTableNotFoundReturnsFalse()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <OtherElement xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <Data>Value</Data>
            </OtherElement>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            var stringTable = new StringTable();

            // Act
            bool result = decoder.LoadStringTable("NamespaceUris", "Uri", stringTable);

            // Assert
            Assert.That(result, Is.False);
            Assert.That(stringTable.Count, Is.Zero);
        }

        [Test]
        public void LoadStringTableSingleEntryReturnsTrue()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <NamespaceUris xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <Uri>http://single.namespace.com</Uri>
            </NamespaceUris>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            var stringTable = new StringTable();

            // Act
            bool result = decoder.LoadStringTable("NamespaceUris", "Uri", stringTable);

            // Assert
            Assert.That(result, Is.True);
            Assert.That(stringTable.Count, Is.EqualTo(1));
            Assert.That(stringTable.GetString(0), Is.EqualTo("http://single.namespace.com"));
        }

        [Test]
        public void LoadStringTableWithEmptyElementsThrows()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <NamespaceUris xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <Uri></Uri>
                <Uri>http://namespace.com</Uri>
                <Uri></Uri>
            </NamespaceUris>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            var stringTable = new StringTable();

            // Act & Assert
            Assert.Throws<ArgumentNullException>(
                () => decoder.LoadStringTable("NamespaceUris", "Uri", stringTable));
        }

        [Test]
        public void LoadStringTableDifferentTableNameReturnsFalse()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <ServerUris xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <Uri>http://server1.com</Uri>
            </ServerUris>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            var stringTable = new StringTable();

            // Act
            bool result = decoder.LoadStringTable("NamespaceUris", "Uri", stringTable);

            // Assert
            Assert.That(result, Is.False);
        }

        [Test]
        public void LoadStringTableDifferentElementNameIgnoresElements()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <NamespaceUris xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <Namespace>http://namespace1.com</Namespace>
                <Namespace>http://namespace2.com</Namespace>
            </NamespaceUris>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            var stringTable = new StringTable();

            // Act
            bool result = decoder.LoadStringTable("NamespaceUris", "Uri", stringTable);

            // Assert
            Assert.That(result, Is.True);
            Assert.That(stringTable.Count, Is.Zero);
        }

        [Test]
        public void LoadStringTableWithElementsWithWhiteSpaceAddsWhitespace()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <NamespaceUris xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <Uri>   test   </Uri>
                <Uri>http://namespace.com</Uri>
            </NamespaceUris>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            var stringTable = new StringTable();

            // Act
            bool result = decoder.LoadStringTable("NamespaceUris", "Uri", stringTable);

            // Assert
            Assert.That(result, Is.True);
            Assert.That(stringTable.Count, Is.EqualTo(2));
            Assert.That(stringTable.GetString(0), Is.EqualTo("test"));
        }

        [Test]
        public void CloseClosesReaderSuccessfully()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = "<Root></Root>";
            using var reader = XmlReader.Create(new StringReader(xml));
            var decoder = new XmlDecoder(reader, messageContext);

            // Act
            decoder.Close();

            // Assert - After close, reader state should be Closed
            Assert.That(reader.ReadState, Is.EqualTo(ReadState.Closed));
        }

        [Test]
        public void CloseWithCheckEofFalseClosesReader()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = "<Root></Root>";
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act
            decoder.Close(false);

            // Assert
            Assert.That(reader.ReadState, Is.EqualTo(ReadState.Closed));
        }

        [Test]
        public void CloseWithCheckEofTrueAndNodeTypeNoneClosesReader()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = "<Root></Root>";
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act - Reader at initial state (NodeType.None)
            decoder.Close(true);

            // Assert
            Assert.That(reader.ReadState, Is.EqualTo(ReadState.Closed));
        }

        [Test]
        public void CloseWithCheckEofTrueAndNodeTypeElementReadsEndElement()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = "<Root><Child>Value</Child></Root>";
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            reader.Read(); // Move to Root element
            reader.Read(); // Move to Child element
            reader.Read(); // Move to text
            reader.Read(); // Move to end child

            // Act
            decoder.Close(true);

            // Assert
            Assert.That(reader.ReadState, Is.EqualTo(ReadState.Closed));
        }

        [Test]
        public void CloseWithCheckEofTrueAtEndElementReadsEndElement()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = "<Root></Root>";
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            reader.Read(); // Move to Root element
            reader.Read(); // Move to EndElement

            // Act
            decoder.Close(true);

            // Assert
            Assert.That(reader.ReadState, Is.EqualTo(ReadState.Closed));
        }

        [Test]
        public void PeekXmlNodeTypeWithNoneReturnsQualifiedName()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <Root xmlns="http://test.namespace">
                <Child>Value</Child>
            </Root>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act
            XmlQualifiedName result = decoder.Peek(XmlNodeType.None)!;

            // Assert
            Assert.That(result, Is.Not.Null);
            Assert.That(result.Name, Is.EqualTo("Root"));
            Assert.That(result.Namespace, Is.EqualTo("http://test.namespace"));
        }

        [Test]
        public void PeekXmlNodeTypeWithMatchingTypeReturnsQualifiedName()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <Root xmlns="http://test.namespace">
                <Child>Value</Child>
            </Root>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act
            XmlQualifiedName result = decoder.Peek(XmlNodeType.Element)!;

            // Assert
            Assert.That(result, Is.Not.Null);
            Assert.That(result.Name, Is.EqualTo("Root"));
            Assert.That(result.Namespace, Is.EqualTo("http://test.namespace"));
        }

        [Test]
        public void PeekXmlNodeTypeWithNonMatchingTypeReturnsNull()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = "<Root><Child>Value</Child></Root>";
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act
            XmlQualifiedName? result = decoder.Peek(XmlNodeType.EndElement);

            // Assert
            Assert.That(result, Is.Null);
        }

        [Test]
        public void PeekXmlNodeTypeWithTextNodeReturnsQualifiedName()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = "<Root>TextContent</Root>";
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            reader.Read(); // Move to Root
            reader.Read(); // Move to Text

            // Act
            XmlQualifiedName result = decoder.Peek(XmlNodeType.Text)!;

            // Assert
            Assert.That(result, Is.Not.Null);
            Assert.That(result.Name, Is.EqualTo(string.Empty));
        }

        [Test]
        public void PeekXmlNodeTypeMovesToContent()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """

            <Root>
                <Child>Value</Child>
            </Root>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act
            XmlQualifiedName result = decoder.Peek(XmlNodeType.Element)!;

            // Assert - Should skip whitespace and reach Root element
            Assert.That(result, Is.Not.Null);
            Assert.That(result.Name, Is.EqualTo("Root"));
        }

        [Test]
        public void PeekXmlNodeTypeWithEmptyNamespaceReturnsQualifiedName()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = "<Root><Child>Value</Child></Root>";
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act
            XmlQualifiedName result = decoder.Peek(XmlNodeType.Element)!;

            // Assert
            Assert.That(result, Is.Not.Null);
            Assert.That(result.Name, Is.EqualTo("Root"));
            Assert.That(result.Namespace, Is.EqualTo(string.Empty));
        }

        [Test]
        public void PeekStringWithMatchingFieldNameReturnsTrue()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <TestEncodeable xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <Child>Value</Child>
            </TestEncodeable>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(typeof(TestEncodeable), reader, messageContext);

            // Act
            bool result = decoder.Peek("Child");

            // Assert
            Assert.That(result, Is.True);
        }

        [Test]
        public void PeekStringWithNonMatchingFieldNameReturnsFalse()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <TestEncodeable xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <Child>Value</Child>
            </TestEncodeable>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(typeof(TestEncodeable), reader, messageContext);

            // Act
            bool result = decoder.Peek("Other");

            // Assert
            Assert.That(result, Is.False);
        }

        [Test]
        public void PeekStringWithNonElementNodeTypeReturnsFalse()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <TestEncodeable xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">TextContent</TestEncodeable>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(typeof(TestEncodeable), reader, messageContext);
            reader.Read(); // Move to Root
            reader.Read(); // Move to Text

            // Act
            bool result = decoder.Peek("Root");

            // Assert
            Assert.That(result, Is.False);
        }

        [Test]
        public void PeekStringWithDifferentNamespaceReturnsFalse()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <TestEncodeable xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <Child xmlns="http://different.namespace/">Value</Child>
            </TestEncodeable>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(typeof(TestEncodeable), reader, messageContext);

            // Act
            bool result = decoder.Peek("Child");

            // Assert
            Assert.That(result, Is.False);
        }

        [Test]
        public void PeekStringMovesToContent()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """

            <TestEncodeable xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <Child>Value</Child>
            </TestEncodeable>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(typeof(TestEncodeable), reader, messageContext);

            // Act
            bool result = decoder.Peek("Child");

            // Assert
            Assert.That(result, Is.True);
        }

        [Test]
        public void PeekStringAtEndElementReturnsFalse()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <TestEncodeable xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd"></TestEncodeable>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(typeof(TestEncodeable), reader, messageContext);
            reader.Read(); // Move to Root
            reader.Read(); // Move to EndElement

            // Act
            bool result = decoder.Peek("Root");

            // Assert
            Assert.That(result, Is.False);
        }

        [Test]
        public void PeekStringWithNestedElementReturnsCorrectly()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <TestEncodeable xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <Child xmlns="http://opcfoundation.org/UA/">
                    <Value>Test</Value>
                </Child>
            </TestEncodeable>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(typeof(TestEncodeable), reader, messageContext);
            decoder.PushNamespace("http://opcfoundation.org/UA/");
            reader.Read(); // Move to Child

            // Act
            bool result = decoder.Peek("Value");

            // Assert
            Assert.That(result, Is.True);
        }

        [Test]
        public void ReadStartElementWithNonEmptyElementReadsAndMovesToContent()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = "<Root><Child>Value</Child></Root>";
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act
            decoder.ReadStartElement();

            // Assert - Should be positioned at Child element
            Assert.That(reader.NodeType, Is.EqualTo(XmlNodeType.Element));
            Assert.That(reader.LocalName, Is.EqualTo("Child"));
        }

        [Test]
        public void ReadStartElementWithEmptyElementReadsElement()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = "<Root/>";
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act
            decoder.ReadStartElement();

            // Assert - Should be at EOF after reading empty element
            Assert.That(reader.EOF, Is.True);
        }

        [Test]
        public void ReadStartElementWithNestedElementsReadsCorrectly()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <Root>
                <Level1>
                    <Level2>Value</Level2>
                </Level1>
            </Root>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act
            decoder.ReadStartElement(); // Read Root

            // Assert
            Assert.That(reader.NodeType, Is.EqualTo(XmlNodeType.Element));
            Assert.That(reader.LocalName, Is.EqualTo("Level1"));
        }

        [Test]
        public void ReadStartElementWithTextContentMovesToText()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = "<Root>TextContent</Root>";
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act
            decoder.ReadStartElement();

            // Assert
            Assert.That(reader.NodeType, Is.EqualTo(XmlNodeType.Text));
            Assert.That(reader.Value, Is.EqualTo("TextContent"));
        }

        [Test]
        public void ReadStartElementWithWhitespaceMovesToContent()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <Root>
                <Child>Value</Child>
            </Root>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act
            decoder.ReadStartElement();

            // Assert - Should skip whitespace and be at Child element
            Assert.That(reader.NodeType, Is.EqualTo(XmlNodeType.Element));
            Assert.That(reader.LocalName, Is.EqualTo("Child"));
        }

        [Test]
        public void ReadStartElementWithAttributesReadsElement()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """<Root attr="value"><Child>Value</Child></Root>""";
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act
            decoder.ReadStartElement();

            // Assert
            Assert.That(reader.NodeType, Is.EqualTo(XmlNodeType.Element));
            Assert.That(reader.LocalName, Is.EqualTo("Child"));
        }

        [Test]
        public void ReadStartElementWithEmptyElementAndAttributes()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """<Root attr="value"/>""";
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act
            decoder.ReadStartElement();

            // Assert
            Assert.That(reader.EOF, Is.True);
        }

        [Test]
        [Explicit]
        public void SkipSimpleElementNavigatesToEndElement()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <Root xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <Target>Content</Target>
                <Next>Value</Next>
            </Root>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            reader.Read(); // Move to Root
            reader.Read(); // Move to Target
            var qname = new XmlQualifiedName("Target", "http://opcfoundation.org/UA/");

            // Act
            decoder.Skip(qname);

            // Assert - Should be positioned at Next element
            Assert.That(reader.NodeType, Is.EqualTo(XmlNodeType.Element));
            Assert.That(reader.LocalName, Is.EqualTo("Next"));
        }

        [Test]
        public void SkipNestedElementsDecreasesDepth()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <Root xmlns="http://test.ns/">
                <Target xmlns="http://test.ns/">
                    <Child1>Value1</Child1>
                    <Target xmlns="http://test.ns/">
                        <Child2>Value2</Child2>
                    </Target>
                </Target>
                <Next>Value</Next>
            </Root>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            reader.Read(); // Move to Root
            reader.Read();
            reader.Read(); // Move to first Target
            reader.Read();
            var qname = new XmlQualifiedName("Target", "http://test.ns/");

            // Act
            decoder.Skip(qname);

            // Assert - Should skip both Target elements and be at Next
            Assert.That(reader.NodeType, Is.EqualTo(XmlNodeType.Element));
            Assert.That(reader.LocalName, Is.EqualTo("Next"));
        }

        [Test]
        public void SkipInvalidXmlThrowsServiceResultException()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <Root xmlns="http://test.ns/">
                <Target xmlns="http://test.ns/">
                    <Unclosed>
                </Target>
            </Root>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            reader.Read(); // Move to Root
            reader.Read(); // Move to Target
            var qname = new XmlQualifiedName("Target", "http://test.ns/");

            // Act & Assert
            ServiceResultException ex = Assert.Throws<ServiceResultException>(() => decoder.Skip(qname));
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadDecodingError));
            Assert.That(ex.Message, Does.Contain("Skip"));
            Assert.That(ex.Message, Does.Contain("Target"));
        }

        [Test]
        public void SkipElementWithDifferentNamespaceSkipsCorrectly()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <Root xmlns="http://test.ns/">
                <Target xmlns="http://other.ns/"><Next>Value</Next></Target>
                <Target xmlns="http://test.ns/"><Next>Value</Next></Target>
                <Another/>
            </Root>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            reader.Read(); // Move to Root
            reader.Read();
            reader.Read(); // Move to first Target (different namespace)
            reader.Read();
            reader.Read();
            reader.Read();
            reader.Read();
            reader.Read(); // Move to second Target (matching namespace)
            reader.Read();
            reader.Read();
            var qname = new XmlQualifiedName("Target", "http://test.ns/");

            // Act
            decoder.Skip(qname);

            // Assert - Should skip only matching Target
            Assert.That(reader.NodeType, Is.EqualTo(XmlNodeType.Element));
            Assert.That(reader.LocalName, Is.EqualTo("Another"));
        }

        [Test]
        public void SkipElementWithComplexContentSkipsCorrectly()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <Root xmlns="http://test.ns/">
                <Target xmlns="http://test.ns/">
                    <Child1>
                        <GrandChild>Value</GrandChild>
                    </Child1>
                    <Child2>Text</Child2>
                </Target>
                <Next>Value</Next>
            </Root>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            reader.Read(); // Move to Root
            reader.Read(); // Move to Target
            reader.Read(); // White space
            reader.Read(); // Now in target
            var qname = new XmlQualifiedName("Target", "http://test.ns/");

            // Act
            decoder.Skip(qname);

            // Assert
            Assert.That(reader.NodeType, Is.EqualTo(XmlNodeType.Element));
            Assert.That(reader.LocalName, Is.EqualTo("Next"));
        }

        [Test]
        public void ReadVariantContentsNullReturnsNullVariant()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <Null xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd"/>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act
            Variant result = decoder.ReadVariantValue(null, default);

            // Assert
            Assert.That(result.IsNull, Is.True);
        }

        [Test]
        public void ReadVariantContentsBooleanReturnsBoolean()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <Boolean xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">true</Boolean>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act
            Variant result = decoder.ReadVariantValue(null, default);

            // Assert
            Assert.That(result.GetBoolean(), Is.True);
        }

        [Test]
        public void ReadVariantContentsSByteReturnsSByte()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <SByte xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">-128</SByte>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act
            Variant result = decoder.ReadVariantValue(null, default);

            // Assert
            Assert.That(result.GetSByte(), Is.EqualTo((sbyte)-128));
        }

        [Test]
        public void ReadVariantContentsByteReturnsByte()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <Byte xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">255</Byte>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act
            Variant result = decoder.ReadVariantValue(null, default);

            // Assert
            Assert.That(result.GetByte(), Is.EqualTo((byte)255));
        }

        [Test]
        public void ReadVariantContentsInt16ReturnsInt16()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <Int16 xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">-32768</Int16>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act
            Variant result = decoder.ReadVariantValue(null, default);

            // Assert
            Assert.That(result.GetInt16(), Is.EqualTo((short)-32768));
        }

        [Test]
        public void ReadVariantContentsUInt16ReturnsUInt16()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <UInt16 xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">65535</UInt16>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act
            Variant result = decoder.ReadVariantValue(null, default);

            // Assert
            Assert.That(result.GetUInt16(), Is.EqualTo((ushort)65535));
        }

        [Test]
        public void ReadVariantContentsInt32ReturnsInt32()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <Int32 xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">-2147483648</Int32>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act
            Variant result = decoder.ReadVariantValue(null, default);

            // Assert
            Assert.That(result.GetInt32(), Is.EqualTo(-2147483648));
        }

        [Test]
        public void ReadVariantContentsUInt32ReturnsUInt32()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <UInt32 xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">4294967295</UInt32>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act
            Variant result = decoder.ReadVariantValue(null, default);

            // Assert
            Assert.That(result.GetUInt32(), Is.EqualTo(4294967295u));
        }

        [Test]
        public void ReadVariantContentsInt64ReturnsInt64()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <Int64 xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">-9223372036854775808</Int64>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act
            Variant result = decoder.ReadVariantValue(null, default);

            // Assert
            Assert.That(result.GetInt64(), Is.EqualTo(-9223372036854775808));
        }

        [Test]
        public void ReadVariantContentsUInt64ReturnsUInt64()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <UInt64 xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">18446744073709551615</UInt64>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act
            Variant result = decoder.ReadVariantValue(null, default);

            // Assert
            Assert.That(result.GetUInt64(), Is.EqualTo(18446744073709551615ul));
        }

        [Test]
        public void ReadVariantContentsFloatReturnsFloat()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <Float xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">3.14159</Float>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act
            Variant result = decoder.ReadVariantValue(null, default);

            // Assert
            Assert.That(result.GetFloat(), Is.EqualTo(3.14159f).Within(0.00001f));
        }

        [Test]
        public void ReadVariantContentsDoubleReturnsDouble()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <Double xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">3.141592653589793</Double>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act
            Variant result = decoder.ReadVariantValue(null, default);

            // Assert
            Assert.That(result.GetDouble(), Is.EqualTo(3.141592653589793).Within(0.000000000000001));
        }

        [Test]
        public void ReadVariantContentsStringReturnsString()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <String xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">Hello World</String>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act
            Variant result = decoder.ReadVariantValue(null, default);

            // Assert
            Assert.That(result.GetString(), Is.EqualTo("Hello World"));
        }

        [Test]
        public void ReadVariantContentsDateTimeReturnsDateTime()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <DateTime xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">2024-01-15T12:30:45Z</DateTime>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act
            Variant result = decoder.ReadVariantValue(null, default);

            // Assert
            Assert.That(result.GetDateTime(), Is.EqualTo(new DateTimeUtc(2024, 1, 15, 12, 30, 45)));
        }

        [Test]
        public void ReadVariantContentsGuidReturnsGuid()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <Guid xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <String>12345678-1234-1234-1234-123456789012</String>
            </Guid>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act
            Variant result = decoder.ReadVariantValue(null, default);

            // Assert
            Assert.That(result.GetGuid(), Is.EqualTo(new Uuid("12345678-1234-1234-1234-123456789012")));
        }

        [Test]
        public void ReadVariantContentsByteStringReturnsByteString()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <ByteString xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">AQIDBA==</ByteString>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act
            Variant result = decoder.ReadVariantValue(null, default);

            // Assert
            Assert.That(result.GetByteString(), Is.EqualTo(s_expectedByteArray));
        }

        [Test]
        public void ReadVariantContentsXmlElementReturnsXmlElement()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <XmlElement xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <CustomElement>Content</CustomElement>
            </XmlElement>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act
            Variant result = decoder.ReadVariantValue(null, default);

            // Assert
            Assert.That(result.GetXmlElement(), Is.InstanceOf<XmlElement>());
        }

        [Test]
        public void ReadVariantContentsNodeIdReturnsNodeId()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <NodeId xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <Identifier>i=123</Identifier>
            </NodeId>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act
            Variant result = decoder.ReadVariantValue(null, default);

            // Assert
            Assert.That(result.GetNodeId(), Is.EqualTo(new NodeId(123)));
        }

        [Test]
        public void ReadVariantContentsExpandedNodeIdReturnsExpandedNodeId()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <ExpandedNodeId xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <Identifier>i=456</Identifier>
            </ExpandedNodeId>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act
            Variant result = decoder.ReadVariantValue(null, default);

            // Assert
            Assert.That(result.GetExpandedNodeId(), Is.EqualTo(new ExpandedNodeId(456)));
        }

        [Test]
        public void ReadVariantContentsStatusCodeReturnsStatusCode()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <StatusCode xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <Code>2147483648</Code>
            </StatusCode>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act
            Variant result = decoder.ReadVariantValue(null, default);

            // Assert
            Assert.That(result.GetStatusCode(), Is.EqualTo(new StatusCode(0x80000000)));
        }

        [Test]
        public void ReadVariantContentsQualifiedNameReturnsQualifiedName()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <QualifiedName xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <NamespaceIndex>1</NamespaceIndex>
                <Name>TestName</Name>
            </QualifiedName>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act
            Variant result = decoder.ReadVariantValue(null, default);

            // Assert
            Assert.That(result.GetQualifiedName(), Is.EqualTo(new QualifiedName("TestName", 1)));
        }

        [Test]
        public void ReadVariantContentsLocalizedTextReturnsLocalizedText()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <LocalizedText xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <Locale>en-US</Locale>
                <Text>Hello</Text>
            </LocalizedText>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act
            Variant result = decoder.ReadVariantValue(null, default);

            // Assert
            Assert.That(result.GetLocalizedText(), Is.EqualTo(new LocalizedText("en-US", "Hello")));
        }

        [Test]
        public void ReadVariantContentsListOfBooleanReturnsBooleanArray()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <ListOfBoolean xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <Boolean>true</Boolean>
                <Boolean>false</Boolean>
                <Boolean>true</Boolean>
            </ListOfBoolean>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act
            Variant result = decoder.ReadVariantValue(null, default);

            // Assert
            Assert.That(result.GetBooleanArray(), Is.EqualTo(s_expectedBoolArray.ToArrayOf()));
        }

        [Test]
        public void ReadVariantContentsListOfInt32ReturnsInt32Array()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <ListOfInt32 xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <Int32>1</Int32>
                <Int32>2</Int32>
                <Int32>3</Int32>
            </ListOfInt32>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act
            Variant result = decoder.ReadVariantValue(null, default);

            // Assert
            Assert.That(result.GetInt32Array(), Is.EqualTo(s_expectedInt32Array.ToArrayOf()));
        }

        [Test]
        public void ReadVariantContentsListOfStringReturnsStringArray()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <ListOfString xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <String>First</String>
                <String>Second</String>
                <String>Third</String>
            </ListOfString>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act
            Variant result = decoder.ReadVariantValue(null, default);

            // Assert
            Assert.That(result.GetStringArray(), Is.EqualTo(s_expectedStringArray.ToArrayOf()));
        }

        [Test]
        public void ReadVariantContentsInvalidTypeThrowsServiceResultException()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <InvalidType xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">Value</InvalidType>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act & Assert
            ServiceResultException ex = Assert.Throws<ServiceResultException>(() => decoder.ReadVariantValue(null, default));
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadDecodingError));
            Assert.That(ex.Message, Does.Contain("not allowed in a Variant"));
        }

        [Test]
        public void ReadVariantContentsInvalidArrayTypeThrowsServiceResultException()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <ListOfInvalidType xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <InvalidType>Value</InvalidType>
            </ListOfInvalidType>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act & Assert
            ServiceResultException ex = Assert.Throws<ServiceResultException>(() => decoder.ReadVariantValue(null, default));
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadDecodingError));
            Assert.That(ex.Message, Does.Contain("not allowed in a Variant"));
        }

        [Test]
        public void ReadExtensionObjectBodyBinaryEncodedReturnsByteString()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <ByteString xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">AQIDBA==</ByteString>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            var typeId = new ExpandedNodeId(123);

            // Act
            ExtensionObject result = decoder.ReadExtensionObjectBody(typeId);

            // Assert
            Assert.That(result.TryGetAsBinary(out ByteString byteString), Is.True);
        }

        [Test]
        public void ReadExtensionObjectBodyKnownTypeReturnsEncodeable()
        {
            // Arrange
            var mockFactory = new Mock<IEncodeableFactory>();
            ITelemetryContext telemetryContext = NUnitTelemetryContext.Create();
            var messageContext = new ServiceMessageContext(telemetryContext, mockFactory.Object);

            var encodeableType = new Mock<IEncodeableType>();
            encodeableType.SetupGet(x => x.Type).Returns(typeof(TestEncodeable));
            encodeableType.Setup(x => x.CreateInstance()).Returns(new TestEncodeable());
            IEncodeableType type = encodeableType.Object;
            mockFactory.Setup(f => f.TryGetEncodeableType(It.IsAny<ExpandedNodeId>(), out type!))
                .Returns(true);

            const string xml = """
            <TestEncodeable xmlns="http://test.namespace">
            </TestEncodeable>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            var typeId = new ExpandedNodeId(123);

            // Act
            ExtensionObject result = decoder.ReadExtensionObjectBody(typeId);

            // Assert
            Assert.That(result.TypeId, Is.EqualTo(typeId));
            Assert.That(result.TryGetValue(out IEncodeable? encodeable), Is.True);
        }

        [Test]
        public void ReadExtensionObjectBodyUnknownTypeReturnsXmlElement()
        {
            // Arrange
            var mockFactory = new Mock<IEncodeableFactory>();
            ITelemetryContext telemetryContext = NUnitTelemetryContext.Create();
            var messageContext = new ServiceMessageContext(telemetryContext, mockFactory.Object);

            var encodeableType = new Mock<IEncodeableType>();
            encodeableType.SetupGet(x => x.Type).Returns((Type)null!);
            IEncodeableType type = encodeableType.Object;
            mockFactory.Setup(f => f.TryGetEncodeableType(It.IsAny<ExpandedNodeId>(), out type!))
                .Returns(false);

            const string xml = """
            <CustomElement xmlns="http://test.namespace">
                <Value>Test</Value>
            </CustomElement>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            var typeId = new ExpandedNodeId(999);

            // Act
            ExtensionObject result = decoder.ReadExtensionObjectBody(typeId);

            // Assert
            Assert.That(result.TryGetAsXml(out XmlElement xmlElement), Is.True);
            Assert.That(xmlElement.OuterXml!.ReplaceLineEndings(), Is.EqualTo(xml.ReplaceLineEndings()));
        }

        [Test]
        public void ReadExtensionObjectBodyUnknownTypeIsNotBoundedByMaxStringLength()
        {
            // an extension object body is structured XML, not an XmlElement value,
            // so only the depth limit applies to it (e.g. large configuration files).
            var mockFactory = new Mock<IEncodeableFactory>();
            ITelemetryContext telemetryContext = NUnitTelemetryContext.Create();
            var messageContext = new ServiceMessageContext(telemetryContext, mockFactory.Object)
            {
                MaxStringLength = 32
            };

            var encodeableType = new Mock<IEncodeableType>();
            encodeableType.SetupGet(x => x.Type).Returns((Type)null!);
            IEncodeableType type = encodeableType.Object;
            mockFactory.Setup(f => f.TryGetEncodeableType(It.IsAny<ExpandedNodeId>(), out type!))
                .Returns(false);

            string xml = "<CustomElement xmlns=\"http://test.namespace\"><Value>" +
                new string('x', 1024) + "</Value></CustomElement>";
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            ExtensionObject result = decoder.ReadExtensionObjectBody(new ExpandedNodeId(999));

            Assert.That(result.TryGetAsXml(out XmlElement xmlElement), Is.True);
            Assert.That(xmlElement.OuterXml, Does.Contain(new string('x', 1024)));
        }

        [Test]
        public void ReadExtensionObjectBodyUnknownTypeRejectsDeeplyNestedBody()
        {
            var mockFactory = new Mock<IEncodeableFactory>();
            ITelemetryContext telemetryContext = NUnitTelemetryContext.Create();
            var messageContext = new ServiceMessageContext(telemetryContext, mockFactory.Object);
            IEncodeableType? type = null;
            mockFactory.Setup(f => f.TryGetEncodeableType(It.IsAny<ExpandedNodeId>(), out type!))
                .Returns(false);

            string xml = "<CustomElement xmlns=\"http://test.namespace\">" +
                CreateNestedXml(100_000) +
                "</CustomElement>";
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => decoder.ReadExtensionObjectBody(new ExpandedNodeId(999)));
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
        }

        [Test]
        public void ReadXmlElementRejectsDeeplyNestedContent()
        {
            // the InnerXml setter recursed once per level and exhausted the stack.
            ServiceMessageContext messageContext = CreateMockContext();
            string xml = "<Field xmlns=\"urn:test\">" + CreateNestedXml(100_000) + "</Field>";
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace("urn:test");

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => decoder.ReadXmlElement("Field"));
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
        }

        [Test]
        public void ReadXmlElementEnforcesMaxEncodingNestingLevelsAsElementDepth()
        {
            ServiceMessageContext messageContext = CreateMockContext();
            messageContext.MaxEncodingNestingLevels = 5;

            // the root element and five nested levels are accepted.
            string xml = "<Root xmlns=\"urn:test\"><Field>" + CreateNestedXml(6) + "</Field>" +
                "<Field>" + CreateNestedXml(7) + "</Field><Next>1</Next></Root>";
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace("urn:test");
            Assert.That(decoder.Peek("Root"), Is.True);
            decoder.ReadStartElement();

            XmlElement value = decoder.ReadXmlElement("Field");
            Assert.That(value.ToXElement().Descendants().Count(), Is.EqualTo(5));

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => decoder.ReadXmlElement("Field"));
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
        }

        [Test]
        public void ReadXmlElementEnforcesMaxStringLength()
        {
            ServiceMessageContext messageContext = CreateMockContext();
            messageContext.MaxStringLength = 32;
            string xml = "<Field xmlns=\"urn:test\"><a>" + new string('x', 64) + "</a></Field>";
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace("urn:test");

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => decoder.ReadXmlElement("Field"));
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
        }

        [Test]
        public void ReadXmlElementKeepsNamespaceOfPrefixedAttributes()
        {
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml =
                "<Field xmlns=\"urn:test\">" +
                "<v xmlns:p=\"urn:p\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" " +
                "p:a=\"1\" xsi:type=\"p:T\" b=\"2\"><p:c>text</p:c></v>" +
                "</Field>";
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace("urn:test");

            XmlElement value = decoder.ReadXmlElement("Field");

            System.Xml.Linq.XElement element = value.ToXElement();
            Assert.That(
                element.Attribute(System.Xml.Linq.XName.Get("a", "urn:p"))?.Value,
                Is.EqualTo("1"));
            Assert.That(
                element.Attribute(System.Xml.Linq.XName.Get(
                    "type",
                    "http://www.w3.org/2001/XMLSchema-instance"))?.Value,
                Is.EqualTo("p:T"));
            Assert.That(element.Attribute("b")?.Value, Is.EqualTo("2"));
            Assert.That(
                element.Element(System.Xml.Linq.XName.Get("c", "urn:p"))?.Value,
                Is.EqualTo("text"));
        }

        [TestCase("12:30:00Z")]
        [TestCase("--05-06")]
        [TestCase("2024")]
        [TestCase("2024-05-06T12:30:00.Z")]
        [TestCase("2024-05-06T12:30Z")]
        [TestCase("2024-05-06T12:30:00+0100")]
        [TestCase("02024-05-06T12:30:00Z")]
        public void ReadDateTimeRejectsValuesThatAreNotDateTime(string text)
        {
            ServiceMessageContext messageContext = CreateMockContext();
            string xml = "<DateTime xmlns=\"urn:test\">" + text + "</DateTime>";
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace("urn:test");

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => decoder.ReadDateTime("DateTime"));
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadDecodingError));
        }

        [TestCase(" 2024-05-06T12:30:00Z ", "2024-05-06T12:30:00.0000000Z")]
        [TestCase("2024-05-06T12:30:00.125Z", "2024-05-06T12:30:00.1250000Z")]
        [TestCase("2024-05-06T14:30:00+02:00", "2024-05-06T12:30:00.0000000Z")]
        [TestCase("2024-05-06T10:30:00-02:00", "2024-05-06T12:30:00.0000000Z")]
        [TestCase("2024-05-06T12:30:00", "2024-05-06T12:30:00.0000000Z")]
        [TestCase("2024-05-06", "2024-05-06T00:00:00.0000000Z")]
        public void ReadDateTimeAcceptsDateTime(string text, string expected)
        {
            ServiceMessageContext messageContext = CreateMockContext();
            string xml = "<DateTime xmlns=\"urn:test\">" + text + "</DateTime>";
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace("urn:test");

            DateTimeUtc value = decoder.ReadDateTime("DateTime");

            Assert.That(
                ((DateTime)value).ToString("o", System.Globalization.CultureInfo.InvariantCulture),
                Is.EqualTo(expected));
        }

        [TestCase("0001-01-01T00:00:00Z", false)]
        [TestCase("0000-01-01T00:00:00Z", false)]
        [TestCase("-0005-01-01T00:00:00Z", false)]
        [TestCase("9999-12-31T23:59:59Z", true)]
        [TestCase("10000-01-01T00:00:00Z", true)]
        public void ReadDateTimeClampsToTheDevelopmentPlatformRange(string text, bool latest)
        {
            ServiceMessageContext messageContext = CreateMockContext();
            string xml = "<DateTime xmlns=\"urn:test\">" + text + "</DateTime>";
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace("urn:test");

            DateTimeUtc value = decoder.ReadDateTime("DateTime");

            Assert.That(value, Is.EqualTo(latest ? DateTimeUtc.MaxValue : DateTimeUtc.MinValue));
        }

        [TestCase("c496578a0dfe4b8f870a745238c6aeae")]
        [TestCase("{c496578a-0dfe-4b8f-870a-745238c6aeae}")]
        [TestCase("(c496578a-0dfe-4b8f-870a-745238c6aeae)")]
        [TestCase("{0xc496578a,0x0dfe,0x4b8f,{0x87,0x0a,0x74,0x52,0x38,0xc6,0xae,0xae}}")]
        public void ReadGuidRejectsFormatsOtherThanTheSpecStringForm(string text)
        {
            ServiceMessageContext messageContext = CreateMockContext();
            string xml = "<Guid xmlns=\"" + Namespaces.OpcUaXsd + "\"><String>" + text + "</String></Guid>";
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace(Namespaces.OpcUaXsd);

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => decoder.ReadGuid("Guid"));
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadDecodingError));
        }

        [TestCase("C496578A-0DFE-4B8F-870A-745238C6AEAE")]
        [TestCase("\n  c496578a-0dfe-4b8f-870a-745238c6aeae\n")]
        public void ReadGuidAcceptsTheSpecStringForm(string text)
        {
            ServiceMessageContext messageContext = CreateMockContext();
            string xml = "<Guid xmlns=\"" + Namespaces.OpcUaXsd + "\"><String>" + text + "</String></Guid>";
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace(Namespaces.OpcUaXsd);

            Uuid value = decoder.ReadGuid("Guid");

            Assert.That(value, Is.EqualTo(Uuid.Parse("c496578a-0dfe-4b8f-870a-745238c6aeae")));
        }

        [TestCase("True")]
        [TestCase("FALSE")]
        [TestCase("yes")]
        public void ReadBooleanRejectsValuesOutsideTheXsBooleanLexicalSpace(string text)
        {
            ServiceMessageContext messageContext = CreateMockContext();
            string xml = "<Boolean xmlns=\"urn:test\">" + text + "</Boolean>";
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace("urn:test");

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => decoder.ReadBoolean("Boolean"));
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadDecodingError));
        }

        [TestCase("true", true)]
        [TestCase("1", true)]
        [TestCase(" false ", false)]
        [TestCase("0", false)]
        public void ReadBooleanAcceptsTheXsBooleanLexicalSpace(string text, bool expected)
        {
            ServiceMessageContext messageContext = CreateMockContext();
            string xml = "<Boolean xmlns=\"urn:test\">" + text + "</Boolean>";
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace("urn:test");

            Assert.That(decoder.ReadBoolean("Boolean"), Is.EqualTo(expected));
        }

        [Test]
        public void ReadArrayStopsAtMaxArrayLengthBeforeReadingMoreElements()
        {
            ServiceMessageContext messageContext = CreateMockContext();
            messageContext.MaxArrayLength = 2;

            // the third element is malformed: the limit must trip before it is read.
            string xml = "<ListOfInt32 xmlns=\"" + Namespaces.OpcUaXsd + "\">" +
                "<Int32>1</Int32><Int32>2</Int32><Int32>x</Int32></ListOfInt32>";
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace(Namespaces.OpcUaXsd);

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => decoder.ReadInt32Array("ListOfInt32"));
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
        }

        [Test]
        public void ReadArrayAcceptsMaxArrayLengthElements()
        {
            ServiceMessageContext messageContext = CreateMockContext();
            messageContext.MaxArrayLength = 2;
            string xml = "<ListOfInt32 xmlns=\"" + Namespaces.OpcUaXsd + "\">" +
                "<Int32>1</Int32><Int32>2</Int32></ListOfInt32>";
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace(Namespaces.OpcUaXsd);

            Assert.That(decoder.ReadInt32Array("ListOfInt32").Count, Is.EqualTo(2));
        }

        [TestCase("AQID", 3)]
        [TestCase("AQ\n  ID", 3)]
        [TestCase("AQI=", 2)]
        public void ReadByteStringAcceptsValuesWithinMaxByteStringLength(string text, int length)
        {
            ServiceMessageContext messageContext = CreateMockContext();
            messageContext.MaxByteStringLength = 3;
            string xml = "<ByteString xmlns=\"urn:test\">" + text + "</ByteString>";
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace("urn:test");

            Assert.That(decoder.ReadByteString("ByteString").Length, Is.EqualTo(length));
        }

        [TestCase("AQIDBA==")]
        [TestCase("AQID BA==")]
        [TestCase("AQIDBA==!")]
        public void ReadByteStringChecksMaxByteStringLengthBeforeDecoding(string text)
        {
            // the last case is not valid base64: the limit is reported first.
            ServiceMessageContext messageContext = CreateMockContext();
            messageContext.MaxByteStringLength = 3;
            string xml = "<ByteString xmlns=\"urn:test\">" + text + "</ByteString>";
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace("urn:test");

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => decoder.ReadByteString("ByteString"));
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
        }

        [Test]
        public void ReadVariantFailsWhenTheValueCannotBeDecoded()
        {
            // the error used to be returned as a BadDecodingError value, with
            // the reader left inside the Value element.
            ServiceMessageContext messageContext = CreateMockContext();
            messageContext.Factory.AddEncodeableType(typeof(TestEncodeableThatThrows));
            string xml = "<Root xmlns=\"" + Namespaces.OpcUaXsd + "\"><Value><ExtensionObject>" +
                "<TypeId><Identifier>i=99998</Identifier></TypeId>" +
                "<Body><TestEncodeableThatThrows><Value>1</Value></TestEncodeableThatThrows></Body>" +
                "</ExtensionObject></Value></Root>";
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace(Namespaces.OpcUaXsd);

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => decoder.ReadVariant("Root"));
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadDecodingError));
        }

        [TestCase("  <!-- c -->x", "  x")]
        [TestCase(" <?pi data?> x ", "  x ")]
        [TestCase(" <!-- c --> <![CDATA[x]]>", "  x")]
        [TestCase(" <!-- c --> ", "  ")]
        [TestCase("a<!-- c --> b", "a b")]
        public void ReadStringKeepsWhitespaceAroundCommentsAndProcessingInstructions(
            string content,
            string expected)
        {
            ServiceMessageContext messageContext = CreateMockContext();
            string xml = "<String xmlns=\"urn:test\">" + content + "</String>";
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace("urn:test");

            Assert.That(decoder.ReadString("String"), Is.EqualTo(expected));
        }

        [Test]
        public void ReadStringKeepsLeadingWhitespaceWhenWhitespaceOnlyStringsAreEmpty()
        {
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = "<Root xmlns=\"urn:test\"><A> <!-- c -->x</A><B> </B></Root>";
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext,
                new XmlDecoderOptions { TreatWhitespaceOnlyStringsAsEmpty = true });
            decoder.PushNamespace("urn:test");
            decoder.ReadStartElement();

            Assert.That(decoder.ReadString("A"), Is.EqualTo(" x"));
            Assert.That(decoder.ReadString("B"), Is.Empty);
        }

        [Test]
        public void ConstructorWithoutOptionsUsesDefaultOptions()
        {
            ServiceMessageContext messageContext = CreateMockContext();
            using var reader = XmlReader.Create(new StringReader("<Root xmlns=\"urn:test\"/>"));
            using var decoder = new XmlDecoder(reader, messageContext);

            Assert.That(decoder.Options, Is.SameAs(XmlDecoderOptions.Default));
            Assert.That(decoder.Options.TreatWhitespaceOnlyStringsAsEmpty, Is.False);
            Assert.That(decoder.Options.RequireCompleteValue, Is.False);
            Assert.That(decoder.Options.AllowOpaqueValues, Is.False);
        }

        [Test]
        public void StreamConstructorWithoutOptionsUsesDefaultOptions()
        {
            ServiceMessageContext messageContext = CreateMockContext();
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes("<Root xmlns=\"urn:test\"/>"));
            using var decoder = new XmlDecoder(stream, messageContext);

            Assert.That(decoder.Options, Is.SameAs(XmlDecoderOptions.Default));
        }

        [Test]
        public void ConstructorRejectsNullOptions()
        {
            ServiceMessageContext messageContext = CreateMockContext();
            using var reader = XmlReader.Create(new StringReader("<Root xmlns=\"urn:test\"/>"));

            Assert.Throws<ArgumentNullException>(() => _ = new XmlDecoder(reader, messageContext, null!));
        }

        [Test]
        public void OptionsArePassedThroughEveryConstructor()
        {
            ServiceMessageContext messageContext = CreateMockContext();
            var options = new XmlDecoderOptions { TreatWhitespaceOnlyStringsAsEmpty = true };
            const string xml = "<Root xmlns=\"urn:test\"><B> </B></Root>";
            var document = new XmlDocument { XmlResolver = null };
            using (var xmlReader = XmlReader.Create(new StringReader(xml), CoreUtils.DefaultXmlReaderSettings()))
            {
                document.Load(xmlReader);
            }

            using var fromStream = new XmlDecoder(
                new MemoryStream(Encoding.UTF8.GetBytes(xml)), messageContext, options);
            using var fromSystemElement = new XmlDecoder(document.DocumentElement!, messageContext, options);
            using var fromElement = new XmlDecoder(
                XmlElement.From(xml), messageContext, options);
            using var fromType = new XmlDecoder(
                null, XmlReader.Create(new StringReader(xml)), messageContext, options);

            Assert.That(fromStream.Options, Is.SameAs(options));
            Assert.That(fromSystemElement.Options, Is.SameAs(options));
            Assert.That(fromElement.Options, Is.SameAs(options));
            Assert.That(fromType.Options, Is.SameAs(options));
            Assert.That(fromType.ReadString("B"), Is.Empty);
        }

        [Test]
        public void OptionsWithExpressionLeavesOriginalUnchanged()
        {
            var options = new XmlDecoderOptions { TreatWhitespaceOnlyStringsAsEmpty = true };
            XmlDecoderOptions derived = options with { TreatWhitespaceOnlyStringsAsEmpty = false };

            Assert.That(options.TreatWhitespaceOnlyStringsAsEmpty, Is.True);
            Assert.That(derived.TreatWhitespaceOnlyStringsAsEmpty, Is.False);
            Assert.That(XmlDecoderOptions.Default.TreatWhitespaceOnlyStringsAsEmpty, Is.False);
            Assert.That(options, Is.EqualTo(new XmlDecoderOptions { TreatWhitespaceOnlyStringsAsEmpty = true }));
        }

#pragma warning disable CS0618 // Type or member is obsolete
        [Test]
        public void ObsoleteWhitespacePropertyCanBeSetBeforeReading()
        {
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = "<Root xmlns=\"urn:test\"><B> </B></Root>";
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext)
            {
                TreatWhitespaceOnlyStringsAsEmpty = true
            };

            Assert.That(decoder.Options.TreatWhitespaceOnlyStringsAsEmpty, Is.True);
            Assert.That(XmlDecoderOptions.Default.TreatWhitespaceOnlyStringsAsEmpty, Is.False);
            decoder.PushNamespace("urn:test");
            decoder.ReadStartElement();
            Assert.That(decoder.ReadString("B"), Is.Empty);
        }

        [Test]
        public void ObsoleteWhitespacePropertyCanBeSetOnAPositionedReader()
        {
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = "<Doc><Root xmlns=\"urn:test\"><B> </B></Root></Doc>";
            using var reader = XmlReader.Create(new StringReader(xml));
            Assert.That(reader.ReadToFollowing("Root", "urn:test"), Is.True);
            using var decoder = new XmlDecoder(reader, messageContext)
            {
                TreatWhitespaceOnlyStringsAsEmpty = true
            };

            decoder.PushNamespace("urn:test");
            decoder.ReadStartElement();
            Assert.That(decoder.ReadString("B"), Is.Empty);
        }

        [Test]
        public void ObsoleteWhitespacePropertyCanBeSetAfterTheTypeConstructor()
        {
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = "<Root xmlns=\"urn:test\"><B> </B></Root>";
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(null, reader, messageContext)
            {
                TreatWhitespaceOnlyStringsAsEmpty = true
            };

            Assert.That(decoder.ReadString("B"), Is.Empty);
        }

        [Test]
        public void ObsoleteWhitespacePropertyCannotChangeWhileDecoding()
        {
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = "<Root xmlns=\"urn:test\"><A> </A><B> </B></Root>";
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace("urn:test");
            decoder.ReadStartElement();
            Assert.That(decoder.ReadString("A"), Is.EqualTo(" "));

            Assert.Throws<InvalidOperationException>(() => decoder.TreatWhitespaceOnlyStringsAsEmpty = true);
            Assert.That(decoder.Options, Is.SameAs(XmlDecoderOptions.Default));
            Assert.That(decoder.ReadString("B"), Is.EqualTo(" "));
        }

        [Test]
        public void ObsoleteWhitespacePropertyCannotChangeOnSameNameSiblingWithoutLineInfo()
        {
            ServiceMessageContext messageContext = CreateMockContext();
            var document = new XmlDocument();
            document.PreserveWhitespace = true;
            using (var source = XmlReader.Create(
                new StringReader("<Root xmlns=\"urn:test\"><A> </A><A> </A></Root>"),
                CoreUtils.DefaultXmlReaderSettings()))
            {
                document.Load(source);
            }
            // XmlNodeReader has no line information, and after the first <A> it
            // stands on a sibling with the same name, depth and node type.
            using var reader = new XmlNodeReader(document);
            reader.MoveToContent();
            reader.Read();
            Assert.That(reader.LocalName, Is.EqualTo("A"));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace("urn:test");
            Assert.That(decoder.ReadString("A"), Is.EqualTo(" "));
            Assert.That(reader.LocalName, Is.EqualTo("A"));

            Assert.Throws<InvalidOperationException>(() => decoder.TreatWhitespaceOnlyStringsAsEmpty = true);
            Assert.That(decoder.ReadString("A"), Is.EqualTo(" "));
        }
#pragma warning restore CS0618 // Type or member is obsolete

        [Test]
        public void ReadFieldRejectsNilElementWithContent()
        {
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml =
                "<Root xmlns=\"urn:test\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\">" +
                "<A xsi:nil=\"true\">5</A><B>7</B></Root>";
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace("urn:test");
            decoder.ReadStartElement();

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => decoder.ReadInt32("A"));
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadDecodingError));
        }

        [Test]
        public void ReadFieldAcceptsNilElementWithWhitespaceOnly()
        {
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml =
                "<Root xmlns=\"urn:test\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\">" +
                "<A xsi:nil=\"true\">\n  </A><B>7</B></Root>";
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace("urn:test");
            decoder.ReadStartElement();

            Assert.That(decoder.ReadString("A"), Is.Null);
            Assert.That(decoder.ReadInt32("B"), Is.EqualTo(7));
        }

        [Test]
        public void ReadExtensionObjectWhenFieldMissingReturnsNull()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = "<Root xmlns=\"http://opcfoundation.org/UA/2008/02/Types.xsd\"/>";
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace(Namespaces.OpcUaXsd);

            // Act
            ExtensionObject result = decoder.ReadExtensionObject("ExtensionObject");

            // Assert
            Assert.That(result.IsNull, Is.True);
        }

        [Test]
        public void ReadExtensionObjectWithoutBodyReturnsTypeId()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <ExtensionObject xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <TypeId>
                    <Identifier>i=1</Identifier>
                </TypeId>
            </ExtensionObject>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace(Namespaces.OpcUaXsd);

            // Act
            ExtensionObject result = decoder.ReadExtensionObject("ExtensionObject");

            // Assert
            Assert.That(result.TypeId, Is.EqualTo(new ExpandedNodeId(new NodeId(1u))));
        }

        [Test]
        public void ReadExtensionObjectSetsTypeIdFromEncodeableBody()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            messageContext.Factory.AddEncodeableType(typeof(TestEncodeableWithTypeId));
            const string xml = """
            <ExtensionObject xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <TypeId>
                    <Identifier>i=12345</Identifier>
                </TypeId>
                <Body>
                    <TestEncodeableWithTypeId xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd" />
                </Body>
            </ExtensionObject>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace(Namespaces.OpcUaXsd);

            // Act
            ExtensionObject result = decoder.ReadExtensionObject("ExtensionObject");

            // Assert
            Assert.That(result.TypeId, Is.EqualTo(new ExpandedNodeId(12345, 0)));
        }

        [Test]
        public void VariantFromXmlWithoutTypeIdResolvesEncodeableByXmlName()
        {
            ServiceMessageContext messageContext = CreateMockContext();
            var xmlName = new XmlQualifiedName(
                "TestEncodeableWithXmlEncodingId",
                "urn:opcfoundation.org:tests");
            var encodeableType = new Mock<IEncodeableType>();
            encodeableType.SetupGet(type => type.Type)
                .Returns(typeof(TestEncodeableWithXmlEncodingId));
            encodeableType.SetupGet(type => type.XmlName).Returns(xmlName);
            encodeableType.Setup(type => type.CreateInstance())
                .Returns(new TestEncodeableWithXmlEncodingId());
            messageContext.Factory.Builder
                .AddEncodeableType(encodeableType.Object)
                .Commit();
            Assert.That(
                messageContext.Factory.TryGetType(xmlName, out IType? registeredType),
                Is.True);
            Assert.That(registeredType, Is.InstanceOf<IEncodeableType>());
            const string xml = """
                <ExtensionObject xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                    <Body>
                        <TestEncodeableWithXmlEncodingId xmlns="urn:opcfoundation.org:tests">
                            <Value>99</Value>
                        </TestEncodeableWithXmlEncodingId>
                    </Body>
                </ExtensionObject>
                """;
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml));

            Variant variant = Variant.FromXml(stream, messageContext);
            ExtensionObject result = variant.GetExtensionObject();

            Assert.Multiple(() =>
            {
                Assert.That(
                    result.TypeId,
                    Is.EqualTo(new ExpandedNodeId(12347, "urn:opcfoundation.org:tests")));
                Assert.That(
                    result.TryGetValue(out TestEncodeableWithXmlEncodingId? encodeable),
                    Is.True);
                Assert.That(encodeable!.Value, Is.EqualTo(99));
            });
        }

        [Test]
        public void VariantFromXmlWithoutTypeIdPreservesUnknownBodyAsXml()
        {
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
                <ExtensionObject xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                    <Body>
                        <UnknownStructure xmlns="urn:opcfoundation.org:tests">
                            <Value>99</Value>
                        </UnknownStructure>
                    </Body>
                </ExtensionObject>
                """;
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml));

            Variant variant = Variant.FromXml(stream, messageContext);
            ExtensionObject result = variant.GetExtensionObject();

            Assert.Multiple(() =>
            {
                Assert.That(result.TypeId.IsNull, Is.True);
                Assert.That(result.TryGetAsXml(out XmlElement body), Is.True);
                Assert.That(body.OuterXml, Does.Contain("UnknownStructure"));
                Assert.That(
                    body.OuterXml,
                    Does.Contain("xmlns=\"urn:opcfoundation.org:tests\""));
            });
        }

        [Test]
        public void ReadEncodeableReturnsDecodedValue()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <TestEncodeableWithData xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <Value>42</Value>
            </TestEncodeableWithData>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace(Namespaces.OpcUaXsd);

            // Act
            TestEncodeableWithData result = decoder.ReadEncodeable<TestEncodeableWithData>("TestEncodeableWithData");

            // Assert
            Assert.That(result.Value, Is.EqualTo(42));
        }

        [Test]
        public void ReadEncodeableWithTypeIdReturnsDecodedValue()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            messageContext.Factory.AddEncodeableType(typeof(TestEncodeableWithData));
            const string xml = """
            <TestEncodeableWithData xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <Value>99</Value>
            </TestEncodeableWithData>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace(Namespaces.OpcUaXsd);

            // Act
            TestEncodeableWithData result = decoder.ReadEncodeable<TestEncodeableWithData>(
                "TestEncodeableWithData",
                new ExpandedNodeId(99999, 0));

            // Assert
            Assert.That(result.Value, Is.EqualTo(99));
        }

        [Test]
        public void ReadEncodeableWithTypeIdThrowsWhenFactoryMissing()
        {
            // Arrange
            var mockFactory = new Mock<IEncodeableFactory>();
            IEncodeableType? type = null;
            mockFactory.Setup(f => f.TryGetEncodeableType(It.IsAny<ExpandedNodeId>(), out type!))
                .Returns(false);
            ITelemetryContext telemetryContext = NUnitTelemetryContext.Create();
            var messageContext = new ServiceMessageContext(telemetryContext, mockFactory.Object);
            const string xml = """
            <TestEncodeableWithData xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <Value>1</Value>
            </TestEncodeableWithData>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace(Namespaces.OpcUaXsd);

            // Act & Assert
            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => decoder.ReadEncodeable<TestEncodeableWithData>(
                    "TestEncodeableWithData",
                    new ExpandedNodeId(99999, 0)));
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadDecodingError));
        }

        [Test]
        public void ReadEncodeableArrayReturnsDecodedValues()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <ListOfTestEncodeableWithData xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <TestEncodeableWithData>
                    <Value>1</Value>
                </TestEncodeableWithData>
                <TestEncodeableWithData>
                    <Value>2</Value>
                </TestEncodeableWithData>
            </ListOfTestEncodeableWithData>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace(Namespaces.OpcUaXsd);

            // Act
            ArrayOf<TestEncodeableWithData> result = decoder.ReadEncodeableArray<TestEncodeableWithData>(
                "ListOfTestEncodeableWithData");

            // Assert
            Assert.That(result.Count, Is.EqualTo(2));
            Assert.That(result[0].Value, Is.EqualTo(1));
            Assert.That(result[1].Value, Is.EqualTo(2));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ReadEncodeableArrayWithTypeIdReturnsDecodedValues(bool useInterfaceType)
        {
            // Arrange
            var encodeableType = new Mock<IEncodeableType>();
            encodeableType.SetupGet(type => type.XmlName)
                .Returns(new XmlQualifiedName(nameof(TestEncodeableWithData), Namespaces.OpcUaXsd));
            encodeableType.Setup(type => type.CreateInstance()).Returns(() => new TestEncodeableWithData());
            IEncodeableType registeredType = encodeableType.Object;
            var factory = new Mock<IEncodeableFactory>();
            factory.Setup(value => value.TryGetEncodeableType(new ExpandedNodeId(99999, 0), out registeredType!))
                .Returns(true);
            var messageContext = new ServiceMessageContext(NUnitTelemetryContext.Create(), factory.Object);
            const string xml = """
            <ListOfTestEncodeableWithData xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <TestEncodeableWithData>
                    <Value>3</Value>
                </TestEncodeableWithData>
                <TestEncodeableWithData>
                    <Value>4</Value>
                </TestEncodeableWithData>
            </ListOfTestEncodeableWithData>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace(Namespaces.OpcUaXsd);

            // Act
            ArrayOf<TestEncodeableWithData> result = useInterfaceType
                ? decoder.ReadEncodeableArray<IEncodeable>(
                    "ListOfTestEncodeableWithData", new ExpandedNodeId(99999, 0))
                    .ConvertAll(value => (TestEncodeableWithData)value)
                : decoder.ReadEncodeableArray<TestEncodeableWithData>(
                    "ListOfTestEncodeableWithData", new ExpandedNodeId(99999, 0));

            // Assert
            Assert.That(result.Count, Is.EqualTo(2));
            Assert.That(result[0].Value, Is.EqualTo(3));
            Assert.That(result[1].Value, Is.EqualTo(4));
            encodeableType.Verify(type => type.CreateInstance(), Times.Exactly(2));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ReadRegisteredCoreEncodeableArrayUsesXsdNamespace(bool useParser)
        {
            ServiceMessageContext context = ServiceMessageContext.Create(NUnitTelemetryContext.Create());
            var value = new BuildInfo { ProductName = "XML array regression" };
            using var encoder = new XmlEncoder(context);
            encoder.PushNamespace(Namespaces.OpcUaXsd);
            encoder.WriteEncodeableArray("Items", new IEncodeable[] { value }.ToArrayOf(), value.TypeId);
            string xml = encoder.CloseAndReturnText()!;
            using var reader = XmlReader.Create(new StringReader(xml!));
            using IDecoder decoder = useParser ? new XmlParser(xml, context) : new XmlDecoder(reader, context);
            decoder.PushNamespace(Namespaces.OpcUaXsd);

            ArrayOf<IEncodeable> result = decoder.ReadEncodeableArray<IEncodeable>("Items", value.TypeId);

            Assert.That(result.Count, Is.EqualTo(1));
            Assert.That(result[0], Is.TypeOf<BuildInfo>());
            Assert.That(((BuildInfo)result[0]).ProductName, Is.EqualTo(value.ProductName));
        }

        [Test]
        public void ReadEncodeableArrayThrowsWhenMaxArrayLengthExceeded()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            messageContext.MaxArrayLength = 1;
            const string xml = """
            <ListOfTestEncodeableWithData xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <TestEncodeableWithData>
                    <Value>1</Value>
                </TestEncodeableWithData>
                <TestEncodeableWithData>
                    <Value>2</Value>
                </TestEncodeableWithData>
            </ListOfTestEncodeableWithData>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace(Namespaces.OpcUaXsd);

            // Act & Assert
            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => decoder.ReadEncodeableArray<TestEncodeableWithData>("ListOfTestEncodeableWithData"));
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
        }

        [Test]
        public void ReadDiagnosticInfoReturnsSymbolicId()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <DiagnosticInfo xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <SymbolicId>42</SymbolicId>
            </DiagnosticInfo>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace(Namespaces.OpcUaXsd);

            // Act
            DiagnosticInfo result = decoder.ReadDiagnosticInfo("DiagnosticInfo")!;

            // Assert
            Assert.That(result!.SymbolicId, Is.EqualTo(42));
        }

        [Test]
        public void ReadDiagnosticInfoReturnsNullForEmptyElement()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <DiagnosticInfo xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd" />
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace(Namespaces.OpcUaXsd);

            // Act
            DiagnosticInfo? result = decoder.ReadDiagnosticInfo("DiagnosticInfo");

            // Assert
            Assert.That(result, Is.Null);
        }

        [Test]
        public void ReadDiagnosticInfoThrowsWhenInnerDepthExceeded()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            string xml = CreateDiagnosticInfoWithDepth(DiagnosticInfo.MaxInnerDepth + 1);
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace(Namespaces.OpcUaXsd);

            // Act
            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => decoder.ReadDiagnosticInfo("DiagnosticInfo"));

            // Assert
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
        }

        [Test]
        public void ReadDiagnosticInfoArrayReturnsCount()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <ListOfDiagnosticInfo xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <DiagnosticInfo>
                    <SymbolicId>1</SymbolicId>
                </DiagnosticInfo>
                <DiagnosticInfo>
                    <SymbolicId>2</SymbolicId>
                </DiagnosticInfo>
            </ListOfDiagnosticInfo>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace(Namespaces.OpcUaXsd);

            // Act
            ArrayOf<DiagnosticInfo?> result = decoder.ReadDiagnosticInfoArray("ListOfDiagnosticInfo");

            // Assert
            Assert.That(result.Count, Is.EqualTo(2));
        }

        [Test]
        public void ReadDiagnosticInfoArrayThrowsWhenMaxArrayLengthExceeded()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            messageContext.MaxArrayLength = 1;
            const string xml = """
            <ListOfDiagnosticInfo xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <DiagnosticInfo>
                    <SymbolicId>1</SymbolicId>
                </DiagnosticInfo>
                <DiagnosticInfo>
                    <SymbolicId>2</SymbolicId>
                </DiagnosticInfo>
            </ListOfDiagnosticInfo>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace(Namespaces.OpcUaXsd);

            // Act
            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => decoder.ReadDiagnosticInfoArray("ListOfDiagnosticInfo"));

            // Assert
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
        }

        [Test]
        public void ReadEncodingMaskReturnsValue()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <EncodingMask xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">5</EncodingMask>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace(Namespaces.OpcUaXsd);

            // Act
            uint result = decoder.ReadEncodingMask(null!);

            // Assert
            Assert.That(result, Is.EqualTo(5u));
        }

        [Test]
        public void ReadEncodingMaskReturnsZeroWhenMissing()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <Root xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd" />
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace(Namespaces.OpcUaXsd);

            // Act
            uint result = decoder.ReadEncodingMask(null!);

            // Assert
            Assert.That(result, Is.Zero);
        }

        [Test]
        public void ReadSwitchFieldReturnsValue()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <SwitchField xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">7</SwitchField>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace(Namespaces.OpcUaXsd);

            // Act
            uint result = decoder.ReadSwitchField(null!, out _);

            // Assert
            Assert.That(result, Is.EqualTo(7u));
        }

        [Test]
        public void ReadSwitchFieldSetsNullFieldName()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <SwitchField xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">1</SwitchField>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace(Namespaces.OpcUaXsd);

            // Act
            decoder.ReadSwitchField(null!, out string? fieldName);

            // Assert
            Assert.That(fieldName, Is.Null);
        }

        [Test]
        public void ReadEnumeratedReturnsEnumValue()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <TestEnum xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">Value1</TestEnum>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace(Namespaces.OpcUaXsd);

            // Act
            TestEnum result = decoder.ReadEnumerated<TestEnum>("TestEnum");

            // Assert
            Assert.That(result, Is.EqualTo(TestEnum.Value1));
        }

        [Test]
        public void ReadEnumeratedReturnsNumericValueWhenSuffixed()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <TestEnum xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">Value_2</TestEnum>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace(Namespaces.OpcUaXsd);

            // Act
            TestEnum result = decoder.ReadEnumerated<TestEnum>("TestEnum");

            // Assert
            Assert.That(result, Is.EqualTo(TestEnum.Value2));
        }

        [Test]
        public void ReadEnumeratedThrowsWhenInvalid()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <TestEnum xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">Invalid</TestEnum>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace(Namespaces.OpcUaXsd);

            // Act
            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => decoder.ReadEnumerated<TestEnum>("TestEnum"));

            // Assert
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadDecodingError));
        }

        [Test]
        public void ReadEnumeratedArrayReturnsCount()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <ListOfTestEnum xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <TestEnum>Value1</TestEnum>
                <TestEnum>Value2</TestEnum>
            </ListOfTestEnum>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace(Namespaces.OpcUaXsd);

            // Act
            ArrayOf<TestEnum> result = decoder.ReadEnumeratedArray<TestEnum>("ListOfTestEnum");

            // Assert
            Assert.That(result.Count, Is.EqualTo(2));
        }

        [Test]
        public void ReadEnumeratedArrayThrowsWhenMaxArrayLengthExceeded()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            messageContext.MaxArrayLength = 1;
            const string xml = """
            <ListOfTestEnum xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <TestEnum>Value1</TestEnum>
                <TestEnum>Value2</TestEnum>
            </ListOfTestEnum>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace(Namespaces.OpcUaXsd);

            // Act
            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => decoder.ReadEnumeratedArray<TestEnum>("ListOfTestEnum"));

            // Assert
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
        }

        [Test]
        public void ReadEnumeratedArrayThrowsWhenNoElementsPresent()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <ListOfTestEnum xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <![CDATA[]]>
            </ListOfTestEnum>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.PushNamespace(Namespaces.OpcUaXsd);

            // Act
            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => decoder.ReadEnumeratedArray("ListOfTestEnum"));

            // Assert
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadDecodingError));
        }

        [Test]
        public void DecodeMessageReturnsDecodedValue()
        {
            // Arrange
            var mockFactory = new Mock<IEncodeableFactory>();
            var encodeableType = new Mock<IEncodeableType>();
            encodeableType.SetupGet(x => x.Type).Returns(typeof(TestEncodeableWithData));
            encodeableType.SetupGet(x => x.XmlName)
                .Returns(new XmlQualifiedName("TestEncodeableWithData", Namespaces.OpcUaXsd));
            encodeableType.Setup(x => x.CreateInstance()).Returns(new TestEncodeableWithData());
            IType type = encodeableType.Object;
            mockFactory.Setup(f => f.TryGetType(It.IsAny<XmlQualifiedName>(), out type!))
                .Returns(true);
            ITelemetryContext telemetryContext = NUnitTelemetryContext.Create();
            var messageContext = new ServiceMessageContext(telemetryContext, mockFactory.Object);
            const string xml = """
            <TestEncodeableWithData xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <Value>5</Value>
            </TestEncodeableWithData>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act
            TestEncodeableWithData result = decoder.DecodeMessage<TestEncodeableWithData>();

            // Assert
            Assert.That(result.Value, Is.EqualTo(5));
        }

        [Test]
        public void DecodeMessageThrowsWhenTypeUnknown()
        {
            // Arrange
            var mockFactory = new Mock<IEncodeableFactory>();
            IType? type = null;
            mockFactory.Setup(f => f.TryGetType(It.IsAny<XmlQualifiedName>(), out type!))
                .Returns(false);
            ITelemetryContext telemetryContext = NUnitTelemetryContext.Create();
            var messageContext = new ServiceMessageContext(telemetryContext, mockFactory.Object);
            const string xml = """
            <TestEncodeableWithData xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <Value>1</Value>
            </TestEncodeableWithData>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);

            // Act
            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => decoder.DecodeMessage<TestEncodeableWithData>());

            // Assert
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadDecodingError));
        }

        [Test]
        public void ReadQualifiedNameAppliesNamespaceMapping()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            var streamNamespaces = new NamespaceTable();
            streamNamespaces.Append("urn:stream0");
            streamNamespaces.Append("urn:stream1");
            var contextNamespaces = new NamespaceTable();
            contextNamespaces.Append("urn:context");
            contextNamespaces.Append("urn:stream0");
            contextNamespaces.Append("urn:stream1");
            messageContext.NamespaceUris = contextNamespaces;
            const string xml = """
            <QualifiedName xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <NamespaceIndex>1</NamespaceIndex>
                <Name>Test</Name>
            </QualifiedName>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.SetMappingTables(streamNamespaces, null);
            decoder.PushNamespace(Namespaces.OpcUaXsd);

            // Act
            QualifiedName result = decoder.ReadQualifiedName("QualifiedName");

            // Assert
            Assert.That(result.NamespaceIndex, Is.EqualTo(2));
        }

        [Test]
        public void ReadNodeIdAppliesNamespaceMapping()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            var streamNamespaces = new NamespaceTable();
            streamNamespaces.Append("urn:stream0");
            streamNamespaces.Append("urn:stream1");
            var contextNamespaces = new NamespaceTable();
            contextNamespaces.Append("urn:context");
            contextNamespaces.Append("urn:stream0");
            contextNamespaces.Append("urn:stream1");
            messageContext.NamespaceUris = contextNamespaces;
            const string xml = """
            <NodeId xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <Identifier>ns=1;i=1</Identifier>
            </NodeId>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.SetMappingTables(streamNamespaces, null);
            decoder.PushNamespace(Namespaces.OpcUaXsd);

            // Act
            NodeId result = decoder.ReadNodeId("NodeId");

            // Assert
            Assert.That(result.NamespaceIndex, Is.EqualTo(2));
        }

        [Test]
        public void ReadExpandedNodeIdAppliesNamespaceMapping()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            var streamNamespaces = new NamespaceTable();
            streamNamespaces.Append("urn:stream0");
            streamNamespaces.Append("urn:stream1");
            var contextNamespaces = new NamespaceTable();
            contextNamespaces.Append("urn:context");
            contextNamespaces.Append("urn:stream0");
            contextNamespaces.Append("urn:stream1");
            messageContext.NamespaceUris = contextNamespaces;
            const string xml = """
            <ExpandedNodeId xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <Identifier>ns=1;i=1</Identifier>
            </ExpandedNodeId>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.SetMappingTables(streamNamespaces, null);
            decoder.PushNamespace(Namespaces.OpcUaXsd);

            // Act
            ExpandedNodeId result = decoder.ReadExpandedNodeId("ExpandedNodeId");

            // Assert
            Assert.That(result.NamespaceIndex, Is.EqualTo(2));
        }

        [Test]
        public void ReadExpandedNodeIdAppliesServerMapping()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            var streamServers = new StringTable();
            streamServers.Append("urn:server1");
            var contextServers = new StringTable();
            contextServers.Append("urn:server0");
            contextServers.Append("urn:server1");
            messageContext.ServerUris = contextServers;
            const string xml = """
            <ExpandedNodeId xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <Identifier>svr=0;ns=0;i=1</Identifier>
            </ExpandedNodeId>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            decoder.SetMappingTables(null, streamServers);
            decoder.PushNamespace(Namespaces.OpcUaXsd);

            // Act
            ExpandedNodeId result = decoder.ReadExpandedNodeId("ExpandedNodeId");

            // Assert
            Assert.That(result.ServerIndex, Is.EqualTo(1u));
        }

        [Test]
        public void ReadExtensionObjectBodyInvalidXmlThrowsServiceResultException()
        {
            // Arrange
            var mockFactory = new Mock<IEncodeableFactory>();
            ITelemetryContext telemetryContext = NUnitTelemetryContext.Create();
            var messageContext = new ServiceMessageContext(telemetryContext, mockFactory.Object);
            var encodeableType = new Mock<IEncodeableType>();
            encodeableType.SetupGet(x => x.Type).Returns((Type)null!);
            IEncodeableType type = encodeableType.Object;
            mockFactory.Setup(f => f.TryGetEncodeableType(It.IsAny<ExpandedNodeId>(), out type!))
                .Returns(false);
            const string xml = """
            <InvalidXml>
                <Unclosed>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            var typeId = new ExpandedNodeId(999);

            // Act & Assert
            ServiceResultException ex = Assert.Throws<ServiceResultException>(() => decoder.ReadExtensionObjectBody(typeId));
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadDecodingError));
        }

        [Test]
        public void ReadExtensionObjectBodyEmptyXmlReturnsXmlElement()
        {
            // Arrange
            var mockFactory = new Mock<IEncodeableFactory>();
            ITelemetryContext telemetryContext = NUnitTelemetryContext.Create();
            var messageContext = new ServiceMessageContext(telemetryContext, mockFactory.Object);

            var encodeableType = new Mock<IEncodeableType>();
            encodeableType.SetupGet(x => x.Type).Returns((Type)null!);
            IEncodeableType type = encodeableType.Object;
            mockFactory.Setup(f => f.TryGetEncodeableType(It.IsAny<ExpandedNodeId>(), out type!))
                .Returns(false);

            const string xml = """
            <Empty xmlns="http://test.namespace" />
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            using var decoder = new XmlDecoder(reader, messageContext);
            var typeId = new ExpandedNodeId(999);

            // Act
            ExtensionObject result = decoder.ReadExtensionObjectBody(typeId);

            // Assert
            Assert.That(result.TryGetAsXml(out XmlElement xmlElement), Is.True);
            Assert.That(xmlElement.OuterXml, Is.EqualTo(xml));
        }

        [Test]
        public void DisposeClosesReader()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = "<Root></Root>";
            using var reader = XmlReader.Create(new StringReader(xml));
            var decoder = new XmlDecoder(reader, messageContext);

            // Act
            decoder.Dispose();

            // Assert
            Assert.That(reader.ReadState, Is.EqualTo(ReadState.Closed));
        }

        [Test]
        public void DisposeCanBeCalledMultipleTimes()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = "<Root></Root>";
            using var reader = XmlReader.Create(new StringReader(xml));
            var decoder = new XmlDecoder(reader, messageContext);

            // Act
            decoder.Dispose();
            decoder.Dispose();

            // Assert
            Assert.That(reader.ReadState, Is.EqualTo(ReadState.Closed));
        }

        [Test]
        public void DisposeNullReaderDoesNotThrow()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            using var decoder = new XmlDecoder((XmlReader)null!, messageContext);

            // Act & Assert
            Assert.DoesNotThrow(decoder.Dispose);
        }

        [Test]
        public void DisposeAfterReadingCompletes()
        {
            // Arrange
            ServiceMessageContext messageContext = CreateMockContext();
            const string xml = """
            <Root xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
                <Value>Test</Value>
            </Root>
            """;
            using var reader = XmlReader.Create(new StringReader(xml));
            var decoder = new XmlDecoder(reader, messageContext);
            reader.Read();

            // Act
            decoder.Dispose();

            // Assert
            Assert.That(reader.ReadState, Is.EqualTo(ReadState.Closed));
        }

        [DataContract(Name = "TestEncodeable", Namespace = Namespaces.OpcUaXsd)]
        private sealed class TestEncodeable : IEncodeable
        {
            public ExpandedNodeId TypeId => ExpandedNodeId.Null;
            public ExpandedNodeId BinaryEncodingId => ExpandedNodeId.Null;
            public ExpandedNodeId XmlEncodingId => ExpandedNodeId.Null;

            public void Encode(IEncoder encoder)
            {
            }

            public void Decode(IDecoder decoder)
            {
            }

            public bool IsEqual(IEncodeable? encodeable)
            {
                return false;
            }

            public object Clone()
            {
                return new TestEncodeable();
            }
        }

        [DataContract(Name = "TestEncodeableWithTypeId", Namespace = Namespaces.OpcUaXsd)]
        private sealed class TestEncodeableWithTypeId : IEncodeable
        {
            public ExpandedNodeId TypeId => new(12345, 0);
            public ExpandedNodeId BinaryEncodingId => ExpandedNodeId.Null;
            public ExpandedNodeId XmlEncodingId => ExpandedNodeId.Null;

            public void Encode(IEncoder encoder)
            {
            }

            public void Decode(IDecoder decoder)
            {
            }

            public bool IsEqual(IEncodeable? encodeable)
            {
                return encodeable is TestEncodeableWithTypeId;
            }

            public object Clone()
            {
                return new TestEncodeableWithTypeId();
            }
        }

        [DataContract(Name = "TestEncodeableThatThrows", Namespace = Namespaces.OpcUaXsd)]
        private sealed class TestEncodeableThatThrows : IEncodeable
        {
            public ExpandedNodeId TypeId => new(99998, 0);
            public ExpandedNodeId BinaryEncodingId => ExpandedNodeId.Null;
            public ExpandedNodeId XmlEncodingId => ExpandedNodeId.Null;

            public void Encode(IEncoder encoder)
            {
            }

            public void Decode(IDecoder decoder)
            {
                throw new InvalidOperationException("Decode failed.");
            }

            public bool IsEqual(IEncodeable? encodeable)
            {
                return encodeable is TestEncodeableThatThrows;
            }

            public object Clone()
            {
                return new TestEncodeableThatThrows();
            }
        }

        [DataContract(Name = "TestEncodeableWithData", Namespace = Namespaces.OpcUaXsd)]
        private sealed class TestEncodeableWithData : IEncodeable
        {
            public ExpandedNodeId TypeId => new(99999, 0);
            public ExpandedNodeId BinaryEncodingId => ExpandedNodeId.Null;
            public ExpandedNodeId XmlEncodingId => ExpandedNodeId.Null;

            public int Value { get; private set; }

            public void Encode(IEncoder encoder)
            {
                encoder.WriteInt32("Value", Value);
            }

            public void Decode(IDecoder decoder)
            {
                Value = decoder.ReadInt32("Value");
            }

            public bool IsEqual(IEncodeable? encodeable)
            {
                return encodeable is TestEncodeableWithData other && other.Value == Value;
            }

            public object Clone()
            {
                return new TestEncodeableWithData { Value = Value };
            }
        }

        [DataContract(
            Name = "TestEncodeableWithXmlEncodingId",
            Namespace = "urn:opcfoundation.org:tests")]
        private sealed class TestEncodeableWithXmlEncodingId : IEncodeable
        {
            public ExpandedNodeId TypeId =>
                new(12345, "urn:opcfoundation.org:tests");

            public ExpandedNodeId BinaryEncodingId =>
                new(12346, "urn:opcfoundation.org:tests");

            public ExpandedNodeId XmlEncodingId =>
                new(12347, "urn:opcfoundation.org:tests");

            public int Value { get; private set; }

            public void Encode(IEncoder encoder)
            {
                encoder.WriteInt32("Value", Value);
            }

            public void Decode(IDecoder decoder)
            {
                Value = decoder.ReadInt32("Value");
            }

            public bool IsEqual(IEncodeable? encodeable)
            {
                return encodeable is TestEncodeableWithXmlEncodingId other &&
                    other.Value == Value;
            }

            public object Clone()
            {
                return new TestEncodeableWithXmlEncodingId { Value = Value };
            }
        }

        [Test]
        public void ReadStringWithInterleavedCommentsEnforcesMaxStringLengthExactBoundary()
        {
            ServiceMessageContext context = CreateMockContext();
            context.MaxStringLength = 10;

            string atLimitBody = string.Concat(Enumerable.Repeat(" <!--c-->", 10));
            string atLimitXml = $"<Root><Value>{atLimitBody}</Value></Root>";
            using (var reader = XmlReader.Create(new StringReader(atLimitXml), CoreUtils.DefaultXmlReaderSettings()))
            using (var decoder = new XmlDecoder(null, reader, context))
            {
                string? result = decoder.ReadString("Value");
                Assert.That(result, Is.EqualTo(new string(' ', 10)));
            }

            // Exact limit + 1 must trip inside the whitespace loop before reaching EndElement.
            string overLimitBody = string.Concat(Enumerable.Repeat(" <!--c-->", 11));
            string overLimitXml = $"<Root><Value>{overLimitBody}</Value></Root>";
            using (var reader = XmlReader.Create(new StringReader(overLimitXml), CoreUtils.DefaultXmlReaderSettings()))
            using (var decoder = new XmlDecoder(null, reader, context))
            {
                ServiceResultException? ex = Assert.Throws<ServiceResultException>(() => decoder.ReadString("Value"));
                Assert.That(ex!.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
                Assert.That(reader.NodeType, Is.EqualTo(XmlNodeType.Whitespace));
            }
        }

        [Test]
        public void ReadStringWithLeadingInterleavedCommentsPreservesWhitespaceAndText()
        {
            ServiceMessageContext context = CreateMockContext();
            context.MaxStringLength = 10;
            const string xml = "<Root><Value> <!--c--> <!--c-->abc</Value></Root>";

            using var reader = XmlReader.Create(new StringReader(xml), CoreUtils.DefaultXmlReaderSettings());
            using var decoder = new XmlDecoder(null, reader, context);
            string? result = decoder.ReadString("Value");

            Assert.That(result, Is.EqualTo("  abc"));
        }

        [Test]
        public void ReadStringWithInterleavedCommentsHandlesUnlimitedCombinedAndWhitespaceOnlyOptions()
        {
            // MaxStringLength = 0 (unlimited) still builds multi-node whitespace correctly.
            ServiceMessageContext unlimitedContext = CreateMockContext();
            unlimitedContext.MaxStringLength = 0;
            string unlimitedXml = $"<Root><Value>{string.Concat(Enumerable.Repeat(" <!--c-->", 12))}</Value></Root>";
            using (var reader = XmlReader.Create(new StringReader(unlimitedXml), CoreUtils.DefaultXmlReaderSettings()))
            using (var decoder = new XmlDecoder(null, reader, unlimitedContext))
            {
                Assert.That(decoder.ReadString("Value"), Is.EqualTo(new string(' ', 12)));
            }

            // Leading whitespace across comments plus trailing text exceeding MaxStringLength.
            ServiceMessageContext combinedContext = CreateMockContext();
            combinedContext.MaxStringLength = 5;
            const string combinedXml = "<Root><Value> <!--c--> <!--c-->abcd</Value></Root>";
            using (var reader = XmlReader.Create(new StringReader(combinedXml), CoreUtils.DefaultXmlReaderSettings()))
            using (var decoder = new XmlDecoder(null, reader, combinedContext))
            {
                ServiceResultException? ex = Assert.Throws<ServiceResultException>(() => decoder.ReadString("Value"));
                Assert.That(ex!.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
            }

            // TreatWhitespaceOnlyStringsAsEmpty still rejects oversized whitespace inside the loop.
            ServiceMessageContext emptyModeContext = CreateMockContext();
            emptyModeContext.MaxStringLength = 5;
            var options = new XmlDecoderOptions { TreatWhitespaceOnlyStringsAsEmpty = true };
            string oversizedXml = $"<Root><Value>{string.Concat(Enumerable.Repeat(" <!--c-->", 6))}</Value></Root>";
            using (var reader = XmlReader.Create(new StringReader(oversizedXml), CoreUtils.DefaultXmlReaderSettings()))
            using (var decoder = new XmlDecoder(null, reader, emptyModeContext, options))
            {
                ServiceResultException? ex = Assert.Throws<ServiceResultException>(() => decoder.ReadString("Value"));
                Assert.That(ex!.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
            }
        }

        [Test]
        public void ReadStringWithManyInterleavedWhitespaceCommentsAvoidsQuadraticAllocation()
        {
            ServiceMessageContext context = CreateMockContext();
            context.MaxStringLength = 65535;
            string payload = string.Concat(Enumerable.Repeat(" <!--c-->", 8000));
            string xml = $"<Root><Value>{payload}</Value></Root>";

            using var reader = XmlReader.Create(new StringReader(xml), CoreUtils.DefaultXmlReaderSettings());
            using var decoder = new XmlDecoder(null, reader, context);
#if NETCOREAPP
            // Allocation assertion runs on .NET Core+; net48 covers functional correctness.
            long before = GC.GetAllocatedBytesForCurrentThread();
#endif
            string? result = decoder.ReadString("Value");
#if NETCOREAPP
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
#endif

            Assert.That(result, Is.EqualTo(new string(' ', 8000)));
#if NETCOREAPP
            Assert.That(allocated, Is.LessThan(4 * 1024 * 1024));
#endif
        }

        private static ServiceMessageContext CreateMockContext()
        {
            ITelemetryContext telemetryContext = NUnitTelemetryContext.Create();
            return ServiceMessageContext.CreateEmpty(telemetryContext);
        }

        private static string CreateNestedXml(int depth)
        {
            var builder = new StringBuilder(depth * 7);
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

        private static string CreateDiagnosticInfoWithDepth(int depth)
        {
            string xml = "<DiagnosticInfo xmlns=\"http://opcfoundation.org/UA/2008/02/Types.xsd\">";
            for (int i = 0; i < depth; i++)
            {
                xml += "<InnerDiagnosticInfo>";
            }

            xml += "<SymbolicId>1</SymbolicId>";

            for (int i = 0; i < depth; i++)
            {
                xml += "</InnerDiagnosticInfo>";
            }

            xml += "</DiagnosticInfo>";
            return xml;
        }

        [DataContract(Name = "TestEnum", Namespace = Namespaces.OpcUaXsd)]
        private enum TestEnum
        {
            Value0 = 0,
            Value1 = 1,
            Value2 = 2
        }

        private static readonly bool[] s_expectedBoolArray = [true, false, true];
        private static readonly int[] s_expectedInt32Array = [1, 2, 3];
        private static readonly string[] s_expectedStringArray = ["First", "Second", "Third"];
        private static readonly byte[] s_expectedByteArray = [1, 2, 3, 4];
    }
}
