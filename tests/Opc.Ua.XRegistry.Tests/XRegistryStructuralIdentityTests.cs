// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using NUnit.Framework;

namespace Opc.Ua.XRegistry.Tests
{
    /// <summary>
    /// Structural assertions for Cloud C02a. C02b owns the live Browse and TypeDefinition oracles.
    /// </summary>
    [TestFixture]
    [Category("XRegistry")]
    public sealed class XRegistryStructuralIdentityTests
    {
        /// <summary>
        /// Checks exact keys and Xids for equal identifiers in different collection and Registry scopes.
        /// </summary>
        [Test]
        [Property("CU", "XREG-Collections, XREG-Group, XREG-Identity")]
        [Property("CTT", "XREG-CTT-002, XREG-CTT-086, XREG-CTT-120, XREG-CTT-210")]
        public void EqualLeafIdsRemainDistinctAcrossCollectionsAndParents()
        {
            var root = XRegistryEntityKey.CreateRegistry("root:primary");
            var otherRoot = XRegistryEntityKey.CreateRegistry("root:standby");
            var left = XRegistryCollectionKey.ForGroups(root, "devices");
            var right = XRegistryCollectionKey.ForGroups(root, "sources");
            var group = XRegistryEntityKey.CreateGroup(left, "Pump");
            var peer = XRegistryEntityKey.CreateGroup(right, "Pump");
            var otherGroup = XRegistryEntityKey.CreateGroup(left, "Valve");
            var primary = XRegistryCollectionKey.ForResources(group, "schemas");
            var secondary = XRegistryCollectionKey.ForResources(group, "manifests");
            var resource = XRegistryEntityKey.CreateResource(primary, "Shared");
            var otherCollectionResource = XRegistryEntityKey.CreateResource(secondary, "Shared");
            var otherGroupResource = XRegistryEntityKey.CreateResource(
                XRegistryCollectionKey.ForResources(otherGroup, "schemas"), "Shared");
            var otherRegistryGroup = XRegistryEntityKey.CreateGroup(
                XRegistryCollectionKey.ForGroups(otherRoot, "devices"), "Pump");
            var version = XRegistryEntityKey.CreateVersion(resource, "Current");

            Assert.That(root.Xid, Is.EqualTo("/"));
            Assert.That(group.Xid, Is.EqualTo("/devices/Pump"));
            Assert.That(peer.Xid, Is.EqualTo("/sources/Pump"));
            Assert.That(group, Is.Not.EqualTo(peer));
            Assert.That(otherRegistryGroup.Xid, Is.EqualTo(group.Xid));
            Assert.That(otherRegistryGroup, Is.Not.EqualTo(group));
            Assert.That(resource.Xid, Is.EqualTo("/devices/Pump/schemas/Shared"));
            Assert.That(otherCollectionResource.Xid, Is.EqualTo("/devices/Pump/manifests/Shared"));
            Assert.That(otherGroupResource.Xid, Is.EqualTo("/devices/Valve/schemas/Shared"));
            Assert.That(version.Xid, Is.EqualTo("/devices/Pump/schemas/Shared/versions/Current"));
            Assert.That(version.Parent, Is.EqualTo(resource));
            Assert.That(resource.Parent, Is.EqualTo(group));
            Assert.That(group.Parent, Is.EqualTo(root));
            Assert.That(version.Registry, Is.EqualTo(root));

            var byKey = new Dictionary<XRegistryEntityKey, string>
            {
                [resource] = "schema",
                [otherCollectionResource] = "manifest",
                [otherGroupResource] = "valve"
            };
            Assert.That(byKey, Has.Count.EqualTo(3));
            Assert.That(byKey[XRegistryEntityKey.CreateResource(primary, "Shared")], Is.EqualTo("schema"));
            Assert.That(byKey.ContainsKey(XRegistryEntityKey.CreateResource(primary, "shared")), Is.False);
            Assert.That(XRegistryEntityKey.CreateVersion(otherCollectionResource, "Current"), Is.Not.EqualTo(version));
        }

