using System.Collections.Immutable;
using System.Text.RegularExpressions;

namespace ErpWeb.Extensions.Abstractions;

public enum SoExtensionFieldKind { Text, Boolean, Date, Decimal }

/// <summary>Reviewed descriptive SO header metadata; never business-rule input.</summary>
public sealed record SoExtensionFieldDefinition(string FieldId, string Label, SoExtensionFieldKind Kind,
    int BehaviorVersion, int MaxLength = 200, decimal? Minimum = null, decimal? Maximum = null);

public sealed record SoExtensionFieldValue(string? Text = null, bool? Boolean = null,
    DateOnly? Date = null, decimal? Decimal = null);

public sealed record SoExtensionFieldSpec(string ExtensionId, string PackageVersion, string CatalogueSha256,
    long GlobalVersion, long CompanyVersion, SoExtensionFieldDefinition Definition,
    string ExpectedCompanyCode, string ExpectedBranchCode);

/// <summary>Null Value means explicit clear; absent patch means preserve.</summary>
public sealed record SoExtensionFieldPatch(string ExtensionId, string FieldId, string PackageVersion,
    string CatalogueSha256, int BehaviorVersion, long GlobalVersion, long CompanyVersion, SoExtensionFieldValue? Value,
    string ExpectedCompanyCode, string ExpectedBranchCode);

public sealed record SoExtensionFieldView(string ExtensionId, string FieldId, string Label,
    SoExtensionFieldKind Kind, SoExtensionFieldValue? Value, SoExtensionFieldSpec? Editable);

public interface ISoExtensionFieldAuthority
{
    Task<ImmutableArray<SoExtensionFieldSpec>> ReadAsync(string companyCode, string branchCode,
        CancellationToken cancellationToken = default);
}

public static class SoExtensionFieldContract
{
    public const string ResourceName = "ErpWeb.Extension.SoHeaderFields.json";
    public const string EnableSetting = "so-header-fields.enabled";
    public const int MaximumFields = 12;
    public const int MaximumStoredFields = 120;
    public const decimal MaximumDecimal = 99999999999999.9999m;

    public static bool ValidText(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maxLength || value.Any(char.IsControl)) return false;
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsHighSurrogate(value[i]))
            {
                if (++i >= value.Length || !char.IsLowSurrogate(value[i])) return false;
            }
            else if (char.IsLowSurrogate(value[i])) return false;
        }
        return true;
    }

    public static bool ValidDecimal(decimal value) => value >= -MaximumDecimal && value <= MaximumDecimal
        && decimal.Round(value, 4) == value;

    public static bool ValidDefinition(SoExtensionFieldDefinition? definition) => definition is not null
        && definition.FieldId is { Length: > 0 and <= 60 }
        && Regex.IsMatch(definition.FieldId, @"\A[a-z][a-z0-9-]*\z")
        && ValidText(definition.Label, 100) && definition.BehaviorVersion > 0
        && Enum.IsDefined(definition.Kind) && definition.MaxLength is >= 1 and <= 200
        && (definition.Kind == SoExtensionFieldKind.Decimal
            ? (!definition.Minimum.HasValue || ValidDecimal(definition.Minimum.Value))
              && (!definition.Maximum.HasValue || ValidDecimal(definition.Maximum.Value))
              && (!definition.Minimum.HasValue || !definition.Maximum.HasValue || definition.Minimum <= definition.Maximum)
            : definition.Minimum is null && definition.Maximum is null);

    public static bool ValidValue(SoExtensionFieldDefinition definition, SoExtensionFieldValue? value)
    {
        if (value is null) return true;
        if ((value.Text is not null ? 1 : 0) + (value.Boolean.HasValue ? 1 : 0)
            + (value.Date.HasValue ? 1 : 0) + (value.Decimal.HasValue ? 1 : 0) != 1) return false;
        return definition.Kind switch
        {
            SoExtensionFieldKind.Text => ValidText(value.Text, definition.MaxLength),
            SoExtensionFieldKind.Boolean => value.Boolean.HasValue,
            SoExtensionFieldKind.Date => value.Date.HasValue,
            SoExtensionFieldKind.Decimal => value.Decimal is { } number && ValidDecimal(number)
                && (!definition.Minimum.HasValue || number >= definition.Minimum)
                && (!definition.Maximum.HasValue || number <= definition.Maximum),
            _ => false
        };
    }
}
