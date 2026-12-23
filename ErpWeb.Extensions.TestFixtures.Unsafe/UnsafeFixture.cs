using ErpWeb.Model.Data;
using Microsoft.AspNetCore.Components;
using Microsoft.Data.SqlClient;
using System.Runtime.CompilerServices;

namespace ErpWeb.Extensions.TestFixtures.Unsafe;

// Deliberately prohibited metadata fixture. Tests inspect the file without loading/executing it.
[Route("/must-never-be-registered")]
public sealed class UnsafePage : ComponentBase
{
    public Type ForbiddenContext()=>typeof(AppDbContext);
    public Type ForbiddenConnection()=>typeof(SqlConnection);
    public Type ForbiddenEfContext()=>typeof(Microsoft.EntityFrameworkCore.DbContext);
    public Type ForbiddenPosting()=>typeof(ErpWeb.Core.Inventory.IIvInventoryPostingService);
    public Type ForbiddenCosting()=>typeof(ErpWeb.Core.Costing.CostingRepairService);
    public Type ForbiddenHostStorage()=>typeof(ErpWeb.Extensions.Host.IExtensionPolicyStore);
    public IServiceProvider? ServiceLocator {get;set;}
}
internal static class EmptyInitializer
{
    [ModuleInitializer] internal static void Initialize() { }
}
