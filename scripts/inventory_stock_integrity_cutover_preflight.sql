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
