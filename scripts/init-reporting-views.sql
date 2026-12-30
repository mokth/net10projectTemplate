-- ============================================================================
-- Standardized Support-Maintainable Reporting SQL Views (10 Commercial Docs)
-- ============================================================================
-- Views included:
--   Sales (5):
--     1. dbo.vw_Rpt_Sales_SalesOrder
--     2. dbo.vw_Rpt_Sales_DeliveryOrder
--     3. dbo.vw_Rpt_Sales_Invoice
--     4. dbo.vw_Rpt_Sales_CreditNote
--     5. dbo.vw_Rpt_Sales_DebitNote
--   Procurement (5):
--     6. dbo.vw_Rpt_Procurement_PurchaseRequisition
--     7. dbo.vw_Rpt_Procurement_PurchaseOrder
--     8. dbo.vw_Rpt_Procurement_PurchaseInvoice
--     9. dbo.vw_Rpt_Procurement_PurchaseCreditNote
--    10. dbo.vw_Rpt_Procurement_PurchaseDebitNote
--
-- Support Staff Maintenance:
--   You may ALTER any vw_Rpt_* view in SSMS to add extra columns, joins, or
--   calculated values, then click "Rebuild Result Schema" in VS 2026 DevExpress
--   Report Designer, save the .repx, and upload to the server — zero recompile.
--   Keep CompanyCode, BranchCode, DocumentNo (and Revision for SO / PO).
-- ============================================================================

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

-- ----------------------------------------------------------------------------
-- 1. Sales / SalesOrder -> dbo.vw_Rpt_Sales_SalesOrder
-- ----------------------------------------------------------------------------
CREATE OR ALTER VIEW dbo.vw_Rpt_Sales_SalesOrder
AS
SELECT
    h.CompanyCode                                             AS CompanyCode,
    h.BranchCode                                              AS BranchCode,
    h.SONo                                                    AS DocumentNo,
    CAST(h.CustRel AS INT)                                    AS Revision,

    ISNULL(c.CompanyName, h.CompanyCode)                      AS Header_CompanyName,
    ISNULL(c.LegalName, ISNULL(c.CompanyName, h.CompanyCode)) AS Header_CompanyLegalName,
    ISNULL(c.RegistrationNo, N'')                             AS Header_CompanyRegistrationNo,
    ISNULL(c.Address1, N'')                                   AS Header_CompanyAddress1,
    ISNULL(c.Address2, N'')                                   AS Header_CompanyAddress2,
    ISNULL(c.Address3, N'')                                   AS Header_CompanyAddress3,
    ISNULL(c.Phone, N'')                                      AS Header_CompanyPhone,
    ISNULL(c.Email, N'')                                      AS Header_CompanyEmail,

    h.SONo                                                    AS Header_SoNo,
    h.CustRel                                                 AS Header_CustRel,
    h.SODate                                                  AS Header_SoDate,
    h.Status                                                  AS Header_Status,
    ISNULL(h.FulfillmentStatus, N'')                          AS Header_FulfillmentStatus,
    ISNULL(h.BillingStatus, N'')                              AS Header_BillingStatus,
    h.CustCode                                                AS Header_CustCode,
    ISNULL(h.CustName, N'')                                   AS Header_CustName,
    ISNULL(h.CustPO, N'')                                     AS Header_CustPo,
    ISNULL(h.Ref1, N'')                                       AS Header_Ref1,
    ISNULL(h.ProjID, N'')                                     AS Header_ProjId,
    COALESCE(NULLIF(h.InvName, N''), h.CustName, N'')         AS Header_InvName,
    ISNULL(h.InvAddress1, N'')                                AS Header_InvAddress1,
    ISNULL(h.InvAddress2, N'')                                AS Header_InvAddress2,
    ISNULL(h.InvAddress3, N'')                                AS Header_InvAddress3,
    ISNULL(h.InvAddress4, N'')                                AS Header_InvAddress4,
    ISNULL(h.InvCity, N'')                                    AS Header_InvCity,
    ISNULL(h.InvState, N'')                                   AS Header_InvState,
    ISNULL(h.InvPostalCode, N'')                              AS Header_InvPostalCode,
    ISNULL(h.InvCountry, N'')                                 AS Header_InvCountry,
    ISNULL(h.InvTel, N'')                                     AS Header_InvTel,
    ISNULL(h.ShipName, N'')                                   AS Header_ShipName,
    ISNULL(h.ShipAddress1, N'')                               AS Header_ShipAddress1,
    ISNULL(h.ShipAddress2, N'')                               AS Header_ShipAddress2,
    ISNULL(h.ShipAddress3, N'')                               AS Header_ShipAddress3,
    ISNULL(h.ShipAddress4, N'')                               AS Header_ShipAddress4,
    ISNULL(h.ShipCity, N'')                                   AS Header_ShipCity,
    ISNULL(h.ShipState, N'')                                  AS Header_ShipState,
    ISNULL(h.ShipPostalCode, N'')                             AS Header_ShipPostalCode,
    ISNULL(h.ShipCountry, N'')                                AS Header_ShipCountry,
    ISNULL(h.Currency, N'')                                   AS Header_Currency,
    ISNULL(h.CurrRate, 1)                                     AS Header_CurrRate,
    ISNULL(h.PayCode, N'')                                    AS Header_PayCode,
    ISNULL(h.SalesRep, N'')                                   AS Header_SalesRep,
    ISNULL(h.Remarks, N'')                                    AS Header_Remarks,
    ISNULL(h.GrossAmnt, 0)                                    AS Header_GrossAmnt,
    ISNULL(h.Taxes, 0)                                        AS Header_Taxes,
    ISNULL(h.TotAmnt, 0)                                      AS Header_TotAmnt,

    ISNULL(d.Line, 0)                                         AS Line,
    ISNULL(d.ICode, N'')                                      AS ICode,
    ISNULL(d.IDesc, N'')                                      AS IDesc,
    ISNULL(d.CustICode, N'')                                  AS CustICode,
    COALESCE(NULLIF(d.SellingUOM, N''), d.StdUOM, N'')        AS SellingUom,
    ISNULL(d.StdUOM, N'')                                     AS StdUom,
    ISNULL(d.OrderQty, 0)                                     AS OrderQty,
    ISNULL(d.StdQty, 0)                                       AS StdQty,
    ISNULL(d.UnitPrice, 0)                                    AS UnitPrice,
    ISNULL(d.Amount, 0)                                       AS Amount,
    ISNULL(d.ItemDiscount, 0)                                 AS ItemDiscount,
    ISNULL(d.ItemDiscAmount, 0)                               AS ItemDiscAmount,
    ISNULL(d.TaxGroup, N'')                                   AS TaxGroup,
    ISNULL(d.TaxAmt, 0)                                       AS TaxAmt,
    ISNULL(d.NetAmount, 0)                                    AS NetAmount,
    ISNULL(d.Warehouse, N'')                                  AS Warehouse,
    d.DeliveryDate                                            AS DeliveryDate,
    d.ETA                                                     AS Eta,
    d.ETD                                                     AS Etd,
    ISNULL(d.Remarks, N'')                                    AS Remarks
FROM dbo.SaSO h
LEFT JOIN dbo.Company c ON c.CompanyCode = h.CompanyCode
LEFT JOIN dbo.SaSODetail d
    ON d.CompanyCode = h.CompanyCode
   AND d.BranchCode  = h.BranchCode
   AND d.SONo        = h.SONo
   AND d.CustRel     = h.CustRel;
GO

-- ----------------------------------------------------------------------------
-- 2. Sales / DeliveryOrder -> dbo.vw_Rpt_Sales_DeliveryOrder
-- ----------------------------------------------------------------------------
CREATE OR ALTER VIEW dbo.vw_Rpt_Sales_DeliveryOrder
AS
SELECT
    h.CompanyCode                                             AS CompanyCode,
    h.BranchCode                                              AS BranchCode,
    h.DONo                                                    AS DocumentNo,

    ISNULL(c.CompanyName, h.CompanyCode)                      AS Header_CompanyName,
    ISNULL(c.LegalName, ISNULL(c.CompanyName, h.CompanyCode)) AS Header_CompanyLegalName,
    ISNULL(c.RegistrationNo, N'')                             AS Header_CompanyRegistrationNo,
    ISNULL(c.Address1, N'')                                   AS Header_CompanyAddress1,
    ISNULL(c.Address2, N'')                                   AS Header_CompanyAddress2,
    ISNULL(c.Address3, N'')                                   AS Header_CompanyAddress3,
    ISNULL(c.Phone, N'')                                      AS Header_CompanyPhone,
    ISNULL(c.Email, N'')                                      AS Header_CompanyEmail,

    h.DONo                                                    AS Header_DoNo,
    h.DODate                                                  AS Header_DoDate,
    h.Status                                                  AS Header_Status,
    ISNULL(h.BillingStatus, N'')                              AS Header_BillingStatus,
    h.CustCode                                                AS Header_CustCode,
    ISNULL(h.CustName, N'')                                   AS Header_CustName,
    COALESCE(NULLIF(h.InvName, N''), h.CustName, N'')         AS Header_InvName,
    ISNULL(h.InvAddress1, N'')                                AS Header_InvAddress1,
    ISNULL(h.InvAddress2, N'')                                AS Header_InvAddress2,
    ISNULL(h.InvAddress3, N'')                                AS Header_InvAddress3,
    ISNULL(h.InvAddress4, N'')                                AS Header_InvAddress4,
    ISNULL(h.InvCity, N'')                                    AS Header_InvCity,
    ISNULL(h.InvState, N'')                                   AS Header_InvState,
    ISNULL(h.InvPostalCode, N'')                              AS Header_InvPostalCode,
    ISNULL(h.InvCountry, N'')                                 AS Header_InvCountry,
    COALESCE(NULLIF(h.ShipName, N''), h.CustName, N'')        AS Header_ShipName,
    ISNULL(h.ShipAddress1, N'')                               AS Header_ShipAddress1,
    ISNULL(h.ShipAddress2, N'')                               AS Header_ShipAddress2,
    ISNULL(h.ShipAddress3, N'')                               AS Header_ShipAddress3,
    ISNULL(h.ShipAddress4, N'')                               AS Header_ShipAddress4,
    ISNULL(h.ShipCity, N'')                                   AS Header_ShipCity,
    ISNULL(h.ShipState, N'')                                  AS Header_ShipState,
    ISNULL(h.ShipPostalCode, N'')                             AS Header_ShipPostalCode,
    ISNULL(h.ShipCountry, N'')                                AS Header_ShipCountry,
    ISNULL(h.ShipVia, N'')                                    AS Header_ShipVia,
    ISNULL(h.DriverName, N'')                                 AS Header_DriverName,
    ISNULL(h.DriverPlate, N'')                                AS Header_DriverPlate,
    ISNULL(h.Ref1, N'')                                       AS Header_Ref1,
    ISNULL(h.Currency, N'')                                   AS Header_Currency,
    ISNULL(h.PayCode, N'')                                    AS Header_PayCode,
    ISNULL(h.SalesRep, N'')                                   AS Header_SalesRep,
    ISNULL(h.Remarks, N'')                                    AS Header_Remarks,
    ISNULL(h.GrossAmnt, 0)                                    AS Header_GrossAmnt,
    ISNULL(h.Taxes, 0)                                        AS Header_Taxes,
    ISNULL(h.TotAmnt, 0)                                      AS Header_TotAmnt,

    ISNULL(d.Line, 0)                                         AS Line,
    ISNULL(d.ICode, N'')                                      AS ICode,
    ISNULL(d.IDesc, N'')                                      AS IDesc,
    ISNULL(d.CustICode, N'')                                  AS CustICode,
    ISNULL(d.SONo, N'')                                       AS SoNo,
    ISNULL(d.CustPO, N'')                                     AS CustPo,
    COALESCE(NULLIF(d.SellingUOM, N''), d.StdUOM, N'')        AS SellingUom,
    ISNULL(d.StdUOM, N'')                                     AS StdUom,
    ISNULL(d.Qty, 0)                                          AS Qty,
    ISNULL(d.StdQty, 0)                                       AS StdQty,
    ISNULL(d.FrWarehouse, N'')                                AS FrWarehouse,
    ISNULL(d.Remarks, N'')                                    AS Remarks
