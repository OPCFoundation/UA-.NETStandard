// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Security.Cryptography;
using NUnit.Framework;
using Opc.Ua.Wot;
using static Opc.Ua.Wot.WotDeclarationCorrespondence;

namespace Opc.Ua.Types.Tests.Wot
{
    [TestFixture]
    [Category("WoT")]
    [Parallelizable]
    public sealed class WotDeclarationCorrespondenceTests
    {
        /// <summary>
        /// Verifies the decoded declaration set against pinned bytes and keeps the result after disposal.
        /// </summary>
        [Test]
        public void RelativeAndAbsoluteReferencesVerifyTheSameCanonicalDeclarationSet()
        {
            ParentAuthority authority;
            WotConversionResult<Fact> result;
            using (WotDocument occurrence = ReadOccurrence(
                       """
                       "uav:instanceOfDeclaration":[
                           "https://models.example/td/parent.tm.json?rev=1#/properties/z",
                           "./parent.tm.json?rev=1#%2Fproperties%2Fa%7E1b%7E0%C3%A9"
                       ]
                       """))
            {
                authority = Authorize(occurrence, ["/properties/z", "/properties/a~1b~0\u00e9"]);
                result = Verify(occurrence, authority);
            }
            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            Fact fact = result.Value!;
            Assert.Multiple(() =>
            {
                Assert.That(fact.State, Is.EqualTo(Assertion.Represented));
                Assert.That(fact.Occurrence, Is.EqualTo(authority.Occurrence));
                Assert.That(fact.OccurrencePointer, Is.EqualTo(OccurrencePointer));
                Assert.That(fact.Parent, Is.EqualTo(authority.Parent));
                Assert.That(fact.DeclarationPointers.ToArray(), Is.EqualTo(s_orderedPointers));
            });
        }

        /// <summary>
        /// Distinguishes explicit no-assignment evidence from omitted or unresolved evidence.
        /// </summary>
        [Test]
        public void EmptyRequiresAuthorityAndOmissionNeverClaimsVerification()
        {
            using WotDocument omitted = ReadOccurrence(
                """
                "default":{"uav:instanceOfDeclaration":["this is literal data"]}
                """);
            using WotDocument empty = ReadOccurrence("\"uav:instanceOfDeclaration\":[]");
            WotConversionResult<Fact> absent = Verify(omitted, null);
            WotConversionResult<Fact> verified = Verify(empty, Authorize(empty, ArrayOf<string>.Empty));

            Assert.Multiple(() =>
            {
                Assert.That(absent.Success, Is.True);
                Assert.That(absent.Value!.State, Is.EqualTo(Assertion.Omitted));
                Assert.That(absent.Value.Parent, Is.Null);
                Assert.That(absent.Value.DeclarationPointers.IsNull, Is.True);
                Assert.That(verified.Success, Is.True, string.Join("; ", verified.Diagnostics));
                Assert.That(verified.Value!.State, Is.EqualTo(Assertion.Empty));
                Assert.That(verified.Value.Parent, Is.Not.Null);
                Assert.That(verified.Value.DeclarationPointers.IsNull, Is.False);
            });
            AssertFailure(Verify(empty, null), WotDiagnosticCode.UnresolvedTypeBinding, AnnotationPointer);
            AssertFailure(Verify(empty, Authorize(empty, default)),
                WotDiagnosticCode.UnresolvedTypeBinding, AnnotationPointer);
            AssertFailure(Verify(empty, Authorize(empty, ["/properties/z"])),
                WotDiagnosticCode.ValidationError, AnnotationPointer);
        }

        /// <summary>
        /// Confirms that applicability cannot be inferred from matching declarations or names.
        /// </summary>
        [Test]
        public void SameKindAndTypeCannotReplaceEstablishedAssignment()
        {
            using WotDocument occurrence = ReadOccurrence(
                "\"uav:instanceOfDeclaration\":[\"parent.tm.json?rev=1#/properties/z\"]");
            AssertFailure(Verify(occurrence, null), WotDiagnosticCode.UnresolvedTypeBinding, AnnotationPointer);
            AssertFailure(Verify(occurrence, Authorize(occurrence, ["/properties/a~1b~0\u00e9"])),
                WotDiagnosticCode.ValidationError, AnnotationPointer);
            AssertFailure(Verify(occurrence, Authorize(occurrence, ArrayOf<string>.Empty)),
                WotDiagnosticCode.ValidationError, AnnotationPointer);
        }

