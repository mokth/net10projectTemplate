using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection.Repositories;

namespace ErpWeb.ReportDesigner;

// Designer sessions intentionally do not survive a worker restart.
internal sealed class DesignerMemoryKeyRepository : IXmlRepository
{
    private readonly List<XElement> _elements = new();

    public IReadOnlyCollection<XElement> GetAllElements()
    {
        lock (_elements) return _elements.Select(e => new XElement(e)).ToArray();
    }

    public void StoreElement(XElement element, string friendlyName)
    {
        lock (_elements) _elements.Add(new XElement(element));
    }
}
