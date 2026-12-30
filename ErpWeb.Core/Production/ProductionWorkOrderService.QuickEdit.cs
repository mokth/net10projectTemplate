using System.Text.Json;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Inventory.Lifecycle;
using ErpWeb.Core.Menus;
using ErpWeb.Core.StockLedger;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Planning;
using ErpWeb.Model.Entities.Production;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Production;

public sealed partial class ProductionWorkOrderService
{
    public async Task<IvMasterOperationResult<IReadOnlyList<ProductionWorkOrderMachineCandidateVm>>> GetEligibleMachinesAsync(
        string workOrderNo,
        long workOrderOperationId,
        CancellationToken cancellationToken = default)
    {
        var auth = await AuthorizeAsync(PermissionCodes.Access, requireWriteScope: false, cancellationToken);
        if (auth.Error is not null)
        {
            return IvMasterOperationResult<IReadOnlyList<ProductionWorkOrderMachineCandidateVm>>.Fail(
                auth.Error.Value.Code, auth.Error.Value.Message);
        }

        var scope = auth.Scope!;
        var canViewCost = await _accessRights.CanAsync(MenuCodes.PlanningWorkOrder, PermissionCodes.ViewCost, cancellationToken);
        var number = Normalize(workOrderNo);
        if (number.Length == 0 || workOrderOperationId <= 0)
        {
            return IvMasterOperationResult<IReadOnlyList<ProductionWorkOrderMachineCandidateVm>>.Fail(
                IvMasterErrorCode.Validation, "Work Order and operation are required.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var operation = await db.ProductionWorkOrderOperations
            .AsNoTracking()
            .Include(x => x.Machines)
            .Include(x => x.WorkOrder)
            .FirstOrDefaultAsync(x =>
                x.Uid == workOrderOperationId
                && x.WorkOrder != null
                && x.WorkOrder.CompanyCode == scope.CompanyCode
                && x.WorkOrder.BranchCode == scope.BranchCode
                && x.WorkOrder.WorkOrderNo == number,
                cancellationToken);
        if (operation is null)
        {
            return IvMasterOperationResult<IReadOnlyList<ProductionWorkOrderMachineCandidateVm>>.Fail(
                IvMasterErrorCode.NotFound, "The Work Order operation was not found.");
        }

        if (!PrProcessTypes.SupportsMachine(operation.ProcessType))
        {
            return IvMasterOperationResult<IReadOnlyList<ProductionWorkOrderMachineCandidateVm>>.Ok([]);
        }

        var baseline = operation.Machines
            .OrderByDescending(m => m.IsSelected)
            .ThenBy(m => m.Priority)
            .ThenBy(m => m.MachineCode, StringComparer.Ordinal)
            .FirstOrDefault();

        var existingCodes = new HashSet<string>(
            operation.Machines.Select(m => Normalize(m.MachineCode)),
            StringComparer.OrdinalIgnoreCase);

        var processCode = Normalize(operation.OperationCode);
        var masterMachines = await db.PrMachines.AsNoTracking()
            .Where(m => m.CompCode == scope.CompanyCode && m.Active && m.ProcessCd == processCode)
            .OrderBy(m => m.MachineCd)
            .ToListAsync(cancellationToken);
        var eligibleCodes = masterMachines.Select(m => Normalize(m.MachineCd)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var candidates = operation.Machines
            .Where(m => m.IsSelected || eligibleCodes.Contains(Normalize(m.MachineCode)))
            .OrderByDescending(m => m.IsSelected)
            .ThenBy(m => m.Priority)
            .ThenBy(m => m.MachineCode, StringComparer.Ordinal)
            .Select(m => new ProductionWorkOrderMachineCandidateVm
            {
                WorkOrderMachineId = m.Uid,
                MachineCode = m.MachineCode,
                MachineDescription = m.MachineDescription,
                IsInSetup = m.SourceMachineOptionId is not null,
                IsDefault = m.IsDefault,
                IsSelected = m.IsSelected,
                CycleSeconds = m.CycleSeconds,
                OutputPerCycle = m.OutputPerCycle,
                OutputPerCycleUom = m.OutputPerCycleUom ?? operation.PlannedOutputUom,
                SetupSeconds = m.SetupSeconds,
                ConversionSeconds = m.ConversionSeconds,
                QueueSeconds = m.QueueSeconds,
                MachineRatePerHour = canViewCost ? m.MachineRatePerHour : 0m
            })
            .ToList();

        foreach (var master in masterMachines)
        {
            var code = Normalize(master.MachineCd);
            if (code.Length == 0 || !existingCodes.Add(code))
            {
                continue;
            }

            candidates.Add(new ProductionWorkOrderMachineCandidateVm
            {
                WorkOrderMachineId = null,
                MachineCode = code,
                MachineDescription = master.MachineDes,
                IsInSetup = false,
                IsDefault = false,
                IsSelected = false,
                CycleSeconds = baseline?.CycleSeconds ?? 0m,
                OutputPerCycle = baseline?.OutputPerCycle ?? 1m,
                OutputPerCycleUom = baseline?.OutputPerCycleUom ?? operation.PlannedOutputUom,
                SetupSeconds = master.StartupTime is > 0 ? IvQty.Round((decimal)master.StartupTime.Value) : baseline?.SetupSeconds ?? 0m,
                ConversionSeconds = master.ConversionTime is > 0 ? IvQty.Round((decimal)master.ConversionTime.Value) : baseline?.ConversionSeconds ?? 0m,
                QueueSeconds = master.QueueTime is > 0 ? IvQty.Round((decimal)master.QueueTime.Value) : baseline?.QueueSeconds ?? 0m,
                MachineRatePerHour = canViewCost && master.HourlyCost >= 0m ? master.HourlyCost : 0m
            });
        }

        return IvMasterOperationResult<IReadOnlyList<ProductionWorkOrderMachineCandidateVm>>.Ok(candidates);
    }

    public async Task<IvMasterOperationResult<IReadOnlyList<ProductionWorkOrderMachineCandidateVm>>> GetProcessMachinesAsync(
        string operationCode,
        CancellationToken cancellationToken = default)
    {
        var auth = await AuthorizeAsync(PermissionCodes.Access, requireWriteScope: false, cancellationToken);
        if (auth.Error is not null)
        {
            return IvMasterOperationResult<IReadOnlyList<ProductionWorkOrderMachineCandidateVm>>.Fail(
                auth.Error.Value.Code, auth.Error.Value.Message);
        }

        var canViewCost = await _accessRights.CanAsync(MenuCodes.PlanningWorkOrder, PermissionCodes.ViewCost, cancellationToken);
        var code = Normalize(operationCode);
        if (code.Length == 0)
        {
            return IvMasterOperationResult<IReadOnlyList<ProductionWorkOrderMachineCandidateVm>>.Ok([]);
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var masterMachines = await db.PrMachines
            .AsNoTracking()
            .Where(m => m.CompCode == auth.Scope!.CompanyCode && m.Active && m.ProcessCd == code)
            .OrderBy(m => m.MachineCd)
            .ToListAsync(cancellationToken);

        var rows = masterMachines
            .Select(m => new ProductionWorkOrderMachineCandidateVm
            {
                WorkOrderMachineId = null,
                MachineCode = Normalize(m.MachineCd),
                MachineDescription = m.MachineDes,
                IsInSetup = false,
                IsDefault = false,
                IsSelected = false,
                CycleSeconds = 0m,
                OutputPerCycle = 1m,
                SetupSeconds = m.StartupTime is > 0 ? IvQty.Round((decimal)m.StartupTime.Value) : 0m,
                ConversionSeconds = m.ConversionTime is > 0 ? IvQty.Round((decimal)m.ConversionTime.Value) : 0m,
                QueueSeconds = m.QueueTime is > 0 ? IvQty.Round((decimal)m.QueueTime.Value) : 0m,
                MachineRatePerHour = canViewCost && m.HourlyCost >= 0m ? m.HourlyCost : 0m
            })
            .ToList();

        return IvMasterOperationResult<IReadOnlyList<ProductionWorkOrderMachineCandidateVm>>.Ok(rows);
    }

    public async Task<IvMasterOperationResult<ProductionWorkOrderDetail>> SwitchMachineAsync(
        ProductionWorkOrderMachineSwitchRequest request,
        CancellationToken cancellationToken = default)
    {
        request ??= new ProductionWorkOrderMachineSwitchRequest();
        var editAuth = await AuthorizeAsync(PermissionCodes.Edit, requireWriteScope: true, cancellationToken);
        if (editAuth.Error is not null)
        {
            return IvMasterOperationResult<ProductionWorkOrderDetail>.Fail(
                editAuth.Error.Value.Code, editAuth.Error.Value.Message);
        }

        var scope = editAuth.Scope!;
        var number = Normalize(request.WorkOrderNo);
        if (number.Length == 0)
        {
            return ValidationFailure<ProductionWorkOrderDetail>("Work Order number is required.", "WorkOrderNo");
        }

        if (request.WorkOrderMachineId is not > 0 && string.IsNullOrWhiteSpace(request.TargetMachineCode))
        {
            return ValidationFailure<ProductionWorkOrderDetail>("Select a machine to switch to.", "TargetMachineCode");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var header = await db.ProductionWorkOrders
            .AsNoTracking()
            .Where(x => x.CompanyCode == scope.CompanyCode
                && x.BranchCode == scope.BranchCode
                && x.WorkOrderNo == number)
            .Select(x => new { x.Uid, x.Status })
            .SingleOrDefaultAsync(cancellationToken);
        if (header is null)
        {
            return IvMasterOperationResult<ProductionWorkOrderDetail>.Fail(
                IvMasterErrorCode.NotFound, "Work Order not found.");
        }

        if (!string.IsNullOrWhiteSpace(request.ReviewedSchedule) && header.Status != ProductionWorkOrderStatuses.Released)
        {
            return IvMasterOperationResult<ProductionWorkOrderDetail>.Fail(
                IvMasterErrorCode.Concurrency, "Work Order status changed. Reload before switching machine.");
        }

        if (string.Equals(header.Status, ProductionWorkOrderStatuses.Draft, StringComparison.OrdinalIgnoreCase))
        {
            return await SwitchDraftMachineCoreAsync(db, scope, request, cancellationToken);
        }

        if (string.Equals(header.Status, ProductionWorkOrderStatuses.Released, StringComparison.OrdinalIgnoreCase))
        {
            var releaseAuth = await AuthorizeAsync(ProductionPermissionCodes.Release, requireWriteScope: true, cancellationToken);
            if (releaseAuth.Error is not null)
            {
                return IvMasterOperationResult<ProductionWorkOrderDetail>.Fail(
                    releaseAuth.Error.Value.Code, releaseAuth.Error.Value.Message);
            }

            return await SwitchReleasedMachineCoreAsync(db, scope, header.Uid, request, cancellationToken);
        }

        return IvMasterOperationResult<ProductionWorkOrderDetail>.Fail(
            IvMasterErrorCode.Validation,
            "Machine can only be switched on a Draft or Released Work Order. For orders in progress, select the actual machine in Daily Production.");
    }

    private async Task<IvMasterOperationResult<ProductionWorkOrderDetail>> SwitchDraftMachineCoreAsync(
        AppDbContext db,
        InventoryTenantScope scope,
        ProductionWorkOrderMachineSwitchRequest request,
        CancellationToken cancellationToken)
    {
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            await WorkOrderSchedulingLock.AcquireAsync(db, scope.CompanyCode, exclusive: false, cancellationToken);
            var entity = await RequireDraftAsync(db, scope, request.WorkOrderNo, request.RowVersion, cancellationToken);
            RequireCurrentSnapshot(entity);
            RequireSnapshotFingerprint(entity, request.SnapshotRevision, request.SnapshotHash);

            var operation = FindOperation(entity, request.WorkOrderOperationId);
            var applied = await ApplyMachineSwitchAsync(
                db, scope, entity, operation,
                request.WorkOrderMachineId, request.TargetMachineCode,
                request.CycleSeconds, request.OutputPerCycle,
                request.Reason,
                cancellationToken);
            if (!applied.Changed)
            {
                await tx.RollbackAsync(cancellationToken);
                return IvMasterOperationResult<ProductionWorkOrderDetail>.Ok(
                    await MapDetailWithLiveStockAsync(db, scope, entity, cancellationToken));
            }

            var quantities = await _quantities.CalculateAsync(entity, cancellationToken);
            if (!quantities.Succeeded)
            {
                throw new WorkOrderCommandException(IvMasterErrorCode.Validation, quantities.Summary);
            }

            var scheduled = await _scheduler.ScheduleAsync(entity, cancellationToken);
            if (!scheduled.Succeeded)
            {
                throw new WorkOrderCommandException(
                    IvMasterErrorCode.Validation, scheduled.FailureCode + ": " + scheduled.FailureMessage);
            }

            entity.SnapshotHash = WorkOrderSnapshotHasher.ComputeSnapshotHash(entity);
            entity.SnapshotRevision += 1;
            var reason = string.IsNullOrWhiteSpace(request.Reason)
                ? $"Switched machine for operation {operation.OperationCode}: {applied.PreviousCode ?? "—"} → {applied.SelectedCode}."
                : request.Reason.Trim();
            StampDraftAudit(entity, scope, ProductionAuditEventTypes.MachineSelected, reason);
            TouchSqliteRowVersions(db, entity);
            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);

            return IvMasterOperationResult<ProductionWorkOrderDetail>.Ok(
                await MapDetailWithLiveStockAsync(db, scope, entity, cancellationToken));
        }
        catch (WorkOrderSchedulingLockException ex)
        {
            await tx.RollbackAsync(cancellationToken);
            return IvMasterOperationResult<ProductionWorkOrderDetail>.Fail(
                IvMasterErrorCode.Validation,
                ProductionReadinessErrorCodes.SchedulingSourceBusy + ": " + ex.Message);
        }
        catch (WorkOrderCommandException ex)
        {
            await tx.RollbackAsync(cancellationToken);
            return IvMasterOperationResult<ProductionWorkOrderDetail>.Fail(ex.Code, ex.Message);
        }
        catch (DbUpdateConcurrencyException)
        {
            await tx.RollbackAsync(cancellationToken);
            return Concurrency<ProductionWorkOrderDetail>();
        }
    }

    private async Task<IvMasterOperationResult<ProductionWorkOrderDetail>> SwitchReleasedMachineCoreAsync(
        AppDbContext db,
        InventoryTenantScope scope,
        long workOrderId,
        ProductionWorkOrderMachineSwitchRequest request,
        CancellationToken cancellationToken)
    {
        if (request.RowVersion is not { Length: > 0 })
        {
            return IvMasterOperationResult<ProductionWorkOrderDetail>.Fail(
                IvMasterErrorCode.Concurrency, "The Work Order version is missing. Reload before switching machine.");
        }

        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            await AcquireReleasedQuickEditStockLockAsync(db, scope, cancellationToken);
            var selectedCodes = await db.ProductionWorkOrderMachines.AsNoTracking()
                .Where(x => x.Operation != null && x.Operation.WorkOrderId == workOrderId && x.IsSelected)
                .Select(x => x.MachineCode)
                .ToListAsync(cancellationToken);
            var ownedAllocationCodes = await db.ProductionMachineScheduleAllocations.AsNoTracking()
                .Where(x => x.CompanyCode == scope.CompanyCode
                    && x.BranchCode == scope.BranchCode
                    && x.WorkOrderId == workOrderId)
                .Select(x => x.MachineCode)
                .Distinct()
                .ToListAsync(cancellationToken);

            var targetCodeSeed = Normalize(request.TargetMachineCode);
            if (targetCodeSeed.Length == 0 && request.WorkOrderMachineId is > 0)
            {
                targetCodeSeed = Normalize(await db.ProductionWorkOrderMachines.AsNoTracking()
                    .Where(x => x.Uid == request.WorkOrderMachineId.Value && x.OperationId == request.WorkOrderOperationId
                        && x.Operation != null && x.Operation.WorkOrderId == workOrderId)
                    .Select(x => x.MachineCode)
                    .FirstOrDefaultAsync(cancellationToken));
            }

            var lockCodes = selectedCodes
                .Concat(ownedAllocationCodes)
                .Append(targetCodeSeed)
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(Normalize)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToList();

            try
            {
                await ProductionMachineScheduleLock.AcquireManyAsync(db, scope.CompanyCode, lockCodes, cancellationToken);
            }
            catch (ProductionMachineScheduleLockException ex)
            {
                throw new WorkOrderCommandException(IvMasterErrorCode.Concurrency, ex.Message);
            }

            await WorkOrderSchedulingLock.AcquireAsync(db, scope.CompanyCode, exclusive: false, cancellationToken);

            try
            {
                await ProductionWorkOrderExecutionLock.AcquireAsync(
                    db, scope.CompanyCode, scope.BranchCode!, workOrderId, cancellationToken);
            }
            catch (ProductionWorkOrderExecutionLockException ex)
            {
                throw new WorkOrderCommandException(IvMasterErrorCode.Concurrency, ex.Message);
            }

            var entity = await LockReleasedQuickEditAggregateAsync(db, scope, Normalize(request.WorkOrderNo), cancellationToken);
            await RequireReleasedMachineSwitchAsync(db, scope, entity, request, cancellationToken);
            db.Entry(entity).Property(x => x.RowVersion).OriginalValue = request.RowVersion;

            var lockedSet = lockCodes.ToHashSet(StringComparer.Ordinal);
            var currentAllocationCodes = await db.ProductionMachineScheduleAllocations.AsNoTracking()
                .Where(x => x.CompanyCode == scope.CompanyCode
                    && x.BranchCode == scope.BranchCode
                    && x.WorkOrderId == entity.Uid)
                .Select(x => x.MachineCode)
                .Distinct()
                .ToListAsync(cancellationToken);
            var unlockedCode = currentAllocationCodes.Select(Normalize).FirstOrDefault(c => !lockedSet.Contains(c));
            if (unlockedCode is not null)
            {
                throw new WorkOrderCommandException(
                    IvMasterErrorCode.Concurrency,
                    $"Work Order {entity.WorkOrderNo} gained an allocation on machine {unlockedCode}. Retry the machine switch.");
            }

            var operation = FindOperation(entity, request.WorkOrderOperationId);
            var applied = await ApplyMachineSwitchAsync(
                db, scope, entity, operation,
                request.WorkOrderMachineId, request.TargetMachineCode,
                request.CycleSeconds, request.OutputPerCycle,
                request.Reason,
                cancellationToken);
            if (!applied.Changed)
            {
                await tx.RollbackAsync(cancellationToken);
                return IvMasterOperationResult<ProductionWorkOrderDetail>.Ok(
                    await MapDetailWithLiveStockAsync(db, scope, entity, cancellationToken));
            }

            // Ensure target machine code was locked (e.g., if selected via ID and resolved code differed).
            if (!lockedSet.Contains(Normalize(applied.SelectedCode)))
            {
                throw new WorkOrderCommandException(
                    IvMasterErrorCode.Concurrency,
                    $"Machine {applied.SelectedCode} was not locked for scheduling. Retry the machine switch.");
            }

            if (string.IsNullOrWhiteSpace(request.ReviewedSchedule))
                throw new WorkOrderCommandException(IvMasterErrorCode.Validation,
                    "Review the whole Work Order schedule before switching a released machine.");

            var provider = new TransactionalMachineCapacityWindowProvider(
                _capacity, db, scope.CompanyCode, excludedWorkOrderId: entity.Uid);
            var scheduled = await ScheduleReleasedMachineSwitchAsync(entity, provider, cancellationToken);
            var placementHash = HashReleasedSwitchPlacement(entity, scheduled);
            if (!string.Equals(request.ReviewedSchedule, ReleasedSwitchReviewToken(entity, request, placementHash), StringComparison.Ordinal))
                throw ReleasedSwitchScheduleChanged();
            entity.SnapshotRevision += 1;

            // Save any newly created ad-hoc machine row so its database UID exists before segment/allocation persistence.
            TouchSqliteRowVersions(db, entity);
            await db.SaveChangesAsync(cancellationToken);

            var fragmentCount = await ReserveMachineCapacityForReleaseAsync(db, entity, scope, cancellationToken, placementHash);

            var now = DateTime.UtcNow;
            entity.ModifiedDate = now;
            entity.ModifiedBy = scope.UserId;
            var reason = string.IsNullOrWhiteSpace(request.Reason)
                ? $"Switched machine on released order for operation {operation.OperationCode}: {applied.PreviousCode ?? "—"} → {applied.SelectedCode}."
                : request.Reason.Trim();
            entity.AuditEvents.Add(new ProductionAuditEvent
            {
                WorkOrder = entity,
                EventType = ProductionAuditEventTypes.MachineSelected,
                FromStatus = ProductionWorkOrderStatuses.Released,
                ToStatus = ProductionWorkOrderStatuses.Released,
                SnapshotRevision = entity.SnapshotRevision,
                Reason = reason,
                DetailsJson = JsonSerializer.Serialize(new
                {
                    operation.OperationCode,
                    PreviousMachineCode = applied.PreviousCode,
                    NewMachineCode = applied.SelectedCode,
                    AddedAdHocMachine = applied.AddedAdHoc,
                    MachineScheduleAllocationFragments = fragmentCount
                }),
                OccurredDate = now,
                ActorUserId = scope.UserId
            });

            TouchSqliteRowVersions(db, entity);
            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);

            return IvMasterOperationResult<ProductionWorkOrderDetail>.Ok(
                await MapDetailWithLiveStockAsync(db, scope, entity, cancellationToken));
        }
        catch (WorkOrderSchedulingLockException ex)
        {
            await tx.RollbackAsync(cancellationToken);
            return IvMasterOperationResult<ProductionWorkOrderDetail>.Fail(
                IvMasterErrorCode.Validation,
                ProductionReadinessErrorCodes.SchedulingSourceBusy + ": " + ex.Message);
        }
        catch (WorkOrderCommandException ex)
        {
            await tx.RollbackAsync(cancellationToken);
            return IvMasterOperationResult<ProductionWorkOrderDetail>.Fail(ex.Code, ex.Message);
        }
        catch (DbUpdateConcurrencyException)
        {
            await tx.RollbackAsync(cancellationToken);
            return Concurrency<ProductionWorkOrderDetail>();
        }
    }

    public async Task<IvMasterOperationResult<IReadOnlyList<ProductionWorkOrderMaterialAlternateVm>>> GetMaterialAlternatesAsync(
        string workOrderNo,
        long workOrderMaterialId,
        CancellationToken cancellationToken = default)
    {
        var auth = await AuthorizeAsync(PermissionCodes.Access, requireWriteScope: false, cancellationToken);
        if (auth.Error is not null)
        {
            return IvMasterOperationResult<IReadOnlyList<ProductionWorkOrderMaterialAlternateVm>>.Fail(
                auth.Error.Value.Code, auth.Error.Value.Message);
        }

        var scope = auth.Scope!;
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var entity = await LoadAggregateAsync(db, scope, Normalize(workOrderNo), tracking: false, cancellationToken);
        if (entity is null)
        {
            return IvMasterOperationResult<IReadOnlyList<ProductionWorkOrderMaterialAlternateVm>>.Fail(
                IvMasterErrorCode.NotFound, "Work Order not found.");
        }

        if (entity.Status is not (ProductionWorkOrderStatuses.Draft or ProductionWorkOrderStatuses.Released
            or ProductionWorkOrderStatuses.InProgress))
        {
            return IvMasterOperationResult<IReadOnlyList<ProductionWorkOrderMaterialAlternateVm>>.Ok([]);
        }

        var material = entity.Materials.FirstOrDefault(m => m.Uid == workOrderMaterialId);
        if (material is null)
        {
            return IvMasterOperationResult<IReadOnlyList<ProductionWorkOrderMaterialAlternateVm>>.Fail(
                IvMasterErrorCode.NotFound, "The Work Order material was not found.");
        }

        return await LoadBomMaterialAlternatesAsync(
            db, scope,
            material.SourceBomHdrId,
            material.SourceOperationId,
            material.SourceBomLineId,
            material.AlternateGroupCode,
            cancellationToken);
    }

    public async Task<IvMasterOperationResult<IReadOnlyList<ProductionWorkOrderMaterialAlternateVm>>> GetPreviewMaterialAlternatesAsync(
        long sourceBomHdrId,
        string operationCode,
        long? sourceBomLineId,
        string? alternateGroupCode,
        string? warehouseCode,
        CancellationToken cancellationToken = default)
    {
        var auth = await AuthorizeAsync(PermissionCodes.Access, requireWriteScope: false, cancellationToken);
        if (auth.Error is not null)
        {
            return IvMasterOperationResult<IReadOnlyList<ProductionWorkOrderMaterialAlternateVm>>.Fail(
                auth.Error.Value.Code, auth.Error.Value.Message);
        }

        if (sourceBomHdrId <= 0 || string.IsNullOrWhiteSpace(alternateGroupCode))
        {
            return IvMasterOperationResult<IReadOnlyList<ProductionWorkOrderMaterialAlternateVm>>.Ok([]);
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var scope = auth.Scope!;
        if (!await db.PrBomHdrs.AsNoTracking().AnyAsync(
                x => x.Uid == sourceBomHdrId && x.CompanyCode == scope.CompanyCode, cancellationToken))
        {
            return IvMasterOperationResult<IReadOnlyList<ProductionWorkOrderMaterialAlternateVm>>.Fail(
                IvMasterErrorCode.NotFound, "The source Product Definition revision was not found.");
        }

        long? sourceOperationId = null;
        if (sourceBomLineId is > 0)
        {
            var line = await db.PrDefBOMs.AsNoTracking()
                .Where(x => x.Uid == sourceBomLineId.Value && x.BomHdrId == sourceBomHdrId
                    && x.CompanyCode == scope.CompanyCode)
                .Select(x => new { x.OperationId, x.AlternateGroupCode })
                .SingleOrDefaultAsync(cancellationToken);
            if (line is null || line.OperationId is null || !string.Equals(
                    PrBomAlternateGroups.Normalize(line.AlternateGroupCode),
                    PrBomAlternateGroups.Normalize(alternateGroupCode), StringComparison.Ordinal))
            {
                return IvMasterOperationResult<IReadOnlyList<ProductionWorkOrderMaterialAlternateVm>>.Fail(
                    IvMasterErrorCode.Validation, "The material line does not belong to the requested source alternate group.");
            }

            var operation = await db.PrBomOperations.AsNoTracking().SingleOrDefaultAsync(
                x => x.Uid == line.OperationId && x.BomHdrId == sourceBomHdrId && x.CompanyCode == scope.CompanyCode,
                cancellationToken);
            if (operation is null || (!string.IsNullOrWhiteSpace(operationCode) && !CodesMatch(operation.OperationCode, Normalize(operationCode))))
            {
                return IvMasterOperationResult<IReadOnlyList<ProductionWorkOrderMaterialAlternateVm>>.Fail(
                    IvMasterErrorCode.Validation, "The material line does not belong to the requested source operation.");
            }
            sourceOperationId = operation.Uid;
        }
        else if (!string.IsNullOrWhiteSpace(operationCode))
        {
            var opCode = Normalize(operationCode);
            var matches = await db.PrBomOperations.AsNoTracking()
                .Where(x => x.BomHdrId == sourceBomHdrId && x.CompanyCode == scope.CompanyCode && x.OperationCode == opCode)
                .Select(x => x.Uid).Take(2).ToListAsync(cancellationToken);
            if (matches.Count != 1)
            {
                return IvMasterOperationResult<IReadOnlyList<ProductionWorkOrderMaterialAlternateVm>>.Fail(
                    IvMasterErrorCode.Validation, "The source operation is missing or ambiguous. Preview the Work Order again.");
            }
            sourceOperationId = matches[0];
        }

        return await LoadBomMaterialAlternatesAsync(
            db, scope,
            sourceBomHdrId,
            sourceOperationId,
            sourceBomLineId,
            alternateGroupCode,
            cancellationToken);
    }

    public async Task<IvMasterOperationResult<ProductionWorkOrderDetail>> ReplaceMaterialAsync(
        ProductionWorkOrderMaterialReplaceRequest request,
        CancellationToken cancellationToken = default)
    {
        request ??= new ProductionWorkOrderMaterialReplaceRequest();
        var editAuth = await AuthorizeAsync(PermissionCodes.Edit, requireWriteScope: true, cancellationToken);
        if (editAuth.Error is not null)
        {
            return IvMasterOperationResult<ProductionWorkOrderDetail>.Fail(
                editAuth.Error.Value.Code, editAuth.Error.Value.Message);
        }

        var scope = editAuth.Scope!;
        var number = Normalize(request.WorkOrderNo);
        if (number.Length == 0)
        {
            return ValidationFailure<ProductionWorkOrderDetail>("Work Order number is required.", "WorkOrderNo");
        }

        var isApprovedAlternate = request.ReplacementSourceBomLineId is > 0;
        if (request.ReplacementSourceBomLineId is <= 0
            || isApprovedAlternate == !string.IsNullOrWhiteSpace(request.ReplacementComponentCode))
        {
            return ValidationFailure<ProductionWorkOrderDetail>(
                "Choose exactly one approved substitute or replacement stock item.", "ReplacementComponentCode");
        }

        if (request.RowVersion is not { Length: > 0 })
        {
            return IvMasterOperationResult<ProductionWorkOrderDetail>.Fail(
                IvMasterErrorCode.Concurrency, "The Work Order version is missing. Reload before replacing material.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var header = await db.ProductionWorkOrders
            .AsNoTracking()
            .Where(x => x.CompanyCode == scope.CompanyCode
                && x.BranchCode == scope.BranchCode
                && x.WorkOrderNo == number)
            .Select(x => new { x.Uid, x.Status })
            .SingleOrDefaultAsync(cancellationToken);
        if (header is null)
        {
            return IvMasterOperationResult<ProductionWorkOrderDetail>.Fail(
                IvMasterErrorCode.NotFound, "Work Order not found.");
        }

        var isReleased = string.Equals(header.Status, ProductionWorkOrderStatuses.Released, StringComparison.OrdinalIgnoreCase);
        var isDraft = string.Equals(header.Status, ProductionWorkOrderStatuses.Draft, StringComparison.OrdinalIgnoreCase);
        if (!isDraft && !isReleased)
        {
            return IvMasterOperationResult<ProductionWorkOrderDetail>.Fail(
                IvMasterErrorCode.Validation,
                "Materials can only be replaced on a Draft or Released Work Order before material issue or production begins.");
        }

        if (isReleased)
        {
            var releaseAuth = await AuthorizeAsync(ProductionPermissionCodes.Release, requireWriteScope: true, cancellationToken);
            if (releaseAuth.Error is not null)
            {
                return IvMasterOperationResult<ProductionWorkOrderDetail>.Fail(
                    releaseAuth.Error.Value.Code, releaseAuth.Error.Value.Message);
            }
        }

        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            if (isReleased)
            {
                await AcquireReleasedQuickEditStockLockAsync(db, scope, cancellationToken);
            }
            await WorkOrderSchedulingLock.AcquireAsync(db, scope.CompanyCode, exclusive: false, cancellationToken);
            if (isReleased)
            {
                try
                {
                    await ProductionWorkOrderExecutionLock.AcquireAsync(
                        db, scope.CompanyCode, scope.BranchCode!, header.Uid, cancellationToken);
                }
                catch (ProductionWorkOrderExecutionLockException ex)
                {
                    throw new WorkOrderCommandException(IvMasterErrorCode.Concurrency, ex.Message);
                }
            }

            var entity = (isReleased
                ? await LockReleasedQuickEditAggregateAsync(db, scope, number, cancellationToken)
                : await LoadAggregateAsync(db, scope, number, tracking: true, cancellationToken))
                ?? throw new WorkOrderCommandException(IvMasterErrorCode.NotFound, "Work Order not found.");

            if (!string.Equals(entity.Status, header.Status, StringComparison.OrdinalIgnoreCase))
            {
                throw new WorkOrderCommandException(
                    IvMasterErrorCode.Concurrency, "Work Order status changed. Reload before replacing material.");
            }

            if (!entity.RowVersion.SequenceEqual(request.RowVersion))
            {
                throw new WorkOrderCommandException(
                    IvMasterErrorCode.Concurrency,
                    ProductionReadinessErrorCodes.ConcurrencyConflict + ": This Work Order was changed by another user. Reload it.");
            }

            db.Entry(entity).Property(x => x.RowVersion).OriginalValue = request.RowVersion;
            RequireCurrentSnapshot(entity);
            RequireSnapshotFingerprint(entity, request.SnapshotRevision, request.SnapshotHash);

            WorkOrderSnapshotHasher.CanonicalizeStoredTimestampKindHash(entity);
            if (!WorkOrderSnapshotHasher.MatchesStoredSnapshotHash(entity))
            {
                throw new WorkOrderCommandException(
                    IvMasterErrorCode.Validation,
                    ProductionReadinessErrorCodes.SnapshotHashInvalid
                    + ": The saved Work Order snapshot failed its integrity check.");
            }

            var material = entity.Materials.FirstOrDefault(m => m.Uid == request.WorkOrderMaterialId)
                ?? throw new WorkOrderCommandException(IvMasterErrorCode.NotFound, "The Work Order material was not found.");

            if (string.Equals(material.SupplySource, PrMaterialSupplySources.InternalRouteWip, StringComparison.OrdinalIgnoreCase))
            {
                throw new WorkOrderCommandException(
                    IvMasterErrorCode.Validation,
                    $"Material {material.ComponentCode} is internal WIP produced by an earlier stage on this Work Order and cannot be replaced with a stock item.");
            }

            var lineBlocker = await GetMaterialLineReplacementBlockerAsync(db, entity, material, isReleased, cancellationToken);
            if (lineBlocker is not null)
            {
                throw new WorkOrderCommandException(IvMasterErrorCode.InUse, lineBlocker);
            }

            var oldCode = material.ComponentCode;
            var changed = isApprovedAlternate
                ? await ApplyBomAlternateReplacementAsync(db, entity, material, request.ReplacementSourceBomLineId!.Value, cancellationToken)
                : await ApplyStockItemReplacementAsync(
                    db, entity, material,
                    request.ReplacementComponentCode!,
                    request.ComponentQtyPerParent,
                    request.StandardUom,
                    request.WarehouseCode,
                    cancellationToken);

            if (!changed)
            {
                await tx.RollbackAsync(cancellationToken);
                return IvMasterOperationResult<ProductionWorkOrderDetail>.Ok(
                    await MapDetailWithLiveStockAsync(db, scope, entity, cancellationToken));
            }

            await RequireQuickChangeReasonAsync(request.Reason, isReleased, offList: !isApprovedAlternate, cancellationToken);
            var quantities = await _quantities.CalculateAsync(entity, cancellationToken);
            if (!quantities.Succeeded)
            {
                throw new WorkOrderCommandException(IvMasterErrorCode.Validation, quantities.Summary);
            }

            if (isDraft)
            {
                var scheduled = await _scheduler.ScheduleAsync(entity, cancellationToken);
                if (!scheduled.Succeeded)
                {
                    throw new WorkOrderCommandException(
                        IvMasterErrorCode.Validation, scheduled.FailureCode + ": " + scheduled.FailureMessage);
                }
            }

            entity.SnapshotHash = WorkOrderSnapshotHasher.ComputeSnapshotHash(entity);
            entity.SnapshotRevision += 1;

            if (isReleased)
            {
                var readiness = _readiness.Validate(entity, new WorkOrderReadinessContext
                {
                    ReleaseEnabled = true,
                    RequireCurrentSnapshotFormat = true,
                    CurrentSnapshotHash = entity.SnapshotHash
                });
                if (!readiness.IsReady)
                {
                    throw new WorkOrderCommandException(IvMasterErrorCode.Validation, readiness.Summary);
                }
            }

            var now = DateTime.UtcNow;
            entity.ModifiedDate = now;
            entity.ModifiedBy = scope.UserId;
            var reason = string.IsNullOrWhiteSpace(request.Reason)
                ? $"Replaced material {oldCode} → {material.ComponentCode}."
                : request.Reason.Trim();
            entity.AuditEvents.Add(new ProductionAuditEvent
            {
                WorkOrder = entity,
                EventType = ProductionAuditEventTypes.MaterialSubstituted,
                FromStatus = entity.Status,
                ToStatus = entity.Status,
                SnapshotRevision = entity.SnapshotRevision,
                Reason = reason,
                DetailsJson = JsonSerializer.Serialize(new
                {
                    OldComponentCode = oldCode,
                    NewComponentCode = material.ComponentCode,
                    material.ComponentQtyPerParent,
                    material.RequiredQty,
                    material.RequiredUom,
                    material.WarehouseCode,
                    AdHocStockReplacement = request.ReplacementSourceBomLineId is not > 0
                }),
                OccurredDate = now,
                ActorUserId = scope.UserId
            });

            TouchSqliteRowVersions(db, entity);
            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);

            return IvMasterOperationResult<ProductionWorkOrderDetail>.Ok(
                await MapDetailWithLiveStockAsync(db, scope, entity, cancellationToken));
        }
        catch (WorkOrderSchedulingLockException ex)
        {
            await tx.RollbackAsync(cancellationToken);
            return IvMasterOperationResult<ProductionWorkOrderDetail>.Fail(
                IvMasterErrorCode.Validation,
                ProductionReadinessErrorCodes.SchedulingSourceBusy + ": " + ex.Message);
        }
        catch (WorkOrderCommandException ex)
        {
            await tx.RollbackAsync(cancellationToken);
            return IvMasterOperationResult<ProductionWorkOrderDetail>.Fail(ex.Code, ex.Message);
        }
        catch (DbUpdateConcurrencyException)
        {
            await tx.RollbackAsync(cancellationToken);
            return Concurrency<ProductionWorkOrderDetail>();
        }
    }

    private sealed record MachineSwitchApplyResult(bool Changed, string? PreviousCode, string SelectedCode, bool AddedAdHoc);

    private static ProductionWorkOrderOperation FindOperation(ProductionWorkOrder entity, long workOrderOperationId)
    {
        var operation = entity.Operations.FirstOrDefault(o => o.Uid == workOrderOperationId)
            ?? entity.RouteSteps.SelectMany(s => s.Operations).FirstOrDefault(o => o.Uid == workOrderOperationId);
        if (operation is null)
        {
            throw new WorkOrderCommandException(
                IvMasterErrorCode.Validation, "The requested Work Order operation was not found.");
        }

        if (!PrProcessTypes.SupportsMachine(operation.ProcessType))
        {
            throw new WorkOrderCommandException(
                IvMasterErrorCode.Validation,
                $"Operation {operation.OperationCode} ({operation.ProcessType}) does not use a machine.");
        }

        return operation;
    }

    private async Task<MachineSwitchApplyResult> ApplyMachineSwitchAsync(
        AppDbContext db,
        InventoryTenantScope scope,
        ProductionWorkOrder entity,
        ProductionWorkOrderOperation operation,
        long? workOrderMachineId,
        string? targetMachineCode,
        decimal? cycleSecondsOverride,
        decimal? outputPerCycleOverride,
        string? reason,
        CancellationToken cancellationToken,
        bool flushDeselection = true)
    {
        var normalizedTargetCode = Normalize(targetMachineCode);
        ProductionWorkOrderMachine? target = null;
        if (workOrderMachineId is > 0)
        {
            target = operation.Machines.FirstOrDefault(m => m.Uid == workOrderMachineId.Value);
            if (target is null || (normalizedTargetCode.Length > 0 && !CodesMatch(target.MachineCode, normalizedTargetCode)))
            {
                throw new WorkOrderCommandException(IvMasterErrorCode.Validation,
                    "The requested machine ID and code must identify the same machine on this operation.");
            }
        }

        if (target is null && normalizedTargetCode.Length > 0)
        {
            target = operation.Machines.FirstOrDefault(m =>
                string.Equals(Normalize(m.MachineCode), normalizedTargetCode, StringComparison.OrdinalIgnoreCase));
        }

        var previous = operation.Machines.FirstOrDefault(m => m.IsSelected);
        var addedAdHoc = false;
        if (target?.IsSelected == true)
        {
            return new MachineSwitchApplyResult(false, previous?.MachineCode, target.MachineCode, false);
        }

        var selectedCode = target is null ? normalizedTargetCode : Normalize(target.MachineCode);
        var master = await RequireCurrentMachineMasterAsync(db, scope.CompanyCode, operation.OperationCode,
            selectedCode, cancellationToken);

        if (target is null)
        {
            var template = previous ?? operation.Machines.FirstOrDefault();
            var cycleSeconds = cycleSecondsOverride is > 0m
                ? IvQty.Round(cycleSecondsOverride.Value)
                : template?.CycleSeconds ?? 0m;
            var outputPerCycle = outputPerCycleOverride is > 0m
                ? IvQty.Round(outputPerCycleOverride.Value)
                : template?.OutputPerCycle ?? 1m;
            if (outputPerCycle <= 0m)
            {
                throw new WorkOrderCommandException(
                    IvMasterErrorCode.Validation, "Output per cycle must be greater than zero.");
            }

            var setupSeconds = master.StartupTime is > 0
                ? IvQty.Round((decimal)master.StartupTime.Value)
                : template?.SetupSeconds ?? 0m;
            var conversionSeconds = master.ConversionTime is > 0
                ? IvQty.Round((decimal)master.ConversionTime.Value)
                : template?.ConversionSeconds ?? 0m;
            var queueSeconds = master.QueueTime is > 0
                ? IvQty.Round((decimal)master.QueueTime.Value)
                : template?.QueueSeconds ?? 0m;

            if (cycleSeconds <= 0m && setupSeconds <= 0m && conversionSeconds <= 0m && queueSeconds <= 0m)
            {
                throw new WorkOrderCommandException(
                    IvMasterErrorCode.Validation,
                    $"Machine {normalizedTargetCode} needs a positive cycle time before it can be scheduled.");
            }

            var nextPriority = operation.Machines.Count == 0
                ? 1
                : operation.Machines.Max(m => m.Priority) + 1;
            var now = DateTime.UtcNow;
            target = new ProductionWorkOrderMachine
            {
                Operation = operation,
                SourceMachineOptionId = null,
                SourceMachineKey = null,
                Priority = nextPriority,
                MachineCode = normalizedTargetCode,
                MachineDescription = TrimTo(master.MachineDes, 200),
                IsDefault = false,
                IsSelected = false,
                ParallelMachineCount = Math.Max(1, template?.ParallelMachineCount ?? 1),
                CycleQuantityMode = template?.CycleQuantityMode ?? ProductionMachineCycleQuantityModes.Discrete,
                CycleSeconds = cycleSeconds,
                OutputPerCycle = outputPerCycle,
                OutputPerCycleUom = template?.OutputPerCycleUom ?? operation.PlannedOutputUom,
                ConversionSeconds = conversionSeconds,
                SetupSeconds = setupSeconds,
                QueueSeconds = queueSeconds,
                MachineRatePerHour = master.HourlyCost >= 0m ? master.HourlyCost : 0m,
                CreatedDate = now,
                CreatedBy = scope.UserId,
                ModifiedDate = now,
                ModifiedBy = scope.UserId,
                RowVersion = IsSqlite(db) ? Guid.NewGuid().ToByteArray() : []
            };
            operation.Machines.Add(target);
            addedAdHoc = true;
        }
        RequireValidMachineTiming(target);
        await RequireQuickChangeReasonAsync(reason, entity.Status == ProductionWorkOrderStatuses.Released,
            offList: target.SourceMachineOptionId is null, cancellationToken);
        foreach (var machine in operation.Machines.Where(m => m.IsSelected))
        {
            machine.IsSelected = false;
            ClearMachineScheduleProvenance(machine);
        }

        // Flush deselection first so the filtered unique index UX_PrWorkOrderMachine_OneSelected stays valid.
        if (entity.Uid > 0 && flushDeselection)
        {
            TouchSqliteRowVersions(db, entity);
            await db.SaveChangesAsync(cancellationToken);
        }

        target.IsSelected = true;
        operation.CalendarSourceType = ProductionCalendarSourceTypes.Machine;
        SyncMachineLabourContribution(operation);
        ClearOperationScheduleProvenance(operation);
        return new MachineSwitchApplyResult(true, previous?.MachineCode, target.MachineCode, addedAdHoc);
    }

    private async Task RequireQuickChangeReasonAsync(
        string? reason, bool isReleased, bool offList, CancellationToken cancellationToken)
    {
        if (offList && !isReleased
            && !await _accessRights.CanAsync(MenuCodes.PlanningWorkOrder, ProductionPermissionCodes.Release, cancellationToken))
        {
            throw new WorkOrderCommandException(IvMasterErrorCode.AccessDenied,
                "Work Order approval permission is required for choices outside the approved setup.");
        }

        var length = reason?.Trim().Length ?? 0;
        if ((length == 0 && (isReleased || offList)) || length > ProductionWorkOrderRules.QuickChangeReasonMaxLength)
        {
            throw new WorkOrderCommandException(IvMasterErrorCode.Validation,
                $"Enter a change reason of 1 to {ProductionWorkOrderRules.QuickChangeReasonMaxLength} characters.");
        }
    }

    private static async Task<PrMachine> RequireCurrentMachineMasterAsync(
        AppDbContext db, string company, string operationCode, string machineCode, CancellationToken cancellationToken)
    {
        if (machineCode.Length == 0)
        {
            throw new WorkOrderCommandException(IvMasterErrorCode.Validation, "Select a machine to switch to.");
        }

        // For a saved order, keep the validated master row stable through the transaction.
        var candidates = db.Database.IsSqlServer() && db.Database.CurrentTransaction is not null
            ? db.PrMachines.FromSqlInterpolated($"SELECT * FROM dbo.PrMachine WITH (HOLDLOCK) WHERE CompCode = {company} AND Machine_Cd = {machineCode}")
            : db.PrMachines.Where(x => x.CompCode == company && x.MachineCd == machineCode);
        var masters = await candidates.AsNoTracking().ToListAsync(cancellationToken);
        if (masters.Count == 0)
        {
            throw new WorkOrderCommandException(IvMasterErrorCode.Validation, $"Machine {machineCode} was not found in the company master.");
        }

        var processCode = Normalize(operationCode);
        var match = masters.FirstOrDefault(x => CodesMatch(x.ProcessCd, processCode));
        if (match is null)
        {
            throw new WorkOrderCommandException(IvMasterErrorCode.Validation,
                $"Machine {machineCode} is not assigned to process {operationCode}.");
        }
        if (!match.Active)
        {
            throw new WorkOrderCommandException(IvMasterErrorCode.Validation, $"Machine {machineCode} is inactive.");
        }
        return match;
    }

    private static void RequireValidMachineTiming(ProductionWorkOrderMachine target)
    {
        if (target.OutputPerCycle <= 0m || target.CycleSeconds < 0m || target.SetupSeconds < 0m
            || target.ConversionSeconds < 0m || target.QueueSeconds < 0m
            || target.CycleSeconds + target.SetupSeconds + target.ConversionSeconds + target.QueueSeconds <= 0m)
        {
            throw new WorkOrderCommandException(IvMasterErrorCode.Validation,
                $"Machine {target.MachineCode} needs valid positive timing and output per cycle before it can be scheduled.");
        }
    }

    private void RequireQuickEditReleaseEnabled()
    {
        if (!_options.ReleaseEnabled)
        {
            throw new WorkOrderCommandException(IvMasterErrorCode.Validation,
                ProductionReadinessErrorCodes.ReleaseDisabled + ": Release is disabled by configuration.");
        }
    }

    private async Task AcquireReleasedQuickEditStockLockAsync(
        AppDbContext db, InventoryTenantScope scope, CancellationToken cancellationToken)
    {
        RequireQuickEditReleaseEnabled();
        // Issue/transfer acquire the branch stock lock before their Work Order row locks.
        // Quick edits must acquire it before the machine, scheduling and execution locks.
        try
        {
            await new BranchStockTransactionLock().AcquireAsync(db, scope.CompanyCode, scope.BranchCode!, cancellationToken);
        }
        catch (StockLedgerException ex)
        {
            throw new WorkOrderCommandException(IvMasterErrorCode.Concurrency, ex.Error.Message);
        }
    }

    private static async Task<ProductionWorkOrder> LockReleasedQuickEditAggregateAsync(
        AppDbContext db, InventoryTenantScope scope, string number, CancellationToken cancellationToken)
    {
        var locked = await LockWorkOrderForLifecycleAsync(db, scope.CompanyCode, scope.BranchCode!, number, cancellationToken);
        if (locked is null)
        {
            throw new WorkOrderCommandException(IvMasterErrorCode.NotFound, "Work Order not found.");
        }
        return await LoadAggregateAsync(db, scope, number, tracking: true, cancellationToken)
            ?? throw new WorkOrderCommandException(IvMasterErrorCode.NotFound, "Work Order not found.");
    }

    private async Task<string?> GetReleasedQuickEditDependencyBlockerAsync(
        AppDbContext db, ProductionWorkOrder order, CancellationToken cancellationToken)
    {
        var link = await FindBlockingWorkOrderPostingLinkAsync(db, order.Uid, cancellationToken);
        if (link is not null)
        {
            if (CodesMatch(link.Status, ProductionPostingLinkStatuses.Pending))
            {
                return "A production posting is in progress for this Work Order. Retry after it resolves.";
            }
            if (!CodesMatch(link.Status, ProductionPostingLinkStatuses.Draft))
            {
                return "This Work Order has production posting history. Its released plan cannot be changed with a quick edit.";
            }

            var (label, menu) = link.ProductionDocumentType switch
            {
                ProductionDocumentTypes.MaterialIssue => ("Material Issue", MenuCodes.PlanningMaterialIssue),
                ProductionDocumentTypes.ProductionOutput => ("Daily Production", MenuCodes.PlanningDailyProduction),
                ProductionDocumentTypes.FinishedGoodReceipt => ("Finished Goods Receipt", MenuCodes.PlanningFinishedGoodReceipt),
                ProductionDocumentTypes.ProductionStockReturn => ("Production Stock Return", MenuCodes.PlanningStockReturn),
                ProductionDocumentTypes.ProductionStockAdjustment => ("Production Stock Adjustment", MenuCodes.PlanningStockAdjustment),
                ProductionDocumentTypes.WorkOrderTransfer => ("Work Order Transfer", MenuCodes.PlanningWorkOrderTransfer),
                _ when link.CommandType == ProductionPostingCommandTypes.MaterialIssuePost => ("Material Issue", MenuCodes.PlanningMaterialIssue),
                _ => ("production", (string?)null)
            };
            var documentNo = link.ProductionDocumentNo ?? link.InventoryBatchNo?.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var visibleNumber = menu is not null && !string.IsNullOrWhiteSpace(documentNo)
                && CodesMatch(link.CompanyCode, order.CompanyCode) && CodesMatch(link.BranchCode, order.BranchCode)
                && await _accessRights.CanAsync(menu, PermissionCodes.Access, cancellationToken)
                ? $" {documentNo}"
                : string.Empty;
            return $"A {label} draft{visibleNumber} exists for this Work Order. Resolve the draft before changing the released plan.";
        }

        // Older Daily Production documents may predate posting links.
        if (await db.ProductionOutputs.AsNoTracking().AnyAsync(
                x => x.WorkOrderId == order.Uid && x.DeletedAtUtc == null, cancellationToken))
        {
            return "A Daily Production document exists for this Work Order. Resolve the document before changing the released plan.";
        }

        return await HasWorkOrderExecutionProjectionAsync(db, order, cancellationToken)
            ? "Production execution has started on this Work Order. Its released plan cannot be changed with a quick edit."
            : null;
    }

    private async Task<string?> GetReleasedMachineSwitchBlockerAsync(
        AppDbContext db,
        InventoryTenantScope scope,
        ProductionWorkOrder order,
        CancellationToken cancellationToken)
    {
        if (await GetReleasedQuickEditDependencyBlockerAsync(db, order, cancellationToken) is { } dependency)
        {
            return dependency;
        }

        var hasOpenChangeOrder = await db.ProductionChangeOrders.AsNoTracking()
            .AnyAsync(x => x.WorkOrderId == order.Uid && ReopenBlockingChangeOrderStatuses.Contains(x.Status), cancellationToken);
        if (hasOpenChangeOrder)
        {
            return "An active or applied Change Order exists for this Work Order. Resolve it before switching machine.";
        }

        var hasActiveHold = await db.ProductionWorkOrderScheduleHolds.AsNoTracking()
            .AnyAsync(x => x.WorkOrderId == order.Uid && x.Status == ProductionScheduleHoldStatuses.Active, cancellationToken);
        if (hasActiveHold)
        {
            return "An active schedule hold exists for this Work Order. Release or cancel the hold before switching machine.";
        }

        var activeSegments = await db.ProductionMachineScheduleSegments.AsNoTracking()
            .Where(x => x.CompanyCode == scope.CompanyCode
                && x.BranchCode == scope.BranchCode
                && x.WorkOrderId == order.Uid
                && x.SegmentStatus != ProductionMachineScheduleSegmentStatuses.Superseded)
            .ToListAsync(cancellationToken);
        if (MachineSchedulePinGuard.FindPinnedBlocker(activeSegments, "Switch Machine") is { } pinBlocker)
        {
            return pinBlocker;
        }

        var hasAdvancedSegments = activeSegments
            .GroupBy(x => x.WorkOrderMachineId)
            .Any(group => group.Count() > 1)
            || activeSegments.Any(x => !string.Equals(
                x.SegmentKind, ProductionMachineScheduleSegmentKinds.Original, StringComparison.Ordinal));
        var activeSets = await db.ProductionMachineScheduleSegmentSets.AsNoTracking()
            .Where(x => x.CompanyCode == scope.CompanyCode
                && x.BranchCode == scope.BranchCode
                && x.WorkOrderId == order.Uid
                && x.IsCurrent)
            .ToListAsync(cancellationToken);
        if (hasAdvancedSegments || activeSets.Any(x =>
                x.Mode != ProductionMachineScheduleSegmentSetModes.FullPlan
                || x.PlanningState != ProductionMachineSchedulePlanningStates.Scheduled))
        {
            return "This Work Order has split or advanced schedule segments. Resolve them in Machine Schedule Planner before switching machine.";
        }

        return null;
    }

    private async Task<string?> GetMaterialLineReplacementBlockerAsync(
        AppDbContext db,
        ProductionWorkOrder order,
        ProductionWorkOrderMaterial material,
        bool isReleased,
        CancellationToken cancellationToken)
    {
        var linkedPr = await db.PoPrDetails.AsNoTracking()
            .Where(x => x.CompanyCode == order.CompanyCode
                && x.BranchCode == order.BranchCode
                && x.WorkOrderMaterialId == material.Uid)
            .OrderBy(x => x.PrNo)
            .ThenBy(x => x.Line)
            .Select(x => new { x.PrNo, x.Line })
            .FirstOrDefaultAsync(cancellationToken);
        if (linkedPr is not null)
        {
            var reference = await _accessRights.CanAsync(MenuCodes.PurchaseRequisition, PermissionCodes.Access, cancellationToken)
                ? $" {linkedPr.PrNo} line {linkedPr.Line}"
                : string.Empty;
            return $"Material {material.ComponentCode} is linked to a Purchase Requisition{reference}. Resolve the linked PR line before replacing this material.";
        }

        if (!isReleased)
        {
            return null;
        }

        if (HasExecutionProjection(
                material.ReservedQty, material.PickedQty, material.IssuedQty,
                material.ReturnedQty, material.ConsumedQty, material.VarianceQty))
        {
            return $"Material {material.ComponentCode} already has production execution quantities. Its released requirement cannot be replaced with a quick edit.";
        }

        var hasMovement = await db.ProductionMaterialMovements.AsNoTracking()
            .AnyAsync(x => x.WorkOrderMaterialId == material.Uid, cancellationToken);
        if (hasMovement)
        {
            return $"Material {material.ComponentCode} already has material movement history and cannot be replaced.";
        }

        if (await GetReleasedQuickEditDependencyBlockerAsync(db, order, cancellationToken) is { } dependency)
        {
            return dependency;
        }

        var hasOpenChangeOrder = await db.ProductionChangeOrders.AsNoTracking()
            .AnyAsync(x => x.WorkOrderId == order.Uid && ReopenBlockingChangeOrderStatuses.Contains(x.Status), cancellationToken);
        if (hasOpenChangeOrder)
        {
            return "An active or applied Change Order exists for this Work Order. Resolve it before replacing materials.";
        }

        return null;
    }

    private static async Task<bool> ApplyBomAlternateReplacementAsync(
        AppDbContext db,
        ProductionWorkOrder entity,
        ProductionWorkOrderMaterial material,
        long replacementSourceBomLineId,
        CancellationToken cancellationToken)
    {
        var group = PrBomAlternateGroups.Normalize(material.AlternateGroupCode);
        if (material.SourceBomHdrId is null
            || material.SourceBomLineId is null
            || material.SourceOperationId is null
            || group is null)
        {
            throw new WorkOrderCommandException(
                IvMasterErrorCode.Validation,
                "This material has no alternate group in the frozen Product Definition revision.");
        }

        var replacement = await db.PrDefBOMs.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Uid == replacementSourceBomLineId && x.CompanyCode == entity.CompanyCode, cancellationToken);
        if (replacement is null
            || replacement.BomHdrId != material.SourceBomHdrId
            || replacement.OperationId != material.SourceOperationId
            || !string.Equals(PrBomAlternateGroups.Normalize(replacement.AlternateGroupCode), group, StringComparison.Ordinal))
        {
            throw new WorkOrderCommandException(
                IvMasterErrorCode.Validation,
                "The replacement must be another member of the same exact-source alternate group.");
        }

        if (replacement.Uid == material.SourceBomLineId)
        {
            return false;
        }

        var componentCode = Normalize(replacement.ICode);
        EnsureNoDuplicateComponent(entity, material, componentCode);

        var revision = await db.PrBomHdrs.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Uid == material.SourceBomHdrId.Value && x.CompanyCode == entity.CompanyCode, cancellationToken)
            ?? throw new WorkOrderCommandException(
                IvMasterErrorCode.Validation, "The frozen Product Definition revision is missing.");

        var masters = await db.IvStockMasters.AsNoTracking()
            .Where(i => i.CompanyCode == entity.CompanyCode && i.ICode == componentCode)
            .ToDictionaryAsync(
                i => Normalize(i.ICode),
                i => i,
                StringComparer.OrdinalIgnoreCase,
                cancellationToken);

        var stepsBySourceId = entity.RouteSteps
            .Where(s => s.SourceRouteStepId is not null)
            .GroupBy(s => s.SourceRouteStepId!.Value)
            .ToDictionary(g => g.Key, g => g.First());

        var errors = new List<WorkOrderCalculationError>();
        var savedLineNo = material.LineNo;
        var savedSeq = material.MaterialSequence;
        WorkOrderSnapshotBuilder.ApplyDefinitionMaterial(
            material, revision, replacement, material.WorkOrderOperation, masters, stepsBySourceId, errors);
        material.LineNo = savedLineNo;
        material.MaterialSequence = savedSeq;
        if (errors.Count > 0)
        {
            throw new WorkOrderCommandException(
                IvMasterErrorCode.Validation,
                string.Join(" ", errors.Select(e => e.Code + ": " + e.Message)));
        }

        if (masters.TryGetValue(componentCode, out var replacementMaster))
        {
            var demand = ItemLifecyclePolicy.Default.AuthorizeDemand(
                replacementMaster, componentCode, ItemDemandIntent.NewDemand);
            if (!demand.Allowed)
            {
                throw new WorkOrderCommandException(IvMasterErrorCode.Validation, demand.ErrorMessage!);
            }
        }

        return true;
    }

