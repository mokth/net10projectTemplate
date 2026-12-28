-- Additional reporting-only views for protected starter layouts. No business DML, no grants.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
SET XACT_ABORT ON;
SET NOCOUNT ON;
DECLARE @ExpectedDatabase sysname=NULL,@Apply bit=0;
IF @ExpectedDatabase IS NULL OR DB_ID()<=4 OR @ExpectedDatabase COLLATE Latin1_General_100_BIN2<>DB_NAME() COLLATE Latin1_General_100_BIN2
    THROW 51680,'Select the exact intended database.',1;
IF @@TRANCOUNT<>0 THROW 51681,'Run outside a transaction.',1;
BEGIN TRY
    BEGIN TRAN;
    DECLARE @lock int,@sql nvarchar(max),@v1 nvarchar(max),@alter nvarchar(max);
    EXEC @lock=sys.sp_getapplock @Resource=N'CentralReportAdditionalViews-v1',@LockMode=N'Exclusive',@LockOwner=N'Transaction',@LockTimeout=10000;
    IF @lock<0 THROW 51682,'Reporting views busy.',1;
    SET @sql=N'CREATE VIEW dbo.vw_RptLayout_Sales_Quotation AS
SELECT
    h.CompanyCode AS CompanyCode,
    h.BranchCode AS BranchCode,
    h.QTNo AS DocumentNo,
    CAST(h.CustRel AS int) AS Revision,
    ISNULL(c.CompanyName,h.CompanyCode) AS Header_CompanyName,
    ISNULL(c.LegalName,ISNULL(c.CompanyName,h.CompanyCode)) AS Header_CompanyLegalName,
    ISNULL(c.RegistrationNo,N'''') AS Header_CompanyRegistrationNo,
    ISNULL(c.Address1,N'''') AS Header_CompanyAddress1,
    ISNULL(c.Address2,N'''') AS Header_CompanyAddress2,
    ISNULL(c.Address3,N'''') AS Header_CompanyAddress3,
    h.QTNo AS Header_DocumentNo,
    h.QTDate AS Header_DocumentDate,
    h.Status AS Header_Status,
    h.CustRel AS Header_CustRel,
    h.ValidUntil AS Header_ValidUntil,
    ISNULL(h.CustName,N'''') AS Header_Party,
    h.CustCode AS Header_PartyCode,
    ISNULL(h.InvAddress1,N'''') AS Header_Address1,
    ISNULL(h.InvAddress2,N'''') AS Header_Address2,
    ISNULL(h.CustPO,N'''') AS Header_Reference,
    ISNULL(h.Currency,N'''') AS Header_Currency,
    ISNULL(h.DeliveryTerms,N'''') AS Header_Terms,
    ISNULL(l.Line,0) AS Line,
    ISNULL(l.ICode,N'''') AS ICode,
    ISNULL(l.IDesc,N'''') AS IDesc,
    ISNULL(l.SellingUOM,N'''') AS Uom,
    l.OrderQty AS Qty,
    l.UnitPrice AS UnitPrice,
    l.NetAmount AS NetAmount,
    h.GrossAmnt AS Header_GrossAmnt,
    h.Taxes AS Header_Taxes,
    h.TotAmnt AS Header_TotAmnt
FROM dbo.SaQT h
LEFT JOIN dbo.SaQTDetail l ON l.CompanyCode=h.CompanyCode AND l.BranchCode=h.BranchCode AND l.QTNo=h.QTNo AND l.CustRel=h.CustRel
LEFT JOIN dbo.Company c ON c.CompanyCode=h.CompanyCode;';
    IF OBJECT_ID(N'dbo.vw_RptLayout_Sales_Quotation') IS NULL EXEC sys.sp_executesql @sql;
    ELSE IF OBJECT_ID(N'dbo.vw_RptLayout_Sales_Quotation',N'V') IS NULL OR OBJECT_DEFINITION(OBJECT_ID(N'dbo.vw_RptLayout_Sales_Quotation')) IS NULL OR OBJECT_DEFINITION(OBJECT_ID(N'dbo.vw_RptLayout_Sales_Quotation')) COLLATE Latin1_General_100_BIN2<>@sql COLLATE Latin1_General_100_BIN2
        THROW 51683,'Existing vw_RptLayout_Sales_Quotation differs; review without overwrite.',1;
    SET @sql=N'CREATE VIEW dbo.vw_RptLayout_Sales_DeliveryRequest AS
SELECT
    h.CompanyCode AS CompanyCode,
    h.BranchCode AS BranchCode,
    h.DeliveryRequestNo AS DocumentNo,
    h.UID AS RecordId,
    ISNULL(c.CompanyName,h.CompanyCode) AS Header_CompanyName,
    ISNULL(c.LegalName,ISNULL(c.CompanyName,h.CompanyCode)) AS Header_CompanyLegalName,
    ISNULL(c.RegistrationNo,N'''') AS Header_CompanyRegistrationNo,
    ISNULL(c.Address1,N'''') AS Header_CompanyAddress1,
    ISNULL(c.Address2,N'''') AS Header_CompanyAddress2,
    ISNULL(c.Address3,N'''') AS Header_CompanyAddress3,
    h.DeliveryRequestNo AS Header_DocumentNo,
    h.RequiredDate AS Header_DocumentDate,
    h.Status AS Header_Status,
    h.ProductCode AS Header_ProductCode,
    ISNULL(h.ProductDescription,N'''') AS Header_ProductDescription,
    h.ProductionUOM AS Header_ProductionUom,
    h.RequestedQty AS Header_RequestedQty,
    CAST(ROW_NUMBER() OVER(PARTITION BY h.UID ORDER BY l.UID) AS int) AS Line,
    ISNULL(l.SONo,N'''') AS SourceSo,
    CAST(l.CustRel AS decimal(18,0)) AS SourceRevision,
    CAST(l.SOLine AS decimal(18,0)) AS SourceLine,
    ISNULL(l.ProductionUOM,N'''') AS Uom,
    l.AllocatedProductionQty AS Qty,
    CASE WHEN l.IsActive=1 THEN N''Active'' WHEN l.UID IS NOT NULL THEN N''Released'' ELSE N'''' END AS ActiveFlag
FROM dbo.SaDeliveryRequest h
LEFT JOIN dbo.SaDeliveryRequestSource l ON l.DeliveryRequestID=h.UID AND l.CompanyCode=h.CompanyCode AND l.BranchCode=h.BranchCode
LEFT JOIN dbo.Company c ON c.CompanyCode=h.CompanyCode;';
    IF OBJECT_ID(N'dbo.vw_RptLayout_Sales_DeliveryRequest') IS NULL EXEC sys.sp_executesql @sql;
    ELSE IF OBJECT_ID(N'dbo.vw_RptLayout_Sales_DeliveryRequest',N'V') IS NULL OR OBJECT_DEFINITION(OBJECT_ID(N'dbo.vw_RptLayout_Sales_DeliveryRequest')) IS NULL OR OBJECT_DEFINITION(OBJECT_ID(N'dbo.vw_RptLayout_Sales_DeliveryRequest')) COLLATE Latin1_General_100_BIN2<>@sql COLLATE Latin1_General_100_BIN2
        THROW 51683,'Existing vw_RptLayout_Sales_DeliveryRequest differs; review without overwrite.',1;
    SET @v1=N'CREATE VIEW dbo.vw_RptLayout_Procurement_SelfBilledInvoice AS
SELECT
    h.CompanyCode AS CompanyCode,
    h.BranchCode AS BranchCode,
    h.DocNo AS DocumentNo,
    ISNULL(c.CompanyName,h.CompanyCode) AS Header_CompanyName,
    ISNULL(c.LegalName,ISNULL(c.CompanyName,h.CompanyCode)) AS Header_CompanyLegalName,
    ISNULL(c.RegistrationNo,N'''') AS Header_CompanyRegistrationNo,
    ISNULL(c.Address1,N'''') AS Header_CompanyAddress1,
    ISNULL(c.Address2,N'''') AS Header_CompanyAddress2,
    ISNULL(c.Address3,N'''') AS Header_CompanyAddress3,
    h.DocNo AS Header_DocumentNo,
    h.DocDate AS Header_DocumentDate,
    h.Status AS Header_Status,
    ISNULL(h.VendorName,N'''') AS Header_Party,
    h.VendorCode AS Header_PartyCode,
    ISNULL(h.Currency,N'''') AS Header_Currency,
    ISNULL(l.Line,0) AS Line,
    ISNULL(l.ICode,N'''') AS ICode,
    ISNULL(l.IDesc,N'''') AS IDesc,
    ISNULL(l.StdUOM,N'''') AS Uom,
    l.Qty AS Qty,
    l.UnitPrice AS UnitPrice,
    l.NetAmount AS NetAmount,
    h.GrossAmnt AS Header_GrossAmnt,
    h.Taxes AS Header_Taxes,
    h.TotAmnt AS Header_TotAmnt
FROM dbo.POSbInvoice h
LEFT JOIN dbo.POSbInvoiceDetail l ON l.CompanyCode=h.CompanyCode AND l.BranchCode=h.BranchCode AND l.DocNo=h.DocNo
LEFT JOIN dbo.Company c ON c.CompanyCode=h.CompanyCode;';
    SET @sql=N'CREATE VIEW dbo.vw_RptLayout_Procurement_SelfBilledInvoice AS
SELECT
    h.CompanyCode AS CompanyCode,
    h.BranchCode AS BranchCode,
    h.DocNo AS DocumentNo,
    ISNULL(c.CompanyName,h.CompanyCode) AS Header_CompanyName,
    ISNULL(c.LegalName,ISNULL(c.CompanyName,h.CompanyCode)) AS Header_CompanyLegalName,
    ISNULL(c.RegistrationNo,N'''') AS Header_CompanyRegistrationNo,
    ISNULL(c.Address1,N'''') AS Header_CompanyAddress1,
    ISNULL(c.Address2,N'''') AS Header_CompanyAddress2,
    ISNULL(c.Address3,N'''') AS Header_CompanyAddress3,
    h.DocNo AS Header_DocumentNo,
    h.DocDate AS Header_DocumentDate,
    h.Status AS Header_Status,
    ISNULL(h.IRBMStatus,N'''') AS Header_IrbmStatus,
    ISNULL(h.VendorName,N'''') AS Header_Party,
    h.VendorCode AS Header_PartyCode,
    ISNULL(h.Currency,N'''') AS Header_Currency,
    ISNULL(l.Line,0) AS Line,
    ISNULL(l.ICode,N'''') AS ICode,
    ISNULL(l.IDesc,N'''') AS IDesc,
    ISNULL(l.StdUOM,N'''') AS Uom,
    l.Qty AS Qty,
    l.UnitPrice AS UnitPrice,
    l.NetAmount AS NetAmount,
    h.GrossAmnt AS Header_GrossAmnt,
    h.Taxes AS Header_Taxes,
    h.TotAmnt AS Header_TotAmnt
FROM dbo.POSbInvoice h
LEFT JOIN dbo.POSbInvoiceDetail l ON l.CompanyCode=h.CompanyCode AND l.BranchCode=h.BranchCode AND l.DocNo=h.DocNo
LEFT JOIN dbo.Company c ON c.CompanyCode=h.CompanyCode;';
    SET @alter=STUFF(@sql,1,6,N'ALTER');
    IF OBJECT_ID(N'dbo.vw_RptLayout_Procurement_SelfBilledInvoice') IS NULL EXEC sys.sp_executesql @sql;
    ELSE IF OBJECT_ID(N'dbo.vw_RptLayout_Procurement_SelfBilledInvoice',N'V') IS NOT NULL AND OBJECT_DEFINITION(OBJECT_ID(N'dbo.vw_RptLayout_Procurement_SelfBilledInvoice')) COLLATE Latin1_General_100_BIN2=@v1 COLLATE Latin1_General_100_BIN2
        EXEC sys.sp_executesql @alter;
    ELSE IF OBJECT_ID(N'dbo.vw_RptLayout_Procurement_SelfBilledInvoice',N'V') IS NULL OR OBJECT_DEFINITION(OBJECT_ID(N'dbo.vw_RptLayout_Procurement_SelfBilledInvoice')) IS NULL OR OBJECT_DEFINITION(OBJECT_ID(N'dbo.vw_RptLayout_Procurement_SelfBilledInvoice')) COLLATE Latin1_General_100_BIN2 NOT IN (@sql COLLATE Latin1_General_100_BIN2,@alter COLLATE Latin1_General_100_BIN2)
        THROW 51683,'Existing vw_RptLayout_Procurement_SelfBilledInvoice differs; review without overwrite.',1;
    SET @v1=N'CREATE VIEW dbo.vw_RptLayout_Procurement_SelfBilledCreditNote AS
SELECT
    h.CompanyCode AS CompanyCode,
    h.BranchCode AS BranchCode,
    h.DocNo AS DocumentNo,
    ISNULL(c.CompanyName,h.CompanyCode) AS Header_CompanyName,
    ISNULL(c.LegalName,ISNULL(c.CompanyName,h.CompanyCode)) AS Header_CompanyLegalName,
    ISNULL(c.RegistrationNo,N'''') AS Header_CompanyRegistrationNo,
    ISNULL(c.Address1,N'''') AS Header_CompanyAddress1,
    ISNULL(c.Address2,N'''') AS Header_CompanyAddress2,
    ISNULL(c.Address3,N'''') AS Header_CompanyAddress3,
    h.DocNo AS Header_DocumentNo,
    h.DocDate AS Header_DocumentDate,
    h.Status AS Header_Status,
    ISNULL(h.VendorName,N'''') AS Header_Party,
    h.VendorCode AS Header_PartyCode,
    ISNULL(h.Currency,N'''') AS Header_Currency,
    ISNULL(h.OriginSbInvNo,N'''') AS Header_OriginalInvoice,
    ISNULL(l.Line,0) AS Line,
    ISNULL(l.ICode,N'''') AS ICode,
    ISNULL(l.IDesc,N'''') AS IDesc,
    ISNULL(l.StdUOM,N'''') AS Uom,
    l.Qty AS Qty,
    l.UnitPrice AS UnitPrice,
    l.NetAmount AS NetAmount,
    h.GrossAmnt AS Header_GrossAmnt,
    h.Taxes AS Header_Taxes,
    h.TotAmnt AS Header_TotAmnt
FROM dbo.POSbCdn h
LEFT JOIN dbo.POSbCdnDetail l ON l.CompanyCode=h.CompanyCode AND l.BranchCode=h.BranchCode AND l.DocNo=h.DocNo
LEFT JOIN dbo.Company c ON c.CompanyCode=h.CompanyCode
WHERE h.Type=N''CN'';';
    SET @sql=N'CREATE VIEW dbo.vw_RptLayout_Procurement_SelfBilledCreditNote AS
SELECT
    h.CompanyCode AS CompanyCode,
    h.BranchCode AS BranchCode,
    h.DocNo AS DocumentNo,
    ISNULL(c.CompanyName,h.CompanyCode) AS Header_CompanyName,
    ISNULL(c.LegalName,ISNULL(c.CompanyName,h.CompanyCode)) AS Header_CompanyLegalName,
    ISNULL(c.RegistrationNo,N'''') AS Header_CompanyRegistrationNo,
    ISNULL(c.Address1,N'''') AS Header_CompanyAddress1,
    ISNULL(c.Address2,N'''') AS Header_CompanyAddress2,
    ISNULL(c.Address3,N'''') AS Header_CompanyAddress3,
    h.DocNo AS Header_DocumentNo,
    h.DocDate AS Header_DocumentDate,
    h.Status AS Header_Status,
    ISNULL(h.IRBMStatus,N'''') AS Header_IrbmStatus,
    ISNULL(h.VendorName,N'''') AS Header_Party,
    h.VendorCode AS Header_PartyCode,
    ISNULL(h.Currency,N'''') AS Header_Currency,
    ISNULL(h.OriginSbInvNo,N'''') AS Header_OriginalInvoice,
    ISNULL(l.Line,0) AS Line,
    ISNULL(l.ICode,N'''') AS ICode,
    ISNULL(l.IDesc,N'''') AS IDesc,
    ISNULL(l.StdUOM,N'''') AS Uom,
    l.Qty AS Qty,
    l.UnitPrice AS UnitPrice,
    l.NetAmount AS NetAmount,
    h.GrossAmnt AS Header_GrossAmnt,
    h.Taxes AS Header_Taxes,
    h.TotAmnt AS Header_TotAmnt
FROM dbo.POSbCdn h
LEFT JOIN dbo.POSbCdnDetail l ON l.CompanyCode=h.CompanyCode AND l.BranchCode=h.BranchCode AND l.DocNo=h.DocNo
LEFT JOIN dbo.Company c ON c.CompanyCode=h.CompanyCode
WHERE h.Type=N''CN'';';
    SET @alter=STUFF(@sql,1,6,N'ALTER');
    IF OBJECT_ID(N'dbo.vw_RptLayout_Procurement_SelfBilledCreditNote') IS NULL EXEC sys.sp_executesql @sql;
    ELSE IF OBJECT_ID(N'dbo.vw_RptLayout_Procurement_SelfBilledCreditNote',N'V') IS NOT NULL AND OBJECT_DEFINITION(OBJECT_ID(N'dbo.vw_RptLayout_Procurement_SelfBilledCreditNote')) COLLATE Latin1_General_100_BIN2=@v1 COLLATE Latin1_General_100_BIN2
        EXEC sys.sp_executesql @alter;
    ELSE IF OBJECT_ID(N'dbo.vw_RptLayout_Procurement_SelfBilledCreditNote',N'V') IS NULL OR OBJECT_DEFINITION(OBJECT_ID(N'dbo.vw_RptLayout_Procurement_SelfBilledCreditNote')) IS NULL OR OBJECT_DEFINITION(OBJECT_ID(N'dbo.vw_RptLayout_Procurement_SelfBilledCreditNote')) COLLATE Latin1_General_100_BIN2 NOT IN (@sql COLLATE Latin1_General_100_BIN2,@alter COLLATE Latin1_General_100_BIN2)
        THROW 51683,'Existing vw_RptLayout_Procurement_SelfBilledCreditNote differs; review without overwrite.',1;
    SET @v1=N'CREATE VIEW dbo.vw_RptLayout_Procurement_SelfBilledDebitNote AS
SELECT
    h.CompanyCode AS CompanyCode,
    h.BranchCode AS BranchCode,
    h.DocNo AS DocumentNo,
    ISNULL(c.CompanyName,h.CompanyCode) AS Header_CompanyName,
    ISNULL(c.LegalName,ISNULL(c.CompanyName,h.CompanyCode)) AS Header_CompanyLegalName,
    ISNULL(c.RegistrationNo,N'''') AS Header_CompanyRegistrationNo,
    ISNULL(c.Address1,N'''') AS Header_CompanyAddress1,
    ISNULL(c.Address2,N'''') AS Header_CompanyAddress2,
    ISNULL(c.Address3,N'''') AS Header_CompanyAddress3,
    h.DocNo AS Header_DocumentNo,
    h.DocDate AS Header_DocumentDate,
    h.Status AS Header_Status,
    ISNULL(h.VendorName,N'''') AS Header_Party,
    h.VendorCode AS Header_PartyCode,
    ISNULL(h.Currency,N'''') AS Header_Currency,
    ISNULL(h.OriginSbInvNo,N'''') AS Header_OriginalInvoice,
    ISNULL(l.Line,0) AS Line,
    ISNULL(l.ICode,N'''') AS ICode,
    ISNULL(l.IDesc,N'''') AS IDesc,
    ISNULL(l.StdUOM,N'''') AS Uom,
    l.Qty AS Qty,
    l.UnitPrice AS UnitPrice,
    l.NetAmount AS NetAmount,
    h.GrossAmnt AS Header_GrossAmnt,
    h.Taxes AS Header_Taxes,
    h.TotAmnt AS Header_TotAmnt
FROM dbo.POSbCdn h
LEFT JOIN dbo.POSbCdnDetail l ON l.CompanyCode=h.CompanyCode AND l.BranchCode=h.BranchCode AND l.DocNo=h.DocNo
LEFT JOIN dbo.Company c ON c.CompanyCode=h.CompanyCode
WHERE h.Type=N''DN'';';
    SET @sql=N'CREATE VIEW dbo.vw_RptLayout_Procurement_SelfBilledDebitNote AS
SELECT
    h.CompanyCode AS CompanyCode,
    h.BranchCode AS BranchCode,
    h.DocNo AS DocumentNo,
    ISNULL(c.CompanyName,h.CompanyCode) AS Header_CompanyName,
    ISNULL(c.LegalName,ISNULL(c.CompanyName,h.CompanyCode)) AS Header_CompanyLegalName,
    ISNULL(c.RegistrationNo,N'''') AS Header_CompanyRegistrationNo,
    ISNULL(c.Address1,N'''') AS Header_CompanyAddress1,
    ISNULL(c.Address2,N'''') AS Header_CompanyAddress2,
    ISNULL(c.Address3,N'''') AS Header_CompanyAddress3,
    h.DocNo AS Header_DocumentNo,
    h.DocDate AS Header_DocumentDate,
    h.Status AS Header_Status,
    ISNULL(h.IRBMStatus,N'''') AS Header_IrbmStatus,
    ISNULL(h.VendorName,N'''') AS Header_Party,
    h.VendorCode AS Header_PartyCode,
    ISNULL(h.Currency,N'''') AS Header_Currency,
    ISNULL(h.OriginSbInvNo,N'''') AS Header_OriginalInvoice,
    ISNULL(l.Line,0) AS Line,
    ISNULL(l.ICode,N'''') AS ICode,
    ISNULL(l.IDesc,N'''') AS IDesc,
    ISNULL(l.StdUOM,N'''') AS Uom,
    l.Qty AS Qty,
    l.UnitPrice AS UnitPrice,
    l.NetAmount AS NetAmount,
    h.GrossAmnt AS Header_GrossAmnt,
    h.Taxes AS Header_Taxes,
    h.TotAmnt AS Header_TotAmnt
FROM dbo.POSbCdn h
LEFT JOIN dbo.POSbCdnDetail l ON l.CompanyCode=h.CompanyCode AND l.BranchCode=h.BranchCode AND l.DocNo=h.DocNo
LEFT JOIN dbo.Company c ON c.CompanyCode=h.CompanyCode
WHERE h.Type=N''DN'';';
    SET @alter=STUFF(@sql,1,6,N'ALTER');
    IF OBJECT_ID(N'dbo.vw_RptLayout_Procurement_SelfBilledDebitNote') IS NULL EXEC sys.sp_executesql @sql;
    ELSE IF OBJECT_ID(N'dbo.vw_RptLayout_Procurement_SelfBilledDebitNote',N'V') IS NOT NULL AND OBJECT_DEFINITION(OBJECT_ID(N'dbo.vw_RptLayout_Procurement_SelfBilledDebitNote')) COLLATE Latin1_General_100_BIN2=@v1 COLLATE Latin1_General_100_BIN2
        EXEC sys.sp_executesql @alter;
    ELSE IF OBJECT_ID(N'dbo.vw_RptLayout_Procurement_SelfBilledDebitNote',N'V') IS NULL OR OBJECT_DEFINITION(OBJECT_ID(N'dbo.vw_RptLayout_Procurement_SelfBilledDebitNote')) IS NULL OR OBJECT_DEFINITION(OBJECT_ID(N'dbo.vw_RptLayout_Procurement_SelfBilledDebitNote')) COLLATE Latin1_General_100_BIN2 NOT IN (@sql COLLATE Latin1_General_100_BIN2,@alter COLLATE Latin1_General_100_BIN2)
        THROW 51683,'Existing vw_RptLayout_Procurement_SelfBilledDebitNote differs; review without overwrite.',1;
    SET @sql=N'CREATE VIEW dbo.vw_RptLayout_Procurement_Sourcing AS
SELECT
    h.CompanyCode AS CompanyCode,
    h.BranchCode AS BranchCode,
    h.SourcingNo AS DocumentNo,
    h.UID AS RecordId,
    ISNULL(c.CompanyName,h.CompanyCode) AS Header_CompanyName,
    ISNULL(c.LegalName,ISNULL(c.CompanyName,h.CompanyCode)) AS Header_CompanyLegalName,
    ISNULL(c.RegistrationNo,N'''') AS Header_CompanyRegistrationNo,
    ISNULL(c.Address1,N'''') AS Header_CompanyAddress1,
    ISNULL(c.Address2,N'''') AS Header_CompanyAddress2,
    ISNULL(c.Address3,N'''') AS Header_CompanyAddress3,
    h.SourcingNo AS Header_DocumentNo,
    h.RequestDate AS Header_DocumentDate,
    h.Status AS Header_Status,
    h.Title AS Header_Title,
    ISNULL(h.SourcePrNo,N'''') AS Header_SourcePr,
    h.RequiredDate AS Header_Required,
    ISNULL(l.[LineNo],0) AS Line,
    ISNULL(l.ICode,N'''') AS ICode,
    ISNULL(l.Description,N'''') AS IDesc,
    ISNULL(l.RequestedUom,N'''') AS Uom,
    l.RequestedQty AS Qty
FROM dbo.PoSourcingHdr h
LEFT JOIN dbo.PoSourcingLine l ON l.SourcingId=h.UID AND l.CompanyCode=h.CompanyCode AND l.BranchCode=h.BranchCode
LEFT JOIN dbo.Company c ON c.CompanyCode=h.CompanyCode;';
    IF OBJECT_ID(N'dbo.vw_RptLayout_Procurement_Sourcing') IS NULL EXEC sys.sp_executesql @sql;
    ELSE IF OBJECT_ID(N'dbo.vw_RptLayout_Procurement_Sourcing',N'V') IS NULL OR OBJECT_DEFINITION(OBJECT_ID(N'dbo.vw_RptLayout_Procurement_Sourcing')) IS NULL OR OBJECT_DEFINITION(OBJECT_ID(N'dbo.vw_RptLayout_Procurement_Sourcing')) COLLATE Latin1_General_100_BIN2<>@sql COLLATE Latin1_General_100_BIN2
        THROW 51683,'Existing vw_RptLayout_Procurement_Sourcing differs; review without overwrite.',1;
    SET @sql=N'CREATE VIEW dbo.vw_RptLayout_QA_QualityCase AS
SELECT
    h.CompanyCode AS CompanyCode,
    h.BranchCode AS BranchCode,
    h.CaseNo AS DocumentNo,
    ISNULL(c.CompanyName,h.CompanyCode) AS Header_CompanyName,
    ISNULL(c.LegalName,ISNULL(c.CompanyName,h.CompanyCode)) AS Header_CompanyLegalName,
    ISNULL(c.RegistrationNo,N'''') AS Header_CompanyRegistrationNo,
    ISNULL(c.Address1,N'''') AS Header_CompanyAddress1,
    ISNULL(c.Address2,N'''') AS Header_CompanyAddress2,
    ISNULL(c.Address3,N'''') AS Header_CompanyAddress3,
    h.CaseNo AS Header_DocumentNo,
    h.CaseDate AS Header_DocumentDate,
    h.Status AS Header_Status,
    ISNULL(h.SourceDocNo,N'''') AS Header_Source,
    ISNULL(h.SupplierName,N'''') AS Header_Party,
    ISNULL(h.ReviewDecision,N'''') AS Header_Decision,
    ISNULL(l.[LineNo],0) AS Line,
    ISNULL(l.ItemCode,N'''') AS ICode,
    ISNULL(l.ItemName,N'''') AS IDesc,
    ISNULL(l.Uom,N'''') AS Uom,
    l.Qty AS Qty,
    l.InspectedQty AS InspectedQty
FROM dbo.QaCase h
LEFT JOIN dbo.QaCaseLine l ON l.CaseId=h.UID
LEFT JOIN dbo.Company c ON c.CompanyCode=h.CompanyCode;';
    IF OBJECT_ID(N'dbo.vw_RptLayout_QA_QualityCase') IS NULL EXEC sys.sp_executesql @sql;
    ELSE IF OBJECT_ID(N'dbo.vw_RptLayout_QA_QualityCase',N'V') IS NULL OR OBJECT_DEFINITION(OBJECT_ID(N'dbo.vw_RptLayout_QA_QualityCase')) IS NULL OR OBJECT_DEFINITION(OBJECT_ID(N'dbo.vw_RptLayout_QA_QualityCase')) COLLATE Latin1_General_100_BIN2<>@sql COLLATE Latin1_General_100_BIN2
        THROW 51683,'Existing vw_RptLayout_QA_QualityCase differs; review without overwrite.',1;
    SET @sql=N'CREATE VIEW dbo.vw_RptLayout_SubCon_SendOut AS
SELECT
    h.CompanyCode AS CompanyCode,
    h.BranchCode AS BranchCode,
    h.DocNo AS DocumentNo,
    ISNULL(c.CompanyName,h.CompanyCode) AS Header_CompanyName,
    ISNULL(c.LegalName,ISNULL(c.CompanyName,h.CompanyCode)) AS Header_CompanyLegalName,
    ISNULL(c.RegistrationNo,N'''') AS Header_CompanyRegistrationNo,
    ISNULL(c.Address1,N'''') AS Header_CompanyAddress1,
    ISNULL(c.Address2,N'''') AS Header_CompanyAddress2,
    ISNULL(c.Address3,N'''') AS Header_CompanyAddress3,
    h.DocNo AS Header_DocumentNo,
    h.TrxDate AS Header_DocumentDate,
    h.Status AS Header_Status,
    ISNULL(h.SupplierName,N'''') AS Header_Party,
    h.SupplierCode AS Header_PartyCode,
    ISNULL(h.PoNo,N'''') AS Header_PoNo,
    h.PromisedReturnDate AS Header_PromisedReturn,
    ISNULL(l.[LineNo],0) AS Line,
    ISNULL(l.ItemCode,N'''') AS ICode,
    ISNULL(l.ItemName,N'''') AS IDesc,
    ISNULL(l.Uom,N'''') AS Uom,
    l.Qty AS Qty
FROM dbo.SubconDispatch h
LEFT JOIN dbo.SubconDispatchLine l ON l.DispatchId=h.UID
LEFT JOIN dbo.Company c ON c.CompanyCode=h.CompanyCode;';
    IF OBJECT_ID(N'dbo.vw_RptLayout_SubCon_SendOut') IS NULL EXEC sys.sp_executesql @sql;
    ELSE IF OBJECT_ID(N'dbo.vw_RptLayout_SubCon_SendOut',N'V') IS NULL OR OBJECT_DEFINITION(OBJECT_ID(N'dbo.vw_RptLayout_SubCon_SendOut')) IS NULL OR OBJECT_DEFINITION(OBJECT_ID(N'dbo.vw_RptLayout_SubCon_SendOut')) COLLATE Latin1_General_100_BIN2<>@sql COLLATE Latin1_General_100_BIN2
        THROW 51683,'Existing vw_RptLayout_SubCon_SendOut differs; review without overwrite.',1;
    SET @sql=N'CREATE VIEW dbo.vw_RptLayout_SubCon_ReceiveBack AS
SELECT
    h.CompanyCode AS CompanyCode,
    h.BranchCode AS BranchCode,
    h.DocNo AS DocumentNo,
    ISNULL(c.CompanyName,h.CompanyCode) AS Header_CompanyName,
    ISNULL(c.LegalName,ISNULL(c.CompanyName,h.CompanyCode)) AS Header_CompanyLegalName,
    ISNULL(c.RegistrationNo,N'''') AS Header_CompanyRegistrationNo,
    ISNULL(c.Address1,N'''') AS Header_CompanyAddress1,
    ISNULL(c.Address2,N'''') AS Header_CompanyAddress2,
    ISNULL(c.Address3,N'''') AS Header_CompanyAddress3,
    h.DocNo AS Header_DocumentNo,
    h.TrxDate AS Header_DocumentDate,
    h.Status AS Header_Status,
    ISNULL(h.SupplierName,N'''') AS Header_Party,
    h.SupplierCode AS Header_PartyCode,
    ISNULL(l.[LineNo],0) AS Line,
    ISNULL(s.ItemCode,N'''') AS ICode,
    ISNULL(s.ItemName,N'''') AS IDesc,
    ISNULL(l.Uom,N'''') AS Uom,
    l.Qty AS Qty,
    ISNULL(p.DocNo,N'''') AS SourceDoc
FROM dbo.SubconReceipt h
LEFT JOIN dbo.SubconReceiptLine l ON l.ReceiptId=h.UID LEFT JOIN dbo.SubconDispatch p ON p.UID=l.DispatchId AND p.CompanyCode=h.CompanyCode AND p.BranchCode=h.BranchCode LEFT JOIN dbo.SubconDispatchLine s ON s.UID=l.DispatchLineId AND s.DispatchId=p.UID
LEFT JOIN dbo.Company c ON c.CompanyCode=h.CompanyCode;';
    IF OBJECT_ID(N'dbo.vw_RptLayout_SubCon_ReceiveBack') IS NULL EXEC sys.sp_executesql @sql;
    ELSE IF OBJECT_ID(N'dbo.vw_RptLayout_SubCon_ReceiveBack',N'V') IS NULL OR OBJECT_DEFINITION(OBJECT_ID(N'dbo.vw_RptLayout_SubCon_ReceiveBack')) IS NULL OR OBJECT_DEFINITION(OBJECT_ID(N'dbo.vw_RptLayout_SubCon_ReceiveBack')) COLLATE Latin1_General_100_BIN2<>@sql COLLATE Latin1_General_100_BIN2
        THROW 51683,'Existing vw_RptLayout_SubCon_ReceiveBack differs; review without overwrite.',1;
    IF @Apply=1 COMMIT ELSE ROLLBACK;
END TRY
BEGIN CATCH
    IF XACT_STATE()<>0 ROLLBACK;
    THROW;
END CATCH;
