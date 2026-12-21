using System.Data;
using ErpWeb.Core.Sales;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Reporting.Providers;

/// <summary>
/// Read-only report dataset provider for Sales Invoices (<c>Sales / Invoice</c>).
/// Reuses <see cref="ISaInvoiceService.GetAsync"/> so existing company/branch/access isolation
/// and persisted document totals are honored without mutating business data.
/// </summary>
public sealed class SaInvoiceReportDataProvider : IReportDataProvider
{
    private readonly ISaInvoiceService _invoices;
    private readonly IDbContextFactory<AppDbContext> _dbFactory;

    public SaInvoiceReportDataProvider(
        ISaInvoiceService invoices,
        IDbContextFactory<AppDbContext> dbFactory)
    {
        _invoices = invoices;
        _dbFactory = dbFactory;
    }

    public string Module => ReportModules.Sales;
    public string DocType => ReportDocTypes.Invoice;

    public async Task<ReportDataResult> LoadAsync(
        ReportDataRequest request,
        CancellationToken cancellationToken = default)
    {
        var invNo = request.Key.DocumentNo?.Trim();
        if (string.IsNullOrWhiteSpace(invNo))
        {
            return ReportDataResult.Fail(ReportFailureKind.InvalidRequest, "Invoice number is required.");
        }

        var result = await _invoices.GetAsync(invNo, cancellationToken);
        if (!result.Succeeded || result.Document is null)
        {
            var kind = result.ErrorKind switch
            {
                SaInvoiceErrorKind.Authorization => ReportFailureKind.Forbidden,
                SaInvoiceErrorKind.NotFound => ReportFailureKind.NotFound,
                _ => ReportFailureKind.NotFound
            };
            return ReportDataResult.Fail(kind, result.ErrorMessage ?? $"Invoice '{invNo}' was not found.");
        }

        Company? company;
        await using (var db = await _dbFactory.CreateDbContextAsync(cancellationToken))
        {
            company = await db.Companies
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.CompanyCode == request.Actor.CompanyCode, cancellationToken);
        }

