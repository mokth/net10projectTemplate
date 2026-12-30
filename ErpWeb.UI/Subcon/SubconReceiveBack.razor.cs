using ErpWeb.Core.Menus;
using ErpWeb.Core.Purchase;
using ErpWeb.Core.Security;
using ErpWeb.Core.Services;
using ErpWeb.Core.Subcon;
using ErpWeb.UI.Components.Pages;
using Microsoft.AspNetCore.Components;

namespace ErpWeb.UI.Subcon;

public partial class SubconReceiveBack : PageBase
{
    [SupplyParameterFromQuery(Name = "dispatch")] public string? DispatchQuery { get; set; }
    [SupplyParameterFromQuery(Name = "line")] public int? DispatchLineQuery { get; set; }
    [Parameter] public bool ReturnMaterial { get; set; }
    [SupplyParameterFromQuery(Name = "review")] public bool ReviewQuery { get; set; }
    [Parameter] public string Mode { get; set; } = "new";
    [Parameter] public string? DocNo { get; set; }

    [Inject] private ISubconApplicationService Subcon { get; set; } = default!;
    [Inject] private IAccessRightService AccessRights { get; set; } = default!;
    [Inject] private ICurrentDateService Clock { get; set; } = default!;

    private const int DispatchLookupPageSize = 20;

    private bool _isDirty;
    private Guid? _pendingPostRequestId;
    private Guid? _pendingRollbackRequestId;

    private bool _loaded;
    private bool _mayWrite;
    private int _lastLineNo;
    protected bool IsSubmitting;
    private bool _saveReview;
    protected bool CanDeletePermission;
    protected bool CanCancelPermission;
    protected bool DeleteConfirmVisible;
    protected bool CancelConfirmVisible;
    protected string CancelReason = "";
    protected bool LinePopupVisible;
    protected bool DiscardConfirmVisible;
    protected bool PostConfirmVisible;
    protected bool RollbackConfirmVisible;
    protected bool CanEditAfterView;
    protected bool CanPostPermission;
    protected bool CanRollbackPermission;
    protected string? StatusMessage;
    protected string DispatchLookupSearch = string.Empty;
    protected int DispatchLookupSkip;
    protected int DispatchLookupTotal;
    protected IReadOnlyList<SubconDispatchLineLookupRow> DispatchLookupRows { get; private set; } = [];
    protected HeaderVm Header { get; set; } = new();
    protected List<LineVm> Lines { get; set; } = [];
    protected LineVm DraftLine { get; set; } = new();

    protected bool IsNew => string.Equals(Mode, "new", StringComparison.OrdinalIgnoreCase);
    protected bool IsView => string.Equals(Mode, "view", StringComparison.OrdinalIgnoreCase);
    protected bool CanEditDocument => _loaded && _mayWrite && !IsView && Header.DocumentRevision == 0 && SubconStatuses.CanEdit(Header.Status);
    protected bool CanEditDocumentAfterView => _loaded && CanEditAfterView && Header.DocumentRevision == 0 && SubconStatuses.CanEdit(Header.Status);
    protected bool CanPostDocument => _loaded && IsView && Header.CanPost && CanPostPermission && !IsSubmitting;
    protected bool CanRollbackDocument => _loaded && IsView && Header.CanRollback && CanRollbackPermission && !IsSubmitting;
    protected bool CanSave => CanEditDocument && !IsSubmitting && Lines.Count > 0 && Lines.All(x => x.Qty > 0m) && !string.IsNullOrWhiteSpace(Header.SupplierCode);
    protected string TransactionTitle => ReturnMaterial ? "Return Materials" : "Receive Goods";
    protected string ListRoute => ReturnMaterial ? "/subcon/return-materials" : "/subcon/receive-back";
    protected string PageHeading => IsNew ? TransactionTitle : $"{TransactionTitle} {Header.DocNo}";
    protected bool CanReviewToPost => CanSave && CanPostPermission;
    protected bool CanDeleteDraft => _loaded && IsView && Header.DocumentRevision == 0 && SubconStatuses.CanEdit(Header.Status) && CanDeletePermission;
    protected bool CanCancelDraft => _loaded && IsView && Header.DocumentRevision > 0 && SubconStatuses.CanEdit(Header.Status) && CanCancelPermission;
    protected string ModeChip => IsNew ? "New" : IsView ? "View" : "Edit";
    protected string DocNoDisplay => string.IsNullOrWhiteSpace(Header.DocNo) ? "(assigned on save)" : Header.DocNo;
    protected string LineCountLabel => Lines.Count == 1 ? "1 line" : $"{Lines.Count:N0} lines";

