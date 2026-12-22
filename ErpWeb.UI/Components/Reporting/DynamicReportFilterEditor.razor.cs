using System.Globalization;
using ErpWeb.Core.Reporting;
using Microsoft.AspNetCore.Components;

namespace ErpWeb.UI.Components.Reporting;

public sealed class DynamicReportFilterFieldState
{
    public string ColumnName { get; init; } = string.Empty;
    public DynamicReportFilterOperator Operator { get; set; }
    public bool IsBlank { get; set; }
    public DateTime? DateFrom { get; set; }
    public DateTime? DateTo { get; set; }
    public string? NumberFromText { get; set; }
    public string? NumberToText { get; set; }
    public string? TextValue { get; set; }
    public string? BooleanChoice { get; set; } = string.Empty;
    public string? ValidationError { get; set; }

    public void Reset(DynamicReportColumnDescriptor descriptor)
    {
        Operator = descriptor.DefaultOperator;
        IsBlank = false;
        DateFrom = null;
        DateTo = null;
        NumberFromText = null;
        NumberToText = null;
        TextValue = null;
        BooleanChoice = string.Empty;
        ValidationError = null;
    }

    public bool TryBuildFilterInput(DynamicReportColumnDescriptor descriptor, out DynamicReportFilterInput? input)
    {
        ValidationError = null;
        input = null;

        if (IsBlank || Operator == DynamicReportFilterOperator.IsBlank)
        {
            if (!descriptor.IsNullable)
            {
                ValidationError = $"{descriptor.Label} cannot be blank.";
                return false;
            }

            input = new DynamicReportFilterInput
            {
                Column = descriptor.ColumnName,
                Operator = DynamicReportFilterOperator.IsBlank
            };
            return true;
        }

        switch (descriptor.Kind)
        {
            case DynamicReportColumnKind.Date:
            case DynamicReportColumnKind.DateTime:
            {
                if (!DateFrom.HasValue && !DateTo.HasValue)
                {
                    return true;
                }

                if (DateFrom.HasValue && DateTo.HasValue && DateFrom.Value.Date > DateTo.Value.Date)
                {
                    ValidationError = "From date cannot be after To date.";
                    return false;
                }

                input = new DynamicReportFilterInput
                {
                    Column = descriptor.ColumnName,
                    Operator = DynamicReportFilterOperator.Range,
                    FromValue = DateFrom?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ToValue = DateTo?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                };
                return true;
            }

            case DynamicReportColumnKind.Integer:
            {
                if (descriptor.EditorKind == DynamicReportEditorKind.DropdownList)
                {
                    if (string.IsNullOrWhiteSpace(TextValue))
                    {
                        return true;
                    }

                    if (!long.TryParse(TextValue.Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out var parsed)
                        && !long.TryParse(TextValue.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
                    {
                        ValidationError = $"Enter a valid whole number for {descriptor.Label}.";
                        return false;
                    }

                    input = new DynamicReportFilterInput
                    {
                        Column = descriptor.ColumnName,
                        Operator = DynamicReportFilterOperator.Equals,
                        Value = parsed.ToString(CultureInfo.InvariantCulture)
                    };
                    return true;
                }

                long? fromInt = null;
                long? toInt = null;

                if (!string.IsNullOrWhiteSpace(NumberFromText))
                {
                    if (!long.TryParse(NumberFromText.Trim(), NumberStyles.Integer | NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out var parsed)
                        && !long.TryParse(NumberFromText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
                    {
                        ValidationError = "Min must be a valid whole number.";
                        return false;
                    }

                    fromInt = parsed;
                }

                if (!string.IsNullOrWhiteSpace(NumberToText))
                {
                    if (!long.TryParse(NumberToText.Trim(), NumberStyles.Integer | NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out var parsed)
                        && !long.TryParse(NumberToText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
                    {
                        ValidationError = "Max must be a valid whole number.";
                        return false;
                    }

                    toInt = parsed;
                }

                if (!fromInt.HasValue && !toInt.HasValue)
                {
                    return true;
                }

                if (fromInt.HasValue && toInt.HasValue && fromInt.Value > toInt.Value)
                {
                    ValidationError = "Min cannot be greater than Max.";
                    return false;
                }

                input = new DynamicReportFilterInput
                {
                    Column = descriptor.ColumnName,
                    Operator = DynamicReportFilterOperator.Range,
                    FromValue = fromInt?.ToString(CultureInfo.InvariantCulture),
                    ToValue = toInt?.ToString(CultureInfo.InvariantCulture)
                };
                return true;
            }

            case DynamicReportColumnKind.Decimal:
            {
                if (descriptor.EditorKind == DynamicReportEditorKind.DropdownList)
                {
                    if (string.IsNullOrWhiteSpace(TextValue))
                    {
                        return true;
                    }

                    if (!TryParseDecimalUi(TextValue, out var parsed))
                    {
                        ValidationError = $"Enter a valid number for {descriptor.Label}.";
                        return false;
                    }

                    input = new DynamicReportFilterInput
                    {
                        Column = descriptor.ColumnName,
                        Operator = DynamicReportFilterOperator.Equals,
                        Value = parsed.ToString(CultureInfo.InvariantCulture)
                    };
                    return true;
                }

                decimal? fromDec = null;
                decimal? toDec = null;

                if (!string.IsNullOrWhiteSpace(NumberFromText))
                {
                    if (!TryParseDecimalUi(NumberFromText, out var parsed))
                    {
                        ValidationError = "Min must be a valid decimal number.";
                        return false;
                    }

                    fromDec = parsed;
                }

                if (!string.IsNullOrWhiteSpace(NumberToText))
                {
                    if (!TryParseDecimalUi(NumberToText, out var parsed))
                    {
                        ValidationError = "Max must be a valid decimal number.";
                        return false;
                    }

                    toDec = parsed;
                }

                if (!fromDec.HasValue && !toDec.HasValue)
                {
                    return true;
                }

                if (fromDec.HasValue && toDec.HasValue && fromDec.Value > toDec.Value)
                {
                    ValidationError = "Min cannot be greater than Max.";
                    return false;
                }

                input = new DynamicReportFilterInput
                {
                    Column = descriptor.ColumnName,
                    Operator = DynamicReportFilterOperator.Range,
                    FromValue = fromDec?.ToString(CultureInfo.InvariantCulture),
                    ToValue = toDec?.ToString(CultureInfo.InvariantCulture)
                };
                return true;
            }

            case DynamicReportColumnKind.Boolean:
            {
                if (string.IsNullOrWhiteSpace(BooleanChoice))
                {
                    return true;
                }

                if (!bool.TryParse(BooleanChoice, out var boolVal))
                {
                    ValidationError = "Invalid boolean choice.";
                    return false;
                }

                input = new DynamicReportFilterInput
                {
                    Column = descriptor.ColumnName,
                    Operator = DynamicReportFilterOperator.Equals,
                    BoolValue = boolVal
                };
                return true;
            }

            case DynamicReportColumnKind.Guid:
            {
                if (string.IsNullOrWhiteSpace(TextValue))
                {
                    return true;
                }

                if (!Guid.TryParse(TextValue.Trim(), out var guidVal))
                {
                    ValidationError = "Enter a valid GUID.";
                    return false;
                }

                input = new DynamicReportFilterInput
                {
                    Column = descriptor.ColumnName,
                    Operator = DynamicReportFilterOperator.Equals,
                    Value = guidVal.ToString("D")
                };
                return true;
            }

            default:
            {
                if (string.IsNullOrWhiteSpace(TextValue))
                {
                    return true;
                }

                var trimmed = TextValue.Trim();
                if (descriptor.MaxTextLength.HasValue && trimmed.Length > descriptor.MaxTextLength.Value)
                {
                    ValidationError = $"Maximum length is {descriptor.MaxTextLength.Value} characters.";
                    return false;
                }

                var op = descriptor.AllowedOperators.Contains(Operator)
                    ? Operator
                    : descriptor.DefaultOperator;

                input = new DynamicReportFilterInput
                {
                    Column = descriptor.ColumnName,
                    Operator = op,
                    Value = trimmed
                };
                return true;
            }
        }
    }

    private static bool TryParseDecimalUi(string raw, out decimal value)
    {
        var trimmed = raw.Trim();
        return decimal.TryParse(trimmed, NumberStyles.Number, CultureInfo.CurrentCulture, out value)
            || decimal.TryParse(trimmed, NumberStyles.Number, CultureInfo.InvariantCulture, out value);
    }
}

public partial class DynamicReportFilterEditor : ComponentBase, IAsyncDisposable
{
    [Parameter, EditorRequired] public DynamicReportColumnDescriptor Descriptor { get; set; } = default!;
    [Parameter, EditorRequired] public DynamicReportFilterFieldState Model { get; set; } = default!;
    [Parameter] public bool Disabled { get; set; }
    [Parameter] public Func<string, string?, CancellationToken, Task<DynamicReportSuggestionResult>>? SearchValuesAsync { get; set; }
    [Parameter] public EventCallback Changed { get; set; }

    protected sealed record OperatorChoice(DynamicReportFilterOperator Value, string Text);
    protected sealed record BoolChoice(string Value, string Text);

    protected static readonly IReadOnlyList<BoolChoice> BooleanChoices =
    [
        new(string.Empty, "Any"),
        new("true", "Yes"),
        new("false", "No")
    ];

    private bool _popupVisible;
    private bool _popupLoading;
    private bool _popupHasMore;
    private string? _popupError;
    private string? _popupSearchText;
    private List<DynamicReportLookupOption> _popupOptions = [];

    private List<DynamicReportLookupOption> _inlineSuggestions = [];
    private bool _inlineHasMore;
    private CancellationTokenSource? _debounceCts;
    private CancellationTokenSource? _popupCts;
    private long _suggestionSeq;
    private long _popupSeq;

    protected string PrimaryInputId => $"dr-flt-{Descriptor.ColumnName}";
    protected string PopupSearchInputId => $"dr-pop-search-{Descriptor.ColumnName}";

    protected bool ShowOperatorPicker =>
        Descriptor.Kind == DynamicReportColumnKind.Text
        && Descriptor.AllowedOperators.Count > 1;

    protected IReadOnlyList<OperatorChoice> OperatorChoices =>
        Descriptor.AllowedOperators.Select(op => new OperatorChoice(op, op switch
        {
            DynamicReportFilterOperator.Equals => "Equals",
            DynamicReportFilterOperator.Contains => "Contains",
            DynamicReportFilterOperator.IsBlank => "Is Blank",
            _ => op.ToString()
        })).ToList();

    protected string? SelectedStaticOptionValue =>
        Descriptor.Options.FirstOrDefault(o =>
            string.Equals(o.Value, Model.TextValue?.Trim(), StringComparison.OrdinalIgnoreCase))?.Value;

    protected string FreeTextPlaceholder => Descriptor.EditorKind switch
    {
        DynamicReportEditorKind.LookupSearch => "Type code or click search…",
        DynamicReportEditorKind.SuggestionText => "Type value or click search…",
        DynamicReportEditorKind.Guid => "00000000-0000-0000-0000-000000000000",
        _ => $"Filter {Descriptor.Label}…"
    };

    protected async Task OnOperatorChangedAsync(DynamicReportFilterOperator op)
    {
        Model.Operator = op;
        Model.IsBlank = op == DynamicReportFilterOperator.IsBlank;
        Model.ValidationError = null;
        _inlineSuggestions = [];
        await NotifyChangedAsync();
    }

    protected async Task OnIsBlankChangedAsync(bool isBlank)
    {
        Model.IsBlank = isBlank;
        Model.Operator = isBlank ? DynamicReportFilterOperator.IsBlank : Descriptor.DefaultOperator;
        Model.ValidationError = null;
        await NotifyChangedAsync();
    }

    protected async Task OnDateFromChangedAsync(DateTime? value)
    {
        Model.DateFrom = value;
        Model.ValidationError = null;
        await NotifyChangedAsync();
    }

    protected async Task OnDateToChangedAsync(DateTime? value)
    {
        Model.DateTo = value;
        Model.ValidationError = null;
        await NotifyChangedAsync();
    }

    protected async Task OnNumberFromChangedAsync(string? value)
    {
        Model.NumberFromText = value;
        Model.ValidationError = null;
        await NotifyChangedAsync();
    }

    protected async Task OnNumberToChangedAsync(string? value)
    {
        Model.NumberToText = value;
        Model.ValidationError = null;
        await NotifyChangedAsync();
    }

    protected async Task OnBooleanChangedAsync(string? value)
    {
        Model.BooleanChoice = value ?? string.Empty;
        Model.ValidationError = null;
        await NotifyChangedAsync();
    }

    protected async Task OnTextChangedAsync(string? value)
    {
        Model.TextValue = value;
        Model.ValidationError = null;
        await NotifyChangedAsync();
    }

    protected async Task OnStaticOptionSelectedAsync(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            Model.TextValue = value;
        }
        else if (SelectedStaticOptionValue is not null)
        {
            Model.TextValue = null;
        }

        Model.ValidationError = null;
        await NotifyChangedAsync();
    }

    protected async Task OnSuggestiveTextChangedAsync(string? value)
    {
        // Always keep manual free-text input intact regardless of whether suggestions match.
        Model.TextValue = value;
        Model.ValidationError = null;
        await NotifyChangedAsync();

        if (SearchValuesAsync is null || string.IsNullOrWhiteSpace(value))
        {
            CancelInlineDebounce();
            _inlineSuggestions = [];
            _inlineHasMore = false;
            return;
        }

        await ScheduleDebouncedInlineSuggestionsAsync(value.Trim());
    }

    protected async Task PickSuggestionAsync(string value)
    {
        CancelInlineDebounce();
        Model.TextValue = value;
        Model.ValidationError = null;
        _inlineSuggestions = [];
        _inlineHasMore = false;
        await NotifyChangedAsync();
    }

    protected async Task OpenLookupPopupAsync()
    {
        if (Disabled || SearchValuesAsync is null)
        {
            return;
        }

        CancelInlineDebounce();
        _inlineSuggestions = [];
        _popupSearchText = Model.TextValue?.Trim();
        _popupError = null;
        _popupVisible = true;
        await ExecutePopupSearchAsync();
    }

    protected void CloseLookupPopup()
    {
        CancelPopupSearch();
        _popupVisible = false;
    }

    protected Task OnPopupSearchTextChangedAsync(string? value)
    {
        _popupSearchText = value;
        return Task.CompletedTask;
    }

    protected async Task ExecutePopupSearchAsync()
    {
        if (SearchValuesAsync is null)
        {
            return;
        }

        CancelPopupSearch();
        var cts = new CancellationTokenSource();
        _popupCts = cts;
        var seq = Interlocked.Increment(ref _popupSeq);

        _popupLoading = true;
        _popupError = null;
        StateHasChanged();

        try
        {
            var result = await SearchValuesAsync(Descriptor.ColumnName, _popupSearchText, cts.Token);
            if (cts.IsCancellationRequested || seq != _popupSeq)
            {
                return;
            }

            if (!result.Succeeded)
            {
                _popupOptions = [];
                _popupHasMore = false;
                _popupError = result.ErrorMessage ?? "Search failed.";
            }
            else
            {
                _popupOptions = result.Options.ToList();
                _popupHasMore = result.HasMore;
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception)
        {
            if (seq == _popupSeq)
            {
                _popupOptions = [];
                _popupHasMore = false;
                _popupError = "Search failed. You can still type a code manually.";
            }
        }
        finally
        {
            if (seq == _popupSeq)
            {
                _popupLoading = false;
                StateHasChanged();
            }
        }
    }

    protected async Task SelectFromPopupAsync(string value)
    {
        Model.TextValue = value;
        Model.ValidationError = null;
        _inlineSuggestions = [];
        _popupVisible = false;
        await NotifyChangedAsync();
    }

    private async Task ScheduleDebouncedInlineSuggestionsAsync(string term)
    {
        CancelInlineDebounce();
        var cts = new CancellationTokenSource();
        _debounceCts = cts;
        var seq = Interlocked.Increment(ref _suggestionSeq);

        try
        {
            await Task.Delay(350, cts.Token);
            if (cts.IsCancellationRequested || SearchValuesAsync is null)
            {
                return;
            }

            var result = await SearchValuesAsync(Descriptor.ColumnName, term, cts.Token);
            if (cts.IsCancellationRequested || seq != _suggestionSeq)
            {
                return;
            }

            if (result.Succeeded)
            {
                _inlineSuggestions = result.Options.ToList();
                _inlineHasMore = result.HasMore;
            }
            else
            {
                _inlineSuggestions = [];
                _inlineHasMore = false;
            }

            await InvokeAsync(StateHasChanged);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private Task NotifyChangedAsync() =>
        Changed.HasDelegate ? Changed.InvokeAsync() : Task.CompletedTask;

    private void CancelInlineDebounce()
    {
        try { _debounceCts?.Cancel(); } catch (ObjectDisposedException) { }
        _debounceCts?.Dispose();
        _debounceCts = null;
    }

    private void CancelPopupSearch()
    {
        try { _popupCts?.Cancel(); } catch (ObjectDisposedException) { }
        _popupCts?.Dispose();
        _popupCts = null;
    }

    public ValueTask DisposeAsync()
    {
        CancelInlineDebounce();
        CancelPopupSearch();
        return ValueTask.CompletedTask;
    }
}
