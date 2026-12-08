// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Scales.Server.Builders;
using Opc.Ua.Scales.Server.Runtime;
using static Opc.Ua.Scales.Tests.NodeCallbackTestExtensions;

namespace Opc.Ua.Scales.Tests
{
    /// <summary>
    /// The type-specific runtime of each OPC 40200 scale type, the modules,
    /// the scale system, statistics and recipes.
    /// </summary>
    [TestFixture]
    [Category("Scales")]
    [NonParallelizable]
    public sealed class ScaleTypeControllerTests
    {
        private ScalesServerFixture m_fixture = null!;

        [SetUp]
        public async Task SetUpAsync()
        {
            m_fixture = new ScalesServerFixture();
            await m_fixture.StartAsync().ConfigureAwait(false);
        }

        [TearDown]
        public async Task TearDownAsync()
        {
            await m_fixture.DisposeAsync().ConfigureAwait(false);
        }

        private ISystemContext Ctx => m_fixture.Context;

        private ValueTask<ScaleHandle> CreateAsync(ScaleKind kind, Action<IScaleBuilder>? extra = null, string name = "S")
        {
            return m_fixture.Manager.CreateScaleAsync(
                m_fixture.Name(name),
                kind,
                b =>
                {
                    ScalesNodeManagerTests.FullScale(b, name);
                    extra?.Invoke(b);
                });
        }

        private async Task<ServiceResult> CallAsync(MethodState? method, NodeId objectId, params Variant[] inputs)
        {
            Assert.That(method?.OnCall, Is.Not.Null, "the method is materialised and bound");
            return await method!.InvokeOnCallAsync(Ctx, objectId, inputs.ToArrayOf()).ConfigureAwait(false);
        }

        private static void AssertGood(ServiceResult result)
        {
            Assert.That(ServiceResult.IsGood(result), Is.True, result.ToString());
        }

        private static void AssertStatus(ServiceResult result, StatusCode expected)
        {
            Assert.That(result.StatusCode, Is.EqualTo(expected), result.ToString());
        }

        [Test]
        public async Task LossInWeightDischargesAndRefillsAsync()
        {
            ScaleHandle scale = await CreateAsync(ScaleKind.LossInWeight);
            LossInWeightController liw = scale.LossInWeight!;
            LossInWeightScaleState node = liw.Scale;

            AssertGood(await CallAsync(node.DischargeStart, node.NodeId));
            Assert.That(liw.Discharging, Is.True);
            AssertStatus(await CallAsync(node.DischargeStart, node.NodeId), StatusCodes.BadInvalidState);
            AssertGood(await CallAsync(node.DischargeStop, node.NodeId));
            AssertStatus(await CallAsync(node.DischargeStop, node.NodeId), StatusCodes.BadInvalidState);
            AssertGood(await CallAsync(node.RefillStart, node.NodeId));
            Assert.That(liw.Refilling, Is.True);
            AssertStatus(await CallAsync(node.RefillStart, node.NodeId), StatusCodes.BadInvalidState);
            liw.SetActivity(discharging: null, refilling: false);
            AssertStatus(await CallAsync(node.RefillStop, node.NodeId), StatusCodes.BadInvalidState);

            liw.PublishHopper(12.5, 40, binWeight: 100);
            Assert.That(node.HopperWeight!.WrappedValue.TryGetValue(out double hopper), Is.True);
            Assert.That(hopper, Is.EqualTo(12.5));
            Assert.That(scale.Continuous, Is.Not.Null, "a loss-in-weight scale is a continuous scale");
        }

        [Test]
        [CancelAfter(60000)]
        public async Task EquipmentReportsAreAtomicAgainstTheScaleLockAsync()
        {
            ScaleHandle scale = await CreateAsync(ScaleKind.LossInWeight);
            LossInWeightController liw = scale.LossInWeight!;
            LossInWeightScaleState node = liw.Scale;
            liw.SetActivity(discharging: true, refilling: false);

            // The equipment flips between two complete states; a method or an
            // Update block holds the scale lock and must never see half of one.
            const int iterations = 5000;
            Task equipment = Task.Run(() =>
            {
                for (int ii = 0; ii < iterations; ii++)
                {
                    liw.SetActivity(discharging: false, refilling: true);
                    liw.SetActivity(discharging: true, refilling: false);
                }
            });
            int torn = 0;
            Task observer = Task.Run(() =>
            {
                for (int ii = 0; ii < iterations; ii++)
                {
                    scale.Update(() =>
                    {
                        if (node.Discharging!.Value == node.Refilling!.Value)
                        {
                            torn++;
                        }
                    });
                }
            });
            await Task.WhenAll(equipment, observer);

            Assert.That(torn, Is.Zero, "an observer under the scale lock saw a half-applied SetActivity");
        }

        [Test]
        [CancelAfter(60000)]
        public async Task CalibrationReportsAreAtomicAgainstTheScaleLockAsync()
        {
            ScaleHandle scale = await CreateAsync(ScaleKind.Laboratory);
            LaboratoryController lab = scale.Laboratory!;
            LaboratoryScaleState node = lab.Scale;

            const int iterations = 5000;
            Task equipment = Task.Run(() =>
            {
                for (int ii = 0; ii < iterations; ii++)
                {
                    scale.Update(() =>
                    {
                        node.CalibrationRunning!.Value = true;
                        node.CalibrationNeeded!.Value = true;
                    });
                    lab.CompleteCalibration();
                }
            });
            int torn = 0;
            Task observer = Task.Run(() =>
            {
                for (int ii = 0; ii < iterations; ii++)
                {
                    scale.Update(() =>
                    {
                        if (node.CalibrationRunning!.Value != node.CalibrationNeeded!.Value)
                        {
                            torn++;
                        }
                    });
                }
            });
            await Task.WhenAll(equipment, observer);

            Assert.That(torn, Is.Zero, "an observer under the scale lock saw a half-applied CompleteCalibration");
            Assert.That(() => scale.Update(null!), Throws.ArgumentNullException);
        }

        [Test]
        public async Task ContinuousScaleTotalizesAndResetsAsync()
        {
            ScaleHandle scale = await CreateAsync(ScaleKind.Continuous, b => b.AddTotalizer("Shift"));
            ContinuousController continuous = scale.Continuous!;
            Assert.That(continuous.Totalizers, Has.Count.EqualTo(2), "master and shift totalizer");

            continuous.PublishFlow(120, load: 5, speed: 1.2, controlMagnitude: 55);
            continuous.Totalize(10);
            continuous.Totalize(2.5);
            TotalizerState master = continuous.Scale.MasterTotalizer!;
            Assert.That(continuous.TotalOf(master), Is.EqualTo(12.5));

            AssertGood(await CallAsync(master.ResetTotalizer, master.NodeId));
            Assert.That(continuous.TotalOf(master), Is.Zero);
            TotalizerState shift = continuous.Totalizers.ToArray()!.First(t => t != master);
            Assert.That(continuous.TotalOf(shift), Is.EqualTo(12.5), "the shift totalizer keeps its total");
            Assert.That(() => m_fixture.Manager.CreateScaleAsync(
                m_fixture.Name("NotContinuous"),
                ScaleKind.Simple,
                b => b.AddTotalizer("x")).AsTask(), Throws.InvalidOperationException);
        }

        [Test]
        public async Task PieceCountingReferencesAndCountsAsync()
        {
            ScaleHandle scale = await CreateAsync(
                ScaleKind.PieceCounting,
                b => b
                    .WithAllowedEngineeringUnits(ScaleUnits.Kilogram, ScaleUnits.Gram)
                    .WithProductionPreset(p => p.AllowSelection().AddProduct("Screws", new LocalizedText("M4")).Select("Screws")));
            PieceCountingController counting = scale.PieceCounting!;
            PieceCountingScaleState node = counting.Scale;
            var product = (PieceCountingProductState)scale.ProductionPreset!.ActiveProduct!;

            SetReferencePieceWeightMethodState setWeight = node.SetReferencePieceWeight!;
            AssertGood((await setWeight.OnCall!(new NodeCallbackContext(Ctx), setWeight, node.NodeId, 5, ScaleUnits.Gram)).ServiceResult);
            Assert.That(counting.ReferencePieceWeight, Is.EqualTo(0.005).Within(1e-12));
            AssertStatus((await setWeight.OnCall!(
                new NodeCallbackContext(Ctx),
                setWeight,
                node.NodeId,
                0,
                ScaleUnits.Gram)).ServiceResult, StatusCodes.BadOutOfRange);
            AssertStatus((await setWeight.OnCall!(
                new NodeCallbackContext(Ctx),
                setWeight,
                node.NodeId,
                5,
                ScaleUnits.Pound)).ServiceResult, StatusCodes.BadInvalidArgument);

            scale.PublishLoad(0.5);
            Assert.That(counting.CurrentPieceCount, Is.EqualTo(100UL));

            SetNumberOfReferencePiecesMethodState setCount = node.SetNumberOfReferencePieces!;
            AssertGood((await setCount.OnCall!(new NodeCallbackContext(Ctx), setCount, node.NodeId, 10)).ServiceResult);
            AssertStatus((await setCount.OnCall!(new NodeCallbackContext(Ctx), setCount, node.NodeId, 0)).ServiceResult, StatusCodes.BadOutOfRange);

            StartReferenceMethodState start = node.StartReference!;
            scale.PublishLoad(0.08);
            AssertGood((await start.OnCall!(new NodeCallbackContext(Ctx), start, node.NodeId, 20)).ServiceResult);
            Assert.That(counting.ReferencePieceWeight, Is.EqualTo(0.004).Within(1e-12));
            AssertStatus((await start.OnCall!(new NodeCallbackContext(Ctx), start, node.NodeId, 0)).ServiceResult, StatusCodes.BadOutOfRange);
            scale.PublishLoad(0);
            AssertStatus((await start.OnCall!(new NodeCallbackContext(Ctx), start, node.NodeId, 5)).ServiceResult, StatusCodes.BadInvalidState);

            product.AddSetTargetItemCount(Ctx);
            product.AddSetTargetPieceCount(Ctx);
        }

