using System.Collections.Immutable;
using ErpWeb.Extensions.Abstractions;

namespace ErpWeb.Extensions.SampleGroup;

public static class SampleGroupRules
{
    public static IEnumerable<IExtensionRuleValidator> Create() =>
    [
        new RequiredHeaderRule(new("so.project-required", "Sales order project required", 1, ExtensionDocumentKind.SalesOrder, "ProjId")),
        new RequiredHeaderRule(new("so.reference-required", "Sales order reference required", 1, ExtensionDocumentKind.SalesOrder, "Ref1")),
        new RequiredHeaderRule(new("po.supplier-remark-required", "Purchase order supplier remark required", 1, ExtensionDocumentKind.PurchaseOrder, "SiRemark"))
    ];

    sealed class RequiredHeaderRule(ExtensionRuleDefinition definition) : IExtensionRuleValidator
    {
        public string ExtensionId => "wincom.sample-group";
        public ExtensionRuleDefinition Definition => definition;
        public ExtensionValidationResult Validate(ExtensionDocumentSnapshot document,
            ImmutableDictionary<string, string> settings, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!document.Header.TryGetValue(definition.RequiredHeaderField, out var value))
                throw new InvalidOperationException("The canonical field required by this validator is unavailable.");
            return string.IsNullOrWhiteSpace(value)
                ? new([new(definition.RequiredHeaderField, definition.Label + ".")]) : ExtensionValidationResult.Valid;
        }
    }
}
