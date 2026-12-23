using System.Collections.Immutable;

namespace ErpWeb.Extensions.Abstractions;

// PO uses the existing typed descriptive value/definition primitives, but a distinct authority and owner contract.
public sealed record PoExtensionFieldSpec(string ExtensionId, string PackageVersion, string CatalogueSha256,
    long GlobalVersion, long CompanyVersion, SoExtensionFieldDefinition Definition,
    string ExpectedCompanyCode, string ExpectedBranchCode);

/// <summary>Null Value means explicit clear; absent patch means preserve.</summary>
public sealed record PoExtensionFieldPatch(string ExtensionId, string FieldId, string PackageVersion,
    string CatalogueSha256, int BehaviorVersion, long GlobalVersion, long CompanyVersion, SoExtensionFieldValue? Value,
    string ExpectedCompanyCode, string ExpectedBranchCode);

public sealed record PoExtensionFieldView(string ExtensionId, string FieldId, string Label,
    SoExtensionFieldKind Kind, SoExtensionFieldValue? Value, PoExtensionFieldSpec? Editable);

public interface IPoExtensionFieldAuthority
{
    Task<ImmutableArray<PoExtensionFieldSpec>> ReadAsync(string companyCode, string branchCode,
        CancellationToken cancellationToken = default);
}

public static class PoExtensionFieldContract
{
    public const string ResourceName = "ErpWeb.Extension.PoHeaderFields.json";
    public const string EnableSetting = "po-header-fields.enabled";
}
