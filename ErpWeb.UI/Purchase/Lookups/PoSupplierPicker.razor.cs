using ErpWeb.UI.Components.Pages;
using ErpWeb.Core.Lookups;
using ErpWeb.Core.Purchase;
using ErpWeb.UI.Components.Common.Lookups;
using Microsoft.AspNetCore.Components;

namespace ErpWeb.UI.Purchase.Lookups;

public partial class PoSupplierPicker
{
    private SmartLookupInput<PoSupplierLookupRow>? _smartLookup;
    private bool _popupVisible;
    private string? _popupSearchText;
    private string? _secondaryText;
    private string? _lastResolvedCode;

    [CascadingParameter] public CommercialPageAccess? CommercialAccess { get; set; }
    [Inject] private IPoSupplierLookupService Lookups { get; set; } = default!;

    [Parameter] public string? SuppCode { get; set; }
    [Parameter] public EventCallback<string?> SuppCodeChanged { get; set; }
    [Parameter] public EventCallback<PoSupplierLookupRow> Selected { get; set; }
    [Parameter] public EventCallback Cleared { get; set; }
    [Parameter] public bool Enabled { get; set; } = true;
    [Parameter] public string? InputCssClass { get; set; }
    [Parameter] public string? NullText { get; set; }

    protected override void OnParametersSet()
    {
        var code = SuppCode?.Trim();
        if (!string.Equals(code, _lastResolvedCode, StringComparison.OrdinalIgnoreCase))
        {
            _secondaryText = null;
            _lastResolvedCode = code;
        }
    }

    private async Task<LargeLookupResolveResult<PoSupplierLookupRow>> ResolveSupplierAsync(
        string text,
        CancellationToken cancellationToken)
    {
        if (CommercialAccess is not null && !await CommercialAccess.CheckAsync(cancellationToken)) return LargeLookupResolveResult<PoSupplierLookupRow>.Fail("Page access changed. Reopen the document.");
        var result = await Lookups.ResolveSupplierAsync(text, cancellationToken);
        if (CommercialAccess is not null && !await CommercialAccess.CheckInvoiceContinuationAsync(cancellationToken)) return LargeLookupResolveResult<PoSupplierLookupRow>.Fail("Page access changed. Reopen the document.");
        return result;
    }

    private async Task CommitSelectionAsync(PoSupplierLookupRow row)
    {
        ArgumentNullException.ThrowIfNull(row);

        SuppCode = row.SuppCode;
        _secondaryText = row.SuppName;
        _lastResolvedCode = row.SuppCode;

        if (SuppCodeChanged.HasDelegate)
        {
            await SuppCodeChanged.InvokeAsync(row.SuppCode);
        }

        if (Selected.HasDelegate)
        {
            await Selected.InvokeAsync(row);
        }
    }

    private async Task OnClearedAsync()
    {
        SuppCode = null;
        _secondaryText = null;
        _lastResolvedCode = null;

        if (Cleared.HasDelegate)
        {
            await Cleared.InvokeAsync();
        }

        if (SuppCodeChanged.HasDelegate)
        {
            await SuppCodeChanged.InvokeAsync(null);
        }
    }

    private Task OpenSearchAsync(string? seedText)
    {
        if (!Enabled)
        {
            return Task.CompletedTask;
        }

        _popupSearchText = seedText;
        _popupVisible = true;
        return Task.CompletedTask;
    }

    private async Task OnPopupSelectedAsync(PoSupplierLookupRow row)
    {
        if (_smartLookup is not null)
        {
            await _smartLookup.CommitItemAsync(row);
        }
        else
        {
            await CommitSelectionAsync(row);
        }

        _popupVisible = false;
    }
}
