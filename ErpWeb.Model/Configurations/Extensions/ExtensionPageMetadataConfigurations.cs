using ErpWeb.Model.Entities;
using ErpWeb.Model.Entities.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ErpWeb.Model.Configurations.Extensions;

public sealed class AdExtensionMenuOwnershipConfiguration : IEntityTypeConfiguration<AdExtensionMenuOwnership>
{
    public void Configure(EntityTypeBuilder<AdExtensionMenuOwnership> b)
    {
        b.ToTable("AdExtensionMenuOwnership"); b.HasKey(x => x.MenuId);
        b.Property(x => x.MenuId).ValueGeneratedNever();
        b.Property(x => x.ExtensionId).HasMaxLength(80).IsRequired();
        b.Property(x => x.Version).HasMaxLength(40).IsRequired();
        b.Property(x => x.SourceDefinitionId).HasMaxLength(80).IsRequired();
        b.HasIndex(x => new { x.ExtensionId, x.SourceDefinitionId }).IsUnique().HasDatabaseName("UX_AdExtensionMenuOwnership_Definition");
        b.HasOne<Menu>().WithMany().HasForeignKey(x => x.MenuId).OnDelete(DeleteBehavior.Restrict);
    }
}
public sealed class AdCompanyPageBindingConfiguration : IEntityTypeConfiguration<AdCompanyPageBinding>
{
    public void Configure(EntityTypeBuilder<AdCompanyPageBinding> b)
    {
        b.ToTable("AdCompanyPageBinding", t =>
        {
            t.HasCheckConstraint("CK_AdCompanyPageBinding_Company", "LEN([CompanyCode]) BETWEEN 1 AND 5 AND [CompanyCode]<>N'*'");
            t.HasCheckConstraint("CK_AdCompanyPageBinding_Branch", "[BranchScope]=N'*' OR LEN([BranchScope]) BETWEEN 1 AND 5");
            t.HasCheckConstraint("CK_AdCompanyPageBinding_Kind", "[ScreenKind] IN (N'PAGE',N'LIST',N'ENTRY')");
            t.HasCheckConstraint("CK_AdCompanyPageBinding_Version", "[BehaviorVersion]>0");
        });
        b.HasKey(x => new { x.CompanyCode, x.BranchScope, x.LogicalMenuCode, x.ScreenKind });
        b.Property(x => x.CompanyCode).HasMaxLength(5);
        b.Property(x => x.BranchScope).HasMaxLength(5);
        b.Property(x => x.LogicalMenuCode).HasMaxLength(50);
        b.Property(x => x.ScreenKind).HasMaxLength(8);
        b.Property(x => x.ExtensionId).HasMaxLength(80).IsRequired();
        b.Property(x => x.PageId).HasMaxLength(80).IsRequired();
        b.Property(x => x.RowVersion).IsRowVersion();
    }
}
