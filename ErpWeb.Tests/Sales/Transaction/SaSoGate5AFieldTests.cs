using System.Collections.Immutable;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Sales;
using ErpWeb.Core.Services;
using ErpWeb.Extensions.Abstractions;
using ErpWeb.Extensions.Host;
using ErpWeb.Model.Data;
using ErpWeb.Tests.Extensions;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace ErpWeb.Tests.Sales.Transaction;

public partial class SaSoServiceTests
{
    private sealed class Gate5Authority : ISoExtensionFieldAuthority
    {
        private readonly InstalledExtensionPackage _package = ExtensionGate5AFieldCatalogueTests.Registry().Packages[0];
        public bool Enabled = true;
        public long Version = 1;
        public ImmutableArray<SoExtensionFieldSpec> Specs => !Enabled ? [] : _package.SoFields.Select(d =>
            new SoExtensionFieldSpec(_package.ExtensionId, _package.PackageVersion, _package.SoFieldCatalogueSha256!, 1, Version, d, "DEMO", "HQ")).ToImmutableArray();
        public Task<ImmutableArray<SoExtensionFieldSpec>> ReadAsync(string companyCode, string branchCode, CancellationToken cancellationToken = default) =>
            Task.FromResult(companyCode == "DEMO" && branchCode == "HQ" ? Specs : []);
        public SoExtensionFieldPatch Patch(string id, SoExtensionFieldValue? value)
        {
            var spec = Specs.Single(s => s.Definition.FieldId == id);
            return new(spec.ExtensionId, id, spec.PackageVersion, spec.CatalogueSha256, spec.Definition.BehaviorVersion,
                spec.GlobalVersion, spec.CompanyVersion, value, spec.ExpectedCompanyCode, spec.ExpectedBranchCode);
        }
    }

    private static SoExtensionFieldValue? Field(SaSoDocument doc, string id) => doc.SoFields.Single(v => v.FieldId == id).Value;

    private static async Task<SoExtensionFieldAuthority> CreateRealGate5AuthorityAsync(IDbContextFactory<AppDbContext> factory)
    {
        var registry = ExtensionGate5AFieldCatalogueTests.Registry(); var installed = registry.Packages[0];
        await using (var db = await factory.CreateDbContextAsync())
        {
            if (!await db.AdExtensionCacheStates.AnyAsync(x => x.ScopeKey == "GLOBAL")) db.AdExtensionCacheStates.Add(new() { ScopeKey = "GLOBAL", CacheVersion = 0 });
            db.AdExtensionCacheStates.Add(new() { ScopeKey = "DEMO", CacheVersion = 0 });
            db.AdExtensionPackages.Add(new() { ExtensionId = installed.ExtensionId, Version = installed.PackageVersion, HostContractVersion = installed.HostContractVersion,
                AssemblyName = installed.AssemblyName, AssemblyVersion = installed.AssemblyVersion, AssemblySha256 = installed.AssemblySha256, PackageStatus = "APPROVED" });
            db.AdExtensionActivations.Add(new() { CompanyCode = "DEMO", BranchScope = "*", ExtensionId = installed.ExtensionId, Version = installed.PackageVersion, IsEnabled = true });
            db.AdExtensionSettings.Add(new() { CompanyCode = "DEMO", BranchScope = "HQ", ExtensionId = installed.ExtensionId, Version = installed.PackageVersion,
                SettingKey = SoExtensionFieldContract.EnableSetting, Value = "true" });
            await db.SaveChangesAsync();
        }
        var scope = new Mock<ITenantScopeContext>(); scope.Setup(x => x.TryBranchScope()).Returns(new TenantScope { CompanyCode = "DEMO", BranchCode = "HQ", UserId = "user" });
        var user = new Mock<ICurrentUserService>(); user.SetupGet(x => x.IsAuthenticated).Returns(true);
        return new SoExtensionFieldAuthority(registry, new ExtensionPolicyReader(scope.Object, user.Object, registry, new ExtensionPolicyStore(factory)));
    }

