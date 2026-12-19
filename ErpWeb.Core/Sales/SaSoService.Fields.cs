using System.Collections.Immutable;
using System.Text.Json;
using ErpWeb.Core.Extensions;
using ErpWeb.Extensions.Abstractions;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Extensions;
using ErpWeb.Model.Entities.Sales;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ErpWeb.Core.Sales;

public sealed partial class SaSoService
{
    private readonly ISoExtensionFieldAuthority? _soFieldAuthority;
    private sealed record FieldChange(SoExtensionFieldSpec Spec, SoExtensionFieldValue? Value);
    private sealed record FieldPin(ImmutableArray<SoExtensionFieldSpec> Specs, SaSoOperationResult? Error);

    private static ExtensionSaveRejectedException RejectField(string message, string field = "SoFields") =>
        new(new Dictionary<string, string> { [field] = message }, Guid.NewGuid());

    private async Task<ImmutableArray<SoExtensionFieldSpec>> ReadFieldAuthorityAsync(UserContext context, CancellationToken ct, bool strict)
    {
        if (_soFieldAuthority is null) return [];
        try
        {
            var specs = await _soFieldAuthority.ReadAsync(context.CompanyCode!, context.BranchCode!, ct);
            if (specs.IsDefault || specs.Length > SoExtensionFieldContract.MaximumFields
                || specs.Any(s => s is null || !SoExtensionFieldContract.ValidDefinition(s.Definition)
                    || string.IsNullOrWhiteSpace(s.ExtensionId) || s.ExtensionId.Length > 80
                    || string.IsNullOrWhiteSpace(s.PackageVersion) || s.PackageVersion.Length > 40
                    || s.CatalogueSha256 is not { Length: 64 } || !s.CatalogueSha256.All(Uri.IsHexDigit)
                    || s.ExpectedCompanyCode != context.CompanyCode || s.ExpectedBranchCode != context.BranchCode)
                || specs.Select(s => (s.ExtensionId, s.Definition.FieldId)).Distinct().Count() != specs.Length)
                throw new InvalidOperationException("Invalid SO field authority.");
            return specs;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            // No value data in diagnostics. Never allow a patch when authority is unavailable.
            _logger.LogWarning("SO field authority unavailable. Company={Company} Branch={Branch}", context.CompanyCode, context.BranchCode);
            if (strict) throw RejectField("Custom field permissions or release could not be verified. Reload and try again.");
            return [];
        }
    }

    // Metadata authority is pinned before opening/locking the owner context, just like Gate 3.
    // Its version applies to this operation only. No independent field persistence is involved.
    private async Task<FieldPin> PinSoFieldAuthorityAsync(SaSoSaveRequest request, UserContext context, CancellationToken ct)
    {
        if (request.SoFieldPatches is not { Count: > 0 }) return new([], null);
        try
        {
            if (request.SoFieldPatches.Count > SoExtensionFieldContract.MaximumFields)
                throw RejectField("Too many custom field changes.");
            return new(await ReadFieldAuthorityAsync(context, ct, strict: true), null);
        }
        catch (ExtensionSaveRejectedException ex) { return new([], SaSoOperationResult.FailValidation(ex.Message, ex.Errors)); }
    }