        /// <summary>
        /// Checks that only the specified role can occupy each owner or child position.
        /// </summary>
        [Test]
        [Property("CU", "XREG-Collections, XREG-Group, XREG-Identity")]
        [Property("CTT", "XREG-CTT-082")]
        public void FactoriesRejectInvalidOwnershipAndRoles()
        {
            XRegistryCollectionKey resources = CreateResourceCollection();
            XRegistryEntityKey group = resources.Owner;
            XRegistryCollectionKey groups = group.OwningCollection!;
            XRegistryEntityKey root = groups.Owner;
            var resource = XRegistryEntityKey.CreateResource(resources, "Shared");
            var version = XRegistryEntityKey.CreateVersion(resource, "1");

            Assert.That(() => XRegistryCollectionKey.ForGroups(group, "devices"), Throws.ArgumentException);
            Assert.That(() => XRegistryCollectionKey.ForResources(root, "schemas"), Throws.ArgumentException);
            Assert.That(() => XRegistryCollectionKey.ForResources(resource, "schemas"), Throws.ArgumentException);
            Assert.That(() => XRegistryEntityKey.CreateGroup(resources, "Pump"), Throws.ArgumentException);
            Assert.That(() => XRegistryEntityKey.CreateResource(groups, "Shared"), Throws.ArgumentException);
            Assert.That(() => XRegistryEntityKey.CreateMetadataResource(groups, "Shared"), Throws.ArgumentException);
            Assert.That(() => XRegistryEntityKey.CreateVersion(group, "1"), Throws.ArgumentException);
            Assert.That(() => XRegistryEntityKey.CreateVersion(version, "1"), Throws.ArgumentException);
            Assert.That(() => XRegistryVersionSelection.ForDefault(version), Throws.ArgumentException);
        }

        /// <summary>
        /// Verifies the exact plural key used by R05 constraints is scoped to the specific Group.
        /// </summary>
        [Test]
        [Property("CU", "XREG-Group")]
        [Property("CTT", "XREG-CTT-082")]
        [Property("Contract", "R05")]
        public void ConstraintCollectionLookupDoesNotUseFolderNameOrAnotherGroup()
        {
            XRegistryCollectionKey schemas = CreateResourceCollection();
            XRegistryEntityKey group = schemas.Owner;
            var otherGroup = XRegistryEntityKey.CreateGroup(group.OwningCollection!, "Valve");
            var constraints = new Dictionary<XRegistryCollectionKey, string>
            {
                [schemas] = "schema format",
                [XRegistryCollectionKey.ForResources(group, "manifests")] = "manifest format",
                [XRegistryCollectionKey.ForResources(otherGroup, "schemas")] = "valve format"
            };

            Assert.That(constraints[XRegistryCollectionKey.ForResources(group, "schemas")],
                Is.EqualTo("schema format"));
            Assert.That(constraints[XRegistryCollectionKey.ForResources(otherGroup, "schemas")],
                Is.EqualTo("valve format"));
            Assert.That(() => XRegistryCollectionKey.ForResources(group, "Schemas"), Throws.ArgumentException);
        }

        /// <summary>
        /// Checks that the exact key is compared through the observing Session's namespace table.
        /// </summary>
        [Test]
        [Property("CU", "XREG-Identity")]
        [Property("CTT", "XREG-CTT-085")]
        public void BrowseNameChecksResolvedNamespaceUriAndExactIdentifier()
        {
            const string xRegistry = "http://opcfoundation.org/UA/xRegistry/";
            const string domain = "urn:fixture:domain";
            var first = new NamespaceTable();
            ushort firstXRegistry = first.GetIndexOrAppend(xRegistry);
            ushort firstDomain = first.GetIndexOrAppend(domain);
            var second = new NamespaceTable();
            ushort secondDomain = second.GetIndexOrAppend(domain);
            ushort secondXRegistry = second.GetIndexOrAppend(xRegistry);
            ushort wrongCase = second.GetIndexOrAppend("http://opcfoundation.org/UA/xregistry/");
            XRegistryCollectionKey collection = CreateResourceCollection();
            var resource = XRegistryEntityKey.CreateResource(collection, "Shared");
            var version = XRegistryEntityKey.CreateVersion(resource, "Selected");
            var metadata = XRegistryEntityKey.CreateMetadataResource(collection, "Shared");
            var metadataVersion = XRegistryEntityKey.CreateVersion(metadata, "Selected");

            Assert.That(secondDomain, Is.EqualTo(firstXRegistry));
            Assert.That(secondXRegistry, Is.EqualTo(firstDomain));
            Assert.That(collection.Owner.MatchesBrowseName(new QualifiedName("Pump", firstXRegistry), first), Is.True);
            Assert.That(resource.MatchesBrowseName(new QualifiedName("Shared", firstXRegistry), first), Is.True);
            Assert.That(version.MatchesBrowseName(new QualifiedName("Selected", secondXRegistry), second), Is.True);
            Assert.That(metadata.MatchesBrowseName(new QualifiedName("Shared", firstXRegistry), first), Is.True);
            Assert.That(metadataVersion.MatchesBrowseName(new QualifiedName("Selected", secondXRegistry), second),
                Is.True);
            Assert.That(resource.MatchesBrowseName(new QualifiedName("Shared", firstXRegistry), second), Is.False);
            Assert.That(resource.MatchesBrowseName(new QualifiedName("Shared", wrongCase), second), Is.False);
            Assert.That(resource.MatchesBrowseName(new QualifiedName("Shared", 999), first), Is.False);
            Assert.That(resource.MatchesBrowseName(new QualifiedName("shared", firstXRegistry), first), Is.False);
            Assert.That(resource.Registry.MatchesBrowseName(
                new QualifiedName(resource.Registry.Identifier, firstXRegistry), first), Is.False);
        }

