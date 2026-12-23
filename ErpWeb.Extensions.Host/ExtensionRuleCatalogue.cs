using System.Collections.Immutable;
using System.Text.RegularExpressions;
using ErpWeb.Extensions.Abstractions;

namespace ErpWeb.Extensions.Host;

public sealed class ExtensionRuleCatalogue
{
    readonly ImmutableDictionary<(string ExtensionId, string RuleId), IExtensionRuleValidator> validators;
    public ExtensionRuleCatalogue(IExtensionPackageRegistry packages, IEnumerable<IExtensionRuleValidator> compiledValidators)
    {
        var implementations = compiledValidators.ToArray();
        if (implementations.Any(x => x is null) || implementations.Select(x => (x.ExtensionId, x.Definition.RuleId)).Distinct().Count() != implementations.Length)
            throw new InvalidOperationException("Duplicate or invalid compiled extension rule registration.");
        var declared = packages.Packages.SelectMany(p => p.Rules.Select(r => (Package: p, Rule: r))).ToArray();
        if (declared.Length > implementations.Length)
            throw new InvalidOperationException("Trusted rule descriptors and compiled validators do not match.");
        foreach (var declaration in declared)
        {
            var implementation = implementations.SingleOrDefault(x => x.ExtensionId == declaration.Package.ExtensionId && x.Definition == declaration.Rule);
            if (implementation is null || implementation.GetType().Assembly.GetName().Name != declaration.Package.AssemblyName)
                throw new InvalidOperationException("A compiled rule is not declared by its trusted package release.");
        }
        validators = implementations.Where(x => declared.Any(d => d.Package.ExtensionId == x.ExtensionId && d.Rule == x.Definition))
            .ToImmutableDictionary(x => (x.ExtensionId, x.Definition.RuleId));
    }
    public IExtensionRuleValidator Get(string extensionId, string ruleId) => validators.TryGetValue((extensionId, ruleId), out var validator)
        ? validator : throw new ExtensionPolicyUnavailableException("An enabled extension rule implementation is unavailable.");

    public static ImmutableArray<ExtensionRuleDefinition> Validate(ImmutableArray<ExtensionRuleDefinition> rules)
    {
        if (rules.IsDefault) return [];
        if (rules.Length > 50 || rules.Any(x => x is null) || rules.Select(x => x.RuleId).Distinct(StringComparer.Ordinal).Count() != rules.Length)
            throw new InvalidOperationException("Invalid or duplicate extension rule descriptors.");
        foreach (var rule in rules)
            if (rule.RuleId is null || rule.RuleId.Length > 80 || !Regex.IsMatch(rule.RuleId, @"\A[a-z][a-z0-9.-]*\z")
                || string.IsNullOrWhiteSpace(rule.Label) || rule.Label.Length > 100 || rule.BehaviorVersion <= 0
                || rule.Priority is < -10000 or > 10000 || !Enum.IsDefined(rule.DocumentKind)
                || !(rule.DocumentKind == ExtensionDocumentKind.SalesOrder
                    ? rule.RequiredHeaderField is "ProjId" or "Ref1" : rule.RequiredHeaderField == "SiRemark"))
                throw new InvalidOperationException("Unsupported extension rule descriptor or canonical header field.");
        return rules;
    }
}