    private static IReadOnlyList<FieldChange> ValidateFieldChanges(SaSoSaveRequest request, UserContext context,
        short? sourceRevision, IReadOnlyList<AdSoExtensionFieldValue> existing, ImmutableArray<SoExtensionFieldSpec> authority)
    {
        var patches = request.SoFieldPatches;
        if (patches is null || patches.Count == 0) return [];
        if (patches.Count > SoExtensionFieldContract.MaximumFields || patches.Any(p => p is null)
            || patches.Select(p => (p.ExtensionId, p.FieldId)).Distinct().Count() != patches.Count)
            throw RejectField("Invalid or duplicate custom field changes.");
        if (sourceRevision.HasValue && request.CustRel != sourceRevision)
            throw RejectField("The custom field source revision changed. Reload the Sales Order.");
        var changes = new List<FieldChange>(patches.Count);
        foreach (var patch in patches)
        {
            var spec = authority.SingleOrDefault(s => s.ExtensionId == patch.ExtensionId && s.Definition.FieldId == patch.FieldId);
            if (spec is null || spec.PackageVersion != patch.PackageVersion || spec.CatalogueSha256 != patch.CatalogueSha256
                || spec.Definition.BehaviorVersion != patch.BehaviorVersion || spec.GlobalVersion != patch.GlobalVersion
                || spec.CompanyVersion != patch.CompanyVersion || patch.ExpectedCompanyCode != context.CompanyCode
                || patch.ExpectedBranchCode != context.BranchCode)
                throw RejectField("Custom field configuration changed or is no longer enabled. Reload the Sales Order.");
            var old = existing.SingleOrDefault(v => v.ExtensionId == spec.ExtensionId && v.FieldId == spec.Definition.FieldId);
            if (old is not null && !Compatible(old, spec))
                throw RejectField("This historical custom field is read-only. Contact the administrator.");
            if (!SoExtensionFieldContract.ValidValue(spec.Definition, patch.Value))
                throw RejectField($"{spec.Definition.Label}: enter a valid {spec.Definition.Kind.ToString().ToLowerInvariant()} value or clear the field.", FieldErrorKey(spec));
            changes.Add(new(spec, patch.Value));
        }
        var keys = existing.Select(v => (v.ExtensionId, v.FieldId)).ToHashSet();
        foreach (var change in changes)
        {
            var key = (change.Spec.ExtensionId, change.Spec.Definition.FieldId);
            if (change.Value is null) keys.Remove(key); else keys.Add(key);
        }
        if (keys.Count > SoExtensionFieldContract.MaximumStoredFields)
            throw RejectField("Too many retained custom fields. Contact the administrator.");
        return changes;
    }

    private static string FieldErrorKey(SoExtensionFieldSpec spec) => $"SoField.{spec.ExtensionId}.{spec.Definition.FieldId}";
    private static bool Compatible(AdSoExtensionFieldValue row, SoExtensionFieldSpec spec) =>
        row.BehaviorVersion == spec.Definition.BehaviorVersion && row.Kind == spec.Definition.Kind.ToString()
        && row.Label == spec.Definition.Label && SoExtensionFieldContract.ValidValue(spec.Definition, ToValue(row));
    private static SoExtensionFieldValue ToValue(AdSoExtensionFieldValue row) => new(row.TextValue, row.BooleanValue, row.DateValue, row.DecimalValue);

    private static IQueryable<AdSoExtensionFieldValue> FieldRows(AppDbContext db, SaSo owner) => db.AdSoExtensionFieldValues
        .Where(v => v.CompanyCode == owner.CompanyCode && v.BranchCode == owner.BranchCode && v.SoNo == owner.SoNo && v.CustRel == owner.CustRel);

    private static async Task<List<AdSoExtensionFieldValue>> LoadFieldRowsAsync(AppDbContext db, SaSo owner, bool tracking, CancellationToken ct)
    {
        var query = FieldRows(db, owner);
        var rows = await (tracking ? query : query.AsNoTracking()).Take(SoExtensionFieldContract.MaximumStoredFields + 1).ToListAsync(ct);
        if (rows.Count > SoExtensionFieldContract.MaximumStoredFields)
            throw RejectField("Too many retained custom fields. Contact the administrator.");
        return rows;
    }

    private static async Task CheckNewFieldSchemaAsync(AppDbContext db, UserContext context, CancellationToken ct)
    {
        // Query full mapped columns on a scoped impossible owner key before numbering. Never interpret absent schema as empty.
        await db.AdSoExtensionFieldValues.AsNoTracking().Where(v => v.CompanyCode == context.CompanyCode
            && v.BranchCode == context.BranchCode && v.SoNo == "").Take(1).ToListAsync(ct);
    }