        var dataSet = BuildDataSet(result.Document, company, request.Actor.CompanyCode, request.Actor.BranchCode);
        return ReportDataResult.Ok(dataSet, "sales-invoice.pdf", defaultDataMember: "Lines");
    }

    internal static DataSet BuildDataSet(SaInvoiceDocument doc, Company? company, string companyCode, string branchCode)
    {
        var ds = new DataSet("SalesInvoiceReport");

        var header = new DataTable("Header");
        AddHeaderColumns(header, prefix: string.Empty);

        var lines = new DataTable("Lines");
        AddHeaderColumns(lines, prefix: "Header_");
        lines.Columns.Add("DocumentKey", typeof(string));
        lines.Columns.Add("Line", typeof(int));
        lines.Columns.Add("ICode", typeof(string));
        lines.Columns.Add("IDesc", typeof(string));
        lines.Columns.Add("StdUom", typeof(string));
        lines.Columns.Add("Qty", typeof(decimal));
        lines.Columns.Add("StdQty", typeof(decimal));
        lines.Columns.Add("UnitPrice", typeof(decimal));
        lines.Columns.Add("Amount", typeof(decimal));
        lines.Columns.Add("ItemDiscAmount", typeof(decimal));
        lines.Columns.Add("TaxGrCode", typeof(string));
        lines.Columns.Add("TaxAmt", typeof(decimal));
        lines.Columns.Add("NetAmount", typeof(decimal));
        lines.Columns.Add("SoNo", typeof(string));
        lines.Columns.Add("DoNo", typeof(string));
        lines.Columns.Add("CustPo", typeof(string));
        lines.Columns.Add("Remarks", typeof(string));

        var docKey = $"{companyCode}|{branchCode}|{doc.InvNo}";

        var headerRow = header.NewRow();
        PopulateHeaderValues(headerRow, string.Empty, docKey, doc, company, companyCode, branchCode);
        header.Rows.Add(headerRow);

        var lineSource = doc.Lines.Count > 0
            ? doc.Lines
            : [new SaInvoiceLineDto { Line = 0, ICode = string.Empty, IDesc = string.Empty }];

        foreach (var line in lineSource)
        {
            var row = lines.NewRow();
            PopulateHeaderValues(row, "Header_", docKey, doc, company, companyCode, branchCode);
            row["DocumentKey"] = docKey;
            row["Line"] = line.Line;
            row["ICode"] = line.ICode ?? string.Empty;
            row["IDesc"] = line.IDesc ?? string.Empty;
            row["StdUom"] = line.StdUom ?? string.Empty;
            row["Qty"] = line.Qty;
            row["StdQty"] = line.StdQty;
            row["UnitPrice"] = line.UnitPrice;
            row["Amount"] = line.Amount;
            row["ItemDiscAmount"] = line.ItemDiscAmount;
            row["TaxGrCode"] = line.TaxGrCode ?? string.Empty;
            row["TaxAmt"] = line.TaxAmt;
            row["NetAmount"] = line.NetAmount;
            row["SoNo"] = line.SoNo ?? string.Empty;
            row["DoNo"] = line.DoNo ?? string.Empty;
            row["CustPo"] = line.CustPo ?? string.Empty;
            row["Remarks"] = line.Remarks ?? string.Empty;
            lines.Rows.Add(row);
        }

        ds.Tables.Add(header);
        ds.Tables.Add(lines);
        ds.Relations.Add(new DataRelation("Header_Lines", header.Columns["DocumentKey"]!, lines.Columns["DocumentKey"]!, createConstraints: false));

        return ds;
    }

    private static void AddHeaderColumns(DataTable table, string prefix)
    {
        if (string.IsNullOrEmpty(prefix))
        {
            table.Columns.Add("DocumentKey", typeof(string));
        }

        table.Columns.Add(prefix + "CompanyCode", typeof(string));
        table.Columns.Add(prefix + "BranchCode", typeof(string));
        table.Columns.Add(prefix + "CompanyName", typeof(string));
        table.Columns.Add(prefix + "CompanyLegalName", typeof(string));
        table.Columns.Add(prefix + "CompanyRegistrationNo", typeof(string));
        table.Columns.Add(prefix + "CompanyAddress1", typeof(string));
        table.Columns.Add(prefix + "CompanyAddress2", typeof(string));
        table.Columns.Add(prefix + "CompanyAddress3", typeof(string));
        table.Columns.Add(prefix + "CompanyPhone", typeof(string));
        table.Columns.Add(prefix + "CompanyEmail", typeof(string));
        table.Columns.Add(prefix + "InvNo", typeof(string));
        table.Columns.Add(prefix + "InvDate", typeof(DateTime));
        table.Columns.Add(prefix + "DueDate", typeof(DateTime));
        table.Columns.Add(prefix + "Status", typeof(string));
        table.Columns.Add(prefix + "CustCode", typeof(string));
        table.Columns.Add(prefix + "CustName", typeof(string));
        table.Columns.Add(prefix + "InvName", typeof(string));
        table.Columns.Add(prefix + "InvAddress1", typeof(string));
        table.Columns.Add(prefix + "InvAddress2", typeof(string));
        table.Columns.Add(prefix + "InvAddress3", typeof(string));
        table.Columns.Add(prefix + "InvAddress4", typeof(string));
        table.Columns.Add(prefix + "InvCity", typeof(string));
        table.Columns.Add(prefix + "InvState", typeof(string));
        table.Columns.Add(prefix + "InvPostalCode", typeof(string));
        table.Columns.Add(prefix + "InvCountry", typeof(string));
        table.Columns.Add(prefix + "InvTel", typeof(string));
        table.Columns.Add(prefix + "ShipName", typeof(string));
        table.Columns.Add(prefix + "ShipAddress1", typeof(string));
        table.Columns.Add(prefix + "ShipAddress2", typeof(string));
        table.Columns.Add(prefix + "ShipAddress3", typeof(string));
        table.Columns.Add(prefix + "Currency", typeof(string));
        table.Columns.Add(prefix + "CurrRate", typeof(decimal));
        table.Columns.Add(prefix + "PayCode", typeof(string));
        table.Columns.Add(prefix + "PoNo", typeof(string));
        table.Columns.Add(prefix + "SalesmanCode", typeof(string));
        table.Columns.Add(prefix + "Remark", typeof(string));
        table.Columns.Add(prefix + "GrossAmnt", typeof(decimal));
        table.Columns.Add(prefix + "Taxes", typeof(decimal));
        table.Columns.Add(prefix + "TotAmnt", typeof(decimal));
    }

    private static void PopulateHeaderValues(
        DataRow row,
        string prefix,
        string docKey,
        SaInvoiceDocument doc,
        Company? company,
        string companyCode,
        string branchCode)
    {
        if (string.IsNullOrEmpty(prefix))
        {
            row["DocumentKey"] = docKey;
        }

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
        row[prefix + "InvNo"] = doc.InvNo;
        row[prefix + "InvDate"] = doc.InvDate;
        row[prefix + "DueDate"] = doc.DueDate.HasValue ? doc.DueDate.Value : DBNull.Value;
        row[prefix + "Status"] = doc.Status;
        row[prefix + "CustCode"] = doc.CustCode;
        row[prefix + "CustName"] = doc.CustName ?? string.Empty;
        row[prefix + "InvName"] = !string.IsNullOrWhiteSpace(doc.InvName) ? doc.InvName : (doc.CustName ?? string.Empty);
        row[prefix + "InvAddress1"] = doc.InvAddress1 ?? string.Empty;
        row[prefix + "InvAddress2"] = doc.InvAddress2 ?? string.Empty;
        row[prefix + "InvAddress3"] = doc.InvAddress3 ?? string.Empty;
        row[prefix + "InvAddress4"] = doc.InvAddress4 ?? string.Empty;
        row[prefix + "InvCity"] = doc.InvCity ?? string.Empty;
        row[prefix + "InvState"] = doc.InvState ?? string.Empty;
        row[prefix + "InvPostalCode"] = doc.InvPostalCode ?? string.Empty;
        row[prefix + "InvCountry"] = doc.InvCountry ?? string.Empty;
        row[prefix + "InvTel"] = doc.InvTel ?? string.Empty;
        row[prefix + "ShipName"] = doc.ShipName ?? string.Empty;
        row[prefix + "ShipAddress1"] = doc.ShipAddress1 ?? string.Empty;
        row[prefix + "ShipAddress2"] = doc.ShipAddress2 ?? string.Empty;
        row[prefix + "ShipAddress3"] = doc.ShipAddress3 ?? string.Empty;
        row[prefix + "Currency"] = doc.Currency ?? string.Empty;
        row[prefix + "CurrRate"] = doc.CurrRate;
        row[prefix + "PayCode"] = doc.PayCode ?? string.Empty;
        row[prefix + "PoNo"] = doc.PoNo ?? string.Empty;
        row[prefix + "SalesmanCode"] = doc.SalesmanCode ?? string.Empty;
        row[prefix + "Remark"] = doc.Remark ?? string.Empty;
        row[prefix + "GrossAmnt"] = doc.GrossAmnt;
        row[prefix + "Taxes"] = doc.Taxes;
        row[prefix + "TotAmnt"] = doc.TotAmnt;
    }
}
