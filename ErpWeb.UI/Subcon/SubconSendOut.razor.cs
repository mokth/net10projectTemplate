using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Purchase;
using ErpWeb.Core.Security;
using ErpWeb.Core.Services;
using ErpWeb.Core.Subcon;
using ErpWeb.UI.Components.Pages;
using Microsoft.AspNetCore.Components;

namespace ErpWeb.UI.Subcon;

public partial class SubconSendOut : PageBase
{
    [Parameter] public bool Assembly { get; set; }
    [SupplyParameterFromQuery(Name = "review")] public bool ReviewQuery { get; set; }
    [Parameter] public string Mode { get; set; } = "new";
    [Parameter] public string? DocNo { get; set; }
    [SupplyParameterFromQuery(Name = "kind")] public string? KindQuery { get; set; }

    [Inject] private ISubconApplicationService Subcon { get; set; } = default!;
    [Inject] private ISubconBomReadService BomReader { get; set; } = default!;
    [Inject] private IAccessRightService AccessRights { get; set; } = default!;
    [Inject] private ICurrentDateService Clock { get; set; } = default!;
    [Inject] private IIvInventoryLookupService InventoryLookups { get; set; } = default!;

    private bool _isDirty;
    private Guid? _pendingPostRequestId;
    private Guid? _pendingRollbackRequestId;

    private SubconJobDto? _job;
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
    protected bool PoLookupVisible;
    protected bool PoLookupBusy;
    protected string PoLookupSearch = "";
    protected string? PoLookupError;
    protected int PoLookupSkip;
    protected bool PoLookupHasMore;
    protected IReadOnlyList<SubconPoLineLookupRow> PoLookupRows { get; private set; } = [];
    protected string PoReferenceDisplay => string.IsNullOrWhiteSpace(Header.PoNo) ? "" :
        $"{Header.PoNo} / {Header.PoRelNo?.ToString() ?? "-"} / {Header.PoLineNo?.ToString() ?? "-"}";
    protected bool DraftPreviewVisible;
    protected bool DiscardConfirmVisible;
    protected bool PostConfirmVisible;
    protected bool RollbackConfirmVisible;
    protected bool IsLoadingWarehouses;
    protected bool IsLoadingLocations;
    protected bool IsLoadingUoms;
    protected bool CanUseProductionMode;
    protected bool CanEditAfterView;
    protected bool CanPostPermission;
    protected bool CanRollbackPermission;
    protected string? StatusMessage;
    protected IReadOnlyList<IvCodeLookupRow> Warehouses { get; private set; } = [];
    protected IReadOnlyList<IvCodeLookupRow> Locations { get; private set; } = [];
    protected IReadOnlyList<IvCodeLookupRow> Uoms { get; private set; } = [];
    protected IReadOnlyList<JobKindOption> JobKindOptions { get; } =
    [
        new(SubconJobKinds.Processing, "Send for processing"),
        new(SubconJobKinds.Assembly, "Assemble product")
    ];
    protected HeaderVm Header { get; set; } = new();
    protected List<LineVm> Lines { get; set; } = [];
    protected LineVm DraftLine { get; set; } = new();

    protected bool IsNew => string.Equals(Mode, "new", StringComparison.OrdinalIgnoreCase);
    protected bool IsView => string.Equals(Mode, "view", StringComparison.OrdinalIgnoreCase);
    protected bool IsAssemblyJob => SubconJobKinds.IsAssembly(Header.JobKind);
    protected bool CanEditDocument => _loaded && _mayWrite && !IsView && Header.DocumentRevision == 0 && SubconStatuses.CanEdit(Header.Status);
    protected bool CanEditDocumentAfterView => _loaded && CanEditAfterView && Header.DocumentRevision == 0 && SubconStatuses.CanEdit(Header.Status);
    protected bool CanPostDocument => _loaded && !IsAssemblyJob && IsView && Header.CanPost && CanPostPermission && !IsSubmitting;
    protected bool CanRollbackDocument => _loaded && IsView && Header.CanRollback && CanRollbackPermission && !IsSubmitting;
    protected bool CanSave => CanEditDocument && !IsSubmitting && Lines.Count > 0 && Lines.All(x => x.Qty > 0m) && !string.IsNullOrWhiteSpace(Header.SupplierCode);
    protected string TransactionTitle => Assembly ? "Assembly" : "Send for Processing";
    protected string ListRoute => Assembly ? "/subcon/assembly" : "/subcon/send-out";
    protected string PageHeading => IsNew ? TransactionTitle : $"{TransactionTitle} {Header.DocNo}";
    protected bool CanReviewToPost => CanSave && CanPostPermission && !IsAssemblyJob;
    protected bool CanDeleteDraft => _loaded && IsView && Header.DocumentRevision == 0 && SubconStatuses.CanEdit(Header.Status) && CanDeletePermission && !IsAssemblyJob;
    protected bool CanCancelDraft => _loaded && IsView && Header.DocumentRevision > 0 && SubconStatuses.CanEdit(Header.Status) && CanCancelPermission;
    protected string ModeChip => IsNew ? "New" : IsView ? "View" : "Edit";
    protected string DocNoDisplay => string.IsNullOrWhiteSpace(Header.DocNo) ? "(assigned on save)" : Header.DocNo;
    protected string LineCountLabel => Lines.Count == 1 ? "1 line" : $"{Lines.Count:N0} lines";

