using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Quality;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Planning;
using ErpWeb.Model.Entities.Production;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Production;

public sealed partial class ProductionWorkOrderService
{
    public async Task<IvMasterOperationResult<ProductionWorkOrderRemainingMaterialPreview>> PreviewRemainingMaterialAsync(
        ProductionWorkOrderRemainingMaterialPreviewRequest request, CancellationToken cancellationToken = default)
    {
        var auth = await AuthorizeAsync(PermissionCodes.Edit, requireWriteScope: true, cancellationToken);
        if (auth.Error is { } error)
            return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialPreview>.Fail(error.Code, error.Message);
        if (!await _accessRights.CanAsync(MenuCodes.PlanningWorkOrder, PermissionCodes.Access, cancellationToken))
            return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialPreview>.Fail(IvMasterErrorCode.AccessDenied, "Not authorized.");

        var scope = auth.Scope!;
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var order = await LoadAggregateAsync(db, scope, Normalize(request.WorkOrderNo), tracking: false, cancellationToken);
        return await ReadRemainingMaterialPreviewAsync(db, scope, order, request, ignoredChangeOrderId: null, cancellationToken);
    }

    private async Task<IvMasterOperationResult<ProductionWorkOrderRemainingMaterialPreview>> ReadRemainingMaterialPreviewAsync(
        AppDbContext db, InventoryTenantScope scope, ProductionWorkOrder? order,
        ProductionWorkOrderRemainingMaterialPreviewRequest request, long? ignoredChangeOrderId, CancellationToken cancellationToken)
    {
        var material = order?.Materials.SingleOrDefault(line => line.Uid == request.WorkOrderMaterialId);
        var operation = material?.WorkOrderOperation;
        if (order is null || material is null || operation is null)
            return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialPreview>.Fail(IvMasterErrorCode.NotFound,
                "The material and operation were not found on this Work Order.");
        if (!CodesMatch(order.LocationCode, scope.LocationCode))
            return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialPreview>.Fail(IvMasterErrorCode.InvalidScope,
                "Select the Work Order's location before reviewing its material change.");

        if (order.Status != ProductionWorkOrderStatuses.InProgress || order.IsLegacySnapshot
            || order.SnapshotFormatVersion != ProductionSnapshotFormatVersions.Current
            || !WorkOrderSnapshotHasher.MatchesStoredSnapshotHash(order))
            return RemainingMaterialFailure("This action requires an In Progress Work Order with a verified current snapshot.");
        if (order.SourceProductDefinitionRevisionId is not long revisionId || material.SourceBomHdrId != revisionId
            || order.DefinitionSourceHashVersion is not (ProductionDefinitionSourceHashVersions.V1
                or ProductionDefinitionSourceHashVersions.DefinitionIdentityV2 or ProductionDefinitionSourceHashVersions.AbsorbedConversionCostV3)
            || string.IsNullOrWhiteSpace(order.DefinitionSourceHash))
            return RemainingMaterialFailure("This material's original production setup cannot be verified. Review its source before choosing a replacement.");
        if (db.Database.IsSqlServer() && db.Database.CurrentTransaction is not null)
        {
            await db.PrBomHdrs.FromSqlInterpolated($"SELECT * FROM dbo.PrBomHdr WITH (HOLDLOCK) WHERE UID = {revisionId}")
                .AsNoTracking().Select(revision => revision.Uid).ToListAsync(cancellationToken);
        }
        var sourceRevision = await ProductDefinitionSnapshotLoader.Graph(db.PrBomHdrs.AsNoTracking())
            .SingleOrDefaultAsync(revision => revision.Uid == revisionId && revision.CompanyCode == order.CompanyCode, cancellationToken);
        if (sourceRevision is null || !string.Equals(WorkOrderSnapshotHasher.ComputeDefinitionSourceHash(sourceRevision,
                order.DefinitionSourceHashVersion.Value), order.DefinitionSourceHash, StringComparison.Ordinal))
            return RemainingMaterialFailure("The original production setup has changed since this Work Order was created. Review it before choosing a replacement.");
        if (!IsManualWarehouseMaterial(material) || order.Materials.Any(line => line.ProducingRouteStepId != null)
            || operation.ScrapQty != 0m || operation.RejectQty != 0m || operation.HoldQty != 0m || operation.ReworkQty != 0m)
            return RemainingMaterialFailure("The material uses an unsupported supply, WIP or consumption basis.");
        if (await FindRemainingMaterialBlockerAsync(db, order, material, ignoredChangeOrderId, cancellationToken) is { } blocker)
            return RemainingMaterialFailure(blocker);

        var operationMaterials = order.Materials.Where(line => line.WorkOrderOperationId == operation.Uid).ToArray();
        var warehouseMaterials = operationMaterials.Where(IsManualWarehouseMaterial).ToArray();
        var execution = await ProductionMaterialExecutionFacts.ReadAsync(db, scope.CompanyCode, scope.BranchCode!,
            warehouseMaterials.Select(line => line.Uid).ToArray(), cancellationToken);
        var facts = execution.GetValueOrDefault(material.Uid, ProductionMaterialExecutionTotals.Empty);
        var issueBasis = await ProductionMaterialIssueService.LoadActiveBasisByOperationAsync(db, scope.CompanyCode,
            scope.BranchCode!, order.Uid, excludeBatchNo: null, cancellationToken);
        var postedBasis = issueBasis.GetValueOrDefault(operation.Uid)?.SupplyAdjustedPosted ?? 0m;
        if (WorkOrderMaterialRequirementResolver.ValidateCutover(operation.PlannedOutputQty, operation.ProcessedQty, postedBasis,
                material.RequiredQty, material.RequiredBaseQty, material.ConversionFactorToBase, facts, out var cutover) is { } cutoverError)
            return RemainingMaterialFailure(cutoverError);

        var requirements = await WorkOrderMaterialRequirementResolver.LoadAsync(db, operation, operationMaterials, cancellationToken);
        foreach (var other in warehouseMaterials.Where(line => line.Uid != material.Uid))
        {
            var otherFacts = execution.GetValueOrDefault(other.Uid, ProductionMaterialExecutionTotals.Empty);
            var expectedSupply = requirements.IssueStandardQty(other, operation, 0m, postedBasis);
            var expectedConsumption = requirements.StandardQty(other, operation, 0m, operation.ProcessedQty);
            if (other.ConversionFactorToBase <= 0m || otherFacts.EffectiveSupplyQty != expectedSupply
                || otherFacts.EffectiveSupplyBaseQty != IvQty.Round(expectedSupply * other.ConversionFactorToBase)
                || otherFacts.EffectiveConsumedQty != expectedConsumption
                || otherFacts.EffectiveConsumedBaseQty != IvQty.Round(expectedConsumption * other.ConversionFactorToBase)
                || otherFacts.NetActiveAdjustmentQty != 0m || otherFacts.NetActiveAdjustmentBaseQty != 0m)
                return RemainingMaterialFailure($"Material {other.ComponentCode} does not reconcile to the same issued and processed output basis.");
        }

        if (!await HasReconciledRemainingMaterialLotsAsync(db, order, material, facts, cancellationToken))
            return RemainingMaterialFailure("The original issued balance does not reconcile to eligible production lots in both units.");

        var replacement = new ProductionWorkOrderMaterial
        {
            WorkOrderId = order.Uid, WorkOrderOperationId = operation.Uid, WorkOrderOperation = operation,
            SourceBomHdrId = material.SourceBomHdrId, SourceBomLineId = material.SourceBomLineId,
            SourceOperationId = material.SourceOperationId, AlternateGroupCode = material.AlternateGroupCode
        };
        try
        {
            if (!await ApplyBomAlternateReplacementAsync(db, order, replacement, request.ReplacementSourceBomLineId, cancellationToken))
                return RemainingMaterialFailure("Choose another component from the frozen alternate group.");
        }
        catch (WorkOrderCommandException ex)
        {
            return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialPreview>.Fail(ex.Code, ex.Message);
        }
        if (!IsManualWarehouseMaterial(replacement))
            return RemainingMaterialFailure("The replacement must be an eligible manual warehouse material.");
        if (!await db.IvStockMasters.AnyAsync(stock => stock.CompanyCode == order.CompanyCode
                && stock.ICode == replacement.ComponentCode && stock.IsActive && stock.StockControl, cancellationToken))
            return RemainingMaterialFailure("The replacement must be an active stock-controlled item.");
        var warehouseCodes = new[] { material.WarehouseCode, replacement.WarehouseCode }.Distinct().ToArray();
        var warehouseCount = await db.IvWarehouses.CountAsync(warehouse => warehouse.CompanyCode == order.CompanyCode
            && warehouse.BranchCode == order.BranchCode && warehouseCodes.Contains(warehouse.WarehouseCode)
            && warehouse.IsActive && (warehouse.WarehouseType == null || warehouse.WarehouseType != "SUBCON"), cancellationToken);
        if (warehouseCount != warehouseCodes.Length)
            return RemainingMaterialFailure("Both materials need active inventory warehouses in the Work Order branch.");

        var quantity = await _quantities.CalculateMaterialRequirementAsync(order.CompanyCode,
            operation.PlannedOutputQty - cutover, operation.PlannedOutputUom ?? string.Empty, replacement, cancellationToken);
        if (!quantity.Succeeded)
            return RemainingMaterialFailure(quantity.Summary);
        if (replacement.RequiredQty <= 0m || replacement.RequiredBaseQty <= 0m || replacement.RequiredQty > MaxStoredQuantity
            || replacement.RequiredBaseQty > MaxStoredQuantity)
            return RemainingMaterialFailure("The replacement quantity is outside the supported precision or range.");

        var token = new CanonicalHashWriter();
        token.Add(order.Uid);
        token.Add(order.SnapshotRevision);
        token.Add(order.SnapshotHash);
        token.Add(Convert.ToBase64String(order.RowVersion));
        token.Add(Convert.ToBase64String(material.RowVersion));
        token.Add(Convert.ToBase64String(operation.RowVersion));
        token.Add(material.Uid);
        token.Add(request.ReplacementSourceBomLineId);
        token.Add(postedBasis);
        token.Add(operation.ProcessedQty);
        token.Add(facts.EffectiveSupplyQty);
        token.Add(facts.EffectiveSupplyBaseQty);
        token.Add(facts.EffectiveConsumedQty);
        token.Add(facts.EffectiveConsumedBaseQty);
        token.Add(replacement.ComponentQtyPerParent);
        token.Add(replacement.BomOutputQty);
        token.Add(replacement.BomOutputUom);
        token.Add(replacement.StandardUom);
        token.Add(replacement.ScrapPercent);
        token.Add(replacement.ConversionFactorToBase);
        token.Add(replacement.RequiredQty);
        token.Add(replacement.RequiredBaseQty);
        token.Add(replacement.RequiredUom);
        token.Add(replacement.BaseUom);
        token.Add(replacement.WarehouseCode);
        return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialPreview>.Ok(new(
            order.Uid, operation.Uid, material.Uid, request.ReplacementSourceBomLineId,
            material.ComponentCode, material.RequiredUom!, replacement.ComponentCode, replacement.RequiredUom!,
            operation.PlannedOutputUom, operation.PlannedOutputQty, operation.ProcessedQty, cutover,
            material.RequiredQty, facts.EffectiveSupplyQty, facts.EffectiveSupplyBaseQty,
            facts.RemainingProductionMaterialQty, facts.OutstandingQty(material.RequiredQty), replacement.RequiredQty,
            replacement.RequiredBaseQty, order.RowVersion, order.SnapshotRevision, order.SnapshotHash, token.ComputeHash(),
            _options.RemainingMaterialChangesEnabled));
    }

