using System.Collections.Immutable;
using ErpWeb.Extensions.Abstractions;
using Microsoft.Extensions.Logging;

namespace ErpWeb.Core.Extensions;

internal sealed class ExtensionSaveRejectedException(IReadOnlyDictionary<string, string> errors, Guid correlationId)
    : Exception(string.Join(" ", errors.Values) + $" Reference: {correlationId:N}")
{
    public IReadOnlyDictionary<string, string> Errors { get; } = errors;
}
internal sealed record ExtensionPinOutcome(ExtensionRuleSetSnapshot? Snapshot, string? Message,
    IReadOnlyDictionary<string, string> Errors);

internal static class ExtensionSaveValidation
{
    public static async Task<ExtensionPinOutcome> PinAsync(IExtensionValidationDispatcher dispatcher,
        ExtensionExecutionScope scope, ILogger logger, CancellationToken cancellationToken)
    {
        try
        {
            var pin = await dispatcher.PinAsync(scope, cancellationToken);
            if (pin is null || pin.Scope != scope || pin.Rules.IsDefault)
                throw new InvalidOperationException("Invalid pinned validation context.");
            return new(pin, null, ImmutableDictionary<string, string>.Empty);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            var correlation = Guid.NewGuid();
            logger.LogError(ex, "Extension policy pin rejected. Company={Company} Branch={Branch} Operation={Operation} Correlation={Correlation}",
                scope.CompanyCode, scope.BranchCode, scope.Operation, correlation);
            var message = $"Extension validation policy could not be verified. No document was saved. Contact the administrator. Reference: {correlation:N}";
            return new(null, message, ImmutableDictionary<string, string>.Empty.Add("ExtensionValidation", message));
        }
    }

    public static async Task ValidateAsync(IExtensionValidationDispatcher dispatcher, ExtensionRuleSetSnapshot pin,
        ExtensionDocumentSnapshot document, ILogger logger, CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<string, string> errors;
        try
        {
            var result = await dispatcher.ValidateAsync(pin, document, cancellationToken);
            if (result is null || result.Errors.IsDefault || result.Errors.Length > 50
                || result.Errors.Any(x => x is null || string.IsNullOrWhiteSpace(x.Field) || x.Field.Length > 100
                    || string.IsNullOrWhiteSpace(x.Message) || x.Message.Length > 500))
                throw new InvalidOperationException("Invalid extension validation result.");
            if (result.Succeeded) return;
            errors = result.Errors.GroupBy(x => x.Field, StringComparer.OrdinalIgnoreCase)
                .ToImmutableDictionary(x => x.Key, x => string.Join(" ", x.Select(e => e.Message)), StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Extension validator fault. Correlation={Correlation}", pin.CorrelationId);
            errors = ImmutableDictionary<string, string>.Empty.Add("ExtensionValidation",
                cancellationToken.IsCancellationRequested ? "Save cancelled during extension validation." : "Server validation could not be completed. No document was saved. Contact the administrator.");
        }
        logger.LogWarning("Extension save rejected. Company={Company} Branch={Branch} Operation={Operation} Correlation={Correlation} GlobalVersion={GlobalVersion} CompanyVersion={CompanyVersion} Rules={Rules}",
            pin.Scope.CompanyCode, pin.Scope.BranchCode, pin.Scope.Operation, pin.CorrelationId, pin.GlobalVersion, pin.CompanyVersion,
            string.Join(",", pin.Rules.Select(x => $"{x.ExtensionId}/{x.RuleId}@{x.BehaviorVersion}")));
        throw new ExtensionSaveRejectedException(errors, pin.CorrelationId);
    }
}
