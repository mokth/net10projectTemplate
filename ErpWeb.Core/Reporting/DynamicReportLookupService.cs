using ErpWeb.Core.Admin;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Lookups;
using ErpWeb.Core.Purchase;
using ErpWeb.Core.Sales;

namespace ErpWeb.Core.Reporting;

public static class DynamicReportLookupKeys
{
    public const string Customer = "CUSTOMER";
    public const string Supplier = "SUPPLIER";
    public const string StockItem = "STOCK_ITEM";
    public const string PurchasingItem = "PURCHASING_ITEM";
    public const string Warehouse = "WAREHOUSE";
    public const string Uom = "UOM";
    public const string AdLookupPrefix = "AD_LOOKUP:";

    public const string StatusDocument = "ENUM:DOCUMENT_STATUS";
    public const string StatusWorkOrder = "ENUM:WO_STATUS";
    public const string StatusApproval = "ENUM:APPROVAL_STATUS";
    public const string StatusQuality = "ENUM:QA_STATUS";
    public const string StatusEInvoice = "ENUM:EINVOICE_STATUS";
}

public sealed class DynamicReportLookupService : IDynamicReportLookupService
{
    private static readonly Dictionary<string, string> ExactAliasMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["CustCode"] = DynamicReportLookupKeys.Customer,
        ["CustomerCode"] = DynamicReportLookupKeys.Customer,
        ["Header_CustCode"] = DynamicReportLookupKeys.Customer,
        ["SuppCode"] = DynamicReportLookupKeys.Supplier,
        ["SupplierCode"] = DynamicReportLookupKeys.Supplier,
        ["VendorCode"] = DynamicReportLookupKeys.Supplier,
        ["ICode"] = DynamicReportLookupKeys.StockItem,
        ["ItemCode"] = DynamicReportLookupKeys.StockItem,
        ["WarehouseCode"] = DynamicReportLookupKeys.Warehouse,
        ["WhCode"] = DynamicReportLookupKeys.Warehouse,
        ["Uom"] = DynamicReportLookupKeys.Uom,
        ["UomCode"] = DynamicReportLookupKeys.Uom
    };

    private static readonly Dictionary<string, IReadOnlyList<DynamicReportOptionItem>> StaticEnumLists =
        new(StringComparer.OrdinalIgnoreCase)
        {
            [DynamicReportLookupKeys.StatusDocument] =
            [
                new() { Value = "NEW", Label = "New" },
                new() { Value = "OPEN", Label = "Open" },
                new() { Value = "POSTED", Label = "Posted" },
                new() { Value = "CLOSED", Label = "Closed" },
                new() { Value = "CANCELLED", Label = "Cancelled" },
                new() { Value = "VOID", Label = "Void" }
            ],
            [DynamicReportLookupKeys.StatusWorkOrder] =
            [
                new() { Value = "DRAFT", Label = "Draft" },
                new() { Value = "RELEASED", Label = "Released" },
                new() { Value = "IN_PROGRESS", Label = "In Progress" },
                new() { Value = "COMPLETED", Label = "Completed" },
                new() { Value = "CLOSED", Label = "Closed" },
                new() { Value = "CANCELLED", Label = "Cancelled" }
            ],
            [DynamicReportLookupKeys.StatusApproval] =
            [
                new() { Value = "PENDING", Label = "Pending" },
                new() { Value = "APPROVED", Label = "Approved" },
                new() { Value = "REJECTED", Label = "Rejected" }
            ],
            [DynamicReportLookupKeys.StatusQuality] =
            [
                new() { Value = "OPEN", Label = "Open" },
                new() { Value = "IN_REVIEW", Label = "In Review" },
                new() { Value = "CLOSED", Label = "Closed" },
                new() { Value = "CANCELLED", Label = "Cancelled" }
            ],
            [DynamicReportLookupKeys.StatusEInvoice] =
            [
                new() { Value = "PENDING", Label = "Pending" },
                new() { Value = "SUBMITTED", Label = "Submitted" },
                new() { Value = "VALID", Label = "Valid" },
                new() { Value = "INVALID", Label = "Invalid" },
                new() { Value = "CANCELLED", Label = "Cancelled" }
            ]
        };

    private static readonly HashSet<string> DynamicMasterKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        DynamicReportLookupKeys.Customer,
        DynamicReportLookupKeys.Supplier,
        DynamicReportLookupKeys.StockItem,
        DynamicReportLookupKeys.PurchasingItem,
        DynamicReportLookupKeys.Warehouse,
        DynamicReportLookupKeys.Uom
    };

    private readonly ISaCustLookupService _customers;
    private readonly IPoSupplierLookupService _suppliers;
    private readonly IIvInventoryLookupService _inventory;
    private readonly IPoPurchasingItemLookupService _purchasingItems;
    private readonly IAdLookupService _adLookups;

    public DynamicReportLookupService(
        ISaCustLookupService customers,
        IPoSupplierLookupService suppliers,
        IIvInventoryLookupService inventory,
        IPoPurchasingItemLookupService purchasingItems,
        IAdLookupService adLookups)
    {
        _customers = customers;
        _suppliers = suppliers;
        _inventory = inventory;
        _purchasingItems = purchasingItems;
        _adLookups = adLookups;

        var keys = new List<string>
        {
            DynamicReportLookupKeys.Customer,
            DynamicReportLookupKeys.Supplier,
            DynamicReportLookupKeys.StockItem,
            DynamicReportLookupKeys.PurchasingItem,
            DynamicReportLookupKeys.Warehouse,
            DynamicReportLookupKeys.Uom
        };
        keys.AddRange(AdLookupTypeRegistry.Maintainable.Select(d => DynamicReportLookupKeys.AdLookupPrefix + d.Code));
        keys.AddRange(StaticEnumLists.Keys);
        KnownLookupKeys = keys;
    }

    public IReadOnlyList<string> KnownLookupKeys { get; }

    public bool TryResolveLookupKey(
        DynamicReportSqlColumn column,
        DynamicReportColumnPolicy? columnPolicy,
        out string? lookupKey,
        out string? validationError)
    {
        lookupKey = null;
        validationError = null;

        if (!string.IsNullOrWhiteSpace(columnPolicy?.LookupKey))
        {
            var requested = columnPolicy.LookupKey.Trim();
            if (!IsKnownLookupKey(requested, out var canonical))
            {
                validationError = $"Column '{column.Name}' references unknown lookup key '{requested}'.";
                return false;
            }

            if (column.Kind != DynamicReportColumnKind.Text)
            {
                validationError = $"Lookup key '{canonical}' on column '{column.Name}' requires a bounded text SQL column (found '{column.SqlTypeName}').";
                return false;
            }

            lookupKey = canonical;
            return true;
        }

        if (columnPolicy is { Options.Count: > 0 })
        {
            if (column.Kind is not (DynamicReportColumnKind.Text or DynamicReportColumnKind.Integer or DynamicReportColumnKind.Decimal or DynamicReportColumnKind.Guid))
            {
                validationError = $"Static options on column '{column.Name}' require a text, numeric, or GUID SQL column.";
                return false;
            }

            return true;
        }

        // Exact-alias fallback applies ONLY to compatible bounded text columns.
        if (column.Kind == DynamicReportColumnKind.Text && ExactAliasMap.TryGetValue(column.Name, out var aliasKey))
        {
            lookupKey = aliasKey;
        }

        return true;
    }

    public bool IsStaticOptionList(string? lookupKey) =>
        !string.IsNullOrWhiteSpace(lookupKey) && StaticEnumLists.ContainsKey(lookupKey.Trim());

    public IReadOnlyList<DynamicReportOptionItem> GetStaticOptions(string lookupKey) =>
        StaticEnumLists.TryGetValue(lookupKey.Trim(), out var items) ? items : [];

    public async Task<DynamicReportSuggestionResult> SearchLookupAsync(
        string lookupKey,
        string? searchText,
        string authorizedMenuCode,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(lookupKey))
        {
            return new DynamicReportSuggestionResult(false, [], false, "Lookup key is required.");
        }

        var key = lookupKey.Trim();
        var term = string.IsNullOrWhiteSpace(searchText) ? null : searchText.Trim();

        if (StaticEnumLists.TryGetValue(key, out var staticItems))
        {
            var filtered = FilterInMemory(staticItems.Select(x => new DynamicReportLookupOption(x.Value, $"{x.Value} — {x.Label}")), term);
            return new DynamicReportSuggestionResult(true, filtered.Options, filtered.HasMore);
        }

        if (key.StartsWith(DynamicReportLookupKeys.AdLookupPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var familyCode = key[DynamicReportLookupKeys.AdLookupPrefix.Length..].Trim();
            if (!AdLookupTypeRegistry.TryGet(familyCode, out var definition) || !definition.UserMaintainable)
            {
                return new DynamicReportSuggestionResult(false, [], false, "Unsupported lookup family.");
            }

            var rows = await _adLookups.ListForAssignmentAsync(definition.Code, existingCode: null, cancellationToken);
            var filtered = FilterInMemory(rows.Select(r => new DynamicReportLookupOption(r.Code, r.DisplayText)), term);
            return new DynamicReportSuggestionResult(true, filtered.Options, filtered.HasMore);
        }

        if (string.Equals(key, DynamicReportLookupKeys.Customer, StringComparison.OrdinalIgnoreCase))
        {
            var page = await _customers.SearchCustomersPagedAsync(
                new LargeLookupSearchRequest { SearchText = term, Skip = 0, Take = DynamicReportIdentifiers.MaxSuggestionResults },
                cancellationToken);
            if (!page.Succeeded)
            {
                return new DynamicReportSuggestionResult(false, [], false, page.ErrorMessage ?? "Customer lookup failed.");
            }

            var options = page.Rows
                .Select(r => new DynamicReportLookupOption(r.CustCode, r.DisplayText))
                .ToList();
            return new DynamicReportSuggestionResult(true, options, page.TotalCount > options.Count);
        }

        if (string.Equals(key, DynamicReportLookupKeys.Supplier, StringComparison.OrdinalIgnoreCase))
        {
            var page = await _suppliers.SearchSuppliersPagedAsync(
                new LargeLookupSearchRequest { SearchText = term, Skip = 0, Take = DynamicReportIdentifiers.MaxSuggestionResults },
                cancellationToken);
            if (!page.Succeeded)
            {
                return new DynamicReportSuggestionResult(false, [], false, page.ErrorMessage ?? "Supplier lookup failed.");
            }

            var options = page.Rows
                .Select(r => new DynamicReportLookupOption(r.SuppCode, r.DisplayText))
                .ToList();
            return new DynamicReportSuggestionResult(true, options, page.TotalCount > options.Count);
        }

        if (string.Equals(key, DynamicReportLookupKeys.StockItem, StringComparison.OrdinalIgnoreCase))
        {
            var page = await _inventory.SearchStockMastersPagedAsync(
                new LargeLookupSearchRequest { SearchText = term, Skip = 0, Take = DynamicReportIdentifiers.MaxSuggestionResults },
                cancellationToken);
            if (!page.Succeeded)
            {
                return new DynamicReportSuggestionResult(false, [], false, page.ErrorMessage ?? "Item lookup failed.");
            }

            var options = page.Rows
                .Select(r => new DynamicReportLookupOption(r.ICode, r.DisplayText))
                .ToList();
            return new DynamicReportSuggestionResult(true, options, page.TotalCount > options.Count);
        }

        if (string.Equals(key, DynamicReportLookupKeys.PurchasingItem, StringComparison.OrdinalIgnoreCase))
        {
            var page = await _purchasingItems.SearchPagedAsync(
                new LargeLookupSearchRequest { SearchText = term, Skip = 0, Take = DynamicReportIdentifiers.MaxSuggestionResults },
                menuCode: authorizedMenuCode,
                includeIndirect: true,
                cancellationToken: cancellationToken);
            if (!page.Succeeded)
            {
                return new DynamicReportSuggestionResult(false, [], false, page.ErrorMessage ?? "Purchasing item lookup failed.");
            }

            // Project code and description only — never expose unit price or cost fields in lookup options.
            var options = page.Rows
                .Select(r => new DynamicReportLookupOption(
                    r.ICode,
                    string.IsNullOrWhiteSpace(r.IDesc) ? r.ICode : $"{r.ICode} — {r.IDesc}"))
                .ToList();
            return new DynamicReportSuggestionResult(true, options, page.TotalCount > options.Count);
        }

        if (string.Equals(key, DynamicReportLookupKeys.Warehouse, StringComparison.OrdinalIgnoreCase))
        {
            var result = await _inventory.ListActiveWarehousesAsync(cancellationToken);
            if (!result.Succeeded)
            {
                return new DynamicReportSuggestionResult(false, [], false, result.ErrorMessage ?? "Warehouse lookup failed.");
            }

            var filtered = FilterInMemory(result.Rows.Select(r => new DynamicReportLookupOption(r.Code, r.DisplayText)), term);
            return new DynamicReportSuggestionResult(true, filtered.Options, filtered.HasMore);
        }

        if (string.Equals(key, DynamicReportLookupKeys.Uom, StringComparison.OrdinalIgnoreCase))
        {
            var result = await _inventory.ListActiveUomsAsync(cancellationToken);
            if (!result.Succeeded)
            {
                return new DynamicReportSuggestionResult(false, [], false, result.ErrorMessage ?? "UOM lookup failed.");
            }

            var filtered = FilterInMemory(result.Rows.Select(r => new DynamicReportLookupOption(r.Code, r.DisplayText)), term);
            return new DynamicReportSuggestionResult(true, filtered.Options, filtered.HasMore);
        }

        return new DynamicReportSuggestionResult(false, [], false, "Unsupported lookup key.");
    }

    private static bool IsKnownLookupKey(string key, out string canonical)
    {
        canonical = string.Empty;
        if (DynamicMasterKeys.Contains(key))
        {
            canonical = key.ToUpperInvariant();
            return true;
        }

        if (StaticEnumLists.ContainsKey(key))
        {
            canonical = StaticEnumLists.Keys.First(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
            return true;
        }

        if (key.StartsWith(DynamicReportLookupKeys.AdLookupPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var family = key[DynamicReportLookupKeys.AdLookupPrefix.Length..].Trim();
            if (AdLookupTypeRegistry.TryGet(family, out var definition) && definition.UserMaintainable)
            {
                canonical = DynamicReportLookupKeys.AdLookupPrefix + definition.Code;
                return true;
            }
        }

        return false;
    }

    private static (List<DynamicReportLookupOption> Options, bool HasMore) FilterInMemory(
        IEnumerable<DynamicReportLookupOption> source,
        string? term)
    {
        var query = string.IsNullOrWhiteSpace(term)
            ? source
            : source.Where(x =>
                x.Value.Contains(term, StringComparison.OrdinalIgnoreCase)
                || x.Label.Contains(term, StringComparison.OrdinalIgnoreCase));

        var list = query.Take(DynamicReportIdentifiers.MaxSuggestionResults + 1).ToList();
        var hasMore = list.Count > DynamicReportIdentifiers.MaxSuggestionResults;
        if (hasMore)
        {
            list.RemoveAt(list.Count - 1);
        }

        return (list, hasMore);
    }
}
