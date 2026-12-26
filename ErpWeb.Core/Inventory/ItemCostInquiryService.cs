using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Services;
using ErpWeb.Core.StockLedger;
using ErpWeb.Core.StockLedger.Costing;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Production;
using ErpWeb.Model.Entities.Purchase;
using ErpWeb.Model.Entities.Sales;
using ErpWeb.Model.Entities.StockLedger;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ErpWeb.Core.Inventory;

/// <summary>
/// Read-only authoritative Item Cost Inquiry service. Reads sealed V2 stock valuation facts,
/// verified period snapshots and supporting cost evidence without performing any ERP writes.
/// </summary>
public sealed class ItemCostInquiryService : IItemCostInquiryService
{
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 200;
    public const int MaxExportRows = 50_000;
    private const decimal QuantityTolerance = 0.000001m;

    private static readonly HashSet<string> KnownMenus = new(StringComparer.OrdinalIgnoreCase)
    {
        MenuCodes.InventoryItemCostInquiry
    };

    private static readonly StockValuationMovementClassifier MovementClassifier = new();

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IInventoryTenantContext _tenant;
    private readonly IAccessRightService _accessRights;
    private readonly ICurrentDateService _currentDate;
    private readonly IStockValuationReportService _valuationReports;
    private readonly IStockCostMethodResolver _costMethodResolver;
    private readonly IItemStandardCostResolver _standardCostResolver;
    private readonly ILogger<ItemCostInquiryService> _logger;

    public ItemCostInquiryService(
        IDbContextFactory<AppDbContext> dbFactory,
        IInventoryTenantContext tenant,
        IAccessRightService accessRights,
        ICurrentDateService currentDate,
        IStockValuationReportService valuationReports,
        IStockCostMethodResolver costMethodResolver,
        IItemStandardCostResolver standardCostResolver,
        ILogger<ItemCostInquiryService> logger)
    {
        _dbFactory = dbFactory;
        _tenant = tenant;
        _accessRights = accessRights;
        _currentDate = currentDate;
        _valuationReports = valuationReports;
        _costMethodResolver = costMethodResolver;
        _standardCostResolver = standardCostResolver;
        _logger = logger;
    }

