using ErpWeb.Extensions.Abstractions;
using ErpWeb.Model.Entities.Extensions;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Extensions.Host;

public sealed partial class ExtensionAdministrationService
{
    public Task SetRuleBindingAsync(string extensionId, ExtensionPolicyScope scope, string ruleId,
        bool enabled, bool mandatory, int? priorityOverride, string? expectedRowVersion, CancellationToken cancellationToken = default)
        => ChangeRuleAsync(extensionId, scope, ruleId, enabled, mandatory, priorityOverride, expectedRowVersion, false, cancellationToken);

    public Task ResetRuleBindingAsync(string extensionId, ExtensionPolicyScope scope, string ruleId,
        string expectedRowVersion, CancellationToken cancellationToken = default)
        => ChangeRuleAsync(extensionId, scope, ruleId, false, false, null, expectedRowVersion, true, cancellationToken);

    Task ChangeRuleAsync(string extensionId, ExtensionPolicyScope scope, string ruleId, bool enabled,
        bool mandatory, int? priorityOverride, string? expectedRowVersion, bool reset, CancellationToken cancellationToken)
        => MutateAsync(extensionId, false, reset ? "RESET_RULE" : "SET_RULE", async (db, identity, installed) =>
        {
            var definition = installed.Rules.SingleOrDefault(x => x.RuleId == ruleId)
                ?? throw new ExtensionAdministrationException("This rule is not declared by the trusted release.");
            if (priorityOverride is < -10000 or > 10000) throw new ExtensionAdministrationException("Rule priority must be between -10000 and 10000.");
            if (enabled) await RequireApprovedAsync(db, installed, cancellationToken);
            else await RequireRegisteredAsync(db, installed, cancellationToken);
            var branch = Branch(identity, scope);
            var row = await db.AdCompanyRuleBindings.SingleOrDefaultAsync(x => x.CompanyCode == identity.Scope.CompanyCode
                && x.BranchScope == branch && x.ExtensionId == extensionId && x.RuleId == ruleId, cancellationToken);
            CheckVersion(row?.RowVersion, expectedRowVersion);
            var before = row is null ? null : new { row.RuleId, row.DocumentKind, row.BehaviorVersion, row.IsEnabled, row.IsMandatory, row.PriorityOverride };
            if (reset)
            {
                if (row is null) throw new ExtensionConcurrencyException();
                db.AdCompanyRuleBindings.Remove(row);
                return new(before, new { RuleId = ruleId, Inherit = true }, branch);
            }
            if (row is null)
            {
                row = new() { CompanyCode = identity.Scope.CompanyCode, BranchScope = branch, ExtensionId = extensionId, RuleId = ruleId };
                db.AdCompanyRuleBindings.Add(row);
            }
            row.DocumentKind = ExtensionValidationDispatcher.Code(definition.DocumentKind);
            row.BehaviorVersion = definition.BehaviorVersion;
            row.IsEnabled = enabled; row.IsMandatory = mandatory; row.PriorityOverride = priorityOverride;
            return new(before, new { row.RuleId, row.DocumentKind, row.BehaviorVersion, row.IsEnabled, row.IsMandatory, row.PriorityOverride }, branch);
        }, cancellationToken);
}
