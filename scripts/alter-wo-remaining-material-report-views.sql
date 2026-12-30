-- Upgrade only the three Work Order execution report views.
-- Review and merge any site-specific view customizations before running this script.
-- Run the remaining-material schema upgrade first. This script does not post or change business data.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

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
