using ErpWeb.Extensions.Abstractions;
using ErpWeb.Model.Data;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Extensions.Host;

public static class ExtensionRuleSchema
{
    public static async Task<bool> ExistsAsync(AppDbContext db, CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("Extension metadata must be read before starting a document transaction.");
        await db.Database.OpenConnectionAsync(cancellationToken);
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = db.Database.IsSqlServer() ? """
            SELECT CASE WHEN OBJECT_ID(N'dbo.AdCompanyRuleBinding',N'U') IS NOT NULL THEN 1
              WHEN HAS_PERMS_BY_NAME(DB_NAME(),N'DATABASE',N'VIEW DEFINITION')=1
                OR HAS_PERMS_BY_NAME(N'dbo',N'SCHEMA',N'VIEW DEFINITION')=1 THEN 0 ELSE -1 END;
            """ : db.Database.ProviderName?.Contains("Sqlite", StringComparison.Ordinal) == true
            ? "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='AdCompanyRuleBinding';"
            : throw new ExtensionPolicyUnavailableException("The extension metadata provider is unsupported.");
        command.CommandTimeout = 15;
        var exists = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
        if (exists < 0) throw new ExtensionPolicyUnavailableException("Extension metadata visibility is insufficient to verify that server rules are absent. Contact the deployment administrator.");
        return exists > 0;
    }
}
