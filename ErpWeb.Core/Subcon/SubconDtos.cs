namespace ErpWeb.Core.Subcon;

public sealed class SubconResult
{
    public bool Succeeded { get; init; }
    public string? ErrorMessage { get; init; }
    public string? InfoMessage { get; init; }
    public SubconPolicyDto? Policy { get; init; }
    public SubconDispatchDto? Dispatch { get; init; }
    public SubconReceiptDto? Receipt { get; init; }
    public SubconListPage? ListPage { get; init; }
    public SubconOutstandingPage? Outstanding { get; init; }
    public SubconWorkbenchPage? Workbench { get; init; }
    public SubconDispatchLineLookupPage? DispatchLineLookup { get; init; }
    public SubconJobDto? Job { get; init; }
    public SubconPoLineLookupPage? PoLines { get; init; }
    public static SubconResult OkPoLines(SubconPoLineLookupPage page) => new() { Succeeded = true, PoLines = page };
    public IReadOnlyList<SubconCustodyReconciliationRow>? Reconciliation { get; init; }
    public IReadOnlyList<SubconSupplierCustodyMapDto>? SupplierCustodyMaps { get; init; }
    public SubconSupplierCustodyMapDto? SupplierCustodyMap { get; init; }
    public bool CanUseProductionMode { get; init; }

    public static SubconResult Fail(string message) => new() { Succeeded = false, ErrorMessage = message };

    public static SubconResult OkPolicy(SubconPolicyDto policy, string? info = null) =>
        new() { Succeeded = true, Policy = policy, InfoMessage = info };

    public static SubconResult OkDispatch(SubconDispatchDto item, bool canUseProductionMode = false, string? info = null) =>
        new() { Succeeded = true, Dispatch = item, CanUseProductionMode = canUseProductionMode, InfoMessage = info };

    public static SubconResult OkReceipt(SubconReceiptDto item, string? info = null) =>
        new() { Succeeded = true, Receipt = item, InfoMessage = info };

    public static SubconResult OkReconciliation(IReadOnlyList<SubconCustodyReconciliationRow> rows) =>
        new() { Succeeded = true, Reconciliation = rows };

    public static SubconResult OkSupplierCustodyMaps(IReadOnlyList<SubconSupplierCustodyMapDto> rows) =>
        new() { Succeeded = true, SupplierCustodyMaps = rows };

    public static SubconResult OkSupplierCustodyMap(SubconSupplierCustodyMapDto row, string? info = null) =>
        new() { Succeeded = true, SupplierCustodyMap = row, InfoMessage = info };

    public static SubconResult OkList(SubconListPage page, bool canUseProductionMode = false) =>
        new() { Succeeded = true, ListPage = page, CanUseProductionMode = canUseProductionMode };

    public static SubconResult OkWorkbench(SubconWorkbenchPage page, bool canUseProductionMode = false) =>
        new() { Succeeded = true, Workbench = page, CanUseProductionMode = canUseProductionMode };

    public static SubconResult OkDispatchLineLookup(SubconDispatchLineLookupPage page) =>
        new() { Succeeded = true, DispatchLineLookup = page };

    public static SubconResult OkJob(SubconJobDto job, SubconDispatchDto? dispatch = null, bool canUseProductionMode = false) =>
        new() { Succeeded = true, Job = job, Dispatch = dispatch, CanUseProductionMode = canUseProductionMode };
}

public sealed class SubconPolicyDto
{
    public int Version { get; init; }
    public bool SubconEnabled { get; init; }
    public bool InventoryModeEnabled { get; init; }
    public bool ProductionModeEnabled { get; init; }
    public bool InventoryCustodyPostEnabled { get; init; }
    public bool LotReturnEnabled { get; init; }
    public bool BomConversionEnabled { get; init; }
    public bool ProductionWipEnabled { get; init; }
    public bool FeeCapitalizationEnabled { get; init; }
    public string? DefaultCustodyWarehouseCode { get; init; }
    public bool IsPublished { get; init; }
    public byte[] RowVersion { get; init; } = [];
    public bool LiveCustodyReady => SubconEnabled && InventoryCustodyPostEnabled;
}

