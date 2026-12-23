using ErpWeb.Model.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ErpWeb.Model.Configurations;

public sealed class AdDynamicReportConfiguration : IEntityTypeConfiguration<AdDynamicReport>
{
    public const int CompanyCodeLength = 5;
    public const int ReportIdLength = 64;
    public const int ReportNameLength = 150;
    public const int ModuleLength = 20;
    public const int SqlViewNameLength = 128;
    public const int ReportFileLength = 125;
    public const int ApprovedSourceStampLength = 64;

    public void Configure(EntityTypeBuilder<AdDynamicReport> builder)
    {
        builder.ToTable("AdDynamicReport", "dbo");
        builder.HasKey(e => new { e.CompanyCode, e.ReportId });

        builder.Property(e => e.CompanyCode)
            .HasMaxLength(CompanyCodeLength)
            .IsRequired();

        builder.Property(e => e.ReportId)
            .HasMaxLength(ReportIdLength)
            .IsRequired();

        builder.Property(e => e.ReportName)
            .HasMaxLength(ReportNameLength)
            .IsRequired();

        builder.Property(e => e.Module)
            .HasMaxLength(ModuleLength)
            .IsRequired();

        builder.Property(e => e.SqlViewName)
            .HasMaxLength(SqlViewNameLength)
            .IsRequired();

        builder.Property(e => e.ReportFile)
            .HasMaxLength(ReportFileLength);

        builder.Property(e => e.PolicyJson)
            .IsRequired();

        builder.Property(e => e.IsEnabled)
            .IsRequired()
            .HasDefaultValue(false);

        builder.Property(e => e.ApprovedSourceStamp)
            .HasMaxLength(ApprovedSourceStampLength)
            .IsUnicode(false);

        builder.Property(e => e.ModifiedByUid)
            .IsRequired();

        builder.Property(e => e.ModifiedUtc)
            .HasColumnType("datetime2(3)")
            .IsRequired();

        builder.Property(e => e.RowVersion)
            .IsRowVersion();

        builder.HasIndex(e => new { e.CompanyCode, e.Module, e.IsEnabled, e.ReportName, e.ReportId })
            .HasDatabaseName("IX_AdDynamicReport_Company_Module_Enabled_Name");
    }
}
