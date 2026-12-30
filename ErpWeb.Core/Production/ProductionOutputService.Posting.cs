using ErpWeb.Core.Inventory;
using ErpWeb.Core.Services;
using ErpWeb.Core.Transactions;
using ErpWeb.Core.StockLedger.Costing;
using ErpWeb.Core.Menus;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Planning;
using ErpWeb.Model.Entities.Production;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Production;

public sealed partial class ProductionOutputService
{
    public Task<IvMasterOperationResult<ProductionOutputDetail>> PostAsync(
        long outputId, CancellationToken cancellationToken = default) =>
        PostCoreAsync(outputId, expectedRowVersion: null, expectedDocumentRevision: null, expectedContentFingerprint: null, cancellationToken);

    public Task<IvMasterOperationResult<ProductionOutputDetail>> PostAsync(
        ProductionOutputPostRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.OutputId <= 0)
            return Task.FromResult(Fail("Production output is required."));
        if (request.ExpectedDocumentRevision <= 0)
            return Task.FromResult(Fail("Expected document revision is required.", IvMasterErrorCode.Concurrency));
        if (request.ExpectedRowVersion is not { Length: > 0 })
            return Task.FromResult(Fail("Expected document version is required.", IvMasterErrorCode.Concurrency));

        return PostCoreAsync(
            request.OutputId,
            request.ExpectedRowVersion,
            request.ExpectedDocumentRevision,
            request.ExpectedContentFingerprint,
            cancellationToken);
    }

    internal static string ComputeConfirmedContentFingerprint(ProductionOutputDetail detail) =>
        ErpWeb.Core.StockLedger.StockPostingFingerprint.Create(new
        {
            detail.Uid,
            detail.DocumentNo,
            detail.DocumentRevision,
            detail.WorkOrderId,
            detail.WorkOrderOperationId,
            detail.RouteStepId,
            ProductionDateTicks = detail.ProductionDate.Ticks,
            ShiftCode = Normalize(detail.ShiftCode) ?? string.Empty,
            ActualMachineCode = Normalize(detail.ActualMachineCode) ?? string.Empty,
            OperatorCode = Normalize(detail.OperatorCode) ?? string.Empty,
            GoodQty = IvQty.Round(detail.GoodQty),
            ScrapQty = IvQty.Round(detail.ScrapQty),
            RejectQty = IvQty.Round(detail.RejectQty),
            HoldQty = IvQty.Round(detail.HoldQty),
            detail.OutputItemCode,
            detail.OutputUom,
            OutputLotNo = (detail.OutputLotNo ?? string.Empty).Trim(),
            WipConsumptionPolicy = ProductionWipConsumptionPolicies.NormalizeOrStrict(detail.WipConsumptionPolicy),
            Materials = (detail.Materials ?? [])
                .OrderBy(x => x.IsHandoff)
                .ThenBy(x => x.IsHandoff ? 0L : x.WorkOrderMaterialId)
                .Select(x => new
                {
                    x.IsHandoff,
                    WorkOrderMaterialId = x.IsHandoff ? 0L : x.WorkOrderMaterialId,
                    ConsumeQty = IvQty.Round(x.ConsumeQty),
                    StandardQty = IvQty.Round(x.StandardQty),
                    VarianceQty = IvQty.Round(x.VarianceQty),
                    VarianceReasonCode = ProductionMaterialVarianceReasonCodes.Normalize(x.VarianceReasonCode) ?? string.Empty,
                    VarianceReasonText = (x.VarianceReasonText ?? string.Empty).Trim(),
                })
                .ToArray()
        }, new { }).RequestFingerprint;

    internal static string ComputeConfirmedContentFingerprint(
        ProductionOutput output,
        IReadOnlyCollection<ProductionOutputMaterial> materials) =>
        ErpWeb.Core.StockLedger.StockPostingFingerprint.Create(new
        {
            output.Uid,
            output.DocumentNo,
            output.DocumentRevision,
            output.WorkOrderId,
            output.WorkOrderOperationId,
            output.RouteStepId,
            ProductionDateTicks = output.ProductionDate.Ticks,
            ShiftCode = Normalize(output.ShiftCode) ?? string.Empty,
            ActualMachineCode = Normalize(output.ActualMachineCode) ?? string.Empty,
            OperatorCode = Normalize(output.OperatorCode) ?? string.Empty,
            GoodQty = IvQty.Round(output.GoodQty),
            ScrapQty = IvQty.Round(output.ScrapQty),
            RejectQty = IvQty.Round(output.RejectQty),
            HoldQty = IvQty.Round(output.HoldQty),
            output.OutputItemCode,
            output.OutputUom,
            OutputLotNo = (output.OutputLotNo ?? string.Empty).Trim(),
            WipConsumptionPolicy = ProductionWipConsumptionPolicies.NormalizeOrStrict(output.WipConsumptionPolicy),
            Materials = (materials ?? [])
                .OrderBy(x => x.IsHandoff)
                .ThenBy(x => x.IsHandoff ? 0L : (x.WorkOrderMaterialId ?? 0L))
                .Select(x => new
                {
                    x.IsHandoff,
                    WorkOrderMaterialId = x.IsHandoff ? 0L : (x.WorkOrderMaterialId ?? 0L),
                    ConsumeQty = IvQty.Round(x.ConsumeQty),
                    StandardQty = IvQty.Round(x.StandardQty),
                    VarianceQty = IvQty.Round(x.VarianceQty),
                    VarianceReasonCode = ProductionMaterialVarianceReasonCodes.Normalize(x.VarianceReasonCode) ?? string.Empty,
                    VarianceReasonText = (x.VarianceReasonText ?? string.Empty).Trim(),
                })
                .ToArray()
        }, new { }).RequestFingerprint;

    private async Task<IvMasterOperationResult<ProductionOutputDetail>> PostCoreAsync(
        long outputId,
        byte[]? expectedRowVersion,
        int? expectedDocumentRevision,
        string? expectedContentFingerprint,
        CancellationToken cancellationToken)
    {
        var isGuarded = expectedRowVersion is not null || expectedDocumentRevision.HasValue;
        if (!await CanAccessAsync(PermissionCodes.Post, cancellationToken))
            return Fail("Access denied.", IvMasterErrorCode.AccessDenied);
        var scope = WriteScope();
        if (scope is null) return Fail("A company, branch and user scope is required.", IvMasterErrorCode.InvalidScope);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var executionWorkOrderId = await db.ProductionOutputs.AsNoTracking()
            .Where(x => x.Uid == outputId && x.CompanyCode == scope.CompanyCode && x.BranchCode == scope.BranchCode)
            .Select(x => (long?)x.WorkOrderId)
            .SingleOrDefaultAsync(cancellationToken);
        if (executionWorkOrderId is null)
            return Fail("Production output was not found.", IvMasterErrorCode.NotFound);

        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        string? documentNo = null;
        try
        {
            await new ErpWeb.Core.StockLedger.BranchStockTransactionLock().AcquireAsync(db, scope.CompanyCode, scope.BranchCode!, cancellationToken);
            await ProductionWorkOrderExecutionLock.AcquireAsync(
                db, scope.CompanyCode, scope.BranchCode!, executionWorkOrderId.Value, cancellationToken);
            var output = await LockOutputAsync(db, scope.CompanyCode, scope.BranchCode!, outputId, cancellationToken);
            if (output is null) return Fail("Production output was not found.", IvMasterErrorCode.NotFound);
            documentNo = output.DocumentNo;
            if (output.WorkOrderId != executionWorkOrderId.Value)
                return Fail("The Daily Production Work Order changed while posting; reload and retry.", IvMasterErrorCode.Concurrency);
            if (output.DeletedAtUtc is not null)
                return Fail(TransactionLifecycleGuard.ArchivedError(output.DeletedAtUtc, "This production output")!);
            if (isGuarded)
            {
                if (output.DocumentRevision != expectedDocumentRevision!.Value)
                    return Fail("The Daily Production document revision changed (for example after rollback or external update). Reload and reconfirm before posting.", IvMasterErrorCode.Concurrency);

                if (output.Status == ProductionOutputStatuses.Posted)
                {
                    var postedLink = await LockOutputPostLinkAsync(db, scope.CompanyCode, scope.BranchCode!, output.Uid, output.DocumentRevision, cancellationToken);
                    var hasSealedPosting = output.PostingId is long postedId
                        && postedLink is not null
                        && postedLink.Status == ProductionPostingLinkStatuses.Succeeded
                        && await db.StockPostings.AsNoTracking().AnyAsync(x =>
                            x.Id == postedId
                            && x.CompanyCode == scope.CompanyCode
                            && x.BranchCode == scope.BranchCode
                            && x.SourceDocumentType == ProductionDocumentTypes.ProductionOutput
                            && x.SourceDocumentId == output.Uid.ToString(System.Globalization.CultureInfo.InvariantCulture)
                            && x.DocumentRevision == output.DocumentRevision
                            && x.PostingRole == "PRIMARY"
                            && x.SealedAtUtc != null, cancellationToken);
                    if (!hasSealedPosting)
                        return Fail("The Daily Production document is marked POSTED without sealed posting evidence for this revision; manual reconciliation is required.", IvMasterErrorCode.Concurrency);

                    if (string.IsNullOrWhiteSpace(expectedContentFingerprint))
                        return Fail("The Daily Production document is already POSTED; reload to reconcile.", IvMasterErrorCode.Concurrency);

                    var postedMaterials = await db.ProductionOutputMaterials.AsNoTracking()
                        .Where(x => x.ProductionOutputId == output.Uid && x.DocumentRevision == output.DocumentRevision)
                        .OrderBy(x => x.IsHandoff).ThenBy(x => x.WorkOrderMaterialId)
                        .ToListAsync(cancellationToken);
                    var actualFingerprint = ComputeConfirmedContentFingerprint(output, postedMaterials);
                    if (!string.Equals(actualFingerprint, expectedContentFingerprint, StringComparison.Ordinal))
                        return Fail("The Daily Production document was modified and posted externally with different content; manual review is required.", IvMasterErrorCode.Concurrency);

                    await tx.CommitAsync(cancellationToken);
                    return Ok(await MapDetailAsync(db, scope, output.Uid, cancellationToken));
                }

                if (output.Status != ProductionOutputStatuses.New)
                    return Fail("Only NEW drafts can be posted.");
                if (!output.RowVersion.SequenceEqual(expectedRowVersion!))
                    return Fail("The Daily Production draft was modified by another user. Reload and reconfirm before posting.", IvMasterErrorCode.Concurrency);
            }
            else
            {
                if (output.Status == ProductionOutputStatuses.Posted)
                    return Ok(await MapDetailAsync(db, scope, output.Uid, cancellationToken));
                if (output.Status != ProductionOutputStatuses.New)
                    return Fail("Only NEW drafts can be posted.");
            }
            if (TransactionPostingDateGuard.FutureDateError(output.ProductionDate, _clock.Today)
                is string futureDateError)
                return Fail(futureDateError);
            var wipConsumptionPolicy = ProductionWipConsumptionPolicies.NormalizeOrStrict(output.WipConsumptionPolicy);

            var link = await LockOutputPostLinkAsync(db, scope.CompanyCode, scope.BranchCode!, output.Uid, output.DocumentRevision, cancellationToken);
            if (link is null) return Fail("Posting link was not found.");
            if (link.DocumentRevision != output.DocumentRevision)
                return Fail("The current posting link revision does not match the Daily Production document.", IvMasterErrorCode.Concurrency);
            if (link.Status == ProductionPostingLinkStatuses.Succeeded)
            {
                if (isGuarded)
                    return Fail("The posting link is marked SUCCEEDED while the Daily Production document is still NEW; manual reconciliation is required.", IvMasterErrorCode.Concurrency);
                return Ok(await MapDetailAsync(db, scope, output.Uid, cancellationToken));
            }
            if (link.Status != ProductionPostingLinkStatuses.Draft)
                return Fail("Posting link is not in DRAFT status.");

            var order = await LockWorkOrderAsync(db, output.WorkOrderId, cancellationToken);
            if (order is null) return Fail("Work Order was not found.", IvMasterErrorCode.NotFound);
            if (order.Status is not (ProductionWorkOrderStatuses.Released or ProductionWorkOrderStatuses.InProgress))
                return Fail("Work Order must be RELEASED or IN_PROGRESS.");
            if (order.SnapshotRevision != output.SnapshotRevision
                || !string.Equals(order.SnapshotHash, output.SnapshotHash, StringComparison.Ordinal))
                return Fail("Work Order snapshot changed; recreate the Daily Production draft.");
            if (!ProductionSnapshotHashVersions.SupportsDailyProduction(order.SnapshotHashVersion))
                return Fail("Work Order snapshot must be refreshed to the current production costing contract before Daily Production.");
            var absorbedCostEnabled = ProductionSnapshotHashVersions.UsesAbsorbedConversionCost(order.SnapshotHashVersion);

            var routeStep = await LockRouteStepAsync(db, output.RouteStepId, cancellationToken);
            var operation = await LockOperationAsync(db, output.WorkOrderOperationId, cancellationToken);
            if (routeStep is null || operation is null)
                return Fail("Route step or operation was not found.");
            if (string.IsNullOrWhiteSpace(routeStep.OutputType))
                return Fail("Route OutputType is null; refresh the Work Order.");
            if (routeStep.YieldPercent is not null and not 100m)
                return Fail("YieldPercent must be 100 for this milestone.");

            await db.Entry(operation).Collection(x => x.Machines).LoadAsync(cancellationToken);
            await db.Entry(operation).Collection(x => x.Labours).LoadAsync(cancellationToken);
            foreach (var machine in operation.Machines)
                await db.Entry(machine).Collection(x => x.Labours).LoadAsync(cancellationToken);

            // The Work Order lock serializes Daily Production posts and rollbacks for this order.
            // Lock the complete execution graph in deterministic routing order before evaluating it,
            // so a predecessor rollback cannot invalidate this decision before commit.
            var sequenceRouteSteps = await LockRouteStepsForWorkOrderAsync(db, order.Uid, cancellationToken);
            var sequenceOperations = await LockOperationsForWorkOrderAsync(db, order.Uid, cancellationToken);
            var sequence = _operationEligibility.Evaluate(
                operation, sequenceRouteSteps, sequenceOperations);
            if (!sequence.IsEligible)
                return Fail(sequence.BlockingReason!);

            if (await ValidateActualMachineAsync(db, scope, operation, output.ActualMachineCode,
                    cancellationToken, holdForPosting: true) is { } machineError)
                return Fail(machineError);

            var currentMaterialRows = await db.ProductionOutputMaterials.AsNoTracking()
                .Where(x => x.ProductionOutputId == output.Uid && x.DocumentRevision == output.DocumentRevision)
                .OrderBy(x => x.IsHandoff).ThenBy(x => x.WorkOrderMaterialId).ToListAsync(cancellationToken);
            var command = BuildOutputPostingCommand(
                output, reversal: false, output.ProductionDate, link.PostingRequestId, null, link.Uid, currentMaterialRows);
            var ledger = await _stockCoordinator.BeginInTransactionAsync(db, command, cancellationToken);
            if (ledger.Error is not null) return Fail(ledger.Error.Message);
            if (ledger.WasReplay)
                return Fail("A sealed V2 posting already exists for this Daily Production request, but the Production document is not marked posted. Posting was not repeated. Run posting reconciliation.");
            if (!ledger.LedgerEnabled || ledger.Context is null)
                return Fail("Daily Production requires an active V2 stock ledger for this company/branch.");
            var ledgerContext = ledger.Context;
            await using var postingScope = new StockPostingAbortScope(_stockCoordinator, ledgerContext);

            var siblings = await db.ProductionWorkOrderOperations
                .Where(x => x.RouteStepId == routeStep.Uid)
                .OrderBy(x => x.ProcessSequence)
                .ThenBy(x => x.Uid)
                .ToListAsync(cancellationToken);
            if (ProductionProcessHandoff.ValidateFinalIsLast(siblings) is { } finalError)
                return Fail(finalError);

            var processed = IvQty.Round(output.GoodQty + output.ScrapQty + output.RejectQty + output.HoldQty);
            var qaError = await _qaNonGood.ClaimDailyProductionAsync(
                db, scope.CompanyCode, scope.BranchCode!, output, cancellationToken);
            if (qaError is not null)
                return Fail(qaError);
            var operationRemaining = IvQty.Round(operation.PlannedOutputQty - operation.GoodQty);
            if (output.GoodQty > operationRemaining)
                return Fail($"Good qty {output.GoodQty} exceeds operation remaining {operationRemaining}.");

            var priorError = ProductionProcessHandoff.TryGetImmediatePrior(siblings, operation, out var priorOperation);
            if (priorError is not null) return Fail(priorError);
            var nextError = ProductionProcessHandoff.TryGetImmediateNext(siblings, operation, out var nextOperation);
            if (nextError is not null) return Fail(nextError);

            var producesHandoff = ProductionProcessHandoff.IsHandoffProducer(operation, nextOperation);
            ProductionProcessHandoff.QtyContract? producerContract = null;
            if (producesHandoff && output.GoodQty > 0m)
            {
                if (ProductionProcessHandoff.ResolveProducerContract(operation, routeStep, out producerContract) is { } producerUomError)
                    return Fail(producerUomError);
            }

            ProductionProcessHandoff.QtyContract? consumerContract = null;
            ProductionBalLot? handoffLot = null;
            decimal handoffConsumeQty = 0m;
            decimal handoffConsumeBase = 0m;
            if (priorOperation is not null)
            {
                var priorContractError = ProductionProcessHandoff.ResolveProducerContract(
                    priorOperation, routeStep, out var priorContract);
                if (priorContractError is not null) return Fail(priorContractError);
                if (priorContract is null) return Fail("Previous-process handoff UOM could not be resolved.");

                if (ProductionProcessHandoff.ResolveConsumerContract(
                        operation, routeStep, priorContract.Uom, out consumerContract) is { } consumerUomError)
                    return Fail(consumerUomError);
                if (consumerContract is null) return Fail("Process handoff UOM could not be resolved.");

                handoffConsumeQty = processed;
                if (handoffConsumeQty > 0m)
                {
                    handoffConsumeBase = ProductionProcessHandoff.ToBaseQty(
                        handoffConsumeQty, consumerContract.ConversionFactorToBase);
                    handoffLot = await LockHandoffLotAsync(
                        db, scope.CompanyCode, scope.BranchCode!, order.Uid, priorOperation.Uid,
                        routeStep.OutputItemCode, cancellationToken);
                    if (handoffLot is null || handoffLot.BaseQty <= 0m)
                        return Fail($"Insufficient previous-process balance for {routeStep.OutputItemCode}.");
                    if (handoffLot.LastMovementDate.HasValue
                        && handoffLot.LastMovementDate.Value > output.ProductionDate)
                        return Fail($"Lot {handoffLot.LotNo} has a future LastMovementDate.");
                    if (handoffConsumeBase > handoffLot.BaseQty)
                        return Fail($"Insufficient previous-process balance for {routeStep.OutputItemCode}.");
                }
            }

            var isFinalFg = operation.IsFinalOperation
                && string.Equals(routeStep.OutputType, PrRouteOutputTypes.FinishedGoods, StringComparison.OrdinalIgnoreCase);
            decimal goodForWo = 0m, scrapForWo = 0m, rejectForWo = 0m, holdForWo = 0m;
            if (isFinalFg)
            {
                if (!string.Equals(routeStep.OutputBaseUom, order.OutputUom, StringComparison.OrdinalIgnoreCase))
                    return Fail("Terminal FG OutputBaseUom must equal Work Order OutputUom.");
                var factor = routeStep.OutputConversionFactorToBase ?? 0m;
                if (factor <= 0m) return Fail("Route OutputConversionFactorToBase is missing.");
                goodForWo = IvQty.Round(output.GoodQty * factor);
                scrapForWo = IvQty.Round(output.ScrapQty * factor);
                rejectForWo = IvQty.Round(output.RejectQty * factor);
                holdForWo = IvQty.Round(output.HoldQty * factor);
                var woRemaining = ProductionWorkOrderCalc.OpenProductionQty(
                    order.PlannedQty, order.GoodQty, order.ApprovedVarianceQty);
                if (goodForWo > woRemaining)
                    return Fail($"Good qty for Work Order ({goodForWo}) exceeds remaining {woRemaining}.");
            }

            var materials = await db.ProductionWorkOrderMaterials
                .Where(x => x.WorkOrderOperationId == operation.Uid)
                .OrderBy(x => x.Uid)
                .ToListAsync(cancellationToken);
            foreach (var materialId in materials.Select(x => x.Uid))
                await LockMaterialAsync(db, materialId, cancellationToken);

            var outputFacts = await db.ProductionOutputMaterials
                .Where(x => x.ProductionOutputId == output.Uid && x.DocumentRevision == output.DocumentRevision)
                .ToListAsync(cancellationToken);
            var requirements = await WorkOrderMaterialRequirementResolver.LoadAsync(db, operation, materials, cancellationToken);
            if (requirements.IsBeforeCutover(output.ProductionDate))
                return Fail("The production date is before the approved material cutover.");
            if (requirements.HasActiveCutover && IvQty.Round(operation.ProcessedQty + processed) > operation.PlannedOutputQty)
                return Fail("Processed output would exceed the approved material cutover basis. Resolve scrap, rejects or holds before continuing.");
            if (requirements.HasChanges && await db.ProductionOutputs.AnyAsync(other => other.WorkOrderOperationId == operation.Uid
                && other.Uid != output.Uid && other.Status == ProductionOutputStatuses.New && other.DeletedAtUtc == null, cancellationToken))
                return Fail("Resolve the overlapping Daily Production draft before posting this run.");
            if (requirements.HasActiveCutover && await HasLaterCutoverOutputAsync(db, output, cancellationToken))
                return Fail("The production date precedes an active run on this operation. Use a date at or after the latest posted run.");
            foreach (var material in materials)
            {
                var standard = requirements.StandardQty(material, operation, operation.ProcessedQty, processed);
                var max = ProductionMaterialExecutionCalc.DailyProductionMaxQty(standard, material.Tolerance);
                var fact = outputFacts.SingleOrDefault(x => x.WorkOrderMaterialId == material.Uid);
                if (fact is null)
                    return Fail($"Daily Production material fact is missing for {material.ComponentCode}.");
                if (fact.StandardQty != standard)
                    return Fail($"Saved standard for {material.ComponentCode} no longer matches the Work Order snapshot.");
                if (requirements.IsAffected(material.Uid) && standard <= 0m && fact.ConsumeQty > 0m)
                    return Fail($"{material.ComponentCode} is outside the material cutover for this production run.");
                var support = ProductionOutputMaterialSupport.BlockingReason(material);
                if (standard > 0m && support is not null)
                    return Fail(support);
                var consumeError = ProductionOutputMaterialFacts.ValidateConsume(
                    fact.ConsumeQty, standard, max, fact.VarianceReasonCode, fact.VarianceReasonText, interactive: false);
                if (consumeError is not null)
                    return Fail($"{material.ComponentCode}: {consumeError}");
            }

            var now = _clock.Now;
            var user = TruncateUser(scope.UserId);
            var consumeFacts = new List<(
                ProductionWorkOrderMaterial Material,
                ProductionBalLot Lot,
                decimal MaterialQty,
                decimal LotQty,
                decimal BaseQty)>();
            var remainingBaseByLot = new Dictionary<long, decimal>();

            foreach (var material in materials)
            {
                var fact = outputFacts.Single(x => x.WorkOrderMaterialId == material.Uid);
                var required = fact.ConsumeQty;
                if (required <= 0m) continue;

                var support = ProductionOutputMaterialSupport.BlockingReason(material);
                if (support is not null)
                    return Fail(support);

                var requiredBase = IvQty.Round(required * material.ConversionFactorToBase);
                List<ProductionBalLot> lots;
                if (string.Equals(material.SupplySource, PrMaterialSupplySources.InternalRouteWip, StringComparison.OrdinalIgnoreCase))
                {
                    if (material.ProducingRouteStepId is null)
                        return Fail($"Material {material.ComponentCode} has no producing route step.");
                    if (wipConsumptionPolicy == ProductionWipConsumptionPolicies.SharedBomWip)
                    {
                        lots = await LockEligibleSharedBomWipLotsAsync(
                            db, scope, routeStep, material, output.ProductionDate, cancellationToken);
                    }
                    else
                    {
                        lots = await LockBalLotsAsync(db, scope.CompanyCode, scope.BranchCode!,
                            ProductionBalLotKinds.Wip, order.Uid, material.ProducingRouteStepId, material.ComponentCode,
                            cancellationToken);
                    }
                }
                else if (string.Equals(material.IssueMethod, PrMaterialIssueMethods.Manual, StringComparison.OrdinalIgnoreCase)
                         && (material.SupplySource is PrMaterialSupplySources.Purchased or PrMaterialSupplySources.ExternalSupply))
                {
                    lots = await LockBalLotsForMaterialAsync(db, material.Uid, cancellationToken);
                }
                else
                {
                    return Fail($"Unsupported supply for {material.ComponentCode}.");
                }

                lots = lots
                    .Where(x => x.BaseQty > 0m)
                    .OrderBy(x => x.LastMovementDate ?? DateTime.MinValue)
                    .ThenBy(x => x.LotNo, StringComparer.Ordinal)
                    .ThenBy(x => x.Uid)
                    .ToList();

                var remainingBase = requiredBase;
                foreach (var lot in lots)
                {
                    if (remainingBase <= 0m) break;
                    if (lot.LastMovementDate.HasValue && lot.LastMovementDate.Value > output.ProductionDate)
                        return Fail($"Lot {lot.LotNo} has a future LastMovementDate.");

                    var availableBase = remainingBaseByLot.GetValueOrDefault(lot.Uid, lot.BaseQty);
                    if (availableBase <= 0m) continue;
                    var takeBase = Math.Min(availableBase, remainingBase);
                    if (IvQty.Round(takeBase) <= 0m) continue;
                    var materialQty = material.ConversionFactorToBase > 0m
                        ? IvQty.Round(takeBase / material.ConversionFactorToBase)
                        : takeBase;
                    var lotQty = lot.ConversionFactorToBase > 0m
                        ? IvQty.Round(takeBase / lot.ConversionFactorToBase)
                        : takeBase;
                    if (materialQty <= 0m || lotQty <= 0m)
                        return Fail($"The allocation for {material.ComponentCode} rounds to zero in its source UOM.");
                    consumeFacts.Add((material, lot, materialQty, lotQty, takeBase));
                    remainingBaseByLot[lot.Uid] = IvQty.Round(availableBase - takeBase);
                    remainingBase = IvQty.Round(remainingBase - takeBase);
                }

                if (remainingBase > 0m)
                    return Fail(wipConsumptionPolicy == ProductionWipConsumptionPolicies.SharedBomWip
                        && string.Equals(material.SupplySource, PrMaterialSupplySources.InternalRouteWip, StringComparison.OrdinalIgnoreCase)
                            ? $"Insufficient eligible shared BOM WIP for {material.ComponentCode} at this production location and date."
                            : $"Insufficient production balance for {material.ComponentCode}.");
            }

            var consumedLots = consumeFacts
                .Select(x => x.Lot)
                .Concat(
                    handoffLot is not null && handoffConsumeBase > 0m
                        ? [handoffLot]
                        : [])
                .DistinctBy(x => x.Uid)
                .OrderBy(x => x.Uid)
                .ToList();
            foreach (var lot in consumedLots)
            {
                if (await ProductionCostReadiness.PoolValuationError(db, lot, cancellationToken) is { } poolError)
                    return Fail(poolError);
            }

            var willProducePool =
                (producesHandoff && output.GoodQty > 0m && producerContract is not null)
                || (operation.IsFinalOperation
                    && output.GoodQty > 0m
                    && routeStep.OutputType is PrRouteOutputTypes.WipStocked or PrRouteOutputTypes.FinishedGoods);

            var absorbedCost = ProductionAbsorbedCostResult.Success([]);
            if (absorbedCostEnabled && willProducePool && output.GoodQty > 0m)
            {
                absorbedCost = _absorbedCostCalculator.Calculate(operation,
                    output.GoodQty, output.OutputUom, routeStep.OutputUom);
                if (!absorbedCost.Succeeded)
                    return Fail(absorbedCost.FailureMessage!);
            }

            var conversionCost = absorbedCost.TotalCost;
            var hasCostAuthority = consumedLots.Count > 0 || conversionCost > 0m;
            if (willProducePool
                && ((!absorbedCostEnabled && consumedLots.Count == 0) || (absorbedCostEnabled && !hasCostAuthority)))
                return Fail("Daily Production has Good Qty but no verified consumed or absorbed conversion cost basis. Posting would create an UNVALUED production pool.");

            link.Status = ProductionPostingLinkStatuses.Pending;
            await db.SaveChangesAsync(cancellationToken);

            // Apply consumption
            var totalConsumedCost = 0m;
            foreach (var fact in consumeFacts.OrderBy(x => x.Lot.Uid))
            {
                var lot = fact.Lot;
                var remainingBase = IvQty.Round(lot.BaseQty - fact.BaseQty);
                var holdError = await AssertHoldAllowsRemainingAsync(
                    db, scope.CompanyCode, scope.BranchCode!, lot.Uid, remainingBase, cancellationToken);
                if (holdError is not null)
                    return Fail(holdError);
                // A final depletion receives the exact remaining cost. This prevents rounded
                // proportional splits from leaving value stranded in an empty production pile.
                var takeCost = remainingBase <= 0m
                    ? lot.TotalCost
                    : StockLedgerPrecision.Money(lot.TotalCost * (fact.BaseQty / lot.BaseQty));
                lot.Qty = IvQty.Round(lot.Qty - fact.LotQty);
                lot.BaseQty = remainingBase;
                lot.TotalCost = StockLedgerPrecision.Money(lot.TotalCost - takeCost);
                lot.AverageUnitCost = lot.BaseQty > 0m ? StockLedgerPrecision.Money(lot.TotalCost / lot.BaseQty) : 0m;
                lot.LastMovementDate = output.ProductionDate;
                totalConsumedCost = StockLedgerPrecision.Money(totalConsumedCost + takeCost);

                var balMov = new ProductionBalLotMovement
                {
                    ProductionBalLotId = lot.Uid,
                    MovementType = ProductionBalLotMovementTypes.Consume,
                    Qty = fact.LotQty,
                    Uom = lot.Uom,
                    BaseQty = fact.BaseQty,
                    BaseUom = lot.BaseUom,
                    UnitCost = fact.BaseQty > 0m ? StockLedgerPrecision.Money(takeCost / fact.BaseQty) : 0m,
                    TotalCost = takeCost,
                    WorkOrderId = order.Uid,
                    WorkOrderMaterialId = fact.Material.Uid,
                    WorkOrderOperationId = operation.Uid,
                    RouteStepId = routeStep.Uid,
                    ProductionOutputId = output.Uid,
                    PostingLinkId = link.Uid,
                    DocumentType = ProductionDocumentTypes.ProductionOutput,
                    DocumentNo = output.DocumentNo,
                    MovementDate = output.ProductionDate,
                    CreatedDate = now,
                    CreatedBy = user,
                };
                db.ProductionBalLotMovements.Add(balMov);
                await db.SaveChangesAsync(cancellationToken);

                db.ProductionMaterialMovements.Add(new ProductionMaterialMovement
                {
                    CompanyCode = scope.CompanyCode,
                    BranchCode = scope.BranchCode!,
                    WorkOrderId = order.Uid,
                    WorkOrderMaterialId = fact.Material.Uid,
                    WorkOrderOperationId = operation.Uid,
                    MovementType = ProductionMaterialMovementTypes.Consume,
                    MovementDate = output.ProductionDate,
                    ItemCode = fact.Material.ComponentCode,
                    Qty = fact.MaterialQty,
                    Uom = fact.Material.RequiredUom ?? lot.Uom,
                    BaseQty = fact.BaseQty,
                    BaseUom = lot.BaseUom,
                    ConversionFactorToBase = fact.Material.ConversionFactorToBase,
                    WarehouseCode = lot.WarehouseCode ?? string.Empty,
                    LocationCode = lot.LocationCode ?? string.Empty,
                    LotNo = lot.LotNo ?? string.Empty,
                    FromBalLocId = lot.SourceIvBalLocId,
                    ItemStatus = string.Empty,
                    UnitCost = balMov.UnitCost,
                    TotalCost = takeCost,
                    PostingLinkId = link.Uid,
                    OriginalMovementId = lot.Kind == ProductionBalLotKinds.MaterialIn
                        ? lot.OriginalIssueMovementId
                        : null,
                    ProductionBalLotId = lot.Uid,
                    ProductionBalLotMovementId = balMov.Uid,
                    ProductionOutputId = output.Uid,
                    CreatedDate = now,
                    CreatedBy = user,
                });
            }

            if (handoffLot is not null && handoffConsumeQty > 0m && consumerContract is not null)
            {
                var remainingHandoff = IvQty.Round(handoffLot.BaseQty - handoffConsumeBase);
                var holdError = await AssertHoldAllowsRemainingAsync(
                    db, scope.CompanyCode, scope.BranchCode!, handoffLot.Uid, remainingHandoff, cancellationToken);
                if (holdError is not null)
                    return Fail(holdError);
                var handoffCost = remainingHandoff <= 0m
                    ? handoffLot.TotalCost
                    : StockLedgerPrecision.Money(handoffLot.TotalCost * (handoffConsumeBase / handoffLot.BaseQty));
                handoffLot.Qty = IvQty.Round(handoffLot.Qty - handoffConsumeQty);
                handoffLot.BaseQty = remainingHandoff;
                handoffLot.TotalCost = StockLedgerPrecision.Money(handoffLot.TotalCost - handoffCost);
                handoffLot.AverageUnitCost = handoffLot.BaseQty > 0m
                    ? StockLedgerPrecision.Money(handoffLot.TotalCost / handoffLot.BaseQty)
                    : 0m;
                handoffLot.LastMovementDate = output.ProductionDate;
                totalConsumedCost = StockLedgerPrecision.Money(totalConsumedCost + handoffCost);

                db.ProductionBalLotMovements.Add(new ProductionBalLotMovement
                {
                    ProductionBalLotId = handoffLot.Uid,
                    MovementType = ProductionBalLotMovementTypes.Consume,
                    Qty = handoffConsumeQty,
                    Uom = consumerContract.Uom,
                    BaseQty = handoffConsumeBase,
                    BaseUom = consumerContract.BaseUom,
                    UnitCost = handoffConsumeBase > 0m ? StockLedgerPrecision.Money(handoffCost / handoffConsumeBase) : 0m,
                    TotalCost = handoffCost,
                    WorkOrderId = order.Uid,
                    WorkOrderOperationId = operation.Uid,
                    RouteStepId = routeStep.Uid,
                    ProductionOutputId = output.Uid,
                    PostingLinkId = link.Uid,
                    DocumentType = ProductionDocumentTypes.ProductionOutput,
                    DocumentNo = output.DocumentNo,
                    MovementDate = output.ProductionDate,
                    CreatedDate = now,
                    CreatedBy = user,
                });
            }

            var producedCost = StockLedgerPrecision.Money(totalConsumedCost + conversionCost);

            if (producesHandoff && output.GoodQty > 0m && producerContract is not null)
            {
                var produceBase = ProductionProcessHandoff.ToBaseQty(
                    output.GoodQty, producerContract.ConversionFactorToBase);
                var createdOrUpdated = await LockOrCreateHandoffLotAsync(
                    db, scope, order, routeStep, operation, output, producerContract, produceBase,
                    producedCost, cancellationToken);
                if (createdOrUpdated.Error is not null)
                    return Fail(createdOrUpdated.Error);

                db.ProductionBalLotMovements.Add(new ProductionBalLotMovement
                {
                    ProductionBalLotId = createdOrUpdated.Lot!.Uid,
                    MovementType = ProductionBalLotMovementTypes.Produce,
                    Qty = output.GoodQty,
                    Uom = producerContract.Uom,
                    BaseQty = produceBase,
                    BaseUom = producerContract.BaseUom,
                    UnitCost = produceBase > 0m ? StockLedgerPrecision.Money(producedCost / produceBase) : 0m,
                    TotalCost = producedCost,
                    WorkOrderId = order.Uid,
                    WorkOrderOperationId = operation.Uid,
                    RouteStepId = routeStep.Uid,
                    ProductionOutputId = output.Uid,
                    PostingLinkId = link.Uid,
                    DocumentType = ProductionDocumentTypes.ProductionOutput,
                    DocumentNo = output.DocumentNo,
                    MovementDate = output.ProductionDate,
                    CreatedDate = now,
                    CreatedBy = user,
                });
            }

            // Produce WIP/FG staging when final + GoodQty > 0 + stocked/FG
            if (operation.IsFinalOperation
                && output.GoodQty > 0m
                && routeStep.OutputType is PrRouteOutputTypes.WipStocked or PrRouteOutputTypes.FinishedGoods)
            {
                var factor = routeStep.OutputConversionFactorToBase ?? 1m;
                var produceBase = IvQty.Round(output.GoodQty * factor);
                var wipLot = await LockOrCreateWipLotAsync(
                    db, scope, order, routeStep, operation, output, produceBase, producedCost, now, user, cancellationToken);
                var produceMov = new ProductionBalLotMovement
                {
                    ProductionBalLotId = wipLot.Uid,
                    MovementType = ProductionBalLotMovementTypes.Produce,
                    Qty = output.GoodQty,
                    Uom = output.OutputUom,
                    BaseQty = produceBase,
                    BaseUom = routeStep.OutputBaseUom ?? output.OutputUom,
                    UnitCost = produceBase > 0m ? StockLedgerPrecision.Money(producedCost / produceBase) : 0m,
                    TotalCost = producedCost,
                    WorkOrderId = order.Uid,
                    WorkOrderOperationId = operation.Uid,
                    RouteStepId = routeStep.Uid,
                    ProductionOutputId = output.Uid,
                    PostingLinkId = link.Uid,
                    DocumentType = ProductionDocumentTypes.ProductionOutput,
                    DocumentNo = output.DocumentNo,
                    MovementDate = output.ProductionDate,
                    CreatedDate = now,
                    CreatedBy = user,
                };
                db.ProductionBalLotMovements.Add(produceMov);
            }

            // Material and balance movement facts must form one complete persisted set before
            // execution aggregates are projected from the database.
            await db.SaveChangesAsync(cancellationToken);

            if (absorbedCost.Lines.Count > 0)
            {
                var produceMovements = await db.ProductionBalLotMovements
                    .Where(x => x.ProductionOutputId == output.Uid
                        && x.PostingLinkId == link.Uid
                        && x.MovementType == ProductionBalLotMovementTypes.Produce
                        && x.OriginalMovementId == null)
                    .OrderBy(x => x.Uid)
                    .ToListAsync(cancellationToken);
                if (produceMovements.Count != 1)
                    return Fail("Absorbed conversion cost requires exactly one current forward PRODUCE movement.");

                var produceMovement = produceMovements[0];
                foreach (var line in absorbedCost.Lines)
                {
                    db.ProductionConversionCostFacts.Add(new ProductionConversionCostFact
                    {
                        CompanyCode = scope.CompanyCode,
                        BranchCode = scope.BranchCode!,
                        StockPostingId = ledgerContext.Posting.Id,
                        ProductionOutputId = output.Uid,
                        ProductionMovementId = produceMovement.Uid,
                        WorkOrderId = order.Uid,
                        RouteStepId = routeStep.Uid,
                        WorkOrderOperationId = operation.Uid,
                        CostType = line.CostType,
                        SourceLineKey = line.SourceLineKey,
                        WorkOrderLabourId = line.WorkOrderLabourId,
                        WorkOrderMachineId = line.WorkOrderMachineId,
                        BasisQty = line.BasisQty,
                        BasisUom = line.BasisUom,
                        RatePerOutputUnit = line.RatePerOutputUnit,
                        CostAmount = line.CostAmount,
                        CreatedAtUtc = ledgerContext.Posting.PostedAtUtc,
                        CreatedBy = user
                    });
                }

                await db.SaveChangesAsync(cancellationToken);
            }

            operation.GoodQty = IvQty.Round(operation.GoodQty + output.GoodQty);
            operation.ScrapQty = IvQty.Round(operation.ScrapQty + output.ScrapQty);
            operation.RejectQty = IvQty.Round(operation.RejectQty + output.RejectQty);
            operation.HoldQty = IvQty.Round(operation.HoldQty + output.HoldQty);
            operation.ProcessedQty = IvQty.Round(
                operation.GoodQty + operation.ScrapQty + operation.RejectQty + operation.HoldQty);
            operation.RemainingQty = IvQty.Round(Math.Max(operation.PlannedOutputQty - operation.GoodQty, 0m));

            await RebuildWorkOrderMaterialExecutionProjectionAsync(
                db, materials.Select(x => x.Uid).ToList(), output.Uid,
                ProductionOutputProjectionTransition.IncludeCurrentPost, cancellationToken);

            if (isFinalFg)
            {
                order.GoodQty = IvQty.Round(order.GoodQty + goodForWo);
                order.ScrapQty = IvQty.Round(order.ScrapQty + scrapForWo);
                order.RejectQty = IvQty.Round(order.RejectQty + rejectForWo);
                order.HoldQty = IvQty.Round(order.HoldQty + holdForWo);
                order.RemainingQty = ProductionWorkOrderCalc.OpenProductionQty(
                    order.PlannedQty, order.GoodQty, order.ApprovedVarianceQty);
            }

            await db.SaveChangesAsync(cancellationToken);
            await StampOutputLedgerFactsAsync(
                ledgerContext, output.Uid, link.Uid, order.WorkOrderNo, cancellationToken);
            TestHookAfterOutputValuation?.Invoke();
            await ProductionPostingInvariant.AssertOutputVerifiedAsync(
                ledgerContext, output.Uid, link.Uid, cancellationToken);

            var fromStatus = order.Status;
            if (order.Status == ProductionWorkOrderStatuses.Released)
                order.Status = ProductionWorkOrderStatuses.InProgress;

            output.Status = ProductionOutputStatuses.Posted;
            output.PostingId = ledgerContext.Posting.Id;
            output.ReversalPostingId = null;
            output.ReversalReason = null;
            output.PostedDate = now;
            output.PostedBy = user;
            link.Status = ProductionPostingLinkStatuses.Succeeded;
            link.ResultCode = "OK";
            link.ResultMessage = $"Posted {output.DocumentNo}.";
            link.CompletedDate = now;

            db.ProductionAuditEvents.Add(new ProductionAuditEvent
            {
                WorkOrderId = order.Uid,
                EventType = ProductionAuditEventTypes.OutputPosted,
                FromStatus = fromStatus,
                ToStatus = order.Status,
                SnapshotRevision = order.SnapshotRevision,
                Reason = $"Daily Production {output.DocumentNo}",
                OccurredDate = now,
                ActorUserId = user,
            });

            await db.SaveChangesAsync(cancellationToken);
            await _stockCoordinator.CompleteInTransactionAsync(ledgerContext, cancellationToken);
            postingScope.MarkCompleted();
            ProductionPostingInvariant.AssertSealed(ledgerContext);
            await tx.CommitAsync(cancellationToken);
            return Ok(await MapDetailAsync(db, scope, output.Uid, cancellationToken));
        }
        catch (ProductionPostingInvariantException ex)
        {
            await tx.RollbackAsync(CancellationToken.None);
            return Fail(ex.Message, IvMasterErrorCode.Validation,
                ProductionOperatorErrorLog.Reconciliation(_logger, ex, ErpDocumentKind.DailyProduction,
                    documentNo, ErpErrorAction.Post, "Daily Production post"));
        }
        catch (StockLedgerException ex)
        {
            await tx.RollbackAsync(CancellationToken.None);
            return Fail(ex.Error.Message, IvMasterErrorCode.Validation,
                ProductionOperatorErrorLog.Ledger(_logger, ex, ex.Error, ErpDocumentKind.DailyProduction,
                    documentNo, ErpErrorAction.Post, "Daily Production post"));
        }
        catch (DbUpdateException ex)
        {
            await tx.RollbackAsync(CancellationToken.None);
            return Fail("Posting conflicted with another change; reload and retry.", IvMasterErrorCode.Concurrency,
                ProductionOperatorErrorLog.Unexpected(_logger, ex, ErpDocumentKind.DailyProduction,
                    documentNo, ErpErrorAction.Post, "Daily Production post"));
        }
        catch (ProductionWorkOrderExecutionLockException ex)
        {
            await tx.RollbackAsync(CancellationToken.None);
            return Fail(ex.Message, IvMasterErrorCode.Concurrency);
        }
    }

    internal static StockPostingCommand BuildOutputPostingCommand(
        ProductionOutput output,
        bool reversal,
        DateTime effectiveAt,
        string? postingRequestId,
        long? reversesPostingId,
        long? productionPostingLinkId = null,
        IReadOnlyCollection<ProductionOutputMaterial>? currentMaterials = null)
    {
        var requestId = Guid.ParseExact(postingRequestId!, "N");
        var evidence = StockPostingFingerprint.Create(
            new
            {
                output.Uid, output.DocumentNo, output.DocumentRevision, output.SnapshotRevision, output.SnapshotHash,
                output.GoodQty, output.ScrapQty, output.RejectQty, output.HoldQty,
                output.OutputItemCode, output.OutputUom, output.OutputLotNo,
                WipConsumptionPolicy = ProductionWipConsumptionPolicies.NormalizeOrStrict(output.WipConsumptionPolicy),
                Materials = (currentMaterials ?? []).OrderBy(x => x.IsHandoff).ThenBy(x => x.WorkOrderMaterialId)
                    .Select(x => new { x.IsHandoff, x.WorkOrderMaterialId, x.HandoffFromOperationId, x.ConsumeQty,
                        x.StandardQty, x.VarianceQty, x.VarianceReasonCode, x.VarianceReasonText, x.RequiredUom,
                        x.BaseUom, x.ConversionFactorToBase, x.WoBomRequiredQty }).ToArray(),
                effectiveAt, reversal, reversesPostingId
            },
            new { output.WorkOrderId, output.WorkOrderOperationId, output.RouteStepId });
        return new StockPostingCommand
        {
            RequestId = requestId,
            CommandType = reversal ? "PRODUCTION_OUTPUT_ROLLBACK" : "PRODUCTION_OUTPUT_POST",
            SourceModule = "PRODUCTION",
            SourceDocumentType = ProductionDocumentTypes.ProductionOutput,
            SourceDocumentId = output.Uid.ToString(System.Globalization.CultureInfo.InvariantCulture),
            SourceDocumentNo = output.DocumentNo,
            DocumentRevision = output.DocumentRevision,
            PostingRole = reversal ? "REVERSAL" : "PRIMARY",
            EffectiveAt = effectiveAt,
            Evidence = evidence,
            ReversesPostingId = reversesPostingId,
            ProductionPostingLinkId = productionPostingLinkId,
        };
    }

    private static async Task StampOutputLedgerFactsAsync(
        StockPostingContext context,
        long outputId,
        long postingLinkId,
        string workOrderNo,
        CancellationToken cancellationToken)
    {
        var movements = await context.Db.ProductionBalLotMovements
            .Where(x => x.ProductionOutputId == outputId && x.PostingLinkId == postingLinkId)
            .OrderBy(x => x.Uid).ToListAsync(cancellationToken);
        var lots = await context.Db.ProductionBalLots
            .Where(x => movements.Select(m => m.ProductionBalLotId).Contains(x.Uid))
            .ToDictionaryAsync(x => x.Uid, cancellationToken);
        var line = 0;
        foreach (var movement in movements)
        {
            var lot = lots[movement.ProductionBalLotId];
            movement.LedgerVersion = 2;
            movement.LedgerEpochId = context.Epoch.Id;
            movement.StockPostingId = context.Posting.Id;
            movement.PostingLineNo = ++line;
            movement.CompanyCode = context.CompanyCode;
            movement.BranchCode = context.BranchCode;
            movement.ItemCode = lot.ItemCode;
            movement.ItemDescription = lot.Description;
            movement.BalanceStage = lot.BalanceStage ?? "PROCESS_WIP";
            movement.ProductionLocationId = lot.ProductionLocationId;
            movement.StockStatusCode = lot.StockStatusCode ?? "AVAILABLE";
            movement.WorkOrderNo = workOrderNo;
            movement.LotIdentity = lot.PoolCode ?? lot.LotNo;
            movement.PhysicalLotNo = lot.PhysicalLotNo;
            movement.ConversionFactorToBase = lot.ConversionFactorToBase;
            movement.SourceLineId = movement.WorkOrderMaterialId?.ToString()
                ?? movement.WorkOrderOperationId?.ToString()
                ?? movement.Uid.ToString();
            movement.SplitOrdinal = movements.Count(x => x.SourceLineId == movement.SourceLineId && x.Uid < movement.Uid);
            movement.ValuationStatus = "UNVALUED";
            lot.LastStockEventEffectiveAt = context.Posting.EffectiveAt;
        }
        var material = await context.Db.ProductionMaterialMovements
            .Where(x => x.ProductionOutputId == outputId && x.PostingLinkId == postingLinkId)
            .ToListAsync(cancellationToken);
        foreach (var movement in material)
        {
            movement.StockPostingId = context.Posting.Id;
            movement.SourceLineId = movement.WorkOrderMaterialId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            movement.SplitOrdinal = material.Count(x => x.WorkOrderMaterialId == movement.WorkOrderMaterialId
                && x.MovementType == movement.MovementType && x.Uid < movement.Uid);
            movement.MovementDate = context.Posting.EffectiveAt;
        }
        await context.Db.SaveChangesAsync(cancellationToken);
        await ProductionPoolValuationService.RecordAsync(context, movements, cancellationToken);
    }

    private static async Task<long> ResolveProductionLocationAsync(AppDbContext db, InventoryTenantScope scope, string workCentre, CancellationToken ct)
    {
        var code = workCentre.Length > 20 ? workCentre[..20] : workCentre;
        var location = await db.ProductionLocations.SingleOrDefaultAsync(x => x.CompanyCode == scope.CompanyCode && x.BranchCode == scope.BranchCode && x.Code == code, ct);
        if (location is null)
        {
            location = new ProductionLocation { CompanyCode = scope.CompanyCode, BranchCode = scope.BranchCode!, Code = code, Description = workCentre, WorkCentreCode = workCentre };
            db.ProductionLocations.Add(location); await db.SaveChangesAsync(ct);
        }
        if (!location.IsActive) throw new InvalidOperationException("Production location is inactive.");
        return location.Id;
    }

    private static async Task<(ProductionBalLot? Lot, string? Error)> LockOrCreateHandoffLotAsync(
        AppDbContext db,
        InventoryTenantScope scope,
        ProductionWorkOrder order,
        ProductionWorkOrderRouteStep routeStep,
        ProductionWorkOrderOperation operation,
        ProductionOutput output,
        ProductionProcessHandoff.QtyContract contract,
        decimal produceBase,
        decimal producedCost,
        CancellationToken ct)
    {
        var lotNo = ProductionProcessHandoff.HandoffLotNo(operation.Uid);
        var existing = await db.ProductionBalLots
            .Where(x => x.CompanyCode == scope.CompanyCode
                && x.BranchCode == scope.BranchCode
                && x.Kind == ProductionBalLotKinds.Wip
                && x.WorkOrderId == order.Uid
                && x.ProducingRouteStepId == null
                && x.WorkOrderOperationId == operation.Uid
                && x.ItemCode == routeStep.OutputItemCode
                && x.LotNo == lotNo)
            .OrderBy(x => x.Uid)
            .FirstOrDefaultAsync(ct);

        if (existing is not null)
        {
            if (db.Database.IsSqlServer())
            {
                existing = await db.ProductionBalLots
                    .FromSqlInterpolated($@"SELECT * FROM dbo.PrProductionBalLot WITH (UPDLOCK, HOLDLOCK) WHERE UID={existing.Uid}")
                    .SingleAsync(ct);
            }

            if (existing.LastMovementDate.HasValue
                && output.ProductionDate < existing.LastMovementDate.Value)
            {
                return (null, $"Lot {existing.LotNo} has a future LastMovementDate.");
            }

            existing.Qty = IvQty.Round(existing.Qty + output.GoodQty);
            existing.BaseQty = IvQty.Round(existing.BaseQty + produceBase);
            existing.TotalCost = StockLedgerPrecision.Money(existing.TotalCost + producedCost);
            existing.AverageUnitCost = existing.BaseQty > 0m ? StockLedgerPrecision.Money(existing.TotalCost / existing.BaseQty) : 0m;
            existing.LastMovementDate = output.ProductionDate;
            return (existing, null);
        }

        var lot = new ProductionBalLot
        {
            CompanyCode = scope.CompanyCode,
            BranchCode = scope.BranchCode!,
            Kind = ProductionBalLotKinds.Wip,
            ItemCode = routeStep.OutputItemCode,
            Qty = output.GoodQty,
            Uom = contract.Uom,
            BaseQty = produceBase,
            BaseUom = contract.BaseUom,
            ConversionFactorToBase = contract.ConversionFactorToBase,
            TotalCost = producedCost,
            AverageUnitCost = produceBase > 0m ? StockLedgerPrecision.Money(producedCost / produceBase) : 0m,
            WorkOrderId = order.Uid,
            WorkOrderNo = order.WorkOrderNo,
            ProducingRouteStepId = null,
            WorkOrderOperationId = operation.Uid,
            OutputType = routeStep.OutputType,
            WorkCentreCode = routeStep.WorkCentreCode,
            ProcessCode = operation.OperationCode,
            LotNo = lotNo,
            LastMovementDate = output.ProductionDate,
        };
        db.ProductionBalLots.Add(lot);
        await db.SaveChangesAsync(ct);
        return (lot, null);
    }

    private static async Task<ProductionBalLot?> LockHandoffLotAsync(
        AppDbContext db,
        string company,
        string branch,
        long workOrderId,
        long producingOperationId,
        string itemCode,
        CancellationToken ct)
    {
        var lotNo = ProductionProcessHandoff.HandoffLotNo(producingOperationId);
        var existing = await db.ProductionBalLots.AsNoTracking()
            .Where(x => x.CompanyCode == company
                && x.BranchCode == branch
                && x.Kind == ProductionBalLotKinds.Wip
                && x.WorkOrderId == workOrderId
                && x.ProducingRouteStepId == null
                && x.WorkOrderOperationId == producingOperationId
                && x.ItemCode == itemCode
                && x.LotNo == lotNo)
            .OrderBy(x => x.Uid)
            .Select(x => x.Uid)
            .FirstOrDefaultAsync(ct);
        if (existing <= 0) return null;

        var lots = await LockBalLotsByIdsAsync(db, [existing], ct);
        return lots.FirstOrDefault();
    }

    private static async Task<ProductionBalLot> LockOrCreateWipLotAsync(
        AppDbContext db,
        InventoryTenantScope scope,
        ProductionWorkOrder order,
        ProductionWorkOrderRouteStep routeStep,
        ProductionWorkOrderOperation operation,
        ProductionOutput output,
        decimal produceBase,
        decimal producedCost,
        DateTime now,
        string user,
        CancellationToken ct)
    {
        var existing = await db.ProductionBalLots
            .Where(x => x.CompanyCode == scope.CompanyCode
                && x.BranchCode == scope.BranchCode
                && x.Kind == ProductionBalLotKinds.Wip
                && x.WorkOrderId == order.Uid
                && x.ProducingRouteStepId == routeStep.Uid
                && x.ItemCode == output.OutputItemCode
                && x.LotNo == output.OutputLotNo)
            .OrderBy(x => x.Uid)
            .FirstOrDefaultAsync(ct);

        if (existing is not null)
        {
            if (db.Database.IsSqlServer())
            {
                existing = await db.ProductionBalLots
                    .FromSqlInterpolated($@"SELECT * FROM dbo.PrProductionBalLot WITH (UPDLOCK, HOLDLOCK) WHERE UID={existing.Uid}")
                    .SingleAsync(ct);
            }
            existing.Qty = IvQty.Round(existing.Qty + output.GoodQty);
            existing.BaseQty = IvQty.Round(existing.BaseQty + produceBase);
            existing.TotalCost = StockLedgerPrecision.Money(existing.TotalCost + producedCost);
            existing.AverageUnitCost = existing.BaseQty > 0m ? StockLedgerPrecision.Money(existing.TotalCost / existing.BaseQty) : 0m;
            existing.LastMovementDate = output.ProductionDate;
            return existing;
        }

        var lot = new ProductionBalLot
        {
            CompanyCode = scope.CompanyCode,
            BranchCode = scope.BranchCode!,
            Kind = ProductionBalLotKinds.Wip,
            ItemCode = output.OutputItemCode,
            Qty = output.GoodQty,
            Uom = output.OutputUom,
            BaseQty = produceBase,
            BaseUom = routeStep.OutputBaseUom ?? output.OutputUom,
            ConversionFactorToBase = routeStep.OutputConversionFactorToBase ?? 1m,
            TotalCost = producedCost,
            AverageUnitCost = produceBase > 0m ? StockLedgerPrecision.Money(producedCost / produceBase) : 0m,
            WorkOrderId = order.Uid,
            WorkOrderNo = order.WorkOrderNo,
            BalanceStage = routeStep.OutputType == PrRouteOutputTypes.FinishedGoods ? "FG_STAGING" : "PROCESS_WIP",
            StockStatusCode = "AVAILABLE",
            OriginType = "PRODUCED",
            PhysicalLotNo = output.OutputLotNo,
            ProductionLocationId = await ResolveProductionLocationAsync(db, scope, routeStep.WorkCentreCode, ct),
            ProducingRouteStepId = routeStep.Uid,
            WorkOrderOperationId = operation.Uid,
            OutputType = routeStep.OutputType,
            WorkCentreCode = routeStep.WorkCentreCode,
            ProcessCode = operation.OperationCode,
            LotNo = output.OutputLotNo,
            LastMovementDate = output.ProductionDate,
        };
        db.ProductionBalLots.Add(lot);
        await db.SaveChangesAsync(ct);
        return lot;
    }

    private static async Task<List<ProductionBalLot>> LockBalLotsForMaterialAsync(
        AppDbContext db, long materialId, CancellationToken ct)
    {
        var ids = await db.ProductionBalLots.AsNoTracking()
            .Where(x => x.Kind == ProductionBalLotKinds.MaterialIn && x.WorkOrderMaterialId == materialId && x.BaseQty > 0m)
            .OrderBy(x => x.Uid).Select(x => x.Uid).ToListAsync(ct);
        return await LockBalLotsByIdsAsync(db, ids, ct);
    }

    private static async Task<List<ProductionBalLot>> LockBalLotsAsync(
        AppDbContext db, string company, string branch, string kind, long workOrderId,
        long? producingRouteStepId, string itemCode, CancellationToken ct)
    {
        var q = db.ProductionBalLots.AsNoTracking()
            .Where(x => x.CompanyCode == company && x.BranchCode == branch && x.Kind == kind
                && x.WorkOrderId == workOrderId && x.ItemCode == itemCode && x.BaseQty > 0m);
        if (producingRouteStepId.HasValue)
            q = q.Where(x => x.ProducingRouteStepId == producingRouteStepId);
        var ids = await q.OrderBy(x => x.Uid).Select(x => x.Uid).ToListAsync(ct);
        return await LockBalLotsByIdsAsync(db, ids, ct);
    }

    private static async Task<List<ProductionBalLot>> LockBalLotsByIdsAsync(
        AppDbContext db, IReadOnlyList<long> ids, CancellationToken ct)
    {
        var result = new List<ProductionBalLot>();
        foreach (var id in ids.OrderBy(x => x))
        {
            ProductionBalLot? lot;
            if (db.Database.IsSqlServer())
            {
                lot = await db.ProductionBalLots
                    .FromSqlInterpolated($@"SELECT * FROM dbo.PrProductionBalLot WITH (UPDLOCK, HOLDLOCK) WHERE UID={id}")
                    .SingleOrDefaultAsync(ct);
            }
            else
            {
                lot = await db.ProductionBalLots.SingleOrDefaultAsync(x => x.Uid == id, ct);
            }
            if (lot is not null) result.Add(lot);
        }
        return result;
    }

    private static async Task<ProductionOutput?> LockOutputAsync(
        AppDbContext db, string company, string branch, long id, CancellationToken ct) =>
        db.Database.IsSqlServer()
            ? await db.ProductionOutputs.FromSqlInterpolated(
                $@"SELECT * FROM dbo.PrProductionOutput WITH (UPDLOCK, HOLDLOCK) WHERE UID={id} AND CompanyCode={company} AND BranchCode={branch}")
                .SingleOrDefaultAsync(ct)
            : await db.ProductionOutputs.SingleOrDefaultAsync(x =>
                x.Uid == id && x.CompanyCode == company && x.BranchCode == branch, ct);

    private static async Task<ProductionPostingLink?> LockOutputPostLinkAsync(
        AppDbContext db, string company, string branch, long outputId, int documentRevision, CancellationToken ct) =>
        db.Database.IsSqlServer()
            ? await db.ProductionPostingLinks.FromSqlInterpolated(
                $@"SELECT * FROM dbo.PrProductionPostingLink WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode={company} AND BranchCode={branch} AND CommandType={ProductionPostingCommandTypes.OutputPost} AND ProductionDocumentLineID={outputId} AND DocumentRevision={documentRevision}")
                .FirstOrDefaultAsync(ct)
            : await db.ProductionPostingLinks.FirstOrDefaultAsync(x =>
                x.CompanyCode == company && x.BranchCode == branch
                && x.CommandType == ProductionPostingCommandTypes.OutputPost
                && x.ProductionDocumentLineId == outputId && x.DocumentRevision == documentRevision, ct);

    private static async Task<ProductionWorkOrder?> LockWorkOrderAsync(AppDbContext db, long id, CancellationToken ct) =>
        db.Database.IsSqlServer()
            ? await db.ProductionWorkOrders.FromSqlInterpolated(
                $@"SELECT * FROM dbo.PrWorkOrder WITH (UPDLOCK, HOLDLOCK) WHERE UID={id}").SingleOrDefaultAsync(ct)
            : await db.ProductionWorkOrders.SingleOrDefaultAsync(x => x.Uid == id, ct);

    private static async Task<ProductionWorkOrderRouteStep?> LockRouteStepAsync(AppDbContext db, long id, CancellationToken ct) =>
        db.Database.IsSqlServer()
            ? await db.ProductionWorkOrderRouteSteps.FromSqlInterpolated(
                $@"SELECT * FROM dbo.PrWorkOrderRouteStep WITH (UPDLOCK, HOLDLOCK) WHERE UID={id}").SingleOrDefaultAsync(ct)
            : await db.ProductionWorkOrderRouteSteps.SingleOrDefaultAsync(x => x.Uid == id, ct);

    private static async Task<ProductionWorkOrderOperation?> LockOperationAsync(AppDbContext db, long id, CancellationToken ct) =>
        db.Database.IsSqlServer()
            ? await db.ProductionWorkOrderOperations.FromSqlInterpolated(
                $@"SELECT * FROM dbo.PrWorkOrderOperation WITH (UPDLOCK, HOLDLOCK) WHERE UID={id}").SingleOrDefaultAsync(ct)
            : await db.ProductionWorkOrderOperations.SingleOrDefaultAsync(x => x.Uid == id, ct);

    private static async Task<List<ProductionWorkOrderRouteStep>> LockRouteStepsForWorkOrderAsync(
        AppDbContext db, long workOrderId, CancellationToken ct) =>
        db.Database.IsSqlServer()
            ? await db.ProductionWorkOrderRouteSteps.FromSqlInterpolated(
                    $@"SELECT * FROM dbo.PrWorkOrderRouteStep WITH (UPDLOCK, HOLDLOCK) WHERE WorkOrderID={workOrderId} ORDER BY StageSequence, UID")
                .ToListAsync(ct)
            : await db.ProductionWorkOrderRouteSteps
                .Where(x => x.WorkOrderId == workOrderId)
                .OrderBy(x => x.StageSequence)
                .ThenBy(x => x.Uid)
                .ToListAsync(ct);

    private static async Task<List<ProductionWorkOrderOperation>> LockOperationsForWorkOrderAsync(
        AppDbContext db, long workOrderId, CancellationToken ct) =>
        db.Database.IsSqlServer()
            ? await db.ProductionWorkOrderOperations.FromSqlInterpolated(
                    $@"SELECT * FROM dbo.PrWorkOrderOperation WITH (UPDLOCK, HOLDLOCK) WHERE WorkOrderID={workOrderId} ORDER BY RouteStepID, ProcessSequence, UID")
                .ToListAsync(ct)
            : await db.ProductionWorkOrderOperations
                .Where(x => x.WorkOrderId == workOrderId)
                .OrderBy(x => x.RouteStepId)
                .ThenBy(x => x.ProcessSequence)
                .ThenBy(x => x.Uid)
                .ToListAsync(ct);

    private static async Task<ProductionWorkOrderMaterial?> LockMaterialAsync(AppDbContext db, long id, CancellationToken ct) =>
        db.Database.IsSqlServer()
            ? await db.ProductionWorkOrderMaterials.FromSqlInterpolated(
                $@"SELECT * FROM dbo.PrWorkOrderMaterial WITH (UPDLOCK, HOLDLOCK) WHERE UID={id}").SingleOrDefaultAsync(ct)
            : await db.ProductionWorkOrderMaterials.SingleOrDefaultAsync(x => x.Uid == id, ct);
}
