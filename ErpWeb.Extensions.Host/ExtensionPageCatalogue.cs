using System.Collections.Immutable;
using System.Reflection;
using System.Text.RegularExpressions;
using ErpWeb.Extensions.Abstractions;
using Microsoft.AspNetCore.Components;

namespace ErpWeb.Extensions.Host;

public sealed record InstalledExtensionPage(InstalledExtensionPackage Package, ExtensionPageDefinition Definition, Type Component);

/// <summary>Only the integrity-checked, host-referenced release can register component types.</summary>
public sealed class ExtensionPageCatalogue
{
    public ImmutableArray<Assembly> Assemblies { get; }
    public ImmutableArray<InstalledExtensionPage> Pages { get; }
    public ExtensionPageCatalogue(IExtensionPackageRegistry registry, IEnumerable<Assembly> assemblies)
    {
        Assemblies = assemblies.ToImmutableArray();
        var builder = ImmutableArray.CreateBuilder<InstalledExtensionPage>();
        foreach (var package in registry.Packages)
        {
            var assembly = Assemblies.Single(x => x.GetName().Name == package.AssemblyName);
            foreach (var definition in Validate(assembly, package.Pages))
                builder.Add(new(package, definition, assembly.GetType(definition.ComponentType, throwOnError: true)!));
        }
        Pages = builder.ToImmutable();
        if (Pages.Where(x => x.Definition.ScreenKind == ExtensionPageRoute.StandaloneScreenKind).GroupBy(x => x.Definition.MenuCode, StringComparer.OrdinalIgnoreCase).Any(x => x.Count() != 1))
            throw new InvalidOperationException("Duplicate extension menu code.");
    }
    public InstalledExtensionPage? Find(string extensionId, string pageId) => Pages.SingleOrDefault(x =>
        string.Equals(x.Package.ExtensionId, extensionId, StringComparison.Ordinal) && string.Equals(x.Definition.PageId, pageId, StringComparison.Ordinal));
    public InstalledExtensionPage? FindMenu(string menuCode) => Pages.SingleOrDefault(x => x.Definition.ScreenKind == ExtensionPageRoute.StandaloneScreenKind && string.Equals(x.Definition.MenuCode, menuCode, StringComparison.OrdinalIgnoreCase));

    public static ImmutableArray<ExtensionPageDefinition> Validate(Assembly assembly, ImmutableArray<ExtensionPageDefinition> definitions)
    {
        if (definitions.IsDefault || definitions.Length > 32) throw new InvalidOperationException("Invalid page descriptor catalogue.");
        foreach (var definition in definitions)
        {
            if (definition is null || definition.PageId is null || definition.PageId.Length > 80 || !Regex.IsMatch(definition.PageId, @"\A[a-z][a-z0-9-]*\z")
                || definition.MenuCode is null || !(definition.ScreenKind == ExtensionPageRoute.StandaloneScreenKind
                    ? Regex.IsMatch(definition.MenuCode, @"\AEXT_[A-Z0-9_]{1,46}\z")
                    : ExtensionPageRoute.IsCommercialScreen(definition.ScreenKind) && ExtensionPageRoute.IsCommercialMenu(definition.MenuCode))
                || string.IsNullOrWhiteSpace(definition.Label) || definition.Label.Length > 100 || definition.BehaviorVersion <= 0
                || string.IsNullOrWhiteSpace(definition.ComponentType) || definition.ComponentType.Length > 300 || definition.SortOrder is < 0 or > 100000)
                throw new InvalidOperationException("Invalid extension page descriptor.");
            var type = assembly.GetType(definition.ComponentType, throwOnError: false, ignoreCase: false);
            var marker = type?.GetCustomAttribute<ExtensionPageAttribute>(inherit: false);
            if (type is null || type.Assembly != assembly || !type.IsPublic || type.IsAbstract || type.ContainsGenericParameters
                || !typeof(IComponent).IsAssignableFrom(type) || type.GetCustomAttributes<RouteAttribute>(inherit: true).Any()
                || marker?.PageId != definition.PageId || marker.BehaviorVersion != definition.BehaviorVersion
                || (ExtensionPageRoute.IsCommercialScreen(definition.ScreenKind) &&
                    (marker.MenuCode != definition.MenuCode || marker.ScreenKind != definition.ScreenKind || type.GetProperty("ChildContent") is not { PropertyType: var childType } child || childType != typeof(RenderFragment)
                    || child.SetMethod?.IsPublic != true || child.GetCustomAttribute<ParameterAttribute>() is null)))
                throw new InvalidOperationException("A declared page must identify a marked, non-routed compiled component with matching behavior version.");
        }
        if (definitions.Select(x => x.PageId).Distinct(StringComparer.Ordinal).Count() != definitions.Length
            || definitions.Where(x => x.ScreenKind == ExtensionPageRoute.StandaloneScreenKind).GroupBy(x => x.MenuCode, StringComparer.OrdinalIgnoreCase).Any(x => x.Count() != 1)
            || definitions.Select(x => x.ComponentType).Distinct(StringComparer.Ordinal).Count() != definitions.Length)
            throw new InvalidOperationException("Duplicate extension page, component or menu descriptor.");
        return definitions;
    }
}
