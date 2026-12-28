using ClosedXML.Excel;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Services;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Purchase;
using ErpWeb.Model.Repositories.Purchase;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ErpWeb.Core.Purchase;

public sealed class PoCjService : IPoCjService
{
    public const int MaxPageSize = 100;
    public const int MaxExportRows = 10_000;

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IInventoryTenantContext _tenant;
    private readonly IAccessRightService _accessRights;
    private readonly ICurrentDateService _dates;
    private readonly IPoOrderRepository _poOrderRepo;
    private readonly ILogger<PoCjService> _logger;

    public PoCjService(
        IDbContextFactory<AppDbContext> dbFactory,
        IInventoryTenantContext tenant,
        IAccessRightService accessRights,
        ICurrentDateService dates,
        IPoOrderRepository poOrderRepo,
        ILogger<PoCjService> logger)
    {
        _dbFactory = dbFactory;
        _tenant = tenant;
        _accessRights = accessRights;
        _dates = dates;
        _poOrderRepo = poOrderRepo;
        _logger = logger;
    }

    public async Task<PoCjOperationResult<PoCjListPage>> SearchPagedAsync(
        PoCjSearchArgs args,
        CancellationToken cancellationToken = default)
    {
        var scope = _tenant.TryBranchScope();
        if (scope is null)
        {
            return PoCjOperationResult<PoCjListPage>.Fail("Invalid company or branch context.");
        }

        if (!await _accessRights.CanAsync(MenuCodes.PurchaseCj, PermissionCodes.Access, cancellationToken))
        {
            return PoCjOperationResult<PoCjListPage>.Fail("Not authorized.", PoCjErrorKind.Authorization);
        }

        args ??= new PoCjSearchArgs();
        var skip = Math.Max(0, args.Skip);
        var take = Math.Clamp(args.Take <= 0 ? 20 : args.Take, 1, MaxPageSize);
        var today = _dates.Today.Date;

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var allHeaders = await LoadFilteredHeadersAsync(db, scope.CompanyCode, scope.BranchCode, args, today, cancellationToken);

        var kpiSource = await db.PoCjs.AsNoTracking()
            .Where(x => x.CompanyCode == scope.CompanyCode && x.BranchCode == scope.BranchCode)
            .Select(x => new { x.IsActive, x.CjDtFrom, x.CjDtTo, x.CjOrderQty, x.CjBalQty })
            .ToListAsync(cancellationToken);

        int activeCount = 0;
        int expiringSoonCount = 0;
        int lowQuotaCount = 0;
        foreach (var h in kpiSource)
        {
            var state = PoCjRules.EvaluateExpiryState(h.IsActive, h.CjDtFrom, h.CjDtTo, h.CjOrderQty, h.CjBalQty, today);
            if (h.IsActive && state != PoCjExpiryStates.Expired)
            {
                activeCount++;
            }

            if (state == PoCjExpiryStates.Expiring)
            {
                expiringSoonCount++;
            }

            if (state is PoCjExpiryStates.LowQuota or PoCjExpiryStates.Depleted)
            {
                lowQuotaCount++;
            }
        }

        var total = allHeaders.Count;
        var pageRows = ApplySort(allHeaders, args.SortField, args.SortDescending)
            .Skip(skip)
            .Take(take)
            .ToList();

        return PoCjOperationResult<PoCjListPage>.Ok(new PoCjListPage
        {
            Rows = pageRows,
            TotalCount = total,
            ActiveCount = activeCount,
            ExpiringSoonCount = expiringSoonCount,
            LowQuotaCount = lowQuotaCount
        });
    }

