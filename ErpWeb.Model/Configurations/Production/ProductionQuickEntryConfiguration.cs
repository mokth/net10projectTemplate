using ErpWeb.Model.Entities.Production;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ErpWeb.Model.Configurations.Production;

public sealed class ProductionQuickEntryConfiguration :
    IEntityTypeConfiguration<ProductionQuickEntryCreateIntent>,
    IEntityTypeConfiguration<ProductionQuickEntryBatch>,
    IEntityTypeConfiguration<ProductionQuickEntryAction>,
    IEntityTypeConfiguration<ProductionQuickEntryWorkingDraft>
{
    public void Configure(EntityTypeBuilder<ProductionQuickEntryCreateIntent> builder)
    {
        builder.ToTable("PrQuickEntryCreateIntent", table =>
        {
            table.HasCheckConstraint(
                "CK_PrQuickEntryCreateIntent_Kind",
                "[DocumentKind] IN ('DAILY_OUTPUT', 'FG_RECEIPT')");
            table.HasCheckConstraint(
                "CK_PrQuickEntryCreateIntent_Revision",
                "[OriginalDocumentRevision] > 0");
        });

        builder.HasKey(x => x.Uid);
        builder.Property(x => x.Uid).HasColumnName("UID").ValueGeneratedOnAdd();
        builder.Property(x => x.CompanyCode).HasMaxLength(5).IsRequired();
        builder.Property(x => x.BranchCode).HasMaxLength(5).IsRequired();
        builder.Property(x => x.DocumentKind).HasMaxLength(20).IsRequired();
        builder.Property(x => x.CreateRequestId).HasMaxLength(64).IsRequired();
        builder.Property(x => x.FingerprintVersion).HasDefaultValue(1);
        builder.Property(x => x.RequestFingerprint).HasMaxLength(64).IsUnicode(false).IsRequired();
        builder.Property(x => x.AuthoritativeDocumentNo).HasMaxLength(30).IsRequired();
        builder.Property(x => x.OriginalRowVersion).HasMaxLength(8).IsRequired();
        builder.Property(x => x.CreatedDate).HasColumnType("datetime2");
        builder.Property(x => x.CreatedBy).HasMaxLength(10).IsRequired();

        builder.HasIndex(x => new { x.CompanyCode, x.BranchCode, x.DocumentKind, x.CreateRequestId })
            .IsUnique()
            .HasDatabaseName("UQ_PrQuickEntryCreateIntent_Scope_Kind_Request");
        builder.HasIndex(x => new { x.CompanyCode, x.BranchCode, x.DocumentKind, x.AuthoritativeDocumentId })
            .HasDatabaseName("IX_PrQuickEntryCreateIntent_Doc");
    }

    public void Configure(EntityTypeBuilder<ProductionQuickEntryBatch> builder)
    {
        builder.ToTable("PrQuickEntryBatch", table =>
        {
            table.HasCheckConstraint(
                "CK_PrQuickEntryBatch_Kind",
                "[BatchKind] IN ('DAILY_OUTPUT', 'FG_RECEIPT')");
            table.HasCheckConstraint(
                "CK_PrQuickEntryBatch_Mode",
                "[RequestedMode] IN ('SAVE_ONLY', 'POST_ONLY', 'SAVE_AND_POST')");
            table.HasCheckConstraint(
                "CK_PrQuickEntryBatch_Status",
                "[Status] IN ('PREPARED', 'RUNNING', 'COMPLETED', 'PARTIAL', 'FAILED', 'NEEDS_REVIEW')");
        });

        builder.HasKey(x => x.Uid);
        builder.Property(x => x.Uid).HasColumnName("UID").ValueGeneratedOnAdd();
        builder.Property(x => x.BatchKey).HasMaxLength(32).IsRequired();
        builder.Property(x => x.CompanyCode).HasMaxLength(5).IsRequired();
        builder.Property(x => x.BranchCode).HasMaxLength(5).IsRequired();
        builder.Property(x => x.BatchKind).HasMaxLength(20).IsRequired();
        builder.Property(x => x.Status).HasMaxLength(20).IsRequired();
        builder.Property(x => x.EffectiveDate).HasColumnType("datetime2");
        builder.Property(x => x.ShiftCode).HasMaxLength(20);
        builder.Property(x => x.WorkCentreCode).HasMaxLength(30);
        builder.Property(x => x.DefaultOperatorCode).HasMaxLength(30);
        builder.Property(x => x.DefaultWarehouseCode).HasMaxLength(20);
        builder.Property(x => x.DefaultLocationCode).HasMaxLength(20);
        builder.Property(x => x.RequestedMode).HasMaxLength(20).IsRequired();
        builder.Property(x => x.CreatedDate).HasColumnType("datetime2");
        builder.Property(x => x.CreatedBy).HasMaxLength(10).IsRequired();
        builder.Property(x => x.ModifiedDate).HasColumnType("datetime2");
        builder.Property(x => x.ModifiedBy).HasMaxLength(10);
        builder.Property(x => x.RowVersion).IsRowVersion();

        builder.HasIndex(x => new { x.CompanyCode, x.BranchCode, x.BatchKey })
            .IsUnique()
            .HasDatabaseName("UQ_PrQuickEntryBatch_Key");
        builder.HasIndex(x => new { x.CompanyCode, x.BranchCode, x.CreatedBy, x.CreatedDate })
            .HasDatabaseName("IX_PrQuickEntryBatch_Scope_Owner_Date");
        builder.HasIndex(x => new { x.CompanyCode, x.BranchCode, x.BatchKind, x.Status, x.CreatedDate })
            .HasDatabaseName("IX_PrQuickEntryBatch_Scope_Status");
    }

    public void Configure(EntityTypeBuilder<ProductionQuickEntryAction> builder)
    {
        builder.ToTable("PrQuickEntryAction", table =>
        {
            table.HasCheckConstraint(
                "CK_PrQuickEntryAction_Kind",
                "[DocumentKind] IN ('DAILY_OUTPUT', 'FG_RECEIPT')");
            table.HasCheckConstraint(
                "CK_PrQuickEntryAction_Status",
                "[Status] IN ('PREPARED', 'CREATING', 'DRAFT_SAVED', 'POSTING', 'POSTED', 'VALIDATION_FAILED', 'POST_BLOCKED', 'OUTCOME_UNKNOWN', 'RECONCILED_NO_COMMIT', 'DRAFT_CHANGED', 'ARCHIVED', 'REVERSED', 'NEEDS_MANUAL_REVIEW')");
        });

        builder.HasKey(x => x.Uid);
        builder.Property(x => x.Uid).HasColumnName("UID").ValueGeneratedOnAdd();
        builder.Property(x => x.BatchId).HasColumnName("BatchID");
        builder.Property(x => x.ActionKey).HasMaxLength(32).IsRequired();
        builder.Property(x => x.ClientRowKey).HasMaxLength(32).IsRequired();
        builder.Property(x => x.CompanyCode).HasMaxLength(5).IsRequired();
        builder.Property(x => x.BranchCode).HasMaxLength(5).IsRequired();
        builder.Property(x => x.DocumentKind).HasMaxLength(20).IsRequired();
        builder.Property(x => x.GroupKey).HasMaxLength(100);
        builder.Property(x => x.WorkOrderId).HasColumnName("WorkOrderID");
        builder.Property(x => x.WorkOrderNo).HasMaxLength(30).IsRequired();
        builder.Property(x => x.WorkOrderOperationId).HasColumnName("WorkOrderOperationID");
        builder.Property(x => x.OperationCode).HasMaxLength(30);
        builder.Property(x => x.WorkCentreCode).HasMaxLength(30);
        builder.Property(x => x.EffectiveDate).HasColumnType("datetime2");
        builder.Property(x => x.FrozenPayloadJson).IsRequired();
        builder.Property(x => x.PayloadHash).HasMaxLength(64).IsUnicode(false).IsRequired();
        builder.Property(x => x.Status).HasMaxLength(30).IsRequired();
        builder.Property(x => x.CreateRequestId).HasMaxLength(64).IsRequired();
        builder.Property(x => x.PostRequestId).HasMaxLength(64);
        builder.Property(x => x.AuthoritativeDocumentNo).HasMaxLength(30);
        builder.Property(x => x.OriginalRowVersion).HasMaxLength(8);
        builder.Property(x => x.ConfirmedRowVersion).HasMaxLength(8);
        builder.Property(x => x.CurrentDocumentStatus).HasMaxLength(20);
        builder.Property(x => x.CurrentRowVersion).HasMaxLength(8);
        builder.Property(x => x.ClaimToken).HasMaxLength(32);
        builder.Property(x => x.ClaimedAtUtc).HasColumnType("datetime2");
        builder.Property(x => x.LastAttemptAtUtc).HasColumnType("datetime2");
        builder.Property(x => x.ErrorCategory).HasMaxLength(30);
        builder.Property(x => x.LastError).HasMaxLength(500);
        builder.Property(x => x.CreatedDate).HasColumnType("datetime2");
        builder.Property(x => x.CreatedBy).HasMaxLength(10).IsRequired();
        builder.Property(x => x.ModifiedDate).HasColumnType("datetime2");
        builder.Property(x => x.ModifiedBy).HasMaxLength(10);
        builder.Property(x => x.RowVersion).IsRowVersion();

        builder.HasOne(x => x.Batch)
            .WithMany(x => x.Actions)
            .HasForeignKey(x => x.BatchId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(x => new { x.CompanyCode, x.BranchCode, x.ActionKey })
            .IsUnique()
            .HasDatabaseName("UQ_PrQuickEntryAction_Key");
        builder.HasIndex(x => new { x.CompanyCode, x.BranchCode, x.DocumentKind, x.CreateRequestId })
            .IsUnique()
            .HasDatabaseName("UQ_PrQuickEntryAction_CreateRequest");
        builder.HasIndex(x => new { x.BatchId, x.SequenceNo })
            .HasDatabaseName("IX_PrQuickEntryAction_Batch_Seq");
        builder.HasIndex(x => new { x.CompanyCode, x.BranchCode, x.Status, x.CreatedDate })
            .HasDatabaseName("IX_PrQuickEntryAction_Scope_Status");
        builder.HasIndex(x => new { x.CompanyCode, x.BranchCode, x.DocumentKind, x.AuthoritativeDocumentId })
            .HasDatabaseName("IX_PrQuickEntryAction_Doc");
    }

    public void Configure(EntityTypeBuilder<ProductionQuickEntryWorkingDraft> builder)
    {
        builder.ToTable("PrQuickEntryWorkingDraft", table =>
        {
            table.HasCheckConstraint(
                "CK_PrQuickEntryWorkingDraft_Kind",
                "[DraftKind] IN ('DAILY_OUTPUT', 'FG_RECEIPT')");
        });

        builder.HasKey(x => x.Uid);
        builder.Property(x => x.Uid).HasColumnName("UID").ValueGeneratedOnAdd();
        builder.Property(x => x.CompanyCode).HasMaxLength(5).IsRequired();
        builder.Property(x => x.BranchCode).HasMaxLength(5).IsRequired();
        builder.Property(x => x.OwnerUserId).HasMaxLength(10).IsRequired();
        builder.Property(x => x.DraftKind).HasMaxLength(20).IsRequired();
        builder.Property(x => x.PayloadJson).IsRequired();
        builder.Property(x => x.UpdatedDate).HasColumnType("datetime2");
        builder.Property(x => x.RowVersion).IsRowVersion();

        builder.HasIndex(x => new { x.CompanyCode, x.BranchCode, x.OwnerUserId, x.DraftKind })
            .IsUnique()
            .HasDatabaseName("UQ_PrQuickEntryWorkingDraft_Scope_Owner_Kind");
    }
}
