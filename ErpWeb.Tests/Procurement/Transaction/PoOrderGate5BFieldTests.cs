using System.Collections.Immutable;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Purchase;
using ErpWeb.Core.Services;
using ErpWeb.Extensions.Abstractions;
using ErpWeb.Extensions.Host;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Purchase;
using ErpWeb.Tests.Extensions;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace ErpWeb.Tests.Procurement.Transaction;

public partial class PoOrderServiceTests
{
    private sealed class Gate5BTestAuthority : IPoExtensionFieldAuthority
    {
        private readonly InstalledExtensionPackage _package = ExtensionGate5BFieldCatalogueTests.Registry().Packages[0];
        public bool Enabled = true;
        public long Version = 1;
        public ImmutableArray<PoExtensionFieldSpec> Specs => !Enabled ? [] : _package.PoFields.Select(d =>
            new PoExtensionFieldSpec(_package.ExtensionId, _package.PackageVersion, _package.PoFieldCatalogueSha256!, 1, Version, d, "DEMO", "HQ")).ToImmutableArray();
        public Task<ImmutableArray<PoExtensionFieldSpec>> ReadAsync(string companyCode, string branchCode, CancellationToken cancellationToken = default) =>
            Task.FromResult(companyCode == "DEMO" && branchCode == "HQ" ? Specs : []);
        public PoExtensionFieldPatch Patch(string id, SoExtensionFieldValue? value) => PatchFrom(Specs.Single(s => s.Definition.FieldId == id), value);
    }

    private static PoExtensionFieldPatch PatchFrom(PoExtensionFieldSpec s, SoExtensionFieldValue? value) =>
        new(s.ExtensionId, s.Definition.FieldId, s.PackageVersion, s.CatalogueSha256, s.Definition.BehaviorVersion,
            s.GlobalVersion, s.CompanyVersion, value, s.ExpectedCompanyCode, s.ExpectedBranchCode);

    private static SoExtensionFieldValue? PoField(PoOrderDocument doc, string id) => doc.PoFields.Single(v => v.FieldId == id).Value;

    private static PoOrderSaveRequest FieldEdit(PoOrderDocument doc, params PoExtensionFieldPatch[] patches)
    {
        var r = Request(doc.Lines, rowVersion: doc.RowVersion);
        r.PoFieldSourceRevision = doc.PoFieldSourceRevision;
        r.PoFieldPatches = patches;
        return r;
    }

    private static async Task<PoExtensionFieldAuthority> RealPoAuthorityAsync(IDbContextFactory<AppDbContext> factory)
    {
        var registry = ExtensionGate5BFieldCatalogueTests.Registry(); var installed = registry.Packages[0];
        await using (var db = factory.CreateDbContext())
        {
            if (!await db.AdExtensionCacheStates.AnyAsync(x => x.ScopeKey == "GLOBAL")) db.AdExtensionCacheStates.Add(new() { ScopeKey = "GLOBAL" });
            if (!await db.AdExtensionCacheStates.AnyAsync(x => x.ScopeKey == "DEMO")) db.AdExtensionCacheStates.Add(new() { ScopeKey = "DEMO" });
            db.AdExtensionPackages.Add(new() { ExtensionId = installed.ExtensionId, Version = installed.PackageVersion,
                HostContractVersion = installed.HostContractVersion, AssemblyName = installed.AssemblyName, AssemblyVersion = installed.AssemblyVersion,
                AssemblySha256 = installed.AssemblySha256, PackageStatus = "APPROVED" });
            db.AdExtensionActivations.Add(new() { CompanyCode = "DEMO", BranchScope = "*", ExtensionId = installed.ExtensionId, Version = installed.PackageVersion, IsEnabled = true });
            db.AdExtensionSettings.Add(new() { CompanyCode = "DEMO", BranchScope = "HQ", ExtensionId = installed.ExtensionId, Version = installed.PackageVersion,
                SettingKey = PoExtensionFieldContract.EnableSetting, Value = "true" });
            await db.SaveChangesAsync();
        }
        var scope = new Mock<ITenantScopeContext>(); scope.Setup(x => x.TryBranchScope()).Returns(new TenantScope { CompanyCode = "DEMO", BranchCode = "HQ", UserId = "user" });
        var user = new Mock<ICurrentUserService>(); user.SetupGet(x => x.IsAuthenticated).Returns(true);
        return new PoExtensionFieldAuthority(registry, new ExtensionPolicyReader(scope.Object, user.Object, registry, new ExtensionPolicyStore(factory)));
    }

