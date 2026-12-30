namespace ErpWeb.Core.Purchase;

/// <summary>Explicit opt-in. Unclassified/legacy orders retain their ordinary receipt behavior.</summary>
public static class PoOrderPurpose
{
    public const string Normal = "NORMAL";
    public const string Subcontracting = "SUBCON";
    public const string GoodsReceiptDenied = "Subcontracting purchase orders must be received through Subcon, not Goods Receipt.";

    public static bool IsSubcon(string? value) =>
        string.Equals(value?.Trim(), Subcontracting, StringComparison.OrdinalIgnoreCase);

    public static bool IsValidSelection(string? value) =>
        string.IsNullOrWhiteSpace(value) || IsSubcon(value) ||
        string.Equals(value.Trim(), Normal, StringComparison.OrdinalIgnoreCase);

    public static string Display(string? value) => IsSubcon(value) ? "Subcontracting" : "Normal Purchase";
}