        /// <summary>
        /// Rejects targets that are not direct declarations at the exact pinned location.
        /// </summary>
        [TestCase("#/properties/z")]
        [TestCase("parent.tm.json?rev=1")]
        [TestCase("parent.tm.json?rev=1#")]
        [TestCase("parent.tm.json?rev=1#/properties/z/properties/same")]
        [TestCase("parent.tm.json?rev=1#/actions/z")]
        [TestCase("parent.tm.json?rev=1#/properties/notStored")]
        [TestCase("parent.tm.json?rev=1#/properties/a~2b")]
        [TestCase("parent.tm.json?rev=1#/properties/%FF")]
        [TestCase("parent.tm.json?rev=1#%252Fproperties%252Fz")]
        [TestCase("other.tm.json?rev=1#/properties/z")]
        [TestCase("parent.tm.json?rev=2#/properties/z")]
        public void NonDeclarationsAndDifferentLocationsNeverVerify(string reference)
        {
            using WotDocument occurrence = ReadOccurrence(
                $"\"uav:instanceOfDeclaration\":[\"{reference}\"]");
            AssertFailure(Verify(occurrence, Authorize(occurrence, ["/properties/z"])),
                WotDiagnosticCode.ValidationError, AnnotationPointer + "/0");
        }

        /// <summary>
        /// Detects aliasing references after resolving the relative location and decoding the fragment.
        /// </summary>
        [Test]
        public void DuplicateResolvedDeclarationReferencesAreRejected()
        {
            using WotDocument occurrence = ReadOccurrence(
                """
                "uav:instanceOfDeclaration":[
                    "./parent.tm.json?rev=1#/properties/z",
                    "https://models.example/td/parent.tm.json?rev=1#%2Fproperties%2Fz"
                ]
                """);
            AssertFailure(Verify(occurrence, Authorize(occurrence, ["/properties/z"])),
                WotDiagnosticCode.ValidationError, AnnotationPointer + "/1");
        }

        /// <summary>
        /// Requires the original parent bytes and prevents reusing authority for another occurrence.
        /// </summary>
        [Test]
        public void ModelAndOccurrenceEvidenceAreBoundToExactBytesAndPointer()
        {
            using WotDocument occurrence = ReadOccurrence(
                "\"uav:instanceOfDeclaration\":[\"parent.tm.json?rev=1#/properties/z\"]");
            ParentAuthority authority = Authorize(occurrence, ["/properties/z"]);
            using var changedOccurrence = WotDocument.Parse(
                WotTestData.Utf8(occurrence.RootElement.GetRawText() + "\n"));

            AssertFailure(Verify(occurrence, authority with
            {
                ParentUtf8 = ByteString.From(
                    WotTestData.Utf8(ParentJson + "\n"))
            }),
                WotDiagnosticCode.DigestMismatch, AnnotationPointer);
            AssertFailure(Verify(changedOccurrence, authority),
                WotDiagnosticCode.UnresolvedTypeBinding, AnnotationPointer);
            AssertFailure(Verify(occurrence, authority with { OccurrencePointer = "/properties/another" }),
                WotDiagnosticCode.UnresolvedTypeBinding, AnnotationPointer);
        }

        /// <summary>
        /// Rejects a TD, an ambiguous declaration, or malformed source bytes even with a matching digest.
        /// </summary>
        [TestCase("{\"@type\":\"Thing\",\"properties\":{\"z\":{}}}", WotDiagnosticCode.ValidationError, "")]
        [TestCase("{\"@type\":\"tm:ThingModel\",\"properties\":{\"z\":{},\"z\":{}}}",
            WotDiagnosticCode.ValidationError, "/0")]
        [TestCase("{\"@type\":[\"tm:ThingModel\",\"wot:projection\"],\"properties\":{\"z\":{}}}",
            WotDiagnosticCode.ValidationError, "")]
        [TestCase("{", WotDiagnosticCode.MalformedJson, "")]
        public void PinnedBytesMustDescribeAnUnambiguousModel(string parent, WotDiagnosticCode code, string suffix)
        {
            using WotDocument occurrence = ReadOccurrence(
                "\"uav:instanceOfDeclaration\":[\"parent.tm.json?rev=1#/properties/z\"]");
            AssertFailure(Verify(occurrence, Authorize(occurrence, ["/properties/z"], parent)),
                code, AnnotationPointer + suffix);
        }

