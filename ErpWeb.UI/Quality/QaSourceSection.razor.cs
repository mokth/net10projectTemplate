using ErpWeb.Core.Menus;
using ErpWeb.Core.Quality;
using ErpWeb.Core.Security;
using Microsoft.AspNetCore.Components;

namespace ErpWeb.UI.Quality;

public partial class QaSourceSection : ComponentBase
{
    [Inject] private IQaCaseService Cases { get; set; } = default!;
    [Inject] private IQaPolicyService Policies { get; set; } = default!;
    [Inject] private IAccessRightService AccessRights { get; set; } = default!;

    [Parameter] public string SourceType { get; set; } = string.Empty;
    [Parameter] public string? SecondarySourceType { get; set; }
    [Parameter] public IReadOnlyList<string>? TraceabilitySourceTypes { get; set; }
    [Parameter] public string PrimarySourceLabel { get; set; } = "Good output";
    [Parameter] public string SecondarySourceLabel { get; set; } = "Non-good output";
    [Parameter] public long? SourceHeaderId { get; set; }
    [Parameter] public IReadOnlyList<long>? LotIds { get; set; }
    [Parameter] public string? SourceDocNo { get; set; }
    [Parameter] public string ReturnUrl { get; set; } = "/quality/cases";
    [Parameter] public bool CanRequestQa { get; set; }
    [Parameter] public string? IneligibleHint { get; set; }
    [Parameter] public bool ShowIneligibleHintOnlyWhenEmpty { get; set; }
    [Parameter] public string? EligibleCue { get; set; }
    [Parameter] public string CardCssClass { get; set; } = "mr-card";
    [Parameter] public EventCallback<QaOutcomeDisplay?> OnOutcomeChanged { get; set; }
    [Parameter] public EventCallback<string> OnStatusMessage { get; set; }

    private bool _permissionsLoaded;
    private bool _canAccessQa;
    private bool _canAddAndSubmitQa;
    private bool _schemaInstalled;
    private string? _lastLoadKey;

    protected bool IsLoading;
    protected bool RequestPopupVisible;
    protected string? ErrorText;
    protected List<QaCaseListRow> LinkedCases { get; set; } = [];
    public QaOutcomeDisplay? CurrentOutcome { get; private set; }

    protected bool ShowRequestButton => _canAccessQa && _schemaInstalled && _canAddAndSubmitQa && CanRequestQa;
    protected bool ShowSourceTypeColumn =>
        !string.IsNullOrWhiteSpace(SecondarySourceType)
        || (TraceabilitySourceTypes is { Count: > 1 });
    protected string SectionCssClass => string.IsNullOrWhiteSpace(CardCssClass) ? "qa-src-card" : $"{CardCssClass} qa-src-card";

    protected bool ShouldRenderSection =>
        _canAccessQa
        && _schemaInstalled
        && (ShowRequestButton
            || LinkedCases.Count > 0
            || !string.IsNullOrWhiteSpace(IneligibleHint));

    protected bool HasDefectiveFinalizedCase =>
        LinkedCases.Any(c =>
            (string.Equals(c.Status, QaCaseStatuses.Approved, StringComparison.OrdinalIgnoreCase)
             || string.Equals(c.Status, QaCaseStatuses.Closed, StringComparison.OrdinalIgnoreCase))
            && (c.RejectedQty + c.ReworkQty + c.HoldQty) > 0m);

    protected override async Task OnParametersSetAsync()
    {
        if (!_permissionsLoaded)
        {
            _canAccessQa = await AccessRights.CanAsync(MenuCodes.QualityWorkbench, PermissionCodes.Access);
            if (_canAccessQa)
            {
                var policyResult = await Policies.GetAsync();
                _schemaInstalled = policyResult.Succeeded
                    && !string.Equals(policyResult.InfoMessage, QaReadinessMessages.NotInstalled, StringComparison.Ordinal);

                if (_schemaInstalled)
                {
                    var canAdd = await AccessRights.CanAsync(MenuCodes.QualityWorkbench, PermissionCodes.Add);
                    var canSubmit = await AccessRights.CanAsync(MenuCodes.QualityWorkbench, PermissionCodes.Submit);
                    _canAddAndSubmitQa = canAdd && canSubmit;
                }
            }

            _permissionsLoaded = true;
        }

        if (!_canAccessQa || !_schemaInstalled)
        {
            return;
        }

        var lotKey = LotIds is { Count: > 0 }
            ? string.Join(",", LotIds.Where(x => x > 0).Distinct().OrderBy(x => x))
            : string.Empty;
        var loadKey = $"{SourceType}|{SecondarySourceType}|{SourceHeaderId}|{lotKey}";
        if (string.Equals(loadKey, _lastLoadKey, StringComparison.Ordinal))
        {
            return;
        }

        _lastLoadKey = loadKey;
        await LoadLinkedCasesAsync();
    }