public sealed class SubconPolicySaveCommand
{
    public bool SubconEnabled { get; init; }
    public bool InventoryModeEnabled { get; init; }
    public bool ProductionModeEnabled { get; init; }
    public bool InventoryCustodyPostEnabled { get; init; }
    public bool LotReturnEnabled { get; init; }
    public bool BomConversionEnabled { get; init; }
    public bool ProductionWipEnabled { get; init; }
    public bool FeeCapitalizationEnabled { get; init; }
    public string? DefaultCustodyWarehouseCode { get; init; }
    public byte[]? RowVersion { get; init; }
}

public sealed class SubconSupplierCustodyMapDto
{
    public long Uid { get; init; }
    public string SupplierCode { get; init; } = string.Empty;
    public string? SupplierName { get; init; }
    public string CustodyWarehouseCode { get; init; } = string.Empty;
    public string CustodyLocationCode { get; init; } = string.Empty;
    public bool IsActive { get; init; }
    public byte[] RowVersion { get; init; } = [];
}

public sealed class SubconSupplierCustodyMapSaveCommand
{
    public string SupplierCode { get; init; } = string.Empty;
    public string CustodyWarehouseCode { get; init; } = string.Empty;
    public string CustodyLocationCode { get; init; } = string.Empty;
    public bool IsActive { get; init; } = true;
    public byte[]? RowVersion { get; init; }
}

public sealed record SubconListQuery
{
    public bool? AssemblyOnly { get; set; }
    public string? ReceiptPurpose { get; set; }
    public string? SearchText { get; set; }
    public string? Status { get; set; }
    public string? Mode { get; set; }
    public string? SupplierCode { get; set; }
    public DateTime? DateFrom { get; set; }
    public DateTime? DateTo { get; set; }
    public string Kind { get; set; } = SubconListKinds.Dispatch;
    public string? SortField { get; set; }
    public bool SortDescending { get; set; } = true;
    public int Skip { get; set; }
    public int Take { get; set; } = 20;
}

public static class SubconListKinds
{
    public const string Dispatch = "DISPATCH";
    public const string Receipt = "RECEIPT";
}

public sealed class SubconListPage
{
    public IReadOnlyList<SubconListRow> Rows { get; init; } = [];
    public int TotalCount { get; init; }
}

public sealed class SubconListRow
{
    public int DocumentRevision { get; init; }
    public string? JobKind { get; init; }
    public string? ReceiptPurpose { get; init; }
    public string ReceiptPurposeLabel => ReceiptPurpose == SubconReceiptPurposes.ReturnMaterial ? "Return materials"
        : ReceiptPurpose == SubconReceiptPurposes.Goods ? "Receive goods" : "Legacy (unclassified)";
    public string DocNo { get; init; } = string.Empty;
    public DateTime TrxDate { get; init; }
    public string Status { get; init; } = string.Empty;
    public string Mode { get; init; } = string.Empty;
    public string SupplierCode { get; init; } = string.Empty;
    public string? SupplierName { get; init; }
    public string? ItemSummary { get; init; }
    public decimal SentQty { get; init; }
    public string? Uom { get; init; }
    public int LineCount { get; init; }
    public DateTime? PromisedReturnDate { get; init; }
    public string Kind { get; init; } = SubconListKinds.Dispatch;
}

public sealed class SubconWorkbenchPage
{
    public int OpenLineCount { get; init; }
    public int OverdueLineCount { get; init; }
    public int DraftCount { get; init; }
    public IReadOnlyList<string> OutstandingByUom { get; init; } = [];
    public IReadOnlyList<SubconListRow> Rows { get; init; } = [];
    public int TotalCount { get; init; }
    public string PostingBanner { get; init; } = SubconBlockedReasons.PostingNotEnabled;
}

public sealed class SubconDispatchDto
{
    public string? JobNo { get; init; }
    public string? JobKind { get; init; }
    public string DocNo { get; init; } = string.Empty;
    public DateTime TrxDate { get; init; }
    public string Status { get; init; } = string.Empty;
    public string Mode { get; init; } = string.Empty;
    public string SupplierCode { get; init; } = string.Empty;
    public string? SupplierName { get; init; }
    public DateTime? PromisedReturnDate { get; init; }
    public string? PoNo { get; init; }
    public short? PoRelNo { get; init; }
    public short? PoLineNo { get; init; }
    public string? Remarks { get; init; }
    public int DocumentRevision { get; init; }
    public DateTime? CancelledAtUtc { get; init; }
    public string? CancelledBy { get; init; }
    public string? CancelReason { get; init; }
    public DateTime? PostedDate { get; init; }
    public string? PostedBy { get; init; }
    public int? PostedTrxBatchNo { get; init; }
    public Guid? PostedOperationId { get; init; }
    public bool CanPost { get; init; }
    public bool CanRollback { get; init; }
    public byte[] RowVersion { get; init; } = [];
    public IReadOnlyList<SubconDispatchLineDto> Lines { get; init; } = [];
    public string PostBlockedReason { get; init; } = SubconBlockedReasons.NoAtomicInventorySeam;
}