    protected override async Task OnPageInitializedAsync()
    {
        _loaded = false;
        CanDeletePermission = await AccessRights.CanAsync(MenuCodes.SubconReceiveBack, PermissionCodes.Delete);
        CanCancelPermission = await AccessRights.CanAsync(MenuCodes.SubconReceiveBack, PermissionCodes.Cancel);
        _mayWrite = await AccessRights.CanAsync(MenuCodes.SubconReceiveBack, IsNew ? PermissionCodes.Add : PermissionCodes.Edit);
        _pendingPostRequestId = null;
        _pendingRollbackRequestId = null;
        CanEditAfterView = await AccessRights.CanAsync(MenuCodes.SubconReceiveBack, PermissionCodes.Edit);
        CanPostPermission =
            (await AccessRights.CanAsync(MenuCodes.SubconReceiveBack, PermissionCodes.Post)
             || await AccessRights.CanAsync(MenuCodes.SubconWorkbench, PermissionCodes.Post))
            && await AccessRights.CanAsync(MenuCodes.InventoryStockTransfer, PermissionCodes.Post);
        CanRollbackPermission =
            (await AccessRights.CanAsync(MenuCodes.SubconReceiveBack, PermissionCodes.Rollback)
             || await AccessRights.CanAsync(MenuCodes.SubconWorkbench, PermissionCodes.Rollback))
            && await AccessRights.CanAsync(MenuCodes.InventoryStockTransfer, PermissionCodes.Rollback);
        if (IsNew)
        {
            Header = new HeaderVm { TrxDate = Clock.Today, Status = SubconStatuses.New, ReceiptPurpose = ReturnMaterial ? SubconReceiptPurposes.ReturnMaterial : SubconReceiptPurposes.Goods, PostBlockedReason = string.Empty };
            _loaded = true;
            if (_mayWrite && !string.IsNullOrWhiteSpace(DispatchQuery) && DispatchLineQuery is > 0)
            {
                var dispatch = await Subcon.GetDispatchAsync(DispatchQuery);
                if (dispatch.Succeeded && dispatch.Dispatch is { Status: SubconStatuses.Posted } doc)
                {
                    Header.SupplierCode = doc.SupplierCode;
                    Header.SupplierName = doc.SupplierName;
                    var lookup = await Subcon.SearchDispatchLinesAsync(new()
                    { SupplierCode = doc.SupplierCode, SearchText = doc.DocNo, Take = 100 });
                    var selected = lookup.DispatchLineLookup?.Rows.FirstOrDefault(x =>
                        x.DispatchDocNo == doc.DocNo && x.DispatchLineNo == DispatchLineQuery);
                    if (selected is not null && selected.RemainingQty > 0)
                    {
                        SelectDispatchLine(selected);
                        DraftLine.LineNo = 1;
                        Lines.Add(DraftLine);
                        DraftLine = new();
                        _isDirty = true;
                    }
                    else ErrorMessage = "The dispatch line is no longer available. Select another outstanding line.";
                }
                else ErrorMessage = "The requested dispatch is unavailable or has not been posted.";
            }
            return;
        }

        if (string.IsNullOrWhiteSpace(DocNo))
        {
            ErrorMessage = SubconMessages.ReceiptNotFound;
            return;
        }

        var result = await Subcon.GetReceiptAsync(DocNo);
        if (!result.Succeeded || result.Receipt is null)
        {
            ErrorMessage = result.ErrorMessage ?? SubconMessages.ReceiptNotFound;
            return;
        }

        var isReturn = result.Receipt.ReceiptPurpose == SubconReceiptPurposes.ReturnMaterial;
        if (isReturn != ReturnMaterial)
        {
            Navigation.NavigateTo($"{(isReturn ? "/subcon/return-materials" : "/subcon/receive-back")}/{Mode}/{Uri.EscapeDataString(result.Receipt.DocNo)}");
            return;
        }
        Header = HeaderVm.From(result.Receipt);
        Lines = result.Receipt.Lines.Select(LineVm.From).ToList();
        _loaded = true;
        _isDirty = false;
        PostConfirmVisible = ReviewQuery && CanPostDocument;
    }

