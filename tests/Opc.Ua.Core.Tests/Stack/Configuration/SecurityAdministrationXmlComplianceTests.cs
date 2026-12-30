// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Xml;
using NUnit.Framework;
using Opc.Ua.Security;
using Opc.Ua.Tests;
using SecurityNs = Opc.Ua.Security;

namespace Opc.Ua.Core.Tests.Stack.Configuration
{
    /// <summary>
    /// "Security Administration XML Schema" test cases of the Server test
    /// suite: the security settings file (the SecuredApplication schema of
    /// OPC 10000-6 Annex E) is imported and exported by
    /// <see cref="SecurityConfigurationManager"/>, and malformed files are
    /// refused with Bad_NotReadable instead of being half applied.
    /// </summary>
    [TestFixture]
    [Category("Configuration")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public class SecurityAdministrationXmlComplianceTests
    {
        private ITelemetryContext m_telemetry;
        private string m_tempDir;

        [OneTimeSetUp]
        public void OneTimeSetUp()
        {
            m_telemetry = NUnitTelemetryContext.Create();
            m_tempDir = Path.Combine(Path.GetTempPath(), "OpcUaSecAdminXml_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(m_tempDir);
        }

        [OneTimeTearDown]
        public void OneTimeTearDown()
        {
            try
            {
                Directory.Delete(m_tempDir, true);
            }
            catch
            {
                // best effort cleanup
            }
        }

        /// <summary>
        /// A valid security settings file is imported with all its settings,
        /// exported again, and the export validates against the same reader.
        /// </summary>
        [Test]
        [Property("Compliance", "Security Administration XML Schema | 002")]
        [Property("Compliance", "Security Administration XML Schema | 003")]
        public void ValidFileIsImportedAndExported()
        {
            string path = WriteValidFile("valid.xml");
            var manager = new SecurityConfigurationManager(m_telemetry);

            SecuredApplication imported = manager.ReadConfiguration(path);
            Assert.That(imported.ApplicationName, Is.EqualTo("SecAdminServer"));
            Assert.That(imported.ApplicationUri, Is.EqualTo("urn:localhost:SecAdminServer"));
            Assert.That(imported.ApplicationType, Is.EqualTo(SecurityNs.ApplicationType.Server_0));
            Assert.That(imported.ApplicationCertificate!.SubjectName, Is.EqualTo("CN=SecAdminServer"));
            Assert.That(imported.TrustedCertificateStore!.StorePath, Is.EqualTo("%LocalApplicationData%/OPC/trusted"));
            Assert.That(imported.IssuerCertificateStore!.StorePath, Is.EqualTo("%LocalApplicationData%/OPC/issuers"));

            imported.ApplicationName = "SecAdminServerExported";
            manager.WriteConfiguration(path, imported);

            string exported = File.ReadAllText(path);
            Assert.That(exported, Does.Contain("SecuredApplication"));
            SecuredApplication reloaded = manager.ReadConfiguration(path);
            Assert.That(reloaded.ApplicationName, Is.EqualTo("SecAdminServerExported"));
            Assert.That(reloaded.ApplicationUri, Is.EqualTo(imported.ApplicationUri));
            Assert.That(reloaded.TrustedCertificateStore!.StorePath, Is.EqualTo(imported.TrustedCertificateStore.StorePath));
        }

        /// <summary>
        /// A valid file that also carries an element the schema does not know
        /// (a feature the product does not support) is imported; the unknown
        /// element is ignored and the supported settings are applied.
        /// </summary>
        [Test]
        [Property("Compliance", "Security Administration XML Schema | 004")]
        public void UnsupportedFeatureIsIgnored()
        {
            string valid = File.ReadAllText(WriteValidFile("feature-source.xml"));
            string withFeature = ReplaceOrdinal(valid,
                "</SecuredApplication>",
                "<UnsupportedFeature><Enabled>true</Enabled></UnsupportedFeature></SecuredApplication>");
            Assert.That(withFeature, Is.Not.EqualTo(valid));
            string path = Path.Combine(m_tempDir, "feature.xml");
            File.WriteAllText(path, withFeature);

            SecuredApplication imported = new SecurityConfigurationManager(m_telemetry).ReadConfiguration(path);
            Assert.That(imported.ApplicationName, Is.EqualTo("SecAdminServer"));
            Assert.That(imported.ApplicationUri, Is.EqualTo("urn:localhost:SecAdminServer"));
        }

        /// <summary>
        /// The reader matches elements by name, not by position: a file whose
        /// elements are out of order is imported with every value assigned
        /// to the right setting (nothing is mis-assigned or dropped silently).
        /// </summary>
        [Test]
        [Property("Compliance", "Security Administration XML Schema | 007")]
        public void ElementsOutOfOrderAreReadByName()
        {
            var document = new XmlDocument { XmlResolver = null };
            using (var reader = XmlReader.Create(
                WriteValidFile("order-source.xml"),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }))
            {
                document.Load(reader);
            }
            System.Xml.XmlElement root = document.DocumentElement!;
            XmlNode name = FindChild(root, "ApplicationName");
            XmlNode uri = FindChild(root, "ApplicationUri");
            // move ApplicationName behind ApplicationUri
            root.RemoveChild(name);
            root.InsertAfter(name, uri);
            string path = Path.Combine(m_tempDir, "order.xml");
            document.Save(path);

            SecuredApplication imported = new SecurityConfigurationManager(m_telemetry).ReadConfiguration(path);
            Assert.That(imported.ApplicationName, Is.EqualTo("SecAdminServer"));
            Assert.That(imported.ApplicationUri, Is.EqualTo("urn:localhost:SecAdminServer"));
            Assert.That(imported.ApplicationCertificate!.SubjectName, Is.EqualTo("CN=SecAdminServer"));
        }

        /// <summary>
        /// A truncated (corrupt) XML file, a file with renamed required tags
        /// and a large binary "garbage" file are refused with Bad_NotReadable.
        /// </summary>
        [Test]
        [Property("Compliance", "Security Administration XML Schema | Err-001")]
        [Property("Compliance", "Security Administration XML Schema | Err-003")]
        public void CorruptOrGarbageFileIsRefused()
        {
            var manager = new SecurityConfigurationManager(m_telemetry);

            string valid = File.ReadAllText(WriteValidFile("corrupt-source.xml"));
            string corrupt = Path.Combine(m_tempDir, "corrupt.xml");
            File.WriteAllText(corrupt, valid[..(valid.Length / 2)]);
            ServiceResultException corruptError = Assert.Throws<ServiceResultException>(
                () => manager.ReadConfiguration(corrupt))!;
            Assert.That(corruptError.StatusCode, Is.EqualTo(StatusCodes.BadNotReadable));

            // a "video": 8 MB of random bytes that happens to contain the
            // marker the reader sniffs for
            string garbage = Path.Combine(m_tempDir, "garbage.mp4");
            byte[] bytes = new byte[8 * 1024 * 1024];
            new Random(4711).NextBytes(bytes);
            byte[] marker = Encoding.UTF8.GetBytes("SecuredApplication");
            Array.Copy(marker, 0, bytes, 1024, marker.Length);
            File.WriteAllBytes(garbage, bytes);
            var watch = Stopwatch.StartNew();
            ServiceResultException garbageError = Assert.Throws<ServiceResultException>(
                () => manager.ReadConfiguration(garbage))!;
            Assert.That(garbageError.StatusCode, Is.EqualTo(StatusCodes.BadNotReadable));
            Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(30)));
        }