    protected override async Task OnPageInitializedAsync()
    {
        _loaded = false;
        CanDeletePermission = await AccessRights.CanAsync(MenuCodes.SubconSendOut, PermissionCodes.Delete);
        CanCancelPermission = await AccessRights.CanAsync(MenuCodes.SubconSendOut, PermissionCodes.Cancel);
        _pendingPostRequestId = null;
        _pendingRollbackRequestId = null;
        _mayWrite = await AccessRights.CanAsync(MenuCodes.SubconSendOut, IsNew ? PermissionCodes.Add : PermissionCodes.Edit);
        CanEditAfterView = await AccessRights.CanAsync(MenuCodes.SubconSendOut, PermissionCodes.Edit);
        CanPostPermission =
            (await AccessRights.CanAsync(MenuCodes.SubconSendOut, PermissionCodes.Post)
             || await AccessRights.CanAsync(MenuCodes.SubconWorkbench, PermissionCodes.Post))
            && await AccessRights.CanAsync(MenuCodes.InventoryStockTransfer, PermissionCodes.Post);
        CanRollbackPermission =
            (await AccessRights.CanAsync(MenuCodes.SubconSendOut, PermissionCodes.Rollback)
             || await AccessRights.CanAsync(MenuCodes.SubconWorkbench, PermissionCodes.Rollback))
            && await AccessRights.CanAsync(MenuCodes.InventoryStockTransfer, PermissionCodes.Rollback);
        if (IsNew)
        {
            if (!Assembly && string.Equals(KindQuery, "assembly", StringComparison.OrdinalIgnoreCase))
            {
                Navigation.NavigateTo("/subcon/assembly/new");
                return;
            }
            var initialJobKind = Assembly ? SubconJobKinds.Assembly : SubconJobKinds.Processing;
            Header = new HeaderVm
            {
                TrxDate = Clock.Today,
                Status = SubconStatuses.New,
                Mode = SubconModes.Inventory,
                JobKind = initialJobKind,
                TargetQty = 1m
            };
            var probe = await Subcon.SearchAsync(new SubconListQuery { Take = 1 });
            CanUseProductionMode = probe.CanUseProductionMode;
            Header.PostBlockedReason = Assembly ? SubconBlockedReasons.BomConversionFrozen : string.Empty;
            _loaded = true;
            return;
        }

        if (string.IsNullOrWhiteSpace(DocNo))
        {
            ErrorMessage = SubconMessages.DispatchNotFound;
            return;
        }

        var result = await Subcon.GetDispatchAsync(DocNo);
        if (!result.Succeeded || result.Dispatch is null)
        {
            ErrorMessage = result.ErrorMessage ?? SubconMessages.DispatchNotFound;
            return;
        }

        var isAssembly = SubconJobKinds.IsAssembly(result.Dispatch.JobKind);
        if (isAssembly != Assembly)
        {
            Navigation.NavigateTo($"{(isAssembly ? "/subcon/assembly" : "/subcon/send-out")}/{Mode}/{Uri.EscapeDataString(result.Dispatch.DocNo)}");
            return;
        }
        CanUseProductionMode = result.CanUseProductionMode;
        Header = HeaderVm.From(result.Dispatch);
        Lines = result.Dispatch.Lines.Select(LineVm.From).ToList();
        if (Assembly)
        {
            var jobResult = await Subcon.GetJobAsync(result.Dispatch.JobNo ?? string.Empty);
            if (!jobResult.Succeeded || jobResult.Job is null)
            {
                ErrorMessage = jobResult.ErrorMessage ?? "Assembly job not found.";
                return;
            }
            _job = jobResult.Job;
            Header.JobKind = _job.JobKind;
            Header.TargetItemCode = _job.TargetItemCode;
            Header.TargetItemName = _job.TargetItemName;
            Header.TargetUom = _job.TargetUom;
            Header.TargetQty = _job.TargetQty;
            Header.DefinitionCode = _job.DefinitionCode;
            Header.BomVersion = _job.BomVersion;
            Header.IsManualKit = _job.IsManualKit;
            Header.PostBlockedReason = SubconBlockedReasons.BomConversionFrozen;
            Header.CanPost = false;
            Lines = _job.Materials.Select(x => new LineVm
            {
                LineNo = x.LineNo, ItemCode = x.ItemCode, ItemName = x.ItemName,
                Uom = x.Uom, RequiredQty = x.RequiredQty, Qty = x.SendNowQty,
                WarehouseCode = x.WarehouseCode, LocationCode = x.LocationCode, BalLocId = x.IvBalLocId,
                ScrapPercent = x.ScrapPercent, IsManualAddition = x.IsManualAddition, Remarks = x.Remarks
            }).ToList();
        }
        _loaded = true;
        _isDirty = false;
        PostConfirmVisible = ReviewQuery && CanPostDocument;
    }

