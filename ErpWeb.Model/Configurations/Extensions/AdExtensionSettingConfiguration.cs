using ErpWeb.Model.Entities.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ErpWeb.Model.Configurations.Extensions;

public sealed class AdExtensionSettingConfiguration : IEntityTypeConfiguration<AdExtensionSetting>
{
    public void Configure(EntityTypeBuilder<AdExtensionSetting> b)
    {
        b.ToTable("AdExtensionSetting", t =>
        {
            t.HasCheckConstraint("CK_AdExtensionSetting_Company", "LEN([CompanyCode]) BETWEEN 1 AND 5");
            t.HasCheckConstraint("CK_AdExtensionSetting_Branch", "[BranchScope] = N'*' OR LEN([BranchScope]) BETWEEN 1 AND 5");
        });
        b.HasKey(x => new { x.CompanyCode, x.BranchScope, x.ExtensionId, x.SettingKey });
        b.Property(x => x.CompanyCode).HasMaxLength(5);
        b.Property(x => x.BranchScope).HasMaxLength(5);
        b.Property(x => x.ExtensionId).HasMaxLength(80);
        b.Property(x => x.SettingKey).HasMaxLength(80);
        b.Property(x => x.Version).HasMaxLength(40).IsRequired();
        b.Property(x => x.Value).HasMaxLength(1000).IsRequired();
        b.Property(x => x.RowVersion).IsRowVersion();
        b.HasOne<AdExtensionPackage>().WithMany().HasForeignKey(x => new { x.ExtensionId, x.Version })
            .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_AdExtensionSetting_Package");
        b.HasIndex(x => new { x.ExtensionId, x.Version }).HasDatabaseName("IX_AdExtensionSetting_Package");
    }
}
