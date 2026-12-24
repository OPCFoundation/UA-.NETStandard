// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using Opc.Ua.Server;
using Opc.Ua.XRegistry.Server;

namespace Opc.Ua.XRegistry.Tests
{
    /// <summary>
    /// Hosts the ordinary Registration manager with an explicitly declared single-collection fixture model.
    /// </summary>
    internal class RegistrationTestOwner(
        INodeProviderContext server, ApplicationConfiguration configuration, XRegistryServerOptions options)
        : XRegistryRegistrationNodeManager(server, configuration, Configure(options))
    {
        /// <summary>
        /// Identifies the published Registry Object used as the target of Group lifecycle Methods.
        /// </summary>
        public static NodeId RootId(XRegistryRegistrationNodeManager manager)
        {
            ushort ns = (ushort)manager.SystemContext.NamespaceUris.GetIndex(XRegistryWellKnown.XRegistryNamespaceUri);
            return new NodeId(XRegistryWellKnown.RegistryObject, ns);
        }

#if XREGISTRY_CLOUD436_REGISTRATION
        /// <summary>
        /// The fixture's concrete payload type, shared by logical and exact Resources.
        /// </summary>
        public const uint ResourceType = 65203;

        /// <summary>
        /// The fixture's concrete Versions folder type.
        /// </summary>
        public const uint VersionsType = 65204;

        /// <inheritdoc/>
        protected override void DefineAddressSpace(AddressSpaceDefinitionBuilder definition)
        {
            base.DefineAddressSpace(definition);
            definition.AddNodes(static context =>
            {
                ushort ns = (ushort)context.NamespaceUris.GetIndex(XRegistryWellKnown.XRegistryNamespaceUri);
                return new NodeStateCollection
                {
                    Type("FixtureRegistryType", kRegistry, ObjectTypeIds.RegistryType),
                    Type("FixtureGroupType", kGroup, ObjectTypeIds.GroupType),
                    Type("FixtureResourceType", ResourceType, ObjectTypeIds.ResourceType),
                    Type("FixtureVersionsType", VersionsType, ObjectTypeIds.ResourceVersionsType)
                };

                BaseObjectTypeState Type(string name, uint id, ExpandedNodeId basis) =>
                    new()
                    {
                        NodeId = new NodeId(id, ns),
                        BrowseName = new QualifiedName(name, ns),
                        DisplayName = new LocalizedText(name),
                        SuperTypeId = ExpandedNodeId.ToNodeId(basis, context.NamespaceUris)
                    };
            });
        }
#endif

        private static XRegistryServerOptions Configure(XRegistryServerOptions options)
        {
#if XREGISTRY_CLOUD436_REGISTRATION
            const string model = XRegistryWellKnown.XRegistryNamespaceUri;
            options.RegistrationModel = new XRegistryRegistrationModel(
                new ExpandedNodeId(kRegistry, model), new ExpandedNodeId(kGroup, model),
                new ExpandedNodeId(ResourceType, model), new ExpandedNodeId(VersionsType, model));
#endif
            return options;
        }

#if XREGISTRY_CLOUD436_REGISTRATION
        private const uint kRegistry = 65201;
        private const uint kGroup = 65202;
#endif
    }
}
