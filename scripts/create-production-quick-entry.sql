/* ============================================================================
   ProductionV2 — Production Quick Entry additive schema
   Tables:
     - dbo.PrQuickEntryCreateIntent (durable create-idempotency mapping for
       Daily Output and Finished Good Receipt; survives hard deletion)
     - dbo.PrQuickEntryBatch        (workflow batch metadata)
     - dbo.PrQuickEntryAction       (per-document action state machine & CAS)
     - dbo.PrQuickEntryWorkingDraft (recoverable unsaved operator working draft)

   Additive metadata only. Zero changes to costing, stock ledger, WIP, QA,
   or posting/rollback tables. Idempotent and safe to re-run.
   ============================================================================ */

SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

/* ── dbo.PrQuickEntryCreateIntent ──────────────────────────────────────────── */

IF OBJECT_ID(N'dbo.PrQuickEntryCreateIntent', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.PrQuickEntryCreateIntent
    (
        UID                      bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_PrQuickEntryCreateIntent PRIMARY KEY,
        CompanyCode              nvarchar(5)          NOT NULL,
        BranchCode               nvarchar(5)          NOT NULL,
        DocumentKind             nvarchar(20)         NOT NULL,
        CreateRequestId          nvarchar(64)         NOT NULL,
        FingerprintVersion       int                  NOT NULL CONSTRAINT DF_PrQuickEntryCreateIntent_FpVer DEFAULT (1),
        RequestFingerprint       varchar(64)          NOT NULL,
        AuthoritativeDocumentId  bigint               NOT NULL,
        AuthoritativeDocumentNo  nvarchar(30)         NOT NULL,
        OriginalDocumentRevision int                  NOT NULL,
        OriginalRowVersion       varbinary(8)         NOT NULL,
        BatchActionId            bigint               NULL,
        CreatedDate              datetime2            NOT NULL,
        CreatedBy                nvarchar(10)         NOT NULL,
        CONSTRAINT CK_PrQuickEntryCreateIntent_Kind
            CHECK ([DocumentKind] IN (N'DAILY_OUTPUT', N'FG_RECEIPT')),
        CONSTRAINT CK_PrQuickEntryCreateIntent_Revision
            CHECK ([OriginalDocumentRevision] > 0)
    );
END;
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = N'UQ_PrQuickEntryCreateIntent_Scope_Kind_Request'
      AND object_id = OBJECT_ID(N'dbo.PrQuickEntryCreateIntent'))
BEGIN
    CREATE UNIQUE INDEX UQ_PrQuickEntryCreateIntent_Scope_Kind_Request
        ON dbo.PrQuickEntryCreateIntent (CompanyCode, BranchCode, DocumentKind, CreateRequestId);
END;
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = N'IX_PrQuickEntryCreateIntent_Doc'
      AND object_id = OBJECT_ID(N'dbo.PrQuickEntryCreateIntent'))
BEGIN
    CREATE INDEX IX_PrQuickEntryCreateIntent_Doc
        ON dbo.PrQuickEntryCreateIntent (CompanyCode, BranchCode, DocumentKind, AuthoritativeDocumentId);
END;
GO

/* ── dbo.PrQuickEntryBatch ─────────────────────────────────────────────────── */

IF OBJECT_ID(N'dbo.PrQuickEntryBatch', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.PrQuickEntryBatch
    (
        UID                  bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_PrQuickEntryBatch PRIMARY KEY,
        BatchKey             nvarchar(32)         NOT NULL,
        CompanyCode          nvarchar(5)          NOT NULL,
        BranchCode           nvarchar(5)          NOT NULL,
        BatchKind            nvarchar(20)         NOT NULL,
        Status               nvarchar(20)         NOT NULL,
        EffectiveDate        datetime2            NOT NULL,
        ShiftCode            nvarchar(20)         NULL,
        WorkCentreCode       nvarchar(30)         NULL,
        DefaultOperatorCode  nvarchar(30)         NULL,
        DefaultWarehouseCode nvarchar(20)         NULL,
        DefaultLocationCode  nvarchar(20)         NULL,
        RequestedMode        nvarchar(20)         NOT NULL,
        TotalActions         int                  NOT NULL CONSTRAINT DF_PrQuickEntryBatch_Total DEFAULT (0),
        SavedCount           int                  NOT NULL CONSTRAINT DF_PrQuickEntryBatch_Saved DEFAULT (0),
        PostedCount          int                  NOT NULL CONSTRAINT DF_PrQuickEntryBatch_Posted DEFAULT (0),
        BlockedCount         int                  NOT NULL CONSTRAINT DF_PrQuickEntryBatch_Blocked DEFAULT (0),
        UnknownCount         int                  NOT NULL CONSTRAINT DF_PrQuickEntryBatch_Unknown DEFAULT (0),
        CreatedDate          datetime2            NOT NULL,
        CreatedBy            nvarchar(10)         NOT NULL,
        ModifiedDate         datetime2            NULL,
        ModifiedBy           nvarchar(10)         NULL,
        RowVersion           rowversion           NOT NULL,
        CONSTRAINT CK_PrQuickEntryBatch_Kind
            CHECK ([BatchKind] IN (N'DAILY_OUTPUT', N'FG_RECEIPT')),
        CONSTRAINT CK_PrQuickEntryBatch_Mode
            CHECK ([RequestedMode] IN (N'SAVE_ONLY', N'POST_ONLY', N'SAVE_AND_POST')),
        CONSTRAINT CK_PrQuickEntryBatch_Status
            CHECK ([Status] IN (N'PREPARED', N'RUNNING', N'COMPLETED', N'PARTIAL', N'FAILED', N'NEEDS_REVIEW'))
    );
END;
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = N'UQ_PrQuickEntryBatch_Key'
      AND object_id = OBJECT_ID(N'dbo.PrQuickEntryBatch'))
