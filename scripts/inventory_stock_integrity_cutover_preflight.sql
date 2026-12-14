-- Inventory stock integrity cutover preflight (Gate A / Gate B)
-- Read-only review for a restored staging database; do not run it against operational ERPWeb.
-- Set @Company / @Branch and verify the printed database and scope before interpreting results.
-- Findings are review candidates, not automatic repair instructions or a production approval.

DECLARE @Company nvarchar(5) = NULL; -- Set the intended company before running.
DECLARE @Branch  nvarchar(5) = NULL; -- Set the intended branch before running.

IF UPPER(DB_NAME()) = N'ERPWEB'
    THROW 51621, 'This staging preflight cannot run against a database named ERPWeb.', 1;
IF NULLIF(LTRIM(RTRIM(@Company)), N'') IS NULL OR NULLIF(LTRIM(RTRIM(@Branch)), N'') IS NULL
    THROW 51622, 'Set both company and branch before running the staging preflight.', 1;
SET @Company = LTRIM(RTRIM(@Company));
SET @Branch = LTRIM(RTRIM(@Branch));

PRINT N'Database: ' + DB_NAME() + N'; company: ' + @Company + N'; branch: ' + @Branch;

/* Posting code names these indexes explicitly. METADATA_MATCH covers only the
   properties compared here, not column types, plans, permissions, or readiness.
   A missing object may also be invisible to the executing principal. */
PRINT '=== Posting schema metadata (review differences and definitions) ===';
;WITH ExpectedIndexes AS
(
    SELECT * FROM (VALUES
        (N'IvTrxBatch', N'IX_IvTrxBatch_Company_Branch_TrxType_RefNo', N'CompanyCode,BranchCode,TrxType,RefNo', 0, N'', N'NONE'),
        (N'PoCdn', N'IX_PoCdn_Company_Branch_InvNo', N'CompanyCode,BranchCode,InvNo', 0, N'', N'NONE'),
        (N'POInvoice', N'IX_POInvoice_Company_Branch_InvNo', N'CompanyCode,BranchCode,InvNo', 0, N'', N'NONE'),
        (N'POVendorByItem', N'IX_POVendorByItem_Company_ICode_Vendor', N'CompanyCode,ICode,Vendor', 0, N'', N'NONE'),
        (N'SaCurrRate', N'IX_SaCurrRate_CurrCode_Dates', N'CurrCode,SDate,EDate', 0, N'', N'NONE'),
        (N'SaDocApplication', N'IX_SaDocApplication_RelatedSO', N'CompanyCode,BranchCode,TargetDocType,RelatedSONo,RelatedCustRel,RelatedSOLine', 0, N'AppliedQty', N'NONE'),
        (N'SaDocApplication', N'IX_SaDocApplication_Source', N'CompanyCode,BranchCode,SourceDocType,SourceDocId,SourceCustRel,SourceLineId', 0, N'AppliedQty,TargetDocId,TargetDocType,TargetLineId', N'NONE'),
        (N'SaDocApplication', N'UQ_SaDocApplication_SourceTarget', N'CompanyCode,BranchCode,SourceDocType,SourceDocId,SourceCustRel,SourceLineId,TargetDocType,TargetDocId,TargetLineId', 1, N'', N'NONE'),
        (N'SaDocApplication', N'UQ_SaDocApplication_TargetLine', N'CompanyCode,BranchCode,TargetDocType,TargetDocId,TargetLineId', 1, N'AppliedQty,RelatedCustRel,RelatedSOLine,RelatedSONo,SourceDocId,SourceDocType,SourceLineId,TargetCustRel', N'NONE'),
        (N'StockLedgerEpoch', N'UQ_StockLedgerEpoch_ActiveBranch', N'CompanyCode,BranchCode,Status', 1, N'', N'ACTIVE'),
        (N'AdSmParam', N'UQ_AdSmParam_Key', N'ModuleCode,ParamKey,ScopeCode,CompanyCode,BranchCode', 1, N'', N'NONE')
    ) AS e(TableName, IndexName, ExpectedKeys, ExpectedUnique, ExpectedIncludes, ExpectedFilter)
)
SELECT N'STAGING_SCHEMA_INDEX' AS Finding, e.IndexName AS [Reference],
       CASE
         WHEN i.index_id IS NULL THEN N'MISSING_OR_NOT_VISIBLE'
         WHEN i.type <> 2 OR i.is_disabled = 1 OR i.is_hypothetical = 1 OR i.ignore_dup_key = 1
           OR i.is_unique <> e.ExpectedUnique
           OR UPPER(COALESCE(k.KeyColumns, N'')) <> UPPER(e.ExpectedKeys)
           OR UPPER(COALESCE(inc.IncludeColumns, N'')) <> UPPER(e.ExpectedIncludes)
           OR EXISTS (SELECT 1 FROM sys.index_columns d
                      WHERE d.object_id = i.object_id AND d.index_id = i.index_id
                        AND d.key_ordinal > 0 AND d.is_descending_key = 1)
           OR (e.ExpectedFilter = N'NONE' AND i.has_filter <> 0)
           OR (e.ExpectedFilter = N'ACTIVE' AND
               (i.has_filter <> 1 OR f.NormalizedFilter IS NULL OR
                CHARINDEX(N'[STATUS]', UPPER(i.filter_definition)) = 0 OR
                CHARINDEX(N'''ACTIVE''', UPPER(i.filter_definition)) = 0 OR
                f.NormalizedFilter NOT IN (N'STATUS=N''ACTIVE''', N'STATUS=''ACTIVE''')))
           THEN N'REVIEW'
         ELSE N'METADATA_MATCH'
       END AS [Status],
       e.TableName, e.ExpectedKeys, k.KeyColumns AS ActualKeys,
       e.ExpectedUnique, i.is_unique AS ActualUnique,
       e.ExpectedIncludes, inc.IncludeColumns AS ActualIncludes,
       e.ExpectedFilter, i.has_filter, i.filter_definition, i.type_desc,
       i.is_disabled, i.is_hypothetical, i.ignore_dup_key
