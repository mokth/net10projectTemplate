using System.Text.Json;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Inventory.Lifecycle;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Security;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.UI.Components.Pages;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.Options;

namespace ErpWeb.UI.Inventory.Masters;

public partial class IvStockMasterEntry : PageBase
{
    [Parameter] public string Mode { get; set; } = "view";
    [Parameter] public string? ICode { get; set; }
    [SupplyParameterFromQuery(Name = "copy")] public string? CopyFrom { get; set; }

    [Inject] private IIvStockMasterService StockMasters { get; set; } = default!;
    [Inject] private IIvStockMasterImageService StockMasterImages { get; set; } = default!;
    [Inject] private IIvInventoryLookupService Lookups { get; set; } = default!;
    [Inject] private IAccessRightService AccessRights { get; set; } = default!;
    [Inject] private IOptions<ItemImageStorageOptions> ItemImageOptions { get; set; } = default!;

    private int _subClassLoadVersion;
    private int _locationLoadVersion;
    private string? _pendingSubClass;
    private string? _pendingLocation;
    private string _cleanSnapshot = string.Empty;
    private bool _lookupsLoaded;
    private string? _loadedKey;
    private readonly List<IvStockMasterImageRow> _persistedImages = [];
    private readonly List<IvPendingStockImage> _pendingImages = [];
    private readonly HashSet<long> _pendingImageRemovals = [];
    private long? _selectedExistingImageId;
    private Guid? _selectedPendingImageToken;
    private long? _requestedPrimaryExistingImageId;
    private Guid? _requestedPrimaryPendingImageToken;
    private string? _imageError;
    private bool _isPreparingImage;
    private int _imageInputKey;

