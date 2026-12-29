/* Read-only Subcon v5 preflight. Run after foundation/v2/v3/v4 and menu
   prerequisites. Result sets are diagnostics only; no repairs or writes. */
SELECT t.name AS TableName, c.name AS ColumnName, ty.name AS TypeName, c.max_length, c.scale, c.is_nullable
FROM sys.tables t JOIN sys.columns c ON c.object_id = t.object_id
JOIN sys.types ty ON ty.user_type_id = c.user_type_id
WHERE SCHEMA_NAME(t.schema_id) = N'dbo' AND t.name IN (N'SubconDispatch', N'SubconReceipt', N'SubconDispatchLine', N'SubconReceiptLine', N'SubconCustodyAllocation')
  AND c.name IN (N'CancelledAtUtc',N'CancelledBy',N'CancelReason',N'DocumentRevision',N'PromisedReturnDate',N'DispatchLineId',N'BaseQty',N'RowVersion');

SELECT OBJECT_NAME(f.parent_object_id) AS TableName, f.name, f.is_disabled, f.is_not_trusted, f.delete_referential_action_desc
FROM sys.foreign_keys f WHERE OBJECT_NAME(f.parent_object_id) LIKE N'Subcon%';
SELECT OBJECT_NAME(i.object_id) AS TableName, i.name, i.is_unique, i.is_disabled, i.filter_definition
FROM sys.indexes i WHERE OBJECT_NAME(i.object_id) LIKE N'Subcon%' AND i.is_unique = 1;

SELECT CompanyCode, BranchCode, DocKind, DocId, COUNT_BIG(*) AS ActivePrimaryCount
FROM dbo.SubconPostingLink WHERE IsActive = 1 AND PostingRole = N'PRIMARY'
GROUP BY CompanyCode, BranchCode, DocKind, DocId HAVING COUNT_BIG(*) <> 1;

SELECT CompanyCode, BranchCode, DispatchLineId, COUNT_BIG(*) AS ActiveAllocationCount
FROM dbo.SubconCustodyAllocation WHERE IsActive = 1
GROUP BY CompanyCode, BranchCode, DispatchLineId HAVING COUNT_BIG(*) <> 1;

SELECT d.CompanyCode,d.BranchCode,d.DocNo,d.SupplierCode,N'Dispatch supplier missing in branch' AS Problem
FROM dbo.SubconDispatch d LEFT JOIN dbo.POSupplier s ON s.CompanyCode=d.CompanyCode AND s.BranchCode=d.BranchCode AND s.SuppCode=d.SupplierCode
WHERE s.SuppCode IS NULL OR LEN(d.SupplierCode)>20
UNION ALL
SELECT r.CompanyCode,r.BranchCode,r.DocNo,r.SupplierCode,N'Receipt supplier missing in branch'
FROM dbo.SubconReceipt r LEFT JOIN dbo.POSupplier s ON s.CompanyCode=r.CompanyCode AND s.BranchCode=r.BranchCode AND s.SuppCode=r.SupplierCode
WHERE s.SuppCode IS NULL OR LEN(r.SupplierCode)>20
UNION ALL
SELECT g.CompanyCode,g.BranchCode,g.JobNo,g.SupplierCode,N'Job supplier missing in branch'
FROM dbo.SubconJob g LEFT JOIN dbo.POSupplier s ON s.CompanyCode=g.CompanyCode AND s.BranchCode=g.BranchCode AND s.SuppCode=g.SupplierCode
WHERE s.SuppCode IS NULL OR LEN(g.SupplierCode)>20;

SELECT d.CompanyCode,d.BranchCode,d.DocNo,d.JobId,j.JobNo,j.PrimaryDispatchDocNo,N'Ambiguous job link' AS Problem
FROM dbo.SubconDispatch d LEFT JOIN dbo.SubconJob j ON j.UID=d.JobId
WHERE d.JobId IS NOT NULL AND (j.UID IS NULL OR j.CompanyCode<>d.CompanyCode OR j.BranchCode<>d.BranchCode OR ISNULL(j.PrimaryDispatchDocNo,N'')<>d.DocNo);
-- Also inspect the reverse ownership direction. Older jobs may have a primary document number
-- but no matching dispatch JobId. Report only; never infer or repair historical ownership.
SELECT j.CompanyCode,j.BranchCode,j.JobNo,j.UID AS JobId,j.PrimaryDispatchDocNo,d.UID AS DispatchId,d.JobId AS DispatchJobId,
 N'Job primary send-out missing or not linked back to job' AS Problem