        [Test]
        public async Task PieceCountingLocalCallsMatchTheMethodsAsync()
        {
            ScaleHandle scale = await CreateAsync(
                ScaleKind.PieceCounting,
                b => b
                    .WithAllowedEngineeringUnits(ScaleUnits.Kilogram, ScaleUnits.Gram)
                    .WithProductionPreset(p => p.AllowSelection().AddProduct("Screws", new LocalizedText("M4")).Select("Screws")));
            PieceCountingController counting = scale.PieceCounting!;
            var product = (PieceCountingProductState)scale.ProductionPreset!.ActiveProduct!;

            // The local call takes the real weight, not the method's UInt32.
            AssertGood(counting.SetReferencePieceWeight(4.5, ScaleUnits.Gram));
            Assert.That(counting.ReferencePieceWeight, Is.EqualTo(0.0045).Within(1e-12));
            AssertStatus(counting.SetReferencePieceWeight(0), StatusCodes.BadOutOfRange);
            AssertStatus(counting.SetReferencePieceWeight(double.NaN), StatusCodes.BadOutOfRange);
            AssertStatus(counting.SetReferencePieceWeight(5, ScaleUnits.Pound), StatusCodes.BadInvalidArgument);
            scale.PublishLoad(0.45);
            Assert.That(counting.CurrentPieceCount, Is.EqualTo(100UL));

            AssertGood(counting.SetNumberOfReferencePieces(10));
            Assert.That(product.NumberOfReferencePieces!.WrappedValue.TryGetValue(out uint pieces), Is.True);
            Assert.That(pieces, Is.EqualTo(10u));
            AssertStatus(counting.SetNumberOfReferencePieces(0), StatusCodes.BadOutOfRange);

            scale.PublishLoad(0.08);
            AssertGood(counting.StartReference(20));
            Assert.That(counting.ReferencePieceWeight, Is.EqualTo(0.004).Within(1e-12));

            scale.CommandInterceptor = command => command == ScaleCommand.StartReference
                ? ServiceResult.Create(StatusCodes.BadUserAccessDenied, "interlocked")
                : ServiceResult.Good;
            AssertStatus(counting.StartReference(20), StatusCodes.BadUserAccessDenied);
        }

        [Test]
        public async Task PieceCountingTotalsTrackSuccessfulRegistrationsAndResetOnProductChangeAsync()
        {
            ScaleHandle scale = await CreateAsync(
                ScaleKind.PieceCounting,
                b => b
                    .WithAllowedEngineeringUnits(ScaleUnits.Kilogram, ScaleUnits.Gram)
                    .WithPieceCountingTotals()
                    .WithProductionPreset(p => p
                        .AllowSelection()
                        .AddProduct("A", new LocalizedText("A"))
                        .AddProduct("B", new LocalizedText("B"))
                        .Select("A")));
            Assert.That(scale.Scale.RegisterWeight, Is.Not.Null);
            Assert.That(scale.Scale.RegisteredWeight, Is.Not.Null);
            PieceCountingController counting = scale.PieceCounting!;
            var first = (PieceCountingProductState)scale.ProductionPreset!.Find("A")!;
            var second = (PieceCountingProductState)scale.ProductionPreset.Find("B")!;
            AssertGood(counting.SetReferencePieceWeight(0.001));

            scale.PublishLoad(0.05);
            AssertGood(scale.RegisterWeight());
            Assert.That(first.RegisteredPieceCount!.WrappedValue.TryGetValue(out uint registeredCount), Is.True);
            Assert.That(registeredCount, Is.EqualTo(50u));
            Assert.That(first.TotalizedItemCount!.WrappedValue.TryGetValue(out uint totalCount), Is.True);
            Assert.That(totalCount, Is.EqualTo(50u));
            Assert.That(first.TotalizedWeight!.Value.Net, Is.EqualTo(0.05).Within(1e-12));

            scale.PublishLoad(0.04);
            AssertGood(await scale.RegisterWeightAsync().ConfigureAwait(false));
            Assert.That(first.TotalizedItemCount.WrappedValue.TryGetValue(out totalCount), Is.True);
            Assert.That(totalCount, Is.EqualTo(90u));
            Assert.That(first.TotalizedWeight.Value.Net, Is.EqualTo(0.09).Within(1e-12));

            AssertGood(scale.ProductionPreset.Switch("B"));
            Assert.That(second.TotalizedItemCount!.WrappedValue.TryGetValue(out totalCount), Is.True);
            Assert.That(totalCount, Is.Zero, "selecting a product clears its previous totals");
            Assert.That(second.TotalizedWeight!.Value.Net, Is.Zero);
            AssertGood(counting.SetReferencePieceWeight(0.002));
            scale.PublishLoad(0.06);
            AssertGood(await scale.RegisterWeightAsync().ConfigureAwait(false));
            Assert.That(second.TotalizedItemCount.WrappedValue.TryGetValue(out totalCount), Is.True);
            Assert.That(totalCount, Is.EqualTo(30u));

            AssertGood(scale.ProductionPreset.Switch("A"));
            Assert.That(first.TotalizedItemCount.WrappedValue.TryGetValue(out totalCount), Is.True);
            Assert.That(totalCount, Is.Zero, "returning to a product starts a new production total");
            Assert.That(first.TotalizedWeight.Value.Net, Is.Zero);

            scale.PublishLoad(0.05);
            AssertGood(await scale.RegisterWeightAsync().ConfigureAwait(false));
            Assert.That(first.TotalizedItemCount.WrappedValue.TryGetValue(out totalCount), Is.True);
            Assert.That(totalCount, Is.EqualTo(50u));
            AssertGood(await counting.ResetTotalsAsync("A").ConfigureAwait(false));
            Assert.That(first.TotalizedItemCount.WrappedValue.TryGetValue(out totalCount), Is.True);
            Assert.That(totalCount, Is.Zero);
            Assert.That(first.TotalizedWeight.Value.Net, Is.Zero);

            AssertGood(scale.ProductionPreset.Switch("B"));
            Assert.That(second.TotalizedItemCount.WrappedValue.TryGetValue(out totalCount), Is.True);
            Assert.That(totalCount, Is.Zero, "selecting a product clears its previous accumulation");
            Assert.That(second.TotalizedWeight.Value.Net, Is.Zero);
        }

