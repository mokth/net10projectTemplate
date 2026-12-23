using ErpWeb.Core.Sales;
using ErpWeb.Extensions.Abstractions;
using ErpWeb.Tests.Extensions;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Tests.Sales.Transaction;

public partial class SaSoServiceTests
{
    [Fact]
    public async Task Extension_SO_new_pins_before_owner_context_and_rejects_before_numbering()
    {
        var factory = new SaveHookFactory(_factory); var numbers = new SaveHookNumbering();
        var hook = new SaveHookDispatcher { OnPin = () => Assert.Equal(0, factory.Calls),
            OnValidate = () => Assert.NotNull(factory.Last!.Database.CurrentTransaction) };
        var request = SoRequest(2m, 10m); request.Ref1 = "  " + new string('R', 70) + "  ";
        var result = await CreateSoSut(numbering: numbers, extensions: hook, factory: factory).SaveNewAsync(request);
        Assert.False(result.Succeeded); Assert.Equal(SaSoErrorKind.Validation, result.ErrorKind);
        Assert.Equal(1, hook.Pins); Assert.Equal(1, hook.Validations); Assert.Equal(0, numbers.Calls);
        Assert.Equal(new string('R', 50), hook.Document!.Header["Ref1"]);
        await using var db = _factory.CreateDbContext(); Assert.Empty(await db.SaSos.ToListAsync());
    }

    [Theory]
    [InlineData(false)][InlineData(true)]
    public async Task Extension_SO_update_and_revision_reject_before_mutation(bool revise)
    {
        var save = await CreateSoSut().SaveNewAsync(SoRequest(2m, 10m)); Assert.True(save.Succeeded, save.ErrorMessage);
        var doc = save.Document!;
        var hook = new SaveHookDispatcher();
        var request = SoRequest(3m, 10m, rowVersion: doc.RowVersion, line: doc.Lines[0].Line);
        request.RevisionReason = "Extension test";
        var sut = CreateSoSut(extensions: hook);
        var result = revise ? await sut.ReviseAsync(doc.SoNo, request) : await sut.UpdateAsync(doc.SoNo, request);
        Assert.False(result.Succeeded); Assert.Equal(1, hook.Pins); Assert.Equal(1, hook.Validations);
        Assert.Equal(revise ? ExtensionSaveOperation.SalesOrderRevise : ExtensionSaveOperation.SalesOrderEdit, hook.Scope!.Operation);
        await using var db = _factory.CreateDbContext();
        var unchanged = await db.SaSos.Include(x => x.Details).SingleAsync();
        Assert.True(unchanged.IsCurrent); Assert.Equal(1, unchanged.CustRel);
        Assert.Equal(2m, Assert.Single(unchanged.Details).OrderQty);
    }

    [Fact]
    public async Task Extension_SO_success_persists_the_exact_canonical_value_once()
    {
        var hook = new SaveHookDispatcher { Reject = false };
        var request = SoRequest(2m, 10m); request.Ref1 = "  " + new string('C', 80) + "  ";
        hook.OnValidate = () => request.Ref1 = "MUTATED AFTER SNAPSHOT";
        var result = await CreateSoSut(extensions: hook).SaveNewAsync(request);
        Assert.True(result.Succeeded, result.ErrorMessage); Assert.Equal(1, hook.Validations);
        Assert.Equal(hook.Document!.Header["Ref1"], result.Document!.Ref1);
        Assert.Equal(new string('C', 50), result.Document.Ref1);
    }

    [Fact]
    public async Task Extension_SO_rule_fault_fails_closed_before_numbering()
    {
        var numbers = new SaveHookNumbering();
        var result = await CreateSoSut(numbering: numbers, extensions: new SaveHookDispatcher { Throw = true }).SaveNewAsync(SoRequest(2m, 10m));
        Assert.False(result.Succeeded); Assert.Equal(0, numbers.Calls); Assert.Contains("Server validation", result.ErrorMessage);
    }

    [Fact]
    public async Task Extension_SO_actual_host_dispatcher_enforces_a_stored_rule_then_accepts_canonical_reference()
    {
        var validators = ErpWeb.Extensions.SampleGroup.SampleGroupRules.Create().ToArray();
        var installed = new InstalledExtensionPackage("wincom.sample-group", "1.0.0", validators[0].GetType().Assembly.GetName().Name!, "1.0.0.0", new string('A',64), 1)
        { Rules = System.Collections.Immutable.ImmutableArray.CreateRange(validators.Select(x => x.Definition)) };
        var registry = new Moq.Mock<IExtensionPackageRegistry>(); registry.SetupGet(x => x.Packages).Returns([installed]);
        await using (var db = _factory.CreateDbContext())
        {
            db.AdExtensionCacheStates.Add(new() { ScopeKey="GLOBAL", CacheVersion=1 });
            db.AdExtensionPackages.Add(new() { ExtensionId=installed.ExtensionId, Version=installed.PackageVersion, HostContractVersion=1, PackageStatus="APPROVED", AssemblyName=installed.AssemblyName, AssemblyVersion="1.0.0.0", AssemblySha256=installed.AssemblySha256 });
            db.AdExtensionActivations.Add(new() { CompanyCode="DEMO", BranchScope="*", ExtensionId=installed.ExtensionId, Version="1.0.0", IsEnabled=true });
            db.AdCompanyRuleBindings.Add(new() { CompanyCode="DEMO", BranchScope="*", ExtensionId=installed.ExtensionId, RuleId="so.reference-required", DocumentKind="SO", BehaviorVersion=1, IsEnabled=true, IsMandatory=true });
            await db.SaveChangesAsync();
        }
        var tenant = new Moq.Mock<ErpWeb.Core.Services.ITenantScopeContext>();
        tenant.Setup(x => x.TryBranchScope()).Returns(new ErpWeb.Core.Services.TenantScope { CompanyCode="DEMO", BranchCode="HQ", UserId="user" });
        var user = new Moq.Mock<ErpWeb.Core.Services.ICurrentUserService>(); user.SetupGet(x => x.IsAuthenticated).Returns(true);
        var policy = new ErpWeb.Extensions.Host.ExtensionPolicyReader(tenant.Object, user.Object, registry.Object, new ErpWeb.Extensions.Host.ExtensionPolicyStore(_factory));
        var dispatcher = new ErpWeb.Extensions.Host.ExtensionValidationDispatcher(_factory, policy, registry.Object, new(registry.Object, validators));
        var numbers = new SaveHookNumbering(); var sut = CreateSoSut(numbering:numbers, extensions:dispatcher);
        var rejected = await sut.SaveNewAsync(SoRequest(2m,10m)); Assert.False(rejected.Succeeded); Assert.Equal(0,numbers.Calls);
        Assert.Contains("Sales order reference required",rejected.ErrorMessage);
        var valid = SoRequest(2m,10m); valid.Ref1="  AGREED  ";
        var accepted = await sut.SaveNewAsync(valid); Assert.True(accepted.Succeeded,accepted.ErrorMessage);
        Assert.Equal("AGREED",accepted.Document!.Ref1); Assert.Equal(1,numbers.Calls);
    }
}
