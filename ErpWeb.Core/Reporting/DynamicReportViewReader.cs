using System.Data;
using System.Globalization;
using System.Text;
using ErpWeb.Core.Services;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace ErpWeb.Core.Reporting;

internal sealed record CompiledDynamicQuery(
    string Sql,
    IReadOnlyList<SqlParameter> Parameters);

internal static class DynamicReportQueryCompiler
{
    public const string ApprovedSchema = "rpt_dynamic";
    public const string CompanyCodeColumn = "CompanyCode";
    public const string BranchCodeColumn = "BranchCode";

    private static readonly DateTime SqlDateMin = new(1, 1, 1);
    private static readonly DateTime SqlDateMax = new(9999, 12, 31);
    private static readonly DateTime SqlDateTimeMin = new(1753, 1, 1);
    private static readonly DateTime SqlDateTimeMax = new(9999, 12, 31);
    private static readonly DateTime SqlSmallDateTimeMin = new(1900, 1, 1);
    private static readonly DateTime SqlSmallDateTimeMax = new(2079, 6, 6);

    private static readonly decimal SqlMoneyMin = -922337203685477.5808m;
    private static readonly decimal SqlMoneyMax = 922337203685477.5807m;
    private static readonly decimal SqlSmallMoneyMin = -214748.3648m;
    private static readonly decimal SqlSmallMoneyMax = 214748.3647m;

    public static DynamicReportSqlColumn ClassifyColumn(
        string name,
        int ordinal,
        string baseTypeName,
        short maxLength,
        byte precision,
        byte scale,
        bool isNullable,
        string? collationName)
    {
        var type = (baseTypeName ?? string.Empty).Trim().ToLowerInvariant();
        return type switch
        {
            "date" => new(name, ordinal, type, maxLength, precision, scale, isNullable, collationName, DynamicReportColumnKind.Date, true),
            "datetime" or "datetime2" or "smalldatetime" => new(name, ordinal, type, maxLength, precision, scale, isNullable, collationName, DynamicReportColumnKind.DateTime, true),
            "tinyint" or "smallint" or "int" or "bigint" => new(name, ordinal, type, maxLength, precision, scale, isNullable, collationName, DynamicReportColumnKind.Integer, true),
            "money" or "smallmoney" => new(name, ordinal, type, maxLength, precision, scale, isNullable, collationName, DynamicReportColumnKind.Decimal, true),
            "decimal" or "numeric" when precision is >= 1 and <= 28 => new(name, ordinal, type, maxLength, precision, scale, isNullable, collationName, DynamicReportColumnKind.Decimal, true),
            "decimal" or "numeric" => new(name, ordinal, type, maxLength, precision, scale, isNullable, collationName, DynamicReportColumnKind.Unsupported, false,
                $"Column '{name}' uses {type}({precision},{scale}) exceeding maximum supported precision 28. Cast to decimal(<=28, s) in the adapter view."),
            "char" or "varchar" or "nchar" or "nvarchar" when maxLength > 0 => new(name, ordinal, type, maxLength, precision, scale, isNullable, collationName, DynamicReportColumnKind.Text, true),
            "char" or "varchar" or "nchar" or "nvarchar" => new(name, ordinal, type, maxLength, precision, scale, isNullable, collationName, DynamicReportColumnKind.Unsupported, false,
                $"Column '{name}' uses unbounded {type}(max). Remove it or cast it to a bounded length in the adapter view."),
            "bit" => new(name, ordinal, type, maxLength, precision, scale, isNullable, collationName, DynamicReportColumnKind.Boolean, true),
            "uniqueidentifier" => new(name, ordinal, type, maxLength, precision, scale, isNullable, collationName, DynamicReportColumnKind.Guid, true),
            _ => new(name, ordinal, type, maxLength, precision, scale, isNullable, collationName, DynamicReportColumnKind.Unsupported, false,
                $"Column '{name}' has unsupported SQL type '{type}'. Remove it or cast it to a supported type in the adapter view.")
        };
    }

