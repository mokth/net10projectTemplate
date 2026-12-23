using DevExpress.Blazor;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Reporting;
using ErpWeb.UI.Components.Pages;
using Microsoft.AspNetCore.Components;

namespace ErpWeb.UI.Components.Reporting;

public partial class DynamicReportAdminPage : PageBase, IAsyncDisposable
{
    [Inject] private IDynamicReportService DynamicReports { get; set; } = default!;

    protected static readonly IReadOnlyList<DynamicReportModuleInfo> ModuleOptions = DynamicReportModules.All;

    protected bool IsLoading { get; private set; } = true;
    protected bool IsSubmitting { get; private set; }
    protected bool HasAccess { get; private set; }
    protected bool EditorOpen { get; private set; }
    protected string? StatusMessage { get; private set; }

    protected IReadOnlyList<DynamicReportDefinitionDto> Definitions { get; private set; } = [];
    protected IReadOnlyList<DynamicReportTemplateOption> AvailableTemplates { get; private set; } = [];
    protected IReadOnlyList<DynamicReportLookupOption> AvailableSourceMenus { get; private set; } = [];
    protected DynamicReportDefinitionDto? SelectedDefinition { get; private set; }
    protected DynamicReportValidationPreview? ValidationPreview { get; private set; }

    protected DynamicReportDraftSaveRequest Form { get; private set; } = new();

    protected bool OnlyShowCurrentModuleMenus { get; set; }
    protected bool ShowAdvancedPolicy { get; private set; }
    protected string? PolicyParseWarning { get; private set; }
    protected IReadOnlyList<DynamicReportSourceGrant> ConfiguredGrants { get; private set; } = [];

    protected string CurrentModuleDisplayName =>
        DynamicReportModules.All.FirstOrDefault(m => string.Equals(m.Module, Form.Module, StringComparison.OrdinalIgnoreCase))?.DisplayName
        ?? Form.Module;

