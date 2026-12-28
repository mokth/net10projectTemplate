using System.Data;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ErpWeb.Core.Menus;

namespace ErpWeb.Core.Reporting;

public sealed record DynamicReportModuleInfo(
    string Module,
    string RouteSegment,
    string DisplayName,
    string ReaderMenuCode);

public static class DynamicReportModules
{
    public const string Inventory = "Inventory";
    public const string Sales = "Sales";
    public const string Procurement = "Procurement";
    public const string Production = "Production";
    public const string Qa = "QA";
    public const string SubCon = "SubCon";
    public const string Admin = "Admin";

    public static readonly IReadOnlyList<DynamicReportModuleInfo> All =
    [
        new(Inventory, "inventory", "Inventory", MenuCodes.DynamicReportsInventory),
        new(Sales, "sales", "Sales", MenuCodes.DynamicReportsSales),
        new(Procurement, "procurement", "Procurement", MenuCodes.DynamicReportsProcurement),
        new(Production, "production", "Production / Planning", MenuCodes.DynamicReportsProduction),
        new(Qa, "qa", "Quality Assurance", MenuCodes.DynamicReportsQa),
        new(SubCon, "subcon", "Subcontracting", MenuCodes.DynamicReportsSubcon),
        new(Admin, "admin", "Administration", MenuCodes.DynamicReportsAdmin)
    ];

    private static readonly Dictionary<string, DynamicReportModuleInfo> ByKey;
    private static readonly HashSet<string> ReaderMenus;

    static DynamicReportModules()
    {
        ByKey = new Dictionary<string, DynamicReportModuleInfo>(StringComparer.OrdinalIgnoreCase);
        ReaderMenus = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var info in All)
        {
            ByKey[info.Module] = info;
            ByKey[info.RouteSegment] = info;
            ReaderMenus.Add(info.ReaderMenuCode);
        }
    }

    public static bool TryResolve(string? moduleOrRoute, out DynamicReportModuleInfo info)
    {
        if (string.IsNullOrWhiteSpace(moduleOrRoute))
        {
            info = null!;
            return false;
        }

        return ByKey.TryGetValue(moduleOrRoute.Trim(), out info!);
    }

    public static bool IsReaderMenu(string? menuCode) =>
        !string.IsNullOrWhiteSpace(menuCode) && ReaderMenus.Contains(menuCode.Trim());

    public static bool IsSetupMenu(string? menuCode) =>
        !string.IsNullOrWhiteSpace(menuCode)
        && string.Equals(menuCode.Trim(), MenuCodes.DynamicReportSetup, StringComparison.OrdinalIgnoreCase);

    public static bool IsDynamicReportMenu(string? menuCode) =>
        IsReaderMenu(menuCode) || IsSetupMenu(menuCode);
}

public static class DynamicReportIdentifiers
{
    public const int MaxReportIdLength = 64;
    public const int MaxReportNameLength = 150;
    public const int MaxSqlViewNameLength = 128;
    public const int MaxReportFileLength = 125;
    public const int MaxPolicyBytes = 32 * 1024; // 32 KiB
    public const int MaxFilterPayloadBytes = 32 * 1024; // 32 KiB
    public const int MaxColumns = 100;
    public const int MaxFilterFields = 100;
    public const int MaxDeclaredRowWidthBytes = 8 * 1024; // 8 KiB
    public const int MaxSuggestionColumnLength = 128;
    public const int MaxSuggestionResults = 50;
    public const int MaxPolicyOptionsPerColumn = 100;