public sealed class SubconDispatchLineDto
{
    public int LineNo { get; init; }
    public string ItemCode { get; init; } = string.Empty;
    public string? ItemName { get; init; }
    public string Uom { get; init; } = string.Empty;
    public string? BaseUom { get; init; }
    public decimal Qty { get; init; }
    public decimal? BaseQty { get; init; }
    public string? StockStatus { get; init; }
    public string? WarehouseCode { get; init; }
    public string? LocationCode { get; init; }
    public string? CustodyWarehouseCode { get; init; }
    public string? CustodyLocationCode { get; init; }
    public int? CustodyBalLocId { get; init; }
    public string? LotNo { get; init; }
    public string? WorkOrderNo { get; init; }
    public string? OperationCode { get; init; }
    public DateTime? PromisedReturnDate { get; init; }
    public string? Remarks { get; init; }
}

public sealed class SubconDispatchSaveCommand
{
    public string? DocNo { get; init; }
    public DateTime TrxDate { get; init; }
    public string Mode { get; init; } = SubconModes.Inventory;
    public string SupplierCode { get; init; } = string.Empty;
    public DateTime? PromisedReturnDate { get; init; }
    public string? PoNo { get; init; }
    public short? PoRelNo { get; init; }
    public short? PoLineNo { get; init; }
    public string? Remarks { get; init; }
    public byte[]? RowVersion { get; init; }
    public IReadOnlyList<SubconDispatchLineSaveCommand> Lines { get; init; } = [];
}

public sealed class SubconDispatchLineSaveCommand
{
    public int LineNo { get; init; }
    public string ItemCode { get; init; } = string.Empty;
    public string? Uom { get; init; }
    public decimal Qty { get; init; }
    public string? WarehouseCode { get; init; }
    public string? LocationCode { get; init; }
    public string? LotNo { get; init; }
    public string? WorkOrderNo { get; init; }
    public string? OperationCode { get; init; }
    public DateTime? PromisedReturnDate { get; init; }
    public string? Remarks { get; init; }
}

public sealed class SubconReceiptDto
{
    public string? ReceiptPurpose { get; init; }
    public string DocNo { get; init; } = string.Empty;
    public DateTime TrxDate { get; init; }
    public string Status { get; init; } = string.Empty;
    public string SupplierCode { get; init; } = string.Empty;
    public string? SupplierName { get; init; }
    public string? Remarks { get; init; }
    public int DocumentRevision { get; init; }
    public DateTime? CancelledAtUtc { get; init; }
    public string? CancelledBy { get; init; }
    public string? CancelReason { get; init; }
    public DateTime? PostedDate { get; init; }
    public string? PostedBy { get; init; }
    public int? PostedTrxBatchNo { get; init; }
    public Guid? PostedOperationId { get; init; }
    public bool CanPost { get; init; }
    public bool CanRollback { get; init; }
    public byte[] RowVersion { get; init; } = [];
    public IReadOnlyList<SubconReceiptLineDto> Lines { get; init; } = [];
    public string PostBlockedReason { get; init; } = SubconBlockedReasons.NoAtomicInventorySeam;
}

public sealed class SubconReceiptLineDto
{
    public string? PoReference { get; init; }
    public int LineNo { get; init; }
    public string DispatchDocNo { get; init; } = string.Empty;
    public int DispatchLineNo { get; init; }
    public string? ItemCode { get; init; }
    public string? ItemName { get; init; }
    public decimal Qty { get; init; }
    public string Uom { get; init; } = string.Empty;
    public decimal? BaseQty { get; init; }
    public string? ToWarehouseCode { get; init; }
    public string? ToLocationCode { get; init; }
}

