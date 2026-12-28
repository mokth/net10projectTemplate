using System.Data;
using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ErpWeb.Core.Reporting;

public sealed class DynamicReportService : IDynamicReportService
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IDynamicReportAuthorization _authorization;
    private readonly IDynamicReportViewReader _viewReader;
    private readonly IDynamicReportLookupService _lookupService;
    private readonly IDynamicReportTemplateCatalog _templateCatalog;
    private readonly IDynamicReportLayoutValidator _layoutValidator;
    private readonly ILogger<DynamicReportService> _logger;

    public DynamicReportService(
        IDbContextFactory<AppDbContext> dbFactory,
        IDynamicReportAuthorization authorization,
        IDynamicReportViewReader viewReader,
        IDynamicReportLookupService lookupService,
        IDynamicReportTemplateCatalog templateCatalog,
        IDynamicReportLayoutValidator layoutValidator,
        ILogger<DynamicReportService> logger)
    {
        _dbFactory = dbFactory;
        _authorization = authorization;
        _viewReader = viewReader;
        _lookupService = lookupService;
        _templateCatalog = templateCatalog;
        _layoutValidator = layoutValidator;
        _logger = logger;
    }

    public async Task<DynamicReportResult<IReadOnlyList<DynamicReportSummaryDto>>> ListAsync(
        string moduleOrRoute,
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default)
    {
        if (!DynamicReportModules.TryResolve(moduleOrRoute, out var moduleInfo))
        {
            return DynamicReportResult<IReadOnlyList<DynamicReportSummaryDto>>.Fail(
                DynamicReportErrorKind.NotFound,
                "Unknown dynamic report module.");
        }

        var auth = await _authorization.AuthorizeModuleReaderAsync(moduleInfo.Module, requirePrint: false, principal, cancellationToken);
        if (!auth.Succeeded || auth.Actor is null)
        {
            return DynamicReportResult<IReadOnlyList<DynamicReportSummaryDto>>.Fail(
                DynamicReportErrorKind.Forbidden,
                auth.ErrorMessage ?? "Access denied.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var definitions = await db.AdDynamicReports
            .AsNoTracking()
            .Where(r => r.CompanyCode == auth.Actor.CompanyCode
                        && r.Module == moduleInfo.Module
                        && r.IsEnabled)
            .OrderBy(r => r.ReportName)
            .ThenBy(r => r.ReportId)
            .ToListAsync(cancellationToken);

        var visible = new List<DynamicReportSummaryDto>();
        foreach (var def in definitions)
        {
            if (!DynamicReportPolicySerializer.TryParse(def.PolicyJson, requireNonEmptySourceGrants: true, out var policy, out _)
                || policy is null)
            {
                continue;
            }

            var reportAuth = await _authorization.AuthorizeReportAsync(
                moduleInfo.Module, policy, requirePrint: false, principal, cancellationToken);
            if (!reportAuth.Succeeded)
            {
                continue;
            }

            visible.Add(ToSummary(def, moduleInfo));
        }

        _logger.LogInformation(
            "DynamicReport List: ActorUid={ActorUid} Company={CompanyCode} Branch={BranchCode} Module={Module} VisibleCount={Count} Outcome=OK",
            auth.Actor.UserUid, auth.Actor.CompanyCode, auth.Actor.BranchCode, moduleInfo.Module, visible.Count);

        return DynamicReportResult<IReadOnlyList<DynamicReportSummaryDto>>.Ok(visible);
    }

    public async Task<DynamicReportResult<DynamicReportDescribeDto>> DescribeAsync(
        string moduleOrRoute,
        string reportId,
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default)
    {
        var resolved = await LoadAndAuthorizeEnabledReportAsync(
            moduleOrRoute, reportId, requirePrint: false, expectedRowVersion: null, principal, cancellationToken);
        if (!resolved.Succeeded || resolved.Data is null)
        {
            return DynamicReportResult<DynamicReportDescribeDto>.Fail(
                resolved.ErrorKind,
                resolved.ErrorMessage ?? "Report is unavailable.");
        }

        var ctx = resolved.Data;
        var verified = await VerifyPublishedSourceAsync(ctx.Entity, ctx.Policy, cancellationToken);
        if (!verified.Succeeded || verified.Data is null)
        {
            LogOutcome("Describe", ctx.Actor, ctx.Entity.ReportId, verified.ErrorKind.ToString());
            return DynamicReportResult<DynamicReportDescribeDto>.Fail(
                verified.ErrorKind,
                verified.ErrorMessage ?? "Report configuration is stale or unavailable.");
        }

        var canPrint = !string.IsNullOrWhiteSpace(ctx.Entity.ReportFile)
            && await _authorization.CanPrintModuleAsync(ctx.ModuleInfo.Module, principal, cancellationToken);

        LogOutcome("Describe", ctx.Actor, ctx.Entity.ReportId, "OK");

        return DynamicReportResult<DynamicReportDescribeDto>.Ok(new DynamicReportDescribeDto(
            ToSummary(ctx.Entity, ctx.ModuleInfo),
            canPrint,
            ctx.Policy.Sort.Count > 0,
            verified.Data.Descriptors,
            verified.Data.Descriptors));
    }

    public async Task<DynamicReportSuggestionResult> SearchFilterValuesAsync(
        string moduleOrRoute,
        string reportId,
        string rowVersion,
        string columnName,
        string? searchText,
        IReadOnlyList<DynamicReportFilterInput>? otherAppliedFilters = null,
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default)
    {
        var resolved = await LoadAndAuthorizeEnabledReportAsync(
            moduleOrRoute, reportId, requirePrint: false, expectedRowVersion: rowVersion, principal, cancellationToken);
        if (!resolved.Succeeded || resolved.Data is null)
        {
            return new DynamicReportSuggestionResult(false, [], false, resolved.ErrorMessage ?? "Access denied.");
        }

        var ctx = resolved.Data;
        var verified = await VerifyPublishedSourceAsync(ctx.Entity, ctx.Policy, cancellationToken);
        if (!verified.Succeeded || verified.Data is null)
        {
            LogOutcome("Lookup", ctx.Actor, ctx.Entity.ReportId, verified.ErrorKind.ToString());
            return new DynamicReportSuggestionResult(false, [], false, verified.ErrorMessage ?? "Report source is unavailable.");
        }

        var descriptor = verified.Data.Descriptors.FirstOrDefault(
            d => string.Equals(d.ColumnName, columnName?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (descriptor is null)
        {
            return new DynamicReportSuggestionResult(false, [], false, "Unknown filter column.");
        }

        DynamicReportSuggestionResult result;
        if (!string.IsNullOrWhiteSpace(descriptor.LookupKey))
        {
            var authorizedMenu = ctx.Policy.SourceGrants.FirstOrDefault()?.MenuCode ?? ctx.ModuleInfo.ReaderMenuCode;
            result = await _lookupService.SearchLookupAsync(
                descriptor.LookupKey, searchText, authorizedMenu, cancellationToken);
        }
        else if (descriptor.SupportsSuggestions)
        {
            result = await _viewReader.QueryDistinctSuggestionsAsync(
                verified.Data.Metadata,
                ctx.Policy,
                ctx.Actor,
                verified.Data.Descriptors,
                descriptor.ColumnName,
                searchText,
                otherAppliedFilters ?? [],
                cancellationToken);
        }
        else
        {
            return new DynamicReportSuggestionResult(false, [], false, "Lookup suggestions are not supported for this column.");
        }

        // Recheck current authorization, version, and source state before delivery.
        var recheck = await RecheckBeforeDeliveryAsync(ctx, verified.Data.Stamp, requirePrint: false, principal, cancellationToken);
        if (recheck is not null)
        {
            return new DynamicReportSuggestionResult(false, [], false, recheck.Value.Message);
        }

        return result;
    }

    public async Task<DynamicReportResult<DynamicReportGridResult>> RunAsync(
        string moduleOrRoute,
        DynamicReportRunRequest request,
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var payloadError = ValidateRunRequestEnvelope(request);
        if (payloadError is not null)
        {
            return DynamicReportResult<DynamicReportGridResult>.Fail(DynamicReportErrorKind.Validation, payloadError);
        }

        var resolved = await LoadAndAuthorizeEnabledReportAsync(
            moduleOrRoute, request.ReportId, requirePrint: false, expectedRowVersion: request.RowVersion, principal, cancellationToken);
        if (!resolved.Succeeded || resolved.Data is null)
        {
            return DynamicReportResult<DynamicReportGridResult>.Fail(
                resolved.ErrorKind,
                resolved.ErrorMessage ?? "Unable to run report.");
        }

        var ctx = resolved.Data;
        var verified = await VerifyPublishedSourceAsync(ctx.Entity, ctx.Policy, cancellationToken);
        if (!verified.Succeeded || verified.Data is null)
        {
            LogOutcome("Run", ctx.Actor, ctx.Entity.ReportId, verified.ErrorKind.ToString());
            return DynamicReportResult<DynamicReportGridResult>.Fail(
                verified.ErrorKind,
                verified.ErrorMessage ?? "Report configuration is stale or unavailable.");
        }

        var queryResult = await _viewReader.QueryRowsAsync(
            verified.Data.Metadata,
            ctx.Policy,
            ctx.Actor,
            verified.Data.Descriptors,
            request.Filters,
            cancellationToken);

        if (!queryResult.Succeeded || queryResult.Data is null)
        {
            LogOutcome("Run", ctx.Actor, ctx.Entity.ReportId, queryResult.ErrorKind.ToString());
            return DynamicReportResult<DynamicReportGridResult>.Fail(
                queryResult.ErrorKind,
                queryResult.ErrorMessage ?? "Unable to execute report.");
        }

        using var table = queryResult.Data;

        // Recheck live authorization, RowVersion, enabled status, and source stamp before delivery.
        var recheck = await RecheckBeforeDeliveryAsync(ctx, verified.Data.Stamp, requirePrint: false, principal, cancellationToken);
        if (recheck is not null)
        {
            LogOutcome("Run", ctx.Actor, ctx.Entity.ReportId, recheck.Value.Kind.ToString());
            return DynamicReportResult<DynamicReportGridResult>.Fail(recheck.Value.Kind, recheck.Value.Message);
        }

        var rows = new List<IReadOnlyDictionary<string, object?>>(table.Rows.Count);
        foreach (DataRow dataRow in table.Rows)
        {
            var dict = new Dictionary<string, object?>(table.Columns.Count, StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < table.Columns.Count; i++)
            {
                var colName = table.Columns[i].ColumnName;
                var val = dataRow[i];
                dict[colName] = val == DBNull.Value ? null : val;
            }

            rows.Add(dict);
        }

        LogOutcome("Run", ctx.Actor, ctx.Entity.ReportId, $"OK(Rows={rows.Count})");

        return DynamicReportResult<DynamicReportGridResult>.Ok(new DynamicReportGridResult(
            verified.Data.Descriptors,
            rows,
            RowLimitExceeded: false,
            SqlViewReportDataLoader.MaxRows,
            ctx.Policy.Sort.Count > 0,
            EncodeRowVersion(ctx.Entity.RowVersion)));
    }

    public async Task<(ReportAuthorizedActor Actor,ReportDynamicContract Contract)?> GetLayoutContractAsync(string module,string id,
        ClaimsPrincipal? principal=null,CancellationToken cancellationToken=default)
    {
        var resolved=await LoadAndAuthorizeEnabledReportAsync(module,id,true,null,principal,cancellationToken);
        if(!resolved.Succeeded||resolved.Data is null) return null;
        var verified=await VerifyPublishedSourceAsync(resolved.Data.Entity,resolved.Data.Policy,cancellationToken);
        if(!verified.Succeeded||verified.Data is null) return null;
        var contract=BuildLayoutContract(resolved.Data,verified.Data);
        try { _=ReportLayoutCodec.CreateDynamic(resolved.Data.ModuleInfo.Module,"D:"+resolved.Data.Entity.ReportId,contract); }
        catch(InvalidDataException) { return null; }
        return (resolved.Data.Actor,contract);
    }
    private static ReportDynamicContract BuildLayoutContract(AuthorizedReportContext ctx,VerifiedSourceContext source) => new(
        ctx.Entity.ReportName,Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source.Stamp))),
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ctx.Entity.PolicyJson))),
        source.Descriptors.Select(d=>new ReportDynamicField(d.ColumnName,d.Label,d.Kind)).ToArray());
    private static bool SameContract(ReportDynamicContract a,ReportDynamicContract b) =>
        a.Title==b.Title&&a.SourceStamp==b.SourceStamp&&a.PolicyHash==b.PolicyHash&&a.Fields.SequenceEqual(b.Fields);

    public Task<DynamicReportResult<DynamicReportRenderPrepared>> PrepareRenderAsync(string moduleOrRoute,DynamicReportRunRequest request,
        ClaimsPrincipal? principal=null,CancellationToken cancellationToken=default) =>
        PrepareRenderCoreAsync(moduleOrRoute,request,null,principal,cancellationToken);
    public Task<DynamicReportResult<DynamicReportRenderPrepared>> PrepareVersionedRenderAsync(string module,DynamicReportRunRequest request,
        ReportDynamicContract contract,ClaimsPrincipal? principal=null,CancellationToken cancellationToken=default) =>
        PrepareRenderCoreAsync(module,request,contract,principal,cancellationToken);
    private async Task<DynamicReportResult<DynamicReportRenderPrepared>> PrepareRenderCoreAsync(
        string moduleOrRoute,
        DynamicReportRunRequest request, ReportDynamicContract? versioned,
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var payloadError = ValidateRunRequestEnvelope(request);
        if (payloadError is not null)
        {
            return DynamicReportResult<DynamicReportRenderPrepared>.Fail(DynamicReportErrorKind.Validation, payloadError);
        }

        var resolved = await LoadAndAuthorizeEnabledReportAsync(
            moduleOrRoute, request.ReportId, requirePrint: true, expectedRowVersion: request.RowVersion, principal, cancellationToken);
        if (!resolved.Succeeded || resolved.Data is null)
        {
            return DynamicReportResult<DynamicReportRenderPrepared>.Fail(
                resolved.ErrorKind,
                resolved.ErrorMessage ?? "Unable to render report.");
        }

        var ctx = resolved.Data;
        if (versioned is null && string.IsNullOrWhiteSpace(ctx.Entity.ReportFile))
        {
            return DynamicReportResult<DynamicReportRenderPrepared>.Fail(
                DynamicReportErrorKind.Validation,
                "This report is configured for grid preview only and does not have a print/PDF layout.");
        }

        var verified = await VerifyPublishedSourceAsync(ctx.Entity, ctx.Policy, cancellationToken);
        if (!verified.Succeeded || verified.Data is null || (versioned is null && verified.Data.Template is null))
        {
            LogOutcome("Render", ctx.Actor, ctx.Entity.ReportId, verified.ErrorKind.ToString());
            return DynamicReportResult<DynamicReportRenderPrepared>.Fail(
                verified.ErrorKind,
                verified.ErrorMessage ?? "Report layout or view is stale or unavailable.");
        }

        if(versioned is not null && !SameContract(versioned,BuildLayoutContract(ctx,verified.Data)))
            return DynamicReportResult<DynamicReportRenderPrepared>.Fail(DynamicReportErrorKind.StaleSource,"Published layout is incompatible with the current source. Create a new layout.");
        var queryResult = await _viewReader.QueryRowsAsync(
            verified.Data.Metadata,
            ctx.Policy,
            ctx.Actor,
            verified.Data.Descriptors,
            request.Filters,
            cancellationToken);

        if (!queryResult.Succeeded || queryResult.Data is null)
        {
            LogOutcome("Render", ctx.Actor, ctx.Entity.ReportId, queryResult.ErrorKind.ToString());
            return DynamicReportResult<DynamicReportRenderPrepared>.Fail(
                queryResult.ErrorKind,
                queryResult.ErrorMessage ?? "Unable to execute report.");
        }

        var table = queryResult.Data;
        if (table.Rows.Count == 0)
        {
            table.Dispose();
            LogOutcome("Render", ctx.Actor, ctx.Entity.ReportId, "EmptyResult");
            return DynamicReportResult<DynamicReportRenderPrepared>.Fail(
                DynamicReportErrorKind.Validation,
                "No matching rows were found for the applied filters. PDF generation requires at least one row.");
        }

        // Recheck live authorization, RowVersion, enabled status, and source stamp before handing DataSet to renderer.
        var recheck = await RecheckBeforeDeliveryAsync(ctx, verified.Data.Stamp, requirePrint: true, principal, cancellationToken);
        if (recheck is not null)
        {
            table.Dispose();
            LogOutcome("Render", ctx.Actor, ctx.Entity.ReportId, recheck.Value.Kind.ToString());
            return DynamicReportResult<DynamicReportRenderPrepared>.Fail(recheck.Value.Kind, recheck.Value.Message);
        }

        var ds = new DataSet($"Dynamic_{ctx.Entity.ReportId}");
        table.TableName = "Lines";
        ds.Tables.Add(table);

        var safeFileName = $"{ctx.Entity.ReportId.ToLowerInvariant()}.pdf";
        LogOutcome("Render", ctx.Actor, ctx.Entity.ReportId, $"Prepared(Rows={table.Rows.Count})");

        return DynamicReportResult<DynamicReportRenderPrepared>.Ok(new DynamicReportRenderPrepared(
            ToSummary(ctx.Entity, ctx.ModuleInfo),
            verified.Data.Template!,
            ds,
            safeFileName));
    }

    public async Task<DynamicReportResult<IReadOnlyList<DynamicReportDefinitionDto>>> AdminListAsync(
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default)
    {
        var auth = await _authorization.AuthorizeSetupAsync(principal, cancellationToken);
        if (!auth.Succeeded || auth.Actor is null)
        {
            return DynamicReportResult<IReadOnlyList<DynamicReportDefinitionDto>>.Fail(
                DynamicReportErrorKind.Forbidden,
                auth.ErrorMessage ?? "SYSTEM_ADMIN access required.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.AdDynamicReports
            .AsNoTracking()
            .Where(r => r.CompanyCode == auth.Actor.CompanyCode)
            .OrderBy(r => r.Module)
            .ThenBy(r => r.ReportName)
            .ThenBy(r => r.ReportId)
            .ToListAsync(cancellationToken);

        return DynamicReportResult<IReadOnlyList<DynamicReportDefinitionDto>>.Ok(
            rows.Select(ToDefinitionDto).ToList());
    }

    public async Task<DynamicReportResult<DynamicReportDefinitionDto>> AdminGetAsync(
        string reportId,
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default)
    {
        var auth = await _authorization.AuthorizeSetupAsync(principal, cancellationToken);
        if (!auth.Succeeded || auth.Actor is null)
        {
            return DynamicReportResult<DynamicReportDefinitionDto>.Fail(
                DynamicReportErrorKind.Forbidden,
                auth.ErrorMessage ?? "SYSTEM_ADMIN access required.");
        }

        if (!DynamicReportIdentifiers.TryNormalizeReportId(reportId, out var normalizedId))
        {
            return DynamicReportResult<DynamicReportDefinitionDto>.Fail(DynamicReportErrorKind.NotFound, "Report not found.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var entity = await db.AdDynamicReports
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.CompanyCode == auth.Actor.CompanyCode && r.ReportId == normalizedId, cancellationToken);
        if (entity is null)
        {
            return DynamicReportResult<DynamicReportDefinitionDto>.Fail(DynamicReportErrorKind.NotFound, "Report not found.");
        }

        return DynamicReportResult<DynamicReportDefinitionDto>.Ok(ToDefinitionDto(entity));
    }

    public async Task<DynamicReportResult<IReadOnlyList<DynamicReportTemplateOption>>> AdminListTemplatesAsync(
        string reportId,
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default)
    {
        var auth = await _authorization.AuthorizeSetupAsync(principal, cancellationToken);
        if (!auth.Succeeded || auth.Actor is null)
        {
            return DynamicReportResult<IReadOnlyList<DynamicReportTemplateOption>>.Fail(
                DynamicReportErrorKind.Forbidden,
                auth.ErrorMessage ?? "SYSTEM_ADMIN access required.");
        }

        if (!DynamicReportIdentifiers.TryNormalizeReportId(reportId, out var normalizedId))
        {
            return DynamicReportResult<IReadOnlyList<DynamicReportTemplateOption>>.Ok([]);
        }

        var templates = await _templateCatalog.ListTemplatesAsync(auth.Actor.CompanyCode, normalizedId, cancellationToken);
        return DynamicReportResult<IReadOnlyList<DynamicReportTemplateOption>>.Ok(templates);
    }

    public async Task<DynamicReportResult<IReadOnlyList<DynamicReportLookupOption>>> AdminListAvailableSourceMenusAsync(
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default)
    {
        var auth = await _authorization.AuthorizeSetupAsync(principal, cancellationToken);
        if (!auth.Succeeded || auth.Actor is null)
        {
            return DynamicReportResult<IReadOnlyList<DynamicReportLookupOption>>.Fail(
                DynamicReportErrorKind.Forbidden,
                auth.ErrorMessage ?? "SYSTEM_ADMIN access required.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var activeMenus = await db.Menus
            .AsNoTracking()
            .Where(m => m.IsActive)
            .Select(m => new { m.MenuId, m.MenuCode, m.MenuName, m.ParentMenuId, m.Route })
            .ToListAsync(cancellationToken);

        var byId = activeMenus.ToDictionary(m => m.MenuId);
        var parentIds = activeMenus
            .Where(m => m.ParentMenuId.HasValue)
            .Select(m => m.ParentMenuId!.Value)
            .ToHashSet();

        string BuildReadableLabel(int menuId, string menuCode, string menuName)
        {
            var segments = new List<string>();
            var visited = new HashSet<int>();
            var currentId = menuId;
            while (byId.TryGetValue(currentId, out var node) && visited.Add(currentId))
            {
                if (!string.IsNullOrWhiteSpace(node.MenuName))
                {
                    segments.Add(node.MenuName.Trim());
                }

                if (!node.ParentMenuId.HasValue)
                {
                    break;
                }

                currentId = node.ParentMenuId.Value;
            }

            segments.Reverse();
            var path = segments.Count > 0 ? string.Join(" › ", segments) : menuName;
            return $"{path} ({menuCode})";
        }

        var leaves = activeMenus
            .Where(m => !parentIds.Contains(m.MenuId)
                        && !string.IsNullOrWhiteSpace(m.Route)
                        && !DynamicReportModules.IsDynamicReportMenu(m.MenuCode))
            .Select(m => new DynamicReportLookupOption(m.MenuCode, BuildReadableLabel(m.MenuId, m.MenuCode, m.MenuName)))
            .OrderBy(o => o.Label, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return DynamicReportResult<IReadOnlyList<DynamicReportLookupOption>>.Ok(leaves);
    }

    public async Task<DynamicReportResult<DynamicReportValidationPreview>> AdminValidateDraftAsync(
        string reportId,
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default)
    {
        var auth = await _authorization.AuthorizeSetupAsync(principal, cancellationToken);
        if (!auth.Succeeded || auth.Actor is null)
        {
            return DynamicReportResult<DynamicReportValidationPreview>.Fail(
                DynamicReportErrorKind.Forbidden,
                auth.ErrorMessage ?? "SYSTEM_ADMIN access required.");
        }

        if (!DynamicReportIdentifiers.TryNormalizeReportId(reportId, out var normalizedId))
        {
            return DynamicReportResult<DynamicReportValidationPreview>.Fail(DynamicReportErrorKind.NotFound, "Report not found.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var entity = await db.AdDynamicReports
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.CompanyCode == auth.Actor.CompanyCode && r.ReportId == normalizedId, cancellationToken);
        if (entity is null)
        {
            return DynamicReportResult<DynamicReportValidationPreview>.Fail(DynamicReportErrorKind.NotFound, "Report not found.");
        }

        var preview = await ValidatePersistedDefinitionAsync(entity, cancellationToken);
        return DynamicReportResult<DynamicReportValidationPreview>.Ok(preview);
    }

    public async Task<DynamicReportResult<DynamicReportDefinitionDto>> SaveDraftAsync(
        DynamicReportDraftSaveRequest request,
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var auth = await _authorization.AuthorizeSetupAsync(principal, cancellationToken);
        if (!auth.Succeeded || auth.Actor is null)
        {
            return DynamicReportResult<DynamicReportDefinitionDto>.Fail(
                DynamicReportErrorKind.Forbidden,
                auth.ErrorMessage ?? "SYSTEM_ADMIN access required.");
        }

        if (!DynamicReportIdentifiers.TryNormalizeReportId(request.ReportId, out var normalizedId))
        {
            return DynamicReportResult<DynamicReportDefinitionDto>.Fail(
                DynamicReportErrorKind.Validation,
                "Report ID must be 1–64 uppercase ASCII letters, digits, underscores, or hyphens, starting with a letter or digit.");
        }

        var reportName = (request.ReportName ?? string.Empty).Trim();
        if (reportName.Length == 0 || reportName.Length > DynamicReportIdentifiers.MaxReportNameLength)
        {
            return DynamicReportResult<DynamicReportDefinitionDto>.Fail(
                DynamicReportErrorKind.Validation,
                $"Report Name is required and must be at most {DynamicReportIdentifiers.MaxReportNameLength} characters.");
        }

        if (!DynamicReportModules.TryResolve(request.Module, out var moduleInfo))
        {
            return DynamicReportResult<DynamicReportDefinitionDto>.Fail(
                DynamicReportErrorKind.Validation,
                "Module must be one of Inventory, Sales, Procurement, Production, QA, SubCon, or Admin.");
        }

        var sqlViewName = (request.SqlViewName ?? string.Empty).Trim();
        if (!DynamicReportIdentifiers.IsValidSqlViewName(sqlViewName))
        {
            return DynamicReportResult<DynamicReportDefinitionDto>.Fail(
                DynamicReportErrorKind.Validation,
                "SQL View Name must be an unqualified view name (letters, digits, underscores, starting with a letter or underscore).");
        }

        string? reportFile = string.IsNullOrWhiteSpace(request.ReportFile) ? null : request.ReportFile.Trim();
        if (reportFile is not null && !DynamicReportIdentifiers.IsValidReportFileName(reportFile))
        {
            return DynamicReportResult<DynamicReportDefinitionDto>.Fail(
                DynamicReportErrorKind.Validation,
                "Report File must be a safe .repx filename with no directory path.");
        }

        var policyJson = string.IsNullOrWhiteSpace(request.PolicyJson) ? "{\"sourceGrants\":[]}" : request.PolicyJson.Trim();
        if (!DynamicReportPolicySerializer.TryParse(policyJson, requireNonEmptySourceGrants: false, out _, out var policyErrors))
        {
            return DynamicReportResult<DynamicReportDefinitionDto>.Fail(
                DynamicReportErrorKind.Validation,
                string.Join(" ", policyErrors));
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var nowUtc = DateTime.UtcNow;

        if (request.IsNew)
        {
            var exists = await db.AdDynamicReports
                .AsNoTracking()
                .AnyAsync(r => r.CompanyCode == auth.Actor.CompanyCode && r.ReportId == normalizedId, cancellationToken);
            if (exists)
            {
                return DynamicReportResult<DynamicReportDefinitionDto>.Fail(
                    DynamicReportErrorKind.Conflict,
                    $"Report ID '{normalizedId}' already exists for company '{auth.Actor.CompanyCode}'.");
            }

            var entity = new AdDynamicReport
            {
                CompanyCode = auth.Actor.CompanyCode,
                ReportId = normalizedId,
                ReportName = reportName,
                Module = moduleInfo.Module,
                SqlViewName = sqlViewName,
                ReportFile = reportFile,
                PolicyJson = policyJson,
                IsEnabled = false,
                ApprovedSourceStamp = null,
                ModifiedByUid = auth.Actor.UserUid,
                ModifiedUtc = nowUtc,
                RowVersion = CreateInitialRowVersion(db)
            };

            db.AdDynamicReports.Add(entity);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                return DynamicReportResult<DynamicReportDefinitionDto>.Fail(
                    DynamicReportErrorKind.Conflict,
                    $"Report ID '{normalizedId}' already exists or could not be created.");
            }

            LogOutcome("SaveDraft(Create)", auth.Actor, normalizedId, "OK");
            return DynamicReportResult<DynamicReportDefinitionDto>.Ok(ToDefinitionDto(entity));
        }
        else
        {
            if (!TryDecodeRowVersion(request.ExpectedRowVersion, out var expectedRv))
            {
                return DynamicReportResult<DynamicReportDefinitionDto>.Fail(
                    DynamicReportErrorKind.StaleVersion,
                    "A valid RowVersion is required to update a report definition. Reload and try again.");
            }

            var entity = await db.AdDynamicReports
                .FirstOrDefaultAsync(r => r.CompanyCode == auth.Actor.CompanyCode && r.ReportId == normalizedId, cancellationToken);
            if (entity is null)
            {
                return DynamicReportResult<DynamicReportDefinitionDto>.Fail(DynamicReportErrorKind.NotFound, "Report definition not found.");
            }

            if (!entity.RowVersion.SequenceEqual(expectedRv))
            {
                return DynamicReportResult<DynamicReportDefinitionDto>.Fail(
                    DynamicReportErrorKind.StaleVersion,
                    "This report definition was modified by another administrator. Reload and review before saving.");
            }

            // Saving an edit always returns the report to draft (disabled + cleared stamp).
            entity.ReportName = reportName;
            entity.Module = moduleInfo.Module;
            entity.SqlViewName = sqlViewName;
            entity.ReportFile = reportFile;
            entity.PolicyJson = policyJson;
            entity.IsEnabled = false;
            entity.ApprovedSourceStamp = null;
            entity.ModifiedByUid = auth.Actor.UserUid;
            entity.ModifiedUtc = nowUtc;

            db.Entry(entity).Property(x => x.RowVersion).OriginalValue = expectedRv;
            AdvanceRowVersionForSqlite(db, entity);

            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                return DynamicReportResult<DynamicReportDefinitionDto>.Fail(
                    DynamicReportErrorKind.StaleVersion,
                    "This report definition was modified concurrently. Reload and try again.");
            }

            LogOutcome("SaveDraft(Edit)", auth.Actor, normalizedId, "OK");
            return DynamicReportResult<DynamicReportDefinitionDto>.Ok(ToDefinitionDto(entity));
        }
    }

    public async Task<DynamicReportResult<DynamicReportDefinitionDto>> PublishAsync(
        string reportId,
        string expectedRowVersion,
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default)
    {
        var auth = await _authorization.AuthorizeSetupAsync(principal, cancellationToken);
        if (!auth.Succeeded || auth.Actor is null)
        {
            return DynamicReportResult<DynamicReportDefinitionDto>.Fail(
                DynamicReportErrorKind.Forbidden,
                auth.ErrorMessage ?? "SYSTEM_ADMIN access required.");
        }

        if (!DynamicReportIdentifiers.TryNormalizeReportId(reportId, out var normalizedId))
        {
            return DynamicReportResult<DynamicReportDefinitionDto>.Fail(DynamicReportErrorKind.NotFound, "Report not found.");
        }

        if (!TryDecodeRowVersion(expectedRowVersion, out var expectedRv))
        {
            return DynamicReportResult<DynamicReportDefinitionDto>.Fail(
                DynamicReportErrorKind.StaleVersion,
                "Expected RowVersion is required. Reload the draft before publishing.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var entity = await db.AdDynamicReports
            .FirstOrDefaultAsync(r => r.CompanyCode == auth.Actor.CompanyCode && r.ReportId == normalizedId, cancellationToken);
        if (entity is null)
        {
            return DynamicReportResult<DynamicReportDefinitionDto>.Fail(DynamicReportErrorKind.NotFound, "Report definition not found.");
        }

        if (!entity.RowVersion.SequenceEqual(expectedRv))
        {
            return DynamicReportResult<DynamicReportDefinitionDto>.Fail(
                DynamicReportErrorKind.StaleVersion,
                "This report definition changed since you loaded it. Reload and re-validate before publishing.");
        }

        var preview = await ValidatePersistedDefinitionAsync(entity, cancellationToken);
        if (!preview.IsValid || string.IsNullOrWhiteSpace(preview.ComputedStamp))
        {
            LogOutcome("Publish", auth.Actor, normalizedId, "ValidationFailed");
            return DynamicReportResult<DynamicReportDefinitionDto>.Fail(
                DynamicReportErrorKind.Validation,
                string.Join(" ", preview.Errors));
        }

        entity.IsEnabled = true;
        entity.ApprovedSourceStamp = preview.ComputedStamp;
        entity.ModifiedByUid = auth.Actor.UserUid;
        entity.ModifiedUtc = DateTime.UtcNow;

        db.Entry(entity).Property(x => x.RowVersion).OriginalValue = expectedRv;
        AdvanceRowVersionForSqlite(db, entity);

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            return DynamicReportResult<DynamicReportDefinitionDto>.Fail(
                DynamicReportErrorKind.StaleVersion,
                "This report definition was modified concurrently. Reload and try again.");
        }

        LogOutcome("Publish", auth.Actor, normalizedId, "OK");
        return DynamicReportResult<DynamicReportDefinitionDto>.Ok(ToDefinitionDto(entity));
    }

    public async Task<DynamicReportResult<DynamicReportDefinitionDto>> DisableAsync(
        string reportId,
        string expectedRowVersion,
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default)
    {
        var auth = await _authorization.AuthorizeSetupAsync(principal, cancellationToken);
        if (!auth.Succeeded || auth.Actor is null)
        {
            return DynamicReportResult<DynamicReportDefinitionDto>.Fail(
                DynamicReportErrorKind.Forbidden,
                auth.ErrorMessage ?? "SYSTEM_ADMIN access required.");
        }

        if (!DynamicReportIdentifiers.TryNormalizeReportId(reportId, out var normalizedId))
        {
            return DynamicReportResult<DynamicReportDefinitionDto>.Fail(DynamicReportErrorKind.NotFound, "Report not found.");
        }

        if (!TryDecodeRowVersion(expectedRowVersion, out var expectedRv))
        {
            return DynamicReportResult<DynamicReportDefinitionDto>.Fail(
                DynamicReportErrorKind.StaleVersion,
                "Expected RowVersion is required. Reload before disabling.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var entity = await db.AdDynamicReports
            .FirstOrDefaultAsync(r => r.CompanyCode == auth.Actor.CompanyCode && r.ReportId == normalizedId, cancellationToken);
        if (entity is null)
        {
            return DynamicReportResult<DynamicReportDefinitionDto>.Fail(DynamicReportErrorKind.NotFound, "Report definition not found.");
        }

        if (!entity.RowVersion.SequenceEqual(expectedRv))
        {
            return DynamicReportResult<DynamicReportDefinitionDto>.Fail(
                DynamicReportErrorKind.StaleVersion,
                "This report definition changed since you loaded it. Reload and try again.");
        }

        entity.IsEnabled = false;
        entity.ModifiedByUid = auth.Actor.UserUid;
        entity.ModifiedUtc = DateTime.UtcNow;

        db.Entry(entity).Property(x => x.RowVersion).OriginalValue = expectedRv;
        AdvanceRowVersionForSqlite(db, entity);

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            return DynamicReportResult<DynamicReportDefinitionDto>.Fail(
                DynamicReportErrorKind.StaleVersion,
                "This report definition was modified concurrently. Reload and try again.");
        }

        LogOutcome("Disable", auth.Actor, normalizedId, "OK");
        return DynamicReportResult<DynamicReportDefinitionDto>.Ok(ToDefinitionDto(entity));
    }

    internal static string ComputeApprovedSourceStamp(
        DynamicReportViewMetadata metadata,
        string? reportFile,
        string? sanitizedRepxHashHex)
    {
        var sb = new StringBuilder();
        sb.Append("v1|");
        sb.Append(metadata.SchemaName.ToLowerInvariant()).Append('|');
        sb.Append(metadata.ViewName.ToLowerInvariant()).Append('|');
        sb.Append(metadata.ObjectId.ToString(CultureInfo.InvariantCulture)).Append('|');
        sb.Append(metadata.ModifyDateUtc.ToString("O", CultureInfo.InvariantCulture)).Append('|');

        foreach (var col in metadata.Columns.OrderBy(c => c.Ordinal))
        {
            sb.Append(col.Ordinal.ToString(CultureInfo.InvariantCulture)).Append(':');
            sb.Append(col.Name).Append(':');
            sb.Append(col.SqlTypeName).Append(':');
            sb.Append(col.MaxLength.ToString(CultureInfo.InvariantCulture)).Append(':');
            sb.Append(col.Precision.ToString(CultureInfo.InvariantCulture)).Append(':');
            sb.Append(col.Scale.ToString(CultureInfo.InvariantCulture)).Append(':');
            sb.Append(col.IsNullable ? "1" : "0").Append(':');
            sb.Append(col.CollationName ?? string.Empty).Append(';');
        }

        sb.Append("|repx:");
        if (!string.IsNullOrWhiteSpace(reportFile))
        {
            sb.Append(reportFile.Trim().ToLowerInvariant()).Append(':');
            sb.Append((sanitizedRepxHashHex ?? string.Empty).ToLowerInvariant());
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private async Task<DynamicReportValidationPreview> ValidatePersistedDefinitionAsync(
        AdDynamicReport entity,
        CancellationToken cancellationToken)
    {
        var errors = new List<string>();
        var previewColumns = new List<DynamicReportValidationColumnDto>();

        if (!DynamicReportPolicySerializer.TryParse(entity.PolicyJson, requireNonEmptySourceGrants: true, out var policy, out var policyErrors)
            || policy is null)
        {
            errors.AddRange(policyErrors);
            return new DynamicReportValidationPreview(false, null, false, false, errors, previewColumns);
        }

        var catalogueErrors = await _authorization.ValidateSourceGrantsCatalogueAsync(policy, cancellationToken);
        errors.AddRange(catalogueErrors);

        var viewResult = await _viewReader.DiscoverViewAsync(entity.SqlViewName, cancellationToken);
        if (!viewResult.Succeeded || viewResult.Data is null)
        {
            errors.Add(viewResult.ErrorMessage ?? $"SQL view rpt_dynamic.{entity.SqlViewName} could not be discovered.");
            return new DynamicReportValidationPreview(false, null, false, false, errors, previewColumns);
        }

        var metadata = viewResult.Data;
        var shapeErrors = DynamicReportQueryCompiler.ValidateViewShape(metadata);
        errors.AddRange(shapeErrors);

        var colByName = metadata.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);

        foreach (var policyColKey in policy.Columns.Keys)
        {
            if (DynamicReportQueryCompiler.IsScopeColumn(policyColKey))
            {
                errors.Add($"Policy column override '{policyColKey}' is not allowed on tenant scope columns.");
            }
            else if (!colByName.ContainsKey(policyColKey))
            {
                errors.Add($"Policy column override '{policyColKey}' does not exist in view rpt_dynamic.{metadata.ViewName}.");
            }
        }

        foreach (var sortSpec in policy.Sort)
        {
            if (DynamicReportQueryCompiler.IsScopeColumn(sortSpec.Column) || !colByName.ContainsKey(sortSpec.Column))
            {
                errors.Add($"Policy sort column '{sortSpec.Column}' does not exist in view rpt_dynamic.{metadata.ViewName}.");
            }
        }

        foreach (var col in metadata.Columns.OrderBy(c => c.Ordinal))
        {
            var isScope = DynamicReportQueryCompiler.IsScopeColumn(col.Name);
            policy.Columns.TryGetValue(col.Name, out var colPolicy);

            string? lookupKey = null;
            string? issue = col.UnsupportedReason;
            DynamicReportEditorKind? editorKind = null;

            if (!isScope && col.IsSupported)
            {
                if (!_lookupService.TryResolveLookupKey(col, colPolicy, out lookupKey, out var lookupErr))
                {
                    issue = lookupErr;
                    if (!string.IsNullOrWhiteSpace(lookupErr))
                    {
                        errors.Add(lookupErr);
                    }
                }
                else
                {
                    var descriptor = BuildColumnDescriptor(col, colPolicy, lookupKey);
                    editorKind = descriptor.EditorKind;
                }
            }

            previewColumns.Add(new DynamicReportValidationColumnDto(
                col.Name,
                col.Ordinal,
                FormatSqlType(col),
                isScope,
                col.IsSupported && issue is null,
                issue,
                editorKind?.ToString(),
                lookupKey,
                colPolicy?.Label ?? FormatDefaultLabel(col.Name)));
        }

        string? repxHash = null;
        var layoutValid = true;
        if (!string.IsNullOrWhiteSpace(entity.ReportFile))
        {
            var template = await _templateCatalog.ResolveTemplateAsync(
                entity.CompanyCode, entity.ReportId, entity.ReportFile, cancellationToken);
            if (template is null)
            {
                layoutValid = false;
                errors.Add($"Configured REPX layout '{entity.ReportFile}' was not found under Reports/Dynamic/{entity.CompanyCode}/{entity.ReportId}/.");
            }
            else
            {
                var validation = _layoutValidator.ValidateAndHash(template.FilePath);
                if (!validation.Succeeded || string.IsNullOrWhiteSpace(validation.ContentHashHex))
                {
                    layoutValid = false;
                    errors.Add(validation.ErrorMessage ?? $"REPX layout '{entity.ReportFile}' failed XML validation.");
                }
                else
                {
                    repxHash = validation.ContentHashHex;
                }
            }
        }

        var isValid = errors.Count == 0;
        var stamp = isValid ? ComputeApprovedSourceStamp(metadata, entity.ReportFile, repxHash) : null;

        return new DynamicReportValidationPreview(isValid, stamp, true, layoutValid, errors, previewColumns);
    }

    private sealed record AuthorizedReportContext(
        ReportAuthorizedActor Actor,
        DynamicReportModuleInfo ModuleInfo,
        AdDynamicReport Entity,
        DynamicReportPolicy Policy);

    private sealed record VerifiedSourceContext(
        DynamicReportViewMetadata Metadata,
        IReadOnlyList<DynamicReportColumnDescriptor> Descriptors,
        ResolvedDynamicReportTemplate? Template,
        string Stamp);

    private async Task<DynamicReportResult<AuthorizedReportContext>> LoadAndAuthorizeEnabledReportAsync(
        string moduleOrRoute,
        string reportId,
        bool requirePrint,
        string? expectedRowVersion,
        ClaimsPrincipal? principal,
        CancellationToken cancellationToken)
    {
        if (!DynamicReportModules.TryResolve(moduleOrRoute, out var moduleInfo))
        {
            return DynamicReportResult<AuthorizedReportContext>.Fail(DynamicReportErrorKind.NotFound, "Report not found.");
        }

        var readerAuth = await _authorization.AuthorizeModuleReaderAsync(moduleInfo.Module, requirePrint, principal, cancellationToken);
        if (!readerAuth.Succeeded || readerAuth.Actor is null)
        {
            return DynamicReportResult<AuthorizedReportContext>.Fail(
                DynamicReportErrorKind.Forbidden,
                readerAuth.ErrorMessage ?? "Access denied.");
        }

        if (!DynamicReportIdentifiers.TryNormalizeReportId(reportId, out var normalizedId))
        {
            return DynamicReportResult<AuthorizedReportContext>.Fail(DynamicReportErrorKind.NotFound, "Report not found.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var entity = await db.AdDynamicReports
            .AsNoTracking()
            .FirstOrDefaultAsync(r =>
                r.CompanyCode == readerAuth.Actor.CompanyCode
                && r.ReportId == normalizedId
                && r.Module == moduleInfo.Module
                && r.IsEnabled, cancellationToken);

        // Unknown, disabled, wrong-module, and foreign-company definitions disclose no source metadata.
        if (entity is null)
        {
            return DynamicReportResult<AuthorizedReportContext>.Fail(DynamicReportErrorKind.NotFound, "Report not found.");
        }

        if (!DynamicReportPolicySerializer.TryParse(entity.PolicyJson, requireNonEmptySourceGrants: true, out var policy, out _)
            || policy is null)
        {
            return DynamicReportResult<AuthorizedReportContext>.Fail(DynamicReportErrorKind.SourceUnavailable, "Report is currently unavailable.");
        }

        var reportAuth = await _authorization.AuthorizeReportAsync(
            moduleInfo.Module, policy, requirePrint, principal, cancellationToken);
        if (!reportAuth.Succeeded || reportAuth.Actor is null)
        {
            return DynamicReportResult<AuthorizedReportContext>.Fail(
                DynamicReportErrorKind.Forbidden,
                reportAuth.ErrorMessage ?? "Access denied.");
        }

        if (expectedRowVersion is not null)
        {
            if (!TryDecodeRowVersion(expectedRowVersion, out var expectedRv)
                || !entity.RowVersion.SequenceEqual(expectedRv))
            {
                return DynamicReportResult<AuthorizedReportContext>.Fail(
                    DynamicReportErrorKind.StaleVersion,
                    "This report definition has changed. Reload the report before running.");
            }
        }

        return DynamicReportResult<AuthorizedReportContext>.Ok(
            new AuthorizedReportContext(reportAuth.Actor, moduleInfo, entity, policy));
    }

    private async Task<DynamicReportResult<VerifiedSourceContext>> VerifyPublishedSourceAsync(
        AdDynamicReport entity,
        DynamicReportPolicy policy,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(entity.ApprovedSourceStamp))
        {
            return DynamicReportResult<VerifiedSourceContext>.Fail(
                DynamicReportErrorKind.StaleSource,
                "Report is not published with a valid approval stamp.");
        }

        var viewResult = await _viewReader.DiscoverViewAsync(entity.SqlViewName, cancellationToken);
        if (!viewResult.Succeeded || viewResult.Data is null)
        {
            return DynamicReportResult<VerifiedSourceContext>.Fail(
                DynamicReportErrorKind.SourceUnavailable,
                "Report data source is currently unavailable.");
        }

        var metadata = viewResult.Data;
        var shapeErrors = DynamicReportQueryCompiler.ValidateViewShape(metadata);
        if (shapeErrors.Count > 0)
        {
            return DynamicReportResult<VerifiedSourceContext>.Fail(
                DynamicReportErrorKind.StaleSource,
                "Report data source schema is no longer valid. Contact your system administrator.");
        }

        ResolvedDynamicReportTemplate? template = null;
        string? repxHash = null;
        if (!string.IsNullOrWhiteSpace(entity.ReportFile))
        {
            template = await _templateCatalog.ResolveTemplateAsync(
                entity.CompanyCode, entity.ReportId, entity.ReportFile, cancellationToken);
            if (template is null)
            {
                return DynamicReportResult<VerifiedSourceContext>.Fail(
                    DynamicReportErrorKind.StaleSource,
                    "Report layout file is missing. Contact your system administrator to republish.");
            }

            var validation = _layoutValidator.ValidateAndHash(template.FilePath);
            if (!validation.Succeeded || string.IsNullOrWhiteSpace(validation.ContentHashHex))
            {
                return DynamicReportResult<VerifiedSourceContext>.Fail(
                    DynamicReportErrorKind.StaleSource,
                    "Report layout file is invalid. Contact your system administrator to republish.");
            }

            repxHash = validation.ContentHashHex;
        }

        var currentStamp = ComputeApprovedSourceStamp(metadata, entity.ReportFile, repxHash);
        if (!string.Equals(currentStamp, entity.ApprovedSourceStamp, StringComparison.Ordinal))
        {
            return DynamicReportResult<VerifiedSourceContext>.Fail(
                DynamicReportErrorKind.StaleSource,
                "This report's SQL view or layout has changed since it was approved and is currently unavailable.");
        }

        var descriptors = new List<DynamicReportColumnDescriptor>();
        foreach (var col in metadata.Columns.Where(c => !DynamicReportQueryCompiler.IsScopeColumn(c.Name)).OrderBy(c => c.Ordinal))
        {
            policy.Columns.TryGetValue(col.Name, out var colPolicy);
            if (!_lookupService.TryResolveLookupKey(col, colPolicy, out var lookupKey, out _))
            {
                return DynamicReportResult<VerifiedSourceContext>.Fail(
                    DynamicReportErrorKind.StaleSource,
                    "Report column mapping is stale. Contact your system administrator.");
            }

            descriptors.Add(BuildColumnDescriptor(col, colPolicy, lookupKey));
        }

        return DynamicReportResult<VerifiedSourceContext>.Ok(
            new VerifiedSourceContext(metadata, descriptors, template, currentStamp));
    }

    private async Task<(DynamicReportErrorKind Kind, string Message)?> RecheckBeforeDeliveryAsync(
        AuthorizedReportContext ctx,
        string verifiedStamp,
        bool requirePrint,
        ClaimsPrincipal? principal,
        CancellationToken cancellationToken)
    {
        var recheck = await LoadAndAuthorizeEnabledReportAsync(
            ctx.ModuleInfo.Module,
            ctx.Entity.ReportId,
            requirePrint,
            EncodeRowVersion(ctx.Entity.RowVersion),
            principal,
            cancellationToken);

        if (!recheck.Succeeded || recheck.Data is null)
        {
            return (recheck.ErrorKind, recheck.ErrorMessage ?? "Report access or version changed before delivery.");
        }

        if (!string.Equals(recheck.Data.Entity.ApprovedSourceStamp, verifiedStamp, StringComparison.Ordinal))
        {
            return (DynamicReportErrorKind.StaleSource, "Report configuration changed while executing. Please reload.");
        }

        return null;
    }

    private DynamicReportColumnDescriptor BuildColumnDescriptor(
        DynamicReportSqlColumn col,
        DynamicReportColumnPolicy? colPolicy,
        string? lookupKey)
    {
        var label = !string.IsNullOrWhiteSpace(colPolicy?.Label)
            ? colPolicy.Label.Trim()
            : FormatDefaultLabel(col.Name);

        var options = new List<DynamicReportOptionItem>();
        if (colPolicy is { Options.Count: > 0 })
        {
            options.AddRange(colPolicy.Options);
        }
        else if (!string.IsNullOrWhiteSpace(lookupKey) && _lookupService.IsStaticOptionList(lookupKey))
        {
            options.AddRange(_lookupService.GetStaticOptions(lookupKey));
        }

        DynamicReportEditorKind editorKind;
        var allowedOps = new List<DynamicReportFilterOperator>();
        DynamicReportFilterOperator defaultOp;
        var supportsSuggestions = false;

        switch (col.Kind)
        {
            case DynamicReportColumnKind.Date:
            case DynamicReportColumnKind.DateTime:
                editorKind = DynamicReportEditorKind.DateRange;
                allowedOps.Add(DynamicReportFilterOperator.Range);
                defaultOp = DynamicReportFilterOperator.Range;
                break;

            case DynamicReportColumnKind.Integer:
            case DynamicReportColumnKind.Decimal:
                if (options.Count > 0)
                {
                    editorKind = DynamicReportEditorKind.DropdownList;
                    allowedOps.Add(DynamicReportFilterOperator.Equals);
                    allowedOps.Add(DynamicReportFilterOperator.Range);
                    defaultOp = DynamicReportFilterOperator.Equals;
                }
                else
                {
                    editorKind = DynamicReportEditorKind.NumberRange;
                    allowedOps.Add(DynamicReportFilterOperator.Range);
                    allowedOps.Add(DynamicReportFilterOperator.Equals);
                    defaultOp = DynamicReportFilterOperator.Range;
                }
                break;

            case DynamicReportColumnKind.Boolean:
                editorKind = DynamicReportEditorKind.Boolean;
                allowedOps.Add(DynamicReportFilterOperator.Equals);
                defaultOp = DynamicReportFilterOperator.Equals;
                break;

            case DynamicReportColumnKind.Guid:
                editorKind = options.Count > 0 ? DynamicReportEditorKind.DropdownList : DynamicReportEditorKind.Guid;
                allowedOps.Add(DynamicReportFilterOperator.Equals);
                defaultOp = DynamicReportFilterOperator.Equals;
                break;

            default: // Bounded text
                if (options.Count > 0)
                {
                    editorKind = DynamicReportEditorKind.DropdownList;
                    allowedOps.Add(DynamicReportFilterOperator.Equals);
                    allowedOps.Add(DynamicReportFilterOperator.Contains);
                    defaultOp = DynamicReportFilterOperator.Equals;
                }
                else if (!string.IsNullOrWhiteSpace(lookupKey))
                {
                    editorKind = DynamicReportEditorKind.LookupSearch;
                    allowedOps.Add(DynamicReportFilterOperator.Equals);
                    allowedOps.Add(DynamicReportFilterOperator.Contains);
                    defaultOp = DynamicReportFilterOperator.Equals;
                }
                else if (col.CharacterMaxLength <= DynamicReportIdentifiers.MaxSuggestionColumnLength)
                {
                    editorKind = DynamicReportEditorKind.SuggestionText;
                    allowedOps.Add(DynamicReportFilterOperator.Equals);
                    allowedOps.Add(DynamicReportFilterOperator.Contains);
                    defaultOp = IsLikelyCodeColumn(col.Name)
                        ? DynamicReportFilterOperator.Equals
                        : DynamicReportFilterOperator.Contains;
                    supportsSuggestions = true;
                }
                else
                {
                    editorKind = DynamicReportEditorKind.Text;
                    allowedOps.Add(DynamicReportFilterOperator.Contains);
                    allowedOps.Add(DynamicReportFilterOperator.Equals);
                    defaultOp = DynamicReportFilterOperator.Contains;
                }
                break;
        }

        if (col.IsNullable)
        {
            allowedOps.Add(DynamicReportFilterOperator.IsBlank);
        }

        return new DynamicReportColumnDescriptor(
            col.Name,
            col.Ordinal,
            label,
            col.SqlTypeName,
            col.Kind,
            editorKind,
            col.IsNullable,
            col.Kind == DynamicReportColumnKind.Text ? col.CharacterMaxLength : null,
            col.Precision,
            col.Scale,
            lookupKey,
            options,
            allowedOps,
            defaultOp,
            supportsSuggestions);
    }

    private static string? ValidateRunRequestEnvelope(DynamicReportRunRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ReportId))
        {
            return "Report ID is required.";
        }

        if (string.IsNullOrWhiteSpace(request.RowVersion))
        {
            return "Report definition version is required. Reload the report and try again.";
        }

        request.Filters ??= [];
        if (request.Filters.Count > DynamicReportIdentifiers.MaxFilterFields)
        {
            return $"Filter payload exceeds the maximum of {DynamicReportIdentifiers.MaxFilterFields} fields.";
        }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(request.Filters);
        if (bytes.Length > DynamicReportIdentifiers.MaxFilterPayloadBytes)
        {
            return $"Filter payload exceeds the maximum allowed size ({DynamicReportIdentifiers.MaxFilterPayloadBytes} bytes).";
        }

        return null;
    }

    private void LogOutcome(string operation, ReportAuthorizedActor actor, string reportId, string outcome)
    {
        _logger.LogInformation(
            "DynamicReport {Operation}: ActorUid={ActorUid} Company={CompanyCode} Branch={BranchCode} ReportId={ReportId} Outcome={Outcome}",
            operation, actor.UserUid, actor.CompanyCode, actor.BranchCode, reportId, outcome);
    }

    private static DynamicReportSummaryDto ToSummary(AdDynamicReport entity, DynamicReportModuleInfo moduleInfo) =>
        new(
            entity.ReportId,
            entity.ReportName,
            moduleInfo.Module,
            moduleInfo.RouteSegment,
            entity.SqlViewName,
            entity.ReportFile,
            HasLayout: !string.IsNullOrWhiteSpace(entity.ReportFile),
            entity.IsEnabled,
            EncodeRowVersion(entity.RowVersion),
            entity.ModifiedUtc);

    private static DynamicReportDefinitionDto ToDefinitionDto(AdDynamicReport entity) =>
        new(
            entity.CompanyCode,
            entity.ReportId,
            entity.ReportName,
            entity.Module,
            entity.SqlViewName,
            entity.ReportFile,
            entity.PolicyJson,
            entity.IsEnabled,
            entity.ApprovedSourceStamp,
            entity.ModifiedByUid,
            entity.ModifiedUtc,
            EncodeRowVersion(entity.RowVersion));

    internal static string EncodeRowVersion(byte[]? rowVersion) =>
        rowVersion is null || rowVersion.Length == 0 ? string.Empty : Convert.ToBase64String(rowVersion);

    internal static bool TryDecodeRowVersion(string? encoded, out byte[] rowVersion)
    {
        rowVersion = [];
        if (string.IsNullOrWhiteSpace(encoded))
        {
            return false;
        }

        try
        {
            var bytes = Convert.FromBase64String(encoded.Trim());
            if (bytes.Length == 0 || bytes.Length > 16)
            {
                return false;
            }

            rowVersion = bytes;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static byte[] CreateInitialRowVersion(AppDbContext db) =>
        db.Database.ProviderName?.Contains("Sqlite", StringComparison.OrdinalIgnoreCase) == true
            ? BitConverter.GetBytes(1L)
            : [];

    private static void AdvanceRowVersionForSqlite(AppDbContext db, AdDynamicReport entity)
    {
        if (db.Database.ProviderName?.Contains("Sqlite", StringComparison.OrdinalIgnoreCase) == true)
        {
            var next = entity.RowVersion.Length == 8 ? BitConverter.ToInt64(entity.RowVersion) + 1 : DateTime.UtcNow.Ticks;
            entity.RowVersion = BitConverter.GetBytes(next);
        }
    }

    private static bool IsLikelyCodeColumn(string name) =>
        name.EndsWith("Code", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith("No", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith("Id", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Status", StringComparison.OrdinalIgnoreCase);

    private static string FormatDefaultLabel(string columnName)
    {
        var cleaned = columnName.Replace("_", " ", StringComparison.Ordinal).Trim();
        if (cleaned.Length == 0)
        {
            return columnName;
        }

        var sb = new StringBuilder(cleaned.Length + 8);
        for (var i = 0; i < cleaned.Length; i++)
        {
            var ch = cleaned[i];
            if (i > 0 && char.IsUpper(ch) && char.IsLower(cleaned[i - 1]))
            {
                sb.Append(' ');
            }

            sb.Append(ch);
        }

        return sb.ToString();
    }

    private static string FormatSqlType(DynamicReportSqlColumn col) => col.SqlTypeName switch
    {
        "nvarchar" or "nchar" or "varchar" or "char" => col.MaxLength < 0 ? $"{col.SqlTypeName}(max)" : $"{col.SqlTypeName}({col.CharacterMaxLength})",
        "decimal" or "numeric" => $"{col.SqlTypeName}({col.Precision},{col.Scale})",
        _ => col.SqlTypeName
    };
}