FROM ExpectedIndexes e
LEFT JOIN sys.schemas s ON s.name = N'dbo'
LEFT JOIN sys.tables t ON t.schema_id = s.schema_id AND t.name = e.TableName
LEFT JOIN sys.indexes i ON i.object_id = t.object_id AND i.name = e.IndexName
OUTER APPLY
(
    SELECT STUFF((SELECT N',' + c.name
                  FROM sys.index_columns ic
                  JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                  WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal > 0
                  ORDER BY ic.key_ordinal FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 1, N'') AS KeyColumns
) k
OUTER APPLY
(
    SELECT STUFF((SELECT N',' + c.name
                  FROM sys.index_columns ic
                  JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                  WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 1
                  ORDER BY c.name FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 1, N'') AS IncludeColumns
) inc
OUTER APPLY
(
    SELECT UPPER(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(
        i.filter_definition, N' ', N''), N'[', N''), N']', N''), N'(', N''), N')', N''),
        NCHAR(9), N''), NCHAR(10), N''), NCHAR(13), N'')) AS NormalizedFilter
) f
ORDER BY e.IndexName;

/* Metadata can describe the trigger, but only a definition review can confirm
   that it rejects both mutations. Compare with create-stock-valuation-ledger.sql. */
SELECT N'STAGING_SCHEMA_TRIGGER' AS Finding, N'TR_StockValuationFact_Immutable' AS [Reference],
       CASE WHEN tr.object_id IS NULL THEN N'MISSING_OR_NOT_VISIBLE'
            WHEN tr.is_disabled = 1 OR tr.is_instead_of_trigger <> 1 OR OBJECT_DEFINITION(tr.object_id) IS NULL
              OR NOT EXISTS (SELECT 1 FROM sys.trigger_events te WHERE te.object_id = tr.object_id AND te.type_desc = N'UPDATE')
              OR NOT EXISTS (SELECT 1 FROM sys.trigger_events te WHERE te.object_id = tr.object_id AND te.type_desc = N'DELETE')
              THEN N'REVIEW'
            ELSE N'COMPARE_DEFINITION' END AS [Status],
       tr.is_disabled, tr.is_instead_of_trigger,
       CASE WHEN EXISTS (SELECT 1 FROM sys.trigger_events te WHERE te.object_id = tr.object_id AND te.type_desc = N'UPDATE') THEN 1 ELSE 0 END AS HandlesUpdate,
       CASE WHEN EXISTS (SELECT 1 FROM sys.trigger_events te WHERE te.object_id = tr.object_id AND te.type_desc = N'DELETE') THEN 1 ELSE 0 END AS HandlesDelete,
       OBJECT_DEFINITION(tr.object_id) AS ActualDefinition,
       N'scripts/create-stock-valuation-ledger.sql' AS ExpectedDefinitionSource
