using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace ErpWeb.Extensions.Host;

public sealed record ExtensionArchitectureIssue(string Code,string TypeName);

/// <summary>Release/CI defense in depth for trusted first-party packages; not a runtime sandbox.</summary>
public static class ExtensionArchitectureInspector
{
    public static ImmutableArray<ExtensionArchitectureIssue> Inspect(string assemblyPath)
    {
        using var stream=File.OpenRead(assemblyPath);
        using var pe=new PEReader(stream);
        if(!pe.HasMetadata)throw new InvalidOperationException("Extension is not a managed assembly.");
        var md=pe.GetMetadataReader();var issues=ImmutableArray.CreateBuilder<ExtensionArchitectureIssue>();
        foreach(var handle in md.TypeReferences)
        {
            var type=md.GetTypeReference(handle);
            var name=md.GetString(type.Namespace)+"."+md.GetString(type.Name);
            string? code=name switch {
                _ when name.StartsWith("ErpWeb.Model.",StringComparison.Ordinal)=>"MODEL_REFERENCE",
                _ when name.StartsWith("ErpWeb.Extensions.Host.",StringComparison.Ordinal)=>"HOST_REFERENCE",
                _ when name.StartsWith("Microsoft.EntityFrameworkCore.",StringComparison.Ordinal)=>"EF_REFERENCE",
                _ when name.StartsWith("Microsoft.Data.SqlClient.",StringComparison.Ordinal)
                    || name.StartsWith("System.Data.SqlClient.",StringComparison.Ordinal)
                    || name=="System.Data.Common.DbConnection"=>"SQL_REFERENCE",
                "ErpWeb.Extensions.Abstractions.IExtensionHealthService"=>"HOST_ADMIN_REFERENCE",
                "System.IServiceProvider" or "Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions"
                    or "Microsoft.Extensions.DependencyInjection.IServiceScopeFactory"
                    or "Microsoft.Extensions.DependencyInjection.IServiceScope"
                    or "Microsoft.Extensions.DependencyInjection.IKeyedServiceProvider"=>"SERVICE_LOCATOR",
                _ when name.StartsWith("ErpWeb.Core.Inventory.",StringComparison.Ordinal)
                    || name.StartsWith("ErpWeb.Core.StockLedger.",StringComparison.Ordinal)
                    || name.StartsWith("ErpWeb.Core.Costing.",StringComparison.Ordinal)
                    || name.StartsWith("ErpWeb.Core.Production.",StringComparison.Ordinal)=>"PROTECTED_DOMAIN",
                "Microsoft.AspNetCore.Components.RouteAttribute"=>"ROUTES_NOT_ENABLED_IN_FOUNDATION",
                "System.Runtime.CompilerServices.ModuleInitializerAttribute"=>"MODULE_INITIALIZER",
                _=>null};
            if(code is not null)issues.Add(new(code,name));
        }
        foreach(var handle in md.TypeDefinitions)
        {
            var type=md.GetTypeDefinition(handle);
            if(md.GetString(type.Name)!="<Module>")continue;
            foreach(var methodHandle in type.GetMethods())
                if(md.GetString(md.GetMethodDefinition(methodHandle).Name)==".cctor")
                    issues.Add(new("MODULE_INITIALIZER","<Module>..cctor"));
        }
        return issues.Distinct().ToImmutableArray();
    }
}
