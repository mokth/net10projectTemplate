using System.Xml.Linq;
using ErpWeb.Extensions.Abstractions;
using ErpWeb.Extensions.Host;
using ErpWeb.Extensions.SampleGroup;

namespace ErpWeb.Tests.Extensions;

public sealed class ExtensionArchitectureBoundaryTests
{
    [Fact]
    public void Sample_package_has_no_direct_forbidden_type_or_route_references()
        =>Assert.Empty(ExtensionArchitectureInspector.Inspect(typeof(SampleGroupAssemblyMarker).Assembly.Location));
    [Fact]
    public void Intentionally_unsafe_fixture_is_rejected_without_loading_its_code()
    {
        var path=Path.Combine(AppContext.BaseDirectory,"test-fixtures","ErpWeb.Extensions.TestFixtures.Unsafe.dll");
        Assert.True(File.Exists(path),"Negative fixture must be copied by the test build target.");
        var issues=ExtensionArchitectureInspector.Inspect(path);
        Assert.Contains(issues,x=>x.Code=="MODEL_REFERENCE");Assert.Contains(issues,x=>x.Code=="SQL_REFERENCE");
        Assert.Contains(issues,x=>x.Code=="SERVICE_LOCATOR");Assert.Contains(issues,x=>x.Code=="ROUTES_NOT_ENABLED_IN_FOUNDATION");
        Assert.Contains(issues,x=>x.Code=="MODULE_INITIALIZER");
        Assert.Contains(issues,x=>x.Code=="EF_REFERENCE");
        Assert.Contains(issues,x=>x.Code=="HOST_REFERENCE");
        Assert.Contains(issues,x=>x.Code=="PROTECTED_DOMAIN" && x.TypeName.StartsWith("ErpWeb.Core.Costing."));
        Assert.Contains(issues,x=>x.Code=="PROTECTED_DOMAIN" && x.TypeName.StartsWith("ErpWeb.Core.Inventory."));
        Assert.DoesNotContain(AppDomain.CurrentDomain.GetAssemblies(),x=>x.GetName().Name=="ErpWeb.Extensions.TestFixtures.Unsafe");
    }
    [Fact]
    public void Abstractions_has_no_erp_references_and_project_graph_preserves_the_core_boundary()
    {
        Assert.DoesNotContain(typeof(ExtensionContract).Assembly.GetReferencedAssemblies(),x=>x.Name!.StartsWith("ErpWeb.",StringComparison.Ordinal));
        var root=Root();
        string[] References(string project)=>XDocument.Load(Path.Combine(root,project,project+".csproj")).Descendants("ProjectReference").Select(x=>(string)x.Attribute("Include")!).ToArray();
        Assert.Empty(References("ErpWeb.Extensions.Abstractions"));
        Assert.Contains(References("ErpWeb.Core"),x=>x.Contains("Extensions.Abstractions",StringComparison.Ordinal));
        Assert.DoesNotContain(References("ErpWeb.Core"),x=>x.Contains("Extensions.Host",StringComparison.Ordinal)||x.Contains("SampleGroup",StringComparison.Ordinal));
        Assert.DoesNotContain(References("ErpWeb.UI"),x=>x.Contains("Extensions.Host",StringComparison.Ordinal)||x.Contains("SampleGroup",StringComparison.Ordinal));
        Assert.DoesNotContain(References("ErpWeb"),x=>x.Contains("TestFixtures",StringComparison.Ordinal));
    }
    internal static string Root()
    {
        for(var d=new DirectoryInfo(AppContext.BaseDirectory);d is not null;d=d.Parent)
            if(File.Exists(Path.Combine(d.FullName,"ErpWeb.slnx")))return d.FullName;
        throw new InvalidOperationException("Repository root not found.");
    }
}
