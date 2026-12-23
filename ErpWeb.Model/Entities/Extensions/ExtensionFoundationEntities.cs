namespace ErpWeb.Model.Entities.Extensions;

public sealed class AdExtensionPackage
{
    public string ExtensionId {get;set;}="";
    public string Version {get;set;}="";
    public int HostContractVersion {get;set;}
    public string PackageStatus {get;set;}="INSTALLED";
    public string AssemblyName {get;set;}="";
    public string AssemblyVersion {get;set;}="";
    public string AssemblySha256 {get;set;}="";
    public byte[] RowVersion {get;set;}=[];
}
public sealed class AdExtensionActivation
{
    public string CompanyCode {get;set;}="";
    public string BranchScope {get;set;}="*";
    public string ExtensionId {get;set;}="";
    public string Version {get;set;}="";
    public bool IsEnabled {get;set;}
    public byte[] RowVersion {get;set;}=[];
}
/// <summary>Append-only operation metadata. SQL Server deployment trigger rejects UPDATE/DELETE.</summary>
public sealed class AdExtensionOperationAudit
{
    public long OperationAuditId {get;init;}
    public DateTime OccurredUtc {get;init;}=DateTime.UtcNow;
    public string ActorId {get;init;}="";
    public string? CompanyCode {get;init;}
    public string? BranchScope {get;init;}
    public string? ExtensionId {get;init;}
    public string? PackageVersion {get;init;}
    public string Action {get;init;}="";
    public string Outcome {get;init;}="";
    public Guid CorrelationId {get;init;}=Guid.NewGuid();
    public string? BeforeStateJson {get;init;}
    public string? AfterStateJson {get;init;}
}
public sealed class AdExtensionCacheState
{
    public string ScopeKey {get;set;}="";
    public long CacheVersion {get;set;}
    public DateTime UpdatedUtc {get;set;}=DateTime.UtcNow;
}