    private static async Task<bool> ApplyStockItemReplacementAsync(
        AppDbContext db,
        ProductionWorkOrder entity,
        ProductionWorkOrderMaterial material,
        string replacementComponentCode,
        decimal? componentQtyPerParent,
        string? standardUomOverride,
        string? warehouseCodeOverride,
        CancellationToken cancellationToken)
    {
        var componentCode = Normalize(replacementComponentCode);
        if (componentCode.Length == 0)
        {
            throw new WorkOrderCommandException(IvMasterErrorCode.Validation, "Replacement stock item code is required.");
        }

        var nextQtyPerParent = componentQtyPerParent is > 0m
            ? IvQty.Round(componentQtyPerParent.Value)
            : material.ComponentQtyPerParent;
        if (nextQtyPerParent <= 0m)
        {
            throw new WorkOrderCommandException(
                IvMasterErrorCode.Validation, "Replacement quantity per parent must be greater than zero.");
        }

        var master = await db.IvStockMasters.AsNoTracking()
            .FirstOrDefaultAsync(i => i.CompanyCode == entity.CompanyCode && i.ICode == componentCode, cancellationToken);
        if (master is null)
        {
            throw new WorkOrderCommandException(
                IvMasterErrorCode.Validation, $"Stock item {componentCode} was not found.");
        }

        var demand = ItemLifecyclePolicy.Default.AuthorizeDemand(master, componentCode, ItemDemandIntent.NewDemand);
        if (!demand.Allowed)
        {
            throw new WorkOrderCommandException(IvMasterErrorCode.Validation, demand.ErrorMessage!);
        }

        if (!master.StockControl)
        {
            throw new WorkOrderCommandException(
                IvMasterErrorCode.Validation, $"Stock item {componentCode} is not stock-controlled and cannot be issued from warehouse stock.");
        }

        var baseUom = Normalize(master.StdUom);
        if (baseUom.Length == 0)
        {
            throw new WorkOrderCommandException(
                IvMasterErrorCode.Validation, $"Stock item {componentCode} has no standard unit of measure.");
        }

        var nextStandardUom = Normalize(standardUomOverride);
        if (nextStandardUom.Length == 0)
        {
            nextStandardUom = baseUom;
        }

        var nextWarehouse = Normalize(warehouseCodeOverride);
        if (nextWarehouse.Length == 0)
        {
            nextWarehouse = Normalize(material.WarehouseCode);
        }
        if (nextWarehouse.Length == 0)
        {
            nextWarehouse = Normalize(master.DefWarehouse);
        }

        if (string.Equals(Normalize(material.ComponentCode), componentCode, StringComparison.OrdinalIgnoreCase)
            && material.ComponentQtyPerParent == nextQtyPerParent
            && string.Equals(Normalize(material.StandardUom), nextStandardUom, StringComparison.OrdinalIgnoreCase)
            && string.Equals(Normalize(material.WarehouseCode), nextWarehouse, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.Equals(Normalize(material.ComponentCode), componentCode, StringComparison.OrdinalIgnoreCase))
        {
            EnsureNoDuplicateComponent(entity, material, componentCode);
        }

        var warehouseChanged = !string.Equals(Normalize(material.WarehouseCode), nextWarehouse, StringComparison.OrdinalIgnoreCase);

        material.SourceBomLineId = null;
        material.SourceMaterialKey = null;
        material.AlternateGroupCode = null;
        material.ComponentCode = componentCode;
        material.ComponentDescription = TrimTo(master.IDesc, 200);
        material.MfgType = Normalize(master.MfgType) is { Length: > 0 } mfg ? mfg : PrMfgTypes.Buy;
        material.ComponentQtyPerParent = nextQtyPerParent;
        material.StandardUom = nextStandardUom;
        material.RequiredUom = nextStandardUom;
        material.BaseUom = baseUom;
        material.SupplySource = PrMaterialSupplySources.Purchased;
        material.ComponentDefinitionCode = null;
        material.ProducingRouteStepId = null;
        material.ProducingRouteStep = null;
        material.WarehouseCode = nextWarehouse.Length == 0 ? null : nextWarehouse;
        if (warehouseChanged || string.IsNullOrWhiteSpace(material.LocationCode))
        {
            material.LocationCode = NullIfEmpty(master.DefLocation);
        }

        return true;
    }

    private static void EnsureNoDuplicateComponent(
        ProductionWorkOrder entity,
        ProductionWorkOrderMaterial current,
        string componentCode)
    {
        var duplicate = entity.Materials.Any(m =>
            !ReferenceEquals(m, current)
            && (m.Uid == 0 || m.Uid != current.Uid)
            && ((m.WorkOrderOperation is not null && ReferenceEquals(m.WorkOrderOperation, current.WorkOrderOperation))
                || (m.WorkOrderOperationId is not null && m.WorkOrderOperationId == current.WorkOrderOperationId))
            && string.Equals(Normalize(m.ComponentCode), componentCode, StringComparison.OrdinalIgnoreCase));
        if (duplicate)
        {
            throw new WorkOrderCommandException(
                IvMasterErrorCode.Validation,
                $"Component {componentCode} is already required on the same work step.");
        }
    }

    private sealed record InitialOverrideSources(
        Dictionary<ProductionWorkOrderOperation, ProductionWorkOrderOperationSource> Operations,
        Dictionary<ProductionWorkOrderMaterial, ProductionWorkOrderMaterialSource> Materials);

    private static InitialOverrideSources GetInitialOverrideSources(ProductionWorkOrder order)
    {
        var operations = order.RouteSteps.SelectMany(step => step.Operations.Select(operation => (step, operation)))
            .ToDictionary(x => x.operation, x => new ProductionWorkOrderOperationSource(
                order.SourceBomHdrId, order.SourceProductDefinitionRevisionId, order.DefinitionSourceHash, x.step.SourceRouteStepId,
                x.operation.SourceOperationId, x.operation.SequenceNo));
        var unassigned = new ProductionWorkOrderOperationSource(
            order.SourceBomHdrId, order.SourceProductDefinitionRevisionId, order.DefinitionSourceHash, null, null, 0);
        var materials = order.Materials.ToDictionary(material => material, material => new ProductionWorkOrderMaterialSource(
            material.WorkOrderOperation is { } operation ? operations[operation] : unassigned,
            material.SourceBomHdrId, material.SourceBomLineId, material.LineNo, material.MaterialSequence,
            material.ComponentCode, PrBomAlternateGroups.Normalize(material.AlternateGroupCode)));
        return new InitialOverrideSources(operations, materials);
    }

    private async Task<(IvMasterErrorCode Code, string Message)?> ApplyInitialOverridesAsync(
        InventoryTenantScope scope,
        ProductionWorkOrder built,
        InitialOverrideSources sources,
        IReadOnlyList<ProductionWorkOrderInitialMachineOverride>? machineOverrides,
        IReadOnlyList<ProductionWorkOrderInitialMaterialOverride>? materialOverrides,
        CancellationToken cancellationToken)
    {
        if (machineOverrides is not { Count: > 0 } && materialOverrides is not { Count: > 0 })
        {
            return null;
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var changed = false;

        try
        {
            var usedOperations = new HashSet<ProductionWorkOrderOperation>();
            foreach (var ov in machineOverrides ?? [])
            {
                var opCode = Normalize(ov.OperationCode);
                var targetCode = Normalize(ov.TargetMachineCode);
                if (targetCode.Length == 0 || (ov.Source is null && opCode.Length == 0))
                {
                    return (IvMasterErrorCode.Validation, "A machine choice requires a source operation and a target machine.");
                }

                var matches = sources.Operations.Where(x => (ov.Source is null || x.Value == ov.Source)
                        && (opCode.Length == 0 || CodesMatch(x.Key.OperationCode, opCode)))
                    .Select(x => x.Key).Take(2).ToList();
                if (matches.Count != 1 || !PrProcessTypes.SupportsMachine(matches[0].ProcessType))
                {
                    return (IvMasterErrorCode.Validation, "The source operation for the machine choice is missing, ambiguous, or unable to use a machine. Preview the Work Order again.");
                }

                var operation = matches[0];
                if (!usedOperations.Add(operation))
                {
                    return (IvMasterErrorCode.Validation, "The same Work Order operation has more than one machine choice.");
                }

                var result = await ApplyMachineSwitchAsync(
                    db, scope, built, operation, workOrderMachineId: null, targetMachineCode: targetCode,
                    cycleSecondsOverride: ov.CycleSeconds, outputPerCycleOverride: ov.OutputPerCycle,
                    ov.Reason, cancellationToken);
                changed |= result.Changed;
            }

            var usedMaterials = new HashSet<ProductionWorkOrderMaterial>();
            foreach (var ov in materialOverrides ?? [])
            {
                var opCode = Normalize(ov.ConsumingOperationCode);
                var origCode = Normalize(ov.OriginalComponentCode);
                var replacementCode = Normalize(ov.ReplacementComponentCode);
                var hasAlternate = ov.ReplacementSourceBomLineId is > 0;
                if (ov.MaterialSequence < 0 || (ov.Source is null && ov.MaterialSequence == 0 && origCode.Length == 0))
                {
                    return (IvMasterErrorCode.Validation, "A material replacement requires a source material line.");
                }
                if (ov.ReplacementSourceBomLineId is <= 0 || hasAlternate == (replacementCode.Length > 0))
                {
                    return (IvMasterErrorCode.Validation, "Choose exactly one BOM alternate or replacement stock item.");
                }

                var matches = sources.Materials.Where(x => (ov.Source is null || x.Value == ov.Source)
                        && (ov.MaterialSequence == 0 || x.Value.MaterialSequence == ov.MaterialSequence)
                        && (origCode.Length == 0 || CodesMatch(x.Value.ComponentCode, origCode))
                        && (opCode.Length == 0 || CodesMatch(x.Key.WorkOrderOperation?.OperationCode, opCode)))
                    .Select(x => x.Key).Take(2).ToList();
                if (matches.Count != 1)
                {
                    return (IvMasterErrorCode.Validation, "The source material line for the replacement is missing or ambiguous. Preview the Work Order again.");
                }

                var material = matches[0];
                if (!usedMaterials.Add(material))
                {
                    return (IvMasterErrorCode.Validation, "The same Work Order material line has more than one replacement choice.");
                }
                if (string.Equals(material.SupplySource, PrMaterialSupplySources.InternalRouteWip, StringComparison.OrdinalIgnoreCase))
                {
                    return (IvMasterErrorCode.Validation, $"Material {material.ComponentCode} is internal WIP and cannot be replaced with a stock item.");
                }

                var lineChanged = ov.ReplacementSourceBomLineId is > 0
                    ? await ApplyBomAlternateReplacementAsync(db, built, material, ov.ReplacementSourceBomLineId.Value, cancellationToken)
                    : await ApplyStockItemReplacementAsync(db, built, material, replacementCode, ov.ComponentQtyPerParent,
                        ov.StandardUom, ov.WarehouseCode, cancellationToken);
                if (lineChanged)
                {
                    await RequireQuickChangeReasonAsync(ov.Reason, isReleased: false, offList: !hasAlternate, cancellationToken);
                }
                changed |= lineChanged;
            }
        }
        catch (WorkOrderCommandException ex)
        {
            return (ex.Code, ex.Message);
        }

        if (changed)
        {
            var quantities = await _quantities.CalculateAsync(built, cancellationToken);
            if (!quantities.Succeeded)
            {
                return (IvMasterErrorCode.Validation, quantities.Summary);
            }
        }

        return null;
    }

    private static bool CodesMatch(string? value, string normalized) =>
        string.Equals(Normalize(value), normalized, StringComparison.OrdinalIgnoreCase);
}