    private static readonly Regex NormalizedReportIdRegex =
        new(@"^[A-Z0-9][A-Z0-9_-]{0,63}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SafeSqlViewNameRegex =
        new(@"^[A-Za-z_][A-Za-z0-9_]{0,127}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SafeReportFileRegex =
        new(@"^[A-Za-z0-9 _.-]{1,120}\.repx$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> AllowedSourceActions = new(StringComparer.OrdinalIgnoreCase)
    {
        PermissionCodes.ViewPrice,
        PermissionCodes.ViewCost,
        PermissionCodes.ViewProfit
    };

    public static bool TryNormalizeReportId(string? raw, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var candidate = raw.Trim().ToUpperInvariant();
        if (!NormalizedReportIdRegex.IsMatch(candidate))
        {
            return false;
        }

        normalized = candidate;
        return true;
    }

    public static bool IsValidSqlViewName(string? viewName) =>
        !string.IsNullOrWhiteSpace(viewName)
        && SafeSqlViewNameRegex.IsMatch(viewName.Trim());

    public static bool IsValidReportFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }

        var trimmed = fileName.Trim();
        if (trimmed.Length > MaxReportFileLength
            || trimmed.Contains("..", StringComparison.Ordinal)
            || trimmed.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0
            || trimmed.StartsWith('.'))
        {
            return false;
        }

        var stem = Path.GetFileNameWithoutExtension(trimmed);
        if (string.IsNullOrWhiteSpace(stem) || stem.EndsWith('.'))
        {
            return false;
        }

        return SafeReportFileRegex.IsMatch(trimmed);
    }

    public static bool IsAllowedSourceAction(string? action) =>
        !string.IsNullOrWhiteSpace(action) && AllowedSourceActions.Contains(action.Trim());

    public static string QuoteSqlIdentifier(string identifier) =>
        "[" + identifier.Replace("]", "]]", StringComparison.Ordinal) + "]";
}

public enum DynamicReportSortDirection
{
    Asc = 0,
    Desc = 1
}

public sealed class DynamicReportSourceGrant
{
    public string MenuCode { get; init; } = string.Empty;
    public IReadOnlyList<string> Actions { get; init; } = [];
    public bool RequiresPriceClaim { get; init; }
}

public sealed class DynamicReportOptionItem
{
    public string Value { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
}

public sealed class DynamicReportColumnPolicy
{
    public string? Label { get; init; }
    public string? LookupKey { get; init; }
    public IReadOnlyList<DynamicReportOptionItem> Options { get; init; } = [];
}

public sealed class DynamicReportSortSpec
{
    public string Column { get; init; } = string.Empty;
    public DynamicReportSortDirection Direction { get; init; } = DynamicReportSortDirection.Asc;
}

public sealed class DynamicReportPolicy
{
    public IReadOnlyList<DynamicReportSourceGrant> SourceGrants { get; init; } = [];
    public IReadOnlyDictionary<string, DynamicReportColumnPolicy> Columns { get; init; }
        = new Dictionary<string, DynamicReportColumnPolicy>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyList<DynamicReportSortSpec> Sort { get; init; } = [];
}

public static class DynamicReportPolicySerializer
{
    private static readonly HashSet<string> RootKeys = new(StringComparer.Ordinal)
    {
        "sourceGrants", "columns", "sort"
    };

    private static readonly HashSet<string> SourceGrantKeys = new(StringComparer.Ordinal)
    {
        "menuCode", "actions", "requiresPriceClaim"
    };

    private static readonly HashSet<string> ColumnPolicyKeys = new(StringComparer.Ordinal)
    {
        "label", "lookupKey", "options"
    };

    private static readonly HashSet<string> OptionKeys = new(StringComparer.Ordinal)
    {
        "value", "label"
    };

    private static readonly HashSet<string> SortKeys = new(StringComparer.Ordinal)
    {
        "column", "direction"
    };

    public static bool TryParse(
        string? json,
        bool requireNonEmptySourceGrants,
        out DynamicReportPolicy? policy,
        out List<string> errors)
    {
        policy = null;
        errors = [];

        if (string.IsNullOrWhiteSpace(json))
        {
            errors.Add("Policy JSON is required.");
            return false;
        }

        // Check SQL nvarchar(max) DATALENGTH (UTF-16 = 2 bytes per char) and UTF-8 bytes.
        if (Encoding.Unicode.GetByteCount(json) > DynamicReportIdentifiers.MaxPolicyBytes)
        {
            errors.Add($"Policy JSON exceeds the maximum allowed size ({DynamicReportIdentifiers.MaxPolicyBytes} bytes).");
            return false;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 16
            });
        }
        catch (JsonException)
        {
            errors.Add("Policy JSON is not valid JSON.");
            return false;
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                errors.Add("Policy JSON must be a JSON object.");
                return false;
            }

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (!RootKeys.Contains(prop.Name))
                {
                    errors.Add($"Unknown policy key '{prop.Name}'.");
                }
            }