    protected void OnTrxDateChanged(DateTime date)
    {
        Header.TrxDate = date;
        _isDirty = true;
    }

    protected void OnRemarksChanged(string? value)
    {
        Header.Remarks = value;
        _isDirty = true;
    }

    protected void OnSupplierSelected(PoSupplierLookupRow row)
    {
        Header.SupplierCode = row.SuppCode;
        Header.SupplierName = row.SuppName;
        DispatchLookupRows = [];
        DispatchLookupTotal = 0;
        _isDirty = true;
    }

    protected async Task OpenAddLinePopupAsync()
    {
        if (string.IsNullOrWhiteSpace(Header.SupplierCode))
        {
            ErrorMessage = SubconMessages.SupplierRequired;
            return;
        }

        ErrorMessage = null;
        DraftLine = new LineVm();
        DispatchLookupSearch = string.Empty;
        await LoadDispatchLookupAsync(0);
        LinePopupVisible = true;
    }

    protected async Task OnDispatchLookupSearchChanged(string value)
    {
        DispatchLookupSearch = value;
        await LoadDispatchLookupAsync(0);
    }

    protected async Task LoadDispatchLookupAsync(int skip)
    {
        var result = await Subcon.SearchDispatchLinesAsync(new SubconDispatchLineLookupQuery
        {
            SupplierCode = Header.SupplierCode,
            SearchText = DispatchLookupSearch,
            ExcludeReceiptDocNo = IsNew ? null : Header.DocNo,
            Skip = skip,
            Take = DispatchLookupPageSize
        });
        if (!result.Succeeded || result.DispatchLineLookup is null)
        {
            ErrorMessage = result.ErrorMessage;
            return;
        }

        DispatchLookupSkip = skip;
        DispatchLookupRows = result.DispatchLineLookup.Rows;
        DispatchLookupTotal = result.DispatchLineLookup.TotalCount;
    }

    protected void SelectDispatchLine(SubconDispatchLineLookupRow row)
    {
        var alreadyInDraft = Lines
            .Where(x => string.Equals(x.DispatchDocNo, row.DispatchDocNo, StringComparison.OrdinalIgnoreCase)
                        && x.DispatchLineNo == row.DispatchLineNo)
            .Sum(x => x.Qty);
        var availableNow = Math.Max(0m, row.RemainingQty - alreadyInDraft);
        DraftLine.DispatchDocNo = row.DispatchDocNo;
        DraftLine.DispatchLineNo = row.DispatchLineNo;
        DraftLine.Uom = row.Uom;
        DraftLine.PoReference = row.PoReference;
        DraftLine.ItemCode = row.ItemCode;
        DraftLine.ItemName = row.ItemName;
        DraftLine.ToWarehouseCode = row.WarehouseCode;
        DraftLine.ToLocationCode = row.LocationCode;
        DraftLine.RemainingQty = availableNow;
        DraftLine.Qty = availableNow;
    }

    protected void CommitLine()
    {
        if (string.IsNullOrWhiteSpace(DraftLine.DispatchDocNo) || DraftLine.DispatchLineNo <= 0 || DraftLine.Qty <= 0m)
        {
            ErrorMessage = SubconMessages.QtyRequired;
            return;
        }

        if (DraftLine.Qty > DraftLine.RemainingQty)
        {
            ErrorMessage = $"You can receive only {DraftLine.RemainingQty:0.####} {DraftLine.Uom} on this dispatch.";
            return;
        }

        DraftLine.LineNo = _lastLineNo = Math.Max(_lastLineNo, Lines.Count == 0 ? 0 : Lines.Max(x => x.LineNo)) + 1;
        Lines.Add(DraftLine);
        DraftLine = new LineVm();
        _isDirty = true;
        LinePopupVisible = false;
    }

