using System.Collections.Immutable;

namespace ErpWeb.Extensions.Abstractions;

public enum ExtensionSaveOperation { SalesOrderCreate, SalesOrderEdit, SalesOrderRevise, QuotationImport, PurchaseOrderCreate, PurchaseOrderEdit, PurchaseOrderRevise, PurchaseOrderSourcing }
public sealed record ExtensionExecutionScope(string CompanyCode, string BranchCode, string UserId, ExtensionSaveOperation Operation);
public sealed record ExtensionRuleIdentity(string ExtensionId, string RuleId, int BehaviorVersion);
public sealed record ExtensionRuleSetSnapshot(ExtensionExecutionScope Scope, ImmutableArray<ExtensionRuleIdentity> Rules)
{
    public Guid CorrelationId { get; init; } = Guid.NewGuid();
    public long GlobalVersion { get; init; }
    public long CompanyVersion { get; init; }
}
public sealed record ExtensionValidationError(string Field, string Message);
public sealed record ExtensionValidationResult(ImmutableArray<ExtensionValidationError> Errors)
{
    public bool Succeeded => Errors.IsEmpty;
    public static ExtensionValidationResult Valid { get; } = new([]);
}

public sealed class ExtensionLineSnapshot
{
    public int LineNumber { get; }
    public ImmutableDictionary<string,string?> Fields { get; }
    public ExtensionLineSnapshot(int lineNumber, IEnumerable<KeyValuePair<string,string?>> fields)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(lineNumber, 1);
        ArgumentNullException.ThrowIfNull(fields);
        LineNumber=lineNumber;
        Fields=fields.ToImmutableDictionary(StringComparer.Ordinal);
    }
}
public sealed class ExtensionDocumentSnapshot
{
    public ExtensionExecutionScope Scope { get; }
    public ImmutableDictionary<string,string?> Header { get; }
    public ImmutableArray<ExtensionLineSnapshot> Lines { get; }
    public ExtensionDocumentSnapshot(ExtensionExecutionScope scope,
        IEnumerable<KeyValuePair<string,string?>> header,IEnumerable<ExtensionLineSnapshot> lines)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(header);
        ArgumentNullException.ThrowIfNull(lines);
        Scope=scope;Header=header.ToImmutableDictionary(StringComparer.Ordinal);Lines=lines.ToImmutableArray();
        if(Lines.Any(x=>x is null) || Lines.Select(x=>x.LineNumber).Distinct().Count()!=Lines.Length)
            throw new ArgumentException("Snapshot line numbers must be unique and non-null.",nameof(lines));
    }
}

/// <summary>Core owns the transaction and invokes this seam only when a later gate wires it.</summary>
public interface IExtensionValidationDispatcher
{
    ValueTask<ExtensionRuleSetSnapshot> PinAsync(ExtensionExecutionScope scope,CancellationToken cancellationToken=default);
    ValueTask<ExtensionValidationResult> ValidateAsync(ExtensionRuleSetSnapshot rules,ExtensionDocumentSnapshot document,CancellationToken cancellationToken=default);
}