        /// <summary>
        /// Does not treat literal, root or nested schema locations as occurrences.
        /// </summary>
        [TestCase("")]
        [TestCase("/properties/value/default")]
        [TestCase("/properties/value/properties/z")]
        public void OnlyDirectAffordanceOccurrencesAreInScope(string pointer)
        {
            using WotDocument occurrence = ReadOccurrence(
                "\"default\":{\"uav:instanceOfDeclaration\":[]},\"properties\":{\"z\":{}}");
            AssertFailure(VerifyDirectAffordance(occurrence, s_location, pointer),
                WotDiagnosticCode.ValidationError, pointer);
        }

        /// <summary>
        /// Distinguishes a malformed assertion from omission even without authority.
        /// </summary>
        [TestCase("\"uav:instanceOfDeclaration\":null")]
        [TestCase("\"uav:instanceOfDeclaration\":\"parent.tm.json?rev=1#/properties/z\"")]
        [TestCase("\"uav:instanceOfDeclaration\":[],\"uav:instanceOfDeclaration\":[]")]
        public void MalformedAssertionIsNotOmitted(string member)
        {
            using WotDocument occurrence = ReadOccurrence(member);
            AssertFailure(Verify(occurrence, null), WotDiagnosticCode.ValidationError, AnnotationPointer);
        }

        /// <summary>
        /// Verifies the exact child representation separately from the declaration of its role in each parent.
        /// </summary>
        [Test]
        public void SharedChildHasDistinctVerifiedRolesOnItsParentsForwardLinks()
        {
            using WotDocument first = ReadComponent(
                "\"uav:instanceOfDeclaration\":[\"parent.tm.json?rev=1#/links/0/uav:declaration\"]");
            using WotDocument second = ReadComponent(
                "\"uav:instanceOfDeclaration\":[\"parent.tm.json?rev=1#/links/1/uav:declaration\"]",
                relation: "ua:HasOrderedComponent", refId: ",\"uav:refId\":\"i=49\"");

            WotConversionResult<Fact> left = VerifyComponent(first, AuthorizeComponent(first, [TemplatePointer]));
            var otherParent = new Uri(s_location, "device-b.td.json");
            WotConversionResult<Fact> right = VerifyForwardComponent(second, otherParent, LinkPointer,
                AuthorizeComponent(second, [OtherTemplatePointer], occurrenceLocation: otherParent));

            Assert.That(left.Success, Is.True, string.Join("; ", left.Diagnostics));
            Assert.That(right.Success, Is.True, string.Join("; ", right.Diagnostics));
            Assert.Multiple(() =>
            {
                Assert.That(left.Value!.Occurrence, Is.Not.EqualTo(right.Value!.Occurrence));
                Assert.That(left.Value.OccurrencePointer, Is.EqualTo(LinkPointer));
                Assert.That(right.Value.Occurrence.Location, Is.EqualTo(otherParent));
                Assert.That(left.Value.Component, Is.EqualTo(right.Value.Component));
                Assert.That(left.Value.Component!.Location, Is.EqualTo(s_child));
                Assert.That(left.Value.State, Is.EqualTo(Assertion.Represented));
                Assert.That(left.Value.DeclarationPointers[0], Is.EqualTo(TemplatePointer));
                Assert.That(right.Value.DeclarationPointers[0], Is.EqualTo(OtherTemplatePointer));
            });
        }

        /// <summary>
        /// Requires a forward standard component edge, not an inverse, re-bound or contradictory reference.
        /// </summary>
        [TestCase("uav:componentOf", "")]
        [TestCase("ua:ComponentOf", "")]
        [TestCase("type", "")]
        [TestCase("misleading:HasComponent", "")]
        [TestCase("ua:HasComponent", ",\"uav:refId\":\"i=49\"")]
        [TestCase("ua:HasComponent", ",\"uav:declaration\":{}")]
        public void WrongLinkDirectionRelationOrIdentityDoesNotEstablishAnEdge(string relation, string refId)
        {
            using WotDocument occurrence = ReadComponent("\"uav:instanceOfDeclaration\":[]", relation, refId);
            AssertFailure(VerifyComponent(occurrence, AuthorizeComponent(occurrence, ArrayOf<string>.Empty)),
                WotDiagnosticCode.ValidationError, LinkPointer);
        }

