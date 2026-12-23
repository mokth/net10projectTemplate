namespace ErpWeb.Model.Entities.Extensions;

/// <summary>Optional descriptive data of precisely one PO revision. Never used by posting.</summary>
public sealed class AdPoExtensionFieldValue
{
    public string CompanyCode { get; set; } = "";
    public string BranchCode { get; set; } = "";
    public string PoNo { get; set; } = "";
    public short PoRelNo { get; set; }
    public string ExtensionId { get; set; } = "";
    public string FieldId { get; set; } = "";
    public string PackageVersion { get; set; } = "";
    public string CatalogueSha256 { get; set; } = "";
    public int BehaviorVersion { get; set; }
    public string Label { get; set; } = "";
    public string Kind { get; set; } = "";
    public string? TextValue { get; set; }
    public bool? BooleanValue { get; set; }
    public DateOnly? DateValue { get; set; }
    public decimal? DecimalValue { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public string ModifiedBy { get; set; } = "";
    public DateTime ModifiedUtc { get; set; }
}