FROM dbo.SaDO h
LEFT JOIN dbo.Company c ON c.CompanyCode = h.CompanyCode
LEFT JOIN dbo.SaDODetail d
    ON d.CompanyCode = h.CompanyCode
   AND d.BranchCode  = h.BranchCode
   AND d.DONo        = h.DONo
WHERE h.DeletedAtUtc IS NULL;
GO

-- ----------------------------------------------------------------------------
-- 3. Sales / Invoice -> dbo.vw_Rpt_Sales_Invoice
-- ----------------------------------------------------------------------------
CREATE OR ALTER VIEW dbo.vw_Rpt_Sales_Invoice
AS
SELECT
    h.CompanyCode                                             AS CompanyCode,
    h.BranchCode                                              AS BranchCode,
    h.InvNo                                                   AS DocumentNo,

    ISNULL(c.CompanyName, h.CompanyCode)                      AS Header_CompanyName,
    ISNULL(c.LegalName, ISNULL(c.CompanyName, h.CompanyCode)) AS Header_CompanyLegalName,
    ISNULL(c.RegistrationNo, N'')                             AS Header_CompanyRegistrationNo,
    ISNULL(c.Address1, N'')                                   AS Header_CompanyAddress1,
    ISNULL(c.Address2, N'')                                   AS Header_CompanyAddress2,
    ISNULL(c.Address3, N'')                                   AS Header_CompanyAddress3,
    ISNULL(c.Phone, N'')                                      AS Header_CompanyPhone,
    ISNULL(c.Email, N'')                                      AS Header_CompanyEmail,

    h.InvNo                                                   AS Header_InvNo,
    h.InvDate                                                 AS Header_InvDate,
    h.DueDate                                                 AS Header_DueDate,
    h.Status                                                  AS Header_Status,
    h.CustCode                                                AS Header_CustCode,
    ISNULL(h.CustName, N'')                                   AS Header_CustName,
    COALESCE(NULLIF(h.InvName, N''), h.CustName, N'')         AS Header_InvName,
    ISNULL(h.InvAddress1, N'')                                AS Header_InvAddress1,
    ISNULL(h.InvAddress2, N'')                                AS Header_InvAddress2,
    ISNULL(h.InvAddress3, N'')                                AS Header_InvAddress3,
    ISNULL(h.InvAddress4, N'')                                AS Header_InvAddress4,
    ISNULL(h.InvCity, N'')                                    AS Header_InvCity,
    ISNULL(h.InvState, N'')                                   AS Header_InvState,
    ISNULL(h.InvPostalCode, N'')                              AS Header_InvPostalCode,
    ISNULL(h.InvCountry, N'')                                 AS Header_InvCountry,
    ISNULL(h.InvTel, N'')                                     AS Header_InvTel,
    ISNULL(h.ShipName, N'')                                   AS Header_ShipName,
    ISNULL(h.ShipAddress1, N'')                               AS Header_ShipAddress1,
    ISNULL(h.ShipAddress2, N'')                               AS Header_ShipAddress2,
    ISNULL(h.ShipAddress3, N'')                               AS Header_ShipAddress3,
    ISNULL(h.Currency, N'')                                   AS Header_Currency,
    ISNULL(h.CurrRate, 1)                                     AS Header_CurrRate,
    ISNULL(h.PayCode, N'')                                    AS Header_PayCode,
    ISNULL(h.PoNo, N'')                                       AS Header_PoNo,
    ISNULL(h.SalesmanCode, N'')                               AS Header_SalesmanCode,
    ISNULL(h.Remark, N'')                                     AS Header_Remark,
    ISNULL(h.GrossAmnt, 0)                                    AS Header_GrossAmnt,
    ISNULL(h.Taxes, 0)                                        AS Header_Taxes,
    ISNULL(h.TotAmnt, 0)                                      AS Header_TotAmnt,

    ISNULL(d.Line, 0)                                         AS Line,
    ISNULL(d.ICode, N'')                                      AS ICode,
    ISNULL(d.IDesc, N'')                                      AS IDesc,
    ISNULL(d.StdUom, N'')                                     AS StdUom,
    ISNULL(d.Qty, 0)                                          AS Qty,
    ISNULL(d.StdQty, 0)                                       AS StdQty,
    ISNULL(d.UnitPrice, 0)                                    AS UnitPrice,
    ISNULL(d.Amount, 0)                                       AS Amount,
    ISNULL(d.ItemDiscAmount, 0)                               AS ItemDiscAmount,
    ISNULL(d.TaxGrCode, N'')                                  AS TaxGrCode,
    ISNULL(d.TaxAmt, 0)                                       AS TaxAmt,
    ISNULL(d.NetAmount, 0)                                    AS NetAmount,
    ISNULL(d.SONo, N'')                                       AS SoNo,
    ISNULL(d.DONo, N'')                                       AS DoNo,
    ISNULL(d.Remarks, N'')                                    AS Remarks
FROM dbo.SaInvoice h
LEFT JOIN dbo.Company c ON c.CompanyCode = h.CompanyCode
LEFT JOIN dbo.SaInvoiceDetail d
    ON d.CompanyCode = h.CompanyCode
   AND d.BranchCode  = h.BranchCode
   AND d.InvNo       = h.InvNo
WHERE h.DeletedAtUtc IS NULL;
GO

-- ----------------------------------------------------------------------------
-- 4. Sales / CreditNote -> dbo.vw_Rpt_Sales_CreditNote
-- ----------------------------------------------------------------------------
CREATE OR ALTER VIEW dbo.vw_Rpt_Sales_CreditNote
AS
SELECT
    h.CompanyCode                                             AS CompanyCode,
    h.BranchCode                                              AS BranchCode,
    h.DocNo                                                   AS DocumentNo,

    ISNULL(c.CompanyName, h.CompanyCode)                      AS Header_CompanyName,
    ISNULL(c.LegalName, ISNULL(c.CompanyName, h.CompanyCode)) AS Header_CompanyLegalName,
    ISNULL(c.RegistrationNo, N'')                             AS Header_CompanyRegistrationNo,
    ISNULL(c.Address1, N'')                                   AS Header_CompanyAddress1,
    ISNULL(c.Address2, N'')                                   AS Header_CompanyAddress2,
    ISNULL(c.Address3, N'')                                   AS Header_CompanyAddress3,
    ISNULL(c.Phone, N'')                                      AS Header_CompanyPhone,
    ISNULL(c.Email, N'')                                      AS Header_CompanyEmail,

    h.DocNo                                                   AS Header_DocNo,
    h.DocDate                                                 AS Header_DocDate,
    h.Status                                                  AS Header_Status,
    h.Type                                                    AS Header_Type,
    ISNULL(h.InvNo, N'')                                      AS Header_InvNo,
    ISNULL(h.RefNo, N'')                                      AS Header_RefNo,
    h.CustCode                                                AS Header_CustCode,
    ISNULL(h.CustName, N'')                                   AS Header_CustName,
    ISNULL(h.InvAddress1, N'')                                AS Header_InvAddress1,
    ISNULL(h.InvAddress2, N'')                                AS Header_InvAddress2,
    ISNULL(h.InvAddress3, N'')                                AS Header_InvAddress3,
    ISNULL(h.InvAddress4, N'')                                AS Header_InvAddress4,
    ISNULL(h.City, N'')                                       AS Header_City,
    ISNULL(h.State, N'')                                      AS Header_State,
    ISNULL(h.PostalCode, N'')                                 AS Header_PostalCode,
    ISNULL(h.Country, N'')                                    AS Header_Country,
    ISNULL(h.Tel, N'')                                        AS Header_Tel,
    ISNULL(h.Currency, N'')                                   AS Header_Currency,
    ISNULL(h.CurrRate, 1)                                     AS Header_CurrRate,
    ISNULL(h.PayCode, N'')                                    AS Header_PayCode,
    ISNULL(h.SalesRep, N'')                                   AS Header_SalesRep,
    ISNULL(h.Remarks, N'')                                    AS Header_Remarks,
    ISNULL(h.GrossAmnt, 0)                                    AS Header_GrossAmnt,
    ISNULL(h.Taxes, 0)                                        AS Header_Taxes,
    ISNULL(h.TotAmnt, 0)                                      AS Header_TotAmnt,

    ISNULL(d.Line, 0)                                         AS Line,
    ISNULL(d.ICode, N'')                                      AS ICode,
    ISNULL(d.IDesc, N'')                                      AS IDesc,
    COALESCE(NULLIF(d.SellingUOM, N''), d.StdUOM, N'')        AS Uom,
    ISNULL(d.Qty, 0)                                          AS Qty,
    ISNULL(d.UnitPrice, 0)                                    AS UnitPrice,
    ISNULL(d.Amount, 0)                                       AS Amount,
    ISNULL(d.TaxGroup, N'')                                   AS TaxGroup,
    ISNULL(d.TaxAmt, 0)                                       AS TaxAmt,
    ISNULL(d.NetAmount, 0)                                    AS NetAmount,
    ISNULL(d.Remarks, N'')                                    AS Remarks
FROM dbo.SaCDN h
LEFT JOIN dbo.Company c ON c.CompanyCode = h.CompanyCode
LEFT JOIN dbo.SaCDNDetail d
    ON d.CompanyCode = h.CompanyCode
   AND d.BranchCode  = h.BranchCode
   AND d.DocNo       = h.DocNo
WHERE h.Type = N'CN'
  AND h.DeletedAtUtc IS NULL;
GO

-- ----------------------------------------------------------------------------
-- 5. Sales / DebitNote -> dbo.vw_Rpt_Sales_DebitNote
-- ----------------------------------------------------------------------------
CREATE OR ALTER VIEW dbo.vw_Rpt_Sales_DebitNote
AS
SELECT
    h.CompanyCode                                             AS CompanyCode,
    h.BranchCode                                              AS BranchCode,
    h.DocNo                                                   AS DocumentNo,

    ISNULL(c.CompanyName, h.CompanyCode)                      AS Header_CompanyName,
    ISNULL(c.LegalName, ISNULL(c.CompanyName, h.CompanyCode)) AS Header_CompanyLegalName,
    ISNULL(c.RegistrationNo, N'')                             AS Header_CompanyRegistrationNo,
    ISNULL(c.Address1, N'')                                   AS Header_CompanyAddress1,
    ISNULL(c.Address2, N'')                                   AS Header_CompanyAddress2,
    ISNULL(c.Address3, N'')                                   AS Header_CompanyAddress3,
    ISNULL(c.Phone, N'')                                      AS Header_CompanyPhone,
    ISNULL(c.Email, N'')                                      AS Header_CompanyEmail,

    h.DocNo                                                   AS Header_DocNo,
    h.DocDate                                                 AS Header_DocDate,
    h.Status                                                  AS Header_Status,
    h.Type                                                    AS Header_Type,
    ISNULL(h.InvNo, N'')                                      AS Header_InvNo,
    ISNULL(h.RefNo, N'')                                      AS Header_RefNo,
    h.CustCode                                                AS Header_CustCode,
    ISNULL(h.CustName, N'')                                   AS Header_CustName,
    ISNULL(h.InvAddress1, N'')                                AS Header_InvAddress1,
    ISNULL(h.InvAddress2, N'')                                AS Header_InvAddress2,
    ISNULL(h.InvAddress3, N'')                                AS Header_InvAddress3,
    ISNULL(h.InvAddress4, N'')                                AS Header_InvAddress4,
    ISNULL(h.City, N'')                                       AS Header_City,
    ISNULL(h.State, N'')                                      AS Header_State,
    ISNULL(h.PostalCode, N'')                                 AS Header_PostalCode,
    ISNULL(h.Country, N'')                                    AS Header_Country,
    ISNULL(h.Tel, N'')                                        AS Header_Tel,
    ISNULL(h.Currency, N'')                                   AS Header_Currency,
    ISNULL(h.CurrRate, 1)                                     AS Header_CurrRate,
    ISNULL(h.PayCode, N'')                                    AS Header_PayCode,
    ISNULL(h.SalesRep, N'')                                   AS Header_SalesRep,
    ISNULL(h.Remarks, N'')                                    AS Header_Remarks,
    ISNULL(h.GrossAmnt, 0)                                    AS Header_GrossAmnt,
    ISNULL(h.Taxes, 0)                                        AS Header_Taxes,
    ISNULL(h.TotAmnt, 0)                                      AS Header_TotAmnt,

    ISNULL(d.Line, 0)                                         AS Line,
    ISNULL(d.ICode, N'')                                      AS ICode,
    ISNULL(d.IDesc, N'')                                      AS IDesc,
    COALESCE(NULLIF(d.SellingUOM, N''), d.StdUOM, N'')        AS Uom,
    ISNULL(d.Qty, 0)                                          AS Qty,
    ISNULL(d.UnitPrice, 0)                                    AS UnitPrice,
    ISNULL(d.Amount, 0)                                       AS Amount,
    ISNULL(d.TaxGroup, N'')                                   AS TaxGroup,
    ISNULL(d.TaxAmt, 0)                                       AS TaxAmt,
    ISNULL(d.NetAmount, 0)                                    AS NetAmount,
    ISNULL(d.Remarks, N'')                                    AS Remarks
