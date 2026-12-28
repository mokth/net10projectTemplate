using ErpWeb.Core.Inventory;

namespace ErpWeb.Core.Purchase;

public interface IPoMasterRefService
{
    // Buyer
    Task<IvMasterOperationResult<IReadOnlyList<PoBuyerListRow>>> ListBuyersAsync(CancellationToken cancellationToken = default);
    Task<IvMasterOperationResult<IReadOnlyList<PoBuyerListRow>>> ExportBuyersAsync(CancellationToken cancellationToken = default);
    Task<IvMasterOperationResult<PoBuyerEditVm>> GetBuyerAsync(string code, CancellationToken cancellationToken = default);
    Task<IvMasterOperationResult<PoBuyerEditVm>> SaveBuyerAsync(PoBuyerEditVm model, bool isNew, CancellationToken cancellationToken = default);
    Task<IvMasterOperationResult<object>> SetBuyerActiveAsync(IReadOnlyList<IvMasterKeyToken> items, bool isActive, CancellationToken cancellationToken = default);
    Task<DeleteCheckResult> CanDeleteBuyersAsync(IReadOnlyList<string> codes, CancellationToken cancellationToken = default);
    Task<IvMasterOperationResult<object>> DeleteBuyersAsync(IReadOnlyList<IvMasterKeyToken> items, CancellationToken cancellationToken = default);

    // Buying Term
    Task<IvMasterOperationResult<IReadOnlyList<PoBuyingTermListRow>>> ListBuyingTermsAsync(CancellationToken cancellationToken = default);
    Task<IvMasterOperationResult<IReadOnlyList<PoBuyingTermListRow>>> ExportBuyingTermsAsync(CancellationToken cancellationToken = default);
    Task<IvMasterOperationResult<PoBuyingTermEditVm>> GetBuyingTermAsync(string code, CancellationToken cancellationToken = default);
    Task<IvMasterOperationResult<PoBuyingTermEditVm>> SaveBuyingTermAsync(PoBuyingTermEditVm model, bool isNew, CancellationToken cancellationToken = default);
    Task<IvMasterOperationResult<object>> SetBuyingTermActiveAsync(IReadOnlyList<IvMasterKeyToken> items, bool isActive, CancellationToken cancellationToken = default);
    Task<DeleteCheckResult> CanDeleteBuyingTermsAsync(IReadOnlyList<string> codes, CancellationToken cancellationToken = default);
    Task<IvMasterOperationResult<object>> DeleteBuyingTermsAsync(IReadOnlyList<IvMasterKeyToken> items, CancellationToken cancellationToken = default);

    // Category
    Task<IvMasterOperationResult<IReadOnlyList<PoCategoryListRow>>> ListCategoriesAsync(CancellationToken cancellationToken = default);
    Task<IvMasterOperationResult<IReadOnlyList<PoCategoryListRow>>> ExportCategoriesAsync(CancellationToken cancellationToken = default);
    Task<IvMasterOperationResult<PoCategoryEditVm>> GetCategoryAsync(string code, CancellationToken cancellationToken = default);
    Task<IvMasterOperationResult<PoCategoryEditVm>> SaveCategoryAsync(PoCategoryEditVm model, bool isNew, CancellationToken cancellationToken = default);
    Task<IvMasterOperationResult<object>> SetCategoryActiveAsync(IReadOnlyList<IvMasterKeyToken> items, bool isActive, CancellationToken cancellationToken = default);
    Task<DeleteCheckResult> CanDeleteCategoriesAsync(IReadOnlyList<string> codes, CancellationToken cancellationToken = default);
    Task<IvMasterOperationResult<object>> DeleteCategoriesAsync(IReadOnlyList<IvMasterKeyToken> items, CancellationToken cancellationToken = default);

    // Authorised person
    Task<IvMasterOperationResult<IReadOnlyList<PoAuthorisedListRow>>> ListAuthorisedAsync(CancellationToken cancellationToken = default);
    Task<IvMasterOperationResult<IReadOnlyList<PoAuthorisedListRow>>> ExportAuthorisedAsync(CancellationToken cancellationToken = default);
    Task<IvMasterOperationResult<PoAuthorisedEditVm>> GetAuthorisedAsync(string code, CancellationToken cancellationToken = default);
    Task<IvMasterOperationResult<PoAuthorisedEditVm>> SaveAuthorisedAsync(PoAuthorisedEditVm model, bool isNew, CancellationToken cancellationToken = default);
    Task<IvMasterOperationResult<object>> SetAuthorisedActiveAsync(IReadOnlyList<IvMasterKeyToken> items, bool isActive, CancellationToken cancellationToken = default);
    Task<DeleteCheckResult> CanDeleteAuthorisedAsync(IReadOnlyList<string> codes, CancellationToken cancellationToken = default);
    Task<IvMasterOperationResult<object>> DeleteAuthorisedAsync(IReadOnlyList<IvMasterKeyToken> items, CancellationToken cancellationToken = default);