            var sourceGrants = new List<DynamicReportSourceGrant>();
            if (doc.RootElement.TryGetProperty("sourceGrants", out var grantsEl))
            {
                if (grantsEl.ValueKind != JsonValueKind.Array)
                {
                    errors.Add("'sourceGrants' must be an array.");
                }
                else
                {
                    var seenMenus = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var index = 0;
                    foreach (var item in grantsEl.EnumerateArray())
                    {
                        index++;
                        if (item.ValueKind != JsonValueKind.Object)
                        {
                            errors.Add($"sourceGrants[{index - 1}] must be an object.");
                            continue;
                        }

                        foreach (var prop in item.EnumerateObject())
                        {
                            if (!SourceGrantKeys.Contains(prop.Name))
                            {
                                errors.Add($"Unknown key '{prop.Name}' in sourceGrants[{index - 1}].");
                            }
                        }

                        var menuCode = ReadOptionalString(item, "menuCode", 50, $"sourceGrants[{index - 1}].menuCode", errors);
                        if (string.IsNullOrWhiteSpace(menuCode))
                        {
                            errors.Add($"sourceGrants[{index - 1}].menuCode is required.");
                            continue;
                        }

                        if (!seenMenus.Add(menuCode))
                        {
                            errors.Add($"Duplicate sourceGrants menuCode '{menuCode}'.");
                            continue;
                        }

                        var actions = new List<string>();
                        if (item.TryGetProperty("actions", out var actionsEl) && actionsEl.ValueKind != JsonValueKind.Null)
                        {
                            if (actionsEl.ValueKind != JsonValueKind.Array)
                            {
                                errors.Add($"sourceGrants[{index - 1}].actions must be an array.");
                            }
                            else
                            {
                                var seenActions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                foreach (var actEl in actionsEl.EnumerateArray())
                                {
                                    if (actEl.ValueKind != JsonValueKind.String)
                                    {
                                        errors.Add($"sourceGrants[{index - 1}].actions entries must be strings.");
                                        continue;
                                    }

                                    var act = (actEl.GetString() ?? string.Empty).Trim().ToUpperInvariant();
                                    if (!DynamicReportIdentifiers.IsAllowedSourceAction(act))
                                    {
                                        errors.Add($"Unsupported source action '{act}' on menu '{menuCode}'. Allowed: VIEW_PRICE, VIEW_COST, VIEW_PROFIT.");
                                        continue;
                                    }

                                    if (seenActions.Add(act))
                                    {
                                        actions.Add(act);
                                    }
                                }
                            }
                        }

                        var requiresPriceClaim = false;
                        if (item.TryGetProperty("requiresPriceClaim", out var priceEl) && priceEl.ValueKind != JsonValueKind.Null)
                        {
                            if (priceEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                            {
                                requiresPriceClaim = priceEl.GetBoolean();
                            }
                            else
                            {
                                errors.Add($"sourceGrants[{index - 1}].requiresPriceClaim must be boolean.");
                            }
                        }

                        sourceGrants.Add(new DynamicReportSourceGrant
                        {
                            MenuCode = menuCode.ToUpperInvariant(),
                            Actions = actions,
                            RequiresPriceClaim = requiresPriceClaim
                        });
                    }
                }
            }
            else if (requireNonEmptySourceGrants)
            {
                errors.Add("'sourceGrants' is required.");
            }

            if (requireNonEmptySourceGrants && sourceGrants.Count == 0)
            {
                errors.Add("At least one source menu grant in 'sourceGrants' is required to publish.");
            }

            var columns = new Dictionary<string, DynamicReportColumnPolicy>(StringComparer.OrdinalIgnoreCase);
            if (doc.RootElement.TryGetProperty("columns", out var colsEl) && colsEl.ValueKind != JsonValueKind.Null)
            {
                if (colsEl.ValueKind != JsonValueKind.Object)
                {
                    errors.Add("'columns' must be an object keyed by exact view column name.");
                }
                else
                {
                    var colCount = 0;
                    foreach (var colProp in colsEl.EnumerateObject())
                    {
                        colCount++;
                        if (colCount > DynamicReportIdentifiers.MaxColumns)
                        {
                            errors.Add($"'columns' cannot exceed {DynamicReportIdentifiers.MaxColumns} entries.");
                            break;
                        }

                        var colName = colProp.Name.Trim();
                        if (colName.Length == 0 || colName.Length > 128)
                        {
                            errors.Add("Invalid column key in 'columns'.");
                            continue;
                        }

                        if (columns.ContainsKey(colName))
                        {
                            errors.Add($"Duplicate column override '{colName}' (case-insensitive collision).");
                            continue;
                        }

                        if (colProp.Value.ValueKind != JsonValueKind.Object)
                        {
                            errors.Add($"columns['{colName}'] must be an object.");
                            continue;
                        }

                        foreach (var p in colProp.Value.EnumerateObject())
                        {
                            if (!ColumnPolicyKeys.Contains(p.Name))
                            {
                                errors.Add($"Unknown key '{p.Name}' in columns['{colName}'].");
                            }
                        }

                        var label = ReadOptionalString(colProp.Value, "label", 120, $"columns['{colName}'].label", errors);
                        var lookupKey = ReadOptionalString(colProp.Value, "lookupKey", 80, $"columns['{colName}'].lookupKey", errors);
                        var options = new List<DynamicReportOptionItem>();

                        if (colProp.Value.TryGetProperty("options", out var optsEl) && optsEl.ValueKind != JsonValueKind.Null)
                        {
                            if (optsEl.ValueKind != JsonValueKind.Array)
                            {
                                errors.Add($"columns['{colName}'].options must be an array.");
                            }
                            else
                            {
                                var seenValues = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                foreach (var optEl in optsEl.EnumerateArray())
                                {
                                    if (options.Count >= DynamicReportIdentifiers.MaxPolicyOptionsPerColumn)
                                    {
                                        errors.Add($"columns['{colName}'].options exceeds the maximum of {DynamicReportIdentifiers.MaxPolicyOptionsPerColumn} items.");
                                        break;
                                    }

                                    if (optEl.ValueKind != JsonValueKind.Object)
                                    {
                                        errors.Add($"columns['{colName}'].options entries must be objects.");
                                        continue;
                                    }

                                    foreach (var p in optEl.EnumerateObject())
                                    {
                                        if (!OptionKeys.Contains(p.Name))
                                        {
                                            errors.Add($"Unknown key '{p.Name}' in columns['{colName}'].options.");
                                        }
                                    }

                                    var val = ReadOptionalString(optEl, "value", 128, $"columns['{colName}'].options.value", errors);
                                    var lbl = ReadOptionalString(optEl, "label", 120, $"columns['{colName}'].options.label", errors);
                                    if (string.IsNullOrWhiteSpace(val) || string.IsNullOrWhiteSpace(lbl))
                                    {
                                        errors.Add($"columns['{colName}'].options items require nonblank value and label.");
                                        continue;
                                    }

                                    if (seenValues.Add(val))
                                    {
                                        options.Add(new DynamicReportOptionItem { Value = val, Label = lbl });
                                    }
                                }
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(lookupKey) && options.Count > 0)
                        {
                            errors.Add($"columns['{colName}'] cannot specify both 'lookupKey' and 'options'.");
                        }

                        columns[colName] = new DynamicReportColumnPolicy
                        {
                            Label = label,
                            LookupKey = lookupKey,
                            Options = options
                        };
                    }
                }
            }

            var sort = new List<DynamicReportSortSpec>();
            if (doc.RootElement.TryGetProperty("sort", out var sortEl) && sortEl.ValueKind != JsonValueKind.Null)
            {
                if (sortEl.ValueKind != JsonValueKind.Array)
                {
                    errors.Add("'sort' must be an array.");
                }
                else
                {
                    var seenSort = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var idx = 0;
                    foreach (var sEl in sortEl.EnumerateArray())
                    {
                        idx++;
                        if (idx > 16)
                        {
                            errors.Add("'sort' cannot exceed 16 columns.");
                            break;
                        }

                        if (sEl.ValueKind != JsonValueKind.Object)
                        {
                            errors.Add($"sort[{idx - 1}] must be an object.");
                            continue;
                        }

                        foreach (var p in sEl.EnumerateObject())
                        {
                            if (!SortKeys.Contains(p.Name))
                            {
                                errors.Add($"Unknown key '{p.Name}' in sort[{idx - 1}].");
                            }
                        }

                        var col = ReadOptionalString(sEl, "column", 128, $"sort[{idx - 1}].column", errors);
                        var dirRaw = ReadOptionalString(sEl, "direction", 10, $"sort[{idx - 1}].direction", errors) ?? "asc";
                        if (string.IsNullOrWhiteSpace(col))
                        {
                            errors.Add($"sort[{idx - 1}].column is required.");
                            continue;
                        }

                        DynamicReportSortDirection dir;
                        if (string.Equals(dirRaw, "asc", StringComparison.OrdinalIgnoreCase))
                        {
                            dir = DynamicReportSortDirection.Asc;
                        }
                        else if (string.Equals(dirRaw, "desc", StringComparison.OrdinalIgnoreCase))
                        {
                            dir = DynamicReportSortDirection.Desc;
                        }
                        else
                        {
                            errors.Add($"sort[{idx - 1}].direction must be 'asc' or 'desc'.");
                            continue;
                        }

                        if (!seenSort.Add(col))
                        {
                            errors.Add($"Duplicate sort column '{col}'.");
                            continue;
                        }

                        sort.Add(new DynamicReportSortSpec { Column = col, Direction = dir });
                    }
                }
            }

            if (errors.Count > 0)
            {
                return false;
            }

            policy = new DynamicReportPolicy
            {
                SourceGrants = sourceGrants,
                Columns = columns,
                Sort = sort
            };
            return true;
        }
    }