FROM dbo.SaCDN h
LEFT JOIN dbo.Company c ON c.CompanyCode = h.CompanyCode
LEFT JOIN dbo.SaCDNDetail d
    ON d.CompanyCode = h.CompanyCode
   AND d.BranchCode  = h.BranchCode
   AND d.DocNo       = h.DocNo
WHERE h.Type = N'DN'
  AND h.DeletedAtUtc IS NULL;
GO

-- ----------------------------------------------------------------------------
-- 6. Procurement / PurchaseRequisition -> dbo.vw_Rpt_Procurement_PurchaseRequisition
-- ----------------------------------------------------------------------------
CREATE OR ALTER VIEW dbo.vw_Rpt_Procurement_PurchaseRequisition
AS
SELECT
    h.CompanyCode                                             AS CompanyCode,
    h.BranchCode                                              AS BranchCode,
    h.PRNo                                                    AS DocumentNo,

    ISNULL(c.CompanyName, h.CompanyCode)                      AS Header_CompanyName,
    ISNULL(c.LegalName, ISNULL(c.CompanyName, h.CompanyCode)) AS Header_CompanyLegalName,
    ISNULL(c.RegistrationNo, N'')                             AS Header_CompanyRegistrationNo,
    ISNULL(c.Address1, N'')                                   AS Header_CompanyAddress1,
    ISNULL(c.Address2, N'')                                   AS Header_CompanyAddress2,
    ISNULL(c.Address3, N'')                                   AS Header_CompanyAddress3,
    ISNULL(c.Phone, N'')                                      AS Header_CompanyPhone,
    ISNULL(c.Email, N'')                                      AS Header_CompanyEmail,

    h.PRNo                                                    AS Header_PrNo,
    h.CreateDt                                                AS Header_PrDate,
    ISNULL(h.PRStat, N'')                                     AS Header_Status,
    ISNULL(h.PRType, N'')                                     AS Header_PrType,
    ISNULL(h.Requester, N'')                                  AS Header_Requester,
    ISNULL(h.DeptCode, N'')                                   AS Header_DeptCode,
    ISNULL(h.ProjID, N'')                                     AS Header_ProjId,
    ISNULL(h.CheckedBy, N'')                                  AS Header_CheckedBy,
    ISNULL(h.ApprovedBy, N'')                                 AS Header_ApprovedBy,
    ISNULL(h.AuthorisedBy, N'')                               AS Header_AuthorisedBy,
    ISNULL(h.Remarks, N'')                                    AS Header_Remarks,
    ISNULL(totals.TotalAmount, 0)                             AS Header_TotalAmount,
    ISNULL(totals.TotalTax, 0)                                AS Header_TotalTax,

    ISNULL(d.Line, 0)                                         AS Line,
    ISNULL(d.ICd, N'')                                        AS ICode,
    ISNULL(d.IDes, N'')                                       AS IDesc,
    ISNULL(d.Category, N'')                                   AS Category,
    COALESCE(NULLIF(d.PurchaseUOM, N''), d.StdUOM, N'')       AS Uom,
    ISNULL(d.PurchaseQty, ISNULL(d.Qty, 0))                   AS Qty,
    ISNULL(d.UnitPrice, 0)                                    AS UnitPrice,
    ISNULL(d.Amount, 0)                                       AS Amount,
    ISNULL(d.TaxGroup, N'')                                   AS TaxGroup,
    ISNULL(d.TaxAmount, 0)                                    AS TaxAmount,
    ISNULL(d.Currency, N'')                                   AS Currency,
    ISNULL(d.VendorCd, N'')                                   AS VendorCode,
    ISNULL(d.VendNm, N'')                                     AS VendorName,
    d.ETADt                                                   AS EtaDate,
    ISNULL(d.Purpose, N'')                                    AS Purpose,
    ISNULL(d.ToWarehouse, N'')                                AS ToWarehouse
FROM dbo.POPR h
LEFT JOIN dbo.Company c ON c.CompanyCode = h.CompanyCode
LEFT JOIN dbo.POPRDtl d
    ON d.CompanyCode = h.CompanyCode
   AND d.BranchCode  = h.BranchCode
   AND d.PRNo        = h.PRNo
OUTER APPLY (
    SELECT
        SUM(ISNULL(x.Amount, 0))    AS TotalAmount,
        SUM(ISNULL(x.TaxAmount, 0)) AS TotalTax
    FROM dbo.POPRDtl x
    WHERE x.CompanyCode = h.CompanyCode
      AND x.BranchCode  = h.BranchCode
      AND x.PRNo        = h.PRNo
) totals;
GO

-- ----------------------------------------------------------------------------
-- 7. Procurement / PurchaseOrder -> dbo.vw_Rpt_Procurement_PurchaseOrder
-- ----------------------------------------------------------------------------
CREATE OR ALTER VIEW dbo.vw_Rpt_Procurement_PurchaseOrder
AS
SELECT
    h.CompanyCode                                             AS CompanyCode,
    h.BranchCode                                              AS BranchCode,
    h.PONo                                                    AS DocumentNo,
    CAST(h.PORelNo AS INT)                                    AS Revision,

    ISNULL(c.CompanyName, h.CompanyCode)                      AS Header_CompanyName,
    ISNULL(c.LegalName, ISNULL(c.CompanyName, h.CompanyCode)) AS Header_CompanyLegalName,
    ISNULL(c.RegistrationNo, N'')                             AS Header_CompanyRegistrationNo,
    ISNULL(c.Address1, N'')                                   AS Header_CompanyAddress1,
    ISNULL(c.Address2, N'')                                   AS Header_CompanyAddress2,
    ISNULL(c.Address3, N'')                                   AS Header_CompanyAddress3,
    ISNULL(c.Phone, N'')                                      AS Header_CompanyPhone,
    ISNULL(c.Email, N'')                                      AS Header_CompanyEmail,

    h.PONo                                                    AS Header_PoNo,
    h.PORelNo                                                 AS Header_PoRelNo,
    h.PODt                                                    AS Header_PoDate,
    ISNULL(h.POStat, N'')                                     AS Header_Status,
    ISNULL(h.Buyer, N'')                                      AS Header_Buyer,
    ISNULL(h.VendCode, N'')                                   AS Header_VendCode,
    ISNULL(h.VendName, N'')                                   AS Header_VendName,
    ISNULL(h.VendAddress1, N'')                               AS Header_VendAddress1,
    ISNULL(h.VendAddress2, N'')                               AS Header_VendAddress2,
    ISNULL(h.VendAddress3, N'')                               AS Header_VendAddress3,
    ISNULL(h.VendAddress4, N'')                               AS Header_VendAddress4,
    ISNULL(h.VendCity, N'')                                   AS Header_VendCity,
    ISNULL(h.VendState, N'')                                  AS Header_VendState,
    ISNULL(h.VendPostal, N'')                                 AS Header_VendPostal,
    ISNULL(h.VendCountryCode, N'')                            AS Header_VendCountryCode,
    ISNULL(h.VendTel, N'')                                    AS Header_VendTel,
    ISNULL(h.ContactPerson, N'')                              AS Header_ContactPerson,
    ISNULL(h.ShipName, N'')                                   AS Header_ShipName,
    ISNULL(h.ShipAddress1, N'')                               AS Header_ShipAddress1,
    ISNULL(h.ShipAddress2, N'')                               AS Header_ShipAddress2,
    ISNULL(h.ShipAddress3, N'')                               AS Header_ShipAddress3,
    ISNULL(h.CurCode, N'')                                    AS Header_CurCode,
    ISNULL(h.TermCode, N'')                                   AS Header_TermCode,
    ISNULL(h.BuyingTerm, N'')                                 AS Header_BuyingTerm,
    ISNULL(h.QuatationNo, N'')                                AS Header_QuatationNo,
    ISNULL(h.SIRemark, N'')                                   AS Header_SiRemark,
    ISNULL(totals.Gross, 0)                                   AS Header_Gross,
    ISNULL(totals.Taxes, 0)                                   AS Header_Taxes,
    ISNULL(totals.Total, 0)                                   AS Header_Total,

    ISNULL(d.Line, 0)                                         AS Line,
    ISNULL(d.ICode, N'')                                      AS ICode,
    ISNULL(d.IDes, N'')                                       AS IDesc,
    COALESCE(NULLIF(d.PODesc, N''), d.IDes, N'')              AS PoDesc,
    COALESCE(NULLIF(d.PurchaseUOM, N''), d.StdUOM, N'')       AS PurchaseUom,
    ISNULL(d.StdUOM, N'')                                     AS StdUom,
    ISNULL(d.POPurQty, 0)                                     AS PoPurQty,
    ISNULL(d.POQty, 0)                                        AS PoQty,
    ISNULL(d.POUnitPrice, 0)                                  AS PoUnitPrice,
    ISNULL(d.Amount, 0)                                       AS Amount,
    ISNULL(d.TaxGroup, N'')                                   AS TaxGroup,
    ISNULL(d.TaxAmount, 0)                                    AS TaxAmount,
    ISNULL(d.NetAmount, 0)                                    AS NetAmount,
    d.ETADate                                                 AS EtaDate,
    ISNULL(d.PRNo, N'')                                       AS PrNo,
    ISNULL(d.VendorPartNo, N'')                               AS VendorPartNo,
    ISNULL(d.Remarks, N'')                                    AS Remarks
FROM dbo.POOrder h
LEFT JOIN dbo.Company c ON c.CompanyCode = h.CompanyCode
LEFT JOIN dbo.PODetail d
    ON d.CompanyCode = h.CompanyCode
   AND d.BranchCode  = h.BranchCode
   AND d.PONo        = h.PONo
   AND d.PORelNo     = h.PORelNo
OUTER APPLY (
    SELECT
        SUM(ISNULL(x.NetAmount, 0) - CASE WHEN ISNULL(x.IsInclusive, 0) = 1 THEN ISNULL(x.TaxAmount, 0) ELSE 0 END) AS Gross,
        SUM(ISNULL(x.TaxAmount, 0)) AS Taxes,
        SUM(ISNULL(x.NetAmount, 0) + CASE WHEN ISNULL(x.IsInclusive, 0) = 1 THEN 0 ELSE ISNULL(x.TaxAmount, 0) END) AS Total
    FROM dbo.PODetail x
    WHERE x.CompanyCode = h.CompanyCode
      AND x.BranchCode  = h.BranchCode
      AND x.PONo        = h.PONo
      AND x.PORelNo     = h.PORelNo
) totals;
GO