    private async Task<SaSoOperationResult> MapDocumentWithFieldsAsync(AppDbContext db, UserContext context, SaSo owner,
        IReadOnlyList<SaSo> revisions, IReadOnlyList<SaSoDeliveryRequestTrace> deliveryRequests,
        IReadOnlyDictionary<string, SaSoProductionDemandInfo> productionInfo, bool currentRequested, CancellationToken ct)
    {
        try
        {
            var rows = await LoadFieldRowsAsync(db, owner, false, ct);
            var specs = owner.IsCurrent ? await ReadFieldAuthorityAsync(context, ct, strict: false) : [];
            var views = new List<SoExtensionFieldView>();
            foreach (var row in rows.OrderBy(v => v.ExtensionId).ThenBy(v => v.FieldId))
            {
                if (!Enum.TryParse<SoExtensionFieldKind>(row.Kind, false, out var kind) || !Enum.IsDefined(kind))
                    throw RejectField("Stored custom field type is invalid. Contact the administrator.");
                var spec = specs.SingleOrDefault(s => s.ExtensionId == row.ExtensionId && s.Definition.FieldId == row.FieldId && Compatible(row, s));
                views.Add(new(row.ExtensionId, row.FieldId, row.Label, kind, ToValue(row), spec));
            }
            foreach (var spec in specs.Where(s => !rows.Any(r => r.ExtensionId == s.ExtensionId && r.FieldId == s.Definition.FieldId)))
                views.Add(new(spec.ExtensionId, spec.Definition.FieldId, spec.Definition.Label, spec.Definition.Kind, null, spec));
            // Owner rowversion protects every field change. Re-read it after fields to reject mixed snapshots.
            var head = await db.SaSos.AsNoTracking().Where(x => x.CompanyCode == owner.CompanyCode && x.BranchCode == owner.BranchCode
                && x.SoNo == owner.SoNo && x.CustRel == owner.CustRel).Select(x => new { x.RowVersion, x.IsCurrent }).SingleOrDefaultAsync(ct);
            if (head is null || !RowVersionsEqual(head.RowVersion, owner.RowVersion) || (currentRequested && !head.IsCurrent))
                return SaSoOperationResult.Fail("The Sales Order changed while loading. Reload before continuing.", SaSoErrorKind.Concurrency);
            var refreshedContext = ValidateUserContext();
            if (refreshedContext.Error is not null || refreshedContext.CompanyCode != context.CompanyCode
                || refreshedContext.BranchCode != context.BranchCode || refreshedContext.UserId != context.UserId)
                return SaSoOperationResult.Fail("The Sales Order tenant context changed. Reload before continuing.", SaSoErrorKind.Authorization);
            return SaSoOperationResult.OkDocument(MapDocument(owner, revisions, deliveryRequests, productionInfo, views));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            _logger.LogWarning("SO field storage could not be read. Company={Company} Branch={Branch}", context.CompanyCode, context.BranchCode);
            return SaSoOperationResult.Fail("Custom field storage is unavailable or inconsistent. Contact the administrator.", SaSoErrorKind.Unexpected);
        }
    }

