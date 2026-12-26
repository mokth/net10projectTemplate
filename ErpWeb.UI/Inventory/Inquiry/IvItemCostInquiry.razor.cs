using System.Globalization;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Services;
using ErpWeb.UI.Components.Pages;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;

namespace ErpWeb.UI.Inventory.Inquiry;

public partial class IvItemCostInquiry : PageBase, IDisposable
{
    [Inject] private IItemCostInquiryService InquiryService { get; set; } = default!;
    [Inject] private ICurrentDateService CurrentDate { get; set; } = default!;
    [Inject] private IAccessRightService AccessRights { get; set; } = default!;

    [SupplyParameterFromQuery(Name = "iCode")] public string? QueryItemCode { get; set; }
    [SupplyParameterFromQuery(Name = "uom")] public string? QueryUom { get; set; }
    [SupplyParameterFromQuery(Name = "branch")] public string? QueryBranch { get; set; }
    [SupplyParameterFromQuery(Name = "from")] public string? QueryFrom { get; set; }
    [SupplyParameterFromQuery(Name = "to")] public string? QueryTo { get; set; }
    [SupplyParameterFromQuery(Name = "doc")] public string? QueryDoc { get; set; }

    private CancellationTokenSource? _pageCts;
    private CancellationTokenSource? _detailCts;
    private int _pageRequestSeq;
    private int _detailRequestSeq;

    protected bool IsLoading;
    protected bool ExplainLoading;
    protected bool AccessDeniedState;
    protected bool CanExport;
    protected bool CanOpenStockCard;
    protected bool CanOpenInventoryValue;
    protected bool UseHistoricalExactCode;

    protected string? StatusMessage;
    protected string? GuidanceMessage;
    protected DateTime? SuggestedFromDate;

    protected string? SelectedItemCode;
    protected string? HistoricalItemCodeInput;
    protected string? SelectedUom;
    protected DateTime? FromDate;
    protected DateTime? ToDate;

    protected string? AppliedWarehouse;
    protected string? AppliedDocument;
    protected string? AppliedMovement;
    protected string? AppliedMethod;
    protected string? AppliedLot;
    protected bool AppliedCorrectionsOnly;
    protected int CurrentPage = 1;
    protected int PageSize = ItemCostInquiryService.DefaultPageSize;

    protected string? DraftWarehouse;
    protected string? DraftDocument;
    protected string? DraftMovement;
    protected string? DraftMethod;
    protected string? DraftLot;
    protected bool DraftCorrectionsOnly;

    protected ItemCostInquiryPage? PageData;
    protected ItemCostExplanation? SelectedExplanation;

    protected bool CalcPopupVisible;
    protected bool CalcPopupLoading;
    protected string? CalcPopupError;
    protected ItemCostCalculationModel? ActiveCalculation;
    protected ItemCostCalculationModel? ClosingCalculationCache;
    protected bool OpenedFromClosing;

    protected bool FindDocPopupVisible;
    protected string? FindDocumentNo;
    protected string? FindDocError;
    protected IReadOnlyList<ItemCostDocumentCandidate> FindDocCandidates { get; set; } = [];

    protected bool MoreFiltersVisible;

    protected int TotalPages => PageData is null
        ? 1
        : Math.Max(1, (int)Math.Ceiling(PageData.FilteredMovementCount / (double)Math.Max(1, PageData.Applied.PageSize)));

    protected override async Task OnPageInitializedAsync()
    {
        var today = CurrentDate.Today.Date;
        ToDate = today;
        FromDate = new DateTime(today.Year, today.Month, 1);

        CanOpenStockCard = await AccessRights.CanAsync(MenuCodes.InventoryStockCard, PermissionCodes.Access);
        CanOpenInventoryValue = await AccessRights.CanAsync(MenuCodes.InventoryStockValue, PermissionCodes.Access);
        CanExport = await AccessRights.CanAsync(MenuCodes.InventoryItemCostInquiry, PermissionCodes.Export);
        var hasAccess = await AccessRights.CanAsync(MenuCodes.InventoryItemCostInquiry, PermissionCodes.Access);
        var hasCost = await AccessRights.CanAsync(MenuCodes.InventoryItemCostInquiry, PermissionCodes.ViewCost);
        if (!hasAccess || !hasCost)
        {
            AccessDeniedState = true;
            return;
        }

        if (DateTime.TryParseExact(QueryFrom, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedFrom))
            FromDate = parsedFrom.Date;
        if (DateTime.TryParseExact(QueryTo, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedTo))
            ToDate = parsedTo.Date;

        if (!string.IsNullOrWhiteSpace(QueryItemCode))
        {
            SelectedItemCode = QueryItemCode.Trim();
            HistoricalItemCodeInput = SelectedItemCode;
            SelectedUom = string.IsNullOrWhiteSpace(QueryUom) ? null : QueryUom.Trim();
            await LoadPageAsync(expectedStamp: null, expectedBranch: QueryBranch);
        }
        else if (!string.IsNullOrWhiteSpace(QueryDoc))
        {
            FindDocumentNo = QueryDoc.Trim();
            FindDocPopupVisible = true;
            await SearchDocumentsAsync();
        }
    }