    protected void ChangeLineQty(LineVm line, decimal value)
    {
        if (!CanEditDocument) return;
        line.Qty = value;
        _isDirty = true;
    }

    protected void RemoveLine(LineVm line)
    {
        Lines.Remove(line);
        _lastLineNo = Math.Max(_lastLineNo, line.LineNo);
        // Preserve persisted line identity.

        _isDirty = true;
    }

    protected async Task OnSaveReviewAsync()
    {
        _saveReview = true;
        try { await OnSaveAsync(); } finally { _saveReview = false; }
    }

    protected async Task OnSaveAsync()
    {
        if (!CanSave)
        {
            return;
        }

        IsSubmitting = true;
        try
        {
        var result = await Subcon.SaveReceiptDraftAsync(new SubconReceiptSaveCommand
        {
            DocNo = IsNew ? null : Header.DocNo,
            ReceiptPurpose = Header.ReceiptPurpose,
            TrxDate = Header.TrxDate,
            SupplierCode = Header.SupplierCode,
            Remarks = Header.Remarks,
            RowVersion = Header.RowVersion,
            Lines = Lines.Select(x => new SubconReceiptLineSaveCommand
            {
                LineNo = x.LineNo,
                DispatchDocNo = x.DispatchDocNo,
                DispatchLineNo = x.DispatchLineNo,
                Qty = x.Qty,
                ToWarehouseCode = x.ToWarehouseCode,
                ToLocationCode = x.ToLocationCode
            }).ToArray()
        });
        if (!result.Succeeded || result.Receipt is null)
        {
            ErrorMessage = result.ErrorMessage;
            return;
        }

        _isDirty = false;
        Navigation.NavigateTo(_saveReview
            ? $"{ListRoute}/view/{Uri.EscapeDataString(result.Receipt.DocNo)}?review=true"
            : ListRoute);
        }
        finally { IsSubmitting = false; }
    }

    protected async Task ConfirmDeleteAsync()
    {
        if (!CanDeleteDraft || IsSubmitting) return;
        IsSubmitting = true;
        try
        {
            var result = await Subcon.DeleteReceiptDraftAsync(new() { DocNo = Header.DocNo, RowVersion = Header.RowVersion });
            if (result.Succeeded) Navigation.NavigateTo(ListRoute);
            else ErrorMessage = result.ErrorMessage;
        }
        finally { IsSubmitting = false; DeleteConfirmVisible = false; }
    }

    protected async Task ConfirmCancelAsync()
    {
        if (!CanCancelDraft || IsSubmitting || string.IsNullOrWhiteSpace(CancelReason)) return;
        IsSubmitting = true;
        try
        {
            var result = await Subcon.CancelDraftAsync(new()
            {
                DocKind = SubconPostingDocKinds.Receipt, DocNo = Header.DocNo,
                ExpectedRevision = Header.DocumentRevision, RowVersion = Header.RowVersion, Reason = CancelReason
            });
            if (result.Succeeded) Navigation.NavigateTo(ListRoute);
            else ErrorMessage = result.ErrorMessage;
        }
        finally { IsSubmitting = false; CancelConfirmVisible = false; }
    }

    protected void OnCancel()
    {
        if (!IsView && _isDirty)
        {
            DiscardConfirmVisible = true;
            return;
        }

        Navigation.NavigateTo(ListRoute);
    }

    protected void ConfirmDiscard()
    {
        DiscardConfirmVisible = false;
        _isDirty = false;
        Navigation.NavigateTo(ListRoute);
    }

    protected async Task ConfirmPostAsync()
    {
        if (!CanPostDocument)
        {
            return;
        }

        PostConfirmVisible = false;
        ErrorMessage = null;
        StatusMessage = null;
        IsSubmitting = true;
        _pendingPostRequestId ??= Guid.NewGuid();
        SubconResult result;
        try
        {
            result = await Subcon.PostReceiptAsync(new SubconKeyCommand
            {
                DocNo = Header.DocNo,
                RowVersion = Header.RowVersion,
                RequestId = _pendingPostRequestId
            });
        }
        finally
        {
            IsSubmitting = false;
        }

        _pendingPostRequestId = null;
        if (!result.Succeeded || result.Receipt is null)
        {
            ErrorMessage = result.ErrorMessage;
            return;
        }

        Header = HeaderVm.From(result.Receipt);
        Lines = result.Receipt.Lines.Select(LineVm.From).ToList();
        StatusMessage = result.InfoMessage ?? $"Posted receive-back {Header.DocNo}.";
    }

