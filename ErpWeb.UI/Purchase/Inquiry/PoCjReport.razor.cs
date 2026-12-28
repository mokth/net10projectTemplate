using System.Timers;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Purchase;
using ErpWeb.Core.Services;
using ErpWeb.UI.Components.Pages;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;
using Timer = System.Timers.Timer;

namespace ErpWeb.UI.Purchase.Inquiry;

public partial class PoCjReport : PageBase, IDisposable
{
    [Inject] private IPoCjReportService ReportService { get; set; } = default!;
    [Inject] private IPoCjService CjService { get; set; } = default!;
    [Inject] private IAccessRightService AccessRights { get; set; } = default!;
    [Inject] private ICurrentDateService Dates { get; set; } = default!;

    private Timer? _quotaDebounce;
    private bool _disposed;

    protected int ActiveTabIndex;
    protected bool CanExport;
    protected string? StatusMessage;

    protected bool IsLoadingQuota = true;
    protected string QuotaSearchText = string.Empty;
    protected string AppliedQuotaStatus = "ALL";
    protected string? AppliedQuotaSchedule;
    protected string DraftQuotaStatus = "ALL";
    protected string? DraftQuotaSchedule;
    protected bool QuotaFilterVisible;
    protected PoCjQuotaSummaryPage QuotaSummary { get; set; } = new();

    protected List<PoCjPickerVm> CertificatePickerRows { get; set; } = [];
    protected string? SelectedCertCompositeKey;
    protected DateTime? StatementFrom;
    protected DateTime? StatementTo;
    protected string SelectedStatementFormat = "JADUAL_C01";
    protected bool IsLoadingStatement;
    protected PoCjStatementResult? Statement { get; set; }

    protected bool LinkedPosVisible;
    protected string LinkedPopupTitle = string.Empty;
    protected IReadOnlyList<PoCjLinkedPoRow> LinkedPos { get; set; } = [];

    protected IReadOnlyList<FilterOption> QuotaStatusOptions { get; } =
    [
        new("ALL", "All certificate lines"),
        new("ACTIVE", "Active & valid"),
        new("EXPIRING", "Expiring within 30 days"),
        new("LOW_QUOTA", "Low / depleted quota (< 15%)"),
        new("OVER_RECEIVED", "Over-received vs approved"),
        new("EXPIRED", "Expired"),
        new("INACTIVE", "Inactive")
    ];

    protected IReadOnlyList<FilterOption> StatementFormatOptions { get; } =
    [
        new("JADUAL_C01", "MySST Laporan CJ(P) Jadual C-01"),
        new("CLASSIC_CJ5", "Classic Borang C.J.5 (12 Columns)")
    ];

    protected override async Task OnPageInitializedAsync()
    {
        CanExport = await AccessRights.CanAsync(MenuCodes.PurchaseCjReport, PermissionCodes.Export)
            || await AccessRights.CanAsync(MenuCodes.PurchaseCjReport, PermissionCodes.Access);

        var certsRes = await ReportService.ListCertificatesForPickerAsync();
        if (certsRes.Succeeded && certsRes.Value is not null)
        {
            CertificatePickerRows = certsRes.Value.Select(PoCjPickerVm.FromRow).ToList();
            var defaultCert = CertificatePickerRows.FirstOrDefault();
            if (defaultCert is not null)
            {
                SelectedCertCompositeKey = defaultCert.CompositeKey;
                ApplyDefaultWindowForCert(defaultCert);
            }
        }

        await LoadQuotaSummaryAsync();
    }

    protected void OnQuotaSearchChanged(string? value)
    {
        QuotaSearchText = value ?? string.Empty;
        RestartQuotaDebounce();
    }

    protected async Task LoadQuotaSummaryAsync()
    {
        StopQuotaDebounce();
        IsLoadingQuota = true;
        ErrorMessage = null;
        try
        {
            var res = await ReportService.GetQuotaSummaryAsync(new PoCjQuotaFilter
            {
                SearchText = string.IsNullOrWhiteSpace(QuotaSearchText) ? null : QuotaSearchText.Trim(),
                StatusFilter = AppliedQuotaStatus,
                ScheduleCode = AppliedQuotaSchedule,
                Skip = 0,
                Take = 100
            });
            if (!res.Succeeded || res.Value is null)
            {
                ErrorMessage = res.ErrorMessage ?? "Unable to load CJ5 quota summary.";
                QuotaSummary = new PoCjQuotaSummaryPage();
                return;
            }

            QuotaSummary = res.Value;
        }
        finally
        {
            IsLoadingQuota = false;
        }
    }

