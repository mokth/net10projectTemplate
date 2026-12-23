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
    protected bool QaEnabled;
    protected bool InspectorApproverSeparation = true;
    protected bool InspectorApproverSeparation;
    protected string? StatusMessage;
    protected string? InfoMessage;
    protected QaPolicyDto Policy { get; set; } = QaPolicyService.DefaultPolicy();

    protected bool CanSave => CanEdit && !IsSubmitting && !IsLoading;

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

        Policy = result.Policy;
        QaEnabled = Policy.Enabled;
        InspectorApproverSeparation = Policy.InspectorApproverSeparation;
        InfoMessage = result.InfoMessage;
        IsLoading = false;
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
        var result = await Policies.SaveAsync(new QaPolicySaveCommand
        {
            InspectorApproverSeparation = InspectorApproverSeparation,
            Enabled = QaEnabled,
            IncomingInspectionEnabled = QaEnabled,
            FinalFgInspectionEnabled = QaEnabled,
            LogicalHoldEnabled = QaEnabled,
            PhysicalHoldEnabled = QaEnabled,
            NonGoodEnabled = QaEnabled,
            RowVersion = Policy.RowVersion
        });
        IsSubmitting = false;
        if (!result.Succeeded || result.Policy is null)
        {
            QaEnabled = Policy.Enabled;
            InspectorApproverSeparation = Policy.InspectorApproverSeparation;
            ErrorMessage = result.ErrorMessage;
            return;
        }

        Policy = result.Policy;
        QaEnabled = Policy.Enabled;
        InspectorApproverSeparation = Policy.InspectorApproverSeparation;
        InfoMessage = result.InfoMessage;
        StatusMessage = Policy.Enabled
            ? "Quality settings saved. Quality control is active for this company."
            : "Quality settings saved. Quality control is off (record-only) for this company.";
    }

    protected void OnClose() => Navigation.NavigateTo("/quality/cases");
    protected void DismissStatus() => StatusMessage = null;
    protected void DismissError() => ErrorMessage = null;
}
