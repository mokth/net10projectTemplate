using System.Globalization;
using System.Text.Json;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Purchase;
using ErpWeb.Core.Services;
using ErpWeb.UI.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.JSInterop;

namespace ErpWeb.UI.Purchase.Inquiry;

public partial class PoSupplierComparison : IDisposable
{
    private const int EvidencePageSize = 50;
    private static readonly PoSupplierPerformanceFileType[] ExportFormats =
        [PoSupplierPerformanceFileType.Excel, PoSupplierPerformanceFileType.Pdf];

    [Inject] private IPoSupplierPerformanceService Performance { get; set; } = default!;
    [Inject] private IPoSupplierLookupService SupplierLookup { get; set; } = default!;
    [Inject] private ICurrentDateService Dates { get; set; } = default!;
    [Inject] private ICurrentUserService CurrentUser { get; set; } = default!;
    [Inject] private IAccessRightService Access { get; set; } = default!;
    [Inject] private IPurchaseSourcingFeatureGuard Sourcing { get; set; } = default!;
    [Inject] private AuthenticationStateProvider Authentication { get; set; } = default!;
    [Inject] private AppNavigation Navigation { get; set; } = default!;
    [Inject] private IJSRuntime Js { get; set; } = default!;

    [Parameter, EditorRequired] public PoSupplierPerformanceQuery InitialQuery { get; set; } = new();
    [Parameter] public bool Embedded { get; set; }

    private PoSupplierPerformanceQuery? _seed;
    private PoSupplierPerformanceQuery _criteria = new();
    private PoSupplierPerformanceSummary? _summary;
    private readonly Dictionary<PoSupplierPerformanceFileType, HashSet<PoSupplierPerformanceSection>> _exportSections = new();
    private readonly string _exportFormId = $"supplier-export-{Guid.NewGuid():N}";
    private bool _exportBusy;
    private PoSupplierPerformanceCandidate? _selected;
    private PoSupplierPerformanceSectionSummary? _section;
    private PoSupplierPerformancePage? _detail;
    private PoSupplierPerformanceMetric? _detailMetric;
    private DateTime? _detailMonth;
    private string? _detailTrendUnit;
    private int _detailOffset;
    private TrendSeries[] _trendSeries = [];
    private int _trendIndex;
    private bool _showTrends;
    private CancellationTokenSource? _load;
    private CancellationTokenSource? _lookup;
    private IReadOnlyList<IvCodeLookupRow> _supplierOptions = [];
    private bool _itemSearchOpen;
    private bool _busy;
    private bool _canOpenRfq;
    private bool _disposed;
    private string? _error;

    private bool IsByItem => _criteria.Mode == PoSupplierPerformanceMode.ByItem;
    private bool HasSelection => !string.IsNullOrWhiteSpace(IsByItem ? _criteria.ItemCode : _criteria.SupplierCode);
    private bool IsSavedRfq => _criteria.SourcingId.HasValue;

    protected override void OnInitialized() => Authentication.AuthenticationStateChanged += OnAuthenticationChanged;

    protected override async Task OnParametersSetAsync()
    {
        if (_seed == InitialQuery) return;
        _seed = InitialQuery;
        var today = Dates.Today;
        SetCriteria(InitialQuery with { DateFrom = InitialQuery.DateFrom ?? today.AddMonths(-12), DateTo = InitialQuery.DateTo ?? today });
        if (!Embedded)
        {
            _canOpenRfq = await Access.CanAccessAsync(MenuCodes.PurchaseSourcing) && await Sourcing.IsEnabledAsync();
            if (!IsByItem) await SearchSuppliersAsync(new ChangeEventArgs());
        }
        if (HasSelection) await LoadAsync();
    }

