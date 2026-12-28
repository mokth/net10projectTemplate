using System.Globalization;
using System.Text.Json;
using DevExpress.Blazor;
using ErpWeb.Core.Reporting;
using ErpWeb.UI.Components.Pages;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace ErpWeb.UI.Components.Reporting;

public partial class DynamicReportsPage : PageBase, IAsyncDisposable
{
    [Inject] private IDynamicReportService DynamicReports { get; set; } = default!;
    [Inject] private IJSRuntime JsRuntime { get; set; } = default!;
    [Inject] private ReportLayoutCentreService LayoutCentre { get; set; } = default!;
    [Inject] private Microsoft.AspNetCore.Components.Authorization.AuthenticationStateProvider Auth { get; set; } = default!;
    protected IReadOnlyList<ReportOptionDto> LayoutOptions { get; private set; }=[];
    protected string LayoutChoice { get; set; }="";
    protected bool HasPrintableLayout => (CurrentDescribe?.Report.HasLayout==true && CurrentDescribe.CanPrint) || LayoutOptions.Count>0;

    [Parameter] public string Module { get; set; } = string.Empty;

    protected static readonly int[] PageSizeOptions = [25, 50, 100];

    protected string ModuleDisplayName { get; private set; } = "Dynamic Reports";
    protected string PageTitleText => $"{ModuleDisplayName} — Dynamic Reports";

    protected IReadOnlyList<DynamicReportSummaryDto> Reports { get; private set; } = [];
    protected string? SelectedReportId { get; private set; }
    protected DynamicReportDescribeDto? CurrentDescribe { get; private set; }
    protected DynamicReportGridResult? GridResult { get; private set; }

    protected bool IsLoadingReports { get; private set; }
    protected bool IsDescribing { get; private set; }
    protected bool IsRunning { get; private set; }
    protected bool IsExporting { get; private set; }
    protected bool FiltersDirty { get; private set; }
    protected bool HasRunOnce { get; private set; }
    protected string? StatusMessage { get; private set; }

    protected bool CanExportGrid =>
        !IsBusy
        && !IsExporting
        && CurrentDescribe is not null
        && !FiltersDirty
        && GridResult is { Rows.Count: > 0 }
        && !string.IsNullOrWhiteSpace(_appliedRowVersion);

    protected bool CanExportLayout =>
        CanExportGrid && (string.IsNullOrEmpty(LayoutChoice)?CurrentDescribe!.Report.HasLayout&&CurrentDescribe.CanPrint:LayoutOptions.Any(x=>x.LayoutVersionId?.ToString("D")==LayoutChoice));

    private readonly Dictionary<string, DynamicReportFilterFieldState> _draftFilters = new(StringComparer.OrdinalIgnoreCase);
    private List<DynamicReportFilterInput> _appliedFilters = [];
    private string? _appliedRowVersion;
    private string? _loadedModule;
    private string? _loadedScopeKey;
    private CancellationTokenSource? _workCts;
    private long _operationSeq;
    private IJSObjectReference? _printJsModule;

