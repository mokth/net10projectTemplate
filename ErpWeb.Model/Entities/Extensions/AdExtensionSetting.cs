namespace ErpWeb.Model.Entities.Extensions;

public sealed class AdExtensionSetting
{
    public string CompanyCode { get; set; } = "";
    public string BranchScope { get; set; } = "*";
    public string ExtensionId { get; set; } = "";
    public string SettingKey { get; set; } = "";
    public string Version { get; set; } = "";
    public string Value { get; set; } = "";
    public byte[] RowVersion { get; set; } = [];
}