    protected void OnTrxDateChanged(DateTime date)
    {
        Header.TrxDate = date;
        _isDirty = true;
    }

    protected void OnPromisedReturnDateChanged(DateTime? date)
    {
        Header.PromisedReturnDate = date;
        _isDirty = true;
    }

    protected async Task OpenPoLookupAsync()
    {
        if (!CanEditDocument) return;
        PoLookupVisible = true;
        PoLookupSearch = "";
        await LoadPoLookupAsync(0);
    }

    protected async Task LoadPoLookupAsync(int skip)
    {
        if (PoLookupBusy) return;
        PoLookupBusy = true;
        PoLookupError = null;
        try
        {
            var result = await Subcon.SearchPoLinesAsync(PoLookupSearch, Math.Max(0, skip));
            PoLookupRows = result.PoLines?.Rows ?? [];
            PoLookupHasMore = result.PoLines?.HasMore == true;
            PoLookupSkip = Math.Max(0, skip);
            if (!result.Succeeded) PoLookupError = result.ErrorMessage;
        }
        finally { PoLookupBusy = false; }
    }

    protected void SelectPoLine(SubconPoLineLookupRow row)
    {
        if (!CanEditDocument) return;
        Header.PoNo = row.PoNo;
        Header.PoRelNo = row.PoRelNo;
        Header.PoLineNo = row.PoLineNo;
        Header.SupplierCode = row.SupplierCode;
        Header.SupplierName = row.SupplierName;
        if (row.DueDate?.Date >= Header.TrxDate.Date)
            Header.PromisedReturnDate = row.DueDate?.Date;
        _isDirty = true;
        PoLookupVisible = false;
    }

    protected void ClearPoLine()
    {
        if (!CanEditDocument) return;
        Header.PoNo = null;
        Header.PoRelNo = null;
        Header.PoLineNo = null;
        _isDirty = true;
    }

    protected void OnRemarksChanged(string? value)
    {
        Header.Remarks = value;
        _isDirty = true;
    }

    protected void OnSupplierSelected(PoSupplierLookupRow row)
    {
        if (!string.IsNullOrWhiteSpace(Header.PoNo) && !string.Equals(row.SuppCode, Header.SupplierCode, StringComparison.OrdinalIgnoreCase))
            ClearPoLine();
        Header.SupplierCode = row.SuppCode;
        Header.SupplierName = row.SuppName;
        _isDirty = true;
    }

    protected void OnJobKindChanged(string jobKind)
    {
        Header.JobKind = string.IsNullOrWhiteSpace(jobKind) ? SubconJobKinds.Processing : jobKind;
        _isDirty = true;
    }

    protected void OnTargetItemSelected(IvStockMasterLookupRow row)
    {
        Header.TargetItemCode = row.ICode;
        Header.TargetItemName = row.IDesc;
        Header.TargetUom = row.StdUom;
        _isDirty = true;
    }

    protected void OnTargetQtyChanged(decimal qty)
    {
        Header.TargetQty = qty;
        _isDirty = true;
    }

