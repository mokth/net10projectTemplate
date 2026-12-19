using System.Reflection;
using ErpWeb.Extensions.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ErpWeb.Extensions.Host;

public static class ExtensionServiceCollectionExtensions
{
    public static IServiceCollection AddErpWebExtensions(this IServiceCollection services,IConfiguration configuration,
        string contentRoot,IEnumerable<Assembly> compiledAssemblies,
        Func<IEnumerable<IExtensionRuleValidator>>? compiledRuleFactory = null)
    {
        var options=configuration.GetSection(CustomerExtensionOptions.SectionName).Get<CustomerExtensionOptions>() ?? new();
        var path=string.IsNullOrWhiteSpace(options.ReleaseManifestPath)?null:Path.GetFullPath(options.ReleaseManifestPath,contentRoot);
        var assemblies = compiledAssemblies.ToArray();
        var registry=ExtensionPackageRegistry.Create(assemblies,options.AllowedPackageIds ?? [],path);
        services.AddSingleton<IExtensionPackageRegistry>(registry);
        services.AddSingleton(new ExtensionRuleCatalogue(registry, compiledRuleFactory?.Invoke() ?? []));
        services.AddSingleton(new ExtensionPageCatalogue(registry, assemblies));
        var adminOptions = configuration.GetSection("CustomerExtensions:Administration").Get<ExtensionAdministrationOptions>() ?? new();
        services.AddSingleton(new ExtensionAdministrationGrants(adminOptions));
        services.AddScoped<IExtensionAdministrationGuard, ExtensionAdministrationGuard>();
        services.AddScoped<IExtensionPolicyStore, ExtensionPolicyStore>();
        services.AddScoped<IExtensionHealthService, ExtensionHealthService>();
        services.AddScoped<ExtensionPolicyReader>();
        services.AddScoped<IExtensionPolicyReader>(sp => sp.GetRequiredService<ExtensionPolicyReader>());
        services.AddScoped<ISoExtensionFieldAuthority, SoExtensionFieldAuthority>();
        services.AddScoped<IPoExtensionFieldAuthority, PoExtensionFieldAuthority>();
        services.AddScoped<ExtensionAdministrationService>();
        services.AddScoped<IExtensionAdministrationService>(sp => sp.GetRequiredService<ExtensionAdministrationService>());
        services.AddScoped<IExtensionPageBindingAdministration>(sp => sp.GetRequiredService<ExtensionAdministrationService>());
        services.AddScoped<ExtensionPageEntitlement>();
        services.AddScoped<IExtensionPageEntitlement>(sp => sp.GetRequiredService<ExtensionPageEntitlement>());
        services.AddScoped<IExtensionMenuEntitlement>(sp => sp.GetRequiredService<ExtensionPageEntitlement>());
        services.AddScoped<ICommercialPageRouter, CommercialPageRouter>();
        services.AddScoped<IExtensionValidationDispatcher,ExtensionValidationDispatcher>();
        return services;
    }
}
