using System.Security.Claims;
using ErpWeb.Core.Reporting;
using ErpWeb.UI.Components.Pages;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace ErpWeb.UI.Components.Reporting;

public partial class ReportCentre : PageBase, IAsyncDisposable
{
    [Inject] private ReportLayoutCentreService Layouts { get; set; } = default!;
    [Inject] private AuthenticationStateProvider Authentication { get; set; } = default!;
    [Inject] private IJSRuntime Js { get; set; } = default!;
    [Inject] private ILogger<ReportCentre> Logger { get; set; } = default!;

    protected sealed record ReportTargetOption(string Key, string DisplayName);
    protected sealed record OriginalTemplateOption(int Index, string Label);

    protected List<ReportTargetOption> TargetOptions { get; private set; } = [];
    protected List<OriginalTemplateOption> TemplateOptions { get; private set; } = [];
    protected string? SelectedTargetKey { get; private set; } = ReportLayoutCodec.Invoice;
    protected int SelectedTemplateIndex { get; set; }
    protected string NewReportName { get; set; } = string.Empty;
    protected bool CompanyScope { get; set; }
    protected string? StatusMessage { get; private set; }

    protected ReportLayoutCentreResult? Data { get; private set; }
    protected ReportLayoutVersionSummary? PreviewRow { get; private set; }
    protected string? PreviewUrl { get; private set; }
    protected bool EditedPreview { get; private set; }

    protected ReportLayoutVersionSummary? NativeRow { get; private set; }
    protected Guid NativeLease { get; private set; }
    protected string? NativeReportName { get; private set; }

    protected ReportLayoutVersionSummary? ConfirmRow { get; private set; }
    protected bool ConfirmPopupVisible { get; set; }
    protected string ConfirmPopupTitle => ConfirmRow?.State == "P" ? "Retire Report Version" : "Discard Report Draft";

    private IReadOnlyList<DynamicReportSummaryDto> _dynamicTargets = [];
    private Guid _receipt;
    private IJSObjectReference? _module;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<string, Guid> _operations = new(StringComparer.Ordinal);

    private string ActiveTarget => SelectedTargetKey ?? ReportLayoutCodec.Invoice;

    private ReportDescriptor SelectedDescriptor =>
        ReportRegistry.TryResolveByMenuCode(ActiveTarget, out var descriptor)
            ? descriptor
            : throw new InvalidOperationException("Invalid report type.");

    private string Module =>
        ActiveTarget.StartsWith("D:", StringComparison.Ordinal)
            ? ActiveTarget[2..].Split('/')[0]
            : SelectedDescriptor.Module;

    private string DocType =>
        ActiveTarget.StartsWith("D:", StringComparison.Ordinal)
            ? "D:" + ActiveTarget[2..].Split('/')[1]
            : SelectedDescriptor.DocType;

    protected override Task OnPageInitializedAsync() => WorkAsync(async () =>
    {
        _dynamicTargets = await Layouts.DynamicTargetsAsync(await GetPrincipalAsync(), _lifetime.Token);
        RebuildTargetOptions();
        await LoadCoreAsync();
    });

    private void RebuildTargetOptions()
    {
        var options = new List<ReportTargetOption>();
        foreach (var group in ReportRegistry.All
                     .Where(d => ReportLayoutCodec.Supports(d.Module, d.DocType))
                     .GroupBy(d => d.Module))
        {
            foreach (var descriptor in group)
            {
                options.Add(new ReportTargetOption(descriptor.MenuCode, $"{group.Key} — {descriptor.DisplayName}"));
            }
        }

        foreach (var group in _dynamicTargets.GroupBy(d => d.Module))
        {
            foreach (var report in group)
            {
                options.Add(new ReportTargetOption(
                    $"D:{report.Module}/{report.ReportId}",
                    $"{group.Key} (Dynamic) — {report.ReportName}"));
            }
        }

        TargetOptions = options;
    }

    private async Task<ClaimsPrincipal> GetPrincipalAsync() =>
        (await Authentication.GetAuthenticationStateAsync()).User;