    public static IReadOnlyList<string> ValidateViewShape(DynamicReportViewMetadata metadata)
    {
        var errors = new List<string>();
        if (!string.Equals(metadata.SchemaName, ApprovedSchema, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"View must reside in schema '{ApprovedSchema}'.");
        }

        if (metadata.Columns.Count == 0)
        {
            errors.Add("View exposes no columns.");
            return errors;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long declaredWidth = 0;
        DynamicReportSqlColumn? companyCol = null;
        DynamicReportSqlColumn? branchCol = null;
        var projectedCount = 0;

        foreach (var col in metadata.Columns)
        {
            if (!seen.Add(col.Name))
            {
                errors.Add($"Duplicate column name collision (case-insensitive): '{col.Name}'.");
            }

            if (string.Equals(col.Name, CompanyCodeColumn, StringComparison.OrdinalIgnoreCase))
            {
                companyCol = col;
            }
            else if (string.Equals(col.Name, BranchCodeColumn, StringComparison.OrdinalIgnoreCase))
            {
                branchCol = col;
            }
            else
            {
                projectedCount++;
            }

            if (!col.IsSupported)
            {
                errors.Add(col.UnsupportedReason ?? $"Unsupported column '{col.Name}' ({col.SqlTypeName}).");
            }
            else
            {
                declaredWidth += col.DeclaredByteWidth;
            }
        }

        if (projectedCount == 0)
        {
            errors.Add("View must expose at least one display column in addition to CompanyCode and BranchCode.");
        }

        if (metadata.Columns.Count > DynamicReportIdentifiers.MaxColumns)
        {
            errors.Add($"View exposes {metadata.Columns.Count} columns, exceeding the limit of {DynamicReportIdentifiers.MaxColumns}.");
        }

        if (declaredWidth > DynamicReportIdentifiers.MaxDeclaredRowWidthBytes)
        {
            errors.Add($"View declared row width ({declaredWidth} bytes) exceeds the {DynamicReportIdentifiers.MaxDeclaredRowWidthBytes}-byte limit.");
        }

        ValidateScopeColumn(companyCol, CompanyCodeColumn, TenantScopeContext.MaxCompanyLength, errors);
        ValidateScopeColumn(branchCol, BranchCodeColumn, TenantScopeContext.MaxBranchLength, errors);

        return errors;
    }

    private static void ValidateScopeColumn(
        DynamicReportSqlColumn? col,
        string expectedName,
        int minChars,
        List<string> errors)
    {
        if (col is null)
        {
            errors.Add($"View must expose required tenant scope column '{expectedName}'.");
            return;
        }

        var isUnicode = col.SqlTypeName.Equals("nvarchar", StringComparison.OrdinalIgnoreCase)
            || col.SqlTypeName.Equals("nchar", StringComparison.OrdinalIgnoreCase);

        if (!isUnicode || col.MaxLength <= 0 || col.CharacterMaxLength < minChars)
        {
            errors.Add($"Scope column '{expectedName}' must be a bounded Unicode column (nvarchar/nchar) with at least {minChars} characters.");
        }
    }

    public static string EscapeLikeLiteral(string value)
    {
        // Escape '\' first, then SQL Server LIKE metacharacters '%', '_', '['.
        var sb = new StringBuilder(value.Length + 8);
        foreach (var ch in value)
        {
            if (ch is '\\' or '%' or '_' or '[')
            {
                sb.Append('\\');
            }

            sb.Append(ch);
        }

        return sb.ToString();
    }

    public static DynamicReportResult<CompiledDynamicQuery> CompileSelect(
        DynamicReportViewMetadata metadata,
        DynamicReportPolicy policy,
        ReportAuthorizedActor actor,
        IReadOnlyList<DynamicReportColumnDescriptor> descriptors,
        IReadOnlyList<DynamicReportFilterInput> filters,
        int maxRows)
    {
        var shapeErrors = ValidateViewShape(metadata);
        if (shapeErrors.Count > 0)
        {
            return DynamicReportResult<CompiledDynamicQuery>.Fail(DynamicReportErrorKind.SourceUnavailable, shapeErrors[0]);
        }

        if (filters.Count > DynamicReportIdentifiers.MaxFilterFields)
        {
            return DynamicReportResult<CompiledDynamicQuery>.Fail(
                DynamicReportErrorKind.Validation,
                $"Too many filter fields (maximum {DynamicReportIdentifiers.MaxFilterFields}).");
        }

        var colByName = metadata.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        var descByName = descriptors.ToDictionary(d => d.ColumnName, StringComparer.OrdinalIgnoreCase);

        var parameters = new List<SqlParameter>();
        var whereClauses = new List<string>();

        if (!TryAddTenantScopePredicates(colByName, actor, whereClauses, parameters, out var scopeError))
        {
            return DynamicReportResult<CompiledDynamicQuery>.Fail(DynamicReportErrorKind.SourceUnavailable, scopeError!);
        }

        var filterError = CompileUserFilters(colByName, descByName, filters, excludeColumn: null, whereClauses, parameters);
        if (filterError is not null)
        {
            return DynamicReportResult<CompiledDynamicQuery>.Fail(DynamicReportErrorKind.Validation, filterError);
        }

        var projectedColumns = metadata.Columns
            .Where(c => !IsScopeColumn(c.Name))
            .OrderBy(c => c.Ordinal)
            .Select(c => DynamicReportIdentifiers.QuoteSqlIdentifier(c.Name))
            .ToList();

        var orderByClause = BuildOrderByClause(colByName, policy.Sort, out var sortError);
        if (sortError is not null)
        {
            return DynamicReportResult<CompiledDynamicQuery>.Fail(DynamicReportErrorKind.Validation, sortError);
        }

        var quotedView = $"{DynamicReportIdentifiers.QuoteSqlIdentifier(ApprovedSchema)}.{DynamicReportIdentifiers.QuoteSqlIdentifier(metadata.ViewName)}";
        var sql = $"SELECT TOP ({maxRows + 1}) {string.Join(", ", projectedColumns)} FROM {quotedView} WHERE {string.Join(" AND ", whereClauses)}{orderByClause};";

        return DynamicReportResult<CompiledDynamicQuery>.Ok(new CompiledDynamicQuery(sql, parameters));
    }

    public static DynamicReportResult<CompiledDynamicQuery> CompileDistinctSuggestions(
        DynamicReportViewMetadata metadata,
        ReportAuthorizedActor actor,
        IReadOnlyList<DynamicReportColumnDescriptor> descriptors,
        string targetColumn,
        string? searchPrefix,
        IReadOnlyList<DynamicReportFilterInput> otherAppliedFilters)
    {
        var shapeErrors = ValidateViewShape(metadata);
        if (shapeErrors.Count > 0)
        {
            return DynamicReportResult<CompiledDynamicQuery>.Fail(DynamicReportErrorKind.SourceUnavailable, shapeErrors[0]);
        }

        var colByName = metadata.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        var descByName = descriptors.ToDictionary(d => d.ColumnName, StringComparer.OrdinalIgnoreCase);

        if (IsScopeColumn(targetColumn) || !colByName.TryGetValue(targetColumn, out var targetCol) || !descByName.TryGetValue(targetColumn, out var targetDesc))
        {
            return DynamicReportResult<CompiledDynamicQuery>.Fail(DynamicReportErrorKind.Validation, "Invalid suggestion column.");
        }

        if (!targetDesc.SupportsSuggestions
            || targetCol.Kind != DynamicReportColumnKind.Text
            || targetCol.CharacterMaxLength <= 0
            || targetCol.CharacterMaxLength > DynamicReportIdentifiers.MaxSuggestionColumnLength)
        {
            return DynamicReportResult<CompiledDynamicQuery>.Fail(DynamicReportErrorKind.Validation, "Suggestions are not enabled for this column.");
        }

        var parameters = new List<SqlParameter>();
        var whereClauses = new List<string>();

        if (!TryAddTenantScopePredicates(colByName, actor, whereClauses, parameters, out var scopeError))
        {
            return DynamicReportResult<CompiledDynamicQuery>.Fail(DynamicReportErrorKind.SourceUnavailable, scopeError!);
        }

        var filterError = CompileUserFilters(colByName, descByName, otherAppliedFilters, excludeColumn: targetCol.Name, whereClauses, parameters);
        if (filterError is not null)
        {
            return DynamicReportResult<CompiledDynamicQuery>.Fail(DynamicReportErrorKind.Validation, filterError);
        }

        var quotedCol = DynamicReportIdentifiers.QuoteSqlIdentifier(targetCol.Name);
        whereClauses.Add($"{quotedCol} IS NOT NULL");

        if (!string.IsNullOrEmpty(searchPrefix))
        {
            var trimmed = searchPrefix.Trim();
            if (trimmed.Length > targetCol.CharacterMaxLength)
            {
                return DynamicReportResult<CompiledDynamicQuery>.Fail(
                    DynamicReportErrorKind.Validation,
                    $"Search text exceeds the maximum length ({targetCol.CharacterMaxLength}) for '{targetDesc.Label}'.");
            }

            if (trimmed.Length > 0)
            {
                var pattern = EscapeLikeLiteral(trimmed) + "%";
                var paramName = $"@p{parameters.Count}";
                whereClauses.Add($"{quotedCol} LIKE {paramName} ESCAPE '\\'");
                parameters.Add(CreateLikeParameter(paramName, targetCol, pattern));
            }
        }

        var quotedView = $"{DynamicReportIdentifiers.QuoteSqlIdentifier(ApprovedSchema)}.{DynamicReportIdentifiers.QuoteSqlIdentifier(metadata.ViewName)}";
        var sql = $"SELECT DISTINCT TOP ({DynamicReportIdentifiers.MaxSuggestionResults + 1}) {quotedCol} FROM {quotedView} WHERE {string.Join(" AND ", whereClauses)} ORDER BY {quotedCol} ASC;";

        return DynamicReportResult<CompiledDynamicQuery>.Ok(new CompiledDynamicQuery(sql, parameters));
    }

    public static bool IsScopeColumn(string columnName) =>
        string.Equals(columnName, CompanyCodeColumn, StringComparison.OrdinalIgnoreCase)
        || string.Equals(columnName, BranchCodeColumn, StringComparison.OrdinalIgnoreCase);

    private static bool TryAddTenantScopePredicates(
        Dictionary<string, DynamicReportSqlColumn> colByName,
        ReportAuthorizedActor actor,
        List<string> whereClauses,
        List<SqlParameter> parameters,
        out string? error)
    {
        error = null;
        if (!colByName.TryGetValue(CompanyCodeColumn, out var companyCol)
            || !colByName.TryGetValue(BranchCodeColumn, out var branchCol))
        {
            error = "View is missing required tenant scope columns.";
            return false;
        }

        if (actor.CompanyCode.Length > companyCol.CharacterMaxLength
            || actor.BranchCode.Length > branchCol.CharacterMaxLength)
        {
            error = "Actor tenant scope exceeds view scope column length.";
            return false;
        }

        whereClauses.Add($"{DynamicReportIdentifiers.QuoteSqlIdentifier(companyCol.Name)} = @__CompanyCode");
        parameters.Add(new SqlParameter(
            "@__CompanyCode",
            companyCol.SqlTypeName.Equals("nchar", StringComparison.OrdinalIgnoreCase) ? SqlDbType.NChar : SqlDbType.NVarChar,
            companyCol.CharacterMaxLength)
        {
            Value = actor.CompanyCode
        });

        whereClauses.Add($"{DynamicReportIdentifiers.QuoteSqlIdentifier(branchCol.Name)} = @__BranchCode");
        parameters.Add(new SqlParameter(
            "@__BranchCode",
            branchCol.SqlTypeName.Equals("nchar", StringComparison.OrdinalIgnoreCase) ? SqlDbType.NChar : SqlDbType.NVarChar,
            branchCol.CharacterMaxLength)
        {
            Value = actor.BranchCode
        });

        return true;
    }

    private static string? CompileUserFilters(
        Dictionary<string, DynamicReportSqlColumn> colByName,
        Dictionary<string, DynamicReportColumnDescriptor> descByName,
        IReadOnlyList<DynamicReportFilterInput> filters,
        string? excludeColumn,
        List<string> whereClauses,
        List<SqlParameter> parameters)
    {
        var seenColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var filter in filters)
        {
            if (filter is null || string.IsNullOrWhiteSpace(filter.Column))
            {
                return "Filter field name is required.";
            }

            var rawCol = filter.Column.Trim();
            if (!string.IsNullOrWhiteSpace(excludeColumn)
                && string.Equals(rawCol, excludeColumn, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (IsScopeColumn(rawCol))
            {
                return $"Scope column '{rawCol}' cannot be filtered directly.";
            }

            if (!colByName.TryGetValue(rawCol, out var col) || !descByName.TryGetValue(rawCol, out var desc))
            {
                return $"Unknown filter column '{rawCol}'.";
            }

            if (!seenColumns.Add(col.Name))
            {
                return $"Duplicate filter supplied for column '{desc.Label}'.";
            }

            if (!desc.AllowedOperators.Contains(filter.Operator))
            {
                return $"Operator '{filter.Operator}' is not allowed for column '{desc.Label}'.";
            }

            var quotedCol = DynamicReportIdentifiers.QuoteSqlIdentifier(col.Name);

            if (filter.Operator == DynamicReportFilterOperator.IsBlank)
            {
                if (!col.IsNullable)
                {
                    return $"Column '{desc.Label}' is not nullable.";
                }

                whereClauses.Add($"{quotedCol} IS NULL");
                continue;
            }

            switch (col.Kind)
            {
                case DynamicReportColumnKind.Date:
                case DynamicReportColumnKind.DateTime:
                {
                    var err = CompileDateFilter(col, desc, quotedCol, filter, whereClauses, parameters);
                    if (err is not null) return err;
                    break;
                }
                case DynamicReportColumnKind.Integer:
                {
                    var err = CompileIntegerFilter(col, desc, quotedCol, filter, whereClauses, parameters);
                    if (err is not null) return err;
                    break;
                }
                case DynamicReportColumnKind.Decimal:
                {
                    var err = CompileDecimalFilter(col, desc, quotedCol, filter, whereClauses, parameters);
                    if (err is not null) return err;
                    break;
                }
                case DynamicReportColumnKind.Text:
                {
                    var err = CompileTextFilter(col, desc, quotedCol, filter, whereClauses, parameters);
                    if (err is not null) return err;
                    break;
                }
                case DynamicReportColumnKind.Boolean:
                {
                    if (filter.BoolValue.HasValue)
                    {
                        var pName = $"@p{parameters.Count}";
                        whereClauses.Add($"{quotedCol} = {pName}");
                        parameters.Add(new SqlParameter(pName, SqlDbType.Bit) { Value = filter.BoolValue.Value });
                    }
                    else if (!string.IsNullOrWhiteSpace(filter.Value))
                    {
                        if (!bool.TryParse(filter.Value.Trim(), out var parsedBool))
                        {
                            return $"Invalid boolean filter value for '{desc.Label}'.";
                        }

                        var pName = $"@p{parameters.Count}";
                        whereClauses.Add($"{quotedCol} = {pName}");
                        parameters.Add(new SqlParameter(pName, SqlDbType.Bit) { Value = parsedBool });
                    }
                    break;
                }
                case DynamicReportColumnKind.Guid:
                {
                    if (!string.IsNullOrWhiteSpace(filter.Value))
                    {
                        if (!Guid.TryParse(filter.Value.Trim(), out var parsedGuid))
                        {
                            return $"Invalid GUID value for '{desc.Label}'.";
                        }

                        var pName = $"@p{parameters.Count}";
                        whereClauses.Add($"{quotedCol} = {pName}");
                        parameters.Add(new SqlParameter(pName, SqlDbType.UniqueIdentifier) { Value = parsedGuid });
                    }
                    break;
                }
                default:
                    return $"Column '{desc.Label}' has an unsupported filter type.";
            }
        }

        return null;
    }

    private static string? CompileDateFilter(
        DynamicReportSqlColumn col,
        DynamicReportColumnDescriptor desc,
        string quotedCol,
        DynamicReportFilterInput filter,
        List<string> whereClauses,
        List<SqlParameter> parameters)
    {
        var (minDate, maxDate, sqlDbType) = col.SqlTypeName switch
        {
            "date" => (SqlDateMin, SqlDateMax, SqlDbType.Date),
            "datetime" => (SqlDateTimeMin, SqlDateTimeMax, SqlDbType.DateTime),
            "smalldatetime" => (SqlSmallDateTimeMin, SqlSmallDateTimeMax, SqlDbType.SmallDateTime),
            _ => (SqlDateMin, SqlDateMax, SqlDbType.DateTime2)
        };

        DateTime? fromDate = null;
        DateTime? toDate = null;

        if (!string.IsNullOrWhiteSpace(filter.FromValue))
        {
            if (!TryParseInvariantDate(filter.FromValue, out var parsed))
            {
                return $"Invalid start date for '{desc.Label}'.";
            }

            if (parsed < minDate || parsed > maxDate)
            {
                return $"Start date for '{desc.Label}' is outside the valid SQL {col.SqlTypeName} range ({minDate:yyyy-MM-dd} to {maxDate:yyyy-MM-dd}).";
            }

            fromDate = parsed;
        }

        if (!string.IsNullOrWhiteSpace(filter.ToValue))
        {
            if (!TryParseInvariantDate(filter.ToValue, out var parsed))
            {
                return $"Invalid end date for '{desc.Label}'.";
            }

            if (parsed < minDate || parsed > maxDate)
            {
                return $"End date for '{desc.Label}' is outside the valid SQL {col.SqlTypeName} range ({minDate:yyyy-MM-dd} to {maxDate:yyyy-MM-dd}).";
            }

            toDate = parsed;
        }

        if (fromDate.HasValue && toDate.HasValue && fromDate.Value > toDate.Value)
        {
            return $"Date range for '{desc.Label}' is invalid: From date cannot be after To date.";
        }

        if (fromDate.HasValue)
        {
            var pFrom = $"@p{parameters.Count}";
            whereClauses.Add($"{quotedCol} >= {pFrom}");
            parameters.Add(new SqlParameter(pFrom, sqlDbType) { Value = fromDate.Value.Date });
        }

        if (toDate.HasValue)
        {
            if (col.Kind == DynamicReportColumnKind.Date)
            {
                var pTo = $"@p{parameters.Count}";
                whereClauses.Add($"{quotedCol} <= {pTo}");
                parameters.Add(new SqlParameter(pTo, SqlDbType.Date) { Value = toDate.Value.Date });
            }
            else if (toDate.Value.Date < maxDate.Date)
            {
                // Half-open upper bound: < dayAfterEnd covers all timestamps on the end day.
                // When end date equals the SQL type's last representable day, omit upper predicate.
                var pTo = $"@p{parameters.Count}";
                whereClauses.Add($"{quotedCol} < {pTo}");
                parameters.Add(new SqlParameter(pTo, sqlDbType) { Value = toDate.Value.Date.AddDays(1) });
            }
        }

        return null;
    }

    private static string? CompileIntegerFilter(
        DynamicReportSqlColumn col,
        DynamicReportColumnDescriptor desc,
        string quotedCol,
        DynamicReportFilterInput filter,
        List<string> whereClauses,
        List<SqlParameter> parameters)
    {
        var (minVal, maxVal, dbType) = col.SqlTypeName switch
        {
            "tinyint" => ((long)byte.MinValue, (long)byte.MaxValue, SqlDbType.TinyInt),
            "smallint" => ((long)short.MinValue, (long)short.MaxValue, SqlDbType.SmallInt),
            "int" => ((long)int.MinValue, (long)int.MaxValue, SqlDbType.Int),
            _ => (long.MinValue, long.MaxValue, SqlDbType.BigInt)
        };

        if (filter.Operator == DynamicReportFilterOperator.Equals)
        {
            if (string.IsNullOrWhiteSpace(filter.Value))
            {
                return null;
            }

            if (!long.TryParse(filter.Value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var val)
                || val < minVal || val > maxVal)
            {
                return $"Value for '{desc.Label}' must be a valid {col.SqlTypeName} ({minVal} to {maxVal}).";
            }

            var pName = $"@p{parameters.Count}";
            whereClauses.Add($"{quotedCol} = {pName}");
            parameters.Add(CreateIntParameter(pName, dbType, val));
            return null;
        }

        long? fromVal = null;
        long? toVal = null;

        if (!string.IsNullOrWhiteSpace(filter.FromValue))
        {
            if (!long.TryParse(filter.FromValue.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                || parsed < minVal || parsed > maxVal)
            {
                return $"Minimum value for '{desc.Label}' must be a valid {col.SqlTypeName} ({minVal} to {maxVal}).";
            }

            fromVal = parsed;
        }

        if (!string.IsNullOrWhiteSpace(filter.ToValue))
        {
            if (!long.TryParse(filter.ToValue.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                || parsed < minVal || parsed > maxVal)
            {
                return $"Maximum value for '{desc.Label}' must be a valid {col.SqlTypeName} ({minVal} to {maxVal}).";
            }

            toVal = parsed;
        }

        if (fromVal.HasValue && toVal.HasValue && fromVal.Value > toVal.Value)
        {
            return $"Number range for '{desc.Label}' is invalid: Minimum cannot exceed Maximum.";
        }

        if (fromVal.HasValue)
        {
            var pFrom = $"@p{parameters.Count}";
            whereClauses.Add($"{quotedCol} >= {pFrom}");
            parameters.Add(CreateIntParameter(pFrom, dbType, fromVal.Value));
        }

        if (toVal.HasValue)
        {
            var pTo = $"@p{parameters.Count}";
            whereClauses.Add($"{quotedCol} <= {pTo}");
            parameters.Add(CreateIntParameter(pTo, dbType, toVal.Value));
        }

        return null;
    }

    private static string? CompileDecimalFilter(
        DynamicReportSqlColumn col,
        DynamicReportColumnDescriptor desc,
        string quotedCol,
        DynamicReportFilterInput filter,
        List<string> whereClauses,
        List<SqlParameter> parameters)
    {
        if (filter.Operator == DynamicReportFilterOperator.Equals)
        {
            if (string.IsNullOrWhiteSpace(filter.Value))
            {
                return null;
            }

            if (!TryParseValidatedDecimal(filter.Value, col, desc.Label, out var val, out var err))
            {
                return err;
            }

            var pName = $"@p{parameters.Count}";
            whereClauses.Add($"{quotedCol} = {pName}");
            parameters.Add(CreateDecimalParameter(pName, col, val));
            return null;
        }

        decimal? fromVal = null;
        decimal? toVal = null;

        if (!string.IsNullOrWhiteSpace(filter.FromValue))
        {
            if (!TryParseValidatedDecimal(filter.FromValue, col, $"{desc.Label} (Min)", out var parsed, out var err))
            {
                return err;
            }

            fromVal = parsed;
        }

        if (!string.IsNullOrWhiteSpace(filter.ToValue))
        {
            if (!TryParseValidatedDecimal(filter.ToValue, col, $"{desc.Label} (Max)", out var parsed, out var err))
            {
                return err;
            }

            toVal = parsed;
        }

        if (fromVal.HasValue && toVal.HasValue && fromVal.Value > toVal.Value)
        {
            return $"Number range for '{desc.Label}' is invalid: Minimum cannot exceed Maximum.";
        }

        if (fromVal.HasValue)
        {
            var pFrom = $"@p{parameters.Count}";
            whereClauses.Add($"{quotedCol} >= {pFrom}");
            parameters.Add(CreateDecimalParameter(pFrom, col, fromVal.Value));
        }

        if (toVal.HasValue)
        {
            var pTo = $"@p{parameters.Count}";
            whereClauses.Add($"{quotedCol} <= {pTo}");
            parameters.Add(CreateDecimalParameter(pTo, col, toVal.Value));
        }

        return null;
    }

    private static string? CompileTextFilter(
        DynamicReportSqlColumn col,
        DynamicReportColumnDescriptor desc,
        string quotedCol,
        DynamicReportFilterInput filter,
        List<string> whereClauses,
        List<SqlParameter> parameters)
    {
        if (string.IsNullOrWhiteSpace(filter.Value))
        {
            return null;
        }

        var trimmed = filter.Value.Trim();
        if (trimmed.Length > col.CharacterMaxLength)
        {
            return $"Value for '{desc.Label}' exceeds the maximum length of {col.CharacterMaxLength} characters.";
        }

        var pName = $"@p{parameters.Count}";
        if (filter.Operator == DynamicReportFilterOperator.Contains)
        {
            var pattern = "%" + EscapeLikeLiteral(trimmed) + "%";
            whereClauses.Add($"{quotedCol} LIKE {pName} ESCAPE '\\'");
            parameters.Add(CreateLikeParameter(pName, col, pattern));
            return null;
        }

        whereClauses.Add($"{quotedCol} = {pName}");
        parameters.Add(CreateExactTextParameter(pName, col, trimmed));
        return null;
    }

    private static string BuildOrderByClause(
        Dictionary<string, DynamicReportSqlColumn> colByName,
        IReadOnlyList<DynamicReportSortSpec> sortSpecs,
        out string? error)
    {
        error = null;
        if (sortSpecs.Count == 0)
        {
            return string.Empty;
        }

        var parts = new List<string>(sortSpecs.Count);
        foreach (var spec in sortSpecs)
        {
            if (IsScopeColumn(spec.Column) || !colByName.TryGetValue(spec.Column, out var col))
            {
                error = $"Sort column '{spec.Column}' does not exist in the view.";
                return string.Empty;
            }

            var direction = spec.Direction == DynamicReportSortDirection.Desc ? "DESC" : "ASC";
            parts.Add($"{DynamicReportIdentifiers.QuoteSqlIdentifier(col.Name)} {direction}");
        }

        return " ORDER BY " + string.Join(", ", parts);
    }

    private static bool TryParseInvariantDate(string raw, out DateTime date)
    {
        var trimmed = raw.Trim();
        return DateTime.TryParseExact(
            trimmed,
            ["yyyy-MM-dd", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-dd HH:mm:ss"],
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out date);
    }

    private static bool TryParseValidatedDecimal(
        string raw,
        DynamicReportSqlColumn col,
        string label,
        out decimal value,
        out string? error)
    {
        error = null;
        var trimmed = raw.Trim();
        if (!decimal.TryParse(trimmed, NumberStyles.Number & ~NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out value))
        {
            error = $"Invalid decimal value for '{label}'.";
            return false;
        }

        if (col.SqlTypeName.Equals("money", StringComparison.OrdinalIgnoreCase))
        {
            if (value < SqlMoneyMin || value > SqlMoneyMax || GetDecimalScale(value) > 4)
            {
                error = $"Value for '{label}' is outside the valid SQL money range or scale (4).";
                return false;
            }

            return true;
        }

        if (col.SqlTypeName.Equals("smallmoney", StringComparison.OrdinalIgnoreCase))
        {
            if (value < SqlSmallMoneyMin || value > SqlSmallMoneyMax || GetDecimalScale(value) > 4)
            {
                error = $"Value for '{label}' is outside the valid SQL smallmoney range or scale (4).";
                return false;
            }

            return true;
        }

        var actualScale = GetDecimalScale(value);
        if (actualScale > col.Scale)
        {
            error = $"Value for '{label}' has more than {col.Scale} decimal places.";
            return false;
        }

        var maxIntDigits = col.Precision - col.Scale;
        var absIntPart = decimal.Truncate(Math.Abs(value));
        var intDigits = absIntPart == 0m ? 0 : absIntPart.ToString(CultureInfo.InvariantCulture).Length;
        if (intDigits > maxIntDigits)
        {
            error = $"Value for '{label}' exceeds SQL {col.SqlTypeName}({col.Precision},{col.Scale}) range.";
            return false;
        }

        return true;
    }

    private static int GetDecimalScale(decimal value)
    {
        var bits = decimal.GetBits(value);
        return (bits[3] >> 16) & 0xFF;
    }

    private static SqlParameter CreateIntParameter(string name, SqlDbType dbType, long value) => dbType switch
    {
        SqlDbType.TinyInt => new SqlParameter(name, SqlDbType.TinyInt) { Value = (byte)value },
        SqlDbType.SmallInt => new SqlParameter(name, SqlDbType.SmallInt) { Value = (short)value },
        SqlDbType.Int => new SqlParameter(name, SqlDbType.Int) { Value = (int)value },
        _ => new SqlParameter(name, SqlDbType.BigInt) { Value = value }
    };

    private static SqlParameter CreateDecimalParameter(string name, DynamicReportSqlColumn col, decimal value)
    {
        if (col.SqlTypeName.Equals("money", StringComparison.OrdinalIgnoreCase))
        {
            return new SqlParameter(name, SqlDbType.Money) { Value = value };
        }

        if (col.SqlTypeName.Equals("smallmoney", StringComparison.OrdinalIgnoreCase))
        {
            return new SqlParameter(name, SqlDbType.SmallMoney) { Value = value };
        }

        return new SqlParameter(name, SqlDbType.Decimal)
        {
            Precision = col.Precision,
            Scale = col.Scale,
            Value = value
        };
    }

    private static SqlParameter CreateExactTextParameter(string name, DynamicReportSqlColumn col, string value)
    {
        var dbType = col.SqlTypeName switch
        {
            "nchar" => SqlDbType.NChar,
            "nvarchar" => SqlDbType.NVarChar,
            "char" => SqlDbType.Char,
            _ => SqlDbType.VarChar
        };

        return new SqlParameter(name, dbType, col.CharacterMaxLength) { Value = value };
    }

    private static SqlParameter CreateLikeParameter(string name, DynamicReportSqlColumn col, string pattern)
    {
        var isUnicode = col.SqlTypeName is "nchar" or "nvarchar";
        var maxCap = isUnicode ? 4000 : 8000;
        var size = Math.Min(maxCap, Math.Max(pattern.Length, col.CharacterMaxLength));
        return new SqlParameter(name, isUnicode ? SqlDbType.NVarChar : SqlDbType.VarChar, size)
        {
            Value = pattern
        };
    }
}

public sealed class DynamicReportViewReader : IDynamicReportViewReader
{
    public const string ReadConnectionName = "DynamicReportingRead";
    public const int FullQueryCommandTimeoutSeconds = 30;
    public const int FullQueryDeadlineSeconds = 35;
    public const int FullQueryGateWaitSeconds = 10;
    public const int SuggestionCommandTimeoutSeconds = 5;
    public const int SuggestionGateWaitSeconds = 3;

    // App-wide concurrency gates: isolate DISTINCT autocomplete from full report runs.
    private static readonly SemaphoreSlim FullQueryGate = new(4, 4);
    private static readonly SemaphoreSlim SuggestionGate = new(2, 2);

    private readonly IConfiguration _configuration;
    private readonly ILogger<DynamicReportViewReader> _logger;

    public DynamicReportViewReader(
        IConfiguration configuration,
        ILogger<DynamicReportViewReader> logger)
    {
        _configuration = configuration;
        _logger = logger;
    }

    public async Task<DynamicReportResult<DynamicReportViewMetadata>> DiscoverViewAsync(
        string sqlViewName,
        CancellationToken cancellationToken = default)
    {
        if (!DynamicReportIdentifiers.IsValidSqlViewName(sqlViewName))
        {
            return DynamicReportResult<DynamicReportViewMetadata>.Fail(
                DynamicReportErrorKind.Validation,
                "SQL view name must be a valid unqualified identifier under rpt_dynamic.");
        }

        if (!TryResolveReadConnectionString(out var readConnStr, out var configError))
        {
            return DynamicReportResult<DynamicReportViewMetadata>.Fail(DynamicReportErrorKind.SourceUnavailable, configError!);
        }

        const string metadataSql = """
            SELECT
                v.object_id,
                s.name AS SchemaName,
                v.name AS ViewName,
                v.modify_date,
                c.name AS ColumnName,
                c.column_id AS Ordinal,
                bt.name AS BaseTypeName,
                c.max_length,
                c.precision,
                c.scale,
                c.is_nullable,
                c.collation_name
            FROM sys.views v
            INNER JOIN sys.schemas s ON s.schema_id = v.schema_id
            INNER JOIN sys.columns c ON c.object_id = v.object_id
            INNER JOIN sys.types t ON t.user_type_id = c.user_type_id
            INNER JOIN sys.types bt ON bt.user_type_id = t.system_type_id
            WHERE s.name = N'rpt_dynamic'
              AND v.name = @ViewName
            ORDER BY c.column_id ASC;
            """;

        try
        {
            using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadlineCts.CancelAfter(TimeSpan.FromSeconds(SuggestionCommandTimeoutSeconds + 5));

            await using var conn = new SqlConnection(readConnStr);
            await conn.OpenAsync(deadlineCts.Token);

            await using var cmd = conn.CreateCommand();
            cmd.CommandTimeout = SuggestionCommandTimeoutSeconds;
            cmd.CommandText = metadataSql;
            cmd.Parameters.Add(new SqlParameter("@ViewName", SqlDbType.NVarChar, 128) { Value = sqlViewName.Trim() });

            int objectId = 0;
            string schemaName = DynamicReportQueryCompiler.ApprovedSchema;
            string canonicalViewName = sqlViewName.Trim();
            DateTime modifyDate = DateTime.MinValue;
            var columns = new List<DynamicReportSqlColumn>();

            await using (var reader = await cmd.ExecuteReaderAsync(deadlineCts.Token))
            {
                while (await reader.ReadAsync(deadlineCts.Token))
                {
                    if (columns.Count == 0)
                    {
                        objectId = reader.GetInt32(0);
                        schemaName = reader.GetString(1);
                        canonicalViewName = reader.GetString(2);
                        modifyDate = DateTime.SpecifyKind(reader.GetDateTime(3), DateTimeKind.Utc);
                    }

                    var colName = reader.GetString(4);
                    var ordinal = reader.GetInt32(5);
                    var baseType = reader.GetString(6);
                    var maxLen = reader.GetInt16(7);
                    var precision = reader.GetByte(8);
                    var scale = reader.GetByte(9);
                    var isNullable = reader.GetBoolean(10);
                    var collation = reader.IsDBNull(11) ? null : reader.GetString(11);

                    columns.Add(DynamicReportQueryCompiler.ClassifyColumn(
                        colName, ordinal, baseType, maxLen, precision, scale, isNullable, collation));
                }
            }

            if (columns.Count == 0)
            {
                return DynamicReportResult<DynamicReportViewMetadata>.Fail(
                    DynamicReportErrorKind.SourceUnavailable,
                    "The configured SQL view was not found or is not granted to the dynamic reporting read identity.");
            }

            return DynamicReportResult<DynamicReportViewMetadata>.Ok(
                new DynamicReportViewMetadata(objectId, schemaName, canonicalViewName, modifyDate, columns));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return DynamicReportResult<DynamicReportViewMetadata>.Fail(
                DynamicReportErrorKind.Timeout,
                "Timed out while inspecting the dynamic report view.");
        }
        catch (SqlException ex)
        {
            _logger.LogWarning("Dynamic report metadata discovery failed with SQL error number {SqlErrorNumber}.", ex.Number);
            return DynamicReportResult<DynamicReportViewMetadata>.Fail(
                DynamicReportErrorKind.SourceUnavailable,
                "Dynamic report data source is currently unavailable.");
        }
    }

    public async Task<DynamicReportResult<DataTable>> QueryRowsAsync(
        DynamicReportViewMetadata metadata,
        DynamicReportPolicy policy,
        ReportAuthorizedActor actor,
        IReadOnlyList<DynamicReportColumnDescriptor> descriptors,
        IReadOnlyList<DynamicReportFilterInput> filters,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolveReadConnectionString(out var readConnStr, out var configError))
        {
            return DynamicReportResult<DataTable>.Fail(DynamicReportErrorKind.SourceUnavailable, configError!);
        }

        var compiled = DynamicReportQueryCompiler.CompileSelect(
            metadata, policy, actor, descriptors, filters, SqlViewReportDataLoader.MaxRows);
        if (!compiled.Succeeded || compiled.Data is null)
        {
            return DynamicReportResult<DataTable>.Fail(compiled.ErrorKind, compiled.ErrorMessage ?? "Invalid report query.");
        }

        using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadlineCts.CancelAfter(TimeSpan.FromSeconds(FullQueryDeadlineSeconds));
        var token = deadlineCts.Token;

        var acquired = false;
        try
        {
            acquired = await FullQueryGate.WaitAsync(TimeSpan.FromSeconds(FullQueryGateWaitSeconds), token);
            if (!acquired)
            {
                return DynamicReportResult<DataTable>.Fail(
                    DynamicReportErrorKind.Busy,
                    "Too many dynamic reports are running concurrently. Please try again shortly.");
            }

            await using var conn = new SqlConnection(readConnStr);
            await conn.OpenAsync(token);

            await using var cmd = conn.CreateCommand();
            cmd.CommandTimeout = FullQueryCommandTimeoutSeconds;
            cmd.CommandText = compiled.Data.Sql;
            foreach (var p in compiled.Data.Parameters)
            {
                cmd.Parameters.Add(p);
            }

            var table = new DataTable("Lines");
            var projectedColumns = metadata.Columns
                .Where(c => !DynamicReportQueryCompiler.IsScopeColumn(c.Name))
                .OrderBy(c => c.Ordinal)
                .ToList();

            foreach (var col in projectedColumns)
            {
                table.Columns.Add(col.Name, MapClrType(col));
            }

            await using var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token);
            var rowCount = 0;
            while (await reader.ReadAsync(token))
            {
                rowCount++;
                if (rowCount > SqlViewReportDataLoader.MaxRows)
                {
                    table.Dispose();
                    return DynamicReportResult<DataTable>.Fail(
                        DynamicReportErrorKind.RowLimitExceeded,
                        $"This report matched more than {SqlViewReportDataLoader.MaxRows:N0} rows. Refine your filters and run again.");
                }

                var values = new object?[projectedColumns.Count];
                for (var i = 0; i < projectedColumns.Count; i++)
                {
                    values[i] = await reader.IsDBNullAsync(i, token) ? DBNull.Value : reader.GetValue(i);
                }

                table.Rows.Add(values);
            }

            return DynamicReportResult<DataTable>.Ok(table);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return DynamicReportResult<DataTable>.Fail(
                DynamicReportErrorKind.Timeout,
                "The dynamic report timed out. Narrow your filters and try again.");
        }
        catch (SqlException ex) when (ex.Number == -2)
        {
            return DynamicReportResult<DataTable>.Fail(
                DynamicReportErrorKind.Timeout,
                "The dynamic report timed out. Narrow your filters and try again.");
        }
        catch (SqlException ex)
        {
            _logger.LogWarning("Dynamic report query failed with SQL error number {SqlErrorNumber}.", ex.Number);
            return DynamicReportResult<DataTable>.Fail(
                DynamicReportErrorKind.SourceUnavailable,
                "Unable to execute the dynamic report against the configured SQL view.");
        }
        finally
        {
            if (acquired)
            {
                FullQueryGate.Release();
            }
        }
    }

    public async Task<DynamicReportSuggestionResult> QueryDistinctSuggestionsAsync(
        DynamicReportViewMetadata metadata,
        DynamicReportPolicy policy,
        ReportAuthorizedActor actor,
        IReadOnlyList<DynamicReportColumnDescriptor> descriptors,
        string targetColumn,
        string? searchPrefix,
        IReadOnlyList<DynamicReportFilterInput> otherAppliedFilters,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolveReadConnectionString(out var readConnStr, out var configError))
        {
            return new DynamicReportSuggestionResult(false, [], false, configError);
        }

        var compiled = DynamicReportQueryCompiler.CompileDistinctSuggestions(
            metadata, actor, descriptors, targetColumn, searchPrefix, otherAppliedFilters);
        if (!compiled.Succeeded || compiled.Data is null)
        {
            return new DynamicReportSuggestionResult(false, [], false, compiled.ErrorMessage ?? "Invalid suggestion request.");
        }

        using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadlineCts.CancelAfter(TimeSpan.FromSeconds(SuggestionCommandTimeoutSeconds + 2));
        var token = deadlineCts.Token;

        var acquired = false;
        try
        {
            acquired = await SuggestionGate.WaitAsync(TimeSpan.FromSeconds(SuggestionGateWaitSeconds), token);
            if (!acquired)
            {
                return new DynamicReportSuggestionResult(false, [], false, "Suggestions are temporarily busy. Keep typing or try again.");
            }

            await using var conn = new SqlConnection(readConnStr);
            await conn.OpenAsync(token);

            await using var cmd = conn.CreateCommand();
            cmd.CommandTimeout = SuggestionCommandTimeoutSeconds;
            cmd.CommandText = compiled.Data.Sql;
            foreach (var p in compiled.Data.Parameters)
            {
                cmd.Parameters.Add(p);
            }

            var options = new List<DynamicReportLookupOption>();
            var hasMore = false;
            await using var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token);
            while (await reader.ReadAsync(token))
            {
                if (await reader.IsDBNullAsync(0, token))
                {
                    continue;
                }

                var raw = reader.GetString(0).Trim();
                if (raw.Length == 0)
                {
                    continue;
                }

                if (options.Count >= DynamicReportIdentifiers.MaxSuggestionResults)
                {
                    hasMore = true;
                    break;
                }

                options.Add(new DynamicReportLookupOption(raw, raw));
            }

            return new DynamicReportSuggestionResult(true, options, hasMore);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new DynamicReportSuggestionResult(false, [], false, "Suggestions timed out. Type a more specific prefix.");
        }
        catch (SqlException ex) when (ex.Number == -2)
        {
            return new DynamicReportSuggestionResult(false, [], false, "Suggestions timed out. Type a more specific prefix.");
        }
        catch (SqlException ex)
        {
            _logger.LogWarning("Dynamic report DISTINCT suggestion query failed with SQL error number {SqlErrorNumber}.", ex.Number);
            return new DynamicReportSuggestionResult(false, [], false, "Suggestions are unavailable for this view.");
        }
        finally
        {
            if (acquired)
            {
                SuggestionGate.Release();
            }
        }
    }

    internal bool TryResolveReadConnectionString(out string connectionString, out string? error)
    {
        connectionString = string.Empty;
        error = null;

        var readConn = _configuration.GetConnectionString(ReadConnectionName);
        if (string.IsNullOrWhiteSpace(readConn))
        {
            error = "Dynamic reporting read connection (ConnectionStrings:DynamicReportingRead) is not configured.";
            return false;
        }

        var defaultConn = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(defaultConn))
        {
            error = "Default ERP database connection is not configured.";
            return false;
        }

        SqlConnectionStringBuilder readBuilder;
        SqlConnectionStringBuilder defaultBuilder;
        try
        {
            readBuilder = new SqlConnectionStringBuilder(readConn);
            defaultBuilder = new SqlConnectionStringBuilder(defaultConn);
        }
        catch (ArgumentException)
        {
            error = "Dynamic reporting read connection string is invalid.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(readBuilder.InitialCatalog)
            || !string.Equals(readBuilder.InitialCatalog.Trim(), defaultBuilder.InitialCatalog.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            error = "DynamicReportingRead must target the same SQL Server database as DefaultConnection.";
            return false;
        }

        if (!string.Equals(NormalizeDataSource(readBuilder.DataSource), NormalizeDataSource(defaultBuilder.DataSource), StringComparison.OrdinalIgnoreCase))
        {
            error = "DynamicReportingRead must target the same SQL Server instance as DefaultConnection.";
            return false;
        }

        // Never allow the dynamic SQL connection to share the ERP write login.
        var readIntegrated = readBuilder.IntegratedSecurity;
        var defaultIntegrated = defaultBuilder.IntegratedSecurity;
        if (readIntegrated && defaultIntegrated)
        {
            error = "DynamicReportingRead must use a dedicated read-only SQL login rather than the shared ERP integrated identity.";
            return false;
        }

        if (!readIntegrated && !defaultIntegrated
            && string.Equals(readBuilder.UserID?.Trim(), defaultBuilder.UserID?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            error = "DynamicReportingRead must use a separate SQL login from DefaultConnection.";
            return false;
        }

        connectionString = readConn;
        return true;
    }

    private static string NormalizeDataSource(string? dataSource)
    {
        var raw = (dataSource ?? string.Empty).Trim();
        if (raw.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase))
        {
            raw = raw[4..];
        }

        if (raw.StartsWith("(local)", StringComparison.OrdinalIgnoreCase))
        {
            raw = "." + raw[7..];
        }
        else if (raw.StartsWith("localhost", StringComparison.OrdinalIgnoreCase))
        {
            raw = "." + raw[9..];
        }

        return raw;
    }

    private static Type MapClrType(DynamicReportSqlColumn col) => col.Kind switch
    {
        DynamicReportColumnKind.Date or DynamicReportColumnKind.DateTime => typeof(DateTime),
        DynamicReportColumnKind.Integer => col.SqlTypeName switch
        {
            "tinyint" => typeof(byte),
            "smallint" => typeof(short),
            "int" => typeof(int),
            _ => typeof(long)
        },
        DynamicReportColumnKind.Decimal => typeof(decimal),
        DynamicReportColumnKind.Boolean => typeof(bool),
        DynamicReportColumnKind.Guid => typeof(Guid),
        _ => typeof(string)
    };
}