    public static string Serialize(DynamicReportPolicy policy)
    {
        var payload = new Dictionary<string, object?>
        {
            ["sourceGrants"] = policy.SourceGrants.Select(g => new Dictionary<string, object?>
            {
                ["menuCode"] = g.MenuCode,
                ["actions"] = g.Actions,
                ["requiresPriceClaim"] = g.RequiresPriceClaim
            }).ToList()
        };

        if (policy.Columns.Count > 0)
        {
            var cols = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var kv in policy.Columns.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                var item = new Dictionary<string, object?>();
                if (!string.IsNullOrWhiteSpace(kv.Value.Label))
                {
                    item["label"] = kv.Value.Label.Trim();
                }

                if (!string.IsNullOrWhiteSpace(kv.Value.LookupKey))
                {
                    item["lookupKey"] = kv.Value.LookupKey.Trim();
                }

                if (kv.Value.Options.Count > 0)
                {
                    item["options"] = kv.Value.Options.Select(o => new Dictionary<string, string>
                    {
                        ["value"] = o.Value,
                        ["label"] = o.Label
                    }).ToList();
                }

                cols[kv.Key] = item;
            }

            payload["columns"] = cols;
        }

        if (policy.Sort.Count > 0)
        {
            payload["sort"] = policy.Sort.Select(s => new Dictionary<string, string>
            {
                ["column"] = s.Column,
                ["direction"] = s.Direction == DynamicReportSortDirection.Desc ? "desc" : "asc"
            }).ToList();
        }