-- ----------------------------------------------------------------------------
-- 8. Procurement / PurchaseInvoice -> dbo.vw_Rpt_Procurement_PurchaseInvoice
-- ----------------------------------------------------------------------------
CREATE OR ALTER VIEW dbo.vw_Rpt_Procurement_PurchaseInvoice
AS
SELECT
    h.CompanyCode                                             AS CompanyCode,
    h.BranchCode                                              AS BranchCode,
    h.DocNo                                                   AS DocumentNo,

    ISNULL(c.CompanyName, h.CompanyCode)                      AS Header_CompanyName,
    ISNULL(c.LegalName, ISNULL(c.CompanyName, h.CompanyCode)) AS Header_CompanyLegalName,
    ISNULL(c.RegistrationNo, N'')                             AS Header_CompanyRegistrationNo,
    ISNULL(c.Address1, N'')                                   AS Header_CompanyAddress1,
    ISNULL(c.Address2, N'')                                   AS Header_CompanyAddress2,
    ISNULL(c.Address3, N'')                                   AS Header_CompanyAddress3,
    ISNULL(c.Phone, N'')                                      AS Header_CompanyPhone,
    ISNULL(c.Email, N'')                                      AS Header_CompanyEmail,

    h.DocNo                                                   AS Header_DocNo,
    h.DocDate                                                 AS Header_DocDate,
    h.Status                                                  AS Header_Status,
    ISNULL(h.InvNo, N'')                                      AS Header_SupplierInvNo,
    ISNULL(h.RefNo, N'')                                      AS Header_RefNo,
    ISNULL(h.VendorCode, N'')                                 AS Header_VendorCode,
    ISNULL(h.VendorName, N'')                                 AS Header_VendorName,
    ISNULL(h.InvAddress1, N'')                                AS Header_InvAddress1,
    ISNULL(h.InvAddress2, N'')                                AS Header_InvAddress2,
    ISNULL(h.InvAddress3, N'')                                AS Header_InvAddress3,
    ISNULL(h.InvAddress4, N'')                                AS Header_InvAddress4,
    ISNULL(h.City, N'')                                       AS Header_City,
    ISNULL(h.State, N'')                                      AS Header_State,
    ISNULL(h.PostalCode, N'')                                 AS Header_PostalCode,
    ISNULL(h.Country, N'')                                    AS Header_Country,
    ISNULL(h.Tel, N'')                                        AS Header_Tel,
    ISNULL(h.Currency, N'')                                   AS Header_Currency,
    ISNULL(h.CurrRate, 1)                                     AS Header_CurrRate,
    ISNULL(h.PayCode, N'')                                    AS Header_PayCode,
    ISNULL(h.Remarks, N'')                                    AS Header_Remarks,
    ISNULL(h.GrossAmnt, 0)                                    AS Header_GrossAmnt,
    ISNULL(h.Taxes, 0)                                        AS Header_Taxes,
    ISNULL(h.TotAmnt, 0)                                      AS Header_TotAmnt,

    ISNULL(d.Line, 0)                                         AS Line,
    ISNULL(d.ICode, N'')                                      AS ICode,
    ISNULL(d.IDesc, N'')                                      AS IDesc,
    ISNULL(d.PONo, N'')                                       AS PoNo,
    COALESCE(NULLIF(d.SellingUOM, N''), d.StdUOM, N'')        AS Uom,
    ISNULL(d.Qty, 0)                                          AS Qty,
    ISNULL(d.UnitPrice, 0)                                    AS UnitPrice,
    ISNULL(d.Amount, 0)                                       AS Amount,
    ISNULL(d.TaxGroup, N'')                                   AS TaxGroup,
    ISNULL(d.TaxAmt, 0)                                       AS TaxAmt,
    ISNULL(d.NetAmount, 0)                                    AS NetAmount,
    ISNULL(d.Remarks, N'')                                    AS Remarks
FROM dbo.POInvoice h
LEFT JOIN dbo.Company c ON c.CompanyCode = h.CompanyCode
LEFT JOIN dbo.POInvoiceDetail d
    ON d.CompanyCode = h.CompanyCode
   AND d.BranchCode  = h.BranchCode
   AND d.DocNo       = h.DocNo
WHERE h.DeletedAtUtc IS NULL;
GO

-- ----------------------------------------------------------------------------
-- 9. Procurement / PurchaseCreditNote -> dbo.vw_Rpt_Procurement_PurchaseCreditNote
-- ----------------------------------------------------------------------------
CREATE OR ALTER VIEW dbo.vw_Rpt_Procurement_PurchaseCreditNote
AS
SELECT
    h.CompanyCode                                             AS CompanyCode,
    h.BranchCode                                              AS BranchCode,
    h.DocNo                                                   AS DocumentNo,

    ISNULL(c.CompanyName, h.CompanyCode)                      AS Header_CompanyName,
    ISNULL(c.LegalName, ISNULL(c.CompanyName, h.CompanyCode)) AS Header_CompanyLegalName,
    ISNULL(c.RegistrationNo, N'')                             AS Header_CompanyRegistrationNo,
    ISNULL(c.Address1, N'')                                   AS Header_CompanyAddress1,
    ISNULL(c.Address2, N'')                                   AS Header_CompanyAddress2,
    ISNULL(c.Address3, N'')                                   AS Header_CompanyAddress3,
    ISNULL(c.Phone, N'')                                      AS Header_CompanyPhone,
    ISNULL(c.Email, N'')                                      AS Header_CompanyEmail,

    h.DocNo                                                   AS Header_DocNo,
    h.DocDate                                                 AS Header_DocDate,
    h.Status                                                  AS Header_Status,
    h.Type                                                    AS Header_Type,
    ISNULL(h.InvNo, N'')                                      AS Header_InvNo,
    ISNULL(h.SupplierDocNo, N'')                              AS Header_SupplierDocNo,
    ISNULL(h.RefNo, N'')                                      AS Header_RefNo,
    ISNULL(h.ReasonCode, N'')                                 AS Header_ReasonCode,
    ISNULL(h.VendorCode, N'')                                 AS Header_VendorCode,
    ISNULL(h.VendorName, N'')                                 AS Header_VendorName,
    ISNULL(h.InvAddress1, N'')                                AS Header_InvAddress1,
    ISNULL(h.InvAddress2, N'')                                AS Header_InvAddress2,
    ISNULL(h.InvAddress3, N'')                                AS Header_InvAddress3,
    ISNULL(h.InvAddress4, N'')                                AS Header_InvAddress4,
    ISNULL(h.City, N'')                                       AS Header_City,
    ISNULL(h.State, N'')                                      AS Header_State,
    ISNULL(h.PostalCode, N'')                                 AS Header_PostalCode,
    ISNULL(h.Country, N'')                                    AS Header_Country,
    ISNULL(h.Tel, N'')                                        AS Header_Tel,
    ISNULL(h.Currency, N'')                                   AS Header_Currency,
    ISNULL(h.CurrRate, 1)                                     AS Header_CurrRate,
    ISNULL(h.PayCode, N'')                                    AS Header_PayCode,
    ISNULL(h.Remarks, N'')                                    AS Header_Remarks,
    ISNULL(h.GrossAmnt, 0)                                    AS Header_GrossAmnt,
    ISNULL(h.Taxes, 0)                                        AS Header_Taxes,
    ISNULL(h.TotAmnt, 0)                                      AS Header_TotAmnt,

    ISNULL(d.Line, 0)                                         AS Line,
    ISNULL(d.ICode, N'')                                      AS ICode,
    ISNULL(d.IDesc, N'')                                      AS IDesc,
    ISNULL(d.PoNo, N'')                                       AS PoNo,
    COALESCE(NULLIF(d.SellingUOM, N''), d.StdUOM, N'')        AS Uom,
    ISNULL(d.Qty, 0)                                          AS Qty,
    ISNULL(d.UnitPrice, 0)                                    AS UnitPrice,
    ISNULL(d.Amount, 0)                                       AS Amount,
    ISNULL(d.TaxGroup, N'')                                   AS TaxGroup,
    ISNULL(d.TaxAmt, 0)                                       AS TaxAmt,
    ISNULL(d.NetAmount, 0)                                    AS NetAmount,
    ISNULL(d.Remarks, N'')                                    AS Remarks
FROM dbo.PoCdn h
LEFT JOIN dbo.Company c ON c.CompanyCode = h.CompanyCode
LEFT JOIN dbo.PoCdnDetail d
    ON d.CompanyCode = h.CompanyCode
   AND d.BranchCode  = h.BranchCode
   AND d.DocNo       = h.DocNo
WHERE h.Type = N'CN'
  AND h.DeletedAtUtc IS NULL;
GO

-- ----------------------------------------------------------------------------
-- 10. Procurement / PurchaseDebitNote -> dbo.vw_Rpt_Procurement_PurchaseDebitNote
-- ----------------------------------------------------------------------------
CREATE OR ALTER VIEW dbo.vw_Rpt_Procurement_PurchaseDebitNote
AS
SELECT
    h.CompanyCode                                             AS CompanyCode,
    h.BranchCode                                              AS BranchCode,
    h.DocNo                                                   AS DocumentNo,

    ISNULL(c.CompanyName, h.CompanyCode)                      AS Header_CompanyName,
    ISNULL(c.LegalName, ISNULL(c.CompanyName, h.CompanyCode)) AS Header_CompanyLegalName,
    ISNULL(c.RegistrationNo, N'')                             AS Header_CompanyRegistrationNo,
    ISNULL(c.Address1, N'')                                   AS Header_CompanyAddress1,
    ISNULL(c.Address2, N'')                                   AS Header_CompanyAddress2,
    ISNULL(c.Address3, N'')                                   AS Header_CompanyAddress3,
    ISNULL(c.Phone, N'')                                      AS Header_CompanyPhone,
    ISNULL(c.Email, N'')                                      AS Header_CompanyEmail,

    h.DocNo                                                   AS Header_DocNo,
    h.DocDate                                                 AS Header_DocDate,
    h.Status                                                  AS Header_Status,
    h.Type                                                    AS Header_Type,
    ISNULL(h.InvNo, N'')                                      AS Header_InvNo,
    ISNULL(h.SupplierDocNo, N'')                              AS Header_SupplierDocNo,
    ISNULL(h.RefNo, N'')                                      AS Header_RefNo,
    ISNULL(h.ReasonCode, N'')                                 AS Header_ReasonCode,
    ISNULL(h.VendorCode, N'')                                 AS Header_VendorCode,
    ISNULL(h.VendorName, N'')                                 AS Header_VendorName,
    ISNULL(h.InvAddress1, N'')                                AS Header_InvAddress1,
    ISNULL(h.InvAddress2, N'')                                AS Header_InvAddress2,
    ISNULL(h.InvAddress3, N'')                                AS Header_InvAddress3,
    ISNULL(h.InvAddress4, N'')                                AS Header_InvAddress4,
    ISNULL(h.City, N'')                                       AS Header_City,
    ISNULL(h.State, N'')                                      AS Header_State,
    ISNULL(h.PostalCode, N'')                                 AS Header_PostalCode,
    ISNULL(h.Country, N'')                                    AS Header_Country,
    ISNULL(h.Tel, N'')                                        AS Header_Tel,
    ISNULL(h.Currency, N'')                                   AS Header_Currency,
    ISNULL(h.CurrRate, 1)                                     AS Header_CurrRate,
    ISNULL(h.PayCode, N'')                                    AS Header_PayCode,
    ISNULL(h.Remarks, N'')                                    AS Header_Remarks,
    ISNULL(h.GrossAmnt, 0)                                    AS Header_GrossAmnt,
    ISNULL(h.Taxes, 0)                                        AS Header_Taxes,
    ISNULL(h.TotAmnt, 0)                                      AS Header_TotAmnt,

    ISNULL(d.Line, 0)                                         AS Line,
    ISNULL(d.ICode, N'')                                      AS ICode,
    ISNULL(d.IDesc, N'')                                      AS IDesc,
    ISNULL(d.PoNo, N'')                                       AS PoNo,
    COALESCE(NULLIF(d.SellingUOM, N''), d.StdUOM, N'')        AS Uom,
    ISNULL(d.Qty, 0)                                          AS Qty,
    ISNULL(d.UnitPrice, 0)                                    AS UnitPrice,
    ISNULL(d.Amount, 0)                                       AS Amount,
    ISNULL(d.TaxGroup, N'')                                   AS TaxGroup,
    ISNULL(d.TaxAmt, 0)                                       AS TaxAmt,
    ISNULL(d.NetAmount, 0)                                    AS NetAmount,
    ISNULL(d.Remarks, N'')                                    AS Remarks
