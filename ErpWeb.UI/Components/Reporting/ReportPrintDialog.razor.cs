using System.Globalization;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Reporting;
using ErpWeb.Core.Services;
using ErpWeb.UI.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace ErpWeb.UI.Components.Reporting;

public partial class ReportPrintDialog : ComponentBase
{
    [Inject] private IReportCatalogService ReportCatalog { get; set; } = default!;
    [Inject] private ITenantScopeContext TenantScope { get; set; } = default!;
    [Inject] private IAccessRightService AccessRights { get; set; } = default!;
    [Inject] private AppNavigation Navigation { get; set; } = default!;
    [Inject] private IJSRuntime JsRuntime { get; set; } = default!;
    [Inject] private AuthenticationStateProvider Authentication { get; set; } = default!;
    [Inject] private ReportLayoutCentreService Layouts { get; set; } = default!;
    [Inject] private ILogger<ReportPrintDialog> Logger { get; set; } = default!;

    /// <summary>
    /// Optional callback invoked when no report template is configured or print cannot proceed,
    /// allowing the parent listing page to display a standard toast/status banner without opening an empty modal.
    /// </summary>
    [Parameter] public EventCallback<string> OnNotification { get; set; }

    protected bool Visible;
    protected bool IsLoading;
    protected bool IsSubmitting;
    protected string? DialogError;
    protected List<ReportOptionDto> AvailableReports { get; private set; } = [];
    protected ReportOptionDto? SelectedReport { get; private set; }

    private ReportPrintRequest? _request;

    protected string PopupTitle => _request is not null && ReportRegistry.TryResolve(_request.Module, _request.DocType, out var desc)
        ? $"Print {desc.DisplayName}"
        : "Print Report";

    protected string? DocumentSummary
    {
        get
        {
            if (_request is null)
            {
                return null;
            }

            if (!string.IsNullOrWhiteSpace(_request.DisplayLabel))
            {
                return _request.DisplayLabel;
            }

            return _request.Revision.HasValue
                ? $"{_request.DocumentNo} (Rev {_request.Revision.Value})"
                : _request.DocumentNo;
        }
    }

    protected bool CanExecutePrint => !IsLoading && !IsSubmitting && SelectedReport is not null;

    /// <summary>
    /// Loads available Standard + logged-in Company reports for the requested transaction.
    /// If 0 reports are found, notifies the parent with a friendly message and does not open an empty dialog.
    /// If 1 or more reports are found, opens the Print Selection Dialog.
    /// </summary>
    public async Task OpenAsync(ReportPrintRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        DialogError = null;
        AvailableReports = [];
        SelectedReport = null;
        _request = request;

        // Enforce RBAC Print check before showing templates.
        if (!await AccessRights.CanAccessAsync(request.MenuCode)
            || !await AccessRights.CanAsync(request.MenuCode, PermissionCodes.Print))
        {
            await NotifyAsync("You do not have Print permission for this transaction.");
            return;
        }

        var scope = TenantScope.TryCompanyScope();
        if (scope is null)
        {
            await NotifyAsync("Unable to resolve your active company scope. Please sign in again.");
            return;
        }

        IsLoading = true;
        try
        {
            var reports = await ReportCatalog.GetAvailableReportsAsync(
                request.Module,
                request.DocType,
                scope.CompanyCode);

            try
            {
                var principal = (await Authentication.GetAuthenticationStateAsync()).User;
                reports.AddRange(await Layouts.PublishedOptionsAsync(principal, request.Module, request.DocType));
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Saved report versions unavailable.");
                DialogError = "Saved report versions are unavailable. Original reports are still available.";
            }

            if (reports.Count == 0)
            {
                Visible = false;
                await NotifyAsync("No report template configured for this transaction.");
                return;
            }

            AvailableReports = reports;
            SelectedReport = reports.FirstOrDefault(x => x.IsDefault) ?? reports[0];
            Visible = true;
        }
        finally
        {
            IsLoading = false;
            StateHasChanged();
        }
    }

    protected bool IsSelected(ReportOptionDto option) =>
        SelectedReport is not null
        && (option.LayoutVersionId.HasValue || SelectedReport.LayoutVersionId.HasValue
            ? option.LayoutVersionId == SelectedReport.LayoutVersionId
            : string.Equals(SelectedReport.ReportName, option.ReportName, StringComparison.OrdinalIgnoreCase)
              && SelectedReport.IsCompanySpecific == option.IsCompanySpecific);

    protected void SelectOption(ReportOptionDto option)
    {
        SelectedReport = option;
        DialogError = null;
    }

    protected void Close()
    {
        if (IsSubmitting)
        {
            return;
        }

        Visible = false;
        DialogError = null;
    }

    protected Task PrintPreviewAsync() => OpenReportAsync("print");

    protected Task DownloadPdfAsync() => OpenReportAsync("pdf");

    private async Task OpenReportAsync(string mode)
    {
        if (IsSubmitting || _request is null || SelectedReport is null)
        {
            return;
        }

        IsSubmitting = true;
        DialogError = null;
        try
        {
            var url = BuildPrintUrl(_request, SelectedReport, mode);
            var resolvedUrl = Navigation.Resolve(url);
            await JsRuntime.InvokeVoidAsync("open", resolvedUrl, "_blank", "noopener,noreferrer");
            Visible = false;
        }
        catch (Exception ex)
        {
            DialogError = $"Unable to open report window: {ex.Message}";
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    internal static string BuildPrintUrl(ReportPrintRequest request, ReportOptionDto option, string mode)
    {
        var query = new List<string>
        {
            $"mode={Uri.EscapeDataString(mode)}"
        };
        if (option.LayoutVersionId is Guid version)
            query.Add($"versionId={version:D}");
        else
        {
            query.Insert(0, $"report={Uri.EscapeDataString(option.ReportName)}");
            query.Insert(1, $"companySpecific={(option.IsCompanySpecific ? "true" : "false")}");
        }

        if (!string.IsNullOrWhiteSpace(request.DocumentNo))
        {
            query.Add($"docNo={Uri.EscapeDataString(request.DocumentNo)}");
        }

        if (request.Revision.HasValue)
        {
            query.Add($"rev={request.Revision.Value.ToString(CultureInfo.InvariantCulture)}");
        }

        if (request.RecordId.HasValue && (!option.LayoutVersionId.HasValue || (ReportRegistry.TryResolve(option.Module,option.DocType,out var descriptor) && ReportLayoutPrintService.RequiresRecordId(descriptor))))
        {
            query.Add($"id={request.RecordId.Value.ToString(CultureInfo.InvariantCulture)}");
        }

        return $"/reporting/print/{Uri.EscapeDataString(option.Module)}/{Uri.EscapeDataString(option.DocType)}?{string.Join("&", query)}";
    }

    private async Task NotifyAsync(string message)
    {
        if (OnNotification.HasDelegate)
        {
            await OnNotification.InvokeAsync(message);
        }
        else
        {
            DialogError = message;
            Visible = true;
        }
    }
}