    protected void DismissStatus() => StatusMessage = null;
    protected void DismissError() => ErrorMessage = null;

    protected void ToggleHistoricalCodeMode()
    {
        UseHistoricalExactCode = !UseHistoricalExactCode;
        HistoricalItemCodeInput = SelectedItemCode;
    }

    protected void OnHistoricalCodeInputChanged(string? text) => HistoricalItemCodeInput = text;

    protected async Task LoadHistoricalItemCodeAsync()
    {
        var code = (HistoricalItemCodeInput ?? string.Empty).Trim();
        if (code.Length == 0)
        {
            ErrorMessage = "Enter an item code.";
            return;
        }

        ErrorMessage = null;
        var resolved = await InquiryService.ResolveItemAsync(code);
        if (!resolved.Succeeded || resolved.Data is null)
        {
            ErrorMessage = resolved.Message ?? $"Item '{code}' was not found.";
            return;
        }

        SelectedItemCode = resolved.Data.ItemCode;
        SelectedUom = null;
        CurrentPage = 1;
        ClearDetailState();
        await LoadPageAsync(expectedStamp: null, expectedBranch: null);
    }

    protected async Task OnActiveItemCodeChangedAsync(string? code)
    {
        var trimmed = string.IsNullOrWhiteSpace(code) ? null : code.Trim();
        if (string.Equals(SelectedItemCode, trimmed, StringComparison.OrdinalIgnoreCase))
            return;
        SelectedItemCode = trimmed;
        HistoricalItemCodeInput = trimmed;
        SelectedUom = null;
        CurrentPage = 1;
        ClearDetailState();
        if (!string.IsNullOrWhiteSpace(SelectedItemCode))
            await LoadPageAsync(expectedStamp: null, expectedBranch: null);
        else
            PageData = null;
    }

    protected async Task OnActiveItemSelectedAsync(IvStockMasterLookupRow row)
    {
        SelectedItemCode = row.ICode;
        HistoricalItemCodeInput = row.ICode;
        SelectedUom = null;
        CurrentPage = 1;
        ClearDetailState();
        await LoadPageAsync(expectedStamp: null, expectedBranch: null);
    }

    protected Task OnItemClearedAsync()
    {
        SelectedItemCode = null;
        HistoricalItemCodeInput = null;
        SelectedUom = null;
        PageData = null;
        ClearDetailState();
        return Task.CompletedTask;
    }

    protected async Task OnFromDateChangedAsync(DateTime? date)
    {
        FromDate = date?.Date;
        CurrentPage = 1;
        ClearDetailState();
        if (!string.IsNullOrWhiteSpace(SelectedItemCode))
            await LoadPageAsync(expectedStamp: null, expectedBranch: null);
    }

    protected async Task OnToDateChangedAsync(DateTime? date)
    {
        ToDate = date?.Date;
        CurrentPage = 1;
        ClearDetailState();
        if (!string.IsNullOrWhiteSpace(SelectedItemCode))
            await LoadPageAsync(expectedStamp: null, expectedBranch: null);
    }

    protected async Task ApplyThisMonthAsync()
    {
        var today = CurrentDate.Today.Date;
        FromDate = new DateTime(today.Year, today.Month, 1);
        ToDate = today;
        CurrentPage = 1;
        ClearDetailState();
        if (!string.IsNullOrWhiteSpace(SelectedItemCode))
            await LoadPageAsync(expectedStamp: null, expectedBranch: null);
    }