    private async Task WorkAsync(Func<Task> action)
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        ErrorMessage = null;
        StatusMessage = null;
        using var block = BeginBlockingWork("Report Centre is working.");
        try
        {
            await action();
        }
        catch (UnauthorizedAccessException)
        {
            ErrorMessage = "Report Centre or transaction print permission is unavailable.";
        }
        catch (InvalidDataException ex)
        {
            ErrorMessage = ex.Message;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Report Centre operation failed.");
            ErrorMessage = "Unable to complete the operation. Refresh or retry the same operation. Contact support if it persists.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    protected Task RefreshAsync() => WorkAsync(LoadCoreAsync);

    private async Task LoadCoreAsync()
    {
        Data = null;
        TemplateOptions = [];
        ConfirmRow = null;
        ConfirmPopupVisible = false;
        await ResetNativeAsync();
        await ClearPreviewCoreAsync();

        Data = await Layouts.LoadAsync(await GetPrincipalAsync(), Module, DocType, _lifetime.Token);
        TemplateOptions = Data.OriginalTemplates
            .Select((option, index) => new OriginalTemplateOption(index, $"{option.DisplayName} — {option.ScopeLabel}"))
            .ToList();
        SelectedTemplateIndex = Math.Clamp(SelectedTemplateIndex, 0, Math.Max(0, TemplateOptions.Count - 1));
        if (!Data.CanCompany)
        {
            CompanyScope = false;
        }
    }

    protected Task OnTargetChangedAsync(string? selected) => WorkAsync(async () =>
    {
        if (string.IsNullOrWhiteSpace(selected))
        {
            return;
        }

        if (_dynamicTargets.Any(d => $"D:{d.Module}/{d.ReportId}" == selected))
        {
            SelectedTargetKey = selected;
        }
        else if (ReportRegistry.TryResolveByMenuCode(selected, out var descriptor)
                 && ReportLayoutCodec.Supports(descriptor.Module, descriptor.DocType))
        {
            SelectedTargetKey = descriptor.MenuCode;
        }
        else
        {
            return;
        }

        SelectedTemplateIndex = 0;
        NewReportName = string.Empty;
        CompanyScope = false;
        await LoadCoreAsync();
    });

    private Guid Operation(string key)
    {
        if (_operations.TryGetValue(key, out var id))
        {
            return id;
        }

        if (_operations.Count >= 64)
        {
            throw new InvalidOperationException("Too many pending operations. Reopen Report Centre.");
        }

        return _operations[key] = Guid.NewGuid();
    }

    protected Task CreateDraftAsync() => WorkAsync(async () =>
    {
        if (Data is null || !Data.CanManage || SelectedTemplateIndex < 0 || SelectedTemplateIndex >= Data.OriginalTemplates.Count)
        {
            return;
        }

        var original = Data.OriginalTemplates[SelectedTemplateIndex];
        var name = NewReportName.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            ErrorMessage = "New report name is required.";
            return;
        }

        var key = $"copy|{Module}|{DocType}|{original.ReportName}|{original.IsCompanySpecific}|{name}|{CompanyScope}";
        _ = await Layouts.CloneOriginalAsync(
            await GetPrincipalAsync(),
            Module,
            DocType,
            original.ReportName,
            original.IsCompanySpecific,
            name,
            CompanyScope,
            Operation(key),
            _lifetime.Token);
        _operations.Remove(key);
        NewReportName = string.Empty;
        await LoadCoreAsync();
        StatusMessage = "Draft created. Select Design to open DevExpress Report Designer. Original unchanged.";
    });

    protected Task CopyAsync(ReportLayoutVersionSummary row) => WorkAsync(async () =>
    {
        var key = $"copy|{row.VersionId}|{Convert.ToHexString(row.RowVersion)}";
        _ = await Layouts.CloneVersionAsync(
            await GetPrincipalAsync(),
            Module,
            DocType,
            row,
            row.State == "R",
            Operation(key),
            _lifetime.Token);
        _operations.Remove(key);
        await LoadCoreAsync();
        StatusMessage = "New draft created. Select Design to edit it.";
    });

    protected Task PreviewAsync(ReportLayoutVersionSummary row) => WorkAsync(async () =>
    {
        await ClearPreviewCoreAsync();
        var output = await Layouts.PreviewAsync(
            await GetPrincipalAsync(),
            Module,
            DocType,
            row.VersionId,
            row.Scope == "C:",
            _lifetime.Token);
        await ShowPreviewAsync(row, output, edited: false);
    });

    private async Task ShowPreviewAsync(ReportLayoutVersionSummary row, ReportLayoutPreview output, bool edited)
    {
        _module ??= await Js.InvokeAsync<IJSObjectReference>("import", Navigation.Resolve("/js/report-centre.js"));
        PreviewUrl = await _module.InvokeAsync<string>("createPreview", output.PdfBytes);
        _receipt = output.Receipt;
        PreviewRow = row;
        EditedPreview = edited;
    }

    protected Task OpenNativeAsync(ReportLayoutVersionSummary row) => WorkAsync(async () =>
    {
        await ClearPreviewCoreAsync();
        await ResetNativeAsync();
        var launch = await Layouts.OpenNativeAsync(
            await GetPrincipalAsync(),
            Module,
            DocType,
            row.VersionId,
            row.Scope == "C:",
            _lifetime.Token);
        NativeRow = row;
        NativeLease = launch.LeaseId;
        NativeReportName = launch.ReportName;
    });

    protected Task CloseNativeAsync() => WorkAsync(async () =>
    {
        await ResetNativeAsync();
        await LoadCoreAsync();
    });

    private async Task ResetNativeAsync()
    {
        var lease = NativeLease;
        NativeRow = null;
        NativeLease = Guid.Empty;
        NativeReportName = null;
        if (lease != Guid.Empty)
        {
            await Layouts.CloseNativeAsync(await GetPrincipalAsync(), lease, _lifetime.Token);
        }
    }