    protected bool IsLoading = true;
    protected bool IsSubmitting;
    protected bool ConfirmDiscardVisible;
    protected bool ConcurrencyVisible;
    protected bool SubClassesLoading;
    protected bool LocationsLoading;
    protected bool CanAdd;
    protected bool CanEdit;
    protected string? StatusMessage;
    protected IvStockMasterEditVm Model { get; set; } = CreateBlank();
    protected Dictionary<string, string> ValidationErrors { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    protected IReadOnlyList<IvCodeLookupRow> Types { get; set; } = [];
    protected IReadOnlyList<IvCodeLookupRow> Classes { get; set; } = [];
    protected IReadOnlyList<IvCodeLookupRow> SubClasses { get; set; } = [];
    protected IReadOnlyList<IvCodeLookupRow> Classifications { get; set; } = [];
    protected IReadOnlyList<IvCodeLookupRow> Uoms { get; set; } = [];
    protected IReadOnlyList<IvCodeLookupRow> Warehouses { get; set; } = [];
    protected IReadOnlyList<IvCodeLookupRow> Locations { get; set; } = [];

    protected IReadOnlyList<IvExpiryControlOption> ExpiryControlOptions { get; } =
    [
        new(IvExpiryControlModes.None, "None"),
        new(IvExpiryControlModes.Optional, "Optional"),
        new(IvExpiryControlModes.Required, "Required")
    ];

    protected bool IsNewMode => string.Equals(Mode, "new", StringComparison.OrdinalIgnoreCase);
    protected bool IsEditMode => string.Equals(Mode, "edit", StringComparison.OrdinalIgnoreCase);
    protected bool IsViewMode => !IsNewMode && !IsEditMode;

    protected IReadOnlyList<IvLifecycleOption> LifecycleOptions { get; } =
    [
        new(IvStockItemLifecycleStatusCodes.Active, "Active",
            "Available for new business: sales orders, purchase requests and work orders."),
        new(IvStockItemLifecycleStatusCodes.Discontinued, "Discontinued",
            "Stops new orders and requirements. Existing stock, orders and work continue until completed."),
        new(IvStockItemLifecycleStatusCodes.Inactive, "Inactive",
            "Fully retired. Requires no stock balance or live commitment anywhere in the company.")
    ];

    /// <summary>Status loaded from the server; a different form value means a pending transition.</summary>
    protected string PersistedLifecycleStatus { get; private set; } = IvStockItemLifecycleStatusCodes.Active;

    protected bool LifecycleChangePending =>
        !IsNewMode
        && !string.Equals(Model.LifecycleStatus, PersistedLifecycleStatus, StringComparison.OrdinalIgnoreCase);

    protected string LifecycleLabel => IvStockItemLifecycle.LabelOf(ResolveLifecycleStatus());

    protected string LifecycleCssClass => ResolveLifecycleStatus() switch
    {
        IvStockItemLifecycleStatus.Active => "is-on",
        IvStockItemLifecycleStatus.Discontinued => "is-hold",
        _ => "is-off"
    };

    protected string LifecycleHint => ResolveLifecycleStatus() switch
    {
        IvStockItemLifecycleStatus.Active => LifecycleOptions[0].Hint,
        IvStockItemLifecycleStatus.Discontinued => LifecycleOptions[1].Hint,
        _ => LifecycleOptions[2].Hint
    };

    protected string LifecycleChangeWarning => ResolveLifecycleStatus() switch
    {
        IvStockItemLifecycleStatus.Discontinued =>
            "New sales orders, purchase requests/orders and work orders for this item stop immediately. Deliveries, invoices, receipts and production of existing commitments continue.",
        IvStockItemLifecycleStatus.Inactive =>
            "Retirement requires a zero stock balance and no live procurement, sales, production or valuation obligation anywhere in the company. Preview the check first; the final check runs again inside the save transaction.",
        _ => "Reactivating makes this item available for new business again. Existing documents are not reopened or altered."
    };

    protected bool RetirementPreviewVisible { get; set; }
    protected bool RetirementPreviewBusy { get; private set; }
    protected string? RetirementPreviewError { get; private set; }
    protected ItemRetirementCheckResult? RetirementPreview { get; private set; }

    private IvStockItemLifecycleStatus ResolveLifecycleStatus() =>
        IvStockItemLifecycle.TryParseCode(Model.LifecycleStatus, out var parsed)
            ? parsed
            : IvStockItemLifecycleStatus.Active;

    /// <summary>Keeps the legacy two flags in sync with the single status the user picks.</summary>
    private void ApplyLifecycleMirror()
    {
        var status = ResolveLifecycleStatus();
        Model.LifecycleStatus = IvStockItemLifecycle.CodeOf(status);
        var (isActive, isDiscontinued) = IvStockItemLifecycle.ToFlags(status);
        Model.IsActive = isActive;
        Model.IsDiscontinued = isDiscontinued;
    }

    protected async Task OnLifecycleStatusChanged(string? value)
    {
        var raw = (value ?? string.Empty).Trim();
        Model.LifecycleStatus = IvStockItemLifecycle.TryParseCode(raw, out var parsed)
            ? IvStockItemLifecycle.CodeOf(parsed)
            : IvStockItemLifecycleStatusCodes.Active;
        ApplyLifecycleMirror();

        if (!LifecycleChangePending)
        {
            Model.LifecycleChangeReason = null;
        }

        RetirementPreview = null;
        RetirementPreviewError = null;

        if (!IsNewMode
            && string.Equals(Model.LifecycleStatus, IvStockItemLifecycleStatusCodes.Inactive, StringComparison.OrdinalIgnoreCase))
        {
            // Inactivate is the only transition that needs the company-wide blocker report up front.
            await RunRetirementPreviewAsync();
        }
    }

    protected async Task RunRetirementPreviewAsync()
    {
        if (string.IsNullOrWhiteSpace(Model.ICode))
        {
            RetirementPreviewError = "Save the item before checking retirement.";
            RetirementPreviewVisible = true;
            return;
        }

        RetirementPreviewBusy = true;
        RetirementPreviewError = null;
        RetirementPreview = null;
        try
        {
            var result = await StockMasters.PreviewRetirementAsync(Model.ICode);
            if (!result.Succeeded || result.Data is null)
            {
                RetirementPreviewError = result.Message ?? "The retirement check could not be completed.";
            }
            else
            {
                RetirementPreview = result.Data;
            }

            RetirementPreviewVisible = true;
        }
        finally
        {
            RetirementPreviewBusy = false;
        }
    }

    /// <summary>Structural lock from the service (plan §5.6/§11.4). UI-only; Save re-checks.</summary>
    protected bool StructuralLocked => !IsNewMode && Model.StructuralFieldsLocked;

    protected string? StructuralLockReason =>
        string.IsNullOrWhiteSpace(Model.StructuralLockReason)
            ? "Stock control, standard UOM, and lot control are locked because this item has open Purchase/Sales/Production activity or inventory history."
            : Model.StructuralLockReason;

    /// <summary>Class/Std UOM become mandatory once the item is stock-controlled (plan §3.2).</summary>
    protected string ClassInputCssClass => Model.StockControl ? "required-field" : string.Empty;
    protected string StdUomInputCssClass => Model.StockControl ? "required-field" : string.Empty;

    /// <summary>True when the primary UOM is the standard UOM, i.e. the factor is exactly 1.</summary>
    protected bool IsSellingIdentity => IvItemPackPolicy.SameUom(Model.SellingUom, Model.StdUom);
    protected bool IsPurchaseIdentity => IvItemPackPolicy.SameUom(Model.PurUom, Model.StdUom);

    protected string SellingUomLabel => DisplayUom(Model.SellingUom);
    protected string PurchaseUomLabel => DisplayUom(Model.PurUom);
    protected string StandardUomLabel => DisplayUom(Model.StdUom);

    private static string DisplayUom(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "UOM" : value.Trim().ToUpperInvariant();

    protected string PageHeading => IsNewMode
        ? (string.IsNullOrWhiteSpace(CopyFrom) ? "New item" : "Copy item")
        : IsEditMode
            ? "Edit item"
            : "View item";

    protected string ModeChip => IsNewMode ? "New" : IsEditMode ? "Edit" : "View";

    protected string SupplyMethodDisplay => (Model.MfgType ?? "BUY").Trim().ToUpperInvariant() switch
    {
        "MAKE" => "MAKE — Manufactured",
        "PHANTOM" => "PHANTOM — Internal / Phantom",
        _ => "BUY — Purchased / Stock"
    };

    protected string ClassificationDisplay
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Model.Classification))
            {
                return "—";
            }