    public async Task<ItemCostInquiryOutcome<ItemCostItemResolution>> ResolveItemAsync(
        string itemCode,
        CancellationToken cancellationToken = default)
    {
        var auth = await AuthorizeAsync(requireExport: false, cancellationToken);
        if (!auth.Succeeded)
            return FailAuth<ItemCostItemResolution>(auth);

        var trimmed = (itemCode ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            return ItemCostInquiryOutcome<ItemCostItemResolution>.Fail(
                ItemCostInquiryStatuses.ValidationFailed,
                "Enter an item code to look up.",
                canOpenStockCard: auth.CanOpenStockCard,
                canOpenInventoryValue: auth.CanOpenInventoryValue);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var isSqlServer = db.Database.IsSqlServer();
        var upper = NormalizeCode(trimmed);

        var masterQuery = db.IvStockMasters.AsNoTracking()
            .Where(x => x.CompanyCode == auth.CompanyCode);
        masterQuery = isSqlServer
            ? masterQuery.Where(x => x.ICode == trimmed)
            : masterQuery.Where(x => x.ICode.Trim().ToUpper() == upper);
        var master = await masterQuery
            .Select(x => new { x.ICode, x.IDesc, x.StdUom, x.IsActive, x.StockControl })
            .FirstOrDefaultAsync(cancellationToken);

        var factQuery = db.StockValuationFacts.AsNoTracking()
            .Where(x => x.CompanyCode == auth.CompanyCode
                        && x.BranchCode == auth.BranchCode
                        && x.StockPosting!.SealedAtUtc != null);
        factQuery = isSqlServer
            ? factQuery.Where(x => x.ItemCode == trimmed)
            : factQuery.Where(x => x.ItemCode.Trim().ToUpper() == upper);
        var factSample = await factQuery
            .Select(x => new { x.ItemCode, x.BaseUom })
            .FirstOrDefaultAsync(cancellationToken);

        if (master is null && factSample is null)
        {
            return ItemCostInquiryOutcome<ItemCostItemResolution>.Fail(
                ItemCostInquiryStatuses.NotFound,
                $"Item '{trimmed}' was not found in this company or branch ledger.",
                canOpenStockCard: auth.CanOpenStockCard,
                canOpenInventoryValue: auth.CanOpenInventoryValue);
        }

        var resolution = new ItemCostItemResolution(
            master?.ICode ?? factSample!.ItemCode,
            master?.IDesc,
            master?.StdUom ?? factSample?.BaseUom,
            master?.IsActive ?? false,
            master?.StockControl ?? true,
            master is not null,
            factSample is not null);

        return ItemCostInquiryOutcome<ItemCostItemResolution>.Ok(
            resolution,
            canOpenStockCard: auth.CanOpenStockCard,
            canOpenInventoryValue: auth.CanOpenInventoryValue,
            canExport: auth.CanExport);
    }

    public async Task<ItemCostInquiryOutcome<ItemCostDocumentFindResult>> FindDocumentAsync(
        ItemCostDocumentFindRequest request,
        CancellationToken cancellationToken = default)
    {
        var auth = await AuthorizeAsync(requireExport: false, cancellationToken);
        if (!auth.Succeeded)
            return FailAuth<ItemCostDocumentFindResult>(auth);

        var docNo = (request?.DocumentNo ?? string.Empty).Trim();
        var docType = string.IsNullOrWhiteSpace(request?.DocumentType) ? null : request!.DocumentType!.Trim().ToUpperInvariant();
        if (docNo.Length == 0)
        {
            return ItemCostInquiryOutcome<ItemCostDocumentFindResult>.Fail(
                ItemCostInquiryStatuses.ValidationFailed,
                "Enter a document number or stock batch number to search.",
                canOpenStockCard: auth.CanOpenStockCard,
                canOpenInventoryValue: auth.CanOpenInventoryValue);
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var companyInfo = await LoadCompanyContextAsync(db, auth.CompanyCode!, cancellationToken);
        var today = _currentDate.Today.Date;
        var isSqlServer = db.Database.IsSqlServer();
        var docUpper = NormalizeCode(docNo);

        var epochState = await CheckEpochAsync(db, auth.CompanyCode!, auth.BranchCode!, cancellationToken);
        if (!epochState.Succeeded)
        {
            return ItemCostInquiryOutcome<ItemCostDocumentFindResult>.Fail(
                ItemCostInquiryStatuses.Unresolved,
                epochState.Error!,
                canOpenStockCard: auth.CanOpenStockCard,
                canOpenInventoryValue: auth.CanOpenInventoryValue);
        }

        var directFactsQuery = db.StockValuationFacts.AsNoTracking()
            .Where(x => x.CompanyCode == auth.CompanyCode
                        && x.BranchCode == auth.BranchCode
                        && x.LedgerEpochId == epochState.ActiveEpochId
                        && x.StockPosting!.SealedAtUtc != null);

        if (int.TryParse(docNo, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedBatch))
        {
            directFactsQuery = isSqlServer
                ? directFactsQuery.Where(x =>
                    x.SourceDocumentNo == docNo
                    || (x.InventoryHistory != null && x.InventoryHistory.BatchNo == parsedBatch))
                : directFactsQuery.Where(x =>
                    x.SourceDocumentNo.Trim().ToUpper() == docUpper
                    || (x.InventoryHistory != null && x.InventoryHistory.BatchNo == parsedBatch));
        }
        else
        {
            directFactsQuery = isSqlServer
                ? directFactsQuery.Where(x =>
                    x.SourceDocumentNo == docNo
                    || (x.InventoryHistory != null
                        && (x.InventoryHistory.DoNo == docNo || x.InventoryHistory.InvNo == docNo)))
                : directFactsQuery.Where(x =>
                    x.SourceDocumentNo.Trim().ToUpper() == docUpper
                    || (x.InventoryHistory != null
                        && ((x.InventoryHistory.DoNo != null && x.InventoryHistory.DoNo.Trim().ToUpper() == docUpper)
                            || (x.InventoryHistory.InvNo != null && x.InventoryHistory.InvNo.Trim().ToUpper() == docUpper))));
        }

        var matchedFacts = await directFactsQuery
            .Select(x => new
            {
                x.Id,
                x.StockPostingId,
                x.PostingLineNo,
                x.SplitOrdinal,
                x.EffectiveAt,
                x.SourceDocumentType,
                x.SourceDocumentNo,
                x.SourceDocumentLine,
                x.ItemCode,
                x.BaseUom,
                x.MovementCode,
                x.ValuationSource,
                x.InventoryHistoryId,
                x.OriginalValuationFactId,
                x.ReversesValuationFactId,
                PostingSequence = x.StockPosting!.PostingSequence,
                PostedAtUtc = x.StockPosting!.PostedAtUtc,
                HistoryBatchNo = x.InventoryHistory != null ? (int?)x.InventoryHistory.BatchNo : null,
                HistoryTrxType = x.InventoryHistory != null ? x.InventoryHistory.TrxType : null,
                HistoryDoNo = x.InventoryHistory != null ? x.InventoryHistory.DoNo : null,
                HistoryInvNo = x.InventoryHistory != null ? x.InventoryHistory.InvNo : null
            })
            .OrderBy(x => x.EffectiveAt)
            .ThenBy(x => x.PostingSequence)
            .ThenBy(x => x.PostingLineNo)
            .ThenBy(x => x.Id)
            .Take(500)
            .ToListAsync(cancellationToken);

        if (matchedFacts.Count == 0)
        {
            return ItemCostInquiryOutcome<ItemCostDocumentFindResult>.Fail(
                ItemCostInquiryStatuses.NotFound,
                $"No stock valuation entry found for '{docNo}' in branch {auth.BranchCode}.",
                guidance: "Delivery-order-based sales invoices move stock on the Delivery Order rather than the invoice; search by the Delivery Order number or stock batch instead.",
                canOpenStockCard: auth.CanOpenStockCard,
                canOpenInventoryValue: auth.CanOpenInventoryValue);
        }

        var itemCodes = matchedFacts.Select(x => x.ItemCode).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var itemDescMap = await db.IvStockMasters.AsNoTracking()
            .Where(x => x.CompanyCode == auth.CompanyCode && itemCodes.Contains(x.ICode))
            .Select(x => new { x.ICode, x.IDesc })
            .ToDictionaryAsync(x => NormalizeCode(x.ICode), x => x.IDesc, StringComparer.OrdinalIgnoreCase, cancellationToken);

        var candidates = new List<ItemCostDocumentCandidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var row in matchedFacts)
        {
            var (trxCode, trxLabel) = ResolveTransactionType(
                row.SourceDocumentType,
                row.HistoryTrxType,
                row.MovementCode,
                row.ValuationSource,
                row.HistoryDoNo,
                row.HistoryInvNo);

            if (docType is not null
                && !string.Equals(row.SourceDocumentType, docType, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(trxCode, docType, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var displayDocNo = !string.IsNullOrWhiteSpace(row.HistoryDoNo) && string.Equals(trxCode, "SA_DO", StringComparison.OrdinalIgnoreCase)
                ? row.HistoryDoNo.Trim()
                : !string.IsNullOrWhiteSpace(row.HistoryInvNo) && string.Equals(trxCode, "SA_INVOICE", StringComparison.OrdinalIgnoreCase)
                    ? row.HistoryInvNo.Trim()
                    : row.SourceDocumentNo.Trim();

            var groupKey = BuildGroupKey(row.InventoryHistoryId, row.StockPostingId, row.PostingLineNo, row.OriginalValuationFactId, row.Id, row.MovementCode);
            var dedupeKey = $"{NormalizeCode(row.ItemCode)}|{NormalizeCode(row.BaseUom)}|{groupKey}";
            if (!seen.Add(dedupeKey))
                continue;

            var monthStart = new DateTime(row.EffectiveAt.Year, row.EffectiveAt.Month, 1);
            var suggestedFrom = monthStart < epochState.EffectiveFrom.Date ? epochState.EffectiveFrom.Date : monthStart;
            var monthEnd = new DateTime(row.EffectiveAt.Year, row.EffectiveAt.Month, DateTime.DaysInMonth(row.EffectiveAt.Year, row.EffectiveAt.Month));
            var suggestedTo = monthEnd > today ? today : monthEnd;

            candidates.Add(new ItemCostDocumentCandidate(
                row.SourceDocumentType,
                trxCode,
                trxLabel,
                displayDocNo,
                row.SourceDocumentLine,
                row.HistoryBatchNo,
                row.ItemCode,
                itemDescMap.GetValueOrDefault(NormalizeCode(row.ItemCode)),
                row.BaseUom,
                row.EffectiveAt,
                ConvertUtcToCompanyLocal(row.PostedAtUtc, companyInfo.TimeZone),
                groupKey,
                row.Id,
                suggestedFrom,
                suggestedTo));
        }

        if (candidates.Count == 0)
        {
            return ItemCostInquiryOutcome<ItemCostDocumentFindResult>.Fail(
                ItemCostInquiryStatuses.NotFound,
                $"No stock valuation entry matched '{docNo}' with type '{docType}'.",
                canOpenStockCard: auth.CanOpenStockCard,
                canOpenInventoryValue: auth.CanOpenInventoryValue);
        }

        if (!await ReverifyPermissionsAsync(requireExport: false, cancellationToken))
            return DeniedOutcome<ItemCostDocumentFindResult>(auth.CanOpenStockCard, auth.CanOpenInventoryValue);

        return ItemCostInquiryOutcome<ItemCostDocumentFindResult>.Ok(
            new ItemCostDocumentFindResult(
                auth.CompanyCode!,
                auth.BranchCode!,
                companyInfo.TimeZoneId,
                companyInfo.TimeZoneLabel,
                candidates),
            canOpenStockCard: auth.CanOpenStockCard,
            canOpenInventoryValue: auth.CanOpenInventoryValue,
            canExport: auth.CanExport);
    }

    public async Task<ItemCostInquiryOutcome<ItemCostInquiryPage>> GetPageAsync(
        ItemCostInquiryQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var auth = await AuthorizeAsync(requireExport: false, cancellationToken);
        if (!auth.Succeeded)
            return FailAuth<ItemCostInquiryPage>(auth);

        var validation = ValidateItemAndDates(query.ItemCode, query.FromDate, query.ToDate, _currentDate.Today.Date);
        if (validation.Error is not null)
        {
            return ItemCostInquiryOutcome<ItemCostInquiryPage>.Fail(
                ItemCostInquiryStatuses.ValidationFailed,
                validation.Error,
                canOpenStockCard: auth.CanOpenStockCard,
                canOpenInventoryValue: auth.CanOpenInventoryValue);
        }

        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize <= 0 ? DefaultPageSize : query.PageSize, 1, MaxPageSize);

        var read = await ExecuteConsistentReadAsync(
            auth.CompanyCode!,
            auth.BranchCode!,
            validation.ItemCode,
            query.ExpectedDataStamp,
            async (db, usedSnapshot, ct) => await BuildSnapshotAsync(
                db,
                auth,
                validation.ItemCode,
                query.BaseUom,
                validation.FromDate,
                validation.ToDate,
                validation.UsedDefaultFrom,
                query.WarehouseCode,
                query.DocumentFilter,
                query.MovementFilter,
                query.CostMethodFilter,
                query.LotFilter,
                query.CorrectionsOnly,
                page,
                pageSize,
                query.ExpectedBranchCode,
                usedSnapshot,
                ct),
            cancellationToken);

        if (!read.Succeeded || read.Value is null)
        {
            return ItemCostInquiryOutcome<ItemCostInquiryPage>.Fail(
                read.StatusCode,
                read.Message ?? "Unable to load item cost inquiry.",
                read.Guidance,
                auth.CanOpenStockCard,
                auth.CanOpenInventoryValue,
                read.SuggestedFromDate);
        }

        if (!await ReverifyPermissionsAsync(requireExport: false, cancellationToken))
            return DeniedOutcome<ItemCostInquiryPage>(auth.CanOpenStockCard, auth.CanOpenInventoryValue);

        var result = read.Value;
        return ItemCostInquiryOutcome<ItemCostInquiryPage>.Ok(
            result.Page,
            statusCode: result.StatusCode,
            message: result.Message,
            guidance: result.Guidance,
            canOpenStockCard: auth.CanOpenStockCard,
            canOpenInventoryValue: auth.CanOpenInventoryValue,
            canExport: auth.CanExport && result.Page.Summary.MoneyAuthoritative,
            suggestedFromDate: result.SuggestedFromDate);
    }

    public async Task<ItemCostInquiryOutcome<ItemCostExplanation>> ExplainAsync(
        ItemCostExplainRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var auth = await AuthorizeAsync(requireExport: false, cancellationToken);
        if (!auth.Succeeded)
            return FailAuth<ItemCostExplanation>(auth);

        var validation = ValidateItemAndDates(request.ItemCode, request.FromDate, request.ToDate, _currentDate.Today.Date);
        if (validation.Error is not null)
            return ItemCostInquiryOutcome<ItemCostExplanation>.Fail(
                ItemCostInquiryStatuses.ValidationFailed,
                validation.Error,
                canOpenStockCard: auth.CanOpenStockCard,
                canOpenInventoryValue: auth.CanOpenInventoryValue);

        if (string.IsNullOrWhiteSpace(request.MovementGroupKey))
            return ItemCostInquiryOutcome<ItemCostExplanation>.Fail(
                ItemCostInquiryStatuses.ValidationFailed,
                "Select a movement to explain.",
                canOpenStockCard: auth.CanOpenStockCard,
                canOpenInventoryValue: auth.CanOpenInventoryValue);

        var read = await ExecuteConsistentReadAsync(
            auth.CompanyCode!,
            auth.BranchCode!,
            validation.ItemCode,
            request.ExpectedDataStamp,
            async (db, usedSnapshot, ct) =>
            {
                var snap = await BuildSnapshotAsync(
                    db,
                    auth,
                    validation.ItemCode,
                    request.BaseUom,
                    validation.FromDate,
                    validation.ToDate,
                    usedDefaultFrom: false,
                    warehouseCode: null,
                    documentFilter: null,
                    movementFilter: null,
                    costMethodFilter: null,
                    lotFilter: null,
                    correctionsOnly: false,
                    page: 1,
                    pageSize: DefaultPageSize,
                    expectedBranchCode: null,
                    usedSnapshot,
                    ct);
                if (!snap.Succeeded || snap.Value is null)
                    return InternalReadOutcome<ItemCostExplanation>.Fail(snap.StatusCode, snap.Message!, snap.Guidance, snap.SuggestedFromDate);

                var data = snap.Value;
                var groupIndex = data.AllGroups.FindIndex(g =>
                    string.Equals(g.Row.GroupKey, request.MovementGroupKey.Trim(), StringComparison.OrdinalIgnoreCase)
                    || (request.AnchorFactId.HasValue && g.Facts.Any(f => f.Id == request.AnchorFactId.Value)));
                if (groupIndex < 0)
                {
                    return InternalReadOutcome<ItemCostExplanation>.Fail(
                        ItemCostInquiryStatuses.NotFound,
                        "The selected movement was not found in the current scope and date range.");
                }

                var explanation = await BuildExplanationAsync(
                    db,
                    auth,
                    data,
                    groupIndex,
                    ct);
                return InternalReadOutcome<ItemCostExplanation>.Ok(explanation);
            },
            cancellationToken);

        if (!read.Succeeded || read.Value is null)
            return ItemCostInquiryOutcome<ItemCostExplanation>.Fail(
                read.StatusCode,
                read.Message ?? "Unable to explain this movement.",
                read.Guidance,
                auth.CanOpenStockCard,
                auth.CanOpenInventoryValue,
                read.SuggestedFromDate);

        if (!await ReverifyPermissionsAsync(requireExport: false, cancellationToken))
            return DeniedOutcome<ItemCostExplanation>(auth.CanOpenStockCard, auth.CanOpenInventoryValue);

        return ItemCostInquiryOutcome<ItemCostExplanation>.Ok(
            read.Value,
            canOpenStockCard: auth.CanOpenStockCard,
            canOpenInventoryValue: auth.CanOpenInventoryValue,
            canExport: auth.CanExport);
    }

    public async Task<ItemCostInquiryOutcome<ItemCostMethodDetail>> GetMethodDetailAsync(
        ItemCostMethodDetailRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var auth = await AuthorizeAsync(requireExport: false, cancellationToken);
        if (!auth.Succeeded)
            return FailAuth<ItemCostMethodDetail>(auth);

        var validation = ValidateItemAndDates(request.ItemCode, request.FromDate, request.ToDate, _currentDate.Today.Date);
        if (validation.Error is not null)
            return ItemCostInquiryOutcome<ItemCostMethodDetail>.Fail(
                ItemCostInquiryStatuses.ValidationFailed,
                validation.Error,
                canOpenStockCard: auth.CanOpenStockCard,
                canOpenInventoryValue: auth.CanOpenInventoryValue);

        var read = await ExecuteConsistentReadAsync(
            auth.CompanyCode!,
            auth.BranchCode!,
            validation.ItemCode,
            request.ExpectedDataStamp,
            async (db, usedSnapshot, ct) =>
            {
                var snap = await BuildSnapshotAsync(
                    db,
                    auth,
                    validation.ItemCode,
                    request.BaseUom,
                    validation.FromDate,
                    validation.ToDate,
                    usedDefaultFrom: false,
                    warehouseCode: null,
                    documentFilter: null,
                    movementFilter: null,
                    costMethodFilter: null,
                    lotFilter: null,
                    correctionsOnly: false,
                    page: 1,
                    pageSize: DefaultPageSize,
                    expectedBranchCode: null,
                    usedSnapshot,
                    ct);
                if (!snap.Succeeded || snap.Value is null)
                    return InternalReadOutcome<ItemCostMethodDetail>.Fail(snap.StatusCode, snap.Message!, snap.Guidance, snap.SuggestedFromDate);

                var data = snap.Value;
                var closingCalc = BuildClosingCalculation(data);
                return InternalReadOutcome<ItemCostMethodDetail>.Ok(new ItemCostMethodDetail(
                    data.Page.Summary,
                    data.Page.MethodPanel,
                    closingCalc,
                    data.DataStamp));
            },
            cancellationToken);

        if (!read.Succeeded || read.Value is null)
            return ItemCostInquiryOutcome<ItemCostMethodDetail>.Fail(
                read.StatusCode,
                read.Message ?? "Unable to load method details.",
                read.Guidance,
                auth.CanOpenStockCard,
                auth.CanOpenInventoryValue,
                read.SuggestedFromDate);

        if (!await ReverifyPermissionsAsync(requireExport: false, cancellationToken))
            return DeniedOutcome<ItemCostMethodDetail>(auth.CanOpenStockCard, auth.CanOpenInventoryValue);

        return ItemCostInquiryOutcome<ItemCostMethodDetail>.Ok(
            read.Value,
            canOpenStockCard: auth.CanOpenStockCard,
            canOpenInventoryValue: auth.CanOpenInventoryValue,
            canExport: auth.CanExport);
    }

    public async Task<ItemCostInquiryOutcome<ItemCostExportData>> ExportAsync(
        ItemCostExportRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var auth = await AuthorizeAsync(requireExport: true, cancellationToken);
        if (!auth.Succeeded)
            return FailAuth<ItemCostExportData>(auth);

        var validation = ValidateItemAndDates(request.ItemCode, request.FromDate, request.ToDate, _currentDate.Today.Date);
        if (validation.Error is not null)
            return ItemCostInquiryOutcome<ItemCostExportData>.Fail(
                ItemCostInquiryStatuses.ValidationFailed,
                validation.Error,
                canOpenStockCard: auth.CanOpenStockCard,
                canOpenInventoryValue: auth.CanOpenInventoryValue);

        var read = await ExecuteConsistentReadAsync(
            auth.CompanyCode!,
            auth.BranchCode!,
            validation.ItemCode,
            request.ExpectedDataStamp,
            async (db, usedSnapshot, ct) =>
            {
                var snap = await BuildSnapshotAsync(
                    db,
                    auth,
                    validation.ItemCode,
                    request.BaseUom,
                    validation.FromDate,
                    validation.ToDate,
                    usedDefaultFrom: false,
                    request.WarehouseCode,
                    request.DocumentFilter,
                    request.MovementFilter,
                    request.CostMethodFilter,
                    request.LotFilter,
                    request.CorrectionsOnly,
                    page: 1,
                    pageSize: MaxExportRows,
                    expectedBranchCode: null,
                    usedSnapshot,
                    ct);
                if (!snap.Succeeded || snap.Value is null)
                    return InternalReadOutcome<ItemCostExportData>.Fail(snap.StatusCode, snap.Message!, snap.Guidance, snap.SuggestedFromDate);

                var data = snap.Value;
                if (data.Page.RequireUomSelection)
                {
                    return InternalReadOutcome<ItemCostExportData>.Fail(
                        ItemCostInquiryStatuses.UomSelectionRequired,
                        "Select one base UOM before exporting.");
                }
                if (!data.Page.Summary.MoneyAuthoritative)
                {
                    return InternalReadOutcome<ItemCostExportData>.Fail(
                        data.Page.Summary.ValuationStatus,
                        data.Page.Summary.StatusReason ?? "Financial valuation could not be verified, so financial export is withheld.");
                }
                if (data.FilteredRows.Count > MaxExportRows)
                {
                    return InternalReadOutcome<ItemCostExportData>.Fail(
                        ItemCostInquiryStatuses.ValidationFailed,
                        $"Export is limited to {MaxExportRows:N0} rows. Narrow the date range or filters and try again. Matched: {data.FilteredRows.Count:N0}.");
                }

                return InternalReadOutcome<ItemCostExportData>.Ok(new ItemCostExportData(
                    data.Page.Applied,
                    data.Page.Summary,
                    data.FilteredRows,
                    data.Page.TotalBranchMovements,
                    data.DataStamp,
                    data.Page.DataTimestampLocal,
                    data.Page.TimeZoneId,
                    data.Page.TimeZoneLabel));
            },
            cancellationToken);

        if (!read.Succeeded || read.Value is null)
            return ItemCostInquiryOutcome<ItemCostExportData>.Fail(
                read.StatusCode,
                read.Message ?? "Unable to export item cost inquiry.",
                read.Guidance,
                auth.CanOpenStockCard,
                auth.CanOpenInventoryValue,
                read.SuggestedFromDate);

        if (!await ReverifyPermissionsAsync(requireExport: true, cancellationToken))
            return DeniedOutcome<ItemCostExportData>(auth.CanOpenStockCard, auth.CanOpenInventoryValue);

        _logger.LogInformation(
            "ItemCostInquiry export completed. Company={Company} Branch={Branch} Item={Item} Rows={RowCount}",
            auth.CompanyCode, auth.BranchCode, read.Value.Applied.ItemCode, read.Value.Rows.Count);

        return ItemCostInquiryOutcome<ItemCostExportData>.Ok(
            read.Value,
            canOpenStockCard: auth.CanOpenStockCard,
            canOpenInventoryValue: auth.CanOpenInventoryValue,
            canExport: true);
    }

    #region Core Snapshot & Movement Builder

    private async Task<InternalReadOutcome<SnapshotBundle>> BuildSnapshotAsync(
        AppDbContext db,
        AuthContext auth,
        string itemCode,
        string? requestedUom,
        DateTime fromDate,
        DateTime toDate,
        bool usedDefaultFrom,
        string? warehouseCode,
        string? documentFilter,
        string? movementFilter,
        string? costMethodFilter,
        string? lotFilter,
        bool correctionsOnly,
        int page,
        int pageSize,
        string? expectedBranchCode,
        bool usedSnapshot,
        CancellationToken ct)
    {
        var company = auth.CompanyCode!;
        var branch = auth.BranchCode!;
        var today = _currentDate.Today.Date;
        var companyInfo = await LoadCompanyContextAsync(db, company, ct);

        var epochState = await CheckEpochAsync(db, company, branch, ct);
        if (!epochState.Succeeded)
        {
            return InternalReadOutcome<SnapshotBundle>.Fail(
                ItemCostInquiryStatuses.Unresolved,
                epochState.Error!,
                "Reconcile the branch stock ledger epoch coverage before relying on item cost figures.");
        }

        var epochStart = epochState.EffectiveFrom.Date;
        if (toDate < epochStart)
        {
            return InternalReadOutcome<SnapshotBundle>.Fail(
                ItemCostInquiryStatuses.CutoverRangeWarning,
                $"Selected date {toDate:dd/MM/yyyy} is before the active V2 stock ledger start date ({epochStart:dd/MM/yyyy}).",
                $"Select a date range on or after {epochStart:dd/MM/yyyy}. Legacy pre-cutover history is not assumed to have a zero opening balance.",
                epochStart);
        }

        var rangeClampedToEpoch = false;
        var effectiveFrom = fromDate;
        if (effectiveFrom < epochStart)
        {
            if (usedDefaultFrom)
            {
                effectiveFrom = epochStart;
                rangeClampedToEpoch = true;
            }
            else
            {
                return InternalReadOutcome<SnapshotBundle>.Fail(
                    ItemCostInquiryStatuses.CutoverRangeWarning,
                    $"Selected range starts before the active V2 stock ledger start date ({epochStart:dd/MM/yyyy}).",
                    $"Start from {epochStart:dd/MM/yyyy} to inspect proven V2 ledger balances without assuming legacy stock was zero.",
                    epochStart);
            }
        }

        if (_valuationReports is not StockValuationReportService concreteReport)
        {
            return InternalReadOutcome<SnapshotBundle>.Fail(
                ItemCostInquiryStatuses.Unresolved,
                "The authoritative stock valuation report service is unavailable.");
        }

        ExactItemValuationResult closingReport;
        ExactItemValuationResult? openingReport = null;
        try
        {
            closingReport = await concreteReport.BuildForExactItemAsync(db, company, branch, itemCode, toDate, ct);
            if (effectiveFrom > epochStart)
            {
                openingReport = await concreteReport.BuildForExactItemAsync(db, company, branch, itemCode, effectiveFrom.AddDays(-1), ct);
            }
        }
        catch (StockLedgerException ex)
        {
            return InternalReadOutcome<SnapshotBundle>.Fail(
                ItemCostInquiryStatuses.Unresolved,
                ex.Error.Message);
        }

        var isSqlServer = db.Database.IsSqlServer();
        var normalizedItem = NormalizeCode(itemCode);

        var masterQuery = db.IvStockMasters.AsNoTracking()
            .Where(x => x.CompanyCode == company);
        masterQuery = isSqlServer
            ? masterQuery.Where(x => x.ICode == itemCode)
            : masterQuery.Where(x => x.ICode.Trim().ToUpper() == normalizedItem);
        var master = await masterQuery
            .Select(x => new { x.ICode, x.IDesc, x.StdUom, x.IsActive, x.StockControl })
            .FirstOrDefaultAsync(ct);

        var exclusiveEnd = toDate.AddDays(1);
        var rangeFactsQuery = db.StockValuationFacts.AsNoTracking()
            .Where(x => x.CompanyCode == company
                        && x.BranchCode == branch
                        && x.LedgerEpochId == epochState.ActiveEpochId
                        && x.EffectiveAt >= effectiveFrom
                        && x.EffectiveAt < exclusiveEnd
                        && x.StockPosting!.SealedAtUtc != null);
        rangeFactsQuery = isSqlServer
            ? rangeFactsQuery.Where(x => x.ItemCode == itemCode)
            : rangeFactsQuery.Where(x => x.ItemCode.Trim().ToUpper() == normalizedItem);

        var rangeFacts = await ProjectFactsAsync(rangeFactsQuery, ct);

        // Determine distinct base UOMs across closing, opening and range facts.
        var availableUoms = closingReport.ExactRows.Select(x => x.BaseUom)
            .Concat(openingReport?.ExactRows.Select(x => x.BaseUom) ?? [])
            .Concat(rangeFacts.Select(x => x.BaseUom))
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim().ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var selectedUom = string.IsNullOrWhiteSpace(requestedUom) ? null : requestedUom.Trim().ToUpperInvariant();
        if (selectedUom is null)
        {
            if (availableUoms.Length == 1)
                selectedUom = availableUoms[0];
            else if (availableUoms.Length == 0)
                selectedUom = (master?.StdUom ?? string.Empty).Trim().ToUpperInvariant();
        }

        var canonicalItemCode = master?.ICode
            ?? closingReport.ExactRows.FirstOrDefault()?.ItemCode
            ?? rangeFacts.FirstOrDefault()?.ItemCode
            ?? itemCode;

        var closedThrough = await IvPeriodCloseGuard.ClosedThroughAsync(db, company, branch, ct);
        var dataStamp = await ComputeDataStampAsync(db, company, branch, canonicalItemCode, epochState.ActiveEpochId, ct);
        var dataTimestampLocal = _currentDate.Now;
        var branchWarning = !string.IsNullOrWhiteSpace(expectedBranchCode)
                            && !string.Equals(expectedBranchCode.Trim(), branch, StringComparison.OrdinalIgnoreCase)
            ? $"You navigated from branch {expectedBranchCode.Trim()}, but your active session branch is {branch}. Showing figures for branch {branch}."
            : null;

        // Multiple UOMs exist and caller did not choose one yet -> prompt explicitly.
        if (selectedUom is null && availableUoms.Length > 1)
        {
            var uomApplied = BuildAppliedFilters(
                company, branch, canonicalItemCode, master?.IDesc, master?.IsActive ?? false,
                string.Empty, effectiveFrom, toDate, warehouseCode, documentFilter, movementFilter,
                costMethodFilter, lotFilter, correctionsOnly, page, pageSize);
            var uomSummary = BuildEmptySummary(
                companyInfo, canonicalItemCode, branch, toDate, closedThrough, epochStart, rangeClampedToEpoch,
                ItemCostInquiryStatuses.UomSelectionRequired, "Select unit",
                $"This item has valuation evidence in multiple base units ({string.Join(", ", availableUoms)}). Choose one unit to inspect.",
                "Select a base unit from the unit selector.");
            var uomPage = new ItemCostInquiryPage(
                uomApplied,
                uomSummary,
                new ItemCostMethodPanel("MIXED", "Select base unit", toDate < today, null, false, null, [], null, null, null, null, []),
                new ItemCostFilterFacets(availableUoms, [], [], [], []),
                [],
                0,
                0,
                dataStamp,
                dataTimestampLocal,
                companyInfo.TimeZoneId,
                companyInfo.TimeZoneLabel,
                usedSnapshot,
                branchWarning,
                RequireUomSelection: true);
            return InternalReadOutcome<SnapshotBundle>.Ok(new SnapshotBundle(
                uomPage,
                ItemCostInquiryStatuses.UomSelectionRequired,
                uomSummary.StatusReason,
                uomSummary.NextAction,
                SuggestedFromDate: rangeClampedToEpoch ? epochStart : null,
                DataStamp: dataStamp,
                Company: companyInfo,
                AllGroups: [],
                FilteredRows: [],
                OpeningQty: 0m,
                OpeningValue: 0m,
                ClosingQty: 0m,
                ClosingValue: 0m,
                MoneyAuthoritative: false,
                ActiveEpochId: epochState.ActiveEpochId));
        }

        selectedUom ??= string.Empty;
        var uomFacts = rangeFacts
            .Where(x => string.Equals(NormalizeCode(x.BaseUom), NormalizeCode(selectedUom), StringComparison.OrdinalIgnoreCase))
            .ToArray();

        // Check if any facts exist for this item/UOM at all (even before fromDate) to distinguish NoLedgerEvidence vs ZeroBalance/NoActivity.
        var closingRow = closingReport.ExactRows.FirstOrDefault(x =>
            string.Equals(NormalizeCode(x.BaseUom), NormalizeCode(selectedUom), StringComparison.OrdinalIgnoreCase));
        var openingRow = openingReport?.ExactRows.FirstOrDefault(x =>
            string.Equals(NormalizeCode(x.BaseUom), NormalizeCode(selectedUom), StringComparison.OrdinalIgnoreCase));

        var hasAnyLedgerEvidence = uomFacts.Length > 0
            || closingRow is not null
            || openingRow is not null;

        if (!hasAnyLedgerEvidence)
        {
            var emptyApplied = BuildAppliedFilters(
                company, branch, canonicalItemCode, master?.IDesc, master?.IsActive ?? false,
                selectedUom, effectiveFrom, toDate, warehouseCode, documentFilter, movementFilter,
                costMethodFilter, lotFilter, correctionsOnly, page, pageSize);
            var emptySummary = BuildEmptySummary(
                companyInfo, canonicalItemCode, branch, toDate, closedThrough, epochStart, rangeClampedToEpoch,
                ItemCostInquiryStatuses.NoLedgerEvidence, "No ledger evidence",
                master is null
                    ? $"No item master or sealed ledger evidence was found for '{canonicalItemCode}' through {toDate:dd/MM/yyyy}."
                    : $"No sealed valuation entries exist for '{canonicalItemCode}' in branch {branch} through {toDate:dd/MM/yyyy}.",
                "Verify the item code, branch or date range.");
            var emptyPage = new ItemCostInquiryPage(
                emptyApplied,
                emptySummary,
                new ItemCostMethodPanel("NONE", "No ledger evidence", toDate < today, "No sealed valuation facts exist for this item in the selected period.", false, null, [], null, null, null, null, []),
                new ItemCostFilterFacets(availableUoms, [], [], [], []),
                [],
                0,
                0,
                dataStamp,
                dataTimestampLocal,
                companyInfo.TimeZoneId,
                companyInfo.TimeZoneLabel,
                usedSnapshot,
                branchWarning,
                RequireUomSelection: false);
            return InternalReadOutcome<SnapshotBundle>.Ok(new SnapshotBundle(
                emptyPage,
                ItemCostInquiryStatuses.NoLedgerEvidence,
                emptySummary.StatusReason,
                emptySummary.NextAction,
                SuggestedFromDate: rangeClampedToEpoch ? epochStart : null,
                DataStamp: dataStamp,
                Company: companyInfo,
                AllGroups: [],
                FilteredRows: [],
                OpeningQty: 0m,
                OpeningValue: 0m,
                ClosingQty: 0m,
                ClosingValue: 0m,
                MoneyAuthoritative: false,
                ActiveEpochId: epochState.ActiveEpochId));
        }

        var openingQty = StockLedgerPrecision.Quantity(openingRow?.AuthoritativeQty ?? 0m);
        var openingValue = StockLedgerPrecision.Money(openingRow?.AuthoritativeValue ?? 0m);
        var closingQty = StockLedgerPrecision.Quantity(closingRow?.AuthoritativeQty ?? 0m);
        var closingValue = StockLedgerPrecision.Money(closingRow?.AuthoritativeValue ?? 0m);
        var physicalQty = StockLedgerPrecision.Quantity(closingRow?.PhysicalQty ?? 0m);
        var qtyDifference = StockLedgerPrecision.Quantity(physicalQty - closingQty);

        // Validate currencies, reversal lineage, and independent reconciliation.
        var issues = new List<(string Code, string Reason, string NextAction)>();
        if (string.IsNullOrWhiteSpace(companyInfo.CurrencyCode))
        {
            issues.Add((ItemCostInquiryStatuses.Unresolved,
                "Company base currency is not configured; combined monetary values are withheld.",
                "Configure the company base currency before relying on monetary totals."));
        }

        var distinctFactCurrencies = uomFacts
            .Select(x => x.BaseCurrency)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x!.Trim().ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (!string.IsNullOrWhiteSpace(companyInfo.CurrencyCode)
            && distinctFactCurrencies.Any(c => !string.Equals(c, companyInfo.CurrencyCode, StringComparison.OrdinalIgnoreCase)))
        {
            issues.Add((ItemCostInquiryStatuses.Unresolved,
                $"Conflicting valuation currencies ({string.Join(", ", distinctFactCurrencies)}) detected against company currency {companyInfo.CurrencyCode}.",
                "Review the affected postings in Costing Center before relying on combined totals."));
        }

        // Load related referenced facts (e.g., reversal targets that occurred before fromDate) to validate reversal pairs cleanly.
        var referencedFactIds = uomFacts
            .SelectMany(x => new[] { x.ReversesValuationFactId, x.OriginalValuationFactId })
            .Where(x => x.HasValue)
            .Select(x => x!.Value)
            .Except(uomFacts.Select(x => x.Id))
            .Distinct()
            .ToArray();
        var referencedFacts = referencedFactIds.Length == 0
            ? new Dictionary<long, FactProjection>()
            : (await ProjectFactsAsync(
                    db.StockValuationFacts.AsNoTracking()
                        .Where(x => x.CompanyCode == company
                                    && x.BranchCode == branch
                                    && x.LedgerEpochId == epochState.ActiveEpochId
                                    && x.StockPosting!.SealedAtUtc != null
                                    && referencedFactIds.Contains(x.Id)),
                    ct))
                .ToDictionary(x => x.Id);

        var allKnownFactsById = uomFacts.ToDictionary(x => x.Id);
        foreach (var kv in referencedFacts)
            allKnownFactsById.TryAdd(kv.Key, kv.Value);

        // Verify reversal integrity.
        var reversalBroken = false;
        foreach (var f in uomFacts.Where(x => x.ReversesValuationFactId.HasValue))
        {
            if (!allKnownFactsById.TryGetValue(f.ReversesValuationFactId!.Value, out var prior)
                || f.Direction != -prior.Direction
                || StockLedgerPrecision.Quantity(f.BaseQty) != StockLedgerPrecision.Quantity(prior.BaseQty)
                || StockLedgerPrecision.Money(f.CostAmount) != StockLedgerPrecision.Money(prior.CostAmount))
            {
                reversalBroken = true;
                break;
            }
        }
        if (reversalBroken)
        {
            issues.Add((ItemCostInquiryStatuses.Unresolved,
                "A valuation reversal link in this range does not match its original entry.",
                "Inspect reversal lineage in Costing Center before relying on valuation totals."));
        }

        var netRangeQty = StockLedgerPrecision.Quantity(uomFacts.Sum(x => x.Direction * x.BaseQty));
        var netRangeValue = StockLedgerPrecision.Money(uomFacts.Sum(x => x.Direction * x.CostAmount));
        var reconciledQty = StockLedgerPrecision.Quantity(openingQty + netRangeQty);
        var reconciledValue = StockLedgerPrecision.Money(openingValue + netRangeValue);

        var reportStatus = ResolveEffectiveRowStatus(closingRow);
        var openingStatus = ResolveEffectiveRowStatus(openingRow);
        if (string.Equals(reportStatus, "UNRESOLVED", StringComparison.OrdinalIgnoreCase)
            || string.Equals(openingStatus, "UNRESOLVED", StringComparison.OrdinalIgnoreCase))
        {
            issues.Add((ItemCostInquiryStatuses.Unresolved,
                "The authoritative valuation report flagged this item's ledger balance as unresolved.",
                "Review the item's sealed postings and snapshots in Costing Center."));
        }
        else if (string.Equals(reportStatus, "QTY_MISMATCH", StringComparison.OrdinalIgnoreCase))
        {
            issues.Add((ItemCostInquiryStatuses.QtyMismatch,
                $"Physical stock ({physicalQty:N6} {selectedUom}) differs from financial ledger quantity ({closingQty:N6} {selectedUom}) by {qtyDifference:+0.######;-0.######;0}.",
                "Compare physical movements in Stock Card against sealed ledger postings."));
        }

        if (Math.Abs(reconciledQty - closingQty) > QuantityTolerance)
        {
            issues.Add((ItemCostInquiryStatuses.Unresolved,
                $"Opening ({openingQty:N6}) plus net range movements ({netRangeQty:+0.######;-0.######;0}) equals {reconciledQty:N6}, which differs from the independent report close ({closingQty:N6}).",
                "Inspect snapshot watermarks and period-close history in Costing Center."));
        }
        else if (reconciledValue != closingValue)
        {
            issues.Add((ItemCostInquiryStatuses.Unresolved,
                $"Opening value plus net range value movements ({reconciledValue:N6}) differs from the independent report close ({closingValue:N6}).",
                "Inspect valuation snapshots and sealed facts in Costing Center."));
        }

        var moneyAuthoritative = issues.Count == 0;
        var primaryStatus = issues.Count > 0
            ? (issues.Any(i => i.Code == ItemCostInquiryStatuses.Unresolved) ? ItemCostInquiryStatuses.Unresolved : issues[0].Code)
            : uomFacts.Length == 0
                ? (Math.Abs(closingQty) <= QuantityTolerance ? ItemCostInquiryStatuses.ZeroBalance : ItemCostInquiryStatuses.NoActivity)
                : (Math.Abs(closingQty) <= QuantityTolerance ? ItemCostInquiryStatuses.ZeroBalance : ItemCostInquiryStatuses.Ok);

        // Build count-anchor map and group movements.
        var historyIds = uomFacts.Where(x => x.InventoryHistoryId.HasValue).Select(x => x.InventoryHistoryId!.Value).Distinct().ToArray();
        var countGenByHistory = historyIds.Length == 0
            ? new Dictionary<int, DateTime>()
            : await LoadCountAnchorMapAsync(db, company, branch, historyIds, ct);

        // Also validate active V2 original histories via StockReplayValuationGenerationResolver when applicable.
        var originalHistories = historyIds.Length == 0
            ? []
            : await db.IvTrxHistories.AsNoTracking()
                .Where(h => h.CompanyCode == company
                            && h.BranchCode == branch
                            && historyIds.Contains(h.Id)
                            && h.LedgerVersion == 2
                            && h.EntryRole == "ORIGINAL")
                .ToArrayAsync(ct);

        var historyFactsForResolver = historyIds.Length == 0
            ? []
            : await db.StockValuationFacts.AsNoTracking()
                .Where(f => f.CompanyCode == company
                            && f.BranchCode == branch
                            && f.LedgerEpochId == epochState.ActiveEpochId
                            && f.EffectiveAt < exclusiveEnd
                            && f.StockPosting!.SealedAtUtc != null
                            && f.InventoryHistoryId.HasValue
                            && historyIds.Contains(f.InventoryHistoryId.Value))
                .ToArrayAsync(ct);

        // Exclude reversed original histories (where a REVERSAL IvTrxHistory exists through cutoff) and value-only facts before calling ResolveActive.
        var reversedOriginalHistoryIds = originalHistories.Length == 0
            ? new HashSet<int>()
            : (await db.IvTrxHistories.AsNoTracking()
                    .Where(h => h.CompanyCode == company
                                && h.BranchCode == branch
                                && h.EntryRole == "REVERSAL"
                                && h.ReversesHistoryId.HasValue
                                && historyIds.Contains(h.ReversesHistoryId.Value)
                                && h.TrxDtTime < exclusiveEnd)
                    .Select(h => h.ReversesHistoryId!.Value)
                    .ToArrayAsync(ct))
                .ToHashSet();

        var activeOriginalHistories = originalHistories
            .Where(h => !reversedOriginalHistoryIds.Contains(h.Id) && !countGenByHistory.ContainsKey(h.Id))
            .ToArray();

        IReadOnlyDictionary<int, IReadOnlyList<StockValuationFact>>? resolvedActiveByHistory = null;
        var resolverReliable = true;
        if (activeOriginalHistories.Length > 0)
        {
            var physicalFacts = historyFactsForResolver
                .Where(f => !MovementClassifier.IsValueOnlyAdjustment(f.MovementCode))
                .ToArray();
            var eligibleHistories = activeOriginalHistories
                .Where(h => physicalFacts.Any(f => f.InventoryHistoryId == h.Id))
                .ToArray();
            if (eligibleHistories.Length > 0)
            {
                try
                {
                    resolvedActiveByHistory = StockReplayValuationGenerationResolver.ResolveActive(eligibleHistories, physicalFacts);
                }
                catch (StockLedgerException)
                {
                    resolverReliable = false;
                }
            }
        }

        var groups = BuildMovementGroups(
            uomFacts,
            allKnownFactsById,
            countGenByHistory,
            resolvedActiveByHistory,
            companyInfo,
            openingQty,
            openingValue,
            moneyAuthoritative,
            resolverReliable);

        // Determine closing method and method panel details.
        var methodsSeen = uomFacts.Select(x => x.CostMethod)
            .Concat(closingRow?.Methods ?? [])
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim().ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        string? currentPolicyMethod = null;
        try
        {
            currentPolicyMethod = await _costMethodResolver.ResolveAsync(db, company, branch, today, ct);
        }
        catch (StockLedgerException)
        {
            currentPolicyMethod = null;
        }

        string primaryMethod = DetermineClosingMethod(closingRow, uomFacts, currentPolicyMethod, toDate == today);
        var hasMethodTransition = methodsSeen.Length > 1
            || uomFacts.Any(f => string.Equals(f.MovementCode, "COST_METHOD_CUTOVER_IN", StringComparison.OrdinalIgnoreCase)
                                 || string.Equals(f.MovementCode, "COST_METHOD_CUTOVER_OUT", StringComparison.OrdinalIgnoreCase));

        var methodPanel = await BuildMethodPanelAsync(
            db,
            company,
            branch,
            canonicalItemCode,
            selectedUom,
            primaryMethod,
            methodsSeen,
            toDate,
            today,
            closingQty,
            closingValue,
            moneyAuthoritative,
            epochState.ActiveEpochId,
            companyInfo,
            ct);

        // Compute carrying rate and method-specific rate.
        decimal? carryingUnitCost = moneyAuthoritative && Math.Abs(closingQty) > QuantityTolerance
            ? StockLedgerPrecision.Money(closingValue / closingQty)
            : null;
        decimal? methodRate = null;
        string? methodRateLabel = null;
        if (moneyAuthoritative)
        {
            if (string.Equals(primaryMethod, StockCostMethods.Fifo, StringComparison.OrdinalIgnoreCase))
            {
                if (methodPanel.CurrentFifoLayersSafe && methodPanel.CurrentOpenFifoLayers.Count > 0)
                {
                    methodRate = methodPanel.CurrentOpenFifoLayers[0].UnitRate;
                    methodRateLabel = "Oldest open layer rate (today)";
                }
            }
            else if (string.Equals(primaryMethod, StockCostMethods.Standard, StringComparison.OrdinalIgnoreCase))
            {
                if (methodPanel.ApprovedStandardAsOf?.TotalStandardCost is decimal stdRate)
                {
                    methodRate = stdRate;
                    methodRateLabel = $"Approved standard (Rev {methodPanel.ApprovedStandardAsOf.RevisionNumber})";
                }
            }
            else if (string.Equals(primaryMethod, StockCostMethods.MovingAverage, StringComparison.OrdinalIgnoreCase))
            {
                methodRate = carryingUnitCost;
                methodRateLabel = Math.Abs(closingQty) > QuantityTolerance ? "Moving average cost" : null;
            }
        }

        // Identify last cost-changing event in range.
        var lastCostEvent = FindLastCostChangingEvent(groups, openingQty, openingValue, primaryMethod);

        // Apply display filters AFTER branch running balances have been built.
        var normalizedWh = NormalizeNullable(warehouseCode);
        var normalizedDoc = NormalizeNullable(documentFilter);
        var normalizedMov = NormalizeNullable(movementFilter);
        var normalizedMethod = NormalizeNullable(costMethodFilter);
        var normalizedLot = NormalizeNullable(lotFilter);

        var filteredRows = groups
            .Select(g => g.Row)
            .Where(r =>
                (normalizedWh is null || string.Equals(r.WarehouseCode, normalizedWh, StringComparison.OrdinalIgnoreCase))
                && (normalizedDoc is null
                    || r.DocumentNo.Contains(normalizedDoc, StringComparison.OrdinalIgnoreCase)
                    || (r.BatchNo?.ToString(CultureInfo.InvariantCulture).Contains(normalizedDoc, StringComparison.OrdinalIgnoreCase) ?? false))
                && (normalizedMov is null
                    || string.Equals(r.MovementCode, normalizedMov, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(r.TransactionTypeCode, normalizedMov, StringComparison.OrdinalIgnoreCase))
                && (normalizedMethod is null || string.Equals(r.CostMethod, normalizedMethod, StringComparison.OrdinalIgnoreCase))
                && (normalizedLot is null || (r.LotNo is not null && r.LotNo.Contains(normalizedLot, StringComparison.OrdinalIgnoreCase)))
                && (!correctionsOnly || r.IsRepriced || r.IsReversal || r.IsValueOnly))
            .ToArray();

        var totalPages = Math.Max(1, (int)Math.Ceiling(filteredRows.Length / (double)pageSize));
        var clampedPage = Math.Min(page, totalPages);
        var pagedRows = filteredRows.Skip((clampedPage - 1) * pageSize).Take(pageSize).ToArray();

        var selectedWhPhysical = normalizedWh is not null && closingRow is not null
            ? (closingRow.PhysicalByWarehouse.TryGetValue(normalizedWh, out var whQty) ? whQty : 0m)
            : (decimal?)null;

        var periodStatusLabel = closedThrough is DateTime ctDate
            ? (toDate <= ctDate.Date
                ? $"Closed through {ctDate:dd/MM/yyyy}"
                : $"Open period (last closed {ctDate:dd/MM/yyyy})")
            : "Open period (no closed periods)";

        var historyLabel = toDate < today
            ? $"As of {toDate:dd/MM/yyyy}, including corrections posted since"
            : $"Through today ({toDate:dd/MM/yyyy})";

        var statusBadge = primaryStatus switch
        {
            ItemCostInquiryStatuses.Ok => "Verified",
            ItemCostInquiryStatuses.NoActivity => "Quiet period",
            ItemCostInquiryStatuses.ZeroBalance => "Zero balance",
            ItemCostInquiryStatuses.QtyMismatch => "Quantity mismatch",
            ItemCostInquiryStatuses.Unresolved => "Needs review",
            _ => primaryStatus
        };

        var statusReason = issues.Count > 0
            ? issues[0].Reason
            : primaryStatus == ItemCostInquiryStatuses.NoActivity
                ? $"No movements in {effectiveFrom:dd/MM/yyyy} – {toDate:dd/MM/yyyy}. Proven opening balance carried forward."
                : primaryStatus == ItemCostInquiryStatuses.ZeroBalance
                    ? "Closing on-hand quantity is zero; no derived per-unit cost applies."
                    : null;

        var nextAction = issues.Count > 0 ? issues[0].NextAction : null;
        var supportRef = $"{company}/{branch} · {canonicalItemCode} ({selectedUom}) · {effectiveFrom:yyyy-MM-dd}..{toDate:yyyy-MM-dd} · Stamp {dataStamp[..Math.Min(12, dataStamp.Length)]}";

        var applied = BuildAppliedFilters(
            company, branch, canonicalItemCode, master?.IDesc ?? closingRow?.Description, master?.IsActive ?? false,
            selectedUom, effectiveFrom, toDate, normalizedWh, normalizedDoc, normalizedMov,
            normalizedMethod, normalizedLot, correctionsOnly, clampedPage, pageSize);

        var summary = new ItemCostSummaryBlock(
            companyInfo.CurrencyCode,
            companyInfo.CurrencySymbol,
            primaryMethod,
            DescribeCostMethod(primaryMethod),
            currentPolicyMethod,
            currentPolicyMethod is null ? null : DescribeCostMethod(currentPolicyMethod),
            hasMethodTransition,
            primaryStatus,
            statusBadge,
            statusReason,
            nextAction,
            moneyAuthoritative,
            openingQty,
            moneyAuthoritative ? openingValue : null,
            netRangeQty,
            moneyAuthoritative ? netRangeValue : null,
            closingQty,
            moneyAuthoritative ? closingValue : null,
            carryingUnitCost,
            methodRate,
            methodRateLabel,
            physicalQty,
            qtyDifference,
            selectedWhPhysical,
            lastCostEvent?.Summary,
            lastCostEvent?.EffectiveAt,
            lastCostEvent?.GroupKey,
            closedThrough,
            periodStatusLabel,
            epochStart,
            rangeClampedToEpoch,
            historyLabel,
            supportRef);

        var facets = new ItemCostFilterFacets(
            availableUoms,
            groups.Select(g => g.Row.WarehouseCode).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray(),
            groups.Select(g => g.Row.LotNo).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray(),
            methodsSeen,
            groups.Select(g => g.Row.MovementCode).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray());

        var inquiryPage = new ItemCostInquiryPage(
            applied,
            summary,
            methodPanel,
            facets,
            pagedRows,
            groups.Count,
            filteredRows.Length,
            dataStamp,
            dataTimestampLocal,
            companyInfo.TimeZoneId,
            companyInfo.TimeZoneLabel,
            usedSnapshot,
            branchWarning,
            RequireUomSelection: false);

        return InternalReadOutcome<SnapshotBundle>.Ok(new SnapshotBundle(
            inquiryPage,
            primaryStatus,
            statusReason,
            nextAction,
            rangeClampedToEpoch ? epochStart : null,
            dataStamp,
            companyInfo,
            groups,
            filteredRows,
            openingQty,
            openingValue,
            closingQty,
            closingValue,
            moneyAuthoritative,
            epochState.ActiveEpochId));
    }

    private static List<MovementGroupInternal> BuildMovementGroups(
        IReadOnlyList<FactProjection> facts,
        IReadOnlyDictionary<long, FactProjection> allFactsById,
        IReadOnlyDictionary<int, DateTime> countAnchorByHistory,
        IReadOnlyDictionary<int, IReadOnlyList<StockValuationFact>>? resolvedActiveByHistory,
        CompanyContext companyInfo,
        decimal openingQty,
        decimal openingValue,
        bool moneyAuthoritative,
        bool resolverReliable)
    {
        var grouped = new Dictionary<string, List<FactProjection>>(StringComparer.OrdinalIgnoreCase);
        foreach (var fact in facts)
        {
            var key = BuildGroupKey(
                fact.InventoryHistoryId,
                fact.StockPostingId,
                fact.PostingLineNo,
                fact.OriginalValuationFactId,
                fact.Id,
                fact.MovementCode);
            if (!grouped.TryGetValue(key, out var list))
            {
                list = [];
                grouped[key] = list;
            }
            list.Add(fact);
        }

        var rawGroups = new List<MovementGroupInternal>(grouped.Count);
        foreach (var (key, list) in grouped)
        {
            list.Sort((a, b) =>
            {
                var c = a.EffectiveAt.CompareTo(b.EffectiveAt);
                if (c != 0) return c;
                c = a.PostingSequence.CompareTo(b.PostingSequence);
                if (c != 0) return c;
                c = a.PostingLineNo.CompareTo(b.PostingLineNo);
                if (c != 0) return c;
                c = a.SplitOrdinal.CompareTo(b.SplitOrdinal);
                return c != 0 ? c : a.Id.CompareTo(b.Id);
            });

            var first = list[0];
            var originalFact = list.FirstOrDefault(f => f.ReversesValuationFactId is null && f.OriginalValuationFactId is null) ?? first;
            var latestFact = list[^1];

            var effectiveAt = originalFact.EffectiveAt;
            var classPriority = StockReplayEventKey.OrdinaryClass;
            if (originalFact.InventoryHistoryId is int hid && countAnchorByHistory.TryGetValue(hid, out var countDate))
            {
                effectiveAt = StockReplayEventKey.CountEndOfDay(countDate);
                classPriority = StockReplayEventKey.CountClass;
            }

            var sortKey = new StockReplayEventKey(
                effectiveAt,
                classPriority,
                originalFact.PostingSequence,
                $"{originalFact.PostingLineNo:D6}:{originalFact.Id:D12}",
                0);

            rawGroups.Add(new MovementGroupInternal(
                key,
                sortKey,
                originalFact,
                latestFact,
                list,
                null!));
        }

        rawGroups.Sort((a, b) => a.SortKey.CompareTo(b.SortKey));

        var runningQty = openingQty;
        var runningValue = openingValue;
        var result = new List<MovementGroupInternal>(rawGroups.Count);

        foreach (var grp in rawGroups)
        {
            var list = grp.Facts;
            var orig = grp.OriginalFact;
            var latest = grp.LatestFact;

            var signedQty = StockLedgerPrecision.Quantity(list.Sum(f => f.Direction * f.BaseQty));
            var signedVal = StockLedgerPrecision.Money(list.Sum(f => f.Direction * f.CostAmount));
            var isOpening = list.Any(f => string.Equals(f.ValuationSource, StockValuationSources.OpeningApproved, StringComparison.OrdinalIgnoreCase)
                                          || string.Equals(f.ValuationSource, StockValuationSources.BackfillVerified, StringComparison.OrdinalIgnoreCase));
            var isCutover = list.Any(f => string.Equals(f.MovementCode, "COST_METHOD_CUTOVER_OUT", StringComparison.OrdinalIgnoreCase)
                                          || string.Equals(f.MovementCode, "COST_METHOD_CUTOVER_IN", StringComparison.OrdinalIgnoreCase));
            var isTransfer = string.Equals(orig.HistoryTrxType, IvTrxTypes.StockTransfer, StringComparison.OrdinalIgnoreCase)
                             || string.Equals(orig.SourceDocumentType, IvTrxTypes.StockTransfer, StringComparison.OrdinalIgnoreCase)
                             || (list.Any(f => f.Direction < 0) && list.Any(f => f.Direction > 0) && signedQty == 0m && signedVal == 0m && !list.Any(f => f.ReversesValuationFactId.HasValue));
            var isInternal = isCutover || isTransfer;
            var isValueOnly = list.All(f => f.BaseQty == 0m || MovementClassifier.IsValueOnlyAdjustment(f.MovementCode));
            var hasReversalFacts = list.Any(f => f.ReversesValuationFactId.HasValue);
            var isFullRollback = string.Equals(orig.HistoryEntryRole, "REVERSAL", StringComparison.OrdinalIgnoreCase)
                                 || (hasReversalFacts && list.All(f => f.ReversesValuationFactId.HasValue));

            // Detect repricing: original posting + later reversal + replacement posting on same business movement.
            var distinctPostings = list.Select(f => f.StockPostingId).Distinct().ToArray();
            var isRepriced = !isFullRollback && hasReversalFacts && distinctPostings.Length > 1;

            decimal? originalAmount = null;
            decimal? revisedAmount = null;
            string? revisionSummary = null;
            string? triggerRef = null;
            DateTime? costRevisedAtLocal = null;

            if (isRepriced)
            {
                var origPostingFacts = list.Where(f => f.StockPostingId == orig.StockPostingId).ToArray();
                originalAmount = StockLedgerPrecision.Money(Math.Abs(origPostingFacts.Sum(f => f.Direction * f.CostAmount)));
                revisedAmount = StockLedgerPrecision.Money(Math.Abs(signedVal));
                var diff = StockLedgerPrecision.Money(revisedAmount.Value - originalAmount.Value);
                var directionWord = signedQty < 0m ? "issue cost" : "value";
                if (moneyAuthoritative)
                {
                    revisionSummary = $"Originally {FormatMoney(originalAmount.Value, companyInfo.CurrencySymbol, 2)} → revised {FormatMoney(revisedAmount.Value, companyInfo.CurrencySymbol, 2)} · {FormatSignedMoney(diff, companyInfo.CurrencySymbol, 2)} {directionWord}";
                }
                var triggerFact = list.LastOrDefault(f => f.StockPostingId != orig.StockPostingId);
                if (triggerFact is not null)
                {
                    costRevisedAtLocal = ConvertUtcToCompanyLocal(triggerFact.PostedAtUtc, companyInfo.TimeZone);
                    triggerRef = FormatPostingTriggerReference(triggerFact);
                }
            }

            var qtyIn = signedQty > 0m ? signedQty : 0m;
            var qtyOut = signedQty < 0m ? -signedQty : 0m;

            var beforeQty = runningQty;
            var beforeValue = runningValue;
            runningQty = StockLedgerPrecision.Quantity(runningQty + signedQty);
            runningValue = StockLedgerPrecision.Money(runningValue + signedVal);

            decimal? unitCost = null;
            if (moneyAuthoritative && !isValueOnly && !isInternal && Math.Abs(signedQty) > QuantityTolerance)
            {
                unitCost = StockLedgerPrecision.Money(Math.Abs(signedVal) / Math.Abs(signedQty));
            }
            else if (moneyAuthoritative && isTransfer && list.Any(f => f.BaseQty > 0m))
            {
                var legQty = StockLedgerPrecision.Quantity(list.Where(f => f.Direction > 0).Sum(f => f.BaseQty));
                var legVal = StockLedgerPrecision.Money(list.Where(f => f.Direction > 0).Sum(f => f.CostAmount));
                if (legQty > 0m)
                    unitCost = StockLedgerPrecision.Money(legVal / legQty);
            }

            var (trxCode, trxLabel) = ResolveTransactionType(
                orig.SourceDocumentType,
                orig.HistoryTrxType,
                orig.MovementCode,
                orig.ValuationSource,
                orig.HistoryDoNo,
                orig.HistoryInvNo);

            if (isRepriced)
                trxLabel = $"{trxLabel} · cost revised";
            else if (isFullRollback)
                trxLabel = $"{trxLabel} · reversal";
            else if (isOpening)
                trxLabel = "Opening balance";
            else if (isCutover)
                trxLabel = "Costing method cutover";

            var displayDocNo = ResolveDisplayDocumentNo(orig, trxCode);
            var activeMethod = (resolvedActiveByHistory is not null
                                && orig.InventoryHistoryId is int hId
                                && resolvedActiveByHistory.TryGetValue(hId, out var activeSplits)
                                && activeSplits.Count > 0)
                ? activeSplits[0].CostMethod
                : latest.CostMethod;

            var row = new ItemCostMovementRow(
                grp.GroupKey,
                orig.Id,
                orig.StockPostingId,
                latest.StockPostingId,
                orig.EffectiveAt,
                ConvertUtcToCompanyLocal(orig.PostedAtUtc, companyInfo.TimeZone),
                costRevisedAtLocal,
                trxCode,
                trxLabel,
                orig.MovementCode,
                DescribeMovementCode(orig.MovementCode),
                orig.SourceDocumentType,
                displayDocNo,
                orig.SourceDocumentLine,
                orig.HistoryBatchNo,
                orig.WarehouseCode,
                orig.LotNo,
                activeMethod,
                DescribeCostMethod(activeMethod),
                qtyIn,
                qtyOut,
                signedQty,
                moneyAuthoritative ? signedVal : null,
                unitCost,
                runningQty,
                moneyAuthoritative ? runningValue : null,
                isRepriced,
                isValueOnly,
                isFullRollback,
                isInternal,
                isOpening,
                revisionSummary,
                triggerRef,
                !resolverReliable ? "Balance lineage could not be fully verified." : null,
                resolverReliable && moneyAuthoritative);

            result.Add(grp with
            {
                Row = row,
                BeforeQty = beforeQty,
                BeforeValue = beforeValue,
                AfterQty = runningQty,
                AfterValue = runningValue,
                OriginalAmount = originalAmount,
                RevisedAmount = revisedAmount
            });
        }

        return result;
    }

    #endregion

    #region Method Panel, Explanations & Calculation Model

    private async Task<ItemCostMethodPanel> BuildMethodPanelAsync(
        AppDbContext db,
        string company,
        string branch,
        string itemCode,
        string baseUom,
        string primaryMethod,
        IReadOnlyList<string> methodsSeen,
        DateTime toDate,
        DateTime today,
        decimal closingQty,
        decimal closingValue,
        bool moneyAuthoritative,
        long activeEpochId,
        CompanyContext companyInfo,
        CancellationToken ct)
    {
        var isHistorical = toDate < today;
        var fifoLayers = new List<ItemCostFifoLayerInfo>();
        var currentFifoSafe = false;
        string? fifoNotice = null;
        decimal? openFifoQty = null;
        decimal? openFifoVal = null;

        if (string.Equals(primaryMethod, StockCostMethods.Fifo, StringComparison.OrdinalIgnoreCase)
            || methodsSeen.Contains(StockCostMethods.Fifo, StringComparer.OrdinalIgnoreCase))
        {
            var isSqlServer = db.Database.IsSqlServer();
            var normItem = NormalizeCode(itemCode);
            var normUom = NormalizeCode(baseUom);

            var laterFactsExist = await db.StockValuationFacts.AsNoTracking()
                .Where(f => f.CompanyCode == company
                            && f.BranchCode == branch
                            && f.LedgerEpochId == activeEpochId
                            && f.EffectiveAt >= toDate.AddDays(1)
                            && f.StockPosting!.SealedAtUtc != null
                            && (isSqlServer ? f.ItemCode == itemCode : f.ItemCode.Trim().ToUpper() == normItem))
                .AnyAsync(ct);

            var openQuery = db.StockFifoLayers.AsNoTracking()
                .Where(l => l.CompanyCode == company
                            && l.BranchCode == branch
                            && l.Status == StockFifoLayerStatuses.Open
                            && l.RemainingQty > 0m
                            && l.OriginStockPosting != null
                            && l.OriginStockPosting.SealedAtUtc != null
                            && l.OriginValuationFact != null
                            && l.OriginValuationFact.LedgerEpochId == activeEpochId
                            && (isSqlServer ? l.ItemCode == itemCode : l.ItemCode.Trim().ToUpper() == normItem));

            var rawLayers = await openQuery
                .OrderBy(l => l.ReceiptEffectiveAt)
                .ThenBy(l => l.OriginValuationFactId)
                .ThenBy(l => l.Id)
                .Select(l => new
                {
                    l.Id,
                    l.BaseUom,
                    l.OriginValuationFactId,
                    l.OriginStockPostingId,
                    l.ReceiptEffectiveAt,
                    PostedAtUtc = l.OriginStockPosting!.PostedAtUtc,
                    l.SourceDocumentType,
                    l.SourceDocumentNo,
                    l.SourceDocumentLine,
                    l.WarehouseCode,
                    l.LotNo,
                    l.OriginalQty,
                    l.OriginalValue,
                    l.AccumulatedAdjustment,
                    l.RemainingQty,
                    l.RemainingValue,
                    l.CurrentUnitCost,
                    OriginMovementCode = l.OriginValuationFact!.MovementCode,
                    OriginValuationSource = l.OriginValuationFact!.ValuationSource,
                    OriginSourceDocumentId = l.OriginValuationFact!.SourceDocumentId,
                    OriginHistoryTrxType = l.OriginValuationFact!.InventoryHistory != null ? l.OriginValuationFact!.InventoryHistory.TrxType : null,
                    OriginHistoryBatchNo = l.OriginValuationFact!.InventoryHistory != null ? (int?)l.OriginValuationFact!.InventoryHistory.BatchNo : null,
                    OriginHistoryDoNo = l.OriginValuationFact!.InventoryHistory != null ? l.OriginValuationFact!.InventoryHistory.DoNo : null,
                    OriginHistoryInvNo = l.OriginValuationFact!.InventoryHistory != null ? l.OriginValuationFact!.InventoryHistory.InvNo : null
                })
                .ToListAsync(ct);

            var matchingLayers = rawLayers
                .Where(l => string.Equals(NormalizeCode(l.BaseUom), normUom, StringComparison.OrdinalIgnoreCase))
                .ToArray();

            var sumLayerQty = StockLedgerPrecision.Quantity(matchingLayers.Sum(x => x.RemainingQty));
            var sumLayerVal = StockLedgerPrecision.Money(matchingLayers.Sum(x => x.RemainingValue));

            if (isHistorical || laterFactsExist)
            {
                currentFifoSafe = false;
                fifoNotice = "Today's open FIFO layers describe current stock only and are not historical remaining quantities for the selected past date.";
            }
            else if (moneyAuthoritative
                     && Math.Abs(sumLayerQty - closingQty) <= QuantityTolerance
                     && sumLayerVal == closingValue)
            {
                currentFifoSafe = true;
                openFifoQty = sumLayerQty;
                openFifoVal = sumLayerVal;
                foreach (var layer in matchingLayers)
                {
                    var (trxCode, trxLabel) = ResolveTransactionType(
                        layer.SourceDocumentType,
                        layer.OriginHistoryTrxType,
                        layer.OriginMovementCode,
                        layer.OriginValuationSource,
                        layer.OriginHistoryDoNo,
                        layer.OriginHistoryInvNo);
                    var (route, navLabel) = await ResolveAuthorizedRouteAsync(
                        layer.SourceDocumentType,
                        trxCode,
                        layer.SourceDocumentNo,
                        layer.OriginSourceDocumentId,
                        layer.OriginHistoryBatchNo,
                        ct);
                    var rate = layer.RemainingQty > 0m
                        ? StockLedgerPrecision.Money(layer.RemainingValue / layer.RemainingQty)
                        : layer.CurrentUnitCost;
                    fifoLayers.Add(new ItemCostFifoLayerInfo(
                        layer.Id,
                        layer.OriginValuationFactId,
                        layer.OriginStockPostingId,
                        layer.ReceiptEffectiveAt,
                        ConvertUtcToCompanyLocal(layer.PostedAtUtc, companyInfo.TimeZone),
                        trxCode,
                        trxLabel,
                        layer.SourceDocumentType,
                        layer.SourceDocumentNo,
                        layer.SourceDocumentLine,
                        layer.WarehouseCode,
                        layer.LotNo,
                        layer.OriginalQty,
                        layer.OriginalValue,
                        layer.AccumulatedAdjustment,
                        layer.RemainingQty,
                        layer.RemainingValue,
                        rate,
                        route,
                        navLabel));
                }
            }
            else if (!moneyAuthoritative)
            {
                currentFifoSafe = false;
                fifoNotice = "Current FIFO layer summary is suppressed while the item valuation status needs review.";
            }
            else
            {
                currentFifoSafe = false;
                fifoNotice = $"Current open FIFO layers ({sumLayerQty:N6} {baseUom}, {FormatMoney(sumLayerVal, companyInfo.CurrencySymbol, 2)}) do not match the closing FIFO pool ({closingQty:N6} {baseUom}, {FormatMoney(closingValue, companyInfo.CurrencySymbol, 2)}).";
            }
        }

        ItemCostStandardRevisionInfo? standardInfo = null;
        string? standardNote = null;
        if (string.Equals(primaryMethod, StockCostMethods.Standard, StringComparison.OrdinalIgnoreCase)
            || methodsSeen.Contains(StockCostMethods.Standard, StringComparer.OrdinalIgnoreCase))
        {
            var (rev, note) = await TryResolveStandardRevisionAsync(db, company, branch, itemCode, toDate, moneyAuthoritative, companyInfo, ct);
            standardInfo = rev;
            standardNote = note;
        }

        var narrative = primaryMethod switch
        {
            StockCostMethods.Fifo => isHistorical
                ? "Historical FIFO balances come from sealed facts and snapshots. Select any issue row to inspect its exact historical receipt allocations."
                : "FIFO issues consume the oldest open receipt layers first. Carrying value per unit is the branch pool average; the oldest open layer rate applies only up to that layer's remaining quantity.",
            StockCostMethods.MovingAverage => "Moving weighted average updates after each receipt or value adjustment by dividing total branch pool value by total base quantity.",
            StockCostMethods.Standard => "Standard cost values movements at the approved effective-dated standard revision. Revaluations adjust carrying value separately from approved revision changes.",
            _ => "This item spans multiple costing methods in the selected range. Each movement shows its own recorded method."
        };

        return new ItemCostMethodPanel(
            primaryMethod,
            DescribeCostMethod(primaryMethod),
            isHistorical,
            narrative,
            currentFifoSafe,
            fifoNotice,
            fifoLayers,
            openFifoQty,
            openFifoVal,
            standardInfo,
            standardNote,
            methodsSeen);
    }

    private async Task<ItemCostExplanation> BuildExplanationAsync(
        AppDbContext db,
        AuthContext auth,
        SnapshotBundle data,
        int groupIndex,
        CancellationToken ct)
    {
        var grp = data.AllGroups[groupIndex];
        var row = grp.Row;
        var orig = grp.OriginalFact;
        var companyInfo = data.Company;
        var moneyAllowed = data.MoneyAuthoritative;

        // Build authorized navigation link for business document (never the replay trigger posting).
        var (docRoute, docNavLabel) = await ResolveAuthorizedRouteAsync(
            orig.SourceDocumentType,
            row.TransactionTypeCode,
            row.DocumentNo,
            orig.SourceDocumentId,
            orig.HistoryBatchNo,
            ct);
        var businessRef = new ItemCostSourceReference(
            row.EffectiveAt,
            row.OriginalPostedAtLocal,
            row.TransactionTypeCode,
            row.TransactionTypeLabel,
            row.MovementCode,
            row.SourceDocumentType,
            row.DocumentNo,
            row.DocumentLine,
            row.WarehouseCode,
            row.LotNo,
            docRoute,
            docNavLabel);

        ItemCostSourceReference? triggerDocRef = null;
        if (row.IsRepriced)
        {
            var trigFact = grp.Facts.LastOrDefault(f => f.StockPostingId != orig.StockPostingId);
            if (trigFact is not null)
            {
                var (tCode, tLabel) = ResolveTransactionType(
                    trigFact.PostingSourceDocumentType, null, trigFact.MovementCode, trigFact.ValuationSource, null, null);
                var (tRoute, tNav) = await ResolveAuthorizedRouteAsync(
                    trigFact.PostingSourceDocumentType, tCode, trigFact.PostingSourceDocumentNo, trigFact.PostingSourceDocumentId,
                    int.TryParse(trigFact.PostingSourceDocumentNo, NumberStyles.Integer, CultureInfo.InvariantCulture, out var bNo) ? bNo : null,
                    ct);
                triggerDocRef = new ItemCostSourceReference(
                    trigFact.PostingEffectiveAt,
                    ConvertUtcToCompanyLocal(trigFact.PostedAtUtc, companyInfo.TimeZone),
                    tCode,
                    tLabel,
                    trigFact.MovementCode,
                    trigFact.PostingSourceDocumentType,
                    trigFact.PostingSourceDocumentNo,
                    null,
                    null,
                    null,
                    tRoute,
                    tNav);
            }
        }

        // Load FIFO allocations for this group's facts.
        var factIds = grp.Facts.Select(f => f.Id).ToArray();
        var fifoAllocations = await LoadFifoAllocationsAsync(db, auth.CompanyCode!, auth.BranchCode!, factIds, moneyAllowed, companyInfo, ct);

        // Load Standard revision covering this movement's effective date if applicable.
        ItemCostStandardRevisionInfo? stdRev = null;
        string? stdNote = null;
        if (string.Equals(row.CostMethod, StockCostMethods.Standard, StringComparison.OrdinalIgnoreCase))
        {
            (stdRev, stdNote) = await TryResolveStandardRevisionAsync(
                db, auth.CompanyCode!, auth.BranchCode!, data.Page.Applied.ItemCode, row.EffectiveAt, moneyAllowed, companyInfo, ct);
        }

        // Load related amounts (production/sales variances, purchase cost adjustments) with target-menu authorization.
        var relatedAmounts = await LoadRelatedAmountsAsync(db, auth.CompanyCode!, auth.BranchCode!, data.Page.Applied.ItemCode, grp.Facts, moneyAllowed, ct);

        // Build audit posting history rows.
        var auditRows = new List<ItemCostPostingHistoryRow>(grp.Facts.Count);
        foreach (var f in grp.Facts)
        {
            var (fCode, fLabel) = ResolveTransactionType(
                f.SourceDocumentType, f.HistoryTrxType, f.MovementCode, f.ValuationSource, f.HistoryDoNo, f.HistoryInvNo);
            var action = DescribeValuationAction(f, orig.StockPostingId);
            var sourceDisplay = string.IsNullOrWhiteSpace(f.SourceDocumentLine)
                ? $"{ResolveDisplayDocumentNo(f, fCode)}"
                : $"{ResolveDisplayDocumentNo(f, fCode)} / {f.SourceDocumentLine}";
            string? fTrigger = null;
            if (f.StockPostingId != orig.StockPostingId)
            {
                fTrigger = $"triggered by {FormatPostingTriggerReference(f)}";
            }
            var (fRoute, fNav) = await ResolveAuthorizedRouteAsync(
                f.SourceDocumentType, fCode, ResolveDisplayDocumentNo(f, fCode), f.SourceDocumentId, f.HistoryBatchNo, ct);
            auditRows.Add(new ItemCostPostingHistoryRow(
                f.Id,
                f.StockPostingId,
                f.PostingSequence,
                f.PostingLineNo,
                f.SplitOrdinal,
                f.EffectiveAt,
                ConvertUtcToCompanyLocal(f.PostedAtUtc, companyInfo.TimeZone),
                f.PostedBy,
                f.PostingRole,
                f.DocumentRevision,
                f.ValuationVersion,
                fCode,
                fLabel,
                action,
                f.MovementCode,
                f.ValuationSource,
                f.ValuationStatus,
                sourceDisplay,
                fTrigger,
                StockLedgerPrecision.Quantity(f.Direction * f.BaseQty),
                moneyAllowed ? StockLedgerPrecision.Money(f.Direction * f.CostAmount) : null,
                moneyAllowed ? f.UnitCost : null,
                f.OriginalValuationFactId,
                f.ReversesValuationFactId,
                fRoute,
                fNav));
        }

        // Stock Card operational estimate note when repriced or differing from IvTrxHistory.UnitPrice.
        string? stockCardNote = null;
        if (moneyAllowed && orig.InventoryHistoryId.HasValue && orig.HistoryUnitPrice is decimal histPrice && row.SignedQty < 0m)
        {
            var stockCardEst = StockLedgerPrecision.Money(Math.Abs(row.SignedQty) * histPrice);
            var actualCost = Math.Abs(row.SignedValue ?? 0m);
            if (stockCardEst != actualCost)
            {
                stockCardNote = $"Stock Card keeps its original operational estimate of {FormatMoney(stockCardEst, companyInfo.CurrencySymbol, 2)} ({Math.Abs(row.SignedQty):0.######} × {FormatMoney(histPrice, companyInfo.CurrencySymbol, 2)}), while the authoritative financial ledger issue cost is {FormatMoney(actualCost, companyInfo.CurrencySymbol, 2)}. A valuation difference alone is not a stock quantity error.";
            }
        }

        var beforeAvg = moneyAllowed && Math.Abs(grp.BeforeQty) > QuantityTolerance
            ? StockLedgerPrecision.Money(grp.BeforeValue / grp.BeforeQty)
            : (decimal?)null;
        var afterAvg = moneyAllowed && Math.Abs(grp.AfterQty) > QuantityTolerance
            ? StockLedgerPrecision.Money(grp.AfterValue / grp.AfterQty)
            : (decimal?)null;

        var calc = BuildMovementCalculation(
            data,
            groupIndex,
            grp,
            businessRef,
            fifoAllocations,
            stdRev,
            stdNote,
            relatedAmounts,
            auditRows,
            stockCardNote);

        var shortReason = BuildShortReason(grp, companyInfo, fifoAllocations, stdRev, beforeAvg, afterAvg, moneyAllowed);
        string? whatChanged = null;
        if (row.IsRepriced && moneyAllowed && grp.OriginalAmount is decimal origAmt && grp.RevisedAmount is decimal revAmt)
        {
            var delta = StockLedgerPrecision.Money(revAmt - origAmt);
            var absQty = Math.Abs(row.SignedQty);
            var origRate = absQty > 0m ? StockLedgerPrecision.Money(origAmt / absQty) : 0m;
            var newRate = absQty > 0m ? StockLedgerPrecision.Money(revAmt / absQty) : 0m;
            whatChanged = $"Originally {absQty:0.######} × {FormatMoney(origRate, companyInfo.CurrencySymbol, 2)} = {FormatMoney(origAmt, companyInfo.CurrencySymbol, 2)}. After the earlier entry ({row.TriggerDocumentRef ?? "correction"}), {absQty:0.######} × {FormatMoney(newRate, companyInfo.CurrencySymbol, 2)} = {FormatMoney(revAmt, companyInfo.CurrencySymbol, 2)}. Cost changed by {FormatSignedMoney(delta, companyInfo.CurrencySymbol, 2)} while quantity stayed at {absQty:0.######} {data.Page.Applied.BaseUom}.";
        }

        return new ItemCostExplanation(
            row.GroupKey,
            shortReason,
            whatChanged,
            stockCardNote,
            row,
            businessRef,
            triggerDocRef,
            grp.BeforeQty,
            moneyAllowed ? grp.BeforeValue : null,
            beforeAvg,
            grp.AfterQty,
            moneyAllowed ? grp.AfterValue : null,
            afterAvg,
            fifoAllocations,
            stdRev,
            relatedAmounts,
            auditRows,
            calc,
            data.DataStamp);
    }

    private ItemCostCalculationModel BuildMovementCalculation(
        SnapshotBundle data,
        int groupIndex,
        MovementGroupInternal grp,
        ItemCostSourceReference businessRef,
        IReadOnlyList<ItemCostFifoAllocationRow> fifoAllocations,
        ItemCostStandardRevisionInfo? stdRev,
        string? stdNote,
        IReadOnlyList<ItemCostRelatedAmountRow> relatedAmounts,
        IReadOnlyList<ItemCostPostingHistoryRow> auditRows,
        string? stockCardNote)
    {
        var row = grp.Row;
        var applied = data.Page.Applied;
        var sym = data.Company.CurrencySymbol;
        var uom = applied.BaseUom;
        var moneyAllowed = data.MoneyAuthoritative;
        var steps = new List<ItemCostCalculationStep>();
        var order = 1;

        var postedSigned = moneyAllowed ? StockLedgerPrecision.Money(row.SignedValue ?? 0m) : (decimal?)null;
        var postedMag = postedSigned is decimal ps ? Math.Abs(ps) : (decimal?)null;
        decimal? calculatedMag = null;
        string checkStatus = ItemCostCalculationCheckStatuses.PostedAmountOnly;
        string checkLabel = "Posted amount only";
        string? checkReason = null;
        decimal? diffAmount = null;
        var requiredDecimals = 2;

        if (!moneyAllowed)
        {
            checkStatus = ItemCostCalculationCheckStatuses.NeedsReview;
            checkLabel = "Needs review";
            checkReason = data.Page.Summary.StatusReason ?? "Valuation is unresolved; monetary arithmetic is withheld.";
        }
        else if (row.IsInternalTransferOrCutover)
        {
            var legOut = StockLedgerPrecision.Money(grp.Facts.Where(f => f.Direction < 0).Sum(f => f.CostAmount));
            var legIn = StockLedgerPrecision.Money(grp.Facts.Where(f => f.Direction > 0).Sum(f => f.CostAmount));
            steps.Add(new ItemCostCalculationStep(order++, "STEP", "Outbound leg", $"-{FormatMoney(legOut, sym, 6)}", null, uom, null, -legOut, 2, false, businessRef, null));
            steps.Add(new ItemCostCalculationStep(order++, "STEP", "Inbound leg", $"+{FormatMoney(legIn, sym, 6)}", null, uom, null, legIn, 2, false, businessRef, null));
            calculatedMag = Math.Abs(StockLedgerPrecision.Money(legIn - legOut));
            diffAmount = StockLedgerPrecision.Money(calculatedMag.Value - postedMag!.Value);
            checkStatus = diffAmount == 0m ? ItemCostCalculationCheckStatuses.MatchesPostedAmount : ItemCostCalculationCheckStatuses.NeedsReview;
            checkLabel = diffAmount == 0m ? "Matches posted amount" : "Needs review";
            checkReason = diffAmount == 0m ? "Both internal legs are equal and net to zero." : "Internal legs do not net to zero.";
        }
        else if (row.IsValueOnly)
        {
            if (string.Equals(row.CostMethod, StockCostMethods.Standard, StringComparison.OrdinalIgnoreCase)
                && stdRev?.TotalStandardCost is decimal approvedStd
                && (row.MovementCode.Contains("STANDARD_REVALUE", StringComparison.OrdinalIgnoreCase)))
            {
                var target = StockLedgerPrecision.Money(grp.BeforeQty * approvedStd);
                var expectedDelta = StockLedgerPrecision.Money(target - grp.BeforeValue);
                steps.Add(new ItemCostCalculationStep(order++, "STEP", "Approved target value", $"{grp.BeforeQty:0.######} {uom} × {FormatMoney(approvedStd, sym, 6)}", grp.BeforeQty, uom, approvedStd, target, 2, false, null, null));
                steps.Add(new ItemCostCalculationStep(order++, "STEP", "Less value before revaluation", $"{FormatMoney(target, sym, 6)} − {FormatMoney(grp.BeforeValue, sym, 6)}", null, uom, null, expectedDelta, 2, true, null, null));
                calculatedMag = Math.Abs(expectedDelta);
                diffAmount = StockLedgerPrecision.Money(expectedDelta - postedSigned!.Value);
                checkStatus = diffAmount == 0m ? ItemCostCalculationCheckStatuses.MatchesPostedAmount : ItemCostCalculationCheckStatuses.NeedsReview;
                checkLabel = diffAmount == 0m ? "Matches posted amount" : "Needs review";
                checkReason = diffAmount == 0m ? null : $"Expected revaluation {FormatSignedMoney(expectedDelta, sym, 6)} differs from posted {FormatSignedMoney(postedSigned.Value, sym, 6)}.";
            }
            else
            {
                steps.Add(new ItemCostCalculationStep(order++, "STEP", "Value-only adjustment", $"Quantity unchanged at {grp.AfterQty:0.######} {uom}; inventory value changed by {FormatSignedMoney(postedSigned!.Value, sym, 6)}", 0m, uom, null, postedSigned.Value, 2, true, businessRef, null));
                checkStatus = ItemCostCalculationCheckStatuses.PostedAmountOnly;
                checkLabel = "Posted amount only";
                checkReason = "Value-only adjustment is recorded directly from its posted valuation basis; no unit rate is invented.";
            }
        }
        else if (string.Equals(row.CostMethod, StockCostMethods.Fifo, StringComparison.OrdinalIgnoreCase) && row.SignedQty < 0m)
        {
            var activeAllocs = fifoAllocations.Where(a => !a.IsReversal).ToArray();
            if (activeAllocs.Length == 0)
            {
                steps.Add(new ItemCostCalculationStep(order++, "STEP", "Allocation unavailable", $"No active FIFO layer consumption splits were found for {Math.Abs(row.SignedQty):0.######} {uom}.", Math.Abs(row.SignedQty), uom, null, postedMag, 2, true, businessRef, null));
                checkStatus = ItemCostCalculationCheckStatuses.PostedAmountOnly;
                checkLabel = "Posted amount only";
                checkReason = "Allocation unavailable: historical FIFO layer splits could not be resolved.";
            }
            else
            {
                var splitSum = 0m;
                var independentSum = 0m;
                var allIndependent = true;
                foreach (var alloc in activeAllocs)
                {
                    var allocAmt = alloc.AllocatedAmount ?? 0m;
                    splitSum = StockLedgerPrecision.Money(splitSum + allocAmt);

                    string expr;
                    if (!alloc.IsDerivedRate && alloc.UnitRate is decimal rate)
                    {
                        var expectedLine = alloc.IsFullLayerDepletion && alloc.PriorRemainingValue is decimal prv
                            ? prv
                            : StockLedgerPrecision.Money(alloc.QuantityTaken * rate);
                        independentSum = StockLedgerPrecision.Money(independentSum + expectedLine);
                        expr = alloc.IsFullLayerDepletion
                            ? $"{alloc.QuantityTaken:0.######} {uom} (full remaining layer) = {FormatMoney(allocAmt, sym, 6)}"
                            : $"{alloc.QuantityTaken:0.######} {uom} × {FormatMoney(rate, sym, 6)}";
                    }
                    else
                    {
                        allIndependent = false;
                        expr = $"{alloc.QuantityTaken:0.######} {uom} (posted split; derived rate {FormatMoney(alloc.UnitRate ?? 0m, sym, 6)})";
                    }

                    var srcRef = new ItemCostSourceReference(
                        alloc.ReceiptEffectiveAt,
                        alloc.ReceiptPostedAtLocal,
                        alloc.TransactionTypeCode,
                        alloc.TransactionTypeLabel,
                        "FIFO_LAYER",
                        alloc.TransactionTypeCode,
                        alloc.SourceDocumentNo,
                        alloc.SourceDocumentLine,
                        null,
                        null,
                        alloc.NavigationRoute,
                        alloc.NavigationLabel);
                    steps.Add(new ItemCostCalculationStep(
                        order++,
                        "FIFO_SPLIT",
                        $"From {alloc.SourceDocumentNo}{(string.IsNullOrWhiteSpace(alloc.SourceDocumentLine) ? "" : $" / {alloc.SourceDocumentLine}")}",
                        expr,
                        alloc.QuantityTaken,
                        uom,
                        alloc.UnitRate,
                        allocAmt,
                        NeedsSixDecimals(allocAmt) ? 6 : 2,
                        false,
                        srcRef,
                        null));
                }

                var absQty = Math.Abs(row.SignedQty);
                var effRate = absQty > 0m ? StockLedgerPrecision.Money(splitSum / absQty) : 0m;
                steps.Add(new ItemCostCalculationStep(
                    order++,
                    "TOTAL",
                    "Total FIFO issue cost",
                    $"{string.Join(" + ", activeAllocs.Select(a => FormatMoney(a.AllocatedAmount ?? 0m, sym, NeedsSixDecimals(a.AllocatedAmount ?? 0m) ? 6 : 2)))} (effective {FormatMoney(effRate, sym, 6)}/{uom})",
                    absQty,
                    uom,
                    effRate,
                    splitSum,
                    NeedsSixDecimals(splitSum) ? 6 : 2,
                    true,
                    null,
                    null));

                calculatedMag = allIndependent ? independentSum : splitSum;
                diffAmount = StockLedgerPrecision.Money(calculatedMag.Value - postedMag!.Value);
                if (diffAmount != 0m)
                {
                    checkStatus = ItemCostCalculationCheckStatuses.NeedsReview;
                    checkLabel = "Needs review";
                    checkReason = $"Calculated FIFO allocation ({FormatMoney(calculatedMag.Value, sym, 6)}) differs from posted amount ({FormatMoney(postedMag.Value, sym, 6)}) by {FormatSignedMoney(diffAmount.Value, sym, 6)}.";
                }
                else if (allIndependent)
                {
                    checkStatus = ItemCostCalculationCheckStatuses.MatchesPostedAmount;
                    checkLabel = "Matches posted amount";
                }
                else
                {
                    checkStatus = ItemCostCalculationCheckStatuses.PostedAmountOnly;
                    checkLabel = "Posted amount only";
                    checkReason = "Verified split sum equals posted amount, but prior layer remaining balances were incomplete for independent rate recalculation.";
                }
            }
        }
        else if (string.Equals(row.CostMethod, StockCostMethods.MovingAverage, StringComparison.OrdinalIgnoreCase))
        {
            // Include opening + intervening contributors up to this event for full transparency.
            if (Math.Abs(data.OpeningQty) > QuantityTolerance || data.OpeningValue != 0m)
            {
                steps.Add(new ItemCostCalculationStep(
                    order++,
                    "OPENING",
                    $"Opening balance before {applied.FromDate:dd/MM/yyyy}",
                    $"{data.OpeningQty:0.######} {uom} = {FormatMoney(data.OpeningValue, sym, 2)}",
                    data.OpeningQty,
                    uom,
                    Math.Abs(data.OpeningQty) > QuantityTolerance ? StockLedgerPrecision.Money(data.OpeningValue / data.OpeningQty) : null,
                    data.OpeningValue,
                    2,
                    false,
                    null,
                    null));
            }

            // Show compact subtotal for long prior histories (> 8 prior groups), or list all prior groups directly.
            const int inlineContributorLimit = 8;
            if (groupIndex > inlineContributorLimit)
            {
                var priorCount = groupIndex - 4;
                var subtotalGroup = data.AllGroups[priorCount - 1];
                steps.Add(new ItemCostCalculationStep(
                    order++,
                    "SUBTOTAL",
                    $"Prior {priorCount} movements subtotal",
                    $"Carried to {subtotalGroup.AfterQty:0.######} {uom} worth {FormatMoney(subtotalGroup.AfterValue, sym, 2)}",
                    subtotalGroup.AfterQty,
                    uom,
                    Math.Abs(subtotalGroup.AfterQty) > QuantityTolerance ? StockLedgerPrecision.Money(subtotalGroup.AfterValue / subtotalGroup.AfterQty) : null,
                    subtotalGroup.AfterValue,
                    2,
                    false,
                    null,
                    null));
                for (var i = priorCount; i < groupIndex; i++)
                {
                    steps.Add(BuildContributorStep(order++, data.AllGroups[i], sym, uom));
                }
            }
            else
            {
                for (var i = 0; i < groupIndex; i++)
                {
                    steps.Add(BuildContributorStep(order++, data.AllGroups[i], sym, uom));
                }
            }

            if (row.SignedQty < 0m)
            {
                var absQty = Math.Abs(row.SignedQty);
                var avgBefore = Math.Abs(grp.BeforeQty) > QuantityTolerance
                    ? StockLedgerPrecision.Money(grp.BeforeValue / grp.BeforeQty)
                    : 0m;
                steps.Add(new ItemCostCalculationStep(
                    order++,
                    "AVERAGE",
                    $"Average immediately before {row.DocumentNo}",
                    Math.Abs(grp.BeforeQty) > QuantityTolerance
                        ? $"{FormatMoney(grp.BeforeValue, sym, 2)} ÷ {grp.BeforeQty:0.######} {uom}"
                        : "Zero stock before issue",
                    grp.BeforeQty,
                    uom,
                    avgBefore,
                    avgBefore,
                    NeedsSixDecimals(avgBefore) ? 6 : 2,
                    false,
                    null,
                    null));

                var isFinalDepletion = Math.Abs(grp.AfterQty) <= QuantityTolerance && Math.Abs(grp.BeforeQty - absQty) <= QuantityTolerance;
                calculatedMag = isFinalDepletion
                    ? grp.BeforeValue
                    : StockLedgerPrecision.Money(absQty * avgBefore);

                steps.Add(new ItemCostCalculationStep(
                    order++,
                    "TOTAL",
                    isFinalDepletion ? "Final depletion takes full remaining pool" : $"Issue cost ({row.DocumentNo})",
                    isFinalDepletion
                        ? $"Remaining pool {FormatMoney(grp.BeforeValue, sym, 6)} for final {absQty:0.######} {uom}"
                        : $"{absQty:0.######} {uom} × {FormatMoney(avgBefore, sym, 6)}",
                    absQty,
                    uom,
                    avgBefore,
                    calculatedMag.Value,
                    NeedsSixDecimals(calculatedMag.Value) ? 6 : 2,
                    true,
                    businessRef,
                    null));

                diffAmount = StockLedgerPrecision.Money(calculatedMag.Value - postedMag!.Value);
                if (diffAmount == 0m && Math.Abs(grp.BeforeQty) > QuantityTolerance)
                {
                    checkStatus = ItemCostCalculationCheckStatuses.MatchesPostedAmount;
                    checkLabel = "Matches posted amount";
                }
                else
                {
                    checkStatus = ItemCostCalculationCheckStatuses.NeedsReview;
                    checkLabel = "Needs review";
                    checkReason = $"Calculated WAC issue ({FormatMoney(calculatedMag.Value, sym, 6)}) differs from posted ({FormatMoney(postedMag.Value, sym, 6)}) by {FormatSignedMoney(diffAmount.Value, sym, 6)}.";
                }
            }
            else
            {
                // WAC receipt or return
                var receiptRate = row.UnitCost ?? 0m;
                steps.Add(new ItemCostCalculationStep(
                    order++,
                    "RECEIPT",
                    $"Posted receipt ({row.DocumentNo})",
                    $"{row.SignedQty:0.######} {uom} × {FormatMoney(receiptRate, sym, 6)}",
                    row.SignedQty,
                    uom,
                    receiptRate,
                    postedMag!.Value,
                    NeedsSixDecimals(postedMag.Value) ? 6 : 2,
                    true,
                    businessRef,
                    null));
                if (Math.Abs(grp.AfterQty) > QuantityTolerance)
                {
                    var newAvg = StockLedgerPrecision.Money(grp.AfterValue / grp.AfterQty);
                    steps.Add(new ItemCostCalculationStep(
                        order++,
                        "AVERAGE",
                        "Resulting moving average",
                        $"{FormatMoney(grp.AfterValue, sym, 2)} ÷ {grp.AfterQty:0.######} {uom}",
                        grp.AfterQty,
                        uom,
                        newAvg,
                        newAvg,
                        NeedsSixDecimals(newAvg) ? 6 : 2,
                        false,
                        null,
                        null));
                }
                checkStatus = ItemCostCalculationCheckStatuses.PostedAmountOnly;
                checkLabel = "Posted amount only";
                checkReason = "Receipt value comes directly from the posted source document basis.";
            }
        }
        else if (string.Equals(row.CostMethod, StockCostMethods.Standard, StringComparison.OrdinalIgnoreCase))
        {
            if (stdRev is not null && stdRev.TotalStandardCost is decimal approvedStd)
            {
                steps.Add(new ItemCostCalculationStep(
                    order++,
                    "STANDARD_COMPONENTS",
                    $"Approved standard revision {stdRev.RevisionNumber}",
                    $"Material {stdRev.MaterialCost:0.######} + Labour {stdRev.LabourCost:0.######} + Machine {stdRev.MachineCost:0.######} + Overhead {stdRev.OverheadCost:0.######} + Subcontract {stdRev.SubcontractCost:0.######}",
                    1m,
                    uom,
                    approvedStd,
                    approvedStd,
                    NeedsSixDecimals(approvedStd) ? 6 : 2,
                    false,
                    null,
                    null));

                var absQty = Math.Abs(row.SignedQty);
                var baseCalc = StockLedgerPrecision.Money(absQty * approvedStd);
                var isFinalDepletion = row.SignedQty < 0m && Math.Abs(grp.AfterQty) <= QuantityTolerance && Math.Abs(grp.BeforeQty - absQty) <= QuantityTolerance;
                var residual = isFinalDepletion ? StockLedgerPrecision.Money(grp.BeforeValue - baseCalc) : 0m;

                if (isFinalDepletion && residual != 0m && Math.Abs(residual) <= 0.01m && StockLedgerPrecision.Money(baseCalc + residual) == postedMag!.Value)
                {
                    steps.Add(new ItemCostCalculationStep(
                        order++,
                        "STEP",
                        "Base standard calculation",
                        $"{absQty:0.######} {uom} × {FormatMoney(approvedStd, sym, 6)}",
                        absQty,
                        uom,
                        approvedStd,
                        baseCalc,
                        6,
                        false,
                        null,
                        null));
                    steps.Add(new ItemCostCalculationStep(
                        order++,
                        "ROUNDING",
                        "Proven final-depletion rounding remainder",
                        $"{FormatMoney(baseCalc, sym, 6)} + {FormatSignedMoney(residual, sym, 6)}",
                        null,
                        uom,
                        null,
                        StockLedgerPrecision.Money(baseCalc + residual),
                        6,
                        true,
                        businessRef,
                        null));
                    calculatedMag = StockLedgerPrecision.Money(baseCalc + residual);
                    requiredDecimals = 6;
                }
                else
                {
                    steps.Add(new ItemCostCalculationStep(
                        order++,
                        "TOTAL",
                        row.SignedQty < 0m ? $"Standard issue ({row.DocumentNo})" : $"Standard receipt ({row.DocumentNo})",
                        $"{absQty:0.######} {uom} × {FormatMoney(approvedStd, sym, 6)}",
                        absQty,
                        uom,
                        approvedStd,
                        baseCalc,
                        NeedsSixDecimals(baseCalc) ? 6 : 2,
                        true,
                        businessRef,
                        null));
                    calculatedMag = baseCalc;
                }

                diffAmount = StockLedgerPrecision.Money(calculatedMag.Value - postedMag!.Value);
                checkStatus = diffAmount == 0m ? ItemCostCalculationCheckStatuses.MatchesPostedAmount : ItemCostCalculationCheckStatuses.NeedsReview;
                checkLabel = diffAmount == 0m ? "Matches posted amount" : "Needs review";
                if (diffAmount != 0m)
                    checkReason = $"Approved standard calculation ({FormatMoney(calculatedMag.Value, sym, 6)}) differs from posted ({FormatMoney(postedMag.Value, sym, 6)}) by {FormatSignedMoney(diffAmount.Value, sym, 6)}.";
            }
            else
            {
                steps.Add(new ItemCostCalculationStep(
                    order++,
                    "STEP",
                    "Posted standard amount",
                    stdNote ?? "No single approved standard revision covers this movement date.",
                    Math.Abs(row.SignedQty),
                    uom,
                    row.UnitCost,
                    postedMag,
                    2,
                    true,
                    businessRef,
                    null));
                checkStatus = ItemCostCalculationCheckStatuses.PostedAmountOnly;
                checkLabel = "Posted amount only";
                checkReason = stdNote ?? "Approved standard revision is unavailable for independent verification.";
            }
        }
        else
        {
            // FIFO receipt or other non-issue event
            steps.Add(new ItemCostCalculationStep(
                order++,
                "RECEIPT",
                $"Posted {row.TransactionTypeLabel}",
                $"{Math.Abs(row.SignedQty):0.######} {uom} × {FormatMoney(row.UnitCost ?? 0m, sym, 6)}",
                Math.Abs(row.SignedQty),
                uom,
                row.UnitCost,
                postedMag,
                NeedsSixDecimals(postedMag ?? 0m) ? 6 : 2,
                true,
                businessRef,
                null));
            checkStatus = ItemCostCalculationCheckStatuses.PostedAmountOnly;
            checkLabel = "Posted amount only";
            checkReason = "Receipt value comes directly from the posted source document basis.";
        }

        // Add FX/source conversion note if proven on original fact.
        if (moneyAllowed && grp.OriginalFact.TransactionCurrency is string txCurr
            && !string.Equals(txCurr, data.Company.CurrencyCode, StringComparison.OrdinalIgnoreCase)
            && grp.OriginalFact.TransactionCostAmount is decimal txAmt
            && grp.OriginalFact.ExchangeRate is decimal fxRate)
        {
            steps.Add(new ItemCostCalculationStep(
                order++,
                "FX",
                "Recorded currency conversion",
                $"{txCurr} {txAmt:N2} × FX {fxRate:0.########} = {data.Company.CurrencyCode} {grp.OriginalFact.BaseCostAmount:N2}",
                null,
                txCurr,
                fxRate,
                grp.OriginalFact.BaseCostAmount,
                2,
                false,
                null,
                null));
        }

        // Append remaining balance step.
        if (moneyAllowed)
        {
            steps.Add(new ItemCostCalculationStep(
                order++,
                "BALANCE",
                "Remaining stock after movement",
                $"{grp.BeforeQty:0.######} {FormatSignedQty(row.SignedQty)} = {grp.AfterQty:0.######} {uom} · {FormatMoney(grp.BeforeValue, sym, 2)} {FormatSignedMoney(postedSigned!.Value, sym, 2)}",
                grp.AfterQty,
                uom,
                Math.Abs(grp.AfterQty) > QuantityTolerance ? StockLedgerPrecision.Money(grp.AfterValue / grp.AfterQty) : null,
                grp.AfterValue,
                NeedsSixDecimals(grp.AfterValue) ? 6 : 2,
                false,
                null,
                null));
        }

        if (moneyAllowed && ((diffAmount is decimal d && d != 0m && Math.Abs(d) < 0.01m)
                             || (postedMag is decimal pm && pm > 0m && pm < 0.01m)))
        {
            requiredDecimals = 6;
        }

        var title = $"Cost calculation · {applied.ItemCode} · {row.TransactionTypeLabel} · {row.DocumentNo}{(string.IsNullOrWhiteSpace(row.DocumentLine) ? "" : $", line {row.DocumentLine}")} · {applied.BranchCode} · {uom} · {data.Company.CurrencyCode}";
        var headline = !moneyAllowed
            ? "Financial amount withheld pending review"
            : row.SignedQty < 0m
                ? $"Issue cost {FormatMoney(postedMag!.Value, sym, requiredDecimals)}"
                : row.SignedQty > 0m
                    ? $"Receipt value {FormatMoney(postedMag!.Value, sym, requiredDecimals)}"
                    : $"Value adjustment {FormatSignedMoney(postedSigned!.Value, sym, requiredDecimals)}";
        var subtext = !moneyAllowed
            ? (data.Page.Summary.StatusReason ?? "Valuation requires review.")
            : postedSigned < 0m
                ? $"Inventory decreased by {FormatMoney(postedMag!.Value, sym, requiredDecimals)} · {row.CostMethodLabel}"
                : postedSigned > 0m
                    ? $"Inventory increased by {FormatMoney(postedMag!.Value, sym, requiredDecimals)} · {row.CostMethodLabel}"
                    : $"No net branch inventory value change · {row.CostMethodLabel}";

        string? whatChanged = null;
        if (row.IsRepriced && moneyAllowed && grp.OriginalAmount is decimal oAmt && grp.RevisedAmount is decimal rAmt)
        {
            var delta = StockLedgerPrecision.Money(rAmt - oAmt);
            whatChanged = $"Originally {FormatMoney(oAmt, sym, 2)}; revised to {FormatMoney(rAmt, sym, 2)} ({FormatSignedMoney(delta, sym, 2)}). Quantity stayed at {Math.Abs(row.SignedQty):0.######} {uom}.";
        }

        return new ItemCostCalculationModel(
            "MOVEMENT",
            title,
            $"Effective {row.EffectiveAt:dd/MM/yyyy HH:mm:ss} · Posted {(row.OriginalPostedAtLocal?.ToString("dd/MM/yyyy HH:mm:ss") ?? "Unavailable")}{(row.CostRevisedAtLocal.HasValue ? $" · Cost revised {row.CostRevisedAtLocal.Value:dd/MM/yyyy HH:mm:ss}" : "")} · {data.Company.TimeZoneLabel}",
            headline,
            subtext,
            row.CostMethod,
            row.CostMethodLabel,
            data.Company.CurrencyCode,
            sym,
            uom,
            data.Company.TimeZoneLabel,
            row.EffectiveAt,
            row.OriginalPostedAtLocal,
            row.CostRevisedAtLocal,
            checkStatus,
            checkLabel,
            checkReason,
            calculatedMag,
            postedMag,
            diffAmount,
            requiredDecimals,
            grp.BeforeQty,
            moneyAllowed ? grp.BeforeValue : null,
            row.SignedQty,
            postedSigned,
            grp.AfterQty,
            moneyAllowed ? grp.AfterValue : null,
            steps,
            fifoAllocations,
            auditRows,
            whatChanged,
            stdRev,
            relatedAmounts,
            stockCardNote,
            data.DataStamp);
    }

    private ItemCostCalculationModel BuildClosingCalculation(SnapshotBundle data)
    {
        var applied = data.Page.Applied;
        var summary = data.Page.Summary;
        var sym = data.Company.CurrencySymbol;
        var uom = applied.BaseUom;
        var moneyAllowed = data.MoneyAuthoritative;
        var steps = new List<ItemCostCalculationStep>();
        var order = 1;

        steps.Add(new ItemCostCalculationStep(
            order++,
            "OPENING",
            $"Opening balance before {applied.FromDate:dd/MM/yyyy}",
            moneyAllowed
                ? $"{summary.OpeningQty:0.######} {uom} · {FormatMoney(data.OpeningValue, sym, 2)}"
                : $"{summary.OpeningQty:0.######} {uom}",
            summary.OpeningQty,
            uom,
            moneyAllowed && Math.Abs(summary.OpeningQty) > QuantityTolerance ? StockLedgerPrecision.Money(data.OpeningValue / summary.OpeningQty) : null,
            moneyAllowed ? data.OpeningValue : null,
            2,
            false,
            null,
            null));

        foreach (var grp in data.AllGroups)
        {
            steps.Add(BuildContributorStep(order++, grp, sym, uom, includeDrilldown: true, moneyAllowed: moneyAllowed));
        }

        var closingVal = moneyAllowed ? data.ClosingValue : (decimal?)null;
        var expectedClosingVal = moneyAllowed ? StockLedgerPrecision.Money(data.OpeningValue + data.AllGroups.Sum(g => g.Row.SignedValue ?? 0m)) : (decimal?)null;
        var diff = moneyAllowed && closingVal.HasValue && expectedClosingVal.HasValue
            ? StockLedgerPrecision.Money(expectedClosingVal.Value - closingVal.Value)
            : (decimal?)null;

        steps.Add(new ItemCostCalculationStep(
            order++,
            "TOTAL",
            $"Closing balance as of {applied.ToDate:dd/MM/yyyy}",
            moneyAllowed
                ? $"{summary.ClosingQty:0.######} {uom} · {FormatMoney(closingVal!.Value, sym, 2)}"
                : $"{summary.ClosingQty:0.######} {uom}",
            summary.ClosingQty,
            uom,
            summary.CarryingUnitCost,
            closingVal,
            2,
            true,
            null,
            null));

        if (moneyAllowed && summary.CarryingUnitCost is decimal carry)
        {
            steps.Add(new ItemCostCalculationStep(
                order++,
                "RATE",
                "Closing carrying rate",
                $"{FormatMoney(closingVal!.Value, sym, 6)} ÷ {summary.ClosingQty:0.######} {uom}",
                summary.ClosingQty,
                uom,
                carry,
                carry,
                NeedsSixDecimals(carry) ? 6 : 2,
                false,
                null,
                null));
        }

        if (moneyAllowed && summary.MethodSpecificRate is decimal mRate && !string.IsNullOrWhiteSpace(summary.MethodSpecificRateLabel))
        {
            steps.Add(new ItemCostCalculationStep(
                order++,
                "METHOD_RATE",
                summary.MethodSpecificRateLabel,
                $"Separate from closing carrying rate: {FormatMoney(mRate, sym, 6)}/{uom}",
                null,
                uom,
                mRate,
                mRate,
                NeedsSixDecimals(mRate) ? 6 : 2,
                false,
                null,
                null));
        }

        var checkStatus = !moneyAllowed
            ? ItemCostCalculationCheckStatuses.NeedsReview
            : diff == 0m ? ItemCostCalculationCheckStatuses.MatchesPostedAmount : ItemCostCalculationCheckStatuses.NeedsReview;

        return new ItemCostCalculationModel(
            "CLOSING",
            $"Closing balance calculation · {applied.ItemCode} · {applied.BranchCode} · {applied.ToDate:dd/MM/yyyy}",
            $"{applied.FromDate:dd/MM/yyyy} to {applied.ToDate:dd/MM/yyyy} · {summary.PrimaryCostMethodLabel} · {data.Company.TimeZoneLabel}",
            moneyAllowed ? $"Closing value {FormatMoney(closingVal!.Value, sym, 2)}" : "Closing financial value withheld",
            $"{summary.ClosingQty:0.######} {uom} on hand · {summary.PeriodStatusLabel}",
            summary.PrimaryCostMethod,
            summary.PrimaryCostMethodLabel,
            summary.CurrencyCode,
            sym,
            uom,
            data.Company.TimeZoneLabel,
            applied.ToDate,
            null,
            null,
            checkStatus,
            checkStatus == ItemCostCalculationCheckStatuses.MatchesPostedAmount ? "Matches posted amount" : "Needs review",
            moneyAllowed ? null : summary.StatusReason,
            expectedClosingVal,
            closingVal,
            diff,
            2,
            summary.OpeningQty,
            summary.OpeningValue,
            summary.NetMovementQty,
            summary.NetMovementValue,
            summary.ClosingQty,
            summary.ClosingValue,
            steps,
            [],
            [],
            null,
            data.Page.MethodPanel.ApprovedStandardAsOf,
            [],
            null,
            data.DataStamp);
    }

    private static ItemCostCalculationStep BuildContributorStep(
        int order,
        MovementGroupInternal grp,
        string sym,
        string uom,
        bool includeDrilldown = false,
        bool moneyAllowed = true)
    {
        var r = grp.Row;
        var src = new ItemCostSourceReference(
            r.EffectiveAt,
            r.OriginalPostedAtLocal,
            r.TransactionTypeCode,
            r.TransactionTypeLabel,
            r.MovementCode,
            r.SourceDocumentType,
            r.DocumentNo,
            r.DocumentLine,
            r.WarehouseCode,
            r.LotNo,
            null,
            null);
        var valText = moneyAllowed && r.SignedValue is decimal sv
            ? FormatSignedMoney(sv, sym, NeedsSixDecimals(sv) ? 6 : 2)
            : "—";
        var expr = r.UnitCost is decimal uc && !r.IsValueOnly
            ? $"{Math.Abs(r.SignedQty):0.######} {uom} × {FormatMoney(uc, sym, NeedsSixDecimals(uc) ? 6 : 2)}"
            : $"{FormatSignedQty(r.SignedQty)} {uom} · {valText}";
        return new ItemCostCalculationStep(
            order,
            "CONTRIBUTOR",
            $"{r.TransactionTypeLabel} · {r.DocumentNo}",
            expr,
            r.SignedQty,
            uom,
            r.UnitCost,
            moneyAllowed ? r.SignedValue : null,
            moneyAllowed && r.SignedValue is decimal sv2 && NeedsSixDecimals(sv2) ? 6 : 2,
            false,
            src,
            includeDrilldown ? r.GroupKey : null);
    }

    private async Task<IReadOnlyList<ItemCostFifoAllocationRow>> LoadFifoAllocationsAsync(
        AppDbContext db,
        string company,
        string branch,
        long[] factIds,
        bool moneyAllowed,
        CompanyContext companyInfo,
        CancellationToken ct)
    {
        if (factIds.Length == 0)
            return [];

        var consumptions = await db.StockFifoLayerConsumptions.AsNoTracking()
            .Where(c => c.CompanyCode == company
                        && c.BranchCode == branch
                        && factIds.Contains(c.IssueValuationFactId))
            .Select(c => new
            {
                c.Id,
                c.IssueValuationFactId,
                c.FifoLayerId,
                c.ConsumedQty,
                c.ConsumedValue,
                c.SplitOrdinal,
                c.ReversesConsumptionId,
                LayerOriginFactId = c.FifoLayer!.OriginValuationFactId,
                LayerReceiptEffectiveAt = c.FifoLayer!.ReceiptEffectiveAt,
                LayerPostedAtUtc = c.FifoLayer!.OriginStockPosting != null ? (DateTime?)c.FifoLayer!.OriginStockPosting.PostedAtUtc : null,
                LayerSourceDocType = c.FifoLayer!.SourceDocumentType,
                LayerSourceDocNo = c.FifoLayer!.SourceDocumentNo,
                LayerSourceDocLine = c.FifoLayer!.SourceDocumentLine,
                LayerOriginalQty = c.FifoLayer!.OriginalQty,
                LayerOriginalValue = c.FifoLayer!.OriginalValue,
                LayerAccumAdj = c.FifoLayer!.AccumulatedAdjustment,
                OriginMovementCode = c.FifoLayer!.OriginValuationFact != null ? c.FifoLayer!.OriginValuationFact.MovementCode : string.Empty,
                OriginValuationSource = c.FifoLayer!.OriginValuationFact != null ? c.FifoLayer!.OriginValuationFact.ValuationSource : string.Empty,
                OriginSourceDocId = c.FifoLayer!.OriginValuationFact != null ? c.FifoLayer!.OriginValuationFact.SourceDocumentId : string.Empty,
                OriginHistoryTrxType = c.FifoLayer!.OriginValuationFact != null && c.FifoLayer!.OriginValuationFact.InventoryHistory != null
                    ? c.FifoLayer!.OriginValuationFact.InventoryHistory.TrxType : null,
                OriginHistoryBatchNo = c.FifoLayer!.OriginValuationFact != null && c.FifoLayer!.OriginValuationFact.InventoryHistory != null
                    ? (int?)c.FifoLayer!.OriginValuationFact.InventoryHistory.BatchNo : null
            })
            .OrderBy(c => c.SplitOrdinal)
            .ThenBy(c => c.Id)
            .ToListAsync(ct);

        if (consumptions.Count == 0)
            return [];

        // Find any reversal children pointing to these consumptions (even from a later correction fact).
        var consumptionIds = consumptions.Select(c => c.Id).ToArray();
        var reversedByIds = (await db.StockFifoLayerConsumptions.AsNoTracking()
                .Where(c => c.CompanyCode == company
                            && c.BranchCode == branch
                            && c.ReversesConsumptionId.HasValue
                            && consumptionIds.Contains(c.ReversesConsumptionId.Value))
                .Select(c => c.ReversesConsumptionId!.Value)
                .ToArrayAsync(ct))
            .ToHashSet();

        var result = new List<ItemCostFifoAllocationRow>(consumptions.Count);
        foreach (var c in consumptions)
        {
            var isRev = c.ReversesConsumptionId.HasValue || reversedByIds.Contains(c.Id);
            var (trxCode, trxLabel) = ResolveTransactionType(
                c.LayerSourceDocType, c.OriginHistoryTrxType, c.OriginMovementCode, c.OriginValuationSource, null, null);
            var (route, navLabel) = await ResolveAuthorizedRouteAsync(
                c.LayerSourceDocType, trxCode, c.LayerSourceDocNo, c.OriginSourceDocId, c.OriginHistoryBatchNo, ct);

            // Prove exact layer unit rate when unadjusted original layer exists.
            decimal? supportedRate = null;
            var isDerived = true;
            if (moneyAllowed)
            {
                if (c.LayerOriginalQty > 0m && c.LayerAccumAdj == 0m)
                {
                    supportedRate = StockLedgerPrecision.Money(c.LayerOriginalValue / c.LayerOriginalQty);
                    isDerived = false;
                }
                else if (c.ConsumedQty > 0m)
                {
                    supportedRate = StockLedgerPrecision.Money(c.ConsumedValue / c.ConsumedQty);
                    isDerived = true;
                }
            }

            result.Add(new ItemCostFifoAllocationRow(
                c.Id,
                c.FifoLayerId,
                c.LayerOriginFactId,
                c.LayerReceiptEffectiveAt,
                c.LayerPostedAtUtc.HasValue ? ConvertUtcToCompanyLocal(c.LayerPostedAtUtc.Value, companyInfo.TimeZone) : null,
                trxCode,
                trxLabel,
                c.LayerSourceDocNo,
                c.LayerSourceDocLine,
                c.ConsumedQty,
                supportedRate,
                isDerived,
                moneyAllowed ? c.ConsumedValue : null,
                null,
                null,
                null,
                null,
                IsFullLayerDepletion: false,
                IsReversal: isRev,
                route,
                navLabel));
        }

        return result;
    }

    private async Task<IReadOnlyList<ItemCostRelatedAmountRow>> LoadRelatedAmountsAsync(
        AppDbContext db,
        string company,
        string branch,
        string itemCode,
        IReadOnlyList<FactProjection> facts,
        bool moneyAllowed,
        CancellationToken ct)
    {
        if (!moneyAllowed || facts.Count == 0)
            return [];

        var rows = new List<ItemCostRelatedAmountRow>();
        var factIds = facts.Select(f => f.Id).ToArray();
        var postingIds = facts.Select(f => f.StockPostingId).Distinct().ToArray();

        // 1. Production Standard Cost Variance (requires FG menu ACCESS + VIEW_COST).
        if (await _accessRights.CanAsync(MenuCodes.PlanningFinishedGoodReceipt, PermissionCodes.Access, ct)
            && await _accessRights.CanAsync(MenuCodes.PlanningFinishedGoodReceipt, PermissionCodes.ViewCost, ct))
        {
            var prodVars = await db.Set<ProductionStandardCostVariance>().AsNoTracking()
                .Where(v => v.CompanyCode == company
                            && v.BranchCode == branch
                            && factIds.Contains(v.InventoryValuationFactId))
                .OrderBy(v => v.Id)
                .ToListAsync(ct);
            foreach (var v in prodVars)
            {
                rows.Add(new ItemCostRelatedAmountRow(
                    "PRODUCTION_STD_VARIANCE",
                    v.ReversesVarianceId.HasValue ? "Production standard variance (reversal)" : "Production standard variance",
                    v.FinishedGoodReceiptId.HasValue ? $"FG {v.FinishedGoodReceiptId.Value}" : $"Posting {v.StockPostingId}",
                    v.EffectiveAt,
                    v.VarianceAmount,
                    v.StandardInventoryValue,
                    v.VarianceAmount,
                    v.ReversesVarianceId.HasValue,
                    $"Actual production value {v.ActualProductionValue:N2} vs standard inventory value {v.StandardInventoryValue:N2} (outside inventory total)."));
            }
        }

        // 2. Sales Return Standard Cost Variance (requires Sales Credit Note ACCESS + VIEW_COST).
        if (await _accessRights.CanAsync(MenuCodes.SalesCreditNote, PermissionCodes.Access, ct)
            && await _accessRights.CanAsync(MenuCodes.SalesCreditNote, PermissionCodes.ViewCost, ct))
        {
            var salesVars = await db.Set<SalesReturnStandardCostVariance>().AsNoTracking()
                .Where(v => v.CompanyCode == company
                            && v.BranchCode == branch
                            && factIds.Contains(v.ReturnValuationFactId))
                .OrderBy(v => v.Id)
                .ToListAsync(ct);
            foreach (var v in salesVars)
            {
                rows.Add(new ItemCostRelatedAmountRow(
                    "SALES_RETURN_STD_VARIANCE",
                    v.ReversesVarianceId.HasValue ? "Sales return standard variance (reversal)" : "Sales return standard variance",
                    $"{v.ReturnDocumentType} {v.ReturnDocumentNo} / {v.ReturnDocumentLine}",
                    v.CreatedAtUtc,
                    v.VarianceAmount,
                    v.CurrentStandardReceiptValue,
                    v.VarianceAmount,
                    v.ReversesVarianceId.HasValue,
                    $"Current standard receipt {v.CurrentStandardReceiptValue:N2} vs original COGS reversal {v.OriginalCogsReversalValue:N2} (outside inventory total)."));
            }
        }

        // 3. Purchase Cost Adjustments (inventory-linked + consumed-only on same sealed posting; requires PI or PCN ACCESS + VIEW_COST).
        var canPi = await _accessRights.CanAsync(MenuCodes.PurchaseInvoice, PermissionCodes.Access, ct)
                    && await _accessRights.CanAsync(MenuCodes.PurchaseInvoice, PermissionCodes.ViewCost, ct);
        var canPcn = await _accessRights.CanAsync(MenuCodes.PurchaseCreditNote, PermissionCodes.Access, ct)
                     && await _accessRights.CanAsync(MenuCodes.PurchaseCreditNote, PermissionCodes.ViewCost, ct);
        if (canPi || canPcn)
        {
            var purchaseAdjs = await db.Set<PurchaseCostAdjustment>().AsNoTracking()
                .Where(a => a.CompanyCode == company
                            && a.BranchCode == branch
                            && a.ItemCode == itemCode
                            && ((a.InventoryAdjustmentFactId.HasValue && factIds.Contains(a.InventoryAdjustmentFactId.Value))
                                || postingIds.Contains(a.StockPostingId)))
                .OrderBy(a => a.Id)
                .ToListAsync(ct);

            foreach (var a in purchaseAdjs)
            {
                var isNote = a.SourceDocumentType.Contains("CN", StringComparison.OrdinalIgnoreCase)
                             || a.SourceDocumentType.Contains("CDN", StringComparison.OrdinalIgnoreCase)
                             || a.SourceDocumentType.Contains("DN", StringComparison.OrdinalIgnoreCase);
                if (isNote && !canPcn) continue;
                if (!isNote && !canPi) continue;

                rows.Add(new ItemCostRelatedAmountRow(
                    a.AdjustmentType,
                    a.ReversesAdjustmentId.HasValue ? $"Purchase cost adjustment · {a.AdjustmentType} (reversal)" : $"Purchase cost adjustment · {a.AdjustmentType}",
                    $"{a.SourceDocumentType} {a.SourceDocumentNo} / {a.SourceDocumentLine}",
                    a.CreatedAtUtc,
                    a.TotalAdjustmentAmount,
                    a.InventoryAdjustmentAmount,
                    a.ConsumedVarianceAmount,
                    a.ReversesAdjustmentId.HasValue,
                    a.InventoryAdjustmentFactId is null
                        ? "Consumed-only variance; no inventory balance adjustment was posted."
                        : "Inventory portion is already reflected in the valuation ledger; consumed variance is recorded separately."));
            }
        }

        return rows;
    }

    private async Task<(ItemCostStandardRevisionInfo? Revision, string? Note)> TryResolveStandardRevisionAsync(
        AppDbContext db,
        string company,
        string branch,
        string itemCode,
        DateTime effectiveAt,
        bool moneyAllowed,
        CompanyContext companyInfo,
        CancellationToken ct)
    {
        try
        {
            var resolved = await _standardCostResolver.ResolveAsync(db, company, branch, itemCode, effectiveAt, ct);
            var entity = await db.Set<ItemStandardCostRevision>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == resolved.Id
                                           && x.CompanyCode == company
                                           && x.BranchCode == branch, ct);
            if (entity is null)
                return (null, "Approved standard revision could not be loaded in current scope.");

            return (new ItemCostStandardRevisionInfo(
                entity.Id,
                entity.Revision,
                entity.EffectiveFrom,
                entity.EffectiveTo,
                entity.Status,
                entity.ApprovedBy,
                entity.ApprovedAtUtc != default ? ConvertUtcToCompanyLocal(entity.ApprovedAtUtc, companyInfo.TimeZone) : null,
                moneyAllowed ? entity.MaterialCost : null,
                moneyAllowed ? entity.LabourCost : null,
                moneyAllowed ? entity.MachineCost : null,
                moneyAllowed ? entity.OverheadCost : null,
                moneyAllowed ? entity.SubcontractCost : null,
                moneyAllowed ? entity.TotalStandardCost : null,
                entity.Reason), null);
        }
        catch (StockLedgerException ex)
        {
            return (null, ex.Error.Message);
        }
    }

    #endregion

    #region Helpers: Auth, Consistency, Formatting, Navigation

    private async Task<AuthContext> AuthorizeAsync(bool requireExport, CancellationToken ct)
    {
        await _accessRights.RefreshPermissionsAsync(ct);

        var scope = await IvInquiryScopeResolver.ResolveAsync(
            _tenant, _accessRights, MenuCodes.InventoryItemCostInquiry, KnownMenus, ct);
        var canStockCard = await _accessRights.CanAsync(MenuCodes.InventoryStockCard, PermissionCodes.Access, ct);
        var canInvValue = await _accessRights.CanAsync(MenuCodes.InventoryStockValue, PermissionCodes.Access, ct);

        if (!scope.Succeeded)
        {
            return new AuthContext(
                false,
                scope.ErrorCode == IvMasterErrorCode.InvalidScope ? ItemCostInquiryStatuses.InvalidScope : ItemCostInquiryStatuses.AccessDenied,
                scope.Error ?? "Not authorized.",
                "Access to Item Cost Inquiry requires both ACCESS and VIEW_COST permissions on this screen.",
                null, null, canStockCard, canInvValue, false);
        }

        var canViewCost = await _accessRights.CanAsync(MenuCodes.InventoryItemCostInquiry, PermissionCodes.ViewCost, ct);
        if (!canViewCost)
        {
            return new AuthContext(
                false,
                ItemCostInquiryStatuses.AccessDenied,
                "Not authorized. Viewing item costs requires the VIEW_COST permission on Item Cost Inquiry.",
                canStockCard
                    ? "You can still review stock quantities in Stock Card."
                    : "Contact your administrator to grant VIEW_COST on Item Cost Inquiry.",
                null, null, canStockCard, canInvValue, false);
        }

        var canExport = await _accessRights.CanAsync(MenuCodes.InventoryItemCostInquiry, PermissionCodes.Export, ct);
        if (requireExport && !canExport)
        {
            return new AuthContext(
                false,
                ItemCostInquiryStatuses.AccessDenied,
                "Not authorized. Exporting item cost inquiry requires the EXPORT permission.",
                null, null, null, canStockCard, canInvValue, false);
        }

        return new AuthContext(true, ItemCostInquiryStatuses.Ok, null, null,
            scope.CompanyCode, scope.BranchCode, canStockCard, canInvValue, canExport);
    }

    private async Task<bool> ReverifyPermissionsAsync(bool requireExport, CancellationToken ct)
    {
        await _accessRights.RefreshPermissionsAsync(ct);
        var scope = _tenant.TryBranchScope();
        if (scope is null || string.IsNullOrWhiteSpace(scope.BranchCode))
            return false;
        if (!await _accessRights.CanAsync(MenuCodes.InventoryItemCostInquiry, PermissionCodes.Access, ct))
            return false;
        if (!await _accessRights.CanAsync(MenuCodes.InventoryItemCostInquiry, PermissionCodes.ViewCost, ct))
            return false;
        if (requireExport && !await _accessRights.CanAsync(MenuCodes.InventoryItemCostInquiry, PermissionCodes.Export, ct))
            return false;
        return true;
    }

    private async Task<InternalReadOutcome<T>> ExecuteConsistentReadAsync<T>(
        string company,
        string branch,
        string itemCode,
        string? expectedDataStamp,
        Func<AppDbContext, bool, CancellationToken, Task<InternalReadOutcome<T>>> operation,
        CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var useSnapshot = await IsSqlServerSnapshotEnabledAsync(db, ct);

            if (useSnapshot)
            {
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Snapshot, ct);
                if (!string.IsNullOrWhiteSpace(expectedDataStamp))
                {
                    var epochId = await TryGetActiveEpochIdAsync(db, company, branch, ct);
                    var currentStamp = await ComputeDataStampAsync(db, company, branch, itemCode, epochId ?? 0, ct);
                    if (!string.Equals(currentStamp, expectedDataStamp, StringComparison.Ordinal))
                    {
                        return InternalReadOutcome<T>.Fail(
                            ItemCostInquiryStatuses.StaleData,
                            "Stock changed while loading. Refresh.");
                    }
                }
                return await operation(db, true, ct);
            }

            var epochBefore = await TryGetActiveEpochIdAsync(db, company, branch, ct);
            var stampBefore = await ComputeDataStampAsync(db, company, branch, itemCode, epochBefore ?? 0, ct);
            if (!string.IsNullOrWhiteSpace(expectedDataStamp)
                && !string.Equals(stampBefore, expectedDataStamp, StringComparison.Ordinal))
            {
                return InternalReadOutcome<T>.Fail(
                    ItemCostInquiryStatuses.StaleData,
                    "Stock changed while loading. Refresh.");
            }

            var outcome = await operation(db, false, ct);
            var epochAfter = await TryGetActiveEpochIdAsync(db, company, branch, ct);
            var stampAfter = await ComputeDataStampAsync(db, company, branch, itemCode, epochAfter ?? 0, ct);
            if (string.Equals(stampBefore, stampAfter, StringComparison.Ordinal))
                return outcome;
        }

        return InternalReadOutcome<T>.Fail(
            ItemCostInquiryStatuses.StaleData,
            "Stock changed while loading. Refresh.");
    }

    private static async Task<bool> IsSqlServerSnapshotEnabledAsync(AppDbContext db, CancellationToken ct)
    {
        if (!db.Database.IsSqlServer())
            return false;

        try
        {
            await db.Database.OpenConnectionAsync(ct);
            await using var cmd = db.Database.GetDbConnection().CreateCommand();
            cmd.CommandText = "SELECT CAST(snapshot_isolation_state AS int) FROM sys.databases WHERE database_id = DB_ID()";
            var scalar = await cmd.ExecuteScalarAsync(ct);
            var state = scalar is null || scalar == DBNull.Value ? 0 : Convert.ToInt32(scalar, CultureInfo.InvariantCulture);
            return state is 1 or 3; // ON or IN_TRANSITION_TO_ON
        }
        catch
        {
            return false;
        }
    }

    private static async Task<long?> TryGetActiveEpochIdAsync(AppDbContext db, string company, string branch, CancellationToken ct) =>
        await db.StockLedgerEpochs.AsNoTracking()
            .Where(x => x.CompanyCode == company && x.BranchCode == branch && x.Status == StockLedgerEpochStatuses.Active && x.Version == 2)
            .Select(x => (long?)x.Id)
            .FirstOrDefaultAsync(ct);

    private static async Task<string> ComputeDataStampAsync(
        AppDbContext db,
        string company,
        string branch,
        string itemCode,
        long epochId,
        CancellationToken ct)
    {
        var isSqlServer = db.Database.IsSqlServer();
        var normItem = NormalizeCode(itemCode);

        var maxSeq = await db.StockPostings.AsNoTracking()
            .Where(x => x.CompanyCode == company && x.BranchCode == branch && x.SealedAtUtc != null)
            .Select(x => (long?)x.PostingSequence)
            .MaxAsync(ct) ?? 0L;

        var latestSnapshot = await db.StockValuationPeriodSnapshotHdrs.AsNoTracking()
            .Where(x => x.CompanyCode == company && x.BranchCode == branch && x.ValuationStatus == "SEALED")
            .OrderByDescending(x => x.Id)
            .Select(x => new { x.Id, x.PeriodKey, x.Revision, x.PostingSequenceWatermark })
            .FirstOrDefaultAsync(ct);

        var latestClose = await db.IvPeriodCloseHdrs.AsNoTracking()
            .Where(x => x.CompanyCode == company && x.BranchCode == branch)
            .OrderByDescending(x => x.Id)
            .Select(x => new { x.Id, x.Status, x.PeriodTo })
            .FirstOrDefaultAsync(ct);

        var latestPolicy = await db.StockCostPolicyRevisions.AsNoTracking()
            .Where(x => x.CompanyCode == company && x.BranchCode == branch)
            .OrderByDescending(x => x.Id)
            .Select(x => new { x.Id, x.CostMethod, x.Status })
            .FirstOrDefaultAsync(ct);

        var latestStd = await db.Set<ItemStandardCostRevision>().AsNoTracking()
            .Where(x => x.CompanyCode == company && x.BranchCode == branch
                        && (isSqlServer ? x.ItemCode == itemCode : x.ItemCode.Trim().ToUpper() == normItem))
            .OrderByDescending(x => x.Id)
            .Select(x => new { x.Id, x.Revision, x.Status, x.TotalStandardCost })
            .FirstOrDefaultAsync(ct);

        var masterState = await db.IvStockMasters.AsNoTracking()
            .Where(x => x.CompanyCode == company
                        && (isSqlServer ? x.ICode == itemCode : x.ICode.Trim().ToUpper() == normItem))
            .Select(x => new { x.IsActive, x.StdUom })
            .FirstOrDefaultAsync(ct);

        var layerSummary = await db.StockFifoLayers.AsNoTracking()
            .Where(x => x.CompanyCode == company && x.BranchCode == branch
                        && (isSqlServer ? x.ItemCode == itemCode : x.ItemCode.Trim().ToUpper() == normItem))
            .Select(x => new { x.Id, x.Status, x.RemainingQty, x.RemainingValue })
            .ToListAsync(ct);

        var sb = new StringBuilder(256);
        sb.Append(company).Append('|').Append(branch).Append('|').Append(normItem).Append('|').Append(epochId)
          .Append("|S:").Append(maxSeq)
          .Append("|SN:").Append(latestSnapshot?.Id).Append(':').Append(latestSnapshot?.PeriodKey).Append(':').Append(latestSnapshot?.Revision).Append(':').Append(latestSnapshot?.PostingSequenceWatermark)
          .Append("|PC:").Append(latestClose?.Id).Append(':').Append(latestClose?.Status).Append(':').Append(latestClose?.PeriodTo.ToString("yyyyMMdd", CultureInfo.InvariantCulture))
          .Append("|CP:").Append(latestPolicy?.Id).Append(':').Append(latestPolicy?.CostMethod).Append(':').Append(latestPolicy?.Status)
          .Append("|SC:").Append(latestStd?.Id).Append(':').Append(latestStd?.Revision).Append(':').Append(latestStd?.Status).Append(':').Append(latestStd?.TotalStandardCost.ToString(CultureInfo.InvariantCulture))
          .Append("|IM:").Append(masterState?.IsActive).Append(':').Append(masterState?.StdUom)
          .Append("|FL:").Append(layerSummary.Count).Append(':').Append(layerSummary.Sum(l => l.RemainingQty).ToString(CultureInfo.InvariantCulture)).Append(':').Append(layerSummary.Sum(l => l.RemainingValue).ToString(CultureInfo.InvariantCulture));

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash)[..24];
    }

