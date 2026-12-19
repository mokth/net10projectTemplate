using ErpWeb.Model.Entities.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ErpWeb.Model.Configurations.Extensions;

public sealed class AdExtensionPackageConfiguration : IEntityTypeConfiguration<AdExtensionPackage>
{
    public void Configure(EntityTypeBuilder<AdExtensionPackage> b)
    {
        b.ToTable("AdExtensionPackage",t=>{
            t.HasCheckConstraint("CK_AdExtensionPackage_Contract","[HostContractVersion] > 0");
            t.HasCheckConstraint("CK_AdExtensionPackage_Status","[PackageStatus] IN (N'INSTALLED',N'APPROVED',N'DISABLED')");});
        b.HasKey(x=>new{x.ExtensionId,x.Version});
        b.Property(x=>x.ExtensionId).HasMaxLength(80);b.Property(x=>x.Version).HasMaxLength(40);
        b.Property(x=>x.PackageStatus).HasMaxLength(20).IsRequired();b.Property(x=>x.AssemblyName).HasMaxLength(128).IsRequired();
        b.Property(x=>x.AssemblyVersion).HasMaxLength(32).IsRequired();b.Property(x=>x.AssemblySha256).HasMaxLength(64).IsUnicode(false).IsRequired();
        b.Property(x=>x.RowVersion).IsRowVersion();
    }
}
public sealed class AdExtensionActivationConfiguration : IEntityTypeConfiguration<AdExtensionActivation>
{
    public void Configure(EntityTypeBuilder<AdExtensionActivation> b)
    {
        b.ToTable("AdExtensionActivation",t=>{
            t.HasCheckConstraint("CK_AdExtensionActivation_Company","LEN([CompanyCode]) BETWEEN 1 AND 5");
            t.HasCheckConstraint("CK_AdExtensionActivation_Branch","[BranchScope] = N'*' OR LEN([BranchScope]) BETWEEN 1 AND 5");});
        b.HasKey(x=>new{x.CompanyCode,x.BranchScope,x.ExtensionId});
        b.Property(x=>x.CompanyCode).HasMaxLength(5);b.Property(x=>x.BranchScope).HasMaxLength(5);
        b.Property(x=>x.ExtensionId).HasMaxLength(80);b.Property(x=>x.Version).HasMaxLength(40).IsRequired();
        b.Property(x=>x.RowVersion).IsRowVersion();
        b.HasOne<AdExtensionPackage>().WithMany().HasForeignKey(x=>new{x.ExtensionId,x.Version})
            .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_AdExtensionActivation_Package");
        b.HasIndex(x=>new{x.ExtensionId,x.Version}).HasDatabaseName("IX_AdExtensionActivation_Package");
    }
}
public sealed class AdExtensionOperationAuditConfiguration : IEntityTypeConfiguration<AdExtensionOperationAudit>
{
    public void Configure(EntityTypeBuilder<AdExtensionOperationAudit> b)
    {
        b.ToTable("AdExtensionOperationAudit",t=>{t.HasTrigger("TR_AdExtensionOperationAudit_Immutable");t.UseSqlOutputClause(false);});
        b.HasKey(x=>x.OperationAuditId);b.Property(x=>x.OperationAuditId).ValueGeneratedOnAdd();
        b.Property(x=>x.OccurredUtc).HasColumnType("datetime2");b.Property(x=>x.ActorId).HasMaxLength(100).IsRequired();
        b.Property(x=>x.CompanyCode).HasMaxLength(5);b.Property(x=>x.BranchScope).HasMaxLength(5);
        b.Property(x=>x.ExtensionId).HasMaxLength(80);b.Property(x=>x.PackageVersion).HasMaxLength(40);
        b.Property(x=>x.Action).HasMaxLength(60).IsRequired();b.Property(x=>x.Outcome).HasMaxLength(20).IsRequired();
        b.Property(x=>x.BeforeStateJson).HasMaxLength(4000);b.Property(x=>x.AfterStateJson).HasMaxLength(4000);
        b.HasIndex(x=>new{x.CompanyCode,x.OccurredUtc}).HasDatabaseName("IX_AdExtensionOperationAudit_CompanyUtc");
        b.HasIndex(x=>x.CorrelationId).HasDatabaseName("IX_AdExtensionOperationAudit_Correlation");
    }
}
public sealed class AdExtensionCacheStateConfiguration : IEntityTypeConfiguration<AdExtensionCacheState>
{
    public void Configure(EntityTypeBuilder<AdExtensionCacheState> b)
    {
        b.ToTable("AdExtensionCacheState",t=>{
            t.HasCheckConstraint("CK_AdExtensionCacheState_Version","[CacheVersion] >= 0");
            t.HasCheckConstraint("CK_AdExtensionCacheState_Scope","[ScopeKey] = N'GLOBAL' OR LEN([ScopeKey]) BETWEEN 1 AND 5");});
        b.HasKey(x=>x.ScopeKey);b.Property(x=>x.ScopeKey).HasMaxLength(10);
        b.Property(x=>x.UpdatedUtc).HasColumnType("datetime2");
    }
}