    private async Task LoadAsync()
    {
        if (!HasSelection || _disposed) return;
        ClearResult();
        using var request = new CancellationTokenSource();
        _load = request;
        _busy = true;
        var scope = ScopeKey();
        try
        {
            var result = IsByItem ? await Performance.CompareItemAsync(_criteria, request.Token)
                : await Performance.GetSupplierAsync(_criteria, request.Token);
            if (!IsCurrent(request, scope)) return;
            _error = result.Succeeded ? null : result.Message ?? "Evidence is unavailable.";
            _summary = result.Data;
            if (_summary is { } summary)
                foreach (var format in ExportFormats)
                    _exportSections[format] = AllowedSections(summary, format).ToHashSet();
            if (_summary?.Suppliers.Count == 1) SelectSupplier(_summary.Suppliers[0]);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally { Finish(request); }
    }

    private async Task OpenDetailsAsync(PoSupplierPerformanceSectionSummary section, PoSupplierPerformanceMetric? metric = null,
        DateTime? month = null, int offset = 0, string? trendUnit = null)
    {
        if (_summary is null || _selected is null || _disposed) return;
        var summary = _summary;
        var supplier = _selected;
        CancelLoad();
        _section = section;
        _detail = null;
        _detailMetric = metric;
        _detailMonth = month;
        _detailTrendUnit = trendUnit;
        _detailOffset = offset;
        _error = null;
        using var request = new CancellationTokenSource();
        _load = request;
        _busy = true;
        var scope = ScopeKey();
        try
        {
            var result = await Performance.GetDetailsAsync(summary.Query, summary.EvidenceToken, supplier.Key, section.Section,
                metric, offset, EvidencePageSize, month, trendUnit, request.Token);
            if (!IsCurrent(request, scope)) return;
            if (result.ErrorCode is IvMasterErrorCode.Concurrency or IvMasterErrorCode.AccessDenied) ClearResult();
            _error = result.Succeeded ? null : result.Message ?? "Evidence is unavailable.";
            _detail = result.Data;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally { Finish(request); }
    }

    private Task MovePageAsync(int delta) => _section is null ? Task.CompletedTask
        : OpenDetailsAsync(_section, _detailMetric, _detailMonth, _detailOffset + delta * EvidencePageSize, _detailTrendUnit);

    private void SelectSupplier(PoSupplierPerformanceCandidate supplier)
    {
        if (_selected?.Key != supplier.Key)
        {
            CancelLoad();
            _section = null;
            _detail = null;
            _trendIndex = 0;
            _trendSeries = BuildTrends(supplier.Key);
        }
        _selected = supplier;
    }

    private TrendSeries[] BuildTrends(string supplierKey) =>
        (_summary?.Trends ?? []).Where(trend => trend.SupplierKey == supplierKey)
            .SelectMany(trend => trend.Figures.Where(figure => figure.Value.HasValue)
                .Select(figure => (trend.Section, trend.Month, Figure: figure)))
            .GroupBy(row => (row.Section, row.Figure.Metric, row.Figure.Unit))
            .OrderBy(group => group.Key.Section)
            .ThenBy(group => group.Key.Metric == PoSupplierPerformanceMetric.Otif ? 0 : 1)
            .ThenBy(group => group.Key.Metric).ThenBy(group => group.Key.Unit, StringComparer.Ordinal)
            .Select(group => new TrendSeries(group.Key.Section, group.Key.Metric, group.Key.Unit,
                group.OrderBy(row => row.Month).Select(row => new TrendPoint(row.Month, row.Figure)).ToArray()))
            .ToArray();

    private sealed record TrendPoint(DateTime Month, PoSupplierPerformanceFigure Figure)
    {
        public decimal Value => Figure.Value.GetValueOrDefault();
    }

    private sealed record TrendSeries(PoSupplierPerformanceSection Section, PoSupplierPerformanceMetric Metric,
        string? Unit, TrendPoint[] Points)
    {
        public string Label => $"{SectionLabel(Section)} · {MetricLabel(Metric)}{(Unit is null ? "" : $" ({Unit})")}";
        public string? DetailUnit => Section is PoSupplierPerformanceSection.InvoicePrices or PoSupplierPerformanceSection.PurchaseHistory ? Unit : null;
    }

    private async Task ChangeModeAsync(ChangeEventArgs args)
    {
        var mode = args.Value?.ToString() == "supplier" ? PoSupplierPerformanceMode.BySupplier : PoSupplierPerformanceMode.ByItem;
        SetCriteria(_criteria with { Mode = mode });
        if (!IsByItem) await SearchSuppliersAsync(new ChangeEventArgs());
    }

    private async Task ShowPeersAsync()
    {
        if (string.IsNullOrWhiteSpace(_criteria.ItemCode)) return;
        SetCriteria(_criteria with { Mode = PoSupplierPerformanceMode.ByItem });
        await LoadAsync();
    }

    private async Task SearchSuppliersAsync(ChangeEventArgs args)
    {
        _lookup?.Cancel();
        using var request = new CancellationTokenSource();
        _lookup = request;
        var scope = ScopeKey();
        try
        {
            var options = await SupplierLookup.SearchSuppliersAsync(args.Value?.ToString() ?? string.Empty, 50, request.Token);
            if (_disposed || !ReferenceEquals(_lookup, request) || ScopeKey() != scope) return;
            _supplierOptions = string.IsNullOrWhiteSpace(_criteria.SupplierCode)
                || options.Any(option => string.Equals(option.Code, _criteria.SupplierCode, StringComparison.OrdinalIgnoreCase))
                ? options : [.. options, new IvCodeLookupRow { Code = _criteria.SupplierCode, Desc = _criteria.SupplierCode }];
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_lookup, request)) _lookup = null;
        }
    }

