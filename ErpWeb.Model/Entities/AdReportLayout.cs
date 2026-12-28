namespace ErpWeb.Model.Entities;

// Reporting-only read models. Persistence must be via the future transactional
// layout store (parameterized SQL/CAS and atomic events), not bulk EF writes.
public sealed class AdReportLayout
{
    public string CompanyCode { get; set; } = string.Empty;
    public Guid LayoutId { get; set; }
    public string ScopeKey { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string Module { get; set; } = string.Empty;
    public string TargetKey { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public int NextVersion { get; set; } = 1;
    public int CreatedByUid { get; set; }
    public DateTime CreatedUtc { get; set; }
    public byte[] RowVersion { get; set; } = [];
}

public sealed class AdReportLayoutVersion
{
    public string CompanyCode { get; set; } = string.Empty;
    public Guid VersionId { get; set; }
    public Guid LayoutId { get; set; }
    public int VersionNo { get; set; }
    public string State { get; set; } = string.Empty;
    public Guid? ParentVersionId { get; set; }
    public string SourceKind { get; set; } = string.Empty;
    public string SourceKey { get; set; } = string.Empty;
    public byte[] SourceHash { get; set; } = [];
    public byte[] ContractHash { get; set; } = [];
    public byte[]? DynamicSourceStamp { get; set; }
    public byte[]? PolicyHash { get; set; }
    public short FormatVersion { get; set; }
    public string LayoutJson { get; set; } = string.Empty;
    public byte[] LayoutHash { get; set; } = [];
    public string? ChangeNote { get; set; }
    public int OwnerUid { get; set; }
    public DateTime CreatedUtc { get; set; }
    public int ModifiedByUid { get; set; }
    public DateTime ModifiedUtc { get; set; }
    public int? PublishedByUid { get; set; }
    public DateTime? PublishedUtc { get; set; }
    public int? RetiredByUid { get; set; }
    public DateTime? RetiredUtc { get; set; }
    public byte[] RowVersion { get; set; } = [];
}

public sealed class AdReportLayoutEvent
{
    public long EventId { get; set; }
    public string CompanyCode { get; set; } = string.Empty;
    public int ActorUid { get; set; }
    public string OriginBranch { get; set; } = string.Empty;
    public string ScopeKey { get; set; } = string.Empty;
    public Guid OperationId { get; set; }
    public byte[] RequestHash { get; set; } = [];
    public Guid VersionId { get; set; }
    public string Action { get; set; } = string.Empty;
    public DateTime OccurredUtc { get; set; }
    public byte[]? BeforeHash { get; set; }
    public byte[] AfterHash { get; set; } = [];
    public byte[] VersionRowVersion { get; set; } = [];
    public Guid CorrelationId { get; set; }
}
public sealed class AdReportLayoutDefaultEvent
{
    public long EventId { get; set; }
    public string CompanyCode { get; set; } = "";
    public string ScopeKey { get; set; } = "";
    public string Kind { get; set; } = "T";
    public string Module { get; set; } = "";
    public string TargetKey { get; set; } = "";
    public Guid? VersionId { get; set; }
    public long? PreviousEventId { get; set; }
    public int ActorUid { get; set; }
    public string OriginBranch { get; set; } = "";
    public Guid OperationId { get; set; }
    public byte[] RequestHash { get; set; } = [];
    public DateTime OccurredUtc { get; set; }
}
