using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Services;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Planning;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Production;

/// <summary>
/// Read-only FEFO/FIFO proposal service. Posting must independently lock and revalidate every
/// returned balance row; a proposal is never stock authority.
/// </summary>
public sealed class ProductionMaterialAllocationService : IProductionMaterialAllocationService
{
    private readonly IAccessRightService _access;
    private readonly IProductionMaterialStockAvailabilityReader _stockAvailability;

    public ProductionMaterialAllocationService(
        IDbContextFactory<AppDbContext> dbFactory,
        IInventoryTenantContext tenant,
        IAccessRightService access,
        ICurrentDateService clock,
        IInventoryAsOfStockService? asOfStock = null,
        IProductionMaterialIssueDraftReservationReader? draftReservations = null,
        IProductionMaterialStockAvailabilityReader? stockAvailability = null)
    {
        _access = access;
        _stockAvailability = stockAvailability ?? new ProductionMaterialStockAvailabilityReader(
            dbFactory, tenant, clock,
            asOfStock ?? new InventoryAsOfStockService(),
            draftReservations ?? new ProductionMaterialIssueDraftReservationReader());
    }

    public async Task<IvMasterOperationResult<IReadOnlyList<ProductionMaterialStockCandidate>>> GetStockCandidatesAsync(
        long workOrderMaterialId,
        DateTime issueDate,
        CancellationToken cancellationToken = default,
        IReadOnlyDictionary<int, decimal>? reservedBaseQtyByBalance = null,
        int? excludeInventoryBatchNo = null)
    {
        var prepared = await PrepareAsync(workOrderMaterialId, issueDate, reservedBaseQtyByBalance, excludeInventoryBatchNo, cancellationToken);
        if (prepared.Error is not null)
            return IvMasterOperationResult<IReadOnlyList<ProductionMaterialStockCandidate>>.Fail(
                prepared.Error.Value.Code, prepared.Error.Value.Message);

        var data = prepared.Data!;
        return IvMasterOperationResult<IReadOnlyList<ProductionMaterialStockCandidate>>.Ok(
            data.Candidates.Select(x => Map(x, 0m, data.CanViewCost)).ToList());
    }

    public async Task<IvMasterOperationResult<ProductionMaterialAllocationResult>> AutoAllocateAsync(
        ProductionMaterialAllocationRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.RequestedQty <= 0m)
            return Fail(IvMasterErrorCode.Validation, "Requested quantity must be greater than zero.");

        var prepared = await PrepareAsync(
            request.WorkOrderMaterialId, request.IssueDate, request.ReservedBaseQtyByBalance,
            request.ExcludeInventoryBatchNo, cancellationToken);
        if (prepared.Error is not null)
            return Fail(prepared.Error.Value.Code, prepared.Error.Value.Message);

        var data = prepared.Data!;
        var requestedQty = IvQty.Round(request.RequestedQty);
        var requestedBaseQty = ProductionMaterialExecutionCalc.BaseQtyForIssueQty(
            requestedQty, data.ConversionFactorToBase);
        var remaining = requestedBaseQty;
        var allocations = new List<ProductionMaterialStockCandidate>();

        foreach (var candidate in data.Candidates)
        {
            if (remaining <= 0m) break;
            var suggested = IvQty.Round(Math.Min(candidate.AvailableBaseQty, remaining));
            if (suggested <= 0m) continue;
            allocations.Add(Map(candidate, suggested, data.CanViewCost));
            remaining = IvQty.Round(remaining - suggested);
        }

        var allocated = IvQty.Round(allocations.Sum(x => x.SuggestedBaseQty));
        return IvMasterOperationResult<ProductionMaterialAllocationResult>.Ok(new ProductionMaterialAllocationResult
        {
            RequestedQty = requestedQty,
            RequestedBaseQty = requestedBaseQty,
            AllocatedBaseQty = allocated,
            ShortBaseQty = IvQty.Round(Math.Max(requestedBaseQty - allocated, 0m)),
            Allocations = allocations
        });
    }

    private async Task<PreparedResult> PrepareAsync(
        long materialId,
        DateTime issueDate,
        IReadOnlyDictionary<int, decimal>? reservedBaseQtyByBalance,
        int? excludeInventoryBatchNo,
        CancellationToken cancellationToken)
    {
        if (!await _access.CanAsync(MenuCodes.PlanningMaterialIssue, PermissionCodes.Access, cancellationToken))
        {
            return PreparedResult.Fail(IvMasterErrorCode.AccessDenied, "Access denied.");
        }

        var canViewCost = await _access.CanAsync(
            MenuCodes.PlanningMaterialIssue, PermissionCodes.ViewCost, cancellationToken);
        var result = await _stockAvailability.GetAsync(
            materialId,
            issueDate,
            cancellationToken,
            reservedBaseQtyByBalance,
            excludeInventoryBatchNo);
        if (!result.Succeeded || result.Data is null)
        {
            return PreparedResult.Fail(
                result.ErrorCode,
                result.Message ?? "Unable to read material stock availability.");
        }

        if (!string.Equals(result.Data.IssueMethod, PrMaterialIssueMethods.Manual, StringComparison.OrdinalIgnoreCase))
        {
            return PreparedResult.Fail(IvMasterErrorCode.Validation, "This material is not configured for manual issue.");
        }

        return PreparedResult.Ok(result.Data.ConversionFactorToBase, canViewCost, result.Data.Candidates);
    }

    private static ProductionMaterialStockCandidate Map(ProductionMaterialStockCandidate row, decimal suggested, bool canViewCost) => new()
    {
        FromBalLocId = row.FromBalLocId,
        Warehouse = row.Warehouse,
        Location = row.Location,
        LotId = row.LotId,
        LotNo = row.LotNo,
        ExpiryDate = row.ExpiryDate,
        StockDate = row.StockDate,
        AvailableBaseQty = IvQty.Round(row.AvailableBaseQty),
        CurrentBaseQty = IvQty.Round(row.CurrentBaseQty),
        AsOfBaseQty = IvQty.Round(row.AsOfBaseQty),
        UsableBaseQty = IvQty.Round(row.UsableBaseQty),
        ReservedOtherDraftBaseQty = IvQty.Round(row.ReservedOtherDraftBaseQty),
        ReservedCurrentDocumentBaseQty = IvQty.Round(row.ReservedCurrentDocumentBaseQty),
        AvailableToAllocateBaseQty = IvQty.Round(row.AvailableBaseQty),
        LotControl = row.LotControl,
        BaseUom = row.BaseUom,
        SuggestedBaseQty = suggested,
        UnitPrice = canViewCost ? row.UnitPrice : null
    };

    private static IvMasterOperationResult<ProductionMaterialAllocationResult> Fail(
        IvMasterErrorCode code, string message) =>
        IvMasterOperationResult<ProductionMaterialAllocationResult>.Fail(code, message);

    private sealed record PreparedData(
        decimal ConversionFactorToBase,
        bool CanViewCost,
        IReadOnlyList<ProductionMaterialStockCandidate> Candidates);

    private sealed record PreparedResult(
        PreparedData? Data,
        (IvMasterErrorCode Code, string Message)? Error)
    {
        public static PreparedResult Ok(decimal conversion, bool canViewCost, IReadOnlyList<ProductionMaterialStockCandidate> candidates) =>
            new(new PreparedData(conversion, canViewCost, candidates), null);
        public static PreparedResult Fail(IvMasterErrorCode code, string message) => new(null, (code, message));
    }
}