    private static async Task<EpochCheck> CheckEpochAsync(AppDbContext db, string company, string branch, CancellationToken ct)
    {
        if (await StockValuationEpochGuard.HasUnresolvedCrossEpochAsync(db, company, branch, ct))
            return new EpochCheck(false, 0, default, StockValuationEpochGuard.UnresolvedMessage);

        var active = await db.StockLedgerEpochs.AsNoTracking()
            .Where(x => x.CompanyCode == company && x.BranchCode == branch && x.Status == StockLedgerEpochStatuses.Active)
            .Select(x => new { x.Id, x.Version, x.EffectiveFrom })
            .ToListAsync(ct);

        if (active.Count == 0)
            return new EpochCheck(false, 0, default, "No active V2 stock ledger epoch exists for this branch.");
        if (active.Count > 1 || active[0].Version != 2)
            return new EpochCheck(false, 0, default, "Item Cost Inquiry requires one active V2 stock ledger epoch.");

        return new EpochCheck(true, active[0].Id, active[0].EffectiveFrom, null);
    }

    private static async Task<CompanyContext> LoadCompanyContextAsync(AppDbContext db, string companyCode, CancellationToken ct)
    {
        var row = await db.Companies.AsNoTracking()
            .Where(x => x.CompanyCode == companyCode)
            .Select(x => new { x.CurrencyCode, x.TimeZoneId })
            .FirstOrDefaultAsync(ct);

        var currency = (row?.CurrencyCode ?? string.Empty).Trim().ToUpperInvariant();
        var symbol = string.Equals(currency, "MYR", StringComparison.OrdinalIgnoreCase) ? "RM" : (currency.Length > 0 ? currency + " " : string.Empty);
        var zoneId = string.IsNullOrWhiteSpace(row?.TimeZoneId) ? CurrentDateService.DefaultTimeZoneId : row!.TimeZoneId!.Trim();
        TimeZoneInfo zone;
        try { zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId); }
        catch { zone = TimeZoneInfo.FindSystemTimeZoneById(CurrentDateService.DefaultTimeZoneId); zoneId = CurrentDateService.DefaultTimeZoneId; }