FROM dbo.SubconJob j LEFT JOIN dbo.SubconDispatch d ON d.CompanyCode=j.CompanyCode AND d.BranchCode=j.BranchCode AND d.DocNo=j.PrimaryDispatchDocNo
WHERE NULLIF(j.PrimaryDispatchDocNo,N'') IS NOT NULL AND (d.UID IS NULL OR d.JobId IS NULL OR d.JobId<>j.UID);
SELECT CompanyCode,BranchCode,PrimaryDispatchDocNo,COUNT_BIG(*) AS JobCount FROM dbo.SubconJob
WHERE NULLIF(PrimaryDispatchDocNo,N'') IS NOT NULL GROUP BY CompanyCode,BranchCode,PrimaryDispatchDocNo HAVING COUNT_BIG(*)>1;

SELECT CompanyCode,BranchCode,JobId,COUNT_BIG(*) AS DispatchCount FROM dbo.SubconDispatch
WHERE JobId IS NOT NULL GROUP BY CompanyCode,BranchCode,JobId HAVING COUNT_BIG(*)>1;

SELECT r.CompanyCode,r.BranchCode,r.DocNo,rl.LineNo,d.DocNo AS DispatchNo,N'Mismatched receipt linkage' AS Problem
FROM dbo.SubconReceiptLine rl JOIN dbo.SubconReceipt r ON r.UID=rl.ReceiptId
LEFT JOIN dbo.SubconDispatchLine dl ON dl.UID=rl.DispatchLineId
LEFT JOIN dbo.SubconDispatch d ON d.UID=rl.DispatchId
WHERE dl.UID IS NULL OR d.UID IS NULL OR dl.DispatchId<>d.UID OR r.CompanyCode<>d.CompanyCode
 OR r.BranchCode<>d.BranchCode OR r.SupplierCode<>d.SupplierCode OR rl.Qty<=0 OR rl.Uom<>dl.Uom;

WITH posted AS (
 SELECT rl.DispatchLineId, COUNT_BIG(*) AS N, SUM(rl.Qty) AS EnteredPosted, SUM(ISNULL(rl.BaseQty,0)) AS BasePosted
 FROM dbo.SubconReceiptLine rl JOIN dbo.SubconReceipt r ON r.UID=rl.ReceiptId
 WHERE r.Status=N'POSTED' GROUP BY rl.DispatchLineId
), evidence AS (
 SELECT a.CompanyCode,a.BranchCode,a.SupplierCode,d.DocNo,dl.LineNo,a.DispatchLineId,
 dl.Qty AS EnteredSent, dl.BaseQty AS BaseSent, ISNULL(p.EnteredPosted,0) AS EnteredPosted, ISNULL(p.BasePosted,0) AS BasePosted,
 ISNULL(p.N,0) AS N,a.DispatchedBaseQty,a.ReturnedBaseQty,a.ConsumedBaseQty,a.ScrapBaseQty,
 CONVERT(decimal(38,0), dl.Qty*10000) AS E, CONVERT(decimal(38,0), a.DispatchedBaseQty*10000) AS B,
 TRY_CONVERT(decimal(38,0),ISNULL(p.EnteredPosted,0)*10000) AS PE
 FROM dbo.SubconCustodyAllocation a JOIN dbo.SubconDispatchLine dl ON dl.UID=a.DispatchLineId
 JOIN dbo.SubconDispatch d ON d.UID=a.DispatchId LEFT JOIN posted p ON p.DispatchLineId=dl.UID
 WHERE a.IsActive=1
), math AS (
 SELECT *, B*PE AS Numerator FROM evidence WHERE E>0 AND PE>=0 AND PE<=E
), expected AS (
 SELECT *, (Numerator-Numerator%NULLIF(E,0))/NULLIF(E,0) +
 CASE WHEN 2*(Numerator%NULLIF(E,0)) >= E THEN 1 ELSE 0 END AS ExpectedScaled
 FROM math
)
SELECT CompanyCode,BranchCode,SupplierCode,DocNo,LineNo,EnteredSent,BaseSent,EnteredPosted,BasePosted,DispatchedBaseQty,ReturnedBaseQty,
 N'Active custody evidence or entered/base historical drift differs' AS Problem
