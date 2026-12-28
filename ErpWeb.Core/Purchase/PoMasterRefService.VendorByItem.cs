using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Purchase;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Purchase;

public sealed partial class PoMasterRefService
{
    public async Task<IvMasterOperationResult<PoInquiryPage<PoVendorByItemListRow>>> SearchVendorByItemsAsync(
        PoVendorByItemQuery query,
        CancellationToken cancellationToken = default)
    {
        var ctx = await RequireCompanyScopeAsync(MenuCodes.PurchaseVendorByItem, PermissionCodes.Access, cancellationToken);
        if (ctx.ErrorCode is not null)
        {
            return IvMasterOperationResult<PoInquiryPage<PoVendorByItemListRow>>.Fail(
                ctx.ErrorCode.Value, ctx.Error ?? MessageFor(ctx.ErrorCode.Value));
        }

        var canViewCost = await _accessRights.CanAsync(
            MenuCodes.PurchaseVendorByItem, PermissionCodes.ViewCost, cancellationToken);

        var prepared = query ?? new PoVendorByItemQuery();
        var skip = Math.Max(0, prepared.Skip);
        var take = Math.Clamp(prepared.Take <= 0 ? 50 : prepared.Take, 1, MaxExportRows);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var filtered = BuildVendorByItemQuery(db, ctx.CompanyCode!, prepared);

        var total = await filtered.CountAsync(cancellationToken);
        var rows = await ProjectVendorByItemsAsync(filtered, skip, take, canViewCost, cancellationToken);

        return IvMasterOperationResult<PoInquiryPage<PoVendorByItemListRow>>.Ok(
            new PoInquiryPage<PoVendorByItemListRow>
            {
                Rows = rows,
                TotalCount = total
            });
    }

    public async Task<IvMasterOperationResult<IReadOnlyList<PoVendorByItemListRow>>> ExportVendorByItemsAsync(
        PoVendorByItemQuery? query = null,
        CancellationToken cancellationToken = default)
    {
        var ctx = await RequireCompanyScopeAsync(MenuCodes.PurchaseVendorByItem, PermissionCodes.Export, cancellationToken);
        if (ctx.ErrorCode is not null)
        {
            return FailList<PoVendorByItemListRow>(ctx.ErrorCode.Value, ctx.Error);
        }

        var canViewCost = await _accessRights.CanAsync(
            MenuCodes.PurchaseVendorByItem, PermissionCodes.ViewCost, cancellationToken);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var filtered = BuildVendorByItemQuery(db, ctx.CompanyCode!, query ?? new PoVendorByItemQuery());
        var rows = await ProjectVendorByItemsAsync(filtered, 0, MaxExportRows + 1, canViewCost, cancellationToken);
        return IvMasterOperationResult<IReadOnlyList<PoVendorByItemListRow>>.Ok(rows);
    }

    public async Task<IvMasterOperationResult<PoVendorByItemEditVm>> GetVendorByItemAsync(
        int id,
        CancellationToken cancellationToken = default)
    {
        var ctx = await RequireCompanyScopeAsync(MenuCodes.PurchaseVendorByItem, PermissionCodes.Access, cancellationToken);
        if (ctx.ErrorCode is not null)
        {
            return FailVm<PoVendorByItemEditVm>(ctx.ErrorCode.Value, ctx.Error);
        }

        if (id <= 0)
        {
            return FailVm<PoVendorByItemEditVm>(IvMasterErrorCode.Validation, "Record id is required.", "Id");
        }

        var canViewCost = await _accessRights.CanAsync(
            MenuCodes.PurchaseVendorByItem, PermissionCodes.ViewCost, cancellationToken);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var entity = await db.PoVendorByItems.AsNoTracking()
            .FirstOrDefaultAsync(x => x.CompanyCode == ctx.CompanyCode && x.Id == id, cancellationToken);
        if (entity is null)
        {
            return FailVm<PoVendorByItemEditVm>(IvMasterErrorCode.NotFound, "Supplier price record not found.");
        }

        string? vendorName = null;
        if (!string.IsNullOrWhiteSpace(entity.Vendor))
        {
            vendorName = await db.PoSuppliers.AsNoTracking()
                .Where(s => s.CompanyCode == ctx.CompanyCode && s.SuppCode == entity.Vendor)
                .Select(s => s.SuppName)
                .FirstOrDefaultAsync(cancellationToken);
        }

        return IvMasterOperationResult<PoVendorByItemEditVm>.Ok(MapVendorByItemVm(entity, vendorName, canViewCost));
    }

