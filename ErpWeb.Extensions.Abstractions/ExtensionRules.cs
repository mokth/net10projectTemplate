using System.Collections.Immutable;

namespace ErpWeb.Extensions.Abstractions;

public enum ExtensionDocumentKind { SalesOrder, PurchaseOrder }
public sealed record ExtensionRuleDefinition(string RuleId, string Label, int BehaviorVersion,
    ExtensionDocumentKind DocumentKind, string RequiredHeaderField, int Priority = 100);
public sealed record ExtensionRuleBindingState(string ExtensionId, string RuleId, string BranchScope,
    string DocumentKind, int BehaviorVersion, bool IsEnabled, bool IsMandatory, int? PriorityOverride, string RowVersion);

/// <summary>Trusted CPU-only code. No services, entities, transactions or database handles enter this contract.</summary>
public interface IExtensionRuleValidator
{
    string ExtensionId { get; }
    ExtensionRuleDefinition Definition { get; }
    ExtensionValidationResult Validate(ExtensionDocumentSnapshot document,
        ImmutableDictionary<string, string> settings, CancellationToken cancellationToken);
}

/// <summary>Explicit test/fixture choice. Production always uses the authoritative host dispatcher.</summary>
public sealed class KnownEmptyExtensionValidationDispatcher : IExtensionValidationDispatcher
{
    public static KnownEmptyExtensionValidationDispatcher Instance { get; } = new();
    public ValueTask<ExtensionRuleSetSnapshot> PinAsync(ExtensionExecutionScope scope, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(new ExtensionRuleSetSnapshot(scope, []));
    }
    public ValueTask<ExtensionValidationResult> ValidateAsync(ExtensionRuleSetSnapshot rules, ExtensionDocumentSnapshot document,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (rules.Scope != document.Scope || rules.Rules.IsDefault || !rules.Rules.IsEmpty)
            throw new InvalidOperationException("The explicit empty dispatcher cannot execute rules or change operation scope.");
        return ValueTask.FromResult(ExtensionValidationResult.Valid);
    }
}