        return JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
    }

    private static string? ReadOptionalString(
        JsonElement obj,
        string propertyName,
        int maxLength,
        string path,
        List<string> errors)
    {
        if (!obj.TryGetProperty(propertyName, out var el) || el.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (el.ValueKind != JsonValueKind.String)
        {
            errors.Add($"{path} must be a string.");
            return null;
        }

        var value = (el.GetString() ?? string.Empty).Trim();
        if (value.Length > maxLength)
        {
            errors.Add($"{path} exceeds maximum length of {maxLength} characters.");
            return null;
        }

        return value.Length == 0 ? null : value;
    }
}

public enum DynamicReportColumnKind
{
    Unsupported = 0,
    Date,
    DateTime,
    Integer,
    Decimal,
    Text,
    Boolean,
    Guid
}

public enum DynamicReportEditorKind
{
    DateRange = 0,
    NumberRange,
    Text,
    LookupSearch,
    DropdownList,
    SuggestionText,
    Boolean,
    Guid
}

public enum DynamicReportFilterOperator
{
    Equals = 0,
    Contains,
    Range,
    IsBlank
}

public sealed record DynamicReportSqlColumn(
    string Name,
    int Ordinal,
    string SqlTypeName,
    short MaxLength,
    byte Precision,
    byte Scale,
    bool IsNullable,
    string? CollationName,
    DynamicReportColumnKind Kind,
    bool IsSupported,
    string? UnsupportedReason = null)
{
    public int CharacterMaxLength =>
        SqlTypeName.Equals("nchar", StringComparison.OrdinalIgnoreCase)
        || SqlTypeName.Equals("nvarchar", StringComparison.OrdinalIgnoreCase)
            ? (MaxLength < 0 ? -1 : MaxLength / 2)
            : MaxLength;

    public int DeclaredByteWidth => MaxLength < 0 ? int.MaxValue : MaxLength;
}

