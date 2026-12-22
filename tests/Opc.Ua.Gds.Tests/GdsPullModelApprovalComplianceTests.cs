// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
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
    /// The lab cases SSR-010 and SSR-011 of the website CU "GDS Certificate
    /// Manager Pull Model" (test suite 3335), where an administrator approves or
    /// rejects the request: the GDS does not approve requests itself, and the
    /// test plays the administrator through the certificate request store.
    /// </summary>
    [TestFixture]
    [Category("GDS")]
    [Category("GDSPull")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [NonParallelizable]
    public sealed class GdsPullModelApprovalComplianceTests
    {
        private GlobalDiscoveryTestServer m_server;
        private GlobalDiscoveryTestClient m_admin;
        private ITelemetryContext m_telemetry;
        private NodeId m_applicationId;
        private string m_applicationUri;

        [OneTimeSetUp]
        public async Task OneTimeSetUpAsync()
        {
            m_telemetry = NUnitTelemetryContext.Create();
            m_server = await TestUtils.StartGDSAsync(true, autoApprove: false).ConfigureAwait(false);
            m_admin = new GlobalDiscoveryTestClient(true, m_telemetry);
            await m_admin.LoadClientConfigurationAsync(m_server.BasePort).ConfigureAwait(false);
            m_admin.GDSClient.AdminCredentials = m_admin.AdminUser;
            await m_admin.GDSClient.ConnectAsync().ConfigureAwait(false);

            string suffix = Guid.NewGuid().ToString("N")[..8];
            m_applicationUri = "urn:localhost:opcfoundation.org:PullApproval:" + suffix;
            CallMethodResult registered = await CallAsync(
                MethodIds.Directory_RegisterApplication,
                new Variant(new ExtensionObject(new ApplicationRecordDataType
                {
                    ApplicationUri = m_applicationUri,
                    ApplicationType = ApplicationType.Server,
                    ApplicationNames = [new LocalizedText("en-US", "Pull Approval " + suffix)],
                    ProductUri = "http://opcfoundation.org/UA/PullApproval",
                    DiscoveryUrls = ["opc.tcp://localhost:48997/PullApproval" + suffix],
                    ServerCapabilities = ["DA"]
                }))).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(registered.StatusCode), Is.True, registered.StatusCode.ToString());
            m_applicationId = (NodeId)registered.OutputArguments[0];
        }

        [OneTimeTearDown]
        public async Task OneTimeTearDownAsync()
        {
            if (m_admin != null)
            {
                await m_admin.DisconnectClientAsync().ConfigureAwait(false);
                m_admin.Dispose();
            }
            if (m_server != null)
            {
                await m_server.DisposeAsync().ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "GDS Certificate Manager Pull Model | SSR-010")]
        public async Task ApprovedSigningRequestIsIssuedAsync()
        {
            NodeId requestId = await StartSigningRequestAsync().ConfigureAwait(false);
            CallMethodResult pending = await FinishAsync(requestId).ConfigureAwait(false);
            Assert.That(pending.StatusCode, Is.EqualTo(StatusCodes.BadNothingToDo), "not approved yet");

            m_server.CertificateRequests.ApproveRequest(requestId, isRejected: false);

            CallMethodResult issued = await FinishAsync(requestId).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(issued.StatusCode), Is.True, issued.StatusCode.ToString());
            Assert.That(issued.OutputArguments[0].TryGetValue(out ByteString certificate), Is.True);
            using Certificate parsed = Certificate.FromRawData(certificate.ToArray());
            Assert.That(X509Utils.GetApplicationUrisFromCertificate(parsed), Does.Contain(m_applicationUri));
        }

        [Test]
        [Property("Compliance", "GDS Certificate Manager Pull Model | SSR-011")]
        public async Task RejectedSigningRequestIsNotIssuedAsync()
        {
            NodeId requestId = await StartSigningRequestAsync().ConfigureAwait(false);
            Assert.That((await FinishAsync(requestId).ConfigureAwait(false)).StatusCode, Is.EqualTo(StatusCodes.BadNothingToDo));

            m_server.CertificateRequests.ApproveRequest(requestId, isRejected: true);

            CallMethodResult rejected = await FinishAsync(requestId).ConfigureAwait(false);
            Assert.That(rejected.StatusCode, Is.EqualTo(StatusCodes.BadRequestNotAllowed));
        }

        private async Task<NodeId> StartSigningRequestAsync()
        {
            using Certificate key = CertificateBuilder.Create("CN=Pull Approval, O=OPC Foundation")
                .AddExtension(new X509SubjectAltNameExtension(m_applicationUri, ["localhost"]))
                .SetRSAKeySize(2048)
                .CreateForRSA();
            byte[] csr = DefaultCertificateFactory.Instance.CreateSigningRequest(key, ["localhost"]);
            CallMethodResult result = await CallAsync(
                MethodIds.Directory_StartSigningRequest,
                new Variant(m_applicationId), new Variant(NodeId.Null), new Variant(NodeId.Null),
                new Variant(csr.ToByteString())).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());
            return (NodeId)result.OutputArguments[0];
        }

        private Task<CallMethodResult> FinishAsync(NodeId requestId)
        {
            return CallAsync(MethodIds.Directory_FinishRequest, new Variant(m_applicationId), new Variant(requestId));
        }

        private async Task<CallMethodResult> CallAsync(ExpandedNodeId methodId, params Variant[] inputArguments)
        {
            ISession session = m_admin.GDSClient.Session!;
            CallResponse response = await session.CallAsync(
                null,
                new CallMethodRequest[]
                {
                    new()
                    {
                        ObjectId = ExpandedNodeId.ToNodeId(ObjectIds.Directory, session.NamespaceUris),
                        MethodId = ExpandedNodeId.ToNodeId(methodId, session.NamespaceUris),
                        InputArguments = inputArguments.ToArrayOf()
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            return response.Results[0];
        }
    }
}