    protected async Task ApplyTodayAsync()
    {
        var today = CurrentDate.Today.Date;
        FromDate = today;
        ToDate = today;
        CurrentPage = 1;
        ClearDetailState();
        if (!string.IsNullOrWhiteSpace(SelectedItemCode))
            await LoadPageAsync(expectedStamp: null, expectedBranch: null);
    }

    protected async Task ApplyLastMonthAsync()
    {
        var today = CurrentDate.Today.Date;
        var prev = today.AddMonths(-1);
        FromDate = new DateTime(prev.Year, prev.Month, 1);
        ToDate = new DateTime(prev.Year, prev.Month, DateTime.DaysInMonth(prev.Year, prev.Month));
        CurrentPage = 1;
        ClearDetailState();
        if (!string.IsNullOrWhiteSpace(SelectedItemCode))
            await LoadPageAsync(expectedStamp: null, expectedBranch: null);
    }

    protected async Task ApplySuggestedEpochRangeAsync()
    {
        if (!SuggestedFromDate.HasValue)
            return;
        FromDate = SuggestedFromDate.Value.Date;
        if (ToDate is null || ToDate < FromDate)
            ToDate = CurrentDate.Today.Date;
        SuggestedFromDate = null;
        GuidanceMessage = null;
        CurrentPage = 1;
        ClearDetailState();
        await LoadPageAsync(expectedStamp: null, expectedBranch: null);
    }

    protected async Task SelectUomAsync(string uom)
    {
        SelectedUom = uom;
        CurrentPage = 1;
        ClearDetailState();
        await LoadPageAsync(expectedStamp: null, expectedBranch: null);
    }

    protected async Task RefreshAsync()
    {
        ClearDetailState();
        await LoadPageAsync(expectedStamp: null, expectedBranch: null);
    }

    protected Task ClearAllAsync()
    {
        CancelPending();
        var today = CurrentDate.Today.Date;
        SelectedItemCode = null;
        HistoricalItemCodeInput = null;
        SelectedUom = null;
        FromDate = new DateTime(today.Year, today.Month, 1);
        ToDate = today;
        AppliedWarehouse = null;
        AppliedDocument = null;
        AppliedMovement = null;
        AppliedMethod = null;
        AppliedLot = null;
        AppliedCorrectionsOnly = false;
        CurrentPage = 1;
        PageData = null;
        ErrorMessage = null;
        GuidanceMessage = null;
        SuggestedFromDate = null;
        ClearDetailState();
        return Task.CompletedTask;
    }

    protected void OpenMoreFiltersPopup()
    {
        DraftWarehouse = AppliedWarehouse;
        DraftDocument = AppliedDocument;
        DraftMovement = AppliedMovement;
        DraftMethod = AppliedMethod;
        DraftLot = AppliedLot;
        DraftCorrectionsOnly = AppliedCorrectionsOnly;
        MoreFiltersVisible = true;
    }

    protected async Task ApplyMoreFiltersAsync()
    {
        AppliedWarehouse = DraftWarehouse;
        AppliedDocument = DraftDocument;
        AppliedMovement = DraftMovement;
        AppliedMethod = DraftMethod;
        AppliedLot = DraftLot;
        AppliedCorrectionsOnly = DraftCorrectionsOnly;
        MoreFiltersVisible = false;
        CurrentPage = 1;
        await LoadPageAsync(expectedStamp: PageData?.DataStamp, expectedBranch: null);
    }

    protected async Task ClearDisplayFiltersAsync()
    {
        DraftWarehouse = AppliedWarehouse = null;
        DraftDocument = AppliedDocument = null;
        DraftMovement = AppliedMovement = null;
        DraftMethod = AppliedMethod = null;
        DraftLot = AppliedLot = null;
        DraftCorrectionsOnly = AppliedCorrectionsOnly = false;
        MoreFiltersVisible = false;
        CurrentPage = 1;
        if (!string.IsNullOrWhiteSpace(SelectedItemCode))
            await LoadPageAsync(expectedStamp: PageData?.DataStamp, expectedBranch: null);
    }

    protected async Task PrevPageAsync()
    {
        if (CurrentPage <= 1) return;
        CurrentPage--;
        await LoadPageAsync(expectedStamp: PageData?.DataStamp, expectedBranch: null);
    }

