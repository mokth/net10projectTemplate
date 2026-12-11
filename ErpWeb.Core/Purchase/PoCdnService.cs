using ErpWeb.Core.Admin;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Services;
using ErpWeb.Core.StockLedger;
using ErpWeb.Core.Transactions;
using ErpWeb.Core.StockLedger.Costing;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Purchase;
using ErpWeb.Model.Entities.StockLedger;
using ErpWeb.Model.Repositories.Inventory;
using ErpWeb.Model.Repositories.Purchase;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace ErpWeb.Core.Purchase;

/// <summary>
/// Purchase Credit / Debit Notes. Financial supplier adjustment; the physical return is delegated
/// to the existing Vendor Return posting, which already maintains PO ReturnQty / FinClosed.
/// </summary>
public sealed partial class PoCdnService : IPoCdnService
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IInventoryTenantContext _tenant;
    private readonly IAccessRightService _accessRights;
    private readonly IDocumentNumberingService _documentNumbers;
    private readonly IRunningNumberService _runningNumbers;
    private readonly ICurrentDateService _dates;
    private readonly IPoCdnRepository _cdns;
    private readonly IPoInvoiceRepository _invoices;
    private readonly IIvStockPostingRepository _postingRepo;
    private readonly IIvStockMasterRepository _stockMasters;
    private readonly IIvStockCommonRepository _common;
    private readonly IIvInventoryPostingService _posting;
    private readonly ILogger<PoCdnService> _logger;
    private readonly ICompanyCurrencyRateResolver _currencyRates;
    private readonly IStockPostingCoordinator? _stockCoordinator;
    private readonly IPurchaseCostPostingCommandFactory? _costPostingCommands;
    private readonly IPurchaseCostAdjustmentPostingService? _costAdjustments;
    private readonly IPurchaseCdnCostAdjustmentService? _cdnCostAdjustments;
    private readonly IStockCostMethodResolver _costMethods;
    private readonly IBranchStockTransactionLock? _branchStockLock;
    private readonly bool _openPeriodBackdatedReplayEnabled;

    /// <summary>Test-only: invoked after the VR stock-out succeeds, before the CN is marked POSTED.</summary>
    internal Action? TestHookAfterStockOut { get; set; }

    /// <summary>Test-only: invoked after the VR stock-out rollback succeeds, before the CN is NEW.</summary>
    internal Action? TestHookAfterStockRollback { get; set; }

    internal Action? TestHookAfterLegacyCostingCheck { get; set; }

    public PoCdnService(
        IDbContextFactory<AppDbContext> dbFactory,
        IInventoryTenantContext tenant,
        IAccessRightService accessRights,
        IDocumentNumberingService documentNumbers,
        IRunningNumberService runningNumbers,
        ICurrentDateService dates,
        IPoCdnRepository cdns,
        IPoInvoiceRepository invoices,
        IIvStockPostingRepository postingRepo,
        IIvStockMasterRepository stockMasters,
        IIvStockCommonRepository common,
        IIvInventoryPostingService posting,
        ILogger<PoCdnService> logger,
        ICompanyCurrencyRateResolver? currencyRates = null,
        IStockPostingCoordinator? stockCoordinator = null,
        IPurchaseCostPostingCommandFactory? costPostingCommands = null,
        IPurchaseCostAdjustmentPostingService? costAdjustments = null,
        IPurchaseCdnCostAdjustmentService? cdnCostAdjustments = null,
        IStockCostMethodResolver? costMethods = null,
        IBranchStockTransactionLock? branchStockLock = null,
        IConfiguration? configuration = null)
    {
        _dbFactory = dbFactory;
        _tenant = tenant;
        _accessRights = accessRights;
        _documentNumbers = documentNumbers;
        _runningNumbers = runningNumbers;
        _dates = dates;
        _cdns = cdns;
        _invoices = invoices;
        _postingRepo = postingRepo;
        _stockMasters = stockMasters;
        _common = common;
        _posting = posting;
        _logger = logger;
        _currencyRates = currencyRates ?? new CompanyCurrencyRateResolver();
        _stockCoordinator = stockCoordinator;
        _costPostingCommands = costPostingCommands;
        _costAdjustments = costAdjustments;
        _cdnCostAdjustments = cdnCostAdjustments;
        _costMethods = costMethods ?? new StockCostMethodResolver();
        _branchStockLock = branchStockLock;
        _openPeriodBackdatedReplayEnabled = configuration?.GetValue<bool>("OpenPeriodBackdatedReplayEnabled") == true;
    }

    // ─────────────────────────── Context helpers ───────────────────────────

    private sealed record UserContext(string? CompanyCode, string? BranchCode, string? LocationCode, string? UserId, string? Error)
    {
        public static UserContext Fail(string error) => new(null, null, null, null, error);
    }

    private UserContext ValidateUserContext()
    {
        var scope = _tenant.TryBranchScope();
        return scope is null
            ? UserContext.Fail("Invalid company or branch context.")
            : new UserContext(scope.CompanyCode, scope.BranchCode, scope.LocationCode, scope.UserId, null);
    }

    private UserContext ValidateWriteContext()
    {
        var scope = _tenant.TryWriteScope();
        return scope is null
            ? UserContext.Fail("Write context is required.")
            : new UserContext(scope.CompanyCode, scope.BranchCode, scope.LocationCode, scope.UserId, null);
    }

    private static string MenuCodeFor(string? type) =>
        PoCdnCalc.NormalizeType(type) == PoCdnTypes.DebitNote
            ? MenuCodes.PurchaseDebitNote
            : MenuCodes.PurchaseCreditNote;

    public Task<bool> CanAsync(string type, string permissionCode, CancellationToken cancellationToken = default) =>
        _accessRights.CanAsync(MenuCodeFor(type), permissionCode, cancellationToken);

    private static string Truncate(string? value, int max)
    {
        var v = (value ?? string.Empty).Trim();
        return v.Length <= max ? v : v[..max];
    }

    private static string? TruncateOptional(string? value, int max)
    {
        var v = (value ?? string.Empty).Trim();
        if (v.Length == 0)
        {
            return null;
        }

        return v.Length <= max ? v : v[..max];
    }

    private static bool RowVersionsEqual(byte[]? a, byte[]? b) =>
        a is not null && b is not null && a.AsSpan().SequenceEqual(b);

    private static void TouchRowVersion(AppDbContext db, PoCdn cdn) =>
        db.Entry(cdn).Property(x => x.RowVersion).OriginalValue = cdn.RowVersion;

    /// <summary>C40: the single authoritative POST gate. The approval phase extends this, not replaces it.</summary>
    private static string? CanPost(PoCdn cdn)
    {
        if (cdn.DeletedAtUtc is not null)
            return TransactionLifecycleGuard.ArchivedError(cdn.DeletedAtUtc, "This document");

        if (!string.Equals(cdn.Status, PoCdnStatuses.New, StringComparison.OrdinalIgnoreCase))
        {
            return "Only NEW documents can be posted.";
        }

        return null;
    }

    // ─────────────────────────── Lookups ───────────────────────────

    public async Task<PoCdnOperationResult> GetLookupsAsync(
        string type,
        CancellationToken cancellationToken = default)
    {
        var context = ValidateUserContext();
        if (context.Error is not null)
        {
            return PoCdnOperationResult.Fail(context.Error);
        }

        if (!await CanAsync(type, PermissionCodes.Access, cancellationToken))
        {
            return PoCdnOperationResult.Fail("Not authorized.", PoCdnErrorKind.Authorization);
        }

        // Stock items and vendors are intentionally not preloaded —
        // IvStockMasterPicker / PoSupplierPicker resolve them on demand.
        var warehouseRows = await _common.ListActiveWarehousesAsync(
            context.CompanyCode!, context.BranchCode!, cancellationToken);
        var warehouses = warehouseRows.Select(x => new IvWarehouseLookupRow
        {
            WarehouseCode = x.WarehouseCode,
            WarehouseDesc = x.WarehouseDesc
        }).ToList();

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var taxGroups = await db.SaTaxGroups.AsNoTracking()
            .Where(x => x.CompanyCode == context.CompanyCode)
            .OrderBy(x => x.TaxGrCode)
            .Select(x => new PoCdnTaxGroupLookupRow
            {
                TaxGrCode = x.TaxGrCode,
                TaxGrDesc = x.TaxGrDesc,
                Percentage = x.Percentage
            })
            .ToListAsync(cancellationToken);

        var payCodes = await db.SaPaymentTerms.AsNoTracking()
            .Where(x => x.CompanyCode == context.CompanyCode && x.IsActive != false)
            .OrderBy(x => x.PayCode)
            .Select(x => new IvCodeLookupRow { Code = x.PayCode, Desc = x.PayDesc })
            .ToListAsync(cancellationToken);

        // Department / Project masters — company + branch scoped, active only.
        var departments = await db.MsDepts.AsNoTracking()
            .Where(x => x.CompanyCode == context.CompanyCode
                && x.BranchCode == context.BranchCode
                && x.IsActive)
            .OrderBy(x => x.DeptCode)
            .Select(x => new IvCodeLookupRow { Code = x.DeptCode, Desc = x.DeptName })
            .ToListAsync(cancellationToken);

        var projects = await db.MsProjects.AsNoTracking()
            .Where(x => x.CompanyCode == context.CompanyCode
                && x.BranchCode == context.BranchCode
                && x.Status == MsProjectStatus.Active)
            .OrderBy(x => x.ProjCode)
            .Select(x => new IvCodeLookupRow { Code = x.ProjCode, Desc = x.ProjName })
            .ToListAsync(cancellationToken);

        var canInternalAdjustment = await CanAsync(
            type, PermissionCodes.InternalAdjustment, cancellationToken);

        var reasonCodes = PoCdnCalc.ReasonsFor(type)
            .Select(r => new PoCdnReasonCodeOption
            {
                Code = r.Code,
                InventoryCapable = r.InventoryCapable,
                RequiresPo = r.RequiresPo,
                RequiresInvoice = r.RequiresInvoice,
                InternalAdjustment = r.InternalAdjustment,
                AllowedForUser = !r.InternalAdjustment || canInternalAdjustment
            })
            .ToList();

        return PoCdnOperationResult.OkLookups(
            [], warehouses, [], taxGroups, payCodes, departments, projects, reasonCodes);
    }

    public async Task<PoCdnOperationResult> GetVendorDefaultsAsync(
        string vendorCode,
        DateTime docDate,
        CancellationToken cancellationToken = default)
    {
        var context = ValidateUserContext();
        if (context.Error is not null)
        {
            return PoCdnOperationResult.Fail(context.Error);
        }

        var vendor = (vendorCode ?? string.Empty).Trim();
        if (vendor.Length == 0)
        {
            return PoCdnOperationResult.FailValidation("Vendor is required.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var row = await db.PoSuppliers.AsNoTracking().FirstOrDefaultAsync(
            x => x.CompanyCode == context.CompanyCode && x.SuppCode == vendor,
            cancellationToken);

        if (row is null)
        {
            return PoCdnOperationResult.Fail($"Vendor {vendor} was not found.", PoCdnErrorKind.NotFound);
        }

        var currency = string.IsNullOrWhiteSpace(row.Currency) ? "MYR" : row.Currency!.Trim();
        var (rateError, rate) = await ResolveCurrRateCoreAsync(
            db, context.CompanyCode!, currency, docDate, cancellationToken);

        // C13/C15: save-time gate. Suspended vendors block new documents; inactive vendors too.
        var blocked = !row.IsActive
            ? $"Vendor {row.SuppCode} is inactive. New CN/DN cannot be saved."
            : row.Suspend == true
                ? $"Vendor {row.SuppCode} is suspended. New CN/DN cannot be saved."
                : null;

        return PoCdnOperationResult.OkDefaults(new PoCdnVendorDefaults
        {
            VendorCode = row.SuppCode,
            VendorName = row.SuppName,
            Currency = currency,
            CurrRate = rate,
            CurrRateValid = rateError is null,
            PayCode = row.PayCode,
            TaxGrCode = row.TaxGrCode,
            IsActive = row.IsActive,
            Suspended = row.Suspend == true,
            BlockedForSave = blocked is not null,
            BlockedMessage = blocked,
            InvAddress1 = row.Address1,
            InvAddress2 = row.Address2,
            InvAddress3 = row.Address3,
            InvAddress4 = row.Address4,
            City = row.City,
            State = row.State,
            PostalCode = row.PostalCode,
            Country = row.Country,
            Tel = row.Tel,
            Fax = row.Fax
        });
    }

    public async Task<PoCdnOperationResult> ResolveCurrencyRateAsync(
        string currency,
        DateTime docDate,
        CancellationToken cancellationToken = default)
    {
        var context = ValidateUserContext();
        if (context.Error is not null)
            return PoCdnOperationResult.FailRate(context.Error);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var (error, rate) = await ResolveCurrRateCoreAsync(
            db, context.CompanyCode!, currency, docDate, cancellationToken);
        return error is null
            ? PoCdnOperationResult.OkRate(rate, true)
            : PoCdnOperationResult.FailRate(error);
    }

    /// <summary>
    /// C18/C26: fail-closed. Home currency without a row resolves to 1; a foreign currency needs a
    /// SaCurrRate window covering <paramref name="docDate"/> and a rate other than 1. Deliberately
    /// not PoInvoiceService.ResolveCurrRateAsync, which silently returns 1m.
    /// </summary>
    private async Task<(string? Error, decimal Rate)> ResolveCurrRateCoreAsync(
        AppDbContext db,
        string companyCode,
        string? currency,
        DateTime docDate,
        CancellationToken cancellationToken)
    {
        var result = await _currencyRates.ResolveAsync(
            db, companyCode, currency ?? string.Empty, docDate, cancellationToken);
        return result.Succeeded
            ? (null, result.Rate)
            : (result.Error, 0m);
    }

    // ─────────────────────────── Search / get ───────────────────────────

    public async Task<PoCdnOperationResult> SearchAsync(
        PoCdnListQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        var context = ValidateUserContext();
        if (context.Error is not null)
        {
            return PoCdnOperationResult.Fail(context.Error);
        }

        var docType = PoCdnCalc.NormalizeType(query.Type);
        if (!PoCdnCalc.IsValidType(docType))
        {
            return PoCdnOperationResult.FailValidation("Type must be CN or DN.");
        }

        if (!await CanAsync(docType, PermissionCodes.Access, cancellationToken))
        {
            return PoCdnOperationResult.Fail("Not authorized.", PoCdnErrorKind.Authorization);
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var (rows, total) = await _cdns.SearchPagedAsync(
            db, context.CompanyCode!, context.BranchCode!,
            new PoCdnSearchArgs(
                docType, query.SearchText, query.Status, query.DateFrom, query.DateTo,
                query.SortField, query.SortDescending, query.Skip, query.Take),
            cancellationToken);

        // Line counts in one grouped query rather than N+1.
        var docNos = rows.Select(x => x.DocNo).ToList();
        var lineCounts = await db.PoCdnDetails.AsNoTracking()
            .Where(d => d.CompanyCode == context.CompanyCode
                        && d.BranchCode == context.BranchCode
                        && docNos.Contains(d.DocNo))
            .GroupBy(d => d.DocNo)
            .Select(g => new { DocNo = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.DocNo, x => x.Count, cancellationToken);

        return PoCdnOperationResult.OkList(new PoCdnListPage
        {
            TotalCount = total,
            Rows = rows.Select(x => new PoCdnListRow
            {
                DocNo = x.DocNo,
                DocDate = x.DocDate,
                Status = x.Status,
                Type = x.Type,
                VendorCode = x.VendorCode,
                VendorName = x.VendorName,
                InvNo = x.InvNo,
                SupplierDocNo = x.SupplierDocNo,
                SupplierDocDate = x.SupplierDocDate,
                ReasonCode = x.ReasonCode,
                ReturnStock = x.ReturnStock,
                TotAmnt = x.TotAmnt,
                LineCount = lineCounts.TryGetValue(x.DocNo, out var c) ? c : 0,
                CreatedDate = x.CreatedDate,
                CreatedBy = x.CreatedBy,
                ModifiedDate = x.ModifiedDate,
                ModifiedBy = x.ModifiedBy,
                RowVersion = x.RowVersion
            }).ToList()
        });
    }

    public async Task<PoCdnOperationResult> GetAsync(
        string docNo,
        CancellationToken cancellationToken = default)
    {
        var context = ValidateUserContext();
        if (context.Error is not null)
        {
            return PoCdnOperationResult.Fail(context.Error);
        }

        var no = (docNo ?? string.Empty).Trim();
        if (no.Length == 0)
        {
            return PoCdnOperationResult.FailValidation("Document number is required.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var cdn = await _cdns.GetWithDetailsAsync(db, context.CompanyCode!, context.BranchCode!, no, cancellationToken);
        if (cdn is null)
        {
            return PoCdnOperationResult.Fail($"Document {no} was not found.", PoCdnErrorKind.NotFound);
        }

        if (!await CanAsync(cdn.Type, PermissionCodes.Access, cancellationToken))
        {
            return PoCdnOperationResult.Fail("Not authorized.", PoCdnErrorKind.Authorization);
        }

        return PoCdnOperationResult.OkDocument(MapDocument(cdn));
    }

    private static PoCdnDocument MapDocument(PoCdn cdn) => new()
    {
        DocNo = cdn.DocNo,
        DocDate = cdn.DocDate,
        Status = cdn.Status,
        Type = cdn.Type,
        InvNo = cdn.InvNo,
        ReturnStock = cdn.ReturnStock,
        VrBatchNo = cdn.VrBatchNo,
        VendorCode = cdn.VendorCode,
        VendorName = cdn.VendorName,
        Prefix = cdn.Prefix,
        Currency = cdn.Currency,
        CurrRate = cdn.CurrRate,
        PayCode = cdn.PayCode,
        TaxGrCode = cdn.TaxGrCode,
        ReasonCode = cdn.ReasonCode,
        SupplierDocNo = cdn.SupplierDocNo,
        SupplierDocDate = cdn.SupplierDocDate,
        BuyerCode = cdn.BuyerCode,
        Dept = cdn.Dept,
        ProjId = cdn.ProjId,
        Remarks = cdn.Remarks,
        RefNo = cdn.RefNo,
        ExternalDocNo = cdn.ExternalDocNo,
        InvAddress1 = cdn.InvAddress1,
        InvAddress2 = cdn.InvAddress2,
        InvAddress3 = cdn.InvAddress3,
        InvAddress4 = cdn.InvAddress4,
        InvCity = cdn.City,
        InvState = cdn.State,
        InvPostalCode = cdn.PostalCode,
        InvCountry = cdn.Country,
        InvTel = cdn.Tel,
        InvFax = cdn.Fax,
        GrossAmnt = cdn.GrossAmnt,
        Taxes = cdn.Taxes,
        TotAmnt = cdn.TotAmnt,
        PostedDate = cdn.PostedDate,
        PostedBy = cdn.PostedBy,
        RollbackDate = cdn.RollbackDate,
        RollbackBy = cdn.RollbackBy,
        RowVersion = cdn.RowVersion,
        Lines = cdn.Details
            .OrderBy(d => d.Line)
            .Select(d => new PoCdnLineDto
            {
                Line = d.Line,
                InvLineNo = d.InvLineNo,
                IsStockReturn = d.IsStockReturn,
                ICode = d.ICode,
                IDesc = d.IDesc,
                Qty = d.Qty,
                StdQty = d.StdQty,
                StdCustPSize = d.StdCustPsize,
                SellingUom = d.SellingUom,
                StdUom = d.StdUom,
                UnitPrice = d.UnitPrice,
                Amount = d.Amount,
                ItemDiscount = d.ItemDiscount,
                ItemDiscount1 = d.ItemDiscount1,
                IDiscountType = d.IDiscountType,
                IDiscountType1 = d.IDiscountType1,
                IsInclusive = d.IsInclusive,
                TaxGroup = d.TaxGroup,
                TaxAmt = d.TaxAmt,
                NetAmount = d.NetAmount,
                IsTaxOnly = PoCdnCalc.IsTaxOnlyLine(d),
                StockControl = d.StockControl,
                ItemGlCode = d.ItemGlCode,
                Classification = d.Classification,
                Remarks = d.Remarks,
                CostPrice = d.CostPrice,
                PoNo = d.PoNo,
                PoRelNo = d.PoRelNo,
                PoLineNo = d.PoLineNo,
                FrWarehouse = d.FrWarehouse,
                LocCode = d.LocCode,
                IStatus = d.IStatus,
                LotNo = d.LotNo,
                ExpiryDate = d.ExpiryDate,
                FromBalLocId = d.FromBalLocId
            })
            .ToList()
    };

    // ─────────────────────────── Save / update ───────────────────────────

    public async Task<PoCdnOperationResult> SaveNewAsync(
        PoCdnSaveRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            return PoCdnOperationResult.FailValidation("Save request is required.");
        }

        var context = ValidateWriteContext();
        if (context.Error is not null)
        {
            return PoCdnOperationResult.Fail(context.Error);
        }

        var docType = PoCdnCalc.NormalizeType(request.Type);
        if (!PoCdnCalc.IsValidType(docType))
        {
            return PoCdnOperationResult.FailValidation("Type must be CN or DN.");
        }

        if (!await CanAsync(docType, PermissionCodes.Add, cancellationToken))
        {
            return PoCdnOperationResult.Fail("Not authorized.", PoCdnErrorKind.Authorization);
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            // Serialize draft save with posting and month close before reading the period
            // state or creating the owned vendor-return batch. Close checks for NEW
            // IvTrxBatch rows under this same branch lock.
            await (_branchStockLock ?? new BranchStockTransactionLock()).AcquireAsync(
                db, context.CompanyCode!, context.BranchCode!, cancellationToken);
            if (await LockRequestedPurchaseOrdersAsync(db, context.CompanyCode!, context.BranchCode!, request.Lines, cancellationToken)
                is string poLockError)
            {
                await tx.RollbackAsync(cancellationToken);
                return PoCdnOperationResult.Fail(poLockError, PoCdnErrorKind.BusinessRule);
            }

            var docDate = request.DocDate == default ? _dates.Today.Date : request.DocDate.Date;

            if (await IvPeriodCloseGuard.EnsureOpenAsync(
                    db, context.CompanyCode!, context.BranchCode!, docDate, cancellationToken)
                is string draftPeriodError)
            {
                await tx.RollbackAsync(cancellationToken);
                return PoCdnOperationResult.FailValidation(draftPeriodError);
            }

            var invNo = PoCdnCalc.NormalizeSupplierDocNo(request.InvNo);

            // Canonical lock order: invoice (if any) then the document. There is no document yet,
            // so this is the invoice lock only — held across the reservation and source-line checks (C41).
            PoInvoice? lockedInvoice = null;
            if (invNo is not null)
            {
                lockedInvoice = await _invoices.LockForUpdateAsync(
                    db, context.CompanyCode!, context.BranchCode!, invNo, cancellationToken);
                if (lockedInvoice is null)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return PoCdnOperationResult.Fail(
                        $"Invoice {invNo} was not found.", PoCdnErrorKind.NotFound);
                }
            }

            var prepared = await PrepareAsync(
                db, context, request, docType, docDate, lockedInvoice, excludeDocNo: null, cancellationToken);
            if (prepared.Error is not null)
            {
                await tx.RollbackAsync(cancellationToken);
                return prepared.ToFail();
            }

            var issued = await _documentNumbers.NextAsync(
                db,
                PoCdnCalc.NumberingModuleFor(docType),
                string.Empty,
                docDate,
                DocumentNumberRequestMode.New,
                "AUTO",
                cancellationToken);

            var now = DateTime.UtcNow;
            var uid = Truncate(context.UserId, 20);

            var header = new PoCdn
            {
                CompanyCode = context.CompanyCode!,
                BranchCode = context.BranchCode!,
                DocNo = issued.DocumentNumber,
                DocDate = docDate,
                Status = PoCdnStatuses.New,
                Type = docType,
                Prefix = issued.PrefixUsed,
                LocationCode = context.LocationCode,
                CreatedDate = now,
                CreatedBy = uid,
                ReturnStock = docType == PoCdnTypes.CreditNote && request.ReturnStock
            };

            ApplyHeader(header, request, prepared.Vendor!.SuppName, prepared.Currency!, prepared.CurrRate);
            header.GrossAmnt = prepared.GrossAmnt;
            header.Taxes = prepared.Taxes;
            header.TotAmnt = prepared.TotAmnt;

            foreach (var line in prepared.Lines!)
            {
                header.Details.Add(line);
            }

            db.PoCdns.Add(header);
            await db.SaveChangesAsync(cancellationToken);

            // C7/C43: a NEW draft may already own a NEW VR batch when ReturnStock is set.
            if (header.ReturnStock)
            {
                await EnsureVrBatchAsync(db, context, header, now, uid, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
            }

            await tx.CommitAsync(cancellationToken);
            return PoCdnOperationResult.OkSaved(header.DocNo);
        }
        catch (DbUpdateException ex) when (IsSupplierDocDuplicate(ex))
        {
            await tx.RollbackAsync(cancellationToken);
            return PoCdnOperationResult.Fail(
                $"Supplier document {PoCdnCalc.NormalizeSupplierDocNo(request.SupplierDocNo)} is already recorded.",
                PoCdnErrorKind.BusinessRule);
        }
        catch (DbUpdateConcurrencyException)
        {
            await tx.RollbackAsync(cancellationToken);
            return PoCdnOperationResult.Fail(
                "This document was changed by another user. Reload before saving.",
                PoCdnErrorKind.Concurrency);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "PoCdn save failed for vendor {Vendor}", request.VendorCode);
            await tx.RollbackAsync(cancellationToken);
            return PoCdnOperationResult.Fail("Unable to save the document.", PoCdnErrorKind.Unexpected);
        }
    }

    public async Task<PoCdnOperationResult> UpdateAsync(
        string docNo,
        PoCdnSaveRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            return PoCdnOperationResult.FailValidation("Save request is required.");
        }

        var no = (docNo ?? string.Empty).Trim();
        if (no.Length == 0)
        {
            return PoCdnOperationResult.FailValidation("Document number is required.");
        }

        var context = ValidateWriteContext();
        if (context.Error is not null)
        {
            return PoCdnOperationResult.Fail(context.Error);
        }

        var docType = PoCdnCalc.NormalizeType(request.Type);
        if (!PoCdnCalc.IsValidType(docType))
        {
            return PoCdnOperationResult.FailValidation("Type must be CN or DN.");
        }

        if (!await CanAsync(docType, PermissionCodes.Edit, cancellationToken))
        {
            return PoCdnOperationResult.Fail("Not authorized.", PoCdnErrorKind.Authorization);
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            // Serialize draft edit with posting and month close before reading the period
            // state or touching the owned vendor-return batch.
            await (_branchStockLock ?? new BranchStockTransactionLock()).AcquireAsync(
                db, context.CompanyCode!, context.BranchCode!, cancellationToken);
            if (await LockRequestedPurchaseOrdersAsync(db, context.CompanyCode!, context.BranchCode!, request.Lines, cancellationToken)
                is string poLockError)
            {
                await tx.RollbackAsync(cancellationToken);
                return PoCdnOperationResult.Fail(poLockError, PoCdnErrorKind.BusinessRule);
            }

            var docDate = request.DocDate == default ? _dates.Today.Date : request.DocDate.Date;
            if (await IvPeriodCloseGuard.EnsureOpenAsync(
                    db, context.CompanyCode!, context.BranchCode!, docDate, cancellationToken)
                is string draftPeriodError)
            {
                await tx.RollbackAsync(cancellationToken);
                return PoCdnOperationResult.FailValidation(draftPeriodError);
            }

            var invNo = PoCdnCalc.NormalizeSupplierDocNo(request.InvNo);

            var locked = await PoCdnLockOrder.AcquireAsync(
                db, _invoices, _cdns,
                context.CompanyCode!, context.BranchCode!, invNo, no, cancellationToken);

            var cdn = locked.Cdn;
            if (cdn is null)
            {
                await tx.RollbackAsync(cancellationToken);
                return PoCdnOperationResult.Fail($"Document {no} was not found.", PoCdnErrorKind.NotFound);
            }

            // C21: business immutability. RowVersion is concurrency control, not immutability.
            // Checked before the RowVersion presence guard deliberately: a caller that omits
            // RowVersion on a POSTED document should be told it is immutable, not that someone
            // else changed it.
            if (cdn.DeletedAtUtc is not null)
            {
                await tx.RollbackAsync(cancellationToken);
                return PoCdnOperationResult.Fail(
                    TransactionLifecycleGuard.ArchivedError(cdn.DeletedAtUtc, $"Document {no}")!,
                    PoCdnErrorKind.BusinessRule);
            }

            if (!string.Equals(cdn.Status, PoCdnStatuses.New, StringComparison.OrdinalIgnoreCase))
            {
                await tx.RollbackAsync(cancellationToken);
                return PoCdnOperationResult.Fail("Only NEW documents can be edited.", PoCdnErrorKind.BusinessRule);
            }

            if (request.RowVersion is null || request.RowVersion.Length == 0)
            {
                await tx.RollbackAsync(cancellationToken);
                return PoCdnOperationResult.Fail(
                    "This document was changed by another user. Reload before saving.",
                    PoCdnErrorKind.Concurrency);
            }

            if (!RowVersionsEqual(cdn.RowVersion, request.RowVersion))
            {
                await tx.RollbackAsync(cancellationToken);
                return PoCdnOperationResult.Fail(
                    "This document was changed by another user. Reload before saving.",
                    PoCdnErrorKind.Concurrency);
            }

            db.Entry(cdn).Property(x => x.RowVersion).OriginalValue = request.RowVersion;
            await db.Entry(cdn).Collection(x => x.Details).LoadAsync(cancellationToken);

            if (invNo is not null && locked.Invoice is null)
            {
                await tx.RollbackAsync(cancellationToken);
                return PoCdnOperationResult.Fail($"Invoice {invNo} was not found.", PoCdnErrorKind.NotFound);
            }

            var prepared = await PrepareAsync(
                db, context, request, docType, docDate, locked.Invoice, excludeDocNo: no, cancellationToken);
            if (prepared.Error is not null)
            {
                await tx.RollbackAsync(cancellationToken);
                return prepared.ToFail();
            }

            var now = DateTime.UtcNow;
            var uid = Truncate(context.UserId, 20);

            cdn.DocDate = docDate;
            ApplyHeader(cdn, request, prepared.Vendor!.SuppName, prepared.Currency!, prepared.CurrRate);
            cdn.ReturnStock = docType == PoCdnTypes.CreditNote && request.ReturnStock;
            cdn.GrossAmnt = prepared.GrossAmnt;
            cdn.Taxes = prepared.Taxes;
            cdn.TotAmnt = prepared.TotAmnt;
            cdn.ModifiedDate = now;
            cdn.ModifiedBy = uid;

            db.PoCdnDetails.RemoveRange(cdn.Details);
            cdn.Details.Clear();
            foreach (var line in prepared.Lines!)
            {
                cdn.Details.Add(line);
            }

            TouchRowVersion(db, cdn);

            // C7/C43: switching ReturnStock true -> false on a NEW draft clears the owned VR batch.
            await SyncVrBatchForDraftAsync(db, context, cdn, now, uid, cancellationToken);

            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return PoCdnOperationResult.OkSaved(cdn.DocNo);
        }
        catch (DbUpdateException ex) when (IsSupplierDocDuplicate(ex))
        {
            await tx.RollbackAsync(cancellationToken);
            return PoCdnOperationResult.Fail(
                $"Supplier document {PoCdnCalc.NormalizeSupplierDocNo(request.SupplierDocNo)} is already recorded.",
                PoCdnErrorKind.BusinessRule);
        }
        catch (DbUpdateConcurrencyException)
        {
            await tx.RollbackAsync(cancellationToken);
            return PoCdnOperationResult.Fail(
                "This document was changed by another user. Reload before saving.",
                PoCdnErrorKind.Concurrency);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "PoCdn update failed for {DocNo}", no);
            await tx.RollbackAsync(cancellationToken);
            return PoCdnOperationResult.Fail("Unable to save the document.", PoCdnErrorKind.Unexpected);
        }
    }

    private static async Task<string?> LockRequestedPurchaseOrdersAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        IReadOnlyList<PoCdnLineRequest>? lines,
        CancellationToken cancellationToken)
    {
        var poNos = (lines ?? Array.Empty<PoCdnLineRequest>())
            .Select(x => (x.PoNo ?? string.Empty).Trim())
            .Where(x => x.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase);
        foreach (var poNo in poNos)
        {
            var error = await PurchaseOrderRevisionSetLock.AcquireAsync(db, companyCode, branchCode, poNo, cancellationToken);
            if (error is not null)
                return error;
        }
        return null;
    }

    private static void ApplyHeader(
        PoCdn header, PoCdnSaveRequest request, string? vendorName, string currency, decimal currRate)
    {
        header.VendorCode = Truncate(request.VendorCode, 60);
        header.VendorName = TruncateOptional(vendorName, 200);
        header.Currency = TruncateOptional(currency, 20);
        header.CurrRate = currRate;
        header.PayCode = TruncateOptional(request.PayCode, 20);
        header.TaxGrCode = TruncateOptional(request.TaxGrCode, 20);
        header.ReasonCode = TruncateOptional(request.ReasonCode, 30);
        header.SupplierDocNo = PoCdnCalc.NormalizeSupplierDocNo(request.SupplierDocNo);
        header.SupplierDocDate = request.SupplierDocDate?.Date;
        header.InvNo = PoCdnCalc.NormalizeSupplierDocNo(request.InvNo);
        header.BuyerCode = TruncateOptional(request.BuyerCode, 20);
        header.Dept = TruncateOptional(request.Dept, 20);
        header.ProjId = TruncateOptional(request.ProjId, 20);
        header.Remarks = TruncateOptional(request.Remarks, 500);
        header.RefNo = TruncateOptional(request.RefNo, 50);
        header.ExternalDocNo = TruncateOptional(request.ExternalDocNo, 50);
        header.InvAddress1 = TruncateOptional(request.InvAddress1, 100);
        header.InvAddress2 = TruncateOptional(request.InvAddress2, 100);
        header.InvAddress3 = TruncateOptional(request.InvAddress3, 100);
        header.InvAddress4 = TruncateOptional(request.InvAddress4, 100);
        header.City = TruncateOptional(request.InvCity, 50);
        header.State = TruncateOptional(request.InvState, 50);
        header.PostalCode = TruncateOptional(request.InvPostalCode, 20);
        header.Country = TruncateOptional(request.InvCountry, 50);
        header.Tel = TruncateOptional(request.InvTel, 50);
        header.Fax = TruncateOptional(request.InvFax, 50);
    }

    private static bool IsSupplierDocDuplicate(DbUpdateException ex) =>
        ex.InnerException?.Message.Contains("UX_PoCdn_SupplierDoc", StringComparison.OrdinalIgnoreCase) == true;

    // ─────────────────────────── Prepare (validation + line build) ───────────────────────────

    private sealed class PreparedOutcome
    {
        public List<PoCdnDetail>? Lines { get; init; }
        public decimal GrossAmnt { get; init; }
        public decimal Taxes { get; init; }
        public decimal TotAmnt { get; init; }
        public PoSupplier? Vendor { get; init; }
        public string? Currency { get; init; }
        public decimal CurrRate { get; init; }
        public string? Error { get; init; }
        public IReadOnlyDictionary<string, string> Errors { get; init; } =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public static PreparedOutcome Fail(string error) => new() { Error = error };

        public static PreparedOutcome FailValidation(
            string error, IReadOnlyDictionary<string, string> errors) =>
            new() { Error = error, Errors = errors };

        /// <summary>
        /// Surfaces the first real message as <c>ErrorMessage</c> while keeping the per-field
        /// dictionary. Returning only "Validation failed." would leave the operator with nothing
        /// actionable to read.
        /// </summary>
        public PoCdnOperationResult ToFail()
        {
            if (Errors.Count == 0)
            {
                return PoCdnOperationResult.Fail(Error!);
            }

            var detail = string.Join(" ", Errors.Values.Where(v => !string.IsNullOrWhiteSpace(v)));
            return PoCdnOperationResult.FailValidation(
                string.IsNullOrWhiteSpace(detail) ? Error! : detail,
                Errors);
        }
    }

    private async Task<PreparedOutcome> PrepareAsync(
        AppDbContext db,
        UserContext context,
        PoCdnSaveRequest request,
        string docType,
        DateTime docDate,
        PoInvoice? lockedInvoice,
        string? excludeDocNo,
        CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var company = context.CompanyCode!;
        var branch = context.BranchCode!;

        // ── Vendor (C13/C15) ──────────────────────────────────────────────────
        var vendorCode = (request.VendorCode ?? string.Empty).Trim();
        PoSupplier? vendor = null;
        if (vendorCode.Length == 0)
        {
            errors["VendorCode"] = "Vendor is required.";
        }
        else
        {
            vendor = await db.PoSuppliers.AsNoTracking().FirstOrDefaultAsync(
                x => x.CompanyCode == company && x.SuppCode == vendorCode, cancellationToken);
            if (vendor is null)
            {
                errors["VendorCode"] = "Vendor was not found.";
            }
            else if (!vendor.IsActive)
            {
                errors["VendorCode"] = $"Vendor {vendorCode} is inactive. New CN/DN cannot be saved.";
            }
            else if (vendor.Suspend == true)
            {
                errors["VendorCode"] = $"Vendor {vendorCode} is suspended. New CN/DN cannot be saved.";
            }
        }

        // ── Reason code + metadata (C9/C17/C44) ───────────────────────────────
        var reasonCode = (request.ReasonCode ?? string.Empty).Trim().ToUpperInvariant();
        if (reasonCode.Length == 0)
        {
            errors["ReasonCode"] = "Reason code is required.";
        }
        else
        {
            var info = PoCdnCalc.GetReasonInfo(docType, reasonCode);
            if (info is null)
            {
                errors["ReasonCode"] = $"Reason code {reasonCode} is not valid for a {docType}.";
            }
            else if (info.InternalAdjustment)
            {
                // C44: gated, and the business justification must be recorded.
                if (!await CanAsync(docType, PermissionCodes.InternalAdjustment, cancellationToken))
                {
                    errors["ReasonCode"] = "You are not authorized to use INTERNAL_ADJUSTMENT.";
                }

                if (string.IsNullOrWhiteSpace(request.Remarks))
                {
                    errors["Remarks"] = "Remarks are required for an internal adjustment.";
                }
            }
        }

        var reasonInfo = PoCdnCalc.GetReasonInfo(docType, reasonCode);

        // ── Supplier document (C2/C14/C16/C44) ────────────────────────────────
        var supplierDocNo = PoCdnCalc.NormalizeSupplierDocNo(request.SupplierDocNo);
        var externalDocNo = PoCdnCalc.NormalizeSupplierDocNo(request.ExternalDocNo);
        var supplierDocDate = request.SupplierDocDate?.Date;

        if (supplierDocNo is null && reasonInfo?.InternalAdjustment != true)
        {
            errors["SupplierDocNo"] = "Supplier document number is required (or use an internal-adjustment reason).";
        }

        if (supplierDocNo is not null && supplierDocDate is null)
        {
            errors["SupplierDocDate"] = "Supplier document date is required when a supplier document number is entered.";
        }

        if (supplierDocNo is not null && externalDocNo is not null
            && string.Equals(supplierDocNo, externalDocNo, StringComparison.OrdinalIgnoreCase))
        {
            errors["ExternalDocNo"] = "External document number must not repeat the supplier document number.";
        }

        if (supplierDocNo is not null && vendorCode.Length > 0)
        {
            var clash = await _cdns.FindBySupplierDocAsync(
                db, company, branch, vendorCode, docType, supplierDocNo, excludeDocNo, cancellationToken);
            if (clash is not null)
            {
                errors["SupplierDocNo"] =
                    $"Supplier document {supplierDocNo} is already recorded on {clash.DocNo}.";
            }
        }

        // ── Invoice target (C4/C24) ───────────────────────────────────────────
        var invNo = PoCdnCalc.NormalizeSupplierDocNo(request.InvNo);
        if (docType == PoCdnTypes.CreditNote && invNo is null)
        {
            errors["InvNo"] = "A credit note requires a referenced purchase invoice.";
        }

        if (invNo is not null)
        {
            if (lockedInvoice is null)
            {
                errors["InvNo"] = $"Invoice {invNo} was not found.";
            }
            else if (lockedInvoice.DeletedAtUtc is not null)
            {
                errors["InvNo"] = TransactionLifecycleGuard.ArchivedError(lockedInvoice.DeletedAtUtc, $"Invoice {invNo}")!;
            }
            else if (!string.Equals(lockedInvoice.Type, PoInvoiceTypes.Invoice, StringComparison.OrdinalIgnoreCase))
            {
                errors["InvNo"] = "The referenced document is not a purchase invoice (INV).";
            }
            else if (!string.Equals(lockedInvoice.Status, PoInvoiceStatuses.Posted, StringComparison.OrdinalIgnoreCase))
            {
                errors["InvNo"] = "The referenced purchase invoice must be POSTED.";
            }
            else if (vendorCode.Length > 0
                     && !string.Equals(lockedInvoice.VendorCode, vendorCode, StringComparison.OrdinalIgnoreCase))
            {
                errors["InvNo"] = "The referenced invoice belongs to a different vendor.";
            }
        }

        // ── Currency (C6/C18): the invoice currency governs a referenced note ──
        // C18: with a referenced invoice the header currency MUST equal the invoice currency.
        // A blank request currency inherits silently; a *conflicting* one is rejected rather than
        // quietly overridden, because overriding discards the operator's stated intent (e.g. they
        // deliberately picked a foreign currency) without ever telling them.
        string currency;
        if (invNo is not null)
        {
            var invoiceCurrency = (lockedInvoice?.Currency ?? string.Empty).Trim();
            var requested = (request.Currency ?? string.Empty).Trim();

            if (requested.Length > 0
                && !string.Equals(requested, invoiceCurrency, StringComparison.OrdinalIgnoreCase))
            {
                errors["Currency"] =
                    $"Currency {requested} does not match the currency {invoiceCurrency} of invoice {invNo}.";
                currency = requested;
            }
            else
            {
                currency = invoiceCurrency;
            }
        }
        else
        {
            currency = string.IsNullOrWhiteSpace(request.Currency)
                ? (vendor?.Currency ?? "MYR").Trim()
                : request.Currency!.Trim();
        }

        var (rateError, currRate) = await ResolveCurrRateCoreAsync(
            db, company, currency, docDate, cancellationToken);
        if (rateError is not null && !errors.ContainsKey("Currency"))
        {
            // Do not clobber the C18 mismatch above — it is the more specific fault.
            errors["Currency"] = rateError;
        }

        // Legacy-aware Department / Project validation (shared rule — see MsRefLookupRules).
        // A stored orphan may stay untouched; a new or changed code must exist and be active.
        string? priorDept = null;
        string? priorProj = null;
        var editDocNo = (excludeDocNo ?? string.Empty).Trim();
        if (editDocNo.Length > 0)
        {
            var prior = await db.PoCdns.AsNoTracking()
                .Where(x => x.CompanyCode == company
                    && x.BranchCode == branch
                    && x.DocNo == editDocNo)
                .Select(x => new { x.Dept, x.ProjId })
                .FirstOrDefaultAsync(cancellationToken);
            if (prior is not null)
            {
                priorDept = prior.Dept;
                priorProj = prior.ProjId;
            }
        }

        var deptError = await MsRefLookupRules.ValidateAsync(
            db, company, branch, MsRefLookupKind.Department, priorDept, request.Dept, cancellationToken);
        if (deptError is not null)
        {
            errors["Dept"] = deptError;
        }

        var projError = await MsRefLookupRules.ValidateAsync(
            db, company, branch, MsRefLookupKind.Project, priorProj, request.ProjId, cancellationToken);
        if (projError is not null)
        {
            errors["ProjId"] = projError;
        }

        if (errors.Count > 0)
        {
            return PreparedOutcome.FailValidation("Validation failed.", errors);
        }
        var taxPercents = await db.SaTaxGroups.AsNoTracking()
            .Where(x => x.CompanyCode == company)
            .ToDictionaryAsync(x => x.TaxGrCode, x => x.Percentage, StringComparer.OrdinalIgnoreCase, cancellationToken);

        // LockForUpdateAsync returns the invoice header only, so the details are read explicitly
        // here — the source-line ceilings and C24 traceability both depend on them.
        var invoiceDetails = lockedInvoice is null
            ? []
            : await db.PoInvoiceDetails.AsNoTracking()
                .Where(x => x.CompanyCode == company
                            && x.BranchCode == branch
                            && x.DocNo == lockedInvoice.DocNo)
                .ToDictionaryAsync(x => x.Line, cancellationToken);

        // C34/C41: source-line consumption by other NEW/POSTED CNs. Read under the invoice lock.
        var consumption = invNo is null
            ? []
            : await _cdns.ListSourceLineUsageAsync(db, company, branch, invNo, excludeDocNo, cancellationToken);

        var sourceLines = request.Lines ?? [];
        if (sourceLines.Count == 0)
        {
            return PreparedOutcome.FailValidation(
                "Validation failed.", new Dictionary<string, string> { ["Lines"] = "At least one line is required." });
        }

        var itemCodes = sourceLines
            .Select(l => (l.ICode ?? string.Empty).Trim())
            .Where(c => c.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var items = await db.IvStockMasters.AsNoTracking()
            .Where(x => x.CompanyCode == company && itemCodes.Contains(x.ICode))
            .ToDictionaryAsync(x => x.ICode, StringComparer.OrdinalIgnoreCase, cancellationToken);

        var poNos = sourceLines
            .Select(l => (l.PoNo ?? string.Empty).Trim())
            .Where(p => p.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var poLines = await LoadPoLinesAsync(db, company, branch, poNos, cancellationToken);

        // ── Lines ─────────────────────────────────────────────────────────────
        var lines = new List<PoCdnDetail>();
        var sourceQtyByInvLine = new Dictionary<short, decimal>();
        var sourceAmountByInvLine = new Dictionary<short, decimal>();
        var poCandidateQty = new Dictionary<(string PoNo, short PoRelNo, short PoLineNo), decimal>();
        var seenPoSource = new HashSet<(string PoNo, short PoRelNo, short PoLineNo, int? FromBalLocId)>();

        short lineNo = 1;
        foreach (var src in sourceLines)
        {
            var built = BuildLine(
                src, lineNo, docType, request, items, invoiceDetails, taxPercents,
                poLines, seenPoSource, errors);
            if (built is null)
            {
                lineNo++;
                continue;
            }

            lines.Add(built);
            if (built.InvLineNo is { } invLine)
            {
                sourceQtyByInvLine[invLine] = sourceQtyByInvLine.GetValueOrDefault(invLine) + built.StdQty;
                sourceAmountByInvLine[invLine] = sourceAmountByInvLine.GetValueOrDefault(invLine) + built.Amount;
            }

            if (built.IsStockReturn && built.PoNo is not null
                && built.PoRelNo is { } rel && built.PoLineNo is { } pl)
            {
                var key = (built.PoNo, rel, pl);
                poCandidateQty[key] = poCandidateQty.GetValueOrDefault(key) + built.StdQty;
            }

            lineNo++;
        }

        if (lines.Count == 0 && errors.Count == 0)
        {
            errors["Lines"] = "At least one line is required.";
        }

        // Line-level failures must surface before the document-level aggregates below. Otherwise a
        // masked "total is zero" overwrites the real per-line reason and the operator is told the
        // wrong thing.
        if (errors.Count > 0)
        {
            return PreparedOutcome.FailValidation("Validation failed.", errors);
        }

        // ── C34: source-line quantity and value ceilings ──────────────────────
        if (invNo is not null && reasonInfo is not null)
        {
            foreach (var candidate in sourceQtyByInvLine)
            {
                if (!invoiceDetails.TryGetValue(candidate.Key, out var invLine))
                {
                    continue;
                }

                var consumed = consumption
                    .Where(x => x.InvLineNo == candidate.Key)
                    .Sum(x => x.StdQty);

                if (reasonInfo.QuantityCeiling)
                {
                    var eval = PoCdnCalc.EvaluateSourceLineQuantity(
                        candidate.Key, invLine.StdQty, consumed, candidate.Value);
                    if (!eval.Ok)
                    {
                        errors["Lines"] = eval.Error!;
                        break;
                    }
                }

                if (reasonInfo.ValueCeiling)
                {
                    var consumedAmount = consumption
                        .Where(x => x.InvLineNo == candidate.Key)
                        .Sum(x => x.Amount);
                    var eval = PoCdnCalc.EvaluateSourceLineValue(
                        candidate.Key, invLine.Amount, consumedAmount, sourceAmountByInvLine[candidate.Key]);
                    if (!eval.Ok)
                    {
                        errors["Lines"] = eval.Error!;
                        break;
                    }
                }
            }
        }

        // ── C34/C47: combined physical ceiling per PO line ────────────────────
        foreach (var candidate in poCandidateQty)
        {
            if (!poLines.TryGetValue(candidate.Key, out var poLine))
            {
                continue;
            }

            var eval = PoCdnCalc.EvaluatePhysicalCeiling(
                candidate.Key.PoNo, candidate.Key.PoLineNo,
                poLine.RecvQty, poLine.ReturnQty, candidate.Value);
            if (!eval.Ok)
            {
                errors["Lines"] = eval.Error!;
                break;
            }
        }

        // Same masking rule as above: a ceiling breach must not be overwritten by the
        // document-level reservation message.
        if (errors.Count > 0)
        {
            return PreparedOutcome.FailValidation("Validation failed.", errors);
        }

        // ── C2: header reservation (CN against a posted invoice) ──────────────
        if (docType == PoCdnTypes.CreditNote && invNo is not null && lockedInvoice is not null)
        {
            var (gross, taxes, total) = PoCdnCalc.ComputeHeaderTotals(lines);
            var others = await _cdns.ListOtherCreditNotesAsync(
                db, company, branch, invNo, excludeDocNo, cancellationToken);
            var eval = PoCdnCalc.EvaluateRemaining(
                lockedInvoice.TotAmnt,
                others.Select(x => x.TotAmnt).ToList(),
                total,
                others.Where(x => x.IsDraft).Select(x => x.DocNo).ToList());
            if (!eval.Ok)
            {
                errors["Lines"] = eval.Error!;
            }
        }

        var taxModeError = PoCdnCalc.ValidateTaxModeConsistency(lines);
        if (taxModeError is not null)
        {
            errors["Lines"] = taxModeError;
        }

        var totals = PoCdnCalc.ComputeHeaderTotals(lines);
        if (totals.TotAmnt <= 0m)
        {
            errors["Lines"] = "Document total must be greater than zero.";
        }

        if (errors.Count > 0)
        {
            return PreparedOutcome.FailValidation("Validation failed.", errors);
        }

        return new PreparedOutcome
        {
            Lines = lines,
            GrossAmnt = totals.GrossAmnt,
            Taxes = totals.Taxes,
            TotAmnt = totals.TotAmnt,
            Vendor = vendor,
            Currency = currency,
            CurrRate = currRate
        };
    }

    private static async Task<Dictionary<(string PoNo, short PoRelNo, short PoLineNo), PoOrderDetail>>
        LoadPoLinesAsync(
            AppDbContext db,
            string company,
            string branch,
            IReadOnlyList<string> poNos,
            CancellationToken cancellationToken)
    {
        var result = new Dictionary<(string, short, short), PoOrderDetail>();
        if (poNos.Count == 0)
        {
            return result;
        }

        var orders = await db.PoOrders.AsNoTracking()
            .Include(x => x.Details)
            .Where(x => x.CompanyCode == company && x.BranchCode == branch && poNos.Contains(x.PoNo))
            .ToListAsync(cancellationToken);

        // Mirror IvVendorReturnService: only the latest revision of each PO is usable.
        foreach (var order in orders
                     .GroupBy(x => x.PoNo)
                     .Select(g => g.OrderByDescending(x => x.PoRelNo).First()))
        {
            foreach (var detail in order.Details)
            {
                result[(order.PoNo, order.PoRelNo, detail.Line)] = detail;
            }
        }

        return result;
    }

    /// <summary>
    /// Builds one line, or records the failure in <paramref name="errors"/> and returns null.
    /// </summary>
    private static PoCdnDetail? BuildLine(
        PoCdnLineRequest src,
        short lineNo,
        string docType,
        PoCdnSaveRequest request,
        IReadOnlyDictionary<string, IvStockMaster> items,
        IReadOnlyDictionary<short, PoInvoiceDetail> invoiceDetails,
        IReadOnlyDictionary<string, decimal> taxPercents,
        IReadOnlyDictionary<(string PoNo, short PoRelNo, short PoLineNo), PoOrderDetail> poLines,
        HashSet<(string PoNo, short PoRelNo, short PoLineNo, int? FromBalLocId)> seenPoSource,
        Dictionary<string, string> errors)
    {
        void Fail(string message)
        {
            if (!errors.ContainsKey("Lines"))
            {
                errors["Lines"] = message;
            }
        }

        var detail = new PoCdnDetail
        {
            Line = lineNo,
            InvLineNo = src.InvLineNo,
            IsStockReturn = src.IsStockReturn,
            ICode = TruncateOptional(src.ICode, 30),
            IDesc = TruncateOptional(src.IDesc, 200),
            Qty = src.Qty,
            UnitPrice = src.UnitPrice,
            StdCustPsize = src.StdCustPSize,
            ItemDiscount = src.ItemDiscount,
            ItemDiscount1 = src.ItemDiscount1,
            IDiscountType = TruncateOptional(src.IDiscountType, 20),
            IDiscountType1 = TruncateOptional(src.IDiscountType1, 20),
            IsInclusive = src.IsInclusive,
            ItemGlCode = TruncateOptional(src.ItemGlCode, 20),
            Classification = TruncateOptional(src.Classification, 50),
            Remarks = TruncateOptional(src.Remarks, 250),
            CostPrice = src.CostPrice,
            PoNo = TruncateOptional(src.PoNo, 20),
            PoRelNo = src.PoRelNo,
            PoLineNo = src.PoLineNo,
            FrWarehouse = TruncateOptional(src.FrWarehouse, 20),
            LocCode = TruncateOptional(src.LocCode, 20),
            IStatus = TruncateOptional(src.IStatus, 20),
            LotNo = TruncateOptional(src.LotNo, 50),
            ExpiryDate = src.ExpiryDate?.Date,
            FromBalLocId = src.FromBalLocId
        };

        // C43: header gate + line declaration.
        var headerProbe = new PoCdn { Type = docType, ReturnStock = request.ReturnStock };
        var shapeError = PoCdnCalc.ValidateStockReturnShape(headerProbe, detail);
        if (shapeError is not null)
        {
            Fail(shapeError);
            return null;
        }

        // ── C24: invoice-line resolution ──────────────────────────────────────
        PoInvoiceDetail? invLine = null;
        if (detail.InvLineNo is { } invLineNo)
        {
            invoiceDetails.TryGetValue(invLineNo, out invLine);
        }

        var refError = PoCdnCalc.ValidateInvLineReference(
            detail,
            request.InvNo,
            invLine?.Line,
            invLine?.ICode,
            invLine?.PoNo,
            invLine?.PoRelNo,
            invLine?.PoLineNo);
        if (refError is not null)
        {
            Fail(refError);
            return null;
        }

        // ── Item master ───────────────────────────────────────────────────────
        IvStockMaster? item = null;
        if (detail.ICode is not null)
        {
            items.TryGetValue(detail.ICode, out item);
            if (item is null)
            {
                Fail($"Line {lineNo}: item '{detail.ICode}' was not found.");
                return null;
            }

            if (!item.IsActive)
            {
                Fail($"Line {lineNo}: item '{detail.ICode}' is inactive.");
                return null;
            }

            detail.StockControl = item.StockControl;
            detail.IDesc ??= TruncateOptional(item.IDesc, 200);
            detail.Classification ??= TruncateOptional(item.Classification, 50);
        }

        var isTaxOnly = detail.Qty == 0m && detail.UnitPrice == 0m;

        if (!isTaxOnly && item is null)
        {
            Fail($"Line {lineNo}: item code is required.");
            return null;
        }

        if (item is not null && PoOrderCalc.IsServiceIType(item.IType) && detail.IsStockReturn)
        {
            Fail($"Line {lineNo}: service items cannot be stock-returned.");
            return null;
        }

        if (detail.IsStockReturn && item is not null && !item.StockControl)
        {
            Fail($"Line {lineNo}: item '{item.ICode}' is not stock-controlled and cannot be stock-returned.");
            return null;
        }

        // ── C42: conversion factor from the stored snapshot, never current master data ──
        decimal packSize;
        if (invLine is not null)
        {
            packSize = invLine.StdCustPsize;
            detail.StdUom = TruncateOptional(invLine.StdUom, 10);
            detail.SellingUom = TruncateOptional(invLine.SellingUom, 10);
        }
        else if (detail.PoNo is not null && detail.PoRelNo is { } rel && detail.PoLineNo is { } pl
                 && poLines.TryGetValue((detail.PoNo, rel, pl), out var poLine))
        {
            packSize = poLine.PackSz;
            detail.StdUom = TruncateOptional(poLine.StdUom, 10);
        }
        else
        {
            packSize = item is null
                ? 1m
                : PoOrderCalc.EffectivePackSize(item.PurStdPackSize ?? item.StdPackSize ?? 1m);
            detail.StdUom = TruncateOptional(item?.StdUom, 10);
        }

        if (!PoCdnCalc.IsUsablePackSize(packSize))
        {
            Fail($"Line {lineNo}: the UOM conversion factor is missing or not positive.");
            return null;
        }

        detail.StdCustPsize = packSize;
        detail.StdQty = PoCdnCalc.ComputeStdQty(detail.Qty, packSize);

        // ── C47: one PO line may appear twice only from a different inventory source ──
        if (detail.IsStockReturn && detail.PoNo is not null
            && detail.PoRelNo is { } r && detail.PoLineNo is { } l)
        {
            if (!seenPoSource.Add((detail.PoNo, r, l, detail.FromBalLocId)))
            {
                Fail($"Line {lineNo}: the same PO line and inventory source is already used on this document.");
                return null;
            }
        }

        // ── C27: lot/expiry follow the item master ────────────────────────────
        if (detail.IsStockReturn && item is not null)
        {
            if (item.LotControl)
            {
                if (string.IsNullOrWhiteSpace(detail.LotNo))
                {
                    Fail($"Line {lineNo}: lot number is required for lot-controlled item '{item.ICode}'.");
                    return null;
                }
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(detail.LotNo))
                {
                    Fail($"Line {lineNo}: lot number is not allowed for non-lot-controlled item '{item.ICode}'.");
                    return null;
                }

                detail.LotNo = null;
                detail.ExpiryDate = null;
            }
        }

        // ── C32: inherited tax treatment ──────────────────────────────────────
        string? taxGroup;
        if (invLine is not null)
        {
            taxGroup = invLine.TaxGroup;
            // A line-based adjustment inherits the source line's mode and cannot silently change it.
            if (src.IsInclusive != invLine.IsInclusive && (src.Qty != 0m || src.UnitPrice != 0m))
            {
                Fail($"Line {lineNo}: the tax mode must match invoice line {detail.InvLineNo}.");
                return null;
            }

            detail.IsInclusive = invLine.IsInclusive;
        }
        else
        {
            taxGroup = string.IsNullOrWhiteSpace(src.TaxGroup) ? request.TaxGrCode : src.TaxGroup;
            detail.IsInclusive = src.IsInclusive;
        }

        detail.TaxGroup = TruncateOptional(taxGroup, 20);
        var taxPercent = 0m;
        if (!string.IsNullOrWhiteSpace(detail.TaxGroup))
        {
            if (!taxPercents.TryGetValue(detail.TaxGroup!, out taxPercent))
            {
                Fail($"Line {lineNo}: tax group '{detail.TaxGroup}' was not found.");
                return null;
            }
        }

        // ── C6: the locked calculation chain ─────────────────────────────────
        var (net, tax, amount) = PoCdnCalc.ComputeLineAmounts(
            detail.Qty, detail.UnitPrice, detail.ItemDiscount, detail.IDiscountType,
            detail.ItemDiscount1, detail.IDiscountType1, taxPercent, detail.IsInclusive, 2);
        detail.NetAmount = net;
        detail.TaxAmt = tax;
        detail.Amount = amount;
        detail.StdCustPsize = packSize;

        // ── C46/C30/C37: line value contract ─────────────────────────────────
        var valueError = PoCdnCalc.ValidateLineValueContract(detail);
        if (valueError is not null)
        {
            Fail(valueError);
            return null;
        }

        // ── C38: GL classification required on a non-zero line ───────────────
        if (detail.Amount != 0m && string.IsNullOrWhiteSpace(detail.ItemGlCode))
        {
            detail.ItemGlCode = TruncateOptional(item?.PurchaseGlCode, 20);
            if (string.IsNullOrWhiteSpace(detail.ItemGlCode))
            {
                Fail($"Line {lineNo}: item GL code is required when the line amount is non-zero.");
                return null;
            }
        }

        return detail;
    }

    // ─────────────────────────── Owned VR batch (C7/C20/C43/C45) ───────────────────────────

    private async Task EnsureVrBatchAsync(
        AppDbContext db,
        UserContext context,
        PoCdn cdn,
        DateTime now,
        string uid,
        CancellationToken cancellationToken)
    {
        var stockLines = cdn.Details.Where(d => d.IsStockReturn).ToList();
        var existing = await PoCdnVrLock.LockByVrRefAsync(
            db, _postingRepo, context.CompanyCode!, context.BranchCode!, cdn.DocNo, cancellationToken);

        if (stockLines.Count == 0)
        {
            if (existing is null)
            {
                cdn.VrBatchNo = null;
                return;
            }

            if (existing.DeletedAtUtc is not null)
                return;

            if (!string.Equals(existing.BatchStatus, IvBatchStatuses.New, StringComparison.OrdinalIgnoreCase))
                return;

            var removed = await InventoryBatchRetention.ReleaseOwnedNewBatchAsync(db, existing, cancellationToken);
            if (removed)
                cdn.VrBatchNo = null;
            return;
        }

        if (existing is null)
        {
            var batchNo = await _runningNumbers.GetNextAsync(
                db, context.CompanyCode!, RunningNumberKeys.IvBatch, cancellationToken);
            var batch = new IvTrxBatch
            {
                CompanyCode = context.CompanyCode!,
                BranchCode = context.BranchCode!,
                BatchNo = batchNo,
                TrxDtTime = cdn.DocDate.Date,
                TrxType = IvTrxTypes.VendorReturn,
                BatchStatus = IvBatchStatuses.New,
                RefNo = PoCdnSpRefs.ToVrRefNo(cdn.DocNo),
                LocationCode = context.LocationCode,
                CreatedDate = now,
                CreatedBy = uid
            };
            AddVrBatchDetails(batch, cdn, stockLines, context.CompanyCode!, context.BranchCode!, batchNo);
            batch.SourceFingerprint = PoCdnCalc.ComputeSourceFingerprint(cdn.Details);
            db.IvTrxBatches.Add(batch);
            cdn.VrBatchNo = batchNo;
            return;
        }

        if (existing.DeletedAtUtc is not null)
        {
            throw new InvalidOperationException(
                TransactionLifecycleGuard.ArchivedError(existing.DeletedAtUtc, $"Document {cdn.DocNo}")!);
        }

        if (string.Equals(existing.BatchStatus, IvBatchStatuses.Posted, StringComparison.OrdinalIgnoreCase))
        {
            // C36: a POSTED VR owned by a NEW CN is an impossible combination for a draft edit.
            throw new InvalidOperationException(
                $"Document {cdn.DocNo} has a POSTED vendor-return batch and cannot be re-drafted.");
        }

        await InventoryBatchRetention.RemoveMutableDetailsAsync(db, existing, cancellationToken);
        existing.Details.Clear();
        existing.TrxDtTime = cdn.DocDate.Date;
        AddVrBatchDetails(existing, cdn, stockLines, context.CompanyCode!, context.BranchCode!, existing.BatchNo);
        existing.SourceFingerprint = PoCdnCalc.ComputeSourceFingerprint(cdn.Details);
        existing.ModifiedDate = now;
        existing.ModifiedBy = uid;
        cdn.VrBatchNo = existing.BatchNo;
    }

    /// <summary>
    /// C7/C43: a draft may not keep a VR batch that no longer matches its ReturnStock header.
    /// Switching true -> false deletes the NEW batch and clears the linkage.
    /// </summary>
    private async Task SyncVrBatchForDraftAsync(
        AppDbContext db,
        UserContext context,
        PoCdn cdn,
        DateTime now,
        string uid,
        CancellationToken cancellationToken)
    {
        if (cdn.ReturnStock)
        {
            await EnsureVrBatchAsync(db, context, cdn, now, uid, cancellationToken);
            return;
        }

        var existing = await PoCdnVrLock.LockByVrRefAsync(
            db, _postingRepo, context.CompanyCode!, context.BranchCode!, cdn.DocNo, cancellationToken);
        if (existing is null)
        {
            cdn.VrBatchNo = null;
            return;
        }

        if (string.Equals(existing.BatchStatus, IvBatchStatuses.Posted, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Document {cdn.DocNo} has a POSTED vendor-return batch and cannot disable return stock.");
        }

        if (existing.DeletedAtUtc is not null)
        {
            throw new InvalidOperationException(
                TransactionLifecycleGuard.ArchivedError(existing.DeletedAtUtc, $"Document {cdn.DocNo}")!);
        }

        var removed = await InventoryBatchRetention.ReleaseOwnedNewBatchAsync(db, existing, cancellationToken);
        if (removed)
            cdn.VrBatchNo = null;
    }

    /// <summary>
    /// C20: the VR receives the CN line's standard quantity — no conversion, no aggregation.
    /// C28: no Cost / CostPrice is written; inventory valuation is the posting service's job.
    /// </summary>
    private static void AddVrBatchDetails(
        IvTrxBatch batch,
        PoCdn cdn,
        IReadOnlyList<PoCdnDetail> stockLines,
        string companyCode,
        string branchCode,
        int batchNo,
        int documentRevision = 1)
    {
        short trxLineNo = 1;
        foreach (var row in stockLines)
        {
            batch.Details.Add(new IvTrxBatchDetail
            {
                CompanyCode = companyCode,
                BranchCode = branchCode,
                BatchNo = batchNo,
                TrxLineNo = trxLineNo,
                DocumentRevision = documentRevision,
                TrxType = IvTrxTypes.VendorReturn,
                ICode = row.ICode ?? string.Empty,
                IDesc = TruncateOptional(row.IDesc, 200),
                ProdCode = row.ICode,
                ProdDesc = TruncateOptional(row.IDesc, 200),
                FromBalLocId = row.FromBalLocId,
                FrWarehouse = row.FrWarehouse,
                FrLocation = row.LocCode,
                FrLotNo = row.LotNo,
                FrStdQty = PoCdnCalc.Qty(row.StdQty),
                FrStdUom = row.StdUom,
                FrPurQty = PoCdnCalc.Qty(row.StdQty),
                IStatus = row.IStatus,
                ExpiryDate = row.ExpiryDate,
                Remarks = TruncateOptional(row.Remarks, 250),
                PoNo = row.PoNo,
                PoRelNo = row.PoRelNo,
                PoLineNo = row.PoLineNo,
                LocationCode = batch.LocationCode
            });
            trxLineNo++;
        }
    }

    // ─────────────────────────── Delete ───────────────────────────

    public async Task<PoCdnOperationResult> DeleteAsync(
        IReadOnlyList<PoCdnKeyedRequest> items,
        CancellationToken cancellationToken = default)
    {
        if (items is null || items.Count == 0)
        {
            return PoCdnOperationResult.FailValidation("At least one document is required.");
        }

        var write = ValidateWriteContext();
        if (write.Error is not null)
        {
            return PoCdnOperationResult.Fail(write.Error);
        }

        var results = new List<PoCdnPostingItemResult>();
        foreach (var item in items)
        {
            var no = (item.DocNo ?? string.Empty).Trim();
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
            try
            {
                var cdn = await _cdns.LockForUpdateAsync(
                    db, write.CompanyCode!, write.BranchCode!, no, cancellationToken);
                if (cdn is null)
                {
                    await tx.RollbackAsync(cancellationToken);
                    results.Add(PoCdnPostingItemResult.Failed(no, "Document was not found."));
                    continue;
                }

                if (!await CanAsync(cdn.Type, PermissionCodes.Delete, cancellationToken))
                {
                    await tx.RollbackAsync(cancellationToken);
                    results.Add(PoCdnPostingItemResult.Failed(no, "Not authorized."));
                    continue;
                }

                if (cdn.DeletedAtUtc is not null)
                {
                    await tx.CommitAsync(cancellationToken);
                    results.Add(new PoCdnPostingItemResult { DocNo = no, Succeeded = true, Outcome = "Deleted" });
                    continue;
                }

                if (item.RowVersion is { Length: > 0 })
                {
                    if (!RowVersionsEqual(cdn.RowVersion, item.RowVersion))
                    {
                        await tx.RollbackAsync(cancellationToken);
                        results.Add(PoCdnPostingItemResult.Failed(no, "Document was changed by another user."));
                        continue;
                    }

                    db.Entry(cdn).Property(x => x.RowVersion).OriginalValue = item.RowVersion;
                }

                var decision = await TransactionDeleteApplicator.DecideAsync(
                    db,
                    new TransactionDeleteSubject(
                        write.CompanyCode!, write.BranchCode!,
                        TransactionDeleteOwnerTypes.PurchaseCdn, no, no),
                    cancellationToken);
                if (decision.Mode == TransactionDeleteMode.Block)
                {
                    await tx.RollbackAsync(cancellationToken);
                    results.Add(PoCdnPostingItemResult.Failed(
                        no, decision.BlockingReason ?? TransactionDeleteMessages.NotDeletableStatus));
                    continue;
                }

                await db.Entry(cdn).Collection(x => x.Details).LoadAsync(cancellationToken);
                var vrBatch = await PoCdnVrLock.LockByVrRefAsync(
                    db, _postingRepo, write.CompanyCode!, write.BranchCode!, no, cancellationToken);
                if (decision.Mode == TransactionDeleteMode.ArchiveHistorical)
                {
                    InventoryBatchRetention.Archive(cdn, write.UserId, null);
                    if (vrBatch is not null)
                        InventoryBatchRetention.Archive(vrBatch, write.UserId, null);
                    await db.SaveChangesAsync(cancellationToken);
                    await tx.CommitAsync(cancellationToken);
                    results.Add(new PoCdnPostingItemResult { DocNo = no, Succeeded = true, Outcome = "Deleted" });
                    continue;
                }

                if (vrBatch is not null)
                {
                    var removedHeader = await InventoryBatchRetention.ReleaseOwnedNewBatchAsync(
                        db, vrBatch, cancellationToken);
                    if (!removedHeader)
                    {
                        InventoryBatchRetention.Archive(cdn, write.UserId, null);
                        InventoryBatchRetention.Archive(vrBatch, write.UserId, null);
                        await db.SaveChangesAsync(cancellationToken);
                        await tx.CommitAsync(cancellationToken);
                        results.Add(new PoCdnPostingItemResult { DocNo = no, Succeeded = true, Outcome = "Deleted" });
                        continue;
                    }
                }

                db.PoCdns.Remove(cdn);
                await db.SaveChangesAsync(cancellationToken);
                await tx.CommitAsync(cancellationToken);
                results.Add(new PoCdnPostingItemResult { DocNo = no, Succeeded = true, Outcome = "Deleted" });
            }
            catch (DbUpdateConcurrencyException)
            {
                await tx.RollbackAsync(cancellationToken);
                results.Add(PoCdnPostingItemResult.Failed(no, "Document was changed by another user."));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "PoCdn delete failed for {DocNo}", no);
                await tx.RollbackAsync(cancellationToken);
                results.Add(PoCdnPostingItemResult.Failed(no, "Unable to delete the document."));
            }
        }

        return PoCdnOperationResult.OkPosting(results);
    }

    // ─────────────────────────── Post / rollback ───────────────────────────

    public async Task<PoCdnOperationResult> PostAsync(
        IReadOnlyList<PoCdnKeyedRequest> items,
        CancellationToken cancellationToken = default)
    {
        if (items is null || items.Count == 0)
        {
            return PoCdnOperationResult.FailValidation("At least one document is required.");
        }

        if (items.Count > PoCdnLimits.MaxPostSelection)
        {
            return PoCdnOperationResult.FailValidation(
                $"Select at most {PoCdnLimits.MaxPostSelection} documents.");
        }

        var write = ValidateWriteContext();
        if (write.Error is not null)
        {
            return PoCdnOperationResult.Fail(write.Error);
        }

        if (!await CanAsync(PoCdnTypes.CreditNote, PermissionCodes.Post, cancellationToken)
            && !await CanAsync(PoCdnTypes.DebitNote, PermissionCodes.Post, cancellationToken))
        {
            return PoCdnOperationResult.Fail("Not authorized.", PoCdnErrorKind.Authorization);
        }

        var results = new List<PoCdnPostingItemResult>();
        foreach (var item in items)
        {
            results.Add(await PostOneAsync(write, item, cancellationToken));
        }

        return PoCdnOperationResult.OkPosting(results);
    }

    private bool HasFinancialCosting => _stockCoordinator is not null
        && _costPostingCommands is not null && _costAdjustments is not null && _cdnCostAdjustments is not null;

    private static async Task LockCdnWithoutWaitingAsync(
        AppDbContext db, UserContext write, string docNo, CancellationToken cancellationToken)
    {
        await db.PoCdns.FromSqlInterpolated($@"SELECT * FROM dbo.PoCdn WITH (UPDLOCK, HOLDLOCK, NOWAIT)
            WHERE CompanyCode = {write.CompanyCode} AND BranchCode = {write.BranchCode} AND DocNo = {docNo}")
            .AsNoTracking().ToArrayAsync(cancellationToken);
    }

    private static async Task LockInvoiceWithoutWaitingAsync(
        AppDbContext db, UserContext write, string invoiceNo, CancellationToken cancellationToken)
    {
        await db.PoInvoices.FromSqlInterpolated($@"SELECT * FROM dbo.POInvoice WITH (UPDLOCK, HOLDLOCK, NOWAIT)
            WHERE CompanyCode = {write.CompanyCode} AND BranchCode = {write.BranchCode} AND DocNo = {invoiceNo}")
            .AsNoTracking().ToArrayAsync(cancellationToken);
    }

    private static async Task LockVendorReturnWithoutWaitingAsync(
        AppDbContext db, UserContext write, string docNo, CancellationToken cancellationToken)
    {
        var reference = PoCdnSpRefs.ToVrRefNo(docNo);
        await db.IvTrxBatches.FromSqlInterpolated($@"SELECT * FROM dbo.IvTrxBatch WITH (UPDLOCK, HOLDLOCK, NOWAIT, INDEX(IX_IvTrxBatch_Company_Branch_TrxType_RefNo))
            WHERE CompanyCode = {write.CompanyCode} AND BranchCode = {write.BranchCode}
                AND TrxType = {IvTrxTypes.VendorReturn} AND RefNo = {reference}")
            .AsNoTracking().ToArrayAsync(cancellationToken);
    }

    private async Task<PoCdnPostingItemResult> PostOneAsync(
        UserContext write,
        PoCdnKeyedRequest item,
        CancellationToken cancellationToken)
    {
        var no = (item.DocNo ?? string.Empty).Trim();
        var replay = await PreviewCdnIssueReplayAsync(write, no, posting: true, cancellationToken);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        StockPostingContext? activePosting = null;
        var postingCompleted = false;
        var branchLockHeld = false;
        try
        {
            if (replay is not null)
            {
                await _branchStockLock!.AcquireAsync(db, write.CompanyCode!, write.BranchCode!, cancellationToken);
                branchLockHeld = true;
                if (db.Database.IsSqlServer() && !await LockCdnReplaySourcesAsync(db, write, no, replay, cancellationToken))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return PoCdnPostingItemResult.Failed(no, "The purchase evidence changed. Retry the document.");
                }
            }
            else
            {
                await (_branchStockLock ?? new BranchStockTransactionLock())
                    .AcquireAsync(db, write.CompanyCode!, write.BranchCode!, cancellationToken);
                branchLockHeld = true;
            }
            // Other purchase operations can hold document rows before seeking the stock lock.
            // Once this transaction holds that lock, refuse busy rows instead of forming a cycle.
            if (branchLockHeld && replay is null && db.Database.IsSqlServer())
                await LockCdnWithoutWaitingAsync(db, write, no, cancellationToken);
            var cdn = await _cdns.LockForUpdateAsync(
                db, write.CompanyCode!, write.BranchCode!, no, cancellationToken);
            if (cdn is null)
            {
                await tx.RollbackAsync(cancellationToken);
                return PoCdnPostingItemResult.Failed(no, "Document was not found.");
            }

            // C40: one authoritative POST gate.
            var gate = CanPost(cdn);
            if (gate is not null)
            {
                await tx.RollbackAsync(cancellationToken);
                return PoCdnPostingItemResult.Failed(no, PoCdnReasonCodes.StatusConflict, gate);
            }

            if (TransactionPostingDateGuard.FutureDateError(cdn.DocDate, _dates.Today)
                is string futureDateError)
            {
                await tx.RollbackAsync(cancellationToken);
                return PoCdnPostingItemResult.Failed(no, futureDateError);
            }
            if (await IvPeriodCloseGuard.EnsureOpenAsync(
                    db, write.CompanyCode!, write.BranchCode!, cdn.DocDate, cancellationToken)
                is string postPeriodError)
            {
                await tx.RollbackAsync(cancellationToken);
                return PoCdnPostingItemResult.Failed(no, postPeriodError);
            }

            if (!await CanAsync(cdn.Type, PermissionCodes.Post, cancellationToken))
            {
                await tx.RollbackAsync(cancellationToken);
                return PoCdnPostingItemResult.Failed(no, "Not authorized.");
            }

            if (item.RowVersion is { Length: > 0 } && !RowVersionsEqual(cdn.RowVersion, item.RowVersion))
            {
                await tx.RollbackAsync(cancellationToken);
                return PoCdnPostingItemResult.Failed(no, PoCdnReasonCodes.Concurrency, "Document was changed by another user.");
            }

            // C15: a deactivated or suspended vendor does not block posting, but it is reported.
            string? vendorWarning = null;
            var vendor = await db.PoSuppliers.AsNoTracking().FirstOrDefaultAsync(
                x => x.CompanyCode == write.CompanyCode && x.SuppCode == cdn.VendorCode, cancellationToken);
            if (vendor is null)
            {
                await tx.RollbackAsync(cancellationToken);
                return PoCdnPostingItemResult.Failed(no, "Vendor was not found.");
            }

            if (!vendor.IsActive)
            {
                vendorWarning = $"Vendor {vendor.SuppCode} is inactive.";
            }
            else if (vendor.Suspend == true)
            {
                vendorWarning = $"Vendor {vendor.SuppCode} is suspended.";
            }

            // C3/C41: the source invoice, line ceilings and header reservation are re-checked under lock.
            await db.Entry(cdn).Collection(x => x.Details).LoadAsync(cancellationToken);
            PoInvoice? referencedInvoice = null;
            StockPostingContext? vendorReturnLedgerContext = null;
            IvInventoryPostingBatchResult? vendorReturnResult = null;
            if (string.Equals(cdn.Type, PoCdnTypes.CreditNote, StringComparison.OrdinalIgnoreCase)
                && string.IsNullOrWhiteSpace(cdn.InvNo))
            {
                await tx.RollbackAsync(cancellationToken);
                return PoCdnPostingItemResult.Failed(no, "A credit note requires a referenced purchase invoice.");
            }
            if (!string.IsNullOrWhiteSpace(cdn.InvNo))
            {
                if (branchLockHeld && replay is null && db.Database.IsSqlServer())
                    await LockInvoiceWithoutWaitingAsync(db, write, cdn.InvNo!, cancellationToken);
                referencedInvoice = await _invoices.LockForUpdateAsync(
                    db, write.CompanyCode!, write.BranchCode!, cdn.InvNo!, cancellationToken);
                if (referencedInvoice is null)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return PoCdnPostingItemResult.Failed(no, $"Invoice {cdn.InvNo} was not found.");
                }
                if (referencedInvoice.DeletedAtUtc is not null)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return PoCdnPostingItemResult.Failed(
                        no, TransactionLifecycleGuard.ArchivedError(referencedInvoice.DeletedAtUtc, $"Invoice {cdn.InvNo}")!);
                }
                if (!string.Equals(referencedInvoice.Type, PoInvoiceTypes.Invoice, StringComparison.OrdinalIgnoreCase))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return PoCdnPostingItemResult.Failed(no, "The referenced document is not a purchase invoice (INV).");
                }
                if (!string.Equals(referencedInvoice.Status, PoInvoiceStatuses.Posted, StringComparison.OrdinalIgnoreCase))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return PoCdnPostingItemResult.Failed(no, "The referenced purchase invoice must be POSTED.");
                }
                if (!string.Equals(referencedInvoice.VendorCode, cdn.VendorCode, StringComparison.OrdinalIgnoreCase))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return PoCdnPostingItemResult.Failed(no, "The referenced invoice belongs to a different vendor.");
                }
                var invoiceCurrency = (referencedInvoice.Currency ?? string.Empty).Trim();
                var noteCurrency = (cdn.Currency ?? string.Empty).Trim();
                if (invoiceCurrency.Length == 0 || noteCurrency.Length == 0
                    || !string.Equals(noteCurrency, invoiceCurrency, StringComparison.OrdinalIgnoreCase))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return PoCdnPostingItemResult.Failed(
                        no, $"Currency {noteCurrency} does not match the currency {invoiceCurrency} of invoice {cdn.InvNo}.");
                }

                await db.Entry(referencedInvoice).Collection(x => x.Details).LoadAsync(cancellationToken);
                var invoiceDetails = referencedInvoice.Details.ToDictionary(x => x.Line);
                foreach (var detail in cdn.Details.OrderBy(x => x.Line))
                {
                    PoInvoiceDetail? invLine = null;
                    if (detail.InvLineNo is { } invLineNo)
                        invoiceDetails.TryGetValue(invLineNo, out invLine);
                    var refError = PoCdnCalc.ValidateInvLineReference(
                        detail,
                        cdn.InvNo,
                        invLine?.Line,
                        invLine?.ICode,
                        invLine?.PoNo,
                        invLine?.PoRelNo,
                        invLine?.PoLineNo);
                    if (refError is not null)
                    {
                        await tx.RollbackAsync(cancellationToken);
                        return PoCdnPostingItemResult.Failed(no, refError);
                    }
                }

                var reasonInfo = PoCdnCalc.GetReasonInfo(cdn.Type, cdn.ReasonCode);
                if (reasonInfo is not null && (reasonInfo.QuantityCeiling || reasonInfo.ValueCeiling))
                {
                    var consumption = await _cdns.ListSourceLineUsageAsync(
                        db, write.CompanyCode!, write.BranchCode!, cdn.InvNo!, excludeDocNo: no, cancellationToken);
                    foreach (var group in cdn.Details.Where(x => x.InvLineNo is not null).GroupBy(x => x.InvLineNo!.Value))
                    {
                        if (!invoiceDetails.TryGetValue(group.Key, out var invLine))
                            continue;
                        if (reasonInfo.QuantityCeiling)
                        {
                            var consumedQty = consumption.Where(x => x.InvLineNo == group.Key).Sum(x => x.StdQty);
                            var evalQty = PoCdnCalc.EvaluateSourceLineQuantity(
                                group.Key, invLine.StdQty, consumedQty, group.Sum(x => x.StdQty));
                            if (!evalQty.Ok)
                            {
                                await tx.RollbackAsync(cancellationToken);
                                return PoCdnPostingItemResult.Failed(no, evalQty.Error!);
                            }
                        }
                        if (reasonInfo.ValueCeiling)
                        {
                            var consumedAmount = consumption.Where(x => x.InvLineNo == group.Key).Sum(x => x.Amount);
                            var evalAmt = PoCdnCalc.EvaluateSourceLineValue(
                                group.Key, invLine.Amount, consumedAmount, group.Sum(x => x.Amount));
                            if (!evalAmt.Ok)
                            {
                                await tx.RollbackAsync(cancellationToken);
                                return PoCdnPostingItemResult.Failed(no, evalAmt.Error!);
                            }
                        }
                    }
                }

                if (string.Equals(cdn.Type, PoCdnTypes.CreditNote, StringComparison.OrdinalIgnoreCase))
                {
                    var others = await _cdns.ListOtherCreditNotesAsync(
                        db, write.CompanyCode!, write.BranchCode!, cdn.InvNo!, no, cancellationToken);
                    var eval = PoCdnCalc.EvaluateRemaining(
                        referencedInvoice.TotAmnt,
                        others.Select(x => x.TotAmnt).ToList(),
                        cdn.TotAmnt,
                        others.Where(x => x.IsDraft).Select(x => x.DocNo).ToList());
                    if (!eval.Ok)
                    {
                        await tx.RollbackAsync(cancellationToken);
                        return PoCdnPostingItemResult.Failed(
                            no, PoCdnReasonCodes.RemainingExceeded,
                            eval.Error ?? "Credit note total exceeds the invoice remaining.");
                    }
                }
            }

            var exchangeRateError = await ValidateApprovedExchangeRateOnPostAsync(
                db, write.CompanyCode!, cdn, cancellationToken);
            if (exchangeRateError is not null)
            {
                await tx.RollbackAsync(cancellationToken);
                return PoCdnPostingItemResult.Failed(no, exchangeRateError);
            }

            if (replay is not null)
            {
                var lockedPlan = referencedInvoice is null ? null
                    : await PlanCdnIssueReplayAsync(db, cdn, referencedInvoice, posting: true, cancellationToken);
                if (lockedPlan is null || lockedPlan.Fingerprint != replay.Fingerprint)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return PoCdnPostingItemResult.Failed(no, "The historical purchase or stock evidence changed. Retry the document.");
                }
            }

            var now = DateTime.UtcNow;
            var uid = Truncate(write.UserId, 20);

            if (branchLockHeld && db.Database.IsSqlServer())
            {
                await LockVendorReturnWithoutWaitingAsync(db, write, no, cancellationToken);
                await PurchaseCostingAvailabilityGuard.LockActiveEpochWithoutWaitingAsync(
                    db, write.CompanyCode!, write.BranchCode!, cancellationToken);
            }

            // C35: the posting service re-validates stock identity and availability under lock.
            // C36/C45: an owned batch is reused only when the fingerprint still matches.
            if (cdn.ReturnStock)
            {
                if (db.Database.IsSqlServer() && _branchStockLock is not null && !branchLockHeld)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return PoCdnPostingItemResult.Failed(no, "The purchase document changed. Retry the document.");
                }

                var stockLines = cdn.Details.Where(d => d.IsStockReturn).ToList();
                var vrBatch = await PoCdnVrLock.LockByVrRefAsync(
                    db, _postingRepo, write.CompanyCode!, write.BranchCode!, no, cancellationToken);

                if (vrBatch is null)
                {
                    var batchNo = await _runningNumbers.GetNextAsync(
                        db, write.CompanyCode!, RunningNumberKeys.IvBatch, cancellationToken);
                    vrBatch = new IvTrxBatch
                    {
                        CompanyCode = write.CompanyCode!,
                        BranchCode = write.BranchCode!,
                        BatchNo = batchNo,
                        TrxDtTime = cdn.DocDate.Date,
                        TrxType = IvTrxTypes.VendorReturn,
                        BatchStatus = IvBatchStatuses.New,
                        RefNo = PoCdnSpRefs.ToVrRefNo(cdn.DocNo),
                        LocationCode = write.LocationCode,
                        CreatedDate = now,
                        CreatedBy = uid
                    };
                    AddVrBatchDetails(vrBatch, cdn, stockLines, write.CompanyCode!, write.BranchCode!, batchNo, Math.Max(1, cdn.CostingRevision));
                    vrBatch.SourceFingerprint = PoCdnCalc.ComputeSourceFingerprint(cdn.Details);
                    db.IvTrxBatches.Add(vrBatch);
                    await db.SaveChangesAsync(cancellationToken);
                }
                else if (string.Equals(vrBatch.BatchStatus, IvBatchStatuses.Posted, StringComparison.OrdinalIgnoreCase))
                {
                    // C36: idempotent retry — reuse only when the intent is unchanged.
                    if (!PoCdnCalc.IsValidFingerprint(vrBatch.SourceFingerprint))
                    {
                        await tx.RollbackAsync(cancellationToken);
                        return PoCdnPostingItemResult.Failed(
                            no, PoCdnReasonCodes.FingerprintMissing, "VR batch fingerprint is missing or invalid.");
                    }

                    if (!string.Equals(
                            vrBatch.SourceFingerprint,
                            PoCdnCalc.ComputeSourceFingerprint(cdn.Details),
                            StringComparison.Ordinal))
                    {
                        await tx.RollbackAsync(cancellationToken);
                        return PoCdnPostingItemResult.Failed(
                            no, PoCdnReasonCodes.FingerprintMismatch,
                            "Stock lines changed since the last post. Roll back the vendor return first.");
                    }

                    cdn.VrBatchNo = vrBatch.BatchNo;
                    goto FinancialCosting;
                }
                else
                {
                    var oldDetails = await _postingRepo.LoadDetailsForBatchAsync(db, vrBatch.Id, cancellationToken);
                    var nextDocumentRevision = Math.Max(
                        oldDetails.Count > 0 ? oldDetails.Max(d => d.DocumentRevision) : 1,
                        Math.Max(1, cdn.CostingRevision));
                    db.IvTrxBatchDetails.RemoveRange(oldDetails);
                    vrBatch.Details.Clear();
                    vrBatch.TrxDtTime = cdn.DocDate.Date;
                    AddVrBatchDetails(vrBatch, cdn, stockLines, write.CompanyCode!, write.BranchCode!, vrBatch.BatchNo, nextDocumentRevision);
                    vrBatch.SourceFingerprint = PoCdnCalc.ComputeSourceFingerprint(cdn.Details);
                    vrBatch.ModifiedDate = now;
                    vrBatch.ModifiedBy = uid;
                    await db.SaveChangesAsync(cancellationToken);
                }

                var stockReturnReplay = await _posting.PrepareStockReturnCdnReplayInTransactionAsync(
                    db, write.CompanyCode!, write.BranchCode!, vrBatch.BatchNo,
                    reversal: false, cancellationToken);
                if (stockReturnReplay.Error is not null)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return PoCdnPostingItemResult.Failed(no, stockReturnReplay.Error);
                }

                var ledger = await _posting.BeginPostingInTransactionAsync(
                    db, write.CompanyCode!, write.BranchCode!, vrBatch.BatchNo, false,
                    vrBatch.TrxDtTime, cancellationToken);
                if (ledger.Error is not null)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return PoCdnPostingItemResult.Failed(no, ledger.Error.Message);
                }
                activePosting = ledger.Context;
                if (ledger.Context is null)
                {
                    // Without a known branch lock, a later financial coordinator could
                    // invert lock ordering against the active-epoch range held here.
                    if (HasFinancialCosting && _branchStockLock is null)
                    {
                        await tx.RollbackAsync(cancellationToken);
                        return PoCdnPostingItemResult.Failed(no, "The purchase stock ledger is unavailable. Check the service configuration and retry.");
                    }
                    var unavailable = await PurchaseCostingAvailabilityGuard.EnsureLegacyAllowedAsync(
                        db, write.CompanyCode!, write.BranchCode!, cancellationToken);
                    if (unavailable is not null)
                    {
                        await tx.RollbackAsync(cancellationToken);
                        return PoCdnPostingItemResult.Failed(no, unavailable);
                    }
                }
                else if (_cdnCostAdjustments is null || _costAdjustments is null)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return PoCdnPostingItemResult.Failed(no, "Purchase costing services are unavailable for the active stock ledger. Contact your administrator before retrying.");
                }
                var core = stockReturnReplay.Plan is not null
                    ? await _posting.PostStockReturnCdnReplayInTransactionAsync(
                        ledger.Context,
                        db, write.CompanyCode!, write.BranchCode!, write.UserId!, vrBatch.BatchNo,
                        stockReturnReplay.Plan, cancellationToken)
                    : await _posting.PostStockOutInTransactionAsync(
                        ledger.Context,
                        db, write.CompanyCode!, write.BranchCode!, write.UserId!, vrBatch.BatchNo,
                        IvTrxTypes.VendorReturn, cancellationToken);
                if (!core.Succeeded)
                {
                    await tx.RollbackAsync(cancellationToken);
                    _logger.LogError(
                        "PoCdnPostFailed {DocNo} {VrBatchNo} {Error}",
                        no, vrBatch.BatchNo, core.ErrorMessage);
                    return PoCdnPostingItemResult.Failed(
                        no, core.ErrorMessage ?? "Vendor return post failed.");
                }
                vendorReturnLedgerContext = ledger.Context;
                vendorReturnResult = core;
                cdn.VrBatchNo = vrBatch.BatchNo;
            }
            else
            {
                // ReturnStock false: clean up any leftover NEW VR batch owned by this draft.
                var vrBatch = await PoCdnVrLock.LockByVrRefAsync(
                    db, _postingRepo, write.CompanyCode!, write.BranchCode!, no, cancellationToken);
                if (vrBatch is null)
                {
                    cdn.VrBatchNo = null;
                }
                else if (string.Equals(vrBatch.BatchStatus, IvBatchStatuses.Posted, StringComparison.OrdinalIgnoreCase))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return PoCdnPostingItemResult.Failed(
                        no, PoCdnReasonCodes.VrOrphan,
                        "Unexpected POSTED vendor-return batch exists. Contact administrator.");
                }
                else
                {
                    var removedHeader = await InventoryBatchRetention.ReleaseOwnedNewBatchAsync(
                        db, vrBatch, cancellationToken);
                    if (removedHeader)
                        cdn.VrBatchNo = null;
                }
            }

        FinancialCosting:
            (string? Error, ErpOperatorError? OperatorError) costing;
            if (vendorReturnLedgerContext is not null)
            {
                costing = await AppendCdnCostingAsync(
                    db, write, cdn, referencedInvoice, vendorReturnLedgerContext, cancellationToken);
            }
            else
            {
                costing = await PostCdnCostingAsync(
                    db, write, cdn, referencedInvoice, cancellationToken, replay);
            }
            if (costing.Error is not null)
            {
                await tx.RollbackAsync(cancellationToken);
                return costing.OperatorError is null
                    ? PoCdnPostingItemResult.Failed(no, costing.Error)
                    : PoCdnPostingItemResult.Failed(no, costing.Error, costing.OperatorError);
            }

            if (vendorReturnLedgerContext is not null)
            {
                await _posting.CompleteStockOutInTransactionAsync(
                    vendorReturnLedgerContext, vendorReturnResult!, cancellationToken);
                postingCompleted = true;
                TestHookAfterStockOut?.Invoke();
            }

        SetPosted:
            cdn.Status = PoCdnStatuses.Posted;
            cdn.PostedDate = now;
            cdn.PostedBy = uid;
            cdn.ModifiedDate = now;
            cdn.ModifiedBy = uid;
            TouchRowVersion(db, cdn);

            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return PoCdnPostingItemResult.Posted(no, cdn.VrBatchNo, vendorWarning);
        }
        catch (DbUpdateConcurrencyException)
        {
            await tx.RollbackAsync(cancellationToken);
            return PoCdnPostingItemResult.Failed(no, PoCdnReasonCodes.Concurrency, "Document was changed by another user.");
        }
        catch (SqlException ex) when (ex.Number is 1205 or 1222)
        {
            await tx.RollbackAsync(cancellationToken);
            return PoCdnPostingItemResult.Failed(no, "The purchase document is busy. Try again.");
        }
        catch (SqlException ex) when (ex.Number == 308)
        {
            await tx.RollbackAsync(cancellationToken);
            return PoCdnPostingItemResult.Failed(no, "A required purchase or costing index is missing. Check the database setup before retrying.");
        }
        catch (StockLedgerException ex)
        {
            await tx.RollbackAsync(cancellationToken);
            return PoCdnPostingItemResult.Failed(no, ex.Error.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "PoCdnPostFailed {DocNo}", no);
            await tx.RollbackAsync(cancellationToken);
            return PoCdnPostingItemResult.Failed(no, "Unable to post the document.");
        }
        finally
        {
            if (!postingCompleted)
                await _posting.AbortPostingInTransactionAsync(activePosting, CancellationToken.None);
        }
    }

    private async Task<string?> ValidateApprovedExchangeRateOnPostAsync(
        AppDbContext db,
        string companyCode,
        PoCdn cdn,
        CancellationToken cancellationToken)
    {
        var currency = (cdn.Currency ?? string.Empty).Trim().ToUpperInvariant();
        if (currency.Length == 0)
            return "Document currency is required before posting.";

        string? homeCurrency;
        if (db.Database.IsSqlServer())
        {
            var companies = await db.Companies.FromSqlInterpolated($@"SELECT * FROM dbo.Company WITH (HOLDLOCK, NOWAIT)
                WHERE CompanyCode = {companyCode}").AsNoTracking().ToArrayAsync(cancellationToken);
            homeCurrency = companies.SingleOrDefault()?.CurrencyCode;
        }
        else
        {
            homeCurrency = await db.Companies.AsNoTracking()
                .Where(x => x.CompanyCode == companyCode)
                .Select(x => x.CurrencyCode).SingleOrDefaultAsync(cancellationToken);
        }

        homeCurrency = (homeCurrency ?? string.Empty).Trim().ToUpperInvariant();
        if (homeCurrency.Length == 0)
            return $"Company {companyCode} has no configured base currency.";

        if (db.Database.IsSqlServer() && !string.Equals(currency, homeCurrency, StringComparison.OrdinalIgnoreCase))
        {
            // Protect the whole currency range, including newly inserted rate windows, until commit.
            // NOWAIT avoids waiting behind another writer while branch/source locks are held.
            await db.SaCurrRates.FromSqlInterpolated($@"SELECT * FROM dbo.SaCurrRate WITH (HOLDLOCK, NOWAIT, INDEX(IX_SaCurrRate_CurrCode_Dates))
                WHERE CurrCode = {currency}").AsNoTracking().ToArrayAsync(cancellationToken);
        }

        var approved = await _currencyRates.ResolveAsync(db, companyCode, currency, cdn.DocDate, cancellationToken);
        // SQL Server persists PoCdn.CurrRate as decimal(18,6); SQLite retains the eight-decimal resolved value.
        var expectedRate = approved.Succeeded && db.Database.IsSqlServer()
            ? decimal.Round(approved.Rate, 6, MidpointRounding.AwayFromZero)
            : approved.Rate;
        if (!approved.Succeeded || cdn.CurrRate <= 0m || cdn.CurrRate != expectedRate)
            return "The approved exchange rate changed or is unavailable. Edit and save the document before posting.";
        return null;
    }

    private async Task<(string? Error, ErpOperatorError? OperatorError)> AppendCdnCostingAsync(
        AppDbContext db,
        UserContext write,
        PoCdn cdn,
        PoInvoice? referencedInvoice,
        StockPostingContext context,
        CancellationToken cancellationToken)
    {
        if (_cdnCostAdjustments is null || _costAdjustments is null)
            return ("Purchase costing services are unavailable for the active stock ledger. Contact your administrator before retrying.", null);

        try
        {
            context.CostMethod = await _costMethods.ResolveAsync(
                db,
                write.CompanyCode!,
                write.BranchCode!,
                referencedInvoice?.DocDate ?? cdn.DocDate,
                cancellationToken);
            var result = await _cdnCostAdjustments.BuildAsync(
                db, cdn, referencedInvoice, context.CostMethod, cancellationToken);
            if (!result.Succeeded)
                return (result.Error ?? "Purchase CN/DN costing failed.", null);
            if (!cdn.ReturnStock && context.CostMethod is (StockCostMethods.MovingAverage or StockCostMethods.Fifo)
                && await HasUnreplayedCdnDependenciesAsync(db, write, context.Epoch.Id,
                    context.Posting.EffectiveAt, context.Posting.PostingSequence, cdn.DocNo, cdn.CostingRevision,
                    result.Adjustments, cancellationToken))
                return ("Cannot post this purchase credit/debit note while later stock costing needs replay.", null);

            await _costAdjustments.AppendInTransactionAsync(
                context, result.Adjustments, cancellationToken);
            return (null, null);
        }
        catch (StockLedgerException ex)
        {
            var reference = ErpOperatorErrors.NewReferenceId();
            _logger.LogWarning(ex,
                "Purchase CN/DN {DocNo} costing rejected: {Code} (ref {Reference})",
                cdn.DocNo, ex.Error.Code, reference);
            return (ex.Error.Message,
                ErpOperatorErrors.FromLedgerError(ex.Error, ErpErrorOrigin.Purchase,
                    ErpDocumentKind.PurchaseCreditDebitNote, cdn.DocNo, ErpErrorAction.Post, reference));
        }
    }

    private async Task<(string? Error, ErpOperatorError? OperatorError)> PostCdnCostingAsync(
        AppDbContext db,
        UserContext write,
        PoCdn cdn,
        PoInvoice? referencedInvoice,
        CancellationToken cancellationToken,
        CdnIssueReplayPlan? replay = null)
    {
        if (_stockCoordinator is null
            || _costPostingCommands is null
            || _costAdjustments is null
            || _cdnCostAdjustments is null)
        {
            var unavailable = await PurchaseCostingAvailabilityGuard.EnsureLegacyAllowedAsync(
                db, write.CompanyCode!, write.BranchCode!, cancellationToken);
            if (unavailable is null)
                TestHookAfterLegacyCostingCheck?.Invoke();
            return (unavailable, null);
        }

        var snapshot = new
        {
            cdn.DocNo,
            cdn.Type,
            cdn.DocDate,
            cdn.Currency,
            cdn.CurrRate,
            cdn.CostingRevision,
            cdn.InvNo,
            cdn.ReturnStock,
            cdn.ReasonCode,
            Lines = cdn.Details.OrderBy(x => x.Line).Select(x => new
            {
                x.Line,
                x.InvLineNo,
                x.ICode,
                x.StdQty,
                x.NetAmount,
                x.PoNo,
                x.PoRelNo,
                x.PoLineNo,
                x.IsStockReturn
            }).ToArray(),
            ReferencedInvoiceRevision = referencedInvoice?.CostingRevision
        };
        var command = _costPostingCommands.Create(new PurchaseCostPostingRequest(
            SourceDocumentType: "PO_CDN",
            SourceDocumentId: cdn.DocNo,
            SourceDocumentNo: cdn.DocNo,
            CostingRevision: cdn.CostingRevision,
            PostingRole: "PRIMARY",
            EffectiveAt: cdn.DocDate,
            SourceSnapshot: snapshot));
        var begin = await _stockCoordinator.BeginInTransactionAsync(db, command, cancellationToken);
        if (begin.Error is not null)
            return (begin.Error.Message, null);
        if (!begin.LedgerEnabled)
        {
            // Recheck under the epoch range lock before committing a legacy note.
            var unavailable = await PurchaseCostingAvailabilityGuard.EnsureLegacyAllowedAsync(
                db, write.CompanyCode!, write.BranchCode!, cancellationToken);
            if (unavailable is null)
                TestHookAfterLegacyCostingCheck?.Invoke();
            return (unavailable, null);
        }
        if (begin.WasReplay || begin.Context is null)
            return (null, null);

        var completed = false;
        try
        {
            if (replay is null)
            {
                var append = await AppendCdnCostingAsync(
                    db, write, cdn, referencedInvoice, begin.Context, cancellationToken);
                if (append.Error is not null)
                    return append;
                await _stockCoordinator.CompleteInTransactionAsync(begin.Context, cancellationToken);
            }
            else
            {
                begin.Context.CostMethod = await _costMethods.ResolveAsync(db, write.CompanyCode!, write.BranchCode!,
                    referencedInvoice!.DocDate, cancellationToken);
                var result = await _cdnCostAdjustments.BuildAsync(db, cdn, referencedInvoice,
                    begin.Context.CostMethod, cancellationToken);
                var methodMatches = replay.FifoReplay is not null
                    ? begin.Context.CostMethod == StockCostMethods.Fifo
                    : begin.Context.CostMethod == StockCostMethods.MovingAverage;
                if (!result.Succeeded || !methodMatches
                    || begin.Context.Epoch.Id != replay.EpochId || begin.Context.Posting.PostingSequence != replay.Watermark + 1
                    || result.Adjustments.Count != 1 || result.Adjustments.Single() != replay.InitialAdjustment)
                    return ("The historical purchase or stock evidence changed. Retry the document.", null);
                var required = replay.FifoReplay is not null
                    ? await PoInvoiceService.WriteCdnFifoReplayAsync(begin.Context, replay.Fingerprint,
                        replay.Watermark, replay.FifoReplay, replay.EffectiveAdjustment, cancellationToken)
                    : await PoInvoiceService.WriteInvoiceIssueReplayAsync(begin.Context, replay.Fingerprint,
                        replay.Watermark, replay.Replay!, replay.EffectiveAdjustment, cancellationToken);
                await _stockCoordinator.CompleteReplayInTransactionAsync(begin.Context, required, cancellationToken);
            }
            completed = true;
            return (null, null);
        }
        catch (StockLedgerException ex)
        {
            var reference = ErpOperatorErrors.NewReferenceId();
            _logger.LogWarning(ex,
                "Purchase CN/DN {DocNo} costing rejected: {Code} (ref {Reference})",
                cdn.DocNo, ex.Error.Code, reference);
            return (ex.Error.Message,
                ErpOperatorErrors.FromLedgerError(ex.Error, ErpErrorOrigin.Purchase,
                    ErpDocumentKind.PurchaseCreditDebitNote, cdn.DocNo, ErpErrorAction.Post, reference));
        }
        finally
        {
            if (!completed)
                await _stockCoordinator.AbortInTransactionAsync(begin.Context, CancellationToken.None);
        }
    }

    private async Task<(string? Error, ErpOperatorError? OperatorError)> RollbackCdnCostingAsync(
        AppDbContext db,
        UserContext write,
        PoCdn cdn,
        CancellationToken cancellationToken,
        CdnIssueReplayPlan? replay = null)
    {
        // A configured coordinator can still be operating before ledger activation.
        // Never treat a note with any primary ledger evidence as a legacy note.
        var activeLedgerRefusal = await PurchaseCostingAvailabilityGuard.EnsureLegacyAllowedAsync(
            db, write.CompanyCode!, write.BranchCode!, cancellationToken);
        if (activeLedgerRefusal is null)
        {
            var hasPrimaryEvidence = await db.StockPostings.AsNoTracking().AnyAsync(
                x => x.CompanyCode == write.CompanyCode
                     && x.BranchCode == write.BranchCode
                     && x.SourceModule == "PROCUREMENT"
                     && x.SourceDocumentType == "PO_CDN"
                     && x.SourceDocumentId == cdn.DocNo
                     && x.DocumentRevision == cdn.CostingRevision
                     && x.PostingRole == "PRIMARY", cancellationToken);
            return hasPrimaryEvidence
                ? ("The purchase note has stock ledger evidence but no active stock ledger. Contact your administrator before retrying.", null)
                : (null, null);
        }

        if (_stockCoordinator is null
            || _costPostingCommands is null
            || _costAdjustments is null
            || _cdnCostAdjustments is null)
            return (activeLedgerRefusal, null);

        var original = await db.StockPostings.AsNoTracking()
            .Where(x => x.CompanyCode == write.CompanyCode
                        && x.BranchCode == write.BranchCode
                        && x.SourceModule == "PROCUREMENT"
                        && x.SourceDocumentType == "PO_CDN"
                        && x.SourceDocumentId == cdn.DocNo
                        && x.DocumentRevision == cdn.CostingRevision
                        && x.PostingRole == "PRIMARY"
                        && x.SealedAtUtc != null)
            .OrderByDescending(x => x.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (original is null)
            return ($"No sealed Purchase CN/DN costing posting was found for {cdn.DocNo} revision {cdn.CostingRevision}.", null);

        var snapshot = new
        {
            cdn.DocNo,
            cdn.Type,
            cdn.DocDate,
            cdn.Currency,
            cdn.CurrRate,
            cdn.CostingRevision,
            cdn.InvNo,
            cdn.ReturnStock,
            cdn.ReasonCode,
            Lines = cdn.Details.OrderBy(x => x.Line).Select(x => new
            {
                x.Line,
                x.InvLineNo,
                x.ICode,
                x.StdQty,
                x.NetAmount,
                x.PoNo,
                x.PoRelNo,
                x.PoLineNo,
                x.IsStockReturn
            }).ToArray()
        };
        var command = _costPostingCommands.Create(new PurchaseCostPostingRequest(
            SourceDocumentType: "PO_CDN",
            SourceDocumentId: cdn.DocNo,
            SourceDocumentNo: cdn.DocNo,
            CostingRevision: cdn.CostingRevision,
            PostingRole: "REVERSAL",
            EffectiveAt: original.EffectiveAt,
            SourceSnapshot: snapshot,
            ReasonCode: "PO_CDN_ROLLBACK",
            ReasonText: "Reverse Purchase CN/DN costing posting.",
            ReversesPostingId: original.Id));
        var begin = await _stockCoordinator.BeginInTransactionAsync(db, command, cancellationToken);
        if (begin.Error is not null)
            return (begin.Error.Message, null);
        if (!begin.LedgerEnabled || begin.WasReplay || begin.Context is null)
            return (null, null);

        var completed = false;
        try
        {
            begin.Context.CostMethod = await _costMethods.ResolveAsync(
                db, write.CompanyCode!, write.BranchCode!, original.EffectiveAt, cancellationToken);
            var reversal = await _cdnCostAdjustments.ReverseAsync(
                db, cdn, original.Id, write.UserId!, cancellationToken);
            if (!reversal.Succeeded)
                return (reversal.Error ?? "Purchase CN/DN costing rollback failed.", null);
            if (replay is null && begin.Context.CostMethod is (StockCostMethods.MovingAverage or StockCostMethods.Fifo)
                && await HasUnreplayedCdnDependenciesAsync(db, write, original.LedgerEpochId,
                    original.EffectiveAt, original.PostingSequence, cdn.DocNo, cdn.CostingRevision,
                    reversal.Adjustments, cancellationToken))
                return ("Cannot roll back this purchase credit/debit note while later stock costing needs replay.", null);
            if (replay is null)
            {
                await _costAdjustments.AppendInTransactionAsync(
                    begin.Context, reversal.Adjustments, cancellationToken);
                await _stockCoordinator.CompleteInTransactionAsync(begin.Context, cancellationToken);
            }
            else
            {
                var methodMatches = replay.FifoReplay is not null
                    ? begin.Context.CostMethod == StockCostMethods.Fifo
                    : begin.Context.CostMethod == StockCostMethods.MovingAverage;
                if (!methodMatches || original.Id != replay.OriginalPostingId
                    || begin.Context.Epoch.Id != replay.EpochId || begin.Context.Posting.PostingSequence != replay.Watermark + 1
                    || reversal.Adjustments.Count != 1 || reversal.Adjustments.Single() != replay.InitialAdjustment)
                    return ("The historical purchase or stock evidence changed. Retry the document.", null);
                var required = replay.FifoReplay is not null
                    ? await PoInvoiceService.WriteCdnFifoReplayAsync(begin.Context, replay.Fingerprint,
                        replay.Watermark, replay.FifoReplay, replay.EffectiveAdjustment, cancellationToken)
                    : await PoInvoiceService.WriteInvoiceIssueReplayAsync(begin.Context, replay.Fingerprint,
                        replay.Watermark, replay.Replay!, replay.EffectiveAdjustment, cancellationToken);
                await _stockCoordinator.CompleteReplayInTransactionAsync(begin.Context, required, cancellationToken);
            }
            completed = true;
            return (null, null);
        }
        catch (StockLedgerException ex)
        {
            var reference = ErpOperatorErrors.NewReferenceId();
            _logger.LogWarning(ex,
                "Purchase CN/DN {DocNo} costing rollback rejected: {Code} (ref {Reference})",
                cdn.DocNo, ex.Error.Code, reference);
            return (ex.Error.Message,
                ErpOperatorErrors.FromLedgerError(ex.Error, ErpErrorOrigin.Purchase,
                    ErpDocumentKind.PurchaseCreditDebitNote, cdn.DocNo, ErpErrorAction.Rollback, reference));
        }
        finally
        {
            if (!completed)
                await _stockCoordinator.AbortInTransactionAsync(begin.Context, CancellationToken.None);
        }
    }

    private static async Task<bool> HasUnreplayedCdnDependenciesAsync(
        AppDbContext db, UserContext write, long epoch, DateTime effectiveAt, long sequence,
        string docNo, int costingRevision,
        IReadOnlyCollection<PurchaseCostAdjustmentRequest> adjustments, CancellationToken cancellationToken)
    {
        var items = adjustments.Where(a => a.TotalAdjustmentAmount != 0m || a.InventoryAdjustmentAmount != 0m)
            .Select(a => a.ItemCode).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (items.Length == 0)
            return false;
        var ownReplayFacts = await StockReplayPurchaseVarianceGenerationReader.ValidatedActiveFactIdsAsync(
            db, write.CompanyCode!, write.BranchCode!, docNo, costingRevision, cancellationToken, "PO_CDN");
        return await PurchaseReplayChronologyGuard.HasLaterCanceledSaleAsync(db, write.CompanyCode!, write.BranchCode!,
                epoch, effectiveAt, sequence, items, cancellationToken)
            || await PurchaseReplayChronologyGuard.HasLaterActiveWacCostAsync(db, write.CompanyCode!, write.BranchCode!,
                epoch, effectiveAt, sequence, items, cancellationToken, ownReplayFacts);
    }

    private async Task<long?> FindVendorReturnPostingIdAsync(
        AppDbContext db,
        UserContext write,
        int batchNo,
        CancellationToken cancellationToken) =>
        await db.IvTrxHistories.AsNoTracking()
            .Where(x => x.CompanyCode == write.CompanyCode
                        && x.BranchCode == write.BranchCode
                        && x.BatchNo == batchNo
                        && x.EntryRole == "ORIGINAL"
                        && x.StockPostingId != null
                        && !db.IvTrxHistories.Any(r => r.ReversesHistoryId == x.Id))
            .OrderByDescending(x => x.StockPostingId)
            .Select(x => x.StockPostingId)
            .FirstOrDefaultAsync(cancellationToken);

    public async Task<PoCdnOperationResult> RollbackAsync(
        IReadOnlyList<PoCdnKeyedRequest> items,
        CancellationToken cancellationToken = default)
    {
        if (items is null || items.Count == 0)
        {
            return PoCdnOperationResult.FailValidation("At least one document is required.");
        }

        if (items.Count > PoCdnLimits.MaxPostSelection)
        {
            return PoCdnOperationResult.FailValidation(
                $"Select at most {PoCdnLimits.MaxPostSelection} documents.");
        }

        var write = ValidateWriteContext();
        if (write.Error is not null)
        {
            return PoCdnOperationResult.Fail(write.Error);
        }

        var results = new List<PoCdnPostingItemResult>();
        foreach (var item in items)
        {
            results.Add(await RollbackOneAsync(write, item, cancellationToken));
        }

        return PoCdnOperationResult.OkPosting(results);
    }

    private async Task<PoCdnPostingItemResult> RollbackOneAsync(
        UserContext write,
        PoCdnKeyedRequest item,
        CancellationToken cancellationToken)
    {
        var no = (item.DocNo ?? string.Empty).Trim();
        var replay = await PreviewCdnIssueReplayAsync(write, no, posting: false, cancellationToken);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        StockPostingContext? activePosting = null;
        var postingCompleted = false;
        var branchLockHeld = false;
        try
        {
            if (replay is not null)
            {
                await _branchStockLock!.AcquireAsync(db, write.CompanyCode!, write.BranchCode!, cancellationToken);
                branchLockHeld = true;
                if (db.Database.IsSqlServer() && !await LockCdnReplaySourcesAsync(db, write, no, replay, cancellationToken))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return PoCdnPostingItemResult.Failed(no, "The purchase evidence changed. Retry the document.");
                }
            }
            else
            {
                await (_branchStockLock ?? new BranchStockTransactionLock())
                    .AcquireAsync(db, write.CompanyCode!, write.BranchCode!, cancellationToken);
                branchLockHeld = true;
            }
            if (branchLockHeld && replay is null && db.Database.IsSqlServer())
                await LockCdnWithoutWaitingAsync(db, write, no, cancellationToken);
            var cdn = await _cdns.LockForUpdateAsync(
                db, write.CompanyCode!, write.BranchCode!, no, cancellationToken);
            if (cdn is null)
            {
                await tx.RollbackAsync(cancellationToken);
                return PoCdnPostingItemResult.Failed(no, "Document was not found.");
            }

            if (cdn.DeletedAtUtc is not null)
            {
                await tx.RollbackAsync(cancellationToken);
                return PoCdnPostingItemResult.Failed(
                    no, TransactionLifecycleGuard.ArchivedError(cdn.DeletedAtUtc, "This document")!);
            }

            if (!await CanAsync(cdn.Type, PermissionCodes.Rollback, cancellationToken))
            {
                await tx.RollbackAsync(cancellationToken);
                return PoCdnPostingItemResult.Failed(no, "Not authorized.");
            }

            // C11: Phase 1 has no accounting and no MyInvois, so an operational rollback is allowed.
            if (!string.Equals(cdn.Status, PoCdnStatuses.Posted, StringComparison.OrdinalIgnoreCase))
            {
                await tx.RollbackAsync(cancellationToken);
                return PoCdnPostingItemResult.Failed(no, "Only POSTED documents can be rolled back.");
            }

            if (item.RowVersion is { Length: > 0 } && !RowVersionsEqual(cdn.RowVersion, item.RowVersion))
            {
                await tx.RollbackAsync(cancellationToken);
                return PoCdnPostingItemResult.Failed(no, PoCdnReasonCodes.Concurrency, "Document was changed by another user.");
            }

            if (await IvPeriodCloseGuard.EnsureOpenAsync(
                    db, write.CompanyCode!, write.BranchCode!, cdn.DocDate, cancellationToken)
                is string rollbackPeriodError)
            {
                await tx.RollbackAsync(cancellationToken);
                return PoCdnPostingItemResult.Failed(no, rollbackPeriodError);
            }

            if (replay is not null)
            {
                await db.Entry(cdn).Collection(x => x.Details).LoadAsync(cancellationToken);
                var invoice = await _invoices.LockForUpdateAsync(db, write.CompanyCode!, write.BranchCode!,
                    replay.InvoiceNo, cancellationToken);
                if (invoice is not null)
                    await db.Entry(invoice).Collection(x => x.Details).LoadAsync(cancellationToken);
                var lockedPlan = invoice is null ? null
                    : await PlanCdnIssueReplayAsync(db, cdn, invoice, posting: false, cancellationToken);
                if (lockedPlan is null || lockedPlan.Fingerprint != replay.Fingerprint)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return PoCdnPostingItemResult.Failed(no, "The historical purchase or stock evidence changed. Retry the document.");
                }
            }

            var now = DateTime.UtcNow;
            var uid = Truncate(write.UserId, 20);
            var costingHandled = false;

            // C7/C31: roll back only the VR batch owned by this CN, exactly once.
            if (branchLockHeld && db.Database.IsSqlServer())
            {
                await LockVendorReturnWithoutWaitingAsync(db, write, no, cancellationToken);
                await PurchaseCostingAvailabilityGuard.LockActiveEpochWithoutWaitingAsync(
                    db, write.CompanyCode!, write.BranchCode!, cancellationToken);
            }
            var vrBatch = await PoCdnVrLock.LockByVrRefAsync(
                db, _postingRepo, write.CompanyCode!, write.BranchCode!, no, cancellationToken);
            if (cdn.ReturnStock && (vrBatch is null
                    || !string.Equals(vrBatch.BatchStatus, IvBatchStatuses.Posted, StringComparison.OrdinalIgnoreCase)))
            {
                var activeLedger = await PurchaseCostingAvailabilityGuard.EnsureLegacyAllowedAsync(
                    db, write.CompanyCode!, write.BranchCode!, cancellationToken);
                if (activeLedger is not null)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return PoCdnPostingItemResult.Failed(no, "The posted vendor return evidence is missing. Contact your administrator before retrying.");
                }
            }
            if (vrBatch is not null
                && string.Equals(vrBatch.BatchStatus, IvBatchStatuses.Posted, StringComparison.OrdinalIgnoreCase))
            {
                if (db.Database.IsSqlServer() && _branchStockLock is not null && !branchLockHeld)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return PoCdnPostingItemResult.Failed(no, "The purchase document changed. Retry the document.");
                }

                var stockReturnReplay = await _posting.PrepareStockReturnCdnReplayInTransactionAsync(
                    db, write.CompanyCode!, write.BranchCode!, vrBatch.BatchNo,
                    reversal: true, cancellationToken);
                if (stockReturnReplay.Error is not null)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return PoCdnPostingItemResult.Failed(no, stockReturnReplay.Error);
                }

                var primaryVendorReturnPostingId = await FindVendorReturnPostingIdAsync(
                    db, write, vrBatch.BatchNo, cancellationToken);
                var effectiveAt = stockReturnReplay.OriginalEffectiveAt
                    ?? await ErpWeb.Core.StockLedger.StockBusinessTime.NowAsync(
                        db, write.CompanyCode!, cancellationToken);
                var ledger = await _posting.BeginPostingInTransactionAsync(
                    db, write.CompanyCode!, write.BranchCode!, vrBatch.BatchNo, true,
                    effectiveAt, cancellationToken);
                if (ledger.Error is not null)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return PoCdnPostingItemResult.Failed(no, ledger.Error.Message);
                }
                activePosting = ledger.Context;
                if (ledger.Context is null)
                {
                    var unavailable = await PurchaseCostingAvailabilityGuard.EnsureLegacyAllowedAsync(
                        db, write.CompanyCode!, write.BranchCode!, cancellationToken);
                    if (unavailable is not null)
                    {
                        await tx.RollbackAsync(cancellationToken);
                        return PoCdnPostingItemResult.Failed(no, unavailable);
                    }
                }
                else if (_cdnCostAdjustments is null || _costAdjustments is null)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return PoCdnPostingItemResult.Failed(no, "Purchase costing services are unavailable for the active stock ledger. Contact your administrator before retrying.");
                }
                var core = stockReturnReplay.Plan is not null
                    ? await _posting.RollBackStockReturnCdnReplayInTransactionAsync(
                        ledger.Context,
                        db, write.CompanyCode!, write.BranchCode!, write.UserId!, vrBatch.BatchNo,
                        stockReturnReplay.Plan, cancellationToken)
                    : await _posting.RollBackStockOutInTransactionAsync(
                        ledger.Context,
                        db, write.CompanyCode!, write.BranchCode!, write.UserId!, vrBatch.BatchNo,
                        IvTrxTypes.VendorReturn, cancellationToken);
                if (!core.Succeeded)
                {
                    await tx.RollbackAsync(cancellationToken);
                    _logger.LogError(
                        "PoCdnRollbackFailed {DocNo} {VrBatchNo} {Error}",
                        no, vrBatch.BatchNo, core.ErrorMessage);
                    return PoCdnPostingItemResult.Failed(
                        no, core.ErrorMessage ?? "Vendor return rollback failed.");
                }

                if (ledger.Context is not null)
                {
                    if (_cdnCostAdjustments is not null && _costAdjustments is not null)
                    {
                        if (primaryVendorReturnPostingId is not long primaryId || primaryId <= 0)
                        {
                            await tx.RollbackAsync(cancellationToken);
                            return PoCdnPostingItemResult.Failed(
                                no,
                                "The posted vendor-return ledger has no primary stock-posting identity for costing rollback.");
                        }

                        var reversal = await _cdnCostAdjustments.ReverseAsync(
                            db, cdn, primaryId, write.UserId!, cancellationToken);
                        if (!reversal.Succeeded)
                        {
                            await tx.RollbackAsync(cancellationToken);
                            return PoCdnPostingItemResult.Failed(
                                no, reversal.Error ?? "Purchase CN/DN costing rollback failed.");
                        }

                        ledger.Context.CostMethod = await _costMethods.ResolveAsync(
                            db, write.CompanyCode!, write.BranchCode!, cdn.DocDate, cancellationToken);
                        await _costAdjustments.AppendInTransactionAsync(
                            ledger.Context, reversal.Adjustments, cancellationToken);
                    }

                    await _posting.CompleteStockOutInTransactionAsync(ledger.Context, core, cancellationToken);
                    postingCompleted = true;
                    costingHandled = true;
                }

                TestHookAfterStockRollback?.Invoke();
            }

            if (!cdn.ReturnStock)
            {
                var hasFinancialPosting = _stockCoordinator is not null
                    && await db.StockPostings.AsNoTracking().AnyAsync(
                        x => x.CompanyCode == write.CompanyCode
                             && x.BranchCode == write.BranchCode
                             && x.SourceModule == "PROCUREMENT"
                             && x.SourceDocumentType == "PO_CDN"
                             && x.SourceDocumentId == cdn.DocNo
                             && x.DocumentRevision == cdn.CostingRevision
                             && x.PostingRole == "PRIMARY"
                             && x.SealedAtUtc != null,
                        cancellationToken);
                var costing = await RollbackCdnCostingAsync(
                    db, write, cdn, cancellationToken, replay);
                if (costing.Error is not null)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return costing.OperatorError is null
                        ? PoCdnPostingItemResult.Failed(no, costing.Error)
                        : PoCdnPostingItemResult.Failed(no, costing.Error, costing.OperatorError);
                }

                costingHandled |= hasFinancialPosting;
            }

            cdn.Status = PoCdnStatuses.New;
            cdn.PostedDate = null;
            cdn.PostedBy = null;
            if (costingHandled)
                cdn.CostingRevision = checked(cdn.CostingRevision + 1);
            cdn.RollbackDate = now;
            cdn.RollbackBy = uid;
            cdn.ModifiedDate = now;
            cdn.ModifiedBy = uid;
            TouchRowVersion(db, cdn);

            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return PoCdnPostingItemResult.RolledBack(no);
        }
        catch (DbUpdateConcurrencyException)
        {
            await tx.RollbackAsync(cancellationToken);
            return PoCdnPostingItemResult.Failed(no, PoCdnReasonCodes.Concurrency, "Document was changed by another user.");
        }
        catch (SqlException ex) when (ex.Number is 1205 or 1222)
        {
            await tx.RollbackAsync(cancellationToken);
            return PoCdnPostingItemResult.Failed(no, "The purchase document is busy. Try again.");
        }
        catch (SqlException ex) when (ex.Number == 308)
        {
            await tx.RollbackAsync(cancellationToken);
            return PoCdnPostingItemResult.Failed(no, "A required purchase or costing index is missing. Check the database setup before retrying.");
        }
        catch (StockLedgerException ex)
        {
            await tx.RollbackAsync(cancellationToken);
            return PoCdnPostingItemResult.Failed(no, ex.Error.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "PoCdnRollbackFailed {DocNo}", no);
            await tx.RollbackAsync(cancellationToken);
            return PoCdnPostingItemResult.Failed(no, "Unable to roll back the document.");
        }
        finally
        {
            if (!postingCompleted)
                await _posting.AbortPostingInTransactionAsync(activePosting, CancellationToken.None);
        }
    }

    // ─────────────────────────── Invoice picker / copy ───────────────────────────

    public async Task<PoCdnOperationResult> SearchPostedInvoicesAsync(
        string vendorCode,
        string? searchText,
        CancellationToken cancellationToken = default)
    {
        var context = ValidateUserContext();
        if (context.Error is not null)
        {
            return PoCdnOperationResult.Fail(context.Error);
        }

        var vendor = (vendorCode ?? string.Empty).Trim();
        if (vendor.Length == 0)
        {
            return PoCdnOperationResult.FailValidation("Vendor is required.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var term = (searchText ?? string.Empty).Trim();

        var query = db.PoInvoices.AsNoTracking()
            .Where(x => x.CompanyCode == context.CompanyCode
                        && x.BranchCode == context.BranchCode
                        && x.DeletedAtUtc == null
                        && x.Type == PoInvoiceTypes.Invoice
                        && x.Status == PoInvoiceStatuses.Posted
                        && x.VendorCode == vendor);

        if (term.Length > 0)
        {
            query = query.Where(x =>
                x.DocNo.Contains(term)
                || (x.InvNo != null && x.InvNo.Contains(term)));
        }

        var rows = await query
            .OrderByDescending(x => x.DocDate)
            .ThenByDescending(x => x.DocNo)
            .Take(50)
            .Select(x => new PoCdnInvoicePickerRow
            {
                InvNo = x.DocNo,
                InvDate = x.DocDate,
                VendorCode = x.VendorCode,
                VendorName = x.VendorName,
                TotAmnt = x.TotAmnt
            })
            .ToListAsync(cancellationToken);

        return PoCdnOperationResult.OkInvoicePicker(rows);
    }

    public async Task<PoCdnOperationResult> GetInvoiceLinesAsync(
        string invNo,
        string? excludeDocNo,
        CancellationToken cancellationToken = default)
    {
        var context = ValidateUserContext();
        if (context.Error is not null)
        {
            return PoCdnOperationResult.Fail(context.Error);
        }

        var no = (invNo ?? string.Empty).Trim();
        if (no.Length == 0)
        {
            return PoCdnOperationResult.FailValidation("Invoice number is required.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var invoice = await _invoices.GetWithDetailsAsync(
            db, context.CompanyCode!, context.BranchCode!, no, cancellationToken);
        if (invoice is null || invoice.DeletedAtUtc is not null)
        {
            return PoCdnOperationResult.Fail($"Invoice {no} was not found.", PoCdnErrorKind.NotFound);
        }

        // C34/C41: consumption by other NEW/POSTED CNs, so the picker shows the true remaining.
        var consumption = await _cdns.ListSourceLineUsageAsync(
            db, context.CompanyCode!, context.BranchCode!, no, excludeDocNo, cancellationToken);

        var rows = invoice.Details
            .OrderBy(d => d.Line)
            .Select(d =>
            {
                var usedQty = consumption.Where(x => x.InvLineNo == d.Line).Sum(x => x.StdQty);
                var usedAmount = consumption.Where(x => x.InvLineNo == d.Line).Sum(x => x.Amount);
                return new PoCdnInvoiceLinePickerRow
                {
                    Line = d.Line,
                    ICode = d.ICode,
                    IDesc = d.IDesc,
                    Qty = d.Qty,
                    StdQty = d.StdQty,
                    StdCustPSize = d.StdCustPsize,
                    UnitPrice = d.UnitPrice,
                    Amount = d.Amount,
                    NetAmount = d.NetAmount,
                    TaxGroup = d.TaxGroup,
                    IsInclusive = d.IsInclusive,
                    ItemGlCode = d.ItemGlCode,
                    PoNo = d.PoNo,
                    PoRelNo = d.PoRelNo,
                    PoLineNo = d.PoLineNo,
                    RemainingStdQty = PoCdnCalc.Qty(d.StdQty - usedQty),
                    RemainingAmount = PoCdnCalc.Money(d.Amount - usedAmount)
                };
            })
            .ToList();

        return PoCdnOperationResult.OkInvoiceLines(rows);
    }

    public async Task<PoCdnOperationResult> CopyFromInvoiceAsync(
        string invNo,
        CancellationToken cancellationToken = default)
    {
        var context = ValidateUserContext();
        if (context.Error is not null)
        {
            return PoCdnOperationResult.Fail(context.Error);
        }

        var no = (invNo ?? string.Empty).Trim();
        if (no.Length == 0)
        {
            return PoCdnOperationResult.FailValidation("Invoice number is required.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var invoice = await _invoices.GetWithDetailsAsync(
            db, context.CompanyCode!, context.BranchCode!, no, cancellationToken);
        if (invoice is null || invoice.DeletedAtUtc is not null
            || !string.Equals(invoice.Type, PoInvoiceTypes.Invoice, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(invoice.Status, PoInvoiceStatuses.Posted, StringComparison.OrdinalIgnoreCase))
        {
            return PoCdnOperationResult.Fail("A posted purchase invoice is required.", PoCdnErrorKind.NotFound);
        }

        // C5: this path creates a PoCdn CN. It must never create a PoInvoice.Type=CN quantity correction.
        var document = new PoCdnDocument
        {
            DocNo = string.Empty,
            DocDate = _dates.Today.Date,
            Status = PoCdnStatuses.New,
            Type = PoCdnTypes.CreditNote,
            InvNo = invoice.DocNo,
            ReturnStock = false,
            VendorCode = invoice.VendorCode,
            VendorName = invoice.VendorName,
            Currency = invoice.Currency,
            CurrRate = invoice.CurrRate,
            PayCode = invoice.PayCode,
            TaxGrCode = invoice.TaxGrCode,
            ProjId = invoice.ProjId,
            Dept = invoice.Dept,
            InvAddress1 = invoice.InvAddress1,
            InvAddress2 = invoice.InvAddress2,
            InvAddress3 = invoice.InvAddress3,
            InvAddress4 = invoice.InvAddress4,
            InvCity = invoice.City,
            InvState = invoice.State,
            InvPostalCode = invoice.PostalCode,
            InvCountry = invoice.Country,
            InvTel = invoice.Tel,
            InvFax = invoice.Fax,
            Lines = invoice.Details.OrderBy(d => d.Line).Select(d => new PoCdnLineDto
            {
                Line = d.Line,
                InvLineNo = d.Line,
                IsStockReturn = false,
                ICode = d.ICode,
                IDesc = d.IDesc,
                Qty = d.Qty,
                StdQty = d.StdQty,
                StdCustPSize = d.StdCustPsize,
                SellingUom = d.SellingUom,
                StdUom = d.StdUom,
                UnitPrice = d.UnitPrice,
                ItemDiscount = d.ItemDiscount,
                ItemDiscount1 = d.ItemDiscount1,
                IDiscountType = d.IDiscountType,
                IDiscountType1 = d.IDiscountType1,
                IsInclusive = d.IsInclusive,
                TaxGroup = d.TaxGroup,
                ItemGlCode = d.ItemGlCode,
                PoNo = d.PoNo,
                PoRelNo = d.PoRelNo,
                PoLineNo = d.PoLineNo
            }).ToList()
        };

        return PoCdnOperationResult.OkDocument(document);
    }

    public async Task<PoCdnOperationResult> SearchPostedInvoicesAsync(
        string type,
        string vendorCode,
        string? searchText,
        CancellationToken cancellationToken = default)
    {
        var family = TryNormalizeCdnFamily(type, out var familyError);
        if (familyError is not null)
        {
            return familyError;
        }

        var context = ValidateUserContext();
        if (context.Error is not null)
        {
            return PoCdnOperationResult.Fail(context.Error);
        }

        if (!await CanAsync(family, PermissionCodes.Access, cancellationToken))
        {
            return PoCdnOperationResult.Fail("Not authorized.", PoCdnErrorKind.Authorization);
        }

        var vendor = (vendorCode ?? string.Empty).Trim();
        if (vendor.Length == 0)
        {
            return PoCdnOperationResult.FailValidation("Vendor is required.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var term = (searchText ?? string.Empty).Trim();

        var query = db.PoInvoices.AsNoTracking()
            .Where(x => x.CompanyCode == context.CompanyCode
                        && x.BranchCode == context.BranchCode
                        && x.DeletedAtUtc == null
                        && x.Type == PoInvoiceTypes.Invoice
                        && x.Status == PoInvoiceStatuses.Posted
                        && x.VendorCode == vendor);

        if (term.Length > 0)
        {
            query = query.Where(x =>
                x.DocNo.Contains(term)
                || (x.InvNo != null && x.InvNo.Contains(term)));
        }

        var rows = await query
            .OrderByDescending(x => x.DocDate)
            .ThenByDescending(x => x.DocNo)
            .Take(50)
            .Select(x => new PoCdnInvoicePickerRow
            {
                InvNo = x.DocNo,
                InvDate = x.DocDate,
                VendorCode = x.VendorCode,
                VendorName = x.VendorName,
                TotAmnt = x.TotAmnt,
                SupplierInvNo = x.InvNo,
                Currency = x.Currency
            })
            .ToListAsync(cancellationToken);

        return PoCdnOperationResult.OkInvoicePicker(rows);
    }

    public async Task<PoCdnOperationResult> GetPostedInvoiceSourceAsync(
        string type,
        string internalPiDocNo,
        string? expectedVendorCode,
        CancellationToken cancellationToken = default)
    {
        var family = TryNormalizeCdnFamily(type, out var familyError);
        if (familyError is not null)
        {
            return familyError;
        }

        var context = ValidateUserContext();
        if (context.Error is not null)
        {
            return PoCdnOperationResult.Fail(context.Error);
        }

        if (!await CanAsync(family, PermissionCodes.Access, cancellationToken))
        {
            return PoCdnOperationResult.Fail("Not authorized.", PoCdnErrorKind.Authorization);
        }

        var no = (internalPiDocNo ?? string.Empty).Trim();
        if (no.Length == 0)
        {
            return PoCdnOperationResult.FailValidation("Invoice number is required.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var invoice = await db.PoInvoices.AsNoTracking()
            .FirstOrDefaultAsync(
                x => x.CompanyCode == context.CompanyCode
                     && x.BranchCode == context.BranchCode
                     && x.DocNo == no,
                cancellationToken);

        if (invoice is null
            || invoice.DeletedAtUtc is not null
            || !string.Equals(invoice.Type, PoInvoiceTypes.Invoice, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(invoice.Status, PoInvoiceStatuses.Posted, StringComparison.OrdinalIgnoreCase))
        {
            return PoCdnOperationResult.Fail("A posted purchase invoice is required.", PoCdnErrorKind.NotFound);
        }

        var expectedVendor = (expectedVendorCode ?? string.Empty).Trim();
        if (expectedVendor.Length > 0
            && !string.Equals(invoice.VendorCode, expectedVendor, StringComparison.OrdinalIgnoreCase))
        {
            return PoCdnOperationResult.Fail("The invoice does not belong to the selected vendor.", PoCdnErrorKind.NotFound);
        }

        return PoCdnOperationResult.OkPostedInvoiceSource(new PoCdnInvoicePickerRow
        {
            InvNo = invoice.DocNo,
            InvDate = invoice.DocDate,
            VendorCode = invoice.VendorCode,
            VendorName = invoice.VendorName,
            TotAmnt = invoice.TotAmnt,
            SupplierInvNo = invoice.InvNo,
            Currency = invoice.Currency
        });
    }

    public async Task<PoCdnOperationResult> GetInvoiceLinesAsync(
        string type,
        string internalPiDocNo,
        string? excludeDocNo,
        string expectedVendorCode,
        CancellationToken cancellationToken = default)
    {
        var family = TryNormalizeCdnFamily(type, out var familyError);
        if (familyError is not null)
        {
            return familyError;
        }

        var context = ValidateUserContext();
        if (context.Error is not null)
        {
            return PoCdnOperationResult.Fail(context.Error);
        }

        if (!await CanAsync(family, PermissionCodes.Access, cancellationToken))
        {
            return PoCdnOperationResult.Fail("Not authorized.", PoCdnErrorKind.Authorization);
        }

        var no = (internalPiDocNo ?? string.Empty).Trim();
        if (no.Length == 0)
        {
            return PoCdnOperationResult.FailValidation("Invoice number is required.");
        }

        var vendor = (expectedVendorCode ?? string.Empty).Trim();
        if (vendor.Length == 0)
        {
            return PoCdnOperationResult.FailValidation("Vendor is required.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var invoice = await _invoices.GetWithDetailsAsync(
            db, context.CompanyCode!, context.BranchCode!, no, cancellationToken);
        if (invoice is null
            || invoice.DeletedAtUtc is not null
            || !string.Equals(invoice.Type, PoInvoiceTypes.Invoice, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(invoice.Status, PoInvoiceStatuses.Posted, StringComparison.OrdinalIgnoreCase))
        {
            return PoCdnOperationResult.Fail("A posted purchase invoice is required.", PoCdnErrorKind.NotFound);
        }

        if (!string.Equals(invoice.VendorCode, vendor, StringComparison.OrdinalIgnoreCase))
        {
            return PoCdnOperationResult.Fail("The invoice does not belong to the selected vendor.", PoCdnErrorKind.NotFound);
        }

        string? usageExclude = null;
        var exclude = (excludeDocNo ?? string.Empty).Trim();
        if (exclude.Length > 0)
        {
            if (!string.Equals(family, PoCdnTypes.CreditNote, StringComparison.OrdinalIgnoreCase))
            {
                return PoCdnOperationResult.FailValidation(
                    "Debit notes cannot exclude other credit-note consumption.");
            }

            if (!await CanAsync(family, PermissionCodes.Edit, cancellationToken))
            {
                return PoCdnOperationResult.Fail("Not authorized.", PoCdnErrorKind.Authorization);
            }

            var host = await db.PoCdns.AsNoTracking()
                .FirstOrDefaultAsync(
                    x => x.CompanyCode == context.CompanyCode
                         && x.BranchCode == context.BranchCode
                         && x.DocNo == exclude,
                    cancellationToken);

            if (host is null
                || !string.Equals(host.Type, PoCdnTypes.CreditNote, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(host.Status, PoCdnStatuses.New, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(host.InvNo, no, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(host.VendorCode, vendor, StringComparison.OrdinalIgnoreCase))
            {
                return PoCdnOperationResult.FailValidation(
                    "The excluded document is not an editable credit note for this invoice.");
            }

            usageExclude = exclude;
        }

        var consumption = await _cdns.ListSourceLineUsageAsync(
            db, context.CompanyCode!, context.BranchCode!, no, usageExclude, cancellationToken);

        var rows = invoice.Details
            .OrderBy(d => d.Line)
            .Select(d => MapInvoiceLinePickerRow(d, consumption))
            .ToList();

        return PoCdnOperationResult.OkInvoiceLines(rows);
    }

    private static string TryNormalizeCdnFamily(string? type, out PoCdnOperationResult? error)
    {
        var family = PoCdnCalc.NormalizeType(type);
        if (family is not (PoCdnTypes.CreditNote or PoCdnTypes.DebitNote))
        {
            error = PoCdnOperationResult.FailValidation("Document type must be CN or DN.");
            return string.Empty;
        }

        error = null;
        return family;
    }

    private static PoCdnInvoiceLinePickerRow MapInvoiceLinePickerRow(
        PoInvoiceDetail d,
        IReadOnlyList<PoCdnSourceLineUsageRow> consumption)
    {
        var usedQty = consumption.Where(x => x.InvLineNo == d.Line).Sum(x => x.StdQty);
        var usedAmount = consumption.Where(x => x.InvLineNo == d.Line).Sum(x => x.Amount);
        var unsupported = DescribeUnsupportedInvoiceLineFields(d);
        return new PoCdnInvoiceLinePickerRow
        {
            Line = d.Line,
            ICode = d.ICode,
            IDesc = d.IDesc,
            Qty = d.Qty,
            StdQty = d.StdQty,
            StdCustPSize = d.StdCustPsize,
            UnitPrice = d.UnitPrice,
            Amount = d.Amount,
            NetAmount = d.NetAmount,
            TaxGroup = d.TaxGroup,
            IsInclusive = d.IsInclusive,
            ItemGlCode = d.ItemGlCode,
            PoNo = d.PoNo,
            PoRelNo = d.PoRelNo,
            PoLineNo = d.PoLineNo,
            ItemDiscount = d.ItemDiscount,
            ItemDiscount1 = d.ItemDiscount1,
            IDiscountType = d.IDiscountType,
            IDiscountType1 = d.IDiscountType1,
            StdUom = d.StdUom,
            SellingUom = d.SellingUom,
            ItemDiscount2 = d.ItemDiscount2,
            ItemDiscount3 = d.ItemDiscount3,
            Discount = d.Discount,
            UnsupportedSourceFields = unsupported,
            RemainingStdQty = PoCdnCalc.Qty(d.StdQty - usedQty),
            RemainingAmount = PoCdnCalc.Money(d.Amount - usedAmount)
        };
    }

    private static string? DescribeUnsupportedInvoiceLineFields(PoInvoiceDetail d)
    {
        var parts = new List<string>();
        if (d.ItemDiscount2 != 0m)
        {
            parts.Add("ItemDiscount2");
        }

        if (d.ItemDiscount3 != 0m)
        {
            parts.Add("ItemDiscount3");
        }

        if (d.StdCustPsize <= 0m)
        {
            parts.Add("pack size");
        }

        return parts.Count == 0 ? null : string.Join(", ", parts);
    }

    // ─────────────────────────── Reservation reporting ───────────────────────────

    public async Task<PoCdnOperationResult> GetInvoiceReservationsAsync(
        string invNo,
        string? excludeDocNo,
        CancellationToken cancellationToken = default)
    {
        var context = ValidateUserContext();
        if (context.Error is not null)
        {
            return PoCdnOperationResult.Fail(context.Error);
        }

        var no = (invNo ?? string.Empty).Trim();
        if (no.Length == 0)
        {
            return PoCdnOperationResult.FailValidation("Invoice number is required.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var invoice = await db.PoInvoices.AsNoTracking().FirstOrDefaultAsync(
            x => x.CompanyCode == context.CompanyCode && x.BranchCode == context.BranchCode && x.DocNo == no,
            cancellationToken);
        if (invoice is null)
        {
            return PoCdnOperationResult.Fail($"Invoice {no} was not found.", PoCdnErrorKind.NotFound);
        }

        var rows = await _cdns.ListOtherCreditNotesAsync(
            db, context.CompanyCode!, context.BranchCode!, no, excludeDocNo, cancellationToken);

        var posted = PoCdnCalc.SumMoney(rows.Where(x => !x.IsDraft).Select(x => x.TotAmnt));
        var draft = PoCdnCalc.SumMoney(rows.Where(x => x.IsDraft).Select(x => x.TotAmnt));
        var remaining = PoCdnCalc.Money(invoice.TotAmnt - posted - draft);

        var details = await db.PoCdns.AsNoTracking()
            .Where(x => x.CompanyCode == context.CompanyCode
                        && x.BranchCode == context.BranchCode
                        && x.InvNo == no
                        && x.DeletedAtUtc == null
                        && (x.Status == PoCdnStatuses.New || x.Status == PoCdnStatuses.Posted))
            .Where(x => excludeDocNo == null || x.DocNo != excludeDocNo)
            .Select(x => new PoCdnReservationRowDto
            {
                DocNo = x.DocNo,
                Status = x.Status,
                TotAmnt = x.TotAmnt,
                DocDate = x.DocDate,
                SupplierDocNo = x.SupplierDocNo
            })
            .ToListAsync(cancellationToken);

        return PoCdnOperationResult.OkReservations(new PoCdnInvoiceReservationSummary
        {
            InvNo = invoice.DocNo,
            InvDate = invoice.DocDate,
            InvoiceTotal = invoice.TotAmnt,
            PostedCnTotal = posted,
            DraftCnTotal = draft,
            Remaining = remaining,
            OverReserved = remaining < 0m,
            Rows = details
        });
    }

    public async Task<PoCdnOperationResult> GetReservationReportAsync(
        PoCdnReservationReportQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        var context = ValidateUserContext();
        if (context.Error is not null)
        {
            return PoCdnOperationResult.Fail(context.Error);
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var take = Math.Clamp(query.Take <= 0 ? 50 : query.Take, 1, 200);

        var invoices = db.PoInvoices.AsNoTracking()
            .Where(x => x.CompanyCode == context.CompanyCode
                        && x.BranchCode == context.BranchCode
                        && x.DeletedAtUtc == null
                        && x.Type == PoInvoiceTypes.Invoice
                        && x.Status == PoInvoiceStatuses.Posted);

        if (!string.IsNullOrWhiteSpace(query.InvNo))
        {
            var term = query.InvNo.Trim();
            invoices = invoices.Where(x => x.DocNo.Contains(term));
        }

        if (!string.IsNullOrWhiteSpace(query.VendorCode))
        {
            var vendor = query.VendorCode.Trim();
            invoices = invoices.Where(x => x.VendorCode == vendor);
        }

        var cnTotals = await db.PoCdns.AsNoTracking()
            .Where(x => x.CompanyCode == context.CompanyCode
                        && x.BranchCode == context.BranchCode
                        && x.DeletedAtUtc == null
                        && x.Type == PoCdnTypes.CreditNote
                        && x.InvNo != null
                        && (x.Status == PoCdnStatuses.New || x.Status == PoCdnStatuses.Posted))
            .GroupBy(x => new { x.InvNo, x.Status })
            .Select(g => new
            {
                g.Key.InvNo,
                g.Key.Status,
                Total = g.Sum(x => x.TotAmnt),
                Count = g.Count()
            })
            .ToListAsync(cancellationToken);

        var candidates = await invoices
            .OrderByDescending(x => x.DocDate)
            .ThenByDescending(x => x.DocNo)
            .Take(take * 4)
            .Select(x => new
            {
                x.DocNo,
                x.DocDate,
                x.VendorCode,
                x.VendorName,
                x.TotAmnt
            })
            .ToListAsync(cancellationToken);

        var rows = new List<PoCdnReservationReportRow>();
        foreach (var inv in candidates)
        {
            var posted = PoCdnCalc.SumMoney(cnTotals
                .Where(t => string.Equals(t.InvNo, inv.DocNo, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(t.Status, PoCdnStatuses.Posted, StringComparison.OrdinalIgnoreCase))
                .Select(t => t.Total));
            var draft = PoCdnCalc.SumMoney(cnTotals
                .Where(t => string.Equals(t.InvNo, inv.DocNo, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(t.Status, PoCdnStatuses.New, StringComparison.OrdinalIgnoreCase))
                .Select(t => t.Total));
            var remaining = PoCdnCalc.Money(inv.TotAmnt - posted - draft);
            var draftCount = cnTotals
                .Where(t => string.Equals(t.InvNo, inv.DocNo, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(t.Status, PoCdnStatuses.New, StringComparison.OrdinalIgnoreCase))
                .Sum(t => t.Count);

            rows.Add(new PoCdnReservationReportRow
            {
                InvNo = inv.DocNo,
                InvDate = inv.DocDate,
                VendorCode = inv.VendorCode,
                VendorName = inv.VendorName,
                InvoiceTotal = inv.TotAmnt,
                PostedCnTotal = posted,
                DraftCnTotal = draft,
                Remaining = remaining,
                DraftCount = draftCount,
                OverReserved = remaining < 0m
            });
        }

        // Over-reserved first — those are the rows the report exists to surface.
        var ordered = rows
            .OrderByDescending(x => x.OverReserved)
            .ThenBy(x => x.Remaining)
            .ThenBy(x => x.InvNo, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (query.OverReservedOnly)
        {
            ordered = ordered.Where(x => x.OverReserved).ToList();
        }

        return PoCdnOperationResult.OkReservationReport(new PoCdnReservationReportPage
        {
            TotalCount = ordered.Count,
            Rows = ordered.Take(take).ToList()
        });
    }
}

