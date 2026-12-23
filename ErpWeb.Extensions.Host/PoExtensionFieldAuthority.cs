using System.Collections.Immutable;
using ErpWeb.Extensions.Abstractions;

namespace ErpWeb.Extensions.Host;

public sealed class PoExtensionFieldAuthority(IExtensionPackageRegistry registry, IExtensionPolicyReader policy) : IPoExtensionFieldAuthority
{
    public async Task<ImmutableArray<PoExtensionFieldSpec>> ReadAsync(string companyCode, string branchCode, CancellationToken cancellationToken = default)
    {
        if (!registry.Packages.Any(x => !x.PoFields.IsEmpty)) return [];
        var snapshot = await policy.ReadAsync(cancellationToken);
        if (snapshot.CompanyCode != companyCode || snapshot.BranchCode != branchCode)
            throw new ExtensionPolicyUnavailableException("PO field tenant scope changed.");
        var result = snapshot.Packages.Where(x => x.IsEnabled && x.PoFieldReleaseApproved
            && x.Settings.Any(s => s.Definition.Key == PoExtensionFieldContract.EnableSetting
                && s.Error is null && s.EffectiveValue == "true"))
            .SelectMany(x => x.Installed.PoFields.Select(d => new PoExtensionFieldSpec(x.Installed.ExtensionId,
                x.Installed.PackageVersion, x.Installed.PoFieldCatalogueSha256!, snapshot.GlobalVersion, snapshot.CompanyVersion, d,
                snapshot.CompanyCode, snapshot.BranchCode)))
            .ToImmutableArray();
        if (result.Length > SoExtensionFieldContract.MaximumFields) throw new ExtensionPolicyUnavailableException("Too many PO fields.");
        return result;
    }
}