    private static SoExtensionFieldPatch FromSpec(SoExtensionFieldSpec spec, string value) => new(spec.ExtensionId, spec.Definition.FieldId,
        spec.PackageVersion, spec.CatalogueSha256, spec.Definition.BehaviorVersion, spec.GlobalVersion, spec.CompanyVersion,
        new(Text: value), spec.ExpectedCompanyCode, spec.ExpectedBranchCode);

    [Fact]
    public async Task Gate5A_actual_SQLite_policy_store_registry_authority_and_owner_service_reject_stale_setting()
    {
        var authority = await CreateRealGate5AuthorityAsync(_factory);
        var sut = CreateSoSut(soFieldAuthority: authority);
        var lookup = await sut.GetLookupsAsync(); Assert.True(lookup.Succeeded, lookup.ErrorMessage);
        var spec = lookup.SoFieldDefinitions.Single(x => x.Definition.FieldId == "reference");
        var request = SoRequest(2m, 10m); request.SoFieldPatches = [FromSpec(spec, "ACTUAL")];
        var created = await sut.SaveNewAsync(request); Assert.True(created.Succeeded, created.ErrorMessage);
        Assert.Equal("ACTUAL", Field(created.Document!, "reference")!.Text);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.AdExtensionSettings.SingleAsync()).Value = "false";
            (await db.AdExtensionCacheStates.SingleAsync(x => x.ScopeKey == "DEMO")).CacheVersion++;
            await db.SaveChangesAsync();
        }
        var edit = SoRequest(2m, 10m, rowVersion: created.Document!.RowVersion, line: created.Document.Lines[0].Line);
        edit.CustRel = 1; edit.SoFieldPatches = [FromSpec(spec, "STALE")];
        Assert.False((await sut.UpdateAsync(created.SoNo!, edit)).Succeeded);
        var current = await sut.GetAsync(created.SoNo!); Assert.True(current.Succeeded, current.ErrorMessage);
        Assert.Equal("ACTUAL", Field(current.Document!, "reference")!.Text);
        Assert.All(current.Document!.SoFields, f => Assert.Null(f.Editable));
    }

    [Fact]
    public async Task Gate5A_SO_optional_values_update_clear_revise_restore_and_retire_without_stock_effects()
    {
        var authority = new Gate5Authority();
        var sut = CreateSoSut(soFieldAuthority: authority);
        Assert.Equal(4, (await sut.GetLookupsAsync()).SoFieldDefinitions.Count);
        var request = SoRequest(2m, 10m);
        request.SoFieldPatches = [authority.Patch("reference", new(Text: "PRIVATE-REFERENCE")), authority.Patch("confirmed", new(Boolean: false)),
            authority.Patch("date", new(Date: new DateOnly(2026, 12, 18))), authority.Patch("metric", new(Decimal: 0m))];
        var created = await sut.SaveNewAsync(request);
        Assert.True(created.Succeeded, created.ErrorMessage);
        var doc = created.Document!;
        Assert.Equal(4, doc.SoFields.Count);
        Assert.Equal(false, Field(doc, "confirmed")!.Boolean);
        Assert.Equal(0m, Field(doc, "metric")!.Decimal);
        Assert.Equal(20m, doc.TotAmnt);
        var edit = SoRequest(2m, 10m, rowVersion: doc.RowVersion, line: doc.Lines[0].Line);
        edit.CustRel = doc.CustRel;
        edit.SoFieldPatches = [authority.Patch("reference", new(Text: "EDITED-REFERENCE")), authority.Patch("confirmed", null)];
        var edited = await sut.UpdateAsync(doc.SoNo, edit); Assert.True(edited.Succeeded, edited.ErrorMessage);
        Assert.Equal("EDITED-REFERENCE", Field(edited.Document!, "reference")!.Text);
        Assert.Null(Field(edited.Document!, "confirmed"));
        Assert.Equal(new DateOnly(2026, 12, 18), Field(edited.Document!, "date")!.Date);
        Assert.False(doc.RowVersion.SequenceEqual(edited.Document!.RowVersion));
        var auditCount = 0;
        await using (var db = await _factory.CreateDbContextAsync()) auditCount = await db.AdExtensionOperationAudits.CountAsync();
        var legacy = CreateSoSut();
        var legacyUpdate = await legacy.UpdateAsync(doc.SoNo, SoRequest(2m, 10m, rowVersion: edited.Document.RowVersion, line: doc.Lines[0].Line));
        Assert.True(legacyUpdate.Succeeded, legacyUpdate.ErrorMessage);
        Assert.Equal("EDITED-REFERENCE", Field(legacyUpdate.Document!, "reference")!.Text);
        Assert.All(legacyUpdate.Document!.SoFields, f => Assert.Null(f.Editable));
        await using (var db = await _factory.CreateDbContextAsync()) Assert.Equal(auditCount, await db.AdExtensionOperationAudits.CountAsync());
        var draft = await sut.GetReviseDraftAsync(doc.SoNo); Assert.True(draft.Succeeded, draft.ErrorMessage);
        Assert.Equal(2, draft.Document!.CustRel); Assert.Equal<short?>(1, draft.Document.SoFieldSourceRevision);
        var revise = SoRequest(2m, 10m, rowVersion: draft.Document.RowVersion);
        revise.CustRel = draft.Document.SoFieldSourceRevision;
        revise.SoFieldPatches = [authority.Patch("reference", new(Text: "REV2-REFERENCE"))];
        var revised = await sut.ReviseAsync(doc.SoNo, revise); Assert.True(revised.Succeeded, revised.ErrorMessage);
        Assert.Equal(2, revised.Document!.CustRel);
        var historical = await sut.GetAsync(doc.SoNo, 1); Assert.True(historical.Succeeded, historical.ErrorMessage);
        Assert.Equal("EDITED-REFERENCE", Field(historical.Document!, "reference")!.Text);
        Assert.All(historical.Document!.SoFields, f => Assert.Null(f.Editable));
        Assert.Equal("REV2-REFERENCE", Field(revised.Document, "reference")!.Text);
        authority.Enabled = false;
        var disabled = await sut.GetAsync(doc.SoNo); Assert.True(disabled.Succeeded, disabled.ErrorMessage);
        Assert.All(disabled.Document!.SoFields, f => Assert.Null(f.Editable));
        var restored = await sut.DeleteAsync([SoKeyed(doc.SoNo, revised.Document.RowVersion)]); Assert.True(restored.Succeeded, restored.ErrorMessage);
        var current = (await sut.GetAsync(doc.SoNo)).Document!;
        Assert.Equal(1, current.CustRel); Assert.Equal(2, current.LastCustRel);
        Assert.Equal("EDITED-REFERENCE", Field(current, "reference")!.Text);
        var retiredRevise = await legacy.ReviseAsync(doc.SoNo, SoRequest(2m, 10m, rowVersion: current.RowVersion));
        Assert.True(retiredRevise.Succeeded, retiredRevise.ErrorMessage);
        Assert.Equal(3, retiredRevise.Document!.CustRel);
        Assert.Equal("EDITED-REFERENCE", Field(retiredRevise.Document, "reference")!.Text);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(6, await verify.AdSoExtensionFieldValues.CountAsync()); // 3 fields in each surviving revision
        Assert.DoesNotContain(await verify.AdSoExtensionFieldValues.ToListAsync(), r => r.CustRel == 2);
        var audits = await verify.AdExtensionOperationAudits.ToListAsync();
        Assert.Contains(audits, a => a.Action == "SO_FIELD_CLEAR"); Assert.Contains(audits, a => a.Action == "SO_FIELD_DELETE");
        Assert.Contains(audits, a => a.Action == "SO_FIELD_REVISION_COPY");
        Assert.All(audits, a => Assert.DoesNotContain("-REFERENCE", a.AfterStateJson ?? ""));
        Assert.Empty(await verify.StockPostings.ToListAsync()); Assert.Empty(await verify.WipItemBalLocs.ToListAsync());
    }

    [Fact]
    public async Task Gate5A_SO_invalid_stale_unauthorised_and_duplicate_field_patches_reject_entire_save()
    {
        var authority = new Gate5Authority(); var numbers = new SaveHookNumbering();
        var sut = CreateSoSut(numbering: numbers, soFieldAuthority: authority);
        var invalid = SoRequest(2m, 10m);
        invalid.SoFieldPatches = [authority.Patch("metric", new(Decimal: 0.00001m))];
        Assert.False((await sut.SaveNewAsync(invalid)).Succeeded); Assert.Equal(0, numbers.Calls);
        var request = SoRequest(2m, 10m);
        var patch = authority.Patch("reference", new(Text: "Good"));
        request.SoFieldPatches = [patch, patch]; Assert.False((await sut.SaveNewAsync(request)).Succeeded);
        request.SoFieldPatches = [patch]; authority.Version++;
        Assert.False((await sut.SaveNewAsync(request)).Succeeded); Assert.Equal(0, numbers.Calls);
        request.SoFieldPatches = [authority.Patch("reference", new(Text: "Good"))];
        var validPatch = request.SoFieldPatches[0];
        request.SoFieldPatches = [validPatch with { ExpectedCompanyCode = "OTHER" }];
        Assert.False((await sut.SaveNewAsync(request)).Succeeded);
        request.SoFieldPatches = [validPatch with { ExpectedBranchCode = "OTHER" }];
        Assert.False((await sut.SaveNewAsync(request)).Succeeded);
        request.SoFieldPatches = [validPatch];
        var denied = CreateSoSut(access: DenyPermission(PermissionCodes.Add), soFieldAuthority: authority);
        Assert.False((await denied.SaveNewAsync(request)).Succeeded);
        var created = await sut.SaveNewAsync(request); Assert.True(created.Succeeded, created.ErrorMessage);
        var doc = created.Document!;
        var edit = SoRequest(2m, 10m, rowVersion: doc.RowVersion, line: doc.Lines[0].Line);
        edit.SoFieldPatches = [authority.Patch("reference", new(Text: "Bad"))];
        Assert.False((await sut.UpdateAsync(doc.SoNo, edit)).Succeeded); // omitted source rev
        edit.CustRel = 2; Assert.False((await sut.UpdateAsync(doc.SoNo, edit)).Succeeded);
        edit.CustRel = 1;
        authority.Enabled = false; Assert.False((await sut.UpdateAsync(doc.SoNo, edit)).Succeeded);
        authority.Enabled = true;
        var editDenied = CreateSoSut(access: DenyPermission(PermissionCodes.Edit), soFieldAuthority: authority);
        Assert.False((await editDenied.UpdateAsync(doc.SoNo, edit)).Succeeded);
        var accessDenied = CreateSoSut(access: DenyPermission(PermissionCodes.Access), soFieldAuthority: authority);
        Assert.False((await accessDenied.GetAsync(doc.SoNo)).Succeeded);
        var ok = await sut.UpdateAsync(doc.SoNo, edit); Assert.True(ok.Succeeded, ok.ErrorMessage);
        Assert.False((await sut.UpdateAsync(doc.SoNo, edit)).Succeeded); // stale owner rowversion including field-only edit
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal("Bad", (await db.AdSoExtensionFieldValues.SingleAsync()).TextValue);
        Assert.Equal(2, await db.AdExtensionOperationAudits.CountAsync());
    }

    [Fact]
    public async Task Gate5A_SO_audit_failure_and_supersede_failure_are_atomic_in_SQLite()
    {
        var authority = new Gate5Authority(); var sut = CreateSoSut(soFieldAuthority: authority);
        var request = SoRequest(2m, 10m); request.SoFieldPatches = [authority.Patch("reference", new(Text: "ORIGINAL"))];
        await using (var db = await _factory.CreateDbContextAsync())
            await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER Gate5FailAudit BEFORE INSERT ON AdExtensionOperationAudit BEGIN SELECT RAISE(ABORT, 'Injected audit failure'); END;");
        Assert.False((await sut.SaveNewAsync(request)).Succeeded);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Empty(await db.SaSos.ToListAsync()); Assert.Empty(await db.AdSoExtensionFieldValues.ToListAsync()); Assert.Empty(await db.AdExtensionOperationAudits.ToListAsync());
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER Gate5FailAudit;");
        }
        var saved = await sut.SaveNewAsync(request); Assert.True(saved.Succeeded, saved.ErrorMessage);
        var revise = SoRequest(2m, 10m, rowVersion: saved.Document!.RowVersion); revise.CustRel = 1;
        revise.SoFieldPatches = [authority.Patch("reference", new(Text: "REVISED"))];
        sut.TestHookAfterSupersedeBeforeInsert = () => throw new InvalidOperationException("Injected supersede failure");
        Assert.False((await sut.ReviseAsync(saved.SoNo!, revise)).Succeeded);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.True((await verify.SaSos.SingleAsync()).IsCurrent);
        Assert.Equal("ORIGINAL", (await verify.AdSoExtensionFieldValues.SingleAsync()).TextValue);
        Assert.Single(await verify.AdExtensionOperationAudits.ToListAsync());
    }

    [Fact]
    public async Task Gate5A_SO_exact_company_branch_key_and_batch_delete_atomicity()
    {
        var authority = new Gate5Authority(); var sut = CreateSoSut(soFieldAuthority: authority);
        var r = SoRequest(2m, 10m); r.SoFieldPatches = [authority.Patch("reference", new(Text: "OWN") )];
        var first = await sut.SaveNewAsync(r); Assert.True(first.Succeeded, first.ErrorMessage);
        var second = await sut.SaveNewAsync(r); Assert.True(second.Succeeded, second.ErrorMessage);
        var doc = first.Document!;
        // Seed a same-number/revision row in another tenant and branch in the isolated SQLite fixture only.
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var owner = await db.SaSos.SingleAsync(x => x.SoNo == doc.SoNo);
            var value = await db.AdSoExtensionFieldValues.SingleAsync(x => x.SoNo == doc.SoNo);
            foreach (var (company, branch) in new[] { ("OTHER", "HQ"), ("DEMO", "BRANCH") })
            {
                var ownerClone = (ErpWeb.Model.Entities.Sales.SaSo)db.Entry(owner).CurrentValues.ToObject();
                ownerClone.CompanyCode = company; ownerClone.BranchCode = branch;
                var valueClone = (ErpWeb.Model.Entities.Extensions.AdSoExtensionFieldValue)db.Entry(value).CurrentValues.ToObject();
                valueClone.CompanyCode = company; valueClone.BranchCode = branch; valueClone.TextValue = "FOREIGN";
                db.SaSos.Add(ownerClone); db.AdSoExtensionFieldValues.Add(valueClone);
            }
            await db.SaveChangesAsync();
        }
        Assert.Equal("OWN", Field((await sut.GetAsync(doc.SoNo)).Document!, "reference")!.Text);
        var beforeAudit = 0;
        await using (var db = await _factory.CreateDbContextAsync()) beforeAudit = await db.AdExtensionOperationAudits.CountAsync();
        var batch = await sut.DeleteAsync([SoKeyed(doc.SoNo, doc.RowVersion), SoKeyed(second.SoNo!, [1, 2, 3])]);
        Assert.False(batch.Succeeded);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(4, await db.AdSoExtensionFieldValues.CountAsync());
            Assert.Equal(beforeAudit, await db.AdExtensionOperationAudits.CountAsync());
        }
        Assert.True((await sut.DeleteAsync([SoKeyed(doc.SoNo, doc.RowVersion)])).Succeeded);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(2, await verify.AdSoExtensionFieldValues.CountAsync(v => v.SoNo == doc.SoNo && v.TextValue == "FOREIGN"));
        Assert.DoesNotContain(await verify.AdSoExtensionFieldValues.ToListAsync(), v => v.SoNo == doc.SoNo && v.CompanyCode == "DEMO" && v.BranchCode == "HQ");
    }

    [LocalExtensionSqlFact]
    public async Task Gate5A_SQL_SO_DDL_atomic_number_audit_revision_and_competing_edits()
    {
        await using var scratch = await ExtensionGate3SqlScratch.CreateAsync();
        await SeedExtensionCommercialMastersAsync(scratch);
        // Scratch owner is independently verified by ExtensionGate3SqlScratch; never a customer DB.
        await scratch.ExecuteAsync("DROP TABLE dbo.AdSoExtensionFieldValue;");
        var ddl = await File.ReadAllTextAsync(Path.Combine(ExtensionArchitectureBoundaryTests.Root(), "scripts", "create-extension-so-fields.sql"));
        await scratch.ExecuteAsync(ddl); await scratch.ExecuteAsync(ddl);
        var tenant = InventoryTenantTestHelper.CreateTenantContext(location: "SITE", userId: "user");
        var numbers = new Gate3RealNumbering(tenant); var authority = await CreateRealGate5AuthorityAsync(scratch);
        var spec = (await authority.ReadAsync("DEMO", "HQ")).Single(x => x.Definition.FieldId == "reference");
        var sut = CreateSoSut(numbering: numbers, tenant: tenant, factory: scratch, dependencyFactory: scratch, soFieldAuthority: authority);
        var before = await scratch.SequenceAsync("SO");
        var create = SoRequest(2m, 10m); create.SoFieldPatches = [FromSpec(spec, "ORIGINAL")];
        await scratch.ExecuteAsync("CREATE TRIGGER dbo.Gate5FailAudit ON dbo.AdExtensionOperationAudit AFTER INSERT AS BEGIN SET NOCOUNT ON; THROW 51390, 'Injected gate 5 proof failure', 1; END;");
        Assert.False((await sut.SaveNewAsync(create)).Succeeded); Assert.Equal(before, await scratch.SequenceAsync("SO"));
        await using (var db = scratch.CreateDbContext()) { Assert.Empty(await db.SaSos.ToListAsync()); Assert.Empty(await db.AdSoExtensionFieldValues.ToListAsync()); Assert.Empty(await db.AdExtensionOperationAudits.ToListAsync()); }
        await scratch.ExecuteAsync("DROP TRIGGER dbo.Gate5FailAudit;");
        var saved = await sut.SaveNewAsync(create); Assert.True(saved.Succeeded, saved.ErrorMessage); Assert.Equal(before+1, await scratch.SequenceAsync("SO"));
        var doc = saved.Document!;
        SaSoSaveRequest Edit(string value) { var r = SoRequest(2m, 10m, rowVersion: doc.RowVersion, line: doc.Lines[0].Line); r.CustRel = 1; r.SoFieldPatches = [FromSpec(spec, value)]; return r; }
        var other = CreateSoSut(numbering: numbers, tenant: tenant, factory: scratch, dependencyFactory: scratch, soFieldAuthority: authority);
        var results = await Task.WhenAll(sut.UpdateAsync(doc.SoNo, Edit("FIRST")), other.UpdateAsync(doc.SoNo, Edit("SECOND")));
        Assert.Single(results, r => r.Succeeded); Assert.Single(results, r => !r.Succeeded);
        var updated = (await sut.GetAsync(doc.SoNo)).Document!;
        var revise = SoRequest(2m, 10m, rowVersion: updated.RowVersion); revise.CustRel = 1;
        sut.TestHookAfterSupersedeBeforeInsert = () => throw new InvalidOperationException("Injected gate 5 supersede failure");
        Assert.False((await sut.ReviseAsync(doc.SoNo, revise)).Succeeded);
        sut.TestHookAfterSupersedeBeforeInsert = null;
        var revised = await sut.ReviseAsync(doc.SoNo, revise); Assert.True(revised.Succeeded, revised.ErrorMessage);
        Assert.True((await sut.DeleteAsync([SoKeyed(doc.SoNo, revised.Document!.RowVersion)])).Succeeded);
        await using var verify = scratch.CreateDbContext();
        Assert.Equal(1, (await verify.SaSos.SingleAsync()).CustRel);
        Assert.Equal(Field(updated, "reference")!.Text, (await verify.AdSoExtensionFieldValues.SingleAsync()).TextValue);
        Assert.Empty(await verify.StockPostings.ToListAsync()); Assert.Empty(await verify.IvBalLocs.ToListAsync()); Assert.Empty(await verify.WipItemBalLocs.ToListAsync());
    }
}