BEGIN
    CREATE UNIQUE INDEX UQ_PrQuickEntryBatch_Key
        ON dbo.PrQuickEntryBatch (CompanyCode, BranchCode, BatchKey);
END;
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = N'IX_PrQuickEntryBatch_Scope_Owner_Date'
      AND object_id = OBJECT_ID(N'dbo.PrQuickEntryBatch'))
BEGIN
    CREATE INDEX IX_PrQuickEntryBatch_Scope_Owner_Date
        ON dbo.PrQuickEntryBatch (CompanyCode, BranchCode, CreatedBy, CreatedDate DESC);
END;
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = N'IX_PrQuickEntryBatch_Scope_Status'
      AND object_id = OBJECT_ID(N'dbo.PrQuickEntryBatch'))
BEGIN
    CREATE INDEX IX_PrQuickEntryBatch_Scope_Status
        ON dbo.PrQuickEntryBatch (CompanyCode, BranchCode, BatchKind, Status, CreatedDate DESC);
END;
GO

/* ── dbo.PrQuickEntryAction ────────────────────────────────────────────────── */

IF OBJECT_ID(N'dbo.PrQuickEntryAction', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.PrQuickEntryAction
    (
        UID                      bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_PrQuickEntryAction PRIMARY KEY,
        BatchID                  bigint               NOT NULL,
        ActionKey                nvarchar(32)         NOT NULL,
        ClientRowKey             nvarchar(32)         NOT NULL,
        SequenceNo               int                  NOT NULL,
        CompanyCode              nvarchar(5)          NOT NULL,
        BranchCode               nvarchar(5)          NOT NULL,
        DocumentKind             nvarchar(20)         NOT NULL,
        GroupKey                 nvarchar(100)        NULL,
        ChunkIndex               int                  NOT NULL CONSTRAINT DF_PrQuickEntryAction_Chunk DEFAULT (0),
        WorkOrderID              bigint               NOT NULL,
        WorkOrderNo              nvarchar(30)         NOT NULL,
        WorkOrderOperationID     bigint               NULL,
        OperationCode            nvarchar(30)         NULL,
        WorkCentreCode           nvarchar(30)         NULL,
        StageSequence            int                  NOT NULL CONSTRAINT DF_PrQuickEntryAction_StageSeq DEFAULT (0),
        ProcessSequence          int                  NOT NULL CONSTRAINT DF_PrQuickEntryAction_ProcSeq DEFAULT (0),
        EffectiveDate            datetime2            NOT NULL,
        FrozenPayloadJson        nvarchar(max)        NOT NULL,
        PayloadHash              varchar(64)          NOT NULL,
        Status                   nvarchar(30)         NOT NULL,
        CreateRequestId          nvarchar(64)         NOT NULL,
        PostRequestId            nvarchar(64)         NULL,
        AuthoritativeDocumentId  bigint               NULL,
        AuthoritativeDocumentNo  nvarchar(30)         NULL,
        OriginalDocumentRevision int                  NULL,
        OriginalRowVersion       varbinary(8)         NULL,
        ConfirmedDocumentRevision int                 NULL,
        ConfirmedRowVersion      varbinary(8)         NULL,
        CurrentDocumentStatus    nvarchar(20)         NULL,
        CurrentDocumentRevision  int                  NULL,
        CurrentRowVersion        varbinary(8)         NULL,
        ClaimToken               nvarchar(32)         NULL,
        ClaimGeneration          int                  NOT NULL CONSTRAINT DF_PrQuickEntryAction_ClaimGen DEFAULT (0),
        ClaimedAtUtc             datetime2            NULL,
        AttemptCount             int                  NOT NULL CONSTRAINT DF_PrQuickEntryAction_Attempts DEFAULT (0),
        LastAttemptAtUtc         datetime2            NULL,
        ErrorCategory            nvarchar(30)         NULL,
        LastError                nvarchar(500)        NULL,
        CreatedDate              datetime2            NOT NULL,
        CreatedBy                nvarchar(10)         NOT NULL,
        ModifiedDate             datetime2            NULL,
        ModifiedBy               nvarchar(10)         NULL,
        RowVersion               rowversion           NOT NULL,
        CONSTRAINT FK_PrQuickEntryAction_Batch
            FOREIGN KEY (BatchID) REFERENCES dbo.PrQuickEntryBatch (UID),
        CONSTRAINT CK_PrQuickEntryAction_Kind
            CHECK ([DocumentKind] IN (N'DAILY_OUTPUT', N'FG_RECEIPT')),
        CONSTRAINT CK_PrQuickEntryAction_Status
            CHECK ([Status] IN (
                N'PREPARED', N'CREATING', N'DRAFT_SAVED', N'POSTING', N'POSTED',
                N'VALIDATION_FAILED', N'POST_BLOCKED', N'OUTCOME_UNKNOWN',
                N'RECONCILED_NO_COMMIT', N'DRAFT_CHANGED', N'ARCHIVED',
                N'REVERSED', N'NEEDS_MANUAL_REVIEW'))
    );
END;
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = N'UQ_PrQuickEntryAction_Key'
      AND object_id = OBJECT_ID(N'dbo.PrQuickEntryAction'))
