using ErpWeb.Model.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ErpWeb.Model.Configurations;

public sealed class AdReportLayoutConfiguration : IEntityTypeConfiguration<AdReportLayout>
{
    public void Configure(EntityTypeBuilder<AdReportLayout> builder)
    {
        builder.ToTable("AdReportLayout", "dbo", table => table.HasTrigger("TR_AdReportLayout_Immutable"));
        builder.HasKey(x => new { x.CompanyCode, x.LayoutId });
        builder.Property(x => x.CompanyCode).HasMaxLength(5);
        builder.Property(x => x.ScopeKey).HasMaxLength(7);
        builder.Property(x => x.Kind).HasColumnType("char(1)");
        builder.Property(x => x.Module).HasMaxLength(20);
        builder.Property(x => x.TargetKey).HasMaxLength(64);
        // Explicit case-insensitive name collation belongs to the manual SQL
        // schema; keep the read model portable for existing SQLite tests.
        builder.Property(x => x.Name).HasMaxLength(100);
        builder.Property(x => x.NextVersion).HasDefaultValue(1);
        builder.Property(x => x.CreatedUtc).HasColumnType("datetime2(3)").HasDefaultValueSql("SYSUTCDATETIME()");
        builder.Property(x => x.RowVersion).IsRowVersion();
        builder.HasIndex(x => new { x.CompanyCode, x.ScopeKey, x.Kind, x.Module, x.TargetKey, x.Name }).IsUnique();
        builder.HasIndex(x => new { x.CompanyCode, x.Kind, x.Module, x.TargetKey, x.ScopeKey });
    }
}

public sealed class AdReportLayoutVersionConfiguration : IEntityTypeConfiguration<AdReportLayoutVersion>
{
    public void Configure(EntityTypeBuilder<AdReportLayoutVersion> builder)
    {
        builder.ToTable("AdReportLayoutVersion", "dbo", table => table.HasTrigger("TR_AdReportLayoutVersion_Lifecycle"));
        builder.HasKey(x => new { x.CompanyCode, x.VersionId });
        builder.Property(x => x.CompanyCode).HasMaxLength(5);
        builder.Property(x => x.State).HasColumnType("char(1)");
        builder.Property(x => x.SourceKind).HasMaxLength(20).IsUnicode(false);
        builder.Property(x => x.SourceKey).HasMaxLength(256);
        builder.Property(x => x.SourceHash).HasColumnType("binary(32)");
        builder.Property(x => x.ContractHash).HasColumnType("binary(32)");
        builder.Property(x => x.DynamicSourceStamp).HasColumnType("binary(32)");
        builder.Property(x => x.PolicyHash).HasColumnType("binary(32)");
        builder.Property(x => x.LayoutHash).HasColumnType("binary(32)");
        builder.Property(x => x.ChangeNote).HasMaxLength(300);
        builder.Property(x => x.CreatedUtc).HasColumnType("datetime2(3)");
        builder.Property(x => x.ModifiedUtc).HasColumnType("datetime2(3)");
        builder.Property(x => x.PublishedUtc).HasColumnType("datetime2(3)");
        builder.Property(x => x.RetiredUtc).HasColumnType("datetime2(3)");
        builder.Property(x => x.RowVersion).IsRowVersion();
        builder.HasOne<AdReportLayout>().WithMany().HasForeignKey(x => new { x.CompanyCode, x.LayoutId }).OnDelete(DeleteBehavior.NoAction);
        builder.HasOne<AdReportLayoutVersion>().WithMany().HasForeignKey(x => new { x.CompanyCode, x.ParentVersionId }).OnDelete(DeleteBehavior.NoAction);
        builder.HasIndex(x => new { x.CompanyCode, x.LayoutId, x.VersionNo }).IsUnique();
        builder.HasIndex(x => new { x.CompanyCode, x.LayoutId, x.State, x.VersionNo });
    }
}

public sealed class AdReportLayoutEventConfiguration : IEntityTypeConfiguration<AdReportLayoutEvent>
{
    public void Configure(EntityTypeBuilder<AdReportLayoutEvent> builder)
    {
        builder.ToTable("AdReportLayoutEvent", "dbo", table => table.HasTrigger("TR_AdReportLayoutEvent_AppendOnly"));
        builder.HasKey(x => x.EventId);
        builder.Property(x => x.CompanyCode).HasMaxLength(5);
        builder.Property(x => x.OriginBranch).HasMaxLength(5);
        builder.Property(x => x.ScopeKey).HasMaxLength(7);
        builder.Property(x => x.RequestHash).HasColumnType("binary(32)");
        builder.Property(x => x.Action).HasMaxLength(24).IsUnicode(false);
        builder.Property(x => x.OccurredUtc).HasColumnType("datetime2(3)").HasDefaultValueSql("SYSUTCDATETIME()");
        builder.Property(x => x.BeforeHash).HasColumnType("binary(32)");
        builder.Property(x => x.AfterHash).HasColumnType("binary(32)");
        builder.Property(x => x.VersionRowVersion).HasColumnType("binary(8)");
        builder.HasOne<AdReportLayoutVersion>().WithMany().HasForeignKey(x => new { x.CompanyCode, x.VersionId }).OnDelete(DeleteBehavior.NoAction);
        builder.HasIndex(x => new { x.CompanyCode, x.ActorUid, x.OperationId }).IsUnique();
        builder.HasIndex(x => new { x.CompanyCode, x.VersionId, x.EventId });
    }
}
public sealed class AdReportLayoutDefaultEventConfiguration : IEntityTypeConfiguration<AdReportLayoutDefaultEvent>
{
    public void Configure(EntityTypeBuilder<AdReportLayoutDefaultEvent> b)
    {
        b.ToTable("AdReportLayoutDefaultEvent", "dbo", t => t.HasTrigger("TR_AdReportLayoutDefaultEvent_AppendOnly"));
        b.HasKey(x => x.EventId);
        b.Property(x => x.CompanyCode).HasMaxLength(5);
        b.Property(x => x.ScopeKey).HasMaxLength(7);
        b.Property(x => x.Kind).HasColumnType("char(1)");
        b.Property(x => x.Module).HasMaxLength(20);
        b.Property(x => x.TargetKey).HasMaxLength(64);
        b.Property(x => x.OriginBranch).HasMaxLength(5);
        b.Property(x => x.RequestHash).HasColumnType("binary(32)");
        b.Property(x => x.OccurredUtc).HasColumnType("datetime2(3)");
        b.HasOne<AdReportLayoutVersion>().WithMany().HasForeignKey(x => new { x.CompanyCode, x.VersionId }).OnDelete(DeleteBehavior.NoAction);
        b.HasIndex(x => new { x.CompanyCode, x.ActorUid, x.OperationId }).IsUnique();
        b.HasIndex(x => new { x.CompanyCode, x.ScopeKey, x.Kind, x.Module, x.TargetKey, x.EventId });
    }
}
