using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Sales;
using Microsoft.AspNetCore.Mvc;

namespace ErpWeb.Sales;

public static class SaPriceMaintenanceExportEndpoints
{
    public static IEndpointRouteBuilder MapSaPriceMaintenanceExportEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(
            "/sales/pricing/review/export",
            ExportAsync).RequireAuthorization(ErpAuthPolicies.ErpAccess);
        return endpoints;
    }

    private static async Task<IResult> ExportAsync(
        [AsParameters] SaPriceReviewExportQuery query,
        [FromServices] ISaPriceMaintenanceService maintenance,
        CancellationToken cancellationToken,
        [FromQuery] string? adjustmentMethod = null,
        [FromQuery] decimal adjustmentValue = 0m,
        [FromQuery] int decimalPlaces = 2,
        [FromQuery] string? roundingMode = null)
    {
        var result = await maintenance.BuildReviewWorkbookAsync(
            new SaPriceReviewExportRequest
            {
                Query = query.ToQuery(),
                AdjustmentMethod = adjustmentMethod ?? SaPriceAdjustmentMethods.SetPrice,
                AdjustmentValue = adjustmentValue,
                DecimalPlaces = decimalPlaces,
                RoundingMode = roundingMode ?? SaPriceRoundingModes.Normal
            },
            cancellationToken);

        if (!result.Succeeded)
        {
            return result.ErrorCode switch
            {
                IvMasterErrorCode.AccessDenied => Results.Forbid(),
                _ => Results.BadRequest(result.Message ?? "Price review export failed.")
            };
        }

        return Results.File(
            result.Data!,
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"SaPriceReview_{DateTime.UtcNow:yyMMddHHmmss}.xlsx");
    }

    private sealed class SaPriceReviewExportQuery
    {
        public string? TargetType { get; set; }
        public string? ItemCode { get; set; }
        public string? ItemSearch { get; set; }
        public string? ItemType { get; set; }
        public string? ItemClass { get; set; }
        public string? ItemSubClass { get; set; }
        public string? Brand { get; set; }
        public bool? ActiveItemsOnly { get; set; }
        public bool? LoadAllActiveItems { get; set; }
        public string? CustPriceCode { get; set; }
        public string? CustGroupCode { get; set; }
        public string? Uom { get; set; }
        public string? CurrencyCode { get; set; }
        public DateTime? ReviewAsOf { get; set; }
        public string? CustCode { get; set; }
        public string? CustType { get; set; }
        public string? CustGroup { get; set; }
        public bool? ActiveCustomersOnly { get; set; }
        public int? Moq { get; set; }
        public int? Skip { get; set; }
        public int? Take { get; set; }

        public SaPriceReviewQuery ToQuery() => new()
        {
            TargetType = string.IsNullOrWhiteSpace(TargetType) ? SaPriceMaintenanceTargets.ItemDefault : TargetType,
            ItemCode = ItemCode,
            ItemSearch = ItemSearch,
            ItemType = ItemType,
            ItemClass = ItemClass,
            ItemSubClass = ItemSubClass,
            Brand = Brand,
            ActiveItemsOnly = ActiveItemsOnly ?? true,
            LoadAllActiveItems = LoadAllActiveItems ?? false,
            CustPriceCode = CustPriceCode,
            CustGroupCode = CustGroupCode,
            Uom = Uom,
            CurrencyCode = CurrencyCode,
            ReviewAsOf = ReviewAsOf,
            CustCode = CustCode,
            CustType = CustType,
            CustGroup = CustGroup,
            ActiveCustomersOnly = ActiveCustomersOnly ?? true,
            Moq = Moq,
            Skip = Skip ?? 0,
            Take = Take ?? SaPriceMaintenanceLimits.MaxReviewRows
        };
    }
}
