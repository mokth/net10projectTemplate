namespace ErpWeb.Model.Entities.Extensions;

public sealed class AdExtensionMenuOwnership
{
    public int MenuId { get; set; }
    public string ExtensionId { get; set; } = "";
    public string Version { get; set; } = "";
    public string SourceDefinitionId { get; set; } = "";
}

public sealed class AdCompanyPageBinding
{
    public string CompanyCode { get; set; } = "";
    public string BranchScope { get; set; } = "*";
    public string LogicalMenuCode { get; set; } = "";
    public string ScreenKind { get; set; } = "PAGE";
    public string ExtensionId { get; set; } = "";
    public string PageId { get; set; } = "";
    public int BehaviorVersion { get; set; }
    public bool IsEnabled { get; set; }
    public byte[] RowVersion { get; set; } = [];
}