    protected override async Task OnParametersSetAsync()
    {
        var normalizedModule = (Module ?? string.Empty).Trim().ToLowerInvariant();
        var scopeKey = $"{CurrentUser.CompanyCode}|{CurrentUser.BranchCode}";

        if (!string.Equals(normalizedModule, _loadedModule, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(scopeKey, _loadedScopeKey, StringComparison.OrdinalIgnoreCase))
        {
            _loadedModule = normalizedModule;
            _loadedScopeKey = scopeKey;
            await ReloadModuleAsync();
        }
    }

    protected async Task ReloadModuleAsync()
    {
        CancelOutstandingWork();
        var seq = Interlocked.Increment(ref _operationSeq);
        var cts = new CancellationTokenSource();
        _workCts = cts;

        ResetReportState();
        Reports = [];
        SelectedReportId = null;
        ErrorMessage = null;
        StatusMessage = null;

        if (!DynamicReportModules.TryResolve(Module, out var info))
        {
            ModuleDisplayName = "Dynamic Reports";
            ErrorMessage = "Unknown dynamic report module.";
            return;
        }

        ModuleDisplayName = info.DisplayName;
        IsLoadingReports = true;
        IsBusy = true;
        StateHasChanged();

        try
        {
            var result = await DynamicReports.ListAsync(info.Module, principal: null, cts.Token);
            if (cts.IsCancellationRequested || seq != _operationSeq)
            {
                return;
            }

            if (!result.Succeeded || result.Data is null)
            {
                ErrorMessage = result.ErrorMessage ?? "Unable to load dynamic reports.";
                return;
            }

            Reports = result.Data;
            if (Reports.Count == 1)
            {
                await SelectReportCoreAsync(Reports[0].ReportId, cts.Token, seq);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            if (seq == _operationSeq)
            {
                ErrorMessage = "Unable to load dynamic reports. Refresh the page and try again.";
            }
        }
        finally
        {
            if (seq == _operationSeq)
            {
                IsLoadingReports = false;
                IsBusy = false;
                StateHasChanged();
            }
        }
    }

    protected async Task OnSelectedReportChangedAsync(string? reportId)
    {
        CancelOutstandingWork();
        var seq = Interlocked.Increment(ref _operationSeq);
        var cts = new CancellationTokenSource();
        _workCts = cts;

        ErrorMessage = null;
        StatusMessage = null;
        ResetReportState();
        SelectedReportId = reportId;

        if (string.IsNullOrWhiteSpace(reportId))
        {
            return;
        }

        IsBusy = true;
        StateHasChanged();
        try
        {
            await SelectReportCoreAsync(reportId, cts.Token, seq);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            if (seq == _operationSeq)
            {
                ErrorMessage = "Unable to load report filter definitions.";
            }
        }
        finally
        {
            if (seq == _operationSeq)
            {
                IsDescribing = false;
                IsBusy = false;
                StateHasChanged();
            }
        }
    }

    private async Task SelectReportCoreAsync(string reportId, CancellationToken ct, long seq)
    {
        SelectedReportId = reportId;
        IsDescribing = true;
        StateHasChanged();

        var describe = await DynamicReports.DescribeAsync(Module, reportId, principal: null, ct);
        if (ct.IsCancellationRequested || seq != _operationSeq)
        {
            return;
        }

        IsDescribing = false;

        if (!describe.Succeeded || describe.Data is null)
        {
            CurrentDescribe = null;
            ErrorMessage = describe.ErrorMessage ?? "Report metadata is unavailable.";
            return;
        }

        CurrentDescribe = describe.Data;
        LayoutOptions=[]; LayoutChoice="";
        try
        {
            var options=await LayoutCentre.PublishedOptionsAsync((await Auth.GetAuthenticationStateAsync()).User,
                describe.Data.Report.Module,"D:"+describe.Data.Report.ReportId,ct);
            if(ct.IsCancellationRequested||seq!=_operationSeq) return;
            LayoutOptions=options;
            LayoutChoice=(options.FirstOrDefault(o=>o.IsDefault)??(describe.Data.Report.HasLayout?null:options.FirstOrDefault()))?.LayoutVersionId?.ToString("D")??"";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { LayoutOptions=[]; LayoutChoice=""; }
        _draftFilters.Clear();
        foreach (var col in CurrentDescribe.FilterColumns)
        {
            var state = new DynamicReportFilterFieldState { ColumnName = col.ColumnName };
            state.Reset(col);
            _draftFilters[col.ColumnName] = state;
        }
    }

    protected DynamicReportFilterFieldState GetOrCreateFilterState(DynamicReportColumnDescriptor col)
    {
        if (!_draftFilters.TryGetValue(col.ColumnName, out var state))
        {
            state = new DynamicReportFilterFieldState { ColumnName = col.ColumnName };
            state.Reset(col);
            _draftFilters[col.ColumnName] = state;
        }

        return state;
    }

    protected void OnFilterEdited()
    {
        FiltersDirty = true;
        ErrorMessage = null;
    }

    protected void ClearFilters()
    {
        if (CurrentDescribe is null || IsBusy)
        {
            return;
        }

        foreach (var col in CurrentDescribe.FilterColumns)
        {
            GetOrCreateFilterState(col).Reset(col);
        }

        FiltersDirty = true;
        ErrorMessage = null;
        StatusMessage = null;
    }

    protected async Task RunReportAsync()
    {
        if (CurrentDescribe is null || IsBusy)
        {
            return;
        }

        ErrorMessage = null;
        StatusMessage = null;

        var compiledFilters = new List<DynamicReportFilterInput>();
        var hasValidationError = false;
        foreach (var col in CurrentDescribe.FilterColumns)
        {
            var state = GetOrCreateFilterState(col);
            if (!state.TryBuildFilterInput(col, out var filterInput))
            {
                hasValidationError = true;
            }
            else if (filterInput is not null)
            {
                compiledFilters.Add(filterInput);
            }
        }

        if (hasValidationError)
        {
            ErrorMessage = "Correct the highlighted filter errors before running the report.";
            return;
        }

        CancelOutstandingWork();
        var seq = Interlocked.Increment(ref _operationSeq);
        var cts = new CancellationTokenSource();
        _workCts = cts;

        IsRunning = true;
        IsBusy = true;
        GridResult = null;
        _appliedFilters = [];
        _appliedRowVersion = null;
        StateHasChanged();

        try
        {
            var request = new DynamicReportRunRequest
            {
                ReportId = CurrentDescribe.Report.ReportId,
                RowVersion = CurrentDescribe.Report.RowVersion,
                Filters = compiledFilters
            };

            var result = await DynamicReports.RunAsync(Module, request, principal: null, cts.Token);
            if (cts.IsCancellationRequested || seq != _operationSeq)
            {
                return;
            }

            if (!result.Succeeded || result.Data is null)
            {
                ErrorMessage = result.ErrorMessage ?? "Unable to run dynamic report.";
                if (result.ErrorKind is DynamicReportErrorKind.StaleVersion or DynamicReportErrorKind.StaleSource or DynamicReportErrorKind.Forbidden)
                {
                    GridResult = null;
                    _appliedFilters = [];
                    _appliedRowVersion = null;
                }
                return;
            }

            GridResult = result.Data;
            _appliedFilters = compiledFilters;
            _appliedRowVersion = result.Data.RowVersion;
            FiltersDirty = false;
            HasRunOnce = true;
            StatusMessage = result.Data.Rows.Count == 0
                ? "Report completed with 0 matching rows."
                : $"Report completed: {result.Data.Rows.Count:N0} row(s) returned.";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            if (seq == _operationSeq)
            {
                ErrorMessage = "Unable to execute report. Please try again.";
            }
        }
        finally
        {
            if (seq == _operationSeq)
            {
                IsRunning = false;
                IsBusy = false;
                StateHasChanged();
            }
        }
    }

    protected Task PrintPreviewAsync() => SubmitLayoutRenderAsync("print");

    protected Task DownloadPdfAsync() => SubmitLayoutRenderAsync("pdf");

    protected Task ExportExcelAsync() => SubmitLayoutRenderAsync("xlsx");

    protected Task ExportCsvAsync() => SubmitLayoutRenderAsync("csv");

    private async Task SubmitLayoutRenderAsync(string mode)
    {
        var isGridExport = mode is "xlsx" or "csv";
        var allowed = isGridExport ? CanExportGrid : CanExportLayout;
        if (!allowed || CurrentDescribe is null || string.IsNullOrWhiteSpace(_appliedRowVersion))
        {
            return;
        }

        IsExporting = true;
        ErrorMessage = null;
        try
        {
            var jsUrl = Navigation.Resolve("/js/dynamic-report-print.js");
            _printJsModule ??= await JsRuntime.InvokeAsync<IJSObjectReference>("import", jsUrl);

            var antiforgeryUrl = Navigation.Resolve("/reporting/dynamic/antiforgery");
            var renderUrl = Navigation.Resolve(
                $"/reporting/dynamic/{Uri.EscapeDataString(CurrentDescribe.Report.RouteSegment)}/{Uri.EscapeDataString(CurrentDescribe.Report.ReportId)}/render");
            var filtersJson = JsonSerializer.Serialize(_appliedFilters);

            var outcome = await _printJsModule.InvokeAsync<RenderSubmitOutcome>(
                "submitDynamicReportRender",
                antiforgeryUrl,
                renderUrl,
                mode,
                _appliedRowVersion,
                filtersJson, isGridExport?"":LayoutChoice);

            if (!outcome.Ok)
            {
                ErrorMessage = outcome.Message ?? "Unable to submit report print/PDF request.";
            }
        }
        catch (Exception)
        {
            ErrorMessage = "Unable to launch print/PDF request. Refresh the page and try again.";
        }
        finally
        {
            IsExporting = false;
        }
    }

    protected Task<DynamicReportSuggestionResult> SearchFilterValuesAsync(
        string columnName,
        string? searchText,
        CancellationToken ct)
    {
        if (CurrentDescribe is null)
        {
            return Task.FromResult(new DynamicReportSuggestionResult(false, [], false, "No report selected."));
        }

        // Send other applied filters (excluding target column) so DISTINCT view suggestions stay scoped.
        return DynamicReports.SearchFilterValuesAsync(
            Module,
            CurrentDescribe.Report.ReportId,
            CurrentDescribe.Report.RowVersion,
            columnName,
            searchText,
            _appliedFilters,
            principal: null,
            cancellationToken: ct);
    }

    protected void DismissError() => ErrorMessage = null;

    protected void DismissStatus() => StatusMessage = null;

    protected static string GetColumnWidth(DynamicReportColumnDescriptor col) => col.Kind switch
    {
        DynamicReportColumnKind.Boolean => "95px",
        DynamicReportColumnKind.Date => "120px",
        DynamicReportColumnKind.DateTime => "165px",
        DynamicReportColumnKind.Integer => "120px",
        DynamicReportColumnKind.Decimal => "135px",
        DynamicReportColumnKind.Guid => "280px",
        _ => col.MaxTextLength switch
        {
            <= 15 => "130px",
            <= 40 => "180px",
            <= 100 => "240px",
            _ => "280px"
        }
    };

    protected static int GetColumnMinWidth(DynamicReportColumnDescriptor col) => col.Kind switch
    {
        DynamicReportColumnKind.Boolean => 80,
        DynamicReportColumnKind.Date => 105,
        DynamicReportColumnKind.DateTime => 135,
        DynamicReportColumnKind.Integer => 95,
        DynamicReportColumnKind.Decimal => 110,
        DynamicReportColumnKind.Guid => 210,
        _ => col.MaxTextLength switch
        {
            <= 15 => 105,
            <= 40 => 135,
            _ => 175
        }
    };

    protected static GridTextAlignment GetColumnAlignment(DynamicReportColumnDescriptor col) =>
        col.Kind is DynamicReportColumnKind.Integer or DynamicReportColumnKind.Decimal
            ? GridTextAlignment.Right
            : GridTextAlignment.Left;

    protected static string FormatCellValue(IReadOnlyDictionary<string, object?> row, DynamicReportColumnDescriptor col)
    {
        if (!row.TryGetValue(col.ColumnName, out var raw) || raw is null)
        {
            return string.Empty;
        }

        return raw switch
        {
            DateTime dt when col.Kind == DynamicReportColumnKind.Date => dt.ToString("dd/MM/yyyy", CultureInfo.CurrentCulture),
            DateTime dt => dt.ToString("dd/MM/yyyy HH:mm", CultureInfo.CurrentCulture),
            bool b => b ? "Yes" : "No",
            decimal dec => dec.ToString(col.Scale > 0 ? $"N{Math.Min((int)col.Scale, 6)}" : "N0", CultureInfo.CurrentCulture),
            byte or short or int or long => Convert.ToInt64(raw, CultureInfo.InvariantCulture).ToString("N0", CultureInfo.CurrentCulture),
            _ => raw.ToString() ?? string.Empty
        };
    }

    private void ResetReportState()
    {
        LayoutOptions=[]; LayoutChoice="";
        CurrentDescribe = null;
        GridResult = null;
        _draftFilters.Clear();
        _appliedFilters = [];
        _appliedRowVersion = null;
        FiltersDirty = false;
        HasRunOnce = false;
    }

    private void CancelOutstandingWork()
    {
        try { _workCts?.Cancel(); } catch (ObjectDisposedException) { }
        _workCts?.Dispose();
        _workCts = null;
    }

    public async ValueTask DisposeAsync()
    {
        CancelOutstandingWork();
        if (_printJsModule is not null)
        {
            try { await _printJsModule.DisposeAsync(); } catch (JSDisconnectedException) { }
            _printJsModule = null;
        }
    }

    private sealed record RenderSubmitOutcome(bool Ok, string? Message);
}