        [Test]
        public async Task PieceCountingTotalsIgnoreFailedAndCancelledRegistrationsAsync()
        {
            ScaleHandle scale = await CreateAsync(
                ScaleKind.PieceCounting,
                b => b
                    .WithAllowedEngineeringUnits(ScaleUnits.Kilogram, ScaleUnits.Gram)
                    .WithPieceCountingTotals()
                    .WithProductionPreset(p => p
                        .AllowSelection()
                        .AddProduct("Screws", new LocalizedText("M4"))
                        .Select("Screws")));
            PieceCountingController counting = scale.PieceCounting!;
            var product = (PieceCountingProductState)scale.ProductionPreset!.ActiveProduct!;
            AssertGood(counting.SetReferencePieceWeight(0.001));

            scale.PublishLoad(0.03);
            AssertGood(await scale.RegisterWeightAsync().ConfigureAwait(false));
            Assert.That(product.TotalizedItemCount!.WrappedValue.TryGetValue(out uint totalCount), Is.True);
            Assert.That(totalCount, Is.EqualTo(30u));
            Assert.That(product.TotalizedWeight!.Value.Net, Is.EqualTo(0.03).Within(1e-12));

            scale.PublishLoad(0.003, stable: false);
            AssertStatus(await scale.RegisterWeightAsync().ConfigureAwait(false), StatusCodes.BadInvalidState);
            Assert.That(product.TotalizedItemCount.WrappedValue.TryGetValue(out totalCount), Is.True);
            Assert.That(totalCount, Is.EqualTo(30u));
            Assert.That(product.TotalizedWeight.Value.Net, Is.EqualTo(0.03).Within(1e-12));

            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            product.TotalizedItemCount.OnStateChangedAsync = async (_, _, _, _) =>
            {
                entered.TrySetResult(true);
                await release.Task.ConfigureAwait(false);
            };

            try
            {
                Task<ServiceResult> pendingReset = counting.ResetTotalsAsync("Screws").AsTask();
                Assert.That(await entered.Task.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false), Is.True);
                using var cancellation = new CancellationTokenSource();
                Task<ServiceResult> pendingRegistration = scale.RegisterWeightAsync(cancellation.Token).AsTask();
                cancellation.Cancel();
                await Assert.CatchAsync<OperationCanceledException>(async () =>
                    await pendingRegistration.ConfigureAwait(false));
                release.TrySetResult(true);
                AssertGood(await pendingReset.ConfigureAwait(false));
            }
            finally
            {
                release.TrySetResult(true);
                product.TotalizedItemCount.OnStateChangedAsync = null;
            }

            Assert.That(product.TotalizedItemCount.WrappedValue.TryGetValue(out totalCount), Is.True);
            Assert.That(totalCount, Is.Zero);
            Assert.That(product.TotalizedWeight.Value.Net, Is.Zero);
        }

        [Test]
        public async Task PieceCountingRegistrationWithoutReferenceStillAddsWeightOnlyAsync()
        {
            ScaleHandle scale = await CreateAsync(
                ScaleKind.PieceCounting,
                b => b
                    .WithAllowedEngineeringUnits(ScaleUnits.Kilogram, ScaleUnits.Gram)
                    .WithPieceCountingTotals()
                    .WithProductionPreset(p => p
                        .AllowSelection()
                        .AddProduct("Screws", new LocalizedText("M4"))
                        .Select("Screws")));
            var product = (PieceCountingProductState)scale.ProductionPreset!.Find("Screws")!;

            scale.PublishLoad(0.03);
            AssertGood(await scale.RegisterWeightAsync().ConfigureAwait(false));
            Assert.That(product.TotalizedWeight!.Value.Net, Is.EqualTo(0.03).Within(1e-12));
            Assert.That(product.RegisteredPieceCount!.StatusCode, Is.EqualTo(StatusCodes.BadNoData));
            Assert.That(product.TotalizedItemCount!.WrappedValue.TryGetValue(out uint totalCount), Is.True);
            Assert.That(totalCount, Is.Zero, "a missing reference weight cannot produce a piece count");
        }

        [Test]
        public async Task PieceCountingProductTargetsCanBeSetAsync()
        {
            ScaleHandle scale = await CreateAsync(
                ScaleKind.PieceCounting,
                b => b.WithProductionPreset(p => p.AddProduct(
                    "Nuts",
                    new LocalizedText("M6"),
                    (ctx, product) =>
                    {
                        var pieces = (PieceCountingProductState)product;
                        pieces.AddSetTargetItemCount(ctx);
                        pieces.AddSetTargetPieceCount(ctx);
                    })));
            var product = (PieceCountingProductState)scale.ProductionPreset!.Find("Nuts")!;
            AssertGood((await product.SetTargetItemCount!.OnCall!(
                new NodeCallbackContext(Ctx),
                product.SetTargetItemCount,
                product.NodeId,
                12)).ServiceResult);
            Assert.That(product.TargetItemCount!.WrappedValue.TryGetValue(out uint items), Is.True);
            Assert.That(items, Is.EqualTo(12u));
            AssertGood((await product.SetTargetPieceCount!.OnCall!(
                new NodeCallbackContext(Ctx),
                product.SetTargetPieceCount,
                product.NodeId,
                50,
                2,
                1)).ServiceResult);
            Assert.That(product.TargetPieceCount!.PlusTolerance, Is.Not.Null);
        }

        [Test]
        public async Task LaboratoryShieldsLevelingCalibrationAndIonisatorAsync()
        {
            ScaleHandle scale = await CreateAsync(ScaleKind.Laboratory);
            LaboratoryController lab = scale.Laboratory!;
            LaboratoryScaleState node = lab.Scale;

            CloseDraftShieldsMethodState close = node.CloseDraftShields!;
            OpenDraftShieldsMethodState open = node.OpenDraftShields!;
            AssertGood((await close.OnCall!(new NodeCallbackContext(Ctx), close, node.NodeId, DraftShieldType.All_3)).ServiceResult);
            Assert.That(node.DraftShieldLeftClosed!.Value, Is.True);
            Assert.That(node.DraftShieldRightClosed!.Value, Is.True);
            Assert.That(node.DraftShieldTopClosed!.Value, Is.True);
            AssertGood((await open.OnCall!(new NodeCallbackContext(Ctx), open, node.NodeId, DraftShieldType.Top_2)).ServiceResult);
            Assert.That(node.DraftShieldTopClosed.Value, Is.False);
            AssertGood((await open.OnCall!(new NodeCallbackContext(Ctx), open, node.NodeId, DraftShieldType.Left_1)).ServiceResult);
            AssertGood((await open.OnCall!(new NodeCallbackContext(Ctx), open, node.NodeId, DraftShieldType.Right_0)).ServiceResult);
            AssertStatus((await open.OnCall!(
                new NodeCallbackContext(Ctx),
                open,
                node.NodeId,
                (DraftShieldType)9)).ServiceResult, StatusCodes.BadInvalidArgument);

            AssertGood(await CallAsync(node.StartLeveling, node.NodeId));
            Assert.That(node.LevelingRunning!.Value, Is.True);
            AssertStatus(await CallAsync(node.StartLeveling, node.NodeId), StatusCodes.BadInvalidState);
            lab.CompleteLeveling();
            Assert.That(node.LevelingRunning.Value, Is.False);

            lab.SetCalibrationNeeded(true);
            lab.CompleteImmediately = true;
            AssertGood(await CallAsync(node.StartCalibration, node.NodeId));
            Assert.That(node.CalibrationRunning!.Value, Is.False);
            Assert.That(node.CalibrationNeeded!.Value, Is.False);

            AssertGood(await CallAsync(node.StartIonisator, node.NodeId));
            Assert.That(node.IonisatorRunning!.Value, Is.True);
            AssertGood(await CallAsync(node.StopIonisator, node.NodeId));
            Assert.That(node.IonisatorRunning.Value, Is.False);
        }

        [Test]
        public async Task LaboratoryWithoutShieldsReportsNotSupportedAsync()
        {
            ScaleHandle scale = await m_fixture.Manager.CreateScaleAsync(
                m_fixture.Name("Lab"),
                ScaleKind.Laboratory,
                b => b
                    .WithIdentification(ScalesNodeManagerTests.Identity("lab"))
                    .WithWeighingRange(new WeighingRangeDefinition(0, 0.2, 0.00001, 0.001))
                    .With<LaboratoryScaleState>((ctx, lab) => lab.AddOpenDraftShields(ctx)));
            LaboratoryScaleState node = scale.Laboratory!.Scale;
            AssertStatus(
                (await node.OpenDraftShields!.OnCall!(new NodeCallbackContext(Ctx), node.OpenDraftShields, node.NodeId, DraftShieldType.Top_2)).ServiceResult,
                StatusCodes.BadNotSupported);
            Assert.That(
                () => m_fixture.Manager.CreateScaleAsync(
                    m_fixture.Name("Wrong"),
                    ScaleKind.Simple,
                    b => b.With<LaboratoryScaleState>((ctx, lab) => { })).AsTask(),
                Throws.InvalidOperationException);
        }

        [Test]
        public async Task HopperPublishesLevelsAsync()
        {
            ScaleHandle scale = await CreateAsync(ScaleKind.Hopper);
            scale.Hopper!.PublishLevels(true, false, 95, 5);
            Assert.That(scale.Hopper.Scale.LimitMax!.Value, Is.True);
            Assert.That(scale.Hopper.Scale.LevelMin!.WrappedValue.TryGetValue(out double level), Is.True);
            Assert.That(level, Is.EqualTo(5));
        }

