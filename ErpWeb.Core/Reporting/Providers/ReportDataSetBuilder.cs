using System.Data;
using System.Reflection;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Reporting.Providers;

/// <summary>
/// Builds clean, flat, designer-friendly DataSets (<c>Header</c> + <c>Lines</c> + <c>Header_Lines</c> relation)
/// from authorized service DTOs and scoped <see cref="Company"/> metadata.
/// Only scalar properties are projected — never raw EF entities, binary rowversions, or object graphs.
/// </summary>
internal static class ReportDataSetBuilder
{
    public static async Task<Company?> LoadCompanyAsync(
        IDbContextFactory<AppDbContext> dbFactory,
        string companyCode,
        CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Companies
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.CompanyCode == companyCode, ct);
    }

    public static DataSet Build<THeader, TLine>(
        string dataSetName,
        Company? company,
        string companyCode,
        string branchCode,
        string documentKey,
        THeader headerDto,
        IEnumerable<TLine>? lineDtos)
        where THeader : class
    {
        var ds = new DataSet(dataSetName);
        var headerProps = GetScalarProperties(typeof(THeader));
        var lineProps = GetScalarProperties(typeof(TLine));

        var header = new DataTable("Header");
        header.Columns.Add("DocumentKey", typeof(string));
        AddCompanyColumns(header, prefix: string.Empty);
        AddDtoColumns(header, headerProps, prefix: string.Empty);

        var lines = new DataTable("Lines");
        lines.Columns.Add("DocumentKey", typeof(string));
        AddCompanyColumns(lines, prefix: "Header_");
        AddDtoColumns(lines, headerProps, prefix: "Header_");
        AddDtoColumns(lines, lineProps, prefix: string.Empty);

        var headerRow = header.NewRow();
        headerRow["DocumentKey"] = documentKey;
        PopulateCompanyValues(headerRow, string.Empty, company, companyCode, branchCode);
        PopulateDtoValues(headerRow, headerProps, headerDto, prefix: string.Empty);
        header.Rows.Add(headerRow);

        var lineList = lineDtos?.ToList() ?? [];
        if (lineList.Count == 0)
        {
            var row = lines.NewRow();
            row["DocumentKey"] = documentKey;
            PopulateCompanyValues(row, "Header_", company, companyCode, branchCode);
            PopulateDtoValues(row, headerProps, headerDto, prefix: "Header_");
            lines.Rows.Add(row);
        }
        else
        {
            foreach (var line in lineList)
            {
                var row = lines.NewRow();
                row["DocumentKey"] = documentKey;
                PopulateCompanyValues(row, "Header_", company, companyCode, branchCode);
                PopulateDtoValues(row, headerProps, headerDto, prefix: "Header_");
                if (line is not null)
                {
                    PopulateDtoValues(row, lineProps, line, prefix: string.Empty);
                }
                lines.Rows.Add(row);
            }
        }

        ds.Tables.Add(header);
        ds.Tables.Add(lines);
        ds.Relations.Add(new DataRelation(
            "Header_Lines",
            header.Columns["DocumentKey"]!,
            lines.Columns["DocumentKey"]!,
            createConstraints: false));

        return ds;
    }

    public static DataSet BuildHeaderOnly<THeader>(
        string dataSetName,
        Company? company,
        string companyCode,
        string branchCode,
        string documentKey,
        THeader headerDto)
        where THeader : class =>
        Build<THeader, EmptyLineDto>(dataSetName, company, companyCode, branchCode, documentKey, headerDto, null);

    private static PropertyInfo[] GetScalarProperties(Type type) =>
        type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.GetIndexParameters().Length == 0 && IsScalarType(p.PropertyType))
            .ToArray();

    private static bool IsScalarType(Type type)
    {
        var underlying = Nullable.GetUnderlyingType(type) ?? type;
        return underlying == typeof(string)
            || underlying == typeof(bool)
            || underlying == typeof(byte)
            || underlying == typeof(short)
            || underlying == typeof(int)
            || underlying == typeof(long)
            || underlying == typeof(decimal)
            || underlying == typeof(double)
            || underlying == typeof(float)
            || underlying == typeof(DateTime)
            || underlying == typeof(DateTimeOffset)
            || underlying == typeof(DateOnly)
            || underlying == typeof(TimeOnly)
            || underlying == typeof(Guid)
            || underlying.IsEnum;
    }

    private static void AddCompanyColumns(DataTable table, string prefix)
    {
        AddColumnIfMissing(table, prefix + "CompanyCode", typeof(string));
        AddColumnIfMissing(table, prefix + "BranchCode", typeof(string));
        AddColumnIfMissing(table, prefix + "CompanyName", typeof(string));
        AddColumnIfMissing(table, prefix + "CompanyLegalName", typeof(string));
        AddColumnIfMissing(table, prefix + "CompanyRegistrationNo", typeof(string));
        AddColumnIfMissing(table, prefix + "CompanyAddress1", typeof(string));
        AddColumnIfMissing(table, prefix + "CompanyAddress2", typeof(string));
        AddColumnIfMissing(table, prefix + "CompanyAddress3", typeof(string));
        AddColumnIfMissing(table, prefix + "CompanyPhone", typeof(string));
        AddColumnIfMissing(table, prefix + "CompanyEmail", typeof(string));
    }

    private static void PopulateCompanyValues(DataRow row, string prefix, Company? company, string companyCode, string branchCode)
    {
        row[prefix + "CompanyCode"] = companyCode;
        row[prefix + "BranchCode"] = branchCode;
        row[prefix + "CompanyName"] = company?.CompanyName ?? companyCode;
        row[prefix + "CompanyLegalName"] = company?.LegalName ?? company?.CompanyName ?? companyCode;
        row[prefix + "CompanyRegistrationNo"] = company?.RegistrationNo ?? string.Empty;
        row[prefix + "CompanyAddress1"] = company?.Address1 ?? string.Empty;
        row[prefix + "CompanyAddress2"] = company?.Address2 ?? string.Empty;
        row[prefix + "CompanyAddress3"] = company?.Address3 ?? string.Empty;
        row[prefix + "CompanyPhone"] = company?.Phone ?? string.Empty;
        row[prefix + "CompanyEmail"] = company?.Email ?? string.Empty;
    }

    private static void AddDtoColumns(DataTable table, PropertyInfo[] props, string prefix)
    {
        foreach (var prop in props)
        {
            var colName = prefix + prop.Name;
            var underlying = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
            var colType = underlying.IsEnum ? typeof(string) : underlying;
            AddColumnIfMissing(table, colName, colType);
        }
    }

    private static void PopulateDtoValues(DataRow row, PropertyInfo[] props, object instance, string prefix)
    {
        foreach (var prop in props)
        {
            var colName = prefix + prop.Name;
            if (!row.Table.Columns.Contains(colName))
            {
                continue;
            }

            var value = prop.GetValue(instance);
            if (value is null)
            {
                row[colName] = row.Table.Columns[colName]!.DataType == typeof(string) ? string.Empty : DBNull.Value;
            }
            else if (value.GetType().IsEnum)
            {
                row[colName] = value.ToString() ?? string.Empty;
            }
            else
            {
                row[colName] = value;
            }
        }
    }

    private static void AddColumnIfMissing(DataTable table, string name, Type dataType)
    {
        if (!table.Columns.Contains(name))
        {
            table.Columns.Add(name, dataType);
        }
    }

    private sealed class EmptyLineDto { }
}