    // Purchase item (PK = Id, no IsActive)
    Task<IvMasterOperationResult<IReadOnlyList<PoPurItemListRow>>> ListPurItemsAsync(CancellationToken cancellationToken = default);
    Task<IvMasterOperationResult<IReadOnlyList<PoPurItemListRow>>> ExportPurItemsAsync(CancellationToken cancellationToken = default);
    Task<IvMasterOperationResult<PoPurItemEditVm>> GetPurItemAsync(string id, CancellationToken cancellationToken = default);
    Task<IvMasterOperationResult<PoPurItemEditVm>> SavePurItemAsync(PoPurItemEditVm model, bool isNew, CancellationToken cancellationToken = default);
    Task<DeleteCheckResult> CanDeletePurItemsAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken = default);
    Task<IvMasterOperationResult<object>> DeletePurItemsAsync(IReadOnlyList<IvMasterKeyToken> items, CancellationToken cancellationToken = default);

    // Supplier Price List / Vendor-by-Item (PK = Id, server-paged, VIEW_COST gated for UnitPrice)
    Task<IvMasterOperationResult<PoInquiryPage<PoVendorByItemListRow>>> SearchVendorByItemsAsync(
        PoVendorByItemQuery query, CancellationToken cancellationToken = default);
    Task<IvMasterOperationResult<IReadOnlyList<PoVendorByItemListRow>>> ExportVendorByItemsAsync(
        PoVendorByItemQuery? query = null, CancellationToken cancellationToken = default);
    Task<IvMasterOperationResult<PoVendorByItemEditVm>> GetVendorByItemAsync(int id, CancellationToken cancellationToken = default);
    Task<IvMasterOperationResult<PoVendorByItemEditVm>> SaveVendorByItemAsync(PoVendorByItemEditVm model, bool isNew, CancellationToken cancellationToken = default);
    Task<IvMasterOperationResult<object>> DeleteVendorByItemsAsync(IReadOnlyList<IvMasterKeyToken> items, CancellationToken cancellationToken = default);
}

public sealed class PoVendorByItemQuery
{
    public string? SearchText { get; set; }
    public string? VendorCode { get; set; }
    public string? ItemCode { get; set; }
    public string? Currency { get; set; }
    public string? Status { get; set; }
    public int Skip { get; set; }
    public int Take { get; set; } = 50;
}

public sealed class PoVendorByItemListRow
{
    public int Id { get; init; }
    public string? BranchCode { get; init; }
    public string Vendor { get; init; } = string.Empty;
    public string? VendorName { get; init; }
    public string ICode { get; init; } = string.Empty;
    public string? IDesc { get; init; }
    public string? VendorPartNo { get; init; }
    public string? Currency { get; init; }
    public decimal? UnitPrice { get; init; }
    public bool CostHidden { get; init; }
    public string? PurUom { get; init; }
    public decimal PackSize { get; init; }
    public int? LeadTime { get; init; }
    public decimal Tolerance { get; init; }
    public decimal PriceTolerance { get; init; }
    public string? Status { get; init; }
    public byte[] RowVersion { get; init; } = [];
    public DateTime? CreatedDate { get; init; }
    public string? CreatedBy { get; init; }
    public DateTime? ModifiedDate { get; init; }
    public string? ModifiedBy { get; init; }
}