        [Test]
        public async Task AutomaticFillingEvaluatesAgainstTheTargetAsync()
        {
            ScaleHandle scale = await CreateAsync(
                ScaleKind.AutomaticFilling,
                b => b.WithProductionPreset(p => p.AllowSelection().AddProduct(
                    "Flour",
                    new LocalizedText("Flour 1 kg"),
                    (ctx, product) =>
                    {
                        TargetItemState target = ((AutomaticFillingProductState)product).TargetWeight!;
                        target.AddPlusTolerance(ctx);
                        target.AddMinusTolerance(ctx);
                        target.WrappedValue = Variant.From(1.0);
                        target.PlusTolerance!.WrappedValue = Variant.From(0.01);
                        target.MinusTolerance!.WrappedValue = Variant.From(0.005);
                    }).Select("Flour")));
            AutomaticFillingController filling = scale.AutomaticFilling!;
            Assert.That(filling.EvaluateFilling(1.002), Is.EqualTo(ToleranceState.In_0));
            Assert.That(filling.EvaluateFilling(1.02), Is.EqualTo(ToleranceState.Over_2));
            Assert.That(filling.EvaluateFilling(0.99), Is.EqualTo(ToleranceState.Under_1));
            Assert.That(filling.Scale.ToleranceState!.Value, Is.EqualTo(ToleranceState.Under_1));

            ScaleHandle noProduct = await CreateAsync(ScaleKind.AutomaticFilling, name: "S2");
            Assert.That(noProduct.AutomaticFilling!.EvaluateFilling(5), Is.EqualTo(ToleranceState.In_0));
        }

        [Test]
        public async Task VehicleLocalCallsMatchTheMethodsAsync()
        {
            ScaleHandle scale = await CreateAsync(
                ScaleKind.Vehicle,
                b => b
                    .WithWeighingRange(new WeighingRangeDefinition(0, 60000, 20, 20))
                    .WithProductionPreset(p => p
                        .AddProduct("TRUCK-1", new LocalizedText("Truck 1"))
                        .AddProduct(
                            "TRUCK-2",
                            new LocalizedText("Truck 2"),
                            (ctx, product) =>
                            {
                                var vehicle = (VehicleProductState)product;
                                vehicle.AddTare(ctx);
                                vehicle.Tare!.WrappedValue = Variant.From(12000.0);
                            })));
            VehicleController vehicles = scale.Vehicle!;

            scale.PublishLoad(40000);
            AssertGood(vehicles.InboundWeighing("TRUCK-1"));
            scale.PublishLoad(15000);
            AssertGood(vehicles.OutboundWeighing("TRUCK-1"));
            var truck1 = (VehicleProductState)scale.ProductionPreset!.Find("TRUCK-1")!;
            Assert.That(truck1.DeltaWeight!.Value.Gross, Is.EqualTo(25000).Within(1e-6));

            scale.PublishLoad(30000);
            AssertGood(vehicles.OnePassWeighing("TRUCK-2"));
            var truck2 = (VehicleProductState)scale.ProductionPreset.Find("TRUCK-2")!;
            Assert.That(truck2.DeltaWeight!.Value.Gross, Is.EqualTo(18000).Within(1e-6));
            AssertStatus(vehicles.OnePassWeighing("TRUCK-1"), StatusCodes.BadInvalidState);
            AssertStatus(vehicles.InboundWeighing("nope"), StatusCodes.BadNotFound);
        }

        [Test]
        public async Task VehicleWeighingComputesTheDeltaAsync()
        {
            ScaleHandle scale = await CreateAsync(
                ScaleKind.Vehicle,
                b => b
                    .WithWeighingRange(new WeighingRangeDefinition(0, 60000, 20, 20))
                    .WithProductionPreset(p => p
                        .AddProduct("TRUCK-1", new LocalizedText("Truck 1"))
                        .AddProduct(
                            "TRUCK-2",
                            new LocalizedText("Truck 2"),
                            (ctx, product) =>
                            {
                                var vehicle = (VehicleProductState)product;
                                vehicle.AddTare(ctx);
                                vehicle.Tare!.WrappedValue = Variant.From(12000.0);
                                vehicle.AddGetVehicleInformation(ctx);
                            })));
            VehicleScaleState node = scale.Vehicle!.Scale;

            scale.PublishLoad(40000);
            AssertGood((await node.InboundWeighing!.OnCall!(new NodeCallbackContext(Ctx), node.InboundWeighing, node.NodeId, "TRUCK-1")).ServiceResult);
            scale.PublishLoad(15000);
            AssertGood((await node.OutboundWeighing!.OnCall!(new NodeCallbackContext(Ctx), node.OutboundWeighing, node.NodeId, "TRUCK-1")).ServiceResult);
            var truck1 = (VehicleProductState)scale.ProductionPreset!.Find("TRUCK-1")!;
            Assert.That(truck1.DeltaWeight!.Value.Gross, Is.EqualTo(25000).Within(1e-6));
            Assert.That(truck1.InboundScale!.Value, Is.EqualTo(scale.NodeId));

            scale.PublishLoad(30000);
            AssertGood((await node.OnePassWeighing!.OnCall!(new NodeCallbackContext(Ctx), node.OnePassWeighing, node.NodeId, "TRUCK-2")).ServiceResult);
            var truck2 = (VehicleProductState)scale.ProductionPreset.Find("TRUCK-2")!;
            Assert.That(truck2.DeltaWeight!.Value.Gross, Is.EqualTo(18000).Within(1e-6));

            AssertStatus((await node.OnePassWeighing.OnCall!(
                new NodeCallbackContext(Ctx),
                node.OnePassWeighing,
                node.NodeId,
                "TRUCK-1")).ServiceResult, StatusCodes.BadInvalidState);
            AssertStatus((await node.InboundWeighing.OnCall!(
                new NodeCallbackContext(Ctx),
                node.InboundWeighing,
                node.NodeId,
                "nope")).ServiceResult, StatusCodes.BadNotFound);
            scale.PublishLoad(30000, stable: false);
            AssertStatus((await node.OutboundWeighing.OnCall!(
                new NodeCallbackContext(Ctx),
                node.OutboundWeighing,
                node.NodeId,
                "TRUCK-2")).ServiceResult, StatusCodes.BadInvalidState);

            GetVehicleInformationMethodState info = truck2.GetVehicleInformation!;
            AssertStatus((await info.OnCall!(new NodeCallbackContext(Ctx), info, truck2.NodeId, "TRUCK-2")).ServiceResult, StatusCodes.BadNotSupported);
            scale.ProductionPreset.VehicleInformationProvider = id => id == "TRUCK-2"
                ? new VehicleInformation
                {
                    Tare = 11800,
                    TareExpirationDate = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                    CarrierId = "C1",
                    CarrierDisplayName = new LocalizedText("Carrier"),
                    DriverId = "D1",
                    DriverDisplayName = new LocalizedText("Driver"),
                    Customer = new LocalizedText("Customer"),
                    Supplier = new LocalizedText("Supplier"),
                    Destination = new LocalizedText("Depot")
                }
                : null;
            AssertGood((await info.OnCall!(new NodeCallbackContext(Ctx), info, truck2.NodeId, "TRUCK-2")).ServiceResult);
            Assert.That(truck2.DriverId!.Value, Is.EqualTo("D1"));
            Assert.That(truck2.Destination!.Value.Text, Is.EqualTo("Depot"));
            AssertStatus((await info.OnCall!(new NodeCallbackContext(Ctx), info, truck2.NodeId, "TRUCK-9")).ServiceResult, StatusCodes.BadNotFound);
        }