    private void PickItem(PoPurchasingItemLookupRow item)
    {
        _itemSearchOpen = false;
        SetCriteria(_criteria with { ItemCode = item.ICode, RequestedUom = item.PurchaseUom });
    }

    private void ChooseRange(int months) =>
        SetCriteria(_criteria with { DateFrom = Dates.Today.AddMonths(-months), DateTo = Dates.Today });

    private void ClearCriteria()
    {
        var today = Dates.Today;
        SetCriteria(new() { Mode = _criteria.Mode, Origin = _criteria.Origin, DateFrom = today.AddMonths(-12), DateTo = today });
    }

    private void SetCriteria(PoSupplierPerformanceQuery value)
    {
        ClearResult();
        _criteria = value;
    }

    private void ClearResult()
    {
        CancelLoad();
        _summary = null;
        _exportSections.Clear();
        _selected = null;
        _trendSeries = [];
        _showTrends = false;
        _section = null;
        _detail = null;
        _error = null;
    }

    private void CancelLoad()
    {
        _load?.Cancel();
        _load = null;
        _busy = false;
    }

    private void Finish(CancellationTokenSource request)
    {
        if (!ReferenceEquals(_load, request)) return;
        _load = null;
        _busy = false;
    }

    private void OnAuthenticationChanged(Task<AuthenticationState> state) => _ = InvokeAsync(() =>
    {
        if (_disposed) return;
        _lookup?.Cancel();
        _supplierOptions = [];
        ClearResult();
        StateHasChanged();
    });

    private bool IsCurrent(CancellationTokenSource request, string scope)
    {
        if (_disposed || !ReferenceEquals(_load, request) || request.IsCancellationRequested) return false;
        if (ScopeKey() == scope) return true;
        ClearResult();
        _supplierOptions = [];
        _error = "Company, branch or user changed. Refresh the inquiry.";
        return false;
    }

    private string ScopeKey() => $"{CurrentUser.SubjectUid}|{CurrentUser.CompanyCode}|{CurrentUser.BranchCode}|{CurrentUser.LocationCode}";

    private string? DocumentHref(PoSupplierPerformanceEvidence row)
    {
        if (!row.CanNavigate || string.IsNullOrWhiteSpace(row.DocumentNo)) return null;
        var number = Uri.EscapeDataString(row.DocumentNo);
        var url = row.DocumentType switch
        {
            "QA" => $"/quality/cases/view/{number}",
            "VR" when int.TryParse(row.DocumentNo, out var vr) && vr > 0 => $"/inventory/vendor-return/view/{vr}",
            "GR" or "NG" when PoInquiryNavigation.TryResolveGr(row.DocumentNo, out var gr) => gr,
            "PO" when PoInquiryNavigation.TryResolvePo(number, row.Release, out var po) => po,
            "INV" or "QTYCN" when PoInquiryNavigation.TryResolveInvoice(number, out var invoice) => invoice,
            "CN" or "DN" when PoInquiryNavigation.TryResolveCdn(number, row.DocumentType, out var cdn) => cdn,
            _ => null
        };
        return url is null ? null : Navigation.Resolve(url);
    }

    private PoSupplierPerformanceSectionSummary? PriceSection(PoSupplierPerformanceCandidate supplier) =>
        Section(supplier, IsSavedRfq ? PoSupplierPerformanceSection.RfqOffers : PoSupplierPerformanceSection.ListedPrices)
            is { State: PoSupplierPerformanceState.Available } preferred
            ? preferred : Section(supplier, PoSupplierPerformanceSection.InvoicePrices);

    private static PoSupplierPerformanceSectionSummary? Section(PoSupplierPerformanceCandidate candidate, PoSupplierPerformanceSection section) =>
        candidate.Sections.FirstOrDefault(value => value.Section == section);

    private static string ResultText(PoSupplierPerformanceSectionSummary? section, params PoSupplierPerformanceMetric[] metrics)
    {
        if (section is null) return "No evidence";
        var figure = metrics.Select(metric => section.Figures.FirstOrDefault(value => value.Metric == metric))
            .FirstOrDefault(value => value?.Value is not null || value?.Date is not null);
        return figure is null
            ? section.State == PoSupplierPerformanceState.Available ? "N/A" : StateText(section.State)
            : FigureText(figure);
    }

    private static string StateText(PoSupplierPerformanceState state) => state switch
    {
        PoSupplierPerformanceState.Available => "Available",
        PoSupplierPerformanceState.Incomplete => "Needs verification",
        PoSupplierPerformanceState.NotApplicable => "Not applicable",
        PoSupplierPerformanceState.Restricted => "Restricted",
        PoSupplierPerformanceState.Unavailable => "Unavailable",
        _ => "No evidence"
    };