        /// <summary>
        /// Verifies that only effective-Model cardinality and the owner select the implicit collection.
        /// </summary>
        [Test]
        [Property("CU", "XREG-Collections, XREG-Registration")]
        [Property("CTT", "XREG-CTT-120, XREG-CTT-210")]
        public void ImplicitCollectionRejectsZeroAmbiguousAndWrongOwner()
        {
            XRegistryCollectionKey first = CreateResourceCollection();
            XRegistryEntityKey group = first.Owner;
            var second = XRegistryCollectionKey.ForResources(group, "manifests");
            XRegistryCollectionKey groupCollection = group.OwningCollection!;
            XRegistryEntityKey root = groupCollection.Owner;
            var otherGroupCollection = XRegistryCollectionKey.ForGroups(root, "sources");

            Assert.That(XRegistryCollectionSelection.SelectImplicit(root, [], out XRegistryCollectionKey? selected),
                Is.EqualTo((StatusCode)StatusCodes.BadInvalidArgument));
            Assert.That(selected, Is.Null);
            Assert.That(XRegistryCollectionSelection.SelectImplicit(root, [groupCollection], out selected),
                Is.EqualTo((StatusCode)StatusCodes.Good));
            Assert.That(selected, Is.EqualTo(groupCollection));
            Assert.That(XRegistryCollectionSelection.SelectImplicit(root, [groupCollection, otherGroupCollection],
                out selected), Is.EqualTo((StatusCode)StatusCodes.BadInvalidArgument));
            Assert.That(selected, Is.Null);
            Assert.That(XRegistryCollectionSelection.SelectImplicit(group, [second], out selected),
                Is.EqualTo((StatusCode)StatusCodes.Good));
            Assert.That(selected, Is.EqualTo(second));
            Assert.That(XRegistryCollectionSelection.SelectImplicit(group, [first, second], out selected),
                Is.EqualTo((StatusCode)StatusCodes.BadInvalidArgument));
            Assert.That(selected, Is.Null);
            Assert.That(XRegistryCollectionSelection.SelectImplicit(group, [groupCollection], out selected),
                Is.EqualTo((StatusCode)StatusCodes.BadInvalidArgument));
            Assert.That(selected, Is.Null);
        }

