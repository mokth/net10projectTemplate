using ErpWeb.Model.Entities.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ErpWeb.Model.Configurations.Extensions;

public sealed class AdCompanyRuleBindingConfiguration : IEntityTypeConfiguration<AdCompanyRuleBinding>
{
    public void Configure(EntityTypeBuilder<AdCompanyRuleBinding> b)
    {
        b.ToTable("AdCompanyRuleBinding", t =>
        {
            t.HasCheckConstraint("CK_AdCompanyRuleBinding_Company", "LEN([CompanyCode]) BETWEEN 1 AND 5");
            t.HasCheckConstraint("CK_AdCompanyRuleBinding_Branch", "[BranchScope]=N'*' OR LEN([BranchScope]) BETWEEN 1 AND 5");
            t.HasCheckConstraint("CK_AdCompanyRuleBinding_Kind", "[DocumentKind] IN (N'SO',N'PO')");
            t.HasCheckConstraint("CK_AdCompanyRuleBinding_Version", "[BehaviorVersion] > 0");
            t.HasCheckConstraint("CK_AdCompanyRuleBinding_Priority", "[PriorityOverride] IS NULL OR [PriorityOverride] BETWEEN -10000 AND 10000");
        });
        b.HasKey(x => new { x.CompanyCode, x.BranchScope, x.ExtensionId, x.RuleId });
        b.Property(x => x.CompanyCode).HasMaxLength(5);
        b.Property(x => x.BranchScope).HasMaxLength(5);
        b.Property(x => x.ExtensionId).HasMaxLength(80);
        b.Property(x => x.RuleId).HasMaxLength(80);
        b.Property(x => x.DocumentKind).HasMaxLength(2).IsRequired();
        b.Property(x => x.RowVersion).IsRowVersion();
    }
}