        /// <summary>
        /// Rejects the template link itself, the target type, or an unrelated declaration instead of the role.
        /// </summary>
        [TestCase("parent.tm.json?rev=1#/links/0")]
        [TestCase("parent.tm.json?rev=1#/links/00/uav:declaration")]
        [TestCase("axis.tm.json#/properties/position")]
        [TestCase("parent.tm.json?rev=1#/properties/p")]
        [TestCase("parent.tm.json?rev=1#/links/2/uav:declaration")]
        [TestCase("parent.tm.json?rev=1#/links/3/uav:declaration")]
        public void ComponentCorrespondenceRequiresAnActualComponentTemplateDeclaration(string reference)
        {
            using WotDocument occurrence = ReadComponent($"\"uav:instanceOfDeclaration\":[\"{reference}\"]");
            AssertFailure(VerifyComponent(occurrence, AuthorizeComponent(occurrence, [TemplatePointer])),
                WotDiagnosticCode.ValidationError, LinkPointer + "/uav:instanceOfDeclaration/0");
        }

        /// <summary>
        /// Rejects role substitution even if both templates use the same ObjectType document.
        /// </summary>
        [Test]
        public void SameComponentTypeDoesNotSupplyAnotherTemplatesAssignment()
        {
            using WotDocument occurrence = ReadComponent(
                "\"uav:instanceOfDeclaration\":[\"parent.tm.json?rev=1#/links/1/uav:declaration\"]");
            AssertFailure(VerifyComponent(occurrence, AuthorizeComponent(occurrence, [TemplatePointer])),
                WotDiagnosticCode.ValidationError, LinkPointer + "/uav:instanceOfDeclaration");
        }

        /// <summary>
        /// Requires the child root and rejects changed bytes or correspondence stored on the child root.
        /// </summary>
        [Test]
        public void ExactChildPinMustMatchForwardHrefAndReceivedObjectBytes()
        {
            using WotDocument occurrence = ReadComponent("\"uav:instanceOfDeclaration\":[]");
            ComponentAuthority evidence = AuthorizeComponent(occurrence, ArrayOf<string>.Empty);
            DocumentPin otherLocation = evidence.Component with { Location = new Uri(s_child, "?rev=2") };
            AssertFailure(VerifyComponent(occurrence, evidence with { Component = otherLocation }),
                WotDiagnosticCode.UnresolvedTypeBinding, LinkPointer + "/href");
            AssertFailure(VerifyComponent(occurrence, evidence with
            {
                ComponentUtf8 = ByteString.From(WotTestData.Utf8(ChildJson + "\n"))
            }), WotDiagnosticCode.DigestMismatch, LinkPointer + "/href");

            AssertFailure(VerifyComponent(occurrence, AuthorizeComponent(occurrence, ArrayOf<string>.Empty,
                    "{\"@type\":\"Thing\",\"uav:instanceOfDeclaration\":[]}")),
                WotDiagnosticCode.ValidationError, LinkPointer + "/href");
            AssertFailure(VerifyComponent(occurrence, AuthorizeComponent(occurrence, ArrayOf<string>.Empty,
                    "{\"@type\":[\"Thing\",\"uav:variable\"]}")),
                WotDiagnosticCode.ValidationError, LinkPointer + "/href");
            AssertFailure(VerifyComponent(occurrence, AuthorizeComponent(occurrence, ArrayOf<string>.Empty,
                    "{\"@type\":\"tm:ThingModel\"}")),
                WotDiagnosticCode.ValidationError, LinkPointer + "/href");
        }