        [Test]
        public async Task FeederAndPrinterModulesAsync()
        {
            ScaleHandle scale = await CreateAsync(
                ScaleKind.Checkweigher,
                b => b
                    .AddFeederModule("Infeed", f => f
                        .WithIdentification(ScalesNodeManagerTests.Identity("F1") with { ProductInstanceUri = null })
                        .WithMachineryBuildingBlocks()
                        .WithFeederSpeed(0.2, 2.0, ScalesTestUnits.MetrePerSecond, 1.0))
                    .AddPrinterModule("Labeler", p => p
                        .WithIdentification(ScalesNodeManagerTests.Identity("P1"))
                        .WithMachineryBuildingBlocks()
                        .WithLabel("L-50", 50, 30, ScalesTestUnits.Millimetre)
                        .With((ctx, module) => module.AddAssetId(ctx))));
            Assert.That(scale.Modules, Has.Count.EqualTo(2));
            ScaleModuleHandle feeder = scale.Modules.ToArray()!.First(m => m.Feeder != null);
            ScaleModuleHandle printer = scale.Modules.ToArray()!.First(m => m.Printer != null);
            Assert.That(feeder.Feeder!.Identification!.TypeDefinitionId.TryGetValue(out uint idType), Is.True);
            Assert.That(idType, Is.EqualTo(Opc.Ua.Machinery.ObjectTypes.MachineryComponentIdentificationType));

            SetFeederSpeedMethodState setSpeed = feeder.Feeder.SetFeederSpeed!;
            AssertGood((await setSpeed.OnCall!(new NodeCallbackContext(Ctx), setSpeed, feeder.NodeId, 1.5f, ScalesTestUnits.MetrePerSecond)).ServiceResult);
            AssertStatus((await setSpeed.OnCall!(
                new NodeCallbackContext(Ctx),
                setSpeed,
                feeder.NodeId,
                3f,
                ScalesTestUnits.MetrePerSecond)).ServiceResult, StatusCodes.BadOutOfRange);
            AssertStatus((await setSpeed.OnCall!(
                new NodeCallbackContext(Ctx),
                setSpeed,
                feeder.NodeId,
                1f,
                ScaleUnits.Kilogram)).ServiceResult, StatusCodes.BadInvalidArgument);
            AssertStatus(printer.SetFeederSpeed(1f, ScalesTestUnits.MetrePerSecond), StatusCodes.BadNotSupported);

            feeder.PublishFeeder(false, load: 3, expectedRunning: true);
            Assert.That(feeder.Notifications.IsAlarmActive(ScaleNotificationId.FeederNotRunning), Is.True);
            feeder.PublishFeeder(true, expectedRunning: true);
            Assert.That(feeder.Notifications.IsAlarmActive(ScaleNotificationId.FeederNotRunning), Is.False);
            feeder.SetItemState(ScaleItemState.Executing);
            printer.PublishFeeder(true);
            feeder.PublishPrinterStock(10, 10);

            printer.PublishPrinterStock(42, 88);
            Assert.That(printer.Printer!.LabelStock!.WrappedValue.TryGetValue(out double stock), Is.True);
            Assert.That(stock, Is.EqualTo(42));

            scale.CommandInterceptor = command => ServiceResult.Create(StatusCodes.BadDeviceFailure, "no");
            AssertStatus((await setSpeed.OnCall!(
                new NodeCallbackContext(Ctx),
                setSpeed,
                feeder.NodeId,
                1.5f,
                ScalesTestUnits.MetrePerSecond)).ServiceResult, StatusCodes.BadDeviceFailure);
            Assert.That(scale.Scale.SubDevices!.SupportedTypes, Is.Not.Null);
        }

