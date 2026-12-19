using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using ErpWeb.Extensions.Abstractions;
using ErpWeb.Model.Data;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Extensions.Host;

public sealed class ExtensionValidationDispatcher(IDbContextFactory<AppDbContext> factory,
    IExtensionPolicyReader policy, IExtensionPackageRegistry packages, ExtensionRuleCatalogue catalogue) : IExtensionValidationDispatcher
{
    sealed record PinnedRule(IExtensionRuleValidator Validator, ImmutableDictionary<string, string> Settings);
    sealed record Execution(ImmutableArray<PinnedRule> Rules);
    // Opaque one-use ownership, not a cache of authority for subsequent operations. Failed earlier
    // core gates leave only a weak key; cloned/forged/reused snapshots cannot bypass a fresh pin.
    readonly ConditionalWeakTable<ExtensionRuleSetSnapshot, Execution> issued = new();
    readonly object issueLock = new();

    public async ValueTask<ExtensionRuleSetSnapshot> PinAsync(ExtensionExecutionScope scope, CancellationToken cancellationToken = default)
    {
        ValidateScope(scope);
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var exists = await ExtensionRuleSchema.ExistsAsync(db, cancellationToken);
        if (!exists)
        {
            if (packages.Packages.Any(x => !x.Rules.IsEmpty))
                throw new ExtensionPolicyUnavailableException("Install the server rule metadata before using this package release.");
            return Issue(new(scope, []), []); // Authoritative schema absence; no mandatory rows can exist.
        }
        var snapshot = await policy.ReadAsync(cancellationToken);
        if (snapshot.CompanyCode != scope.CompanyCode || snapshot.BranchCode != scope.BranchCode)
            throw new ExtensionPolicyUnavailableException("The trusted tenant scope changed before rule pinning.");
        var kind = Kind(scope.Operation);
        var effective = snapshot.RuleBindings.GroupBy(x => (x.ExtensionId, x.RuleId))
            .Select(g => g.SingleOrDefault(x => x.BranchScope != "*") ?? g.Single(x => x.BranchScope == "*"))
            .Where(x => x.IsEnabled).ToArray();
        var selected = new List<(ExtensionRuleBindingState Binding, IExtensionRuleValidator Validator, ExtensionPackagePolicy Package)>();
        foreach (var binding in effective)
        {
            if (binding.DocumentKind is not ("SO" or "PO"))
                throw new ExtensionPolicyUnavailableException("An enabled rule binding has an invalid document kind.");
            if (binding.DocumentKind != kind) continue;
            var package = snapshot.Packages.SingleOrDefault(x => x.Installed.ExtensionId == binding.ExtensionId);
            if (package is null || !package.IsEnabled)
                throw new ExtensionPolicyUnavailableException("An enabled server rule requires an available, approved and activated package.");
            var validator = catalogue.Get(binding.ExtensionId, binding.RuleId);
            if (validator.Definition.BehaviorVersion != binding.BehaviorVersion || Code(validator.Definition.DocumentKind) != kind)
                throw new ExtensionPolicyUnavailableException("An enabled server rule binding requires a behavior-version review.");
            selected.Add((binding, validator, package));
        }
        var ordered = selected.OrderBy(x => x.Binding.PriorityOverride ?? x.Validator.Definition.Priority)
            .ThenBy(x => x.Binding.ExtensionId, StringComparer.Ordinal).ThenBy(x => x.Binding.RuleId, StringComparer.Ordinal).ToArray();
        var pin = new ExtensionRuleSetSnapshot(scope, ordered.Select(x => new ExtensionRuleIdentity(x.Binding.ExtensionId, x.Binding.RuleId, x.Binding.BehaviorVersion)).ToImmutableArray())
        { GlobalVersion = snapshot.GlobalVersion, CompanyVersion = snapshot.CompanyVersion };
        return Issue(pin, ordered.Select(x => new PinnedRule(x.Validator,
            x.Package.Settings.ToImmutableDictionary(s => s.Definition.Key, s => s.EffectiveValue, StringComparer.Ordinal))).ToImmutableArray());
    }

    ExtensionRuleSetSnapshot Issue(ExtensionRuleSetSnapshot snapshot, ImmutableArray<PinnedRule> rules)
    { issued.Add(snapshot, new(rules)); return snapshot; }

    public ValueTask<ExtensionValidationResult> ValidateAsync(ExtensionRuleSetSnapshot rules, ExtensionDocumentSnapshot document,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rules); ArgumentNullException.ThrowIfNull(document);
        Execution execution;
        lock (issueLock)
        {
            if (!issued.TryGetValue(rules, out execution!) || !issued.Remove(rules))
                throw new ExtensionPolicyUnavailableException("The validation snapshot was not issued for this operation, or has already been consumed.");
        }
        if (rules.Scope != document.Scope) throw new ExtensionPolicyUnavailableException("Validation scope does not match the canonical document.");
        var errors = ImmutableArray.CreateBuilder<ExtensionValidationError>();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromMilliseconds(250));
        var watch = Stopwatch.StartNew();
        foreach (var rule in execution.Rules)
        {
            budget.Token.ThrowIfCancellationRequested();
            var result = rule.Validator.Validate(document, rule.Settings, budget.Token);
            if (watch.ElapsedMilliseconds > 250 || budget.IsCancellationRequested)
                throw new ExtensionPolicyUnavailableException("Server validation exceeded its CPU time budget.");
            if (result is null || result.Errors.IsDefault || result.Errors.Length > 50
                || result.Errors.Any(x => x is null || string.IsNullOrWhiteSpace(x.Field) || x.Field.Length > 100
                    || string.IsNullOrWhiteSpace(x.Message) || x.Message.Length > 500))
                throw new ExtensionPolicyUnavailableException("An extension returned an invalid validation result.");
            errors.AddRange(result.Errors);
            if (errors.Count > 50) throw new ExtensionPolicyUnavailableException("Too many extension validation errors.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(new ExtensionValidationResult(errors.ToImmutable()));
    }

    static void ValidateScope(ExtensionExecutionScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (string.IsNullOrWhiteSpace(scope.CompanyCode) || scope.CompanyCode.Length > 5 || scope.CompanyCode == "*"
            || string.IsNullOrWhiteSpace(scope.BranchCode) || scope.BranchCode.Length > 5 || scope.BranchCode == "*"
            || string.IsNullOrWhiteSpace(scope.UserId) || scope.UserId.Length > 10 || !Enum.IsDefined(scope.Operation))
            throw new ExtensionPolicyUnavailableException("A valid trusted company, branch, user and operation are required.");
    }
    public static string Kind(ExtensionSaveOperation operation) => operation switch
    {
        ExtensionSaveOperation.SalesOrderCreate or ExtensionSaveOperation.SalesOrderEdit or ExtensionSaveOperation.SalesOrderRevise or ExtensionSaveOperation.QuotationImport => "SO",
        ExtensionSaveOperation.PurchaseOrderCreate or ExtensionSaveOperation.PurchaseOrderEdit or ExtensionSaveOperation.PurchaseOrderRevise or ExtensionSaveOperation.PurchaseOrderSourcing => "PO",
        _ => throw new ExtensionPolicyUnavailableException("Unsupported extension save operation.")
    };
    public static string Code(ExtensionDocumentKind kind) => kind == ExtensionDocumentKind.SalesOrder ? "SO" : "PO";
}