    protected IReadOnlyList<DynamicReportLookupOption> DisplayedSourceMenus
    {
        get
        {
            if (AvailableSourceMenus.Count == 0)
            {
                return [];
            }

            if (OnlyShowCurrentModuleMenus)
            {
                return AvailableSourceMenus
                    .Where(m => MatchesSelectedModule(m.Label, Form.Module))
                    .ToList();
            }

            // Pin the selected module's screens to the top so users see relevant screens first.
            return AvailableSourceMenus
                .OrderByDescending(m => MatchesSelectedModule(m.Label, Form.Module))
                .ThenBy(m => m.Label, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    protected string? GrantMenuCodeToAdd { get; set; }
    protected bool GrantViewPrice { get; set; }
    protected bool GrantViewCost { get; set; }
    protected bool GrantViewProfit { get; set; }
    protected bool GrantRequiresPriceClaim { get; set; }

    protected bool ConfirmVisible { get; set; }
    protected string ConfirmTitle { get; private set; } = string.Empty;
    protected string ConfirmMessage { get; private set; } = string.Empty;
    protected string ConfirmActionText { get; private set; } = "Confirm";
    protected ButtonRenderStyle ConfirmRenderStyle { get; private set; } = ButtonRenderStyle.Primary;
    private Func<Task>? _pendingConfirmedAction;

    protected string EffectiveReportIdFolder =>
        DynamicReportIdentifiers.TryNormalizeReportId(Form.ReportId, out var norm) ? norm : "{ReportId}";

    protected override Task OnPageInitializedAsync() => ReloadAsync();

    protected async Task ReloadAsync()
    {
        IsLoading = true;
        ErrorMessage = null;
        try
        {
            var listResult = await DynamicReports.AdminListAsync();
            if (!listResult.Succeeded || listResult.Data is null)
            {
                HasAccess = listResult.ErrorKind != DynamicReportErrorKind.Forbidden;
                if (!HasAccess)
                {
                    Definitions = [];
                    EditorOpen = false;
                }
                else
                {
                    ErrorMessage = listResult.ErrorMessage ?? "Unable to load dynamic reports.";
                }
                return;
            }

            HasAccess = true;
            Definitions = listResult.Data;

            var menuResult = await DynamicReports.AdminListAvailableSourceMenusAsync();
            if (menuResult.Succeeded && menuResult.Data is not null)
            {
                AvailableSourceMenus = menuResult.Data;
            }
        }
        catch (Exception)
        {
            ErrorMessage = "Unable to load dynamic report definitions.";
        }
        finally
        {
            IsLoading = false;
        }
    }

    protected void StartNewDraft()
    {
        if (IsSubmitting) return;
        ErrorMessage = null;
        StatusMessage = null;
        SelectedDefinition = null;
        ValidationPreview = null;
        AvailableTemplates = [];
        Form = new DynamicReportDraftSaveRequest
        {
            IsNew = true,
            Module = DynamicReportModules.Inventory,
            PolicyJson = "{\n  \"sourceGrants\": []\n}"
        };
        ShowAdvancedPolicy = false;
        OnlyShowCurrentModuleMenus = false;
        GrantMenuCodeToAdd = null;
        GrantViewPrice = false;
        GrantViewCost = false;
        GrantViewProfit = false;
        GrantRequiresPriceClaim = false;
        SyncGrantsFromPolicyJson();
        EditorOpen = true;
    }

    protected async Task SelectDefinitionAsync(DynamicReportDefinitionDto def)
    {
        if (IsSubmitting) return;
        ErrorMessage = null;
        StatusMessage = null;
        ValidationPreview = null;

        var fresh = await DynamicReports.AdminGetAsync(def.ReportId);
        if (!fresh.Succeeded || fresh.Data is null)
        {
            ErrorMessage = fresh.ErrorMessage ?? "Unable to load report definition.";
            return;
        }

        ApplyDefinitionToEditor(fresh.Data);
        EditorOpen = true;
        await RefreshTemplatesAsync();
    }

    protected void CloseEditor()
    {
        if (IsSubmitting) return;
        EditorOpen = false;
        ValidationPreview = null;
    }

    protected void OnReportIdChanged(string? value)
    {
        Form.ReportId = (value ?? string.Empty).Trim().ToUpperInvariant();
    }

    protected void OnModuleChanged(string? value)
    {
        Form.Module = string.IsNullOrWhiteSpace(value) ? DynamicReportModules.Inventory : value;
        if (OnlyShowCurrentModuleMenus && !string.IsNullOrWhiteSpace(GrantMenuCodeToAdd))
        {
            var stillVisible = DisplayedSourceMenus.Any(m => string.Equals(m.Value, GrantMenuCodeToAdd, StringComparison.OrdinalIgnoreCase));
            if (!stillVisible)
            {
                GrantMenuCodeToAdd = null;
            }
        }
    }

    protected void OnOnlyCurrentModuleChanged(bool value)
    {
        OnlyShowCurrentModuleMenus = value;
        if (value && !string.IsNullOrWhiteSpace(GrantMenuCodeToAdd))
        {
            var stillVisible = DisplayedSourceMenus.Any(m => string.Equals(m.Value, GrantMenuCodeToAdd, StringComparison.OrdinalIgnoreCase));
            if (!stillVisible)
            {
                GrantMenuCodeToAdd = null;
            }
        }
    }

    protected void ToggleAdvancedPolicy() => ShowAdvancedPolicy = !ShowAdvancedPolicy;

    protected void OnPolicyJsonChanged(string? value)
    {
        Form.PolicyJson = value ?? string.Empty;
        SyncGrantsFromPolicyJson();
    }

    protected string ResolveMenuLabel(string menuCode)
    {
        var match = AvailableSourceMenus.FirstOrDefault(m => string.Equals(m.Value, menuCode, StringComparison.OrdinalIgnoreCase));
        return match?.Label ?? menuCode;
    }

    protected static string FormatActionLabel(string action) => action.ToUpperInvariant() switch
    {
        PermissionCodes.ViewPrice => "Must allow View Price",
        PermissionCodes.ViewCost => "Must allow View Cost",
        PermissionCodes.ViewProfit => "Must allow View Profit",
        _ => action
    };

    private static bool MatchesSelectedModule(string menuLabel, string module)
    {
        var rootSegment = menuLabel.Split('›', 2)[0].Trim();
        return module switch
        {
            DynamicReportModules.Inventory => rootSegment.StartsWith("Inventory", StringComparison.OrdinalIgnoreCase),
            DynamicReportModules.Sales => rootSegment.StartsWith("Sales", StringComparison.OrdinalIgnoreCase),
            DynamicReportModules.Procurement => rootSegment.StartsWith("Purchase", StringComparison.OrdinalIgnoreCase)
                                                || rootSegment.StartsWith("Procurement", StringComparison.OrdinalIgnoreCase),
            DynamicReportModules.Production => rootSegment.StartsWith("Planning", StringComparison.OrdinalIgnoreCase)
                                               || rootSegment.StartsWith("Production", StringComparison.OrdinalIgnoreCase),
            DynamicReportModules.Qa => rootSegment.StartsWith("Quality", StringComparison.OrdinalIgnoreCase)
                                       || rootSegment.Equals("QA", StringComparison.OrdinalIgnoreCase),
            DynamicReportModules.SubCon => rootSegment.StartsWith("Subcontract", StringComparison.OrdinalIgnoreCase)
                                           || rootSegment.StartsWith("SubCon", StringComparison.OrdinalIgnoreCase),
            DynamicReportModules.Admin => rootSegment.StartsWith("Administration", StringComparison.OrdinalIgnoreCase)
                                          || rootSegment.StartsWith("Admin", StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    private void SyncGrantsFromPolicyJson()
    {
        if (DynamicReportPolicySerializer.TryParse(Form.PolicyJson, requireNonEmptySourceGrants: false, out var parsed, out var errs) && parsed is not null)
        {
            ConfiguredGrants = parsed.SourceGrants;
            PolicyParseWarning = null;
        }
        else
        {
            ConfiguredGrants = [];
            PolicyParseWarning = "Advanced Policy JSON has a formatting error: " + string.Join(" ", errs);
            ShowAdvancedPolicy = true;
        }
    }

    protected async Task RefreshTemplatesAsync()
    {
        if (string.IsNullOrWhiteSpace(Form.ReportId))
        {
            AvailableTemplates = [];
            return;
        }

        var res = await DynamicReports.AdminListTemplatesAsync(Form.ReportId);
        if (res.Succeeded && res.Data is not null)
        {
            AvailableTemplates = res.Data;
        }
        else
        {
            AvailableTemplates = [];
        }
    }

    protected void AddSourceGrantToPolicy()
    {
        if (string.IsNullOrWhiteSpace(GrantMenuCodeToAdd))
        {
            return;
        }

        ErrorMessage = null;
        DynamicReportPolicy policy;
        if (!DynamicReportPolicySerializer.TryParse(Form.PolicyJson, requireNonEmptySourceGrants: false, out var parsed, out var errs) || parsed is null)
        {
            ErrorMessage = "Fix Policy JSON syntax before adding a grant: " + string.Join(" ", errs);
            return;
        }

        policy = parsed;
        var grants = policy.SourceGrants.Where(g => !string.Equals(g.MenuCode, GrantMenuCodeToAdd, StringComparison.OrdinalIgnoreCase)).ToList();
        var actions = new List<string>();
        if (GrantViewPrice) actions.Add(PermissionCodes.ViewPrice);
        if (GrantViewCost) actions.Add(PermissionCodes.ViewCost);
        if (GrantViewProfit) actions.Add(PermissionCodes.ViewProfit);

        grants.Add(new DynamicReportSourceGrant
        {
            MenuCode = GrantMenuCodeToAdd.Trim().ToUpperInvariant(),
            Actions = actions,
            RequiresPriceClaim = GrantRequiresPriceClaim
        });

        var updated = new DynamicReportPolicy
        {
            SourceGrants = grants,
            Columns = policy.Columns,
            Sort = policy.Sort
        };

        Form.PolicyJson = DynamicReportPolicySerializer.Serialize(updated);
        SyncGrantsFromPolicyJson();
        GrantMenuCodeToAdd = null;
        GrantViewPrice = false;
        GrantViewCost = false;
        GrantViewProfit = false;
        GrantRequiresPriceClaim = false;
    }

    protected void RemoveSourceGrant(string menuCode)
    {
        if (IsSubmitting || string.IsNullOrWhiteSpace(menuCode))
        {
            return;
        }

        ErrorMessage = null;
        if (!DynamicReportPolicySerializer.TryParse(Form.PolicyJson, requireNonEmptySourceGrants: false, out var parsed, out var errs) || parsed is null)
        {
            ErrorMessage = "Fix Policy JSON syntax before removing a screen: " + string.Join(" ", errs);
            ShowAdvancedPolicy = true;
            return;
        }

        var updated = new DynamicReportPolicy
        {
            SourceGrants = parsed.SourceGrants
                .Where(g => !string.Equals(g.MenuCode, menuCode, StringComparison.OrdinalIgnoreCase))
                .ToList(),
            Columns = parsed.Columns,
            Sort = parsed.Sort
        };

        Form.PolicyJson = DynamicReportPolicySerializer.Serialize(updated);
        SyncGrantsFromPolicyJson();
    }

    protected async Task SaveDraftAsync()
    {
        if (IsSubmitting) return;

        IsSubmitting = true;
        ErrorMessage = null;
        StatusMessage = null;
        ValidationPreview = null;
        try
        {
            var result = await DynamicReports.SaveDraftAsync(Form);
            if (!result.Succeeded || result.Data is null)
            {
                ErrorMessage = result.ErrorMessage ?? "Unable to save report draft.";
                return;
            }

            ApplyDefinitionToEditor(result.Data);
            StatusMessage = $"Draft '{result.Data.ReportId}' saved (disabled until validated and published).";
            await ReloadAsync();
            await RefreshTemplatesAsync();
        }
        catch (Exception)
        {
            ErrorMessage = "An unexpected error occurred while saving the draft.";
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    protected async Task ValidateDraftAsync()
    {
        if (IsSubmitting || SelectedDefinition is null) return;

        IsSubmitting = true;
        ErrorMessage = null;
        StatusMessage = null;
        try
        {
            var result = await DynamicReports.AdminValidateDraftAsync(SelectedDefinition.ReportId);
            if (!result.Succeeded || result.Data is null)
            {
                ErrorMessage = result.ErrorMessage ?? "Validation failed.";
                return;
            }

            ValidationPreview = result.Data;
            StatusMessage = result.Data.IsValid
                ? "Draft validated cleanly and is ready to publish."
                : "Validation found issues that must be resolved before publishing.";
        }
        catch (Exception)
        {
            ErrorMessage = "Unable to validate draft against the SQL view.";
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    protected void OpenPublishConfirm()
    {
        if (IsSubmitting || SelectedDefinition is null) return;
        ConfirmTitle = $"Publish {SelectedDefinition.ReportId}";
        ConfirmMessage = $"Validate and publish '{SelectedDefinition.ReportName}' ({SelectedDefinition.ReportId})? Once published, authorized users in {SelectedDefinition.Module} can run this report.";
        ConfirmActionText = "Publish";
        ConfirmRenderStyle = ButtonRenderStyle.Success;
        _pendingConfirmedAction = PublishConfirmedAsync;
        ConfirmVisible = true;
    }

    protected void OpenDisableConfirm()
    {
        if (IsSubmitting || SelectedDefinition is null) return;
        ConfirmTitle = $"Disable {SelectedDefinition.ReportId}";
        ConfirmMessage = $"Disable '{SelectedDefinition.ReportName}' ({SelectedDefinition.ReportId})? Operators will immediately lose access to run or print it while the definition is preserved for repair.";
        ConfirmActionText = "Disable";
        ConfirmRenderStyle = ButtonRenderStyle.Warning;
        _pendingConfirmedAction = DisableConfirmedAsync;
        ConfirmVisible = true;
    }

    protected void CancelConfirm()
    {
        if (IsSubmitting) return;
        ConfirmVisible = false;
        _pendingConfirmedAction = null;
    }

    protected async Task ExecuteConfirmedActionAsync()
    {
        if (IsSubmitting || _pendingConfirmedAction is null) return;
        var action = _pendingConfirmedAction;
        IsSubmitting = true;
        ErrorMessage = null;
        StatusMessage = null;
        try
        {
            await action();
        }
        finally
        {
            IsSubmitting = false;
            ConfirmVisible = false;
            _pendingConfirmedAction = null;
        }
    }

    private async Task PublishConfirmedAsync()
    {
        if (SelectedDefinition is null) return;
        var result = await DynamicReports.PublishAsync(SelectedDefinition.ReportId, SelectedDefinition.RowVersion);
        if (!result.Succeeded || result.Data is null)
        {
            ErrorMessage = result.ErrorMessage ?? "Publish failed.";
            var preview = await DynamicReports.AdminValidateDraftAsync(SelectedDefinition.ReportId);
            if (preview.Succeeded)
            {
                ValidationPreview = preview.Data;
            }
            return;
        }

        ApplyDefinitionToEditor(result.Data);
        StatusMessage = $"Report '{result.Data.ReportId}' published and enabled.";
        await ReloadAsync();
    }

    private async Task DisableConfirmedAsync()
    {
        if (SelectedDefinition is null) return;
        var result = await DynamicReports.DisableAsync(SelectedDefinition.ReportId, SelectedDefinition.RowVersion);
        if (!result.Succeeded || result.Data is null)
        {
            ErrorMessage = result.ErrorMessage ?? "Disable failed.";
            return;
        }

        ApplyDefinitionToEditor(result.Data);
        StatusMessage = $"Report '{result.Data.ReportId}' disabled.";
        await ReloadAsync();
    }

    private void ApplyDefinitionToEditor(DynamicReportDefinitionDto def)
    {
        SelectedDefinition = def;
        Form = new DynamicReportDraftSaveRequest
        {
            IsNew = false,
            ReportId = def.ReportId,
            ReportName = def.ReportName,
            Module = def.Module,
            SqlViewName = def.SqlViewName,
            ReportFile = def.ReportFile,
            PolicyJson = def.PolicyJson,
            ExpectedRowVersion = def.RowVersion
        };
        ShowAdvancedPolicy = false;
        SyncGrantsFromPolicyJson();
    }

    protected void DismissError() => ErrorMessage = null;

    protected void DismissStatus() => StatusMessage = null;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
