using ErpWeb.Core.Purchase;
using Microsoft.AspNetCore.Components;

namespace ErpWeb.UI.Purchase.Inquiry;

public partial class PoSupplierPerformance
{
    [SupplyParameterFromQuery(Name = "supplier")]
    public string? Supplier { get; set; }

    protected PoSupplierPerformanceQuery InitialQuery => new()
    {
        Mode = string.IsNullOrWhiteSpace(Supplier) ? PoSupplierPerformanceMode.ByItem : PoSupplierPerformanceMode.BySupplier,
        SupplierCode = string.IsNullOrWhiteSpace(Supplier) ? null : Supplier.Trim(),
        Origin = PoSupplierPerformanceOrigin.Standalone
    };
}
