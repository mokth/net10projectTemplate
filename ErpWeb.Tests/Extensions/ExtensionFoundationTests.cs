using System.Collections.Immutable;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using ErpWeb.Extensions.Abstractions;
using ErpWeb.Extensions.Host;
using ErpWeb.Extensions.SampleGroup;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ErpWeb.Tests.Extensions;

public sealed class ExtensionFoundationTests
{
    static Assembly Sample=>typeof(SampleGroupAssemblyMarker).Assembly;
    static ExtensionExecutionScope Scope=>new("COMPA","MAIN","USER",ExtensionSaveOperation.SalesOrderCreate);
    static ExtensionReleasePackage Package=>new(){ExtensionId="wincom.sample-group",PackageVersion="1.0.0",AssemblyName=Sample.GetName().Name!,AssemblyVersion=Sample.GetName().Version!.ToString(),AssemblySha256=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Sample.Location))),HostContractVersion=1};
    static string Manifest(ExtensionReleasePackage? package=null,int contract=1,int schema=1)
    {
        var path=Path.Combine(Path.GetTempPath(),"erp-extension-manifest-"+Guid.NewGuid().ToString("N")+".json");
        File.WriteAllText(path,JsonSerializer.Serialize(new ExtensionReleaseManifest{SchemaVersion=schema,HostContractVersion=contract,Packages=[package??Package]},new JsonSerializerOptions{PropertyNamingPolicy=JsonNamingPolicy.CamelCase}));return path;
    }
    [Fact]
    public void Empty_installation_needs_no_manifest_or_metadata_database()
    {
        var config=new ConfigurationBuilder().Build();
        var registrations=new ServiceCollection().AddErpWebExtensions(config,Path.GetTempPath(),[]);
        var services=registrations.BuildServiceProvider();
        Assert.Empty(services.GetRequiredService<IExtensionPackageRegistry>().Packages);
        Assert.Contains(registrations,x=>x.ServiceType==typeof(IExtensionValidationDispatcher) && x.ImplementationType==typeof(ExtensionValidationDispatcher));
        Assert.Null(services.GetService<IDbContextFactory<AppDbContext>>());
    }
    [Fact]
    public void Approved_noop_package_matches_external_hash_version_and_contract()
    {
        var path=Manifest();try {
            var registry=ExtensionPackageRegistry.Create([Sample],["wincom.sample-group"],path);
            var item=Assert.Single(registry.Packages);
            Assert.Equal("1.0.0",item.PackageVersion);Assert.Equal(Package.AssemblySha256,item.AssemblySha256);
        }finally{File.Delete(path);}
    }
    [Theory]
    [InlineData("hash")][InlineData("version")][InlineData("id")][InlineData("assembly")][InlineData("contract")]
    public void Mismatched_release_metadata_fails_closed(string field)
    {
        var package=field switch {
            "hash"=>Package with{AssemblySha256=new string('0',64)},
            "version"=>Package with{AssemblyVersion="9.0.0.0"},
            "id"=>Package with{ExtensionId="another.customer"},
            "assembly"=>Package with{AssemblyName="Unregistered.Assembly"},
            _=>Package with{HostContractVersion=99}};
        var path=Manifest(package);try{Assert.Throws<InvalidOperationException>(()=>ExtensionPackageRegistry.Create([Sample],["wincom.sample-group"],path));}finally{File.Delete(path);}
    }
    [Fact]
    public void Missing_manifest_and_duplicate_allowlist_are_not_empty_fallbacks()
    {
        Assert.Throws<InvalidOperationException>(()=>ExtensionPackageRegistry.Create([Sample],["wincom.sample-group"],null));
        Assert.Throws<InvalidOperationException>(()=>ExtensionPackageRegistry.Create([], ["wincom.sample-group"],null));
        Assert.Throws<InvalidOperationException>(()=>ExtensionPackageRegistry.Create([Sample],["wincom.sample-group","wincom.sample-group"],null));
    }
    [Fact]
    public void Unsupported_manifest_schema_contract_and_unknown_fields_are_rejected()
    {
        foreach(var path in new[]{Manifest(schema:2),Manifest(contract:2)})
            try{Assert.Throws<InvalidOperationException>(()=>ExtensionPackageRegistry.Create([Sample],["wincom.sample-group"],path));}finally{File.Delete(path);}
        var unknown=Manifest();try{
            File.WriteAllText(unknown,File.ReadAllText(unknown).Replace("\"schemaVersion\":1","\"unexpectedField\":true,\"schemaVersion\":1"));
            Assert.Throws<JsonException>(()=>ExtensionPackageRegistry.Create([Sample],["wincom.sample-group"],unknown));
        }finally{File.Delete(unknown);}
    }
    [Fact]
    public void An_unlisted_extra_package_cannot_be_registered()
    {
        var path=Manifest();try{Assert.Throws<InvalidOperationException>(()=>ExtensionPackageRegistry.Create([Sample,Sample],["wincom.sample-group"],path));}finally{File.Delete(path);}
    }
    [Fact]
    public void Snapshots_copy_mutable_input_without_sharing_entities_or_lists()
    {
        var fields=new Dictionary<string,string?>{{"Quantity","2"}};var header=new Dictionary<string,string?>{{"Ref1","ORIGINAL"}};
        var lines=new List<ExtensionLineSnapshot>{new(1,fields)};var snapshot=new ExtensionDocumentSnapshot(Scope,header,lines);
        fields["Quantity"]="999";header["Ref1"]="CHANGED";lines.Clear();
        Assert.Equal("ORIGINAL",snapshot.Header["Ref1"]);Assert.Equal("2",Assert.Single(snapshot.Lines).Fields["Quantity"]);
        Assert.Throws<ArgumentException>(()=>new ExtensionDocumentSnapshot(Scope,header,[new(1,fields),new(1,fields)]));
    }
    [Fact]
    public async Task Foundation_dispatcher_is_explicitly_empty_and_rejects_unknown_rules_or_scope()
    {
        var dispatcher=new FoundationValidationDispatcher();var pinned=await dispatcher.PinAsync(Scope);
        var doc=new ExtensionDocumentSnapshot(Scope,[],[]);
        Assert.True((await dispatcher.ValidateAsync(pinned,doc)).Succeeded);
        await Assert.ThrowsAsync<InvalidOperationException>(async()=>await dispatcher.ValidateAsync(pinned with{Rules=[new("test","rule",1)]},doc));
        await Assert.ThrowsAsync<InvalidOperationException>(async()=>await dispatcher.ValidateAsync(pinned,new(Scope with{CompanyCode="COMPB"},[],[])));
        await Assert.ThrowsAsync<InvalidOperationException>(async()=>await dispatcher.PinAsync(Scope with{BranchCode="*"}));
        await Assert.ThrowsAsync<OperationCanceledException>(async()=>await dispatcher.PinAsync(Scope,new CancellationToken(true)));
    }
    [Fact]
    public void Metadata_is_additive_with_version_fk_rowversion_and_audit_trigger()
    {
        using var db=new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlServer("Server=unused;Database=unused;Integrated Security=True").Options);
        var pkg=db.Model.FindEntityType(typeof(AdExtensionPackage))!;
        Assert.Equal(new[]{"ExtensionId","Version"},pkg.FindPrimaryKey()!.Properties.Select(x=>x.Name));
        Assert.True(pkg.FindProperty("RowVersion")!.IsConcurrencyToken);
        var activation=db.Model.FindEntityType(typeof(AdExtensionActivation))!;
        var fk=Assert.Single(activation.GetForeignKeys());Assert.Equal(DeleteBehavior.Restrict,fk.DeleteBehavior);
        Assert.Equal(new[]{"ExtensionId","Version"},fk.Properties.Select(x=>x.Name));
        var audit=db.Model.FindEntityType(typeof(AdExtensionOperationAudit))!;
        Assert.Contains(audit.GetDeclaredTriggers(),x=>x.ModelName=="TR_AdExtensionOperationAudit_Immutable");
        Assert.Equal(4000,audit.FindProperty("AfterStateJson")!.GetMaxLength());
        Assert.Equal("AdExtensionCacheState",db.Model.FindEntityType(typeof(AdExtensionCacheState))!.GetTableName());
    }
}