        var label = zoneId.Equals("Asia/Kuala_Lumpur", StringComparison.OrdinalIgnoreCase)
                    || zone.Id.Equals("Singapore Standard Time", StringComparison.OrdinalIgnoreCase)
                    || zone.Id.Equals("Malay Peninsula Standard Time", StringComparison.OrdinalIgnoreCase)
            ? "MYT"
            : zone.StandardName;

        return new CompanyContext(currency, symbol, zoneId, label, zone);
    }

    private static async Task<List<FactProjection>> ProjectFactsAsync(IQueryable<StockValuationFact> query, CancellationToken ct) =>
        await query
            .Select(x => new FactProjection(
                x.Id,
                x.StockPostingId,
                x.StockPosting!.PostingSequence,
                x.StockPosting!.PostedAtUtc,
                x.StockPosting!.PostedBy,
                x.StockPosting!.PostingRole,
                x.StockPosting!.DocumentRevision,
                x.StockPosting!.SourceDocumentType,
                x.StockPosting!.SourceDocumentId,
                x.StockPosting!.SourceDocumentNo,
                x.StockPosting!.EffectiveAt,
                x.PostingLineNo,
                x.SplitOrdinal,
                x.EffectiveAt,
                x.SourceDocumentType,
                x.SourceDocumentId,
                x.SourceDocumentNo,
                x.SourceDocumentLine,
                x.ItemCode,
                x.BaseUom,
                x.WarehouseCode,
                x.LotNo,
                x.MovementCode,
                x.Direction,
                x.BaseQty,
                x.CostMethod,
                x.UnitCost,
                x.CostAmount,
                x.TransactionCurrency,
                x.TransactionCostAmount,
                x.ExchangeRate,
                x.BaseCurrency,
                x.BaseCostAmount,
                x.ValuationSource,
                x.ValuationStatus,
                x.ValuationVersion,
                x.InventoryHistoryId,
                x.OriginalValuationFactId,
                x.ReversesValuationFactId,
                x.InventoryHistory != null ? (int?)x.InventoryHistory.BatchNo : null,
                x.InventoryHistory != null ? x.InventoryHistory.TrxType : null,
                x.InventoryHistory != null ? x.InventoryHistory.EntryRole : null,
                x.InventoryHistory != null ? x.InventoryHistory.DoNo : null,
                x.InventoryHistory != null ? x.InventoryHistory.InvNo : null,
                x.InventoryHistory != null ? x.InventoryHistory.UnitPrice : null))
            .ToListAsync(ct);

    private static async Task<Dictionary<int, DateTime>> LoadCountAnchorMapAsync(
        AppDbContext db, string company, string branch, int[] historyIds, CancellationToken ct)
    {
        var gens = await db.StockCountReplayGenerations.AsNoTracking()
            .Where(g => g.CompanyCode == company
                        && g.BranchCode == branch
                        && ((g.AdjustmentHistoryId.HasValue && historyIds.Contains(g.AdjustmentHistoryId.Value))
                            || (g.ReversalHistoryId.HasValue && historyIds.Contains(g.ReversalHistoryId.Value))))
            .Select(g => new { g.AdjustmentHistoryId, g.ReversalHistoryId, CountDate = g.EffectiveAt.Date })
            .ToListAsync(ct);

        var map = new Dictionary<int, DateTime>();
        foreach (var g in gens)
        {
            if (g.AdjustmentHistoryId is int aid) map[aid] = g.CountDate;
            if (g.ReversalHistoryId is int rid) map[rid] = g.CountDate;
        }
        return map;
    }

    private async Task<(string? Route, string? Label)> ResolveAuthorizedRouteAsync(
        string? sourceDocType,
        string trxCode,
        string? documentNo,
        string? sourceDocId,
        int? batchNo,
        CancellationToken ct)
    {
        var doc = (documentNo ?? string.Empty).Trim();
        var id = (sourceDocId ?? string.Empty).Trim();
        var type = (trxCode ?? sourceDocType ?? string.Empty).Trim().ToUpperInvariant();

        (string Menu, string Route, string Label)? candidate = type switch
        {
            "MR" => batchNo.HasValue ? (MenuCodes.InventoryMiscReceipt, $"/inventory/misc-receipt/view/{batchNo.Value}", $"Misc Receipt {batchNo.Value}") : null,
            "MI" => batchNo.HasValue ? (MenuCodes.InventoryMiscIssue, $"/inventory/misc-issue/view/{batchNo.Value}", $"Misc Issue {batchNo.Value}") : null,
            "GR" or "NG" => batchNo.HasValue ? (MenuCodes.InventoryGoodsReceipt, $"/inventory/goods-receipts/view/{batchNo.Value}", $"Goods Receipt {batchNo.Value}") : null,
            "TR" => batchNo.HasValue ? (MenuCodes.InventoryStockTransfer, $"/inventory/stock-transfer/view/{batchNo.Value}", $"Stock Transfer {batchNo.Value}") : null,
            "ADJ" => batchNo.HasValue ? (MenuCodes.InventoryStockAdjustment, $"/inventory/stock-adjustment/view/{batchNo.Value}", $"Stock Adjustment {batchNo.Value}") : null,
            "SC" => batchNo.HasValue ? (MenuCodes.InventoryScrap, $"/inventory/scrap/view/{batchNo.Value}", $"Scrap {batchNo.Value}") : null,
            "CR" => batchNo.HasValue ? (MenuCodes.InventoryStockReturn, $"/inventory/stock-return/view/{batchNo.Value}", $"Stock Return {batchNo.Value}") : null,
            "VR" => batchNo.HasValue ? (MenuCodes.InventoryVendorReturn, $"/inventory/vendor-return/view/{batchNo.Value}", $"Vendor Return {batchNo.Value}") : null,
            "IP" => batchNo.HasValue ? (MenuCodes.PlanningMaterialIssue, $"/planning/material-issues/view/{batchNo.Value}", $"Material Issue {batchNo.Value}") : null,
            "FG" or "FINISHED_GOOD_RECEIPT" => id.Length > 0 ? (MenuCodes.PlanningFinishedGoodReceipt, $"/planning/finished-good-receipts/{Uri.EscapeDataString(id)}/view", $"Finished Good Receipt {doc}") : null,
            "SA_DO" => doc.Length > 0 ? (MenuCodes.SalesDeliveryOrder, $"/sales/delivery-orders/view/{Uri.EscapeDataString(doc)}", $"Delivery Order {doc}") : null,
            "SA_INVOICE" => doc.Length > 0 ? (MenuCodes.SalesInvoice, $"/sales/invoices/view/{Uri.EscapeDataString(doc)}", $"Sales Invoice {doc}") : null,
            "SA_CN" => doc.Length > 0 ? (MenuCodes.SalesCreditNote, $"/sales/credit-notes/view/{Uri.EscapeDataString(doc)}", $"Sales Credit Note {doc}") : null,
            "PO_INVOICE" => doc.Length > 0 ? (MenuCodes.PurchaseInvoice, $"/purchase/invoices/view/{Uri.EscapeDataString(doc)}", $"Purchase Invoice {doc}") : null,
            "PO_CN" or "PO_CDN" => doc.Length > 0 ? (MenuCodes.PurchaseCreditNote, $"/purchase/credit-notes/view/{Uri.EscapeDataString(doc)}", $"Purchase Credit Note {doc}") : null,
            _ => null
        };

        if (candidate is null)
            return (null, null);

        if (!await _accessRights.CanAsync(candidate.Value.Menu, PermissionCodes.Access, ct))
            return (null, null);

        return (candidate.Value.Route, candidate.Value.Label);
    }

    private static (string Code, string Label) ResolveTransactionType(
        string? sourceDocType,
        string? historyTrxType,
        string? movementCode,
        string? valuationSource,
        string? historyDoNo,
        string? historyInvNo)
    {
        var mov = (movementCode ?? string.Empty).Trim().ToUpperInvariant();
        var src = (sourceDocType ?? string.Empty).Trim().ToUpperInvariant();
        var trx = (historyTrxType ?? string.Empty).Trim().ToUpperInvariant();
        var valSrc = (valuationSource ?? string.Empty).Trim().ToUpperInvariant();

        if (valSrc is StockValuationSources.OpeningApproved or StockValuationSources.BackfillVerified)
            return ("OPENING", "Opening balance");
        if (mov is "COST_METHOD_CUTOVER_IN" or "COST_METHOD_CUTOVER_OUT")
            return ("CUTOVER", "Costing method cutover");
        if (mov is "STANDARD_REVALUE_IN" or "STANDARD_REVALUE_OUT" || valSrc == StockValuationSources.StandardRevaluation)
            return ("STD_REVALUE", "Standard cost revaluation");
        if (mov.Contains("PURCHASE_PRICE_VARIANCE", StringComparison.Ordinal))
            return ("PO_INVOICE", "Purchase price variance");
        if (mov.Contains("LANDED_COST", StringComparison.Ordinal))
            return ("LANDED_COST", "Landed cost adjustment");

        if (src == "SA_DO" || (trx == IvTrxTypes.SalesOut && !string.IsNullOrWhiteSpace(historyDoNo)))
            return ("SA_DO", "Delivery order");
        if (src == "SA_INVOICE" || (trx == IvTrxTypes.SalesOut && !string.IsNullOrWhiteSpace(historyInvNo)))
            return ("SA_INVOICE", "Sales invoice");
        if (src == "SA_CN")
            return ("SA_CN", "Sales credit note");
        if (src == "PO_INVOICE")
            return ("PO_INVOICE", "Purchase invoice");
        if (src is "PO_CN" or "PO_CDN")
            return ("PO_CN", "Purchase credit note");

        var effective = trx.Length > 0 ? trx : src;
        return effective switch
        {
            "MR" => ("MR", "Miscellaneous receipt"),
            "MI" => ("MI", "Miscellaneous issue"),
            "GR" => ("GR", "Goods receipt"),
            "NG" => ("NG", "Non-stock goods receipt"),
            "TR" => mov.Contains("OUT", StringComparison.Ordinal) ? ("TR", "Transfer out")
                : mov.Contains("IN", StringComparison.Ordinal) ? ("TR", "Transfer in")
                : ("TR", "Stock transfer"),
            "ADJ" => ("ADJ", "Stock adjustment"),
            "SC" => ("SC", "Scrap"),
            "CR" => ("CR", "Customer return"),
            "VR" => ("VR", "Vendor return"),
            "IP" => ("IP", "Issue to production"),
            "FG" or "FINISHED_GOOD_RECEIPT" => ("FG", "Finished good receipt"),
            "PRTN" => ("PRTN", "Production stock return"),
            "PADJ" => ("PADJ", "Production stock adjustment"),
            "SP" => ("SP", "Sales shipment"),
            _ when effective.Length > 0 => (effective, $"Stock event ({effective})"),
            _ => ("UNKNOWN", "Stock valuation entry")
        };
    }

    private static string ResolveDisplayDocumentNo(FactProjection fact, string trxCode)
    {
        if (trxCode == "SA_DO" && !string.IsNullOrWhiteSpace(fact.HistoryDoNo))
            return fact.HistoryDoNo.Trim();
        if (trxCode == "SA_INVOICE" && !string.IsNullOrWhiteSpace(fact.HistoryInvNo))
            return fact.HistoryInvNo.Trim();
        if (fact.HistoryBatchNo.HasValue && trxCode is "MR" or "MI" or "GR" or "NG" or "TR" or "ADJ" or "SC" or "CR" or "VR" or "IP")
            return $"{trxCode} {fact.HistoryBatchNo.Value}";
        return fact.SourceDocumentNo.Trim();
    }

    private static string FormatPostingTriggerReference(FactProjection fact)
    {
        var type = (fact.PostingSourceDocumentType ?? string.Empty).Trim();
        var no = (fact.PostingSourceDocumentNo ?? string.Empty).Trim();
        return string.IsNullOrWhiteSpace(type) ? no : $"{type} {no}".Trim();
    }

    private static string BuildGroupKey(
        int? inventoryHistoryId,
        long stockPostingId,
        int postingLineNo,
        long? originalValuationFactId,
        long factId,
        string movementCode)
    {
        if (inventoryHistoryId is int hid)
            return $"H:{hid}";
        if (string.Equals(movementCode, "COST_METHOD_CUTOVER_OUT", StringComparison.OrdinalIgnoreCase)
            || string.Equals(movementCode, "COST_METHOD_CUTOVER_IN", StringComparison.OrdinalIgnoreCase))
            return $"CUT:{stockPostingId}";
        if (originalValuationFactId is long origId)
            return $"F:{origId}";
        return $"P:{stockPostingId}:{postingLineNo}:{factId}";
    }

    private static string DetermineClosingMethod(
        ExactItemValuationRow? closingRow,
        IReadOnlyList<FactProjection> rangeFacts,
        string? currentPolicy,
        bool isToday)
    {
        if (closingRow is not null && !string.Equals(closingRow.CostMethod, "MIXED", StringComparison.OrdinalIgnoreCase))
            return closingRow.CostMethod;
        var lastFact = rangeFacts
            .OrderByDescending(f => f.EffectiveAt)
            .ThenByDescending(f => f.PostingSequence)
            .ThenByDescending(f => f.Id)
            .FirstOrDefault(f => f.ValuationStatus == StockValuationStatuses.Valued);
        if (lastFact is not null)
            return lastFact.CostMethod;
        if (isToday && !string.IsNullOrWhiteSpace(currentPolicy))
            return currentPolicy;
        return closingRow?.CostMethod ?? StockCostMethods.MovingAverage;
    }

    private static (string Summary, DateTime EffectiveAt, string GroupKey)? FindLastCostChangingEvent(
        IReadOnlyList<MovementGroupInternal> groups,
        decimal openingQty,
        decimal openingValue,
        string primaryMethod)
    {
        if (groups.Count == 0)
            return null;

        var prevAvg = Math.Abs(openingQty) > QuantityTolerance
            ? StockLedgerPrecision.Money(openingValue / openingQty)
            : (decimal?)null;

        (string Summary, DateTime EffectiveAt, string GroupKey)? last = null;
        foreach (var grp in groups)
        {
            var r = grp.Row;
            var curAvg = Math.Abs(grp.AfterQty) > QuantityTolerance
                ? StockLedgerPrecision.Money(grp.AfterValue / grp.AfterQty)
                : (decimal?)null;
            if (r.IsValueOnly || r.IsRepriced || r.SignedQty > 0m || (prevAvg != curAvg && curAvg.HasValue))
            {
                last = ($"{r.TransactionTypeLabel} · {r.DocumentNo} ({r.EffectiveAt:dd/MM/yyyy})", r.EffectiveAt, r.GroupKey);
            }
            prevAvg = curAvg;
        }
        return last;
    }

    private static string BuildShortReason(
        MovementGroupInternal grp,
        CompanyContext companyInfo,
        IReadOnlyList<ItemCostFifoAllocationRow> fifoAllocations,
        ItemCostStandardRevisionInfo? stdRev,
        decimal? beforeAvg,
        decimal? afterAvg,
        bool moneyAllowed)
    {
        var r = grp.Row;
        var sym = companyInfo.CurrencySymbol;
        if (!moneyAllowed)
            return "Monetary explanation is withheld while valuation reconciliation needs review.";
        if (r.IsRepriced)
            return $"An earlier entry ({r.TriggerDocumentRef ?? "backdated posting"}) was posted after this movement and updated its valuation. {r.RevisionSummary}. Physical quantity did not change.";
        if (r.IsInternalTransferOrCutover)
            return "Internal movement with equal outbound and inbound legs; net branch quantity and inventory value are unchanged.";
        if (r.IsValueOnly)
            return $"Value-only adjustment changed inventory value by {FormatSignedMoney(r.SignedValue ?? 0m, sym, 2)} without changing physical quantity.";
        if (string.Equals(r.CostMethod, StockCostMethods.Fifo, StringComparison.OrdinalIgnoreCase) && r.SignedQty < 0m)
        {
            var active = fifoAllocations.Where(a => !a.IsReversal).ToArray();
            if (active.Length == 0)
                return "FIFO issue cost was recorded, but underlying receipt layer splits are unavailable.";
            var parts = string.Join(", ", active.Select(a => $"{a.SourceDocumentNo} supplied {a.QuantityTaken:0.######} at {FormatMoney(a.UnitRate ?? 0m, sym, 2)}"));
            return $"{Math.Abs(r.SignedQty):0.######} units cost {FormatMoney(Math.Abs(r.SignedValue ?? 0m), sym, 2)}. {parts}.";
        }
        if (string.Equals(r.CostMethod, StockCostMethods.MovingAverage, StringComparison.OrdinalIgnoreCase))
        {
            if (r.SignedQty > 0m && beforeAvg.HasValue && afterAvg.HasValue)
                return $"{grp.BeforeQty:0.######} units worth {FormatMoney(grp.BeforeValue, sym, 2)} plus {r.SignedQty:0.######} received for {FormatMoney(Math.Abs(r.SignedValue ?? 0m), sym, 2)} gave {grp.AfterQty:0.######} units worth {FormatMoney(grp.AfterValue, sym, 2)}. Average moved from {FormatMoney(beforeAvg.Value, sym, 2)} to {FormatMoney(afterAvg.Value, sym, 2)}.";
            if (r.SignedQty < 0m && beforeAvg.HasValue)
                return $"{Math.Abs(r.SignedQty):0.######} units issued at the moving average of {FormatMoney(beforeAvg.Value, sym, 2)} immediately before issue, costing {FormatMoney(Math.Abs(r.SignedValue ?? 0m), sym, 2)}.";
        }
        if (string.Equals(r.CostMethod, StockCostMethods.Standard, StringComparison.OrdinalIgnoreCase) && stdRev?.TotalStandardCost is decimal stdRate)
            return $"Valued at approved standard revision {stdRev.RevisionNumber} ({FormatMoney(stdRate, sym, 2)} per unit).";
        return $"{r.TransactionTypeLabel} ({r.DocumentNo}) changed quantity by {FormatSignedQty(r.SignedQty)} and inventory value by {FormatSignedMoney(r.SignedValue ?? 0m, sym, 2)}.";
    }

    private static string DescribeValuationAction(FactProjection fact, long originalPostingId)
    {
        if (fact.ReversesValuationFactId.HasValue)
            return "Reverse earlier valuation";
        if (fact.StockPostingId != originalPostingId)
            return "Revised valuation";
        return "Original";
    }

    private static string DescribeCostMethod(string? method) =>
        (method ?? string.Empty).Trim().ToUpperInvariant() switch
        {
            StockCostMethods.MovingAverage => "Moving weighted average",
            StockCostMethods.Fifo => "FIFO",
            StockCostMethods.Standard => "Standard cost",
            "MIXED" => "Mixed methods",
            _ => string.IsNullOrWhiteSpace(method) ? "Unknown" : method.Trim()
        };

    private static string DescribeMovementCode(string? code) =>
        (code ?? string.Empty).Trim().ToUpperInvariant() switch
        {
            "RECEIPT_IN" => "Receipt in",
            "ISSUE_OUT" => "Issue out",
            "SALE_OUT" => "Sales issue",
            "SALE_RETURN_IN" => "Sales return",
            "TRANSFER_OUT" => "Transfer out",
            "TRANSFER_IN" => "Transfer in",
            "ADJUST_IN" => "Value increase",
            "ADJUST_OUT" => "Value decrease",
            "STANDARD_REVALUE_IN" => "Standard revaluation increase",
            "STANDARD_REVALUE_OUT" => "Standard revaluation decrease",
            "COST_METHOD_CUTOVER_OUT" => "Method cutover out",
            "COST_METHOD_CUTOVER_IN" => "Method cutover in",
            _ => string.IsNullOrWhiteSpace(code) ? "Movement" : code.Trim().Replace('_', ' ')
        };

    private static DateTime ConvertUtcToCompanyLocal(DateTime utc, TimeZoneInfo zone)
    {
        var normalized = utc.Kind == DateTimeKind.Utc ? utc : DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        return TimeZoneInfo.ConvertTimeFromUtc(normalized, zone);
    }

    private static (string ItemCode, DateTime FromDate, DateTime ToDate, bool UsedDefaultFrom, string? Error) ValidateItemAndDates(
        string? rawItemCode, DateTime? rawFrom, DateTime? rawTo, DateTime today)
    {
        var item = (rawItemCode ?? string.Empty).Trim();
        if (item.Length == 0)
            return (string.Empty, default, default, false, "Select an item before running Item Cost Inquiry.");

        var to = (rawTo ?? today).Date;
        var usedDefaultFrom = rawFrom is null;
        var from = (rawFrom ?? new DateTime(to.Year, to.Month, 1)).Date;

        if (to > today)
            return (item, from, to, usedDefaultFrom, $"End date ({to:dd/MM/yyyy}) cannot be after company today ({today:dd/MM/yyyy}).");
        if (from > to)
            return (item, from, to, usedDefaultFrom, $"Start date ({from:dd/MM/yyyy}) cannot be after end date ({to:dd/MM/yyyy}).");

        return (item, from, to, usedDefaultFrom, null);
    }

    private static ItemCostAppliedFilters BuildAppliedFilters(
        string company, string branch, string itemCode, string? itemDesc, bool isActive,
        string baseUom, DateTime fromDate, DateTime toDate,
        string? warehouse, string? document, string? movement, string? method, string? lot,
        bool correctionsOnly, int page, int pageSize)
    {
        var hasDisplayFilters = warehouse is not null || document is not null || movement is not null
                                || method is not null || lot is not null || correctionsOnly;
        return new ItemCostAppliedFilters(
            company, branch, itemCode, itemDesc, isActive, baseUom, fromDate, toDate,
            warehouse, document, movement, method, lot, correctionsOnly, page, pageSize, hasDisplayFilters);
    }

    private static ItemCostSummaryBlock BuildEmptySummary(
        CompanyContext companyInfo, string itemCode, string branch, DateTime toDate,
        DateTime? closedThrough, DateTime epochStart, bool rangeClamped,
        string status, string badge, string reason, string nextAction) =>
        new(
            companyInfo.CurrencyCode, companyInfo.CurrencySymbol,
            "NONE", "No ledger evidence", null, null, false,
            status, badge, reason, nextAction, false,
            0m, null, 0m, null, 0m, null, null, null, null, 0m, 0m, null,
            null, null, null, closedThrough,
            closedThrough.HasValue ? $"Closed through {closedThrough.Value:dd/MM/yyyy}" : "Open period",
            epochStart, rangeClamped,
            $"As of {toDate:dd/MM/yyyy}",
            $"{branch} · {itemCode} · {toDate:yyyy-MM-dd}");

    private static ItemCostInquiryOutcome<T> FailAuth<T>(AuthContext auth) =>
        ItemCostInquiryOutcome<T>.Fail(
            auth.StatusCode,
            auth.Error ?? "Not authorized.",
            auth.Guidance,
            auth.CanOpenStockCard,
            auth.CanOpenInventoryValue);

    private static ItemCostInquiryOutcome<T> DeniedOutcome<T>(bool canStockCard, bool canInvValue) =>
        ItemCostInquiryOutcome<T>.Fail(
            ItemCostInquiryStatuses.AccessDenied,
            "Access permissions changed while loading. Reopen the screen.",
            canOpenStockCard: canStockCard,
            canOpenInventoryValue: canInvValue);

    private static bool NeedsSixDecimals(decimal value) =>
        decimal.Round(value, 2, MidpointRounding.AwayFromZero) != StockLedgerPrecision.Money(value);

    private static string FormatMoney(decimal amount, string symbol, int decimals) =>
        $"{symbol}{amount.ToString($"N{decimals}", CultureInfo.InvariantCulture)}";

    private static string FormatSignedMoney(decimal amount, string symbol, int decimals)
    {
        var sign = amount > 0m ? "+" : amount < 0m ? "-" : string.Empty;
        return $"{sign}{symbol}{Math.Abs(amount).ToString($"N{decimals}", CultureInfo.InvariantCulture)}";
    }

    private static string FormatSignedQty(decimal qty) =>
        qty > 0m ? $"+{qty:0.######}" : qty < 0m ? $"{qty:0.######}" : "0";

    private static string ResolveEffectiveRowStatus(ExactItemValuationRow? row)
    {
        if (row is null)
            return "RESOLVED";

        // Before an item's first receipt in the active V2 epoch, a later-created IvBalLoc pile
        // projects to 0 physical qty with no pool rows yet; that is a proven zero balance, not unresolved.
        if (!row.HasPoolEvidence
            && Math.Abs(row.PhysicalQty) <= QuantityTolerance
            && Math.Abs(row.AuthoritativeQty) <= QuantityTolerance
            && row.AuthoritativeValue == 0m)
        {
            return "RESOLVED";
        }

        return row.ValuationStatus;
    }

    private static string NormalizeCode(string? value) =>
        (value ?? string.Empty).Trim().ToUpperInvariant();

    private static string? NormalizeNullable(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    #endregion

    #region Internal Records

    private sealed record AuthContext(
        bool Succeeded,
        string StatusCode,
        string? Error,
        string? Guidance,
        string? CompanyCode,
        string? BranchCode,
        bool CanOpenStockCard,
        bool CanOpenInventoryValue,
        bool CanExport);

    private sealed record EpochCheck(bool Succeeded, long ActiveEpochId, DateTime EffectiveFrom, string? Error);

    private sealed record CompanyContext(
        string CurrencyCode,
        string CurrencySymbol,
        string TimeZoneId,
        string TimeZoneLabel,
        TimeZoneInfo TimeZone);

    private sealed record InternalReadOutcome<T>(
        bool Succeeded,
        string StatusCode,
        string? Message,
        string? Guidance,
        DateTime? SuggestedFromDate,
        T? Value)
    {
        public static InternalReadOutcome<T> Ok(T value) =>
            new(true, ItemCostInquiryStatuses.Ok, null, null, null, value);

        public static InternalReadOutcome<T> Fail(string statusCode, string message, string? guidance = null, DateTime? suggestedFrom = null) =>
            new(false, statusCode, message, guidance, suggestedFrom, default);
    }

    private sealed record FactProjection(
        long Id,
        long StockPostingId,
        long PostingSequence,
        DateTime PostedAtUtc,
        string PostedBy,
        string PostingRole,
        int DocumentRevision,
        string PostingSourceDocumentType,
        string PostingSourceDocumentId,
        string PostingSourceDocumentNo,
        DateTime PostingEffectiveAt,
        int PostingLineNo,
        int SplitOrdinal,
        DateTime EffectiveAt,
        string SourceDocumentType,
        string SourceDocumentId,
        string SourceDocumentNo,
        string? SourceDocumentLine,
        string ItemCode,
        string BaseUom,
        string? WarehouseCode,
        string? LotNo,
        string MovementCode,
        int Direction,
        decimal BaseQty,
        string CostMethod,
        decimal UnitCost,
        decimal CostAmount,
        string? TransactionCurrency,
        decimal? TransactionCostAmount,
        decimal? ExchangeRate,
        string? BaseCurrency,
        decimal BaseCostAmount,
        string ValuationSource,
        string ValuationStatus,
        int ValuationVersion,
        int? InventoryHistoryId,
        long? OriginalValuationFactId,
        long? ReversesValuationFactId,
        int? HistoryBatchNo,
        string? HistoryTrxType,
        string? HistoryEntryRole,
        string? HistoryDoNo,
        string? HistoryInvNo,
        decimal? HistoryUnitPrice);

    private sealed record MovementGroupInternal(
        string GroupKey,
        StockReplayEventKey SortKey,
        FactProjection OriginalFact,
        FactProjection LatestFact,
        List<FactProjection> Facts,
        ItemCostMovementRow Row)
    {
        public decimal BeforeQty { get; init; }
        public decimal BeforeValue { get; init; }
        public decimal AfterQty { get; init; }
        public decimal AfterValue { get; init; }
        public decimal? OriginalAmount { get; init; }
        public decimal? RevisedAmount { get; init; }
    }

    private sealed record SnapshotBundle(
        ItemCostInquiryPage Page,
        string StatusCode,
        string? Message,
        string? Guidance,
        DateTime? SuggestedFromDate,
        string DataStamp,
        CompanyContext Company,
        List<MovementGroupInternal> AllGroups,
        IReadOnlyList<ItemCostMovementRow> FilteredRows,
        decimal OpeningQty,
        decimal OpeningValue,
        decimal ClosingQty,
        decimal ClosingValue,
        bool MoneyAuthoritative,
        long ActiveEpochId);

    #endregion
}