public sealed class PoVendorByItemEditVm
{
    public int Id { get; set; }
    public string? BranchCode { get; set; }
    public string Vendor { get; set; } = string.Empty;
    public string? VendorName { get; set; }
    public string ICode { get; set; } = string.Empty;
    public string? IDesc { get; set; }
    public string? VendorPartNo { get; set; }
    public string? Currency { get; set; } = "MYR";
    public decimal? UnitPrice { get; set; }
    public string? PurUom { get; set; }
    public decimal PackSize { get; set; } = 1m;
    public int? LeadTime { get; set; }
    public decimal Tolerance { get; set; }
    public decimal PriceTolerance { get; set; }
    public string? Buyer { get; set; }
    public string? Status { get; set; } = "ACTIVE";
    public string? PoDesc { get; set; }
    public byte[]? RowVersion { get; set; }
    public DateTime? CreatedDate { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime? ModifiedDate { get; set; }
    public string? ModifiedBy { get; set; }
}

public sealed class PoBuyerListRow
{
    public string Code { get; init; } = string.Empty;
    public string? Name { get; init; }
    public string? Desc { get; init; }
    public bool IsActive { get; init; }
    public byte[] RowVersion { get; init; } = [];
    public DateTime? CreatedDate { get; init; }
    public string? CreatedBy { get; init; }
    public DateTime? ModifiedDate { get; init; }
    public string? ModifiedBy { get; init; }
}

public sealed class PoBuyerEditVm
{
    public string Code { get; set; } = string.Empty;
    public string? Name { get; set; }
    public string? Desc { get; set; }
    public bool IsActive { get; set; } = true;
    public byte[]? RowVersion { get; set; }
    public DateTime? CreatedDate { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime? ModifiedDate { get; set; }
    public string? ModifiedBy { get; set; }
}

public sealed class PoBuyingTermListRow
{
    public string Code { get; init; } = string.Empty;
    public string? Description { get; init; }
    public bool IsActive { get; init; }
    public byte[] RowVersion { get; init; } = [];
    public DateTime? CreatedDate { get; init; }
    public string? CreatedBy { get; init; }
    public DateTime? ModifiedDate { get; init; }
    public string? ModifiedBy { get; init; }
}

public sealed class PoBuyingTermEditVm
{
    public string Code { get; set; } = string.Empty;
    public string? Description { get; set; }
    public bool IsActive { get; set; } = true;
    public byte[]? RowVersion { get; set; }
    public DateTime? CreatedDate { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime? ModifiedDate { get; set; }
    public string? ModifiedBy { get; set; }
}

public sealed class PoCategoryListRow
{
    public string Code { get; init; } = string.Empty;
    public string? Description { get; init; }
    public bool IsActive { get; init; }
    public byte[] RowVersion { get; init; } = [];
    public DateTime? CreatedDate { get; init; }
    public string? CreatedBy { get; init; }
    public DateTime? ModifiedDate { get; init; }
    public string? ModifiedBy { get; init; }
}

public sealed class PoCategoryEditVm
{
    public string Code { get; set; } = string.Empty;
    public string? Description { get; set; }
    public bool IsActive { get; set; } = true;
    public byte[]? RowVersion { get; set; }
    public DateTime? CreatedDate { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime? ModifiedDate { get; set; }
    public string? ModifiedBy { get; set; }
}

public sealed class PoAuthorisedListRow
{
    public string Code { get; init; } = string.Empty;
    public string? Name { get; init; }
    public string? Email { get; init; }
    public string? MobileNo { get; init; }
    public bool IsActive { get; init; }
    public byte[] RowVersion { get; init; } = [];
    public DateTime? CreatedDate { get; init; }
    public string? CreatedBy { get; init; }
    public DateTime? ModifiedDate { get; init; }
    public string? ModifiedBy { get; init; }
}

public sealed class PoAuthorisedEditVm
{
    public string Code { get; set; } = string.Empty;
    public string? Name { get; set; }
    public string? Email { get; set; }
    public string? MobileNo { get; set; }
    public bool IsActive { get; set; } = true;
    public byte[]? RowVersion { get; set; }
    public DateTime? CreatedDate { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime? ModifiedDate { get; set; }
    public string? ModifiedBy { get; set; }
}

public sealed class PoPurItemListRow
{
    public int Id { get; init; }
    public string ICode { get; init; } = string.Empty;
    public string? IDesc { get; init; }
    public string? Category { get; init; }
    public string? Vendor { get; init; }
    public string? VendName { get; init; }
    public string? Currency { get; init; }
    public decimal? UnitPrice { get; init; }
    public decimal Moq { get; init; }
    public string? Status { get; init; }
    public byte[] RowVersion { get; init; } = [];
    public DateTime? CreatedDate { get; init; }
    public string? CreatedBy { get; init; }
    public DateTime? ModifiedDate { get; init; }
    public string? ModifiedBy { get; init; }
}

public sealed class PoPurItemEditVm
{
    public int Id { get; set; }
    public string ICode { get; set; } = string.Empty;
    public string? IDesc { get; set; }
    public string? Category { get; set; }
    public string? SubCategory { get; set; }
    public string? Dept { get; set; }
    public decimal PurQty { get; set; }
    public string? PurUom { get; set; }
    public string Vendor { get; set; } = string.Empty;
    public string? VendName { get; set; }
    public string? VendorPartNo { get; set; }
    public string? Currency { get; set; }
    public decimal? UnitPrice { get; set; }
    public decimal Moq { get; set; }
    public int? LeadTime { get; set; }
    public string? Status { get; set; }
    public string? Remarks { get; set; }
    public string? PurchaseGlCode { get; set; }
    public byte[]? RowVersion { get; set; }
    public DateTime? CreatedDate { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime? ModifiedDate { get; set; }
    public string? ModifiedBy { get; set; }
}
