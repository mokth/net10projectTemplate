using ErpWeb.Extensions.Abstractions;

namespace ErpWeb.UI.Purchase.Transactions;

public partial class PoOrder
{
    protected sealed class PoFieldDraft(PoExtensionFieldView view)
    {
        public PoExtensionFieldView View { get; } = view;
        public SoExtensionFieldValue? Value { get; set; } = view.Value;
        public bool Changed => Value != View.Value;
        public DateTime? Date => Value?.Date?.ToDateTime(TimeOnly.MinValue);
        public string Key => $"PoField.{View.ExtensionId}.{View.FieldId}";
    }

    protected List<PoFieldDraft> PoFieldDrafts { get; private set; } = [];
    private short? _poFieldSourceRevision;
    private bool _canAddPoFields;

    private void ResetPoFields() { PoFieldDrafts = []; _poFieldSourceRevision = null; }

    private void LoadNewPoFields(IEnumerable<PoExtensionFieldSpec> specs) => PoFieldDrafts = specs
        .Select(s => new PoFieldDraft(new(s.ExtensionId, s.Definition.FieldId, s.Definition.Label, s.Definition.Kind, null, s))).ToList();

    private void LoadPoFields(ErpWeb.Core.Purchase.PoOrderDocument document)
    {
        PoFieldDrafts = document.PoFields.Select(v => new PoFieldDraft(v)).ToList();
        _poFieldSourceRevision = document.PoFieldSourceRevision;
    }

    protected bool CanEditPoField(PoFieldDraft field) => field.View.Editable is not null && CanEditDocument
        && !IsLoading && !IsSubmitting && ((IsNewMode || IsCopyMode) ? _canAddPoFields : CanEditPermission);

    protected void ChangePoField(PoFieldDraft field, SoExtensionFieldValue? value)
    {
        if (!PoFieldDrafts.Contains(field) || !CanEditPoField(field)) return;
        field.Value = value;
        ValidationErrors.Remove(field.Key);
        MarkDirtyOnly();
    }

    protected void ChangePoText(PoFieldDraft field, string? value) => ChangePoField(field,
        string.IsNullOrEmpty(value) ? null : new SoExtensionFieldValue(Text: value));
    protected void ChangePoBoolean(PoFieldDraft field, bool? value) => ChangePoField(field,
        value.HasValue ? new SoExtensionFieldValue(Boolean: value) : null);
    protected void ChangePoDate(PoFieldDraft field, DateTime? value) => ChangePoField(field,
        value.HasValue ? new SoExtensionFieldValue(Date: DateOnly.FromDateTime(value.Value)) : null);
    protected void ChangePoDecimal(PoFieldDraft field, decimal? value) => ChangePoField(field,
        value.HasValue ? new SoExtensionFieldValue(Decimal: value) : null);

    private IReadOnlyList<PoExtensionFieldPatch> BuildPoFieldPatches() => PoFieldDrafts.Where(d => d.Changed && d.View.Editable is not null)
        .Select(d =>
        {
            var s = d.View.Editable!;
            return new PoExtensionFieldPatch(s.ExtensionId, s.Definition.FieldId, s.PackageVersion, s.CatalogueSha256,
                s.Definition.BehaviorVersion, s.GlobalVersion, s.CompanyVersion, d.Value, s.ExpectedCompanyCode, s.ExpectedBranchCode);
        }).ToList();
}