FROM dbo.PoCdn h
LEFT JOIN dbo.Company c ON c.CompanyCode = h.CompanyCode
LEFT JOIN dbo.PoCdnDetail d
    ON d.CompanyCode = h.CompanyCode
   AND d.BranchCode  = h.BranchCode
   AND d.DocNo       = h.DocNo
WHERE h.Type = N'DN'
  AND h.DeletedAtUtc IS NULL;
GO

PRINT N'All 10 commercial reporting SQL views created/updated successfully.';
GO

-- ============================================================================
-- INVENTORY MODULE REPORTING VIEWS (9)
-- ============================================================================

-- ----------------------------------------------------------------------------
-- 11. Inventory / GoodsReceipt -> dbo.vw_Rpt_Inventory_GoodsReceipt
-- ----------------------------------------------------------------------------
CREATE OR ALTER VIEW dbo.vw_Rpt_Inventory_GoodsReceipt
AS
SELECT
    h.CompanyCode                                             AS CompanyCode,
    h.BranchCode                                              AS BranchCode,
    CAST(h.BatchNo AS NVARCHAR(64))                           AS DocumentNo,
    CAST(h.ID AS BIGINT)                                      AS RecordId,

    ISNULL(c.CompanyName, h.CompanyCode)                      AS Header_CompanyName,
    ISNULL(c.LegalName, ISNULL(c.CompanyName, h.CompanyCode)) AS Header_CompanyLegalName,
    ISNULL(c.RegistrationNo, N'')                             AS Header_CompanyRegistrationNo,
    ISNULL(c.Address1, N'')                                   AS Header_CompanyAddress1,
    ISNULL(c.Address2, N'')                                   AS Header_CompanyAddress2,
    ISNULL(c.Phone, N'')                                      AS Header_CompanyPhone,

    h.BatchNo                                                 AS Header_BatchNo,
    h.TrxDtTime                                               AS Header_TrxDate,
    ISNULL(h.TrxType, N'')                                    AS Header_TrxType,
    ISNULL(h.BatchStatus, N'')                                AS Header_Status,
    ISNULL(h.RefNo, N'')                                      AS Header_RefNo,
    ISNULL(h.VendCode, N'')                                   AS Header_VendCode,
    ISNULL(h.VendName, N'')                                   AS Header_VendName,
    ISNULL(h.Remarks, N'')                                    AS Header_Remarks,
    ISNULL(h.UserID, N'')                                     AS Header_CreatedBy,
    ISNULL(h.PostedBy, N'')                                   AS Header_PostedBy,
    h.PostedDate                                              AS Header_PostedDate,

    ISNULL(d.TrxLineNo, 0)                                    AS Line,
    ISNULL(d.ICode, N'')                                      AS ICode,
    ISNULL(d.IDesc, N'')                                      AS IDesc,
    ISNULL(d.PO_No, N'')                                      AS PoNo,
    ISNULL(d.ToWarehouse, N'')                                AS Warehouse,
    ISNULL(d.ToLocation, N'')                                 AS Location,
    ISNULL(d.ToLot, N'')                                      AS LotNo,
    COALESCE(NULLIF(d.ToPurUOM, N''), d.ToStdUOM, N'')        AS Uom,
    COALESCE(NULLIF(d.ToPurQty, 0), d.ToStdQty, 0)            AS Qty,
    ISNULL(d.ToStdQty, 0)                                     AS StdQty,
    ISNULL(d.UnitPrice, 0)                                    AS UnitPrice,
    ISNULL(d.Cost, 0)                                         AS Amount,
    ISNULL(d.IStatus, N'')                                    AS ItemStatus,
    d.ExpiryDate                                              AS ExpiryDate,
    ISNULL(d.Remarks, N'')                                    AS Remarks
FROM dbo.IvTrxBatch h
LEFT JOIN dbo.Company c ON c.CompanyCode = h.CompanyCode
LEFT JOIN dbo.IvTrxBatchDetail d ON d.BatchId = h.ID
WHERE h.TrxType IN (N'GR', N'NG')
  AND h.DeletedAtUtc IS NULL;
GO

-- ----------------------------------------------------------------------------
-- 12. Inventory / MiscIssue -> dbo.vw_Rpt_Inventory_MiscIssue
-- ----------------------------------------------------------------------------
CREATE OR ALTER VIEW dbo.vw_Rpt_Inventory_MiscIssue
AS
SELECT
    h.CompanyCode                                             AS CompanyCode,
    h.BranchCode                                              AS BranchCode,
    CAST(h.BatchNo AS NVARCHAR(64))                           AS DocumentNo,
    CAST(h.ID AS BIGINT)                                      AS RecordId,

    ISNULL(c.CompanyName, h.CompanyCode)                      AS Header_CompanyName,
    ISNULL(c.Address1, N'')                                   AS Header_CompanyAddress1,
    ISNULL(c.Address2, N'')                                   AS Header_CompanyAddress2,
    ISNULL(c.Phone, N'')                                      AS Header_CompanyPhone,

    h.BatchNo                                                 AS Header_BatchNo,
    h.TrxDtTime                                               AS Header_TrxDate,
    ISNULL(h.BatchStatus, N'')                                AS Header_Status,
    ISNULL(h.RefNo, N'')                                      AS Header_RefNo,
    ISNULL(h.Remarks, N'')                                    AS Header_Remarks,
    ISNULL(h.UserID, N'')                                     AS Header_CreatedBy,
    ISNULL(h.PostedBy, N'')                                   AS Header_PostedBy,

    ISNULL(d.TrxLineNo, 0)                                    AS Line,
    ISNULL(d.ICode, N'')                                      AS ICode,
    ISNULL(d.IDesc, N'')                                      AS IDesc,
    ISNULL(d.FrWarehouse, N'')                                AS Warehouse,
    ISNULL(d.FrLocation, N'')                                 AS Location,
    ISNULL(d.FrLot, N'')                                      AS LotNo,
    ISNULL(d.FrStdUOM, N'')                                   AS Uom,
    ISNULL(d.FrStdQty, 0)                                     AS Qty,
    ISNULL(d.IStatus, N'')                                    AS ItemStatus,
    ISNULL(d.Reason, ISNULL(d.Remarks, N''))                  AS Remarks
FROM dbo.IvTrxBatch h
LEFT JOIN dbo.Company c ON c.CompanyCode = h.CompanyCode
LEFT JOIN dbo.IvTrxBatchDetail d ON d.BatchId = h.ID
WHERE h.TrxType = N'MI'
  AND h.DeletedAtUtc IS NULL;
GO

-- ----------------------------------------------------------------------------
-- 13. Inventory / MiscReceipt -> dbo.vw_Rpt_Inventory_MiscReceipt
-- ----------------------------------------------------------------------------
CREATE OR ALTER VIEW dbo.vw_Rpt_Inventory_MiscReceipt
AS
SELECT
    h.CompanyCode                                             AS CompanyCode,
    h.BranchCode                                              AS BranchCode,
    CAST(h.BatchNo AS NVARCHAR(64))                           AS DocumentNo,
    CAST(h.ID AS BIGINT)                                      AS RecordId,

    ISNULL(c.CompanyName, h.CompanyCode)                      AS Header_CompanyName,
    ISNULL(c.Address1, N'')                                   AS Header_CompanyAddress1,
    ISNULL(c.Address2, N'')                                   AS Header_CompanyAddress2,
    ISNULL(c.Phone, N'')                                      AS Header_CompanyPhone,

    h.BatchNo                                                 AS Header_BatchNo,
    h.TrxDtTime                                               AS Header_TrxDate,
    ISNULL(h.BatchStatus, N'')                                AS Header_Status,
    ISNULL(h.RefNo, N'')                                      AS Header_RefNo,
    ISNULL(h.Remarks, N'')                                    AS Header_Remarks,
    ISNULL(h.UserID, N'')                                     AS Header_CreatedBy,
    ISNULL(h.PostedBy, N'')                                   AS Header_PostedBy,

    ISNULL(d.TrxLineNo, 0)                                    AS Line,
    ISNULL(d.ICode, N'')                                      AS ICode,
    ISNULL(d.IDesc, N'')                                      AS IDesc,
    ISNULL(d.ToWarehouse, N'')                                AS Warehouse,
    ISNULL(d.ToLocation, N'')                                 AS Location,
    ISNULL(d.ToLot, N'')                                      AS LotNo,
    ISNULL(d.ToStdUOM, N'')                                   AS Uom,
    ISNULL(d.ToStdQty, 0)                                     AS Qty,
    ISNULL(d.UnitPrice, 0)                                    AS UnitPrice,
    ISNULL(d.IStatus, N'')                                    AS ItemStatus,
    d.ExpiryDate                                              AS ExpiryDate,
    ISNULL(d.Reason, ISNULL(d.Remarks, N''))                  AS Remarks
FROM dbo.IvTrxBatch h
LEFT JOIN dbo.Company c ON c.CompanyCode = h.CompanyCode
LEFT JOIN dbo.IvTrxBatchDetail d ON d.BatchId = h.ID
WHERE h.TrxType = N'MR'
  AND h.DeletedAtUtc IS NULL;
GO

-- ----------------------------------------------------------------------------
-- 14. Inventory / Scrap -> dbo.vw_Rpt_Inventory_Scrap
-- ----------------------------------------------------------------------------
CREATE OR ALTER VIEW dbo.vw_Rpt_Inventory_Scrap
AS
SELECT
    h.CompanyCode                                             AS CompanyCode,
    h.BranchCode                                              AS BranchCode,
    CAST(h.BatchNo AS NVARCHAR(64))                           AS DocumentNo,
    CAST(h.ID AS BIGINT)                                      AS RecordId,

    ISNULL(c.CompanyName, h.CompanyCode)                      AS Header_CompanyName,
    ISNULL(c.Address1, N'')                                   AS Header_CompanyAddress1,
    ISNULL(c.Address2, N'')                                   AS Header_CompanyAddress2,
    ISNULL(c.Phone, N'')                                      AS Header_CompanyPhone,

    h.BatchNo                                                 AS Header_BatchNo,
    h.TrxDtTime                                               AS Header_TrxDate,
    ISNULL(h.BatchStatus, N'')                                AS Header_Status,
    ISNULL(h.RefNo, N'')                                      AS Header_RefNo,
    ISNULL(h.Remarks, N'')                                    AS Header_Remarks,
    ISNULL(h.UserID, N'')                                     AS Header_CreatedBy,
    ISNULL(h.PostedBy, N'')                                   AS Header_PostedBy,

    ISNULL(d.TrxLineNo, 0)                                    AS Line,
    ISNULL(d.ICode, N'')                                      AS ICode,
    ISNULL(d.IDesc, N'')                                      AS IDesc,
    ISNULL(d.FrWarehouse, N'')                                AS Warehouse,
    ISNULL(d.FrLocation, N'')                                 AS Location,
    ISNULL(d.FrLot, N'')                                      AS LotNo,
    ISNULL(d.FrStdUOM, N'')                                   AS Uom,
    ISNULL(d.FrStdQty, 0)                                     AS Qty,
    ISNULL(d.IStatus, N'')                                    AS ItemStatus,
    ISNULL(d.Reason, ISNULL(d.Remarks, N''))                  AS Remarks