    [Fact]
    public async Task Gate5B_actual_policy_owner_new_edit_revise_retire_cancel_and_copy()
    {
        var auth = await RealPoAuthorityAsync(_factory);
        var sut = CreateSut(poFieldAuthority: auth);
        var specs = (await sut.GetLookupsAsync()).Lookups!.PoFieldDefinitions;
        PoExtensionFieldPatch P(string id, SoExtensionFieldValue? value) => PatchFrom(specs.Single(s => s.Definition.FieldId == id), value);
        Assert.Equal(4, specs.Count);
        var request = Request(Line("A100", 2m, price: 25m));
        request.PoFieldPatches = [P("reference", new(Text: "PRIVATE-PO")), P("confirmed", new(Boolean: false)),
            P("date", new(Date: new DateOnly(2026, 12, 18))), P("metric", new(Decimal: 0m))];
        var result = await sut.SaveNewAsync(request); Assert.True(result.Succeeded, result.ErrorMessage);
        var doc = result.Document!;
        Assert.False(PoField(doc, "confirmed")!.Boolean!.Value);
        Assert.Equal(0m, PoField(doc, "metric")!.Decimal);
        var edit = FieldEdit(doc, P("reference", new(Text: "EDITED")), P("confirmed", null));
        var edited = await sut.UpdateAsync(doc.PoNo, edit); Assert.True(edited.Succeeded, edited.ErrorMessage);
        Assert.Equal(doc.Total, edited.Document!.Total);
        Assert.Null(PoField(edited.Document, "confirmed"));
        Assert.False(doc.RowVersion.SequenceEqual(edited.Document.RowVersion));
        Assert.False((await sut.UpdateAsync(doc.PoNo, edit)).Succeeded);
        var copy = await sut.CopyAsync(doc.PoNo); Assert.True(copy.Succeeded, copy.ErrorMessage);
        Assert.Empty(copy.Document!.PoFields); Assert.Empty(copy.Document.RowVersion); Assert.Null(copy.Document.PoFieldSourceRevision);
        var draft = (await sut.GetReviseDraftAsync(doc.PoNo)).Document!;
        Assert.Equal(2, draft.PoRelNo); Assert.Equal<short?>(1, draft.PoFieldSourceRevision);
        Assert.Equal(edited.Document.RowVersion, draft.RowVersion);
        var revise = FieldEdit(draft, P("reference", new(Text: "REV2"))); revise.RevisionReason = "Test revision";
        var revised = await sut.ReviseAsync(doc.PoNo, revise); Assert.True(revised.Succeeded, revised.ErrorMessage);
        Assert.Equal("REV2", PoField(revised.Document!, "reference")!.Text);
        var prior = (await sut.GetAsync(doc.PoNo, 1)).Document!;
        Assert.Equal("EDITED", PoField(prior, "reference")!.Text);
        Assert.Equal("CANCELLED", prior.Status); Assert.All(prior.PoFields, x => Assert.Null(x.Editable));
        await using (var db = _factory.CreateDbContext())
        {
            Assert.Equal(6, await db.AdPoExtensionFieldValues.CountAsync());
            Assert.Empty(await db.AdSoExtensionFieldValues.ToListAsync());
            Assert.Empty(await db.StockPostings.ToListAsync());
            Assert.Empty(await db.StockValuationFacts.ToListAsync());
            Assert.Empty(await db.WipItemBalLocs.ToListAsync());
            Assert.DoesNotContain(await db.AdExtensionOperationAudits.ToListAsync(), a => (a.AfterStateJson ?? "").Contains("PRIVATE-PO"));
            (await db.AdExtensionSettings.SingleAsync()).Value = "false";
            (await db.AdExtensionCacheStates.SingleAsync(x => x.ScopeKey == "DEMO")).CacheVersion++;
            await db.SaveChangesAsync();
        }
        Assert.False((await sut.UpdateAsync(doc.PoNo, FieldEdit(revised.Document!, P("reference", new(Text: "STALE"))))).Succeeded);
        var disabled = (await sut.GetAsync(doc.PoNo)).Document!;
        Assert.All(disabled.PoFields, x => Assert.Null(x.Editable));
        // Old callers without patches retain the stored values.
        var legacy = CreateSut();
        var legacyEdit = await legacy.UpdateAsync(doc.PoNo, FieldEdit(disabled));
        Assert.True(legacyEdit.Succeeded, legacyEdit.ErrorMessage);
        Assert.Equal("REV2", PoField(legacyEdit.Document!, "reference")!.Text);
        var cancel = await sut.CancelAsync(new PoOrderKeyedRequest { PoNo = doc.PoNo, PoRelNo = 2, RowVersion = legacyEdit.Document!.RowVersion });
        Assert.True(cancel.Succeeded, cancel.ErrorMessage);
        Assert.Equal("REV2", PoField((await sut.GetAsync(doc.PoNo, 2)).Document!, "reference")!.Text);
    }

