using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Quality;
using ErpWeb.Core.Services;
using Microsoft.Extensions.Logging;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Planning;
using ErpWeb.Model.Entities.Production;
using Microsoft.EntityFrameworkCore;
using ErpWeb.Core.StockLedger;
using ErpWeb.Core.Transactions;
using ErpWeb.Core.Settings;

namespace ErpWeb.Core.Production;

public sealed partial class ProductionOutputService : IProductionOutputService
{
    internal static Action? TestHookAfterOutputValuation;
    internal static Action? TestHookBeforeQuickCreateIntentInsert;
    internal static Action? TestHookAfterQuickCreateCommit;

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IInventoryTenantContext _tenant;
    private readonly IAccessRightService _access;
    private readonly ICurrentDateService _clock;
    private readonly IRunningNumberService _runningNumbers;
    private readonly IStockPostingCoordinator _stockCoordinator;
    private readonly IProductionOperationEligibilityService _operationEligibility;
    private readonly IAppSettingService? _settings;
    private readonly ProductionAbsorbedCostCalculator _absorbedCostCalculator = new();
    private readonly ILogger? _logger;
    private readonly IQaLogicalHoldAuthorization? _qaHold;
    private readonly IQaNonGoodAuthorization _qaNonGood;

    public ProductionOutputService(
        IDbContextFactory<AppDbContext> dbFactory,
        IInventoryTenantContext tenant,
        IAccessRightService access,
        ICurrentDateService clock,
        IRunningNumberService runningNumbers,
        IStockPostingCoordinator stockCoordinator,
        IProductionOperationEligibilityService? operationEligibility = null,
        IAppSettingService? settings = null,
        ILogger<ProductionOutputService>? logger = null,
        IQaLogicalHoldAuthorization? qaHold = null,
        IQaNonGoodAuthorization? qaNonGood = null)
    {
        _logger = logger;
        _qaHold = qaHold;
        _qaNonGood = qaNonGood ?? DisabledQaNonGoodAuthorization.Instance;
        _dbFactory = dbFactory;
        _tenant = tenant;
        _access = access;
        _clock = clock;
        _runningNumbers = runningNumbers;
        _stockCoordinator = stockCoordinator ?? throw new ArgumentNullException(nameof(stockCoordinator));
        _operationEligibility = operationEligibility ?? new ProductionOperationEligibilityService();
        _settings = settings;
    }