FROM dbo.IvTrxBatch h
LEFT JOIN dbo.Company c ON c.CompanyCode = h.CompanyCode
LEFT JOIN dbo.IvTrxBatchDetail d ON d.BatchId = h.ID
WHERE h.TrxType = N'SC'
  AND h.DeletedAtUtc IS NULL;
GO

-- ----------------------------------------------------------------------------
-- 15. Inventory / StockAdjustment -> dbo.vw_Rpt_Inventory_StockAdjustment
-- ----------------------------------------------------------------------------
CREATE OR ALTER VIEW dbo.vw_Rpt_Inventory_StockAdjustment
AS
SELECT
    h.CompanyCode                                             AS CompanyCode,
    h.BranchCode                                              AS BranchCode,
    CAST(h.BatchNo AS NVARCHAR(64))                           AS DocumentNo,
    CAST(h.ID AS BIGINT)                                      AS RecordId,

    ISNULL(c.CompanyName, h.CompanyCode)                      AS Header_CompanyName,
    ISNULL(c.Address1, N'')                                   AS Header_CompanyAddress1,
    ISNULL(c.Address2, N'')                                   AS Header_CompanyAddress2,
    ISNULL(c.Phone, N'')                                      AS Header_CompanyPhone,

    h.BatchNo                                                 AS Header_BatchNo,
    h.TrxDtTime                                               AS Header_TrxDate,
    ISNULL(h.BatchStatus, N'')                                AS Header_Status,
    ISNULL(h.RefNo, N'')                                      AS Header_RefNo,
    ISNULL(h.Remarks, N'')                                    AS Header_Remarks,
    ISNULL(h.UserID, N'')                                     AS Header_CreatedBy,
    ISNULL(h.PostedBy, N'')                                   AS Header_PostedBy,

    ISNULL(d.TrxLineNo, 0)                                    AS Line,
    ISNULL(d.ICode, N'')                                      AS ICode,
    ISNULL(d.IDesc, N'')                                      AS IDesc,
    COALESCE(NULLIF(d.ToWarehouse, N''), d.FrWarehouse, N'')  AS Warehouse,
    COALESCE(NULLIF(d.ToLocation, N''), d.FrLocation, N'')    AS Location,
    COALESCE(NULLIF(d.ToLot, N''), d.FrLot, N'')              AS LotNo,
    COALESCE(NULLIF(d.ToStdUOM, N''), d.FrStdUOM, N'')        AS Uom,
    CASE WHEN ISNULL(d.ToStdQty, 0) > 0 THEN d.ToStdQty ELSE -ISNULL(d.FrStdQty, 0) END AS AdjQty,
    ISNULL(d.IStatus, N'')                                    AS ItemStatus,
    ISNULL(d.Reason, ISNULL(d.Remarks, N''))                  AS Remarks
FROM dbo.IvTrxBatch h
LEFT JOIN dbo.Company c ON c.CompanyCode = h.CompanyCode
LEFT JOIN dbo.IvTrxBatchDetail d ON d.BatchId = h.ID
WHERE h.TrxType = N'ADJ'
  AND h.DeletedAtUtc IS NULL;
GO

-- ----------------------------------------------------------------------------
-- 16. Inventory / StockCount -> dbo.vw_Rpt_Inventory_StockCount
-- ----------------------------------------------------------------------------
CREATE OR ALTER VIEW dbo.vw_Rpt_Inventory_StockCount
AS
SELECT
    h.CompanyCode                                             AS CompanyCode,
    h.BranchCode                                              AS BranchCode,
    h.CountNo                                                 AS DocumentNo,
    CAST(h.ID AS BIGINT)                                      AS RecordId,

    ISNULL(c.CompanyName, h.CompanyCode)                      AS Header_CompanyName,
    ISNULL(c.Address1, N'')                                   AS Header_CompanyAddress1,
    ISNULL(c.Address2, N'')                                   AS Header_CompanyAddress2,
    ISNULL(c.Phone, N'')                                      AS Header_CompanyPhone,

    h.CountNo                                                 AS Header_CountNo,
    h.CountDate                                               AS Header_CountDate,
    ISNULL(h.Status, N'')                                     AS Header_Status,
    ISNULL(h.WHCode, N'')                                     AS Header_Warehouse,
    ISNULL(h.LocCode, N'')                                    AS Header_Location,
    ISNULL(h.IClassCode, N'')                                 AS Header_ItemClass,
    ISNULL(h.CountedBy, N'')                                  AS Header_CountedBy,
    ISNULL(h.Remark, N'')                                     AS Header_Remarks,
    ISNULL(h.PostedBy, N'')                                   AS Header_PostedBy,

    ISNULL(d.LineNumber, 0)                                   AS Line,
    ISNULL(d.ICode, N'')                                      AS ICode,
    ISNULL(d.IDesc, N'')                                      AS IDesc,
    ISNULL(d.WHCode, N'')                                     AS Warehouse,
    ISNULL(d.LocCode, N'')                                    AS Location,
    ISNULL(d.LotNo, N'')                                      AS LotNo,
    ISNULL(d.StdUom, N'')                                     AS Uom,
    ISNULL(d.SystemQty, 0)                                    AS SystemQty,
    ISNULL(d.PhysicalQty, 0)                                  AS PhysicalQty,
    ISNULL(d.PhysicalQty, 0) - ISNULL(d.SystemQty, 0)         AS VarianceQty,
    ISNULL(d.IStatus, N'')                                    AS ItemStatus
FROM dbo.IvStockCountHdr h
LEFT JOIN dbo.Company c ON c.CompanyCode = h.CompanyCode
LEFT JOIN dbo.IvStockCountLine d ON d.StockCountId = h.ID;
GO

-- ----------------------------------------------------------------------------
-- 17. Inventory / StockReturn -> dbo.vw_Rpt_Inventory_StockReturn
-- ----------------------------------------------------------------------------
CREATE OR ALTER VIEW dbo.vw_Rpt_Inventory_StockReturn
AS
SELECT
    h.CompanyCode                                             AS CompanyCode,
    h.BranchCode                                              AS BranchCode,
    CAST(h.BatchNo AS NVARCHAR(64))                           AS DocumentNo,
    CAST(h.ID AS BIGINT)                                      AS RecordId,

    ISNULL(c.CompanyName, h.CompanyCode)                      AS Header_CompanyName,
    ISNULL(c.Address1, N'')                                   AS Header_CompanyAddress1,
    ISNULL(c.Address2, N'')                                   AS Header_CompanyAddress2,
    ISNULL(c.Phone, N'')                                      AS Header_CompanyPhone,

    h.BatchNo                                                 AS Header_BatchNo,
    h.TrxDtTime                                               AS Header_TrxDate,
    ISNULL(h.BatchStatus, N'')                                AS Header_Status,
    ISNULL(h.RefNo, N'')                                      AS Header_RefNo,
    ISNULL(h.Remarks, N'')                                    AS Header_Remarks,
    ISNULL(h.UserID, N'')                                     AS Header_CreatedBy,
    ISNULL(h.PostedBy, N'')                                   AS Header_PostedBy,

    ISNULL(d.TrxLineNo, 0)                                    AS Line,
    ISNULL(d.ICode, N'')                                      AS ICode,
    ISNULL(d.IDesc, N'')                                      AS IDesc,
    ISNULL(d.InvNo, N'')                                      AS InvNo,
    ISNULL(d.ToWarehouse, N'')                                AS Warehouse,
    ISNULL(d.ToLocation, N'')                                 AS Location,
    ISNULL(d.ToLot, N'')                                      AS LotNo,
    ISNULL(d.ToStdUOM, N'')                                   AS Uom,
    ISNULL(d.ToStdQty, 0)                                     AS Qty,
    ISNULL(d.IStatus, N'')                                    AS ItemStatus,
    ISNULL(d.Reason, ISNULL(d.Remarks, N''))                  AS Remarks
FROM dbo.IvTrxBatch h
LEFT JOIN dbo.Company c ON c.CompanyCode = h.CompanyCode
LEFT JOIN dbo.IvTrxBatchDetail d ON d.BatchId = h.ID
WHERE h.TrxType = N'CR'
  AND h.DeletedAtUtc IS NULL;
GO

-- ----------------------------------------------------------------------------
-- 18. Inventory / StockTransfer -> dbo.vw_Rpt_Inventory_StockTransfer
-- ----------------------------------------------------------------------------
CREATE OR ALTER VIEW dbo.vw_Rpt_Inventory_StockTransfer
AS
SELECT
    h.CompanyCode                                             AS CompanyCode,
    h.BranchCode                                              AS BranchCode,
    CAST(h.BatchNo AS NVARCHAR(64))                           AS DocumentNo,
    CAST(h.ID AS BIGINT)                                      AS RecordId,

    ISNULL(c.CompanyName, h.CompanyCode)                      AS Header_CompanyName,
    ISNULL(c.Address1, N'')                                   AS Header_CompanyAddress1,
    ISNULL(c.Address2, N'')                                   AS Header_CompanyAddress2,
    ISNULL(c.Phone, N'')                                      AS Header_CompanyPhone,

    h.BatchNo                                                 AS Header_BatchNo,
    h.TrxDtTime                                               AS Header_TrxDate,
    ISNULL(h.BatchStatus, N'')                                AS Header_Status,
    ISNULL(h.RefNo, N'')                                      AS Header_RefNo,
    ISNULL(h.Remarks, N'')                                    AS Header_Remarks,
    ISNULL(h.UserID, N'')                                     AS Header_CreatedBy,
    ISNULL(h.PostedBy, N'')                                   AS Header_PostedBy,

    ISNULL(d.TrxLineNo, 0)                                    AS Line,
    ISNULL(d.ICode, N'')                                      AS ICode,
    ISNULL(d.IDesc, N'')                                      AS IDesc,
    ISNULL(d.FrWarehouse, N'') + CASE WHEN ISNULL(d.FrLocation, N'') <> N'' THEN N'/' + d.FrLocation ELSE N'' END AS FromWhLoc,
    ISNULL(d.ToWarehouse, N'') + CASE WHEN ISNULL(d.ToLocation, N'') <> N'' THEN N'/' + d.ToLocation ELSE N'' END AS ToWhLoc,
    COALESCE(NULLIF(d.FrLot, N''), d.ToLot, N'')              AS LotNo,
    COALESCE(NULLIF(d.FrStdUOM, N''), d.ToStdUOM, N'')        AS Uom,
    COALESCE(NULLIF(d.FrStdQty, 0), d.ToStdQty, 0)            AS Qty,
    ISNULL(d.IStatus, N'')                                    AS ItemStatus,
    ISNULL(d.Remarks, N'')                                    AS Remarks
FROM dbo.IvTrxBatch h
LEFT JOIN dbo.Company c ON c.CompanyCode = h.CompanyCode
LEFT JOIN dbo.IvTrxBatchDetail d ON d.BatchId = h.ID
WHERE h.TrxType = N'TR'
  AND h.DeletedAtUtc IS NULL;
GO

