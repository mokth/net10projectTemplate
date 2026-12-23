namespace ErpWeb.Core.Reporting;

public interface IReportDataProviderResolver
{
    IReportDataProvider? Resolve(string module, string docType);
}

public sealed class ReportDataProviderResolver : IReportDataProviderResolver
{
    private readonly Dictionary<(string Module, string DocType), IReportDataProvider> _providers;

    public ReportDataProviderResolver(IEnumerable<IReportDataProvider> providers)
    {
        _providers = new Dictionary<(string Module, string DocType), IReportDataProvider>(new KeyComparer());
        foreach (var provider in providers)
        {
            _providers[(provider.Module, provider.DocType)] = provider;
        }
    }

    public IReportDataProvider? Resolve(string module, string docType) =>
        _providers.TryGetValue((module, docType), out var provider) ? provider : null;

    private sealed class KeyComparer : IEqualityComparer<(string Module, string DocType)>
    {
        public bool Equals((string Module, string DocType) x, (string Module, string DocType) y) =>
            string.Equals(x.Module, y.Module, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.DocType, y.DocType, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Module, string DocType) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Module),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.DocType));
    }
}