        /// <summary>
        /// Does not treat a NodeId or nested pointer as a link to a child TD root.
        /// </summary>
        [TestCase("i=1001")]
        [TestCase("./axis.td.json?rev=1#/properties/position")]
        [TestCase("#")]
        public void ComponentHrefMustNameTheChildDocumentRoot(string href)
        {
            using WotDocument occurrence = ReadComponent("\"uav:instanceOfDeclaration\":[]", href: href);
            AssertFailure(VerifyComponent(occurrence, AuthorizeComponent(occurrence, ArrayOf<string>.Empty)),
                WotDiagnosticCode.ValidationError, LinkPointer);
        }

        /// <summary>
        /// Exposes a verified edge even when role correspondence is omitted, without claiming an empty assignment.
        /// </summary>
        [Test]
        public void ForwardChildEvidenceIsIndependentOfOmittedOrEmptyAssignment()
        {
            using WotDocument omitted = ReadComponent("\"title\":\"unassigned\"", relation: "base:HasComponent");
            using WotDocument empty = ReadComponent("\"uav:instanceOfDeclaration\":[]");
            ComponentAuthority emptyAuthority = AuthorizeComponent(empty, ArrayOf<string>.Empty);
            WotConversionResult<Fact> absent = VerifyComponent(omitted, emptyAuthority with { Parent = null });
            WotConversionResult<Fact> verified = VerifyComponent(empty, emptyAuthority);
            Assert.That(absent.Success, Is.True, string.Join("; ", absent.Diagnostics));
            Assert.That(verified.Success, Is.True, string.Join("; ", verified.Diagnostics));
            Assert.Multiple(() =>
            {
                Assert.That(absent.Value!.State, Is.EqualTo(Assertion.Omitted));
                Assert.That(absent.Value.Parent, Is.Null);
                Assert.That(verified.Value!.State, Is.EqualTo(Assertion.Empty));
                Assert.That(verified.Value.Parent, Is.Not.Null);
                Assert.That(absent.Value.Component, Is.EqualTo(verified.Value.Component));
            });
            AssertFailure(VerifyComponent(empty, emptyAuthority with { Parent = null }),
                WotDiagnosticCode.UnresolvedTypeBinding, LinkPointer + "/uav:instanceOfDeclaration");
        }

        /// <summary>
        /// Allows a downstream consumer to join exact representation pins without losing URI identity.
        /// </summary>
        [Test]
        public void DocumentPinEqualityUsesTheFullLocationAndTheDigestOctets()
        {
            using WotDocument occurrence = ReadComponent("\"title\":\"unassigned\"");
            DocumentPin pin = AuthorizeComponent(occurrence, default).Component with
            {
                Location = new Uri("https://one@models.example/td/axis.td.json?rev=1")
            };
            DocumentPin equivalent = pin with { Sha256 = pin.Sha256.ToUpperInvariant() };
            DocumentPin differentAuthority = pin with
            {
                Location = new Uri("https://two@models.example/td/axis.td.json?rev=1")
            };
            Assert.Multiple(() =>
            {
                Assert.That(pin, Is.EqualTo(equivalent));
                Assert.That(pin.GetHashCode(), Is.EqualTo(equivalent.GetHashCode()));
                Assert.That(pin, Is.Not.EqualTo(differentAuthority));
                Assert.That(pin, Is.Not.EqualTo(pin with { Location = new Uri(pin.Location, "?rev=2") }));
                Assert.That(pin, Is.Not.EqualTo(pin with { Sha256 = Sha256(WotTestData.Utf8(ChildJson + "\n")) }));
            });
        }

        private static WotDocument ReadOccurrence(string member)
        {
            return WotDocument.Parse(WotTestData.Utf8(
                "{\"@type\":\"Thing\",\"base\":\"https://interaction.example/\",\"properties\":{\"value\":{" +
                member +
                "}}}"));
        }

        private static ParentAuthority Authorize(
            WotDocument occurrence, ArrayOf<string> pointers, string parentJson = ParentJson)
        {
            byte[] bytes = WotTestData.Utf8(parentJson);
            return new ParentAuthority(
                new DocumentPin(s_location, Sha256(occurrence.Utf8Json.ToArray())),
                OccurrencePointer,
                new DocumentPin(s_parent, Sha256(bytes)),
                ByteString.From(bytes),
                pointers);
        }

        private static WotConversionResult<Fact> Verify(WotDocument occurrence, ParentAuthority? authority)
        {
            return VerifyDirectAffordance(occurrence, s_location, OccurrencePointer, authority);
        }

