using ErpWeb.Core.Menus;
using ErpWeb.Core.Quality;
using ErpWeb.Core.Security;
using ErpWeb.UI.Components.Pages;
using Microsoft.AspNetCore.Components;

namespace ErpWeb.UI.Quality;

public partial class QaSettings : PageBase
{
    [Inject] private IQaPolicyService Policies { get; set; } = default!;
    [Inject] private IAccessRightService AccessRights { get; set; } = default!;

    protected bool IsLoading = true;
    protected bool IsSubmitting;
    protected bool CanEdit;
    protected bool HelpVisible;
    protected bool IncomingInspectionEnabled;
    protected bool FinalFgInspectionEnabled;
    protected bool NonGoodEnabled;
    protected bool LogicalHoldEnabled;
    protected bool PhysicalHoldEnabled;
    protected bool InspectorApproverSeparation;
    protected string? StatusMessage;
    protected string? InfoMessage;
    protected QaPolicyDto Policy { get; set; } = QaPolicyService.DefaultPolicy();

    protected bool CanSave => CanEdit && !IsSubmitting && !IsLoading;

    protected int DraftActiveGateCount =>
        (IncomingInspectionEnabled ? 1 : 0)
        + (FinalFgInspectionEnabled ? 1 : 0)
        + (NonGoodEnabled ? 1 : 0)
        + (LogicalHoldEnabled ? 1 : 0)
        + (PhysicalHoldEnabled ? 1 : 0);

    protected bool AllGatesEnabled
    {
        get => DraftActiveGateCount == 5;
        set => OnToggleAllGates(value);
    }

    protected string DraftActiveSummary => DraftActiveGateCount switch
    {
        0 => "Off",
        5 => "All 5 on",
        _ => $"{DraftActiveGateCount} of 5 on"
    };

    protected string ActiveGateSummaryChip => Policy.ActiveGateCount switch
    {
        0 => "Record-only (all off)",
        5 => "QA active · All 5 enabled",
        _ => $"QA active · {Policy.ActiveGateCount} of 5 enabled"
    };

    protected override async Task OnPageInitializedAsync()
    {
        CanEdit = await AccessRights.CanAsync(MenuCodes.QualitySettings, PermissionCodes.Edit);
        var result = await Policies.GetAsync();
        if (!result.Succeeded || result.Policy is null)
        {
            ErrorMessage = result.ErrorMessage ?? "Unable to load quality settings.";
            IsLoading = false;
            return;
        }

        ApplyPolicy(result.Policy);
        InfoMessage = result.InfoMessage;
        IsLoading = false;
    }

    protected void OnToggleAllGates(bool enabled)
    {
        IncomingInspectionEnabled = enabled;
        FinalFgInspectionEnabled = enabled;
        NonGoodEnabled = enabled;
        LogicalHoldEnabled = enabled;
        PhysicalHoldEnabled = enabled;
    }

    protected async Task OnSaveAsync()
    {
        if (!CanSave)
        {
            return;
        }

        IsSubmitting = true;
        ErrorMessage = null;
        StatusMessage = null;
        var anyEnabled = DraftActiveGateCount > 0;
        var result = await Policies.SaveAsync(new QaPolicySaveCommand
        {
            InspectorApproverSeparation = InspectorApproverSeparation,
            Enabled = anyEnabled,
            IncomingInspectionEnabled = IncomingInspectionEnabled,
            FinalFgInspectionEnabled = FinalFgInspectionEnabled,
            LogicalHoldEnabled = LogicalHoldEnabled,
            PhysicalHoldEnabled = PhysicalHoldEnabled,
            NonGoodEnabled = NonGoodEnabled,
            RowVersion = Policy.RowVersion
        });
        IsSubmitting = false;
        if (!result.Succeeded || result.Policy is null)
        {
            ApplyPolicy(Policy);
            ErrorMessage = result.ErrorMessage;
            return;
        }

        ApplyPolicy(result.Policy);
        InfoMessage = result.InfoMessage;
        var activeLabels = Policy.ActiveGateLabels();
        StatusMessage = activeLabels.Count > 0
            ? $"Quality settings saved. Active controls: {string.Join(", ", activeLabels)}."
            : "Quality settings saved. Quality control is off (record-only) for this company.";
    }

    private void ApplyPolicy(QaPolicyDto policy)
    {
        Policy = policy;
        IncomingInspectionEnabled = policy.IncomingInspectionEnabled;
        FinalFgInspectionEnabled = policy.FinalFgInspectionEnabled;
        NonGoodEnabled = policy.NonGoodEnabled;
        LogicalHoldEnabled = policy.LogicalHoldEnabled;
        PhysicalHoldEnabled = policy.PhysicalHoldEnabled;
        InspectorApproverSeparation = policy.InspectorApproverSeparation;
    }

    protected void OnClose() => Navigation.NavigateTo("/quality/cases");
    protected void DismissStatus() => StatusMessage = null;
    protected void DismissError() => ErrorMessage = null;
}