    protected void OpenQuotaFilterPopup()
    {
        DraftQuotaStatus = AppliedQuotaStatus;
        DraftQuotaSchedule = AppliedQuotaSchedule;
        QuotaFilterVisible = true;
    }

    protected async Task ClearQuotaFilterAsync()
    {
        DraftQuotaStatus = "ALL";
        DraftQuotaSchedule = null;
        AppliedQuotaStatus = "ALL";
        AppliedQuotaSchedule = null;
        QuotaFilterVisible = false;
        await LoadQuotaSummaryAsync();
    }

    protected async Task ApplyQuotaFilterAsync()
    {
        AppliedQuotaStatus = string.IsNullOrWhiteSpace(DraftQuotaStatus) ? "ALL" : DraftQuotaStatus;
        AppliedQuotaSchedule = string.IsNullOrWhiteSpace(DraftQuotaSchedule) ? null : DraftQuotaSchedule;
        QuotaFilterVisible = false;
        await LoadQuotaSummaryAsync();
    }

    protected void ExportQuotaExcel()
    {
        var dict = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(QuotaSearchText))
        {
            dict["searchText"] = QuotaSearchText.Trim();
        }

        if (!string.IsNullOrWhiteSpace(AppliedQuotaStatus))
        {
            dict["statusFilter"] = AppliedQuotaStatus;
        }

        if (!string.IsNullOrWhiteSpace(AppliedQuotaSchedule))
        {
            dict["scheduleCode"] = AppliedQuotaSchedule;
        }