    protected Task ReviewNativeAsync() => WorkAsync(async () =>
    {
        if (NativeRow is not { } row || NativeLease == Guid.Empty)
        {
            return;
        }

        var output = await Layouts.ReviewNativeAsync(
            await GetPrincipalAsync(),
            Module,
            DocType,
            row.VersionId,
            row.Scope == "C:",
            NativeLease,
            _lifetime.Token);
        NativeRow = null;
        NativeLease = Guid.Empty;
        NativeReportName = null;
        await LoadCoreAsync();
        var latestRow = Data?.Versions.FirstOrDefault(v => v.VersionId == row.VersionId) ?? row;
        await ShowPreviewAsync(latestRow, output, edited: false);
    });

    protected Task SaveDraftAsync() => SaveAsync(publish: false);

    protected Task PublishVersionAsync() => SaveAsync(publish: true);

    private Task SaveAsync(bool publish) => WorkAsync(async () =>
    {
        if (PreviewRow is null || _receipt == Guid.Empty)
        {
            return;
        }

        var key = $"save|{_receipt}|{publish}";
        await Layouts.SaveConfirmedAsync(await GetPrincipalAsync(), _receipt, publish, Operation(key), _lifetime.Token);
        _operations.Remove(key);
        await LoadCoreAsync();
        StatusMessage = publish
            ? "Version published. It will appear in transaction Print selection."
            : "Draft saved.";
    });

    protected Task AssignRowAsync(ReportLayoutVersionSummary row) => AssignAsync(row, row.Scope == "C:");

    protected Task ClearBranchDefaultAsync() => AssignAsync(null, company: false);

    protected Task ClearCompanyDefaultAsync() => AssignAsync(null, company: true);

    private Task AssignAsync(ReportLayoutVersionSummary? row, bool company) => WorkAsync(async () =>
    {
        if (Data is null || !Data.CanAssign)
        {
            return;
        }

        var previous = company ? Data.CompanyDefault : Data.BranchDefault;
        var key = $"default|{Module}|{DocType}|{company}|{row?.VersionId}|{previous?.EventId}";
        await Layouts.AssignDefaultAsync(
            await GetPrincipalAsync(),
            Module,
            DocType,
            company,
            row,
            previous?.EventId,
            Operation(key),
            _lifetime.Token);
        _operations.Remove(key);
        await LoadCoreAsync();
        StatusMessage = row is null ? "Default cleared." : "Default report version assigned.";
    });

    protected void AskChange(ReportLayoutVersionSummary row)
    {
        if (IsBusy)
        {
            return;
        }

        ConfirmRow = row;
        ConfirmPopupVisible = true;
    }

    protected void CancelConfirm()
    {
        if (IsBusy)
        {
            return;
        }

        ConfirmPopupVisible = false;
        ConfirmRow = null;
    }

    protected Task ConfirmChangeAsync() => WorkAsync(async () =>
    {
        if (ConfirmRow is not { } row)
        {
            return;
        }

        var key = $"state|{row.VersionId}|{Convert.ToHexString(row.RowVersion)}|{row.State}";
        await Layouts.ChangeStateAsync(
            await GetPrincipalAsync(),
            Module,
            DocType,
            row,
            row.State == "P",
            Operation(key),
            _lifetime.Token);
        _operations.Remove(key);
        ConfirmPopupVisible = false;
        ConfirmRow = null;
        await LoadCoreAsync();
        StatusMessage = row.State == "P" ? "Version retired." : "Draft discarded.";
    });

    protected Task ClearPreviewAsync() => WorkAsync(ClearPreviewCoreAsync);

    private async Task ClearPreviewCoreAsync()
    {
        var old = PreviewUrl;
        PreviewUrl = null;
        PreviewRow = null;
        _receipt = Guid.Empty;
        EditedPreview = false;
        if (old is not null && _module is not null)
        {
            await _module.InvokeVoidAsync("revokePreview", old);
        }
    }

    protected bool IsPinnedDefault(ReportLayoutVersionSummary row) =>
        Data is not null
        && row.State == "P"
        && (row.VersionId == Data.BranchDefault?.VersionId || row.VersionId == Data.CompanyDefault?.VersionId);

    protected static string GetStateBadgeCss(string state) => state switch
    {
        "P" => "rc-badge--published",
        "D" => "rc-badge--draft",
        _ => "rc-badge--muted"
    };

    protected void DismissError() => ErrorMessage = null;

    protected void DismissStatus() => StatusMessage = null;

    public async ValueTask DisposeAsync()
    {
        try
        {
            await ResetNativeAsync();
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Unable to close report designer session during navigation.");
        }

        await _lifetime.CancelAsync();
        try
        {
            await ClearPreviewCoreAsync();
            if (_module is not null)
            {
                await _module.DisposeAsync();
            }
        }
        catch (JSDisconnectedException)
        {
        }
        finally
        {
            _lifetime.Dispose();
        }
    }
}