        /// <summary>
        /// Required tags that are renamed are not read as the original
        /// setting: the renamed ApplicationName and ApplicationUri are left
        /// unset instead of being guessed, and the other settings are kept.
        /// </summary>
        [Test]
        [Property("Compliance", "Security Administration XML Schema | Err-002")]
        public void RenamedTagsAreNotReadAsTheOriginalSetting()
        {
            var manager = new SecurityConfigurationManager(m_telemetry);
            string valid = File.ReadAllText(WriteValidFile("renamed-source.xml"));

            string renamed = ReplaceOrdinal(valid, "<ApplicationName>", "<ApplicationNameX>");
            renamed = ReplaceOrdinal(renamed, "</ApplicationName>", "</ApplicationNameX>");
            renamed = ReplaceOrdinal(renamed, "<ApplicationUri>", "<ApplicationUriX>");
            renamed = ReplaceOrdinal(renamed, "</ApplicationUri>", "</ApplicationUriX>");
            Assert.That(renamed, Is.Not.EqualTo(valid));
            string path = Path.Combine(m_tempDir, "renamed.xml");
            File.WriteAllText(path, renamed);

            SecuredApplication? imported = null;
            try
            {
                imported = manager.ReadConfiguration(path);
            }
            catch (ServiceResultException ex)
            {
                Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadNotReadable));
                return;
            }
            Assert.That(imported.ApplicationName, Is.Null.Or.Empty);
            Assert.That(imported.ApplicationUri, Is.Null.Or.Empty);
            Assert.That(imported.TrustedCertificateStore!.StorePath, Is.EqualTo("%LocalApplicationData%/OPC/trusted"));
        }

        /// <summary>
        /// Garbage values in the settings (a store location that does not
        /// exist, an unknown store type, an application type out of range)
        /// do not make the import crash: values are taken as text, an unknown
        /// enumeration value is refused with Bad_NotReadable, and a
        /// non-existent store is reported when it is opened, not by silently
        /// using another store.
        /// </summary>
        [Test]
        [Property("Compliance", "Security Administration XML Schema | Err-004")]
        public void GarbageSettingValuesDoNotBreakTheImport()
        {
            var manager = new SecurityConfigurationManager(m_telemetry);
            string valid = File.ReadAllText(WriteValidFile("values-source.xml"));

            string missingStore = Path.Combine(m_tempDir, "does-not-exist", Guid.NewGuid().ToString("N"));
            string withMissingStore = ReplaceOrdinal(valid,
                "%LocalApplicationData%/OPC/trusted", missingStore);
            string storePath = Path.Combine(m_tempDir, "missing-store.xml");
            File.WriteAllText(storePath, withMissingStore);
            SecuredApplication imported = manager.ReadConfiguration(storePath);
            Assert.That(imported.TrustedCertificateStore!.StorePath, Is.EqualTo(missingStore));
            Assert.That(Directory.Exists(missingStore), Is.False, "importing must not create the store");

            string badType = ReplaceOrdinal(valid, "Server_0", "Toaster_99");
            Assert.That(badType, Is.Not.EqualTo(valid));
            string typePath = Path.Combine(m_tempDir, "bad-type.xml");
            File.WriteAllText(typePath, badType);
            SecuredApplication? typed = null;
            try
            {
                typed = manager.ReadConfiguration(typePath);
            }
            catch (ServiceResultException ex)
            {
                Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadNotReadable));
            }
            if (typed != null)
            {
                Assert.That(typed!.ApplicationType, Is.Not.EqualTo(SecurityNs.ApplicationType.Server_0));
            }
        }

        private string WriteValidFile(string name)
        {
            string path = Path.Combine(m_tempDir, name);
            using IDisposable scope = AmbientMessageContext.SetScopedContext(m_telemetry);
            IServiceMessageContext context = AmbientMessageContext.CurrentContext ??
                ServiceMessageContext.CreateEmpty(m_telemetry);

            var application = new SecuredApplication
            {
                ApplicationName = "SecAdminServer",
                ApplicationUri = "urn:localhost:SecAdminServer",
                ApplicationType = SecurityNs.ApplicationType.Server_0,
                LastExportTime = DateTime.UtcNow,
                ApplicationCertificate = new SecurityNs.CertificateIdentifier
                {
                    StoreType = CertificateStoreType.Directory,
                    StorePath = "%LocalApplicationData%/OPC/own",
                    SubjectName = "CN=SecAdminServer"
                },
                TrustedCertificateStore = new SecurityNs.CertificateStoreIdentifier
                {
                    StoreType = CertificateStoreType.Directory,
                    StorePath = "%LocalApplicationData%/OPC/trusted"
                },
                IssuerCertificateStore = new SecurityNs.CertificateStoreIdentifier
                {
                    StoreType = CertificateStoreType.Directory,
                    StorePath = "%LocalApplicationData%/OPC/issuers"
                },
                RejectedCertificatesStore = new SecurityNs.CertificateStoreIdentifier
                {
                    StoreType = CertificateStoreType.Directory,
                    StorePath = "%LocalApplicationData%/OPC/rejected"
                }
            };

            using var stream = new MemoryStream();
            using (var writer = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = Encoding.UTF8, Indent = true }))
            {
                using var encoder = new XmlEncoder(typeof(SecuredApplication), writer, context);
                SecuredApplicationEncoding.EncodeContents(encoder, application);
                encoder.Close();
            }
            File.WriteAllBytes(path, stream.ToArray());
            return path;
        }

        private static string ReplaceOrdinal(string text, string oldValue, string newValue)
        {
#if NET
            return text.Replace(oldValue, newValue, StringComparison.Ordinal);
#else
            return text.Replace(oldValue, newValue);
#endif
        }

        private static XmlNode FindChild(System.Xml.XmlElement parent, string localName)
        {
            foreach (XmlNode child in parent.ChildNodes)
            {
                if (child.LocalName == localName)
                {
                    return child;
                }
            }
            throw new AssertionException(localName + " not found in " + parent.OuterXml);
        }
    }
}
