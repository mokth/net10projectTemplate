using System.Globalization;
using ErpWeb.Core.Extensions;
using ErpWeb.Extensions.Abstractions;
using ErpWeb.Model.Entities.Sales;

namespace ErpWeb.Core.Sales;

public sealed partial class SaSoService
{
    // Shared pure normalization: these exact values are validated and subsequently persisted.
    private sealed record CanonicalExtensionHeader(string? ProjId, string? Ref1);
    private static CanonicalExtensionHeader CaptureExtensionHeader(string? project, string? reference)
        => new(TruncateOptional(project, 20), TruncateOptional(reference, 50));

    private Task ValidateExtensionAsync(ExtensionRuleSetSnapshot pin, CanonicalExtensionHeader header,
        IReadOnlyList<PreparedLine> lines, CancellationToken cancellationToken)
        => ExtensionSaveValidation.ValidateAsync(_extensions, pin, new(pin.Scope,
            new Dictionary<string, string?> { ["ProjId"] = header.ProjId, ["Ref1"] = header.Ref1 },
            lines.Select((line, index) => new ExtensionLineSnapshot(index + 1, new Dictionary<string, string?>
            {
                ["ICode"] = line.ICode, ["OrderType"] = line.OrderType,
                ["StdQty"] = line.StdQty.ToString(CultureInfo.InvariantCulture)
            }))), _logger, cancellationToken);

    private Task ValidateQuotationExtensionAsync(ExtensionRuleSetSnapshot pin, SaQt quotation, string userId,
        CanonicalExtensionHeader header, CancellationToken cancellationToken)
        => ExtensionSaveValidation.ValidateAsync(_extensions, pin, new(
            new(quotation.CompanyCode, quotation.BranchCode, userId, ExtensionSaveOperation.QuotationImport),
            new Dictionary<string, string?> { ["ProjId"] = header.ProjId, ["Ref1"] = header.Ref1 },
            quotation.Details.OrderBy(x => x.Line).Select((line, index) => new ExtensionLineSnapshot(index + 1,
                new Dictionary<string, string?> { ["ICode"] = line.ICode, ["OrderType"] = line.OrderType,
                    ["StdQty"] = line.StdQty.ToString(CultureInfo.InvariantCulture) }))), _logger, cancellationToken);
}