-- ----------------------------------------------------------------------------
-- 19. Inventory / VendorReturn -> dbo.vw_Rpt_Inventory_VendorReturn
-- ----------------------------------------------------------------------------
CREATE OR ALTER VIEW dbo.vw_Rpt_Inventory_VendorReturn
AS
SELECT
    h.CompanyCode                                             AS CompanyCode,
    h.BranchCode                                              AS BranchCode,
    CAST(h.BatchNo AS NVARCHAR(64))                           AS DocumentNo,
    CAST(h.ID AS BIGINT)                                      AS RecordId,

    ISNULL(c.CompanyName, h.CompanyCode)                      AS Header_CompanyName,
    ISNULL(c.Address1, N'')                                   AS Header_CompanyAddress1,
    ISNULL(c.Address2, N'')                                   AS Header_CompanyAddress2,
    ISNULL(c.Phone, N'')                                      AS Header_CompanyPhone,

    h.BatchNo                                                 AS Header_BatchNo,
    h.TrxDtTime                                               AS Header_TrxDate,
    ISNULL(h.BatchStatus, N'')                                AS Header_Status,
    ISNULL(h.RefNo, N'')                                      AS Header_RefNo,
    ISNULL(h.VendCode, N'')                                   AS Header_VendCode,
    ISNULL(h.VendName, N'')                                   AS Header_VendName,
    ISNULL(h.Remarks, N'')                                    AS Header_Remarks,
    ISNULL(h.UserID, N'')                                     AS Header_CreatedBy,
    ISNULL(h.PostedBy, N'')                                   AS Header_PostedBy,

    ISNULL(d.TrxLineNo, 0)                                    AS Line,
    ISNULL(d.ICode, N'')                                      AS ICode,
    ISNULL(d.IDesc, N'')                                      AS IDesc,
    ISNULL(d.PO_No, N'')                                      AS PoNo,
    ISNULL(d.FrWarehouse, N'')                                AS Warehouse,
    ISNULL(d.FrLocation, N'')                                 AS Location,
    ISNULL(d.FrLot, N'')                                      AS LotNo,
    ISNULL(d.FrStdUOM, N'')                                   AS Uom,
    ISNULL(d.FrStdQty, 0)                                     AS Qty,
    ISNULL(d.IStatus, N'')                                    AS ItemStatus,
    ISNULL(d.Reason, ISNULL(d.Remarks, N''))                  AS Remarks
FROM dbo.IvTrxBatch h
LEFT JOIN dbo.Company c ON c.CompanyCode = h.CompanyCode
LEFT JOIN dbo.IvTrxBatchDetail d ON d.BatchId = h.ID
WHERE h.TrxType = N'VR'
  AND h.DeletedAtUtc IS NULL;
GO

-- ============================================================================
-- PRODUCTION / PLANNING MODULE REPORTING VIEWS (7)
-- ============================================================================

-- ----------------------------------------------------------------------------
-- 20. Production / WorkOrder -> dbo.vw_Rpt_Production_WorkOrder
-- ----------------------------------------------------------------------------
CREATE OR ALTER VIEW dbo.vw_Rpt_Production_WorkOrder
AS
SELECT
    h.CompanyCode                                             AS CompanyCode,
    h.BranchCode                                              AS BranchCode,
    h.WorkOrderNo                                             AS DocumentNo,
    h.UID                                                     AS RecordId,

    ISNULL(c.CompanyName, h.CompanyCode)                      AS Header_CompanyName,
    ISNULL(c.Address1, N'')                                   AS Header_CompanyAddress1,
    ISNULL(c.Address2, N'')                                   AS Header_CompanyAddress2,
    ISNULL(c.Phone, N'')                                      AS Header_CompanyPhone,

    h.WorkOrderNo                                             AS Header_WorkOrderNo,
    ISNULL(h.Status, N'')                                     AS Header_Status,
    ISNULL(h.ProductCode, N'')                                AS Header_ProductCode,
    ISNULL(h.ProductDescription, N'')                         AS Header_ProductDescription,
    ISNULL(h.SourceDefinitionCode, N'')                       AS Header_DefinitionCode,
    h.SourceBomVersion                                        AS Header_BomVersion,
    ISNULL(h.PlannedQty, 0)                                   AS Header_PlannedQty,
    ISNULL(h.GoodQty, 0)                                      AS Header_GoodQty,
    ISNULL(h.RemainingQty, 0)                                 AS Header_RemainingQty,
    ISNULL(h.OutputUOM, N'')                                  AS Header_OutputUom,
    h.PlannedStartDateTime                                    AS Header_PlannedStart,
    h.PlannedCompletionDateTime                               AS Header_PlannedCompletion,
    ISNULL(h.SourceReference, N'')                            AS Header_SourceReference,
    ISNULL(h.Remark, N'')                                     AS Header_Remarks,

    ISNULL(m.[LineNo], 0)                                     AS Line,
    ISNULL(m.ComponentCode, N'')                              AS ICode,
    ISNULL(m.ComponentDescription, N'')                       AS IDesc,
    ISNULL(m.WarehouseCode, N'')                              AS Warehouse,
    ISNULL(m.RequiredUOM, N'')                                AS Uom,
    ISNULL(effective.RequiredQty, ISNULL(m.RequiredQty, 0))     AS RequiredQty,
    ISNULL(m.IssuedQty, 0)                                    AS IssuedQty,
    ISNULL(m.ConsumedQty, 0)                                  AS ConsumedQty,
    ISNULL(m.IssueMethod, N'')                                AS IssueMethod
FROM dbo.PrWorkOrder h
LEFT JOIN dbo.Company c ON c.CompanyCode = h.CompanyCode
LEFT JOIN dbo.PrWorkOrderMaterial m ON m.WorkOrderID = h.UID
OUTER APPLY
(
    SELECT TOP (1)
        CASE
            WHEN changeLine.TargetUID = m.UID AND restoration.TargetUID IS NULL
                THEN changeLine.RetainedRequiredQty
            WHEN changeLine.ReplacementMaterialID = m.UID AND restoration.TargetUID IS NOT NULL
                THEN CONVERT(decimal(18,4), 0)
            ELSE m.RequiredQty
        END AS RequiredQty
    FROM dbo.PrWorkOrderChangeLine changeLine
    INNER JOIN dbo.PrWorkOrderChange changeHeader ON changeHeader.UID = changeLine.ChangeOrderID
    OUTER APPLY
    (
        SELECT TOP (1) restoreLine.TargetUID
        FROM dbo.PrWorkOrderChangeLine restoreLine
        INNER JOIN dbo.PrWorkOrderChange restoreHeader ON restoreHeader.UID = restoreLine.ChangeOrderID
        WHERE restoreHeader.WorkOrderID = h.UID AND restoreHeader.Status = N'APPLIED'
          AND restoreLine.ChangeType = N'RESTORE_MATERIAL' AND restoreLine.TargetUID = changeLine.TargetUID
    ) restoration
    WHERE changeHeader.WorkOrderID = h.UID AND changeHeader.Status = N'APPLIED'
      AND changeLine.ChangeType = N'REMAINING_MATERIAL'
      AND (changeLine.TargetUID = m.UID OR changeLine.ReplacementMaterialID = m.UID)
    ORDER BY changeLine.UID DESC
) effective;
GO

-- ----------------------------------------------------------------------------
-- 21. Production / MaterialIssue -> dbo.vw_Rpt_Production_MaterialIssue
-- ----------------------------------------------------------------------------
CREATE OR ALTER VIEW dbo.vw_Rpt_Production_MaterialIssue
AS
SELECT
    h.CompanyCode                                             AS CompanyCode,
    h.BranchCode                                              AS BranchCode,
    CAST(h.BatchNo AS NVARCHAR(64))                           AS DocumentNo,
    CAST(h.ID AS BIGINT)                                      AS RecordId,

    ISNULL(c.CompanyName, h.CompanyCode)                      AS Header_CompanyName,
    ISNULL(c.Address1, N'')                                   AS Header_CompanyAddress1,
    ISNULL(c.Address2, N'')                                   AS Header_CompanyAddress2,
    ISNULL(c.Phone, N'')                                      AS Header_CompanyPhone,

    h.BatchNo                                                 AS Header_BatchNo,
    h.TrxDtTime                                               AS Header_IssueDate,
    ISNULL(h.BatchStatus, N'')                                AS Header_Status,
    ISNULL(wo.WorkOrderNo, N'')                               AS Header_WorkOrderNo,
    ISNULL(wo.ProductCode, N'')                               AS Header_ProductCode,
    ISNULL(wo.ProductDescription, N'')                        AS Header_ProductDescription,
    ISNULL(h.RefNo, N'')                                      AS Header_RefNo,
    ISNULL(h.Remarks, N'')                                    AS Header_Remarks,
    ISNULL(h.PostedBy, N'')                                   AS Header_PostedBy,

    ISNULL(d.TrxLineNo, 0)                                    AS Line,
    ISNULL(d.ICode, N'')                                      AS ICode,
    ISNULL(d.IDesc, N'')                                      AS IDesc,
    ISNULL(d.FrWarehouse, N'')                                AS Warehouse,
    ISNULL(d.FrLocation, N'')                                 AS Location,
    ISNULL(d.FrLot, N'')                                      AS LotNo,
    ISNULL(d.FrStdUOM, N'')                                   AS Uom,
    ISNULL(d.FrStdQty, 0)                                     AS Qty,
    ISNULL(ml.ExcessIssueReason, ISNULL(d.Remarks, N''))      AS Remarks
FROM dbo.IvTrxBatch h
LEFT JOIN dbo.Company c ON c.CompanyCode = h.CompanyCode
LEFT JOIN dbo.IvTrxBatchDetail d ON d.BatchId = h.ID
    AND d.DocumentRevision = (SELECT MAX(currentDetail.DocumentRevision)
        FROM dbo.IvTrxBatchDetail currentDetail
        WHERE currentDetail.BatchId = h.ID AND currentDetail.CompanyCode = h.CompanyCode
          AND currentDetail.BranchCode = h.BranchCode AND currentDetail.TrxType = h.TrxType)
LEFT JOIN dbo.PrMaterialIssueLine ml ON ml.InventoryBatchDetailID = d.ID
    AND ml.DocumentRevision = d.DocumentRevision
LEFT JOIN dbo.PrWorkOrder wo ON wo.UID = ml.WorkOrderID
WHERE h.TrxType = N'IP'
  AND h.DeletedAtUtc IS NULL;
GO

-- ----------------------------------------------------------------------------
-- 22. Production / DailyProduction -> dbo.vw_Rpt_Production_DailyProduction
-- ----------------------------------------------------------------------------
CREATE OR ALTER VIEW dbo.vw_Rpt_Production_DailyProduction
AS
SELECT
    h.CompanyCode                                             AS CompanyCode,
    h.BranchCode                                              AS BranchCode,
    h.DocumentNo                                              AS DocumentNo,
    h.UID                                                     AS RecordId,

    ISNULL(c.CompanyName, h.CompanyCode)                      AS Header_CompanyName,
    ISNULL(c.Address1, N'')                                   AS Header_CompanyAddress1,
    ISNULL(c.Address2, N'')                                   AS Header_CompanyAddress2,
    ISNULL(c.Phone, N'')                                      AS Header_CompanyPhone,

    h.DocumentNo                                              AS Header_DocNo,
    h.ProductionDate                                          AS Header_ProductionDate,
    ISNULL(h.Status, N'')                                     AS Header_Status,
    ISNULL(wo.WorkOrderNo, N'')                               AS Header_WorkOrderNo,
    ISNULL(h.OutputItemCode, N'')                             AS Header_OutputItemCode,
    ISNULL(h.OutputType, N'')                                 AS Header_OutputType,
    ISNULL(h.OutputLotNo, N'')                                AS Header_OutputLotNo,
    ISNULL(h.ShiftCode, N'')                                  AS Header_ShiftCode,
    COALESCE(NULLIF(h.ActualMachineCode, N''), h.PlannedMachineCode, N'') AS Header_MachineCode,
    ISNULL(h.OperatorCode, N'')                               AS Header_OperatorCode,
    ISNULL(h.GoodQty, 0)                                      AS Header_GoodQty,
    ISNULL(h.ScrapQty, 0)                                     AS Header_ScrapQty,
    ISNULL(h.RejectQty, 0)                                    AS Header_RejectQty,
    ISNULL(h.HoldQty, 0)                                      AS Header_HoldQty,
    ISNULL(h.OutputUOM, N'')                                  AS Header_OutputUom,

    ROW_NUMBER() OVER (PARTITION BY h.UID ORDER BY m.UID)     AS Line,
    ISNULL(m.ComponentCode, N'')                              AS ICode,
    ISNULL(m.SupplySource, N'')                               AS SupplySource,
    ISNULL(m.RequiredUOM, N'')                                AS Uom,
    ISNULL(m.StandardQty, 0)                                  AS StandardQty,
    ISNULL(m.ConsumeQty, 0)                                   AS ConsumeQty,
    ISNULL(m.VarianceQty, 0)                                  AS VarianceQty,
    ISNULL(m.VarianceReasonText, N'')                         AS Remarks