        private static WotDocument ReadComponent(
            string member,
            string relation = "ua:HasComponent",
            string refId = "",
            string href = "./axis.td.json?rev=1#")
        {
            return WotDocument.Parse(WotTestData.Utf8($$"""
                {
                    "@type":"Thing",
                    "@context":{"base":"http://opcfoundation.org/UA/","misleading":"urn:other:"},
                    "base":"https://interaction.example/",
                    "links":[
                        {"rel":"{{relation}}","href":"{{href}}",{{member}}{{refId}}
                        }
                    ]
                }
                """));
        }

        private static ComponentAuthority AuthorizeComponent(
            WotDocument occurrence, ArrayOf<string> pointers, string child = ChildJson, Uri? occurrenceLocation = null)
        {
            byte[] bytes = WotTestData.Utf8(child);
            ParentAuthority parent = Authorize(occurrence, pointers, ComponentParentJson) with
            {
                OccurrencePointer = LinkPointer,
                Occurrence = new DocumentPin(occurrenceLocation ?? s_location, Sha256(occurrence.Utf8Json.ToArray()))
            };
            return new ComponentAuthority(new DocumentPin(s_child, Sha256(bytes)), ByteString.From(bytes), parent);
        }

        private static WotConversionResult<Fact> VerifyComponent(WotDocument occurrence, ComponentAuthority authority)
        {
            return VerifyForwardComponent(occurrence, s_location, LinkPointer, authority);
        }

        private static void AssertFailure(WotConversionResult<Fact> result, WotDiagnosticCode code, string pointer)
        {
            Assert.Multiple(() =>
            {
                Assert.That(result.Success, Is.False);
                Assert.That(result.Value, Is.Null);
                Assert.That(result.Diagnostics, Has.Count.EqualTo(1));
                Assert.That(result.Diagnostics[0].Code, Is.EqualTo(code));
                Assert.That(result.Diagnostics[0].Location?.JsonPointer, Is.EqualTo(pointer));
            });
        }

        private static string Sha256(byte[] bytes)
        {
#if NET6_0_OR_GREATER
            byte[] hash = SHA256.HashData(bytes);
#else
            using var sha = SHA256.Create();
            byte[] hash = sha.ComputeHash(bytes);
#endif
            return CoreUtils.ToHexString(hash).ToLowerInvariant();
        }

        private const string OccurrencePointer = "/properties/value";
        private const string AnnotationPointer = OccurrencePointer + "/uav:instanceOfDeclaration";
        private const string LinkPointer = "/links/0";
        private const string TemplatePointer = "/links/0/uav:declaration";
        private const string OtherTemplatePointer = "/links/1/uav:declaration";

        private const string ChildJson =
            """
            {"@type":"Thing","links":[{"rel":"type","href":"axis.tm.json"}]}
            """;

        private const string ComponentParentJson =
            """
            {
                "@type":"tm:ThingModel",
                "links":[
                    {"rel":"ua:HasComponent","href":"axis.tm.json","uav:declaration":{"uav:browseName":"First"}},
                    {"rel":"ua:HasComponent","href":"axis.tm.json","uav:declaration":{"uav:browseName":"Second"}},
                    {"rel":"ua:Organizes","href":"axis.tm.json","uav:declaration":{"uav:browseName":"Invalid"}},
                    {"rel":"ua:HasComponent","href":"axis.tm.json","uav:declaration":{"uav:browseName":"bad:Name"}}
                ],
                "properties":{"p":{}}
            }
            """;

        private const string ParentJson =
            """
            {
                "@type":"tm:ThingModel",
                "properties":{
                    "z":{"type":"number","properties":{"same":{"type":"number"}}},
                    "a/b~\u00e9":{"type":"number"}
                },
                "actions":{"z":{}}
            }
            """;

        private static readonly Uri s_location = new("https://models.example/td/device.td.json");
        private static readonly Uri s_parent = new("https://models.example/td/parent.tm.json?rev=1");
        private static readonly Uri s_child = new("https://models.example/td/axis.td.json?rev=1");
        private static readonly string[] s_orderedPointers = ["/properties/a~1b~0\u00e9", "/properties/z"];
    }
}