public sealed record DynamicReportViewMetadata(
    int ObjectId,
    string SchemaName,
    string ViewName,
    DateTime ModifyDateUtc,
    IReadOnlyList<DynamicReportSqlColumn> Columns);

public sealed record DynamicReportColumnDescriptor(
    string ColumnName,
    int Ordinal,
    string Label,
    string SqlTypeName,
    DynamicReportColumnKind Kind,
    DynamicReportEditorKind EditorKind,
    bool IsNullable,
    int? MaxTextLength,
    byte Precision,
    byte Scale,
    string? LookupKey,
    IReadOnlyList<DynamicReportOptionItem> Options,
    IReadOnlyList<DynamicReportFilterOperator> AllowedOperators,
    DynamicReportFilterOperator DefaultOperator,
    bool SupportsSuggestions);

public sealed class DynamicReportFilterInput
{
    public string Column { get; set; } = string.Empty;
    public DynamicReportFilterOperator Operator { get; set; } = DynamicReportFilterOperator.Equals;
    public string? Value { get; set; }
    public string? FromValue { get; set; }
    public string? ToValue { get; set; }
    public bool? BoolValue { get; set; }
}

public sealed class DynamicReportRunRequest
{
    public string ReportId { get; set; } = string.Empty;
    public string RowVersion { get; set; } = string.Empty;
    public List<DynamicReportFilterInput> Filters { get; set; } = [];
}

public sealed record DynamicReportSummaryDto(
    string ReportId,
    string ReportName,
    string Module,
    string RouteSegment,
    string SqlViewName,
    string? ReportFile,
    bool HasLayout,
    bool IsEnabled,
    string RowVersion,
    DateTime ModifiedUtc);

public sealed record DynamicReportDefinitionDto(
    string CompanyCode,
    string ReportId,
    string ReportName,
    string Module,
    string SqlViewName,
    string? ReportFile,
    string PolicyJson,
    bool IsEnabled,
    string? ApprovedSourceStamp,
    int ModifiedByUid,
    DateTime ModifiedUtc,
    string RowVersion);

public sealed class DynamicReportDraftSaveRequest
{
    public bool IsNew { get; set; }
    public string ReportId { get; set; } = string.Empty;
    public string ReportName { get; set; } = string.Empty;
    public string Module { get; set; } = DynamicReportModules.Inventory;
    public string SqlViewName { get; set; } = string.Empty;
    public string? ReportFile { get; set; }
    public string PolicyJson { get; set; } = "{\n  \"sourceGrants\": []\n}";
    public string? ExpectedRowVersion { get; set; }
}

public sealed record DynamicReportDescribeDto(
    DynamicReportSummaryDto Report,
    bool CanPrint,
    bool HasExplicitSort,
    IReadOnlyList<DynamicReportColumnDescriptor> FilterColumns,
    IReadOnlyList<DynamicReportColumnDescriptor> ResultColumns);

public sealed record DynamicReportGridResult(
    IReadOnlyList<DynamicReportColumnDescriptor> Columns,
    IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows,
    bool RowLimitExceeded,
    int MaxRows,
    bool HasExplicitSort,
    string RowVersion);

