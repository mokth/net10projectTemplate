using ErpWeb.Extensions.Abstractions;

namespace ErpWeb.UI.Admin;

public partial class AdminExtensions
{
    protected bool RuleVisible;
    protected string? RuleError;
    protected ExtensionRuleDefinition? EditingRule;
    protected ExtensionPackagePolicy? RulePackage;
    protected RuleBindingEditor RuleEditor = new();
    protected sealed class RuleBindingEditor
    {
        public ExtensionPolicyScope Scope { get; set; } = ExtensionPolicyScope.CurrentBranch;
        public bool Enabled { get; set; }
        public bool Mandatory { get; set; } = true;
        public int? Priority { get; set; }
        public string? RowVersion { get; set; }
    }
    ExtensionRuleBindingState? StoredRule(string extensionId, string ruleId, ExtensionPolicyScope scope)
        => View?.Policy.RuleBindings.SingleOrDefault(x => x.ExtensionId == extensionId && x.RuleId == ruleId
            && x.BranchScope == (scope == ExtensionPolicyScope.Company ? "*" : View.Policy.BranchCode));
    protected string RuleStatus(ExtensionPackagePolicy package, ExtensionRuleDefinition rule)
    {
        var row = StoredRule(package.Installed.ExtensionId, rule.RuleId, ExtensionPolicyScope.CurrentBranch)
            ?? StoredRule(package.Installed.ExtensionId, rule.RuleId, ExtensionPolicyScope.Company);
        return row is null || !row.IsEnabled ? "Disabled" : row.BehaviorVersion != rule.BehaviorVersion
            ? "Behavior version requires review" : !package.IsEnabled ? "Package approval or activation required" : "Enabled";
    }
    protected void OpenRule(ExtensionPackagePolicy package, ExtensionRuleDefinition rule)
    {
        if (IsSubmitting) return;
        RulePackage = package; EditingRule = rule; RuleEditor = new(); RuleError = null;
        ChangeRuleScope(ExtensionPolicyScope.CurrentBranch); RuleVisible = true;
    }
    protected void ChangeRuleScope(ExtensionPolicyScope scope)
    {
        RuleEditor.Scope = scope; RuleError = null;
        var row = StoredRule(RulePackage!.Installed.ExtensionId, EditingRule!.RuleId, scope);
        RuleEditor.Enabled = row?.IsEnabled ?? false; RuleEditor.Mandatory = row?.IsMandatory ?? true;
        RuleEditor.Priority = row?.PriorityOverride; RuleEditor.RowVersion = row?.RowVersion;
    }
    protected void CloseRule() { if (!IsSubmitting) RuleVisible = false; }
    protected Task SaveRuleAsync() => PersistRuleAsync(false);
    protected Task ResetRuleAsync() => PersistRuleAsync(true);
    async Task PersistRuleAsync(bool reset)
    {
        if (IsSubmitting || EditingRule is null || RulePackage is null) return;
        IsSubmitting = true; RuleError = null;
        try
        {
            await VerifyCurrentScopeAsync();
            if (reset)
            {
                if (RuleEditor.RowVersion is null) return;
                await Administration.ResetRuleBindingAsync(RulePackage.Installed.ExtensionId, RuleEditor.Scope, EditingRule.RuleId, RuleEditor.RowVersion);
            }
            else await Administration.SetRuleBindingAsync(RulePackage.Installed.ExtensionId, RuleEditor.Scope, EditingRule.RuleId,
                RuleEditor.Enabled, RuleEditor.Mandatory, RuleEditor.Priority, RuleEditor.RowVersion);
            RuleVisible = false; StatusMessage = reset ? "Rule binding reset." : "Rule binding saved.";
            await ReloadAsync();
        }
        catch (Exception ex) { RuleError = Message(ex); }
        finally { IsSubmitting = false; }
    }
}