        /// <summary>
        /// Checks that exact and default reads retain distinct identities and never fall back to another Version.
        /// </summary>
        [Test]
        [Property("CU", "XREG-Identity, XREG-Registration, XREG-StructuredDocuments, XREG-VersionedMetadata")]
        [Property("CTT", "XREG-CTT-086, XREG-CTT-101, XREG-CTT-148, XREG-CTT-222")]
        [TestCase(false)]
        [TestCase(true)]
        public void VersionSelectionNeverSubstitutesDefaultOrForeignVersion(bool metadata)
        {
            XRegistryCollectionKey collection = CreateResourceCollection();
            XRegistryEntityKey resource = metadata
                ? XRegistryEntityKey.CreateMetadataResource(collection, "Shared")
                : XRegistryEntityKey.CreateResource(collection, "Shared");
            XRegistryEntityKey samePathWrongRole = metadata
                ? XRegistryEntityKey.CreateResource(collection, "Shared")
                : XRegistryEntityKey.CreateMetadataResource(collection, "Shared");
            var first = XRegistryEntityKey.CreateVersion(resource, "First");
            var second = XRegistryEntityKey.CreateVersion(resource, "Second");
            var wrongCase = XRegistryEntityKey.CreateVersion(resource, "first");
            var wrongRole = XRegistryEntityKey.CreateVersion(samePathWrongRole, "First");
            var exact = XRegistryVersionSelection.ForExact(resource, "First");
            var logical = XRegistryVersionSelection.ForDefault(resource);

            Assert.That(logical.Target, Is.EqualTo(resource));
            Assert.That(logical.Target.Role,
                Is.EqualTo(metadata ? XRegistryEntityRole.MetadataResource : XRegistryEntityRole.LogicalResource));
            Assert.That(exact.Target, Is.EqualTo(first));
            Assert.That(exact.Target.Role,
                Is.EqualTo(metadata ? XRegistryEntityRole.MetadataVersion : XRegistryEntityRole.ExactVersion));
            Assert.That(exact.Target, Is.Not.EqualTo(logical.Target));
            Assert.That(wrongRole.Xid, Is.EqualTo(first.Xid));
            Assert.That(first.Xid, Is.EqualTo("/devices/Pump/schemas/Shared/versions/First"));
            Assert.That(exact.ResolveExisting(first, out var selected), Is.EqualTo((StatusCode)StatusCodes.Good));
            Assert.That(selected, Is.EqualTo(first));
            foreach (XRegistryEntityKey? candidate in new[] { second, wrongCase, wrongRole, resource, null })
            {
                Assert.That(exact.ResolveExisting(candidate, out selected),
                    Is.EqualTo((StatusCode)StatusCodes.BadNotFound));
                Assert.That(selected, Is.Null);
            }
            Assert.That(logical.ResolveExisting(null, out selected), Is.EqualTo((StatusCode)StatusCodes.BadNotFound));
            Assert.That(selected, Is.Null);
            Assert.That(
                logical.ResolveExisting(wrongRole, out selected),
                Is.EqualTo((StatusCode)StatusCodes.BadNotFound));
            Assert.That(selected, Is.Null);
            Assert.That(logical.ResolveExisting(first, out selected), Is.EqualTo((StatusCode)StatusCodes.Good));
            Assert.That(selected, Is.EqualTo(first));
            Assert.That(logical.ResolveExisting(second, out selected), Is.EqualTo((StatusCode)StatusCodes.Good));
            Assert.That(selected, Is.EqualTo(second));
            Assert.That(logical.Target.Xid, Is.EqualTo("/devices/Pump/schemas/Shared"));
            Assert.That(() => XRegistryVersionSelection.ForExact(resource, string.Empty), Throws.ArgumentException);
        }

