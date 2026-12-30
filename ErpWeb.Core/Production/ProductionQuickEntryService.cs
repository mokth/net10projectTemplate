using System.Globalization;
using System.Text.Json;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Quality;
using ErpWeb.Core.Services;
using ErpWeb.Core.Settings;
using ErpWeb.Core.StockLedger;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Planning;
using ErpWeb.Model.Entities.Production;
using ErpWeb.Model.Entities.Quality;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ErpWeb.Core.Production;

/// <summary>
/// Scoped workflow coordinator for Production Quick Entry (Daily Output + Finished Goods Receipt).
/// Thin orchestration over existing <see cref="IProductionOutputService"/> and
/// <see cref="IProductionFinishedGoodReceiptService"/>: never writes directly to stock ledger,
/// balances, WIP pools, CostLayer, valuation, QA, or transaction tables.
/// </summary>
public sealed class ProductionQuickEntryService : IProductionQuickEntryService
{
    public const int MaxActionsPerBatch = 100;
    public const int MaxLinesPerFgReceipt = 200;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false
    };

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IInventoryTenantContext _tenant;
    private readonly IAccessRightService _access;
    private readonly ICurrentDateService _clock;
    private readonly IProductionOutputService _outputs;
    private readonly IProductionFinishedGoodReceiptService _fgReceipts;
    private readonly IAppSettingService _settings;
    private readonly ILogger<ProductionQuickEntryService>? _logger;

    public ProductionQuickEntryService(
        IDbContextFactory<AppDbContext> dbFactory,
        IInventoryTenantContext tenant,
        IAccessRightService access,
        ICurrentDateService clock,
        IProductionOutputService outputs,
        IProductionFinishedGoodReceiptService fgReceipts,
        IAppSettingService settings,
        ILogger<ProductionQuickEntryService>? logger = null)
    {
        _dbFactory = dbFactory ?? throw new ArgumentNullException(nameof(dbFactory));
        _tenant = tenant ?? throw new ArgumentNullException(nameof(tenant));
        _access = access ?? throw new ArgumentNullException(nameof(access));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _outputs = outputs ?? throw new ArgumentNullException(nameof(outputs));
        _fgReceipts = fgReceipts ?? throw new ArgumentNullException(nameof(fgReceipts));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _logger = logger;
    }

    public async Task<IvMasterOperationResult<ProductionQuickEntryCapabilities>> GetCapabilitiesAsync(
        CancellationToken cancellationToken = default)
    {
        var scope = _tenant.TryBranchScope();
        if (scope is null)
            return IvMasterOperationResult<ProductionQuickEntryCapabilities>.Fail(
                IvMasterErrorCode.InvalidScope, "A company and branch scope is required.");

        var featureEnabled = await IsFeatureEnabledAsync(cancellationToken);
        var canAccessQuick = await _access.CanAsync(MenuCodes.PlanningProductionQuickEntry, PermissionCodes.Access, cancellationToken);
        var canSupervise = canAccessQuick
            && await _access.CanAsync(MenuCodes.PlanningProductionQuickEntry, PermissionCodes.Approve, cancellationToken);

        var canDailyAccess = await _access.CanAsync(MenuCodes.PlanningDailyProduction, PermissionCodes.Access, cancellationToken);
        var canDailyAdd = canDailyAccess && await _access.CanAsync(MenuCodes.PlanningDailyProduction, PermissionCodes.Add, cancellationToken);
        var canDailyEdit = canDailyAccess && await _access.CanAsync(MenuCodes.PlanningDailyProduction, PermissionCodes.Edit, cancellationToken);
        var canDailyPost = canDailyAccess && await _access.CanAsync(MenuCodes.PlanningDailyProduction, PermissionCodes.Post, cancellationToken);

        var canFgAccess = await _access.CanAsync(MenuCodes.PlanningFinishedGoodReceipt, PermissionCodes.Access, cancellationToken);
        var canFgAdd = canFgAccess && await _access.CanAsync(MenuCodes.PlanningFinishedGoodReceipt, PermissionCodes.Add, cancellationToken);
        var canFgEdit = canFgAccess && await _access.CanAsync(MenuCodes.PlanningFinishedGoodReceipt, PermissionCodes.Edit, cancellationToken);
        var canFgPost = canFgAccess && await _access.CanAsync(MenuCodes.PlanningFinishedGoodReceipt, PermissionCodes.Post, cancellationToken);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var (dailyQaBlocked, dailyQaMsg, fgQaBlocked, fgQaMsg) = await EvaluateQaGateStatusAsync(db, scope.CompanyCode, cancellationToken);

        return IvMasterOperationResult<ProductionQuickEntryCapabilities>.Ok(new ProductionQuickEntryCapabilities
        {
            FeatureEnabled = featureEnabled,
            CanAccessQuickEntry = canAccessQuick,
            CanSuperviseBranch = canSupervise,
            CanDailyAccess = canDailyAccess,
            CanDailyAdd = canDailyAdd,
            CanDailyEdit = canDailyEdit,
            CanDailyPost = canDailyPost,
            CanFgAccess = canFgAccess,
            CanFgAdd = canFgAdd,
            CanFgEdit = canFgEdit,
            CanFgPost = canFgPost,
            DailyQaGateBlocked = dailyQaBlocked,
            DailyQaGateMessage = dailyQaMsg,
            FgQaGateBlocked = fgQaBlocked,
            FgQaGateMessage = fgQaMsg,
            DefaultBusinessDate = _clock.Now,
            MaxActionsPerBatch = MaxActionsPerBatch,
            MaxLinesPerFgReceipt = MaxLinesPerFgReceipt,
        });
    }

    public async Task<IvMasterOperationResult<QuickEntryWorkingDraftDto?>> GetWorkingDraftAsync(
        string draftKind, CancellationToken cancellationToken = default)
    {
        if (!IsValidDocumentKind(draftKind))
            return IvMasterOperationResult<QuickEntryWorkingDraftDto?>.Fail(IvMasterErrorCode.Validation, "Invalid draft kind.");
        if (!await CanAccessQuickEntryKindAsync(draftKind, cancellationToken))
            return IvMasterOperationResult<QuickEntryWorkingDraftDto?>.Fail(IvMasterErrorCode.AccessDenied, "Access denied.");

        var scope = WriteScope();
        if (scope is null)
            return IvMasterOperationResult<QuickEntryWorkingDraftDto?>.Fail(IvMasterErrorCode.InvalidScope, "A company, branch and user scope is required.");

        var owner = TruncateUser(scope.UserId);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var row = await db.ProductionQuickEntryWorkingDrafts.AsNoTracking()
            .SingleOrDefaultAsync(x =>
                x.CompanyCode == scope.CompanyCode
                && x.BranchCode == scope.BranchCode
                && x.OwnerUserId == owner
                && x.DraftKind == draftKind, cancellationToken);
        if (row is null)
            return IvMasterOperationResult<QuickEntryWorkingDraftDto?>.Ok(null);

        return IvMasterOperationResult<QuickEntryWorkingDraftDto?>.Ok(
            new QuickEntryWorkingDraftDto(row.DraftKind, row.PayloadJson, row.UpdatedDate));
    }

    public async Task<IvMasterOperationResult<QuickEntryWorkingDraftDto>> SaveWorkingDraftAsync(
        string draftKind, string payloadJson, CancellationToken cancellationToken = default)
    {
        if (!IsValidDocumentKind(draftKind))
            return IvMasterOperationResult<QuickEntryWorkingDraftDto>.Fail(IvMasterErrorCode.Validation, "Invalid draft kind.");
        if (!await IsFeatureEnabledAsync(cancellationToken))
            return IvMasterOperationResult<QuickEntryWorkingDraftDto>.Fail(IvMasterErrorCode.Validation, "Production Quick Entry is not enabled for this company or branch.");
        if (!await CanAccessQuickEntryKindAsync(draftKind, cancellationToken))
            return IvMasterOperationResult<QuickEntryWorkingDraftDto>.Fail(IvMasterErrorCode.AccessDenied, "Access denied.");
        if (string.IsNullOrWhiteSpace(payloadJson))
            return IvMasterOperationResult<QuickEntryWorkingDraftDto>.Fail(IvMasterErrorCode.Validation, "Working draft payload is required.");

        var scope = WriteScope();
        if (scope is null)
            return IvMasterOperationResult<QuickEntryWorkingDraftDto>.Fail(IvMasterErrorCode.InvalidScope, "A company, branch and user scope is required.");

        var owner = TruncateUser(scope.UserId);
        var now = _clock.Now;
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var existing = await db.ProductionQuickEntryWorkingDrafts
            .SingleOrDefaultAsync(x =>
                x.CompanyCode == scope.CompanyCode
                && x.BranchCode == scope.BranchCode
                && x.OwnerUserId == owner
                && x.DraftKind == draftKind, cancellationToken);
        if (existing is null)
        {
            existing = new ProductionQuickEntryWorkingDraft
            {
                CompanyCode = scope.CompanyCode,
                BranchCode = scope.BranchCode!,
                OwnerUserId = owner,
                DraftKind = draftKind,
                PayloadJson = payloadJson,
                UpdatedDate = now,
                RowVersion = db.Database.IsSqlServer() ? [] : [0, 0, 0, 0, 0, 0, 0, 1],
            };
            db.ProductionQuickEntryWorkingDrafts.Add(existing);
        }
        else
        {
            existing.PayloadJson = payloadJson;
            existing.UpdatedDate = now;
            if (!db.Database.IsSqlServer())
                existing.RowVersion = AdvanceRowVersion(existing.RowVersion);
        }

        await db.SaveChangesAsync(cancellationToken);
        return IvMasterOperationResult<QuickEntryWorkingDraftDto>.Ok(
            new QuickEntryWorkingDraftDto(existing.DraftKind, existing.PayloadJson, existing.UpdatedDate));
    }

    public async Task<IvMasterOperationResult<bool>> AbandonWorkingDraftAsync(
        string draftKind, CancellationToken cancellationToken = default)
    {
        if (!IsValidDocumentKind(draftKind))
            return IvMasterOperationResult<bool>.Fail(IvMasterErrorCode.Validation, "Invalid draft kind.");
        if (!await CanAccessQuickEntryKindAsync(draftKind, cancellationToken))
            return IvMasterOperationResult<bool>.Fail(IvMasterErrorCode.AccessDenied, "Access denied.");

        var scope = WriteScope();
        if (scope is null)
            return IvMasterOperationResult<bool>.Fail(IvMasterErrorCode.InvalidScope, "A company, branch and user scope is required.");

        var owner = TruncateUser(scope.UserId);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var existing = await db.ProductionQuickEntryWorkingDrafts
            .SingleOrDefaultAsync(x =>
                x.CompanyCode == scope.CompanyCode
                && x.BranchCode == scope.BranchCode
                && x.OwnerUserId == owner
                && x.DraftKind == draftKind, cancellationToken);
        if (existing is not null)
        {
            db.ProductionQuickEntryWorkingDrafts.Remove(existing);
            await db.SaveChangesAsync(cancellationToken);
        }

        return IvMasterOperationResult<bool>.Ok(true);
    }

    public async Task<IvMasterOperationResult<IReadOnlyList<QuickEntryDuplicateWarning>>> CheckDailyDuplicateWarningsAsync(
        IReadOnlyList<QuickEntryDailyDuplicateCheckRow> rows, CancellationToken cancellationToken = default)
    {
        if (!await CanAccessQuickEntryKindAsync(ProductionQuickEntryDocumentKinds.DailyOutput, cancellationToken))
            return IvMasterOperationResult<IReadOnlyList<QuickEntryDuplicateWarning>>.Fail(IvMasterErrorCode.AccessDenied, "Access denied.");

        var scope = _tenant.TryBranchScope();
        if (scope is null)
            return IvMasterOperationResult<IReadOnlyList<QuickEntryDuplicateWarning>>.Fail(IvMasterErrorCode.InvalidScope, "A company and branch scope is required.");

        if (rows is null || rows.Count == 0)
            return IvMasterOperationResult<IReadOnlyList<QuickEntryDuplicateWarning>>.Ok([]);

        var opIds = rows.Select(x => x.WorkOrderOperationId).Where(x => x > 0).Distinct().ToArray();
        if (opIds.Length == 0)
            return IvMasterOperationResult<IReadOnlyList<QuickEntryDuplicateWarning>>.Ok([]);

        var minDate = rows.Min(x => x.ProductionDate.Date);
        var maxDateExclusive = rows.Max(x => x.ProductionDate.Date).AddDays(1);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var candidates = await db.ProductionOutputs.AsNoTracking()
            .Where(x => x.CompanyCode == scope.CompanyCode
                && x.BranchCode == scope.BranchCode
                && x.DeletedAtUtc == null
                && opIds.Contains(x.WorkOrderOperationId)
                && (x.Status == ProductionOutputStatuses.New
                    || (x.Status == ProductionOutputStatuses.Posted
                        && x.ProductionDate >= minDate
                        && x.ProductionDate < maxDateExclusive)))
            .OrderByDescending(x => x.Uid)
            .Take(200)
            .Select(x => new
            {
                x.Uid,
                x.WorkOrderOperationId,
                x.DocumentNo,
                x.Status,
                x.ProductionDate,
                x.GoodQty,
                x.ScrapQty,
                x.RejectQty,
                x.HoldQty,
                x.ActualMachineCode
            })
            .ToListAsync(cancellationToken);

        var warnings = new List<QuickEntryDuplicateWarning>();
        foreach (var row in rows)
        {
            var day = row.ProductionDate.Date;
            foreach (var match in candidates.Where(c =>
                         c.WorkOrderOperationId == row.WorkOrderOperationId
                         && (c.Status == ProductionOutputStatuses.New || c.ProductionDate.Date == day)))
            {
                warnings.Add(new QuickEntryDuplicateWarning(
                    row.ClientRowKey,
                    row.WorkOrderOperationId,
                    match.Uid,
                    match.DocumentNo,
                    match.Status,
                    match.ProductionDate,
                    match.GoodQty,
                    match.ScrapQty,
                    match.RejectQty,
                    match.HoldQty,
                    match.ActualMachineCode));
            }
        }

        return IvMasterOperationResult<IReadOnlyList<QuickEntryDuplicateWarning>>.Ok(warnings);
    }

    public async Task<IvMasterOperationResult<QuickEntryBatchResult>> ExecuteDailyOutputBatchAsync(
        QuickEntryDailyBatchRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await IsFeatureEnabledAsync(cancellationToken))
            return IvMasterOperationResult<QuickEntryBatchResult>.Fail(
                IvMasterErrorCode.Validation, "Production Quick Entry is not enabled for this company or branch.");

        var scope = WriteScope();
        if (scope is null)
            return IvMasterOperationResult<QuickEntryBatchResult>.Fail(
                IvMasterErrorCode.InvalidScope, "A company, branch and user scope is required.");

        var mode = NormalizeMode(request.RequestedMode);
        if (mode is null)
            return IvMasterOperationResult<QuickEntryBatchResult>.Fail(IvMasterErrorCode.Validation, "Invalid batch execution mode.");

        if (!await _access.CanAsync(MenuCodes.PlanningProductionQuickEntry, PermissionCodes.Access, cancellationToken)
            || !await _access.CanAsync(MenuCodes.PlanningDailyProduction, PermissionCodes.Access, cancellationToken))
            return IvMasterOperationResult<QuickEntryBatchResult>.Fail(IvMasterErrorCode.AccessDenied, "Access denied.");

        var needsCreate = request.Rows.Any(r => IsEnteredDailyRow(r) && !r.ExistingOutputId.HasValue);
        var needsEdit = request.Rows.Any(r => IsEnteredDailyRow(r) && r.ExistingOutputId.HasValue && r.EditedAfterSave);
        var needsPost = mode is ProductionQuickEntryModes.PostOnly or ProductionQuickEntryModes.SaveAndPost;

        if (needsCreate && !await _access.CanAsync(MenuCodes.PlanningDailyProduction, PermissionCodes.Add, cancellationToken))
            return IvMasterOperationResult<QuickEntryBatchResult>.Fail(IvMasterErrorCode.AccessDenied, "Daily Production Add permission is required.");
        if (needsEdit && !await _access.CanAsync(MenuCodes.PlanningDailyProduction, PermissionCodes.Edit, cancellationToken))
            return IvMasterOperationResult<QuickEntryBatchResult>.Fail(IvMasterErrorCode.AccessDenied, "Daily Production Edit permission is required.");
        if (needsPost && !await _access.CanAsync(MenuCodes.PlanningDailyProduction, PermissionCodes.Post, cancellationToken))
            return IvMasterOperationResult<QuickEntryBatchResult>.Fail(IvMasterErrorCode.AccessDenied, "Daily Production Post permission is required.");

        var enteredRows = request.Rows
            .Select((row, idx) => (Row: row, OriginalIndex: idx))
            .Where(x => IsEnteredDailyRow(x.Row))
            .ToList();

        if (enteredRows.Count == 0)
            return IvMasterOperationResult<QuickEntryBatchResult>.Fail(
                IvMasterErrorCode.Validation, "Enter quantities for at least one row before submitting.");
        if (enteredRows.Count > MaxActionsPerBatch)
            return IvMasterOperationResult<QuickEntryBatchResult>.Fail(
                IvMasterErrorCode.Validation, $"A single Quick Entry batch is limited to {MaxActionsPerBatch} document actions.");

        foreach (var (row, _) in enteredRows)
        {
            if (row.GoodQty < 0m || row.ScrapQty < 0m || row.RejectQty < 0m || row.HoldQty < 0m)
                return IvMasterOperationResult<QuickEntryBatchResult>.Fail(
                    IvMasterErrorCode.Validation, "Negative quantities are not allowed.");
            if (row.WorkOrderOperationId <= 0)
                return IvMasterOperationResult<QuickEntryBatchResult>.Fail(
                    IvMasterErrorCode.Validation, "Every entered row must reference a valid Work Order operation.");
            if (row.ProductionDate == default)
                return IvMasterOperationResult<QuickEntryBatchResult>.Fail(
                    IvMasterErrorCode.Validation, "Every entered row must have an explicit production date/time.");
            if (mode == ProductionQuickEntryModes.PostOnly && !row.ExistingOutputId.HasValue)
                return IvMasterOperationResult<QuickEntryBatchResult>.Fail(
                    IvMasterErrorCode.Validation, "Post Selected requires already saved NEW Daily Production documents.");
            if (!row.UseStandardMaterials && (row.Materials is null || row.Materials.Count == 0))
                return IvMasterOperationResult<QuickEntryBatchResult>.Fail(
                    IvMasterErrorCode.Validation, "Material override rows must submit the complete material consumption set.");
        }

        // Resolve authoritative operation metadata (WO, stage/process sequence) in tenant scope so
        // dependency ordering cannot be spoofed by browser payload.
        var opIds = enteredRows.Select(x => x.Row.WorkOrderOperationId).Distinct().ToArray();
        await using var prepDb = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var opMeta = await prepDb.ProductionWorkOrderOperations.AsNoTracking()
            .Where(x => opIds.Contains(x.Uid)
                && x.WorkOrder != null
                && x.WorkOrder.CompanyCode == scope.CompanyCode
                && x.WorkOrder.BranchCode == scope.BranchCode
                && x.RouteStep != null)
            .Select(x => new
            {
                x.Uid,
                WorkOrderId = x.WorkOrder!.Uid,
                x.WorkOrder.WorkOrderNo,
                x.OperationCode,
                x.RouteStep!.WorkCentreCode,
                x.RouteStep.StageSequence,
                x.ProcessSequence,
                x.IsFinalOperation,
                x.RouteStep.OutputType
            })
            .ToDictionaryAsync(x => x.Uid, cancellationToken);

        foreach (var (row, _) in enteredRows)
        {
            if (!opMeta.ContainsKey(row.WorkOrderOperationId))
                return IvMasterOperationResult<QuickEntryBatchResult>.Fail(
                    IvMasterErrorCode.Validation, $"Work Order operation {row.WorkOrderOperationId} is not valid for the current company/branch.");
        }

        // Preserve user order across independent WOs, while ordering rows within the same WO
        // by StageSequence -> ProcessSequence -> original index so prerequisites run first.
        var woFirstOrder = new Dictionary<long, int>();
        foreach (var item in enteredRows)
        {
            var woId = opMeta[item.Row.WorkOrderOperationId].WorkOrderId;
            woFirstOrder.TryAdd(woId, item.OriginalIndex);
        }

        var orderedRows = enteredRows
            .OrderBy(x => woFirstOrder[opMeta[x.Row.WorkOrderOperationId].WorkOrderId])
            .ThenBy(x => opMeta[x.Row.WorkOrderOperationId].StageSequence)
            .ThenBy(x => opMeta[x.Row.WorkOrderOperationId].ProcessSequence)
            .ThenBy(x => x.OriginalIndex)
            .ToList();

        var now = _clock.Now;
        var user = TruncateUser(scope.UserId);
        var batch = new ProductionQuickEntryBatch
        {
            BatchKey = Guid.NewGuid().ToString("N"),
            CompanyCode = scope.CompanyCode,
            BranchCode = scope.BranchCode!,
            BatchKind = ProductionQuickEntryDocumentKinds.DailyOutput,
            Status = ProductionQuickEntryBatchStatuses.Running,
            EffectiveDate = request.SessionEffectiveDate == default ? now : request.SessionEffectiveDate,
            ShiftCode = Normalize(request.ShiftCode),
            WorkCentreCode = Normalize(request.WorkCentreCode),
            DefaultOperatorCode = Normalize(request.DefaultOperatorCode),
            RequestedMode = mode,
            TotalActions = orderedRows.Count,
            CreatedDate = now,
            CreatedBy = user,
            RowVersion = prepDb.Database.IsSqlServer() ? [] : [0, 0, 0, 0, 0, 0, 0, 1],
        };

        var seq = 0;
        var seenCreateTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var preparedTokens = new List<(QuickEntryDailyRowCommand Row, string CreateToken, bool IsNewCreate)>(orderedRows.Count);
        foreach (var (row, _) in orderedRows)
        {
            var isNewCreate = !row.ExistingOutputId.HasValue;
            // Existing-document follow-up batches (PostOnly / update+post) already have an authoritative
            // document ID and never call CreateWithDurableIntentAsync; give each action its own unique
            // action token so UQ_PrQuickEntryAction_CreateRequest never collides with the prior create batch.
            var createToken = isNewCreate
                ? (row.CreateRequestId == Guid.Empty ? Guid.NewGuid() : row.CreateRequestId).ToString("N")
                : Guid.NewGuid().ToString("N");
            if (!seenCreateTokens.Add(createToken))
                createToken = Guid.NewGuid().ToString("N");
            preparedTokens.Add((row, createToken, isNewCreate));
        }

        var newCreateTokens = preparedTokens.Where(x => x.IsNewCreate).Select(x => x.CreateToken).ToList();
        if (newCreateTokens.Count > 0)
        {
            var prior = await prepDb.ProductionQuickEntryActions.AsNoTracking()
                .Where(x => x.CompanyCode == scope.CompanyCode
                    && x.BranchCode == scope.BranchCode
                    && x.DocumentKind == ProductionQuickEntryDocumentKinds.DailyOutput
                    && newCreateTokens.Contains(x.CreateRequestId))
                .Select(x => new { x.BatchId, x.Uid, x.WorkOrderNo, x.OperationCode, x.Status })
                .FirstOrDefaultAsync(cancellationToken);
            if (prior is not null)
            {
                return IvMasterOperationResult<QuickEntryBatchResult>.Fail(
                    IvMasterErrorCode.Concurrency,
                    $"Row {prior.WorkOrderNo} / {prior.OperationCode} is already tracked in Batch #{prior.BatchId} (Action #{prior.Uid}, status {prior.Status}). Open Pending / Results to reconcile or retry it, or click Load Jobs / Abandon Draft to enter a new row.");
            }
        }

        foreach (var (row, createToken, _) in preparedTokens)
        {
            var meta = opMeta[row.WorkOrderOperationId];

            var frozen = new FrozenDailyOutputPayload
            {
                WorkOrderOperationId = row.WorkOrderOperationId,
                CreateRequestId = createToken,
                ProductionDate = row.ProductionDate,
                ShiftCode = Normalize(row.ShiftCode),
                ActualMachineCode = Normalize(row.ActualMachineCode),
                OperatorCode = Normalize(row.OperatorCode),
                GoodQty = IvQty.Round(row.GoodQty),
                ScrapQty = IvQty.Round(row.ScrapQty),
                RejectQty = IvQty.Round(row.RejectQty),
                HoldQty = IvQty.Round(row.HoldQty),
                OutputLotNo = (row.OutputLotNo ?? string.Empty).Trim(),
                UseStandardMaterials = row.UseStandardMaterials,
                Materials = row.UseStandardMaterials ? [] : (row.Materials ?? []).ToList(),
                EditedAfterSave = row.EditedAfterSave,
            };
            var payloadJson = JsonSerializer.Serialize(frozen, JsonOptions);
            var payloadHash = StockPostingFingerprint.Create(frozen, new { }).RequestFingerprint;

            batch.Actions.Add(new ProductionQuickEntryAction
            {
                ActionKey = Guid.NewGuid().ToString("N"),
                ClientRowKey = (row.ClientRowKey == Guid.Empty ? Guid.NewGuid() : row.ClientRowKey).ToString("N"),
                SequenceNo = ++seq,
                CompanyCode = scope.CompanyCode,
                BranchCode = scope.BranchCode!,
                DocumentKind = ProductionQuickEntryDocumentKinds.DailyOutput,
                WorkOrderId = meta.WorkOrderId,
                WorkOrderNo = meta.WorkOrderNo,
                WorkOrderOperationId = meta.Uid,
                OperationCode = meta.OperationCode,
                WorkCentreCode = meta.WorkCentreCode,
                StageSequence = meta.StageSequence,
                ProcessSequence = meta.ProcessSequence,
                EffectiveDate = row.ProductionDate,
                FrozenPayloadJson = payloadJson,
                PayloadHash = payloadHash,
                Status = row.ExistingOutputId.HasValue
                    ? ProductionQuickEntryActionStatuses.DraftSaved
                    : ProductionQuickEntryActionStatuses.Prepared,
                CreateRequestId = createToken,
                AuthoritativeDocumentId = row.ExistingOutputId,
                ConfirmedDocumentRevision = row.ExpectedDocumentRevision,
                ConfirmedRowVersion = row.ExpectedRowVersion is { Length: > 0 } ? row.ExpectedRowVersion.ToArray() : null,
                CurrentDocumentRevision = row.ExpectedDocumentRevision,
                CurrentRowVersion = row.ExpectedRowVersion is { Length: > 0 } ? row.ExpectedRowVersion.ToArray() : null,
                CreatedDate = now,
                CreatedBy = user,
                RowVersion = prepDb.Database.IsSqlServer() ? [] : [0, 0, 0, 0, 0, 0, 0, 1],
            });
        }

        prepDb.ProductionQuickEntryBatches.Add(batch);
        try
        {
            await prepDb.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex)
        {
            _logger.LogWarning(ex, "Quick Entry Daily Output batch creation hit a duplicate create token or database constraint.");
            return IvMasterOperationResult<QuickEntryBatchResult>.Fail(
                IvMasterErrorCode.Concurrency,
                "One or more submitted rows already belong to an existing Quick Entry batch. Open Pending / Results to reconcile or retry, or reload jobs before retrying.");
        }

        var actionIds = batch.Actions.OrderBy(x => x.SequenceNo).Select(x => x.Uid).ToList();
        var warningsByAction = new Dictionary<long, List<string>>();
        var failedPrerequisiteByWo = new Dictionary<long, (int Stage, int Process, string Reason)>();
        var postedFinalFgWos = new HashSet<long>();

        foreach (var actionId in actionIds)
        {
            if (cancellationToken.IsCancellationRequested)
                break;

            var actionSnapshot = await LoadActionNoTrackingAsync(scope, actionId, cancellationToken);
            if (actionSnapshot is null) continue;

            // Stop downstream dependent stage/process on same WO if a predecessor failed or is unknown.
            if (failedPrerequisiteByWo.TryGetValue(actionSnapshot.WorkOrderId, out var failedPrereq)
                && (actionSnapshot.StageSequence > failedPrereq.Stage
                    || (actionSnapshot.StageSequence == failedPrereq.Stage && actionSnapshot.ProcessSequence > failedPrereq.Process)))
            {
                await MarkActionSkippedByPrerequisiteAsync(scope, actionId, failedPrereq.Reason, cancellationToken);
                continue;
            }

            var outcome = await ExecuteSingleDailyActionAsync(
                scope,
                actionId,
                postAfterSave: needsPost,
                cancellationToken);
            if (outcome.Warnings.Count > 0)
                warningsByAction[actionId] = outcome.Warnings;

            if (outcome.Status is ProductionQuickEntryActionStatuses.ValidationFailed
                or ProductionQuickEntryActionStatuses.PostBlocked
                or ProductionQuickEntryActionStatuses.OutcomeUnknown
                or ProductionQuickEntryActionStatuses.NeedsManualReview
                or ProductionQuickEntryActionStatuses.DraftChanged
                or ProductionQuickEntryActionStatuses.Archived)
            {
                if (!failedPrerequisiteByWo.ContainsKey(actionSnapshot.WorkOrderId))
                {
                    failedPrerequisiteByWo[actionSnapshot.WorkOrderId] = (
                        actionSnapshot.StageSequence,
                        actionSnapshot.ProcessSequence,
                        $"Earlier operation {actionSnapshot.OperationCode} on {actionSnapshot.WorkOrderNo} did not complete ({outcome.Status}).");
                }
            }
            else if (outcome.Status == ProductionQuickEntryActionStatuses.Posted
                     && actionSnapshot.WorkOrderOperationId is long opId
                     && opMeta.TryGetValue(opId, out var meta)
                     && meta.IsFinalOperation
                     && string.Equals(meta.OutputType, PrRouteOutputTypes.FinishedGoods, StringComparison.OrdinalIgnoreCase))
            {
                postedFinalFgWos.Add(actionSnapshot.WorkOrderId);
            }
        }

        await RefreshBatchSummaryAsync(scope, batch.Uid, cancellationToken);
        var result = await BuildBatchResultAsync(scope, batch.Uid, refreshAuthoritativeState: false, warningsByAction, postedFinalFgWos.Order().ToList(), cancellationToken);
        return IvMasterOperationResult<QuickEntryBatchResult>.Ok(result!);
    }

    public async Task<IvMasterOperationResult<QuickEntryBatchResult>> ExecuteFgReceiptBatchAsync(
        QuickEntryFgBatchRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await IsFeatureEnabledAsync(cancellationToken))
            return IvMasterOperationResult<QuickEntryBatchResult>.Fail(
                IvMasterErrorCode.Validation, "Production Quick Entry is not enabled for this company or branch.");

        var scope = WriteScope();
        if (scope is null)
            return IvMasterOperationResult<QuickEntryBatchResult>.Fail(
                IvMasterErrorCode.InvalidScope, "A company, branch and user scope is required.");

        var mode = NormalizeMode(request.RequestedMode);
        if (mode is null || mode == ProductionQuickEntryModes.PostOnly)
            return IvMasterOperationResult<QuickEntryBatchResult>.Fail(
                IvMasterErrorCode.Validation, "Use SaveOnly or SaveAndPost for new FG Quick Receipt batches, or RetryBatchActionsAsync to post existing saved drafts.");

        if (!await _access.CanAsync(MenuCodes.PlanningProductionQuickEntry, PermissionCodes.Access, cancellationToken)
            || !await _access.CanAsync(MenuCodes.PlanningFinishedGoodReceipt, PermissionCodes.Access, cancellationToken))
            return IvMasterOperationResult<QuickEntryBatchResult>.Fail(IvMasterErrorCode.AccessDenied, "Access denied.");

        var needsPost = mode == ProductionQuickEntryModes.SaveAndPost;
        if (!await _access.CanAsync(MenuCodes.PlanningFinishedGoodReceipt, PermissionCodes.Add, cancellationToken))
            return IvMasterOperationResult<QuickEntryBatchResult>.Fail(IvMasterErrorCode.AccessDenied, "Finished Good Receipt Add permission is required.");
        if (needsPost && !await _access.CanAsync(MenuCodes.PlanningFinishedGoodReceipt, PermissionCodes.Post, cancellationToken))
            return IvMasterOperationResult<QuickEntryBatchResult>.Fail(IvMasterErrorCode.AccessDenied, "Finished Good Receipt Post permission is required.");
        if (needsPost && !request.OperatorConfirmedPhysicalHandover)
            return IvMasterOperationResult<QuickEntryBatchResult>.Fail(
                IvMasterErrorCode.Validation, "Confirm actual physical handover quantities and destinations before posting Finished Goods receipts.");

        var enteredLines = request.Lines.Where(x => x.Quantity > 0m).ToList();
        if (enteredLines.Count == 0)
            return IvMasterOperationResult<QuickEntryBatchResult>.Fail(
                IvMasterErrorCode.Validation, "Enter a positive receipt quantity for at least one source lot.");
        if (request.Lines.Any(x => x.Quantity < 0m))
            return IvMasterOperationResult<QuickEntryBatchResult>.Fail(
                IvMasterErrorCode.Validation, "Negative receipt quantities are not allowed.");
        if (request.EffectiveDate == default && enteredLines.Any(x => !x.EffectiveDate.HasValue || x.EffectiveDate.Value == default))
            return IvMasterOperationResult<QuickEntryBatchResult>.Fail(
                IvMasterErrorCode.Validation, "An explicit receipt effective date/time is required.");

        // Validate source lots belong to current tenant/branch and resolve authoritative WorkOrderId/WorkOrderNo.
        var lotIds = enteredLines.Select(x => x.ProductionBalLotId).Distinct().ToArray();
        await using var prepDb = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var lotMeta = await prepDb.ProductionBalLots.AsNoTracking()
            .Where(x => lotIds.Contains(x.Uid)
                && x.CompanyCode == scope.CompanyCode
                && x.BranchCode == scope.BranchCode
                && x.WorkOrder != null)
            .Select(x => new
            {
                x.Uid,
                x.WorkOrderId,
                x.WorkOrder!.WorkOrderNo,
                x.WorkCentreCode
            })
            .ToDictionaryAsync(x => x.Uid, cancellationToken);

        foreach (var line in enteredLines)
        {
            if (!lotMeta.ContainsKey(line.ProductionBalLotId))
                return IvMasterOperationResult<QuickEntryBatchResult>.Fail(
                    IvMasterErrorCode.Validation, $"Production balance lot {line.ProductionBalLotId} was not found in the current company/branch.");
            if (string.IsNullOrWhiteSpace(line.Warehouse))
                return IvMasterOperationResult<QuickEntryBatchResult>.Fail(
                    IvMasterErrorCode.Validation, $"Select a destination warehouse for source lot {line.ProductionBalLotId}.");
        }

        // Group strictly by authoritative WorkOrderId + effective datetime + RefNo + Remarks,
        // then split deterministically into <= 200 line chunks per document.
        var groups = enteredLines
            .GroupBy(line =>
            {
                var meta = lotMeta[line.ProductionBalLotId];
                var effective = line.EffectiveDate ?? request.EffectiveDate;
                var refNo = (line.RefNo ?? request.RefNo ?? string.Empty).Trim();
                var remarks = (line.Remarks ?? request.Remarks ?? string.Empty).Trim();
                return (meta.WorkOrderId, meta.WorkOrderNo, EffectiveDate: effective, RefNo: refNo, Remarks: remarks);
            })
            .ToList();

        var plannedChunks = new List<(long WorkOrderId, string WorkOrderNo, string? WorkCentre, DateTime EffectiveDate, string RefNo, string Remarks, int ChunkIndex, string GroupKey, List<QuickEntryFgLineCommand> Lines)>();
        foreach (var group in groups)
        {
            var lines = group.ToList();
            for (var offset = 0; offset < lines.Count; offset += MaxLinesPerFgReceipt)
            {
                var chunkIndex = offset / MaxLinesPerFgReceipt;
                var chunkLines = lines.Skip(offset).Take(MaxLinesPerFgReceipt).ToList();
                var firstMeta = lotMeta[chunkLines[0].ProductionBalLotId];
                var groupKey = $"WO:{group.Key.WorkOrderId}|DT:{group.Key.EffectiveDate:yyyyMMddHHmmss}|C:{chunkIndex}";
                plannedChunks.Add((
                    group.Key.WorkOrderId,
                    group.Key.WorkOrderNo,
                    firstMeta.WorkCentreCode,
                    group.Key.EffectiveDate,
                    group.Key.RefNo,
                    group.Key.Remarks,
                    chunkIndex,
                    groupKey,
                    chunkLines));
            }
        }

        if (plannedChunks.Count > MaxActionsPerBatch)
            return IvMasterOperationResult<QuickEntryBatchResult>.Fail(
                IvMasterErrorCode.Validation, $"This selection expands to {plannedChunks.Count} FG receipts, exceeding the batch limit of {MaxActionsPerBatch}.");

        var now = _clock.Now;
        var user = TruncateUser(scope.UserId);
        var batch = new ProductionQuickEntryBatch
        {
            BatchKey = Guid.NewGuid().ToString("N"),
            CompanyCode = scope.CompanyCode,
            BranchCode = scope.BranchCode!,
            BatchKind = ProductionQuickEntryDocumentKinds.FgReceipt,
            Status = ProductionQuickEntryBatchStatuses.Running,
            EffectiveDate = request.EffectiveDate == default ? plannedChunks[0].EffectiveDate : request.EffectiveDate,
            DefaultWarehouseCode = Normalize(request.DefaultWarehouseCode),
            DefaultLocationCode = Normalize(request.DefaultLocationCode),
            RequestedMode = mode,
            TotalActions = plannedChunks.Count,
            CreatedDate = now,
            CreatedBy = user,
            RowVersion = prepDb.Database.IsSqlServer() ? [] : [0, 0, 0, 0, 0, 0, 0, 1],
        };

        var seq = 0;
        foreach (var chunk in plannedChunks)
        {
            var createGuid = Guid.NewGuid();
            var postGuid = Guid.NewGuid();
            var frozen = new FrozenFgReceiptPayload
            {
                WorkOrderId = chunk.WorkOrderId,
                EffectiveDate = chunk.EffectiveDate,
                RefNo = string.IsNullOrWhiteSpace(chunk.RefNo) ? null : chunk.RefNo,
                Remarks = string.IsNullOrWhiteSpace(chunk.Remarks) ? null : chunk.Remarks,
                CreateRequestId = createGuid,
                Lines = chunk.Lines.Select(l => new FinishedGoodReceiptLineInput
                {
                    ProductionBalLotId = l.ProductionBalLotId,
                    Quantity = IvQty.Round(l.Quantity),
                    Warehouse = l.Warehouse.Trim(),
                    Location = (l.Location ?? string.Empty).Trim(),
                    LotNo = string.IsNullOrWhiteSpace(l.LotNo) ? null : l.LotNo.Trim(),
                    ExpiryDate = l.ExpiryDate?.Date,
                }).ToList(),
            };
            var payloadJson = JsonSerializer.Serialize(frozen, JsonOptions);
            var payloadHash = StockPostingFingerprint.Create(frozen, new { }).RequestFingerprint;

            batch.Actions.Add(new ProductionQuickEntryAction
            {
                ActionKey = Guid.NewGuid().ToString("N"),
                ClientRowKey = (chunk.Lines[0].ClientRowKey == Guid.Empty ? Guid.NewGuid() : chunk.Lines[0].ClientRowKey).ToString("N"),
                SequenceNo = ++seq,
                CompanyCode = scope.CompanyCode,
                BranchCode = scope.BranchCode!,
                DocumentKind = ProductionQuickEntryDocumentKinds.FgReceipt,
                GroupKey = chunk.GroupKey,
                ChunkIndex = chunk.ChunkIndex,
                WorkOrderId = chunk.WorkOrderId,
                WorkOrderNo = chunk.WorkOrderNo,
                WorkCentreCode = chunk.WorkCentre,
                EffectiveDate = chunk.EffectiveDate,
                FrozenPayloadJson = payloadJson,
                PayloadHash = payloadHash,
                Status = ProductionQuickEntryActionStatuses.Prepared,
                CreateRequestId = createGuid.ToString("N"),
                PostRequestId = postGuid.ToString("N"),
                CreatedDate = now,
                CreatedBy = user,
                RowVersion = prepDb.Database.IsSqlServer() ? [] : [0, 0, 0, 0, 0, 0, 0, 1],
            });
        }

        prepDb.ProductionQuickEntryBatches.Add(batch);
        await prepDb.SaveChangesAsync(cancellationToken);

        var actionIds = batch.Actions.OrderBy(x => x.SequenceNo).Select(x => x.Uid).ToList();
        var warningsByAction = new Dictionary<long, List<string>>();
        foreach (var actionId in actionIds)
        {
            if (cancellationToken.IsCancellationRequested)
                break;

            var outcome = await ExecuteSingleFgActionAsync(scope, actionId, postAfterSave: needsPost, cancellationToken);
            if (outcome.Warnings.Count > 0)
                warningsByAction[actionId] = outcome.Warnings;
        }

        await RefreshBatchSummaryAsync(scope, batch.Uid, cancellationToken);
        var result = await BuildBatchResultAsync(scope, batch.Uid, refreshAuthoritativeState: false, warningsByAction, [], cancellationToken);
        return IvMasterOperationResult<QuickEntryBatchResult>.Ok(result!);
    }

    public async Task<IvMasterOperationResult<QuickEntryPrepareFgResult>> PrepareFgSourcesForWorkOrdersAsync(
        IReadOnlyList<long> workOrderIds, CancellationToken cancellationToken = default)
    {
        if (!await _access.CanAsync(MenuCodes.PlanningProductionQuickEntry, PermissionCodes.Access, cancellationToken)
            || !await _access.CanAsync(MenuCodes.PlanningFinishedGoodReceipt, PermissionCodes.Access, cancellationToken))
            return IvMasterOperationResult<QuickEntryPrepareFgResult>.Fail(IvMasterErrorCode.AccessDenied, "Access denied.");

        var scope = _tenant.TryBranchScope();
        if (scope is null)
            return IvMasterOperationResult<QuickEntryPrepareFgResult>.Fail(IvMasterErrorCode.InvalidScope, "A company and branch scope is required.");

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var (_, _, fgQaBlocked, fgQaMsg) = await EvaluateQaGateStatusAsync(db, scope.CompanyCode, cancellationToken);

        var distinctWoIds = (workOrderIds ?? []).Where(x => x > 0).Distinct().Take(50).ToArray();
        var items = new List<QuickEntryFgSourceItem>();
        foreach (var woId in distinctWoIds)
        {
            var page = await _fgReceipts.SearchSourcesAsync(new FinishedGoodSourceQuery
            {
                WorkOrderId = woId,
                Skip = 0,
                Take = 100
            }, cancellationToken);
            if (!page.Succeeded || page.Data is null)
                continue;

            foreach (var row in page.Data.Rows)
            {
                var isCostReady = string.Equals(row.Readiness, "Ready", StringComparison.OrdinalIgnoreCase);
                string label;
                string? detail;
                if (fgQaBlocked)
                {
                    label = "Posting blocked — contact administrator";
                    detail = fgQaMsg;
                }
                else if (isCostReady)
                {
                    label = "Source ready — verify receipt";
                    detail = null;
                }
                else
                {
                    label = "Posting checks pending";
                    detail = row.Readiness;
                }

                // Never expose cost values in Quick Entry operator rows.
                items.Add(new QuickEntryFgSourceItem(
                    row.Id,
                    row.WorkOrderId,
                    row.WorkOrderNo,
                    row.ItemCode,
                    row.LotNo,
                    row.Uom,
                    row.AvailableQty,
                    row.WorkCentre,
                    row.Process,
                    row.LotControl,
                    isCostReady && !fgQaBlocked,
                    label,
                    detail));
            }
        }

        return IvMasterOperationResult<QuickEntryPrepareFgResult>.Ok(new QuickEntryPrepareFgResult
        {
            HeadingLabel = "Available final production lots for these WOs",
            FgQaGateBlocked = fgQaBlocked,
            FgQaGateMessage = fgQaMsg,
            Sources = items,
        });
    }

    public async Task<IvMasterOperationResult<QuickEntryBatchPage>> SearchBatchesAsync(
        QuickEntryBatchQuery query, CancellationToken cancellationToken = default)
    {
        if (!await _access.CanAsync(MenuCodes.PlanningProductionQuickEntry, PermissionCodes.Access, cancellationToken))
            return IvMasterOperationResult<QuickEntryBatchPage>.Fail(IvMasterErrorCode.AccessDenied, "Access denied.");

        var scope = WriteScope();
        if (scope is null)
            return IvMasterOperationResult<QuickEntryBatchPage>.Fail(IvMasterErrorCode.InvalidScope, "A company, branch and user scope is required.");

        query ??= new QuickEntryBatchQuery();
        var includeBranch = query.IncludeBranchBatches
            && await _access.CanAsync(MenuCodes.PlanningProductionQuickEntry, PermissionCodes.Approve, cancellationToken);
        var owner = TruncateUser(scope.UserId);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var q = db.ProductionQuickEntryBatches.AsNoTracking()
            .Where(x => x.CompanyCode == scope.CompanyCode && x.BranchCode == scope.BranchCode);
        if (!includeBranch)
            q = q.Where(x => x.CreatedBy == owner);
        if (!string.IsNullOrWhiteSpace(query.BatchKind))
            q = q.Where(x => x.BatchKind == query.BatchKind.Trim());
        if (!string.IsNullOrWhiteSpace(query.Status))
            q = q.Where(x => x.Status == query.Status.Trim());

        var total = await q.CountAsync(cancellationToken);
        var take = Math.Clamp(query.Take <= 0 ? 25 : query.Take, 1, 100);
        var rows = await q.OrderByDescending(x => x.CreatedDate).ThenByDescending(x => x.Uid)
            .Skip(Math.Max(0, query.Skip)).Take(take)
            .Select(x => new QuickEntryBatchSummary(
                x.Uid,
                x.BatchKey,
                x.BatchKind,
                x.Status,
                x.RequestedMode,
                x.EffectiveDate,
                x.ShiftCode,
                x.WorkCentreCode,
                x.TotalActions,
                x.SavedCount,
                x.PostedCount,
                x.BlockedCount,
                x.UnknownCount,
                x.CreatedDate,
                x.CreatedBy))
            .ToListAsync(cancellationToken);

        return IvMasterOperationResult<QuickEntryBatchPage>.Ok(new QuickEntryBatchPage(rows, total));
    }

    public async Task<IvMasterOperationResult<QuickEntryBatchResult>> GetBatchAsync(
        long batchId, bool refreshAuthoritativeState = true, CancellationToken cancellationToken = default)
    {
        if (!await _access.CanAsync(MenuCodes.PlanningProductionQuickEntry, PermissionCodes.Access, cancellationToken))
            return IvMasterOperationResult<QuickEntryBatchResult>.Fail(IvMasterErrorCode.AccessDenied, "Access denied.");

        var scope = WriteScope();
        if (scope is null)
            return IvMasterOperationResult<QuickEntryBatchResult>.Fail(IvMasterErrorCode.InvalidScope, "A company, branch and user scope is required.");

        var canSupervise = await _access.CanAsync(MenuCodes.PlanningProductionQuickEntry, PermissionCodes.Approve, cancellationToken);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var batch = await db.ProductionQuickEntryBatches.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Uid == batchId && x.CompanyCode == scope.CompanyCode && x.BranchCode == scope.BranchCode, cancellationToken);
        if (batch is null)
            return IvMasterOperationResult<QuickEntryBatchResult>.Fail(IvMasterErrorCode.NotFound, "Quick Entry batch was not found.");
        if (!canSupervise && !string.Equals(batch.CreatedBy, TruncateUser(scope.UserId), StringComparison.OrdinalIgnoreCase))
            return IvMasterOperationResult<QuickEntryBatchResult>.Fail(IvMasterErrorCode.AccessDenied, "Access denied.");

        var result = await BuildBatchResultAsync(scope, batchId, refreshAuthoritativeState, new Dictionary<long, List<string>>(), [], cancellationToken);
        if (result is null)
            return IvMasterOperationResult<QuickEntryBatchResult>.Fail(IvMasterErrorCode.NotFound, "Quick Entry batch was not found.");
        return IvMasterOperationResult<QuickEntryBatchResult>.Ok(result);
    }

    public async Task<IvMasterOperationResult<QuickEntryActionResult>> ReconcileActionAsync(
        long actionId, CancellationToken cancellationToken = default)
    {
        if (!await _access.CanAsync(MenuCodes.PlanningProductionQuickEntry, PermissionCodes.Access, cancellationToken))
            return IvMasterOperationResult<QuickEntryActionResult>.Fail(IvMasterErrorCode.AccessDenied, "Access denied.");

        var scope = WriteScope();
        if (scope is null)
            return IvMasterOperationResult<QuickEntryActionResult>.Fail(IvMasterErrorCode.InvalidScope, "A company, branch and user scope is required.");

        var canSupervise = await _access.CanAsync(MenuCodes.PlanningProductionQuickEntry, PermissionCodes.Approve, cancellationToken);
        var snapshot = await LoadActionNoTrackingAsync(scope, actionId, cancellationToken);
        if (snapshot is null)
            return IvMasterOperationResult<QuickEntryActionResult>.Fail(IvMasterErrorCode.NotFound, "Quick Entry action was not found.");
        if (!canSupervise && !string.Equals(snapshot.CreatedBy, TruncateUser(scope.UserId), StringComparison.OrdinalIgnoreCase))
            return IvMasterOperationResult<QuickEntryActionResult>.Fail(IvMasterErrorCode.AccessDenied, "Access denied.");
        if (!await CanAccessQuickEntryKindAsync(snapshot.DocumentKind, cancellationToken))
            return IvMasterOperationResult<QuickEntryActionResult>.Fail(IvMasterErrorCode.AccessDenied, "Source transaction Access permission is required.");

        await ReconcileSingleActionInternalAsync(scope, actionId, cancellationToken);
        await RefreshBatchSummaryAsync(scope, snapshot.BatchId, cancellationToken);

        var updated = await LoadActionNoTrackingAsync(scope, actionId, cancellationToken);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var machines = await ReadDailyDocumentMachinesAsync(db, scope, [updated!], cancellationToken);
        return IvMasterOperationResult<QuickEntryActionResult>.Ok(MapActionResult(updated!, [], machines));
    }

    public async Task<IvMasterOperationResult<QuickEntryBatchResult>> RetryBatchActionsAsync(
        QuickEntryRetryRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await IsFeatureEnabledAsync(cancellationToken))
            return IvMasterOperationResult<QuickEntryBatchResult>.Fail(
                IvMasterErrorCode.Validation, "Production Quick Entry is not enabled for this company or branch.");
        if (!await _access.CanAsync(MenuCodes.PlanningProductionQuickEntry, PermissionCodes.Access, cancellationToken))
            return IvMasterOperationResult<QuickEntryBatchResult>.Fail(IvMasterErrorCode.AccessDenied, "Access denied.");

        var scope = WriteScope();
        if (scope is null)
            return IvMasterOperationResult<QuickEntryBatchResult>.Fail(IvMasterErrorCode.InvalidScope, "A company, branch and user scope is required.");

        var canSupervise = await _access.CanAsync(MenuCodes.PlanningProductionQuickEntry, PermissionCodes.Approve, cancellationToken);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var batch = await db.ProductionQuickEntryBatches.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Uid == request.BatchId && x.CompanyCode == scope.CompanyCode && x.BranchCode == scope.BranchCode, cancellationToken);
        if (batch is null)
            return IvMasterOperationResult<QuickEntryBatchResult>.Fail(IvMasterErrorCode.NotFound, "Quick Entry batch was not found.");
        if (!canSupervise && !string.Equals(batch.CreatedBy, TruncateUser(scope.UserId), StringComparison.OrdinalIgnoreCase))
            return IvMasterOperationResult<QuickEntryBatchResult>.Fail(IvMasterErrorCode.AccessDenied, "Access denied.");

        var isDaily = batch.BatchKind == ProductionQuickEntryDocumentKinds.DailyOutput;
        var sourceMenu = isDaily ? MenuCodes.PlanningDailyProduction : MenuCodes.PlanningFinishedGoodReceipt;
        if (!await _access.CanAsync(sourceMenu, PermissionCodes.Access, cancellationToken))
            return IvMasterOperationResult<QuickEntryBatchResult>.Fail(IvMasterErrorCode.AccessDenied, "Source transaction Access permission is required.");
        if (request.PostAfterSave && !await _access.CanAsync(sourceMenu, PermissionCodes.Post, cancellationToken))
            return IvMasterOperationResult<QuickEntryBatchResult>.Fail(IvMasterErrorCode.AccessDenied, "Source transaction Post permission is required.");
        if (!isDaily && request.PostAfterSave && !request.OperatorConfirmedPhysicalHandover)
            return IvMasterOperationResult<QuickEntryBatchResult>.Fail(
                IvMasterErrorCode.Validation, "Confirm physical handover quantities and destinations before posting Finished Goods receipts.");

        var actionsQuery = db.ProductionQuickEntryActions.AsNoTracking()
            .Where(x => x.BatchId == batch.Uid && x.CompanyCode == scope.CompanyCode && x.BranchCode == scope.BranchCode);
        if (request.ActionIds is { Count: > 0 })
            actionsQuery = actionsQuery.Where(x => request.ActionIds.Contains(x.Uid));

        var actions = await actionsQuery.OrderBy(x => x.SequenceNo).ToListAsync(cancellationToken);
        var warningsByAction = new Dictionary<long, List<string>>();
        var failedPrereqByWo = new Dictionary<long, (int Stage, int Process, string Reason)>();

        foreach (var action in actions)
        {
            if (cancellationToken.IsCancellationRequested)
                break;

            // Always reconcile unknown or stale in-flight actions first; never blind-create.
            if (action.Status is ProductionQuickEntryActionStatuses.OutcomeUnknown
                or ProductionQuickEntryActionStatuses.Creating
                or ProductionQuickEntryActionStatuses.Posting)
            {
                await ReconcileSingleActionInternalAsync(scope, action.Uid, cancellationToken);
                var reconciled = await LoadActionNoTrackingAsync(scope, action.Uid, cancellationToken);
                if (reconciled is null
                    || reconciled.Status is ProductionQuickEntryActionStatuses.OutcomeUnknown
                        or ProductionQuickEntryActionStatuses.NeedsManualReview
                        or ProductionQuickEntryActionStatuses.DraftChanged
                        or ProductionQuickEntryActionStatuses.Archived
                        or ProductionQuickEntryActionStatuses.Reversed
                        or ProductionQuickEntryActionStatuses.Posted)
                {
                    continue;
                }
            }

            var current = await LoadActionNoTrackingAsync(scope, action.Uid, cancellationToken);
            if (current is null) continue;

            // Only retry safe states; never touch externally changed, reversed, archived, or manual-review items.
            var canRetryCreate = current.Status is ProductionQuickEntryActionStatuses.Prepared
                or ProductionQuickEntryActionStatuses.ValidationFailed
                or ProductionQuickEntryActionStatuses.ReconciledNoCommit;
            var canRetryPost = request.PostAfterSave
                && current.Status is ProductionQuickEntryActionStatuses.DraftSaved
                    or ProductionQuickEntryActionStatuses.PostBlocked;
            if (!canRetryCreate && !canRetryPost)
                continue;

            if (isDaily && failedPrereqByWo.TryGetValue(current.WorkOrderId, out var failedPrereq)
                && (current.StageSequence > failedPrereq.Stage
                    || (current.StageSequence == failedPrereq.Stage && current.ProcessSequence > failedPrereq.Process)))
            {
                await MarkActionSkippedByPrerequisiteAsync(scope, current.Uid, failedPrereq.Reason, cancellationToken);
                continue;
            }

            var outcome = isDaily
                ? await ExecuteSingleDailyActionAsync(scope, current.Uid, request.PostAfterSave, cancellationToken)
                : await ExecuteSingleFgActionAsync(scope, current.Uid, request.PostAfterSave, cancellationToken);
            if (outcome.Warnings.Count > 0)
                warningsByAction[current.Uid] = outcome.Warnings;

            if (isDaily
                && outcome.Status is ProductionQuickEntryActionStatuses.ValidationFailed
                    or ProductionQuickEntryActionStatuses.PostBlocked
                    or ProductionQuickEntryActionStatuses.OutcomeUnknown
                    or ProductionQuickEntryActionStatuses.NeedsManualReview
                    or ProductionQuickEntryActionStatuses.DraftChanged
                    or ProductionQuickEntryActionStatuses.Archived)
            {
                failedPrereqByWo.TryAdd(current.WorkOrderId, (
                    current.StageSequence,
                    current.ProcessSequence,
                    $"Earlier operation {current.OperationCode} on {current.WorkOrderNo} did not complete ({outcome.Status})."));
            }
        }

        await RefreshBatchSummaryAsync(scope, batch.Uid, cancellationToken);
        var result = await BuildBatchResultAsync(scope, batch.Uid, refreshAuthoritativeState: false, warningsByAction, [], cancellationToken);
        return IvMasterOperationResult<QuickEntryBatchResult>.Ok(result!);
    }

    private async Task<(string Status, List<string> Warnings)> ExecuteSingleDailyActionAsync(
        InventoryTenantScope scope,
        long actionId,
        bool postAfterSave,
        CancellationToken ct)
    {
        var warnings = new List<string>();
        var snapshot = await LoadActionNoTrackingAsync(scope, actionId, ct);
        if (snapshot is null)
            return (ProductionQuickEntryActionStatuses.NeedsManualReview, warnings);

        var frozen = JsonSerializer.Deserialize<FrozenDailyOutputPayload>(snapshot.FrozenPayloadJson, JsonOptions);
        if (frozen is null)
            return (ProductionQuickEntryActionStatuses.NeedsManualReview, warnings);

        var existingId = snapshot.AuthoritativeDocumentId;
        var isCreate = !existingId.HasValue;
        var isUpdate = existingId.HasValue && frozen.EditedAfterSave && snapshot.Status == ProductionQuickEntryActionStatuses.DraftSaved;
        var targetInFlightStatus = isCreate || isUpdate
            ? ProductionQuickEntryActionStatuses.Creating
            : ProductionQuickEntryActionStatuses.Posting;

        var claim = await TryClaimActionAsync(scope, actionId, targetInFlightStatus, ct);
        if (claim is null)
            return (snapshot.Status, warnings);

        long docId;
        string docNo;
        int confirmedRev;
        byte[] confirmedRv;
        ProductionOutputDetail? confirmedDetail = null;

        try
        {
            if (isCreate)
            {
                var createRes = await _outputs.CreateWithDurableIntentAsync(new ProductionOutputQuickCreateRequest
                {
                    QuickEntryActionId = actionId,
                    Create = new ProductionOutputCreateRequest
                    {
                        WorkOrderOperationId = frozen.WorkOrderOperationId,
                        CreateRequestId = snapshot.CreateRequestId,
                        ProductionDate = frozen.ProductionDate,
                        ShiftCode = frozen.ShiftCode,
                        ActualMachineCode = frozen.ActualMachineCode,
                        OperatorCode = frozen.OperatorCode,
                        GoodQty = frozen.GoodQty,
                        ScrapQty = frozen.ScrapQty,
                        RejectQty = frozen.RejectQty,
                        HoldQty = frozen.HoldQty,
                        OutputLotNo = frozen.OutputLotNo,
                        Materials = frozen.UseStandardMaterials ? [] : frozen.Materials,
                    }
                }, ct);

                if (!createRes.Succeeded || createRes.Data is null)
                {
                    var failStatus = createRes.ErrorCode == IvMasterErrorCode.Concurrency
                        ? ProductionQuickEntryActionStatuses.NeedsManualReview
                        : ProductionQuickEntryActionStatuses.ValidationFailed;
                    await FinishActionAsync(scope, actionId, claim.Value, failStatus,
                        ClassifyError(createRes.ErrorCode, createRes.Message),
                        createRes.Message, ct: ct);
                    return (failStatus, warnings);
                }

                var created = createRes.Data;
                docId = created.AuthoritativeDocumentId;
                docNo = created.AuthoritativeDocumentNo;
                confirmedRev = created.OriginalDocumentRevision;
                confirmedRv = created.OriginalRowVersion;
                confirmedDetail = created.CurrentDocument;

                if (created.WasDeletedAfterCommit)
                {
                    await FinishActionAsync(scope, actionId, claim.Value,
                        ProductionQuickEntryActionStatuses.Archived,
                        ProductionQuickEntryErrorCategories.ExternalChange,
                        $"Draft {docNo} was deleted externally after creation. Manual review required.",
                        docId, docNo, created.OriginalDocumentRevision, created.OriginalRowVersion,
                        currentStatus: "DELETED", ct: ct);
                    return (ProductionQuickEntryActionStatuses.Archived, warnings);
                }

                if (created.WasChangedAfterCommit || confirmedDetail is null)
                {
                    var changedStatus = string.Equals(confirmedDetail?.Status, ProductionOutputStatuses.Posted, StringComparison.Ordinal)
                        ? ProductionQuickEntryActionStatuses.Posted
                        : ProductionQuickEntryActionStatuses.DraftChanged;
                    await FinishActionAsync(scope, actionId, claim.Value,
                        changedStatus,
                        ProductionQuickEntryErrorCategories.ExternalChange,
                        $"Draft {docNo} changed externally after creation; reload and reconfirm before posting.",
                        docId, docNo, created.OriginalDocumentRevision, created.OriginalRowVersion,
                        confirmedRev: created.OriginalDocumentRevision,
                        confirmedRv: created.OriginalRowVersion,
                        currentStatus: confirmedDetail?.Status,
                        currentRev: confirmedDetail?.DocumentRevision,
                        currentRv: confirmedDetail?.RowVersion,
                        ct: ct);
                    return (changedStatus, warnings);
                }

                await FinishActionAsync(scope, actionId, claim.Value,
                    ProductionQuickEntryActionStatuses.DraftSaved,
                    ProductionQuickEntryErrorCategories.None,
                    null,
                    docId, docNo, created.OriginalDocumentRevision, created.OriginalRowVersion,
                    confirmedRev: confirmedDetail.DocumentRevision,
                    confirmedRv: confirmedDetail.RowVersion,
                    currentStatus: confirmedDetail.Status,
                    currentRev: confirmedDetail.DocumentRevision,
                    currentRv: confirmedDetail.RowVersion,
                    ct: ct);
            }
            else if (isUpdate)
            {
                if (snapshot.ConfirmedRowVersion is not { Length: > 0 })
                {
                    await FinishActionAsync(scope, actionId, claim.Value,
                        ProductionQuickEntryActionStatuses.DraftChanged,
                        ProductionQuickEntryErrorCategories.Concurrency,
                        "Expected document version is missing; reload and reconfirm before updating.", ct: ct);
                    return (ProductionQuickEntryActionStatuses.DraftChanged, warnings);
                }

                var updateRes = await _outputs.UpdateAsync(new ProductionOutputUpdateRequest
                {
                    OutputId = existingId!.Value,
                    RowVersion = snapshot.ConfirmedRowVersion,
                    WorkOrderOperationId = frozen.WorkOrderOperationId,
                    CreateRequestId = snapshot.CreateRequestId,
                    ProductionDate = frozen.ProductionDate,
                    ShiftCode = frozen.ShiftCode,
                    ActualMachineCode = frozen.ActualMachineCode,
                    OperatorCode = frozen.OperatorCode,
                    GoodQty = frozen.GoodQty,
                    ScrapQty = frozen.ScrapQty,
                    RejectQty = frozen.RejectQty,
                    HoldQty = frozen.HoldQty,
                    OutputLotNo = frozen.OutputLotNo,
                    Materials = frozen.UseStandardMaterials ? [] : frozen.Materials,
                }, ct);

                if (!updateRes.Succeeded || updateRes.Data is null)
                {
                    var failStatus = updateRes.ErrorCode == IvMasterErrorCode.Concurrency
                        ? ProductionQuickEntryActionStatuses.DraftChanged
                        : ProductionQuickEntryActionStatuses.ValidationFailed;
                    await FinishActionAsync(scope, actionId, claim.Value, failStatus,
                        ClassifyError(updateRes.ErrorCode, updateRes.Message),
                        updateRes.Message, ct: ct);
                    return (failStatus, warnings);
                }

                confirmedDetail = updateRes.Data;
                docId = confirmedDetail.Uid;
                docNo = confirmedDetail.DocumentNo;
                confirmedRev = confirmedDetail.DocumentRevision;
                confirmedRv = confirmedDetail.RowVersion;

                await FinishActionAsync(scope, actionId, claim.Value,
                    ProductionQuickEntryActionStatuses.DraftSaved,
                    ProductionQuickEntryErrorCategories.None,
                    null,
                    docId, docNo,
                    confirmedRev: confirmedRev,
                    confirmedRv: confirmedRv,
                    currentStatus: confirmedDetail.Status,
                    currentRev: confirmedRev,
                    currentRv: confirmedRv,
                    ct: ct);
            }
            else
            {
                docId = existingId!.Value;
                docNo = snapshot.AuthoritativeDocumentNo ?? docId.ToString(CultureInfo.InvariantCulture);
                if (snapshot.ConfirmedDocumentRevision is not int rev || snapshot.ConfirmedRowVersion is not { Length: > 0 } rv)
                {
                    await FinishActionAsync(scope, actionId, claim.Value,
                        ProductionQuickEntryActionStatuses.DraftChanged,
                        ProductionQuickEntryErrorCategories.Concurrency,
                        "Confirmed draft revision/version is missing; reload and reconfirm before posting.", ct: ct);
                    return (ProductionQuickEntryActionStatuses.DraftChanged, warnings);
                }

                confirmedRev = rev;
                confirmedRv = rv;
                var loaded = await _outputs.GetAsync(docId, ct);
                if (loaded.Succeeded && loaded.Data is not null)
                {
                    confirmedDetail = loaded.Data;
                    docNo = confirmedDetail.DocumentNo;
                }
            }

            if (!postAfterSave)
                return (ProductionQuickEntryActionStatuses.DraftSaved, warnings);

            // Transition to POSTING under fresh CAS claim when we just completed CREATING -> DRAFT_SAVED.
            // When targetInFlightStatus was already POSTING (PostOnly on an existing draft), we already hold the claim.
            var postClaim = targetInFlightStatus == ProductionQuickEntryActionStatuses.Posting
                ? claim
                : await TryClaimActionAsync(scope, actionId, ProductionQuickEntryActionStatuses.Posting, ct);
            if (postClaim is null)
                return (ProductionQuickEntryActionStatuses.DraftSaved, warnings);

            claim = postClaim;
            string? expectedFingerprint = confirmedDetail is not null
                && confirmedDetail.DocumentRevision == confirmedRev
                && confirmedDetail.RowVersion.SequenceEqual(confirmedRv)
                ? ProductionOutputService.ComputeConfirmedContentFingerprint(confirmedDetail)
                : null;

            var postRes = await _outputs.PostAsync(
                new ProductionOutputPostRequest(docId, confirmedRv, confirmedRev, expectedFingerprint), ct);
            if (!postRes.Succeeded || postRes.Data is null)
            {
                var blockedStatus = postRes.ErrorCode == IvMasterErrorCode.Concurrency
                    ? ProductionQuickEntryActionStatuses.DraftChanged
                    : ProductionQuickEntryActionStatuses.PostBlocked;
                await FinishActionAsync(scope, actionId, postClaim.Value, blockedStatus,
                    ClassifyError(postRes.ErrorCode, postRes.Message),
                    postRes.Message,
                    docId, docNo,
                    currentStatus: confirmedDetail?.Status ?? ProductionOutputStatuses.New,
                    ct: ct);
                return (blockedStatus, warnings);
            }

            var posted = postRes.Data;
            await FinishActionAsync(scope, actionId, postClaim.Value,
                ProductionQuickEntryActionStatuses.Posted,
                ProductionQuickEntryErrorCategories.None,
                null,
                posted.Uid, posted.DocumentNo,
                currentStatus: posted.Status,
                currentRev: posted.DocumentRevision,
                currentRv: posted.RowVersion,
                ct: ct);
            return (ProductionQuickEntryActionStatuses.Posted, warnings);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Quick Entry Daily Output action {ActionId} ended with unknown outcome.", actionId);
            await FinishActionAsync(scope, actionId, claim.Value,
                ProductionQuickEntryActionStatuses.OutcomeUnknown,
                ProductionQuickEntryErrorCategories.Unknown,
                "Response was interrupted or threw an unexpected error. Reconcile before retrying.", ct: CancellationToken.None);
            return (ProductionQuickEntryActionStatuses.OutcomeUnknown, warnings);
        }
    }

    private async Task<(string Status, List<string> Warnings)> ExecuteSingleFgActionAsync(
        InventoryTenantScope scope,
        long actionId,
        bool postAfterSave,
        CancellationToken ct)
    {
        var warnings = new List<string>();
        var snapshot = await LoadActionNoTrackingAsync(scope, actionId, ct);
        if (snapshot is null)
            return (ProductionQuickEntryActionStatuses.NeedsManualReview, warnings);

        var frozen = JsonSerializer.Deserialize<FrozenFgReceiptPayload>(snapshot.FrozenPayloadJson, JsonOptions);
        if (frozen is null)
            return (ProductionQuickEntryActionStatuses.NeedsManualReview, warnings);

        var isCreate = !snapshot.AuthoritativeDocumentId.HasValue;
        var targetInFlight = isCreate ? ProductionQuickEntryActionStatuses.Creating : ProductionQuickEntryActionStatuses.Posting;
        var claim = await TryClaimActionAsync(scope, actionId, targetInFlight, ct);
        if (claim is null)
            return (snapshot.Status, warnings);

        int docId;
        string docNo;
        int confirmedRev;
        byte[] confirmedRv;

        try
        {
            if (isCreate)
            {
                var saveRes = await _fgReceipts.SaveWithDurableIntentAsync(new FinishedGoodReceiptSaveRequest
                {
                    Id = 0,
                    WorkOrderId = frozen.WorkOrderId,
                    EffectiveDate = frozen.EffectiveDate,
                    RefNo = frozen.RefNo,
                    Remarks = frozen.Remarks,
                    CreateRequestId = frozen.CreateRequestId,
                    QuickEntryActionId = actionId,
                    Lines = frozen.Lines,
                }, ct);

                if (!saveRes.Succeeded || saveRes.Data is null)
                {
                    var failStatus = saveRes.ErrorCode == IvMasterErrorCode.Concurrency
                        ? ProductionQuickEntryActionStatuses.NeedsManualReview
                        : ProductionQuickEntryActionStatuses.ValidationFailed;
                    await FinishActionAsync(scope, actionId, claim.Value, failStatus,
                        ClassifyError(saveRes.ErrorCode, saveRes.Message),
                        saveRes.Message, ct: ct);
                    return (failStatus, warnings);
                }

                var created = saveRes.Data;
                docId = created.AuthoritativeDocumentId;
                docNo = created.AuthoritativeDocumentNo;
                confirmedRev = created.OriginalDocumentRevision;
                confirmedRv = created.OriginalRowVersion;

                if (created.WasDeletedAfterCommit)
                {
                    await FinishActionAsync(scope, actionId, claim.Value,
                        ProductionQuickEntryActionStatuses.Archived,
                        ProductionQuickEntryErrorCategories.ExternalChange,
                        $"FG Receipt {docNo} was deleted externally after creation. Manual review required.",
                        docId, docNo, created.OriginalDocumentRevision, created.OriginalRowVersion,
                        currentStatus: "DELETED", ct: ct);
                    return (ProductionQuickEntryActionStatuses.Archived, warnings);
                }

                if (created.WasChangedAfterCommit || created.CurrentDocument is null)
                {
                    var changedStatus = string.Equals(created.CurrentDocument?.Status, IvBatchStatuses.Posted, StringComparison.Ordinal)
                        ? ProductionQuickEntryActionStatuses.Posted
                        : ProductionQuickEntryActionStatuses.DraftChanged;
                    await FinishActionAsync(scope, actionId, claim.Value,
                        changedStatus,
                        ProductionQuickEntryErrorCategories.ExternalChange,
                        $"FG Receipt {docNo} changed externally after creation; reload and reconfirm before posting.",
                        docId, docNo, created.OriginalDocumentRevision, created.OriginalRowVersion,
                        confirmedRev: created.OriginalDocumentRevision,
                        confirmedRv: created.OriginalRowVersion,
                        currentStatus: created.CurrentDocument?.Status,
                        currentRev: created.CurrentDocument?.Revision,
                        currentRv: created.CurrentDocument?.RowVersion,
                        ct: ct);
                    return (changedStatus, warnings);
                }

                await FinishActionAsync(scope, actionId, claim.Value,
                    ProductionQuickEntryActionStatuses.DraftSaved,
                    ProductionQuickEntryErrorCategories.None,
                    null,
                    docId, docNo, created.OriginalDocumentRevision, created.OriginalRowVersion,
                    confirmedRev: created.CurrentDocument.Revision,
                    confirmedRv: created.CurrentDocument.RowVersion,
                    currentStatus: created.CurrentDocument.Status,
                    currentRev: created.CurrentDocument.Revision,
                    currentRv: created.CurrentDocument.RowVersion,
                    ct: ct);
            }
            else
            {
                docId = checked((int)snapshot.AuthoritativeDocumentId!.Value);
                docNo = snapshot.AuthoritativeDocumentNo ?? docId.ToString(CultureInfo.InvariantCulture);
                if (snapshot.ConfirmedDocumentRevision is not int rev || snapshot.ConfirmedRowVersion is not { Length: > 0 } rv)
                {
                    await FinishActionAsync(scope, actionId, claim.Value,
                        ProductionQuickEntryActionStatuses.DraftChanged,
                        ProductionQuickEntryErrorCategories.Concurrency,
                        "Confirmed FG receipt version is missing; reload and reconfirm before posting.", ct: ct);
                    return (ProductionQuickEntryActionStatuses.DraftChanged, warnings);
                }

                confirmedRev = rev;
                confirmedRv = rv;
            }

            if (!postAfterSave)
                return (ProductionQuickEntryActionStatuses.DraftSaved, warnings);

            var postClaim = targetInFlight == ProductionQuickEntryActionStatuses.Posting
                ? claim
                : await TryClaimActionAsync(scope, actionId, ProductionQuickEntryActionStatuses.Posting, ct);
            if (postClaim is null)
                return (ProductionQuickEntryActionStatuses.DraftSaved, warnings);
            claim = postClaim;

            var postGuid = Guid.TryParseExact(snapshot.PostRequestId, "N", out var parsedPostGuid)
                ? parsedPostGuid
                : Guid.NewGuid();
            var postRes = await _fgReceipts.PostAsync(new FinishedGoodReceiptCommand(docId, confirmedRv, postGuid), ct);
            if (!postRes.Succeeded || postRes.Data is null)
            {
                var blockedStatus = postRes.ErrorCode == IvMasterErrorCode.Concurrency
                    ? ProductionQuickEntryActionStatuses.DraftChanged
                    : ProductionQuickEntryActionStatuses.PostBlocked;
                await FinishActionAsync(scope, actionId, postClaim.Value, blockedStatus,
                    ClassifyError(postRes.ErrorCode, postRes.Message),
                    postRes.Message,
                    docId, docNo,
                    postRequestId: postGuid.ToString("N"),
                    currentStatus: IvBatchStatuses.New,
                    ct: ct);
                return (blockedStatus, warnings);
            }

            var posted = postRes.Data;
            if (posted.Warnings.Count > 0)
                warnings.AddRange(posted.Warnings);

            await FinishActionAsync(scope, actionId, postClaim.Value,
                ProductionQuickEntryActionStatuses.Posted,
                ProductionQuickEntryErrorCategories.None,
                null,
                posted.Id, posted.BatchNo.ToString(CultureInfo.InvariantCulture),
                postRequestId: postGuid.ToString("N"),
                currentStatus: posted.Status,
                currentRev: posted.Revision,
                currentRv: posted.RowVersion,
                ct: ct);
            return (ProductionQuickEntryActionStatuses.Posted, warnings);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Quick Entry FG Receipt action {ActionId} ended with unknown outcome.", actionId);
            await FinishActionAsync(scope, actionId, claim.Value,
                ProductionQuickEntryActionStatuses.OutcomeUnknown,
                ProductionQuickEntryErrorCategories.Unknown,
                "Response was interrupted or threw an unexpected error. Reconcile before retrying.", ct: CancellationToken.None);
            return (ProductionQuickEntryActionStatuses.OutcomeUnknown, warnings);
        }
    }

    private async Task ReconcileSingleActionInternalAsync(
        InventoryTenantScope scope, long actionId, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var action = await db.ProductionQuickEntryActions.SingleOrDefaultAsync(x =>
            x.Uid == actionId && x.CompanyCode == scope.CompanyCode && x.BranchCode == scope.BranchCode, ct);
        if (action is null) return;

        // First check permanent create-intent mapping (survives hard deletion).
        var intent = await db.ProductionQuickEntryCreateIntents.AsNoTracking().SingleOrDefaultAsync(x =>
            x.CompanyCode == scope.CompanyCode
            && x.BranchCode == scope.BranchCode
            && x.DocumentKind == action.DocumentKind
            && x.CreateRequestId == action.CreateRequestId, ct);

        if (intent is null && !action.AuthoritativeDocumentId.HasValue)
        {
            if (action.Status is ProductionQuickEntryActionStatuses.OutcomeUnknown or ProductionQuickEntryActionStatuses.Creating)
            {
                // Advance ClaimGeneration so any stale in-flight worker cannot overwrite state.
                action.ClaimGeneration++;
                action.ClaimToken = null;
                action.Status = ProductionQuickEntryActionStatuses.ReconciledNoCommit;
                action.ErrorCategory = ProductionQuickEntryErrorCategories.Reconciliation;
                action.LastError = "No committed document mapping exists for this create token. Safe to retry with the same frozen token.";
                TouchAction(db, action, scope);
                await db.SaveChangesAsync(ct);
            }
            return;
        }

        if (intent is not null)
        {
            action.AuthoritativeDocumentId = intent.AuthoritativeDocumentId;
            action.AuthoritativeDocumentNo = intent.AuthoritativeDocumentNo;
            action.OriginalDocumentRevision ??= intent.OriginalDocumentRevision;
            action.OriginalRowVersion ??= intent.OriginalRowVersion.ToArray();
            action.ConfirmedDocumentRevision ??= intent.OriginalDocumentRevision;
            action.ConfirmedRowVersion ??= intent.OriginalRowVersion.ToArray();
        }

        var docId = action.AuthoritativeDocumentId!.Value;
        action.ClaimGeneration++;
        action.ClaimToken = null;

        if (action.DocumentKind == ProductionQuickEntryDocumentKinds.DailyOutput)
        {
            var detailRes = await _outputs.GetAsync(docId, ct);
            if (!detailRes.Succeeded || detailRes.Data is null)
            {
                action.Status = ProductionQuickEntryActionStatuses.Archived;
                action.CurrentDocumentStatus = "DELETED";
                action.ErrorCategory = ProductionQuickEntryErrorCategories.ExternalChange;
                action.LastError = "Document was hard-deleted after creation. Do not recreate with this token.";
            }
            else
            {
                ApplyAuthoritativeOutputState(action, detailRes.Data);
            }
        }
        else
        {
            var fgRes = await _fgReceipts.GetAsync(checked((int)docId), ct);
            if (!fgRes.Succeeded || fgRes.Data is null)
            {
                action.Status = ProductionQuickEntryActionStatuses.Archived;
                action.CurrentDocumentStatus = "DELETED";
                action.ErrorCategory = ProductionQuickEntryErrorCategories.ExternalChange;
                action.LastError = "FG Receipt was hard-deleted after creation. Do not recreate with this token.";
            }
            else
            {
                ApplyAuthoritativeFgState(action, fgRes.Data);
            }
        }

        TouchAction(db, action, scope);
        await db.SaveChangesAsync(ct);
    }

    private static void ApplyAuthoritativeOutputState(ProductionQuickEntryAction action, ProductionOutputDetail doc)
    {
        action.AuthoritativeDocumentNo = doc.DocumentNo;
        action.CurrentDocumentStatus = doc.Status;
        action.CurrentDocumentRevision = doc.DocumentRevision;
        action.CurrentRowVersion = doc.RowVersion.ToArray();

        if (doc.ReversalPostingId.HasValue && doc.Status == ProductionOutputStatuses.New)
        {
            action.Status = ProductionQuickEntryActionStatuses.Reversed;
            action.ErrorCategory = ProductionQuickEntryErrorCategories.ExternalChange;
            action.LastError = $"Document {doc.DocumentNo} was rolled back (rev {doc.DocumentRevision}). Re-posting requires a new confirmed action.";
            return;
        }

        if (string.Equals(doc.Status, ProductionOutputStatuses.Posted, StringComparison.Ordinal))
        {
            if (action.ConfirmedDocumentRevision.HasValue && doc.DocumentRevision != action.ConfirmedDocumentRevision.Value)
            {
                action.Status = ProductionQuickEntryActionStatuses.NeedsManualReview;
                action.ErrorCategory = ProductionQuickEntryErrorCategories.ExternalChange;
                action.LastError = $"Document {doc.DocumentNo} is POSTED at revision {doc.DocumentRevision}, which differs from confirmed revision {action.ConfirmedDocumentRevision.Value}.";
            }
            else
            {
                action.Status = ProductionQuickEntryActionStatuses.Posted;
                action.ErrorCategory = ProductionQuickEntryErrorCategories.None;
                action.LastError = null;
            }
            return;
        }

        if (action.ConfirmedRowVersion is { Length: > 0 } confirmedRv
            && (!doc.RowVersion.SequenceEqual(confirmedRv)
                || (action.ConfirmedDocumentRevision.HasValue && doc.DocumentRevision != action.ConfirmedDocumentRevision.Value)))
        {
            action.Status = ProductionQuickEntryActionStatuses.DraftChanged;
            action.ErrorCategory = ProductionQuickEntryErrorCategories.ExternalChange;
            action.LastError = $"Draft {doc.DocumentNo} was modified externally. Review and reconfirm before posting.";
            return;
        }

        if (action.Status is ProductionQuickEntryActionStatuses.OutcomeUnknown
            or ProductionQuickEntryActionStatuses.Creating
            or ProductionQuickEntryActionStatuses.Posting)
        {
            action.Status = ProductionQuickEntryActionStatuses.DraftSaved;
            action.ErrorCategory = ProductionQuickEntryErrorCategories.None;
            action.LastError = null;
        }
    }

    private static void ApplyAuthoritativeFgState(ProductionQuickEntryAction action, FinishedGoodReceiptDocument doc)
    {
        action.AuthoritativeDocumentNo = doc.BatchNo.ToString(CultureInfo.InvariantCulture);
        action.CurrentDocumentStatus = doc.Status;
        action.CurrentDocumentRevision = doc.Revision;
        action.CurrentRowVersion = doc.RowVersion.ToArray();

        if (doc.ReversalPostingId.HasValue && string.Equals(doc.Status, IvBatchStatuses.New, StringComparison.Ordinal))
        {
            action.Status = ProductionQuickEntryActionStatuses.Reversed;
            action.ErrorCategory = ProductionQuickEntryErrorCategories.ExternalChange;
            action.LastError = $"FG Receipt {doc.BatchNo} was rolled back (rev {doc.Revision}). Re-posting requires a new confirmed action.";
            return;
        }

        if (string.Equals(doc.Status, IvBatchStatuses.Posted, StringComparison.Ordinal))
        {
            if (action.ConfirmedDocumentRevision.HasValue && doc.Revision != action.ConfirmedDocumentRevision.Value)
            {
                action.Status = ProductionQuickEntryActionStatuses.NeedsManualReview;
                action.ErrorCategory = ProductionQuickEntryErrorCategories.ExternalChange;
                action.LastError = $"FG Receipt {doc.BatchNo} is POSTED at revision {doc.Revision}, differing from confirmed revision {action.ConfirmedDocumentRevision.Value}.";
            }
            else
            {
                action.Status = ProductionQuickEntryActionStatuses.Posted;
                action.ErrorCategory = ProductionQuickEntryErrorCategories.None;
                action.LastError = null;
            }
            return;
        }

        if (action.ConfirmedRowVersion is { Length: > 0 } confirmedRv
            && (!doc.RowVersion.SequenceEqual(confirmedRv)
                || (action.ConfirmedDocumentRevision.HasValue && doc.Revision != action.ConfirmedDocumentRevision.Value)))
        {
            action.Status = ProductionQuickEntryActionStatuses.DraftChanged;
            action.ErrorCategory = ProductionQuickEntryErrorCategories.ExternalChange;
            action.LastError = $"FG Receipt {doc.BatchNo} was modified externally. Review and reconfirm before posting.";
            return;
        }

        if (action.Status is ProductionQuickEntryActionStatuses.OutcomeUnknown
            or ProductionQuickEntryActionStatuses.Creating
            or ProductionQuickEntryActionStatuses.Posting)
        {
            action.Status = ProductionQuickEntryActionStatuses.DraftSaved;
            action.ErrorCategory = ProductionQuickEntryErrorCategories.None;
            action.LastError = null;
        }
    }

    private async Task<(int Generation, string Token)?> TryClaimActionAsync(
        InventoryTenantScope scope,
        long actionId,
        string inFlightStatus,
        CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var action = await db.ProductionQuickEntryActions.SingleOrDefaultAsync(x =>
            x.Uid == actionId && x.CompanyCode == scope.CompanyCode && x.BranchCode == scope.BranchCode, ct);
        if (action is null) return null;

        if (action.Status is ProductionQuickEntryActionStatuses.Creating or ProductionQuickEntryActionStatuses.Posting)
            return null;

        var token = Guid.NewGuid().ToString("N");
        var nextGeneration = action.ClaimGeneration + 1;
        action.ClaimGeneration = nextGeneration;
        action.ClaimToken = token;
        action.ClaimedAtUtc = DateTime.UtcNow;
        action.AttemptCount++;
        action.LastAttemptAtUtc = DateTime.UtcNow;
        action.Status = inFlightStatus;
        TouchAction(db, action, scope);

        try
        {
            await db.SaveChangesAsync(ct);
            return (nextGeneration, token);
        }
        catch (DbUpdateConcurrencyException)
        {
            return null;
        }
    }

    private async Task FinishActionAsync(
        InventoryTenantScope scope,
        long actionId,
        (int Generation, string Token) claim,
        string nextStatus,
        string? errorCategory,
        string? errorMessage,
        long? docId = null,
        string? docNo = null,
        int? originalRev = null,
        byte[]? originalRv = null,
        int? confirmedRev = null,
        byte[]? confirmedRv = null,
        string? postRequestId = null,
        string? currentStatus = null,
        int? currentRev = null,
        byte[]? currentRv = null,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var action = await db.ProductionQuickEntryActions.SingleOrDefaultAsync(x =>
            x.Uid == actionId && x.CompanyCode == scope.CompanyCode && x.BranchCode == scope.BranchCode, ct);
        if (action is null) return;

        // Guard against stale worker overwrite after CAS takeover.
        if (action.ClaimGeneration != claim.Generation
            || !string.Equals(action.ClaimToken, claim.Token, StringComparison.Ordinal))
            return;

        action.Status = nextStatus;
        action.ErrorCategory = errorCategory;
        action.LastError = Truncate(errorMessage, 500);
        action.ClaimToken = null;
        if (docId.HasValue) action.AuthoritativeDocumentId = docId.Value;
        if (!string.IsNullOrWhiteSpace(docNo)) action.AuthoritativeDocumentNo = docNo;
        if (originalRev.HasValue && !action.OriginalDocumentRevision.HasValue) action.OriginalDocumentRevision = originalRev.Value;
        if (originalRv is { Length: > 0 } && action.OriginalRowVersion is null) action.OriginalRowVersion = originalRv.ToArray();
        if (confirmedRev.HasValue) action.ConfirmedDocumentRevision = confirmedRev.Value;
        if (confirmedRv is { Length: > 0 }) action.ConfirmedRowVersion = confirmedRv.ToArray();
        if (!string.IsNullOrWhiteSpace(postRequestId)) action.PostRequestId = postRequestId;
        if (!string.IsNullOrWhiteSpace(currentStatus)) action.CurrentDocumentStatus = currentStatus;
        if (currentRev.HasValue) action.CurrentDocumentRevision = currentRev.Value;
        if (currentRv is { Length: > 0 }) action.CurrentRowVersion = currentRv.ToArray();
        TouchAction(db, action, scope);

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Another worker took over via CAS; never overwrite.
        }
    }

    private async Task MarkActionSkippedByPrerequisiteAsync(
        InventoryTenantScope scope, long actionId, string reason, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var action = await db.ProductionQuickEntryActions.SingleOrDefaultAsync(x =>
            x.Uid == actionId && x.CompanyCode == scope.CompanyCode && x.BranchCode == scope.BranchCode, ct);
        if (action is null) return;

        action.Status = ProductionQuickEntryActionStatuses.PostBlocked;
        action.ErrorCategory = ProductionQuickEntryErrorCategories.Validation;
        action.LastError = Truncate(reason, 500);
        TouchAction(db, action, scope);
        await db.SaveChangesAsync(ct);
    }

    private async Task RefreshBatchSummaryAsync(InventoryTenantScope scope, long batchId, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var batch = await db.ProductionQuickEntryBatches
            .Include(x => x.Actions)
            .SingleOrDefaultAsync(x => x.Uid == batchId && x.CompanyCode == scope.CompanyCode && x.BranchCode == scope.BranchCode, ct);
        if (batch is null) return;

        var actions = batch.Actions;
        batch.TotalActions = actions.Count;
        batch.SavedCount = actions.Count(x => x.Status == ProductionQuickEntryActionStatuses.DraftSaved);
        batch.PostedCount = actions.Count(x => x.Status == ProductionQuickEntryActionStatuses.Posted);
        batch.UnknownCount = actions.Count(x => x.Status is ProductionQuickEntryActionStatuses.OutcomeUnknown
            or ProductionQuickEntryActionStatuses.Creating
            or ProductionQuickEntryActionStatuses.Posting
            or ProductionQuickEntryActionStatuses.NeedsManualReview);
        batch.BlockedCount = actions.Count(x => x.Status is ProductionQuickEntryActionStatuses.ValidationFailed
            or ProductionQuickEntryActionStatuses.PostBlocked
            or ProductionQuickEntryActionStatuses.DraftChanged
            or ProductionQuickEntryActionStatuses.Archived
            or ProductionQuickEntryActionStatuses.Reversed);

        if (batch.UnknownCount > 0)
            batch.Status = ProductionQuickEntryBatchStatuses.NeedsReview;
        else if (batch.BlockedCount == 0 && (batch.PostedCount == batch.TotalActions || (batch.RequestedMode == ProductionQuickEntryModes.SaveOnly && batch.SavedCount == batch.TotalActions)))
            batch.Status = ProductionQuickEntryBatchStatuses.Completed;
        else if (batch.SavedCount > 0 || batch.PostedCount > 0)
            batch.Status = ProductionQuickEntryBatchStatuses.Partial;
        else
            batch.Status = ProductionQuickEntryBatchStatuses.Failed;

        batch.ModifiedDate = _clock.Now;
        batch.ModifiedBy = TruncateUser(scope.UserId);
        if (!db.Database.IsSqlServer())
            batch.RowVersion = AdvanceRowVersion(batch.RowVersion);
        await db.SaveChangesAsync(ct);
    }

    private async Task<QuickEntryBatchResult?> BuildBatchResultAsync(
        InventoryTenantScope scope,
        long batchId,
        bool refreshAuthoritativeState,
        IReadOnlyDictionary<long, List<string>> warningsByAction,
        IReadOnlyList<long> postedFinalFgWorkOrderIds,
        CancellationToken ct)
    {
        if (refreshAuthoritativeState)
        {
            await using var refreshDb = await _dbFactory.CreateDbContextAsync(ct);
            var idsToRefresh = await refreshDb.ProductionQuickEntryActions.AsNoTracking()
                .Where(x => x.BatchId == batchId
                    && x.CompanyCode == scope.CompanyCode
                    && x.BranchCode == scope.BranchCode
                    && (x.AuthoritativeDocumentId != null || x.Status == ProductionQuickEntryActionStatuses.OutcomeUnknown))
                .Select(x => x.Uid)
                .ToListAsync(ct);
            foreach (var id in idsToRefresh)
                await ReconcileSingleActionInternalAsync(scope, id, ct);
            if (idsToRefresh.Count > 0)
                await RefreshBatchSummaryAsync(scope, batchId, ct);
        }

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var batch = await db.ProductionQuickEntryBatches.AsNoTracking()
            .Include(x => x.Actions)
            .SingleOrDefaultAsync(x => x.Uid == batchId && x.CompanyCode == scope.CompanyCode && x.BranchCode == scope.BranchCode, ct);
        if (batch is null) return null;

        var documentMachines = await ReadDailyDocumentMachinesAsync(db, scope, batch.Actions, ct);
        var actions = batch.Actions
            .OrderBy(x => x.SequenceNo)
            .Select(x => MapActionResult(x, warningsByAction.TryGetValue(x.Uid, out var w) ? w : [], documentMachines))
            .ToList();

        return new QuickEntryBatchResult
        {
            BatchId = batch.Uid,
            BatchKey = batch.BatchKey,
            BatchKind = batch.BatchKind,
            Status = batch.Status,
            RequestedMode = batch.RequestedMode,
            EffectiveDate = batch.EffectiveDate,
            ShiftCode = batch.ShiftCode,
            WorkCentreCode = batch.WorkCentreCode,
            TotalActions = batch.TotalActions,
            SavedCount = batch.SavedCount,
            PostedCount = batch.PostedCount,
            BlockedCount = batch.BlockedCount,
            UnknownCount = batch.UnknownCount,
            CreatedDate = batch.CreatedDate,
            CreatedBy = batch.CreatedBy,
            Actions = actions,
            PostedFinalFgWorkOrderIds = postedFinalFgWorkOrderIds,
        };
    }

    private sealed record DailyDocumentMachines(
        long DocumentId, long OperationId, int Revision, string? Planned, string? Actual, byte[] RowVersion);

    private static async Task<Dictionary<long, DailyDocumentMachines>> ReadDailyDocumentMachinesAsync(
        AppDbContext db, InventoryTenantScope scope, IEnumerable<ProductionQuickEntryAction> actions, CancellationToken ct)
    {
        var ids = actions.Where(x => x.DocumentKind == ProductionQuickEntryDocumentKinds.DailyOutput
                && x.AuthoritativeDocumentId.HasValue)
            .Select(x => x.AuthoritativeDocumentId!.Value).Distinct().ToArray();
        if (ids.Length == 0) return [];

        return await db.ProductionOutputs.AsNoTracking()
            .Where(x => ids.Contains(x.Uid) && x.CompanyCode == scope.CompanyCode && x.BranchCode == scope.BranchCode)
            .Select(x => new DailyDocumentMachines(x.Uid, x.WorkOrderOperationId, x.DocumentRevision,
                x.PlannedMachineCode, x.ActualMachineCode, x.RowVersion))
            .ToDictionaryAsync(x => x.DocumentId, ct);
    }

    private static string? ReadConfirmedDailyMachine(ProductionQuickEntryAction action)
    {
        if (action.DocumentKind != ProductionQuickEntryDocumentKinds.DailyOutput) return null;
        try
        {
            return JsonSerializer.Deserialize<FrozenDailyOutputPayload>(action.FrozenPayloadJson, JsonOptions)?.ActualMachineCode;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static QuickEntryActionResult MapActionResult(ProductionQuickEntryAction action, IReadOnlyList<string> warnings,
        IReadOnlyDictionary<long, DailyDocumentMachines> machines)
    {
        string? url = null;
        DailyDocumentMachines? documentMachines = null;
        if (action.AuthoritativeDocumentId is long docId)
        {
            var isNew = string.Equals(action.CurrentDocumentStatus, "NEW", StringComparison.OrdinalIgnoreCase);
            url = action.DocumentKind == ProductionQuickEntryDocumentKinds.DailyOutput
                ? $"/planning/daily-production/{(isNew ? "edit" : "view")}/{docId}"
                : $"/planning/finished-good-receipts/{docId}/{(isNew ? "edit" : "view")}";
            if (action.DocumentKind == ProductionQuickEntryDocumentKinds.DailyOutput
                && machines.TryGetValue(docId, out var document) && document.OperationId == action.WorkOrderOperationId)
                documentMachines = document;
        }

        var hasSavedMachines = documentMachines is not null && action.CurrentRowVersion is { Length: > 0 } currentVersion
            && documentMachines.RowVersion.SequenceEqual(currentVersion);
        var isConfirmedRevision = hasSavedMachines && documentMachines!.Revision == action.ConfirmedDocumentRevision
            && action.Status is ProductionQuickEntryActionStatuses.DraftSaved or ProductionQuickEntryActionStatuses.Posted;

        return new QuickEntryActionResult
        {
            ActionId = action.Uid,
            ActionKey = action.ActionKey,
            ClientRowKey = action.ClientRowKey,
            SequenceNo = action.SequenceNo,
            DocumentKind = action.DocumentKind,
            GroupKey = action.GroupKey,
            ChunkIndex = action.ChunkIndex,
            WorkOrderId = action.WorkOrderId,
            WorkOrderNo = action.WorkOrderNo,
            WorkOrderOperationId = action.WorkOrderOperationId,
            OperationCode = action.OperationCode,
            PlannedMachineCode = documentMachines?.Planned,
            ActualMachineCode = isConfirmedRevision ? documentMachines!.Actual : ReadConfirmedDailyMachine(action),
            SavedActualMachineCode = hasSavedMachines ? documentMachines?.Actual : null,
            HasSavedMachineDetails = hasSavedMachines,
            WorkCentreCode = action.WorkCentreCode,
            EffectiveDate = action.EffectiveDate,
            Status = action.Status,
            CreateRequestId = action.CreateRequestId,
            PostRequestId = action.PostRequestId,
            AuthoritativeDocumentId = action.AuthoritativeDocumentId,
            AuthoritativeDocumentNo = action.AuthoritativeDocumentNo,
            OriginalDocumentRevision = action.OriginalDocumentRevision,
            CurrentDocumentStatus = action.CurrentDocumentStatus,
            CurrentDocumentRevision = action.CurrentDocumentRevision,
            CurrentRowVersion = action.CurrentRowVersion?.ToArray(),
            AttemptCount = action.AttemptCount,
            LastAttemptAtUtc = action.LastAttemptAtUtc,
            ErrorCategory = action.ErrorCategory,
            LastError = action.LastError,
            Warnings = warnings,
            OpenDocumentUrl = url,
        };
    }

    private async Task<ProductionQuickEntryAction?> LoadActionNoTrackingAsync(
        InventoryTenantScope scope, long actionId, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.ProductionQuickEntryActions.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Uid == actionId && x.CompanyCode == scope.CompanyCode && x.BranchCode == scope.BranchCode, ct);
    }

    private static async Task<(bool DailyBlocked, string? DailyMsg, bool FgBlocked, string? FgMsg)> EvaluateQaGateStatusAsync(
        AppDbContext db, string companyCode, CancellationToken ct)
    {
        var ready = await QaSchemaReadiness.EvaluateAsync(db, ct);
        var nonGood = ready.ForFeature(ready.NonGood);
        var finalFg = ready.ForFeature(ready.FinalFg);

        bool dailyBlocked = false;
        string? dailyMsg = null;
        bool fgBlocked = false;
        string? fgMsg = null;

        QaPolicy? policy = null;
        if ((!nonGood.Skip && nonGood.Error is null) || (!finalFg.Skip && finalFg.Error is null))
            policy = await QaPolicyService.LoadPublishedAsync(db, companyCode, ct);

        if (!nonGood.Skip)
        {
            if (nonGood.Error is not null)
            {
                dailyBlocked = true;
                dailyMsg = nonGood.Error;
            }
            else if (policy?.NonGoodEnabled == true)
            {
                dailyBlocked = true;
                dailyMsg = QaReadinessMessages.QuickEntryDailyRequiresStandard;
            }
        }

        if (!finalFg.Skip)
        {
            if (finalFg.Error is not null)
            {
                fgBlocked = true;
                fgMsg = finalFg.Error;
            }
            else if (policy?.FinalFgInspectionEnabled == true)
            {
                fgBlocked = true;
                fgMsg = QaReadinessMessages.QuickEntryFgRequiresStandard;
            }
        }

        return (dailyBlocked, dailyMsg, fgBlocked, fgMsg);
    }

    private async Task<bool> IsFeatureEnabledAsync(CancellationToken ct) =>
        await _settings.GetFlagAsync(
            AppSettingModules.Production,
            AppSettingCatalogue.ProductionKeys.ProductionQuickEntryEnabled,
            ct);

    private async Task<bool> CanAccessQuickEntryKindAsync(string documentKind, CancellationToken ct)
    {
        if (!await _access.CanAsync(MenuCodes.PlanningProductionQuickEntry, PermissionCodes.Access, ct))
            return false;
        var sourceMenu = documentKind == ProductionQuickEntryDocumentKinds.DailyOutput
            ? MenuCodes.PlanningDailyProduction
            : MenuCodes.PlanningFinishedGoodReceipt;
        return await _access.CanAsync(sourceMenu, PermissionCodes.Access, ct);
    }

    private InventoryTenantScope? WriteScope()
    {
        var scope = _tenant.TryWriteScope();
        return scope is null || string.IsNullOrWhiteSpace(scope.BranchCode) ? null : scope;
    }

    private void TouchAction(AppDbContext db, ProductionQuickEntryAction action, InventoryTenantScope scope)
    {
        action.ModifiedDate = _clock.Now;
        action.ModifiedBy = TruncateUser(scope.UserId);
        if (!db.Database.IsSqlServer())
            action.RowVersion = AdvanceRowVersion(action.RowVersion);
    }

    private static bool IsValidDocumentKind(string? kind) =>
        kind is ProductionQuickEntryDocumentKinds.DailyOutput or ProductionQuickEntryDocumentKinds.FgReceipt;

    private static string? NormalizeMode(string? mode) =>
        mode is ProductionQuickEntryModes.SaveOnly or ProductionQuickEntryModes.PostOnly or ProductionQuickEntryModes.SaveAndPost
            ? mode
            : null;

    private static bool IsEnteredDailyRow(QuickEntryDailyRowCommand row) =>
        row.GoodQty > 0m || row.ScrapQty > 0m || row.RejectQty > 0m || row.HoldQty > 0m;

    private static string ClassifyError(IvMasterErrorCode code, string? message)
    {
        if (code == IvMasterErrorCode.AccessDenied) return ProductionQuickEntryErrorCategories.Permission;
        if (code == IvMasterErrorCode.Concurrency) return ProductionQuickEntryErrorCategories.Concurrency;
        var text = message ?? string.Empty;
        if (text.Contains("frozen", StringComparison.OrdinalIgnoreCase)
            || text.Contains("quality", StringComparison.OrdinalIgnoreCase)
            || text.Contains("QA", StringComparison.Ordinal))
            return ProductionQuickEntryErrorCategories.QaFrozen;
        if (text.Contains("period", StringComparison.OrdinalIgnoreCase) && text.Contains("closed", StringComparison.OrdinalIgnoreCase))
            return ProductionQuickEntryErrorCategories.PeriodClosed;
        if (text.Contains("insufficient", StringComparison.OrdinalIgnoreCase)
            || text.Contains("exceeds", StringComparison.OrdinalIgnoreCase)
            || text.Contains("available", StringComparison.OrdinalIgnoreCase))
            return ProductionQuickEntryErrorCategories.StockUnavailable;
        return ProductionQuickEntryErrorCategories.Validation;
    }

    private static string TruncateUser(string userId) => userId.Length > 10 ? userId[..10] : userId;
    private static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static string? Truncate(string? value, int maxLen) =>
        string.IsNullOrWhiteSpace(value) ? null : (value.Length <= maxLen ? value : value[..maxLen]);

    private static byte[] AdvanceRowVersion(byte[]? current)
    {
        var next = new byte[8];
        if (current is { Length: > 0 })
        {
            var copyLen = Math.Min(current.Length, 8);
            Array.Copy(current, 0, next, 8 - copyLen, copyLen);
        }

        for (var i = next.Length - 1; i >= 0; i--)
        {
            if (next[i] < byte.MaxValue)
            {
                next[i]++;
                return next;
            }
            next[i] = 0;
        }
        next[7] = 1;
        return next;
    }

    private sealed class FrozenDailyOutputPayload
    {
        public long WorkOrderOperationId { get; set; }
        public string CreateRequestId { get; set; } = string.Empty;
        public DateTime ProductionDate { get; set; }
        public string? ShiftCode { get; set; }
        public string? ActualMachineCode { get; set; }
        public string? OperatorCode { get; set; }
        public decimal GoodQty { get; set; }
        public decimal ScrapQty { get; set; }
        public decimal RejectQty { get; set; }
        public decimal HoldQty { get; set; }
        public string OutputLotNo { get; set; } = string.Empty;
        public bool UseStandardMaterials { get; set; } = true;
        public List<ProductionOutputMaterialInput> Materials { get; set; } = [];
        public bool EditedAfterSave { get; set; }
    }

    private sealed class FrozenFgReceiptPayload
    {
        public long WorkOrderId { get; set; }
        public DateTime EffectiveDate { get; set; }
        public string? RefNo { get; set; }
        public string? Remarks { get; set; }
        public Guid CreateRequestId { get; set; }
        public List<FinishedGoodReceiptLineInput> Lines { get; set; } = [];
    }
}