            var row = Classifications.FirstOrDefault(x =>
                string.Equals(x.Code, Model.Classification, StringComparison.OrdinalIgnoreCase));
            return row?.DisplayText ?? Model.Classification;
        }
    }

    protected bool IsDirty =>
        !IsViewMode
        && !IsLoading
        && (!string.Equals(_cleanSnapshot, Snapshot(Model), StringComparison.Ordinal)
            || HasPendingImageChange);

    protected bool HasPendingImageChange => _pendingImages.Count > 0
        || _pendingImageRemovals.Count > 0
        || (_requestedPrimaryExistingImageId is long requestedExisting
            && _persistedImages.All(x => x.Uid != requestedExisting || !x.IsPrimary))
        || _requestedPrimaryPendingImageToken is not null;
    protected bool IsPreparingImage => _isPreparingImage;
    protected string? ImageError => _imageError;
    protected long MaxImageUploadBytes => ItemImageOptions.Value.MaxUploadBytes;
    protected int MaxImagesPerItem => ItemImageOptions.Value.MaxImagesPerItem;
    protected long MaxPendingGalleryBytes => ItemImageOptions.Value.MaxPendingGalleryBytes;
    protected int GalleryCount => _persistedImages.Count(x => IsImageAvailable(x.Uid)) + _pendingImages.Count;
    protected int RemainingImageSlots => Math.Max(0, MaxImagesPerItem - GalleryCount);
    protected bool CanModifyGallery => !IsViewMode && !IsSubmitting && (IsNewMode ? CanAdd : CanEdit);
    protected bool CanChooseImage =>
        CanModifyGallery
        && !_isPreparingImage
        && RemainingImageSlots > 0;
    protected bool CanRemoveSelectedImage => CanModifyGallery
        && (_selectedPendingImageToken is not null
            || (_selectedExistingImageId is long id && IsImageAvailable(id)));
    protected bool CanSetSelectedPrimary => CanModifyGallery
        && (_selectedPendingImageToken is not null || _selectedExistingImageId is not null)
        && !IsSelectedImagePrimary;
    protected bool IsSelectedImagePrimary =>
        (_selectedExistingImageId is long existingId && IsPrimaryImage(existingId))
        || (_selectedPendingImageToken is Guid pendingToken && IsPrimaryImage(pendingToken));
    protected string GalleryCountLabel => $"{GalleryCount} / {MaxImagesPerItem} images";
    protected bool HasImagePreview => !string.IsNullOrWhiteSpace(ImagePreviewUrl);
    protected string? ImagePreviewUrl
    {
        get
        {
            if (_selectedPendingImageToken is Guid pendingToken
                && FindPendingImage(pendingToken) is { } pending)
            {
                return ToDataUrl(pending.Image);
            }

            if (_selectedExistingImageId is long selectedId && IsImageAvailable(selectedId))
            {
                return ImageUrl(selectedId);
            }

            if (EffectivePrimaryPending is { } primaryPending)
            {
                return ToDataUrl(primaryPending.Image);
            }

            if (EffectivePrimaryPersisted is { } primaryImage)
            {
                return ImageUrl(primaryImage.Uid);
            }

            return Model.HasImage && !string.IsNullOrWhiteSpace(Model.ICode)
                ? Navigation.Resolve($"/inventory/item-image?iCode={Uri.EscapeDataString(Model.ICode)}")
                : null;
        }
    }

    protected string ImageAlt => string.IsNullOrWhiteSpace(Model.IDesc)
        ? $"Item {Model.ICode}"
        : $"{Model.ICode} — {Model.IDesc}";

    protected string ImageActionLabel => "ADD IMAGES";

    protected override async Task OnParametersSetAsync()
    {
        await base.OnParametersSetAsync();

        if (!_lookupsLoaded)
        {
            CanAdd = await AccessRights.CanAsync(MenuCodes.InventoryItemMaster, PermissionCodes.Add);
            CanEdit = await AccessRights.CanAsync(MenuCodes.InventoryItemMaster, PermissionCodes.Edit);
            await LoadLookupsAsync();
            _lookupsLoaded = true;
        }

        var key = $"{Mode}|{ICode}|{CopyFrom}";
        if (string.Equals(key, _loadedKey, StringComparison.Ordinal))
        {
            return;
        }

        _loadedKey = key;
        await LoadPageAsync();
    }

    protected override Task OnPageInitializedAsync() => Task.CompletedTask;

    protected async Task OnClassChangedAsync(string? value)
    {
        Model.IClassCode = value;
        Model.ISubClassCode = null;
        _pendingSubClass = null;
        await LoadSubClassesAsync(Model.IClassCode);
    }

    protected async Task OnWarehouseChangedAsync(string? value)
    {
        Model.DefWarehouse = value;
        Model.DefLocation = null;
        _pendingLocation = null;
        await LoadLocationsAsync(Model.DefWarehouse);
    }

    protected void OnLotControlChanged(bool value)
    {
        if (StructuralLocked)
        {
            // Structural fields are disabled in the UI; guard the event anyway.
            return;
        }

        Model.LotControl = value;
        if (!value)
        {
            Model.ExpiryControl = IvExpiryControlModes.None;
        }
    }

    protected void OnStockControlChanged(bool value)
    {
        if (StructuralLocked)
        {
            return;
        }

        Model.StockControl = value;
        if (!value)
        {
            // A non-stock item cannot be lot/expiry controlled; keep no hidden invalid state.
            Model.LotControl = false;
            Model.ExpiryControl = IvExpiryControlModes.None;
        }

        NormalizePackFactors();
    }

    protected void OnStdUomChanged(string? value)
    {
        var previous = Model.StdUom;
        Model.StdUom = value;

        // Blank selling/purchase UOM follows the standard UOM by default, and a UOM that used to
        // be the standard UOM keeps following it (plan §3.2 items 3 and 4).
        if (string.IsNullOrWhiteSpace(Model.SellingUom) || IvItemPackPolicy.SameUom(Model.SellingUom, previous))
        {
            Model.SellingUom = value;
        }

        if (string.IsNullOrWhiteSpace(Model.PurUom) || IvItemPackPolicy.SameUom(Model.PurUom, previous))
        {
            Model.PurUom = value;
        }

        NormalizePackFactors();
    }

    protected void OnSellingUomChanged(string? value)
    {
        Model.SellingUom = value;
        NormalizePackFactors();
    }

    protected void OnPurchaseUomChanged(string? value)
    {
        Model.PurUom = value;
        NormalizePackFactors();
    }

    /// <summary>
    /// Identity pairs are always exactly 1; a different UOM keeps whatever explicit factor the
    /// operator entered and is never silently defaulted to 1 (plan §3.2 items 5 and 6).
    /// </summary>
    private void NormalizePackFactors()
    {
        if (IvItemPackPolicy.SameUom(Model.SellingUom, Model.StdUom))
        {
            Model.StdPackSize = 1m;
        }

        if (IvItemPackPolicy.SameUom(Model.PurUom, Model.StdUom))
        {
            Model.PurStdPackSize = 1m;
        }
    }

    protected void OnExpiryControlChanged(string? value) =>
        Model.ExpiryControl = value ?? IvExpiryControlModes.None;

    protected async Task OnSaveAsync()
    {
        if (IsSubmitting || IsViewMode)
        {
            return;
        }

        var permission = IsNewMode ? PermissionCodes.Add : PermissionCodes.Edit;
        if (!await AccessRights.CanAsync(MenuCodes.InventoryItemMaster, permission))
        {
            ErrorMessage = "Access denied.";
            return;
        }

        IsSubmitting = true;
        ErrorMessage = null;
        StatusMessage = null;
        ValidationErrors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            ApplyLifecycleMirror();

            if (LifecycleChangePending && string.IsNullOrWhiteSpace(Model.LifecycleChangeReason))
            {
                const string reasonRequired = "A reason is required to change the item status.";
                ValidationErrors[nameof(IvStockMasterEditVm.LifecycleChangeReason)] = reasonRequired;
                ErrorMessage = reasonRequired;
                return;
            }

            var result = await StockMasters.SaveAsync(
                Model,
                IsNewMode,
                BuildGalleryChanges());
            if (result.Succeeded)
            {
                ClearPendingImageState();
                Navigation.NavigateTo("/inventory/items");
                return;
            }

            if (result.ErrorCode == IvMasterErrorCode.Concurrency)
            {
                ConcurrencyVisible = true;
                ErrorMessage = result.Message ?? "Concurrency conflict.";
            }
            else
            {
                ErrorMessage = result.Message ?? "Unable to save item.";
                ValidationErrors = result.ValidationErrors.ToDictionary(
                    x => x.Key,
                    x => x.Value,
                    StringComparer.OrdinalIgnoreCase);
            }
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    protected Task OnCancelAsync()
    {
        if (IsDirty)
        {
            ConfirmDiscardVisible = true;
            return Task.CompletedTask;
        }

        ClearPendingImageState();
        Navigation.NavigateTo("/inventory/items");
        return Task.CompletedTask;
    }

    protected Task OnCloseAsync()
    {
        Navigation.NavigateTo("/inventory/items");
        return Task.CompletedTask;
    }

    protected void OnEditFromView()
    {
        if (string.IsNullOrWhiteSpace(Model.ICode))
        {
            return;
        }

        Navigation.NavigateTo($"/inventory/items/edit/{Uri.EscapeDataString(Model.ICode)}");
    }

    protected void ConfirmDiscardAsync()
    {
        ConfirmDiscardVisible = false;
        ClearPendingImageState();
        Navigation.NavigateTo("/inventory/items");
    }

    protected async Task ReloadLatestAsync()
    {
        ConcurrencyVisible = false;
        if (string.IsNullOrWhiteSpace(Model.ICode) && string.IsNullOrWhiteSpace(ICode))
        {
            return;
        }

        var code = Model.ICode;
        if (string.IsNullOrWhiteSpace(code))
        {
            code = ICode!;
        }

        var result = await StockMasters.GetAsync(code);
        if (!result.Succeeded || result.Data is null)
        {
            ErrorMessage = result.Message ?? "Unable to reload item.";
            return;
        }

        Model = Clone(result.Data);
        ClearPendingImageState();
        await LoadGalleryAsync(code, clearPending: true);
        ValidationErrors.Clear();
        ErrorMessage = null;
        StatusMessage = "Loaded latest version.";
        await AfterModelLoadedAsync(preservePending: false);
        PersistedLifecycleStatus = Model.LifecycleStatus;
        CaptureCleanSnapshot();
    }

    protected async Task KeepMyChangesAsync()
    {
        ConcurrencyVisible = false;
        var code = Model.ICode;
        if (string.IsNullOrWhiteSpace(code))
        {
            return;
        }

        var result = await StockMasters.GetAsync(code);
        if (!result.Succeeded || result.Data is null)
        {
            ErrorMessage = result.Message ?? "Unable to refresh concurrency token.";
            return;
        }

        // Keep field edits; adopt latest RowVersion so the next save can overwrite.
        Model.RowVersion = result.Data.RowVersion;
        Model.HasImage = result.Data.HasImage;
        await LoadGalleryAsync(code, clearPending: false);
        StatusMessage = "Kept your changes. Save again to overwrite.";
        await Task.CompletedTask;
    }

    protected void DismissStatus() => StatusMessage = null;
    protected void DismissError() => ErrorMessage = null;

    protected async Task OnImageSelectedAsync(InputFileChangeEventArgs args)
    {
        if (!CanChooseImage)
        {
            return;
        }

        _imageError = null;
        _imageInputKey++;
        var remaining = RemainingImageSlots;
        if (args.FileCount > remaining)
        {
            _imageError = $"Maximum {MaxImagesPerItem} images per item. You can add {remaining} more.";
            return;
        }

        var files = args.GetMultipleFiles(args.FileCount);
        var existingPendingBytes = _pendingImages.Sum(x => (long)x.Image.Content.Length);
        var preparedImages = new List<IvPendingStockImage>(files.Count);
        var preparedBytes = 0L;
        _isPreparingImage = true;
        try
        {
            foreach (var file in files)
            {
                if (file.Size <= 0)
                {
                    _imageError = $"{file.Name}: the selected file is empty.";
                    return;
                }

                if (file.Size > MaxImageUploadBytes)
                {
                    _imageError = $"{file.Name}: image exceeds the {MaxImageUploadBytes / (1024 * 1024)} MB upload limit.";
                    return;
                }

                await using var stream = file.OpenReadStream(MaxImageUploadBytes);
                var result = await StockMasterImages.PrepareAsync(
                    file.Name,
                    file.ContentType,
                    stream,
                    file.Size);
                if (!result.Succeeded || result.Data is null)
                {
                    _imageError = $"{file.Name}: {result.Message ?? "The selected image could not be prepared."}";
                    return;
                }

                preparedBytes += result.Data.Content.LongLength;
                if (existingPendingBytes + preparedBytes > MaxPendingGalleryBytes)
                {
                    _imageError = $"Pending images exceed the {MaxPendingGalleryBytes / (1024 * 1024)} MB gallery memory limit.";
                    return;
                }

                preparedImages.Add(new IvPendingStockImage
                {
                    Token = Guid.NewGuid(),
                    Image = result.Data
                });
            }

            _pendingImages.AddRange(preparedImages);
            if (_selectedExistingImageId is null && _selectedPendingImageToken is null)
            {
                EnsureSelectedImage();
            }
        }
        catch (IOException)
        {
            _imageError = "The selected image could not be read.";
        }
        catch (InvalidOperationException)
        {
            _imageError = "The selected image could not be read.";
        }
        finally
        {
            _isPreparingImage = false;
        }
    }

    protected void RemoveSelectedImage()
    {
        if (!CanRemoveSelectedImage)
        {
            return;
        }

        if (_selectedPendingImageToken is Guid pendingToken)
        {
            _pendingImages.RemoveAll(x => x.Token == pendingToken);
            if (_requestedPrimaryPendingImageToken == pendingToken)
            {
                _requestedPrimaryPendingImageToken = null;
            }
        }
        else if (_selectedExistingImageId is long imageId)
        {
            _pendingImageRemovals.Add(imageId);
            if (_requestedPrimaryExistingImageId == imageId)
            {
                _requestedPrimaryExistingImageId = null;
            }
        }

        _selectedExistingImageId = null;
        _selectedPendingImageToken = null;
        _imageError = null;
        EnsureSelectedImage();
    }

    protected void SelectExistingImage(IvStockMasterImageRow image)
    {
        if (IsImageAvailable(image.Uid))
        {
            _selectedExistingImageId = image.Uid;
            _selectedPendingImageToken = null;
        }
    }

    protected void SelectPendingImage(Guid token)
    {
        if (FindPendingImage(token) is not null)
        {
            _selectedPendingImageToken = token;
            _selectedExistingImageId = null;
        }
    }

    protected void SetSelectedPrimary()
    {
        if (!CanSetSelectedPrimary)
        {
            return;
        }

        if (_selectedExistingImageId is long imageId)
        {
            _requestedPrimaryExistingImageId = _persistedImages.Any(x => x.Uid == imageId && x.IsPrimary)
                ? null
                : imageId;
            _requestedPrimaryPendingImageToken = null;
        }
        else if (_selectedPendingImageToken is Guid token)
        {
            _requestedPrimaryPendingImageToken = token;
            _requestedPrimaryExistingImageId = null;
        }
    }

    protected static string FormatUtc(DateTime? value) =>
        value.HasValue ? value.Value.ToLocalTime().ToString("g") : "—";

    protected static string FormatDec(decimal? value, string format = "n4") =>
        value.HasValue ? value.Value.ToString(format) : "—";

    protected static string ExpiryControlLabel(string? value) =>
        value switch
        {
            IvExpiryControlModes.Optional => "Optional",
            IvExpiryControlModes.Required => "Required",
            _ => "None"
        };

    private async Task LoadPageAsync()
    {
        IsLoading = true;
        ErrorMessage = null;
        StatusMessage = null;
        ValidationErrors.Clear();
        ConcurrencyVisible = false;
        ConfirmDiscardVisible = false;
        ClearPendingImageState();

        try
        {
            if (IsNewMode)
            {
                if (!string.IsNullOrWhiteSpace(CopyFrom))
                {
                    var copyResult = await StockMasters.GetAsync(CopyFrom);
                    if (!copyResult.Succeeded || copyResult.Data is null)
                    {
                        ErrorMessage = copyResult.Message ?? "Unable to copy item.";
                        Model = CreateBlank();
                    }
                    else
                    {
                        Model = Clone(copyResult.Data);
                        // Product Definitions/BOMs are not copied.  A copied MAKE
                        // item must therefore start as the normal BUY display state.
                        Model.MfgType = "BUY";
                        Model.ICode = string.Empty;
                        Model.Barcode = null;
                        Model.RowVersion = null;
                        Model.CreatedBy = null;
                        Model.CreatedDate = null;
                        Model.ModifiedBy = null;
                        Model.ModifiedDate = null;
                        Model.HasImage = false;
                        // A copy is a NEW item: it always starts Active, with no carried-over cutover.
                        Model.LifecycleStatus = IvStockItemLifecycleStatusCodes.Active;
                        Model.IsActive = true;
                        Model.IsDiscontinued = false;
                        Model.DiscontinuedAtUtc = null;
                        Model.LifecycleChangeReason = null;
                        StatusMessage = $"Copied from {CopyFrom}.";
                    }
                }
                else
                {
                    Model = CreateBlank();
                }

                await AfterModelLoadedAsync(preservePending: true);
                PersistedLifecycleStatus = Model.LifecycleStatus;
                CaptureCleanSnapshot();
                return;
            }

            var code = ICode ?? string.Empty;
            if (string.IsNullOrWhiteSpace(code))
            {
                ErrorMessage = "Item code is required.";
                Model = CreateBlank();
                return;
            }

            var result = await StockMasters.GetAsync(code);
            if (!result.Succeeded || result.Data is null)
            {
                ErrorMessage = result.Message ?? "Item was not found.";
                Model = CreateBlank();
                return;
            }

            Model = Clone(result.Data);
            await LoadGalleryAsync(code, clearPending: true);
            await AfterModelLoadedAsync(preservePending: true);
            PersistedLifecycleStatus = Model.LifecycleStatus;
            CaptureCleanSnapshot();
        }
        finally
        {
            IsLoading = false;
        }
    }

    private async Task AfterModelLoadedAsync(bool preservePending)
    {
        if (preservePending)
        {
            _pendingSubClass = Model.ISubClassCode;
            _pendingLocation = Model.DefLocation;
        }

        await LoadSubClassesAsync(Model.IClassCode);
        await LoadLocationsAsync(Model.DefWarehouse);

        if (!string.IsNullOrWhiteSpace(_pendingSubClass) &&
            SubClasses.Any(x => string.Equals(x.Code, _pendingSubClass, StringComparison.OrdinalIgnoreCase)))
        {
            Model.ISubClassCode = _pendingSubClass;
        }

        if (!string.IsNullOrWhiteSpace(_pendingLocation) &&
            Locations.Any(x => string.Equals(x.Code, _pendingLocation, StringComparison.OrdinalIgnoreCase)))
        {
            Model.DefLocation = _pendingLocation;
        }

        _pendingSubClass = null;
        _pendingLocation = null;
    }

    private async Task LoadLookupsAsync()
    {
        var types = await Lookups.ListActiveTypesAsync();
        var classes = await Lookups.ListActiveClassesAsync();
        var classifications = await Lookups.ListClassificationsAsync();
        var uoms = await Lookups.ListActiveUomsAsync();
        var warehouses = await Lookups.ListActiveWarehousesAsync();

        Types = types.Succeeded ? types.Rows : [];
        Classes = classes.Succeeded ? classes.Rows : [];
        Classifications = classifications.Succeeded ? classifications.Rows : [];
        Uoms = uoms.Succeeded ? uoms.Rows : [];
        Warehouses = warehouses.Succeeded ? warehouses.Rows : [];

        if (!types.Succeeded || !classes.Succeeded || !classifications.Succeeded || !uoms.Succeeded || !warehouses.Succeeded)
        {
            ErrorMessage = types.ErrorMessage ?? classes.ErrorMessage ?? classifications.ErrorMessage
                ?? uoms.ErrorMessage ?? warehouses.ErrorMessage
                ?? "Unable to load lookups.";
        }
    }

    private async Task LoadSubClassesAsync(string? classCode)
    {
        SubClasses = [];
        if (string.IsNullOrWhiteSpace(classCode))
        {
            SubClassesLoading = false;
            return;
        }

        var version = Interlocked.Increment(ref _subClassLoadVersion);
        SubClassesLoading = true;
        var result = await Lookups.ListActiveSubClassesAsync(classCode);
        if (version != _subClassLoadVersion)
        {
            return;
        }

        SubClassesLoading = false;
        SubClasses = result.Succeeded ? result.Rows : [];
    }

    private async Task LoadLocationsAsync(string? warehouseCode)
    {
        Locations = [];
        if (string.IsNullOrWhiteSpace(warehouseCode))
        {
            LocationsLoading = false;
            return;
        }

        var version = Interlocked.Increment(ref _locationLoadVersion);
        LocationsLoading = true;
        var result = await Lookups.ListActiveLocationsAsync(warehouseCode);
        if (version != _locationLoadVersion)
        {
            return;
        }

        LocationsLoading = false;
        Locations = result.Succeeded ? result.Rows : [];
    }

    private void CaptureCleanSnapshot() => _cleanSnapshot = Snapshot(Model);

    private IvStockMasterImageGalleryChangeSet? BuildGalleryChanges()
    {
        if (_pendingImages.Count == 0
            && _pendingImageRemovals.Count == 0
            && _requestedPrimaryExistingImageId is null
            && _requestedPrimaryPendingImageToken is null)
        {
            return null;
        }

        IvStockMasterPrimarySelection? selection = null;
        if (_requestedPrimaryExistingImageId is long existingImageId)
        {
            selection = new IvStockMasterPrimarySelection { ExistingImageId = existingImageId };
        }
        else if (_requestedPrimaryPendingImageToken is Guid pendingToken)
        {
            selection = new IvStockMasterPrimarySelection { PendingImageToken = pendingToken };
        }

        return new IvStockMasterImageGalleryChangeSet
        {
            Additions = _pendingImages.ToArray(),
            RemoveImageIds = _pendingImageRemovals.ToArray(),
            PrimarySelection = selection
        };
    }

    private void ClearPendingImageState()
    {
        _persistedImages.Clear();
        _pendingImages.Clear();
        _pendingImageRemovals.Clear();
        _selectedExistingImageId = null;
        _selectedPendingImageToken = null;
        _requestedPrimaryExistingImageId = null;
        _requestedPrimaryPendingImageToken = null;
        _imageError = null;
        _isPreparingImage = false;
        _imageInputKey++;
    }

    private async Task LoadGalleryAsync(string itemCode, bool clearPending)
    {
        var result = await StockMasterImages.ListAsync(itemCode);
        if (!result.Succeeded || result.Data is null)
        {
            _persistedImages.Clear();
            ErrorMessage = result.Message ?? "Unable to load item images.";
            return;
        }

        _persistedImages.Clear();
        _persistedImages.AddRange(result.Data.OrderBy(x => x.SortOrder));
        if (clearPending)
        {
            _pendingImages.Clear();
            _pendingImageRemovals.Clear();
            _requestedPrimaryExistingImageId = null;
            _requestedPrimaryPendingImageToken = null;
            _selectedExistingImageId = null;
            _selectedPendingImageToken = null;
        }
        else
        {
            _pendingImageRemovals.IntersectWith(_persistedImages.Select(x => x.Uid));
            if (_requestedPrimaryExistingImageId is long requestedId
                && _persistedImages.All(x => x.Uid != requestedId))
            {
                _requestedPrimaryExistingImageId = null;
            }

            if (_selectedExistingImageId is long selectedId
                && _persistedImages.All(x => x.Uid != selectedId))
            {
                _selectedExistingImageId = null;
            }
        }

        EnsureSelectedImage();
    }

    private bool IsImageAvailable(long imageId) =>
        !_pendingImageRemovals.Contains(imageId)
        && _persistedImages.Any(x => x.Uid == imageId);

    private bool IsImageAvailable(IvStockMasterImageRow image) => IsImageAvailable(image.Uid);

    private bool IsPrimaryImage(long imageId) => EffectivePrimaryPersisted?.Uid == imageId;

    private bool IsPrimaryImage(Guid token) => EffectivePrimaryPending?.Token == token;

    private bool IsSelectedImage(IvStockMasterImageRow image) => _selectedExistingImageId == image.Uid;

    private bool IsSelectedImage(Guid token) => _selectedPendingImageToken == token;

    private string ThumbnailClass(bool selected, bool primary) =>
        $"iv-stock-image-thumb{(selected ? " is-selected" : string.Empty)}{(primary ? " is-primary" : string.Empty)}";

    private string ThumbnailLabel(string label, bool primary) => primary ? $"{label}, Primary" : label;

    private string ImageThumbnailLabel(IvStockMasterImageRow image) =>
        ThumbnailLabel($"Image {image.SortOrder}", IsPrimaryImage(image.Uid));

    private string PendingImageThumbnailLabel(IvPendingStockImage image) =>
        ThumbnailLabel("New image", IsPrimaryImage(image.Token));

    private string? ThumbnailUrl(IvStockMasterImageRow image) => ImageUrl(image.Uid);

    private string PendingThumbnailUrl(IvPendingStockImage image) => ToDataUrl(image.Image);

    private string ImageUrl(long imageId) => Navigation.Resolve(
        $"/inventory/item-image?iCode={Uri.EscapeDataString(Model.ICode)}&imageId={imageId}");

    private static string ToDataUrl(IvPreparedStockImage image) =>
        $"data:{image.ContentType};base64,{Convert.ToBase64String(image.Content)}";

    private IvPendingStockImage? FindPendingImage(Guid token) =>
        _pendingImages.FirstOrDefault(x => x.Token == token);

    private IvStockMasterImageRow? EffectivePrimaryPersisted
    {
        get
        {
            if (_requestedPrimaryExistingImageId is long requestedId)
            {
                return _persistedImages.FirstOrDefault(x => x.Uid == requestedId && IsImageAvailable(x.Uid));
            }

            if (_requestedPrimaryPendingImageToken is not null)
            {
                return null;
            }

            return _persistedImages.FirstOrDefault(x => x.IsPrimary && IsImageAvailable(x.Uid))
                ?? _persistedImages.Where(x => IsImageAvailable(x.Uid)).OrderBy(x => x.SortOrder).FirstOrDefault();
        }
    }

    private IvPendingStockImage? EffectivePrimaryPending
    {
        get
        {
            if (_requestedPrimaryPendingImageToken is Guid requestedToken)
            {
                return FindPendingImage(requestedToken);
            }

            if (_requestedPrimaryExistingImageId is not null
                || _persistedImages.Any(x => x.IsPrimary && IsImageAvailable(x.Uid))
                || _persistedImages.Any(x => IsImageAvailable(x.Uid)))
            {
                return null;
            }

            return _pendingImages.FirstOrDefault();
        }
    }

    private void EnsureSelectedImage()
    {
        if (_selectedExistingImageId is long existingId && IsImageAvailable(existingId))
        {
            return;
        }

        if (_selectedPendingImageToken is Guid pendingToken && FindPendingImage(pendingToken) is not null)
        {
            return;
        }

        _selectedExistingImageId = EffectivePrimaryPersisted?.Uid;
        _selectedPendingImageToken = EffectivePrimaryPending?.Token;
    }

    private static string Snapshot(IvStockMasterEditVm model) =>
        JsonSerializer.Serialize(model);

    private static IvStockMasterEditVm CreateBlank() =>
        new()
        {
            HasImage = false,
            MfgType = "BUY",
            IsActive = true,
            IsDiscontinued = false,
            LifecycleStatus = IvStockItemLifecycleStatusCodes.Active,
            StockControl = true,
            ExpiryControl = IvExpiryControlModes.None
        };

    private static IvStockMasterEditVm Clone(IvStockMasterEditVm source) =>
        new()
        {
            ICode = source.ICode,
            IDesc = source.IDesc,
            HasImage = source.HasImage,
            MfgType = string.IsNullOrWhiteSpace(source.MfgType) ? "BUY" : source.MfgType,
            Barcode = source.Barcode,
            Brand = source.Brand,
            IsActive = source.IsActive,
            LifecycleStatus = source.LifecycleStatus,
            IsDiscontinued = source.IsDiscontinued,
            DiscontinuedAtUtc = source.DiscontinuedAtUtc,
            LifecycleChangeReason = source.LifecycleChangeReason,
            IType = source.IType,
            IClassCode = source.IClassCode,
            ISubClassCode = source.ISubClassCode,
            StdUom = source.StdUom,
            SellingUom = source.SellingUom,
            PurUom = source.PurUom,
            StockControl = source.StockControl,
            LotControl = source.LotControl,
            ExpiryControl = source.ExpiryControl,
            DefWarehouse = source.DefWarehouse,
            DefLocation = source.DefLocation,
            MinStock = source.MinStock,
            MaxStock = source.MaxStock,
            StdPackSize = source.StdPackSize,
            PurStdPackSize = source.PurStdPackSize,
            SellingPrice = source.SellingPrice,
            PurchasePrice = source.PurchasePrice,
            SellingGlCode = source.SellingGlCode,
            PurchaseGlCode = source.PurchaseGlCode,
            TaxGroup = source.TaxGroup,
            PurchaseTaxGroup = source.PurchaseTaxGroup,
            Classification = source.Classification,
            CjItem = source.CjItem,
            HsCode = source.HsCode,
            Size = source.Size,
            Color = source.Color,
            RowVersion = source.RowVersion,
            CreatedDate = source.CreatedDate,
            CreatedBy = source.CreatedBy,
            ModifiedDate = source.ModifiedDate,
            ModifiedBy = source.ModifiedBy,
            StructuralFieldsLocked = source.StructuralFieldsLocked,
            StructuralLockReason = source.StructuralLockReason
        };
}

public sealed record IvExpiryControlOption(string Code, string Label);

/// <summary>One selectable item lifecycle status with the explanation shown under the selector.</summary>
public sealed record IvLifecycleOption(string Code, string Label, string Hint);
