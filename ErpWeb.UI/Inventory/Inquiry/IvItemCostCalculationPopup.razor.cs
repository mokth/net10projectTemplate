using System.Globalization;
using ErpWeb.Core.Inventory;
using Microsoft.AspNetCore.Components;

namespace ErpWeb.UI.Inventory.Inquiry;

public partial class IvItemCostCalculationPopup : ComponentBase
{
    [Parameter] public bool Visible { get; set; }
    [Parameter] public EventCallback<bool> VisibleChanged { get; set; }
    [Parameter] public bool Loading { get; set; }
    [Parameter] public string? ErrorMessage { get; set; }
    [Parameter] public ItemCostCalculationModel? Model { get; set; }
    [Parameter] public bool CanGoBack { get; set; }
    [Parameter] public EventCallback OnBackRequested { get; set; }
    [Parameter] public EventCallback<string> OnDrilldownRequested { get; set; }
    [Parameter] public EventCallback OnClosed { get; set; }

    private async Task OnVisibleChangedAsync(bool visible)
    {
        if (Visible != visible)
        {
            Visible = visible;
            await VisibleChanged.InvokeAsync(visible);
            if (!visible)
                await OnClosed.InvokeAsync();
        }
    }

    private Task CloseAsync() => OnVisibleChangedAsync(false);

    private static string GetCheckBadgeCss(string status) => status switch
    {
        ItemCostCalculationCheckStatuses.MatchesPostedAmount => "ici-badge--ok",
        ItemCostCalculationCheckStatuses.NeedsReview => "ici-badge--err",
        _ => "ici-badge--neutral"
    };

    private static string FormatQty(decimal? qty) =>
        qty is decimal q ? q.ToString("0.######", CultureInfo.InvariantCulture) : "—";

    private static string FormatSignedQty(decimal? qty) =>
        qty is decimal q
            ? (q > 0m ? $"+{q.ToString("0.######", CultureInfo.InvariantCulture)}" : q.ToString("0.######", CultureInfo.InvariantCulture))
            : "—";

    private static string FormatMoney(decimal? amount, string symbol, int decimals) =>
        amount is decimal v ? $"{symbol}{v.ToString($"N{decimals}", CultureInfo.InvariantCulture)}" : "Unavailable";

    private static string FormatSignedMoney(decimal? amount, string symbol, int decimals)
    {
        if (amount is not decimal v) return "Unavailable";
        var sign = v > 0m ? "+" : v < 0m ? "-" : string.Empty;
        return $"{sign}{symbol}{Math.Abs(v).ToString($"N{decimals}", CultureInfo.InvariantCulture)}";
    }
}
