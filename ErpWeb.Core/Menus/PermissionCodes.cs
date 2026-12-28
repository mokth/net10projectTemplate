namespace ErpWeb.Core.Menus;

public static class PermissionCodes
{
    public const string Access = "ACCESS";
    public const string Add = "ADD";
    public const string Edit = "EDIT";
    public const string Delete = "DELETE";
    public const string Print = "PRINT";
    public const string Post = "POST";
    public const string Rollback = "ROLLBACK";
    public const string Approve = "APPROVE";
    public const string Reject = "REJECT";
    public const string Cancel = "CANCEL";
    public const string Void = "VOID";
    public const string Reverse = "REVERSE";
    public const string Export = "EXPORT";
    public const string Import = "IMPORT";
    public const string Email = "EMAIL";
    public const string Submit = "SUBMIT";
    public const string Close = "CLOSE";
    public const string Reopen = "REOPEN";
    public const string ViewCost = "VIEW_COST";
    public const string ViewProfit = "VIEW_PROFIT";

    /// <summary>
    /// Price visibility (sales item family). Visibility only: the server never trusts a
    /// client-supplied price and never zeroes a persisted one — a denied caller simply receives no
    /// price values in the projection. Mirrors <see cref="ViewCost"/>. Must be listed in
    /// <see cref="All"/> so it counts as a built-in permission and cannot be deleted by an admin.
    /// </summary>
    public const string ViewPrice = "VIEW_PRICE";

    /// <summary>
    /// C44: allows a CN/DN with a blank supplier document number (reason code
    /// <c>INTERNAL_ADJUSTMENT</c>). Gated so it cannot be used just to avoid entering
    /// a supplier document number.
    /// </summary>
    public const string InternalAdjustment = "INTERNAL_ADJUSTMENT";

    /// <summary>
    /// Phase 4: authority to change a line price away from the price the engine resolved. Without it
    /// the price control is read-only. Enforced SERVER-SIDE too, because the page is not the execution
    /// point — a tampered post must not be able to invent a price. Must be listed in
    /// <see cref="All"/> so it counts as a built-in permission and cannot be deleted by an admin.
    /// </summary>
    public const string PriceOverride = "PRICE_OVERRIDE";

    /// <summary>Explicit authority for an auditable branch costing-method cutover.</summary>
    public const string CostingMethodChange = "COSTING_METHOD_CHANGE";

    /// <summary>
    /// Authority to execute a costing repair from the Costing Diagnostic &amp; Repair Center.
    /// It does not replace the source document's own POST or ROLLBACK permission.
    /// </summary>
    public const string RepairCost = "REPAIR_COST";
    public const string ReportView = "REPORT_VIEW";
    public const string ReportManage = "REPORT_MANAGE";
    public const string ReportPublish = "REPORT_PUBLISH";
    public const string ReportRetire = "REPORT_RETIRE";
    public const string ReportCompany = "REPORT_COMPANY";
    public const string ReportAssign = "REPORT_ASSIGN";

    /// <summary>All known permission codes (ADMIN UI / GetPermissionsAsync).</summary>
    public static IReadOnlySet<string> All { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        Access, Add, Edit, Delete, Print, Post, Rollback, Approve, Reject, Cancel,
        Void, Reverse, Export, Import, Email, Submit, Close, Reopen, ViewCost, ViewProfit,
        ViewPrice, PriceOverride, CostingMethodChange, RepairCost,
        ReportView, ReportManage, ReportPublish, ReportRetire, ReportCompany, ReportAssign
    };
}