    protected async Task NextPageAsync()
    {
        if (CurrentPage >= TotalPages) return;
        CurrentPage++;
        await LoadPageAsync(expectedStamp: PageData?.DataStamp, expectedBranch: null);
    }

    protected void OpenFindDocumentPopup()
    {
        FindDocError = null;
        FindDocPopupVisible = true;
    }

    protected void OnFindDocTextChanged(string? text) => FindDocumentNo = text;

    protected async Task SearchDocumentsAsync()
    {
        FindDocError = null;
        FindDocCandidates = [];
        var term = (FindDocumentNo ?? string.Empty).Trim();
        if (term.Length == 0)
        {
            FindDocError = "Enter a document number or stock batch number.";
            return;
        }

        var outcome = await InquiryService.FindDocumentAsync(new ItemCostDocumentFindRequest(term));
        if (!outcome.Succeeded || outcome.Data is null)
        {
            FindDocError = string.IsNullOrWhiteSpace(outcome.Guidance)
                ? outcome.Message
                : $"{outcome.Message} {outcome.Guidance}";
            return;
        }

        FindDocCandidates = outcome.Data.Candidates;
        if (FindDocCandidates.Count == 1)
        {
            await OpenDocumentCandidateAsync(FindDocCandidates[0]);
        }
    }

    protected async Task OpenDocumentCandidateAsync(ItemCostDocumentCandidate cand)
    {
        FindDocPopupVisible = false;
        SelectedItemCode = cand.ItemCode;
        HistoricalItemCodeInput = cand.ItemCode;
        SelectedUom = cand.BaseUom;
        if (FromDate is null || ToDate is null || cand.EffectiveAt.Date < FromDate.Value.Date || cand.EffectiveAt.Date > ToDate.Value.Date)
        {
            FromDate = cand.SuggestedFromDate;
            ToDate = cand.SuggestedToDate;
        }
        CurrentPage = 1;
        ClearDetailState();
        await LoadPageAsync(expectedStamp: null, expectedBranch: null);
        if (PageData is not null)
        {
            await ExplainMovementAsync(cand.MovementGroupKey, cand.AnchorFactId);
        }
    }

    protected async Task ExplainMovementAsync(string groupKey, long? anchorFactId = null)
    {
        if (PageData is null) return;

        var seq = BeginDetailRequest(out var ct);
        ExplainLoading = true;
        ErrorMessage = null;
        try
        {
            var outcome = await InquiryService.ExplainAsync(
                new ItemCostExplainRequest(
                    PageData.Applied.ItemCode,
                    PageData.Applied.BaseUom,
                    PageData.Applied.FromDate,
                    PageData.Applied.ToDate,
                    groupKey,
                    anchorFactId,
                    PageData.DataStamp),
                ct);
            if (seq != _detailRequestSeq) return;

            if (!outcome.Succeeded || outcome.Data is null)
            {
                ErrorMessage = outcome.Message ?? "Unable to explain this movement.";
                if (outcome.StatusCode == ItemCostInquiryStatuses.AccessDenied)
                    AccessDeniedState = true;
                return;
            }

            SelectedExplanation = outcome.Data;
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (seq == _detailRequestSeq)
                ExplainLoading = false;
        }
    }

    protected void CloseExplainDrawer()
    {
        SelectedExplanation = null;
    }

    protected void OpenCalculationFromExplanation()
    {
        if (SelectedExplanation is null) return;
        OpenedFromClosing = false;
        ClosingCalculationCache = null;
        ActiveCalculation = SelectedExplanation.Calculation;
        CalcPopupError = null;
        CalcPopupLoading = false;
        CalcPopupVisible = true;
    }