FROM (VALUES (1)) AS expected(n)
LEFT JOIN sys.triggers tr ON tr.parent_id = OBJECT_ID(N'dbo.StockValuationFact', N'U')
                         AND tr.name = N'TR_StockValuationFact_Immutable';

/* SQL Server can normalize CHECK expressions. Review the actual definition
   against the expected allowed snapshot versions (1, 2, 3). */
SELECT N'STAGING_SCHEMA_CONSTRAINT' AS Finding, N'CK_PrWorkOrder_SnapshotFormat' AS [Reference],
       CASE WHEN ck.object_id IS NULL THEN N'MISSING_OR_NOT_VISIBLE'
            WHEN ck.is_disabled = 1 OR ck.is_not_trusted = 1 OR ck.definition IS NULL THEN N'REVIEW'
            ELSE N'COMPARE_DEFINITION' END AS [Status],
       ck.is_disabled, ck.is_not_trusted, ck.definition AS ActualDefinition,
       N'CHECK ([SnapshotFormatVersion] IN (1,2,3))' AS ExpectedDefinition
FROM (VALUES (1)) AS expected(n)
LEFT JOIN sys.check_constraints ck ON ck.parent_object_id = OBJECT_ID(N'dbo.PrWorkOrder', N'U')
                                  AND ck.name = N'CK_PrWorkOrder_SnapshotFormat';

PRINT '=== Gate A: structural / data corruption (must be zero before strict cutover) ===';

-- Positive stock with null TransDate
SELECT 'NULL_TRANSDATE' AS Finding, b.ID, b.ICode, b.WhCode, b.LocCode, b.LotNo, b.IStatus, b.StdQty, b.TransDate
FROM dbo.IvBalLoc b
WHERE b.CompanyCode = @Company AND b.BranchCode = @Branch
  AND b.StdQty > 0 AND b.TransDate IS NULL;

-- Negative balances
SELECT 'NEGATIVE_BALANCE' AS Finding, b.ID, b.ICode, b.WhCode, b.LocCode, b.LotNo, b.IStatus, b.StdQty
FROM dbo.IvBalLoc b
WHERE b.CompanyCode = @Company AND b.BranchCode = @Branch
  AND b.StdQty < 0;

-- StdUom mismatch vs stock master
SELECT 'STDUOM_MISMATCH' AS Finding, b.ID, b.ICode, b.StdUom AS BalUom, m.StdUom AS MasterUom, b.StdQty
FROM dbo.IvBalLoc b
INNER JOIN dbo.IvStockMaster m
  ON m.CompanyCode = b.CompanyCode AND m.ICode = b.ICode
WHERE b.CompanyCode = @Company AND b.BranchCode = @Branch
  AND NULLIF(LTRIM(RTRIM(b.StdUom)), N'') IS NOT NULL
  AND NULLIF(LTRIM(RTRIM(m.StdUom)), N'') IS NOT NULL
  AND UPPER(LTRIM(RTRIM(b.StdUom))) <> UPPER(LTRIM(RTRIM(m.StdUom)));

-- Duplicate stock slices
SELECT 'DUPLICATE_SLICE' AS Finding, CompanyCode, BranchCode, ICode, WhCode, LocCode, LotNo, IStatus, COUNT(*) AS [RowCount]
FROM dbo.IvBalLoc
WHERE CompanyCode = @Company AND BranchCode = @Branch
GROUP BY CompanyCode, BranchCode, ICode, WhCode, LocCode, LotNo, IStatus
HAVING COUNT(*) > 1;

-- Orphan history (missing BalLoc FK)
SELECT 'ORPHAN_HISTORY' AS Finding, h.ID, h.BatchNo, h.TrxLineNo, h.FromBalLocId, h.ToBalLocId
FROM dbo.IvTrxHistory h
WHERE h.CompanyCode = @Company AND h.BranchCode = @Branch
  AND (
    (h.FromBalLocId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM dbo.IvBalLoc b WHERE b.ID = h.FromBalLocId))
    OR (h.ToBalLocId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM dbo.IvBalLoc b WHERE b.ID = h.ToBalLocId))
  );

PRINT '=== Live constraint presence (deployment check) ===';
SELECT name
FROM sys.check_constraints
WHERE parent_object_id = OBJECT_ID(N'dbo.IvBalLoc')
  AND name IN (N'CK_IvBalLoc_StdQty_NonNegative');