    public async Task<PoCjOperationResult<PoCjDocument>> GetAsync(
        string cjNo,
        int relNo,
        CancellationToken cancellationToken = default)
    {
        var scope = _tenant.TryBranchScope();
        if (scope is null)
        {
            return PoCjOperationResult<PoCjDocument>.Fail("Invalid company or branch context.");
        }

        if (!await _accessRights.CanAsync(MenuCodes.PurchaseCj, PermissionCodes.Access, cancellationToken))
        {
            return PoCjOperationResult<PoCjDocument>.Fail("Not authorized.", PoCjErrorKind.Authorization);
        }

        var normalizedNo = PoCjRules.NormalizeCjNo(cjNo);
        if (normalizedNo.Length == 0 || relNo <= 0)
        {
            return PoCjOperationResult<PoCjDocument>.Fail("Certificate number and release number are required.", PoCjErrorKind.Validation);
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var entity = await db.PoCjs.AsNoTracking()
            .Include(x => x.Details)
            .FirstOrDefaultAsync(
                x => x.CompanyCode == scope.CompanyCode
                    && x.BranchCode == scope.BranchCode
                    && x.CjNo == normalizedNo
                    && x.RelNo == relNo,
                cancellationToken);
        if (entity is null)
        {
            return PoCjOperationResult<PoCjDocument>.Fail("CJ5 / Schedule C certificate was not found.", PoCjErrorKind.NotFound);
        }

        var poLines = await db.PoOrderDetails.AsNoTracking()
            .Where(d => d.CompanyCode == scope.CompanyCode
                && d.BranchCode == scope.BranchCode
                && d.CjNo == normalizedNo
                && d.CjRelNo == relNo)
            .Select(d => new
            {
                d.PoNo,
                d.PoRelNo,
                d.ICode,
                d.PoQty,
                d.RecvQty,
                d.ReturnQty,
                d.PackSz,
                d.Order.Status
            })
            .ToListAsync(cancellationToken);

        var consumedByItem = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var poCountByItem = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var anyPoReference = poLines.Count > 0;

        foreach (var row in poLines)
        {
            var code = (row.ICode ?? string.Empty).Trim();
            if (code.Length == 0)
            {
                continue;
            }

            var consumed = PoCjRules.ComputeLineConsumedStdQty(row.Status, row.PoQty, row.RecvQty, row.ReturnQty, row.PackSz);
            consumedByItem[code] = PoOrderCalc.RoundQty(consumedByItem.GetValueOrDefault(code) + consumed);

            if (!string.Equals(row.Status, PoOrderStatuses.Cancelled, StringComparison.OrdinalIgnoreCase))
            {
                if (!poCountByItem.TryGetValue(code, out var set))
                {
                    set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    poCountByItem[code] = set;
                }

                set.Add($"{row.PoNo}|{row.PoRelNo}");
            }
        }

        var lines = entity.Details
            .OrderBy(d => d.Line)
            .Select(d =>
            {
                var code = (d.ICode ?? string.Empty).Trim();
                var consumed = consumedByItem.GetValueOrDefault(code);
                var bal = PoOrderCalc.RoundQty(d.CjdOrderQty - consumed);
                return new PoCjLineDto
                {
                    Line = d.Line,
                    ICode = code,
                    IDesc = d.IDesc,
                    HsCode = d.HsCode,
                    ApprovedUom = d.ApprovedUom,
                    CjdOrderQty = d.CjdOrderQty,
                    ConsumedStdQty = consumed,
                    CjdBalQty = bal,
                    LinkedPoCount = poCountByItem.TryGetValue(code, out var poSet) ? poSet.Count : 0
                };
            })
            .ToList();

        var totalApproved = PoOrderCalc.RoundQty(lines.Sum(x => x.CjdOrderQty));
        var totalConsumed = PoOrderCalc.RoundQty(lines.Sum(x => x.ConsumedStdQty));
        var totalBal = PoOrderCalc.RoundQty(totalApproved - totalConsumed);
        var canEdit = await _accessRights.CanAsync(MenuCodes.PurchaseCj, PermissionCodes.Edit, cancellationToken);
        var canDelete = !anyPoReference
            && await _accessRights.CanAsync(MenuCodes.PurchaseCj, PermissionCodes.Delete, cancellationToken);

        return PoCjOperationResult<PoCjDocument>.Ok(new PoCjDocument
        {
            CjNo = entity.CjNo,
            RelNo = entity.RelNo,
            ScheduleCode = PoCjScheduleCodes.TryNormalize(entity.ScheduleCode, out var sc) ? sc : PoCjScheduleCodes.C1,
            CjDtFrom = entity.CjDtFrom,
            CjDtTo = entity.CjDtTo,
            CjOrderQty = totalApproved,
            CjConsumedQty = totalConsumed,
            CjBalQty = totalBal,
            IsActive = entity.IsActive,
            ExpiryState = PoCjRules.EvaluateExpiryState(entity.IsActive, entity.CjDtFrom, entity.CjDtTo, totalApproved, totalBal, _dates.Today.Date),
            Remark = entity.Remark,
            RowVersion = entity.RowVersion ?? [],
            CreatedDate = entity.CreatedDate,
            CreatedBy = entity.CreatedBy,
            ModifiedDate = entity.ModifiedDate,
            ModifiedBy = entity.ModifiedBy,
            CanEdit = canEdit,
            CanDelete = canDelete,
            Lines = lines
        });
    }

    public async Task<PoCjOperationResult<IReadOnlyList<PoCjLinkedPoRow>>> GetLinkedPosAsync(
        string cjNo,
        int relNo,
        string? iCode = null,
        CancellationToken cancellationToken = default)
    {
        var scope = _tenant.TryBranchScope();
        if (scope is null)
        {
            return PoCjOperationResult<IReadOnlyList<PoCjLinkedPoRow>>.Fail("Invalid company or branch context.");
        }

        var authorized = await _accessRights.CanAsync(MenuCodes.PurchaseCj, PermissionCodes.Access, cancellationToken)
            || await _accessRights.CanAsync(MenuCodes.PurchaseCjReport, PermissionCodes.Access, cancellationToken)
            || await _accessRights.CanAsync(MenuCodes.PurchaseOrder, PermissionCodes.Access, cancellationToken);
        if (!authorized)
        {
            return PoCjOperationResult<IReadOnlyList<PoCjLinkedPoRow>>.Fail("Not authorized.", PoCjErrorKind.Authorization);
        }

        var normalizedNo = PoCjRules.NormalizeCjNo(cjNo);
        if (normalizedNo.Length == 0 || relNo <= 0)
        {
            return PoCjOperationResult<IReadOnlyList<PoCjLinkedPoRow>>.Fail("Certificate number and release number are required.", PoCjErrorKind.Validation);
        }

        var trimmedItem = string.IsNullOrWhiteSpace(iCode) ? null : iCode.Trim();
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var query = db.PoOrderDetails.AsNoTracking()
            .Where(d => d.CompanyCode == scope.CompanyCode
                && d.BranchCode == scope.BranchCode
                && d.CjNo == normalizedNo
                && d.CjRelNo == relNo
                && d.Order.Status != PoOrderStatuses.Cancelled);

        if (trimmedItem is not null)
        {
            query = query.Where(d => d.ICode == trimmedItem);
        }

        var raw = await query
            .OrderByDescending(d => d.Order.PoDate)
            .ThenByDescending(d => d.PoNo)
            .ThenBy(d => d.Line)
            .Select(d => new
            {
                d.PoNo,
                d.PoRelNo,
                d.Line,
                d.Order.PoDate,
                d.Order.VendCode,
                d.Order.VendName,
                d.Order.Status,
                d.ICode,
                d.PoPurQty,
                d.PurchaseUom,
                d.PoQty,
                d.StdUom,
                d.RecvQty,
                d.ReturnQty,
                d.PackSz
            })
            .ToListAsync(cancellationToken);

        var rows = raw.Select(r => new PoCjLinkedPoRow
        {
            PoNo = r.PoNo,
            PoRelNo = r.PoRelNo,
            Line = r.Line,
            PoDate = r.PoDate,
            VendCode = r.VendCode,
            VendName = r.VendName,
            Status = r.Status,
            ICode = r.ICode ?? string.Empty,
            PoPurQty = r.PoPurQty,
            PurchaseUom = r.PurchaseUom,
            PoQty = r.PoQty,
            StdUom = r.StdUom,
            RecvQty = r.RecvQty,
            ConsumedStdQty = PoCjRules.ComputeLineConsumedStdQty(r.Status, r.PoQty, r.RecvQty, r.ReturnQty, r.PackSz)
        }).ToList();

        return PoCjOperationResult<IReadOnlyList<PoCjLinkedPoRow>>.Ok(rows);
    }

    public async Task<PoCjOperationResult<PoCjDocument>> SaveAsync(
        PoCjSaveRequest request,
        bool isNew,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            return PoCjOperationResult<PoCjDocument>.Fail("Save request is required.", PoCjErrorKind.Validation);
        }

        var writeScope = _tenant.TryWriteScope();
        if (writeScope is null)
        {
            return PoCjOperationResult<PoCjDocument>.Fail("Invalid company, branch, or location context.");
        }

        var requiredPermission = isNew ? PermissionCodes.Add : PermissionCodes.Edit;
        if (!await _accessRights.CanAsync(MenuCodes.PurchaseCj, requiredPermission, cancellationToken))
        {
            return PoCjOperationResult<PoCjDocument>.Fail("Not authorized.", PoCjErrorKind.Authorization);
        }

        var errors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var cjNo = PoCjRules.NormalizeCjNo(request.CjNo);
        if (cjNo.Length == 0)
        {
            errors["CjNo"] = "Certificate / CJ number is required.";
        }
        else if (cjNo.Length > 50)
        {
            errors["CjNo"] = "Certificate / CJ number must be at most 50 characters.";
        }

        if (request.RelNo <= 0)
        {
            errors["RelNo"] = "Release number must be 1 or greater.";
        }

        if (!PoCjScheduleCodes.TryNormalize(request.ScheduleCode, out var scheduleCode))
        {
            errors["ScheduleCode"] = $"Schedule type must be one of {string.Join(", ", PoCjScheduleCodes.Allowed)}.";
        }

        if (!request.CjDtFrom.HasValue)
        {
            errors["CjDtFrom"] = "Effective start date is required.";
        }

        if (!request.CjDtTo.HasValue)
        {
            errors["CjDtTo"] = "Expiry date is required.";
        }

        if (request.CjDtFrom.HasValue && request.CjDtTo.HasValue && request.CjDtFrom.Value.Date > request.CjDtTo.Value.Date)
        {
            errors["CjDtTo"] = "Expiry date cannot be earlier than effective start date.";
        }

        if (!string.IsNullOrWhiteSpace(request.Remark) && request.Remark.Trim().Length > 500)
        {
            errors["Remark"] = "Remark must be at most 500 characters.";
        }

        var rawLines = (request.Lines ?? [])
            .Where(x => x is not null && (!string.IsNullOrWhiteSpace(x.ICode) || x.CjdOrderQty != 0m))
            .ToList();

        if (rawLines.Count == 0)
        {
            errors["Lines"] = "At least one approved item line is required.";
        }

        var seenItems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < rawLines.Count; i++)
        {
            var line = rawLines[i];
            var prefix = $"Lines[{i}]";
            var code = (line.ICode ?? string.Empty).Trim();
            if (code.Length == 0)
            {
                errors[prefix + ".ICode"] = "Item code is required.";
            }
            else if (code.Length > 30)
            {
                errors[prefix + ".ICode"] = "Item code must be at most 30 characters.";
            }
            else if (!seenItems.Add(code))
            {
                errors[prefix + ".ICode"] = $"Item '{code}' is listed more than once on this certificate.";
            }

            if (line.CjdOrderQty <= 0m)
            {
                errors[prefix + ".CjdOrderQty"] = "Approved quantity must be greater than zero.";
            }

            if (!string.IsNullOrWhiteSpace(line.HsCode) && line.HsCode.Trim().Length > 20)
            {
                errors[prefix + ".HsCode"] = "HS tariff code must be at most 20 characters.";
            }
        }