    protected async Task OpenMovementCalculationAsync(string groupKey, long? anchorFactId = null)
    {
        if (PageData is null) return;

        OpenedFromClosing = false;
        ClosingCalculationCache = null;
        CalcPopupVisible = true;
        CalcPopupLoading = true;
        CalcPopupError = null;
        ActiveCalculation = null;

        var seq = BeginDetailRequest(out var ct);
        try
        {
            var outcome = await InquiryService.ExplainAsync(
                new ItemCostExplainRequest(
                    PageData.Applied.ItemCode,
                    PageData.Applied.BaseUom,
                    PageData.Applied.FromDate,
                    PageData.Applied.ToDate,
                    groupKey,
                    anchorFactId,
                    PageData.DataStamp),
                ct);
            if (seq != _detailRequestSeq) return;

            if (!outcome.Succeeded || outcome.Data is null)
            {
                CalcPopupError = outcome.Message ?? "Unable to load calculation details.";
                return;
            }

            SelectedExplanation = outcome.Data;
            ActiveCalculation = outcome.Data.Calculation;
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (seq == _detailRequestSeq)
                CalcPopupLoading = false;
        }
    }

    protected async Task OpenClosingCalculationAsync()
    {
        if (PageData is null) return;

        OpenedFromClosing = true;
        CalcPopupVisible = true;
        CalcPopupLoading = true;
        CalcPopupError = null;
        ActiveCalculation = null;

        var seq = BeginDetailRequest(out var ct);
        try
        {
            var outcome = await InquiryService.GetMethodDetailAsync(
                new ItemCostMethodDetailRequest(
                    PageData.Applied.ItemCode,
                    PageData.Applied.BaseUom,
                    PageData.Applied.FromDate,
                    PageData.Applied.ToDate,
                    PageData.DataStamp),
                ct);
            if (seq != _detailRequestSeq) return;

            if (!outcome.Succeeded || outcome.Data is null)
            {
                CalcPopupError = outcome.Message ?? "Unable to load closing calculation.";
                return;
            }

            ClosingCalculationCache = outcome.Data.ClosingCalculation;
            ActiveCalculation = ClosingCalculationCache;
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (seq == _detailRequestSeq)
                CalcPopupLoading = false;
        }
    }

    protected async Task DrilldownToMovementCalculationAsync(string groupKey)
    {
        if (PageData is null) return;
        CalcPopupLoading = true;
        CalcPopupError = null;
        var seq = BeginDetailRequest(out var ct);
        try
        {
            var outcome = await InquiryService.ExplainAsync(
                new ItemCostExplainRequest(
                    PageData.Applied.ItemCode,
                    PageData.Applied.BaseUom,
                    PageData.Applied.FromDate,
                    PageData.Applied.ToDate,
                    groupKey,
                    null,
                    PageData.DataStamp),
                ct);
            if (seq != _detailRequestSeq) return;

            if (!outcome.Succeeded || outcome.Data is null)
            {
                CalcPopupError = outcome.Message ?? "Unable to load movement calculation.";
                return;
            }
            ActiveCalculation = outcome.Data.Calculation;
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (seq == _detailRequestSeq)
                CalcPopupLoading = false;
        }
    }

    protected void ReturnToClosingCalculation()
    {
        if (ClosingCalculationCache is not null)
        {
            ActiveCalculation = ClosingCalculationCache;
            CalcPopupError = null;
        }
    }

    protected void OnCalcPopupClosed()
    {
        CalcPopupVisible = false;
    }

    protected void ExportExcel()
    {
        if (PageData is null || !CanExport) return;
        var a = PageData.Applied;
        var dict = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["itemCode"] = a.ItemCode,
            ["fromDate"] = a.FromDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["toDate"] = a.ToDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["baseUom"] = a.BaseUom,
            ["correctionsOnly"] = a.CorrectionsOnly ? "true" : "false",
            ["stamp"] = PageData.DataStamp
        };
        if (!string.IsNullOrWhiteSpace(a.WarehouseCode)) dict["warehouseCode"] = a.WarehouseCode;
        if (!string.IsNullOrWhiteSpace(a.DocumentFilter)) dict["documentFilter"] = a.DocumentFilter;
        if (!string.IsNullOrWhiteSpace(a.MovementFilter)) dict["movementFilter"] = a.MovementFilter;
        if (!string.IsNullOrWhiteSpace(a.CostMethodFilter)) dict["costMethodFilter"] = a.CostMethodFilter;
        if (!string.IsNullOrWhiteSpace(a.LotFilter)) dict["lotFilter"] = a.LotFilter;