SELECT name
FROM sys.indexes
WHERE object_id = OBJECT_ID(N'dbo.IvBalLoc')
  AND name = N'UQ_IvBalLoc_StockSlice';

PRINT '=== Gate B: opening-baseline / mismatch classification (review, do not blindly zero) ===';
PRINT 'Use IvInventoryReconciliationService for MISMATCH / UNEXPECTED_BALANCE.';
PRINT 'Positive BalLoc with no history = opening-baseline candidate: establish opening date before Gate C.';
PRINT 'Preferred null-date backfill: latest IvTrxHistory.TrxDtTime for that BalLoc; never auto-stamp today.';

-- Suggested TransDate backfill preview (does not update)
SELECT b.ID, b.ICode, b.StdQty, b.TransDate AS CurrentTransDate,
       (SELECT MAX(h.TrxDtTime)
        FROM dbo.IvTrxHistory h
        WHERE h.CompanyCode = b.CompanyCode AND h.BranchCode = b.BranchCode
          AND (h.FromBalLocId = b.ID OR h.ToBalLocId = b.ID)) AS SuggestedTransDate
FROM dbo.IvBalLoc b
WHERE b.CompanyCode = @Company AND b.BranchCode = @Branch
  AND b.StdQty > 0 AND b.TransDate IS NULL;

/* Stage 1 legacy health review. The checks below are read-only and scoped to the
   selected branch. They flag candidates for investigation; they do not prove that
   other records or closed-period snapshot hashes are correct. */
IF OBJECT_ID(N'dbo.IvPeriodCloseHdr', N'U') IS NULL
   OR OBJECT_ID(N'dbo.IvTrxBatch', N'U') IS NULL
   OR OBJECT_ID(N'dbo.PrProductionPostingLink', N'U') IS NULL
   OR OBJECT_ID(N'dbo.SaInvoice', N'U') IS NULL
   OR OBJECT_ID(N'dbo.SaInvoiceDetail', N'U') IS NULL
   OR OBJECT_ID(N'dbo.POInvoice', N'U') IS NULL
   OR OBJECT_ID(N'dbo.POInvoiceDetail', N'U') IS NULL
   OR OBJECT_ID(N'dbo.POOrder', N'U') IS NULL
   OR OBJECT_ID(N'dbo.PODetail', N'U') IS NULL
   OR OBJECT_ID(N'dbo.Company', N'U') IS NULL
   OR OBJECT_ID(N'dbo.StockLedgerEpoch', N'U') IS NULL
   OR OBJECT_ID(N'dbo.StockPosting', N'U') IS NULL
   OR OBJECT_ID(N'dbo.StockValuationFact', N'U') IS NULL
   OR OBJECT_ID(N'dbo.StockPeriodSnapshotHdr', N'U') IS NULL
   OR OBJECT_ID(N'dbo.StockValuationPeriodSnapshotHdr', N'U') IS NULL
    THROW 51620, 'Staging health review is incomplete because required tables are missing.', 1;

PRINT N'=== Stage 1 legacy health review: investigate all findings; do not edit history directly ===';

-- An active NEW batch cannot be posted or edited while its transaction date is closed.
SELECT N'STAGING_CLOSED_DRAFT_BATCH' AS Finding, CONVERT(nvarchar(30), b.BatchNo) AS [Reference],
       b.TrxType, b.TrxDtTime
FROM dbo.IvTrxBatch b
WHERE b.CompanyCode = @Company AND b.BranchCode = @Branch
  AND b.BatchStatus = N'NEW' AND b.DeletedAtUtc IS NULL
  AND EXISTS (SELECT 1 FROM dbo.IvPeriodCloseHdr p
              WHERE p.CompanyCode = b.CompanyCode AND p.BranchCode = b.BranchCode
                AND p.Status = N'CLOSED' AND b.TrxDtTime >= p.PeriodFrom
                AND b.TrxDtTime < DATEADD(DAY, 1, CONVERT(date, p.PeriodTo)));

-- Archived batches still exist and remain valid historical sources.
SELECT DISTINCT N'STAGING_ORPHAN_INVENTORY_SOURCE' AS Finding,
       CONVERT(nvarchar(30), h.BatchNo) AS [Reference]