public sealed class SubconReceiptSaveCommand
{
    public string? ReceiptPurpose { get; init; }
    public string? DocNo { get; init; }
    public DateTime TrxDate { get; init; }
    public string SupplierCode { get; init; } = string.Empty;
    public string? Remarks { get; init; }
    public byte[]? RowVersion { get; init; }
    public IReadOnlyList<SubconReceiptLineSaveCommand> Lines { get; init; } = [];
}

public sealed class SubconReceiptLineSaveCommand
{
    public int LineNo { get; init; }
    public string DispatchDocNo { get; init; } = string.Empty;
    public int DispatchLineNo { get; init; }
    public decimal Qty { get; init; }
    public string? ToWarehouseCode { get; init; }
    public string? ToLocationCode { get; init; }
}

public sealed class SubconKeyCommand
{
    public string DocNo { get; init; } = string.Empty;
    public byte[]? RowVersion { get; init; }
    public Guid? RequestId { get; init; }
}

public sealed class SubconCancelDraftCommand
{
    public string DocKind { get; init; } = string.Empty;
    public string DocNo { get; init; } = string.Empty;
    public byte[]? RowVersion { get; init; }
    public int ExpectedRevision { get; init; }
    public string Reason { get; init; } = string.Empty;
}

public sealed class SubconCustodyReconciliationRow
{
    public string SupplierCode { get; init; } = string.Empty;
    public string ItemCode { get; init; } = string.Empty;
    public string BaseUom { get; init; } = string.Empty;
    public string CustodyWarehouseCode { get; init; } = string.Empty;
    public string CustodyLocationCode { get; init; } = string.Empty;
    public int CustodyBalLocId { get; init; }
    public decimal AllocatedDispatchedBaseQty { get; init; }
    public decimal AllocatedReturnedBaseQty { get; init; }
    public decimal AllocatedOutstandingBaseQty { get; init; }
    public decimal PhysicalCustodyBaseQty { get; init; }
    public decimal VarianceBaseQty => PhysicalCustodyBaseQty - AllocatedOutstandingBaseQty;
    public bool IsReconciled => VarianceBaseQty == 0m;
}

public sealed record SubconDispatchLineLookupQuery
{
    public string? SupplierCode { get; set; }
    public string? SearchText { get; set; }
    public string? ExcludeReceiptDocNo { get; set; }
    public int Skip { get; set; }
    public int Take { get; set; } = 20;
}

public sealed class SubconDispatchLineLookupRow
{
    public string? PoReference { get; init; }
    public string DispatchDocNo { get; init; } = string.Empty;
    public int DispatchLineNo { get; init; }
    public DateTime TrxDate { get; init; }
    public string SupplierCode { get; init; } = string.Empty;
    public string? SupplierName { get; init; }
    public string ItemCode { get; init; } = string.Empty;
    public string? ItemName { get; init; }
    public string Uom { get; init; } = string.Empty;
    public decimal DispatchedQty { get; init; }
    public decimal AllocatedQty { get; init; }
    public decimal RemainingQty { get; init; }
    public string? WarehouseCode { get; init; }
    public string? LocationCode { get; init; }
}

public sealed class SubconDispatchLineLookupPage
{
    public IReadOnlyList<SubconDispatchLineLookupRow> Rows { get; init; } = [];
    public int TotalCount { get; init; }
}

public sealed class SubconJobDto
{
    public string JobNo { get; init; } = string.Empty;
    public DateTime TrxDate { get; init; }
    public string Status { get; init; } = string.Empty;
    public string JobKind { get; init; } = SubconJobKinds.Processing;
    public string Mode { get; init; } = SubconModes.Inventory;
    public string SupplierCode { get; init; } = string.Empty;
    public string? SupplierName { get; init; }
    public string? TargetItemCode { get; init; }
    public string? TargetItemName { get; init; }
    public string? TargetUom { get; init; }
    public decimal TargetQty { get; init; }
    public string? DefinitionCode { get; init; }
    public int? BomVersion { get; init; }
    public bool IsManualKit { get; init; }
    public string? PrimaryDispatchDocNo { get; init; }
    public DateTime? PromisedReturnDate { get; init; }
    public string? PoNo { get; init; }
    public short? PoRelNo { get; init; }
    public short? PoLineNo { get; init; }
    public string? Remarks { get; init; }
    public byte[] RowVersion { get; init; } = [];
    public IReadOnlyList<SubconJobMaterialDto> Materials { get; init; } = [];
    public IReadOnlyList<SubconJobOutputDto> Outputs { get; init; } = [];
    public string PostBlockedReason { get; init; } = SubconBlockedReasons.NoAtomicInventorySeam;
}

