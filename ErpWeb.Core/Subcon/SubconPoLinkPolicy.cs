using ErpWeb.Core.Inventory;
using ErpWeb.Core.Purchase;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Purchase;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Subcon;

/// <summary>Validates a commercial reference only; never infers billable service quantities from material movements.</summary>
internal static class SubconPoLinkPolicy
{
    public static async Task<string?> ValidateAsync(AppDbContext db, InventoryTenantScope scope,
        string supplierCode, string? poNo, short? revision, short? line,
        IProcurementApprovalGuard? approval, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(poNo))
            return revision.HasValue || line.HasValue ? SubconMessages.PoInvalid : null;
        poNo = poNo.Trim();
        if (poNo.Length > 30 || revision is not > 0 || line is not > 0)
            return SubconMessages.PoInvalid;
        if (approval is null)
            return "Purchase approval validation is unavailable.";
        var lockError = await PurchaseOrderRevisionSetLock.AcquireAsync(db, scope.CompanyCode, scope.BranchCode!, poNo, ct);
        if (lockError is not null) return lockError;
        var po = await db.PoOrders.AsNoTracking().Include(x => x.Details)
            .Where(x => x.CompanyCode == scope.CompanyCode && x.BranchCode == scope.BranchCode && x.PoNo == poNo)
            .OrderByDescending(x => x.PoRelNo).FirstOrDefaultAsync(ct);
        if (po is null || po.PoRelNo != revision || !PoOrderPurpose.IsSubcon(po.PoType) ||
            !PoStatusPolicy.IsGrPickable(po.Status) ||
            !string.Equals(po.VendCode?.Trim(), supplierCode.Trim(), StringComparison.OrdinalIgnoreCase) ||
            !po.Details.Any(x => x.Line == line && x.BalanceQty > 0m))
            return "Select an eligible, current subcontracting PO line for the same supplier.";
        var policyError = await approval.LockPublishedPolicyAsync(db, scope.CompanyCode, ProcurementApprovalDocTypes.Po, ct);
        if (policyError is not null) return policyError;
        await approval.LockInstancesAsync(db, scope.CompanyCode, scope.BranchCode!,
            ProcurementApprovalDocTypes.Po, [(po.PoNo, po.PoRelNo)], ct);
        return await approval.AssertPoReceivableAsync(db, scope.CompanyCode, scope.BranchCode!, po.PoNo, po.PoRelNo, ct);
    }
}
