using ErpWeb.Extensions.Abstractions;
using ErpWeb.Extensions.Host;

namespace ErpWeb.Tests.Extensions;

public sealed class ExtensionSettingCatalogueTests
{
    [Fact]
    public void Catalogue_rejects_duplicates_bad_defaults_and_unbounded_or_unknown_types()
    {
        var good = new ExtensionSettingDefinition("support.note", "Support note", ExtensionSettingKind.Text, "");
        Assert.Throws<ExtensionAdministrationException>(() => ExtensionSettingValidation.Catalogue([good, good]));
        foreach (var bad in new[] { good with { Key = "SELECT;SQL" }, good with { MaxLength = 1001 },
            good with { Kind = (ExtensionSettingKind)99 }, good with { Kind = ExtensionSettingKind.Boolean, DefaultValue = "yes" },
            good with { Kind = ExtensionSettingKind.Choice, Choices = ["Normal"], DefaultValue = "Invalid" } })
            Assert.Throws<ExtensionAdministrationException>(() => ExtensionSettingValidation.Catalogue([bad]));
    }

    [Fact]
    public void Catalogue_normalizes_immutable_defaults_and_supports_declared_choices_only()
    {
        var values = ExtensionSettingValidation.Catalogue([
            new("support.note", "Support note", ExtensionSettingKind.Text, ""),
            new("support.mode", "Mode", ExtensionSettingKind.Choice, "Normal", 20, ["Normal", "Detailed"])]);
        Assert.True(values[0].Choices.IsEmpty);
        ExtensionSettingValidation.Value(values[1], "Detailed");
        Assert.Throws<ExtensionAdministrationException>(() => ExtensionSettingValidation.Value(values[1], "Arbitrary"));
    }
}