    private static IvMasterOperationResult<ProductionWorkOrderRemainingMaterialPreview> RemainingMaterialFailure(string message) =>
        IvMasterOperationResult<ProductionWorkOrderRemainingMaterialPreview>.Fail(IvMasterErrorCode.Validation, message);

    private static bool IsManualWarehouseMaterial(ProductionWorkOrderMaterial material) =>
        material.IssueMethod == PrMaterialIssueMethods.Manual && UsesWarehouseStock(material.SupplySource)
        && !string.IsNullOrWhiteSpace(material.RequiredUom) && !string.IsNullOrWhiteSpace(material.BaseUom)
        && !string.IsNullOrWhiteSpace(material.WarehouseCode) && material.ProducingRouteStepId is null;

    private static async Task<string?> FindRemainingMaterialBlockerAsync(AppDbContext db, ProductionWorkOrder order,
        ProductionWorkOrderMaterial material, long? ignoredChangeOrderId, CancellationToken cancellationToken)
    {
        if (await db.PoPrDetails.AnyAsync(line => line.CompanyCode == order.CompanyCode && line.BranchCode == order.BranchCode
                && line.WorkOrderMaterialId == material.Uid, cancellationToken))
            return "The original material is linked to a Purchase Requisition. Resolve it before planning a replacement.";
        var blockingLink = await db.ProductionPostingLinks.AsNoTracking().Where(link => link.CompanyCode == order.CompanyCode
                && link.BranchCode == order.BranchCode && link.WorkOrderId == order.Uid
                && (link.Status == ProductionPostingLinkStatuses.Pending || link.ProductionDocumentType == ProductionDocumentTypes.WorkOrderTransfer
                    || link.Status == ProductionPostingLinkStatuses.Draft
                        && !(link.ProductionDocumentType == ProductionDocumentTypes.ProductionOutput
                            && db.ProductionOutputs.Any(output => output.Uid == link.ProductionDocumentLineId
                                && output.WorkOrderId == order.Uid && output.DeletedAtUtc != null))
                        && !(link.InventoryBatchNo.HasValue && db.IvTrxBatches.Any(batch =>
                            batch.CompanyCode == order.CompanyCode && batch.BranchCode == order.BranchCode
                            && batch.BatchNo == link.InventoryBatchNo && batch.DeletedAtUtc != null))))
            .OrderBy(link => link.Uid).Select(link => new { link.ProductionDocumentType, link.ProductionDocumentNo })
            .FirstOrDefaultAsync(cancellationToken);
        if (blockingLink is not null)
            return $"Resolve {blockingLink.ProductionDocumentType} {blockingLink.ProductionDocumentNo} before changing the material plan.";
        if (await db.ProductionOutputs.AnyAsync(output => output.WorkOrderId == order.Uid
                && output.DeletedAtUtc == null && output.Status == ProductionOutputStatuses.New, cancellationToken))
            return "Resolve the Work Order's open Daily Production draft before changing the material plan.";
        if (await db.ProductionChangeOrders.AnyAsync(change => change.WorkOrderId == order.Uid
                && (!ignoredChangeOrderId.HasValue || change.Uid != ignoredChangeOrderId.Value)
                && change.Status != ProductionChangeOrderStatuses.Cancelled && change.Status != ProductionChangeOrderStatuses.Rejected
                && change.Lines.Any(line => line.TargetUid == material.Uid || line.ReplacementMaterialId == material.Uid), cancellationToken))
            return "An existing Change Order already covers this material. Chained replacements are unavailable.";
        if (await db.QaCases.AnyAsync(qa => qa.CompanyCode == order.CompanyCode && qa.BranchCode == order.BranchCode
                && qa.WorkOrderNo == order.WorkOrderNo && qa.Status != QaCaseStatuses.Closed
                && qa.Status != QaCaseStatuses.Cancelled, cancellationToken)
            || await db.SubconDispatchLines.AnyAsync(line => line.WorkOrderNo == order.WorkOrderNo
                && line.Dispatch.CompanyCode == order.CompanyCode && line.Dispatch.BranchCode == order.BranchCode, cancellationToken))
            return "The Work Order has a quality or subcontract restriction that must be resolved before replacement.";
        return null;
    }

