using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Services;
using ErpWeb.Model.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using static ErpWeb.Core.Purchase.PoSupplierPerformanceSection;

namespace ErpWeb.Core.Purchase;

public sealed partial class PoSupplierPerformanceService(
    IDbContextFactory<AppDbContext> dbFactory,
    IInventoryTenantContext tenant,
    ICurrentUserService currentUser,
    IAccessRightService access,
    ICurrentDateService dates,
    IProcurementApprovalGuard approval,
    IPurchaseSourcingFeatureGuard sourcing,
    IOptions<PoOrderOptions> orderOptions,
    IDataProtectionProvider protection,
    ILogger<PoSupplierPerformanceService> logger) : IPoSupplierPerformanceService
{
    private const int MaxSourceRows = 20_000;
    private const int MaxRows = 50_000;
    private const int MaxGuardedRevisions = 250;
    private const int KeyBatchSize = 500;
    private const string GateMenu = MenuCodes.PurchaseSupplierTransaction;
    private const string StaleMessage = "The evidence changed or expired. Refresh the inquiry.";
    private static readonly HashSet<string> KnownMenus = [GateMenu];
    private static readonly string[] DeliveryMenus = [MenuCodes.PurchaseDeliveryPerformance, MenuCodes.PurchaseOrder, MenuCodes.InventoryGoodsReceipt];
    private static readonly string[] ReturnMenus = [MenuCodes.InventoryVendorReturn, MenuCodes.PurchaseOrder, MenuCodes.InventoryGoodsReceipt];
    private static readonly string[] InvoicePriceMenus = [MenuCodes.PurchasePriceAnalysis, MenuCodes.PurchasePriceHistory,
        MenuCodes.PurchaseInvoice, MenuCodes.PurchaseCreditNote];
    private static readonly string[] ListPriceMenus = [MenuCodes.PurchasePriceAnalysis, MenuCodes.PurchaseVendorByItem];
    private static readonly string[] OrderPriceMenus = [MenuCodes.PurchasePriceAnalysis, MenuCodes.PurchaseOrder];
    private static readonly string[] RfqPriceMenus = [MenuCodes.PurchaseSourcing, MenuCodes.PurchasePriceAnalysis];
    private static readonly string[] CheckedMenus = [GateMenu, .. DeliveryMenus, .. ReturnMenus, .. InvoicePriceMenus, .. ListPriceMenus,
        .. RfqPriceMenus, MenuCodes.PurchaseOrderOutstanding, MenuCodes.QualityInquiry, MenuCodes.QualityWorkbench,
        MenuCodes.PurchaseSupplierProfile, MenuCodes.PurchaseDebitNote];
    private static readonly string[] CheckedPermissions = [PermissionCodes.Access, PermissionCodes.ViewCost, PermissionCodes.Export, PermissionCodes.Print];
    private readonly IDataProtector _tokens = protection.CreateProtector("ErpWeb.Purchase.SupplierPerformance.v1");
    private readonly SemaphoreSlim _readGate = new(1);

    public Task<IvMasterOperationResult<PoSupplierPerformanceSummary>> GetSupplierAsync(
        PoSupplierPerformanceQuery query, CancellationToken cancellationToken = default) =>
        ReadSummaryAsync(query with { Mode = PoSupplierPerformanceMode.BySupplier }, cancellationToken);

    public Task<IvMasterOperationResult<PoSupplierPerformanceSummary>> CompareItemAsync(
        PoSupplierPerformanceQuery query, CancellationToken cancellationToken = default) =>
        ReadSummaryAsync(query with { Mode = PoSupplierPerformanceMode.ByItem }, cancellationToken);

    public Task<IvMasterOperationResult<PoSupplierPerformancePage>> GetDetailsAsync(
        PoSupplierPerformanceQuery query, string evidenceToken, string supplierKey,
        PoSupplierPerformanceSection section, PoSupplierPerformanceMetric? metric, int skip, int take, DateTime? month = null,
        string? trendUnit = null, CancellationToken cancellationToken = default) =>
        ReadAsync(query, evidenceToken, (normalized, gate, result, token) =>
        {
            if (skip < 0 || take is < 1 or > 200 || string.IsNullOrWhiteSpace(supplierKey) ||
                !Enum.IsDefined(section) || (metric.HasValue && !Enum.IsDefined(metric.Value)) ||
                (trendUnit is not null && (!month.HasValue || section is not (InvoicePrices or PurchaseHistory))))
            {
                return IvMasterOperationResult<PoSupplierPerformancePage>.Fail(IvMasterErrorCode.Validation, "Invalid evidence selection.");
            }
            if (!result.Candidates.TryGetValue(supplierKey, out var candidate) || !candidate.Sections.TryGetValue(section, out var data))
            {
                return IvMasterOperationResult<PoSupplierPerformancePage>.Fail(IvMasterErrorCode.NotFound, "No matching evidence.");
            }
            if (data.State == PoSupplierPerformanceState.Restricted)
            {
                return IvMasterOperationResult<PoSupplierPerformancePage>.Fail(IvMasterErrorCode.AccessDenied, "Not authorized.");
            }
            var rows = data.Rows.Where(row => (!metric.HasValue || row.Metrics.Contains(metric.Value))
                && (trendUnit is null || row.TrendUnit == trendUnit)
                && (!month.HasValue || ((row.PeriodDate ?? row.Date) is DateTime date && Month(date) == Month(month.Value)))).ToArray();
            return IvMasterOperationResult<PoSupplierPerformancePage>.Ok(new(rows.Length, rows.Skip(skip).Take(take).ToArray()));
        }, cancellationToken, requiresToken: true);

    public Task<IvMasterOperationResult<PoSupplierPerformanceExportData>> GetExportAsync(
        PoSupplierPerformanceExportRequest request, CancellationToken cancellationToken = default) =>
        ReadAsync(request.Query, request.EvidenceToken, (normalized, gate, result, token) =>
        {
            var sections = request.Sections?.Distinct().Order().ToArray() ?? [];
            var summary = MakeSummary(normalized, gate, result, token);
            var allowed = FileSections(request.Format, summary);
            if (sections.Length == 0 || !sections.All(allowed.Contains))
            {
                return IvMasterOperationResult<PoSupplierPerformanceExportData>.Fail(
                    IvMasterErrorCode.AccessDenied, "One or more selected sections cannot be exported.");
            }
            var selected = sections.ToHashSet();
            var evidence = sections.Select(section => new PoSupplierPerformanceExportSection(section,
                result.Candidates.Values.Where(candidate => candidate.Sections.ContainsKey(section))
                    .SelectMany(candidate => candidate.Sections[section].Rows).ToArray())).ToArray();
            var rows = evidence.Sum(section => section.Rows.Count);
            var suppliers = summary.Suppliers.Select(candidate => candidate with
            {
                Name = selected.Contains(SupplierProfile) ? candidate.Name : candidate.SupplierCode ?? candidate.Name,
                Sections = candidate.Sections.Where(section => selected.Contains(section.Section)).ToArray()
            }).Where(candidate => candidate.Sections.Any(section => section.State == PoSupplierPerformanceState.Available)).ToArray();
            var trends = summary.Trends.Where(trend => selected.Contains(trend.Section)).ToArray();
            if (rows + suppliers.Sum(candidate => candidate.Sections.Sum(section => Math.Max(1, section.Figures.Count)
                    + (section.Grade?.Components.Count ?? 0))) + trends.Sum(trend => Math.Max(1, trend.Figures.Count)) > MaxRows)
            {
                return IvMasterOperationResult<PoSupplierPerformanceExportData>.Fail(
                    IvMasterErrorCode.Validation, "Too much evidence to export. Narrow the selection.");
            }
            return IvMasterOperationResult<PoSupplierPerformanceExportData>.Ok(new(summary with
            {
                Suppliers = suppliers, Trends = trends, ExcelSections = [], PdfSections = []
            }, evidence));
        }, cancellationToken, requiresToken: true);

    public async Task<bool> RevalidateExportAsync(
        PoSupplierPerformanceExportRequest request, CancellationToken cancellationToken = default)
    {
        await _readGate.WaitAsync(cancellationToken);
        try
        {
            var gate = await CaptureGateAsync(cancellationToken);
            var proof = ReadProof(request.EvidenceToken);
            var allowed = request.Format == PoSupplierPerformanceFileType.Excel ? proof?.ExcelSections : proof?.PdfSections;
            return gate is not null && proof is not null && proof.ExpiresAt > DateTimeOffset.UtcNow
                && TryNormalize(request.Query, gate.Today, out var normalized)
                && MatchesGate(proof, normalized, gate)
                && allowed is not null && request.Sections is { Count: > 0 } && request.Sections.All(allowed.Contains)
                && gate.Can(GateMenu, PermissionCodes.Export)
                && (request.Format == PoSupplierPerformanceFileType.Excel
                    || (request.Format == PoSupplierPerformanceFileType.Pdf && gate.Can(GateMenu, PermissionCodes.Print)));
        }
        finally
        {
            _readGate.Release();
        }
    }

    private Task<IvMasterOperationResult<PoSupplierPerformanceSummary>> ReadSummaryAsync(
        PoSupplierPerformanceQuery query, CancellationToken cancellationToken) =>
        ReadAsync(query, null, (normalized, gate, result, token) =>
            IvMasterOperationResult<PoSupplierPerformanceSummary>.Ok(MakeSummary(normalized, gate, result, token)),
            cancellationToken);

    private async Task<IvMasterOperationResult<TResult>> ReadAsync<TResult>(
        PoSupplierPerformanceQuery query, string? evidenceToken,
        Func<PoSupplierPerformanceQuery, Gate, Dataset, string, IvMasterOperationResult<TResult>> project,
        CancellationToken cancellationToken, bool requiresToken = false)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(10));
        var ct = budget.Token;
        var entered = false;
        try
        {
            await _readGate.WaitAsync(ct);
            entered = true;
            var gate = await CaptureGateAsync(ct);
            if (gate is null)
                return IvMasterOperationResult<TResult>.Fail(IvMasterErrorCode.AccessDenied, "Not authorized.");
            if (!TryNormalize(query, gate.Today, out var normalized))
                return IvMasterOperationResult<TResult>.Fail(IvMasterErrorCode.Validation, "Choose a valid supplier or item, date range and scenario.");

            var proof = requiresToken ? ReadProof(evidenceToken) : null;
            if (requiresToken)
            {
                if (proof is null || proof.ExpiresAt <= DateTimeOffset.UtcNow)
                    return IvMasterOperationResult<TResult>.Fail(IvMasterErrorCode.Concurrency, StaleMessage);
                if (!MatchesGate(proof, normalized, gate))
                    return IvMasterOperationResult<TResult>.Fail(IvMasterErrorCode.AccessDenied, "Authorization or inquiry scope changed.");
            }

            var result = await ReadConsistentAsync(normalized, gate, ct);
            var confirmed = await CaptureGateAsync(ct);
            if (confirmed is null || confirmed.ScopeKey != gate.ScopeKey || confirmed.Signature != gate.Signature)
                return IvMasterOperationResult<TResult>.Fail(IvMasterErrorCode.AccessDenied, "Authorization or inquiry scope changed.");

            var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(result.Fingerprint())));
            if (proof is not null && proof.Digest != digest)
                return IvMasterOperationResult<TResult>.Fail(IvMasterErrorCode.Concurrency, StaleMessage);

            var permittedFiles = MakeSummary(normalized, gate, result, string.Empty);
            var token = evidenceToken ?? _tokens.Protect(JsonSerializer.Serialize(new EvidenceProof(
                normalized, gate.ScopeKey, gate.Signature, digest, DateTimeOffset.UtcNow.AddMinutes(15),
                permittedFiles.ExcelSections, permittedFiles.PdfSections)));
            return project(normalized, gate, result, token);
        }
        catch (ReadLimitException)
        {
            return IvMasterOperationResult<TResult>.Fail(IvMasterErrorCode.Validation, "Too much evidence. Narrow the selection.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return IvMasterOperationResult<TResult>.Fail(IvMasterErrorCode.Concurrency, "The inquiry timed out. Narrow the selection and retry.");
        }
        catch (Exception ex) when (ex is System.Data.Common.DbException or InvalidOperationException)
        {
            logger.LogWarning(ex, "Supplier performance evidence could not be read.");
            return IvMasterOperationResult<TResult>.Fail(IvMasterErrorCode.Concurrency, "Evidence is temporarily unavailable. Refresh the inquiry.");
        }
        finally
        {
            if (entered) _readGate.Release();
        }
    }

    private async Task<Dataset> ReadConsistentAsync(PoSupplierPerformanceQuery query, Gate gate, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            db.Database.SetCommandTimeout(10);
            try
            {
                var snapshot = db.Database.IsSqlServer()
                    && await db.Database.SqlQueryRaw<int>(
                        "SELECT CAST(snapshot_isolation_state AS int) AS [Value] FROM sys.databases WHERE database_id = DB_ID()")
                        .SingleOrDefaultAsync(ct) == 1;
                await using var transaction = await db.Database.BeginTransactionAsync(
                    snapshot ? IsolationLevel.Snapshot : IsolationLevel.Serializable, ct);
                var dataset = new Dataset();
                if (query.SourcingId.HasValue)
                    query = await ReadRfqAsync(db, query, gate, dataset, ct);
                else if (query.Origin == PoSupplierPerformanceOrigin.Rfq)
                    dataset.States[RfqOffers] = PoSupplierPerformanceState.NotApplicable;
                await ReadOrderEvidenceAsync(db, query, gate, dataset, ct);
                await ReadQualityAsync(db, query, gate, dataset, ct);
                await ReadPriceEvidenceAsync(db, query, gate, dataset, ct);
                await ReadProfilesAsync(db, query, gate, dataset, ct);
                FinishCandidates(query, gate, dataset);
                await transaction.CommitAsync(ct);
                return dataset;
            }
            catch (SqlException ex) when (attempt == 0 && (ex.Number is 1205 or 3951 or 3952 or 3956) && !ct.IsCancellationRequested)
            {
                logger.LogInformation("Retrying supplier evidence after SQL Server error {ErrorNumber}.", ex.Number);
            }
        }
    }

    private async Task<Gate?> CaptureGateAsync(CancellationToken ct)
    {
        await access.RefreshPermissionsAsync(ct);
        var scope = await IvInquiryScopeResolver.ResolveAsync(tenant, access, GateMenu, KnownMenus, ct);
        var actor = tenant.TryBranchScope();
        var user = currentUser.SubjectUid;
        if (!scope.Succeeded || actor is null || string.IsNullOrWhiteSpace(actor.UserId) || string.IsNullOrWhiteSpace(user) ||
            actor.CompanyCode != scope.CompanyCode || actor.BranchCode != scope.BranchCode)
        {
            return null;
        }

        var permissions = new HashSet<(string Menu, string Permission)>();
        foreach (var menu in CheckedMenus.Distinct(StringComparer.Ordinal))
        {
            foreach (var permission in CheckedPermissions)
            {
                if (await access.CanAsync(menu, permission, ct)) permissions.Add((menu, permission));
            }
        }
        return new Gate(actor, user, dates.Today.Date, permissions);
    }

    private static bool TryNormalize(PoSupplierPerformanceQuery query, DateTime today, out PoSupplierPerformanceQuery normalized)
    {
        var through = query.DateTo?.Date ?? today;
        if (through < new DateTime(1901, 1, 1) || through > today)
        {
            normalized = query;
            return false;
        }
        var from = query.DateFrom?.Date ?? through.AddMonths(-12);
        normalized = query with
        {
            SupplierCode = Clean(query.SupplierCode),
            ItemCode = Clean(query.ItemCode),
            DateFrom = from, DateTo = through,
            RequestedUom = Clean(query.RequestedUom),
            Currency = Clean(query.Currency),
            RequiredDate = query.RequiredDate?.Date,
            PreferredTerm = Clean(query.PreferredTerm)
        };
        var rfq = query.SourcingId.HasValue || query.SourcingLineId.HasValue;
        return Enum.IsDefined(query.Mode) && Enum.IsDefined(query.Origin)
            && (query.Mode == PoSupplierPerformanceMode.ByItem ? normalized.ItemCode is not null : normalized.SupplierCode is not null)
            && (normalized.SupplierCode?.Length ?? 0) <= 60 && (normalized.ItemCode?.Length ?? 0) <= 60
            && (normalized.Currency?.Length ?? 0) <= 12 && (normalized.RequestedUom?.Length ?? 0) <= 24
            && (normalized.PreferredTerm?.Length ?? 0) <= 30
            && from <= through && from >= through.AddMonths(-12)
            && (query.RequestedQty is null or (> 0m and <= 999_999_999m))
            && (query.RequestedQty is null || normalized.RequestedUom is not null)
            && (!rfq || (query.SourcingId > 0 && query.SourcingLineId > 0 &&
                query.Mode == PoSupplierPerformanceMode.ByItem && query.Origin != PoSupplierPerformanceOrigin.PurchaseOrder));
    }

    private EvidenceProof? ReadProof(string? encoded)
    {
        if (string.IsNullOrWhiteSpace(encoded) || encoded.Length > 8192) return null;
        try
        {
            return JsonSerializer.Deserialize<EvidenceProof>(_tokens.Unprotect(encoded));
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException)
        {
            return null;
        }
    }

    private static bool MatchesGate(EvidenceProof proof, PoSupplierPerformanceQuery query, Gate gate) =>
        proof.Query == query && proof.ScopeKey == gate.ScopeKey && proof.Permissions == gate.Signature;

    private static PoSupplierPerformanceSummary MakeSummary(
        PoSupplierPerformanceQuery query, Gate gate, Dataset data, string token)
    {
        var candidates = data.Candidates.Values.OrderBy(candidate => candidate.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(candidate => candidate.Key, StringComparer.Ordinal).Select(candidate => new PoSupplierPerformanceCandidate(
                candidate.Key, candidate.SupplierCode, candidate.Name,
                Enum.GetValues<PoSupplierPerformanceSection>().Select(section =>
                    candidate.Sections.TryGetValue(section, out var sectionData)
                        ? new PoSupplierPerformanceSectionSummary(section, sectionData.State, sectionData.Figures,
                            sectionData.Rows.Count, sectionData.Note) { Grade = sectionData.Grade }
                        : new PoSupplierPerformanceSectionSummary(section, data.StateFor(section), [], 0)).ToArray())).ToArray();
        var available = Enum.GetValues<PoSupplierPerformanceSection>()
            .Where(section => CanExport(gate, data, section)).ToArray();
        var excel = gate.Can(GateMenu, PermissionCodes.Export) ? available : [];
        var pdf = gate.Can(GateMenu, PermissionCodes.Print) ? excel : [];
        return new PoSupplierPerformanceSummary(query, gate.Branch, gate.Today, DateTimeOffset.UtcNow,
            candidates, data.OrderedTrends(), token, excel, pdf) { EffectiveScenario = data.EffectiveQuery };
    }

    private static bool CanExport(Gate gate, Dataset result, PoSupplierPerformanceSection section)
    {
        var present = result.Candidates.Values.Where(candidate => candidate.Sections.ContainsKey(section))
            .Select(candidate => candidate.Sections[section]).ToArray();
        return present.Any(data => data.State == PoSupplierPerformanceState.Available)
            && present.All(data => data.State is not (PoSupplierPerformanceState.Restricted or PoSupplierPerformanceState.Incomplete
                    or PoSupplierPerformanceState.Unavailable) && gate.All(PermissionCodes.Export, data.SourceMenus));
    }

    private static IReadOnlyList<PoSupplierPerformanceSection> FileSections(
        PoSupplierPerformanceFileType format, PoSupplierPerformanceSummary summary) => format switch
    {
        PoSupplierPerformanceFileType.Excel => summary.ExcelSections,
        PoSupplierPerformanceFileType.Pdf => summary.PdfSections,
        _ => []
    };

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToUpperInvariant();

    private static async Task<List<T>> BoundedAsync<T>(IQueryable<T> source, Dataset dataset, CancellationToken ct)
    {
        var rows = await source.Take(MaxSourceRows + 1).ToListAsync(ct);
        dataset.Count(rows.Count);
        return rows;
    }

    private static string CostOriginMenu(PoSupplierPerformanceQuery query) =>
        query.Origin == PoSupplierPerformanceOrigin.PurchaseOrder ? MenuCodes.PurchaseOrder : GateMenu;

    private sealed record EvidenceProof(
        PoSupplierPerformanceQuery Query, string ScopeKey, string Permissions, string Digest, DateTimeOffset ExpiresAt,
        IReadOnlyList<PoSupplierPerformanceSection> ExcelSections, IReadOnlyList<PoSupplierPerformanceSection> PdfSections);

    private sealed class Gate(InventoryTenantScope scope, string subject, DateTime today,
        IReadOnlySet<(string Menu, string Permission)> permissions)
    {
        public string Company => scope.CompanyCode;
        public string Branch => scope.BranchCode!;
        public string User => scope.UserId;
        public DateTime Today => today;
        public string ScopeKey { get; } = JsonSerializer.Serialize(new[] { subject, scope.UserId, scope.CompanyCode,
            scope.BranchCode, scope.LocationCode, today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) });
        public string Signature { get; } = string.Join("|", permissions.OrderBy(right => right.Menu, StringComparer.Ordinal)
            .ThenBy(right => right.Permission, StringComparer.Ordinal).Select(right => $"{right.Menu}/{right.Permission}"));

        public bool Can(string menu, string permission) => permissions.Contains((menu, permission));
        public bool All(string permission, IEnumerable<string> menus) => menus.All(menu => Can(menu, permission));
        public bool Read(params string[] menus) => All(PermissionCodes.Access, menus);
        public bool Cost(PoSupplierPerformanceQuery query, IEnumerable<string> menus) =>
            menus.All(menu => Can(menu, PermissionCodes.Access) && Can(menu, PermissionCodes.ViewCost))
            && (CostOriginMenu(query) == GateMenu || (Read(CostOriginMenu(query)) && Can(CostOriginMenu(query), PermissionCodes.ViewCost)));
    }

    private sealed class Dataset
    {
        private int _count;
        public SortedDictionary<string, Candidate> Candidates { get; } = new(StringComparer.Ordinal);
        public Dictionary<PoSupplierPerformanceSection, PoSupplierPerformanceState> States { get; } = [];
        public List<PoSupplierPerformanceTrend> Trends { get; } = [];
        public List<string> SourceVersions { get; } = [];
        public HashSet<(string No, short Release)> GuardedOrders { get; } = [];
        public Dictionary<(string No, short Release), bool> OrderReads { get; } = [];
        public Dictionary<(string No, short Release), bool> ReceiptReads { get; } = [];
        public PoSupplierPerformanceQuery? EffectiveQuery { get; set; }

        public void Count(int count)
        {
            _count += count;
            if (count > MaxSourceRows || _count > MaxRows) throw new ReadLimitException();
        }

        public Candidate Supplier(string code, string? name = null) => Get("S:" + Clean(code), code.Trim(), name);
        public Candidate AdHoc(long id, string name) => Get($"R:{id}", null, name);

        private Candidate Get(string key, string? code, string? name)
        {
            if (!Candidates.TryGetValue(key, out var candidate))
                Candidates.Add(key, candidate = new Candidate(key, code, name ?? code ?? key));
            return candidate;
        }

        public PoSupplierPerformanceState StateFor(PoSupplierPerformanceSection section) =>
            States.GetValueOrDefault(section, PoSupplierPerformanceState.NoData);

        public PoSupplierPerformanceTrend[] OrderedTrends() => Trends.OrderBy(trend => trend.SupplierKey, StringComparer.Ordinal)
            .ThenBy(trend => trend.Section).ThenBy(trend => trend.Month).ToArray();

        public object Fingerprint() => new
        {
            EffectiveQuery,
            States = States.OrderBy(state => state.Key),
            Candidates = Candidates.Values.Select(candidate => new
            {
                candidate.Key, candidate.SupplierCode, candidate.Name,
                Sections = candidate.Sections.OrderBy(pair => pair.Key)
            }),
            Trends = OrderedTrends(),
            SourceVersions = SourceVersions.Order(StringComparer.Ordinal)
        };
    }

    private sealed class Candidate(string key, string? supplierCode, string name)
    {
        public string Key { get; } = key;
        public string? SupplierCode { get; } = supplierCode;
        public string Name { get; set; } = name;
        public bool? Active { get; set; }
        public string? Term { get; set; }
        public PoSupplierPerformanceCalc.Evidence Otif { get; set; }
        public PoSupplierPerformanceCalc.Evidence QualityScore { get; set; }
        public PoSupplierPerformanceCalc.Evidence ReturnScore { get; set; }
        public int DistinctOrders { get; set; }
        public Dictionary<PoSupplierPerformanceSection, SectionData> Sections { get; } = [];
        public Dictionary<PoSupplierPerformanceSection, PoSupplierPerformanceCalc.OfferEvidence> Offers { get; } = [];
    }

    private sealed record SectionData(
        PoSupplierPerformanceState State, IReadOnlyList<PoSupplierPerformanceFigure> Figures,
        IReadOnlyList<PoSupplierPerformanceEvidence> Rows, IReadOnlyList<string> SourceMenus, string? Note = null,
        PoSupplierPerformanceGrade? Grade = null);

    private sealed class ReadLimitException : Exception;
}
