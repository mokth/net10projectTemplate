using ErpWeb.Model.Entities.Purchase;

namespace ErpWeb.Core.Purchase;

public static class ProcurementApprovalListingHelper
{
    public const string NotSubmittedFilterKey = "NOT_SUBMITTED";
    public const string NotSubmittedDisplay = "NOT SUBMITTED";
    public const string NoneDisplay = "—";

    public static bool IsEditLockedStatus(string? approvalStatus) =>
        string.Equals(approvalStatus, ProcurementApprovalStatuses.Pending, StringComparison.OrdinalIgnoreCase)
        || string.Equals(approvalStatus, ProcurementApprovalStatuses.Approved, StringComparison.OrdinalIgnoreCase)
        || string.Equals(approvalStatus, ProcurementApprovalStatuses.NotRequired, StringComparison.OrdinalIgnoreCase);

    public static string FormatDisplayStatus(
        string? approvalStatus,
        bool policyEnabled,
        bool isEditableDocumentStatus)
    {
        var normalized = (approvalStatus ?? string.Empty).Trim().ToUpperInvariant();
        if (normalized.Length == 0)
        {
            return policyEnabled && isEditableDocumentStatus ? NotSubmittedDisplay : NoneDisplay;
        }

        return normalized switch
        {
            ProcurementApprovalStatuses.NotRequired => "NOT REQUIRED",
            _ => normalized
        };
    }
}
