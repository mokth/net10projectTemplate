using System.Globalization;
using ErpWeb.Core.Extensions;
using ErpWeb.Extensions.Abstractions;

namespace ErpWeb.Core.Purchase;

public sealed partial class PoOrderService
{
    private sealed record CanonicalExtensionHeader(string? SiRemark);
    private static CanonicalExtensionHeader CaptureExtensionHeader(string? remark) => new(TruncateOptional(remark, 500));

    private Task ValidateExtensionAsync(ExtensionRuleSetSnapshot pin, CanonicalExtensionHeader header,
        IReadOnlyList<PreparedLine> lines, CancellationToken cancellationToken)
        => ExtensionSaveValidation.ValidateAsync(_extensions, pin, new(pin.Scope,
            new Dictionary<string, string?> { ["SiRemark"] = header.SiRemark },
            lines.Select((line, index) => new ExtensionLineSnapshot(index + 1, new Dictionary<string, string?>
            { ["ICode"] = line.ICode, ["PurchaseQty"] = line.PoPurQty.ToString(CultureInfo.InvariantCulture),
                ["StdQty"] = line.PoQty.ToString(CultureInfo.InvariantCulture) }))), _logger, cancellationToken);
}
