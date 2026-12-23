-- Phase 2A view contract v1 (scratch acceptance only). Do not deploy on an ERP database.
-- No table DML, business schema alteration, grants, isolation changes or startup migration.
SET NOCOUNT ON;
SET XACT_ABORT ON;
IF DB_NAME() NOT LIKE N'RptGate0[_]%' OR LEN(DB_NAME())<>41
    OR SUBSTRING(DB_NAME(),10,32) COLLATE Latin1_General_100_BIN2 LIKE N'%[^0-9a-f]%'
    OR ISNULL(CONVERT(nvarchar(41),SESSION_CONTEXT(N'RptPhase2ViewsDatabase')),N'')<>DB_NAME()
    THROW 51400, 'Phase 2 views require a runner-owned disposable database.',1;
IF @@TRANCOUNT<>0 THROW 51401, 'Install views outside a transaction.',1;

BEGIN TRY
    BEGIN TRANSACTION;
    EXEC(N'CREATE OR ALTER VIEW dbo.vw_RptSaInvoiceHdr_v1 AS
        SELECT h.CompanyCode,h.BranchCode,h.InvNo AS DocumentNo,CAST(NULL AS smallint) AS DocumentRevision,
            h.RowVersion AS SourceRowVersion,h.InvDate AS DocumentDate,h.Status,
            h.CustCode AS PartyCode,COALESCE(h.CustName,c.CustName) AS PartyName,h.InvName AS BillingName,
            h.InvAddress1 AS BillingAddress1,h.InvAddress2 AS BillingAddress2,h.InvAddress3 AS BillingAddress3,h.InvAddress4 AS BillingAddress4,
            h.InvCity AS BillingCity,h.InvState AS BillingState,h.InvPostalCode AS BillingPostalCode,h.InvCountry AS BillingCountry,
            h.ShipName,h.ShipAddress1,h.ShipAddress2,h.ShipAddress3,CAST(NULL AS nvarchar(100)) AS ShipAddress4,
            h.ShipCity,h.ShipState,h.ShipPostalCode,h.ShipCountry,
            h.PayCode AS PaymentTerm,h.DueDate,h.PoNo AS ExternalReference,
            h.Currency,h.CurrRate AS CurrencyRate,h.GrossAmnt AS GrossAmount,h.Taxes AS TaxTotal,h.TotAmnt AS DocumentTotal,
            co.CompanyName,co.LegalName AS CompanyLegalName,
            co.Address1 AS CompanyAddress1,co.Address2 AS CompanyAddress2,co.Address3 AS CompanyAddress3,
            co.City AS CompanyCity,co.State AS CompanyState,co.PostCode AS CompanyPostalCode,co.Country AS CompanyCountry
        FROM dbo.SaInvoice h
        INNER JOIN dbo.Company co ON co.CompanyCode=h.CompanyCode
        LEFT JOIN dbo.SaCust c ON c.CompanyCode=h.CompanyCode AND c.CustCode=h.CustCode
        WHERE h.DeletedAtUtc IS NULL AND co.IsActive=1');
    EXEC(N'CREATE OR ALTER VIEW dbo.vw_RptSaInvoiceDtl_v1 AS
        SELECT d.CompanyCode,d.BranchCode,d.InvNo AS DocumentNo,CAST(NULL AS smallint) AS DocumentRevision,
            d.[Line] AS LineNumber,d.ICode AS ItemCode,d.IDesc AS Description,
            d.Qty AS Quantity,d.StdQty AS StandardQuantity,d.StdUom AS StandardUom,
            CAST(NULL AS nvarchar(10)) AS DocumentUom,
            d.UnitPrice,d.Amount,d.NetAmount,d.TaxAmt AS TaxAmount,d.TaxGrCode AS TaxGroup,d.IsInclusive AS TaxInclusive,
            d.ItemDiscount AS Discount1,d.ItemDiscount2 AS Discount2,d.ItemDiscount3 AS Discount3,
            d.ItemDiscount4 AS Discount4,d.ItemDiscount5 AS Discount5,d.ItemDiscount6 AS Discount6,
            d.ItemDiscAmount AS DiscountAmount1,d.ItemDiscAmount1 AS DiscountAmount2,
            d.SONo AS SourceOrderNo,d.SOLine AS SourceOrderLine,d.CustRel AS SourceOrderRevision,
            CASE WHEN d.LinkDo=1 THEN d.DONo END AS SourceDeliveryNo,
            CASE WHEN d.LinkDo=1 THEN d.DOLine END AS SourceDeliveryLine
        FROM dbo.SaInvoiceDetail d');
    EXEC(N'CREATE OR ALTER VIEW dbo.vw_RptPoOrderHdr_v1 AS
        SELECT h.CompanyCode,h.BranchCode,h.PONo AS DocumentNo,h.PORelNo AS DocumentRevision,
            h.RowVersion AS SourceRowVersion,h.PODt AS DocumentDate,h.POStat AS Status,
            h.VendCode AS PartyCode,h.VendName AS PartyName,CAST(NULL AS nvarchar(100)) AS BillingName,
            h.VendAddress1 AS BillingAddress1,h.VendAddress2 AS BillingAddress2,h.VendAddress3 AS BillingAddress3,h.VendAddress4 AS BillingAddress4,
            h.VendCity AS BillingCity,h.VendState AS BillingState,h.VendPostal AS BillingPostalCode,h.VendCountryCode AS BillingCountry,
            h.ShipName,h.ShipAddress1,h.ShipAddress2,h.ShipAddress3,h.ShipAddress4,
            h.ShipCity,h.ShipState,h.ShipPostal AS ShipPostalCode,h.ShipCountryCode AS ShipCountry,
            h.TermCode AS PaymentTerm,h.BuyingTerm, h.QuatationNo AS ExternalReference,h.CurCode AS Currency,
            co.CompanyName,co.LegalName AS CompanyLegalName,
            co.Address1 AS CompanyAddress1,co.Address2 AS CompanyAddress2,co.Address3 AS CompanyAddress3,
            co.City AS CompanyCity,co.State AS CompanyState,co.PostCode AS CompanyPostalCode,co.Country AS CompanyCountry
        FROM dbo.POOrder h
        INNER JOIN dbo.Company co ON co.CompanyCode=h.CompanyCode
        WHERE co.IsActive=1');
    EXEC(N'CREATE OR ALTER VIEW dbo.vw_RptPoOrderDtl_v1 AS
        SELECT d.CompanyCode,d.BranchCode,d.PONo AS DocumentNo,d.PORelNo AS DocumentRevision,
            CONVERT(int,d.[Line]) AS LineNumber,d.ICode AS ItemCode,d.IDes AS Description,d.PODesc AS OrderDescription,
            d.POPurQty AS Quantity,d.POQty AS StandardQuantity,d.StdUOM AS StandardUom,d.PurchaseUOM AS DocumentUom,
            d.POUnitPrice AS UnitPrice,d.Amount,d.NetAmount,d.TaxAmount,d.TaxGroup,d.IsInclusive AS TaxInclusive,
            d.Discount AS Discount1,d.ItemDiscount AS Discount2,d.ItemDiscount1 AS Discount3,
            d.DiscountType AS DiscountType1,d.DiscountType1 AS DiscountType2,
            d.ETADate AS ExpectedDate,d.PRNo AS SourceRequestNo,d.PRLineNo AS SourceRequestLine,d.VendorPartNo,d.CurCode AS LineCurrency
        FROM dbo.PODetail d');
    COMMIT;
END TRY
BEGIN CATCH
    IF XACT_STATE()<>0 ROLLBACK;
    THROW;
END CATCH;