public sealed record DynamicReportValidationColumnDto(
    string ColumnName,
    int Ordinal,
    string SqlTypeName,
    bool IsScopeColumn,
    bool IsSupported,
    string? Issue,
    string? EditorKind,
    string? LookupKey,
    string Label);

public sealed record DynamicReportValidationPreview(
    bool IsValid,
    string? ComputedStamp,
    bool ViewFound,
    bool LayoutValid,
    IReadOnlyList<string> Errors,
    IReadOnlyList<DynamicReportValidationColumnDto> Columns);

public sealed record DynamicReportLookupOption(string Value, string Label);

public sealed record DynamicReportSuggestionResult(
    bool Succeeded,
    IReadOnlyList<DynamicReportLookupOption> Options,
    bool HasMore,
    string? ErrorMessage = null);

public sealed record DynamicReportTemplateOption(string FileName, string DisplayName);

public sealed record ResolvedDynamicReportTemplate(
    string CompanyCode,
    string ReportId,
    string FileName,
    string FilePath);

public sealed record DynamicReportLayoutValidationResult(
    bool Succeeded,
    string? ContentHashHex,
    string? ErrorMessage)
{
    public static DynamicReportLayoutValidationResult Ok(string hashHex) => new(true, hashHex, null);
    public static DynamicReportLayoutValidationResult Fail(string message) => new(false, null, message);
}

public enum DynamicReportErrorKind
{
    None = 0,
    FeatureDisabled,
    Forbidden,
    NotFound,
    Validation,
    Conflict,
    StaleVersion,
    StaleSource,
    SourceUnavailable,
    RowLimitExceeded,
    Busy,
    Timeout
}

public sealed record DynamicReportResult<T>(
    bool Succeeded,
    DynamicReportErrorKind ErrorKind,
    T? Data,
    string? ErrorMessage)
{
    public static DynamicReportResult<T> Ok(T data) => new(true, DynamicReportErrorKind.None, data, null);
    public static DynamicReportResult<T> Fail(DynamicReportErrorKind kind, string message) => new(false, kind, default, message);
}

public sealed record DynamicReportRenderPrepared(
    DynamicReportSummaryDto Report,
    ResolvedDynamicReportTemplate Template,
    DataSet DataSet,
    string DownloadFileName);

public interface IDynamicReportFeatureGuard
{
    bool IsEnabled { get; }
    bool IsSystemAdmin();
    bool CanShowMenu(string menuCode);
}

public interface IDynamicReportTemplateCatalog
{
    Task<IReadOnlyList<DynamicReportTemplateOption>> ListTemplatesAsync(
        string companyCode,
        string reportId,
        CancellationToken cancellationToken = default);

    Task<ResolvedDynamicReportTemplate?> ResolveTemplateAsync(
        string companyCode,
        string reportId,
        string reportFile,
        CancellationToken cancellationToken = default);
}

public interface IDynamicReportLayoutValidator
{
    DynamicReportLayoutValidationResult ValidateAndHash(string filePath);
}

public interface IDynamicReportAuthorization
{
    Task<ReportAuthorizationResult> AuthorizeSetupAsync(
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default);

    Task<ReportAuthorizationResult> AuthorizeModuleReaderAsync(
        string moduleOrRoute,
        bool requirePrint,
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default);

    Task<ReportAuthorizationResult> AuthorizeReportAsync(
        string moduleOrRoute,
        DynamicReportPolicy policy,
        bool requirePrint,
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> ValidateSourceGrantsCatalogueAsync(
        DynamicReportPolicy policy,
        CancellationToken cancellationToken = default);

    Task<bool> CanPrintModuleAsync(
        string moduleOrRoute,
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default);
}

public interface IDynamicReportViewReader
{
    Task<DynamicReportResult<DynamicReportViewMetadata>> DiscoverViewAsync(
        string sqlViewName,
        CancellationToken cancellationToken = default);

    Task<DynamicReportResult<DataTable>> QueryRowsAsync(
        DynamicReportViewMetadata metadata,
        DynamicReportPolicy policy,
        ReportAuthorizedActor actor,
        IReadOnlyList<DynamicReportColumnDescriptor> descriptors,
        IReadOnlyList<DynamicReportFilterInput> filters,
        CancellationToken cancellationToken = default);