    private static async Task<bool> HasReconciledRemainingMaterialLotsAsync(AppDbContext db, ProductionWorkOrder order,
        ProductionWorkOrderMaterial material, ProductionMaterialExecutionTotals facts, CancellationToken cancellationToken)
    {
        var lots = await (from lot in db.ProductionBalLots.AsNoTracking()
            join valuation in db.ProductionPoolValuationRows.AsNoTracking() on lot.Uid equals valuation.ProductionBalLotId into valuations
            from valuation in valuations.DefaultIfEmpty()
            where lot.CompanyCode == order.CompanyCode && lot.BranchCode == order.BranchCode && lot.WorkOrderId == order.Uid
                && lot.WorkOrderMaterialId == material.Uid && lot.Kind == ProductionBalLotKinds.MaterialIn
                && (lot.Qty != 0m || lot.BaseQty != 0m || lot.TotalCost != 0m)
            select new { Lot = lot, Origin = lot.OriginalIssueMovement, Valuation = valuation }).ToListAsync(cancellationToken);
        return lots.All(row => row.Lot.Qty > 0m && row.Lot.BaseQty > 0m
                && row.Origin is { MovementType: ProductionMaterialMovementTypes.Issue } origin
                && origin.WorkOrderId == order.Uid && origin.WorkOrderMaterialId == material.Uid
                && origin.WorkOrderOperationId == material.WorkOrderOperationId
                && CodesMatch(row.Lot.ItemCode, material.ComponentCode) && CodesMatch(row.Lot.Uom, material.RequiredUom)
                && CodesMatch(row.Lot.BaseUom, material.BaseUom) && row.Lot.ConversionFactorToBase == material.ConversionFactorToBase
                && ProductionCostReadiness.PoolValuationError(row.Lot, row.Valuation) is null)
            && lots.Sum(row => row.Lot.Qty) == facts.RemainingProductionMaterialQty
            && lots.Sum(row => row.Lot.BaseQty) == facts.RemainingProductionMaterialBaseQty;
    }
}