        /// <summary>
        /// Tests payload type reuse across roles and metadata Version placement without a fabricated native node.
        /// </summary>
        [Test]
        [Property("CU", "XREG-Group, XREG-Identity, XREG-MetadataResource, XREG-VersionedMetadata")]
        [Property("CTT", "XREG-CTT-005, XREG-CTT-082, XREG-CTT-087, XREG-CTT-222")]
        public void ConcretePlacementSeparatesPayloadAndMetadataRoles()
        {
            XRegistryCollectionKey collection = CreateResourceCollection();
            const string ns = "urn:fixture:model";
            var fileType = new ExpandedNodeId("Document", ns);
            var folderType = new ExpandedNodeId("DocumentVersions", ns);
            var metadataType = new ExpandedNodeId("Metadata", ns);
            var versionedMetadataType = new ExpandedNodeId("VersionedMetadata", ns);
            var versionType = new ExpandedNodeId("MetadataVersion", ns);
            var metadataFolderType = new ExpandedNodeId("MetadataVersions", ns);
            var payload = XRegistryResourcePlacement.ForPayload(collection, fileType, folderType);
            var metadata = XRegistryResourcePlacement.ForMetadata(collection, metadataType);
            var versioned = XRegistryResourcePlacement.ForVersionedMetadata(
                collection, versionedMetadataType, metadataFolderType, versionType);
            XRegistryEntityKey logicalFile = payload.CreateResource("Shared");
            XRegistryEntityKey logicalMetadata = metadata.CreateResource("Shared");
            var fileVersion = XRegistryEntityKey.CreateVersion(logicalFile, "Shared");
            var metadataVersion = XRegistryEntityKey.CreateVersion(logicalMetadata, "First");
            var otherCollectionResource = XRegistryEntityKey.CreateResource(
                XRegistryCollectionKey.ForResources(collection.Owner, "manifests"), "Shared");

            Assert.That(payload.GetTypeDefinition(logicalFile), Is.EqualTo(fileType));
            Assert.That(payload.GetTypeDefinition(fileVersion), Is.EqualTo(fileType));
            Assert.That(fileVersion.Identifier, Is.EqualTo(logicalFile.Identifier));
            Assert.That(fileVersion.Xid, Is.Not.EqualTo(logicalFile.Xid));
            Assert.That(payload.VersionsType, Is.EqualTo(folderType));
            Assert.That(metadata.GetTypeDefinition(logicalMetadata), Is.EqualTo(metadataType));
            Assert.That(metadata.GetTypeDefinition(metadataVersion).IsNull, Is.True);
            Assert.That(metadata.VersionsType.IsNull, Is.True);
            Assert.That(versioned.CreateResource("Shared"), Is.EqualTo(logicalMetadata));
            Assert.That(versioned.GetTypeDefinition(logicalMetadata), Is.EqualTo(versionedMetadataType));
            Assert.That(versioned.GetTypeDefinition(metadataVersion), Is.EqualTo(versionType));
            Assert.That(versioned.VersionsType, Is.EqualTo(metadataFolderType));
            Assert.That(() => versioned.GetTypeDefinition(fileVersion), Throws.ArgumentException);
            Assert.That(() => payload.GetTypeDefinition(logicalMetadata), Throws.ArgumentException);
            Assert.That(() => payload.GetTypeDefinition(otherCollectionResource), Throws.ArgumentException);
            Assert.That(() => XRegistryResourcePlacement.ForPayload(collection, new ExpandedNodeId(1u, 2), folderType),
                Throws.ArgumentException);
        }

        /// <summary>
        /// Verifies path segment validation at the identifier/collection boundaries without normalization.
        /// </summary>
        [Test]
        [Property("Contract", "Pinned Core Model plural names and Core id Attribute")]
        public void ExactKeysRejectMalformedSegmentsAndAcceptBoundaryLengths()
        {
            XRegistryCollectionKey collection = CreateResourceCollection();
            var versionOwner = XRegistryEntityKey.CreateResource(collection, "_Document:2026@Lab~1.0-RC");
            string maxIdentifier = new('A', 128);
            string maxCollection = new('a', 57);

            Assert.That(versionOwner.Xid, Is.EqualTo("/devices/Pump/schemas/_Document:2026@Lab~1.0-RC"));
            Assert.That(XRegistryEntityKey.CreateVersion(versionOwner, maxIdentifier).Identifier,
                Is.EqualTo(maxIdentifier));
            Assert.That(XRegistryCollectionKey.ForResources(collection.Owner, maxCollection).Name,
                Is.EqualTo(maxCollection));
            Assert.That(() => XRegistryEntityKey.CreateVersion(versionOwner, maxIdentifier + "A"),
                Throws.ArgumentException);
            Assert.That(() => XRegistryCollectionKey.ForResources(collection.Owner, maxCollection + "a"),
                Throws.ArgumentException);
            Assert.That(() => XRegistryEntityKey.CreateVersion(versionOwner, "@First"), Throws.ArgumentException);
            Assert.That(() => XRegistryEntityKey.CreateVersion(versionOwner, "first/second"), Throws.ArgumentException);
            Assert.That(() => XRegistryEntityKey.CreateVersion(versionOwner, "first%2Fsecond"),
                Throws.ArgumentException);
            Assert.That(() => XRegistryCollectionKey.ForResources(collection.Owner, "2schemas"),
                Throws.ArgumentException);
        }

        private static XRegistryCollectionKey CreateResourceCollection()
        {
            var root = XRegistryEntityKey.CreateRegistry("root:primary");
            var groups = XRegistryCollectionKey.ForGroups(root, "devices");
            var group = XRegistryEntityKey.CreateGroup(groups, "Pump");
            return XRegistryCollectionKey.ForResources(group, "schemas");
        }
    }
}