    private static void AssertFieldTransaction(AppDbContext db)
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("SO custom fields require the owner transaction.");
    }

    private static AdSoExtensionFieldValue NewFieldRow(SaSo owner, string extensionId, string fieldId, string user, DateTime now) => new()
    {
        CompanyCode = owner.CompanyCode, BranchCode = owner.BranchCode, SoNo = owner.SoNo, CustRel = owner.CustRel,
        ExtensionId = extensionId, FieldId = fieldId, CreatedBy = Truncate(user, 100), CreatedUtc = now,
        ModifiedBy = Truncate(user, 100), ModifiedUtc = now
    };

    private static void CopyFieldContent(AdSoExtensionFieldValue target, AdSoExtensionFieldValue source)
    {
        target.PackageVersion = source.PackageVersion; target.CatalogueSha256 = source.CatalogueSha256;
        target.BehaviorVersion = source.BehaviorVersion; target.Label = source.Label; target.Kind = source.Kind;
        target.TextValue = source.TextValue; target.BooleanValue = source.BooleanValue;
        target.DateValue = source.DateValue; target.DecimalValue = source.DecimalValue;
    }

    private static void SetFieldContent(AdSoExtensionFieldValue row, FieldChange change, string user, DateTime now)
    {
        var spec = change.Spec;
        row.PackageVersion = spec.PackageVersion; row.CatalogueSha256 = spec.CatalogueSha256;
        row.BehaviorVersion = spec.Definition.BehaviorVersion; row.Label = spec.Definition.Label; row.Kind = spec.Definition.Kind.ToString();
        row.TextValue = change.Value!.Text; row.BooleanValue = change.Value.Boolean;
        row.DateValue = change.Value.Date; row.DecimalValue = change.Value.Decimal;
        row.ModifiedBy = Truncate(user, 100); row.ModifiedUtc = now;
    }

    private static void AuditField(AppDbContext db, AdSoExtensionFieldValue row, string action, string user, DateTime now, Guid correlation, short? sourceRevision = null)
    {
        db.AdExtensionOperationAudits.Add(new()
        {
            OccurredUtc = now, ActorId = Truncate(user, 100), CompanyCode = row.CompanyCode, BranchScope = row.BranchCode,
            ExtensionId = row.ExtensionId, PackageVersion = row.PackageVersion, Action = action, Outcome = "SUCCESS",
            CorrelationId = correlation,
            AfterStateJson = JsonSerializer.Serialize(new { row.SoNo, row.CustRel, row.FieldId, row.BehaviorVersion, SourceRevision = sourceRevision })
        });
    }

    private static void ApplyFieldChanges(AppDbContext db, SaSo owner, IReadOnlyList<AdSoExtensionFieldValue> existing,
        IReadOnlyList<FieldChange> changes, string user, DateTime now)
    {
        AssertFieldTransaction(db);
        var correlation = Guid.NewGuid();
        foreach (var change in changes)
        {
            var row = existing.SingleOrDefault(v => v.ExtensionId == change.Spec.ExtensionId && v.FieldId == change.Spec.Definition.FieldId);
            if (change.Value is null)
            {
                if (row is not null) { AuditField(db, row, "SO_FIELD_CLEAR", user, now, correlation); db.AdSoExtensionFieldValues.Remove(row); }
                continue;
            }
            if (row is not null && ToValue(row) == change.Value) continue;
            if (row is null)
            {
                row = NewFieldRow(owner, change.Spec.ExtensionId, change.Spec.Definition.FieldId, user, now);
                db.AdSoExtensionFieldValues.Add(row);
            }
            SetFieldContent(row, change, user, now);
            AuditField(db, row, "SO_FIELD_SET", user, now, correlation);
        }
    }

    private static void CopyRevisionFields(AppDbContext db, SaSo revised, IReadOnlyList<AdSoExtensionFieldValue> source,
        IReadOnlyList<FieldChange> changes, string user, DateTime now)
    {
        AssertFieldTransaction(db);
        var correlation = Guid.NewGuid();
        var copied = new Dictionary<(string, string), AdSoExtensionFieldValue>();
        foreach (var old in source)
        {
            var row = NewFieldRow(revised, old.ExtensionId, old.FieldId, user, now);
            CopyFieldContent(row, old);
            copied.Add((row.ExtensionId, row.FieldId), row);
        }
        foreach (var change in changes)
        {
            var key = (change.Spec.ExtensionId, change.Spec.Definition.FieldId);
            if (change.Value is null)
            {
                if (copied.Remove(key, out var cleared)) AuditField(db, cleared, "SO_FIELD_CLEAR", user, now, correlation, source.First().CustRel);
                continue;
            }
            if (copied.TryGetValue(key, out var old) && ToValue(old) == change.Value) continue;
            var row = old ?? NewFieldRow(revised, key.Item1, key.Item2, user, now);
            SetFieldContent(row, change, user, now);
            copied[key] = row;
            AuditField(db, row, "SO_FIELD_SET", user, now, correlation);
        }
        foreach (var row in copied.Values)
        {
            var old = source.SingleOrDefault(v => v.ExtensionId == row.ExtensionId && v.FieldId == row.FieldId);
            if (old is not null && ToValue(old) == ToValue(row)) AuditField(db, row, "SO_FIELD_REVISION_COPY", user, now, correlation, old.CustRel);
            db.AdSoExtensionFieldValues.Add(row);
        }
    }

    private static async Task AuditDeletedFieldsAsync(AppDbContext db, SaSo owner, string user, CancellationToken ct)
    {
        AssertFieldTransaction(db);
        var rows = await LoadFieldRowsAsync(db, owner, true, ct);
        var correlation = Guid.NewGuid();
        foreach (var row in rows) AuditField(db, row, "SO_FIELD_DELETE", user, DateTime.UtcNow, correlation);
        // Exact owner FK cascades. No independent deletion or commit.
    }
}