FROM dbo.PrProductionOutput h
LEFT JOIN dbo.Company c ON c.CompanyCode = h.CompanyCode
LEFT JOIN dbo.PrWorkOrder wo ON wo.UID = h.WorkOrderID
LEFT JOIN dbo.PrProductionOutputMaterial m ON m.ProductionOutputID = h.UID
    AND m.CompanyCode = h.CompanyCode AND m.BranchCode = h.BranchCode
    AND m.DocumentRevision = h.DocumentRevision
WHERE h.DeletedAtUtc IS NULL;
GO

-- ----------------------------------------------------------------------------
-- 23. Production / FinishedGoodReceipt -> dbo.vw_Rpt_Production_FinishedGoodReceipt
-- ----------------------------------------------------------------------------
CREATE OR ALTER VIEW dbo.vw_Rpt_Production_FinishedGoodReceipt
AS
SELECT
    h.CompanyCode                                             AS CompanyCode,
    h.BranchCode                                              AS BranchCode,
    CAST(b.BatchNo AS NVARCHAR(64))                           AS DocumentNo,
    CAST(h.BatchId AS BIGINT)                                 AS RecordId,

    ISNULL(c.CompanyName, h.CompanyCode)                      AS Header_CompanyName,
    ISNULL(c.Address1, N'')                                   AS Header_CompanyAddress1,
    ISNULL(c.Address2, N'')                                   AS Header_CompanyAddress2,
    ISNULL(c.Phone, N'')                                      AS Header_CompanyPhone,

    b.BatchNo                                                 AS Header_BatchNo,
    b.TrxDtTime                                               AS Header_ReceiptDate,
    ISNULL(b.BatchStatus, N'')                                AS Header_Status,
    ISNULL(wo.WorkOrderNo, N'')                               AS Header_WorkOrderNo,
    ISNULL(wo.ProductCode, N'')                               AS Header_ProductCode,
    ISNULL(wo.ProductDescription, N'')                        AS Header_ProductDescription,
    ISNULL(b.RefNo, N'')                                      AS Header_RefNo,
    ISNULL(b.Remarks, N'')                                    AS Header_Remarks,
    ISNULL(b.PostedBy, N'')                                   AS Header_PostedBy,

    ISNULL(d.TrxLineNo, 0)                                    AS Line,
    ISNULL(d.ICode, N'')                                      AS ICode,
    ISNULL(d.IDesc, N'')                                      AS IDesc,
    ISNULL(d.ToWarehouse, N'')                                AS Warehouse,
    ISNULL(d.ToLocation, N'')                                 AS Location,
    ISNULL(d.ToLot, N'')                                      AS LotNo,
    ISNULL(d.ToStdUOM, N'')                                   AS Uom,
    ISNULL(d.ToStdQty, 0)                                     AS Qty,
    ISNULL(d.IStatus, N'')                                    AS ItemStatus,
    ISNULL(d.Remarks, N'')                                    AS Remarks
FROM dbo.PrFinishedGoodReceipt h
INNER JOIN dbo.IvTrxBatch b ON b.ID = h.BatchId
LEFT JOIN dbo.Company c ON c.CompanyCode = h.CompanyCode
LEFT JOIN dbo.PrWorkOrder wo ON wo.UID = h.WorkOrderId
LEFT JOIN dbo.IvTrxBatchDetail d ON d.BatchId = h.BatchId
WHERE h.DeletedAtUtc IS NULL;
GO

-- ----------------------------------------------------------------------------
-- 24. Production / WorkOrderTransfer -> dbo.vw_Rpt_Production_WorkOrderTransfer
-- ----------------------------------------------------------------------------
CREATE OR ALTER VIEW dbo.vw_Rpt_Production_WorkOrderTransfer
AS
SELECT
    h.CompanyCode                                             AS CompanyCode,
    h.BranchCode                                              AS BranchCode,
    h.TransferNo                                              AS DocumentNo,
    h.UID                                                     AS RecordId,

    ISNULL(c.CompanyName, h.CompanyCode)                      AS Header_CompanyName,
    ISNULL(c.Address1, N'')                                   AS Header_CompanyAddress1,
    ISNULL(c.Address2, N'')                                   AS Header_CompanyAddress2,
    ISNULL(c.Phone, N'')                                      AS Header_CompanyPhone,

    h.TransferNo                                              AS Header_TransferNo,
    h.TransferDateTime                                        AS Header_TransferDate,
    ISNULL(h.Status, N'')                                     AS Header_Status,
    ISNULL(h.SourceWorkOrderNo, N'')                          AS Header_SourceWoNo,
    ISNULL(h.SourceWorkCentreCode, N'') + N' / ' + ISNULL(h.SourceProcessCode, N'') AS Header_SourceWcProc,
    ISNULL(h.TargetWorkOrderNo, N'')                          AS Header_TargetWoNo,
    ISNULL(h.TargetConsumingWorkCentreCode, N'') + N' / ' + ISNULL(h.TargetConsumingProcessCode, N'') AS Header_TargetWcProc,
    ISNULL(h.Remark, N'')                                     AS Header_Remarks,
    ISNULL(h.PostedBy, N'')                                   AS Header_PostedBy,

    1                                                         AS Line,
    ISNULL(h.ItemCode, N'')                                   AS ICode,
    ISNULL(h.PoolCode, N'')                                   AS PoolCode,
    ISNULL(h.LotNo, N'')                                      AS LotNo,
    ISNULL(h.Uom, N'')                                        AS Uom,
    ISNULL(h.Qty, 0)                                          AS Qty,
    ISNULL(h.BaseQty, 0)                                      AS BaseQty,
    ISNULL(h.BaseUom, N'')                                    AS BaseUom,
    ISNULL(h.Remark, N'')                                     AS Remarks
FROM dbo.PrWorkOrderTransfer h
LEFT JOIN dbo.Company c ON c.CompanyCode = h.CompanyCode
WHERE h.DeletedAtUtc IS NULL;
GO

-- ----------------------------------------------------------------------------
-- 25. Production / StockReturn -> dbo.vw_Rpt_Production_StockReturn
-- ----------------------------------------------------------------------------
CREATE OR ALTER VIEW dbo.vw_Rpt_Production_StockReturn
AS
SELECT
    h.CompanyCode                                             AS CompanyCode,
    h.BranchCode                                              AS BranchCode,
    CAST(b.BatchNo AS NVARCHAR(64))                           AS DocumentNo,
    CAST(h.BatchId AS BIGINT)                                 AS RecordId,

    ISNULL(c.CompanyName, h.CompanyCode)                      AS Header_CompanyName,
    ISNULL(c.Address1, N'')                                   AS Header_CompanyAddress1,
    ISNULL(c.Address2, N'')                                   AS Header_CompanyAddress2,
    ISNULL(c.Phone, N'')                                      AS Header_CompanyPhone,

    b.BatchNo                                                 AS Header_BatchNo,
    b.TrxDtTime                                               AS Header_ReturnDate,
    ISNULL(b.BatchStatus, N'')                                AS Header_Status,
    ISNULL(wo.WorkOrderNo, N'')                               AS Header_WorkOrderNo,
    ISNULL(wo.ProductCode, N'')                               AS Header_ProductCode,
    ISNULL(b.RefNo, N'')                                      AS Header_RefNo,
    ISNULL(b.Remarks, N'')                                    AS Header_Remarks,
    ISNULL(b.PostedBy, N'')                                   AS Header_PostedBy,

    ISNULL(d.TrxLineNo, 0)                                    AS Line,
    COALESCE(NULLIF(d.ICode, N''), lot.ItemCode, N'')         AS ICode,
    COALESCE(NULLIF(d.IDesc, N''), lot.Description, N'')      AS IDesc,
    ISNULL(d.ToWarehouse, N'')                                AS Warehouse,
    ISNULL(d.ToLocation, N'')                                 AS Location,
    COALESCE(NULLIF(d.ToLot, N''), lot.LotNo, N'')            AS LotNo,
    COALESCE(NULLIF(l.SourceUom, N''), d.ToStdUOM, N'')       AS Uom,
    COALESCE(NULLIF(l.RequestedQty, 0), d.ToStdQty, 0)        AS Qty,
    ISNULL(d.Remarks, N'')                                    AS Remarks
FROM dbo.PrProductionStockReturn h
INNER JOIN dbo.IvTrxBatch b ON b.ID = h.BatchId
LEFT JOIN dbo.Company c ON c.CompanyCode = h.CompanyCode
LEFT JOIN dbo.PrWorkOrder wo ON wo.UID = h.WorkOrderId
LEFT JOIN dbo.PrProductionStockReturnLine l ON l.BatchId = h.BatchId
LEFT JOIN dbo.IvTrxBatchDetail d ON d.ID = l.DetailId
LEFT JOIN dbo.PrProductionBalLot lot ON lot.UID = l.ProductionBalLotId
WHERE h.DeletedAtUtc IS NULL;
GO

-- ----------------------------------------------------------------------------
-- 26. Production / StockAdjustment -> dbo.vw_Rpt_Production_StockAdjustment
-- ----------------------------------------------------------------------------
CREATE OR ALTER VIEW dbo.vw_Rpt_Production_StockAdjustment
AS
SELECT
    h.CompanyCode                                             AS CompanyCode,
    h.BranchCode                                              AS BranchCode,
    CAST(b.BatchNo AS NVARCHAR(64))                           AS DocumentNo,
    CAST(h.BatchId AS BIGINT)                                 AS RecordId,

    ISNULL(c.CompanyName, h.CompanyCode)                      AS Header_CompanyName,
    ISNULL(c.Address1, N'')                                   AS Header_CompanyAddress1,
    ISNULL(c.Address2, N'')                                   AS Header_CompanyAddress2,
    ISNULL(c.Phone, N'')                                      AS Header_CompanyPhone,

    b.BatchNo                                                 AS Header_BatchNo,
    b.TrxDtTime                                               AS Header_AdjustmentDate,
    ISNULL(b.BatchStatus, N'')                                AS Header_Status,
    ISNULL(wo.WorkOrderNo, N'')                               AS Header_WorkOrderNo,
    ISNULL(wo.ProductCode, N'')                               AS Header_ProductCode,
    ISNULL(b.RefNo, N'')                                      AS Header_RefNo,
    ISNULL(b.Remarks, N'')                                    AS Header_Remarks,
    ISNULL(b.PostedBy, N'')                                   AS Header_PostedBy,

    ROW_NUMBER() OVER (PARTITION BY h.BatchId ORDER BY l.Id)  AS Line,
    ISNULL(lot.ItemCode, N'')                                 AS ICode,
    ISNULL(lot.Description, N'')                              AS IDesc,
    ISNULL(lot.Kind, N'')                                     AS PoolKind,
    ISNULL(lot.LotNo, N'')                                    AS LotNo,
    ISNULL(l.SourceUom, N'')                                  AS Uom,
    ISNULL(l.AdjustmentQty, 0)                                AS AdjQty,
    ISNULL(l.BaseQty, 0)                                      AS BaseQty,
    ISNULL(l.CostOverrideReason, N'')                         AS Remarks
FROM dbo.PrProductionStockAdjustment h
INNER JOIN dbo.IvTrxBatch b ON b.ID = h.BatchId
LEFT JOIN dbo.Company c ON c.CompanyCode = h.CompanyCode
LEFT JOIN dbo.PrWorkOrder wo ON wo.UID = h.WorkOrderId
LEFT JOIN dbo.PrProductionStockAdjustmentLine l ON l.BatchId = h.BatchId
LEFT JOIN dbo.PrProductionBalLot lot ON lot.UID = l.ProductionBalLotId
WHERE h.DeletedAtUtc IS NULL;
GO

PRINT N'All 26 reporting SQL views (Sales, Procurement, Inventory, Production) created/updated successfully.';
GO
