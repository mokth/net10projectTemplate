using System.Text.Json;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Inventory.Lifecycle;
using ErpWeb.Core.Menus;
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

        var candidates = operation.Machines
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
                MachineRatePerHour = m.MachineRatePerHour
            })
            .ToList();

        var processCode = Normalize(operation.OperationCode);
        var masterMachines = await db.PrMachines
            .AsNoTracking()
            .Where(m => m.CompCode == scope.CompanyCode && m.Active && m.ProcessCd == processCode)
            .OrderBy(m => m.MachineCd)
            .ToListAsync(cancellationToken);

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
                MachineRatePerHour = master.HourlyCost >= 0m ? master.HourlyCost : 0m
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
                MachineRatePerHour = m.HourlyCost >= 0m ? m.HourlyCost : 0m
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
                    .Where(x => x.Uid == request.WorkOrderMachineId.Value)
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

            var entity = await LoadAggregateAsync(db, scope, Normalize(request.WorkOrderNo), tracking: true, cancellationToken)
                ?? throw new WorkOrderCommandException(IvMasterErrorCode.NotFound, "Work Order not found.");

            if (!string.Equals(entity.Status, ProductionWorkOrderStatuses.Released, StringComparison.OrdinalIgnoreCase))
            {
                throw new WorkOrderCommandException(
                    IvMasterErrorCode.Validation, "Work Order status changed. Reload before switching machine.");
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

            var machineBlocker = await GetReleasedMachineSwitchBlockerAsync(db, scope, entity, cancellationToken);
            if (machineBlocker is not null)
            {
                throw new WorkOrderCommandException(IvMasterErrorCode.InUse, machineBlocker);
            }

            WorkOrderSnapshotHasher.CanonicalizeStoredTimestampKindHash(entity);
            if (!WorkOrderSnapshotHasher.MatchesStoredSnapshotHash(entity))
            {
                throw new WorkOrderCommandException(
                    IvMasterErrorCode.Validation,
                    ProductionReadinessErrorCodes.SnapshotHashInvalid
                    + ": The saved Work Order snapshot failed its integrity check.");
            }

            var operation = FindOperation(entity, request.WorkOrderOperationId);
            var applied = await ApplyMachineSwitchAsync(
                db, scope, entity, operation,
                request.WorkOrderMachineId, request.TargetMachineCode,
                request.CycleSeconds, request.OutputPerCycle,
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

            var quantities = await _quantities.CalculateAsync(entity, cancellationToken);
            if (!quantities.Succeeded)
            {
                throw new WorkOrderCommandException(IvMasterErrorCode.Validation, quantities.Summary);
            }

            var provider = new TransactionalMachineCapacityWindowProvider(
                _capacity, db, scope.CompanyCode, excludedWorkOrderId: entity.Uid);
            var scheduled = await _scheduler.ScheduleAsync(entity, provider, cancellationToken);
            if (!scheduled.Succeeded)
            {
                throw new WorkOrderCommandException(
                    IvMasterErrorCode.Validation, scheduled.FailureCode + ": " + scheduled.FailureMessage);
            }

            entity.SnapshotHash = WorkOrderSnapshotHasher.ComputeSnapshotHash(entity);
            entity.SnapshotRevision += 1;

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

            // Save any newly created ad-hoc machine row so its database UID exists before segment/allocation persistence.
            TouchSqliteRowVersions(db, entity);
            await db.SaveChangesAsync(cancellationToken);

            var fragmentCount = await ReserveMachineCapacityForReleaseAsync(db, entity, scope, cancellationToken);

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

        if (entity.Status is not (ProductionWorkOrderStatuses.Draft or ProductionWorkOrderStatuses.Released))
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
            material.WarehouseCode,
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
        long? sourceOperationId = null;
        if (sourceBomLineId is > 0)
        {
            sourceOperationId = await db.PrDefBOMs.AsNoTracking()
                .Where(x => x.Uid == sourceBomLineId.Value && x.BomHdrId == sourceBomHdrId)
                .Select(x => x.OperationId)
                .FirstOrDefaultAsync(cancellationToken);
        }

        if (sourceOperationId is null && !string.IsNullOrWhiteSpace(operationCode))
        {
            var opCode = Normalize(operationCode);
            sourceOperationId = await db.PrBomOperations.AsNoTracking()
                .Where(x => x.BomHdrId == sourceBomHdrId && x.OperationCode == opCode)
                .Select(x => (long?)x.Uid)
                .FirstOrDefaultAsync(cancellationToken);
        }

        return await LoadBomMaterialAlternatesAsync(
            db, auth.Scope!,
            sourceBomHdrId,
            sourceOperationId,
            sourceBomLineId,
            alternateGroupCode,
            warehouseCode,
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

        if (request.ReplacementSourceBomLineId is not > 0 && string.IsNullOrWhiteSpace(request.ReplacementComponentCode))
        {
            return ValidationFailure<ProductionWorkOrderDetail>(
                "Choose a substitute material or replacement stock item.", "ReplacementComponentCode");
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

            var entity = await LoadAggregateAsync(db, scope, number, tracking: true, cancellationToken)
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
            var changed = request.ReplacementSourceBomLineId is > 0
                ? await ApplyBomAlternateReplacementAsync(db, entity, material, request.ReplacementSourceBomLineId.Value, cancellationToken)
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

    private static async Task<MachineSwitchApplyResult> ApplyMachineSwitchAsync(
        AppDbContext db,
        InventoryTenantScope scope,
        ProductionWorkOrder entity,
        ProductionWorkOrderOperation operation,
        long? workOrderMachineId,
        string? targetMachineCode,
        decimal? cycleSecondsOverride,
        decimal? outputPerCycleOverride,
        CancellationToken cancellationToken)
    {
        var normalizedTargetCode = Normalize(targetMachineCode);
        ProductionWorkOrderMachine? target = null;
        if (workOrderMachineId is > 0)
        {
            target = operation.Machines.FirstOrDefault(m => m.Uid == workOrderMachineId.Value);
        }

        if (target is null && normalizedTargetCode.Length > 0)
        {
            target = operation.Machines.FirstOrDefault(m =>
                string.Equals(Normalize(m.MachineCode), normalizedTargetCode, StringComparison.OrdinalIgnoreCase));
        }

        var previous = operation.Machines.FirstOrDefault(m => m.IsSelected);
        var addedAdHoc = false;

        if (target is null)
        {
            if (normalizedTargetCode.Length == 0)
            {
                throw new WorkOrderCommandException(
                    IvMasterErrorCode.Validation, "The requested machine does not belong to that operation.");
            }

            var processCode = Normalize(operation.OperationCode);
            var master = await db.PrMachines.AsNoTracking()
                .FirstOrDefaultAsync(m => m.CompCode == scope.CompanyCode && m.MachineCd == normalizedTargetCode, cancellationToken);
            if (master is null)
            {
                throw new WorkOrderCommandException(
                    IvMasterErrorCode.Validation, $"Machine {normalizedTargetCode} was not found in the company master.");
            }

            if (!master.Active)
            {
                throw new WorkOrderCommandException(
                    IvMasterErrorCode.Validation, $"Machine {normalizedTargetCode} is inactive.");
            }

            if (!string.Equals(Normalize(master.ProcessCd), processCode, StringComparison.OrdinalIgnoreCase))
            {
                throw new WorkOrderCommandException(
                    IvMasterErrorCode.Validation,
                    $"Machine {normalizedTargetCode} belongs to process {master.ProcessCd}, not {operation.OperationCode}.");
            }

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
        else if (target.IsSelected)
        {
            return new MachineSwitchApplyResult(false, previous?.MachineCode, target.MachineCode, false);
        }

        foreach (var machine in operation.Machines.Where(m => m.IsSelected))
        {
            machine.IsSelected = false;
            ClearMachineScheduleProvenance(machine);
        }

        // Flush deselection first so the filtered unique index UX_PrWorkOrderMachine_OneSelected stays valid.
        if (entity.Uid > 0)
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

    private static async Task<string?> GetReleasedMachineSwitchBlockerAsync(
        AppDbContext db,
        InventoryTenantScope scope,
        ProductionWorkOrder order,
        CancellationToken cancellationToken)
    {
        var hasOutputs = await db.ProductionOutputs.AsNoTracking()
            .AnyAsync(x => x.WorkOrderId == order.Uid && x.DeletedAtUtc == null, cancellationToken);
        if (hasOutputs || HasHeaderExecutionProjection(order))
        {
            return "Daily Production has already been recorded for this Work Order. Select Machine B directly on the Daily Production screen instead.";
        }

        var hasOpExecution = order.Operations.Any(x => HasExecutionProjection(
            x.InputQty, x.ProcessedQty, x.GoodQty, x.ScrapQty,
            x.RejectQty, x.HoldQty, x.ReworkQty, x.TransferredQty));
        if (hasOpExecution)
        {
            return "Production execution has started on this Work Order. Select Machine B directly on the Daily Production screen instead.";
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

    private static async Task<string?> GetMaterialLineReplacementBlockerAsync(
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
            return $"Material {material.ComponentCode} is linked to Purchase Requisition {linkedPr.PrNo} line {linkedPr.Line}. Resolve that PR line before replacing this material.";
        }

        if (!isReleased)
        {
            return null;
        }

        if (HasExecutionProjection(
                material.ReservedQty, material.PickedQty, material.IssuedQty,
                material.ReturnedQty, material.ConsumedQty, material.VarianceQty))
        {
            return $"Material {material.ComponentCode} already has issued or consumed stock. Return or reverse it before replacing.";
        }

        var hasMovement = await db.ProductionMaterialMovements.AsNoTracking()
            .AnyAsync(x => x.WorkOrderMaterialId == material.Uid, cancellationToken);
        if (hasMovement)
        {
            return $"Material {material.ComponentCode} already has material movement history and cannot be replaced.";
        }

        var hasIssueLink = await (
            from map in db.ProductionMaterialIssueLines.AsNoTracking()
            join link in db.ProductionPostingLinks.AsNoTracking() on map.PostingLinkId equals link.Uid
            where map.WorkOrderMaterialId == material.Uid
                && (link.Status == ProductionPostingLinkStatuses.Draft
                    || link.Status == ProductionPostingLinkStatuses.Pending
                    || link.Status == ProductionPostingLinkStatuses.Succeeded
                    || link.Status == ProductionPostingLinkStatuses.Reversed)
            select link.Status).FirstOrDefaultAsync(cancellationToken);
        if (hasIssueLink is not null)
        {
            return string.Equals(hasIssueLink, ProductionPostingLinkStatuses.Draft, StringComparison.OrdinalIgnoreCase)
                ? $"A Material Issue draft exists for {material.ComponentCode}. Delete or cancel that Material Issue draft before replacing this material."
                : $"Material {material.ComponentCode} already has Material Issue history and cannot be replaced.";
        }

        if (material.WorkOrderOperationId is long opId)
        {
            var hasOutput = await db.ProductionOutputs.AsNoTracking()
                .AnyAsync(x => x.WorkOrderOperationId == opId && x.DeletedAtUtc == null, cancellationToken);
            if (hasOutput)
            {
                return $"Daily Production has already started for this work step. Material {material.ComponentCode} cannot be replaced.";
            }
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
            .FirstOrDefaultAsync(x => x.Uid == replacementSourceBomLineId, cancellationToken);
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
            .FirstOrDefaultAsync(x => x.Uid == material.SourceBomHdrId.Value, cancellationToken)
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

    private async Task<string?> ApplyInitialOverridesAsync(
        InventoryTenantScope scope,
        ProductionWorkOrder built,
        IReadOnlyList<ProductionWorkOrderInitialMachineOverride>? machineOverrides,
        IReadOnlyList<ProductionWorkOrderInitialMaterialOverride>? materialOverrides,
        CancellationToken cancellationToken)
    {
        var hasMachines = machineOverrides is { Count: > 0 };
        var hasMaterials = materialOverrides is { Count: > 0 };
        if (!hasMachines && !hasMaterials)
        {
            return null;
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var changed = false;

        try
        {
            if (hasMachines)
            {
                foreach (var ov in machineOverrides!)
                {
                    var opCode = Normalize(ov.OperationCode);
                    var targetCode = Normalize(ov.TargetMachineCode);
                    if (opCode.Length == 0 || targetCode.Length == 0)
                    {
                        continue;
                    }

                    var operation = built.Operations.FirstOrDefault(o =>
                        string.Equals(Normalize(o.OperationCode), opCode, StringComparison.OrdinalIgnoreCase));
                    if (operation is null || !PrProcessTypes.SupportsMachine(operation.ProcessType))
                    {
                        continue;
                    }

                    var res = await ApplyMachineSwitchAsync(
                        db, scope, built, operation,
                        workOrderMachineId: null,
                        targetMachineCode: targetCode,
                        cycleSecondsOverride: ov.CycleSeconds,
                        outputPerCycleOverride: ov.OutputPerCycle,
                        cancellationToken);
                    changed |= res.Changed;
                }
            }

            if (hasMaterials)
            {
                foreach (var ov in materialOverrides!)
                {
                    var opCode = Normalize(ov.ConsumingOperationCode);
                    var origCode = Normalize(ov.OriginalComponentCode);
                    var material = built.Materials.FirstOrDefault(m =>
                        (ov.MaterialSequence > 0 && m.MaterialSequence == ov.MaterialSequence
                            && (opCode.Length == 0 || string.Equals(Normalize(m.WorkOrderOperation?.OperationCode), opCode, StringComparison.OrdinalIgnoreCase)))
                        || (origCode.Length > 0
                            && string.Equals(Normalize(m.ComponentCode), origCode, StringComparison.OrdinalIgnoreCase)
                            && (opCode.Length == 0 || string.Equals(Normalize(m.WorkOrderOperation?.OperationCode), opCode, StringComparison.OrdinalIgnoreCase))));
                    if (material is null)
                    {
                        continue;
                    }

                    if (string.Equals(material.SupplySource, PrMaterialSupplySources.InternalRouteWip, StringComparison.OrdinalIgnoreCase))
                    {
                        return $"Material {material.ComponentCode} is internal WIP and cannot be replaced with a stock item.";
                    }

                    var lineChanged = ov.ReplacementSourceBomLineId is > 0
                        ? await ApplyBomAlternateReplacementAsync(db, built, material, ov.ReplacementSourceBomLineId.Value, cancellationToken)
                        : !string.IsNullOrWhiteSpace(ov.ReplacementComponentCode)
                            && await ApplyStockItemReplacementAsync(
                                db, built, material,
                                ov.ReplacementComponentCode,
                                ov.ComponentQtyPerParent,
                                ov.StandardUom,
                                ov.WarehouseCode,
                                cancellationToken);
                    changed |= lineChanged;
                }
            }
        }
        catch (WorkOrderCommandException ex)
        {
            return ex.Message;
        }

        if (changed)
        {
            var quantities = await _quantities.CalculateAsync(built, cancellationToken);
            if (!quantities.Succeeded)
            {
                return quantities.Summary;
            }
        }

        return null;
    }

    private async Task<IvMasterOperationResult<IReadOnlyList<ProductionWorkOrderMaterialAlternateVm>>> LoadBomMaterialAlternatesAsync(
        AppDbContext db,
        InventoryTenantScope scope,
        long? sourceBomHdrId,
        long? sourceOperationId,
        long? sourceBomLineId,
        string? alternateGroupCode,
        string? fallbackWarehouseCode,
        CancellationToken cancellationToken)
    {
        var group = PrBomAlternateGroups.Normalize(alternateGroupCode);
        if (sourceBomHdrId is null || sourceOperationId is null || group is null)
        {
            return IvMasterOperationResult<IReadOnlyList<ProductionWorkOrderMaterialAlternateVm>>.Ok([]);
        }

        var candidates = await db.PrDefBOMs.AsNoTracking()
            .Where(x => x.BomHdrId == sourceBomHdrId
                && x.OperationId == sourceOperationId
                && (sourceBomLineId == null || x.Uid != sourceBomLineId))
            .OrderByDescending(x => x.BomDefault)
            .ThenBy(x => x.SeqNo)
            .ThenBy(x => x.ICode)
            .ToListAsync(cancellationToken);

        var matching = candidates
            .Where(x => string.Equals(PrBomAlternateGroups.Normalize(x.AlternateGroupCode), group, StringComparison.Ordinal))
            .ToList();

        if (matching.Count == 0)
        {
            return IvMasterOperationResult<IReadOnlyList<ProductionWorkOrderMaterialAlternateVm>>.Ok([]);
        }

        var itemCodes = matching.Select(x => Normalize(x.ICode)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var itemMasters = await db.IvStockMasters.AsNoTracking()
            .Where(x => x.CompanyCode == scope.CompanyCode && itemCodes.Contains(x.ICode))
            .Select(x => new { x.ICode, x.DefWarehouse })
            .ToDictionaryAsync(x => Normalize(x.ICode), x => Normalize(x.DefWarehouse), StringComparer.OrdinalIgnoreCase, cancellationToken);

        var stockKeys = matching.Select(x => (
            Code: Normalize(x.ICode),
            Wh: Normalize(x.Warehouse) is { Length: > 0 } w ? w
                : itemMasters.GetValueOrDefault(Normalize(x.ICode)) is { Length: > 0 } dw ? dw
                : Normalize(fallbackWarehouseCode)))
            .Where(k => k.Code.Length > 0 && k.Wh.Length > 0)
            .Distinct()
            .ToList();

        var liveBaseStock = await ReadLiveAvailableBaseStockByItemWarehouseAsync(db, scope, stockKeys, cancellationToken);

        var alternates = matching
            .Select(x =>
            {
                var code = Normalize(x.ICode);
                var wh = Normalize(x.Warehouse) is { Length: > 0 } w ? w
                    : itemMasters.GetValueOrDefault(code) is { Length: > 0 } dw ? dw
                    : Normalize(fallbackWarehouseCode);
                decimal? available = wh.Length > 0
                    ? liveBaseStock.GetValueOrDefault((code, wh), 0m)
                    : null;
                return new ProductionWorkOrderMaterialAlternateVm
                {
                    SourceBomLineId = x.Uid,
                    ComponentCode = x.ICode,
                    ComponentDescription = x.IName,
                    BomDefault = x.BomDefault,
                    AlternateGroupCode = PrBomAlternateGroups.Normalize(x.AlternateGroupCode),
                    ComponentQtyPerParent = x.StdQty,
                    StandardUom = x.StdUom,
                    SupplySource = x.SupplySource,
                    ComponentDefinitionCode = string.IsNullOrWhiteSpace(x.ComponentDefinitionCode)
                        ? null
                        : PrProductDefinitionCodes.Normalize(x.ComponentDefinitionCode),
                    WarehouseCode = wh.Length == 0 ? null : wh,
                    CurrentAvailableQty = available
                };
            })
            .ToList();

        return IvMasterOperationResult<IReadOnlyList<ProductionWorkOrderMaterialAlternateVm>>.Ok(alternates);
    }

    private async Task<ProductionWorkOrderDetail> MapDetailWithLiveStockAsync(
        AppDbContext db,
        InventoryTenantScope scope,
        ProductionWorkOrder entity,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<long, ProductionMaterialExecutionTotals>? execution = null)
    {
        var liveAvailable = await ReadLiveAvailableForMaterialsAsync(db, scope, entity.Materials, cancellationToken);
        return MapDetail(entity, execution, liveAvailable);
    }

    private static async Task<IReadOnlyDictionary<ProductionWorkOrderMaterial, decimal?>> ReadLiveAvailableForMaterialsAsync(
        AppDbContext db,
        InventoryTenantScope scope,
        IEnumerable<ProductionWorkOrderMaterial> materials,
        CancellationToken cancellationToken)
    {
        var list = materials.ToList();
        var result = new Dictionary<ProductionWorkOrderMaterial, decimal?>(ReferenceEqualityComparer.Instance);
        if (list.Count == 0 || string.IsNullOrWhiteSpace(scope.BranchCode))
        {
            return result;
        }

        var stockKeys = list
            .Where(m => m.SupplySource is PrMaterialSupplySources.Purchased or PrMaterialSupplySources.ExternalSupply
                && !string.IsNullOrWhiteSpace(m.ComponentCode)
                && !string.IsNullOrWhiteSpace(m.WarehouseCode))
            .Select(m => (Code: Normalize(m.ComponentCode), Wh: Normalize(m.WarehouseCode)))
            .Distinct()
            .ToList();

        if (stockKeys.Count == 0)
        {
            return result;
        }

        var liveBase = await ReadLiveAvailableBaseStockByItemWarehouseAsync(db, scope, stockKeys, cancellationToken);
        foreach (var material in list)
        {
            if (material.SupplySource is not (PrMaterialSupplySources.Purchased or PrMaterialSupplySources.ExternalSupply)
                || string.IsNullOrWhiteSpace(material.ComponentCode)
                || string.IsNullOrWhiteSpace(material.WarehouseCode))
            {
                result[material] = null;
                continue;
            }

            var key = (Normalize(material.ComponentCode), Normalize(material.WarehouseCode));
            var baseQty = liveBase.GetValueOrDefault(key, 0m);
            var availableInRequiredUom = material.ConversionFactorToBase > 0m
                ? ProductionMaterialExecutionCalc.IssueQtyForBaseQty(baseQty, material.ConversionFactorToBase)
                : IvQty.Round(baseQty);
            result[material] = availableInRequiredUom;
        }

        return result;
    }

    private static async Task<Dictionary<(string Code, string Wh), decimal>> ReadLiveAvailableBaseStockByItemWarehouseAsync(
        AppDbContext db,
        InventoryTenantScope scope,
        IReadOnlyCollection<(string Code, string Wh)> keys,
        CancellationToken cancellationToken)
    {
        var totals = new Dictionary<(string Code, string Wh), decimal>();
        if (keys.Count == 0 || string.IsNullOrWhiteSpace(scope.BranchCode))
        {
            return totals;
        }

        var itemCodes = keys.Select(k => k.Code).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var whCodes = keys.Select(k => k.Wh).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var today = DateTime.UtcNow.Date;

        var rows = await db.IvBalLocs
            .AsNoTracking()
            .Where(x => x.CompanyCode == scope.CompanyCode
                && x.BranchCode == scope.BranchCode
                && itemCodes.Contains(x.ICode)
                && whCodes.Contains(x.WhCode)
                && x.IStatus == IvItemStatuses.Active
                && x.StdQty > 0m
                && x.StockMaster.IsActive
                && x.StockMaster.StockControl
                && (x.Warehouse == null || x.Warehouse.WarehouseType == null || x.Warehouse.WarehouseType.ToUpper() != "SUBCON")
                && (!x.StockMaster.LotControl
                    || (x.LotId != null && x.Lot != null && x.Lot.IsActive && x.LotNo != ""
                        && (x.Lot.ExpiryDate == null || x.Lot.ExpiryDate.Value.Date >= today))))
            .Select(x => new { x.ICode, x.WhCode, x.StdQty })
            .ToListAsync(cancellationToken);

        foreach (var row in rows)
        {
            var key = (Normalize(row.ICode), Normalize(row.WhCode));
            totals[key] = IvQty.Round(totals.GetValueOrDefault(key, 0m) + row.StdQty);
        }

        return totals;
    }
}