FROM dbo.IvTrxHistory h
WHERE h.CompanyCode = @Company AND h.BranchCode = @Branch
  AND NOT EXISTS (SELECT 1 FROM dbo.IvTrxBatch b
                  WHERE b.CompanyCode = h.CompanyCode AND b.BranchCode = h.BranchCode
                    AND b.BatchNo = h.BatchNo);

SELECT DISTINCT N'STAGING_ORPHAN_PRODUCTION_SOURCE' AS Finding,
       CONVERT(nvarchar(30), l.InventoryBatchNo) AS [Reference]
FROM dbo.PrProductionPostingLink l
WHERE l.CompanyCode = @Company AND l.BranchCode = @Branch AND l.InventoryBatchNo IS NOT NULL
  AND l.Status NOT IN (N'DRAFT', N'CANCELLED')
  AND NOT EXISTS (SELECT 1 FROM dbo.IvTrxBatch b
                  WHERE b.CompanyCode = l.CompanyCode AND b.BranchCode = l.BranchCode
                    AND b.BatchNo = l.InventoryBatchNo);

-- SaInvoiceCalc.Money rounds local line amounts to 2 decimals, away from zero.
SELECT N'STAGING_SALES_FX_MISMATCH' AS Finding,
       CONCAT(i.InvNo, N':', d.Line) AS [Reference], i.CurrRate, d.NetAmount, d.LocalAmount,
       ROUND(d.NetAmount * i.CurrRate, 2) AS ExpectedLocalAmount
FROM dbo.SaInvoice i
JOIN dbo.SaInvoiceDetail d ON d.CompanyCode = i.CompanyCode AND d.BranchCode = i.BranchCode AND d.InvNo = i.InvNo
WHERE i.CompanyCode = @Company AND i.BranchCode = @Branch
  AND i.Status = N'POSTED' AND i.DeletedAtUtc IS NULL
  AND (i.CurrRate IS NULL OR i.CurrRate <= 0 OR d.LocalAmount <> ROUND(d.NetAmount * i.CurrRate, 2));

-- Posted purchase documents are checked against the exact PO line. Missing links
-- are reported separately from an unknown or mismatching currency.
SELECT N'STAGING_PURCHASE_PO_SOURCE' AS Finding,
       CONCAT(i.DocNo, N':', d.Line) AS [Reference], d.PONo, d.PORelNo, d.POLineNo
FROM dbo.POInvoice i
JOIN dbo.POInvoiceDetail d ON d.CompanyCode = i.CompanyCode AND d.BranchCode = i.BranchCode AND d.DocNo = i.DocNo
LEFT JOIN dbo.POOrder p ON p.CompanyCode = d.CompanyCode AND p.BranchCode = d.BranchCode
    AND p.PONo = LTRIM(RTRIM(d.PONo)) AND p.PORelNo = d.PORelNo
LEFT JOIN dbo.PODetail pl ON pl.CompanyCode = p.CompanyCode AND pl.BranchCode = p.BranchCode
    AND pl.PONo = p.PONo AND pl.PORelNo = p.PORelNo AND pl.Line = d.POLineNo
WHERE i.CompanyCode = @Company AND i.BranchCode = @Branch AND i.Status = N'POSTED'
  AND i.DeletedAtUtc IS NULL AND i.Type IN (N'INV', N'CN')
  AND (p.PONo IS NULL OR pl.PONo IS NULL);

SELECT CASE WHEN c.DocumentCurrency IS NULL OR c.OrderCurrency IS NULL
            THEN N'STAGING_PURCHASE_CURRENCY_UNKNOWN' ELSE N'STAGING_PURCHASE_CURRENCY_MISMATCH' END AS Finding,
       CONCAT(i.DocNo, N':', d.Line) AS [Reference], d.PONo, d.PORelNo, d.POLineNo,
       c.DocumentCurrency, c.OrderCurrency
FROM dbo.POInvoice i
JOIN dbo.POInvoiceDetail d ON d.CompanyCode = i.CompanyCode AND d.BranchCode = i.BranchCode AND d.DocNo = i.DocNo
JOIN dbo.POOrder p ON p.CompanyCode = d.CompanyCode AND p.BranchCode = d.BranchCode
    AND p.PONo = LTRIM(RTRIM(d.PONo)) AND p.PORelNo = d.PORelNo