    protected void OnManualKitChanged(bool value)
    {
        Header.IsManualKit = value;
        _isDirty = true;
    }

    protected async Task LoadBomAsync()
    {
        ErrorMessage = null;
        if (string.IsNullOrWhiteSpace(Header.TargetItemCode) || Header.TargetQty <= 0m)
        {
            ErrorMessage = SubconMessages.TargetItemRequired;
            return;
        }

        await EnsureMasterLookupsLoadedAsync();
        var fallbackWh = Warehouses.FirstOrDefault()?.Code;
        var bomResult = await BomReader.ExplodeForSubconAsync(new SubconBomExplosionRequest
        {
            ProdCode = Header.TargetItemCode,
            Quantity = Header.TargetQty
        });

        if (!bomResult.Succeeded || bomResult.Snapshot is null)
        {
            ErrorMessage = bomResult.ErrorMessage ?? "Unable to explode BOM.";
            return;
        }

        Header.TargetItemName = bomResult.Snapshot.ProdName;
        Header.TargetUom = bomResult.Snapshot.Uom;
        Header.DefinitionCode = bomResult.Snapshot.DefinitionCode;
        Header.BomVersion = bomResult.Snapshot.BomVersion;
        Lines = bomResult.Snapshot.Materials.Select(c => new LineVm
        {
            LineNo = c.LineNo,
            ItemCode = c.ItemCode,
            ItemName = c.ItemName,
            Uom = c.Uom,
            RequiredQty = c.RequiredQty,
            Qty = c.RequiredQty,
            WarehouseCode = c.WarehouseCode ?? fallbackWh,
            LocationCode = c.LocationCode
        }).ToList();
        _isDirty = true;
        StatusMessage = $"Loaded {Lines.Count} component(s) from BOM {Header.DefinitionCode} v{Header.BomVersion}.";
    }

    protected async Task OpenAddLinePopupAsync()
    {
        ErrorMessage = null;
        DraftLine = new LineVm();
        Locations = [];
        await EnsureMasterLookupsLoadedAsync();
        LinePopupVisible = true;
    }

    protected async Task OnBalLocSelectedAsync(IvBalLocLookupRow row)
    {
        DraftLine.BalLocId = row.Id;
        DraftLine.ItemCode = row.ICode;
        DraftLine.ItemName = row.IDesc;
        DraftLine.Uom = row.StdUom ?? DraftLine.Uom;
        DraftLine.WarehouseCode = row.WhCode;
        await LoadLocationsAsync(DraftLine.WarehouseCode);
        DraftLine.LocationCode = row.LocCode;
        // The operator must enter the intended quantity; do not default to all stock.
    }

    protected async Task OnItemSelectedAsync(IvStockMasterLookupRow row)
    {
        DraftLine.ItemCode = row.ICode;
        DraftLine.ItemName = row.IDesc;
        DraftLine.Uom = row.StdUom ?? DraftLine.Uom;
        DraftLine.WarehouseCode = row.DefWarehouse ?? DraftLine.WarehouseCode;
        await LoadLocationsAsync(DraftLine.WarehouseCode);
        DraftLine.LocationCode = row.DefLocation;
    }

    protected async Task OnDraftWarehouseChangedAsync(string? warehouseCode)
    {
        DraftLine.WarehouseCode = warehouseCode;
        DraftLine.LocationCode = null;
        await LoadLocationsAsync(warehouseCode);
    }