        if (errors.Count > 0)
        {
            return PoCjOperationResult<PoCjDocument>.Fail(
                ValidationMessageFormat.ResolveServiceMessage(errors, "Validation failed."),
                PoCjErrorKind.Validation,
                errors);
        }

        if (!isNew && (request.RowVersion is null || request.RowVersion.Length == 0))
        {
            return PoCjOperationResult<PoCjDocument>.Fail(
                "This certificate was modified by another user. Reload and try again.",
                PoCjErrorKind.Concurrency);
        }

        var company = writeScope.CompanyCode;
        var branch = writeScope.BranchCode;
        var userId = Truncate(writeScope.UserId, 20);
        var now = _dates.Now;

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var requestedCodes = rawLines.Select(x => x.ICode.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var stockByCode = await db.IvStockMasters.AsNoTracking()
            .Where(x => x.CompanyCode == company && requestedCodes.Contains(x.ICode))
            .ToDictionaryAsync(x => x.ICode, StringComparer.OrdinalIgnoreCase, cancellationToken);

        for (var i = 0; i < rawLines.Count; i++)
        {
            var code = rawLines[i].ICode.Trim();
            var prefix = $"Lines[{i}]";
            if (!stockByCode.TryGetValue(code, out var stock))
            {
                errors[prefix + ".ICode"] = $"Item '{code}' was not found in Item Master.";
            }
            else if (!stock.StockControl || PoOrderCalc.IsServiceIType(stock.IType))
            {
                errors[prefix + ".ICode"] = $"Item '{code}' is not a stock-controlled raw material/component.";
            }
            else if (string.IsNullOrWhiteSpace(stock.StdUom))
            {
                errors[prefix + ".ICode"] = $"Item '{code}' has no Standard UOM configured in Item Master.";
            }
        }

        if (errors.Count > 0)
        {
            return PoCjOperationResult<PoCjDocument>.Fail(
                ValidationMessageFormat.ResolveServiceMessage(errors, "Validation failed."),
                PoCjErrorKind.Validation,
                errors);
        }

        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            var lockedHeaders = await _poOrderRepo.LockCjHeadersAsync(db, company, branch, [(cjNo, request.RelNo)], cancellationToken);
            var existingHeader = lockedHeaders.FirstOrDefault();

            if (isNew)
            {
                if (existingHeader is not null)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return PoCjOperationResult<PoCjDocument>.Fail(
                        $"Certificate '{cjNo}' (Release {request.RelNo}) already exists.",
                        PoCjErrorKind.DuplicateKey,
                        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["CjNo"] = $"Certificate '{cjNo}' (Release {request.RelNo}) already exists."
                        });
                }
            }
            else
            {
                if (existingHeader is null)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return PoCjOperationResult<PoCjDocument>.Fail(
                        "CJ5 / Schedule C certificate was not found.",
                        PoCjErrorKind.NotFound);
                }

                if (!RowVersionsEqual(existingHeader.RowVersion, request.RowVersion))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return PoCjOperationResult<PoCjDocument>.Fail(
                        "This certificate was modified by another user. Reload and try again.",
                        PoCjErrorKind.Concurrency);
                }

                db.Entry(existingHeader).Property(x => x.RowVersion).OriginalValue = request.RowVersion!;
            }

            var existingDetails = isNew
                ? []
                : await _poOrderRepo.LockCjDetailsByHeaderAsync(db, company, branch, [(cjNo, request.RelNo)], cancellationToken);

            var poReferences = await db.PoOrderDetails.AsNoTracking()
                .Where(d => d.CompanyCode == company
                    && d.BranchCode == branch
                    && d.CjNo == cjNo
                    && d.CjRelNo == request.RelNo)
                .Select(d => new
                {
                    d.ICode,
                    d.PoQty,
                    d.RecvQty,
                    d.ReturnQty,
                    d.PackSz,
                    d.Order.Status
                })
                .ToListAsync(cancellationToken);

            var referencedItemsAnyStatus = new HashSet<string>(
                poReferences.Where(r => !string.IsNullOrWhiteSpace(r.ICode)).Select(r => r.ICode!.Trim()),
                StringComparer.OrdinalIgnoreCase);

            var liveConsumedByItem = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in poReferences)
            {
                var code = (r.ICode ?? string.Empty).Trim();
                if (code.Length == 0)
                {
                    continue;
                }

                var consumed = PoCjRules.ComputeLineConsumedStdQty(r.Status, r.PoQty, r.RecvQty, r.ReturnQty, r.PackSz);
                liveConsumedByItem[code] = PoOrderCalc.RoundQty(liveConsumedByItem.GetValueOrDefault(code) + consumed);
            }

            if (!isNew)
            {
                foreach (var oldLine in existingDetails)
                {
                    var oldCode = (oldLine.ICode ?? string.Empty).Trim();
                    if (oldCode.Length > 0 && !seenItems.Contains(oldCode) && referencedItemsAnyStatus.Contains(oldCode))
                    {
                        await tx.RollbackAsync(cancellationToken);
                        return PoCjOperationResult<PoCjDocument>.Fail(
                            $"Item '{oldCode}' cannot be removed because Purchase Order records reference it on this certificate.",
                            PoCjErrorKind.InUse);
                    }
                }
            }

            for (var i = 0; i < rawLines.Count; i++)
            {
                var reqLine = rawLines[i];
                var code = reqLine.ICode.Trim();
                var approvedQty = PoOrderCalc.RoundQty(reqLine.CjdOrderQty);
                var consumed = liveConsumedByItem.GetValueOrDefault(code);
                if (approvedQty < consumed)
                {
                    var uom = stockByCode[code].StdUom;
                    errors[$"Lines[{i}].CjdOrderQty"] =
                        $"Approved quantity ({approvedQty:n4} {uom}) cannot be less than already committed PO quantity ({consumed:n4} {uom}) for item '{code}'.";
                }
            }

            if (errors.Count > 0)
            {
                await tx.RollbackAsync(cancellationToken);
                return PoCjOperationResult<PoCjDocument>.Fail(
                    ValidationMessageFormat.ResolveServiceMessage(errors, "Validation failed."),
                    PoCjErrorKind.Validation,
                    errors);
            }

            PoCj header;
            if (isNew)
            {
                header = new PoCj
                {
                    CompanyCode = company,
                    BranchCode = branch,
                    CjNo = cjNo,
                    RelNo = request.RelNo,
                    LocationCode = TruncateOptional(writeScope.LocationCode, 10),
                    CreatedDate = now,
                    CreatedBy = userId,
                    ModifiedDate = now,
                    ModifiedBy = userId
                };
                db.PoCjs.Add(header);
            }
            else
            {
                header = existingHeader!;
                header.ModifiedDate = now;
                header.ModifiedBy = userId;
                db.Entry(header).Property(x => x.ModifiedDate).IsModified = true;
                if (existingDetails.Count > 0)
                {
                    db.PoCjDetails.RemoveRange(existingDetails);
                }
            }

            header.ScheduleCode = scheduleCode;
            header.CjDtFrom = request.CjDtFrom!.Value.Date;
            header.CjDtTo = request.CjDtTo!.Value.Date;
            header.IsActive = request.IsActive;
            header.Remark = TruncateOptional(request.Remark, 500)?.ToUpperInvariant();

            var newDetails = new List<PoCjDetail>(rawLines.Count);
            var lineNo = 1;
            foreach (var reqLine in rawLines)
            {
                var stock = stockByCode[reqLine.ICode.Trim()];
                var approvedQty = PoOrderCalc.RoundQty(reqLine.CjdOrderQty);
                var consumed = liveConsumedByItem.GetValueOrDefault(stock.ICode);
                var balQty = PoOrderCalc.RoundQty(approvedQty - consumed);
                var hsCode = TruncateOptional(reqLine.HsCode, 20)?.ToUpperInvariant()
                    ?? TruncateOptional(stock.HsCode, 20)?.ToUpperInvariant();
                var desc = TruncateOptional(reqLine.IDesc, 200)?.ToUpperInvariant()
                    ?? TruncateOptional(stock.IDesc, 200)?.ToUpperInvariant();

                var detail = new PoCjDetail
                {
                    CompanyCode = company,
                    BranchCode = branch,
                    CjNo = cjNo,
                    RelNo = request.RelNo,
                    Line = lineNo++,
                    ICode = stock.ICode,
                    IDesc = desc,
                    HsCode = hsCode,
                    ApprovedUom = TruncateOptional(stock.StdUom, 10)?.ToUpperInvariant(),
                    CjdOrderQty = approvedQty,
                    CjdBalQty = balQty
                };
                newDetails.Add(detail);
            }

            header.CjOrderQty = PoOrderCalc.RoundQty(newDetails.Sum(x => x.CjdOrderQty));
            header.CjBalQty = PoOrderCalc.RoundQty(newDetails.Sum(x => x.CjdBalQty));
            TouchRowVersion(db, header);

            if (!isNew)
            {
                // Flush removal of old detail lines before inserting re-numbered lines so PK (CJNo, RelNo, Line)
                // and UX (CJNo, RelNo, ICode) never collide inside the same transaction.
                await db.SaveChangesAsync(cancellationToken);
            }

            db.PoCjDetails.AddRange(newDetails);
            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            await tx.RollbackAsync(cancellationToken);
            return PoCjOperationResult<PoCjDocument>.Fail(
                "This certificate was modified by another user. Reload and try again.",
                PoCjErrorKind.Concurrency);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            await tx.RollbackAsync(cancellationToken);
            return PoCjOperationResult<PoCjDocument>.Fail(
                $"Certificate '{cjNo}' (Release {request.RelNo}) or one of its item lines already exists.",
                PoCjErrorKind.DuplicateKey);
        }
        catch (SqlException ex) when (ex.Number == 1205)
        {
            _logger.LogWarning(ex, "CJ5 certificate save deadlock. CjNo={CjNo} RelNo={RelNo}", cjNo, request.RelNo);
            await tx.RollbackAsync(cancellationToken);
            return PoCjOperationResult<PoCjDocument>.Fail(
                "The certificate could not be saved due to a concurrent update. Try again.",
                PoCjErrorKind.Concurrency);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CJ5 certificate save failed. CjNo={CjNo} RelNo={RelNo}", cjNo, request.RelNo);
            await tx.RollbackAsync(cancellationToken);
            return PoCjOperationResult<PoCjDocument>.Fail("Unable to save the CJ5 / Schedule C certificate.", PoCjErrorKind.Unexpected);
        }

        return await GetAsync(cjNo, request.RelNo, cancellationToken);
    }

    public async Task<PoCjOperationResult<bool>> SetActiveAsync(
        IReadOnlyList<PoCjKeyToken> items,
        bool isActive,
        CancellationToken cancellationToken = default)
    {
        var writeScope = _tenant.TryWriteScope();
        if (writeScope is null)
        {
            return PoCjOperationResult<bool>.Fail("Invalid company, branch, or location context.");
        }

        if (!await _accessRights.CanAsync(MenuCodes.PurchaseCj, PermissionCodes.Edit, cancellationToken))
        {
            return PoCjOperationResult<bool>.Fail("Not authorized.", PoCjErrorKind.Authorization);
        }

        var tokens = NormalizeTokens(items);
        if (tokens.Count == 0)
        {
            return PoCjOperationResult<bool>.Fail("No certificates selected.", PoCjErrorKind.Validation);
        }

        var now = _dates.Now;
        var userId = Truncate(writeScope.UserId, 20);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            var locked = await _poOrderRepo.LockCjHeadersAsync(
                db,
                writeScope.CompanyCode,
                writeScope.BranchCode,
                tokens.Select(t => (t.CjNo, t.RelNo)),
                cancellationToken);
            var byKey = locked.ToDictionary(x => $"{x.CjNo}|{x.RelNo}", StringComparer.OrdinalIgnoreCase);

            foreach (var token in tokens)
            {
                if (!byKey.TryGetValue($"{token.CjNo}|{token.RelNo}", out var entity)
                    || !RowVersionsEqual(entity.RowVersion, token.RowVersion))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return PoCjOperationResult<bool>.Fail(
                        "One or more certificates changed. Refresh and try again.",
                        PoCjErrorKind.Concurrency);
                }

                db.Entry(entity).Property(x => x.RowVersion).OriginalValue = token.RowVersion;
                entity.IsActive = isActive;
                entity.ModifiedDate = now;
                entity.ModifiedBy = userId;
                TouchRowVersion(db, entity);
            }

            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return PoCjOperationResult<bool>.Ok(true);
        }
        catch (DbUpdateConcurrencyException)
        {
            await tx.RollbackAsync(cancellationToken);
            return PoCjOperationResult<bool>.Fail(
                "One or more certificates changed. Refresh and try again.",
                PoCjErrorKind.Concurrency);
        }
    }

    public async Task<DeleteCheckResult> CanDeleteAsync(
        IReadOnlyList<(string CjNo, int RelNo)> keys,
        CancellationToken cancellationToken = default)
    {
        var scope = _tenant.TryBranchScope();
        if (scope is null)
        {
            return DeleteCheckResult.Blocked("Invalid company or branch context.", []);
        }

        if (!await _accessRights.CanAsync(MenuCodes.PurchaseCj, PermissionCodes.Delete, cancellationToken))
        {
            return DeleteCheckResult.Blocked("Not authorized.", []);
        }

        var normalized = (keys ?? [])
            .Select(k => (CjNo: PoCjRules.NormalizeCjNo(k.CjNo), k.RelNo))
            .Where(k => k.CjNo.Length > 0 && k.RelNo > 0)
            .Distinct()
            .ToList();
        if (normalized.Count == 0)
        {
            return DeleteCheckResult.Blocked("No certificates selected.", []);
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var hits = new List<IvMasterReferenceHit>();
        foreach (var key in normalized)
        {
            var count = await db.PoOrderDetails.AsNoTracking()
                .CountAsync(
                    d => d.CompanyCode == scope.CompanyCode
                        && d.BranchCode == scope.BranchCode
                        && d.CjNo == key.CjNo
                        && d.CjRelNo == key.RelNo,
                    cancellationToken);
            if (count > 0)
            {
                hits.Add(new IvMasterReferenceHit
                {
                    ReferenceType = "Purchase Order Line",
                    Count = count,
                    Detail = $"{key.CjNo} (R{key.RelNo}) is referenced by {count} PO line(s). Deactivate instead."
                });
            }
        }

        if (hits.Count > 0)
        {
            return DeleteCheckResult.Blocked(
                "Cannot delete certificate(s) referenced by Purchase Orders. Deactivate them instead to preserve customs audit history.",
                hits);
        }

        return DeleteCheckResult.Ok();
    }

    public async Task<PoCjOperationResult<bool>> DeleteAsync(
        IReadOnlyList<PoCjKeyToken> items,
        CancellationToken cancellationToken = default)
    {
        var writeScope = _tenant.TryWriteScope();
        if (writeScope is null)
        {
            return PoCjOperationResult<bool>.Fail("Invalid company, branch, or location context.");
        }

        if (!await _accessRights.CanAsync(MenuCodes.PurchaseCj, PermissionCodes.Delete, cancellationToken))
        {
            return PoCjOperationResult<bool>.Fail("Not authorized.", PoCjErrorKind.Authorization);
        }

        var tokens = NormalizeTokens(items);
        if (tokens.Count == 0)
        {
            return PoCjOperationResult<bool>.Fail("No certificates selected.", PoCjErrorKind.Validation);
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            var locked = await _poOrderRepo.LockCjHeadersAsync(
                db,
                writeScope.CompanyCode,
                writeScope.BranchCode,
                tokens.Select(t => (t.CjNo, t.RelNo)),
                cancellationToken);
            await _poOrderRepo.LockCjDetailsByHeaderAsync(
                db,
                writeScope.CompanyCode,
                writeScope.BranchCode,
                tokens.Select(t => (t.CjNo, t.RelNo)),
                cancellationToken);

            var byKey = locked.ToDictionary(x => $"{x.CjNo}|{x.RelNo}", StringComparer.OrdinalIgnoreCase);

            foreach (var token in tokens)
            {
                if (!byKey.TryGetValue($"{token.CjNo}|{token.RelNo}", out var entity))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return PoCjOperationResult<bool>.Fail("Certificate was not found.", PoCjErrorKind.NotFound);
                }

                if (!RowVersionsEqual(entity.RowVersion, token.RowVersion))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return PoCjOperationResult<bool>.Fail(
                        "One or more certificates changed. Refresh and try again.",
                        PoCjErrorKind.Concurrency);
                }

                var inUse = await db.PoOrderDetails.AsNoTracking().AnyAsync(
                    d => d.CompanyCode == writeScope.CompanyCode
                        && d.BranchCode == writeScope.BranchCode
                        && d.CjNo == token.CjNo
                        && d.CjRelNo == token.RelNo,
                    cancellationToken);
                if (inUse)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return PoCjOperationResult<bool>.Fail(
                        $"Certificate '{token.CjNo}' (Release {token.RelNo}) is referenced by Purchase Orders and cannot be deleted. Deactivate it instead.",
                        PoCjErrorKind.InUse);
                }

                db.Entry(entity).Property(x => x.RowVersion).OriginalValue = token.RowVersion;
                db.PoCjs.Remove(entity);
            }

            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return PoCjOperationResult<bool>.Ok(true);
        }
        catch (DbUpdateConcurrencyException)
        {
            await tx.RollbackAsync(cancellationToken);
            return PoCjOperationResult<bool>.Fail(
                "One or more certificates changed. Refresh and try again.",
                PoCjErrorKind.Concurrency);
        }
    }

    public async Task<PoCjOperationResult<byte[]>> ExportMasterExcelAsync(
        PoCjSearchArgs args,
        CancellationToken cancellationToken = default)
    {
        var scope = _tenant.TryBranchScope();
        if (scope is null)
        {
            return PoCjOperationResult<byte[]>.Fail("Invalid company or branch context.");
        }

        if (!await _accessRights.CanAsync(MenuCodes.PurchaseCj, PermissionCodes.Export, cancellationToken))
        {
            return PoCjOperationResult<byte[]>.Fail("Not authorized.", PoCjErrorKind.Authorization);
        }

        args ??= new PoCjSearchArgs();
        var today = _dates.Today.Date;

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var headers = await LoadFilteredHeadersAsync(db, scope.CompanyCode, scope.BranchCode, args, today, cancellationToken);
        var sorted = ApplySort(headers, args.SortField, args.SortDescending).Take(MaxExportRows).ToList();

        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("CJ5 Certificates");
        string[] cols =
        [
            "Certificate / CJ No.", "Release", "Schedule", "Valid From", "Valid To",
            "Items", "Approved Qty", "Consumed Qty", "Remaining Qty", "Usage %",
            "Status", "Active", "Remark", "Created By", "Created Date"
        ];

        for (var c = 0; c < cols.Length; c++)
        {
            var cell = ws.Cell(1, c + 1);
            cell.Value = cols[c];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1e293b");
            cell.Style.Font.FontColor = XLColor.White;
        }

        for (var r = 0; r < sorted.Count; r++)
        {
            var row = sorted[r];
            var lineIdx = r + 2;
            ws.Cell(lineIdx, 1).Value = row.CjNo;
            ws.Cell(lineIdx, 2).Value = row.RelNo;
            ws.Cell(lineIdx, 3).Value = row.ScheduleCode;
            if (row.CjDtFrom.HasValue)
            {
                ws.Cell(lineIdx, 4).Value = row.CjDtFrom.Value;
                ws.Cell(lineIdx, 4).Style.DateFormat.Format = "dd/MM/yyyy";
            }

            if (row.CjDtTo.HasValue)
            {
                ws.Cell(lineIdx, 5).Value = row.CjDtTo.Value;
                ws.Cell(lineIdx, 5).Style.DateFormat.Format = "dd/MM/yyyy";
            }

            ws.Cell(lineIdx, 6).Value = row.ItemCount;
            ws.Cell(lineIdx, 7).Value = row.CjOrderQty;
            ws.Cell(lineIdx, 7).Style.NumberFormat.Format = "#,##0.0000";
            ws.Cell(lineIdx, 8).Value = row.CjConsumedQty;
            ws.Cell(lineIdx, 8).Style.NumberFormat.Format = "#,##0.0000";
            ws.Cell(lineIdx, 9).Value = row.CjBalQty;
            ws.Cell(lineIdx, 9).Style.NumberFormat.Format = "#,##0.0000";
            ws.Cell(lineIdx, 10).Value = row.UsagePct;
            ws.Cell(lineIdx, 10).Style.NumberFormat.Format = "0.0";
            ws.Cell(lineIdx, 11).Value = row.ExpiryState;
            ws.Cell(lineIdx, 12).Value = row.IsActive ? "Yes" : "No";
            ws.Cell(lineIdx, 13).Value = row.Remark ?? string.Empty;
            ws.Cell(lineIdx, 14).Value = row.CreatedBy ?? string.Empty;
            if (row.CreatedDate.HasValue)
            {
                ws.Cell(lineIdx, 15).Value = row.CreatedDate.Value;
                ws.Cell(lineIdx, 15).Style.DateFormat.Format = "dd/MM/yyyy HH:mm";
            }
        }

        ws.Columns().AdjustToContents();
        using var stream = new MemoryStream();
        wb.SaveAs(stream);
        return PoCjOperationResult<byte[]>.Ok(stream.ToArray());
    }

    public async Task<PoCjOperationResult<PoCjPoLineEligibility>> GetEligibleForPoLineAsync(
        string iCode,
        string? vendCode,
        DateTime poDate,
        (string PoNo, short PoRelNo)? excludePo = null,
        string? currentCjNo = null,
        int? currentCjRelNo = null,
        CancellationToken cancellationToken = default)
    {
        var scope = _tenant.TryBranchScope();
        if (scope is null)
        {
            return PoCjOperationResult<PoCjPoLineEligibility>.Fail("Invalid company or branch context.");
        }

        var canRead = await _accessRights.CanAsync(MenuCodes.PurchaseOrder, PermissionCodes.Access, cancellationToken)
            || await _accessRights.CanAsync(MenuCodes.PurchaseCj, PermissionCodes.Access, cancellationToken);
        if (!canRead)
        {
            return PoCjOperationResult<PoCjPoLineEligibility>.Fail("Not authorized.", PoCjErrorKind.Authorization);
        }

        var code = (iCode ?? string.Empty).Trim();
        if (code.Length == 0)
        {
            return PoCjOperationResult<PoCjPoLineEligibility>.Ok(new PoCjPoLineEligibility
            {
                IsApplicable = false,
                RequiresCj5 = false
            });
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var stock = await db.IvStockMasters.AsNoTracking()
            .FirstOrDefaultAsync(x => x.CompanyCode == scope.CompanyCode && x.ICode == code, cancellationToken);
        if (stock is null || !stock.StockControl || PoOrderCalc.IsServiceIType(stock.IType))
        {
            return PoCjOperationResult<PoCjPoLineEligibility>.Ok(new PoCjPoLineEligibility
            {
                IsApplicable = false,
                RequiresCj5 = false
            });
        }

        bool? vendorCjOverride = null;
        var vendor = (vendCode ?? string.Empty).Trim();
        if (vendor.Length > 0)
        {
            var vendorRows = await db.PoVendorByItems.AsNoTracking()
                .Where(x => x.CompanyCode == scope.CompanyCode && x.ICode == code && x.Vendor == vendor)
                .ToListAsync(cancellationToken);
            vendorCjOverride = vendorRows
                .Where(x => !PoPrCalc.IsInactiveVendorItemStatus(x.Status))
                .OrderByDescending(x => string.Equals(x.BranchCode, scope.BranchCode, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(x => x.ModifiedDate)
                .ThenByDescending(x => x.Id)
                .Select(x => x.CjItem)
                .FirstOrDefault(x => x.HasValue);
        }

        var requiresCj5 = PoCjRules.ResolveRequiresCj5(
            stock.CjItem,
            vendorCjOverride,
            isStockLine: true,
            isServiceLine: false,
            isOneTime: false);

        var zeroTaxCode = await ResolveDefaultZeroTaxGroupAsync(db, scope.CompanyCode, stock.PurchaseTaxGroup, cancellationToken);
        var effectiveDate = poDate.Date;
        var normalizedCurrentNo = PoCjRules.NormalizeCjNo(currentCjNo);
        var normalizedCurrentRel = currentCjRelNo is > 0 ? currentCjRelNo.Value : 1;

        var matchingDetails = await (
            from d in db.PoCjDetails.AsNoTracking()
            join h in db.PoCjs.AsNoTracking()
                on new { d.CompanyCode, d.BranchCode, d.CjNo, d.RelNo }
                equals new { h.CompanyCode, h.BranchCode, h.CjNo, h.RelNo }
            where d.CompanyCode == scope.CompanyCode
                && d.BranchCode == scope.BranchCode
                && d.ICode == code
            select new
            {
                h.CjNo,
                h.RelNo,
                h.ScheduleCode,
                h.CjDtFrom,
                h.CjDtTo,
                h.IsActive,
                d.ApprovedUom,
                d.HsCode,
                d.CjdOrderQty
            })
            .ToListAsync(cancellationToken);

        var certNumbers = matchingDetails.Select(x => x.CjNo).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var poLines = certNumbers.Count == 0
            ? []
            : await db.PoOrderDetails.AsNoTracking()
                .Where(d => d.CompanyCode == scope.CompanyCode
                    && d.BranchCode == scope.BranchCode
                    && d.ICode == code
                    && d.CjNo != null
                    && certNumbers.Contains(d.CjNo)
                    && d.Order.Status != PoOrderStatuses.Cancelled)
                .Select(d => new
                {
                    d.PoNo,
                    d.PoRelNo,
                    d.CjNo,
                    d.CjRelNo,
                    d.PoQty,
                    d.RecvQty,
                    d.ReturnQty,
                    d.PackSz,
                    d.Order.Status
                })
                .ToListAsync(cancellationToken);

        var consumedByCert = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in poLines)
        {
            if (excludePo.HasValue
                && string.Equals(p.PoNo, excludePo.Value.PoNo, StringComparison.OrdinalIgnoreCase)
                && p.PoRelNo == excludePo.Value.PoRelNo)
            {
                continue;
            }

            var key = PoCjRules.FormatCompositeKey(p.CjNo, p.CjRelNo);
            var consumed = PoCjRules.ComputeLineConsumedStdQty(p.Status, p.PoQty, p.RecvQty, p.ReturnQty, p.PackSz);
            consumedByCert[key] = PoOrderCalc.RoundQty(consumedByCert.GetValueOrDefault(key) + consumed);
        }

        var options = new List<PoCjForPoOption>();
        foreach (var item in matchingDetails
            .OrderBy(x => x.CjDtTo ?? DateTime.MaxValue)
            .ThenBy(x => x.CjNo, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.RelNo))
        {
            var key = PoCjRules.FormatCompositeKey(item.CjNo, item.RelNo);
            var consumed = consumedByCert.GetValueOrDefault(key);
            var available = PoOrderCalc.RoundQty(item.CjdOrderQty - consumed);
            var inWindow = item.IsActive
                && (!item.CjDtFrom.HasValue || item.CjDtFrom.Value.Date <= effectiveDate)
                && (!item.CjDtTo.HasValue || item.CjDtTo.Value.Date >= effectiveDate);
            var isCurrent = normalizedCurrentNo.Length > 0
                && string.Equals(item.CjNo, normalizedCurrentNo, StringComparison.OrdinalIgnoreCase)
                && item.RelNo == normalizedCurrentRel;

            if (inWindow && (available > 0m || isCurrent))
            {
                options.Add(new PoCjForPoOption
                {
                    CjNo = item.CjNo,
                    RelNo = item.RelNo,
                    ScheduleCode = PoCjScheduleCodes.TryNormalize(item.ScheduleCode, out var sc) ? sc : PoCjScheduleCodes.C1,
                    CjDtFrom = item.CjDtFrom,
                    CjDtTo = item.CjDtTo,
                    ApprovedUom = item.ApprovedUom ?? stock.StdUom,
                    HsCode = item.HsCode ?? stock.HsCode,
                    ApprovedStdQty = item.CjdOrderQty,
                    ConsumedByOthersStdQty = consumed,
                    AvailableStdQty = available,
                    IsHistorical = false
                });
            }
            else if (isCurrent)
            {
                options.Add(new PoCjForPoOption
                {
                    CjNo = item.CjNo,
                    RelNo = item.RelNo,
                    ScheduleCode = PoCjScheduleCodes.TryNormalize(item.ScheduleCode, out var sc) ? sc : PoCjScheduleCodes.C1,
                    CjDtFrom = item.CjDtFrom,
                    CjDtTo = item.CjDtTo,
                    ApprovedUom = item.ApprovedUom ?? stock.StdUom,
                    HsCode = item.HsCode ?? stock.HsCode,
                    ApprovedStdQty = item.CjdOrderQty,
                    ConsumedByOthersStdQty = consumed,
                    AvailableStdQty = available,
                    IsHistorical = true
                });
            }
        }

        if (normalizedCurrentNo.Length > 0
            && !options.Any(x => string.Equals(x.CjNo, normalizedCurrentNo, StringComparison.OrdinalIgnoreCase) && x.RelNo == normalizedCurrentRel))
        {
            options.Add(new PoCjForPoOption
            {
                CjNo = normalizedCurrentNo,
                RelNo = normalizedCurrentRel,
                ScheduleCode = PoCjScheduleCodes.LegacyCj5,
                ApprovedUom = stock.StdUom,
                HsCode = stock.HsCode,
                IsHistorical = true
            });
        }

        var fefo = options.FirstOrDefault(x => !x.IsHistorical && x.AvailableStdQty > 0m);
        return PoCjOperationResult<PoCjPoLineEligibility>.Ok(new PoCjPoLineEligibility
        {
            IsApplicable = true,
            RequiresCj5 = requiresCj5,
            StdUom = stock.StdUom,
            HsCode = stock.HsCode,
            DefaultZeroTaxGroupCode = zeroTaxCode,
            AutoSelectedCjNo = requiresCj5 ? fefo?.CjNo : null,
            AutoSelectedRelNo = requiresCj5 ? fefo?.RelNo : null,
            Certificates = options
        });
    }

    private static async Task<string?> ResolveDefaultZeroTaxGroupAsync(
        AppDbContext db,
        string companyCode,
        string? itemPurchaseTaxGroup,
        CancellationToken cancellationToken)
    {
        var zeroGroups = await db.SaTaxGroups.AsNoTracking()
            .Where(x => x.CompanyCode == companyCode && x.Percentage == 0m)
            .Select(x => new { x.TaxGrCode, x.TaxGrDesc })
            .ToListAsync(cancellationToken);
        if (zeroGroups.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(itemPurchaseTaxGroup))
        {
            var match = zeroGroups.FirstOrDefault(x =>
                string.Equals(x.TaxGrCode, itemPurchaseTaxGroup.Trim(), StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return match.TaxGrCode;
            }
        }

        var exemptRanked = zeroGroups
            .OrderByDescending(x =>
                ContainsToken(x.TaxGrCode, "EXEMPT", "CJ", "SST0", "EX")
                || ContainsToken(x.TaxGrDesc, "EXEMPT", "CJ5", "SCHEDULE C", "BEBAS"))
            .ThenBy(x => x.TaxGrCode, StringComparer.OrdinalIgnoreCase)
            .First();

        return exemptRanked.TaxGrCode;
    }

    private static bool ContainsToken(string? value, params string[] tokens)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return tokens.Any(t => value.Contains(t, StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<List<PoCjListRow>> LoadFilteredHeadersAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        PoCjSearchArgs args,
        DateTime today,
        CancellationToken cancellationToken)
    {
        var query = db.PoCjs.AsNoTracking()
            .Where(x => x.CompanyCode == companyCode && x.BranchCode == branchCode);

        if (!string.IsNullOrWhiteSpace(args.ScheduleCode))
        {
            var sc = args.ScheduleCode.Trim().ToUpperInvariant();
            query = query.Where(x => x.ScheduleCode == sc);
        }

        if (!string.IsNullOrWhiteSpace(args.SearchText))
        {
            var term = args.SearchText.Trim();
            query = query.Where(x =>
                x.CjNo.Contains(term)
                || (x.Remark != null && x.Remark.Contains(term))
                || x.Details.Any(d =>
                    (d.ICode != null && d.ICode.Contains(term))
                    || (d.IDesc != null && d.IDesc.Contains(term))
                    || (d.HsCode != null && d.HsCode.Contains(term))));
        }

        var projected = await query
            .Select(x => new
            {
                x.CjNo,
                x.RelNo,
                x.ScheduleCode,
                x.CjDtFrom,
                x.CjDtTo,
                x.CjOrderQty,
                x.CjBalQty,
                ItemCount = x.Details.Count,
                x.IsActive,
                x.Remark,
                x.RowVersion,
                x.CreatedDate,
                x.CreatedBy,
                x.ModifiedDate,
                x.ModifiedBy
            })
            .ToListAsync(cancellationToken);

        var statusFilter = string.IsNullOrWhiteSpace(args.StatusFilter)
            ? null
            : args.StatusFilter.Trim().ToUpperInvariant();

        var list = new List<PoCjListRow>(projected.Count);
        foreach (var h in projected)
        {
            var consumed = Math.Max(0m, PoOrderCalc.RoundQty(h.CjOrderQty - h.CjBalQty));
            var state = PoCjRules.EvaluateExpiryState(h.IsActive, h.CjDtFrom, h.CjDtTo, h.CjOrderQty, h.CjBalQty, today);

            if (statusFilter is not null && statusFilter != "ALL")
            {
                var matches = statusFilter switch
                {
                    "ACTIVE" => h.IsActive && state != PoCjExpiryStates.Expired,
                    "EXPIRING" => state == PoCjExpiryStates.Expiring,
                    "LOW_QUOTA" => state is PoCjExpiryStates.LowQuota or PoCjExpiryStates.Depleted,
                    "EXPIRED" => state == PoCjExpiryStates.Expired,
                    "INACTIVE" => !h.IsActive,
                    _ => string.Equals(state, statusFilter, StringComparison.OrdinalIgnoreCase)
                };
                if (!matches)
                {
                    continue;
                }
            }

            list.Add(new PoCjListRow
            {
                CjNo = h.CjNo,
                RelNo = h.RelNo,
                ScheduleCode = PoCjScheduleCodes.TryNormalize(h.ScheduleCode, out var sc) ? sc : PoCjScheduleCodes.C1,
                CjDtFrom = h.CjDtFrom,
                CjDtTo = h.CjDtTo,
                CjOrderQty = h.CjOrderQty,
                CjConsumedQty = consumed,
                CjBalQty = h.CjBalQty,
                UsagePct = PoCjRules.ComputeUsagePercent(h.CjOrderQty, consumed),
                ItemCount = h.ItemCount,
                IsActive = h.IsActive,
                ExpiryState = state,
                Remark = h.Remark,
                RowVersion = h.RowVersion ?? [],
                CreatedDate = h.CreatedDate,
                CreatedBy = h.CreatedBy,
                ModifiedDate = h.ModifiedDate,
                ModifiedBy = h.ModifiedBy
            });
        }

        return list;
    }

    private static IEnumerable<PoCjListRow> ApplySort(
        IEnumerable<PoCjListRow> rows,
        string? sortField,
        bool desc)
    {
        return (sortField?.Trim(), desc) switch
        {
            (nameof(PoCjListRow.CjNo), true) => rows.OrderByDescending(x => x.CjNo, StringComparer.OrdinalIgnoreCase).ThenByDescending(x => x.RelNo),
            (nameof(PoCjListRow.CjNo), false) => rows.OrderBy(x => x.CjNo, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.RelNo),
            (nameof(PoCjListRow.CjDtFrom), true) => rows.OrderByDescending(x => x.CjDtFrom).ThenBy(x => x.CjNo),
            (nameof(PoCjListRow.CjDtFrom), false) => rows.OrderBy(x => x.CjDtFrom).ThenBy(x => x.CjNo),
            (nameof(PoCjListRow.CjOrderQty), true) => rows.OrderByDescending(x => x.CjOrderQty),
            (nameof(PoCjListRow.CjOrderQty), false) => rows.OrderBy(x => x.CjOrderQty),
            (nameof(PoCjListRow.CjBalQty), true) => rows.OrderByDescending(x => x.CjBalQty),
            (nameof(PoCjListRow.CjBalQty), false) => rows.OrderBy(x => x.CjBalQty),
            (nameof(PoCjListRow.UsagePct), true) => rows.OrderByDescending(x => x.UsagePct),
            (nameof(PoCjListRow.UsagePct), false) => rows.OrderBy(x => x.UsagePct),
            (_, true) => rows.OrderByDescending(x => x.CjDtTo ?? DateTime.MaxValue).ThenByDescending(x => x.CjNo),
            (_, false) => rows.OrderBy(x => x.CjDtTo ?? DateTime.MaxValue).ThenBy(x => x.CjNo)
        };
    }

    private static List<PoCjKeyToken> NormalizeTokens(IReadOnlyList<PoCjKeyToken>? items)
    {
        if (items is null || items.Count == 0)
        {
            return [];
        }

        return items
            .Where(x => x is not null && !string.IsNullOrWhiteSpace(x.CjNo) && x.RelNo > 0 && x.RowVersion is { Length: > 0 })
            .Select(x => new PoCjKeyToken
            {
                CjNo = PoCjRules.NormalizeCjNo(x.CjNo),
                RelNo = x.RelNo,
                RowVersion = x.RowVersion
            })
            .GroupBy(x => $"{x.CjNo}|{x.RelNo}", StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
    }

    private static void TouchRowVersion(AppDbContext db, PoCj header)
    {
        if (!db.Database.IsSqlServer())
        {
            header.RowVersion = Guid.NewGuid().ToByteArray();
        }
    }

    private static bool RowVersionsEqual(byte[]? left, byte[]? right) =>
        left is not null && right is not null && left.SequenceEqual(right);

    private static string Truncate(string? value, int maxLength)
    {
        var text = (value ?? string.Empty).Trim();
        return text.Length <= maxLength ? text : text[..maxLength];
    }

    private static string? TruncateOptional(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var text = value.Trim();
        return text.Length <= maxLength ? text : text[..maxLength];
    }

    private static bool IsUniqueViolation(DbUpdateException ex)
    {
        if (ex.InnerException is SqlException { Number: var number })
        {
            return number is 2601 or 2627;
        }

        var text = ex.InnerException?.Message ?? ex.Message;
        return text.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase);
    }
}