    private static string FigureText(PoSupplierPerformanceFigure figure) => figure.Value is decimal value
        ? $"{value:0.####}{(figure.Unit == "%" ? "%" : string.IsNullOrWhiteSpace(figure.Unit) ? "" : $" {figure.Unit}")}"
        : figure.Date?.ToString("dd MMM yyyy", CultureInfo.CurrentCulture) ?? "N/A";

    private static IReadOnlyList<PoSupplierPerformanceSection> AllowedSections(PoSupplierPerformanceSummary summary,
        PoSupplierPerformanceFileType format) => format == PoSupplierPerformanceFileType.Excel ? summary.ExcelSections : summary.PdfSections;

    private static string ExportPayload(PoSupplierPerformanceSummary summary, PoSupplierPerformanceFileType format,
        HashSet<PoSupplierPerformanceSection> sections) =>
        JsonSerializer.Serialize(new PoSupplierPerformanceExportRequest(summary.Query, summary.EvidenceToken, format,
            sections.Order().ToArray()));

    private static void SelectExportSection(HashSet<PoSupplierPerformanceSection> selected,
        PoSupplierPerformanceSection section, ChangeEventArgs args)
    {
        if (args.Value is true) selected.Add(section);
        else selected.Remove(section);
    }

    private async Task DownloadAsync(string formId)
    {
        if (_summary is not { } summary || _exportBusy || _busy || _disposed) return;
        _exportBusy = true;
        _error = null;
        try
        {
            await using var module = await Js.InvokeAsync<IJSObjectReference>("import", Navigation.Resolve("/js/po-supplier-export.js"));
            var status = await module.InvokeAsync<int>("download", formId);
            if (_disposed || !ReferenceEquals(_summary, summary)) return;
            if (status is 403 or 409)
            {
                ClearResult();
                _error = "Refresh the inquiry to download current authorized evidence.";
            }
            else if (status != 200)
            {
                _error = "The export could not be downloaded. Refresh the inquiry or select fewer sections.";
            }
        }
        catch (JSDisconnectedException) { }
        catch (JSException)
        {
            if (!_disposed && ReferenceEquals(_summary, summary))
                _error = "The export could not be downloaded.";
        }
        finally
        {
            _exportBusy = false;
        }
    }

    private static string SectionLabel(PoSupplierPerformanceSection section) => section switch
    {
        PoSupplierPerformanceSection.Quality => "Incoming QA",
        PoSupplierPerformanceSection.Outstanding => "Open shortages",
        PoSupplierPerformanceSection.SupplierProfile => "Supplier profile",
        PoSupplierPerformanceSection.LastOrderPrice => "Last PO price",
        PoSupplierPerformanceSection.InvoicePrices => "Posted invoice prices",
        PoSupplierPerformanceSection.ListedPrices => "Listed prices",
        PoSupplierPerformanceSection.PurchaseHistory => "Purchase history",
        PoSupplierPerformanceSection.RfqOffers => "RFQ offers",
        PoSupplierPerformanceSection.PurchaseFit => "Purchase fit",
        _ => section.ToString()
    };

    private static string MetricLabel(PoSupplierPerformanceMetric metric) => metric switch
    {
        PoSupplierPerformanceMetric.Otif => "OTIF",
        PoSupplierPerformanceMetric.CompletedOnTime => "Completed on time",
        PoSupplierPerformanceMetric.InFull => "In full now",
        PoSupplierPerformanceMetric.StockBacklog => "Open lines",
        PoSupplierPerformanceMetric.QuantityAcceptance => "QA quantity acceptance",
        PoSupplierPerformanceMetric.TwelveMonthLow => "12-month low",
        _ => string.Concat(metric.ToString().Select((character, index) =>
            index > 0 && char.IsUpper(character) ? " " + char.ToLowerInvariant(character) : character.ToString()))
    };

    private static string DateValue(DateTime? value) => value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty;
    private static DateTime? ReadDate(ChangeEventArgs args) => DateTime.TryParseExact(args.Value?.ToString(), "yyyy-MM-dd",
        CultureInfo.InvariantCulture, DateTimeStyles.None, out var value) ? value : null;
    private static decimal? ReadQuantity(ChangeEventArgs args) => decimal.TryParse(args.Value?.ToString(), NumberStyles.Number,
        CultureInfo.InvariantCulture, out var value) ? value : null;

    public void Dispose()
    {
        _disposed = true;
        Authentication.AuthenticationStateChanged -= OnAuthenticationChanged;
        _lookup?.Cancel();
        CancelLoad();
    }
}