    Task<DynamicReportSuggestionResult> QueryDistinctSuggestionsAsync(
        DynamicReportViewMetadata metadata,
        DynamicReportPolicy policy,
        ReportAuthorizedActor actor,
        IReadOnlyList<DynamicReportColumnDescriptor> descriptors,
        string targetColumn,
        string? searchPrefix,
        IReadOnlyList<DynamicReportFilterInput> otherAppliedFilters,
        CancellationToken cancellationToken = default);
}

public interface IDynamicReportLookupService
{
    IReadOnlyList<string> KnownLookupKeys { get; }
    bool TryResolveLookupKey(DynamicReportSqlColumn column, DynamicReportColumnPolicy? columnPolicy, out string? lookupKey, out string? validationError);
    bool IsStaticOptionList(string? lookupKey);
    IReadOnlyList<DynamicReportOptionItem> GetStaticOptions(string lookupKey);
    Task<DynamicReportSuggestionResult> SearchLookupAsync(
        string lookupKey,
        string? searchText,
        string authorizedMenuCode,
        CancellationToken cancellationToken = default);
}

public interface IDynamicReportService {
    Task<(ReportAuthorizedActor Actor,ReportDynamicContract Contract)?> GetLayoutContractAsync(string module,string id,
        ClaimsPrincipal? principal=null,CancellationToken cancellationToken=default) => Task.FromResult<(ReportAuthorizedActor,ReportDynamicContract)?>(null);
    Task<DynamicReportResult<DynamicReportRenderPrepared>> PrepareVersionedRenderAsync(string module,DynamicReportRunRequest request,
        ReportDynamicContract contract,ClaimsPrincipal? principal=null,CancellationToken cancellationToken=default) =>
        Task.FromResult(DynamicReportResult<DynamicReportRenderPrepared>.Fail(DynamicReportErrorKind.Forbidden,"Versioned dynamic rendering unavailable."));

    Task<DynamicReportResult<IReadOnlyList<DynamicReportSummaryDto>>> ListAsync(
        string moduleOrRoute,
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default);

    Task<DynamicReportResult<DynamicReportDescribeDto>> DescribeAsync(
        string moduleOrRoute,
        string reportId,
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default);

    Task<DynamicReportSuggestionResult> SearchFilterValuesAsync(
        string moduleOrRoute,
        string reportId,
        string rowVersion,
        string columnName,
        string? searchText,
        IReadOnlyList<DynamicReportFilterInput>? otherAppliedFilters = null,
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default);

    Task<DynamicReportResult<DynamicReportGridResult>> RunAsync(
        string moduleOrRoute,
        DynamicReportRunRequest request,
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default);

    Task<DynamicReportResult<DynamicReportRenderPrepared>> PrepareRenderAsync(
        string moduleOrRoute,
        DynamicReportRunRequest request,
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default);

    Task<DynamicReportResult<IReadOnlyList<DynamicReportDefinitionDto>>> AdminListAsync(
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default);

    Task<DynamicReportResult<DynamicReportDefinitionDto>> AdminGetAsync(
        string reportId,
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default);

    Task<DynamicReportResult<IReadOnlyList<DynamicReportTemplateOption>>> AdminListTemplatesAsync(
        string reportId,
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default);

    Task<DynamicReportResult<IReadOnlyList<DynamicReportLookupOption>>> AdminListAvailableSourceMenusAsync(
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default);

    Task<DynamicReportResult<DynamicReportValidationPreview>> AdminValidateDraftAsync(
        string reportId,
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default);

    Task<DynamicReportResult<DynamicReportDefinitionDto>> SaveDraftAsync(
        DynamicReportDraftSaveRequest request,
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default);

    Task<DynamicReportResult<DynamicReportDefinitionDto>> PublishAsync(
        string reportId,
        string expectedRowVersion,
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default);

    Task<DynamicReportResult<DynamicReportDefinitionDto>> DisableAsync(
        string reportId,
        string expectedRowVersion,
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default);
}
