using ErpWeb.Core.Inventory;
using ErpWeb.Core.Services;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Planning;
using ErpWeb.Model.Entities.Production;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Production;

public sealed class ProductionMaterialStockAvailabilityReader : IProductionMaterialStockAvailabilityReader
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IInventoryTenantContext _tenant;
    private readonly ICurrentDateService _clock;
    private readonly ProductionMaterialStockCandidateReader _candidates;

    public ProductionMaterialStockAvailabilityReader(
        IDbContextFactory<AppDbContext> dbFactory,
        IInventoryTenantContext tenant,
        ICurrentDateService clock,
        IInventoryAsOfStockService asOfStock,
        IProductionMaterialIssueDraftReservationReader draftReservations)
    {
        _dbFactory = dbFactory;
        _tenant = tenant;
        _clock = clock;
        _candidates = new ProductionMaterialStockCandidateReader(asOfStock, draftReservations);
    }

    public async Task<IvMasterOperationResult<ProductionMaterialStockAvailability>> GetAsync(
        long workOrderMaterialId,
        DateTime issueDate,
        CancellationToken cancellationToken = default,
        IReadOnlyDictionary<int, decimal>? reservedBaseQtyByBalance = null,
        int? excludeInventoryBatchNo = null)
    {
        var scope = _tenant.TryBranchScope();
        if (scope is null || string.IsNullOrWhiteSpace(scope.BranchCode))
        {
            return Fail(IvMasterErrorCode.InvalidScope, "A company and branch scope is required.");
        }

        if (issueDate.Date > _clock.Today)
        {
            return Fail(IvMasterErrorCode.Validation, "Future issue dates are not allowed.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var material = await db.ProductionWorkOrderMaterials
            .AsNoTracking()
            .Where(x => x.Uid == workOrderMaterialId
                && x.WorkOrder!.CompanyCode == scope.CompanyCode
                && x.WorkOrder.BranchCode == scope.BranchCode)
            .Select(x => new MaterialRow
            {
                WorkOrderId = x.WorkOrderId,
                OperationId = x.WorkOrderOperationId,
                ComponentCode = x.ComponentCode,
                ComponentDescription = x.ComponentDescription,
                RequiredBaseQty = x.RequiredBaseQty,
                IssueMethod = x.IssueMethod,
                SupplySource = x.SupplySource,
                WarehouseCode = x.WarehouseCode,
                BaseUom = x.BaseUom,
                ConversionFactorToBase = x.ConversionFactorToBase,
                WorkOrderStatus = x.WorkOrder!.Status
            })
            .SingleOrDefaultAsync(cancellationToken);

        if (material is null)
        {
            return Fail(IvMasterErrorCode.NotFound, "Work Order material was not found.");
        }

        if (material.WorkOrderStatus is not (ProductionWorkOrderStatuses.Released or ProductionWorkOrderStatuses.InProgress))
        {
            return Fail(IvMasterErrorCode.Validation, "Materials can be issued only for released or in-progress Work Orders.");
        }

        if (material.SupplySource is not (PrMaterialSupplySources.Purchased or PrMaterialSupplySources.ExternalSupply))
        {
            return Fail(IvMasterErrorCode.Validation, "This material is not supplied from warehouse stock.");
        }

        if (string.IsNullOrWhiteSpace(material.WarehouseCode))
        {
            return Fail(IvMasterErrorCode.Validation, "The Work Order material has no source warehouse.");
        }

        if (string.IsNullOrWhiteSpace(material.BaseUom) || material.ConversionFactorToBase <= 0m)
        {
            return Fail(IvMasterErrorCode.Validation, "The Work Order material has an invalid base-UOM conversion.");
        }

        var key = ProductionMaterialStockKey.Create(material.ComponentCode, material.WarehouseCode, material.BaseUom);
        var requiredBase = material.RequiredBaseQty;
        var hasCutover = false;
        if (material.OperationId is long operationId)
        {
            var operation = await db.ProductionWorkOrderOperations.AsNoTracking()
                .SingleAsync(row => row.Uid == operationId && row.WorkOrderId == material.WorkOrderId, cancellationToken);
            var requirements = await WorkOrderMaterialRequirementResolver.LoadAsync(db, operation, cancellationToken);
            if (requirements.TryGetPortionQty(workOrderMaterialId, out var required))
            {
                requiredBase = IvQty.Round(required * material.ConversionFactorToBase);
                hasCutover = true;
            }
        }
        var candidates = await _candidates.ReadAsync(db, scope, [key], issueDate, cancellationToken,
            reservedBaseQtyByBalance, excludeInventoryBatchNo);

        return IvMasterOperationResult<ProductionMaterialStockAvailability>.Ok(new()
        {
            WorkOrderMaterialId = workOrderMaterialId,
            WorkOrderId = material.WorkOrderId,
            ComponentCode = material.ComponentCode,
            ComponentDescription = material.ComponentDescription,
            RequiredBaseQty = requiredBase,
            HasMaterialCutover = hasCutover,
            WarehouseCode = material.WarehouseCode,
            BaseUom = material.BaseUom,
            ConversionFactorToBase = material.ConversionFactorToBase,
            IssueMethod = material.IssueMethod,
            SupplySource = material.SupplySource,
            WorkOrderStatus = material.WorkOrderStatus,
            Candidates = candidates.GetValueOrDefault(key) ?? []
        });
    }

    private static IvMasterOperationResult<ProductionMaterialStockAvailability> Fail(
        IvMasterErrorCode code,
        string message) => IvMasterOperationResult<ProductionMaterialStockAvailability>.Fail(code, message);

    private sealed class MaterialRow
    {
        public long WorkOrderId { get; init; }
        public long? OperationId { get; init; }
        public string ComponentCode { get; init; } = string.Empty;
        public string? ComponentDescription { get; init; }
        public decimal RequiredBaseQty { get; init; }
        public string IssueMethod { get; init; } = string.Empty;
        public string SupplySource { get; init; } = string.Empty;
        public string? WarehouseCode { get; init; }
        public string? BaseUom { get; init; }
        public decimal ConversionFactorToBase { get; init; }
        public string WorkOrderStatus { get; init; } = string.Empty;
    }
}