        var url = QueryHelpers.AddQueryString("/inventory/item-cost-inquiry/export", dict);
        Navigation.NavigateTo(url, forceLoad: true);
    }

    protected string BuildStockCardLink()
    {
        if (string.IsNullOrWhiteSpace(SelectedItemCode))
            return "/inventory/stock-card";
        return QueryHelpers.AddQueryString("/inventory/stock-card", new Dictionary<string, string?> { ["iCode"] = SelectedItemCode });
    }

    private async Task LoadPageAsync(string? expectedStamp, string? expectedBranch)
    {
        if (string.IsNullOrWhiteSpace(SelectedItemCode))
            return;

        var seq = BeginPageRequest(out var ct);
        IsLoading = true;
        ErrorMessage = null;
        GuidanceMessage = null;
        SuggestedFromDate = null;
        try
        {
            var outcome = await InquiryService.GetPageAsync(
                new ItemCostInquiryQuery(
                    SelectedItemCode,
                    FromDate,
                    ToDate,
                    SelectedUom,
                    AppliedWarehouse,
                    AppliedDocument,
                    AppliedMovement,
                    AppliedMethod,
                    AppliedLot,
                    AppliedCorrectionsOnly,
                    CurrentPage,
                    PageSize,
                    expectedStamp,
                    expectedBranch),
                ct);
            if (seq != _pageRequestSeq) return;

            CanOpenStockCard = outcome.CanOpenStockCard;
            CanOpenInventoryValue = outcome.CanOpenInventoryValue;
            CanExport = outcome.CanExport;

            if (!outcome.Succeeded || outcome.Data is null)
            {
                if (outcome.StatusCode == ItemCostInquiryStatuses.AccessDenied)
                {
                    AccessDeniedState = true;
                    PageData = null;
                    ClearDetailState();
                }
                ErrorMessage = outcome.Message ?? "Unable to load item cost inquiry.";
                GuidanceMessage = outcome.Guidance;
                SuggestedFromDate = outcome.SuggestedFromDate;
                return;
            }

            PageData = outcome.Data;
            SelectedUom = PageData.Applied.BaseUom;
            FromDate = PageData.Applied.FromDate;
            ToDate = PageData.Applied.ToDate;
            CurrentPage = PageData.Applied.Page;
            if (PageData.Summary.RangeClampedToEpoch)
            {
                GuidanceMessage = $"Date range starts on V2 stock ledger start date ({PageData.Summary.EpochEffectiveFrom:dd/MM/yyyy}).";
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (seq == _pageRequestSeq)
                IsLoading = false;
        }
    }

    private int BeginPageRequest(out CancellationToken ct)
    {
        _pageCts?.Cancel();
        _pageCts?.Dispose();
        _pageCts = new CancellationTokenSource();
        ct = _pageCts.Token;
        return ++_pageRequestSeq;
    }

    private int BeginDetailRequest(out CancellationToken ct)
    {
        _detailCts?.Cancel();
        _detailCts?.Dispose();
        _detailCts = new CancellationTokenSource();
        ct = _detailCts.Token;
        return ++_detailRequestSeq;
    }

    private void ClearDetailState()
    {
        _detailCts?.Cancel();
        SelectedExplanation = null;
        ActiveCalculation = null;
        ClosingCalculationCache = null;
        CalcPopupVisible = false;
        CalcPopupError = null;
    }

    private void CancelPending()
    {
        _pageCts?.Cancel();
        _detailCts?.Cancel();
    }

    public void Dispose()
    {
        CancelPending();
        _pageCts?.Dispose();
        _detailCts?.Dispose();
    }

    protected static string FormatQty(decimal qty) => qty.ToString("0.######", CultureInfo.InvariantCulture);

    protected static string FormatSignedQty(decimal qty) =>
        qty > 0m ? $"+{qty.ToString("0.######", CultureInfo.InvariantCulture)}" : qty.ToString("0.######", CultureInfo.InvariantCulture);

    protected static string FormatMoney(decimal? amount, string symbol, int decimals) =>
        amount is decimal v ? $"{symbol}{v.ToString($"N{decimals}", CultureInfo.InvariantCulture)}" : "Unavailable";

    protected static string FormatSignedMoney(decimal? amount, string symbol, int decimals)
    {
        if (amount is not decimal v) return "Unavailable";
        var sign = v > 0m ? "+" : v < 0m ? "-" : string.Empty;
        return $"{sign}{symbol}{Math.Abs(v).ToString($"N{decimals}", CultureInfo.InvariantCulture)}";
    }
}