        [Test]
        public async Task ModuleWithoutIdentificationIsRejectedAsync()
        {
            await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await CreateAsync(ScaleKind.Simple, b => b.AddFeederModule("F")));
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await CreateAsync(ScaleKind.Simple, b => b.AddPrinterModule("P", p => p.WithFeederSpeed(0, 1, ScaleUnits.Percent, 0)), "S2"));
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await CreateAsync(ScaleKind.Simple, b => b.AddFeederModule("F", f => f.WithLabel("x", 1, 1, ScaleUnits.Percent)), "S3"));
        }

        [Test]
        public async Task WeighingModulesAreScalesOfTheirOwnAsync()
        {
            ScaleHandle scale = await CreateAsync(
                ScaleKind.TotalizingHopper,
                b => b.AddWeighingModule("Bridge1", m => ScalesNodeManagerTests.FullScale(m, "Bridge1")));
            Assert.That(scale.WeighingModules, Has.Count.EqualTo(1));
            ScaleHandle bridge = scale.WeighingModules[0];
            Assert.That(bridge.Kind, Is.EqualTo(ScaleKind.WeighingModule));
            bridge.PublishLoad(1);
            Assert.That(bridge.CurrentReading.Gross, Is.EqualTo(1));
            Assert.That(m_fixture.Manager.FindScale(bridge.NodeId), Is.SameAs(bridge));
            Assert.That(m_fixture.Manager.FindScale(NodeId.Null), Is.Null);
        }

        [Test]
        public async Task CheckweigherStatisticsCountAcceptedAndRejectedAsync()
        {
            ScaleHandle scale = await CreateAsync(
                ScaleKind.Checkweigher,
                b => b.WithProductionPreset(p => p.AddProduct(
                    "P1",
                    new LocalizedText("Box"),
                    (ctx, product) =>
                    {
                        var checkweigher = (CheckweigherProductState)product;
                        checkweigher.AddStatistic(ctx);
                    })));
            var product = (CheckweigherProductState)scale.ProductionPreset!.Find("P1")!;
            var statistic = (CheckweigherStatisticState)product.Statistic!;
            statistic.AddTotalPackages(Ctx);
            statistic.AddTotalPackagesAccepted(Ctx);
            statistic.AddTotalPackagesRejected(Ctx);
            statistic.AddPackagesAcceptedWithLowerToleranceLimit1(Ctx);
            statistic.AddPackagesRejectedByMetal(Ctx);
            statistic.AddPercentageLowerToleranceLimit(Ctx);
            statistic.AddLastItem(Ctx);
            statistic.TotalPackages!.AddMeanValue(Ctx);
            statistic.TotalPackages.AddStandardDeviation(Ctx);

            var recorder = new ScaleStatistics(Ctx, statistic);
            recorder.RecordAccepted(1.0);
            recorder.RecordAccepted(0.98, belowLowerToleranceLimit1: true, itemId: "I2");
            recorder.RecordRejected(1.2, CheckweigherRejectReason.Metal, "I3");
            recorder.RecordRejected(double.NaN, CheckweigherRejectReason.Vision);
#if NET8_0_OR_GREATER
            CheckweigherRejectReason[] reasons = Enum.GetValues<CheckweigherRejectReason>();
#else
            var reasons = (CheckweigherRejectReason[])Enum.GetValues(typeof(CheckweigherRejectReason));
#endif
            foreach (CheckweigherRejectReason reason in reasons)
            {
                recorder.RecordRejected(1.0, reason);
            }

            Assert.That(statistic.TotalPackagesAccepted!.ItemCount!.WrappedValue.TryGetValue(out ulong accepted), Is.True);
            Assert.That(accepted, Is.EqualTo(2UL));
            Assert.That(statistic.PackagesRejectedByMetal!.ItemCount!.WrappedValue.TryGetValue(out ulong metal), Is.True);
            Assert.That(metal, Is.EqualTo(2UL));
            Assert.That(statistic.PercentageLowerToleranceLimit!.WrappedValue.TryGetValue(out double percent), Is.True);
            Assert.That(percent, Is.GreaterThan(0));
            Assert.That(statistic.TotalPackages.MeanValue!.WrappedValue.TryGetValue(out double mean), Is.True);
            Assert.That(mean, Is.GreaterThan(0.9));

            recorder.Reset("shift change");
            Assert.That(statistic.TotalPackagesAccepted.ItemCount.WrappedValue.TryGetValue(out ulong reset), Is.True);
            Assert.That(reset, Is.Zero);
            recorder.Record(2.5, "I9");
            Assert.That(scale.ProductionOutput, Is.Not.Null);
        }

        [Test]
        public async Task CheckweigherStatisticsResetTheTolerancePercentageAsync()
        {
            ScaleHandle scale = await CreateAsync(
                ScaleKind.Checkweigher,
                b => b.WithProductionPreset(p => p.AddProduct(
                    "P1",
                    new LocalizedText("Box"),
                    (ctx, product) => ((CheckweigherProductState)product).AddStatistic(ctx)))).ConfigureAwait(false);
            var product = (CheckweigherProductState)scale.ProductionPreset!.Find("P1")!;
            var statistic = (CheckweigherStatisticState)product.Statistic!;
            statistic.AddTotalPackages(Ctx);
            statistic.AddPackagesAcceptedWithLowerToleranceLimit1(Ctx);
            statistic.AddPercentageLowerToleranceLimit(Ctx);
            var recorder = new ScaleStatistics(Ctx, statistic);

            recorder.RecordAccepted(0.98, belowLowerToleranceLimit1: true);
            Assert.That(statistic.PercentageLowerToleranceLimit!.WrappedValue.TryGetValue(out double before), Is.True);
            Assert.That(before, Is.EqualTo(100.0));

            // The percentage is derived from the counters and restarts with them.
            recorder.Reset("shift change");
            Assert.That(statistic.PercentageLowerToleranceLimit.WrappedValue.TryGetValue(out double after), Is.True);
            Assert.That(after, Is.Zero);
        }

        private static readonly string[] s_breadElements = ["Flour", "Water", "Rest"];

        [Test]
        [CancelAfter(30000)]
        public async Task HandlersMayCompleteElementsSynchronouslyAsync()
        {
            ScaleHandle scale = await CreateAsync(
                ScaleKind.Recipe,
                b => b.WithProductionPreset(p => p.AllowSelection().AddProduct(
                    "Dough",
                    new LocalizedText("Dough"),
                    (ctx, product) => ((RecipeProductState)product).Report!.Value = default).Select("Dough")));
            RecipeController recipes = scale.Recipes!;
            ushort ns = m_fixture.Manager.NamespaceIndices.Scales;
            RecipeState bread = recipes.AddRecipe("BREAD", new LocalizedText("Bread"));
            RecipeElementState flour = recipes.AddRecipeElement(bread, new NodeId(ObjectTypes.WeighingType, ns), "Flour", bread.NodeId);
            RecipeElementState water = recipes.AddRecipeElement(bread, new NodeId(ObjectTypes.WeighingType, ns), "Water", bread.NodeId);
            recipes.AddRecipeElement(bread, new NodeId(ObjectTypes.TimerType, ns), "Rest", flour.NodeId, water.NodeId);

            // Every element takes no time, so the handler completes it at once;
            // the events must be raised outside the controller's lock for that.
            var started = new List<string>();
            RecipeState? completed = null;
            recipes.ElementStarted += (_, e) =>
            {
                started.Add(e.Element.BrowseName.Name!);
                AssertGood(recipes.CompleteElement(e.Element));
            };
            recipes.RecipeCompleted += (_, recipe) => completed = recipe;

            AssertGood(await CallAsync(recipes.Scale.StartRecipe, scale.NodeId, bread.NodeId));

            Assert.That(completed, Is.SameAs(bread));
            Assert.That(recipes.State, Is.EqualTo(RecipeRunState.Idle));
            Assert.That(started, Is.EquivalentTo(s_breadElements));
            Assert.That(started[^1], Is.EqualTo("Rest"), "the join starts after both branches");
            var product = (RecipeProductState)scale.ProductionPreset!.ActiveProduct!;
            string[] report = [.. product.Report!.Value.ToArray()!.Select(entry => entry.ReportMessage.Text ?? string.Empty)];
            foreach (string element in s_breadElements)
            {
                Assert.That(report.Count(line => line == $"Element '{element}' started."), Is.EqualTo(1), element);
                Assert.That(report.Count(line => line == $"Element '{element}' completed."), Is.EqualTo(1), element);
            }
            Assert.That(report.Count(line => line == "Recipe 'BREAD' completed."), Is.EqualTo(1));
        }

        [Test]
        public async Task RecipesAreManagedAndProcessedAlongTheirGraphAsync()
        {
            ScaleHandle scale = await CreateAsync(
                ScaleKind.Recipe,
                b => b.WithProductionPreset(p => p.AllowSelection().AddProduct(
                    "Batch",
                    new LocalizedText("Batch"),
                    (ctx, product) => ((RecipeProductState)product).Report!.Value = default).Select("Batch")));
            RecipeController recipes = scale.Recipes!;
            RecipeManagementState management = recipes.Scale.Recipes!;
            ushort ns = m_fixture.Manager.NamespaceIndices.Scales;

            NodeId recipeId = NodeId.Null;
            AddRecipeMethodState addRecipe = management.AddRecipe!;
            AssertGood(Assign(await addRecipe.OnCall!(
                new NodeCallbackContext(Ctx),
                addRecipe,
                management.NodeId,
                "R1",
                new LocalizedText("Bread")), r => (r.ServiceResult, r.RecipeNodeId), ref recipeId));
            NodeId dup = NodeId.Null;
            AssertStatus(Assign(await addRecipe.OnCall!(
                new NodeCallbackContext(Ctx),
                addRecipe,
                management.NodeId,
                "R1",
                new LocalizedText("again")), r => (r.ServiceResult, r.RecipeNodeId), ref dup), StatusCodes.BadNodeIdExists);
            AssertStatus(
                Assign(await addRecipe.OnCall!(
                    new NodeCallbackContext(Ctx),
                    addRecipe,
                    management.NodeId,
                    string.Empty,
                    new LocalizedText("x")), r => (r.ServiceResult, r.RecipeNodeId), ref dup),
                StatusCodes.BadInvalidArgument);
            RecipeState recipe = recipes.Recipes["R1"];
            Assert.That(recipe.NodeId, Is.EqualTo(recipeId));

            // Flour and water run in parallel after the start; mixing joins them.
            AddRecipeElementMethodState addElement = recipe.AddRecipeElement!;
            NodeId weighing = new(ObjectTypes.WeighingType, ns);
            NodeId timer = new(ObjectTypes.TimerType, ns);
            NodeId flour = NodeId.Null;
            NodeId water = NodeId.Null;
            NodeId mix = NodeId.Null;
            AssertGood(Assign(await addElement.OnCall!(
                new NodeCallbackContext(Ctx),
                addElement,
                recipe.NodeId,
                weighing,
                "Flour",
                new[] { recipe.NodeId }.ToArrayOf()), r => (r.ServiceResult, r.ElementNodeId), ref flour));
            AssertGood(Assign(await addElement.OnCall!(
                new NodeCallbackContext(Ctx),
                addElement,
                recipe.NodeId,
                weighing,
                "Water",
                new[] { recipe.NodeId }.ToArrayOf()), r => (r.ServiceResult, r.ElementNodeId), ref water));
            AssertGood(Assign(await addElement.OnCall!(
                new NodeCallbackContext(Ctx),
                addElement,
                recipe.NodeId,
                timer,
                "Mix",
                new[] { flour, water }.ToArrayOf()), r => (r.ServiceResult, r.ElementNodeId), ref mix));
            NodeId bad = NodeId.Null;
            AssertStatus(
                Assign(await addElement.OnCall!(
                    new NodeCallbackContext(Ctx),
                    addElement,
                    recipe.NodeId,
                    timer,
                    "Mix",
                    new[] { flour }.ToArrayOf()), r => (r.ServiceResult, r.ElementNodeId), ref bad),
                StatusCodes.BadBrowseNameDuplicated);
            AssertStatus(Assign(await addElement.OnCall!(
                new NodeCallbackContext(Ctx),
                addElement,
                recipe.NodeId,
                timer,
                "X",
                default), r => (r.ServiceResult, r.ElementNodeId), ref bad), StatusCodes.BadInvalidArgument);
            AssertStatus(
                Assign(await addElement.OnCall!(
                    new NodeCallbackContext(Ctx),
                    addElement,
                    recipe.NodeId,
                    timer,
                    "X",
                    new[] { new NodeId(999u, ns) }.ToArrayOf()), r => (r.ServiceResult, r.ElementNodeId), ref bad),
                StatusCodes.BadNodeIdUnknown);
            AssertStatus(
                Assign(await addElement.OnCall!(
                    new NodeCallbackContext(Ctx),
                    addElement,
                    recipe.NodeId,
                    new NodeId(ObjectTypes.RecipeElementType, ns),
                    "X",
                    new[] { recipe.NodeId }.ToArrayOf()), r => (r.ServiceResult, r.ElementNodeId), ref bad),
                StatusCodes.BadTypeMismatch);
            AssertStatus(
                Assign(await addElement.OnCall!(
                    new NodeCallbackContext(Ctx),
                    addElement,
                    recipe.NodeId,
                    timer,
                    string.Empty,
                    new[] { recipe.NodeId }.ToArrayOf()), r => (r.ServiceResult, r.ElementNodeId), ref bad),
                StatusCodes.BadInvalidArgument);
            RecipeElementState extra = recipes.AddRecipeElement(recipe, new NodeId(ObjectTypes.UserInstructionType, ns), "Note", recipe.NodeId);
            RecipeElementState activation = recipes.AddRecipeElement(recipe, new NodeId(ObjectTypes.ActivationType, ns), "Heat", extra.NodeId);
            recipes.AddRecipeElement(recipe, new NodeId(ObjectTypes.AnalogConditionSleepType, ns), "Wait", activation.NodeId);
            recipes.AddRecipeElement(recipe, new NodeId(ObjectTypes.EdgeTriggeredSleepType, ns), "Edge", activation.NodeId);
            RemoveRecipeElementMethodStateResult removedExtra = await recipe.RemoveRecipeElement!.OnCall!(
                new NodeCallbackContext(Ctx),
                recipe.RemoveRecipeElement,
                recipe.NodeId,
                extra.NodeId);
            AssertGood(removedExtra.ServiceResult);
            RemoveRecipeElementMethodStateResult unknownElement = await recipe.RemoveRecipeElement.OnCall(
                new NodeCallbackContext(Ctx),
                recipe.RemoveRecipeElement,
                recipe.NodeId,
                new NodeId(777u, ns));
            AssertStatus(unknownElement.ServiceResult, StatusCodes.BadNodeIdUnknown);

            var started = new List<string>();
            RecipeState? completed = null;
            recipes.ElementStarted += (_, e) => started.Add(e.Element.BrowseName.Name!);
            recipes.RecipeCompleted += (_, r) => completed = r;

            AssertGood(await CallAsync(recipes.Scale.StartRecipe, scale.NodeId, recipeId));
            Assert.That(recipes.State, Is.EqualTo(RecipeRunState.Running));
            string[] allElements = ["Flour", "Water", "Heat"];
            string[] firstElements = ["Flour", "Water"];
            Assert.That(started, Is.EquivalentTo(allElements).Or.EquivalentTo(firstElements));
            AssertStatus(await CallAsync(recipes.Scale.StartRecipe, scale.NodeId, recipeId), StatusCodes.BadInvalidState);
            AssertStatus(await CallAsync(recipes.Scale.ContinueRecipe, scale.NodeId, recipeId), StatusCodes.BadInvalidState);
            AssertGood(await CallAsync(recipes.Scale.StopRecipe, scale.NodeId, recipeId));
            Assert.That(recipes.State, Is.EqualTo(RecipeRunState.Paused));
            AssertStatus(await CallAsync(recipes.Scale.SkipCurrentRecipeElement, scale.NodeId, recipeId), StatusCodes.BadInvalidState);
            AssertGood(await CallAsync(recipes.Scale.ContinueRecipe, scale.NodeId, recipeId));

            RecipeElementState flourElement = recipes.CurrentElements.ToArray()!
                .First(e => e.BrowseName.Name == "Flour");
            AssertGood(recipes.CompleteElement(flourElement));
            Assert.That(started, Does.Not.Contain("Mix"), "the join waits for water");
            Assert.That(recipes.CompleteElement(flourElement).StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadInvalidState));
            while (recipes.State == RecipeRunState.Running)
            {
                AssertGood(await CallAsync(recipes.Scale.SkipCurrentRecipeElement, scale.NodeId, recipeId));
            }
            Assert.That(started, Does.Contain("Mix"));
            Assert.That(completed, Is.SameAs(recipe));
            var product = (RecipeProductState)scale.ProductionPreset!.ActiveProduct!;
            Assert.That(product.Report!.Value.Count, Is.GreaterThan(3));

            AssertGood(await CallAsync(recipes.Scale.StartRecipe, scale.NodeId, recipeId));
            RemoveRecipeMethodStateResult busy = await management.RemoveRecipe!.OnCall!(
                new NodeCallbackContext(Ctx),
                management.RemoveRecipe,
                management.NodeId,
                "R1");
            AssertStatus(busy.ServiceResult, StatusCodes.BadInvalidState);
            Assert.That(
                () => recipes.AddRecipeElement(recipe, timer, "Late", recipe.NodeId),
                Throws.InstanceOf<ServiceResultException>(),
                "a recipe in processing cannot be edited");
        }

        [Test]
        public async Task RecipeProcessingGuardsAsync()
        {
            ScaleHandle scale = await CreateAsync(ScaleKind.Recipe);
            RecipeController recipes = scale.Recipes!;
            ushort ns = m_fixture.Manager.NamespaceIndices.Scales;
            RecipeState empty = recipes.AddRecipe("Empty", new LocalizedText("Empty"));
            Assert.That(() => recipes.AddRecipe("Empty", new LocalizedText("dup")), Throws.InstanceOf<ServiceResultException>());

            AssertStatus(recipes.Start(new NodeId(4242u, ns)), StatusCodes.BadNodeIdUnknown);
            AssertStatus(recipes.Start(empty.NodeId), StatusCodes.BadInvalidState);
            AssertStatus(recipes.Stop(empty.NodeId), StatusCodes.BadInvalidState);
            AssertStatus(recipes.Abort(empty.NodeId), StatusCodes.BadInvalidState);

            RecipeState recipe = recipes.AddRecipe("R", new LocalizedText("R"));
            recipes.AddRecipeElement(recipe, new NodeId(ObjectTypes.TimerType, ns), "T", recipe.NodeId);
            AssertGood(scale.PackML!.Execute(PackML.PackMLCommand.Abort));
            AssertStatus(recipes.Start(recipe.NodeId), StatusCodes.BadInvalidState);
            AssertGood(scale.PackML.Execute(PackML.PackMLCommand.Clear));
            AssertGood(scale.PackML.Execute(PackML.PackMLCommand.Reset));
            AssertGood(recipes.Start(recipe.NodeId));
            Assert.That(recipes.ActiveRecipe, Is.SameAs(recipe));
            Assert.That(
                () => recipes.AddRecipeElement(recipe, new NodeId(ObjectTypes.TimerType, ns), "T2", recipe.NodeId),
                Throws.InstanceOf<ServiceResultException>());
            AssertGood(recipes.Abort(recipe.NodeId));
            Assert.That(recipes.State, Is.EqualTo(RecipeRunState.Idle));

            recipes.MarkUploadedFromFile(recipe);
            recipe.AddRecipeFile(Ctx);
            Assert.That(
                () => recipes.AddRecipeElement(recipe, new NodeId(ObjectTypes.TimerType, ns), "T3", recipe.NodeId),
                Throws.InstanceOf<ServiceResultException>());
            RemoveRecipeMethodStateResult missing = await recipes.Scale.Recipes!.RemoveRecipe!.OnCall!(
                new NodeCallbackContext(Ctx),
                recipes.Scale.Recipes.RemoveRecipe,
                recipes.Scale.Recipes.NodeId,
                "missing");
            AssertStatus(missing.ServiceResult, StatusCodes.BadNotFound);
            RemoveRecipeMethodStateResult removed = await recipes.Scale.Recipes.RemoveRecipe.OnCall(
                new NodeCallbackContext(Ctx),
                recipes.Scale.Recipes.RemoveRecipe,
                recipes.Scale.Recipes.NodeId,
                "Empty");
            AssertGood(removed.ServiceResult);
            Assert.That(recipes.Recipes.ContainsKey("Empty"), Is.False);
        }

        [Test]
        public async Task RecipeFilesAreUploadedParsedAndReportedAsync()
        {
            ScaleHandle scale = await CreateAsync(
                ScaleKind.Recipe,
                b => b
                    .WithRecipeFiles()
                    .WithProductionPreset(p => p.AllowSelection().AddProduct(
                        "Batch",
                        new LocalizedText("Batch"),
                        (ctx, product) => ((RecipeProductState)product).AddReportFile(ctx)).Select("Batch")));
            RecipeController recipes = scale.Recipes!;
            RecipeState recipe = recipes.AddRecipe("R1", new LocalizedText("Bread"));
            FileState file = recipe.RecipeFile!;
            Assert.That(file.Writable!.Value, Is.True);

            async Task<uint> OpenAsync(byte mode)
            {
                uint handle = 0;
                AssertGood(Assign(await file.Open!.OnCall!(
                    new NodeCallbackContext(Ctx),
                    file.Open,
                    file.NodeId,
                    mode), r => (r.ServiceResult, r.FileHandle), ref handle));
                return handle;
            }

            byte[] payload = [1, 2, 3, 4, 5];
            uint writeHandle = await OpenAsync(6);
            AssertGood((await file.Write!.OnCall!(
                new NodeCallbackContext(Ctx),
                file.Write,
                file.NodeId,
                writeHandle,
                ByteString.From(payload))).ServiceResult);
            AssertStatus((await file.Close!.OnCall!(
                new NodeCallbackContext(Ctx),
                file.Close,
                file.NodeId,
                writeHandle)).ServiceResult, StatusCodes.BadNotSupported);
            Assert.That(recipes.ReadRecipeFile(recipe), Has.Length.Zero, "a rejected upload keeps the old content");

            ByteString parsed = default;
            StatusCode openDuringUpload = StatusCodes.Good;
            recipes.RecipeFileHandler = (r, bytes) =>
            {
                parsed = bytes;
                // A handle opened while the upload is being applied would be
                // dropped by the replacement, so the binder refuses it.
                // The Open handler completes synchronously.
                ValueTask<OpenMethodStateResult> during = file.Open!.OnCall!(
                    new NodeCallbackContext(Ctx), file.Open, file.NodeId, 1);
                Assert.That(during.IsCompleted, Is.True);
                openDuringUpload = during.Result.ServiceResult.StatusCode;
                return ServiceResult.Good;
            };
            writeHandle = await OpenAsync(6);
            uint second = 0;
            AssertStatus(Assign(await file.Open!.OnCall!(
                new NodeCallbackContext(Ctx),
                file.Open,
                file.NodeId,
                6), r => (r.ServiceResult, r.FileHandle), ref second), StatusCodes.BadInvalidState);
            AssertGood((await file.Write.OnCall!(
                new NodeCallbackContext(Ctx),
                file.Write,
                file.NodeId,
                writeHandle,
                ByteString.From(payload))).ServiceResult);
            AssertGood((await file.Write.OnCall!(new NodeCallbackContext(Ctx), file.Write, file.NodeId, writeHandle, ByteString.Empty)).ServiceResult);
            ulong position = 0;
            AssertGood(Assign(await file.GetPosition!.OnCall!(
                new NodeCallbackContext(Ctx),
                file.GetPosition,
                file.NodeId,
                writeHandle), r => (r.ServiceResult, r.Position), ref position));
            Assert.That(position, Is.EqualTo(5UL));
            ByteString ignored = ByteString.Empty;
            AssertStatus(Assign(await file.Read!.OnCall!(
                new NodeCallbackContext(Ctx),
                file.Read,
                file.NodeId,
                writeHandle,
                10), r => (r.ServiceResult, r.Data), ref ignored), StatusCodes.BadInvalidState);
            AssertGood((await file.Close.OnCall!(new NodeCallbackContext(Ctx), file.Close, file.NodeId, writeHandle)).ServiceResult);
            Assert.That(parsed.ToArray(), Is.EqualTo(payload));
            Assert.That(openDuringUpload, Is.EqualTo((StatusCode)StatusCodes.BadInvalidState));
            Assert.That(recipes.ReadRecipeFile(recipe).ToArray(), Is.EqualTo(payload));
            Assert.That(file.Size!.Value, Is.EqualTo(5UL));
            Assert.That(
                (
                    ) => recipes.AddRecipeElement(recipe,
                    new NodeId(ObjectTypes.TimerType, m_fixture.Manager.NamespaceIndices.Scales),
                    "T",
                    recipe.NodeId),
                Throws.InstanceOf<ServiceResultException>(),
                "a recipe uploaded as a file is not edited element by element");

            uint readHandle = await OpenAsync(1);
            AssertGood((await file.SetPosition!.OnCall!(new NodeCallbackContext(Ctx), file.SetPosition, file.NodeId, readHandle, 2)).ServiceResult);
            AssertStatus((await file.SetPosition.OnCall!(
                new NodeCallbackContext(Ctx),
                file.SetPosition,
                file.NodeId,
                readHandle,
                99)).ServiceResult, StatusCodes.BadInvalidArgument);
            ByteString data = ByteString.Empty;
            AssertGood(Assign(await file.Read.OnCall!(
                new NodeCallbackContext(Ctx),
                file.Read,
                file.NodeId,
                readHandle,
                10), r => (r.ServiceResult, r.Data), ref data));
            Assert.That(data.Span.ToArray(), Is.EqualTo(new byte[] { 3, 4, 5 }));
            AssertGood(Assign(await file.Read.OnCall!(
                new NodeCallbackContext(Ctx),
                file.Read,
                file.NodeId,
                readHandle,
                10), r => (r.ServiceResult, r.Data), ref data));
            Assert.That(data.Span.Length, Is.Zero);
            AssertStatus((await file.Write.OnCall!(
                new NodeCallbackContext(Ctx),
                file.Write,
                file.NodeId,
                readHandle,
                ByteString.From(payload))).ServiceResult, StatusCodes.BadInvalidState);
            AssertGood((await file.Close.OnCall!(new NodeCallbackContext(Ctx), file.Close, file.NodeId, readHandle)).ServiceResult);
            AssertStatus((await file.Close.OnCall!(
                new NodeCallbackContext(Ctx),
                file.Close,
                file.NodeId,
                readHandle)).ServiceResult, StatusCodes.BadInvalidArgument);
            uint bad = 0;
            AssertStatus(Assign(await file.Open!.OnCall!(
                new NodeCallbackContext(Ctx),
                file.Open,
                file.NodeId,
                2), r => (r.ServiceResult, r.FileHandle), ref bad), StatusCodes.BadNotSupported);

            // The recipe report is served as the product's read-only ReportFile.
            RecipeState runnable = recipes.AddRecipe("R2", new LocalizedText("Rolls"));
            recipes.AddRecipeElement(runnable, new NodeId(ObjectTypes.TimerType, m_fixture.Manager.NamespaceIndices.Scales), "T", runnable.NodeId);
            AssertGood(recipes.Start(runnable.NodeId));
            var product = (RecipeProductState)scale.ProductionPreset!.ActiveProduct!;
            FileState report = product.ReportFile!;
            Assert.That(report.Writable!.Value, Is.False);
            uint reportHandle = 0;
            AssertStatus(Assign(await report.Open!.OnCall!(
                new NodeCallbackContext(Ctx),
                report.Open,
                report.NodeId,
                6), r => (r.ServiceResult, r.FileHandle), ref reportHandle), StatusCodes.BadNotWritable);
            AssertGood(Assign(await report.Open.OnCall!(
                new NodeCallbackContext(Ctx),
                report.Open,
                report.NodeId,
                1), r => (r.ServiceResult, r.FileHandle), ref reportHandle));
            ByteString text = ByteString.Empty;
            AssertGood(Assign(await report.Read!.OnCall!(
                new NodeCallbackContext(Ctx),
                report.Read,
                report.NodeId,
                reportHandle,
                4096), r => (r.ServiceResult, r.Data), ref text));
            Assert.That(System.Text.Encoding.UTF8.GetString(text.Span.ToArray()), Does.Contain("Rolls").Or.Contain("started"));

            Assert.That(
                () => m_fixture.Manager.CreateScaleAsync(m_fixture.Name("NoRecipe"), ScaleKind.Simple, b => b.WithRecipeFiles()).AsTask(),
                Throws.InvalidOperationException);
        }

        [Test]
        public async Task ScaleSystemHostsScalesAndResetsGlobalStatisticsAsync()
        {
            ScaleSystemHandle system = await m_fixture.Manager.CreateScaleSystemAsync(
                m_fixture.Name("Line"),
                s => s
                    .WithIdentification(ScalesNodeManagerTests.Identity("SYS"))
                    .WithProcessState("Run", new LocalizedText("Running"))
                    .WithProductionOutput()
                    .WithPackMLState()
                    .WithMachineryBuildingBlocks()
                    .WithProductionPreset(p => p.AllowSelection().AllowManagement().AddProduct("P", new LocalizedText("P")).Select("P"))
                    .AddScale("Infeed", ScaleKind.Checkweigher, b => ScalesNodeManagerTests.FullScale(b, "IN"))
                    .AddScale("Filler", ScaleKind.AutomaticFilling, b => ScalesNodeManagerTests.FullScale(b, "FI")));
            Assert.That(system.Scales, Has.Count.EqualTo(2));
            Assert.That(m_fixture.Manager.ScaleSystems, Has.Count.EqualTo(1));
            Assert.That(m_fixture.Manager.Scales, Has.Count.EqualTo(2));
            Assert.That(system.PackML!.CurrentState, Is.EqualTo(PackML.PackMLStateNumbers.Idle));
            string[] currentProducts = ["P"];
            Assert.That(system.ProductionPreset!.CurrentProducts, Is.EqualTo(currentProducts));
            Assert.That(system.System.ProcessStateMessage!.Value.Text, Is.EqualTo("Running"));

            system.ProductionOutput!.Record(1);
            system.Scales[0].ProductionOutput!.Record(2);
            AssertGood(await CallAsync(system.System.ResetGlobalStatistics, system.NodeId));
            Assert.That(system.System.ProductionOutput!.TotalPackages!.ItemCount!.WrappedValue.TryGetValue(out ulong count), Is.True);
            Assert.That(count, Is.Zero);
            Assert.That(system.System.ProductionOutput.ResetCondition!.Value, Is.EqualTo("ResetGlobalStatistics"));

            system.CommandInterceptor = _ => ServiceResult.Create(StatusCodes.BadUserAccessDenied, "no");
            AssertStatus(await CallAsync(system.System.ResetGlobalStatistics, system.NodeId), StatusCodes.BadUserAccessDenied);
            system.SetProcessState("Stop", new LocalizedText("Stopped"));
            Assert.That(system.System.ProcessStateId!.Value, Is.EqualTo("Stop"));
            system.Notifications.RaiseEvent(ScaleNotificationId.GeneralSystemFault, new LocalizedText("x"));

            string[] profiles = [.. m_fixture.Manager.ServerProfiles.ToList()];
            Assert.That(profiles, Does.Contain(ScalesProfiles.ScaleSystem));
        }

        [Test]
        public async Task ScaleSystemWithoutIdentificationIsRejectedAsync()
        {
            await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await m_fixture.Manager.CreateScaleSystemAsync(m_fixture.Name("NoId"), s => { }));
            ScaleSystemHandle minimal = await m_fixture.Manager.CreateScaleSystemAsync(
                m_fixture.Name("Minimal"),
                s => s.WithIdentification(ScalesNodeManagerTests.Identity("MIN")));
            Assert.That(minimal.System.ProcessStateMessage!.Value.Text, Is.Null);
            Assert.That(minimal.PackML, Is.Null);
        }
    }

    internal static class ScalesTestUnits
    {
        public static EUInformation MetrePerSecond { get; } = ScaleUnits.Create("MTS", "m/s", "metre per second");

        public static EUInformation Millimetre { get; } = ScaleUnits.Create("MMT", "mm", "millimetre");
    }
}
