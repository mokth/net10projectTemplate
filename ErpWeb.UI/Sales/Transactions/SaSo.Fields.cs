using ErpWeb.Extensions.Abstractions;

namespace ErpWeb.UI.Sales.Transactions;

public partial class SaSo
{
    protected sealed class SoFieldDraft(SoExtensionFieldView view)
    {
        public SoExtensionFieldView View { get; } = view;
        public SoExtensionFieldValue? Value { get; set; } = view.Value;
        public bool Changed => Value != View.Value;
        public DateTime? Date => Value?.Date?.ToDateTime(TimeOnly.MinValue);
        public string Key => $"SoField.{View.ExtensionId}.{View.FieldId}";
    }

    protected List<SoFieldDraft> SoFieldDrafts { get; private set; } = [];
    private short? _soFieldSourceRevision;
    private bool _canAddSoFields;

    private void ResetSoFields() { SoFieldDrafts = []; _soFieldSourceRevision = null; }

    private void LoadNewSoFields(IEnumerable<SoExtensionFieldSpec> specs) => SoFieldDrafts = specs
        .Select(s => new SoFieldDraft(new(s.ExtensionId, s.Definition.FieldId, s.Definition.Label, s.Definition.Kind, null, s))).ToList();

    private void LoadSoFields(ErpWeb.Core.Sales.SaSoDocument document)
    {
        SoFieldDrafts = document.SoFields.Select(v => new SoFieldDraft(v)).ToList();
        _soFieldSourceRevision = document.SoFieldSourceRevision;
    }

    protected bool CanEditSoField(SoFieldDraft field) => field.View.Editable is not null && CanEditDocument
        && !IsLoading && !IsSubmitting && (IsNewMode ? _canAddSoFields : CanEditPermission);

    protected void ChangeSoField(SoFieldDraft field, SoExtensionFieldValue? value)
    {
        if (!SoFieldDrafts.Contains(field) || !CanEditSoField(field)) return;
        field.Value = value;
        ValidationErrors.Remove(field.Key);
        MarkDirtyOnly();
    }

    protected void ChangeSoText(SoFieldDraft field, string? value) => ChangeSoField(field,
        string.IsNullOrEmpty(value) ? null : new SoExtensionFieldValue(Text: value));
    protected void ChangeSoBoolean(SoFieldDraft field, bool? value) => ChangeSoField(field,
        value.HasValue ? new SoExtensionFieldValue(Boolean: value) : null);
    protected void ChangeSoDate(SoFieldDraft field, DateTime? value) => ChangeSoField(field,
        value.HasValue ? new SoExtensionFieldValue(Date: DateOnly.FromDateTime(value.Value)) : null);
    protected void ChangeSoDecimal(SoFieldDraft field, decimal? value) => ChangeSoField(field,
        value.HasValue ? new SoExtensionFieldValue(Decimal: value) : null);

    private IReadOnlyList<SoExtensionFieldPatch> BuildSoFieldPatches() => SoFieldDrafts.Where(d => d.Changed && d.View.Editable is not null)
        .Select(d =>
        {
            var s = d.View.Editable!;
            return new SoExtensionFieldPatch(s.ExtensionId, s.Definition.FieldId, s.PackageVersion, s.CatalogueSha256,
                s.Definition.BehaviorVersion, s.GlobalVersion, s.CompanyVersion, d.Value, s.ExpectedCompanyCode, s.ExpectedBranchCode);
        }).ToList();
}
