// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading.Tasks;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests.Compliance
{
    /// <summary>
    /// Request header test cases of the View Service Set the CTT reports as not supported,
    /// because it cannot send them: a null AuthenticationToken, a zero Timestamp and a
    /// BrowseNext without diagnostics for a continuation point that does not exist.
    /// </summary>
    public partial class CoreServicesComplianceTests
    {
        /// <summary>
        /// Browse and TranslateBrowsePathsToNodeIds with a null AuthenticationToken on a server
        /// that does not enable session-less invocation are refused.
        /// </summary>
        [Test]
        [Property("Compliance", "View Basic | Err-015")]
        [Property("Compliance", "View TranslateBrowsePath | Err-022")]
        public async Task NullAuthenticationTokenIsRefusedAsync()
        {
            var header = new RequestHeader { AuthenticationToken = NodeId.Null, Timestamp = DateTimeUtc.Now };
            ServiceResultException? browse = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await m_server.BrowseAsync(m_session.Channel, header, null, 0,
                    [ComplianceSession.Forward(ObjectIds.Server)], RequestLifetime.None).ConfigureAwait(false));
            Assert.That(browse!.StatusCode, Is.AnyOf(StatusCodes.BadSessionIdInvalid, StatusCodes.BadServiceUnsupported));

            ServiceResultException? translate = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await m_server.TranslateBrowsePathsToNodeIdsAsync(m_session.Channel, header,
                    [
                        new BrowsePath
                        {
                            StartingNode = ObjectIds.ObjectsFolder,
                            RelativePath = new RelativePath
                            {
                                Elements =
                                [
                                    new RelativePathElement
                                    {
                                        ReferenceTypeId = ReferenceTypeIds.Organizes,
                                        TargetName = new QualifiedName(BrowseNames.Server)
                                    }
                                ]
                            }
                        }
                    ],
                    RequestLifetime.None).ConfigureAwait(false));
            Assert.That(translate!.StatusCode, Is.AnyOf(StatusCodes.BadSessionIdInvalid, StatusCodes.BadServiceUnsupported));
        }

        /// <summary>
        /// BrowseNext for a continuation point that does not exist reports
        /// BadContinuationPointInvalid and no DiagnosticInfos when none are requested; a zero
        /// request Timestamp is accepted.
        /// </summary>
        [Test]
        [Property("Compliance", "View Minimum Continuation Point 01 | Err-008")]
        [Property("Compliance", "View Minimum Continuation Point 01 | Err-010")]
        public async Task BrowseNextEdgeCasesAsync()
        {
            RequestHeader noDiagnostics = m_session.H();
            noDiagnostics.ReturnDiagnostics = 0;
            BrowseNextResponse unknown = await m_server.BrowseNextAsync(m_session.Channel, noDiagnostics, false,
                [new byte[] { 9, 9, 9, 9 }.ToByteString()], RequestLifetime.None).ConfigureAwait(false);
            Assert.That(unknown.Results[0].StatusCode, Is.EqualTo(StatusCodes.BadContinuationPointInvalid));
            Assert.That(unknown.DiagnosticInfos.Count, Is.Zero);

            BrowseResponse browse = await m_session.BrowseAsync(1, null, ComplianceSession.Forward(ObjectIds.Server))
                .ConfigureAwait(false);
            RequestHeader zero = m_session.H();
            zero.Timestamp = DateTimeUtc.MinValue;
            BrowseNextResponse next = await m_server.BrowseNextAsync(m_session.Channel, zero, true,
                [browse.Results[0].ContinuationPoint], RequestLifetime.None).ConfigureAwait(false);
            Assert.That(next.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
            Assert.That(next.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
        }
    }
}
