using ErpWeb.Core.Admin;
using ErpWeb.Core.Inventory;
using static ErpWeb.Core.Purchase.PurchaseReplayChronologyGuard;
using ErpWeb.Core.Lookups;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Services;
using ErpWeb.Core.StockLedger;
using ErpWeb.Core.Transactions;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities;
using ErpWeb.Model.Entities.Purchase;
using ErpWeb.Model.Entities.StockLedger;
using ErpWeb.Model.Repositories.Purchase;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ErpWeb.Core.Purchase;

public sealed partial class PoInvoiceService : IPoInvoiceService
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IInventoryTenantContext _tenant;
    private readonly IAccessRightService _accessRights;
    private readonly IDocumentNumberingService _documentNumbers;
    private readonly ICurrentDateService _dates;
    private readonly IPoInvoiceRepository _invoices;
    private readonly IPoOrderRepository _orders;
    private readonly IPoCdnRepository _cdns;
    private readonly PoOrderOptions _options;
    private readonly ILogger<PoInvoiceService> _logger;
    private readonly ICompanyCurrencyRateResolver _currencyRates;
    private readonly IStockPostingCoordinator? _stockCoordinator;
    private readonly IPurchaseCostPostingCommandFactory? _costPostingCommands;
    private readonly IPurchaseCostAdjustmentPostingService? _costAdjustments;
    private readonly IPurchaseReceiptCostSettlementService? _receiptSettlements;
    private readonly IStockCostMethodResolver _costMethods;
    private readonly IBranchStockTransactionLock? _branchStockLock;
    private readonly bool _openPeriodBackdatedReplayEnabled;
    internal Action? TestHookAfterSingleLineRollbackPreflight { get; set; }
    internal Action? TestHookAfterSingleLinePostPreflight { get; set; }
    private bool MissingCostingServices => _stockCoordinator is null || _costPostingCommands is null
        || _costAdjustments is null || _receiptSettlements is null;

    public PoInvoiceService(
        IDbContextFactory<AppDbContext> dbFactory,
        IInventoryTenantContext tenant,
        IAccessRightService accessRights,
        IDocumentNumberingService documentNumbers,
        ICurrentDateService dates,
        IPoInvoiceRepository invoices,
        IPoOrderRepository orders,
        IPoCdnRepository cdns,
        IOptions<PoOrderOptions> options,
        ILogger<PoInvoiceService> logger,
        ICompanyCurrencyRateResolver? currencyRates = null,
        IStockPostingCoordinator? stockCoordinator = null,
        IPurchaseCostPostingCommandFactory? costPostingCommands = null,
        IPurchaseCostAdjustmentPostingService? costAdjustments = null,
        IPurchaseReceiptCostSettlementService? receiptSettlements = null,
        IStockCostMethodResolver? costMethods = null,
        IBranchStockTransactionLock? branchStockLock = null,
        IConfiguration? configuration = null)
    {
        _dbFactory = dbFactory;
        _tenant = tenant;
        _accessRights = accessRights;
        _documentNumbers = documentNumbers;
        _dates = dates;
        _invoices = invoices;
        _orders = orders;
        _cdns = cdns;
        _options = options.Value;
        _logger = logger;
        _currencyRates = currencyRates ?? new CompanyCurrencyRateResolver();
        _stockCoordinator = stockCoordinator;
        _costPostingCommands = costPostingCommands;
        _costAdjustments = costAdjustments;
        _receiptSettlements = receiptSettlements;
        _costMethods = costMethods ?? new StockCostMethodResolver();
        _branchStockLock = branchStockLock;
        _openPeriodBackdatedReplayEnabled = configuration?.GetValue<bool>("OpenPeriodBackdatedReplayEnabled") == true;
    }

    public async Task<PoInvoiceOperationResult> GetLookupsAsync(CancellationToken cancellationToken = default)
    {
        var scope = _tenant.TryBranchScope();
        if (scope is null)
        {
            return PoInvoiceOperationResult.Fail("Branch context is required.", PoInvoiceErrorKind.Authorization);
        }

        if (!await CanAsync(PermissionCodes.Access, cancellationToken))
        {
            return PoInvoiceOperationResult.Fail("Not authorized.", PoInvoiceErrorKind.Authorization);
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        // Vendors are intentionally not preloaded — PoSupplierPicker resolves them on demand.
        var taxGroups = await db.SaTaxGroups.AsNoTracking()
            .Where(x => x.CompanyCode == scope.CompanyCode)
            .OrderBy(x => x.TaxGrCode)
            .Select(x => new PoInvoiceTaxGroupLookupRow
            {
                TaxGrCode = x.TaxGrCode,
                TaxGrDesc = x.TaxGrDesc,
                Percentage = x.Percentage
            })
            .ToListAsync(cancellationToken);

        var payCodes = await db.SaPaymentTerms.AsNoTracking()
            .Where(x => x.CompanyCode == scope.CompanyCode && x.IsActive != false)
            .OrderBy(x => x.PayCode)
            .Select(x => new IvCodeLookupRow { Code = x.PayCode, Desc = x.PayDesc })
            .ToListAsync(cancellationToken);

        var currencies = await db.SaCurrencies.AsNoTracking()
            .Where(x => x.CompanyCode == scope.CompanyCode && x.IsActive == true)
            .OrderBy(x => x.CurrCode)
            .Select(x => new IvCodeLookupRow { Code = x.CurrCode, Desc = x.CurrDesc })
            .ToListAsync(cancellationToken);

        // Department / Project masters — company + branch scoped, active only.
        var departments = await db.MsDepts.AsNoTracking()
            .Where(x => x.CompanyCode == scope.CompanyCode
                && x.BranchCode == scope.BranchCode
                && x.IsActive)
            .OrderBy(x => x.DeptCode)
            .Select(x => new IvCodeLookupRow { Code = x.DeptCode, Desc = x.DeptName })
            .ToListAsync(cancellationToken);

        var projects = await db.MsProjects.AsNoTracking()
            .Where(x => x.CompanyCode == scope.CompanyCode
                && x.BranchCode == scope.BranchCode
                && x.Status == MsProjectStatus.Active)
            .OrderBy(x => x.ProjCode)
            .Select(x => new IvCodeLookupRow { Code = x.ProjCode, Desc = x.ProjName })
            .ToListAsync(cancellationToken);

        return PoInvoiceOperationResult.OkLookups(new PoInvoiceLookups
        {
            Vendors = [],
            TaxGroups = taxGroups,
            PayCodes = payCodes,
            Currencies = currencies,
            Departments = departments,
            Projects = projects
        });
    }

    public async Task<PoInvoiceOperationResult> GetVendorDefaultsAsync(
        string vendorCode,
        DateTime docDate,
        CancellationToken cancellationToken = default)
    {
        var scope = _tenant.TryBranchScope();
        if (scope is null)
        {
            return PoInvoiceOperationResult.Fail("Branch context is required.", PoInvoiceErrorKind.Authorization);
        }

        var code = (vendorCode ?? string.Empty).Trim();
        if (code.Length == 0)
        {
            return PoInvoiceOperationResult.FailValidation("Vendor is required.",
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    { ["VendorCode"] = "Vendor is required." });
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var vendor = await db.PoSuppliers.AsNoTracking()
            .FirstOrDefaultAsync(
                x => x.CompanyCode == scope.CompanyCode && x.SuppCode == code && x.IsActive,
                cancellationToken);
        if (vendor is null)
        {
            return PoInvoiceOperationResult.Fail("Vendor was not found or is inactive.", PoInvoiceErrorKind.NotFound);
        }

        var currency = string.IsNullOrWhiteSpace(vendor.Currency) ? "MYR" : vendor.Currency.Trim();
        var resolvedRate = await ResolveCurrRateAsync(
            db, scope.CompanyCode, currency, docDate == default ? _dates.Today : docDate, cancellationToken);
        if (!resolvedRate.Succeeded)
        {
            return PoInvoiceOperationResult.FailValidation(
                resolvedRate.Error ?? "Currency rate could not be resolved.",
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Currency"] = resolvedRate.Error ?? "Currency rate could not be resolved."
                });
        }

        return PoInvoiceOperationResult.OkVendorDefaults(new PoInvoiceVendorDefaults
        {
            VendorCode = vendor.SuppCode,
            VendorName = vendor.SuppName ?? string.Empty,
            Currency = currency,
            CurrRate = resolvedRate.Rate,
            PayCode = vendor.PayCode,
            TaxGrCode = vendor.TaxGrCode,
            InvAddress1 = vendor.Address1,
            InvAddress2 = vendor.Address2,
            InvAddress3 = vendor.Address3,
            InvAddress4 = vendor.Address4,
            City = vendor.City,
            State = vendor.State,
            PostalCode = vendor.PostalCode,
            Country = vendor.Country,
            Tel = vendor.Tel,
            Fax = vendor.Fax
        });
    }

    public async Task<PoInvoiceOperationResult> SearchAsync(
        PoInvoiceListQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var scope = _tenant.TryBranchScope();
        if (scope is null)
        {
            return PoInvoiceOperationResult.Fail("Branch context is required.", PoInvoiceErrorKind.Authorization);
        }

        if (!await CanAsync(PermissionCodes.Access, cancellationToken))
        {
            return PoInvoiceOperationResult.Fail("Not authorized.", PoInvoiceErrorKind.Authorization);
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var (rows, total) = await _invoices.SearchPagedAsync(
            db,
            scope.CompanyCode,
            scope.BranchCode,
            new PoInvoiceSearchArgs(
                query.Type,
                query.SearchText,
                query.Status,
                query.DateFrom,
                query.DateTo,
                query.SortField,
                query.SortDescending,
                query.Skip,
                query.Take),
            cancellationToken);

        var canEdit = await CanAsync(PermissionCodes.Edit, cancellationToken);
        var canDelete = await CanAsync(PermissionCodes.Delete, cancellationToken);
        var canPost = await CanAsync(PermissionCodes.Post, cancellationToken);
        var canRollback = await CanAsync(PermissionCodes.Rollback, cancellationToken);

        var docNos = rows.Select(x => x.DocNo).ToList();
        var lineCounts = await db.PoInvoiceDetails.AsNoTracking()
            .Where(x => x.CompanyCode == scope.CompanyCode
                && x.BranchCode == scope.BranchCode
                && docNos.Contains(x.DocNo))
            .GroupBy(x => x.DocNo)
            .Select(g => new { DocNo = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.DocNo, x => x.Count, StringComparer.OrdinalIgnoreCase, cancellationToken);

        return PoInvoiceOperationResult.OkList(new PoInvoiceListPage
        {
            TotalCount = total,
            Rows = rows.Select(x =>
            {
                var isNew = string.Equals(x.Status, PoInvoiceStatuses.New, StringComparison.OrdinalIgnoreCase);
                var isPosted = string.Equals(x.Status, PoInvoiceStatuses.Posted, StringComparison.OrdinalIgnoreCase);
                return new PoInvoiceListRow
                {
                    DocNo = x.DocNo,
                    DocDate = x.DocDate,
                    Status = x.Status,
                    Type = x.Type,
                    VendorCode = x.VendorCode,
                    VendorName = x.VendorName,
                    InvNo = x.InvNo,
                    TotAmnt = x.TotAmnt,
                    LineCount = lineCounts.GetValueOrDefault(x.DocNo),
                    CreatedDate = x.CreatedDate,
                    CreatedBy = x.CreatedBy,
                    ModifiedDate = x.ModifiedDate,
                    ModifiedBy = x.ModifiedBy,
                    RowVersion = x.RowVersion,
                    CanEdit = canEdit && isNew,
                    CanDelete = canDelete && isNew,
                    CanPost = canPost && isNew,
                    CanRollback = canRollback && isPosted
                };
            }).ToList()
        });
    }

    public async Task<PoInvoiceOperationResult> GetAsync(
        string docNo,
        CancellationToken cancellationToken = default)
    {
        var scope = _tenant.TryBranchScope();
        if (scope is null)
        {
            return PoInvoiceOperationResult.Fail("Branch context is required.", PoInvoiceErrorKind.Authorization);
        }

        if (!await CanAsync(PermissionCodes.Access, cancellationToken))
        {
            return PoInvoiceOperationResult.Fail("Not authorized.", PoInvoiceErrorKind.Authorization);
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var entity = await _invoices.GetWithDetailsAsync(
            db, scope.CompanyCode, scope.BranchCode, docNo, cancellationToken);
        if (entity is null)
        {
            return PoInvoiceOperationResult.Fail("Document was not found.", PoInvoiceErrorKind.NotFound);
        }

        return PoInvoiceOperationResult.OkDocument(await MapDocumentAsync(entity, cancellationToken));
    }

    public async Task<PoInvoiceOperationResult> SaveNewAsync(
        PoInvoiceSaveRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            return PoInvoiceOperationResult.FailValidation("Save request is required.");
        }

        var write = _tenant.TryWriteScope();
        if (write is null)
        {
            return PoInvoiceOperationResult.Fail("Write context is required.", PoInvoiceErrorKind.Authorization);
        }

        if (!await CanAsync(PermissionCodes.Add, cancellationToken))
        {
            return PoInvoiceOperationResult.Fail("Not authorized.", PoInvoiceErrorKind.Authorization);
        }

        var docType = PoInvoiceCalc.NormalizeType(request.Type);
        if (!PoInvoiceCalc.IsValidType(docType))
        {
            return PoInvoiceOperationResult.FailValidation("Type must be INV or CN.",
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    { ["Type"] = "Type must be INV or CN." });
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            if (await LockRequestedPurchaseOrdersAsync(db, write.CompanyCode, write.BranchCode, request.Lines, cancellationToken)
                is string poLockError)
            {
                await tx.RollbackAsync(cancellationToken);
                return PoInvoiceOperationResult.Fail(poLockError, PoInvoiceErrorKind.BusinessRule);
            }

            var prepared = await PrepareAsync(db, write.CompanyCode, write.BranchCode, request, docType, excludeDocNo: null, cancellationToken);
            if (!prepared.Ok)
            {
                await tx.RollbackAsync(cancellationToken);
                return PoInvoiceOperationResult.FailValidation(
                    prepared.ErrorMessage ?? "Validation failed.",
                    prepared.Errors);
            }

            var docDate = request.DocDate == default ? _dates.Today.Date : request.DocDate.Date;
            if (await IvPeriodCloseGuard.EnsureOpenAsync(
                    db, write.CompanyCode, write.BranchCode, docDate, cancellationToken)
                is string draftPeriodError)
            {
                await tx.RollbackAsync(cancellationToken);
                return PoInvoiceOperationResult.FailValidation(draftPeriodError);
            }
            DocumentNumberResult issued;
            try
            {
                issued = await _documentNumbers.NextAsync(
                    db,
                    PoInvoiceLimits.NumberingModule,
                    "",
                    docDate,
                    DocumentNumberRequestMode.New,
                    "AUTO",
                    cancellationToken);
            }
            catch (DocumentNumberingNotConfiguredException)
            {
                await tx.RollbackAsync(cancellationToken);
                return PoInvoiceOperationResult.Fail(
                    "PO invoice numbering is not configured for this company/branch.",
                    PoInvoiceErrorKind.BusinessRule);
            }
            catch (DocumentNumberingConfigurationException)
            {
                await tx.RollbackAsync(cancellationToken);
                return PoInvoiceOperationResult.Fail(
                    "PO invoice numbering is not configured correctly. Contact an administrator.",
                    PoInvoiceErrorKind.BusinessRule);
            }
            catch (DocumentNumberingOverflowException)
            {
                await tx.RollbackAsync(cancellationToken);
                return PoInvoiceOperationResult.Fail(
                    "The next PO invoice number exceeds the configured length.",
                    PoInvoiceErrorKind.BusinessRule);
            }
            catch (DocumentNumberingConcurrencyException)
            {
                await tx.RollbackAsync(cancellationToken);
                return PoInvoiceOperationResult.Fail(
                    "The document could not be saved because of a database conflict. Try again.",
                    PoInvoiceErrorKind.Unexpected);
            }

            var now = DateTime.UtcNow;
            var uid = Truncate(write.UserId, 20);
            var invoice = BuildHeader(write.CompanyCode, write.BranchCode, issued, docType, docDate, request, prepared, now, uid);
            ApplyDetails(invoice, prepared.Lines!);
            PoInvoiceCalc.ApplyHeaderTotals(invoice, invoice.Details);
            TouchRowVersion(db, invoice);
            db.PoInvoices.Add(invoice);

            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return await GetAsync(invoice.DocNo, cancellationToken);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            await tx.RollbackAsync(cancellationToken);
            return PoInvoiceOperationResult.Fail("Document number is already used.", PoInvoiceErrorKind.Unexpected);
        }
        catch (SqlException ex) when (ex.Number == 1205)
        {
            _logger.LogWarning(ex, "PO invoice save deadlock.");
            await tx.RollbackAsync(cancellationToken);
            return PoInvoiceOperationResult.Fail(
                "The document could not be saved because of a database conflict. Try again.",
                PoInvoiceErrorKind.Unexpected);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "PO invoice save failed.");
            await tx.RollbackAsync(cancellationToken);
            return PoInvoiceOperationResult.Fail("Unable to save the document.", PoInvoiceErrorKind.Unexpected);
        }
    }

    public async Task<PoInvoiceOperationResult> UpdateAsync(
        string docNo,
        PoInvoiceSaveRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            return PoInvoiceOperationResult.FailValidation("Save request is required.");
        }

        var write = _tenant.TryWriteScope();
        if (write is null)
        {
            return PoInvoiceOperationResult.Fail("Write context is required.", PoInvoiceErrorKind.Authorization);
        }

        if (!await CanAsync(PermissionCodes.Edit, cancellationToken))
        {
            return PoInvoiceOperationResult.Fail("Not authorized.", PoInvoiceErrorKind.Authorization);
        }

        var no = (docNo ?? string.Empty).Trim();
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            // Match PO-first lock order before locking the draft invoice so PO edits cannot
            // delete or mutate a PO line concurrently while this draft references it.
            if (await LockRequestedPurchaseOrdersAsync(db, write.CompanyCode, write.BranchCode, request.Lines, cancellationToken)
                is string poLockError)
            {
                await tx.RollbackAsync(cancellationToken);
                return PoInvoiceOperationResult.Fail(poLockError, PoInvoiceErrorKind.BusinessRule);
            }

            var invoice = await _invoices.LockForUpdateAsync(db, write.CompanyCode, write.BranchCode, no, cancellationToken);
            if (invoice is null)
            {
                await tx.RollbackAsync(cancellationToken);
                return PoInvoiceOperationResult.Fail("Document was not found.", PoInvoiceErrorKind.NotFound);
            }

            if (invoice.DeletedAtUtc is not null)
            {
                await tx.RollbackAsync(cancellationToken);
                return PoInvoiceOperationResult.Fail(
                    TransactionLifecycleGuard.ArchivedError(invoice.DeletedAtUtc, "This document")!,
                    PoInvoiceErrorKind.BusinessRule);
            }

            if (!string.Equals(invoice.Status, PoInvoiceStatuses.New, StringComparison.OrdinalIgnoreCase))
            {
                await tx.RollbackAsync(cancellationToken);
                return PoInvoiceOperationResult.Fail("Only NEW documents can be edited.", PoInvoiceErrorKind.BusinessRule);
            }

            if (request.RowVersion is { Length: > 0 })
            {
                if (!RowVersionsEqual(invoice.RowVersion, request.RowVersion))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return PoInvoiceOperationResult.Fail(
                        "Document was changed by another user.",
                        PoInvoiceErrorKind.Concurrency);
                }

                db.Entry(invoice).Property(x => x.RowVersion).OriginalValue = request.RowVersion;
            }

            var docType = PoInvoiceCalc.NormalizeType(invoice.Type);
            var prepared = await PrepareAsync(
                db, write.CompanyCode, write.BranchCode, request, docType, excludeDocNo: no, cancellationToken);
            if (!prepared.Ok)
            {
                await tx.RollbackAsync(cancellationToken);
                return PoInvoiceOperationResult.FailValidation(
                    prepared.ErrorMessage ?? "Validation failed.",
                    prepared.Errors);
            }

            var updatedDocDate = request.DocDate == default ? _dates.Today.Date : request.DocDate.Date;
            if (await IvPeriodCloseGuard.EnsureOpenAsync(
                    db, write.CompanyCode, write.BranchCode, updatedDocDate, cancellationToken)
                is string draftPeriodError)
            {
                await tx.RollbackAsync(cancellationToken);
                return PoInvoiceOperationResult.FailValidation(draftPeriodError);
            }

            await db.Entry(invoice).Collection(x => x.Details).LoadAsync(cancellationToken);
            db.PoInvoiceDetails.RemoveRange(invoice.Details);
            invoice.Details.Clear();

            ApplyHeaderFields(invoice, request, prepared);
            ApplyDetails(invoice, prepared.Lines!);
            PoInvoiceCalc.ApplyHeaderTotals(invoice, invoice.Details);
            invoice.ModifiedDate = DateTime.UtcNow;
            invoice.ModifiedBy = Truncate(write.UserId, 20);
            TouchRowVersion(db, invoice);

            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return await GetAsync(invoice.DocNo, cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            await tx.RollbackAsync(cancellationToken);
            return PoInvoiceOperationResult.Fail("Document was changed by another user.", PoInvoiceErrorKind.Concurrency);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "PO invoice update failed.");
            await tx.RollbackAsync(cancellationToken);
            return PoInvoiceOperationResult.Fail("Unable to update the document.", PoInvoiceErrorKind.Unexpected);
        }
    }

    public async Task<PoInvoiceOperationResult> DeleteAsync(
        IReadOnlyList<PoInvoiceKeyedRequest> items,
        CancellationToken cancellationToken = default)
    {
        if (items is null || items.Count == 0)
        {
            return PoInvoiceOperationResult.FailValidation("At least one document is required.");
        }

        var write = _tenant.TryWriteScope();
        if (write is null)
        {
            return PoInvoiceOperationResult.Fail("Write context is required.", PoInvoiceErrorKind.Authorization);
        }

        if (!await CanAsync(PermissionCodes.Delete, cancellationToken))
        {
            return PoInvoiceOperationResult.Fail("Not authorized.", PoInvoiceErrorKind.Authorization);
        }

        var results = new List<PoInvoicePostingItemResult>();
        foreach (var item in items)
        {
            var docNo = (item.DocNo ?? string.Empty).Trim();
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
            try
            {
                var invoice = await _invoices.LockForUpdateAsync(db, write.CompanyCode, write.BranchCode, docNo, cancellationToken);
                if (invoice is null)
                {
                    await tx.RollbackAsync(cancellationToken);
                    results.Add(PoInvoicePostingItemResult.Failed(docNo, "Document was not found."));
                    continue;
                }

                if (invoice.DeletedAtUtc is not null)
                {
                    await tx.CommitAsync(cancellationToken);
                    results.Add(new PoInvoicePostingItemResult { DocNo = docNo, Succeeded = true, Outcome = "Deleted" });
                    continue;
                }

                if (item.RowVersion is { Length: > 0 })
                {
                    if (!RowVersionsEqual(invoice.RowVersion, item.RowVersion))
                    {
                        await tx.RollbackAsync(cancellationToken);
                        results.Add(PoInvoicePostingItemResult.Failed(docNo, "Document was changed by another user."));
                        continue;
                    }

                    db.Entry(invoice).Property(x => x.RowVersion).OriginalValue = item.RowVersion;
                }

                var decision = await TransactionDeleteApplicator.DecideAsync(
                    db,
                    new TransactionDeleteSubject(
                        write.CompanyCode, write.BranchCode,
                        TransactionDeleteOwnerTypes.PurchaseInvoice, docNo, docNo),
                    cancellationToken);
                if (decision.Mode == TransactionDeleteMode.Block)
                {
                    await tx.RollbackAsync(cancellationToken);
                    results.Add(PoInvoicePostingItemResult.Failed(
                        docNo, decision.BlockingReason ?? TransactionDeleteMessages.NotDeletableStatus));
                    continue;
                }

                if (decision.Mode == TransactionDeleteMode.ArchiveHistorical)
                {
                    InventoryBatchRetention.Archive(invoice, write.UserId, null);
                    await db.SaveChangesAsync(cancellationToken);
                    await tx.CommitAsync(cancellationToken);
                    results.Add(new PoInvoicePostingItemResult { DocNo = docNo, Succeeded = true, Outcome = "Deleted" });
                    continue;
                }

                await db.Entry(invoice).Collection(x => x.Details).LoadAsync(cancellationToken);
                db.PoInvoices.Remove(invoice);
                await db.SaveChangesAsync(cancellationToken);
                await tx.CommitAsync(cancellationToken);
                results.Add(new PoInvoicePostingItemResult
                {
                    DocNo = docNo,
                    Succeeded = true,
                    Outcome = "Deleted"
                });
            }
            catch (DbUpdateConcurrencyException)
            {
                await tx.RollbackAsync(cancellationToken);
                results.Add(PoInvoicePostingItemResult.Failed(docNo, "Document was changed by another user."));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "PO invoice delete failed for {DocNo}", docNo);
                await tx.RollbackAsync(cancellationToken);
                results.Add(PoInvoicePostingItemResult.Failed(docNo, "Unable to delete the document."));
            }
        }

        return PoInvoiceOperationResult.OkPosting(results);
    }

    public async Task<PoInvoiceOperationResult> PostAsync(
        IReadOnlyList<PoInvoiceKeyedRequest> items,
        CancellationToken cancellationToken = default)
    {
        if (items is null || items.Count == 0)
        {
            return PoInvoiceOperationResult.FailValidation("At least one document is required.");
        }

        if (items.Count > PoInvoiceLimits.MaxPostSelection)
        {
            return PoInvoiceOperationResult.FailValidation($"Select at most {PoInvoiceLimits.MaxPostSelection} documents.");
        }

        var write = _tenant.TryWriteScope();
        if (write is null)
        {
            return PoInvoiceOperationResult.Fail("Write context is required.", PoInvoiceErrorKind.Authorization);
        }

        if (!await CanAsync(PermissionCodes.Post, cancellationToken))
        {
            return PoInvoiceOperationResult.Fail("Not authorized.", PoInvoiceErrorKind.Authorization);
        }

        var results = new List<PoInvoicePostingItemResult>();
        foreach (var item in items)
        {
            results.Add(await PostOneAsync(write, item, cancellationToken));
        }

        return PoInvoiceOperationResult.OkPosting(results);
    }

    public async Task<PoInvoiceOperationResult> RollbackAsync(
        IReadOnlyList<PoInvoiceKeyedRequest> items,
        CancellationToken cancellationToken = default)
    {
        if (items is null || items.Count == 0)
        {
            return PoInvoiceOperationResult.FailValidation("At least one document is required.");
        }

        if (items.Count > PoInvoiceLimits.MaxPostSelection)
        {
            return PoInvoiceOperationResult.FailValidation($"Select at most {PoInvoiceLimits.MaxPostSelection} documents.");
        }

        var write = _tenant.TryWriteScope();
        if (write is null)
        {
            return PoInvoiceOperationResult.Fail("Write context is required.", PoInvoiceErrorKind.Authorization);
        }

        if (!await CanAsync(PermissionCodes.Rollback, cancellationToken))
        {
            return PoInvoiceOperationResult.Fail("Not authorized.", PoInvoiceErrorKind.Authorization);
        }

        var results = new List<PoInvoicePostingItemResult>();
        foreach (var item in items)
        {
            results.Add(await RollbackOneAsync(write, item, cancellationToken));
        }

        return PoInvoiceOperationResult.OkPosting(results);
    }

    public async Task<PoInvoiceOperationResult> SearchPostedInvoicesAsync(
        string? vendorCode,
        string? searchText,
        CancellationToken cancellationToken = default)
    {
        var scope = _tenant.TryBranchScope();
        if (scope is null)
        {
            return PoInvoiceOperationResult.Fail("Branch context is required.", PoInvoiceErrorKind.Authorization);
        }

        if (!await CanAsync(PermissionCodes.Access, cancellationToken))
        {
            return PoInvoiceOperationResult.Fail("Not authorized.", PoInvoiceErrorKind.Authorization);
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var query = db.PoInvoices.AsNoTracking()
            .Where(x => x.CompanyCode == scope.CompanyCode
                && x.BranchCode == scope.BranchCode
                && x.Type == PoInvoiceTypes.Invoice
                && x.Status == PoInvoiceStatuses.Posted);

        var vendor = (vendorCode ?? string.Empty).Trim();
        if (vendor.Length > 0)
        {
            query = query.Where(x => x.VendorCode == vendor);
        }

        var term = (searchText ?? string.Empty).Trim();
        if (term.Length > 0)
        {
            query = query.Where(x =>
                x.DocNo.Contains(term)
                || (x.InvNo != null && x.InvNo.Contains(term))
                || (x.VendorName != null && x.VendorName.Contains(term)));
        }

        var rows = await query
            .OrderByDescending(x => x.DocDate)
            .ThenByDescending(x => x.DocNo)
            .Take(50)
            .Select(x => new PoInvoiceInvoicePickerRow
            {
                DocNo = x.DocNo,
                DocDate = x.DocDate,
                VendorCode = x.VendorCode,
                VendorName = x.VendorName,
                TotAmnt = x.TotAmnt
            })
            .ToListAsync(cancellationToken);

        return PoInvoiceOperationResult.OkInvoicePicker(rows);
    }

    public async Task<PoInvoiceOperationResult> SearchInvoiceablePoLinesAsync(
        string vendorCode,
        string? searchText,
        int skip = 0,
        int take = 50,
        CancellationToken cancellationToken = default)
    {
        var scope = _tenant.TryBranchScope();
        if (scope is null)
        {
            return PoInvoiceOperationResult.Fail("Branch context is required.", PoInvoiceErrorKind.Authorization);
        }

        if (!await CanAsync(PermissionCodes.Access, cancellationToken))
        {
            return PoInvoiceOperationResult.Fail("Not authorized.", PoInvoiceErrorKind.Authorization);
        }

        var vendor = (vendorCode ?? string.Empty).Trim();
        if (vendor.Length == 0)
        {
            return PoInvoiceOperationResult.FailValidation("Vendor is required.");
        }

        var pageSkip = Math.Max(0, skip);
        var pageTake = Math.Clamp(take <= 0 ? 50 : take, 1, LargeLookupSearchRequest.MaxPageSize);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var term = (searchText ?? string.Empty).Trim();

        // Latest release per PO for this vendor (header keys only — no 100-header cap).
        var headerKeys = await db.PoOrders.AsNoTracking()
            .Where(x => x.CompanyCode == scope.CompanyCode
                && x.BranchCode == scope.BranchCode
                && x.VendCode == vendor
                && x.Status != PoOrderStatuses.Cancelled)
            .Select(x => new { x.PoNo, x.PoRelNo, x.PoDate, x.PoType })
            .ToListAsync(cancellationToken);

        var latestKeys = headerKeys
            .GroupBy(x => x.PoNo, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(x => x.PoRelNo).First())
            .Where(x => !PoOrderPurpose.IsSubcon(x.PoType))
            .OrderByDescending(x => x.PoDate)
            .ThenBy(x => x.PoNo, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (latestKeys.Count == 0)
        {
            return PoInvoiceOperationResult.OkPoLines([], totalCount: 0);
        }

        var poNos = latestKeys.Select(x => x.PoNo).ToList();
        var relByPo = latestKeys.ToDictionary(
            x => x.PoNo,
            x => x.PoRelNo,
            StringComparer.OrdinalIgnoreCase);

        var details = await db.PoOrderDetails.AsNoTracking()
            .Where(x => x.CompanyCode == scope.CompanyCode
                && x.BranchCode == scope.BranchCode
                && poNos.Contains(x.PoNo))
            .OrderBy(x => x.PoNo)
            .ThenBy(x => x.Line)
            .ToListAsync(cancellationToken);

        var rows = new List<PoInvoicePoLinePickerRow>();
        foreach (var d in details)
        {
            if (!relByPo.TryGetValue(d.PoNo, out var expectedRel) || d.PoRelNo != expectedRel)
            {
                continue;
            }

            var net = PoOrderCalc.ComputeNetReceived(d.RecvQty, d.ReturnQty);
            var invoiceable = PoOrderCalc.ComputeInvoiceable(d.RecvQty, d.ReturnQty, d.InvoicedQty);
            if (net <= 0m || invoiceable <= 0m)
            {
                continue;
            }

            if (term.Length > 0
                && !(d.PoNo.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || (d.ICode?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)
                    || (d.IDesc?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)))
            {
                continue;
            }

            rows.Add(new PoInvoicePoLinePickerRow
            {
                PoNo = d.PoNo,
                PoRelNo = d.PoRelNo,
                Line = d.Line,
                ICode = d.ICode,
                IDesc = d.IDesc,
                PurchaseUom = d.PurchaseUom,
                PoUnitPrice = d.PoUnitPrice,
                OrderedQty = d.PoPurQty,
                RecvQty = d.RecvQty,
                ReturnQty = d.ReturnQty,
                InvoicedQty = d.InvoicedQty,
                InvoiceableQty = invoiceable,
                NetReceivedQty = net,
                OneTime = d.OneTime,
                TaxGroup = d.TaxGroup,
                IsInclusive = d.IsInclusive
            });
        }

        // Preserve previous ordering preference: newest PO date first, then line.
        var poDate = latestKeys.ToDictionary(x => x.PoNo, x => x.PoDate, StringComparer.OrdinalIgnoreCase);
        rows = rows
            .OrderByDescending(x => poDate.GetValueOrDefault(x.PoNo))
            .ThenBy(x => x.PoNo, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Line)
            .ToList();

        var total = rows.Count;
        return PoInvoiceOperationResult.OkPoLines(rows.Skip(pageSkip).Take(pageTake).ToList(), total);
    }

    public async Task<PoInvoiceOperationResult> CopyFromInvoiceAsync(
        string invDocNo,
        CancellationToken cancellationToken = default)
    {
        var scope = _tenant.TryBranchScope();
        if (scope is null)
        {
            return PoInvoiceOperationResult.Fail("Branch context is required.", PoInvoiceErrorKind.Authorization);
        }

        if (!await CanAsync(PermissionCodes.Access, cancellationToken))
        {
            return PoInvoiceOperationResult.Fail("Not authorized.", PoInvoiceErrorKind.Authorization);
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var inv = await _invoices.GetWithDetailsAsync(
            db, scope.CompanyCode, scope.BranchCode, invDocNo, cancellationToken);
        if (inv is null
            || !string.Equals(inv.Type, PoInvoiceTypes.Invoice, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(inv.Status, PoInvoiceStatuses.Posted, StringComparison.OrdinalIgnoreCase))
        {
            return PoInvoiceOperationResult.Fail("Posted purchase invoice was not found.", PoInvoiceErrorKind.NotFound);
        }

        var draft = new PoInvoiceDocument
        {
            DocNo = string.Empty,
            DocDate = _dates.Today.Date,
            Status = PoInvoiceStatuses.New,
            Type = PoInvoiceTypes.CreditNote,
            InvNo = inv.DocNo,
            VendorCode = inv.VendorCode,
            VendorName = inv.VendorName,
            Currency = inv.Currency,
            CurrRate = inv.CurrRate,
            PayCode = inv.PayCode,
            TaxGrCode = inv.TaxGrCode,
            LocationCode = inv.LocationCode,
            ProjId = inv.ProjId,
            Dept = inv.Dept,
            PriceTolerance = inv.PriceTolerance,
            InvAddress1 = inv.InvAddress1,
            InvAddress2 = inv.InvAddress2,
            InvAddress3 = inv.InvAddress3,
            InvAddress4 = inv.InvAddress4,
            City = inv.City,
            State = inv.State,
            PostalCode = inv.PostalCode,
            Country = inv.Country,
            Tel = inv.Tel,
            Fax = inv.Fax,
            CanEdit = true,
            Lines = inv.Details.OrderBy(x => x.Line).Select(x => new PoInvoiceLineDto
            {
                Line = x.Line,
                ICode = x.ICode,
                IDesc = x.IDesc,
                Qty = x.Qty,
                UnitPrice = x.UnitPrice,
                SellingUom = x.SellingUom,
                StdUom = x.StdUom,
                StdQty = x.StdQty,
                Amount = x.Amount,
                ItemDiscount = x.ItemDiscount,
                ItemDiscount1 = x.ItemDiscount1,
                IDiscountType = x.IDiscountType,
                IDiscountType1 = x.IDiscountType1,
                IsInclusive = x.IsInclusive,
                TaxGroup = x.TaxGroup,
                TaxAmt = x.TaxAmt,
                NetAmount = x.NetAmount,
                ItemGlCode = x.ItemGlCode,
                Remarks = x.Remarks,
                OneTime = x.OneTime,
                PoNo = x.PoNo,
                PoRelNo = x.PoRelNo,
                PoLineNo = x.PoLineNo,
                ReferencedInvoiceLineNo = x.Line
            }).ToList()
        };

        return PoInvoiceOperationResult.OkDocument(draft);
    }

    // ─────────────────────────── Post / Rollback core ───────────────────────────

    private async Task<PoInvoicePostingItemResult> PostOneAsync(
        InventoryTenantScope write,
        PoInvoiceKeyedRequest item,
        CancellationToken cancellationToken)
    {
        var docNo = (item.DocNo ?? string.Empty).Trim();
        InvoicePlan? invoicePostPlan;
        InvoiceCreditPlan? creditPostPlan;
        try
        {
            await using var preview = await _dbFactory.CreateDbContextAsync(cancellationToken);
            var snapshot = await preview.PoInvoices.AsNoTracking().Include(x => x.Details)
                .SingleOrDefaultAsync(x => x.CompanyCode == write.CompanyCode
                    && x.BranchCode == write.BranchCode && x.DocNo == docNo, cancellationToken);
            invoicePostPlan = await PlanInvoiceAsync(preview, write, snapshot, posting: true, cancellationToken);
            creditPostPlan = await PlanInvoiceCreditAsync(preview, write, snapshot, posting: true, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Unable to check purchase invoice posting state for {DocNo}", docNo);
            return PoInvoicePostingItemResult.Failed(docNo, "Unable to check the purchase document or costing state. Try again.");
        }
        TestHookAfterSingleLinePostPreflight?.Invoke();
        ConsumedInvoicePlan? consumedPlan = null;
        CanceledSaleInvoiceReplayPlan? canceledSaleRepost = null;
        if (_openPeriodBackdatedReplayEnabled && _branchStockLock is not null && _receiptSettlements is not null)
        {
            try
            {
                await using var preview = await _dbFactory.CreateDbContextAsync(cancellationToken);
                var draft = await preview.PoInvoices.AsNoTracking().Include(x => x.Details)
                    .SingleOrDefaultAsync(x => x.CompanyCode == write.CompanyCode
                        && x.BranchCode == write.BranchCode && x.DocNo == docNo, cancellationToken);
                if (draft is not null)
                {
                    canceledSaleRepost = await PlanCanceledSaleInvoiceReplayAsync(preview, draft, cancellationToken, posting: true);
                    if (canceledSaleRepost is null)
                        consumedPlan = await PlanConsumedInvoiceAsync(preview, draft, cancellationToken);
                }
            }
            catch (StockLedgerException) { /* The existing guard remains authoritative. */ }
            catch (ArgumentException) { /* An unprovable timeline remains blocked. */ }
            catch (InvalidOperationException) { /* Ambiguous evidence remains blocked. */ }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Unable to plan purchase invoice {DocNo}", docNo);
                return PoInvoicePostingItemResult.Failed(docNo, "Unable to check the historical stock for this document.");
            }
        }
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            if (consumedPlan is not null || canceledSaleRepost is not null || invoicePostPlan is not null || creditPostPlan is not null)
            {
                await (_branchStockLock ?? new BranchStockTransactionLock())
                    .AcquireAsync(db, write.CompanyCode, write.BranchCode!, cancellationToken);
                if (invoicePostPlan is not null && db.Database.IsSqlServer())
                    await LockInvoiceSourcesWithoutWaitingAsync(db, write, docNo, invoicePostPlan, posting: true, cancellationToken);
                if (creditPostPlan is not null && db.Database.IsSqlServer())
                    await LockInvoiceCreditSourcesWithoutWaitingAsync(db, write, docNo, creditPostPlan, posting: true, cancellationToken);
                if ((consumedPlan is not null || canceledSaleRepost is not null) && db.Database.IsSqlServer())
                {
                    var poNo = consumedPlan?.PoNo ?? canceledSaleRepost!.PoNo;
                    var poRelNo = consumedPlan?.PoRelNo ?? canceledSaleRepost!.PoRelNo;
                    var poLineNo = consumedPlan?.PoLineNo ?? canceledSaleRepost!.PoLineNo;
                    // Other purchase paths hold these rows before waiting for
                    // the branch lock. NOWAIT prevents an inverted-lock deadlock.
                    await db.PoInvoices.FromSqlInterpolated($@"SELECT * FROM dbo.POInvoice WITH (UPDLOCK, HOLDLOCK, NOWAIT)
                        WHERE CompanyCode = {write.CompanyCode} AND BranchCode = {write.BranchCode} AND DocNo = {docNo}")
                        .AsNoTracking().ToArrayAsync(cancellationToken);
                    await db.PoInvoiceDetails.FromSqlInterpolated($@"SELECT * FROM dbo.POInvoiceDetail WITH (UPDLOCK, HOLDLOCK, NOWAIT)
                        WHERE CompanyCode = {write.CompanyCode} AND BranchCode = {write.BranchCode} AND DocNo = {docNo}")
                        .AsNoTracking().ToArrayAsync(cancellationToken);
                    await db.PoOrders.FromSqlInterpolated($@"SELECT * FROM dbo.POOrder WITH (UPDLOCK, HOLDLOCK, NOWAIT)
                        WHERE CompanyCode = {write.CompanyCode} AND BranchCode = {write.BranchCode}
                            AND PONo = {poNo} AND PORelNo = {poRelNo}")
                        .AsNoTracking().ToArrayAsync(cancellationToken);
                    await db.PoOrderDetails.FromSqlInterpolated($@"SELECT * FROM dbo.PODetail WITH (UPDLOCK, HOLDLOCK, NOWAIT)
                        WHERE CompanyCode = {write.CompanyCode} AND BranchCode = {write.BranchCode}
                            AND PONo = {poNo} AND PORelNo = {poRelNo} AND Line = {poLineNo}")
                        .AsNoTracking().ToArrayAsync(cancellationToken);
                    if (consumedPlan is not null && !await LockInvoiceLaterGoodsReceiptOrdersAsync(db, write.CompanyCode, write.BranchCode!,
                            consumedPlan.IssueReplay?.GoodsReceipts ?? consumedPlan.FifoReplay?.GoodsReceipts, cancellationToken))
                    {
                        await tx.RollbackAsync(cancellationToken);
                        return PoInvoicePostingItemResult.Failed(docNo, "The later receipt purchase evidence changed. Retry the invoice.");
                    }
                    if (consumedPlan is not null && !await LockInvoiceDirectSalesAsync(db, write.CompanyCode, write.BranchCode!,
                            consumedPlan.IssueReplay?.Sales ?? consumedPlan.FifoReplay?.Sales, cancellationToken))
                    {
                        await tx.RollbackAsync(cancellationToken);
                        return PoInvoicePostingItemResult.Failed(docNo, "The later sale changed. Retry the invoice.");
                    }
                    if (consumedPlan is not null && !await LockInvoiceDeliverySalesAsync(db, write.CompanyCode, write.BranchCode!,
                            consumedPlan.IssueReplay?.Deliveries ?? consumedPlan.FifoReplay?.Deliveries, cancellationToken))
                    {
                        await tx.RollbackAsync(cancellationToken);
                        return PoInvoicePostingItemResult.Failed(docNo, "The later delivery changed. Retry the invoice.");
                    }
                    if (canceledSaleRepost is not null && !await LockCanceledSaleInvoiceAsync(
                            db, write.CompanyCode, write.BranchCode!, canceledSaleRepost, cancellationToken))
                    {
                        await tx.RollbackAsync(cancellationToken);
                        return PoInvoicePostingItemResult.Failed(docNo, "The canceled sale changed. Retry the invoice.");
                    }
                }
            }
            var invoice = await _invoices.LockForUpdateAsync(db, write.CompanyCode, write.BranchCode, docNo, cancellationToken);
            if (invoice is null)
            {
                await tx.RollbackAsync(cancellationToken);
                return PoInvoicePostingItemResult.Failed(docNo, "Document was not found.");
            }

            if (invoice.DeletedAtUtc is not null)
            {
                await tx.RollbackAsync(cancellationToken);
                return PoInvoicePostingItemResult.Failed(
                    docNo, TransactionLifecycleGuard.ArchivedError(invoice.DeletedAtUtc, "This document")!);
            }

            if (string.Equals(invoice.Status, PoInvoiceStatuses.Posted, StringComparison.OrdinalIgnoreCase))
            {
                await tx.RollbackAsync(cancellationToken);
                return PoInvoicePostingItemResult.Failed(docNo, "Document is already POSTED.");
            }

            if (!string.Equals(invoice.Status, PoInvoiceStatuses.New, StringComparison.OrdinalIgnoreCase))
            {
                await tx.RollbackAsync(cancellationToken);
                return PoInvoicePostingItemResult.Failed(docNo, "Document is not NEW.");
            }

            if (TransactionPostingDateGuard.FutureDateError(invoice.DocDate, _dates.Today)
                is string futureDateError)
            {
                await tx.RollbackAsync(cancellationToken);
                return PoInvoicePostingItemResult.Failed(docNo, futureDateError);
            }
            if (await IvPeriodCloseGuard.EnsureOpenAsync(
                    db, write.CompanyCode, write.BranchCode, invoice.DocDate, cancellationToken)
                is string postPeriodError)
            {
                await tx.RollbackAsync(cancellationToken);
                return PoInvoicePostingItemResult.Failed(docNo, postPeriodError);
            }

            if (item.RowVersion is { Length: > 0 })
            {
                if (!RowVersionsEqual(invoice.RowVersion, item.RowVersion))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return PoInvoicePostingItemResult.Failed(docNo, "Document was changed by another user.");
                }

                db.Entry(invoice).Property(x => x.RowVersion).OriginalValue = item.RowVersion;
            }

            await db.Entry(invoice).Collection(x => x.Details).LoadAsync(cancellationToken);
            if (!InvoicePlansMatch(invoicePostPlan, await PlanInvoiceAsync(db, write, invoice, posting: true, cancellationToken)))
            {
                await tx.RollbackAsync(cancellationToken);
                return PoInvoicePostingItemResult.Failed(docNo, "The purchase invoice or costing state changed. Reload and retry.");
            }
            if (!InvoiceCreditPlansMatch(creditPostPlan, await PlanInvoiceCreditAsync(db, write, invoice, posting: true, cancellationToken)))
            {
                await tx.RollbackAsync(cancellationToken);
                return PoInvoicePostingItemResult.Failed(docNo, "The purchase credit or costing state changed. Reload and retry.");
            }
            if (consumedPlan is not null)
            {
                var lockedPlan = await PlanConsumedInvoiceAsync(db, invoice, cancellationToken);
                if (lockedPlan is null || lockedPlan.Fingerprint != consumedPlan.Fingerprint)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return PoInvoicePostingItemResult.Failed(docNo, "The historical stock or purchase evidence changed. Retry the invoice.");
                }
            }
            if (canceledSaleRepost is not null)
            {
                var lockedPlan = await PlanCanceledSaleInvoiceReplayAsync(db, invoice, cancellationToken, posting: true);
                if (lockedPlan is null || lockedPlan.Fingerprint != canceledSaleRepost.Fingerprint)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return PoInvoicePostingItemResult.Failed(docNo, "The canceled sale or historical stock changed. Retry the invoice.");
                }
            }
            var applyError = await ApplyInvoiceQtyAsync(
                db, write, invoice, sign: +1, cancellationToken);
            if (applyError is not null)
            {
                await tx.RollbackAsync(cancellationToken);
                return PoInvoicePostingItemResult.Failed(docNo, applyError);
            }

            var (costingError, costingOperatorError) = await PostInvoiceCostingAsync(
                db, write, invoice, cancellationToken, consumedPlan, canceledSaleRepost);
            if (costingError is not null)
            {
                await tx.RollbackAsync(cancellationToken);
                return costingOperatorError is null
                    ? PoInvoicePostingItemResult.Failed(docNo, costingError)
                    : PoInvoicePostingItemResult.Failed(docNo, costingError, costingOperatorError);
            }

            var now = DateTime.UtcNow;
            var uid = Truncate(write.UserId, 20);
            invoice.Status = PoInvoiceStatuses.Posted;
            invoice.PostedDate = now;
            invoice.PostedBy = uid;
            invoice.ModifiedDate = now;
            invoice.ModifiedBy = uid;
            TouchRowVersion(db, invoice);

            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return PoInvoicePostingItemResult.Posted(docNo);
        }
        catch (DbUpdateConcurrencyException)
        {
            await tx.RollbackAsync(cancellationToken);
            return PoInvoicePostingItemResult.Failed(docNo, "Document was changed by another user.");
        }
        catch (SqlException ex) when (ex.Number == 308)
        {
            await tx.RollbackAsync(cancellationToken);
            return PoInvoicePostingItemResult.Failed(docNo, "A required purchase, costing or exchange-rate index is missing. Check the database setup before retrying.");
        }
        catch (SqlException ex) when (ex.Number == 1205)
        {
            await tx.RollbackAsync(cancellationToken);
            return PoInvoicePostingItemResult.Failed(docNo, "Database conflict. Try again.");
        }
        catch (SqlException ex) when (ex.Number == 1222)
        {
            await tx.RollbackAsync(cancellationToken);
            return PoInvoicePostingItemResult.Failed(docNo, "The purchase document is busy. Try again.");
        }
        catch (StockLedgerException ex)
        {
            await tx.RollbackAsync(cancellationToken);
            return PoInvoicePostingItemResult.Failed(docNo, ex.Error.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "PO invoice post failed for {DocNo}", docNo);
            await tx.RollbackAsync(cancellationToken);
            return PoInvoicePostingItemResult.Failed(docNo, "Unable to post the document.");
        }
    }

    private sealed record InvoiceCreditLinePlan(
        string PoNo, short? PoRelNo, short? PoLineNo, short CreditLine,
        short? ReferencedInvoiceLine, string ItemCode, decimal Qty, decimal StdQty,
        decimal UnitPrice, decimal NetAmount, string? SellingUom, string? StdUom);

    private sealed record InvoiceCreditPlan(
        string InvoiceNo, DateTime DocDate, int CostingRevision, string RowVersion,
        long? ActiveEpochId, InvoiceCreditLinePlan[] Lines);

    private static bool InvoiceCreditPlansMatch(InvoiceCreditPlan? planned, InvoiceCreditPlan? current) =>
        ReferenceEquals(planned, current) || (planned is not null && current is not null
            && planned.InvoiceNo == current.InvoiceNo && planned.DocDate == current.DocDate
            && planned.CostingRevision == current.CostingRevision && planned.RowVersion == current.RowVersion
            && planned.ActiveEpochId == current.ActiveEpochId && planned.Lines.SequenceEqual(current.Lines));

    private static async Task<InvoiceCreditPlan?> PlanInvoiceCreditAsync(
        AppDbContext db, InventoryTenantScope write, PoInvoice? invoice, bool posting,
        CancellationToken cancellationToken)
    {
        if (invoice is null || invoice.DeletedAtUtc is not null
            || !string.Equals(invoice.Type, PoInvoiceTypes.CreditNote, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(invoice.Status, posting ? PoInvoiceStatuses.New : PoInvoiceStatuses.Posted,
                StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(invoice.InvNo))
            return null;
        var lines = invoice.Details.OrderBy(x => x.Line).Select(line => new InvoiceCreditLinePlan(
            (line.PoNo ?? string.Empty).Trim(), line.PoRelNo, line.PoLineNo, line.Line,
            line.ReferencedInvoiceLineNo, line.ICode, line.Qty, line.StdQty, line.UnitPrice,
            line.NetAmount, line.SellingUom, line.StdUom)).ToArray();
        if (lines.Length == 0)
            return null;
        var epochId = await db.StockLedgerEpochs.AsNoTracking()
            .Where(x => x.CompanyCode == write.CompanyCode && x.BranchCode == write.BranchCode
                && x.Status == StockLedgerEpochStatuses.Active)
            .Select(x => (long?)x.Id).SingleOrDefaultAsync(cancellationToken);
        return new InvoiceCreditPlan(invoice.InvNo.Trim(), invoice.DocDate, invoice.CostingRevision,
            Convert.ToBase64String(invoice.RowVersion ?? []), epochId, lines);
    }

    private static async Task LockInvoiceCreditSourcesWithoutWaitingAsync(
        AppDbContext db, InventoryTenantScope write, string docNo, InvoiceCreditPlan plan,
        bool posting, CancellationToken cancellationToken)
    {
        // A different purchase operation can hold a source row while waiting for the branch.
        await db.PoInvoices.FromSqlInterpolated($@"SELECT * FROM dbo.POInvoice WITH (UPDLOCK, HOLDLOCK, NOWAIT)
            WHERE CompanyCode = {write.CompanyCode} AND BranchCode = {write.BranchCode} AND DocNo = {docNo}")
            .AsNoTracking().ToArrayAsync(cancellationToken);
        await db.PoInvoiceDetails.FromSqlInterpolated($@"SELECT * FROM dbo.POInvoiceDetail WITH (UPDLOCK, HOLDLOCK, NOWAIT)
            WHERE CompanyCode = {write.CompanyCode} AND BranchCode = {write.BranchCode} AND DocNo = {docNo}")
            .AsNoTracking().ToArrayAsync(cancellationToken);
        await db.PoInvoices.FromSqlInterpolated($@"SELECT * FROM dbo.POInvoice WITH (UPDLOCK, HOLDLOCK, NOWAIT)
            WHERE CompanyCode = {write.CompanyCode} AND BranchCode = {write.BranchCode} AND DocNo = {plan.InvoiceNo}")
            .AsNoTracking().ToArrayAsync(cancellationToken);
        await db.PoInvoiceDetails.FromSqlInterpolated($@"SELECT * FROM dbo.POInvoiceDetail WITH (UPDLOCK, HOLDLOCK, NOWAIT)
            WHERE CompanyCode = {write.CompanyCode} AND BranchCode = {write.BranchCode} AND DocNo = {plan.InvoiceNo}")
            .AsNoTracking().ToArrayAsync(cancellationToken);
        var tolerances = new List<(string Vendor, string ItemCode)>();
        var poKeys = plan.Lines.Where(x => x.PoNo.Length > 0 && x.PoRelNo is not null)
            .Select(x => (x.PoNo, PoRelNo: x.PoRelNo!.Value)).Distinct()
            .OrderBy(x => x.PoNo, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.PoRelNo);
        foreach (var poKey in poKeys)
        {
            var orders = await db.PoOrders.FromSqlInterpolated($@"SELECT * FROM dbo.POOrder WITH (UPDLOCK, HOLDLOCK, NOWAIT)
                WHERE CompanyCode = {write.CompanyCode} AND BranchCode = {write.BranchCode}
                    AND PONo = {poKey.PoNo} AND PORelNo = {poKey.PoRelNo}")
                .AsNoTracking().ToArrayAsync(cancellationToken);
            var lines = await db.PoOrderDetails.FromSqlInterpolated($@"SELECT * FROM dbo.PODetail WITH (UPDLOCK, HOLDLOCK, NOWAIT)
                WHERE CompanyCode = {write.CompanyCode} AND BranchCode = {write.BranchCode}
                    AND PONo = {poKey.PoNo} AND PORelNo = {poKey.PoRelNo}")
                .AsNoTracking().ToArrayAsync(cancellationToken);
            var vendor = (orders.SingleOrDefault()?.VendCode ?? string.Empty).Trim();
            if (posting && vendor.Length > 0)
            {
                foreach (var creditLine in plan.Lines.Where(x =>
                    string.Equals(x.PoNo, poKey.PoNo, StringComparison.OrdinalIgnoreCase) && x.PoRelNo == poKey.PoRelNo))
                {
                    var itemCode = (lines.SingleOrDefault(x => x.Line == creditLine.PoLineNo)?.ICode ?? string.Empty).Trim();
                    if (itemCode.Length > 0) tolerances.Add((vendor, itemCode));
                }
            }
        }
        var credits = await db.PoInvoices.FromSqlInterpolated($@"SELECT * FROM dbo.POInvoice WITH (UPDLOCK, HOLDLOCK, NOWAIT, INDEX(IX_POInvoice_Company_Branch_InvNo))
            WHERE CompanyCode = {write.CompanyCode} AND BranchCode = {write.BranchCode} AND InvNo = {plan.InvoiceNo}")
            .AsNoTracking().ToArrayAsync(cancellationToken);
        foreach (var credit in credits.OrderBy(x => x.DocNo, StringComparer.Ordinal))
        {
            await db.PoInvoiceDetails.FromSqlInterpolated($@"SELECT * FROM dbo.POInvoiceDetail WITH (UPDLOCK, HOLDLOCK, NOWAIT)
                WHERE CompanyCode = {write.CompanyCode} AND BranchCode = {write.BranchCode} AND DocNo = {credit.DocNo}")
                .AsNoTracking().ToArrayAsync(cancellationToken);
        }
        await db.StockLedgerEpochs.FromSqlInterpolated($@"SELECT * FROM dbo.StockLedgerEpoch WITH (UPDLOCK, HOLDLOCK, NOWAIT, INDEX(UQ_StockLedgerEpoch_ActiveBranch))
            WHERE CompanyCode = {write.CompanyCode} AND BranchCode = {write.BranchCode} AND Status = N'ACTIVE'")
            .AsNoTracking().ToArrayAsync(cancellationToken);
        foreach (var (vendor, itemCode) in tolerances.Distinct()
            .OrderBy(x => x.Vendor, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.ItemCode, StringComparer.OrdinalIgnoreCase))
        {
            await db.PoVendorByItems.FromSqlInterpolated($@"SELECT * FROM dbo.POVendorByItem WITH (UPDLOCK, HOLDLOCK, NOWAIT, INDEX(IX_POVendorByItem_Company_ICode_Vendor))
                WHERE CompanyCode = {write.CompanyCode} AND ICode = {itemCode} AND Vendor = {vendor}
                    AND (BranchCode = {write.BranchCode} OR BranchCode IS NULL OR BranchCode = N'')")
                .AsNoTracking().ToArrayAsync(cancellationToken);
        }
    }

    private sealed record InvoiceLinePlan(
        string PoNo, short? PoRelNo, short? PoLineNo, short InvoiceLine, short? ReferencedInvoiceLine, string ItemCode,
        decimal Qty, decimal StdQty, decimal UnitPrice, decimal NetAmount, string? SellingUom, string? StdUom);

    private sealed record InvoicePlan(DateTime DocDate, int CostingRevision, string RowVersion,
        long? ActiveEpochId, InvoiceLinePlan[] Lines);

    private static bool InvoicePlansMatch(InvoicePlan? planned, InvoicePlan? current) =>
        ReferenceEquals(planned, current) || (planned is not null && current is not null
            && planned.DocDate == current.DocDate && planned.CostingRevision == current.CostingRevision
            && planned.RowVersion == current.RowVersion && planned.ActiveEpochId == current.ActiveEpochId
            && planned.Lines.SequenceEqual(current.Lines));

    private static async Task<InvoicePlan?> PlanInvoiceAsync(
        AppDbContext db, InventoryTenantScope write, PoInvoice? invoice, bool posting, CancellationToken cancellationToken)
    {
        if (invoice is null || invoice.DeletedAtUtc is not null
            || !string.Equals(invoice.Type, PoInvoiceTypes.Invoice, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(invoice.Status, posting ? PoInvoiceStatuses.New : PoInvoiceStatuses.Posted,
                StringComparison.OrdinalIgnoreCase))
            return null;
        var lines = invoice.Details.OrderBy(x => x.Line).Select(line => new InvoiceLinePlan(
            (line.PoNo ?? string.Empty).Trim(), line.PoRelNo, line.PoLineNo, line.Line, line.ReferencedInvoiceLineNo, line.ICode,
            line.Qty, line.StdQty, line.UnitPrice, line.NetAmount, line.SellingUom, line.StdUom)).ToArray();
        if (lines.Length == 0)
            return null;
        var activeEpochId = await db.StockLedgerEpochs.AsNoTracking()
            .Where(x => x.CompanyCode == write.CompanyCode && x.BranchCode == write.BranchCode
                && x.Status == StockLedgerEpochStatuses.Active)
            .Select(x => (long?)x.Id).SingleOrDefaultAsync(cancellationToken);
        return new InvoicePlan(invoice.DocDate, invoice.CostingRevision,
            Convert.ToBase64String(invoice.RowVersion ?? []), activeEpochId, lines);
    }

    private static async Task LockInvoiceSourcesWithoutWaitingAsync(
        AppDbContext db, InventoryTenantScope write, string docNo, InvoicePlan plan,
        bool posting, CancellationToken cancellationToken)
    {
        // Other purchase operations can hold source rows while seeking the branch lock.
        await db.PoInvoices.FromSqlInterpolated($@"SELECT * FROM dbo.POInvoice WITH (UPDLOCK, HOLDLOCK, NOWAIT)
            WHERE CompanyCode = {write.CompanyCode} AND BranchCode = {write.BranchCode} AND DocNo = {docNo}")
            .AsNoTracking().ToArrayAsync(cancellationToken);
        await db.PoInvoiceDetails.FromSqlInterpolated($@"SELECT * FROM dbo.POInvoiceDetail WITH (UPDLOCK, HOLDLOCK, NOWAIT)
            WHERE CompanyCode = {write.CompanyCode} AND BranchCode = {write.BranchCode} AND DocNo = {docNo}")
            .AsNoTracking().ToArrayAsync(cancellationToken);
        var tolerances = new List<(string Vendor, string ItemCode)>();
        var poKeys = plan.Lines.Where(x => x.PoNo.Length > 0 && x.PoRelNo is not null)
            .Select(x => (x.PoNo, PoRelNo: x.PoRelNo!.Value)).Distinct()
            .OrderBy(x => x.PoNo, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.PoRelNo);
        foreach (var poKey in poKeys)
        {
            var orders = await db.PoOrders.FromSqlInterpolated($@"SELECT * FROM dbo.POOrder WITH (UPDLOCK, HOLDLOCK, NOWAIT)
                WHERE CompanyCode = {write.CompanyCode} AND BranchCode = {write.BranchCode}
                    AND PONo = {poKey.PoNo} AND PORelNo = {poKey.PoRelNo}")
                .AsNoTracking().ToArrayAsync(cancellationToken);
            var lines = await db.PoOrderDetails.FromSqlInterpolated($@"SELECT * FROM dbo.PODetail WITH (UPDLOCK, HOLDLOCK, NOWAIT)
                WHERE CompanyCode = {write.CompanyCode} AND BranchCode = {write.BranchCode}
                    AND PONo = {poKey.PoNo} AND PORelNo = {poKey.PoRelNo}")
                .AsNoTracking().ToArrayAsync(cancellationToken);
            var vendor = (orders.SingleOrDefault()?.VendCode ?? string.Empty).Trim();
            if (posting && vendor.Length > 0)
            {
                foreach (var invoiceLine in plan.Lines.Where(x =>
                    string.Equals(x.PoNo, poKey.PoNo, StringComparison.OrdinalIgnoreCase) && x.PoRelNo == poKey.PoRelNo))
                {
                    var itemCode = (lines.SingleOrDefault(x => x.Line == invoiceLine.PoLineNo)?.ICode ?? string.Empty).Trim();
                    if (itemCode.Length > 0) tolerances.Add((vendor, itemCode));
                }
            }
        }
        await db.StockLedgerEpochs.FromSqlInterpolated($@"SELECT * FROM dbo.StockLedgerEpoch WITH (UPDLOCK, HOLDLOCK, NOWAIT, INDEX(UQ_StockLedgerEpoch_ActiveBranch))
            WHERE CompanyCode = {write.CompanyCode} AND BranchCode = {write.BranchCode} AND Status = N'ACTIVE'")
            .AsNoTracking().ToArrayAsync(cancellationToken);
        if (!posting)
        {
            await db.PoInvoices.FromSqlInterpolated($@"SELECT * FROM dbo.POInvoice WITH (UPDLOCK, HOLDLOCK, NOWAIT, INDEX(IX_POInvoice_Company_Branch_InvNo))
                WHERE CompanyCode = {write.CompanyCode} AND BranchCode = {write.BranchCode} AND InvNo = {docNo}")
                .AsNoTracking().ToArrayAsync(cancellationToken);
            await db.PoCdns.FromSqlInterpolated($@"SELECT * FROM dbo.PoCdn WITH (UPDLOCK, HOLDLOCK, NOWAIT, INDEX(IX_PoCdn_Company_Branch_InvNo))
                WHERE CompanyCode = {write.CompanyCode} AND BranchCode = {write.BranchCode} AND InvNo = {docNo}")
                .AsNoTracking().ToArrayAsync(cancellationToken);
        }
        foreach (var (vendor, itemCode) in tolerances.Distinct()
            .OrderBy(x => x.Vendor, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.ItemCode, StringComparer.OrdinalIgnoreCase))
        {
            await db.PoVendorByItems.FromSqlInterpolated($@"SELECT * FROM dbo.POVendorByItem WITH (UPDLOCK, HOLDLOCK, NOWAIT, INDEX(IX_POVendorByItem_Company_ICode_Vendor))
                WHERE CompanyCode = {write.CompanyCode} AND ICode = {itemCode} AND Vendor = {vendor}
                    AND (BranchCode = {write.BranchCode} OR BranchCode IS NULL OR BranchCode = N'')")
                .AsNoTracking().ToArrayAsync(cancellationToken);
        }
    }

    private async Task<(string? Error, ErpOperatorError? OperatorError)> PostInvoiceCostingAsync(
        AppDbContext db,
        InventoryTenantScope write,
        PoInvoice invoice,
        CancellationToken cancellationToken,
        ConsumedInvoicePlan? consumedPlan = null,
        CanceledSaleInvoiceReplayPlan? canceledSaleRepost = null)
    {
        // The legacy test harness and pre-cutover branches do not have a V2 coordinator. In
        // that mode the existing commercial posting remains the source of truth. Once V2 is
        // active, both purchase INV and the older quantity-correction CN must pass through the
        // immutable settlement pipeline before they can be marked POSTED.
        var isInvoice = string.Equals(invoice.Type, PoInvoiceTypes.Invoice, StringComparison.OrdinalIgnoreCase);
        var isCreditNote = string.Equals(invoice.Type, PoInvoiceTypes.CreditNote, StringComparison.OrdinalIgnoreCase);
        if (!isInvoice && !isCreditNote)
            return (null, null);
        if (_stockCoordinator is null || _costPostingCommands is null || _costAdjustments is null || _receiptSettlements is null)
            return (await PurchaseCostingAvailabilityGuard.EnsureLegacyAllowedAsync(db, write.CompanyCode, write.BranchCode!, cancellationToken), null);

        PoInvoice? referencedInvoice = null;
        if (isCreditNote)
        {
            referencedInvoice = await _invoices.GetWithDetailsAsync(
                db,
                write.CompanyCode,
                write.BranchCode,
                invoice.InvNo ?? string.Empty,
                cancellationToken);
            if (referencedInvoice is null
                || !string.Equals(referencedInvoice.Type, PoInvoiceTypes.Invoice, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(referencedInvoice.Status, PoInvoiceStatuses.Posted, StringComparison.OrdinalIgnoreCase))
            {
                return ($"Posted purchase invoice {invoice.InvNo} was not found for credit-note costing.", null);
            }
        }

        var snapshot = new
        {
            invoice.DocNo,
            invoice.Type,
            invoice.DocDate,
            invoice.Currency,
            invoice.CurrRate,
            invoice.CostingRevision,
            Lines = invoice.Details.OrderBy(x => x.Line).Select(x => new
            {
                x.Line,
                x.ICode,
                x.StdQty,
                x.NetAmount,
                x.PoNo,
                x.PoRelNo,
                x.PoLineNo,
                x.ReferencedInvoiceLineNo
            }).ToArray()
        };
        var command = _costPostingCommands.Create(new PurchaseCostPostingRequest(
            SourceDocumentType: isCreditNote ? "PO_INVOICE_CN" : "PO_INVOICE",
            SourceDocumentId: invoice.DocNo,
            SourceDocumentNo: invoice.DocNo,
            CostingRevision: invoice.CostingRevision,
            PostingRole: "PRIMARY",
            EffectiveAt: invoice.DocDate,
            SourceSnapshot: snapshot));

        var begin = await _stockCoordinator.BeginInTransactionAsync(
            db, command, cancellationToken);
        if (begin.Error is not null)
            return (begin.Error.Message, null);
        if (!begin.LedgerEnabled || begin.WasReplay || begin.Context is null)
            return (null, null);

        var completed = false;
        try
        {
            var costingEffectiveAt = referencedInvoice?.DocDate ?? invoice.DocDate;
            begin.Context.CostMethod = await _costMethods.ResolveAsync(
                db, write.CompanyCode, write.BranchCode!, costingEffectiveAt, cancellationToken);
            if (canceledSaleRepost is not null && begin.Context.CostMethod != StockCostMethods.MovingAverage)
                return ("The canceled-sale costing method changed. Retry the document.", null);
            var settlement = isCreditNote
                ? await _receiptSettlements.ReverseCreditNoteAsync(
                    db,
                    invoice,
                    referencedInvoice!,
                    begin.Context.CostMethod,
                    begin.Context.Posting.Id,
                    write.UserId,
                    cancellationToken)
                : await _receiptSettlements.AllocateInvoiceAsync(
                    db,
                    invoice,
                    begin.Context.CostMethod,
                    begin.Context.Posting.Id,
                    write.UserId,
                    cancellationToken);
            if (!settlement.Succeeded)
                return (settlement.Error ?? (isCreditNote
                    ? "Purchase credit-note settlement reversal failed."
                    : "Purchase receipt settlement failed."), null);

            IReadOnlyCollection<PurchaseCostAdjustmentRequest> adjustments = settlement.Adjustments;
            var useIssueReplay = false;
            var useFifoIssueReplay = false;
            if (begin.Context.CostMethod == StockCostMethods.MovingAverage)
            {
                // A later stock movement was valued without this historical
                // price change. The same rule applies to a purchase invoice
                // and a credit note until their descendants can be replayed.
                var affectedItems = settlement.Adjustments.Where(a => a.TotalAdjustmentAmount != 0m
                        || a.InventoryAdjustmentAmount != 0m)
                    .Select(a => a.ItemCode).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var hasCanceledSale = affectedItems.Length > 0 && await HasLaterCanceledSaleAsync(db, write.CompanyCode,
                        write.BranchCode!, begin.Context.Epoch.Id, begin.Context.Posting.EffectiveAt,
                        begin.Context.Posting.PostingSequence, affectedItems, cancellationToken);
                if (hasCanceledSale && canceledSaleRepost is null)
                    return ($"Cannot post purchase {(isCreditNote ? "credit note" : "invoice")} {invoice.DocNo}: a canceled sale has stock costs that must be recalculated first.", null);
                if (canceledSaleRepost is not null && (!isInvoice || !hasCanceledSale || !canceledSaleRepost.Posting
                        || begin.Context.Epoch.Id != canceledSaleRepost.EpochId
                        || begin.Context.Posting.PostingSequence != canceledSaleRepost.Watermark + 1))
                    return ("The canceled sale changed after invoice repost planning. Retry the document.", null);
                if (affectedItems.Length > 0 && await HasLaterActiveWacCostAsync(db, write.CompanyCode,
                        write.BranchCode!, begin.Context.Epoch.Id, begin.Context.Posting.EffectiveAt,
                        begin.Context.Posting.PostingSequence, affectedItems, cancellationToken,
                        canceledSaleRepost?.SaleCycleFactIds))
                {
                    if (!isInvoice || consumedPlan is null || consumedPlan.FifoReplay is not null
                        || begin.Context.Epoch.Id != consumedPlan.EpochId
                        || begin.Context.Posting.PostingSequence != consumedPlan.Watermark + 1
                        || settlement.Adjustments.Count != 1 || settlement.Adjustments[0] != consumedPlan.Adjustment
                        || settlement.Settlements.Count != 1
                        || settlement.Settlements[0].ReceiptValuationFactId != consumedPlan.ReceiptFactId)
                        return ($"Cannot post purchase {(isCreditNote ? "credit note" : "invoice")} {invoice.DocNo} while later stock costing needs its price variance replayed.", null);
                    var original = settlement.Adjustments[0];
                    var positive = original.TotalAdjustmentAmount > 0m;
                    var inventoryAmount = consumedPlan.IssueReplay?.InventoryVariance ?? 0m;
                    var consumedAmount = consumedPlan.IssueReplay?.ConsumedVariance ?? original.TotalAdjustmentAmount;
                    useIssueReplay = consumedPlan.IssueReplay is not null;
                    adjustments = [original with
                    {
                        InventoryAdjustmentAmount = inventoryAmount,
                        ConsumedVarianceAmount = consumedAmount,
                        ValueAdjustment = new StockValueAdjustmentRequest(original.SourceDocumentLine, 0,
                            original.ItemCode, consumedPlan.BaseUom, Math.Abs(inventoryAmount), positive ? 1 : -1,
                            positive ? "PURCHASE_PRICE_VARIANCE_IN" : "PURCHASE_PRICE_VARIANCE_OUT",
                            StockValuationSources.PurchasePriceVariance,
                            SourceDocumentLine: original.SourceDocumentLine.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            OriginalValuationFactId: consumedPlan.ReceiptFactId)
                    }];
                }
            }
            else if (begin.Context.CostMethod == StockCostMethods.Fifo)
            {
                var affectedItems = settlement.Adjustments.Where(a => a.TotalAdjustmentAmount != 0m
                        || a.InventoryAdjustmentAmount != 0m)
                    .Select(a => a.ItemCode).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (affectedItems.Length > 0 && await HasLaterCanceledSaleAsync(db, write.CompanyCode,
                        write.BranchCode!, begin.Context.Epoch.Id, begin.Context.Posting.EffectiveAt,
                        begin.Context.Posting.PostingSequence, affectedItems, cancellationToken))
                    return ($"Cannot post purchase {(isCreditNote ? "credit note" : "invoice")} {invoice.DocNo}: a canceled sale has stock costs that must be recalculated first.", null);
                if (affectedItems.Length > 0 && await HasLaterActiveWacCostAsync(db, write.CompanyCode,
                        write.BranchCode!, begin.Context.Epoch.Id, begin.Context.Posting.EffectiveAt,
                        begin.Context.Posting.PostingSequence, affectedItems, cancellationToken))
                {
                    if (!isInvoice || consumedPlan?.FifoReplay is null
                        || begin.Context.Epoch.Id != consumedPlan.EpochId
                        || begin.Context.Posting.PostingSequence != consumedPlan.Watermark + 1
                        || settlement.Adjustments.Count != 1 || settlement.Adjustments[0] != consumedPlan.Adjustment
                        || settlement.Settlements.Count != 1
                        || settlement.Settlements[0].ReceiptValuationFactId != consumedPlan.ReceiptFactId)
                        return ($"Cannot post purchase {(isCreditNote ? "credit note" : "invoice")} {invoice.DocNo} while later stock costing needs its price variance replayed.", null);
                    var original = settlement.Adjustments[0];
                    var positive = original.TotalAdjustmentAmount > 0m;
                    useFifoIssueReplay = true;
                    adjustments = [original with
                    {
                        InventoryAdjustmentAmount = original.TotalAdjustmentAmount,
                        ConsumedVarianceAmount = 0m,
                        ValueAdjustment = new StockValueAdjustmentRequest(original.SourceDocumentLine, 0,
                            original.ItemCode, consumedPlan.BaseUom, Math.Abs(original.TotalAdjustmentAmount),
                            positive ? 1 : -1,
                            positive ? "PURCHASE_PRICE_VARIANCE_IN" : "PURCHASE_PRICE_VARIANCE_OUT",
                            StockValuationSources.PurchasePriceVariance,
                            SourceDocumentLine: original.SourceDocumentLine.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            OriginalValuationFactId: consumedPlan.ReceiptFactId)
                    }];
                }
            }

            if (consumedPlan?.IssueReplay is not null && !useIssueReplay
                || consumedPlan?.FifoReplay is not null && !useFifoIssueReplay)
                return ("The later issue changed after invoice replay planning. Retry the document.", null);
            if (canceledSaleRepost is not null)
            {
                if (useIssueReplay || consumedPlan is not null || settlement.Adjustments.Count != 1
                    || settlement.Settlements.Count != 1
                    || settlement.Settlements[0].ReceiptValuationFactId != canceledSaleRepost.ReceiptFactId
                    || canceledSaleRepost.InitialAdjustment is not null
                        && canceledSaleRepost.InitialAdjustment != settlement.Adjustments[0])
                    return ("The canceled-sale invoice evidence changed. Retry the document.", null);
                long correctionRootId;
                if (canceledSaleRepost.PrimaryCorrection)
                {
                    correctionRootId = begin.Context.Posting.Id;
                    await WriteCanceledSaleInvoiceCorrectionAsync(begin.Context, canceledSaleRepost,
                        settlement.Adjustments[0], cancellationToken);
                }
                else
                {
                    if (canceledSaleRepost.SaleCorrectionId is not long correctionId)
                        return ("The canceled-sale invoice evidence changed. Retry the document.", null);
                    correctionRootId = await db.StockValuationFacts.AsNoTracking().Where(f => f.Id == correctionId)
                        .Select(f => f.StockPostingId).SingleAsync(cancellationToken);
                    await WriteCanceledSaleInvoiceCorrectionUndoAsync(begin.Context, canceledSaleRepost,
                        settlement.Adjustments[0], cancellationToken);
                }
                await _stockCoordinator.CompleteReplayInTransactionAsync(begin.Context, [], cancellationToken);
                if (!await StockValuationSnapshotBuilder.ValidateReversedSaleCorrectionsAsync(db,
                        write.CompanyCode, write.BranchCode!, [correctionRootId], cancellationToken))
                    throw InvoiceReplayInvalid("The canceled-sale repost has incomplete audit evidence.");
            }
            else if (useIssueReplay)
            {
                var required = await WriteInvoiceIssueReplayAsync(begin.Context, consumedPlan!.Fingerprint,
                    consumedPlan.Watermark, consumedPlan.IssueReplay!, adjustments.Single(), cancellationToken);
                await _stockCoordinator.CompleteReplayInTransactionAsync(begin.Context, required, cancellationToken);
            }
            else if (useFifoIssueReplay)
            {
                var required = await WriteCdnFifoReplayAsync(begin.Context, consumedPlan!.Fingerprint,
                    consumedPlan.Watermark, consumedPlan.FifoReplay!, adjustments.Single(), cancellationToken);
                await _stockCoordinator.CompleteReplayInTransactionAsync(begin.Context, required, cancellationToken);
            }
            else
            {
                await _costAdjustments.AppendInTransactionAsync(
                    begin.Context, adjustments, cancellationToken);
                await _stockCoordinator.CompleteInTransactionAsync(begin.Context, cancellationToken);
            }
            completed = true;
            return (null, null);
        }
        catch (StockLedgerException ex)
        {
            var reference = ErpOperatorErrors.NewReferenceId();
            _logger.LogWarning(ex,
                "Purchase invoice {DocNo} costing rejected: {Code} (ref {Reference})",
                invoice.DocNo, ex.Error.Code, reference);
            return (ex.Error.Message,
                ErpOperatorErrors.FromLedgerError(ex.Error, ErpErrorOrigin.Purchase,
                    ErpDocumentKind.PurchaseInvoice, invoice.DocNo, ErpErrorAction.Post, reference));
        }
        finally
        {
            if (!completed)
                await _stockCoordinator.AbortInTransactionAsync(begin.Context, CancellationToken.None);
        }
    }

    private async Task<PoInvoicePostingItemResult> RollbackOneAsync(
        InventoryTenantScope write,
        PoInvoiceKeyedRequest item,
        CancellationToken cancellationToken)
    {
        var docNo = (item.DocNo ?? string.Empty).Trim();
        InvoicePlan? invoiceClosePlan;
        InvoiceCreditPlan? creditClosePlan;
        try
        {
            await using var preview = await _dbFactory.CreateDbContextAsync(cancellationToken);
            var snapshot = await preview.PoInvoices.AsNoTracking().Include(x => x.Details)
                .SingleOrDefaultAsync(x => x.CompanyCode == write.CompanyCode
                    && x.BranchCode == write.BranchCode && x.DocNo == docNo, cancellationToken);
            invoiceClosePlan = await PlanInvoiceAsync(preview, write, snapshot, posting: false, cancellationToken);
            creditClosePlan = await PlanInvoiceCreditAsync(preview, write, snapshot, posting: false, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Unable to check purchase invoice rollback state for {DocNo}", docNo);
            return PoInvoicePostingItemResult.Failed(docNo, "Unable to check the purchase document or costing state. Try again.");
        }
        TestHookAfterSingleLineRollbackPreflight?.Invoke();
        InvoiceIssueRemovalPlan? issueRemoval = null;
        CanceledSaleInvoiceReplayPlan? canceledSaleRemoval = null;
        if (_openPeriodBackdatedReplayEnabled && _branchStockLock is not null && _receiptSettlements is not null)
        {
            try
            {
                await using var preview = await _dbFactory.CreateDbContextAsync(cancellationToken);
                var posted = await preview.PoInvoices.AsNoTracking().Include(x => x.Details)
                    .SingleOrDefaultAsync(x => x.CompanyCode == write.CompanyCode
                        && x.BranchCode == write.BranchCode && x.DocNo == docNo, cancellationToken);
                if (posted is not null)
                {
                    canceledSaleRemoval = await PlanCanceledSaleInvoiceReplayAsync(preview, posted, cancellationToken);
                    if (canceledSaleRemoval is null)
                        issueRemoval = await PlanInvoiceIssueRemovalAsync(preview, posted, cancellationToken);
                }
            }
            catch (StockLedgerException) { /* The existing rollback guard remains authoritative. */ }
            catch (ArgumentException) { /* Unprovable historical evidence stays blocked. */ }
            catch (InvalidOperationException) { /* Ambiguous historical evidence stays blocked. */ }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Unable to plan purchase invoice rollback {DocNo}", docNo);
                return PoInvoicePostingItemResult.Failed(docNo, "Unable to check the historical stock for this document.");
            }
        }
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            if (issueRemoval is not null || canceledSaleRemoval is not null || invoiceClosePlan is not null || creditClosePlan is not null)
            {
                await (_branchStockLock ?? new BranchStockTransactionLock())
                    .AcquireAsync(db, write.CompanyCode, write.BranchCode!, cancellationToken);
                if (invoiceClosePlan is not null && db.Database.IsSqlServer())
                    await LockInvoiceSourcesWithoutWaitingAsync(db, write, docNo, invoiceClosePlan, posting: false, cancellationToken);
                if (creditClosePlan is not null && db.Database.IsSqlServer())
                    await LockInvoiceCreditSourcesWithoutWaitingAsync(db, write, docNo, creditClosePlan, posting: false, cancellationToken);
                if ((issueRemoval is not null || canceledSaleRemoval is not null) && db.Database.IsSqlServer())
                {
                    var poNo = issueRemoval?.PoNo ?? canceledSaleRemoval!.PoNo;
                    var poRelNo = issueRemoval?.PoRelNo ?? canceledSaleRemoval!.PoRelNo;
                    var poLineNo = issueRemoval?.PoLineNo ?? canceledSaleRemoval!.PoLineNo;
                    await db.PoInvoices.FromSqlInterpolated($@"SELECT * FROM dbo.POInvoice WITH (UPDLOCK, HOLDLOCK, NOWAIT)
                        WHERE CompanyCode = {write.CompanyCode} AND BranchCode = {write.BranchCode} AND DocNo = {docNo}")
                        .AsNoTracking().ToArrayAsync(cancellationToken);
                    await db.PoInvoiceDetails.FromSqlInterpolated($@"SELECT * FROM dbo.POInvoiceDetail WITH (UPDLOCK, HOLDLOCK, NOWAIT)
                        WHERE CompanyCode = {write.CompanyCode} AND BranchCode = {write.BranchCode} AND DocNo = {docNo}")
                        .AsNoTracking().ToArrayAsync(cancellationToken);
                    await db.PoOrders.FromSqlInterpolated($@"SELECT * FROM dbo.POOrder WITH (UPDLOCK, HOLDLOCK, NOWAIT)
                        WHERE CompanyCode = {write.CompanyCode} AND BranchCode = {write.BranchCode}
                            AND PONo = {poNo} AND PORelNo = {poRelNo}")
                        .AsNoTracking().ToArrayAsync(cancellationToken);
                    await db.PoOrderDetails.FromSqlInterpolated($@"SELECT * FROM dbo.PODetail WITH (UPDLOCK, HOLDLOCK, NOWAIT)
                        WHERE CompanyCode = {write.CompanyCode} AND BranchCode = {write.BranchCode}
                            AND PONo = {poNo} AND PORelNo = {poRelNo} AND Line = {poLineNo}")
                        .AsNoTracking().ToArrayAsync(cancellationToken);
                    if (issueRemoval is not null && !await LockInvoiceLaterGoodsReceiptOrdersAsync(db, write.CompanyCode, write.BranchCode!,
                            issueRemoval.IssueReplay?.GoodsReceipts ?? issueRemoval.FifoReplay?.GoodsReceipts, cancellationToken))
                    {
                        await tx.RollbackAsync(cancellationToken);
                        return PoInvoicePostingItemResult.Failed(docNo, "The later receipt purchase evidence changed. Retry the invoice rollback.");
                    }
                    if (issueRemoval is not null && !await LockInvoiceDirectSalesAsync(db, write.CompanyCode, write.BranchCode!,
                            issueRemoval.IssueReplay?.Sales ?? issueRemoval.FifoReplay?.Sales, cancellationToken))
                    {
                        await tx.RollbackAsync(cancellationToken);
                        return PoInvoicePostingItemResult.Failed(docNo, "The later sale changed. Retry the invoice rollback.");
                    }
                    if (issueRemoval is not null && !await LockInvoiceDeliverySalesAsync(db, write.CompanyCode, write.BranchCode!,
                            issueRemoval.IssueReplay?.Deliveries ?? issueRemoval.FifoReplay?.Deliveries, cancellationToken))
                    {
                        await tx.RollbackAsync(cancellationToken);
                        return PoInvoicePostingItemResult.Failed(docNo, "The later delivery changed. Retry the invoice rollback.");
                    }
                    if (canceledSaleRemoval is not null && !await LockCanceledSaleInvoiceAsync(
                            db, write.CompanyCode, write.BranchCode!, canceledSaleRemoval, cancellationToken))
                    {
                        await tx.RollbackAsync(cancellationToken);
                        return PoInvoicePostingItemResult.Failed(docNo, "The canceled sale changed. Retry the invoice rollback.");
                    }
                }
            }
            var invoice = await _invoices.LockForUpdateAsync(db, write.CompanyCode, write.BranchCode, docNo, cancellationToken);
            if (invoice is null)
            {
                await tx.RollbackAsync(cancellationToken);
                return PoInvoicePostingItemResult.Failed(docNo, "Document was not found.");
            }

            if (invoice.DeletedAtUtc is not null)
            {
                await tx.RollbackAsync(cancellationToken);
                return PoInvoicePostingItemResult.Failed(
                    docNo, TransactionLifecycleGuard.ArchivedError(invoice.DeletedAtUtc, "This document")!);
            }

            if (string.Equals(invoice.Status, PoInvoiceStatuses.New, StringComparison.OrdinalIgnoreCase))
            {
                await tx.RollbackAsync(cancellationToken);
                return PoInvoicePostingItemResult.Failed(docNo, "Document is not POSTED.");
            }

            if (!string.Equals(invoice.Status, PoInvoiceStatuses.Posted, StringComparison.OrdinalIgnoreCase))
            {
                await tx.RollbackAsync(cancellationToken);
                return PoInvoicePostingItemResult.Failed(docNo, "Only POSTED documents can be rolled back.");
            }

            if (await IvPeriodCloseGuard.EnsureOpenAsync(
                    db, write.CompanyCode, write.BranchCode, invoice.DocDate, cancellationToken)
                is string rollbackPeriodError)
            {
                await tx.RollbackAsync(cancellationToken);
                return PoInvoicePostingItemResult.Failed(docNo, rollbackPeriodError);
            }

            await db.Entry(invoice).Collection(x => x.Details).LoadAsync(cancellationToken);
            if (!InvoicePlansMatch(invoiceClosePlan, await PlanInvoiceAsync(db, write, invoice, posting: false, cancellationToken)))
            {
                await tx.RollbackAsync(cancellationToken);
                return PoInvoicePostingItemResult.Failed(docNo, "The purchase invoice changed. Reload and retry.");
            }
            if (!InvoiceCreditPlansMatch(creditClosePlan, await PlanInvoiceCreditAsync(db, write, invoice, posting: false, cancellationToken)))
            {
                await tx.RollbackAsync(cancellationToken);
                return PoInvoicePostingItemResult.Failed(docNo, "The purchase credit or costing state changed. Reload and retry.");
            }

            if (string.Equals(invoice.Type, PoInvoiceTypes.Invoice, StringComparison.OrdinalIgnoreCase))
            {
                var hasCn = await _invoices.HasPostedCnReferencingInvAsync(
                    db, write.CompanyCode, write.BranchCode, invoice.DocNo, cancellationToken);
                if (hasCn)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return PoInvoicePostingItemResult.Failed(
                        docNo,
                        "Cannot rollback invoice while posted credit notes still reference it.");
                }

                // C25: a purchase CN/DN pins the invoice for as long as it is NEW or POSTED.
                // Rolling back would strand its reservation basis and its InvLineNo traceability.
                var hasPoCdn = await _cdns.ExistsForInvoiceAsync(
                    db, write.CompanyCode, write.BranchCode, invoice.DocNo, cancellationToken);
                if (hasPoCdn)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return PoInvoicePostingItemResult.Failed(
                        docNo,
                        "Cannot rollback invoice while a purchase credit/debit note still references it.");
                }
            }

            if (item.RowVersion is { Length: > 0 })
            {
                if (!RowVersionsEqual(invoice.RowVersion, item.RowVersion))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return PoInvoicePostingItemResult.Failed(docNo, "Document was changed by another user.");
                }

                db.Entry(invoice).Property(x => x.RowVersion).OriginalValue = item.RowVersion;
            }

            if (issueRemoval is not null)
            {
                var lockedPlan = await PlanInvoiceIssueRemovalAsync(db, invoice, cancellationToken);
                if (lockedPlan is null || lockedPlan.Fingerprint != issueRemoval.Fingerprint)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return PoInvoicePostingItemResult.Failed(docNo, "The historical stock or purchase evidence changed. Retry the invoice rollback.");
                }
            }
            if (canceledSaleRemoval is not null)
            {
                var lockedPlan = await PlanCanceledSaleInvoiceReplayAsync(db, invoice, cancellationToken);
                if (lockedPlan is null || lockedPlan.Fingerprint != canceledSaleRemoval.Fingerprint)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return PoInvoicePostingItemResult.Failed(docNo, "The canceled sale or historical stock changed. Retry the invoice rollback.");
                }
            }
            // Rollback reverses the post sign.
            var applyError = await ApplyInvoiceQtyAsync(
                db, write, invoice, sign: -1, cancellationToken);
            if (applyError is not null)
            {
                await tx.RollbackAsync(cancellationToken);
                return PoInvoicePostingItemResult.Failed(docNo, applyError);
            }

            var (costingError, costingOperatorError) = await RollbackInvoiceCostingAsync(
                db, write, invoice, cancellationToken, issueRemoval, canceledSaleRemoval);
            if (costingError is not null)
            {
                await tx.RollbackAsync(cancellationToken);
                return costingOperatorError is null
                    ? PoInvoicePostingItemResult.Failed(docNo, costingError)
                    : PoInvoicePostingItemResult.Failed(docNo, costingError, costingOperatorError);
            }

            var now = DateTime.UtcNow;
            var uid = Truncate(write.UserId, 20);
            invoice.Status = PoInvoiceStatuses.New;
            invoice.CostingRevision = checked(invoice.CostingRevision + 1);
            invoice.RollbackDate = now;
            invoice.RollbackBy = uid;
            invoice.ModifiedDate = now;
            invoice.ModifiedBy = uid;
            TouchRowVersion(db, invoice);

            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return PoInvoicePostingItemResult.RolledBack(docNo);
        }
        catch (DbUpdateConcurrencyException)
        {
            await tx.RollbackAsync(cancellationToken);
            return PoInvoicePostingItemResult.Failed(docNo, "Document was changed by another user.");
        }
        catch (SqlException ex) when (ex.Number == 308 && (invoiceClosePlan is not null || creditClosePlan is not null || MissingCostingServices))
        {
            await tx.RollbackAsync(cancellationToken);
            return PoInvoicePostingItemResult.Failed(docNo, "A required purchase-document index is missing. Check the database setup before retrying.");
        }
        catch (SqlException ex) when (ex.Number == 1205)
        {
            await tx.RollbackAsync(cancellationToken);
            return PoInvoicePostingItemResult.Failed(docNo, "Database conflict. Try again.");
        }
        catch (SqlException ex) when (ex.Number == 1222)
        {
            await tx.RollbackAsync(cancellationToken);
            return PoInvoicePostingItemResult.Failed(docNo, "The purchase document is busy. Try again.");
        }
        catch (StockLedgerException ex)
        {
            await tx.RollbackAsync(cancellationToken);
            return PoInvoicePostingItemResult.Failed(docNo, ex.Error.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "PO invoice rollback failed for {DocNo}", docNo);
            await tx.RollbackAsync(cancellationToken);
            return PoInvoicePostingItemResult.Failed(docNo, "Unable to rollback the document.");
        }
    }

    private async Task<(string? Error, ErpOperatorError? OperatorError)> RollbackInvoiceCostingAsync(
        AppDbContext db,
        InventoryTenantScope write,
        PoInvoice invoice,
        CancellationToken cancellationToken,
        InvoiceIssueRemovalPlan? issueRemoval = null,
        CanceledSaleInvoiceReplayPlan? canceledSaleRemoval = null)
    {
        var isInvoice = string.Equals(invoice.Type, PoInvoiceTypes.Invoice, StringComparison.OrdinalIgnoreCase);
        var isCreditNote = string.Equals(invoice.Type, PoInvoiceTypes.CreditNote, StringComparison.OrdinalIgnoreCase);
        if (!isInvoice && !isCreditNote)
            return (null, null);
        if (_stockCoordinator is null || _costPostingCommands is null || _costAdjustments is null || _receiptSettlements is null)
            return (await PurchaseCostingAvailabilityGuard.EnsureLegacyAllowedAsync(db, write.CompanyCode, write.BranchCode!, cancellationToken), null);

        // The coordinator is registered on all branches, but the V2 ledger is only
        // authoritative after its epoch is activated. Preserve the legacy rollback
        // path before that cutover instead of requiring a V2 posting that cannot exist.
        var ledgerActive = await db.StockLedgerEpochs.AsNoTracking()
            .AnyAsync(x => x.CompanyCode == write.CompanyCode
                           && x.BranchCode == write.BranchCode
                           && x.Status == StockLedgerEpochStatuses.Active,
                cancellationToken);
        if (!ledgerActive)
            return (null, null);

        var sourceDocumentType = isCreditNote ? "PO_INVOICE_CN" : "PO_INVOICE";
        var original = await db.StockPostings.AsNoTracking()
            .Where(x => x.CompanyCode == write.CompanyCode
                        && x.BranchCode == write.BranchCode
                        && x.SourceModule == "PROCUREMENT"
                        && x.SourceDocumentType == sourceDocumentType
                        && x.SourceDocumentId == invoice.DocNo
                        && x.DocumentRevision == invoice.CostingRevision
                        && x.PostingRole == "PRIMARY"
                        && x.SealedAtUtc != null)
            .OrderByDescending(x => x.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (original is null)
            return ($"No sealed costing posting was found for {invoice.Type} {invoice.DocNo} revision {invoice.CostingRevision}.", null);

        PoInvoice? referencedInvoice = null;
        if (isCreditNote)
        {
            referencedInvoice = await _invoices.GetWithDetailsAsync(
                db,
                write.CompanyCode,
                write.BranchCode,
                invoice.InvNo ?? string.Empty,
                cancellationToken);
            if (referencedInvoice is null
                || !string.Equals(referencedInvoice.Type, PoInvoiceTypes.Invoice, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(referencedInvoice.Status, PoInvoiceStatuses.Posted, StringComparison.OrdinalIgnoreCase))
            {
                return ($"Posted purchase invoice {invoice.InvNo} was not found for credit-note rollback.", null);
            }
        }

        var snapshot = new
        {
            invoice.DocNo,
            invoice.Type,
            invoice.DocDate,
            invoice.Currency,
            invoice.CurrRate,
            invoice.CostingRevision,
            Lines = invoice.Details.OrderBy(x => x.Line).Select(x => new
            {
                x.Line,
                x.ICode,
                x.StdQty,
                x.NetAmount,
                x.PoNo,
                x.PoRelNo,
                x.PoLineNo,
                x.ReferencedInvoiceLineNo
            }).ToArray()
        };
        var command = _costPostingCommands.Create(new PurchaseCostPostingRequest(
            SourceDocumentType: sourceDocumentType,
            SourceDocumentId: invoice.DocNo,
            SourceDocumentNo: invoice.DocNo,
            CostingRevision: invoice.CostingRevision,
            PostingRole: "REVERSAL",
            EffectiveAt: original.EffectiveAt,
            SourceSnapshot: snapshot,
            ReasonCode: isCreditNote ? "PO_INVOICE_CN_ROLLBACK" : "PO_INVOICE_ROLLBACK",
            ReasonText: isCreditNote
                ? "Reverse purchase credit-note costing posting."
                : "Reverse purchase invoice costing posting.",
            ReversesPostingId: original.Id));

        var begin = await _stockCoordinator.BeginInTransactionAsync(
            db, command, cancellationToken);
        if (begin.Error is not null)
            return (begin.Error.Message, null);
        if (!begin.LedgerEnabled || begin.WasReplay || begin.Context is null)
            return (null, null);

        var completed = false;
        try
        {
            var costingEffectiveAt = referencedInvoice?.DocDate ?? original.EffectiveAt;
            begin.Context.CostMethod = await _costMethods.ResolveAsync(
                db, write.CompanyCode, write.BranchCode!, costingEffectiveAt, cancellationToken);
            var useIssueRemoval = false;
            var useFifoIssueRemoval = false;
            if (begin.Context.CostMethod == StockCostMethods.MovingAverage)
            {
                // Reversing an inventory-affecting purchase value after a later active
                // valuation would leave that descendant at its old WAC cost.
                // Until purchase-root historical repricing is supported, refuse it
                // under the branch lock before writing settlement reversals.
                var affectedItems = await db.PurchaseCostAdjustments.AsNoTracking()
                    .Where(a => a.CompanyCode == write.CompanyCode && a.BranchCode == write.BranchCode
                        && a.SourceDocumentType == sourceDocumentType && a.SourceDocumentNo == invoice.DocNo
                        && a.SourceCostingRevision == invoice.CostingRevision
                        && (a.InventoryAdjustmentAmount != 0m || isCreditNote && a.TotalAdjustmentAmount != 0m))
                    .Select(a => a.ItemCode).Distinct().ToArrayAsync(cancellationToken);
                var hasCanceledSale = affectedItems.Length > 0 && await HasLaterCanceledSaleAsync(db, write.CompanyCode,
                        write.BranchCode!, original.LedgerEpochId, original.EffectiveAt,
                        original.PostingSequence, affectedItems, cancellationToken);
                if (hasCanceledSale && canceledSaleRemoval is null)
                    return ($"Cannot roll back purchase {(isCreditNote ? "credit note" : "invoice")} {invoice.DocNo}: a canceled sale has stock costs that must be recalculated first.", null);
                if (canceledSaleRemoval is not null && (!isInvoice || !hasCanceledSale
                        || canceledSaleRemoval.PurchasePostingId != original.Id
                        || begin.Context.Epoch.Id != canceledSaleRemoval.EpochId
                        || begin.Context.Posting.PostingSequence != canceledSaleRemoval.Watermark + 1))
                    return ("The canceled sale changed after invoice rollback planning. Retry the document.", null);
                var ownReplayFacts = isInvoice
                    ? await StockReplayPurchaseVarianceGenerationReader.ValidatedActiveFactIdsAsync(db,
                        write.CompanyCode, write.BranchCode!, invoice.DocNo, invoice.CostingRevision, cancellationToken)
                    : [];
                if (canceledSaleRemoval is not null)
                    ownReplayFacts = ownReplayFacts.Concat(canceledSaleRemoval.SaleCycleFactIds).Distinct().ToArray();
                if (affectedItems.Length > 0 && await HasLaterActiveWacCostAsync(db, write.CompanyCode,
                        write.BranchCode!, original.LedgerEpochId, original.EffectiveAt,
                        original.PostingSequence, affectedItems, cancellationToken, ownReplayFacts))
                {
                    if (!isInvoice || issueRemoval?.IssueReplay is null || issueRemoval.OriginalPostingId != original.Id
                        || begin.Context.Epoch.Id != issueRemoval.EpochId
                        || begin.Context.Posting.PostingSequence != issueRemoval.Watermark + 1)
                        return ($"Cannot roll back purchase {(isCreditNote ? "credit note" : "invoice")} {invoice.DocNo} while later stock costing depends on its price variance.", null);
                    useIssueRemoval = true;
                }
            }
            else if (begin.Context.CostMethod == StockCostMethods.Fifo)
            {
                var affectedItems = await db.PurchaseCostAdjustments.AsNoTracking()
                    .Where(a => a.CompanyCode == write.CompanyCode && a.BranchCode == write.BranchCode
                        && a.SourceDocumentType == sourceDocumentType && a.SourceDocumentNo == invoice.DocNo
                        && a.SourceCostingRevision == invoice.CostingRevision
                        && (a.InventoryAdjustmentAmount != 0m || a.TotalAdjustmentAmount != 0m))
                    .Select(a => a.ItemCode).Distinct().ToArrayAsync(cancellationToken);
                if (affectedItems.Length > 0 && await HasLaterCanceledSaleAsync(db, write.CompanyCode,
                        write.BranchCode!, original.LedgerEpochId, original.EffectiveAt,
                        original.PostingSequence, affectedItems, cancellationToken))
                    return ($"Cannot roll back purchase {(isCreditNote ? "credit note" : "invoice")} {invoice.DocNo}: a canceled sale has stock costs that must be recalculated first.", null);
                if (affectedItems.Length > 0 && await HasLaterActiveWacCostAsync(db, write.CompanyCode,
                        write.BranchCode!, original.LedgerEpochId, original.EffectiveAt,
                        original.PostingSequence, affectedItems, cancellationToken))
                {
                    if (!isInvoice || issueRemoval?.FifoReplay is null || issueRemoval.OriginalPostingId != original.Id
                        || begin.Context.Epoch.Id != issueRemoval.EpochId
                        || begin.Context.Posting.PostingSequence != issueRemoval.Watermark + 1)
                        return ($"Cannot roll back purchase {(isCreditNote ? "credit note" : "invoice")} {invoice.DocNo} while later stock costing depends on its price variance.", null);
                    useFifoIssueRemoval = true;
                }
            }
            if (issueRemoval?.IssueReplay is not null && !useIssueRemoval
                || issueRemoval?.FifoReplay is not null && !useFifoIssueRemoval)
                return ("The later issue changed after invoice rollback planning. Retry the document.", null);
            var reversal = isCreditNote
                ? await _receiptSettlements.RollbackCreditNoteAsync(
                    db,
                    invoice,
                    original.Id,
                    begin.Context.Posting.Id,
                    write.UserId,
                    cancellationToken)
                : await _receiptSettlements.ReverseInvoiceAsync(
                    db,
                    invoice,
                    begin.Context.Posting.Id,
                    write.UserId,
                    cancellationToken);
            if (!reversal.Succeeded)
                return (reversal.Error ?? (isCreditNote
                    ? "Purchase credit-note costing rollback failed."
                    : "Purchase invoice costing reversal failed."), null);

            if (canceledSaleRemoval is not null)
            {
                if (useIssueRemoval || reversal.Adjustments.Count != 1 || reversal.Settlements.Count != 1)
                    return ("The canceled-sale invoice evidence changed. Retry the document.", null);
                long correctionRootId;
                if (canceledSaleRemoval.PrimaryCorrection)
                {
                    if (canceledSaleRemoval.SaleCorrectionId is not long correctionId)
                        return ("The canceled-sale invoice evidence changed. Retry the document.", null);
                    correctionRootId = await db.StockValuationFacts.AsNoTracking().Where(f => f.Id == correctionId)
                        .Select(f => f.StockPostingId).SingleAsync(cancellationToken);
                    await WriteCanceledSaleInvoiceCorrectionUndoAsync(begin.Context, canceledSaleRemoval,
                        reversal.Adjustments[0], cancellationToken);
                }
                else
                {
                    correctionRootId = begin.Context.Posting.Id;
                    await WriteCanceledSaleInvoiceCorrectionAsync(begin.Context, canceledSaleRemoval,
                        reversal.Adjustments[0], cancellationToken);
                }
                await _stockCoordinator.CompleteReplayInTransactionAsync(begin.Context, [], cancellationToken);
                if (!await StockValuationSnapshotBuilder.ValidateReversedSaleCorrectionsAsync(db,
                        write.CompanyCode, write.BranchCode!, [correctionRootId], cancellationToken))
                    throw InvoiceReplayInvalid("The canceled-sale correction has incomplete audit evidence.");
            }
            else if (useIssueRemoval)
            {
                if (reversal.Adjustments.Count != 1 || reversal.Settlements.Count != 1
                    || reversal.Adjustments[0].InventoryAdjustmentAmount != issueRemoval!.IssueReplay!.InventoryVariance
                    || reversal.Adjustments[0].ConsumedVarianceAmount != issueRemoval.IssueReplay.ConsumedVariance
                    || reversal.Adjustments[0].ValueAdjustment?.ReversesValuationFactId != issueRemoval.OriginalFactId)
                    return ("The invoice costing changed after rollback planning. Retry the document.", null);
                var required = await WriteInvoiceIssueReplayAsync(begin.Context, issueRemoval.Fingerprint,
                    issueRemoval.Watermark, issueRemoval.IssueReplay, reversal.Adjustments[0], cancellationToken);
                await _stockCoordinator.CompleteReplayInTransactionAsync(begin.Context, required, cancellationToken);
            }
            else if (useFifoIssueRemoval)
            {
                if (reversal.Adjustments.Count != 1 || reversal.Settlements.Count != 1
                    || reversal.Adjustments[0].InventoryAdjustmentAmount != -issueRemoval!.OriginalInventoryAmount
                    || reversal.Adjustments[0].ConsumedVarianceAmount != 0m
                    || reversal.Adjustments[0].ValueAdjustment?.ReversesValuationFactId != issueRemoval.OriginalFactId)
                    return ("The invoice costing changed after rollback planning. Retry the document.", null);
                var required = await WriteCdnFifoReplayAsync(begin.Context, issueRemoval.Fingerprint,
                    issueRemoval.Watermark, issueRemoval.FifoReplay!, reversal.Adjustments[0], cancellationToken);
                await _stockCoordinator.CompleteReplayInTransactionAsync(begin.Context, required, cancellationToken);
            }
            else
            {
                await _costAdjustments.AppendInTransactionAsync(
                    begin.Context, reversal.Adjustments, cancellationToken);
                await _stockCoordinator.CompleteInTransactionAsync(begin.Context, cancellationToken);
            }
            completed = true;
            return (null, null);
        }
        catch (StockLedgerException ex)
        {
            var reference = ErpOperatorErrors.NewReferenceId();
            _logger.LogWarning(ex,
                "Purchase invoice {DocNo} costing rollback rejected: {Code} (ref {Reference})",
                invoice.DocNo, ex.Error.Code, reference);
            return (ex.Error.Message,
                ErpOperatorErrors.FromLedgerError(ex.Error, ErpErrorOrigin.Purchase,
                    ErpDocumentKind.PurchaseInvoice, invoice.DocNo, ErpErrorAction.Rollback, reference));
        }
        finally
        {
            if (!completed)
                await _stockCoordinator.AbortInTransactionAsync(begin.Context, CancellationToken.None);
        }
    }

    /// <summary>
    /// sign +1 = post (INV increases InvoicedQty, CN decreases); sign -1 = rollback (inverse).
    /// </summary>
    private async Task<string?> ApplyInvoiceQtyAsync(
        AppDbContext db,
        InventoryTenantScope write,
        PoInvoice invoice,
        int sign,
        CancellationToken cancellationToken)
    {
        var isCn = string.Equals(invoice.Type, PoInvoiceTypes.CreditNote, StringComparison.OrdinalIgnoreCase);
        var qtySign = isCn ? -sign : sign; // INV post +1; CN post -1; INV rollback -1; CN rollback +1

        var poKeys = invoice.Details
            .Where(d => !string.IsNullOrWhiteSpace(d.PoNo) && d.PoRelNo is not null)
            .Select(d => ((d.PoNo ?? string.Empty).Trim(), d.PoRelNo!.Value))
            .Distinct()
            .OrderBy(x => x.Item1, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Item2)
            .ToList();

        if (poKeys.Count == 0)
        {
            return "Document has no PO-linked lines.";
        }

        var orders = new Dictionary<(string PoNo, short Rel), PoOrder>();
        foreach (var key in poKeys)
        {
            var po = await _orders.LockForUpdateAsync(
                db, write.CompanyCode, write.BranchCode, key.Item1, key.Item2, cancellationToken);
            if (po is null)
            {
                return $"Purchase Order {key.Item1}/{key.Item2} was not found.";
            }

            await db.Entry(po).Collection(x => x.Details).LoadAsync(cancellationToken);
            orders[key] = po;
        }

        PoInvoice? referencedInv = null;
        if (isCn)
        {
            var invNo = (invoice.InvNo ?? string.Empty).Trim();
            if (invNo.Length == 0)
            {
                return "Credit note must reference a purchase invoice.";
            }

            referencedInv = await _invoices.GetWithDetailsAsync(
                db, write.CompanyCode, write.BranchCode, invNo, cancellationToken);
            if (referencedInv is null
                || !string.Equals(referencedInv.Type, PoInvoiceTypes.Invoice, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(referencedInv.Status, PoInvoiceStatuses.Posted, StringComparison.OrdinalIgnoreCase))
            {
                return $"Posted purchase invoice {invNo} was not found.";
            }

            if (!string.Equals(referencedInv.VendorCode, invoice.VendorCode, StringComparison.OrdinalIgnoreCase))
            {
                return "Credit note vendor must match the referenced invoice vendor.";
            }
            if (sign > 0 && (string.IsNullOrWhiteSpace(referencedInv.Currency)
                || string.IsNullOrWhiteSpace(invoice.Currency)
                || !string.Equals(referencedInv.Currency.Trim(), invoice.Currency.Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                return "Credit note currency must match the referenced purchase invoice currency.";
            }
        }

        string? homeCurrency = null;
        if (sign > 0)
        {
            // Keep the company base currency stable through commit without waiting behind
            // another writer while the branch and purchase-source locks are held.
            if (db.Database.IsSqlServer())
            {
                var companies = await db.Companies.FromSqlInterpolated($@"SELECT * FROM dbo.Company WITH (HOLDLOCK, NOWAIT)
                    WHERE CompanyCode = {write.CompanyCode}").AsNoTracking().ToArrayAsync(cancellationToken);
                homeCurrency = companies.SingleOrDefault()?.CurrencyCode;
            }
            else
            {
                homeCurrency = await db.Companies.AsNoTracking()
                    .Where(x => x.CompanyCode == write.CompanyCode)
                    .Select(x => x.CurrencyCode).SingleOrDefaultAsync(cancellationToken);
            }
            homeCurrency = (homeCurrency ?? string.Empty).Trim().ToUpperInvariant();
        }

        foreach (var detail in invoice.Details.OrderBy(x => x.PoNo).ThenBy(x => x.PoLineNo))
        {
            var poNo = (detail.PoNo ?? string.Empty).Trim();
            if (poNo.Length == 0 || detail.PoRelNo is null || detail.PoLineNo is null)
            {
                return $"Line {detail.Line}: PO link is required.";
            }

            if (!orders.TryGetValue((poNo, detail.PoRelNo.Value), out var po))
            {
                return $"Purchase Order {poNo}/{detail.PoRelNo} was not found.";
            }

            var poLine = po.Details.FirstOrDefault(x => x.Line == detail.PoLineNo.Value);
            if (poLine is null)
            {
                return $"Purchase Order {poNo} line {detail.PoLineNo} was not found.";
            }

            var qty = PoOrderCalc.RoundQty(detail.Qty);
            if (qty <= 0m)
            {
                return $"Line {detail.Line}: quantity must be greater than zero.";
            }

            // Match validation only on post (sign > 0 for document status NEW→POSTED).
            if (sign > 0)
            {
                var matchError = await ValidateMatchOnPostAsync(
                    db, write, invoice, detail, po, poLine, referencedInv, isCn, qty, homeCurrency, cancellationToken);
                if (matchError is not null)
                {
                    return matchError;
                }
            }

            var newInvoiced = PoOrderCalc.RoundQty(poLine.InvoicedQty + (qtySign * qty));
            if (newInvoiced < 0m)
            {
                return $"Line {detail.Line}: invoiced quantity cannot fall below zero.";
            }

            if (sign > 0 && !isCn)
            {
                var net = PoOrderCalc.ComputeNetReceived(poLine.RecvQty, poLine.ReturnQty);
                if (newInvoiced > net)
                {
                    return $"Line {detail.Line}: invoice quantity exceeds net received ({net:n4}).";
                }
            }

            poLine.InvoicedQty = newInvoiced;
            PoOrderCalc.ApplyComputedQtyFields(poLine);
        }

        if (sign > 0)
        {
            var rateError = await ValidateApprovedExchangeRateAsync(
                db, write.CompanyCode, invoice, homeCurrency!, cancellationToken);
            if (rateError is not null)
            {
                return rateError;
            }
        }

        var now = DateTime.UtcNow;
        var uid = Truncate(write.UserId, 20);
        foreach (var po in orders.Values)
        {
            PoOrderCalc.RecalculateFinClosed(po, po.Details, uid, now);
            po.ModifiedDate = now;
            po.ModifiedBy = uid;
            if (!db.Database.IsSqlServer())
            {
                po.RowVersion = Guid.NewGuid().ToByteArray();
            }
        }

        return null;
    }

    private async Task<string?> ValidateApprovedExchangeRateAsync(
        AppDbContext db,
        string companyCode,
        PoInvoice invoice,
        string homeCurrency,
        CancellationToken cancellationToken)
    {
        var currency = (invoice.Currency ?? string.Empty).Trim().ToUpperInvariant();
        if (currency.Length == 0)
            return "Purchase document currency is required before posting.";
        if (homeCurrency.Length == 0)
            return $"Company {companyCode} has no configured base currency.";
        if (db.Database.IsSqlServer() && !string.Equals(currency, homeCurrency, StringComparison.OrdinalIgnoreCase))
        {
            // Protect the whole currency range, including newly inserted rate windows, until commit.
            // NOWAIT avoids waiting behind another writer while branch/source locks are held.
            await db.SaCurrRates.FromSqlInterpolated($@"SELECT * FROM dbo.SaCurrRate WITH (HOLDLOCK, NOWAIT, INDEX(IX_SaCurrRate_CurrCode_Dates))
                WHERE CurrCode = {currency}").AsNoTracking().ToArrayAsync(cancellationToken);
        }

        var approved = await ResolveCurrRateAsync(db, companyCode, currency, invoice.DocDate, cancellationToken);
        // SQL Server persists PoInvoice.CurrRate as decimal(18,6); SQLite retains the eight-decimal resolved value.
        var expectedRate = approved.Succeeded && db.Database.IsSqlServer()
            ? decimal.Round(approved.Rate, 6, MidpointRounding.AwayFromZero)
            : approved.Rate;
        if (!approved.Succeeded || invoice.CurrRate <= 0m || invoice.CurrRate != expectedRate)
            return "The approved exchange rate changed or is unavailable. Edit and save the document before posting.";
        return null;
    }

    private async Task<string?> ValidateMatchOnPostAsync(
        AppDbContext db,
        InventoryTenantScope write,
        PoInvoice invoice,
        PoInvoiceDetail detail,
        PoOrder po,
        PoOrderDetail poLine,
        PoInvoice? referencedInv,
        bool isCn,
        decimal qty,
        string? companyCurrency,
        CancellationToken cancellationToken)
    {
        // Draft validation is only advisory: recheck the authoritative PO after its row lock is held.
        if (PoOrderPurpose.IsSubcon(po.PoType))
            return $"Line {detail.Line}: Subcontracting fee invoice matching is not enabled.";
        if (string.Equals(po.Status, PoOrderStatuses.Cancelled, StringComparison.OrdinalIgnoreCase))
            return $"Line {detail.Line}: the Purchase Order is cancelled.";
        if (string.IsNullOrWhiteSpace(po.VendCode) || string.IsNullOrWhiteSpace(invoice.VendorCode)
            || !string.Equals(po.VendCode.Trim(), invoice.VendorCode.Trim(), StringComparison.OrdinalIgnoreCase))
            return $"Line {detail.Line}: the Purchase Order supplier no longer matches the document.";
        if (string.IsNullOrWhiteSpace(poLine.ICode) || string.IsNullOrWhiteSpace(detail.ICode)
            || !string.Equals(poLine.ICode.Trim(), detail.ICode.Trim(), StringComparison.OrdinalIgnoreCase))
            return $"Line {detail.Line}: the Purchase Order item no longer matches the document.";
        if (!string.Equals((poLine.StdUom ?? string.Empty).Trim(), (detail.StdUom ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase)
            || PoOrderCalc.EffectivePackSize(poLine.PackSz) != PoOrderCalc.EffectivePackSize(detail.StdCustPsize)
            || detail.StdQty != PoOrderCalc.ComputeStdQty(qty, poLine.PackSz))
            return $"Line {detail.Line}: the Purchase Order unit conversion no longer matches the document. Reload and correct the draft.";

        var currencyError = PurchaseCurrencyError(invoice.Currency, poLine.CurCode, po.CurCode, companyCurrency);
        if (currencyError is not null)
            return $"Line {detail.Line}: {currencyError}";

        var net = PoOrderCalc.ComputeNetReceived(poLine.RecvQty, poLine.ReturnQty);
        if (!isCn && net <= 0m)
        {
            return $"Line {detail.Line}: cannot invoice before goods receipt (net received is zero).";
        }

        var uom = (detail.SellingUom ?? string.Empty).Trim();
        var poUom = (poLine.PurchaseUom ?? string.Empty).Trim();
        if (!string.Equals(uom, poUom, StringComparison.OrdinalIgnoreCase))
        {
            return $"Line {detail.Line}: invoice UOM must equal PO purchase UOM ({poUom}).";
        }

        if (!isCn)
        {
            var allowed = PoOrderCalc.AllowedInvoicedQty(poLine.RecvQty, poLine.ReturnQty);
            var remaining = PoOrderCalc.RoundQty(allowed - poLine.InvoicedQty);
            if (qty > remaining)
            {
                return $"Line {detail.Line}: quantity {qty:n4} exceeds invoiceable {remaining:n4}.";
            }
        }
        else
        {
            if (qty > poLine.InvoicedQty)
            {
                return $"Line {detail.Line}: credit quantity exceeds invoiced quantity ({poLine.InvoicedQty:n4}).";
            }

            if (detail.ReferencedInvoiceLineNo is null)
            {
                return $"Line {detail.Line}: exact referenced invoice line is required for a credit note.";
            }

            var invLine = referencedInv!.Details.FirstOrDefault(x =>
                x.Line == detail.ReferencedInvoiceLineNo.Value);
            if (invLine is null)
            {
                return $"Line {detail.Line}: referenced invoice line {detail.ReferencedInvoiceLineNo} was not found.";
            }

            if (!string.Equals(invLine.ICode, detail.ICode, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(invLine.PoNo, detail.PoNo, StringComparison.OrdinalIgnoreCase)
                || invLine.PoRelNo != detail.PoRelNo
                || invLine.PoLineNo != detail.PoLineNo
                || !string.Equals(invLine.SellingUom, detail.SellingUom, StringComparison.OrdinalIgnoreCase))
            {
                return $"Line {detail.Line}: item, PO link, and UOM must match referenced invoice line {detail.ReferencedInvoiceLineNo}.";
            }

            var cnPosted = await _invoices.SumPostedCnQtyOnInvLineAsync(
                db,
                write.CompanyCode,
                write.BranchCode,
                referencedInv.DocNo,
                detail.PoNo!,
                detail.PoRelNo!.Value,
                detail.PoLineNo!.Value,
                excludeDocNo: invoice.DocNo,
                cancellationToken: cancellationToken,
                referencedInvoiceLineNo: detail.ReferencedInvoiceLineNo);
            var remainingOnInv = PoInvoiceCalc.RemainingOnInvLine(invLine.Qty, cnPosted);
            var documentCreditQty = invoice.Details
                .Where(x => x.ReferencedInvoiceLineNo == detail.ReferencedInvoiceLineNo)
                .Sum(x => PoOrderCalc.RoundQty(x.Qty));
            if (documentCreditQty > remainingOnInv)
            {
                return $"Line {detail.Line}: credit quantity exceeds remaining on invoice {referencedInv.DocNo} ({remainingOnInv:n4}).";
            }
        }

        var vendorTol = await PoToleranceLookup.GetPriceToleranceAsync(db, po, poLine, cancellationToken);
        var effective = PoToleranceLookup.EffectivePriceTolerance(invoice.PriceTolerance, vendorTol);
        if (!PoOrderCalc.ValidatePriceTolerance(
                poLine.PoUnitPrice,
                detail.UnitPrice,
                effective,
                _options.POPriceDecimal,
                out var priceError))
        {
            return $"Line {detail.Line}: {priceError}";
        }

        return null;
    }

    private static string? PurchaseCurrencyError(string? documentCurrency, string? lineCurrency,
        string? orderCurrency, string? companyCurrency)
    {
        var document = (documentCurrency ?? string.Empty).Trim();
        var order = !string.IsNullOrWhiteSpace(lineCurrency) ? lineCurrency.Trim()
            : !string.IsNullOrWhiteSpace(orderCurrency) ? orderCurrency.Trim()
            : (companyCurrency ?? string.Empty).Trim();
        if (document.Length == 0 || order.Length == 0)
            return "Purchase document and Purchase Order currencies must be known before comparing prices.";
        return string.Equals(document, order, StringComparison.OrdinalIgnoreCase)
            ? null
            : $"Purchase Order currency {order} must match document currency {document}.";
    }

    // ─────────────────────────── Prepare / map ───────────────────────────

    private sealed class PrepareOutcome
    {
        public bool Ok { get; init; }
        public string? ErrorMessage { get; init; }
        public IReadOnlyDictionary<string, string> Errors { get; init; } =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public string? VendorName { get; init; }
        public string? Currency { get; init; }
        public decimal CurrRate { get; init; } = 1m;
        public string? ResolvedCustomsDocNo { get; init; }
        public List<PoInvoiceDetail>? Lines { get; init; }

        public static PrepareOutcome Fail(string message, IReadOnlyDictionary<string, string>? errors = null) =>
            new()
            {
                Ok = false,
                ErrorMessage = message,
                Errors = errors ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            };
    }

    private async Task<PrepareOutcome> PrepareAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        PoInvoiceSaveRequest request,
        string docType,
        string? excludeDocNo,
        CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var vendorCode = (request.VendorCode ?? string.Empty).Trim();
        if (vendorCode.Length == 0)
        {
            errors["VendorCode"] = "Vendor is required.";
        }

        var invNo = (request.InvNo ?? string.Empty).Trim();
        if (docType == PoInvoiceTypes.Invoice && invNo.Length == 0)
        {
            errors["InvNo"] = "Supplier invoice number is required.";
        }

        if (docType == PoInvoiceTypes.CreditNote && invNo.Length == 0)
        {
            errors["InvNo"] = "Referenced purchase invoice is required.";
        }

        if (request.PriceTolerance is not null
            && !PoOrderCalc.ValidateTolerancePercent(request.PriceTolerance.Value, "Price tolerance", out var tolErr))
        {
            errors["PriceTolerance"] = tolErr!;
        }

        var vendor = vendorCode.Length == 0
            ? null
            : await db.PoSuppliers.AsNoTracking()
                .FirstOrDefaultAsync(
                    x => x.CompanyCode == companyCode && x.SuppCode == vendorCode && x.IsActive,
                    cancellationToken);
        if (vendorCode.Length > 0 && vendor is null)
        {
            errors["VendorCode"] = "Vendor was not found or is inactive.";
        }

        PoInvoice? referencedInv = null;
        if (docType == PoInvoiceTypes.CreditNote && invNo.Length > 0)
        {
            referencedInv = await _invoices.GetWithDetailsAsync(db, companyCode, branchCode, invNo, cancellationToken);
            if (referencedInv is null
                || !string.Equals(referencedInv.Type, PoInvoiceTypes.Invoice, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(referencedInv.Status, PoInvoiceStatuses.Posted, StringComparison.OrdinalIgnoreCase))
            {
                errors["InvNo"] = "Referenced purchase invoice must be a posted INV.";
            }
            else if (vendorCode.Length > 0
                && !string.Equals(referencedInv.VendorCode, vendorCode, StringComparison.OrdinalIgnoreCase))
            {
                errors["InvNo"] = "Referenced invoice belongs to a different vendor.";
            }
        }

        var sourceLines = request.Lines ?? [];
        if (sourceLines.Count == 0)
        {
            errors["Lines"] = "At least one line is required.";
        }

        // Legacy-aware Department / Project validation (shared rule — see MsRefLookupRules).
        // A stored orphan may stay untouched; a new or changed code must exist and be active.
        string? priorDept = null;
        string? priorProj = null;
        var editDocNo = (excludeDocNo ?? string.Empty).Trim();
        if (editDocNo.Length > 0)
        {
            var prior = await db.PoInvoices.AsNoTracking()
                .Where(x => x.CompanyCode == companyCode
                    && x.BranchCode == branchCode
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
            db, companyCode, branchCode, MsRefLookupKind.Department, priorDept, request.Dept, cancellationToken);
        if (deptError is not null)
        {
            errors["Dept"] = deptError;
        }

        var projError = await MsRefLookupRules.ValidateAsync(
            db, companyCode, branchCode, MsRefLookupKind.Project, priorProj, request.ProjId, cancellationToken);
        if (projError is not null)
        {
            errors["ProjId"] = projError;
        }

        if (errors.Count > 0)
        {
            return PrepareOutcome.Fail("Validation failed.", errors);
        }

        var taxPercents = await db.SaTaxGroups.AsNoTracking()
            .Where(x => x.CompanyCode == companyCode)
            .ToDictionaryAsync(x => x.TaxGrCode, x => x.Percentage, StringComparer.OrdinalIgnoreCase, cancellationToken);

        var requestedCurrency = (request.Currency ?? string.Empty).Trim();
        var sourceCurrency = (referencedInv?.Currency ?? string.Empty).Trim();
        var currency = requestedCurrency.Length > 0
            ? requestedCurrency
            : docType == PoInvoiceTypes.CreditNote && sourceCurrency.Length > 0
                ? sourceCurrency
                : (vendor!.Currency ?? "MYR").Trim();
        if (docType == PoInvoiceTypes.CreditNote && referencedInv is not null
            && (sourceCurrency.Length == 0 || !string.Equals(currency, sourceCurrency, StringComparison.OrdinalIgnoreCase)))
        {
            errors["Currency"] = "Credit note currency must match the referenced purchase invoice currency.";
        }
        var docDate = request.DocDate == default ? _dates.Today.Date : request.DocDate.Date;
        var resolvedRate = await ResolveCurrRateAsync(
            db, companyCode, currency, docDate, cancellationToken);
        var currRate = resolvedRate.Succeeded
            ? resolvedRate.Rate
            : 0m;
        if (!resolvedRate.Succeeded && !errors.ContainsKey("Currency"))
        {
            errors["Currency"] = resolvedRate.Error ?? "Currency rate could not be resolved.";
        }

        var prepared = new List<PoInvoiceDetail>();
        bool? documentInclusive = null;
        short lineNo = 0;
        foreach (var src in sourceLines)
        {
            lineNo++;
            var prefix = $"Lines[{lineNo - 1}]";
            var iCode = (src.ICode ?? string.Empty).Trim();
            if (iCode.Length == 0)
            {
                errors[$"{prefix}.ICode"] = "Item code is required.";
                continue;
            }

            var qty = PoOrderCalc.RoundQty(src.Qty);
            if (qty <= 0m)
            {
                errors[$"{prefix}.Qty"] = "Quantity must be greater than zero.";
            }

            if (src.UnitPrice < 0m)
            {
                errors[$"{prefix}.UnitPrice"] = "Unit price cannot be negative.";
            }

            var poNo = (src.PoNo ?? string.Empty).Trim();
            if (poNo.Length == 0 || src.PoRelNo is null || src.PoLineNo is null)
            {
                errors[$"{prefix}.PoNo"] = "PO link (PoNo / PoRelNo / PoLineNo) is required.";
                continue;
            }

            var po = await db.PoOrders.AsNoTracking()
                .Include(x => x.Details)
                .FirstOrDefaultAsync(
                    x => x.CompanyCode == companyCode
                        && x.BranchCode == branchCode
                        && x.PoNo == poNo
                        && x.PoRelNo == src.PoRelNo.Value,
                    cancellationToken);
            if (po is null)
            {
                errors[$"{prefix}.PoNo"] = $"Purchase Order {poNo}/{src.PoRelNo} was not found.";
                continue;
            }

            if (PoOrderPurpose.IsSubcon(po.PoType))
            {
                errors[$"{prefix}.PoNo"] = "Subcontracting fee invoice matching is not enabled.";
                continue;
            }

            if (!string.Equals(po.VendCode, vendorCode, StringComparison.OrdinalIgnoreCase))
            {
                errors[$"{prefix}.PoNo"] = "PO vendor must match the invoice vendor.";
            }

            if (string.Equals(po.Status, PoOrderStatuses.Cancelled, StringComparison.OrdinalIgnoreCase))
            {
                errors[$"{prefix}.PoNo"] = "Cannot invoice a cancelled purchase order.";
            }

            var poLine = po.Details.FirstOrDefault(x => x.Line == src.PoLineNo.Value);
            if (poLine is null)
            {
                errors[$"{prefix}.PoLineNo"] = $"PO line {src.PoLineNo} was not found.";
                continue;
            }

            if (!string.Equals(poLine.ICode, iCode, StringComparison.OrdinalIgnoreCase))
            {
                errors[$"{prefix}.ICode"] = "Item code must match the PO line.";
            }

            var uom = string.IsNullOrWhiteSpace(src.SellingUom)
                ? (poLine.PurchaseUom ?? string.Empty).Trim()
                : src.SellingUom.Trim();
            if (!string.Equals(uom, (poLine.PurchaseUom ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase))
            {
                errors[$"{prefix}.SellingUom"] = "Invoice UOM must equal PO purchase UOM.";
            }

            // Soft draft checks — authoritative match runs again under lock on post.
            var net = PoOrderCalc.ComputeNetReceived(poLine.RecvQty, poLine.ReturnQty);
            if (docType == PoInvoiceTypes.Invoice)
            {
                if (net <= 0m)
                {
                    errors[$"{prefix}.Qty"] = "Cannot invoice before goods receipt.";
                }
                else
                {
                    var remaining = PoOrderCalc.ComputeInvoiceable(poLine.RecvQty, poLine.ReturnQty, poLine.InvoicedQty);
                    if (qty > remaining)
                    {
                        errors[$"{prefix}.Qty"] = $"Quantity exceeds invoiceable {remaining:n4}.";
                    }
                }
            }
            else if (referencedInv is not null)
            {
                if (src.ReferencedInvoiceLineNo is null)
                {
                    errors[$"{prefix}.ReferencedInvoiceLineNo"] =
                        "A credit-note line must identify the exact referenced invoice line.";
                }
                else
                {
                    var invLine = referencedInv.Details.FirstOrDefault(x =>
                        x.Line == src.ReferencedInvoiceLineNo.Value);
                    if (invLine is null)
                    {
                        errors[$"{prefix}.ReferencedInvoiceLineNo"] =
                            "The referenced invoice line was not found.";
                    }
                    else if (!string.Equals(invLine.ICode, iCode, StringComparison.OrdinalIgnoreCase)
                             || !string.Equals(invLine.PoNo, poNo, StringComparison.OrdinalIgnoreCase)
                             || invLine.PoRelNo != src.PoRelNo
                             || invLine.PoLineNo != src.PoLineNo
                             || !string.Equals(invLine.SellingUom, uom, StringComparison.OrdinalIgnoreCase))
                    {
                        errors[$"{prefix}.ReferencedInvoiceLineNo"] =
                            "Credit-note item, PO link, and UOM must match the referenced invoice line.";
                    }

                    var cnPosted = await _invoices.SumPostedCnQtyOnInvLineAsync(
                        db, companyCode, branchCode, referencedInv.DocNo,
                        poNo, src.PoRelNo.Value, src.PoLineNo.Value, excludeDocNo,
                        cancellationToken, src.ReferencedInvoiceLineNo);
                    if (invLine is not null)
                    {
                        var remainingOnInv = PoInvoiceCalc.RemainingOnInvLine(invLine.Qty, cnPosted);
                        if (qty > remainingOnInv)
                        {
                            errors[$"{prefix}.Qty"] = $"Quantity exceeds remaining on invoice ({remainingOnInv:n4}).";
                        }
                    }
                }
            }

            var unitPrice = PoOrderCalc.RoundPrice(src.UnitPrice, _options.POPriceDecimal);
            var currencyError = PurchaseCurrencyError(currency, poLine.CurCode, po.CurCode, resolvedRate.CompanyCurrency);
            if (currencyError is not null)
            {
                errors[$"{prefix}.UnitPrice"] = currencyError;
            }
            else
            {
                var vendorTol = await PoToleranceLookup.GetPriceToleranceAsync(db, po, poLine, cancellationToken);
                var effective = PoToleranceLookup.EffectivePriceTolerance(request.PriceTolerance, vendorTol);
                if (!PoOrderCalc.ValidatePriceTolerance(
                        poLine.PoUnitPrice, unitPrice, effective, _options.POPriceDecimal, out var priceError))
                {
                    errors[$"{prefix}.UnitPrice"] = priceError!;
                }
            }

            documentInclusive ??= src.IsInclusive;
            if (documentInclusive != src.IsInclusive)
            {
                errors[$"{prefix}.IsInclusive"] = "All lines must use the same tax inclusive setting.";
            }

            var taxGroup = string.IsNullOrWhiteSpace(src.TaxGroup) ? poLine.TaxGroup : src.TaxGroup.Trim();
            var taxPercent = 0m;
            if (!string.IsNullOrWhiteSpace(taxGroup))
            {
                if (!taxPercents.TryGetValue(taxGroup, out taxPercent))
                {
                    errors[$"{prefix}.TaxGroup"] = "Tax group was not found.";
                }
            }

            var gl = TruncateOptional(src.ItemGlCode, 20);
            var (netAmt, taxAmt, amount) = PoInvoiceCalc.ComputeLineAmounts(
                qty,
                unitPrice,
                src.ItemDiscount,
                src.IDiscountType,
                src.ItemDiscount1,
                src.IDiscountType1,
                taxPercent,
                src.IsInclusive,
                _options.PurchaseTaxDec);

            if (netAmt != 0m && string.IsNullOrWhiteSpace(gl))
            {
                // Commercial readiness: GL required when amount nonzero (validation only; no AP journal).
                var stock = await db.IvStockMasters.AsNoTracking()
                    .FirstOrDefaultAsync(x => x.CompanyCode == companyCode && x.ICode == iCode, cancellationToken);
                gl = TruncateOptional(stock?.PurchaseGlCode, 20);
                if (string.IsNullOrWhiteSpace(gl))
                {
                    errors[$"{prefix}.ItemGlCode"] = "Item GL code is required when line amount is non-zero.";
                }
            }

            prepared.Add(new PoInvoiceDetail
            {
                Line = lineNo,
                ICode = iCode,
                IDesc = TruncateOptional(src.IDesc ?? poLine.IDesc, 200),
                Qty = qty,
                UnitPrice = unitPrice,
                SellingUom = TruncateOptional(uom, 10),
                StdUom = TruncateOptional(poLine.StdUom, 10),
                StdQty = PoOrderCalc.ComputeStdQty(qty, poLine.PackSz),
                StdCustPsize = poLine.PackSz,
                Amount = amount,
                ItemDiscount = src.ItemDiscount,
                ItemDiscount1 = src.ItemDiscount1,
                IDiscountType = TruncateOptional(src.IDiscountType, 20),
                IDiscountType1 = TruncateOptional(src.IDiscountType1, 20),
                IsInclusive = src.IsInclusive,
                TaxGroup = TruncateOptional(taxGroup, 20),
                TaxAmt = taxAmt,
                NetAmount = netAmt,
                ItemGlCode = gl,
                Remarks = TruncateOptional(src.Remarks, 250),
                OneTime = src.OneTime ?? poLine.OneTime,
                PoNo = poNo,
                PoRelNo = src.PoRelNo,
                PoLineNo = src.PoLineNo,
                ReferencedInvoiceLineNo = src.ReferencedInvoiceLineNo
            });
        }

        if (errors.Count > 0)
        {
            return PrepareOutcome.Fail(ValidationMessageFormat.JoinMessages(errors), errors);
        }

        string? resolvedCustomsDocNo = null;
        if (string.IsNullOrWhiteSpace(request.CustomsDocNo))
        {
            var matchedPoNos = prepared
                .Where(x => !string.IsNullOrWhiteSpace(x.PoNo))
                .Select(x => x.PoNo!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (matchedPoNos.Count > 0)
            {
                var grK1Refs = await (
                    from d in db.IvTrxBatchDetails.AsNoTracking()
                    join b in db.IvTrxBatches.AsNoTracking() on d.BatchId equals b.Id
                    where b.CompanyCode == companyCode
                        && b.BranchCode == branchCode
                        && b.BatchStatus == IvBatchStatuses.Posted
                        && !b.DeletedAtUtc.HasValue
                        && (b.TrxType == IvTrxTypes.GoodsReceive || b.TrxType == IvTrxTypes.NonStockGoodsReceive)
                        && d.PoNo != null
                        && matchedPoNos.Contains(d.PoNo)
                        && b.CustomsDocNo != null
                        && b.CustomsDocNo != ""
                    select b.CustomsDocNo!)
                    .Distinct()
                    .Take(2)
                    .ToListAsync(cancellationToken);
                if (grK1Refs.Count == 1)
                {
                    resolvedCustomsDocNo = TruncateOptional(grK1Refs[0], 50)?.ToUpperInvariant();
                }
            }
        }

        return new PrepareOutcome
        {
            Ok = true,
            VendorName = vendor!.SuppName,
            Currency = currency,
            CurrRate = currRate,
            ResolvedCustomsDocNo = resolvedCustomsDocNo,
            Lines = prepared
        };
    }

    private PoInvoice BuildHeader(
        string company,
        string branch,
        DocumentNumberResult issued,
        string docType,
        DateTime docDate,
        PoInvoiceSaveRequest request,
        PrepareOutcome prepared,
        DateTime now,
        string? uid)
    {
        var invoice = new PoInvoice
        {
            CompanyCode = company,
            BranchCode = branch,
            DocNo = issued.DocumentNumber,
            DocDate = docDate,
            Status = PoInvoiceStatuses.New,
            Type = docType,
            Prefix = string.IsNullOrWhiteSpace(issued.PrefixUsed) ? null : issued.PrefixUsed.Trim(),
            CreatedDate = now,
            CreatedBy = uid
        };
        ApplyHeaderFields(invoice, request, prepared);
        return invoice;
    }

    private static void ApplyHeaderFields(PoInvoice invoice, PoInvoiceSaveRequest request, PrepareOutcome prepared)
    {
        invoice.VendorCode = (request.VendorCode ?? string.Empty).Trim();
        invoice.VendorName = TruncateOptional(prepared.VendorName, 200);
        invoice.InvNo = TruncateOptional(request.InvNo, 30);
        invoice.Currency = TruncateOptional(prepared.Currency, 20);
        invoice.CurrRate = prepared.CurrRate;
        invoice.PayCode = TruncateOptional(request.PayCode, 20);
        invoice.TaxGrCode = TruncateOptional(request.TaxGrCode, 20);
        invoice.LocationCode = TruncateOptional(request.LocationCode, 10);
        invoice.ProjId = TruncateOptional(request.ProjId, 20);
        invoice.Dept = TruncateOptional(request.Dept, 20);
        invoice.Remarks = TruncateOptional(request.Remarks, 500);
        invoice.RefNo = TruncateOptional(request.RefNo, 50);
        invoice.ExternalDocNo = TruncateOptional(request.ExternalDocNo, 50);
        invoice.CustomsDocNo = TruncateOptional(request.CustomsDocNo, 50)?.ToUpperInvariant() ?? prepared.ResolvedCustomsDocNo;
        invoice.PriceTolerance = request.PriceTolerance;
        invoice.InvAddress1 = TruncateOptional(request.InvAddress1, 100);
        invoice.InvAddress2 = TruncateOptional(request.InvAddress2, 100);
        invoice.InvAddress3 = TruncateOptional(request.InvAddress3, 100);
        invoice.InvAddress4 = TruncateOptional(request.InvAddress4, 100);
        invoice.City = TruncateOptional(request.City, 50);
        invoice.State = TruncateOptional(request.State, 50);
        invoice.PostalCode = TruncateOptional(request.PostalCode, 20);
        invoice.Country = TruncateOptional(request.Country, 50);
        invoice.Tel = TruncateOptional(request.Tel, 50);
        invoice.Fax = TruncateOptional(request.Fax, 50);
        invoice.DocDate = request.DocDate == default ? invoice.DocDate : request.DocDate.Date;
    }

    private static void ApplyDetails(PoInvoice invoice, IReadOnlyList<PoInvoiceDetail> lines)
    {
        foreach (var line in lines)
        {
            line.CompanyCode = invoice.CompanyCode;
            line.BranchCode = invoice.BranchCode;
            line.DocNo = invoice.DocNo;
            invoice.Details.Add(line);
        }
    }

    private async Task<PoInvoiceDocument> MapDocumentAsync(PoInvoice entity, CancellationToken cancellationToken)
    {
        var isNew = string.Equals(entity.Status, PoInvoiceStatuses.New, StringComparison.OrdinalIgnoreCase);
        var isPosted = string.Equals(entity.Status, PoInvoiceStatuses.Posted, StringComparison.OrdinalIgnoreCase);
        var canEdit = await CanAsync(PermissionCodes.Edit, cancellationToken);
        var canDelete = await CanAsync(PermissionCodes.Delete, cancellationToken);
        var canPost = await CanAsync(PermissionCodes.Post, cancellationToken);
        var canRollback = await CanAsync(PermissionCodes.Rollback, cancellationToken);

        return new PoInvoiceDocument
        {
            DocNo = entity.DocNo,
            DocDate = entity.DocDate,
            Status = entity.Status,
            Type = entity.Type,
            InvNo = entity.InvNo,
            VendorCode = entity.VendorCode,
            VendorName = entity.VendorName,
            Prefix = entity.Prefix,
            Currency = entity.Currency,
            CurrRate = entity.CurrRate,
            PayCode = entity.PayCode,
            TaxGrCode = entity.TaxGrCode,
            LocationCode = entity.LocationCode,
            ProjId = entity.ProjId,
            Dept = entity.Dept,
            Remarks = entity.Remarks,
            RefNo = entity.RefNo,
            ExternalDocNo = entity.ExternalDocNo,
            CustomsDocNo = entity.CustomsDocNo,
            PriceTolerance = entity.PriceTolerance,
            InvAddress1 = entity.InvAddress1,
            InvAddress2 = entity.InvAddress2,
            InvAddress3 = entity.InvAddress3,
            InvAddress4 = entity.InvAddress4,
            City = entity.City,
            State = entity.State,
            PostalCode = entity.PostalCode,
            Country = entity.Country,
            Tel = entity.Tel,
            Fax = entity.Fax,
            GrossAmnt = entity.GrossAmnt,
            Taxes = entity.Taxes,
            TotAmnt = entity.TotAmnt,
            PostedDate = entity.PostedDate,
            PostedBy = entity.PostedBy,
            RowVersion = entity.RowVersion,
            CanEdit = canEdit && isNew,
            CanDelete = canDelete && isNew,
            CanPost = canPost && isNew,
            CanRollback = canRollback && isPosted,
            Lines = entity.Details.OrderBy(x => x.Line).Select(x => new PoInvoiceLineDto
            {
                Line = x.Line,
                ICode = x.ICode,
                IDesc = x.IDesc,
                Qty = x.Qty,
                UnitPrice = x.UnitPrice,
                SellingUom = x.SellingUom,
                StdUom = x.StdUom,
                StdQty = x.StdQty,
                Amount = x.Amount,
                ItemDiscount = x.ItemDiscount,
                ItemDiscount1 = x.ItemDiscount1,
                IDiscountType = x.IDiscountType,
                IDiscountType1 = x.IDiscountType1,
                IsInclusive = x.IsInclusive,
                TaxGroup = x.TaxGroup,
                TaxAmt = x.TaxAmt,
                NetAmount = x.NetAmount,
                ItemGlCode = x.ItemGlCode,
                Remarks = x.Remarks,
                OneTime = x.OneTime,
                PoNo = x.PoNo,
                PoRelNo = x.PoRelNo,
                PoLineNo = x.PoLineNo,
                ReferencedInvoiceLineNo = x.ReferencedInvoiceLineNo
            }).ToList()
        };
    }

    private static async Task<string?> LockRequestedPurchaseOrdersAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        IReadOnlyList<PoInvoiceLineRequest>? lines,
        CancellationToken cancellationToken)
    {
        var poNos = (lines ?? Array.Empty<PoInvoiceLineRequest>())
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

    private Task<CurrencyRateResult> ResolveCurrRateAsync(
        AppDbContext db,
        string companyCode,
        string currency,
        DateTime docDate,
        CancellationToken cancellationToken) =>
        _currencyRates.ResolveAsync(db, companyCode, currency, docDate, cancellationToken);

    private Task<bool> CanAsync(string permission, CancellationToken cancellationToken) =>
        _accessRights.CanAsync(MenuCodes.PurchaseInvoice, permission, cancellationToken);

    private static void TouchRowVersion(AppDbContext db, PoInvoice header)
    {
        if (!db.Database.IsSqlServer())
        {
            header.RowVersion = Guid.NewGuid().ToByteArray();
        }
    }

    private static bool RowVersionsEqual(byte[]? left, byte[]? right)
    {
        if (left is null || right is null || left.Length != right.Length)
        {
            return false;
        }

        for (var i = 0; i < left.Length; i++)
        {
            if (left[i] != right[i])
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsUniqueViolation(DbUpdateException ex)
    {
        var message = ex.InnerException?.Message ?? ex.Message;
        return message.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase)
               || message.Contains("2627", StringComparison.Ordinal)
               || message.Contains("2601", StringComparison.Ordinal);
    }

    private static string? Truncate(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }

    private static string? TruncateOptional(string? value, int max) => Truncate(value, max);
}