        Navigation.NavigateTo(QueryHelpers.AddQueryString("/purchase/inquiry/cj5-report/export-quota", dict), forceLoad: true);
    }

    protected async Task JumpToStatementAsync(PoCjQuotaLineRow row)
    {
        SelectedCertCompositeKey = PoCjRules.FormatCompositeKey(row.CjNo, row.RelNo);
        StatementFrom = row.CjDtFrom ?? Dates.Today.AddMonths(-3);
        StatementTo = row.CjDtTo ?? Dates.Today;
        ActiveTabIndex = 1;
        await LoadStatementAsync();
    }

    protected async Task OnStatementCertChangedAsync(string? compositeKey)
    {
        SelectedCertCompositeKey = compositeKey;
        var picked = CertificatePickerRows.FirstOrDefault(x =>
            string.Equals(x.CompositeKey, compositeKey, StringComparison.OrdinalIgnoreCase));
        if (picked is not null)
        {
            ApplyDefaultWindowForCert(picked);
            await LoadStatementAsync();
        }
        else
        {
            Statement = null;
        }
    }

    protected async Task ApplyQuarterPresetAsync(int quarter1Based)
    {
        var picked = CertificatePickerRows.FirstOrDefault(x =>
            string.Equals(x.CompositeKey, SelectedCertCompositeKey, StringComparison.OrdinalIgnoreCase));
        if (picked is null)
        {
            return;
        }

        var certStart = picked.CjDtFrom ?? Dates.Today.Date;
        var (qStart, qEnd) = PoCjRules.ComputeQuarterWindow(certStart, picked.CjDtTo, quarter1Based);
        StatementFrom = qStart;
        StatementTo = qEnd;
        await LoadStatementAsync();
    }

    protected async Task ApplyFullPeriodPresetAsync()
    {
        var picked = CertificatePickerRows.FirstOrDefault(x =>
            string.Equals(x.CompositeKey, SelectedCertCompositeKey, StringComparison.OrdinalIgnoreCase));
        if (picked is null)
        {
            return;
        }

        StatementFrom = picked.CjDtFrom ?? Dates.Today.AddMonths(-12);
        StatementTo = picked.CjDtTo ?? Dates.Today;
        await LoadStatementAsync();
    }

    protected async Task LoadStatementAsync()
    {
        if (!PoCjRules.TryParseCompositeKey(SelectedCertCompositeKey, out var cjNo, out var relNo))
        {
            ErrorMessage = "Select a CJ5 / Schedule C certificate first.";
            return;
        }

        IsLoadingStatement = true;
        ErrorMessage = null;
        try
        {
            var res = await ReportService.GetStatementAsync(new PoCjStatementFilter
            {
                CjNo = cjNo,
                RelNo = relNo,
                DateFrom = StatementFrom,
                DateTo = StatementTo
            });
            if (!res.Succeeded || res.Value is null)
            {
                ErrorMessage = res.ErrorMessage ?? "Unable to generate JKDM statement.";
                Statement = null;
                return;
            }

            Statement = res.Value;
        }
        finally
        {
            IsLoadingStatement = false;
        }
    }

    protected void ExportJadualC01Excel() =>
        NavigateStatementExport("/purchase/inquiry/cj5-report/export-jadual-c01");

    protected void ExportClassicCj5Excel() =>
        NavigateStatementExport("/purchase/inquiry/cj5-report/export-classic-cj5");

    protected async Task OpenLinkedPosAsync(string cjNo, int relNo, string iCode)
    {
        LinkedPopupTitle = $"{cjNo} (R{relNo}) · {iCode}";
        var res = await CjService.GetLinkedPosAsync(cjNo, relNo, iCode);
        if (!res.Succeeded || res.Value is null)
        {
            ErrorMessage = res.ErrorMessage ?? "Unable to load linked Purchase Orders.";
            return;
        }

        LinkedPos = res.Value;
        LinkedPosVisible = true;
    }

    protected void DismissStatus() => StatusMessage = null;
    protected void DismissError() => ErrorMessage = null;

    private void NavigateStatementExport(string basePath)
    {
        if (!PoCjRules.TryParseCompositeKey(SelectedCertCompositeKey, out var cjNo, out var relNo))
        {
            ErrorMessage = "Select a CJ5 / Schedule C certificate first.";
            return;
        }

        var dict = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["cjNo"] = cjNo,
            ["relNo"] = relNo.ToString()
        };
        if (StatementFrom.HasValue)
        {
            dict["dateFrom"] = StatementFrom.Value.ToString("yyyy-MM-dd");
        }

        if (StatementTo.HasValue)
        {
            dict["dateTo"] = StatementTo.Value.ToString("yyyy-MM-dd");
        }

        Navigation.NavigateTo(QueryHelpers.AddQueryString(basePath, dict), forceLoad: true);
    }

    private void ApplyDefaultWindowForCert(PoCjPickerVm cert)
    {
        var start = cert.CjDtFrom ?? Dates.Today.AddMonths(-3);
        var (qStart, qEnd) = PoCjRules.ComputeQuarterWindow(start, cert.CjDtTo, 1);
        StatementFrom = qStart;
        StatementTo = cert.CjDtTo ?? qEnd;
    }

    private void RestartQuotaDebounce()
    {
        StopQuotaDebounce();
        _quotaDebounce = new Timer(400) { AutoReset = false };
        _quotaDebounce.Elapsed += async (_, _) =>
        {
            if (_disposed)
            {
                return;
            }

            await InvokeAsync(LoadQuotaSummaryAsync);
        };
        _quotaDebounce.Start();
    }

    private void StopQuotaDebounce()
    {
        var t = _quotaDebounce;
        _quotaDebounce = null;
        t?.Stop();
        t?.Dispose();
    }

    public void Dispose()
    {
        _disposed = true;
        StopQuotaDebounce();
    }

    protected sealed record FilterOption(string Key, string Name);

    protected sealed class PoCjPickerVm
    {
        public string CompositeKey { get; init; } = string.Empty;
        public string CjNo { get; init; } = string.Empty;
        public int RelNo { get; init; }
        public DateTime? CjDtFrom { get; init; }
        public DateTime? CjDtTo { get; init; }
        public string DisplayText { get; init; } = string.Empty;

        public static PoCjPickerVm FromRow(PoCjListRow row) =>
            new()
            {
                CompositeKey = row.CompositeKey,
                CjNo = row.CjNo,
                RelNo = row.RelNo,
                CjDtFrom = row.CjDtFrom,
                CjDtTo = row.CjDtTo,
                DisplayText = $"{row.CjNo} (R{row.RelNo}) · {row.ScheduleCode} · {row.CjDtFrom:dd/MM/yyyy}–{row.CjDtTo:dd/MM/yyyy} · {row.ExpiryState}"
            };
    }
}