public sealed class SubconJobMaterialDto
{
    public int LineNo { get; init; }
    public string ItemCode { get; init; } = string.Empty;
    public string? ItemName { get; init; }
    public string Uom { get; init; } = string.Empty;
    public decimal RequiredQty { get; init; }
    public decimal SendNowQty { get; init; }
    public decimal ScrapPercent { get; init; }
    public string? WarehouseCode { get; init; }
    public string? LocationCode { get; init; }
    public int? IvBalLocId { get; init; }
    public bool IsManualAddition { get; init; }
    public string? Remarks { get; init; }
}

public sealed class SubconJobOutputDto
{
    public int LineNo { get; init; }
    public string OutputKind { get; init; } = SubconOutputKinds.FinishedGood;
    public string ItemCode { get; init; } = string.Empty;
    public string? ItemName { get; init; }
    public string Uom { get; init; } = string.Empty;
    public decimal ExpectedQty { get; init; }
    public string? WarehouseCode { get; init; }
    public string? LocationCode { get; init; }
    public string? Remarks { get; init; }
}

public sealed class SubconJobSaveCommand
{
    public string? JobNo { get; init; }
    public DateTime TrxDate { get; init; }
    public string JobKind { get; init; } = SubconJobKinds.Processing;
    public string Mode { get; init; } = SubconModes.Inventory;
    public string SupplierCode { get; init; } = string.Empty;
    public string? TargetItemCode { get; init; }
    public string? TargetUom { get; init; }
    public decimal TargetQty { get; init; }
    public string? DefinitionCode { get; init; }
    public int? BomVersion { get; init; }
    public bool IsManualKit { get; init; }
    public DateTime? PromisedReturnDate { get; init; }
    public string? PoNo { get; init; }
    public short? PoRelNo { get; init; }
    public short? PoLineNo { get; init; }
    public string? Remarks { get; init; }
    public byte[]? RowVersion { get; init; }
    public byte[]? DispatchRowVersion { get; init; }
    public IReadOnlyList<SubconJobMaterialSaveCommand> Materials { get; init; } = [];
    public IReadOnlyList<SubconJobOutputSaveCommand> Outputs { get; init; } = [];
}

public sealed class SubconJobMaterialSaveCommand
{
    public int LineNo { get; init; }
    public string ItemCode { get; init; } = string.Empty;
    public string? Uom { get; init; }
    public decimal RequiredQty { get; init; }
    public decimal SendNowQty { get; init; }
    public decimal ScrapPercent { get; init; }
    public string? WarehouseCode { get; init; }
    public string? LocationCode { get; init; }
    public int? IvBalLocId { get; init; }
    public bool IsManualAddition { get; init; }
    public string? Remarks { get; init; }
}

public sealed class SubconJobOutputSaveCommand
{
    public int LineNo { get; init; }
    public string OutputKind { get; init; } = SubconOutputKinds.FinishedGood;
    public string ItemCode { get; init; } = string.Empty;
    public string? Uom { get; init; }
    public decimal ExpectedQty { get; init; }
    public string? WarehouseCode { get; init; }
    public string? LocationCode { get; init; }
    public string? Remarks { get; init; }
}


public sealed class SubconPoLineLookupRow
{
    public string PoNo { get; init; } = "";
    public short PoRelNo { get; init; }
    public short PoLineNo { get; init; }
    public string SupplierCode { get; init; } = "";
    public string? SupplierName { get; init; }
    public DateTime? PoDate { get; init; }
    public string? ItemCode { get; init; }
    public string? Description { get; init; }
    public decimal OrderedQty { get; init; }
    public string? PurchaseUom { get; init; }
    public DateTime? DueDate { get; init; }
    public string Display => $"{PoNo} / {PoRelNo} / {PoLineNo}";
}

public sealed record SubconPoLineLookupPage(IReadOnlyList<SubconPoLineLookupRow> Rows, bool HasMore);