    public async Task<IvMasterOperationResult<ProductionOutputDetail>> CreateAsync(
        ProductionOutputCreateRequest request, CancellationToken cancellationToken = default)
    {
        if (!await CanAccessAsync(PermissionCodes.Add, cancellationToken))
            return Fail("Access denied.", IvMasterErrorCode.AccessDenied);

        if (!Guid.TryParseExact(request.CreateRequestId, "N", out _))
            return Fail("CreateRequestId must be a GUID in N format.");
        var createFingerprint = CreateRequestFingerprint(request);

        var scope = WriteScope();
        if (scope is null) return Fail("A company, branch and user scope is required.", IvMasterErrorCode.InvalidScope);

        if ((request.OutputLotNo?.Trim().Length ?? 0) > 50)
            return Fail("Output lot number is limited to 50 characters.");

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var executionWorkOrderId = await db.ProductionWorkOrderOperations.AsNoTracking()
            .Where(x => x.Uid == request.WorkOrderOperationId
                && x.WorkOrder != null
                && x.WorkOrder.CompanyCode == scope.CompanyCode
                && x.WorkOrder.BranchCode == scope.BranchCode)
            .Select(x => (long?)x.WorkOrder!.Uid)
            .SingleOrDefaultAsync(cancellationToken);
        if (executionWorkOrderId is null)
            return Fail("Work Order operation was not found.", IvMasterErrorCode.NotFound);

        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            await ProductionWorkOrderExecutionLock.AcquireAsync(
                db, scope.CompanyCode, scope.BranchCode!, executionWorkOrderId.Value, cancellationToken);
            var replay = await db.ProductionOutputs.SingleOrDefaultAsync(x =>
                x.CompanyCode == scope.CompanyCode
                && x.BranchCode == scope.BranchCode
                && x.CreateRequestId == request.CreateRequestId, cancellationToken);
            if (replay is not null)
            {
                if (!string.Equals(replay.CreateRequestFingerprint, createFingerprint, StringComparison.Ordinal))
                    return Fail("CreateRequestId was already used with a different Daily Production payload.", IvMasterErrorCode.Concurrency);

                await tx.CommitAsync(cancellationToken);
                return Ok(await MapDetailAsync(db, scope, replay.Uid, cancellationToken));
            }
            if (await IvPeriodCloseGuard.EnsureOpenAsync(db, scope.CompanyCode, scope.BranchCode!,
                    request.ProductionDate, cancellationToken) is string periodError)
                return Fail(periodError);

        var wipConsumptionPolicy = await ResolveWipConsumptionPolicyAsync(scope.CompanyCode, cancellationToken);

        var operation = await LoadOperationGraphAsync(db, scope, request.WorkOrderOperationId, cancellationToken);
        if (operation is null)
            return Fail("Work Order operation was not found.");

        var validation = ValidateQuantities(request);
        if (validation is not null) return Fail(validation);

        var routeStep = operation.RouteStep;
        if (routeStep is null)
            return Fail("The Work Order operation has no route step.");
        var order = operation.WorkOrder;
        if (order is null)
            return Fail("The Work Order operation has no Work Order.");

        if (order.Status is not (ProductionWorkOrderStatuses.Released or ProductionWorkOrderStatuses.InProgress))
            return Fail("Work Order must be RELEASED or IN_PROGRESS.");
        if (string.IsNullOrWhiteSpace(routeStep.OutputType))
            return Fail("Route step OutputType is missing; refresh and release the Work Order snapshot.");
        if (routeStep.YieldPercent is not null and not 100m)
            return Fail("Non-100% yield is not supported in this milestone.");
        if (!ProductionSnapshotHashVersions.SupportsDailyProduction(order.SnapshotHashVersion))
            return Fail("Work Order snapshot must be refreshed to the current production costing contract before Daily Production.");
        if (IvQty.Round(operation.PlannedOutputQty - operation.GoodQty) <= 0m)
            return Fail("The Work Order operation has no remaining Good quantity.");

        var sequenceGraph = await LoadSequenceGraphAsync(db, order.Uid, cancellationToken);
        var sequence = _operationEligibility.Evaluate(
            operation, sequenceGraph.RouteSteps, sequenceGraph.Operations);
        if (!sequence.IsEligible)
            return Fail(sequence.BlockingReason!);

        var referenceError = await ValidateReferencesAsync(
            db, scope, operation, request.ShiftCode, request.ActualMachineCode, request.OperatorCode,
            cancellationToken);
        if (referenceError is not null)
            return Fail(referenceError);

        var now = _clock.Now;
        var user = TruncateUser(scope.UserId);
        var documentNo = await AllocateDocumentNoAsync(db, scope.CompanyCode, cancellationToken);
        var outputLotNo = ResolveOutputLotNo(request.OutputLotNo, documentNo);

        var output = new ProductionOutput
        {
            CompanyCode = scope.CompanyCode,
            BranchCode = scope.BranchCode!,
            DocumentNo = documentNo,
            Status = ProductionOutputStatuses.New,
            WipConsumptionPolicy = wipConsumptionPolicy,
            WorkOrderId = order.Uid,
            RouteStepId = routeStep.Uid,
            WorkOrderOperationId = operation.Uid,
            ProductionDate = request.ProductionDate,
            ShiftCode = Normalize(request.ShiftCode),
            PlannedMachineCode = SelectedMachine(operation)?.MachineCode,
            ActualMachineCode = Normalize(request.ActualMachineCode),
            OperatorCode = Normalize(request.OperatorCode),
            GoodQty = IvQty.Round(request.GoodQty),
            ScrapQty = IvQty.Round(request.ScrapQty),
            RejectQty = IvQty.Round(request.RejectQty),
            HoldQty = IvQty.Round(request.HoldQty),
            OutputUom = routeStep.OutputUom ?? operation.PlannedOutputUom ?? order.OutputUom ?? string.Empty,
            OutputItemCode = routeStep.OutputItemCode,
            OutputType = routeStep.OutputType,
            OutputLotNo = outputLotNo,
            SnapshotRevision = order.SnapshotRevision,
            SnapshotHash = order.SnapshotHash ?? string.Empty,
            CreateRequestId = request.CreateRequestId,
            CreateRequestFingerprint = createFingerprint,
            CreatedDate = now,
            CreatedBy = user,
        };
        db.ProductionOutputs.Add(output);
        await db.SaveChangesAsync(cancellationToken);

        var materialError = await PersistMaterialFactsAsync(
            db, scope, output, operation, request.Materials ?? [], interactive: true, cancellationToken);
        if (materialError is not null)
            return Fail(materialError);

        db.ProductionPostingLinks.Add(new ProductionPostingLink
        {
            CompanyCode = scope.CompanyCode,
            BranchCode = scope.BranchCode!,
            CommandType = ProductionPostingCommandTypes.OutputPost,
            PostingRequestId = Guid.NewGuid().ToString("N"),
            DocumentRevision = output.DocumentRevision,
            WorkOrderId = order.Uid,
            ProductionDocumentType = ProductionDocumentTypes.ProductionOutput,
            ProductionDocumentNo = documentNo,
            ProductionDocumentLineId = output.Uid,
            SnapshotRevision = order.SnapshotRevision,
            SnapshotHash = order.SnapshotHash,
            Status = ProductionPostingLinkStatuses.Draft,
            CreatedDate = now,
            CreatedBy = user,
        });
        await db.SaveChangesAsync(cancellationToken);

        await tx.CommitAsync(cancellationToken);
        return Ok(await MapDetailAsync(db, scope, output.Uid, cancellationToken));
        }
        catch (DbUpdateException)
        {
            await tx.RollbackAsync(cancellationToken);
            db.ChangeTracker.Clear();
            var replay = await db.ProductionOutputs.AsNoTracking().SingleOrDefaultAsync(x =>
                x.CompanyCode == scope.CompanyCode
                && x.BranchCode == scope.BranchCode
                && x.CreateRequestId == request.CreateRequestId, cancellationToken);
            if (replay is not null && string.Equals(replay.CreateRequestFingerprint, createFingerprint, StringComparison.Ordinal))
                return Ok(await MapDetailAsync(db, scope, replay.Uid, cancellationToken));

            return Fail("Daily Production creation conflicted with another request; retry with the same CreateRequestId.",
                IvMasterErrorCode.Concurrency);
        }
        catch (ProductionWorkOrderExecutionLockException ex)
        {
            await tx.RollbackAsync(CancellationToken.None);
            return Fail(ex.Message, IvMasterErrorCode.Concurrency);
        }
    }

    public async Task<IvMasterOperationResult<ProductionOutputQuickCreateResult>> CreateWithDurableIntentAsync(
        ProductionOutputQuickCreateRequest quickRequest, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(quickRequest);
        var request = quickRequest.Create ?? throw new ArgumentNullException(nameof(quickRequest.Create));

        if (!await CanAccessAsync(PermissionCodes.Add, cancellationToken))
            return IvMasterOperationResult<ProductionOutputQuickCreateResult>.Fail(IvMasterErrorCode.AccessDenied, "Access denied.");

        if (!Guid.TryParseExact(request.CreateRequestId, "N", out _))
            return IvMasterOperationResult<ProductionOutputQuickCreateResult>.Fail(IvMasterErrorCode.Validation, "CreateRequestId must be a GUID in N format.");
        if (request.ProductionDate == default)
            return IvMasterOperationResult<ProductionOutputQuickCreateResult>.Fail(IvMasterErrorCode.Validation, "An explicit production date/time is required.");

        var createFingerprint = CreateRequestFingerprint(request);
        var scope = WriteScope();
        if (scope is null)
            return IvMasterOperationResult<ProductionOutputQuickCreateResult>.Fail(IvMasterErrorCode.InvalidScope, "A company, branch and user scope is required.");

        if ((request.OutputLotNo?.Trim().Length ?? 0) > 50)
            return IvMasterOperationResult<ProductionOutputQuickCreateResult>.Fail(IvMasterErrorCode.Validation, "Output lot number is limited to 50 characters.");

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        if (quickRequest.QuickEntryActionId is long actionId)
        {
            var actionValid = await db.ProductionQuickEntryActions.AsNoTracking().AnyAsync(x =>
                x.Uid == actionId
                && x.CompanyCode == scope.CompanyCode
                && x.BranchCode == scope.BranchCode
                && x.DocumentKind == ProductionQuickEntryDocumentKinds.DailyOutput
                && x.CreateRequestId == request.CreateRequestId, cancellationToken);
            if (!actionValid)
                return IvMasterOperationResult<ProductionOutputQuickCreateResult>.Fail(
                    IvMasterErrorCode.Validation,
                    "Quick-entry action context is invalid or does not match this CreateRequestId.");
        }

        var executionWorkOrderId = await db.ProductionWorkOrderOperations.AsNoTracking()
            .Where(x => x.Uid == request.WorkOrderOperationId
                && x.WorkOrder != null
                && x.WorkOrder.CompanyCode == scope.CompanyCode
                && x.WorkOrder.BranchCode == scope.BranchCode)
            .Select(x => (long?)x.WorkOrder!.Uid)
            .SingleOrDefaultAsync(cancellationToken);
        if (executionWorkOrderId is null)
        {
            // Mapping lookup must survive even if the operation is no longer present.
            var existingIntent = await FindQuickOutputIntentAsync(db, scope, request.CreateRequestId, cancellationToken);
            if (existingIntent is not null)
                return await BuildQuickOutputReplayResultAsync(db, scope, existingIntent, createFingerprint, cancellationToken);

            return IvMasterOperationResult<ProductionOutputQuickCreateResult>.Fail(
                IvMasterErrorCode.NotFound, "Work Order operation was not found.");
        }

        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            await ProductionWorkOrderExecutionLock.AcquireAsync(
                db, scope.CompanyCode, scope.BranchCode!, executionWorkOrderId.Value, cancellationToken);

            var existingIntent = await FindQuickOutputIntentAsync(db, scope, request.CreateRequestId, cancellationToken);
            if (existingIntent is not null)
            {
                await tx.CommitAsync(cancellationToken);
                return await BuildQuickOutputReplayResultAsync(db, scope, existingIntent, createFingerprint, cancellationToken);
            }

            var unmappedLive = await db.ProductionOutputs.AsNoTracking().SingleOrDefaultAsync(x =>
                x.CompanyCode == scope.CompanyCode
                && x.BranchCode == scope.BranchCode
                && x.CreateRequestId == request.CreateRequestId, cancellationToken);
            if (unmappedLive is not null)
            {
                return IvMasterOperationResult<ProductionOutputQuickCreateResult>.Fail(
                    IvMasterErrorCode.Concurrency,
                    "CreateRequestId already exists on a Daily Production document without a quick-entry intent mapping; manual reconciliation is required.");
            }

            if (await IvPeriodCloseGuard.EnsureOpenAsync(db, scope.CompanyCode, scope.BranchCode!,
                    request.ProductionDate, cancellationToken) is string periodError)
                return IvMasterOperationResult<ProductionOutputQuickCreateResult>.Fail(IvMasterErrorCode.Validation, periodError);

            var wipConsumptionPolicy = await ResolveWipConsumptionPolicyAsync(scope.CompanyCode, cancellationToken);
            var operation = await LoadOperationGraphAsync(db, scope, request.WorkOrderOperationId, cancellationToken);
            if (operation is null)
                return IvMasterOperationResult<ProductionOutputQuickCreateResult>.Fail(IvMasterErrorCode.NotFound, "Work Order operation was not found.");

            var validation = ValidateQuantities(request);
            if (validation is not null)
                return IvMasterOperationResult<ProductionOutputQuickCreateResult>.Fail(IvMasterErrorCode.Validation, validation);

            var routeStep = operation.RouteStep;
            if (routeStep is null)
                return IvMasterOperationResult<ProductionOutputQuickCreateResult>.Fail(IvMasterErrorCode.Validation, "The Work Order operation has no route step.");
            var order = operation.WorkOrder;
            if (order is null)
                return IvMasterOperationResult<ProductionOutputQuickCreateResult>.Fail(IvMasterErrorCode.Validation, "The Work Order operation has no Work Order.");

            if (order.Status is not (ProductionWorkOrderStatuses.Released or ProductionWorkOrderStatuses.InProgress))
                return IvMasterOperationResult<ProductionOutputQuickCreateResult>.Fail(IvMasterErrorCode.Validation, "Work Order must be RELEASED or IN_PROGRESS.");
            if (string.IsNullOrWhiteSpace(routeStep.OutputType))
                return IvMasterOperationResult<ProductionOutputQuickCreateResult>.Fail(IvMasterErrorCode.Validation, "Route step OutputType is missing; refresh and release the Work Order snapshot.");
            if (routeStep.YieldPercent is not null and not 100m)
                return IvMasterOperationResult<ProductionOutputQuickCreateResult>.Fail(IvMasterErrorCode.Validation, "Non-100% yield is not supported in this milestone.");
            if (!ProductionSnapshotHashVersions.SupportsDailyProduction(order.SnapshotHashVersion))
                return IvMasterOperationResult<ProductionOutputQuickCreateResult>.Fail(IvMasterErrorCode.Validation, "Work Order snapshot must be refreshed to the current production costing contract before Daily Production.");
            if (IvQty.Round(operation.PlannedOutputQty - operation.GoodQty) <= 0m)
                return IvMasterOperationResult<ProductionOutputQuickCreateResult>.Fail(IvMasterErrorCode.Validation, "The Work Order operation has no remaining Good quantity.");

            var sequenceGraph = await LoadSequenceGraphAsync(db, order.Uid, cancellationToken);
            var sequence = _operationEligibility.Evaluate(operation, sequenceGraph.RouteSteps, sequenceGraph.Operations);
            if (!sequence.IsEligible)
                return IvMasterOperationResult<ProductionOutputQuickCreateResult>.Fail(IvMasterErrorCode.Validation, sequence.BlockingReason!);

            var referenceError = await ValidateReferencesAsync(
                db, scope, operation, request.ShiftCode, request.ActualMachineCode, request.OperatorCode, cancellationToken);
            if (referenceError is not null)
                return IvMasterOperationResult<ProductionOutputQuickCreateResult>.Fail(IvMasterErrorCode.Validation, referenceError);

            var now = _clock.Now;
            var user = TruncateUser(scope.UserId);
            var documentNo = await AllocateDocumentNoAsync(db, scope.CompanyCode, cancellationToken);
            var outputLotNo = ResolveOutputLotNo(request.OutputLotNo, documentNo);

            var output = new ProductionOutput
            {
                CompanyCode = scope.CompanyCode,
                BranchCode = scope.BranchCode!,
                DocumentNo = documentNo,
                Status = ProductionOutputStatuses.New,
                WipConsumptionPolicy = wipConsumptionPolicy,
                WorkOrderId = order.Uid,
                RouteStepId = routeStep.Uid,
                WorkOrderOperationId = operation.Uid,
                ProductionDate = request.ProductionDate,
                ShiftCode = Normalize(request.ShiftCode),
                PlannedMachineCode = SelectedMachine(operation)?.MachineCode,
                ActualMachineCode = Normalize(request.ActualMachineCode),
                OperatorCode = Normalize(request.OperatorCode),
                GoodQty = IvQty.Round(request.GoodQty),
                ScrapQty = IvQty.Round(request.ScrapQty),
                RejectQty = IvQty.Round(request.RejectQty),
                HoldQty = IvQty.Round(request.HoldQty),
                OutputUom = routeStep.OutputUom ?? operation.PlannedOutputUom ?? order.OutputUom ?? string.Empty,
                OutputItemCode = routeStep.OutputItemCode,
                OutputType = routeStep.OutputType,
                OutputLotNo = outputLotNo,
                SnapshotRevision = order.SnapshotRevision,
                SnapshotHash = order.SnapshotHash ?? string.Empty,
                CreateRequestId = request.CreateRequestId,
                CreateRequestFingerprint = createFingerprint,
                CreatedDate = now,
                CreatedBy = user,
                RowVersion = db.Database.IsSqlServer() ? [] : [0, 0, 0, 0, 0, 0, 0, 1],
            };
            db.ProductionOutputs.Add(output);
            await db.SaveChangesAsync(cancellationToken);

            var materialError = await PersistMaterialFactsAsync(
                db, scope, output, operation, request.Materials ?? [], interactive: true, cancellationToken);
            if (materialError is not null)
                return IvMasterOperationResult<ProductionOutputQuickCreateResult>.Fail(IvMasterErrorCode.Validation, materialError);

            db.ProductionPostingLinks.Add(new ProductionPostingLink
            {
                CompanyCode = scope.CompanyCode,
                BranchCode = scope.BranchCode!,
                CommandType = ProductionPostingCommandTypes.OutputPost,
                PostingRequestId = Guid.NewGuid().ToString("N"),
                DocumentRevision = output.DocumentRevision,
                WorkOrderId = order.Uid,
                ProductionDocumentType = ProductionDocumentTypes.ProductionOutput,
                ProductionDocumentNo = documentNo,
                ProductionDocumentLineId = output.Uid,
                SnapshotRevision = order.SnapshotRevision,
                SnapshotHash = order.SnapshotHash,
                Status = ProductionPostingLinkStatuses.Draft,
                CreatedDate = now,
                CreatedBy = user,
            });
            await db.SaveChangesAsync(cancellationToken);

            // Capture committed draft evidence after final document SaveChanges and before commit.
            var committedRevision = output.DocumentRevision;
            var committedRowVersion = output.RowVersion.ToArray();

            TestHookBeforeQuickCreateIntentInsert?.Invoke();
            db.ProductionQuickEntryCreateIntents.Add(new ProductionQuickEntryCreateIntent
            {
                CompanyCode = scope.CompanyCode,
                BranchCode = scope.BranchCode!,
                DocumentKind = ProductionQuickEntryDocumentKinds.DailyOutput,
                CreateRequestId = request.CreateRequestId,
                FingerprintVersion = 1,
                RequestFingerprint = createFingerprint,
                AuthoritativeDocumentId = output.Uid,
                AuthoritativeDocumentNo = documentNo,
                OriginalDocumentRevision = committedRevision,
                OriginalRowVersion = committedRowVersion,
                BatchActionId = quickRequest.QuickEntryActionId,
                CreatedDate = now,
                CreatedBy = user,
            });
            await db.SaveChangesAsync(cancellationToken);

            await tx.CommitAsync(cancellationToken);
            TestHookAfterQuickCreateCommit?.Invoke();

            var current = await MapDetailAsync(db, scope, output.Uid, cancellationToken);
            var changedAfterCommit = current is not null
                && (!string.Equals(current.Status, ProductionOutputStatuses.New, StringComparison.Ordinal)
                    || current.DocumentRevision != committedRevision
                    || !current.RowVersion.SequenceEqual(committedRowVersion));
            return IvMasterOperationResult<ProductionOutputQuickCreateResult>.Ok(new ProductionOutputQuickCreateResult
            {
                WasReplay = false,
                AuthoritativeDocumentId = output.Uid,
                AuthoritativeDocumentNo = documentNo,
                OriginalDocumentRevision = committedRevision,
                OriginalRowVersion = committedRowVersion,
                CurrentDocument = current,
                WasDeletedAfterCommit = current is null,
                WasChangedAfterCommit = changedAfterCommit,
            });
        }
        catch (DbUpdateException)
        {
            await tx.RollbackAsync(CancellationToken.None);
            await using var reconcileDb = await _dbFactory.CreateDbContextAsync(cancellationToken);
            var replayIntent = await FindQuickOutputIntentAsync(reconcileDb, scope, request.CreateRequestId, cancellationToken);
            if (replayIntent is not null)
                return await BuildQuickOutputReplayResultAsync(reconcileDb, scope, replayIntent, createFingerprint, cancellationToken);

            return IvMasterOperationResult<ProductionOutputQuickCreateResult>.Fail(
                IvMasterErrorCode.Concurrency,
                "Daily Production creation conflicted with another request; reconcile with the same CreateRequestId.");
        }
        catch (ProductionWorkOrderExecutionLockException ex)
        {
            await tx.RollbackAsync(CancellationToken.None);
            return IvMasterOperationResult<ProductionOutputQuickCreateResult>.Fail(IvMasterErrorCode.Concurrency, ex.Message);
        }
    }

    private static Task<ProductionQuickEntryCreateIntent?> FindQuickOutputIntentAsync(
        AppDbContext db, InventoryTenantScope scope, string createRequestId, CancellationToken ct) =>
        db.ProductionQuickEntryCreateIntents.AsNoTracking().SingleOrDefaultAsync(x =>
            x.CompanyCode == scope.CompanyCode
            && x.BranchCode == scope.BranchCode
            && x.DocumentKind == ProductionQuickEntryDocumentKinds.DailyOutput
            && x.CreateRequestId == createRequestId, ct);

    private static async Task<IvMasterOperationResult<ProductionOutputQuickCreateResult>> BuildQuickOutputReplayResultAsync(
        AppDbContext db,
        InventoryTenantScope scope,
        ProductionQuickEntryCreateIntent intent,
        string requestFingerprint,
        CancellationToken ct)
    {
        if (!string.Equals(intent.RequestFingerprint, requestFingerprint, StringComparison.Ordinal))
            return IvMasterOperationResult<ProductionOutputQuickCreateResult>.Fail(
                IvMasterErrorCode.Concurrency,
                "CreateRequestId was already used with a different Daily Production payload.");

        var current = await MapDetailAsync(db, scope, intent.AuthoritativeDocumentId, ct);
        var deletedAfterCommit = current is null;
        var changedAfterCommit = current is not null
            && (!string.Equals(current.Status, ProductionOutputStatuses.New, StringComparison.Ordinal)
                || current.DocumentRevision != intent.OriginalDocumentRevision
                || !current.RowVersion.SequenceEqual(intent.OriginalRowVersion));

        return IvMasterOperationResult<ProductionOutputQuickCreateResult>.Ok(new ProductionOutputQuickCreateResult
        {
            WasReplay = true,
            AuthoritativeDocumentId = intent.AuthoritativeDocumentId,
            AuthoritativeDocumentNo = intent.AuthoritativeDocumentNo,
            OriginalDocumentRevision = intent.OriginalDocumentRevision,
            OriginalRowVersion = intent.OriginalRowVersion.ToArray(),
            CurrentDocument = current,
            WasDeletedAfterCommit = deletedAfterCommit,
            WasChangedAfterCommit = changedAfterCommit,
        });
    }

    public async Task<IvMasterOperationResult<ProductionOutputDetail>> UpdateAsync(
        ProductionOutputUpdateRequest request, CancellationToken cancellationToken = default)
    {
        if (!await CanAccessAsync(PermissionCodes.Edit, cancellationToken))
            return Fail("Access denied.", IvMasterErrorCode.AccessDenied);
        var scope = WriteScope();
        if (scope is null) return Fail("A company, branch and user scope is required.", IvMasterErrorCode.InvalidScope);

        if ((request.OutputLotNo?.Trim().Length ?? 0) > 50)
            return Fail("Output lot number is limited to 50 characters.");

        var validation = ValidateQuantities(request);
        if (validation is not null) return Fail(validation);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var executionWorkOrderId = await db.ProductionOutputs.AsNoTracking()
            .Where(x => x.Uid == request.OutputId
                && x.CompanyCode == scope.CompanyCode
                && x.BranchCode == scope.BranchCode)
            .Select(x => (long?)x.WorkOrderId)
            .SingleOrDefaultAsync(cancellationToken);
        if (executionWorkOrderId is null)
            return Fail("Production output was not found.", IvMasterErrorCode.NotFound);

        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            await ProductionWorkOrderExecutionLock.AcquireAsync(
                db, scope.CompanyCode, scope.BranchCode!, executionWorkOrderId.Value, cancellationToken);
            var output = await LockOutputAsync(db, scope.CompanyCode, scope.BranchCode!, request.OutputId, cancellationToken);
            if (output is null) return Fail("Production output was not found.", IvMasterErrorCode.NotFound);
            if (output.WorkOrderId != executionWorkOrderId.Value)
                return Fail("The document was changed by another user.", IvMasterErrorCode.Concurrency);
            if (output.DeletedAtUtc is not null)
                return Fail(TransactionLifecycleGuard.ArchivedError(output.DeletedAtUtc, "This production output")!);
            if (output.Status != ProductionOutputStatuses.New)
                return Fail("Only NEW drafts can be edited.");
            if (!output.RowVersion.SequenceEqual(request.RowVersion ?? []))
                return Fail("The document was changed by another user.", IvMasterErrorCode.Concurrency);
            if (request.WorkOrderOperationId != output.WorkOrderOperationId)
                return Fail("The Work Order operation cannot be changed after the draft is created.");
            if (await IvPeriodCloseGuard.EnsureOpenAsync(db, scope.CompanyCode, scope.BranchCode!,
                    request.ProductionDate, cancellationToken) is string periodError)
                return Fail(periodError);

            var operation = await LoadOperationGraphAsync(db, scope, output.WorkOrderOperationId, cancellationToken);
            if (operation is null)
                return Fail("The saved Work Order operation was not found.", IvMasterErrorCode.NotFound);

            var referenceError = await ValidateReferenceChangesAsync(
                db, scope, operation, output, request, cancellationToken);
            if (referenceError is not null)
                return Fail(referenceError);

            db.Entry(output).Property(x => x.RowVersion).OriginalValue = request.RowVersion ?? [];

            output.ProductionDate = request.ProductionDate;
            output.ShiftCode = Normalize(request.ShiftCode);
            output.ActualMachineCode = Normalize(request.ActualMachineCode);
            output.OperatorCode = Normalize(request.OperatorCode);
            output.GoodQty = IvQty.Round(request.GoodQty);
            output.ScrapQty = IvQty.Round(request.ScrapQty);
            output.RejectQty = IvQty.Round(request.RejectQty);
            output.HoldQty = IvQty.Round(request.HoldQty);
            output.OutputLotNo = ResolveOutputLotNo(request.OutputLotNo, output.DocumentNo);
            output.ModifiedDate = _clock.Now;
            output.ModifiedBy = TruncateUser(scope.UserId);
            // Force parent rowversion advancement even on material-only or same-clock edits so
            // guarded posting rejects any concurrent draft mutation.
            db.Entry(output).Property(x => x.WorkOrderOperationId).IsModified = true;
            if (!db.Database.IsSqlServer())
                output.RowVersion = AdvanceNonSqlServerRowVersion(output.RowVersion);

            var materialError = await PersistMaterialFactsAsync(
                db, scope, output, operation, request.Materials ?? [], interactive: true, cancellationToken);
            if (materialError is not null)
                return Fail(materialError);

            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return Ok(await MapDetailAsync(db, scope, output.Uid, cancellationToken));
        }
        catch (DbUpdateConcurrencyException)
        {
            await tx.RollbackAsync(CancellationToken.None);
            return Fail("The document was changed by another user.", IvMasterErrorCode.Concurrency);
        }
        catch (ProductionWorkOrderExecutionLockException ex)
        {
            await tx.RollbackAsync(CancellationToken.None);
            return Fail(ex.Message, IvMasterErrorCode.Concurrency);
        }
    }

    private static byte[] AdvanceNonSqlServerRowVersion(byte[]? current)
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

    public async Task<IvMasterOperationResult<bool>> DeleteAsync(long outputId, CancellationToken cancellationToken = default)
    {
        if (!await CanAccessAsync(PermissionCodes.Delete, cancellationToken))
            return IvMasterOperationResult<bool>.Fail(IvMasterErrorCode.AccessDenied, "Access denied.");
        var scope = WriteScope();
        if (scope is null)
            return IvMasterOperationResult<bool>.Fail(IvMasterErrorCode.InvalidScope, "A company, branch and user scope is required.");

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var output = await db.ProductionOutputs.SingleOrDefaultAsync(x =>
            x.Uid == outputId && x.CompanyCode == scope.CompanyCode && x.BranchCode == scope.BranchCode, cancellationToken);
        if (output is null)
            return IvMasterOperationResult<bool>.Fail(IvMasterErrorCode.NotFound, "Production output was not found.");
        if (output.DeletedAtUtc is not null)
            return IvMasterOperationResult<bool>.Ok(true);

        var decision = await TransactionDeleteApplicator.DecideAsync(
            db,
            new TransactionDeleteSubject(
                scope.CompanyCode, scope.BranchCode!,
                TransactionDeleteOwnerTypes.ProductionOutput,
                output.Uid.ToString(System.Globalization.CultureInfo.InvariantCulture),
                output.DocumentNo),
            cancellationToken);
        if (decision.Mode == TransactionDeleteMode.Block)
            return IvMasterOperationResult<bool>.Fail(
                IvMasterErrorCode.Validation,
                decision.BlockingReason ?? TransactionDeleteMessages.NotDeletableStatus);
        if (decision.Mode == TransactionDeleteMode.ArchiveHistorical)
        {
            InventoryBatchRetention.Archive(output, scope.UserId, null);
            await db.SaveChangesAsync(cancellationToken);
            return IvMasterOperationResult<bool>.Ok(true);
        }

        var link = await db.ProductionPostingLinks.SingleOrDefaultAsync(x =>
            x.CompanyCode == scope.CompanyCode
            && x.BranchCode == scope.BranchCode
            && x.CommandType == ProductionPostingCommandTypes.OutputPost
            && x.ProductionDocumentLineId == output.Uid
            && x.DocumentRevision == output.DocumentRevision
            && x.Status == ProductionPostingLinkStatuses.Draft, cancellationToken);
        if (link is not null
            && !string.Equals(link.Status, ProductionPostingLinkStatuses.Draft, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(link.Status, ProductionPostingLinkStatuses.Cancelled, StringComparison.OrdinalIgnoreCase))
        {
            InventoryBatchRetention.Archive(output, scope.UserId, null);
            await db.SaveChangesAsync(cancellationToken);
            return IvMasterOperationResult<bool>.Ok(true);
        }

        if (link is not null) db.ProductionPostingLinks.Remove(link);
        db.ProductionOutputs.Remove(output);
        await db.SaveChangesAsync(cancellationToken);
        return IvMasterOperationResult<bool>.Ok(true);
    }

    public async Task<IvMasterOperationResult<ProductionOutputDetail>> GetAsync(
        long outputId, CancellationToken cancellationToken = default)
    {
        if (!await CanAccessAsync(PermissionCodes.Access, cancellationToken))
            return Fail("Access denied.", IvMasterErrorCode.AccessDenied);
        var scope = _tenant.TryBranchScope();
        if (scope is null) return Fail("A company and branch scope is required.", IvMasterErrorCode.InvalidScope);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var detail = await MapDetailAsync(db, scope, outputId, cancellationToken);
        if (detail is null) return Fail("Production output was not found.", IvMasterErrorCode.NotFound);
        return Ok(detail);
    }

    public async Task<IvMasterOperationResult<ProductionOutputSearchPage>> SearchAsync(
        ProductionOutputSearchQuery query, CancellationToken cancellationToken = default)
    {
        if (!await CanAccessAsync(PermissionCodes.Access, cancellationToken))
            return IvMasterOperationResult<ProductionOutputSearchPage>.Fail(IvMasterErrorCode.AccessDenied, "Access denied.");
        var scope = _tenant.TryBranchScope();
        if (scope is null)
            return IvMasterOperationResult<ProductionOutputSearchPage>.Fail(IvMasterErrorCode.InvalidScope, "A company and branch scope is required.");

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var q = db.ProductionOutputs.AsNoTracking()
            .Where(x => x.CompanyCode == scope.CompanyCode && x.BranchCode == scope.BranchCode && x.DeletedAtUtc == null);
        if (!string.IsNullOrWhiteSpace(query.Status))
            q = q.Where(x => x.Status == query.Status.Trim());
        if (!string.IsNullOrWhiteSpace(query.WorkOrderNo))
        {
            var wo = query.WorkOrderNo.Trim();
            q = q.Where(x => db.ProductionWorkOrders.Any(w => w.Uid == x.WorkOrderId && w.WorkOrderNo.Contains(wo)));
        }
        if (!string.IsNullOrWhiteSpace(query.SearchText))
        {
            var term = query.SearchText.Trim();
            q = q.Where(x => x.DocumentNo.Contains(term) || x.OutputItemCode.Contains(term) || x.OutputLotNo.Contains(term));
        }

        var total = await q.CountAsync(cancellationToken);
        var take = Math.Clamp(query.Take <= 0 ? 50 : query.Take, 1, 200);
        var rows = await q.OrderByDescending(x => x.ProductionDate).ThenByDescending(x => x.Uid)
            .Skip(Math.Max(0, query.Skip)).Take(take)
            .Select(x => new ProductionOutputListRow
            {
                Uid = x.Uid,
                DocumentNo = x.DocumentNo,
                Status = x.Status,
                DocumentRevision = x.DocumentRevision,
                WipConsumptionPolicy = x.WipConsumptionPolicy,
                WorkOrderNo = db.ProductionWorkOrders.Where(w => w.Uid == x.WorkOrderId).Select(w => w.WorkOrderNo).FirstOrDefault() ?? "",
                OperationCode = db.ProductionWorkOrderOperations.Where(o => o.Uid == x.WorkOrderOperationId).Select(o => o.OperationCode).FirstOrDefault() ?? "",
                ProductionDate = x.ProductionDate,
                GoodQty = x.GoodQty,
                ScrapQty = x.ScrapQty,
                RejectQty = x.RejectQty,
                OutputItemCode = x.OutputItemCode,
                OutputLotNo = x.OutputLotNo,
            }).ToListAsync(cancellationToken);

        return IvMasterOperationResult<ProductionOutputSearchPage>.Ok(new ProductionOutputSearchPage
        {
            Rows = rows,
            TotalCount = total,
        });
    }

    private async Task<string> AllocateDocumentNoAsync(AppDbContext db, string company, CancellationToken ct)
    {
        for (var i = 0; i < 10; i++)
        {
            var seq = await _runningNumbers.GetNextAsync(db, company, RunningNumberKeys.ProductionDailyOutput, ct);
            var number = $"DP{seq:D8}";
            if (!await db.ProductionOutputs.AsNoTracking()
                    .AnyAsync(x => x.CompanyCode == company && x.DocumentNo == number, ct))
                return number;
        }
        throw new InvalidOperationException("Unable to allocate a Production Output document number.");
    }

    private async Task<ProductionWorkOrderOperation?> LoadOperationGraphAsync(
        AppDbContext db, InventoryTenantScope scope, long operationId, CancellationToken ct) =>
        await db.ProductionWorkOrderOperations
            .Include(x => x.WorkOrder)
            .Include(x => x.RouteStep)
            .Include(x => x.Materials)
            .Include(x => x.Machines)
                .ThenInclude(x => x.Labours)
            .Include(x => x.Labours)
            .SingleOrDefaultAsync(x => x.Uid == operationId
                && x.WorkOrder != null
                && x.WorkOrder.CompanyCode == scope.CompanyCode
                && x.WorkOrder.BranchCode == scope.BranchCode, ct);

    private static ProductionWorkOrderMachine? SelectedMachine(ProductionWorkOrderOperation operation) =>
        operation.Machines
            .Where(x => x.IsSelected)
            .OrderBy(x => x.Priority)
            .ThenBy(x => x.Uid)
            .FirstOrDefault();

    private static async Task<string?> ValidateReferencesAsync(
        AppDbContext db,
        InventoryTenantScope scope,
        ProductionWorkOrderOperation operation,
        string? shiftCode,
        string? actualMachineCode,
        string? operatorCode,
        CancellationToken ct)
    {
        var shift = Normalize(shiftCode);
        if (shift is not null && !await db.PrShifts.AsNoTracking().AnyAsync(x =>
                x.CompCode == scope.CompanyCode && x.ShiftCd == shift, ct))
            return $"Shift {shift} was not found in the company master.";

        if (await ValidateActualMachineAsync(db, scope, operation, actualMachineCode, ct) is { } machineError)
            return machineError;

        var operatorValue = Normalize(operatorCode);
        if (operatorValue is not null)
        {
            var active = await db.PrOperators.AsNoTracking()
                .Where(x => x.CompanyCode == scope.CompanyCode && x.Code == operatorValue)
                .Select(x => x.Active)
                .SingleOrDefaultAsync(ct);
            if (active is null)
            {
                var exists = await db.PrOperators.AsNoTracking().AnyAsync(x =>
                    x.CompanyCode == scope.CompanyCode && x.Code == operatorValue, ct);
                if (!exists)
                    return $"Operator {operatorValue} was not found in the company master.";
            }
            else if (active == false)
            {
                return $"Operator {operatorValue} is inactive.";
            }
        }

        return null;
    }

    private static async Task<string?> ValidateActualMachineAsync(
        AppDbContext db, InventoryTenantScope scope, ProductionWorkOrderOperation operation,
        string? actualMachineCode, CancellationToken ct, bool holdForPosting = false)
    {
        var machine = Normalize(actualMachineCode);
        if (machine is null) return null;

        // A physical machine code can be registered for several processes. At posting,
        // keep the validated master stable until the existing posting transaction finishes.
        var rows = holdForPosting && db.Database.IsSqlServer()
            ? db.PrMachines.FromSqlInterpolated($"SELECT * FROM dbo.PrMachine WITH (HOLDLOCK) WHERE CompCode = {scope.CompanyCode} AND Machine_Cd = {machine}")
            : db.PrMachines.Where(x => x.CompCode == scope.CompanyCode && x.MachineCd == machine);
        var matches = await rows.AsNoTracking().Select(x => new { x.ProcessCd, x.Active }).ToListAsync(ct);
        if (matches.Count == 0) return $"Machine {machine} was not found in the company master.";

        var forProcess = matches.Where(x => CodesEqual(x.ProcessCd, operation.OperationCode)).Take(2).ToList();
        if (forProcess.Count == 0) return $"Machine {machine} does not belong to process {operation.OperationCode}.";
        if (forProcess.Count > 1) return $"Machine {machine} has ambiguous master entries for process {operation.OperationCode}.";
        return forProcess[0].Active ? null : $"Machine {machine} is inactive.";
    }

    private async Task<string?> ValidateReferenceChangesAsync(
        AppDbContext db,
        InventoryTenantScope scope,
        ProductionWorkOrderOperation operation,
        ProductionOutput output,
        ProductionOutputUpdateRequest request,
        CancellationToken ct)
    {
        var shiftChanged = !CodesEqual(output.ShiftCode, request.ShiftCode);
        var machineChanged = !CodesEqual(output.ActualMachineCode, request.ActualMachineCode);
        var operatorChanged = !CodesEqual(output.OperatorCode, request.OperatorCode);

        if (!shiftChanged && !machineChanged && !operatorChanged)
            return null;

        return await ValidateReferencesAsync(
            db,
            scope,
            operation,
            shiftChanged ? request.ShiftCode : null,
            machineChanged ? request.ActualMachineCode : null,
            operatorChanged ? request.OperatorCode : null,
            ct);
    }

    private static bool CodesEqual(string? left, string? right) =>
        string.Equals(Normalize(left), Normalize(right), StringComparison.OrdinalIgnoreCase);

    private static string? ValidateQuantities(ProductionOutputCreateRequest request)
    {
        if (request.WorkOrderOperationId <= 0) return "Operation is required.";
        if (request.GoodQty < 0m || request.ScrapQty < 0m || request.RejectQty < 0m || request.HoldQty < 0m)
            return "Quantities cannot be negative.";
        if (request.GoodQty + request.ScrapQty + request.RejectQty + request.HoldQty <= 0m)
            return "At least one of Good/Scrap/Reject/Hold must be positive.";
        return null;
    }

    private async Task<bool> CanAccessAsync(string permission, CancellationToken ct) =>
        await _access.CanAsync(MenuCodes.PlanningDailyProduction, PermissionCodes.Access, ct)
        && (permission == PermissionCodes.Access
            || await _access.CanAsync(MenuCodes.PlanningDailyProduction, permission, ct));

    private InventoryTenantScope? WriteScope()
    {
        var scope = _tenant.TryWriteScope();
        return scope is null || string.IsNullOrWhiteSpace(scope.BranchCode) ? null : scope;
    }

    private static string TruncateUser(string userId) => userId.Length > 10 ? userId[..10] : userId;
    private static string? Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string ResolveOutputLotNo(string? requestedLot, string documentNo)
    {
        var lot = requestedLot?.Trim();
        return string.IsNullOrWhiteSpace(lot) ? documentNo : lot;
    }

    private async Task<string?> AssertHoldAllowsRemainingAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        long productionBalLotId,
        decimal remainingBaseQty,
        CancellationToken cancellationToken)
    {
        if (_qaHold is null)
        {
            return null;
        }

        return await _qaHold.AssertRemainingCoversHoldsAsync(
            db, companyCode, branchCode, productionBalLotId, remainingBaseQty, cancellationToken);
    }

    private static IvMasterOperationResult<ProductionOutputDetail> Fail(
        string message, IvMasterErrorCode code = IvMasterErrorCode.Validation,
        ErpWeb.Core.Services.ErpOperatorError? operatorError = null) =>
        IvMasterOperationResult<ProductionOutputDetail>.Fail(code, message, operatorError: operatorError);

    private static IvMasterOperationResult<ProductionOutputDetail> Ok(ProductionOutputDetail? detail) =>
        detail is null
            ? Fail("Production output was not found.", IvMasterErrorCode.NotFound)
            : IvMasterOperationResult<ProductionOutputDetail>.Ok(detail);

    private static async Task<ProductionOutputDetail?> MapDetailAsync(
        AppDbContext db, InventoryTenantScope scope, long uid, CancellationToken ct)
    {
        var detail = await db.ProductionOutputs.AsNoTracking()
            .Where(x => x.Uid == uid
                && x.CompanyCode == scope.CompanyCode
                && x.BranchCode == scope.BranchCode)
            .Select(x => new ProductionOutputDetail
            {
                Uid = x.Uid,
                DocumentNo = x.DocumentNo,
                Status = x.Status,
                DocumentRevision = x.DocumentRevision,
                WorkOrderId = x.WorkOrderId,
                WipConsumptionPolicy = x.WipConsumptionPolicy,
                ProductCode = db.ProductionWorkOrders
                    .Where(w => w.Uid == x.WorkOrderId && w.CompanyCode == scope.CompanyCode && w.BranchCode == scope.BranchCode)
                    .Select(w => w.ProductCode).FirstOrDefault() ?? "",
                ProductDescription = db.ProductionWorkOrders
                    .Where(w => w.Uid == x.WorkOrderId && w.CompanyCode == scope.CompanyCode && w.BranchCode == scope.BranchCode)
                    .Select(w => w.ProductDescription).FirstOrDefault(),
                WorkOrderNo = db.ProductionWorkOrders
                    .Where(w => w.Uid == x.WorkOrderId && w.CompanyCode == scope.CompanyCode && w.BranchCode == scope.BranchCode)
                    .Select(w => w.WorkOrderNo).FirstOrDefault() ?? "",
                RouteStepId = x.RouteStepId,
                WorkOrderOperationId = x.WorkOrderOperationId,
                OperationCode = db.ProductionWorkOrderOperations
                    .Where(o => o.Uid == x.WorkOrderOperationId && o.WorkOrderId == x.WorkOrderId)
                    .Select(o => o.OperationCode).FirstOrDefault() ?? "",
                OperationDescription = db.ProductionWorkOrderOperations
                    .Where(o => o.Uid == x.WorkOrderOperationId && o.WorkOrderId == x.WorkOrderId)
                    .Select(o => o.OperationDescription).FirstOrDefault(),
                WorkOrderStatus = db.ProductionWorkOrders
                    .Where(w => w.Uid == x.WorkOrderId && w.CompanyCode == scope.CompanyCode && w.BranchCode == scope.BranchCode)
                    .Select(w => w.Status).FirstOrDefault(),
                WorkCentreCode = db.ProductionWorkOrderRouteSteps
                    .Where(r => r.Uid == x.RouteStepId && r.WorkOrderId == x.WorkOrderId)
                    .Select(r => r.WorkCentreCode).FirstOrDefault() ?? "",
                PlannedMachineCode = x.PlannedMachineCode,
                PlannedMachineDescription = db.ProductionWorkOrderMachines
                    .Where(m => m.OperationId == x.WorkOrderOperationId
                        && m.MachineCode == x.PlannedMachineCode
                        && db.ProductionWorkOrderOperations.Any(o => o.Uid == m.OperationId && o.WorkOrderId == x.WorkOrderId))
                    .Select(m => m.MachineDescription).FirstOrDefault(),
                ProductionDate = x.ProductionDate,
                ShiftCode = x.ShiftCode,
                ActualMachineCode = x.ActualMachineCode,
                OperatorCode = x.OperatorCode,
                GoodQty = x.GoodQty,
                ScrapQty = x.ScrapQty,
                RejectQty = x.RejectQty,
                HoldQty = x.HoldQty,
                OutputUom = x.OutputUom,
                OutputItemCode = x.OutputItemCode,
                OutputType = x.OutputType,
                OutputLotNo = x.OutputLotNo,
                CreateRequestId = x.CreateRequestId,
                PostingId = x.PostingId,
                ReversalPostingId = x.ReversalPostingId,
                ReversalReason = x.ReversalReason,
                PostedDate = x.PostedDate,
                PostedBy = x.PostedBy,
                ReversedDate = x.ReversedDate,
                ReversedBy = x.ReversedBy,
                RowVersion = x.RowVersion,
            }).SingleOrDefaultAsync(ct);
        if (detail is null)
            return null;

        var lines = await db.ProductionOutputMaterials.AsNoTracking()
            .Where(x => x.ProductionOutputId == uid
                && x.CompanyCode == scope.CompanyCode
                && x.BranchCode == scope.BranchCode
                && x.DocumentRevision == detail.DocumentRevision)
            .OrderBy(x => x.IsHandoff)
            .ThenBy(x => x.WorkOrderMaterialId)
            .ToListAsync(ct);
        return detail with
        {
            Materials = lines.Select(x => new ProductionOutputMaterialLine
            {
                WorkOrderMaterialId = x.IsHandoff && x.HandoffFromOperationId is long prior
                    ? ProductionProcessHandoff.SyntheticMaterialId(prior)
                    : x.WorkOrderMaterialId ?? 0,
                ComponentCode = x.ComponentCode,
                IssueMethod = x.IssueMethod,
                SupplySource = x.SupplySource,
                TolerancePercent = x.TolerancePercent,
                RequiredQty = x.WoBomRequiredQty,
                WoBomRequiredQty = x.WoBomRequiredQty,
                RequiredUom = x.RequiredUom,
                StandardQty = x.StandardQty,
                ConsumeQty = x.ConsumeQty,
                MaxConsumeQty = ProductionMaterialExecutionCalc.DailyProductionMaxQty(x.StandardQty, x.TolerancePercent),
                VarianceQty = x.VarianceQty,
                VarianceReasonCode = x.VarianceReasonCode,
                VarianceReasonText = x.VarianceReasonText,
                IsHandoff = x.IsHandoff,
                HandoffFromOperationId = x.HandoffFromOperationId,
                IsConsumeEditable = !x.IsHandoff,
            }).ToList(),
        };
    }
}
