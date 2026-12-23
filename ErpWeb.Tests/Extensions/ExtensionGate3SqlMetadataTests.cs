using ErpWeb.Extensions.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Tests.Extensions;

public sealed class ExtensionGate3SqlMetadataTests
{
    [LocalExtensionSqlFact]
    public async Task ExtensionGate3Sql_actual_ddl_binding_concurrency_audit_atomicity_and_revocation()
    {
        // Actual deployment scripts are applied twice in a separate empty catalog.
        await using var scratch = await ExtensionGate3SqlScratch.CreateAsync(commercialSchema: false);
        var policy = new ExtensionGate3SqlPolicy(scratch);
        await policy.EnableAsync(ExtensionGate3SqlPolicy.SoRule);
        var initial = await policy.Reader.ReadAsync(); var binding = Assert.Single(initial.RuleBindings);
        Assert.True(binding.IsEnabled);
        var scope = new ExtensionExecutionScope("DEMO", "HQ", "user", ExtensionSaveOperation.SalesOrderCreate);
        var pin = await policy.Dispatcher.PinAsync(scope); Assert.Single(pin.Rules);
        async Task<bool> DisableAsync()
        {
            try { await policy.Admin.SetRuleBindingAsync(ExtensionGate3SqlPolicy.PackageId, ExtensionPolicyScope.Company,
                ExtensionGate3SqlPolicy.SoRule, false, true, null, binding.RowVersion); return true; }
            catch (ExtensionConcurrencyException) { return false; }
        }
        var results = await Task.WhenAll(DisableAsync(), DisableAsync());
        Assert.Single(results, x => x); Assert.Single(results, x => !x);
        var disabled = await policy.Reader.ReadAsync(); Assert.Equal(initial.CompanyVersion + 1, disabled.CompanyVersion);
        var disabledBinding = Assert.Single(disabled.RuleBindings); Assert.False(disabledBinding.IsEnabled);
        Assert.NotEqual(binding.RowVersion, disabledBinding.RowVersion);
        var document = new ExtensionDocumentSnapshot(scope, new Dictionary<string, string?> { ["Ref1"] = null }, []);
        Assert.False((await policy.Dispatcher.ValidateAsync(pin, document)).Succeeded); // in-flight pin retained
        var fresh = await policy.Dispatcher.PinAsync(scope); Assert.Empty(fresh.Rules);
        Assert.True((await policy.Dispatcher.ValidateAsync(fresh, document)).Succeeded);
        int count;
        await using (var db = scratch.CreateDbContext()) count = await db.AdExtensionOperationAudits.CountAsync();
        await scratch.ExecuteAsync("CREATE OR ALTER TRIGGER dbo.Gate3ProofRejectAudit ON dbo.AdExtensionOperationAudit AFTER INSERT AS BEGIN SET NOCOUNT ON; THROW 51290, 'Fixture audit rejection', 1; END;");
        try
        {
            await Assert.ThrowsAsync<DbUpdateException>(() => policy.Admin.SetRuleBindingAsync(ExtensionGate3SqlPolicy.PackageId,
                ExtensionPolicyScope.Company, ExtensionGate3SqlPolicy.SoRule, true, true, null, disabledBinding.RowVersion));
            var after = await policy.Reader.ReadAsync(); Assert.Equal(disabled.CompanyVersion, after.CompanyVersion);
            Assert.False(Assert.Single(after.RuleBindings).IsEnabled);
            await using var db = scratch.CreateDbContext(); Assert.Equal(count, await db.AdExtensionOperationAudits.CountAsync());
        }
        finally { await scratch.ExecuteAsync("DROP TRIGGER dbo.Gate3ProofRejectAudit;"); }
    }
}