    protected async Task ConfirmRollbackAsync()
    {
        if (!CanRollbackDocument)
        {
            return;
        }

        RollbackConfirmVisible = false;
        ErrorMessage = null;
        StatusMessage = null;
        IsSubmitting = true;
        _pendingRollbackRequestId ??= Guid.NewGuid();
        SubconResult result;
        try
        {
            result = await Subcon.RollbackReceiptAsync(new SubconKeyCommand
            {
                DocNo = Header.DocNo,
                RowVersion = Header.RowVersion,
                RequestId = _pendingRollbackRequestId
            });
        }
        finally
        {
            IsSubmitting = false;
        }

        _pendingRollbackRequestId = null;
        if (!result.Succeeded || result.Receipt is null)
        {
            ErrorMessage = result.ErrorMessage;
            return;
        }

        Header = HeaderVm.From(result.Receipt);
        Lines = result.Receipt.Lines.Select(LineVm.From).ToList();
        StatusMessage = result.InfoMessage ?? $"Rolled back receive-back {Header.DocNo}.";
    }

    protected sealed class HeaderVm
    {
        public string? ReceiptPurpose { get; set; }
        public int DocumentRevision { get; set; }
        public string DocNo { get; set; } = string.Empty;
        public DateTime TrxDate { get; set; }
        public string Status { get; set; } = SubconStatuses.New;
        public string SupplierCode { get; set; } = string.Empty;
        public string? SupplierName { get; set; }
        public string? Remarks { get; set; }
        public int? PostedTrxBatchNo { get; set; }
        public Guid? PostedOperationId { get; set; }
        public bool CanPost { get; set; }
        public bool CanRollback { get; set; }
        public byte[] RowVersion { get; set; } = [];
        public string PostBlockedReason { get; set; } = SubconBlockedReasons.NoAtomicInventorySeam;

        public static HeaderVm From(SubconReceiptDto dto) => new()
        {
            DocNo = dto.DocNo,
            ReceiptPurpose = dto.ReceiptPurpose,
            DocumentRevision = dto.DocumentRevision,
            TrxDate = dto.TrxDate,
            Status = dto.Status,
            SupplierCode = dto.SupplierCode,
            SupplierName = dto.SupplierName,
            Remarks = dto.Remarks,
            PostedTrxBatchNo = dto.PostedTrxBatchNo,
            PostedOperationId = dto.PostedOperationId,
            CanPost = dto.CanPost,
            CanRollback = dto.CanRollback,
            RowVersion = dto.RowVersion,
            PostBlockedReason = dto.PostBlockedReason
        };
    }

    protected sealed class LineVm
    {
        public int LineNo { get; set; }
        public string DispatchDocNo { get; set; } = string.Empty;
        public int DispatchLineNo { get; set; } = 1;
        public string? PoReference { get; set; }
        public string? ItemCode { get; set; }
        public string? ItemName { get; set; }
        public decimal Qty { get; set; }
        public decimal RemainingQty { get; set; }
        public string? ToWarehouseCode { get; set; }
        public string? ToLocationCode { get; set; }
        public string Uom { get; set; } = string.Empty;

        public static LineVm From(SubconReceiptLineDto dto) => new()
        {
            LineNo = dto.LineNo,
            DispatchDocNo = dto.DispatchDocNo,
            DispatchLineNo = dto.DispatchLineNo,
            PoReference = dto.PoReference,
            ItemCode = dto.ItemCode,
            ItemName = dto.ItemName,
            Qty = dto.Qty,
            Uom = dto.Uom,
            ToWarehouseCode = dto.ToWarehouseCode,
            ToLocationCode = dto.ToLocationCode
        };
    }
}
