using System.Text.RegularExpressions;
using ErpWeb.Core.Services;
using ErpWeb.Extensions.Abstractions;
using ErpWeb.Extensions.Host;
using ErpWeb.Model.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace ErpWeb.Tests.Extensions;

public sealed class LocalExtensionSqlFactAttribute : FactAttribute
{
    public LocalExtensionSqlFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ERP_EXTENSION_SQL_PROOF_CONNECTION")))
            Skip = "Opt-in local SQL scratch proof; ERP_EXTENSION_SQL_PROOF_CONNECTION is not supplied. No SQL pass is claimed.";
    }
}

public sealed class ExtensionSqlServerProofTests
{
    sealed class Factory(string connection) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(connection).Options);
    }
    sealed class Guard : IExtensionAdministrationGuard
    {
        public TenantScope Scope = new() { CompanyCode = "COMPA", BranchCode = "MAIN", UserId = "OWNER" };
        public Task<ExtensionAdminIdentity?> GetIdentityAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<ExtensionAdminIdentity?>(new(Scope, "1", new(true, true, Scope.CompanyCode, Scope.BranchCode)));
    }

    [LocalExtensionSqlFact]
    public async Task Actual_SQL_metadata_DDL_idempotence_rowversion_serialization_atomic_rollback_and_immutable_audit()
    {
        var supplied = new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("ERP_EXTENSION_SQL_PROOF_CONNECTION"));
        var host = supplied.DataSource.Split('\\')[0];
        Assert.True(host == "." || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase), "Only the local Windows SQL instance is accepted.");
        supplied.InitialCatalog = "master"; supplied.ConnectTimeout = 10; supplied.Pooling = false;
        var name = "Gate2_Extension_" + Guid.NewGuid().ToString("N");
        Assert.Matches(@"\AGate2_Extension_[0-9a-f]{32}\z", name);
        var marker = Guid.NewGuid().ToString("N");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = deadline.Token;
        await using var master = new SqlConnection(supplied.ConnectionString);
        await master.OpenAsync(ct);
        var created = false; int databaseId = 0;
        var scratch = new SqlConnectionStringBuilder(supplied.ConnectionString) { InitialCatalog = name }.ConnectionString;
        async Task Execute(SqlConnection connection, string sql, CancellationToken token)
        {
            await using var command = new SqlCommand(sql, connection) { CommandTimeout = 20 };
            await command.ExecuteNonQueryAsync(token);
        }
        try
        {
            await Execute(master, $"CREATE DATABASE [{name}]", ct);
            created = true;
            await using (var identify = new SqlCommand("SELECT database_id FROM sys.databases WHERE name=@name", master))
            {
                identify.Parameters.AddWithValue("@name", name);
                databaseId = (int)(await identify.ExecuteScalarAsync(ct))!;
            }
            Assert.True(databaseId > 4);
            await using (var sql = new SqlConnection(scratch))
            {
                await sql.OpenAsync(ct);
                await using (var stamp = new SqlCommand("EXEC sys.sp_addextendedproperty @name=N'Gate2ProofOwner',@value=@marker", sql))
                { stamp.Parameters.AddWithValue("@marker", marker); await stamp.ExecuteNonQueryAsync(ct); }
                var root = ExtensionArchitectureBoundaryTests.Root();
                foreach (var repetition in Enumerable.Range(0, 2))
                    foreach (var script in new[] { "create-extension-foundation.sql", "create-extension-settings.sql" })
                        await Execute(sql, await File.ReadAllTextAsync(Path.Combine(root, "scripts", script), ct), ct);
            }

            var factory = new Factory(scratch); var guard = new Guard();
            var tenant = new Mock<ITenantScopeContext>(); tenant.Setup(x => x.TryBranchScope()).Returns(() => guard.Scope);
            var user = new Mock<ICurrentUserService>(); user.SetupGet(x => x.IsAuthenticated).Returns(true);
            var registry = new ExtensionAdministrationTests.PackageRegistry();
            var reader = new ExtensionPolicyReader(tenant.Object, user.Object, registry, new ExtensionPolicyStore(factory));
            ExtensionAdministrationService Admin() => new(guard, factory, registry, reader);
            const string id = "wincom.sample-group";
            await Admin().SetPackageApprovalAsync(id, true, null, ct);
            await Admin().SetActivationAsync(id, ExtensionPolicyScope.Company, true, null, ct);
            await Admin().SetActivationAsync(id, ExtensionPolicyScope.CurrentBranch, false, null, ct);
            var denied = Assert.Single((await reader.ReadAsync(ct)).Packages); Assert.False(denied.IsEnabled);
            await Admin().ResetBranchActivationAsync(id, denied.Branch!.RowVersion, ct);
            var before = Assert.Single((await reader.ReadAsync(ct)).Packages); Assert.True(before.IsEnabled);
            async Task<bool> CompetingUpdate()
            {
                try { await Admin().SetActivationAsync(id, ExtensionPolicyScope.Company, false, before.Company!.RowVersion, ct); return true; }
                catch (ExtensionConcurrencyException) { return false; }
            }
            var outcomes = await Task.WhenAll(CompetingUpdate(), CompetingUpdate());
            Assert.Single(outcomes, x => x); Assert.Single(outcomes, x => !x);

            var state = await reader.ReadAsync(ct);
            await using var db = factory.CreateDbContext();
            var auditCount = await db.AdExtensionOperationAudits.CountAsync(ct);
            await using (var sql = new SqlConnection(scratch))
            {
                await sql.OpenAsync(ct);
                await Execute(sql, "CREATE OR ALTER TRIGGER dbo.Gate2ProofRejectAudit ON dbo.AdExtensionOperationAudit AFTER INSERT AS BEGIN SET NOCOUNT ON; THROW 51290, 'Fixture audit rejection', 1; END;", ct);
            }
            await Assert.ThrowsAsync<DbUpdateException>(() => Admin().SetSettingAsync(id, ExtensionPolicyScope.Company, "support.reference", "Rejected", null, ct));
            Assert.Equal(state.CompanyVersion, (await reader.ReadAsync(ct)).CompanyVersion);
            Assert.False(await db.AdExtensionSettings.AnyAsync(ct)); Assert.Equal(auditCount, await db.AdExtensionOperationAudits.CountAsync(ct));
            await using (var sql = new SqlConnection(scratch))
            {
                await sql.OpenAsync(ct);
                await Execute(sql, "DROP TRIGGER dbo.Gate2ProofRejectAudit;", ct);
                var rejected = await Assert.ThrowsAsync<SqlException>(() => Execute(sql, "DELETE FROM dbo.AdExtensionOperationAudit;", ct));
                Assert.Equal(51207, rejected.Number);
            }
            var package = Assert.Single(state.Packages);
            await Admin().SetPackageApprovalAsync(id, false, package.PackageRowVersion, ct);
            Assert.False(Assert.Single((await reader.ReadAsync(ct)).Packages).IsEnabled);
            guard.Scope = new() { CompanyCode = "COMPB", BranchCode = "MAIN", UserId = "OWNER" };
            Assert.Equal(0, (await reader.ReadAsync(ct)).CompanyVersion);
        }
        finally
        {
            if (created)
            {
                // Only our GUID-named database with the same ID and ownership marker may be removed.
                Assert.True(databaseId > 4 && Regex.IsMatch(name, @"\AGate2_Extension_[0-9a-f]{32}\z"));
                await using var sql = new SqlConnection(scratch);
                await sql.OpenAsync();
                await using var verify = new SqlCommand("SELECT CASE WHEN DB_ID()=@id AND EXISTS(SELECT 1 FROM sys.extended_properties WHERE class=0 AND name=N'Gate2ProofOwner' AND CONVERT(nvarchar(32),value)=@marker) THEN 1 ELSE 0 END", sql);
                verify.Parameters.AddWithValue("@id", databaseId); verify.Parameters.AddWithValue("@marker", marker);
                Assert.Equal(1, (int)(await verify.ExecuteScalarAsync())!);
                await sql.CloseAsync();
                await Execute(master, $"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}];", CancellationToken.None);
            }
        }
    }
}
