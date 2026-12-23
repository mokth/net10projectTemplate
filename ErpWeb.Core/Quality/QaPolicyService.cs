using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Quality;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Quality;

public sealed class QaPolicyService : IQaPolicyService
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IInventoryTenantContext _tenant;
    private readonly IAccessRightService _accessRights;

    public QaPolicyService(
        IDbContextFactory<AppDbContext> dbFactory,
        IInventoryTenantContext tenant,
        IAccessRightService accessRights)
    {
        _dbFactory = dbFactory;
        _tenant = tenant;
        _accessRights = accessRights;
    }

    public async Task<QaResult> GetAsync(CancellationToken cancellationToken = default)
    {
        var scope = _tenant.TryCompanyScope();
        if (scope is null)
        {
            return QaResult.Fail("Not authorized.");
        }

        if (!await _accessRights.CanAsync(MenuCodes.QualitySettings, PermissionCodes.Access, cancellationToken)
            && !await _accessRights.CanAsync(MenuCodes.QualityWorkbench, PermissionCodes.Access, cancellationToken))
        {
            return QaResult.Fail("Not authorized.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var ready = await QaSchemaReadiness.EvaluateAsync(db, cancellationToken);
        if (ready.ShouldSkipAllQaQueries)
        {
            return QaResult.OkPolicy(DefaultPolicy(), QaReadinessMessages.NotInstalled);
        }

        if (ready.ProbeFailed || !ready.CanQueryPolicy)
        {
            return QaResult.Fail(ready.UserMessage ?? QaReadinessMessages.Incomplete);
        }

        var policy = await LoadPublishedAsync(db, scope.CompanyCode, cancellationToken);
        return QaResult.OkPolicy(policy is null ? DefaultPolicy() : Map(policy));
    }

    public async Task<QaResult> GetEffectivePolicyAsync(CancellationToken cancellationToken = default)
    {
        var scope = _tenant.TryCompanyScope();
        if (scope is null)
        {
            return QaResult.Fail("Not authorized.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var ready = await QaSchemaReadiness.EvaluateAsync(db, cancellationToken);
        if (ready.ShouldSkipAllQaQueries)
        {
            return QaResult.OkPolicy(DefaultPolicy(), QaReadinessMessages.NotInstalled);
        }

        if (ready.ProbeFailed || !ready.CanQueryPolicy)
        {
            return QaResult.Fail(ready.UserMessage ?? QaReadinessMessages.Incomplete);
        }

        var policy = await LoadPublishedAsync(db, scope.CompanyCode, cancellationToken);
        var dto = policy is null ? DefaultPolicy() : MapReadOnly(policy);
        return QaResult.OkPolicy(dto);
    }

    public async Task<QaResult> SaveAsync(QaPolicySaveCommand command, CancellationToken cancellationToken = default)
    {
        var scope = _tenant.TryWriteScope() ?? _tenant.TryCompanyScope();
        if (scope is null)
        {
            return QaResult.Fail("Not authorized.");
        }

        if (!await _accessRights.CanAsync(MenuCodes.QualitySettings, PermissionCodes.Edit, cancellationToken))
        {
            return QaResult.Fail("Not authorized.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var ready = await QaSchemaReadiness.EvaluateAsync(db, cancellationToken);
        if (ready.ShouldSkipAllQaQueries)
        {
            return QaResult.Fail(QaReadinessMessages.NotInstalled);
        }

        if (ready.ProbeFailed || !ready.CanQueryPolicy)
        {
            return QaResult.Fail(ready.UserMessage ?? QaReadinessMessages.Incomplete);
        }

        var published = await LoadPublishedAsync(db, scope.CompanyCode, cancellationToken);
        var (incoming, finalFg, logical, physical, nonGood) = ResolveTargetFlags(command);
        var anyEnabled = incoming || finalFg || logical || physical || nonGood;

        if (anyEnabled && !IsPostingSchemaReady(ready, incoming, finalFg, logical, physical, nonGood))
        {
            return QaResult.Fail(ready.UserMessage ?? QaReadinessMessages.Incomplete);
        }

        var blockedGates = await GetBlockedTurnOffGatesAsync(
            db,
            scope.CompanyCode,
            published,
            incoming,
            finalFg,
            logical,
            physical,
            nonGood,
            ready,
            cancellationToken);
        if (blockedGates.Count > 0)
        {
            var isPerGateCommand = command.IncomingInspectionEnabled.HasValue
                || command.FinalFgInspectionEnabled.HasValue
                || command.LogicalHoldEnabled.HasValue
                || command.PhysicalHoldEnabled.HasValue
                || command.NonGoodEnabled.HasValue;
            var message = isPerGateCommand
                ? $"Cannot turn off {string.Join(", ", blockedGates)}: {QaReadinessMessages.CannotTurnOffWithObligations}"
                : QaReadinessMessages.CannotTurnOffWithObligations;
            return QaResult.Fail(message);
        }

        if (published is null)
        {
            published = new QaPolicy
            {
                CompanyCode = scope.CompanyCode,
                Version = 1,
                IsPublished = true,
                CreatedDate = DateTime.UtcNow,
                CreatedBy = TruncateUser(scope.UserId)
            };
            db.QaPolicies.Add(published);
        }
        else if (published.RowVersion is { Length: > 0 }
                 && (command.RowVersion is not { Length: > 0 }
                     || !published.RowVersion.SequenceEqual(command.RowVersion)))
        {
            return QaResult.Fail(QaCaseMessages.PolicyChangedReload);
        }

        published.IncomingInspectionEnabled = incoming;
        published.FinalFgInspectionEnabled = finalFg;
        published.LogicalHoldEnabled = logical;
        published.PhysicalHoldEnabled = physical;
        published.NonGoodEnabled = nonGood;
        published.Enabled = anyEnabled;
        published.InspectorApproverSeparation = command.InspectorApproverSeparation;
        published.IsPublished = true;
        published.ModifiedDate = DateTime.UtcNow;
        published.ModifiedBy = TruncateUser(scope.UserId);

        await db.SaveChangesAsync(cancellationToken);
        return QaResult.OkPolicy(Map(published));
    }

    internal static async Task<QaPolicy?> LoadPublishedAsync(
        AppDbContext db,
        string companyCode,
        CancellationToken cancellationToken)
    {
        var ready = await QaSchemaReadiness.EvaluateAsync(db, cancellationToken);
        if (ready.ShouldSkipAllQaQueries)
        {
            return null;
        }

        if (ready.ProbeFailed || !ready.CanQueryPolicy)
        {
            throw new InvalidOperationException(ready.UserMessage ?? QaReadinessMessages.Incomplete);
        }

        return await db.QaPolicies
            .Where(x => x.CompanyCode == companyCode && x.IsPublished)
            .OrderByDescending(x => x.Version)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public static QaPolicyDto DefaultPolicy() => new()
    {
        Version = 0,
        Enabled = false,
        IncomingInspectionEnabled = false,
        FinalFgInspectionEnabled = false,
        LogicalHoldEnabled = false,
        PhysicalHoldEnabled = false,
        NonGoodEnabled = false,
        InspectorApproverSeparation = false,
        IsPublished = false
    };

    internal static QaPolicyDto Map(QaPolicy policy) => new()
    {
        Version = policy.Version,
        Enabled = policy.IncomingInspectionEnabled
            || policy.FinalFgInspectionEnabled
            || policy.LogicalHoldEnabled
            || policy.PhysicalHoldEnabled
            || policy.NonGoodEnabled,
        IncomingInspectionEnabled = policy.IncomingInspectionEnabled,
        FinalFgInspectionEnabled = policy.FinalFgInspectionEnabled,
        LogicalHoldEnabled = policy.LogicalHoldEnabled,
        PhysicalHoldEnabled = policy.PhysicalHoldEnabled,
        NonGoodEnabled = policy.NonGoodEnabled,
        InspectorApproverSeparation = policy.InspectorApproverSeparation,
        IsPublished = policy.IsPublished,
        RowVersion = policy.RowVersion
    };

    internal static QaPolicyDto MapReadOnly(QaPolicy policy) => new()
    {
        Version = policy.Version,
        Enabled = policy.IncomingInspectionEnabled
            || policy.FinalFgInspectionEnabled
            || policy.LogicalHoldEnabled
            || policy.PhysicalHoldEnabled
            || policy.NonGoodEnabled,
        IncomingInspectionEnabled = policy.IncomingInspectionEnabled,
        FinalFgInspectionEnabled = policy.FinalFgInspectionEnabled,
        LogicalHoldEnabled = policy.LogicalHoldEnabled,
        PhysicalHoldEnabled = policy.PhysicalHoldEnabled,
        NonGoodEnabled = policy.NonGoodEnabled,
        InspectorApproverSeparation = policy.InspectorApproverSeparation,
        IsPublished = policy.IsPublished,
        RowVersion = []
    };

    internal static (bool Incoming, bool FinalFg, bool Logical, bool Physical, bool NonGood) ResolveTargetFlags(
        QaPolicySaveCommand command)
    {
        if (command.IncomingInspectionEnabled.HasValue
            || command.FinalFgInspectionEnabled.HasValue
            || command.LogicalHoldEnabled.HasValue
            || command.PhysicalHoldEnabled.HasValue
            || command.NonGoodEnabled.HasValue)
        {
            return (
                command.IncomingInspectionEnabled ?? false,
                command.FinalFgInspectionEnabled ?? false,
                command.LogicalHoldEnabled ?? false,
                command.PhysicalHoldEnabled ?? false,
                command.NonGoodEnabled ?? false);
        }

        if (command.Enabled)
        {
            return (true, true, true, true, true);
        }

        return (false, false, false, false, false);
    }

    private static bool IsPostingSchemaReady(
        QaSchemaReadinessResult ready,
        bool incoming,
        bool finalFg,
        bool logical,
        bool physical,
        bool nonGood) =>
        ready.CanQueryCaseGraph
        && (!incoming || ready.Incoming.IsReady)
        && (!finalFg || ready.FinalFg.IsReady)
        && (!logical || ready.Logical.IsReady)
        && (!physical || ready.Physical.IsReady)
        && (!nonGood || ready.NonGood.IsReady);

    private static async Task<List<string>> GetBlockedTurnOffGatesAsync(
        AppDbContext db,
        string companyCode,
        QaPolicy? published,
        bool incoming,
        bool finalFg,
        bool logical,
        bool physical,
        bool nonGood,
        QaSchemaReadinessResult ready,
        CancellationToken cancellationToken)
    {
        var blocked = new List<string>();
        if (published is null)
        {
            return blocked;
        }

        if (published.IncomingInspectionEnabled && !incoming
            && ready.Incoming.IsReady
            && await db.QaReceiptAllocations.AnyAsync(
                x => x.CompanyCode == companyCode && x.Status == QaReceiptAllocationStatuses.Posted,
                cancellationToken))
        {
            blocked.Add("Incoming Goods Receipt (GRN)");
        }

        if (published.FinalFgInspectionEnabled && !finalFg
            && ready.FinalFg.IsReady
            && await db.QaFgAllocations.AnyAsync(
                x => x.CompanyCode == companyCode && x.Status == QaReceiptAllocationStatuses.Posted,
                cancellationToken))
        {
            blocked.Add("Finished Good Receipt (FG)");
        }

        if (published.NonGoodEnabled && !nonGood
            && ready.NonGood.IsReady
            && await db.QaNonGoodAllocations.AnyAsync(
                x => x.CompanyCode == companyCode && x.Status == QaReceiptAllocationStatuses.Posted,
                cancellationToken))
        {
            blocked.Add("Daily Production (Non-Good)");
        }

        if (published.LogicalHoldEnabled && !logical
            && ready.Logical.IsReady
            && await db.QaLogicalHolds.AnyAsync(
                x => x.CompanyCode == companyCode && x.Status == QaLogicalHoldStatuses.Active,
                cancellationToken))
        {
            blocked.Add("Production WIP Hold");
        }

        if (published.PhysicalHoldEnabled && !physical
            && ready.Physical.IsReady
            && (await db.QaPhysicalHolds.AnyAsync(
                    x => x.CompanyCode == companyCode && x.Status == QaLogicalHoldStatuses.Active,
                    cancellationToken)
                || await db.QaPhysicalAllocations.AnyAsync(
                    x => x.CompanyCode == companyCode && x.Status == QaReceiptAllocationStatuses.Posted,
                    cancellationToken)))
        {
            blocked.Add("Warehouse & Shipment Hold");
        }

        return blocked;
    }

    private static string TruncateUser(string userId) =>
        userId.Length <= 20 ? userId : userId[..20];
}
