using ErpWeb.Extensions.Abstractions;

namespace ErpWeb.Extensions.Host;

/// <summary>Explicit known-empty foundation only. No authority cache or business save hooks.</summary>
public sealed class FoundationValidationDispatcher : IExtensionValidationDispatcher
{
    public ValueTask<ExtensionRuleSetSnapshot> PinAsync(ExtensionExecutionScope scope,CancellationToken cancellationToken=default)
    {
        cancellationToken.ThrowIfCancellationRequested();ValidateScope(scope);
        return ValueTask.FromResult(new ExtensionRuleSetSnapshot(scope,[]));
    }
    public ValueTask<ExtensionValidationResult> ValidateAsync(ExtensionRuleSetSnapshot rules,ExtensionDocumentSnapshot document,CancellationToken cancellationToken=default)
    {
        cancellationToken.ThrowIfCancellationRequested();ArgumentNullException.ThrowIfNull(rules);ArgumentNullException.ThrowIfNull(document);
        ValidateScope(rules.Scope);
        if(rules.Rules.IsDefault || !rules.Rules.IsEmpty || rules.Scope!=document.Scope)
            throw new InvalidOperationException("Foundation cannot execute custom rules or accept a different operation scope.");
        return ValueTask.FromResult(ExtensionValidationResult.Valid);
    }
    static void ValidateScope(ExtensionExecutionScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if(string.IsNullOrWhiteSpace(scope.CompanyCode) || scope.CompanyCode.Length>5 || scope.CompanyCode!=scope.CompanyCode.Trim()
            || string.IsNullOrWhiteSpace(scope.BranchCode) || scope.BranchCode.Length>5 || scope.BranchCode!=scope.BranchCode.Trim()
            || scope.BranchCode=="*" || string.IsNullOrWhiteSpace(scope.UserId) || scope.UserId.Length>10 || !Enum.IsDefined(scope.Operation))
            throw new InvalidOperationException("A valid trusted company, branch, user and save operation are required.");
    }
}
