// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Tests;

namespace Opc.Ua.Gds.Tests
{
    /// <summary>
    /// Test cases of the website CU "Pull Model for Global Certificate and
    /// TrustList Management" (test suite 3335): the TrustList of a GDS
    /// CertificateGroup (OPC 10000-12 §7.8.2) that Pull Model applications read
    /// and administrators maintain. Raw Method calls check the exact status
    /// codes.
    /// </summary>
    [TestFixture]
    [Category("GDS")]
    [Category("TrustList")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [NonParallelizable]
    public sealed class GdsTrustListPullModelComplianceTests
    {
        private const string Cu = "Pull Model for Global Certificate and TrustList Management | ";

        private GlobalDiscoveryTestServer m_server;
        private GlobalDiscoveryTestClient m_admin;
        private GlobalDiscoveryTestClient m_user;
        private ITelemetryContext m_telemetry;

        [OneTimeSetUp]
        public async Task OneTimeSetUpAsync()
        {
            m_telemetry = NUnitTelemetryContext.Create();
            m_server = await TestUtils.StartGDSAsync(clean: true).ConfigureAwait(false);
            m_admin = await ConnectAsync(admin: true).ConfigureAwait(false);
            m_user = await ConnectAsync(admin: false).ConfigureAwait(false);
        }

        [OneTimeTearDown]
        public async Task OneTimeTearDownAsync()
        {
            foreach (GlobalDiscoveryTestClient client in new[] { m_user, m_admin })
            {
                if (client != null)
                {
                    await client.DisconnectClientAsync().ConfigureAwait(false);
                    client.Dispose();
                }
            }
            if (m_server != null)
            {
                await m_server.DisposeAsync().ConfigureAwait(false);
            }
        }

        private ISession Admin => m_admin.GDSClient.Session!;

        private ISession User => m_user.GDSClient.Session!;

        [Test]
        [Property("Compliance", Cu + "000")]
        public async Task TrustListInformationModelAsync()
        {
            NodeId trustList = TrustListId(Admin);
            BrowseResponse response = await Admin.BrowseAsync(
                null, null, 0,
                new BrowseDescription[]
                {
                    new()
                    {
                        NodeId = trustList,
                        BrowseDirection = BrowseDirection.Forward,
                        ReferenceTypeId = ReferenceTypeIds.HasComponent,
                        IncludeSubtypes = true,
                        ResultMask = (uint)BrowseResultMask.All
                    },
                    new()
                    {
                        NodeId = trustList,
                        BrowseDirection = BrowseDirection.Forward,
                        ReferenceTypeId = ReferenceTypeIds.HasProperty,
                        IncludeSubtypes = true,
                        ResultMask = (uint)BrowseResultMask.All
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            string[] names = response.Results.ToArray()!
                .SelectMany(r => r.References.ToArray()!)
                .Select(r => r.BrowseName.Name)
                .ToArray()!;
            Assert.That(names, Is.SupersetOf(s_trustListMembers));
        }

        [Test]
        [Property("Compliance", Cu + "001")]
        public async Task OpenWithMasksWithoutMasksIsRejectedAsync()
        {
            CallMethodResult result = await CallAsync(Admin, Ua.MethodIds.TrustListType_OpenWithMasks)
                .ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadArgumentsMissing));
        }

        [TestCase(TrustListMasks.None)]
        [TestCase(TrustListMasks.TrustedCertificates)]
        [TestCase(TrustListMasks.TrustedCrls)]
        [TestCase(TrustListMasks.IssuerCertificates)]
        [TestCase(TrustListMasks.IssuerCrls)]
        [TestCase(TrustListMasks.All)]
        [Property("Compliance", Cu + "002")]
        public async Task OpenWithMasksReturnsTheRequestedListsAsync(TrustListMasks mask)
        {
            // seed one known entry into each of the four lists, so a masked
            // read is checked for both what it returns and what it leaves out.
            TrustListDataType original = await ReadTrustListAsync((uint)TrustListMasks.All).ConfigureAwait(false);
            using Certificate trusted = CertificateBuilder.Create("CN=Pull TrustList Masks Trusted " + Suffix())
                .SetCAConstraint().SetRSAKeySize(2048).CreateForRSA();
            using Certificate issuer = CertificateBuilder.Create("CN=Pull TrustList Masks Issuer " + Suffix())
                .SetCAConstraint().SetRSAKeySize(2048).CreateForRSA();
            byte[] trustedCrl = DefaultCertificateIssuer.Instance.RevokeCertificates(trusted, null!, null!).RawData;
            byte[] issuerCrl = DefaultCertificateIssuer.Instance.RevokeCertificates(issuer, null!, null!).RawData;
            var seeded = new TrustListDataType
            {
                SpecifiedLists = (uint)TrustListMasks.All,
                TrustedCertificates = original.TrustedCertificates.AddItem(trusted.RawData.ToByteString()),
                TrustedCrls = original.TrustedCrls.AddItem(trustedCrl.ToByteString()),
                IssuerCertificates = original.IssuerCertificates.AddItem(issuer.RawData.ToByteString()),
                IssuerCrls = original.IssuerCrls.AddItem(issuerCrl.ToByteString())
            };
            await WriteTrustListAsync(seeded).ConfigureAwait(false);
            try
            {
                TrustListDataType trustList = await ReadTrustListAsync((uint)mask).ConfigureAwait(false);
                Assert.That(trustList.SpecifiedLists, Is.EqualTo((uint)mask));
                AssertList(mask, TrustListMasks.TrustedCertificates, trustList.TrustedCertificates, trusted.RawData);
                AssertList(mask, TrustListMasks.TrustedCrls, trustList.TrustedCrls, trustedCrl);
                AssertList(mask, TrustListMasks.IssuerCertificates, trustList.IssuerCertificates, issuer.RawData);
                AssertList(mask, TrustListMasks.IssuerCrls, trustList.IssuerCrls, issuerCrl);
            }
            finally
            {
                original.SpecifiedLists = (uint)TrustListMasks.All;
                await WriteTrustListAsync(original).ConfigureAwait(false);
            }
        }

        private static void AssertList(TrustListMasks mask, TrustListMasks list, ArrayOf<ByteString> entries, byte[] seeded)
        {
            byte[][] values = entries.ToArray()!.Select(e => e.ToArray()).ToArray();
            if ((mask & list) != 0)
            {
                Assert.That(values.Any(v => v.AsSpan().SequenceEqual(seeded)), Is.True, list + " is selected");
            }
            else
            {
                Assert.That(values, Is.Empty, list + " is not selected");
            }
        }

        [Test]
        [Property("Compliance", Cu + "003")]
        public async Task OpenWithModesOtherThanReadOrWriteEraseIsRejectedAsync()
        {
            foreach (byte mode in Enumerable.Range(0, 16).Select(m => (byte)m).Where(m => m != 0x01 && m != 0x06))
            {
                CallMethodResult result = await CallAsync(Admin, Ua.MethodIds.FileType_Open, new Variant(mode))
                    .ConfigureAwait(false);
                if (StatusCode.IsGood(result.StatusCode))
                {
                    await CloseAsync(Admin, (uint)result.OutputArguments[0]).ConfigureAwait(false);
                }
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadNotSupported), "mode 0x" + mode.ToString("X2", CultureInfo.InvariantCulture));
            }
        }

        [Test]
        [Property("Compliance", Cu + "004")]
        public async Task OpenWithMasksWithoutAccessIsDeniedAsync()
        {
            CallMethodResult result = await CallAsync(
                User, Ua.MethodIds.TrustListType_OpenWithMasks, new Variant((uint)TrustListMasks.All)).ConfigureAwait(false);
            if (StatusCode.IsGood(result.StatusCode))
            {
                await CloseAsync(User, (uint)result.OutputArguments[0]).ConfigureAwait(false);
            }
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
        }

        [Test]
        [Property("Compliance", Cu + "005")]
        public async Task CloseAndUpdateOfAReadHandleIsRejectedAsync()
        {
            uint handle = await OpenWithMasksAsync(Admin, (uint)TrustListMasks.All).ConfigureAwait(false);
            CallMethodResult result = await CallAsync(
                Admin, Ua.MethodIds.TrustListType_CloseAndUpdate, new Variant(handle)).ConfigureAwait(false);
            if (!StatusCode.IsGood(result.StatusCode))
            {
                await CloseAsync(Admin, handle).ConfigureAwait(false);
            }
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
        }

        [Test]
        [Property("Compliance", Cu + "006")]
        public async Task CloseAndUpdateWithoutFileHandleIsRejectedAsync()
        {
            CallMethodResult result = await CallAsync(Admin, Ua.MethodIds.TrustListType_CloseAndUpdate)
                .ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadArgumentsMissing));
        }

        [TestCase(0u)]
        [TestCase(0x7A3D19u)]
        [Property("Compliance", Cu + "007")]
        [Property("Compliance", Cu + "008")]
        public async Task CloseAndUpdateWithUnknownFileHandleIsRejectedAsync(uint handle)
        {
            CallMethodResult result = await CallAsync(
                Admin, Ua.MethodIds.TrustListType_CloseAndUpdate, new Variant(handle)).ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument));
        }

        [Test]
        [Property("Compliance", Cu + "009")]
        public async Task CloseAndUpdateWithoutAccessIsDeniedAsync()
        {
            CallMethodResult result = await CallAsync(
                User, Ua.MethodIds.TrustListType_CloseAndUpdate, new Variant(1u)).ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
        }

        [Test]
        [Property("Compliance", Cu + "010")]
        [Property("Compliance", Cu + "022")]
        [Property("Compliance", Cu + "023")]
        public async Task AddAndRemoveTrustedCertificateAsync()
        {
            using Certificate certificate = CertificateBuilder.Create("CN=Pull TrustList Trusted " + Suffix())
                .SetRSAKeySize(2048).CreateForRSA();
            await AssertGoodAsync(AddCertificateAsync(Admin, certificate.RawData, true)).ConfigureAwait(false);
            Assert.That(await ContainsAsync(TrustListMasks.TrustedCertificates, certificate).ConfigureAwait(false), Is.True);

            await AssertGoodAsync(RemoveCertificateAsync(Admin, certificate.Thumbprint, true)).ConfigureAwait(false);
            Assert.That(await ContainsAsync(TrustListMasks.TrustedCertificates, certificate).ConfigureAwait(false), Is.False);

            CallMethodResult again = await RemoveCertificateAsync(Admin, certificate.Thumbprint, true).ConfigureAwait(false);
            Assert.That(again.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument), "already removed");
        }

        [Test]
        [Property("Compliance", Cu + "011")]
        [Property("Compliance", Cu + "016")]
        [Property("Compliance", Cu + "019")]
        [Property("Compliance", Cu + "020")]
        public async Task AddAndRemoveIssuerCertificateAsync()
        {
            using Certificate ca = CertificateBuilder.Create("CN=Pull TrustList Issuer " + Suffix())
                .SetCAConstraint().SetRSAKeySize(2048).CreateForRSA();

            // OPC 10000-12 §7.8.2.6: AddCertificate with IsTrustedCertificate
            // FALSE returns Bad_CertificateInvalid; issuers are written with the
            // TrustList file, together with their CRLs.
            CallMethodResult add = await AddCertificateAsync(Admin, ca.RawData, false).ConfigureAwait(false);
            Assert.That(add.StatusCode, Is.EqualTo(StatusCodes.BadCertificateInvalid));
            Assert.That(await ContainsAsync(TrustListMasks.IssuerCertificates, ca).ConfigureAwait(false), Is.False);

            TrustListDataType trustList = await ReadTrustListAsync((uint)TrustListMasks.All).ConfigureAwait(false);
            X509CRL crl = DefaultCertificateIssuer.Instance.RevokeCertificates(ca, null!, null!);
            trustList.SpecifiedLists = (uint)TrustListMasks.All;
            trustList.IssuerCertificates = trustList.IssuerCertificates.AddItem(ca.RawData.ToByteString());
            trustList.IssuerCrls = trustList.IssuerCrls.AddItem(crl.RawData.ToByteString());
            await WriteTrustListAsync(trustList).ConfigureAwait(false);
            Assert.That(await ContainsAsync(TrustListMasks.IssuerCertificates, ca).ConfigureAwait(false), Is.True);

            await AssertGoodAsync(RemoveCertificateAsync(Admin, ca.Thumbprint, false)).ConfigureAwait(false);
            Assert.That(await ContainsAsync(TrustListMasks.IssuerCertificates, ca).ConfigureAwait(false), Is.False);
            TrustListDataType after = await ReadTrustListAsync((uint)TrustListMasks.IssuerCrls).ConfigureAwait(false);
            Assert.That(after.IssuerCrls.ToArray()!.Any(c => c.ToArray().AsSpan().SequenceEqual(crl.RawData)), Is.False,
                "the CRLs of a removed issuer are removed with it");
        }

        private async Task<TrustListDataType> ReadTrustListAsync(uint masks)
        {
            uint handle = await OpenWithMasksAsync(Admin, masks).ConfigureAwait(false);
            byte[] content;
            try
            {
                content = await ReadAllAsync(Admin, handle).ConfigureAwait(false);
            }
            finally
            {
                await CloseAsync(Admin, handle).ConfigureAwait(false);
            }
            var trustList = new TrustListDataType();
            using var decoder = new BinaryDecoder(content, Admin.MessageContext);
            trustList.Decode(decoder);
            return trustList;
        }

        private async Task WriteTrustListAsync(TrustListDataType trustList)
        {
            byte[] content;
            using (var stream = new MemoryStream())
            {
                using (var encoder = new BinaryEncoder(stream, Admin.MessageContext, true))
                {
                    encoder.WriteEncodeable(null, trustList);
                }
                content = stream.ToArray();
            }
            CallMethodResult open = await CallAsync(
                Admin, Ua.MethodIds.FileType_Open, new Variant((byte)0x06)).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(open.StatusCode), Is.True, open.StatusCode.ToString());
            uint handle = (uint)open.OutputArguments[0];
            await AssertGoodAsync(CallAsync(
                Admin, Ua.MethodIds.FileType_Write, new Variant(handle), new Variant(content.ToByteString())))
                .ConfigureAwait(false);
            await AssertGoodAsync(CallAsync(
                Admin, Ua.MethodIds.TrustListType_CloseAndUpdate, new Variant(handle))).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", Cu + "012")]
        public async Task AddCorruptedCertificateIsRejectedAsync()
        {
            using Certificate certificate = CertificateBuilder.Create("CN=Pull TrustList Corrupt " + Suffix())
                .SetRSAKeySize(2048).CreateForRSA();
            byte[] corrupted = certificate.RawData.Take(certificate.RawData.Length / 2).ToArray();
            CallMethodResult result = await AddCertificateAsync(Admin, corrupted, true).ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateInvalid));
        }

        [TestCase(-400, 12)]
        [TestCase(400, 12)]
        [Property("Compliance", Cu + "013")]
        [Property("Compliance", Cu + "014")]
        public async Task AddCertificateOutsideItsValidityAsync(int notBeforeDays, int lifetimeMonths)
        {
            using Certificate certificate = CertificateBuilder.Create("CN=Pull TrustList Time " + Suffix())
                .SetNotBefore(DateTime.UtcNow.AddDays(notBeforeDays))
                .SetLifeTime((ushort)lifetimeMonths)
                .SetRSAKeySize(2048)
                .CreateForRSA();
            CallMethodResult result = await AddCertificateAsync(Admin, certificate.RawData, true).ConfigureAwait(false);
            TestContext.Out.WriteLine("AddCertificate of a certificate outside its validity: " + result.StatusCode);
            if (StatusCode.IsGood(result.StatusCode))
            {
                await AssertGoodAsync(RemoveCertificateAsync(Admin, certificate.Thumbprint, true)).ConfigureAwait(false);
            }
            else
            {
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateTimeInvalid));
            }
        }

        [Test]
        [Property("Compliance", Cu + "015")]
        public async Task AddCertificateOfUnknownIssuerIsRejectedAsync()
        {
            using Certificate ca = CertificateBuilder.Create("CN=Pull TrustList Unknown CA " + Suffix())
                .SetCAConstraint().SetRSAKeySize(2048).CreateForRSA();
            using Certificate leaf = CertificateBuilder.Create("CN=Pull TrustList Orphan " + Suffix())
                .SetIssuer(ca).SetRSAKeySize(2048).CreateForRSA();
            CallMethodResult result = await AddCertificateAsync(Admin, leaf.RawData, true).ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateChainIncomplete));
        }

        [Test]
        [Property("Compliance", Cu + "017")]
        [Property("Compliance", Cu + "018")]
        public async Task AddAndRemoveCertificateWhileOpenAreRejectedAsync()
        {
            using Certificate certificate = CertificateBuilder.Create("CN=Pull TrustList Open " + Suffix())
                .SetRSAKeySize(2048).CreateForRSA();
            await AssertGoodAsync(AddCertificateAsync(Admin, certificate.RawData, true)).ConfigureAwait(false);
            using Certificate other = CertificateBuilder.Create("CN=Pull TrustList Open Other " + Suffix())
                .SetRSAKeySize(2048).CreateForRSA();

            uint handle = await OpenWithMasksAsync(Admin, (uint)TrustListMasks.All).ConfigureAwait(false);
            try
            {
                CallMethodResult add = await AddCertificateAsync(Admin, other.RawData, true).ConfigureAwait(false);
                Assert.That(add.StatusCode, Is.EqualTo(StatusCodes.BadNotWritable));
                CallMethodResult remove = await RemoveCertificateAsync(Admin, certificate.Thumbprint, true)
                    .ConfigureAwait(false);
                Assert.That(remove.StatusCode, Is.EqualTo(StatusCodes.BadNotWritable));
            }
            finally
            {
                await CloseAsync(Admin, handle).ConfigureAwait(false);
            }
            await AssertGoodAsync(RemoveCertificateAsync(Admin, certificate.Thumbprint, true)).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", Cu + "021")]
        public async Task RemoveUnknownCertificateIsRejectedAsync()
        {
            CallMethodResult result = await RemoveCertificateAsync(
                Admin, "0123456789ABCDEF0123456789ABCDEF01234567", false).ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument));
        }

        private async Task<GlobalDiscoveryTestClient> ConnectAsync(bool admin)
        {
            var client = new GlobalDiscoveryTestClient(true, m_telemetry);
            await client.LoadClientConfigurationAsync(m_server.BasePort).ConfigureAwait(false);
            client.GDSClient.AdminCredentials = admin ? client.AdminUser : client.AppUser;
            await client.GDSClient.ConnectAsync().ConfigureAwait(false);
            return client;
        }

        private async Task<bool> ContainsAsync(TrustListMasks mask, Certificate certificate)
        {
            uint handle = await OpenWithMasksAsync(Admin, (uint)mask).ConfigureAwait(false);
            byte[] content;
            try
            {
                content = await ReadAllAsync(Admin, handle).ConfigureAwait(false);
            }
            finally
            {
                await CloseAsync(Admin, handle).ConfigureAwait(false);
            }
            var trustList = new TrustListDataType();
            using (var decoder = new BinaryDecoder(content, Admin.MessageContext))
            {
                trustList.Decode(decoder);
            }
            ArrayOf<ByteString> list = mask == TrustListMasks.TrustedCertificates
                ? trustList.TrustedCertificates
                : trustList.IssuerCertificates;
            return list.ToArray()!.Any(c => c.ToArray().AsSpan().SequenceEqual(certificate.RawData));
        }

        private static async Task<uint> OpenWithMasksAsync(ISession session, uint masks)
        {
            CallMethodResult result = await CallAsync(
                session, Ua.MethodIds.TrustListType_OpenWithMasks, new Variant(masks)).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());
            return (uint)result.OutputArguments[0];
        }

        private static async Task<byte[]> ReadAllAsync(ISession session, uint handle)
        {
            using var stream = new MemoryStream();
            while (true)
            {
                CallMethodResult result = await CallAsync(
                    session, Ua.MethodIds.FileType_Read, new Variant(handle), new Variant(4096)).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());
                result.OutputArguments[0].TryGetValue(out ByteString chunk);
                if (chunk.IsEmpty)
                {
                    return stream.ToArray();
                }
                stream.Write(chunk.ToArray(), 0, chunk.Length);
            }
        }

        private static async Task CloseAsync(ISession session, uint handle)
        {
            await AssertGoodAsync(CallAsync(session, Ua.MethodIds.FileType_Close, new Variant(handle))).ConfigureAwait(false);
        }

        private static Task<CallMethodResult> AddCertificateAsync(ISession session, byte[] certificate, bool trusted)
        {
            return CallAsync(
                session, Ua.MethodIds.TrustListType_AddCertificate,
                new Variant(certificate.ToByteString()), new Variant(trusted));
        }

        private static Task<CallMethodResult> RemoveCertificateAsync(ISession session, string thumbprint, bool trusted)
        {
            return CallAsync(
                session, Ua.MethodIds.TrustListType_RemoveCertificate, new Variant(thumbprint), new Variant(trusted));
        }

        private static async Task AssertGoodAsync(Task<CallMethodResult> call)
        {
            CallMethodResult result = await call.ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());
        }

        private static NodeId TrustListId(ISession session)
        {
            return ExpandedNodeId.ToNodeId(
                ObjectIds.Directory_CertificateGroups_DefaultApplicationGroup_TrustList, session.NamespaceUris);
        }

        private static async Task<CallMethodResult> CallAsync(
            ISession session, ExpandedNodeId methodId, params Variant[] inputArguments)
        {
            CallResponse response = await session.CallAsync(
                null,
                new CallMethodRequest[]
                {
                    new()
                    {
                        ObjectId = TrustListId(session),
                        MethodId = ExpandedNodeId.ToNodeId(methodId, session.NamespaceUris),
                        InputArguments = inputArguments.ToArrayOf()
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(response.Results.Count, Is.EqualTo(1));
            return response.Results[0];
        }

        private static readonly string[] s_trustListMembers =
        [
            "Open", "Close", "Read", "Write", "GetPosition", "SetPosition",
            "OpenWithMasks", "CloseAndUpdate", "AddCertificate", "RemoveCertificate",
            "Size", "Writable", "UserWritable", "OpenCount", "LastUpdateTime"
        ];

        private static string Suffix()
        {
            return Guid.NewGuid().ToString("N")[..8];
        }
    }
}
