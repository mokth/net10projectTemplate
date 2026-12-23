using ErpWeb.Extensions.Abstractions;
using ErpWeb.UI.Components.Pages;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;

namespace ErpWeb.UI.Admin;

public partial class AdminExtensions : PageBase
{
    [Inject] IExtensionAdministrationService Administration { get; set; } = default!;
    [Inject] ILogger<AdminExtensions> Logger { get; set; } = default!;

    protected bool Loading = true, IsSubmitting, ConfirmationVisible, SettingVisible;
    protected string? StatusMessage, ConfirmationMessage, EditorError;
    protected ExtensionAdminAccess Access = ExtensionAdminAccess.Denied;
    protected ExtensionManagementView? View;
    protected ExtensionSettingState? EditingSetting;
    protected ExtensionPackagePolicy? EditingPackage;
    protected SettingEditor Editor = new();
    Func<Task>? PendingAction;

    protected sealed record ScopeOption(ExtensionPolicyScope Value, string Text);
    protected static readonly ScopeOption[] ScopeOptions =
        [new(ExtensionPolicyScope.CurrentBranch, "Current branch"), new(ExtensionPolicyScope.Company, "All branches in this company")];
    protected sealed class SettingEditor
    {
        public ExtensionPolicyScope Scope { get; set; } = ExtensionPolicyScope.CurrentBranch;
        public string Text { get; set; } = "";
        public bool Flag { get; set; }
        public string? RowVersion { get; set; }
    }

    protected override Task OnPageInitializedAsync() => ReloadAsync();

    protected async Task ReloadAsync()
    {
        Loading = true;
        Health = null; HealthError = null;
        ErrorMessage = null;
        View = null;
        try
        {
            Access = await Administration.GetAccessAsync(); // Guard before any metadata load.
            if (Access.Allowed)
            {
                View = await Administration.GetViewAsync();
                await LoadPageBindingsAsync();
            }
        }
        catch (Exception ex) { ErrorMessage = Message(ex); }
        finally { Loading = false; }
    }

    protected void ConfirmPackage(ExtensionPackagePolicy package)
    {
        var approve = package.PackageStatus != "APPROVED";
        Queue($"{(approve ? "Approve" : "Disable")} {package.Installed.ExtensionId} for this host database? Package approval affects every company using this package in the database.",
            () => Administration.SetPackageApprovalAsync(package.Installed.ExtensionId, approve, package.PackageRowVersion));
    }

    protected void ConfirmActivation(ExtensionPackagePolicy package, ExtensionPolicyScope scope)
    {
        var stored = scope == ExtensionPolicyScope.Company ? package.Company : package.Branch;
        var enabled = stored?.IsEnabled != true;
        var target = scope == ExtensionPolicyScope.Company ? $"company {View!.Policy.CompanyCode}" : $"branch {View!.Policy.BranchCode}";
        Queue($"{(enabled ? "Enable" : "Deny")} {package.Installed.ExtensionId} for {target}? An explicit branch policy takes precedence over the company policy.",
            () => Administration.SetActivationAsync(package.Installed.ExtensionId, scope, enabled, stored?.RowVersion));
    }

    protected void ConfirmInheritance(ExtensionPackagePolicy package)
    {
        if (package.Branch is null) return;
        Queue($"Remove the explicit policy for branch {View!.Policy.BranchCode} and use this company's activation policy?",
            () => Administration.ResetBranchActivationAsync(package.Installed.ExtensionId, package.Branch.RowVersion));
    }

    void Queue(string message, Func<Task> action)
    {
        if (IsSubmitting) return;
        ConfirmationMessage = message;
        PendingAction = action;
        ConfirmationVisible = true;
    }
    protected void CancelConfirmation() { if (!IsSubmitting) { ConfirmationVisible = false; PendingAction = null; } }

    protected async Task ApplyConfirmationAsync()
    {
        if (IsSubmitting || PendingAction is null) return;
        var action = PendingAction;
        IsSubmitting = true;
        ErrorMessage = StatusMessage = null;
        try
        {
            await VerifyCurrentScopeAsync();
            await action();
            StatusMessage = "Extension policy saved. New protected policy reads use the updated state.";
        }
        catch (Exception ex) { ErrorMessage = Message(ex); }
        finally { IsSubmitting = false; ConfirmationVisible = false; PendingAction = null; }
        if (ErrorMessage is null) await ReloadAsync();
    }

    protected void OpenSetting(ExtensionPackagePolicy package, ExtensionSettingState setting)
    {
        if (IsSubmitting) return;
        EditingPackage = package;
        EditingSetting = setting;
        Editor = new();
        EditorError = null;
        ChangeEditorScope(ExtensionPolicyScope.CurrentBranch);
        SettingVisible = true;
    }

    protected void ChangeEditorScope(ExtensionPolicyScope scope)
    {
        Editor.Scope = scope;
        var stored = scope == ExtensionPolicyScope.Company ? EditingSetting?.Company : EditingSetting?.Branch;
        Editor.RowVersion = stored?.RowVersion;
        EditorError = null;
        Editor.Text = stored?.Value ?? (scope == ExtensionPolicyScope.CurrentBranch ? EditingSetting?.Company?.Value : null)
            ?? EditingSetting?.Definition.DefaultValue ?? "";
        Editor.Flag = Editor.Text == "true";
    }
    protected void CloseSetting() { if (!IsSubmitting) SettingVisible = false; }
    protected Task SaveSettingAsync() => PersistSettingAsync(false);
    protected Task ResetSettingAsync() => PersistSettingAsync(true);

    async Task PersistSettingAsync(bool reset)
    {
        if (IsSubmitting || EditingSetting is null || EditingPackage is null) return;
        IsSubmitting = true;
        EditorError = null;
        try
        {
            await VerifyCurrentScopeAsync();
            var id = EditingPackage.Installed.ExtensionId;
            var key = EditingSetting.Definition.Key;
            if (reset)
            {
                if (Editor.RowVersion is null) return;
                await Administration.ResetSettingAsync(id, Editor.Scope, key, Editor.RowVersion);
            }
            else
            {
                var value = EditingSetting.Definition.Kind == ExtensionSettingKind.Boolean ? (Editor.Flag ? "true" : "false") : Editor.Text;
                await Administration.SetSettingAsync(id, Editor.Scope, key, value, Editor.RowVersion);
            }
            SettingVisible = false;
            StatusMessage = reset ? "Setting override removed." : "Setting override saved.";
            await ReloadAsync();
        }
        catch (Exception ex) { EditorError = Message(ex); }
        finally { IsSubmitting = false; }
    }

    async Task VerifyCurrentScopeAsync()
    {
        var current = await Administration.GetAccessAsync();
        if (!current.Allowed || View is null || current.CompanyCode != View.Policy.CompanyCode || current.BranchCode != View.Policy.BranchCode)
            throw new UnauthorizedAccessException("Your access, company or branch changed. Refresh the page before making changes.");
    }

    string Message(Exception ex)
    {
        Logger.LogWarning(ex, "Extension administration operation failed");
        return ex is UnauthorizedAccessException or ExtensionConcurrencyException or ExtensionPolicyUnavailableException or ExtensionAdministrationException
            ? ex.Message
            : "Extension metadata is unavailable or the change could not be saved. Contact the deployment administrator, then refresh and retry.";
    }

    protected static string DisplayValue(ExtensionSettingState setting) => setting.Definition.Kind == ExtensionSettingKind.Boolean
        ? setting.EffectiveValue == "true" ? "Yes" : "No" : string.IsNullOrEmpty(setting.EffectiveValue) ? "Not set" : setting.EffectiveValue;
}
