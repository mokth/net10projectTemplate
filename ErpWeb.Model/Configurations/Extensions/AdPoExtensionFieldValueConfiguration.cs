using ErpWeb.Model.Entities.Extensions;
using ErpWeb.Model.Entities.Purchase;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ErpWeb.Model.Configurations.Extensions;

public sealed class AdPoExtensionFieldValueConfiguration : IEntityTypeConfiguration<AdPoExtensionFieldValue>
{
    public void Configure(EntityTypeBuilder<AdPoExtensionFieldValue> b)
    {
        b.ToTable("AdPoExtensionFieldValue", t =>
        {
            t.HasCheckConstraint("CK_AdPoExtensionFieldValue_Type", "([Kind] = 'Text' AND [TextValue] IS NOT NULL AND [BooleanValue] IS NULL AND [DateValue] IS NULL AND [DecimalValue] IS NULL) OR ([Kind] = 'Boolean' AND [TextValue] IS NULL AND [BooleanValue] IS NOT NULL AND [DateValue] IS NULL AND [DecimalValue] IS NULL) OR ([Kind] = 'Date' AND [TextValue] IS NULL AND [BooleanValue] IS NULL AND [DateValue] IS NOT NULL AND [DecimalValue] IS NULL) OR ([Kind] = 'Decimal' AND [TextValue] IS NULL AND [BooleanValue] IS NULL AND [DateValue] IS NULL AND [DecimalValue] IS NOT NULL)");
            t.HasCheckConstraint("CK_AdPoExtensionFieldValue_Behavior", "[BehaviorVersion] > 0 AND [PORelNo] > 0");
        });
        b.HasKey(x => new { x.CompanyCode, x.BranchCode, x.PoNo, x.PoRelNo, x.ExtensionId, x.FieldId });
        b.Property(x => x.CompanyCode).HasMaxLength(10);
        b.Property(x => x.BranchCode).HasMaxLength(10);
        b.Property(x => x.PoNo).HasColumnName("PONo").HasMaxLength(30);
        b.Property(x => x.PoRelNo).HasColumnName("PORelNo");
        b.Property(x => x.ExtensionId).HasMaxLength(80);
        b.Property(x => x.FieldId).HasMaxLength(60);
        b.Property(x => x.PackageVersion).HasMaxLength(40).IsRequired();
        b.Property(x => x.CatalogueSha256).HasMaxLength(64).IsUnicode(false).IsRequired();
        b.Property(x => x.Label).HasMaxLength(100).IsRequired();
        b.Property(x => x.Kind).HasMaxLength(10).IsUnicode(false).IsRequired();
        b.Property(x => x.TextValue).HasMaxLength(200);
        b.Property(x => x.DateValue).HasColumnType("date");
        b.Property(x => x.DecimalValue).HasPrecision(18, 4);
        b.Property(x => x.CreatedBy).HasMaxLength(100).IsRequired();
        b.Property(x => x.ModifiedBy).HasMaxLength(100).IsRequired();
        b.HasOne<PoOrder>().WithMany().HasForeignKey(x => new { x.CompanyCode, x.BranchCode, x.PoNo, x.PoRelNo })
            .OnDelete(DeleteBehavior.Cascade).HasConstraintName("FK_AdPoExtensionFieldValue_POOrder");
    }
}