JOIN dbo.PODetail pl ON pl.CompanyCode = p.CompanyCode AND pl.BranchCode = p.BranchCode
    AND pl.PONo = p.PONo AND pl.PORelNo = p.PORelNo AND pl.Line = d.POLineNo
LEFT JOIN dbo.Company company ON company.CompanyCode = i.CompanyCode
CROSS APPLY (VALUES
    (NULLIF(UPPER(LTRIM(RTRIM(i.Currency))), N''),
     COALESCE(NULLIF(UPPER(LTRIM(RTRIM(pl.CurCode))), N''),
              NULLIF(UPPER(LTRIM(RTRIM(p.CurCode))), N''),
              NULLIF(UPPER(LTRIM(RTRIM(company.CurrencyCode))), N'')))) c(DocumentCurrency, OrderCurrency)
WHERE i.CompanyCode = @Company AND i.BranchCode = @Branch AND i.Status = N'POSTED'
  AND i.DeletedAtUtc IS NULL AND i.Type IN (N'INV', N'CN')
  AND (c.DocumentCurrency IS NULL OR c.OrderCurrency IS NULL OR c.DocumentCurrency <> c.OrderCurrency);

-- No active epoch may be legitimate for a legacy branch, but requires review.
SELECT N'STAGING_EPOCH_REVIEW' AS Finding, CONCAT(@Company, N'/', @Branch) AS [Reference],
       coverage.ActiveEpochCount, coverage.InactiveEpochsWithSealedFacts
FROM (SELECT
        (SELECT COUNT(*) FROM dbo.StockLedgerEpoch e
         WHERE e.CompanyCode = @Company AND e.BranchCode = @Branch AND e.Status = N'ACTIVE') AS ActiveEpochCount,
        (SELECT COUNT(*) FROM dbo.StockLedgerEpoch e
         WHERE e.CompanyCode = @Company AND e.BranchCode = @Branch AND e.Status <> N'ACTIVE'
           AND EXISTS (SELECT 1 FROM dbo.StockValuationFact f
                       JOIN dbo.StockPosting p ON p.Id = f.StockPostingId
                       WHERE f.CompanyCode = e.CompanyCode AND f.BranchCode = e.BranchCode
                         AND f.LedgerEpochId = e.Id AND p.SealedAtUtc IS NOT NULL)) AS InactiveEpochsWithSealedFacts
     ) coverage
WHERE coverage.ActiveEpochCount <> 1 OR coverage.InactiveEpochsWithSealedFacts <> 0;

-- This flags missing active-ledger snapshots for review, including legacy or partial
-- closes. It does not validate snapshot hashes, line totals or revision lineage.
SELECT N'STAGING_SNAPSHOT_REVIEW' AS Finding, CONVERT(char(7), p.PeriodFrom, 126) AS [Reference],
       p.PeriodFrom, p.PeriodTo
FROM dbo.IvPeriodCloseHdr p
WHERE p.CompanyCode = @Company AND p.BranchCode = @Branch AND p.Status = N'CLOSED'
  AND (DAY(p.PeriodFrom) <> 1 OR CONVERT(date, p.PeriodTo) <> EOMONTH(p.PeriodFrom)
       OR NOT EXISTS (SELECT 1 FROM dbo.StockPeriodSnapshotHdr s
                      JOIN dbo.StockLedgerEpoch e ON e.Id = s.LedgerEpochId
                      WHERE s.CompanyCode = p.CompanyCode AND s.BranchCode = p.BranchCode
                        AND e.CompanyCode = p.CompanyCode AND e.BranchCode = p.BranchCode AND e.Status = N'ACTIVE'
                        AND s.PeriodKey = CONVERT(char(7), p.PeriodFrom, 126) AND s.QuantityStatus = N'SEALED')
       OR NOT EXISTS (SELECT 1 FROM dbo.StockValuationPeriodSnapshotHdr s
                      JOIN dbo.StockLedgerEpoch e ON e.Id = s.LedgerEpochId
                      WHERE s.CompanyCode = p.CompanyCode AND s.BranchCode = p.BranchCode
                        AND e.CompanyCode = p.CompanyCode AND e.BranchCode = p.BranchCode AND e.Status = N'ACTIVE'
                        AND s.PeriodKey = CONVERT(char(7), p.PeriodFrom, 126) AND s.ValuationStatus = N'SEALED'));

PRINT N'Review completed for the printed scope. Empty findings do not replace snapshot/hash reconciliation, staging UAT or release approval.';
