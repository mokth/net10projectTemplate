namespace ErpWeb.Model.Entities.Extensions;

public sealed class AdCompanyRuleBinding
{
    public string CompanyCode { get; set; } = "";
    public string BranchScope { get; set; } = "*";
    public string ExtensionId { get; set; } = "";
    public string RuleId { get; set; } = "";
    public string DocumentKind { get; set; } = "";
    public int BehaviorVersion { get; set; }
    public bool IsEnabled { get; set; }
    public bool IsMandatory { get; set; }
    public int? PriorityOverride { get; set; }
    public byte[] RowVersion { get; set; } = [];
}
