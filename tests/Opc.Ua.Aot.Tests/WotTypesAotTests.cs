// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using Opc.Ua.Export;
using Opc.Ua.Wot;
using static Opc.Ua.Types.Tests.Wot.WotTypeModelTestInputs;

namespace Opc.Ua.Aot.Tests
{
    /// <summary>
    /// Tests standalone WoT type model identity under NativeAOT.
    /// </summary>
    public sealed class WotTypesAotTests
    {
        /// <summary>
        /// Uses the type's direct owner for the portable ID and its first nonempty revision attribute.
        /// </summary>
        [Test]
        [Arguments("  release A  ", "1.2.3", "  release A  ")]
        [Arguments("", "1.2.3", "1.2.3")]
        [Arguments(null, null, "2026-01-01T00:00:00Z")]
        public async Task StandaloneTypeUsesOwningModelIdentityAndRevisionAsync(
            string? version,
            string? modelVersion,
            string expectedVersion)
        {
            UANodeSet source = CreateNodeSet("ns=2;i=0001001");
            ModelTableEntry owner = source.Models![1];
            owner.Version = version;
            owner.ModelVersion = modelVersion;
            owner.PublicationDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            owner.PublicationDateSpecified = true;

            WotConversionResult<WotDocument> result = WotNodeSetConverter.FromNodeSetTypeModel(source);
            using WotDocument? model = result.Value;

            await Assert.That(result.Success).IsTrue();
            await Assert.That(model!.Id).IsEqualTo("urn:opcua:wot:model:urn%3Aexample%3Apump:i=1001");
            await Assert.That(model.RootElement.GetProperty("version").GetProperty("model").GetString())
                .IsEqualTo(expectedVersion);
        }

        /// <summary>
        /// Refuses to substitute an imported Model or an explicit legacy hint for a direct owner.
        /// </summary>
        [Test]
        public async Task StandaloneTypeRejectsDependencyOnlyOwnershipAsync()
        {
            UANodeSet source = CreateNodeSet("ns=2;i=1001");
            ModelTableEntry[] models = source.Models!;
            source.Models = [models[0]];

            WotConversionResult<WotDocument> result =
                WotNodeSetConverter.FromNodeSetTypeModel(source, legacyOwner: models[1]);
            using WotDocument? model = result.Value;

            await Assert.That(result.Success).IsFalse();
            await Assert.That(model).IsNull();
            WotDiagnostic failure = result.Diagnostics.Single(diagnostic => diagnostic.Code ==
                WotDiagnosticCode.InvalidTypeBinding);
            await Assert.That(failure.Location?.JsonPointer).IsEqualTo("/id");
        }
    }
}
