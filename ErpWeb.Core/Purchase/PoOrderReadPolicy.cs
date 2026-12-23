namespace ErpWeb.Core.Purchase;

/// <summary>Shared read-only predicate. Non-owners with SelfViewEdit enabled need the
/// existing procurement approval-read guard; this grants no edit or posting authority.</summary>
internal static class PoOrderReadPolicy
{
    internal static bool RequiresApprovalReader(bool selfViewEdit,string? createdBy,string userId)
        => selfViewEdit && !string.Equals(createdBy,userId.Length<=20?userId:userId[..20],StringComparison.OrdinalIgnoreCase);
}