FROM expected
WHERE BaseSent IS NULL OR BaseSent<>DispatchedBaseQty OR BasePosted<>ReturnedBaseQty
 OR ConsumedBaseQty<>0 OR ScrapBaseQty<>0 OR BasePosted>DispatchedBaseQty
 OR (EnteredPosted=EnteredSent AND BasePosted<>DispatchedBaseQty)
 OR ABS(CONVERT(decimal(38,0),BasePosted*10000)-ExpectedScaled)>CASE WHEN B%NULLIF(E,0)=0 THEN 0 ELSE N END
UNION ALL
SELECT CompanyCode,BranchCode,SupplierCode,DocNo,LineNo,EnteredSent,BaseSent,EnteredPosted,BasePosted,DispatchedBaseQty,ReturnedBaseQty,N'Invalid entered custody quantity'
FROM evidence WHERE E<=0 OR PE<0 OR PE>E OR PE IS NULL;

SELECT a.CompanyCode,a.BranchCode,a.CustodyBalLocId, SUM(a.DispatchedBaseQty-a.ReturnedBaseQty-a.ConsumedBaseQty-a.ScrapBaseQty) AS ExpectedBase,
 MAX(b.StdQty) AS PhysicalBase
FROM dbo.SubconCustodyAllocation a LEFT JOIN dbo.IvBalLoc b ON b.Id=a.CustodyBalLocId
WHERE a.IsActive=1 GROUP BY a.CompanyCode,a.BranchCode,a.CustodyBalLocId
HAVING MAX(b.Id) IS NULL OR SUM(a.DispatchedBaseQty-a.ReturnedBaseQty-a.ConsumedBaseQty-a.ScrapBaseQty)<>MAX(b.StdQty);

-- Posted documents require exactly one active primary posting link in their own scope.
WITH posted_docs AS (
 SELECT CompanyCode,BranchCode,UID,DocNo,N'DISPATCH' AS Kind FROM dbo.SubconDispatch WHERE Status=N'POSTED' AND Mode=N'INVENTORY'
 UNION ALL
 SELECT CompanyCode,BranchCode,UID,DocNo,N'RECEIPT' FROM dbo.SubconReceipt WHERE Status=N'POSTED'
)
SELECT d.CompanyCode,d.BranchCode,d.DocNo,d.Kind,COUNT_BIG(l.UID) AS ActivePrimaryCount,
 N'Missing or duplicate active posting link' AS Problem
FROM posted_docs d LEFT JOIN dbo.SubconPostingLink l ON l.CompanyCode=d.CompanyCode AND l.BranchCode=d.BranchCode
 AND l.DocKind=d.Kind AND l.DocId=d.UID AND l.IsActive=1 AND l.PostingRole=N'PRIMARY'
GROUP BY d.CompanyCode,d.BranchCode,d.DocNo,d.Kind HAVING COUNT_BIG(l.UID)<>1;

-- Posted send-out lines require a single active allocation in the same scope.
SELECT d.CompanyCode,d.BranchCode,d.DocNo,dl.LineNo,COUNT_BIG(a.UID) AS ActiveAllocationCount,
 N'Missing or duplicate active custody allocation' AS Problem
FROM dbo.SubconDispatch d JOIN dbo.SubconDispatchLine dl ON dl.DispatchId=d.UID
LEFT JOIN dbo.SubconCustodyAllocation a ON a.DispatchLineId=dl.UID AND a.DispatchId=d.UID
 AND a.CompanyCode=d.CompanyCode AND a.BranchCode=d.BranchCode AND a.SupplierCode=d.SupplierCode AND a.IsActive=1
WHERE d.Status=N'POSTED' AND d.Mode=N'INVENTORY'
GROUP BY d.CompanyCode,d.BranchCode,d.DocNo,dl.LineNo HAVING COUNT_BIG(a.UID)<>1;

-- Nonzero supplier stock without a matching active custody allocation is also a discrepancy.
SELECT b.CompanyCode,b.BranchCode,b.ID,b.ICode,b.WHCode,b.LocCode,b.StdQty,
 N'Physical supplier custody without active allocation' AS Problem
FROM dbo.IvBalLoc b JOIN dbo.IvWarehouse wh ON wh.CompanyCode=b.CompanyCode AND wh.BranchCode=b.BranchCode AND wh.WarehouseCode=b.WHCode
WHERE wh.WarehouseType=N'SUBCON' AND b.StdQty<>0 AND NOT EXISTS (
 SELECT 1 FROM dbo.SubconCustodyAllocation a WHERE a.CompanyCode=b.CompanyCode AND a.BranchCode=b.BranchCode
 AND a.CustodyBalLocId=b.ID AND a.IsActive=1);