BEGIN
    CREATE UNIQUE INDEX UQ_PrQuickEntryAction_Key
        ON dbo.PrQuickEntryAction (CompanyCode, BranchCode, ActionKey);
END;
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = N'UQ_PrQuickEntryAction_CreateRequest'
      AND object_id = OBJECT_ID(N'dbo.PrQuickEntryAction'))
BEGIN
    CREATE UNIQUE INDEX UQ_PrQuickEntryAction_CreateRequest
        ON dbo.PrQuickEntryAction (CompanyCode, BranchCode, DocumentKind, CreateRequestId);
END;
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = N'IX_PrQuickEntryAction_Batch_Seq'
      AND object_id = OBJECT_ID(N'dbo.PrQuickEntryAction'))
BEGIN
    CREATE INDEX IX_PrQuickEntryAction_Batch_Seq
        ON dbo.PrQuickEntryAction (BatchID, SequenceNo);
END;
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = N'IX_PrQuickEntryAction_Scope_Status'
      AND object_id = OBJECT_ID(N'dbo.PrQuickEntryAction'))
BEGIN
    CREATE INDEX IX_PrQuickEntryAction_Scope_Status
        ON dbo.PrQuickEntryAction (CompanyCode, BranchCode, Status, CreatedDate DESC);
END;
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = N'IX_PrQuickEntryAction_Doc'
      AND object_id = OBJECT_ID(N'dbo.PrQuickEntryAction'))
BEGIN
    CREATE INDEX IX_PrQuickEntryAction_Doc
        ON dbo.PrQuickEntryAction (CompanyCode, BranchCode, DocumentKind, AuthoritativeDocumentId);
END;
GO

/* ── dbo.PrQuickEntryWorkingDraft ──────────────────────────────────────────── */

IF OBJECT_ID(N'dbo.PrQuickEntryWorkingDraft', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.PrQuickEntryWorkingDraft
    (
        UID         bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_PrQuickEntryWorkingDraft PRIMARY KEY,
        CompanyCode nvarchar(5)          NOT NULL,
        BranchCode  nvarchar(5)          NOT NULL,
        OwnerUserId nvarchar(10)         NOT NULL,
        DraftKind   nvarchar(20)         NOT NULL,
        PayloadJson nvarchar(max)        NOT NULL,
        UpdatedDate datetime2            NOT NULL,
        RowVersion  rowversion           NOT NULL,
        CONSTRAINT CK_PrQuickEntryWorkingDraft_Kind
            CHECK ([DraftKind] IN (N'DAILY_OUTPUT', N'FG_RECEIPT'))
    );
END;
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = N'UQ_PrQuickEntryWorkingDraft_Scope_Owner_Kind'
      AND object_id = OBJECT_ID(N'dbo.PrQuickEntryWorkingDraft'))
BEGIN
    CREATE UNIQUE INDEX UQ_PrQuickEntryWorkingDraft_Scope_Owner_Kind
        ON dbo.PrQuickEntryWorkingDraft (CompanyCode, BranchCode, OwnerUserId, DraftKind);
END;
GO

PRINT N'Production Quick Entry additive schema ensured.';
GO