    public async Task RefreshAsync()
    {
        if (!_canAccessQa || !_schemaInstalled)
        {
            return;
        }

        await LoadLinkedCasesAsync();
        await InvokeAsync(StateHasChanged);
    }

    public Task OpenRequestPopupAsync()
    {
        if (ShowRequestButton)
        {
            RequestPopupVisible = true;
            StateHasChanged();
        }

        return Task.CompletedTask;
    }

    private async Task LoadLinkedCasesAsync()
    {
        ErrorText = null;
        var hasLots = LotIds is { Count: > 0 } && LotIds.Any(x => x > 0);
        var hasHeader = SourceHeaderId is > 0;
        if (!hasLots && !hasHeader)
        {
            LinkedCases = [];
            await UpdateOutcomeAsync();
            return;
        }

        IsLoading = true;
        try
        {
            QaResult result;
            if (hasLots)
            {
                result = await Cases.ListByLotsAsync(SourceType, LotIds!);
            }
            else if (TraceabilitySourceTypes is { Count: > 0 })
            {
                result = await Cases.ListBySourcesAsync(TraceabilitySourceTypes, SourceHeaderId!.Value);
            }
            else if (!string.IsNullOrWhiteSpace(SecondarySourceType))
            {
                result = await Cases.ListBySourcesAsync([SourceType, SecondarySourceType], SourceHeaderId!.Value);
            }
            else
            {
                result = await Cases.ListBySourceAsync(SourceType, SourceHeaderId!.Value);
            }

            if (!result.Succeeded)
            {
                ErrorText = result.ErrorMessage;
                LinkedCases = [];
            }
            else
            {
                LinkedCases = result.ListPage?.Rows.ToList() ?? [];
            }

            await UpdateOutcomeAsync();
        }
        finally
        {
            IsLoading = false;
        }
    }

    private async Task UpdateOutcomeAsync()
    {
        var next = QaOutcomeDisplayHelper.SummarizeCases(LinkedCases);
        CurrentOutcome = next;
        if (OnOutcomeChanged.HasDelegate)
        {
            await OnOutcomeChanged.InvokeAsync(next);
        }
    }

    protected async Task HandleCaseCreatedAsync(QaCaseDto created)
    {
        await LoadLinkedCasesAsync();
        if (OnStatusMessage.HasDelegate)
        {
            await OnStatusMessage.InvokeAsync($"QA request {created.CaseNo} created and queued for inspection.");
        }
    }

    protected string BuildOpenHref(string caseNo)
    {
        var href = $"/quality/cases/view/{caseNo}";
        if (!string.IsNullOrWhiteSpace(ReturnUrl))
        {
            href += $"?returnUrl={Uri.EscapeDataString(ReturnUrl)}";
        }

        return href;
    }

    protected static string FormatDispositions(QaCaseListRow row)
    {
        var parts = new List<string>();
        if (row.AcceptedQty > 0m) parts.Add($"Acc {row.AcceptedQty:0.####}");
        if (row.RejectedQty > 0m) parts.Add($"Rej {row.RejectedQty:0.####}");
        if (row.ReworkQty > 0m) parts.Add($"Rew {row.ReworkQty:0.####}");
        if (row.HoldQty > 0m) parts.Add($"Hold {row.HoldQty:0.####}");
        return parts.Count == 0 ? "—" : string.Join(" · ", parts);
    }

    protected static string TruncateNote(string note)
    {
        var trimmed = note.Trim();
        return trimmed.Length <= 60 ? trimmed : trimmed[..60] + "…";
    }
}
