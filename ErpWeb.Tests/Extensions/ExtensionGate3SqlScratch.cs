using System.Collections.Immutable;
using System.Text.RegularExpressions;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Services;
using ErpWeb.Extensions.Abstractions;
using ErpWeb.Extensions.Host;
using ErpWeb.Extensions.SampleGroup;
using ErpWeb.Model.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace ErpWeb.Tests.Extensions;

// Never uses application configuration or an existing ERP catalog. Each proof is isolated.
internal sealed class ExtensionGate3SqlScratch : IAsyncDisposable, IDbContextFactory<AppDbContext>
{
    readonly SqlConnectionStringBuilder master;
    readonly string name = "Gate3_Extension_" + Guid.NewGuid().ToString("N");
    readonly string marker = Guid.NewGuid().ToString("N");
    readonly DbContextOptions<AppDbContext> options;
    readonly string scratch;
    int databaseId;
    bool owned;

    private ExtensionGate3SqlScratch(string connection)
    {
        master = new(connection);
        var host = master.DataSource.Split('\\')[0];
        if (host != "." && !host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            && !host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Only a local Windows SQL instance is allowed for Gate 3 proofs.");
        master.InitialCatalog = "master";
        master.Pooling = false;
        master.ConnectTimeout = 10;
        scratch = new SqlConnectionStringBuilder(master.ConnectionString) { InitialCatalog = name }.ConnectionString;
        options = new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(scratch, x => x.CommandTimeout(40)).Options;
    }

    public static async Task<ExtensionGate3SqlScratch> CreateAsync(bool commercialSchema = true)
    {
        var connection = Environment.GetEnvironmentVariable("ERP_EXTENSION_SQL_PROOF_CONNECTION")
            ?? throw new InvalidOperationException("Supply the explicit local SQL proof connection.");
        var result = new ExtensionGate3SqlScratch(connection);
        try
        {
            await using var admin = new SqlConnection(result.master.ConnectionString);
            await admin.OpenAsync();
            if (!Regex.IsMatch(result.name, @"\AGate3_Extension_[0-9a-f]{32}\z")) throw new InvalidOperationException("Invalid scratch name.");
            await Execute(admin, $"CREATE DATABASE [{result.name}]");
            await using var identity = new SqlCommand("SELECT DB_ID(@name)", admin);
            identity.Parameters.AddWithValue("@name", result.name);
            result.databaseId = Convert.ToInt32(await identity.ExecuteScalarAsync());
            Assert.True(result.databaseId > 4);
            await using (var db = new SqlConnection(result.scratch))
            {
                await db.OpenAsync();
                await using var stamp = new SqlCommand("EXEC sys.sp_addextendedproperty @name=N'Gate3ProofOwner',@value=@marker", db);
                stamp.Parameters.AddWithValue("@marker", result.marker);
                await stamp.ExecuteNonQueryAsync();
                result.owned = true;
            }
            if (commercialSchema)
            {
                await using var db = result.CreateDbContext();
                Assert.True(await db.Database.EnsureCreatedAsync(), "Fresh scratch database must be empty before EF schema creation.");
                db.AdExtensionCacheStates.Add(new() { ScopeKey = "GLOBAL", CacheVersion = 0 });
                foreach (var module in new[] { "SO", "QT", "PO" })
                    db.AdSmNums.Add(new() { CompanyCode = "DEMO", BranchCode = "HQ", NumCd = module, Prefix = module, Seq = 1, TotLength = 8 });
                await db.SaveChangesAsync();
            }
            else
            {
                // Test the actual deployable DDL, not the EF-created equivalent.
                var root = ExtensionArchitectureBoundaryTests.Root();
                for (var i = 0; i < 2; i++)
                    foreach (var script in new[] { "create-extension-foundation.sql", "create-extension-settings.sql", "create-extension-rule-bindings.sql" })
                        await result.ExecuteAsync(await File.ReadAllTextAsync(Path.Combine(root, "scripts", script)));
            }
            return result;
        }
        catch
        {
            // If ownership could not be stamped, leave the newly named database for manual review.
            if (result.owned) await result.DisposeAsync();
            throw;
        }
    }

    public AppDbContext CreateDbContext() => new(options);
    public async Task ExecuteAsync(string sql)
    {
        await using var db = new SqlConnection(scratch);
        await db.OpenAsync();
        await Execute(db, sql);
    }
    static async Task Execute(SqlConnection db, string sql)
    {
        await using var cmd = new SqlCommand(sql, db) { CommandTimeout = 60 };
        await cmd.ExecuteNonQueryAsync();
    }
    public async Task<long> SequenceAsync(string module)
    {
        await using var db = CreateDbContext();
        return await db.AdSmNums.Where(x => x.CompanyCode == "DEMO" && x.BranchCode == "HQ" && x.NumCd == module).Select(x => x.Seq).SingleAsync();
    }
    public async ValueTask DisposeAsync()
    {
        if (!owned) return;
        Assert.True(databaseId > 4 && Regex.IsMatch(name, @"\AGate3_Extension_[0-9a-f]{32}\z"));
        await using (var db = new SqlConnection(scratch))
        {
            await db.OpenAsync();
            await using var verify = new SqlCommand("SELECT CASE WHEN DB_ID()=@id AND EXISTS(SELECT 1 FROM sys.extended_properties WHERE class=0 AND name=N'Gate3ProofOwner' AND CONVERT(nvarchar(32),value)=@marker) THEN 1 ELSE 0 END", db);
            verify.Parameters.AddWithValue("@id", databaseId);
            verify.Parameters.AddWithValue("@marker", marker);
            Assert.Equal(1, Convert.ToInt32(await verify.ExecuteScalarAsync()));
        }
        await using var admin = new SqlConnection(master.ConnectionString);
        await admin.OpenAsync();
        await Execute(admin, $"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}];");
        owned = false;
    }
}

internal sealed class ExtensionGate3SqlPolicy
{
    public const string PackageId = "wincom.sample-group";
    public const string SoRule = "so.reference-required";
    public const string PoRule = "po.supplier-remark-required";
    sealed class Guard : IExtensionAdministrationGuard
    {
        public TenantScope Scope { get; } = new() { CompanyCode = "DEMO", BranchCode = "HQ", UserId = "user" };
        public Task<ExtensionAdminIdentity?> GetIdentityAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<ExtensionAdminIdentity?>(new(Scope, "1", new(true, true, Scope.CompanyCode, Scope.BranchCode)));
    }
    sealed class Registry(ImmutableArray<InstalledExtensionPackage> packages) : IExtensionPackageRegistry
    { public ImmutableArray<InstalledExtensionPackage> Packages => packages; }
    public ExtensionAdministrationService Admin { get; }
    public ExtensionPolicyReader Reader { get; }
    public CountingDispatcher Dispatcher { get; }
    public ExtensionGate3SqlPolicy(IDbContextFactory<AppDbContext> factory)
    {
        var guard = new Guard();
        var tenant = new Mock<ITenantScopeContext>(); tenant.Setup(x => x.TryBranchScope()).Returns(guard.Scope);
        var user = new Mock<ICurrentUserService>(); user.SetupGet(x => x.IsAuthenticated).Returns(true);
        var rules = SampleGroupRules.Create().ToArray();
        var package = new InstalledExtensionPackage(PackageId, "1.0.0", typeof(SampleGroupAssemblyMarker).Assembly.GetName().Name!, "1.0.0.0", new string('A', 64), 1)
        { Rules = rules.Select(x => x.Definition).ToImmutableArray() };
        var registry = new Registry([package]);
        Reader = new(tenant.Object, user.Object, registry, new ExtensionPolicyStore(factory));
        Admin = new(guard, factory, registry, Reader);
        Dispatcher = new(new ExtensionValidationDispatcher(factory, Reader, registry, new(registry, rules)));
    }
    public async Task EnableAsync(string rule)
    {
        await Admin.SetPackageApprovalAsync(PackageId, true, null);
        await Admin.SetActivationAsync(PackageId, ExtensionPolicyScope.Company, true, null);
        await Admin.SetRuleBindingAsync(PackageId, ExtensionPolicyScope.Company, rule, true, true, null, null);
    }
    internal sealed class CountingDispatcher(IExtensionValidationDispatcher actual) : IExtensionValidationDispatcher
    {
        public int Pins, Validations;
        public readonly List<ExtensionSaveOperation> Operations = [];
        public void Reset() { Pins = Validations = 0; Operations.Clear(); }
        public ValueTask<ExtensionRuleSetSnapshot> PinAsync(ExtensionExecutionScope scope, CancellationToken cancellationToken = default)
        { Pins++; return actual.PinAsync(scope, cancellationToken); }
        public ValueTask<ExtensionValidationResult> ValidateAsync(ExtensionRuleSetSnapshot rules, ExtensionDocumentSnapshot document, CancellationToken cancellationToken = default)
        { Validations++; Operations.Add(document.Scope.Operation); return actual.ValidateAsync(rules, document, cancellationToken); }
        public void AssertOne(ExtensionSaveOperation operation)
        { Assert.Equal(1, Pins); Assert.Equal(1, Validations); Assert.Equal(operation, Assert.Single(Operations)); Reset(); }
    }
}

internal sealed class Gate3RealNumbering(IInventoryTenantContext tenant) : IDocumentNumberingService
{
    readonly DocumentNumberingService actual = new(tenant);
    public int Calls;
    public int CompletedAllocations;
    public bool FailAfterAllocation;
    public async Task<DocumentNumberResult> NextAsync(AppDbContext db, string module, string extraPrefix, DateTime documentDate,
        DocumentNumberRequestMode mode, string currentDocNo, CancellationToken ct)
    {
        Assert.NotNull(db.Database.CurrentTransaction);
        Calls++;
        var result = await actual.NextAsync(db, module, extraPrefix, documentDate, mode, currentDocNo, ct);
        CompletedAllocations++;
        if (FailAfterAllocation) throw new InvalidOperationException("Gate 3 proof: forced failure after real transactional allocation");
        return result;
    }
}
