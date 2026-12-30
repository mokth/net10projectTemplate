using System.Data;
using System.Globalization;

namespace ErpWeb.Core.Reporting;

/// <summary>Checks report views against the authorized, current production document.</summary>
public static class ProductionReportDataConsistency
{
    public static bool AppliesTo(ReportDescriptor descriptor) =>
        descriptor.Module == ReportModules.Production && descriptor.DocType is
            ReportDocTypes.WorkOrder or ReportDocTypes.MaterialIssue or ReportDocTypes.DailyProduction;

    public static void Verify(ReportDescriptor descriptor, DataSet service, DataSet view)
    {
        if (!AppliesTo(descriptor)) return;
        var expected = service.Tables["Lines"] ?? throw Mismatch();
        var actual = view.Tables["Lines"] ?? throw Mismatch();

        switch (descriptor.DocType)
        {
            case ReportDocTypes.WorkOrder:
                SameRows(expected.Rows.Cast<DataRow>().Select(row =>
                        (Number(row, "Line"), Text(row, "ICode"), Text(row, "Uom"), Quantity(row, "RequiredQty"))),
                    actual.Rows.Cast<DataRow>().Select(row =>
                        (Number(row, "Line"), Text(row, "ICode"), Text(row, "Uom"), Quantity(row, "RequiredQty"))));
                break;
            case ReportDocTypes.MaterialIssue:
                SameRows(expected.Rows.Cast<DataRow>().Select(row =>
                        (Number(row, "Line"), Text(row, "ICode"), Text(row, "Uom"), Quantity(row, "Qty"),
                            Text(row, "Warehouse"), Text(row, "Location"), Text(row, "LotNo"))),
                    actual.Rows.Cast<DataRow>().Select(row =>
                        (Number(row, "Line"), Text(row, "ICode"), Text(row, "Uom"), Quantity(row, "Qty"),
                            Text(row, "Warehouse"), Text(row, "Location"), Text(row, "LotNo"))));
                break;
            case ReportDocTypes.DailyProduction:
                SameRows(expected.Rows.Cast<DataRow>().Select(row =>
                        (Text(row, "ICode"), Text(row, "Uom"), Text(row, "SupplySource"),
                            Quantity(row, "StandardQty"), Quantity(row, "ConsumeQty"), Quantity(row, "VarianceQty"))),
                    actual.Rows.Cast<DataRow>().Select(row =>
                        (Text(row, "ICode"), Text(row, "Uom"), Text(row, "SupplySource"),
                            Quantity(row, "StandardQty"), Quantity(row, "ConsumeQty"), Quantity(row, "VarianceQty"))));
                break;
        }
    }

    private static void SameRows<T>(IEnumerable<T> expected, IEnumerable<T> actual) where T : notnull
    {
        var counts = expected.GroupBy(value => value).ToDictionary(group => group.Key, group => group.Count());
        foreach (var row in actual)
        {
            if (!counts.TryGetValue(row, out var count) || count == 0) throw Mismatch();
            counts[row] = count - 1;
        }
        if (counts.Values.Any(count => count != 0)) throw Mismatch();
    }

    private static object Value(DataRow row, string name) =>
        row.Table.Columns.Contains(name) ? row[name] : throw Mismatch();

    private static string Text(DataRow row, string name) => Value(row, name) is string value ? value.TrimEnd() : string.Empty;
    private static long Number(DataRow row, string name) => Value(row, name) is DBNull ? 0 :
        Convert.ToInt64(Value(row, name), CultureInfo.InvariantCulture);
    private static decimal Quantity(DataRow row, string name) => Value(row, name) is DBNull ? 0m :
        Convert.ToDecimal(Value(row, name), CultureInfo.InvariantCulture);

    private static InvalidDataException Mismatch() => new(
        "The production report data does not match the current document. Ask support to update the reporting view.");
}
