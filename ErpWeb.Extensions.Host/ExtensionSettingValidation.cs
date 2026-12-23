using System.Collections.Immutable;
using System.Text.RegularExpressions;
using ErpWeb.Extensions.Abstractions;

namespace ErpWeb.Extensions.Host;

public static class ExtensionSettingValidation
{
    public static ImmutableArray<ExtensionSettingDefinition> Catalogue(ImmutableArray<ExtensionSettingDefinition> settings)
    {
        if (settings.IsDefault) return [];
        if (settings.Length > 50 || settings.Any(x => x is null)
            || settings.Select(x => x.Key).Distinct(StringComparer.Ordinal).Count() != settings.Length)
            throw new ExtensionAdministrationException("Invalid or duplicate extension setting definitions.");
        foreach (var definition in settings)
        {
            if (definition.Key is null || definition.Key.Length > 80
                || !Regex.IsMatch(definition.Key, @"\A[a-z][a-z0-9.-]*\z")
                || string.IsNullOrWhiteSpace(definition.Label) || definition.Label.Length > 100
                || !Enum.IsDefined(definition.Kind) || definition.MaxLength is < 1 or > 1000)
                throw new ExtensionAdministrationException("Invalid extension setting definition.");
            var choices = definition.Choices.IsDefault ? [] : definition.Choices;
            if (definition.Kind == ExtensionSettingKind.Choice
                ? choices.IsEmpty || choices.Length > 50 || choices.Any(x => string.IsNullOrWhiteSpace(x) || x.Length > definition.MaxLength)
                    || choices.Distinct(StringComparer.Ordinal).Count() != choices.Length
                : !choices.IsEmpty)
                throw new ExtensionAdministrationException("Invalid extension setting choices.");
            Value(definition, definition.DefaultValue);
        }
        return settings.Select(x => x with { Choices = x.Choices.IsDefault ? [] : x.Choices }).ToImmutableArray();
    }

    public static void Value(ExtensionSettingDefinition definition, string value)
    {
        if (value is null || value.Length > definition.MaxLength || value.Any(c => char.IsControl(c)))
            throw new ExtensionAdministrationException($"{definition.Label}: enter at most {definition.MaxLength} characters without control characters.");
        if (definition.Kind == ExtensionSettingKind.Boolean && value is not ("true" or "false"))
            throw new ExtensionAdministrationException($"{definition.Label}: choose Yes or No.");
        if (definition.Kind == ExtensionSettingKind.Choice && !definition.Choices.Contains(value, StringComparer.Ordinal))
            throw new ExtensionAdministrationException($"{definition.Label}: choose a supported value.");
    }
}