    [Fact]
    public async Task Gate5B_PR_partial_consumption_audit_failure_and_exact_delete()
    {
        var auth = new Gate5BTestAuthority(); var sut = CreateSut(poFieldAuthority: auth);
        var pr = await SeedPrAsync(qty: 10m, status: PoPrStatuses.New);
        var request = Request(Line("A100", 6m, prNo: pr, prLine: 1));
        request.PoFieldPatches = [auth.Patch("reference", new(Text: "PR REF"))];
        await using (var db = _factory.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER Gate5BFailAudit BEFORE INSERT ON AdExtensionOperationAudit BEGIN SELECT RAISE(ABORT,'injected'); END;");
        Assert.False((await sut.SaveNewAsync(request)).Succeeded);
        Assert.Equal(0m, await LiveConsumedAsync(pr, 1)); Assert.Equal(PoPrStatuses.New, await GetPrStatusAsync(pr));
        await using (var db = _factory.CreateDbContext())
        {
            Assert.Empty(await db.PoOrders.ToListAsync()); Assert.Empty(await db.AdPoExtensionFieldValues.ToListAsync());
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER Gate5BFailAudit;");
        }
        var saved = await sut.SaveNewAsync(request); Assert.True(saved.Succeeded, saved.ErrorMessage);
        Assert.Equal(6m, await LiveConsumedAsync(pr, 1)); Assert.Equal(PoPrStatuses.PartiallyOrdered, await GetPrStatusAsync(pr));
        var doc = saved.Document!;
        var over = Request(Line("A100", 5m, prNo: pr, prLine: 1)); over.PoFieldPatches = [auth.Patch("reference", new(Text: "REJECT"))];
        Assert.False((await sut.SaveNewAsync(over)).Succeeded); Assert.Equal(6m, await LiveConsumedAsync(pr, 1));
        var wrong = FieldEdit(doc, auth.Patch("reference", new(Text: "WRONG"))); wrong.PoFieldSourceRevision = 2;
        Assert.False((await sut.UpdateAsync(doc.PoNo, wrong)).Succeeded);
        var denied = Access(); denied.Setup(x => x.CanAsync(MenuCodes.PurchaseOrder, PermissionCodes.Edit, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        Assert.False((await CreateSut(access: denied, poFieldAuthority: auth).UpdateAsync(doc.PoNo, FieldEdit(doc, auth.Patch("reference", null)))).Succeeded);
        var revisedDraft = (await sut.GetReviseDraftAsync(doc.PoNo)).Document!;
        var revise = FieldEdit(revisedDraft); revise.RevisionReason = "Keep PR quantity";
        await using (var db = _factory.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER Gate5BFailAudit BEFORE INSERT ON AdExtensionOperationAudit BEGIN SELECT RAISE(ABORT,'injected'); END;");
        Assert.False((await sut.ReviseAsync(doc.PoNo, revise)).Succeeded);
        Assert.Equal(6m, await LiveConsumedAsync(pr, 1));
        await using (var db = _factory.CreateDbContext())
        {
            Assert.Single(await db.PoOrders.ToListAsync()); Assert.Single(await db.AdPoExtensionFieldValues.ToListAsync());
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER Gate5BFailAudit;");
        }
        var deleted = await sut.DeleteAsync(new PoOrderKeyedRequest { PoNo = doc.PoNo, PoRelNo = 1, RowVersion = doc.RowVersion });
        Assert.True(deleted.Succeeded, deleted.ErrorMessage);
        await using (var db = _factory.CreateDbContext())
        {
            Assert.Empty(await db.AdPoExtensionFieldValues.ToListAsync());
            Assert.Contains(await db.AdExtensionOperationAudits.ToListAsync(), a => a.Action == "PO_FIELD_DELETE");
        }
        Assert.Equal(0m, await LiveConsumedAsync(pr, 1));
    }

    [Fact]
    public async Task Gate5B_approval_locked_patch_and_invalid_scope_are_rejected()
    {
        var auth = new Gate5BTestAuthority(); var sut = CreateSut(poFieldAuthority: auth);
        var create = Request(Line("A100", 1m)); create.PoFieldPatches = [auth.Patch("reference", new(Text: "ORIGINAL"))];
        var saved = await sut.SaveNewAsync(create); Assert.True(saved.Succeeded, saved.ErrorMessage);
        var doc = saved.Document!;
        var wrongScope = auth.Patch("reference", new(Text: "FOREIGN")) with { ExpectedBranchCode = "OTHER" };
        Assert.False((await sut.UpdateAsync(doc.PoNo, FieldEdit(doc, wrongScope))).Succeeded);
        var invalid = auth.Patch("metric", new(Decimal: 0.00001m));
        Assert.False((await sut.UpdateAsync(doc.PoNo, FieldEdit(doc, invalid))).Succeeded);
        await using (var db = _factory.CreateDbContext())
        {
            db.ProcurementApprovalInstances.Add(new() { CompanyCode = "DEMO", BranchCode = "HQ", DocType = ProcurementApprovalDocTypes.Po,
                DocNo = doc.PoNo, DocRev = 1, Cycle = 1, Status = ProcurementApprovalStatuses.Pending,
                Currency = "MYR", MaterialFingerprint = new string('A', 64), RowVersion = Guid.NewGuid().ToByteArray() });
            await db.SaveChangesAsync();
        }
        Assert.False((await sut.UpdateAsync(doc.PoNo, FieldEdit(doc, auth.Patch("reference", null)))).Succeeded);
        var current = (await sut.GetAsync(doc.PoNo)).Document!;
        Assert.Equal("ORIGINAL", PoField(current, "reference")!.Text);
        Assert.All(current.PoFields, f => Assert.Null(f.Editable));
    }

    [Fact]
    public async Task Gate5B_sourcing_rejects_patches_and_copy_starts_empty()
    {
        var auth = new Gate5BTestAuthority(); var sut = CreateSut(poFieldAuthority: auth);
        var beforeLock = 0; var beforeCommit = 0;
        var hook = new PoSourcingPoSaveHook
        {
            BeforeDocumentLocksAsync = (db, ct) => { beforeLock++; Assert.NotNull(db.Database.CurrentTransaction); return Task.FromResult<string?>(null); },
            BeforeCommitAsync = (db, header, lines, ct) => { beforeCommit++; Assert.NotNull(db.Database.CurrentTransaction); return Task.FromResult<string?>(null); }
        };
        var request = Request(Line("A100", 1m));
        request.PoFieldPatches = [auth.Patch("reference", new(Text: "NOT A SOURCING INPUT"))];
        Assert.False((await sut.SaveNewFromSourcingAsync(request, hook)).Succeeded);
        Assert.Equal(0, beforeLock); Assert.Equal(0, beforeCommit);
        request.PoFieldPatches = null;
        var saved = await sut.SaveNewFromSourcingAsync(request, hook);
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        Assert.Equal(1, beforeLock); Assert.Equal(1, beforeCommit);
        Assert.All(saved.Document!.PoFields, f => Assert.Null(f.Value));
        await using var db = _factory.CreateDbContext();
        Assert.Empty(await db.AdPoExtensionFieldValues.ToListAsync());
        Assert.Empty(await db.AdExtensionOperationAudits.ToListAsync());
    }

    [Fact]
    public async Task Gate5B_exact_owner_cascade_preserves_same_number_other_scope()
    {
        var auth = new Gate5BTestAuthority(); var sut = CreateSut(poFieldAuthority: auth);
        var request = Request(Line("A100", 1m));
        request.PoFieldPatches = [auth.Patch("reference", new(Text: "LOCAL"))];
        var saved = await sut.SaveNewAsync(request); Assert.True(saved.Succeeded, saved.ErrorMessage);
        var doc = saved.Document!;
        await using (var db = _factory.CreateDbContext())
        {
            var source = await db.AdPoExtensionFieldValues.AsNoTracking().SingleAsync();
            foreach (var key in new[] { ("OTHER", "HQ"), ("DEMO", "OTHER") })
            {
                db.PoOrders.Add(new() { CompanyCode = key.Item1, BranchCode = key.Item2, PoNo = doc.PoNo, PoRelNo = 1,
                    Status = "NEW", RowVersion = Guid.NewGuid().ToByteArray() });
                db.AdPoExtensionFieldValues.Add(new() { CompanyCode = key.Item1, BranchCode = key.Item2,
                    PoNo = doc.PoNo, PoRelNo = 1, ExtensionId = source.ExtensionId, FieldId = source.FieldId,
                    PackageVersion = source.PackageVersion, CatalogueSha256 = source.CatalogueSha256, BehaviorVersion = source.BehaviorVersion,
                    Label = source.Label, Kind = source.Kind, TextValue = "FOREIGN", CreatedBy = "test", ModifiedBy = "test",
                    CreatedUtc = DateTime.UtcNow, ModifiedUtc = DateTime.UtcNow });
            }
            await db.SaveChangesAsync();
        }
        Assert.Equal("LOCAL", PoField((await sut.GetAsync(doc.PoNo)).Document!, "reference")!.Text);
        var deleted = await sut.DeleteAsync(new PoOrderKeyedRequest { PoNo = doc.PoNo, PoRelNo = 1, RowVersion = doc.RowVersion });
        Assert.True(deleted.Succeeded, deleted.ErrorMessage);
        await using var verify = _factory.CreateDbContext();
        var foreign = await verify.AdPoExtensionFieldValues.ToListAsync();
        Assert.Equal(2, foreign.Count); Assert.All(foreign, f => Assert.Equal("FOREIGN", f.TextValue));
    }

    [LocalExtensionSqlFact]
    public async Task Gate5B_SQL_scratch_DDL_number_audit_PR_and_competing_edits()
    {
        await using var scratch = await ExtensionGate3SqlScratch.CreateAsync();
        await SeedExtensionCommercialMastersAsync(scratch);
        var pr = await SeedExtensionCommercialPrAsync(scratch, 10m, PoPrStatuses.New);
        await scratch.ExecuteAsync("DROP TABLE dbo.AdPoExtensionFieldValue;");
        var ddl = await File.ReadAllTextAsync(Path.Combine(ExtensionArchitectureBoundaryTests.Root(), "scripts", "create-extension-po-fields.sql"));
        await scratch.ExecuteAsync(ddl); await scratch.ExecuteAsync(ddl);
        var auth = await RealPoAuthorityAsync(scratch);
        var spec = (await auth.ReadAsync("DEMO", "HQ")).Single(x => x.Definition.FieldId == "reference");
        var numbers = new Gate3RealNumbering(InventoryTenantTestHelper.CreateTenantContext(location: "MAIN", userId: "user"));
        var sut = CreateSut(numbering: numbers, factory: scratch, dependencyFactory: scratch, poFieldAuthority: auth);
        var before = await scratch.SequenceAsync("PO");
        var request = Request(Line("A100", 6m, prNo: pr, prLine: 1)); request.PoFieldPatches = [PatchFrom(spec, new(Text: "ORIGINAL"))];
        await scratch.ExecuteAsync("CREATE TRIGGER dbo.Gate5BFailAudit ON dbo.AdExtensionOperationAudit AFTER INSERT AS BEGIN SET NOCOUNT ON; THROW 51391, 'Injected Gate 5B proof failure', 1; END;");
        Assert.False((await sut.SaveNewAsync(request)).Succeeded);
        Assert.Equal(before, await scratch.SequenceAsync("PO"));
        await using (var db = scratch.CreateDbContext())
        {
            Assert.Empty(await db.PoOrders.ToListAsync()); Assert.Empty(await db.AdPoExtensionFieldValues.ToListAsync());
            Assert.Equal(PoPrStatuses.New, (await db.PoPrs.SingleAsync()).Status);
        }
        await scratch.ExecuteAsync("DROP TRIGGER dbo.Gate5BFailAudit;");
        var created = await sut.SaveNewAsync(request); Assert.True(created.Succeeded, created.ErrorMessage);
        Assert.Equal(before + 1, await scratch.SequenceAsync("PO"));
        var doc = created.Document!;
        var other = CreateSut(numbering: numbers, factory: scratch, dependencyFactory: scratch, poFieldAuthority: auth);
        var edits = await Task.WhenAll(sut.UpdateAsync(doc.PoNo, FieldEdit(doc, PatchFrom(spec, new(Text: "FIRST")))),
            other.UpdateAsync(doc.PoNo, FieldEdit(doc, PatchFrom(spec, new(Text: "SECOND")))));
        Assert.Single(edits, x => x.Succeeded); Assert.Single(edits, x => !x.Succeeded);
        var latest = (await sut.GetAsync(doc.PoNo)).Document!;
        Assert.NotEqual(doc.RowVersion, latest.RowVersion);
        Assert.Equal(doc.Total, latest.Total);
        await using var verify = scratch.CreateDbContext();
        Assert.Equal(PoPrStatuses.PartiallyOrdered, (await verify.PoPrs.SingleAsync()).Status);
        Assert.Single(await verify.AdPoExtensionFieldValues.ToListAsync());
        Assert.Empty(await verify.StockPostings.ToListAsync());
    }
}