    public async Task<IvMasterOperationResult<PoVendorByItemEditVm>> SaveVendorByItemAsync(
        PoVendorByItemEditVm model,
        bool isNew,
        CancellationToken cancellationToken = default)
    {
        if (model is null)
        {
            return FailVm<PoVendorByItemEditVm>(IvMasterErrorCode.Validation, "Save request is required.");
        }

        var permission = isNew ? PermissionCodes.Add : PermissionCodes.Edit;
        var ctx = await RequireCompanyScopeAsync(MenuCodes.PurchaseVendorByItem, permission, cancellationToken);
        if (ctx.ErrorCode is not null)
        {
            return FailVm<PoVendorByItemEditVm>(ctx.ErrorCode.Value, ctx.Error);
        }

        var errors = ValidateVendorByItem(model);
        if (!isNew && model.RowVersion is not { Length: > 0 })
        {
            return FailVm<PoVendorByItemEditVm>(
                IvMasterErrorCode.Concurrency, "Concurrency token is missing. Reload and try again.");
        }

        if (errors.Count > 0)
        {
            return IvMasterOperationResult<PoVendorByItemEditVm>.Fail(
                IvMasterErrorCode.Validation, "Validation failed.", errors);
        }

        var scope = _tenant.TryWriteScope();
        if (scope is null)
        {
            return FailVm<PoVendorByItemEditVm>(
                IvMasterErrorCode.InvalidScope, "Invalid company, branch, or location context.");
        }

        var canViewCost = await _accessRights.CanAsync(
            MenuCodes.PurchaseVendorByItem, PermissionCodes.ViewCost, cancellationToken);

        var vendor = (model.Vendor ?? string.Empty).Trim();
        var iCode = (model.ICode ?? string.Empty).Trim();
        var purUom = Null(model.PurUom);
        var branch = Null(model.BranchCode);
        model.Vendor = vendor;
        model.ICode = iCode;
        model.PurUom = purUom;
        model.BranchCode = branch;

        var now = _dates.Now;
        var user = Truncate(scope.UserId, 20);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        try
        {
            var dupQuery = db.PoVendorByItems.Where(x =>
                x.CompanyCode == scope.CompanyCode
                && x.Vendor == vendor
                && x.ICode == iCode
                && (x.BranchCode ?? string.Empty) == (branch ?? string.Empty)
                && (x.PurUom ?? string.Empty) == (purUom ?? string.Empty));
            if (!isNew)
            {
                dupQuery = dupQuery.Where(x => x.Id != model.Id);
            }

            if (await dupQuery.AnyAsync(cancellationToken))
            {
                var dupMsg = $"Supplier price already exists for supplier '{vendor}', item '{iCode}', UOM '{purUom ?? "ANY"}', and branch '{branch ?? "ALL"}'.";
                return IvMasterOperationResult<PoVendorByItemEditVm>.Fail(
                    IvMasterErrorCode.DuplicateKey,
                    dupMsg,
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["ICode"] = dupMsg
                    });
            }

            if (isNew)
            {
                var entity = new PoVendorByItem
                {
                    CompanyCode = scope.CompanyCode!,
                    BranchCode = branch,
                    LocationCode = scope.LocationCode,
                    CreatedDate = now,
                    CreatedBy = user
                };
                ApplyVendorByItem(entity, model, now, user, canViewCost, isNew: true);
                EnsureSqliteRowVersion(db, entity);
                db.PoVendorByItems.Add(entity);
                await db.SaveChangesAsync(cancellationToken);
                return IvMasterOperationResult<PoVendorByItemEditVm>.Ok(MapVendorByItemVm(entity, model.VendorName, canViewCost));
            }

            var tracked = await db.PoVendorByItems.FirstOrDefaultAsync(
                x => x.CompanyCode == scope.CompanyCode && x.Id == model.Id, cancellationToken);
            if (tracked is null)
            {
                return FailVm<PoVendorByItemEditVm>(IvMasterErrorCode.NotFound, "Supplier price record not found.");
            }

            if (!RowVersionsEqual(tracked.RowVersion, model.RowVersion))
            {
                return FailVm<PoVendorByItemEditVm>(
                    IvMasterErrorCode.Concurrency, "This record was modified by another user.");
            }

            db.Entry(tracked).Property(nameof(PoVendorByItem.RowVersion)).OriginalValue = model.RowVersion!;
            ApplyVendorByItem(tracked, model, now, user, canViewCost, isNew: false);
            await db.SaveChangesAsync(cancellationToken);
            return IvMasterOperationResult<PoVendorByItemEditVm>.Ok(MapVendorByItemVm(tracked, model.VendorName, canViewCost));
        }
        catch (DbUpdateConcurrencyException)
        {
            return FailVm<PoVendorByItemEditVm>(
                IvMasterErrorCode.Concurrency, "This record was modified by another user.");
        }
    }

    public async Task<IvMasterOperationResult<object>> DeleteVendorByItemsAsync(
        IReadOnlyList<IvMasterKeyToken> items,
        CancellationToken cancellationToken = default)
    {
        var ctx = await RequireCompanyScopeAsync(MenuCodes.PurchaseVendorByItem, PermissionCodes.Delete, cancellationToken);
        if (ctx.ErrorCode is not null)
        {
            return FailObj(ctx.ErrorCode.Value, ctx.Error);
        }

        if (items is null || items.Count == 0)
        {
            return FailObj(IvMasterErrorCode.Validation, "No records selected.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            foreach (var item in items)
            {
                if (!int.TryParse(NormalizeCode(item.Code), out var key))
                {
                    continue;
                }

                var entity = await db.PoVendorByItems.FirstOrDefaultAsync(
                    x => x.CompanyCode == ctx.CompanyCode && x.Id == key, cancellationToken);
                if (entity is null || !RowVersionsEqual(entity.RowVersion, item.RowVersion))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return FailObj(
                        IvMasterErrorCode.Concurrency, "One or more records changed. Refresh and try again.");
                }

                db.Entry(entity).Property(nameof(PoVendorByItem.RowVersion)).OriginalValue = item.RowVersion;
                db.PoVendorByItems.Remove(entity);
            }

            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return IvMasterOperationResult<object>.Ok();
        }
        catch (DbUpdateConcurrencyException)
        {
            await tx.RollbackAsync(cancellationToken);
            return FailObj(IvMasterErrorCode.Concurrency, "One or more records changed. Refresh and try again.");
        }
    }

    private static IQueryable<VendorByItemJoined> BuildVendorByItemQuery(
        AppDbContext db,
        string companyCode,
        PoVendorByItemQuery query)
    {
        var joined =
            from v in db.PoVendorByItems.AsNoTracking()
            where v.CompanyCode == companyCode
            join s in db.PoSuppliers.AsNoTracking().Where(x => x.CompanyCode == companyCode)
                on v.Vendor equals s.SuppCode into sg
            from supp in sg.DefaultIfEmpty()
            select new VendorByItemJoined { Row = v, VendorName = supp != null ? supp.SuppName : null };

        var vendor = Null(query.VendorCode);
        if (vendor is not null)
        {
            joined = joined.Where(x => x.Row.Vendor == vendor);
        }

        var item = Null(query.ItemCode);
        if (item is not null)
        {
            joined = joined.Where(x => x.Row.ICode == item);
        }

        var currency = Null(query.Currency);
        if (currency is not null)
        {
            joined = joined.Where(x => x.Row.Currency == currency);
        }

        var status = Null(query.Status);
        if (status is not null)
        {
            joined = joined.Where(x => x.Row.Status == status);
        }

        var search = Null(query.SearchText);
        if (search is not null)
        {
            joined = joined.Where(x =>
                (x.Row.Vendor != null && x.Row.Vendor.Contains(search))
                || (x.VendorName != null && x.VendorName.Contains(search))
                || (x.Row.ICode != null && x.Row.ICode.Contains(search))
                || (x.Row.IDesc != null && x.Row.IDesc.Contains(search))
                || (x.Row.VendorPartNo != null && x.Row.VendorPartNo.Contains(search)));
        }

        return joined;
    }

    private static async Task<IReadOnlyList<PoVendorByItemListRow>> ProjectVendorByItemsAsync(
        IQueryable<VendorByItemJoined> query,
        int skip,
        int take,
        bool canViewCost,
        CancellationToken cancellationToken)
    {
        var raw = await query
            .OrderBy(x => x.Row.ICode)
            .ThenBy(x => x.Row.Vendor)
            .ThenBy(x => x.Row.BranchCode)
            .Skip(skip)
            .Take(take)
            .ToListAsync(cancellationToken);

        return raw.Select(x => new PoVendorByItemListRow
        {
            Id = x.Row.Id,
            BranchCode = x.Row.BranchCode,
            Vendor = x.Row.Vendor ?? string.Empty,
            VendorName = x.VendorName,
            ICode = x.Row.ICode ?? string.Empty,
            IDesc = x.Row.IDesc,
            VendorPartNo = x.Row.VendorPartNo,
            Currency = x.Row.Currency,
            UnitPrice = canViewCost ? x.Row.UnitPrice : null,
            CostHidden = !canViewCost,
            PurUom = x.Row.PurUom,
            PackSize = x.Row.PackSize,
            LeadTime = x.Row.LeadTime,
            Tolerance = x.Row.Tolerance,
            PriceTolerance = x.Row.PriceTolerance,
            Status = x.Row.Status ?? "ACTIVE",
            RowVersion = x.Row.RowVersion,
            CreatedDate = x.Row.CreatedDate,
            CreatedBy = x.Row.CreatedBy,
            ModifiedDate = x.Row.ModifiedDate,
            ModifiedBy = x.Row.ModifiedBy
        }).ToList();
    }

    private static PoVendorByItemEditVm MapVendorByItemVm(
        PoVendorByItem e,
        string? vendorName,
        bool canViewCost) => new()
    {
        Id = e.Id,
        BranchCode = e.BranchCode,
        Vendor = e.Vendor ?? string.Empty,
        VendorName = vendorName,
        ICode = e.ICode ?? string.Empty,
        IDesc = e.IDesc,
        VendorPartNo = e.VendorPartNo,
        Currency = e.Currency,
        UnitPrice = canViewCost ? e.UnitPrice : null,
        PurUom = e.PurUom,
        PackSize = e.PackSize <= 0m ? 1m : e.PackSize,
        LeadTime = e.LeadTime,
        Tolerance = e.Tolerance,
        PriceTolerance = e.PriceTolerance,
        Buyer = e.Buyer,
        Status = string.IsNullOrWhiteSpace(e.Status) ? "ACTIVE" : e.Status,
        PoDesc = e.PoDesc,
        RowVersion = e.RowVersion,
        CreatedDate = e.CreatedDate,
        CreatedBy = e.CreatedBy,
        ModifiedDate = e.ModifiedDate,
        ModifiedBy = e.ModifiedBy
    };

    private static void ApplyVendorByItem(
        PoVendorByItem e,
        PoVendorByItemEditVm v,
        DateTime now,
        string user,
        bool canViewCost,
        bool isNew)
    {
        e.BranchCode = Null(v.BranchCode);
        e.Vendor = v.Vendor;
        e.ICode = v.ICode;
        e.IDesc = Null(v.IDesc);
        e.VendorPartNo = Null(v.VendorPartNo);
        e.Currency = Null(v.Currency)?.ToUpperInvariant();
        if (canViewCost)
        {
            e.UnitPrice = v.UnitPrice;
        }
        else if (isNew)
        {
            e.UnitPrice = null;
        }

        e.PurUom = Null(v.PurUom)?.ToUpperInvariant();
        e.PackSize = v.PackSize <= 0m ? 1m : v.PackSize;
        e.LeadTime = v.LeadTime;
        e.Tolerance = v.Tolerance;
        e.PriceTolerance = v.PriceTolerance;
        e.Buyer = Null(v.Buyer);
        e.Status = Null(v.Status)?.ToUpperInvariant() ?? "ACTIVE";
        e.PoDesc = Null(v.PoDesc);
        e.ModifiedDate = now;
        e.ModifiedBy = user;
    }

    private static Dictionary<string, string> ValidateVendorByItem(PoVendorByItemEditVm v)
    {
        var errors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var vendor = (v.Vendor ?? string.Empty).Trim();
        if (vendor.Length == 0)
        {
            errors["Vendor"] = "Supplier is required.";
        }
        else if (vendor.Length > 60)
        {
            errors["Vendor"] = "Supplier must be at most 60 characters.";
        }

        var iCode = (v.ICode ?? string.Empty).Trim();
        if (iCode.Length == 0)
        {
            errors["ICode"] = "Item code is required.";
        }
        else if (iCode.Length > 30)
        {
            errors["ICode"] = "Item code must be at most 30 characters.";
        }

        ValidateOptionalLength(errors, "BranchCode", v.BranchCode, 10);
        ValidateOptionalLength(errors, "IDesc", v.IDesc, 200);
        ValidateOptionalLength(errors, "VendorPartNo", v.VendorPartNo, 50);
        ValidateOptionalLength(errors, "Currency", v.Currency, 20);
        ValidateOptionalLength(errors, "PurUom", v.PurUom, 10);
        ValidateOptionalLength(errors, "Buyer", v.Buyer, 20);
        ValidateOptionalLength(errors, "Status", v.Status, 20);
        ValidateOptionalLength(errors, "PoDesc", v.PoDesc, 200);

        if (v.UnitPrice is < 0m)
        {
            errors["UnitPrice"] = "Agreed unit price cannot be negative.";
        }

        if (v.PackSize <= 0m)
        {
            errors["PackSize"] = "Pack size must be greater than zero.";
        }

        if (v.LeadTime is < 0)
        {
            errors["LeadTime"] = "Lead time cannot be negative.";
        }

        if (v.Tolerance < 0m || v.Tolerance > 100m)
        {
            errors["Tolerance"] = "Qty tolerance % must be between 0 and 100.";
        }

        if (v.PriceTolerance < 0m || v.PriceTolerance > 100m)
        {
            errors["PriceTolerance"] = "Price tolerance % must be between 0 and 100.";
        }

        return errors;
    }

    private sealed class VendorByItemJoined
    {
        public PoVendorByItem Row { get; init; } = null!;
        public string? VendorName { get; init; }
    }
}
