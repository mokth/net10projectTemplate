using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Services;
using ErpWeb.Core.StockLedger;
using ErpWeb.Model.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Costing;

public sealed record StandardCostRevaluationPreview(
    Guid RequestId, string CompanyCode, string BranchCode, string ItemCode, DateTime EffectiveAt,
    decimal Quantity, decimal CurrentValue, decimal ApprovedUnitCost, decimal TargetValue,
    decimal Adjustment, int Revision, string PreviewHash);

public sealed record StandardCostRevaluationPreviewResult(
    bool Succeeded, StandardCostRevaluationPreview? Preview, string? Message);

public sealed record StandardCostRevaluationExecutionResult(
    bool Succeeded, bool WasReplay, long? StockPostingId, string? Message);

public interface IAuthorizedStandardCostRevaluationService
{
    Task<StandardCostRevaluationPreviewResult> PreviewAsync(string itemCode, CancellationToken cancellationToken = default);
    Task<StandardCostRevaluationExecutionResult> ExecuteAsync(
        StandardCostRevaluationPreview preview, string reason, CancellationToken cancellationToken = default);
}

/// <summary>Permission-checked, preview-bound operator entry point for one item.</summary>
public sealed class AuthorizedStandardCostRevaluationService(
    IDbContextFactory<AppDbContext> dbFactory,
    IInventoryTenantContext tenant,
    IAccessRightService access,
    ICurrentDateService clock,
    IStandardCostRevaluationService revaluation) : IAuthorizedStandardCostRevaluationService
{
    public async Task<StandardCostRevaluationPreviewResult> PreviewAsync(
        string itemCode, CancellationToken cancellationToken = default)
    {
        if (!await CanViewAsync(cancellationToken))
            return new(false, null, "Not authorized to view Standard Cost revaluation.");
        var scope = tenant.TryBranchScope();
        if (scope?.BranchCode is null)
            return new(false, null, "A trusted company and branch are required.");
        if (string.IsNullOrWhiteSpace(itemCode))
            return new(false, null, "Select an item before previewing revaluation.");

        try
        {
            // Inventory documents use the business date at midnight. Matching that key
            // lets later same-day postings follow this value adjustment by posting sequence.
            var effectiveAt = clock.Now.Date;
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var evidence = await StandardCostRevaluationEvidenceReader.ReadAsync(
                db, scope.CompanyCode, scope.BranchCode, itemCode, effectiveAt, lockSources: false, cancellationToken);
            return new(true, new StandardCostRevaluationPreview(
                Guid.NewGuid(), scope.CompanyCode, scope.BranchCode, evidence.ItemCode, evidence.EffectiveAt,
                evidence.Quantity, evidence.CurrentValue, evidence.ApprovedUnitCost, evidence.TargetValue,
                evidence.Adjustment, evidence.Revision, evidence.PreviewHash), null);
        }
        catch (StockLedgerException ex)
        {
            return new(false, null, ex.Error.Message);
        }
    }

    public async Task<StandardCostRevaluationExecutionResult> ExecuteAsync(
        StandardCostRevaluationPreview preview, string reason, CancellationToken cancellationToken = default)
    {
        if (!await CanViewAsync(cancellationToken)
            || !await access.CanAsync(MenuCodes.InventoryCostingCenter, PermissionCodes.RepairCost, cancellationToken)
            || !await access.CanAsync(MenuCodes.InventoryCostingCenter, PermissionCodes.Approve, cancellationToken))
            return new(false, false, null, "Not authorized to approve Standard Cost revaluation.");
        var scope = tenant.TryWriteScope();
        if (scope?.BranchCode is null || preview is null
            || !string.Equals(scope.CompanyCode, preview.CompanyCode, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(scope.BranchCode, preview.BranchCode, StringComparison.OrdinalIgnoreCase))
            return new(false, false, null, "The preview does not belong to the current company and branch.");
        if (preview.RequestId == Guid.Empty || string.IsNullOrWhiteSpace(preview.ItemCode)
            || preview.PreviewHash?.Length != 64 || string.IsNullOrWhiteSpace(reason) || reason.Trim().Length > 250)
            return new(false, false, null, "A valid preview and a reason of up to 250 characters are required.");

        try
        {
            var result = await revaluation.RevalueAsync(new StandardCostRevaluationRequest
            {
                RequestId = preview.RequestId,
                EffectiveAt = preview.EffectiveAt,
                ItemCodes = [preview.ItemCode],
                Reason = reason.Trim(),
                ExpectedPreviewHash = preview.PreviewHash,
                ExpectedValues = new StandardCostRevaluationExpectedValues(
                    preview.Quantity, preview.CurrentValue, preview.ApprovedUnitCost,
                    preview.TargetValue, preview.Adjustment, preview.Revision),
                OperatorExecutionNow = clock.Now
            }, cancellationToken);
            return new(result.Succeeded, result.WasReplay, result.StockPostingId,
                result.Succeeded ? null : result.Error?.Message ?? "Revaluation did not complete.");
        }
        catch (SqlException ex) when (ex.Number is 1222 or 1205)
        {
            return new(false, false, null, "Another transaction is using the cost evidence. Retry the preview.");
        }
    }

    private async Task<bool> CanViewAsync(CancellationToken cancellationToken) =>
        await access.CanAsync(MenuCodes.InventoryCostingCenter, PermissionCodes.Access, cancellationToken)
        && await access.CanAsync(MenuCodes.InventoryCostingCenter, PermissionCodes.ViewCost, cancellationToken);
}