    protected void CommitLine()
    {
        if (string.IsNullOrWhiteSpace(DraftLine.ItemCode))
        {
            ErrorMessage = SubconMessages.ItemRequired;
            return;
        }

        if (string.IsNullOrWhiteSpace(DraftLine.WarehouseCode))
        {
            ErrorMessage = SubconMessages.WarehouseRequired;
            return;
        }

        if (string.IsNullOrWhiteSpace(DraftLine.Uom))
        {
            ErrorMessage = SubconMessages.UomRequired;
            return;
        }

        if (DraftLine.Qty <= 0m)
        {
            ErrorMessage = SubconMessages.QtyRequired;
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
        if (IsAssemblyJob)
        {
            var jobResult = await Subcon.SaveJobDraftAsync(new SubconJobSaveCommand
            {
                JobNo = IsNew ? null : _job?.JobNo,
                RowVersion = _job?.RowVersion,
                DispatchRowVersion = IsNew ? null : Header.RowVersion,
                TrxDate = Header.TrxDate,
                JobKind = SubconJobKinds.Assembly,
                Mode = SubconModes.Inventory,
                SupplierCode = Header.SupplierCode,
                TargetItemCode = Header.TargetItemCode,
                TargetUom = Header.TargetUom,
                TargetQty = Header.TargetQty,
                DefinitionCode = Header.DefinitionCode,
                BomVersion = Header.BomVersion,
                IsManualKit = Header.IsManualKit,
                PromisedReturnDate = Header.PromisedReturnDate,
                PoNo = Header.PoNo,
                PoRelNo = Header.PoRelNo,
                PoLineNo = Header.PoLineNo,
                Remarks = Header.Remarks,
                Materials = Lines.Select(x => new SubconJobMaterialSaveCommand
                {
                    LineNo = x.LineNo,
                    ItemCode = x.ItemCode,
                    Uom = x.Uom,
                    RequiredQty = x.RequiredQty > 0m ? x.RequiredQty : x.Qty,
                    SendNowQty = x.Qty,
                    WarehouseCode = x.WarehouseCode,
                    LocationCode = x.LocationCode,
                    IvBalLocId = x.BalLocId,
                    ScrapPercent = x.ScrapPercent,
                    IsManualAddition = x.IsManualAddition,
                    Remarks = x.Remarks
                }).ToArray()
            });
            if (!jobResult.Succeeded || jobResult.Job is null || string.IsNullOrWhiteSpace(jobResult.Job.PrimaryDispatchDocNo))
            {
                ErrorMessage = jobResult.ErrorMessage;
                return;
            }

            _isDirty = false;
            Navigation.NavigateTo(ListRoute);
            return;
        }

        var result = await Subcon.SaveDispatchDraftAsync(new SubconDispatchSaveCommand
        {
            DocNo = IsNew ? null : Header.DocNo,
            TrxDate = Header.TrxDate,
            Mode = SubconModes.Inventory,
            SupplierCode = Header.SupplierCode,
            PromisedReturnDate = Header.PromisedReturnDate,
            PoNo = Header.PoNo,
            PoRelNo = Header.PoRelNo,
            PoLineNo = Header.PoLineNo,
            Remarks = Header.Remarks,
            RowVersion = Header.RowVersion,
            Lines = Lines.Select(x => new SubconDispatchLineSaveCommand
            {
                LineNo = x.LineNo,
                ItemCode = x.ItemCode,
                Uom = x.Uom,
                Qty = x.Qty,
                WarehouseCode = x.WarehouseCode,
                LocationCode = x.LocationCode,
                LotNo = x.LotNo,
                WorkOrderNo = x.WorkOrderNo,
                OperationCode = x.OperationCode,
                PromisedReturnDate = x.PromisedReturnDate,
                Remarks = x.Remarks
            }).ToArray()
        });
        if (!result.Succeeded || result.Dispatch is null)
        {
            ErrorMessage = result.ErrorMessage;
            return;
        }

        _isDirty = false;
        Navigation.NavigateTo(_saveReview
            ? $"{ListRoute}/view/{Uri.EscapeDataString(result.Dispatch.DocNo)}?review=true"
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
            var result = await Subcon.DeleteDispatchDraftAsync(new() { DocNo = Header.DocNo, RowVersion = Header.RowVersion });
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
                DocKind = SubconPostingDocKinds.Dispatch, DocNo = Header.DocNo,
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
            result = await Subcon.PostDispatchAsync(new SubconKeyCommand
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
        if (!result.Succeeded || result.Dispatch is null)
        {
            ErrorMessage = result.ErrorMessage;
            return;
        }

        Header = HeaderVm.From(result.Dispatch);
        Lines = result.Dispatch.Lines.Select(LineVm.From).ToList();
        StatusMessage = result.InfoMessage ?? $"Posted send-out {Header.DocNo}.";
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
            result = await Subcon.RollbackDispatchAsync(new SubconKeyCommand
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
        if (!result.Succeeded || result.Dispatch is null)
        {
            ErrorMessage = result.ErrorMessage;
            return;
        }

        Header = HeaderVm.From(result.Dispatch);
        Lines = result.Dispatch.Lines.Select(LineVm.From).ToList();
        StatusMessage = result.InfoMessage ?? $"Rolled back send-out {Header.DocNo}.";
    }

    private async Task EnsureMasterLookupsLoadedAsync()
    {
        if (Warehouses.Count == 0 && !IsLoadingWarehouses)
        {
            IsLoadingWarehouses = true;
            var wh = await InventoryLookups.ListActiveWarehousesAsync();
            if (wh.Succeeded)
            {
                Warehouses = wh.Rows;
            }
            IsLoadingWarehouses = false;
        }

        if (Uoms.Count == 0 && !IsLoadingUoms)
        {
            IsLoadingUoms = true;
            var uom = await InventoryLookups.ListActiveUomsAsync();
            if (uom.Succeeded)
            {
                Uoms = uom.Rows;
            }
            IsLoadingUoms = false;
        }
    }

    private async Task LoadLocationsAsync(string? warehouseCode)
    {
        if (string.IsNullOrWhiteSpace(warehouseCode))
        {
            Locations = [];
            return;
        }

        IsLoadingLocations = true;
        var locs = await InventoryLookups.ListActiveLocationsAsync(warehouseCode.Trim());
        Locations = locs.Succeeded ? locs.Rows : [];
        IsLoadingLocations = false;
    }

    protected sealed record JobKindOption(string Code, string Caption);

    protected sealed class HeaderVm
    {
        public string DocNo { get; set; } = string.Empty;
        public DateTime TrxDate { get; set; }
        public DateTime? PromisedReturnDate { get; set; }
        public string Status { get; set; } = SubconStatuses.New;
        public string JobKind { get; set; } = SubconJobKinds.Processing;
        public string Mode { get; set; } = SubconModes.Inventory;
        public string SupplierCode { get; set; } = string.Empty;
        public string? SupplierName { get; set; }
        public string? TargetItemCode { get; set; }
        public string? TargetItemName { get; set; }
        public string? TargetUom { get; set; }
        public decimal TargetQty { get; set; } = 1m;
        public string? DefinitionCode { get; set; }
        public int? BomVersion { get; set; }
        public bool IsManualKit { get; set; }
        public string? PoNo { get; set; }
        public short? PoRelNo { get; set; }
        public short? PoLineNo { get; set; }
        public int DocumentRevision { get; set; }
        public string? Remarks { get; set; }
        public int? PostedTrxBatchNo { get; set; }
        public Guid? PostedOperationId { get; set; }
        public bool CanPost { get; set; }
        public bool CanRollback { get; set; }
        public byte[] RowVersion { get; set; } = [];
        public string PostBlockedReason { get; set; } = SubconBlockedReasons.NoAtomicInventorySeam;

        public static HeaderVm From(SubconDispatchDto dto) => new()
        {
            DocNo = dto.DocNo,
            TrxDate = dto.TrxDate,
            PromisedReturnDate = dto.PromisedReturnDate,
            Status = dto.Status,
            Mode = dto.Mode,
            SupplierCode = dto.SupplierCode,
            SupplierName = dto.SupplierName,
            PoNo = dto.PoNo,
            PoRelNo = dto.PoRelNo,
            PoLineNo = dto.PoLineNo,
            DocumentRevision = dto.DocumentRevision,
            JobKind = dto.JobKind ?? SubconJobKinds.Processing,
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
        public int? BalLocId { get; set; }
        public string ItemCode { get; set; } = string.Empty;
        public string? ItemName { get; set; }
        public string? WarehouseCode { get; set; }
        public string? LocationCode { get; set; }
        public string? LotNo { get; set; }
        public string? WorkOrderNo { get; set; }
        public string? OperationCode { get; set; }
        public DateTime? PromisedReturnDate { get; set; }
        public decimal RequiredQty { get; set; }
        public decimal ScrapPercent { get; set; }
        public bool IsManualAddition { get; set; }
        public decimal Qty { get; set; }
        public string Uom { get; set; } = string.Empty;
        public string? Remarks { get; set; }

        public static LineVm From(SubconDispatchLineDto dto) => new()
        {
            LineNo = dto.LineNo,
            ItemCode = dto.ItemCode,
            ItemName = dto.ItemName,
            WarehouseCode = dto.WarehouseCode,
            LocationCode = dto.LocationCode,
            LotNo = dto.LotNo,
            WorkOrderNo = dto.WorkOrderNo,
            OperationCode = dto.OperationCode,
            PromisedReturnDate = dto.PromisedReturnDate,
            RequiredQty = dto.Qty,
            Qty = dto.Qty,
            Uom = dto.Uom,
            Remarks = dto.Remarks
        };
    }
}
