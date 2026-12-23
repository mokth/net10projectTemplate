/*
    Creates the Sales Summary dynamic report SQL view under schema [rpt_dynamic].
    Safe to re-run (uses CREATE OR ALTER VIEW).
    All numeric aggregates are cast to decimal(18, x) to satisfy the Dynamic Reports
    max-precision rule (<= 28).
*/
IF SCHEMA_ID(N'rpt_dynamic') IS NULL
    EXEC(N'CREATE SCHEMA [rpt_dynamic] AUTHORIZATION [dbo];');
GO

CREATE OR ALTER VIEW [rpt_dynamic].[vw_Dyn_Sales_Summary]
WITH SCHEMABINDING
AS
SELECT
    h.CompanyCode,
    h.BranchCode,
    h.InvNo,
    CAST(h.InvDate AS date)                                             AS InvDate,
    h.CustCode,
    h.CustName,
    h.SalesmanCode,
    h.Currency,
    h.Status,
    COUNT(d.ID)                                                         AS LineCount,
    CAST(ISNULL(SUM(ISNULL(d.Qty, 0)), 0) AS decimal(18, 4))            AS TotalQty,
    CAST(ISNULL(SUM(ISNULL(d.Amount, 0)), 0) AS decimal(18, 2))         AS TotalAmount,
    CAST(ISNULL(SUM(ISNULL(d.TaxAmt, 0)), 0) AS decimal(18, 2))         AS TotalTaxAmt,
    CAST(ISNULL(SUM(ISNULL(d.Amount, 0) + ISNULL(d.TaxAmt, 0)), 0) AS decimal(18, 2)) AS GrandTotal
FROM dbo.SaInvoice AS h
LEFT JOIN dbo.SaInvoiceDetail AS d
    ON  d.CompanyCode = h.CompanyCode
    AND d.BranchCode  = h.BranchCode
    AND d.InvNo       = h.InvNo
GROUP BY
    h.CompanyCode,
    h.BranchCode,
    h.InvNo,
    CAST(h.InvDate AS date),
    h.CustCode,
    h.CustName,
    h.SalesmanCode,
    h.Currency,
    h.Status;
GO

/*
    If your read-only login uses per-object grants instead of schema-level SELECT:
    GRANT SELECT ON OBJECT::[rpt_dynamic].[vw_Dyn_Sales_Summary] TO [erp_dyn_rpt_read];
*/
