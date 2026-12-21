using System.Data;
using ErpWeb.Core.Purchase;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Reporting.Providers;

/// <summary>
/// Read-only report dataset provider for Purchase Orders (<c>Procurement / PurchaseOrder</c>).
/// Requires an explicit revision (<c>PoRelNo</c>) and delegates to <see cref="IPoOrderService.GetAsync"/>
/// so SelfViewEdit ownership, approval-reader policy, and branch isolation are strictly preserved.
/// </summary>
public sealed class PoOrderReportDataProvider : IReportDataProvider
{
    private readonly IPoOrderService _orders;
    private readonly IDbContextFactory<AppDbContext> _dbFactory;

    public PoOrderReportDataProvider(
        IPoOrderService orders,
        IDbContextFactory<AppDbContext> dbFactory)
    {
        _orders = orders;
        _dbFactory = dbFactory;
    }

    public string Module => ReportModules.Procurement;
    public string DocType => ReportDocTypes.PurchaseOrder;

    public async Task<ReportDataResult> LoadAsync(
        ReportDataRequest request,
        CancellationToken cancellationToken = default)
    {
        var poNo = request.Key.DocumentNo?.Trim();
        if (string.IsNullOrWhiteSpace(poNo) || request.Key.Revision is null || request.Key.Revision < 0 || request.Key.Revision > short.MaxValue)
        {
            return ReportDataResult.Fail(ReportFailureKind.InvalidRequest, "Purchase Order number and revision are required.");
        }

        var result = await _orders.GetAsync(poNo, (short)request.Key.Revision.Value, cancellationToken);
        if (!result.Succeeded || result.Document is null)
        {
            var kind = result.ErrorKind switch
            {
                PoOrderErrorKind.Authorization => ReportFailureKind.Forbidden,
                PoOrderErrorKind.NotFound => ReportFailureKind.NotFound,
                _ => ReportFailureKind.NotFound
            };
            return ReportDataResult.Fail(kind, result.ErrorMessage ?? $"Purchase Order '{poNo}' revision {request.Key.Revision} was not found.");
        }

        Company? company;
        await using (var db = await _dbFactory.CreateDbContextAsync(cancellationToken))
        {
            company = await db.Companies
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.CompanyCode == request.Actor.CompanyCode, cancellationToken);
        }

        var dataSet = BuildDataSet(result.Document, company, request.Actor.CompanyCode, request.Actor.BranchCode);
        return ReportDataResult.Ok(dataSet, "purchase-order.pdf", defaultDataMember: "Lines");
    }

    internal static DataSet BuildDataSet(PoOrderDocument doc, Company? company, string companyCode, string branchCode)
    {
        var ds = new DataSet("PurchaseOrderReport");

        var header = new DataTable("Header");
        AddHeaderColumns(header, prefix: string.Empty);

        var lines = new DataTable("Lines");
        AddHeaderColumns(lines, prefix: "Header_");
        lines.Columns.Add("DocumentKey", typeof(string));
        lines.Columns.Add("Line", typeof(short));
        lines.Columns.Add("ICode", typeof(string));
        lines.Columns.Add("IDesc", typeof(string));
        lines.Columns.Add("PoDesc", typeof(string));
        lines.Columns.Add("PurchaseUom", typeof(string));
        lines.Columns.Add("StdUom", typeof(string));
        lines.Columns.Add("PoPurQty", typeof(decimal));
        lines.Columns.Add("PoQty", typeof(decimal));
        lines.Columns.Add("PoUnitPrice", typeof(decimal));
        lines.Columns.Add("Amount", typeof(decimal));
        lines.Columns.Add("TaxGroup", typeof(string));
        lines.Columns.Add("TaxAmount", typeof(decimal));
        lines.Columns.Add("NetAmount", typeof(decimal));
        lines.Columns.Add("EtaDate", typeof(DateTime));
        lines.Columns.Add("PrNo", typeof(string));
        lines.Columns.Add("VendorPartNo", typeof(string));
        lines.Columns.Add("Remarks", typeof(string));

        var docKey = $"{companyCode}|{branchCode}|{doc.PoNo}|{doc.PoRelNo}";

        var headerRow = header.NewRow();
        PopulateHeaderValues(headerRow, string.Empty, docKey, doc, company, companyCode, branchCode);
        header.Rows.Add(headerRow);

        var lineSource = doc.Lines.Count > 0
            ? doc.Lines
            : [new PoOrderLineDto { Line = 0, ICode = string.Empty, IDesc = string.Empty }];

        foreach (var line in lineSource)
        {
            var row = lines.NewRow();
            PopulateHeaderValues(row, "Header_", docKey, doc, company, companyCode, branchCode);
            row["DocumentKey"] = docKey;
            row["Line"] = line.Line;
            row["ICode"] = line.ICode ?? string.Empty;
            row["IDesc"] = line.IDesc ?? string.Empty;
            row["PoDesc"] = !string.IsNullOrWhiteSpace(line.PoDesc) ? line.PoDesc : (line.IDesc ?? string.Empty);
            row["PurchaseUom"] = !string.IsNullOrWhiteSpace(line.PurchaseUom) ? line.PurchaseUom : (line.StdUom ?? string.Empty);
            row["StdUom"] = line.StdUom ?? string.Empty;
            row["PoPurQty"] = line.PoPurQty;
            row["PoQty"] = line.PoQty;
            row["PoUnitPrice"] = line.PoUnitPrice;
            row["Amount"] = line.Amount;
            row["TaxGroup"] = line.TaxGroup ?? string.Empty;
            row["TaxAmount"] = line.TaxAmount;
            row["NetAmount"] = line.NetAmount;
            row["EtaDate"] = line.EtaDate.HasValue ? line.EtaDate.Value : DBNull.Value;
            row["PrNo"] = line.PrNo ?? string.Empty;
            row["VendorPartNo"] = line.VendorPartNo ?? string.Empty;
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
        table.Columns.Add(prefix + "PoNo", typeof(string));
        table.Columns.Add(prefix + "PoRelNo", typeof(short));
        table.Columns.Add(prefix + "PoDate", typeof(DateTime));
        table.Columns.Add(prefix + "Status", typeof(string));
        table.Columns.Add(prefix + "Buyer", typeof(string));
        table.Columns.Add(prefix + "VendCode", typeof(string));
        table.Columns.Add(prefix + "VendName", typeof(string));
        table.Columns.Add(prefix + "VendAddress1", typeof(string));
        table.Columns.Add(prefix + "VendAddress2", typeof(string));
        table.Columns.Add(prefix + "VendAddress3", typeof(string));
        table.Columns.Add(prefix + "VendAddress4", typeof(string));
        table.Columns.Add(prefix + "VendCity", typeof(string));
        table.Columns.Add(prefix + "VendState", typeof(string));
        table.Columns.Add(prefix + "VendPostal", typeof(string));
        table.Columns.Add(prefix + "VendCountryCode", typeof(string));
        table.Columns.Add(prefix + "VendTel", typeof(string));
        table.Columns.Add(prefix + "ContactPerson", typeof(string));
        table.Columns.Add(prefix + "ShipName", typeof(string));
        table.Columns.Add(prefix + "ShipAddress1", typeof(string));
        table.Columns.Add(prefix + "ShipAddress2", typeof(string));
        table.Columns.Add(prefix + "ShipAddress3", typeof(string));
        table.Columns.Add(prefix + "CurCode", typeof(string));
        table.Columns.Add(prefix + "TermCode", typeof(string));
        table.Columns.Add(prefix + "BuyingTerm", typeof(string));
        table.Columns.Add(prefix + "QuatationNo", typeof(string));
        table.Columns.Add(prefix + "SiRemark", typeof(string));
        table.Columns.Add(prefix + "Gross", typeof(decimal));
        table.Columns.Add(prefix + "Taxes", typeof(decimal));
        table.Columns.Add(prefix + "Total", typeof(decimal));
    }

    private static void PopulateHeaderValues(
        DataRow row,
        string prefix,
        string docKey,
        PoOrderDocument doc,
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
        row[prefix + "PoNo"] = doc.PoNo;
        row[prefix + "PoRelNo"] = doc.PoRelNo;
        row[prefix + "PoDate"] = doc.PoDate.HasValue ? doc.PoDate.Value : DBNull.Value;
        row[prefix + "Status"] = doc.Status;
        row[prefix + "Buyer"] = doc.Buyer ?? string.Empty;
        row[prefix + "VendCode"] = doc.VendCode ?? string.Empty;
        row[prefix + "VendName"] = doc.VendName ?? string.Empty;
        row[prefix + "VendAddress1"] = doc.VendAddress1 ?? string.Empty;
        row[prefix + "VendAddress2"] = doc.VendAddress2 ?? string.Empty;
        row[prefix + "VendAddress3"] = doc.VendAddress3 ?? string.Empty;
        row[prefix + "VendAddress4"] = doc.VendAddress4 ?? string.Empty;
        row[prefix + "VendCity"] = doc.VendCity ?? string.Empty;
        row[prefix + "VendState"] = doc.VendState ?? string.Empty;
        row[prefix + "VendPostal"] = doc.VendPostal ?? string.Empty;
        row[prefix + "VendCountryCode"] = doc.VendCountryCode ?? string.Empty;
        row[prefix + "VendTel"] = doc.VendTel ?? string.Empty;
        row[prefix + "ContactPerson"] = doc.ContactPerson ?? string.Empty;
        row[prefix + "ShipName"] = doc.ShipName ?? string.Empty;
        row[prefix + "ShipAddress1"] = doc.ShipAddress1 ?? string.Empty;
        row[prefix + "ShipAddress2"] = doc.ShipAddress2 ?? string.Empty;
        row[prefix + "ShipAddress3"] = doc.ShipAddress3 ?? string.Empty;
        row[prefix + "CurCode"] = doc.CurCode ?? string.Empty;
        row[prefix + "TermCode"] = doc.TermCode ?? string.Empty;
        row[prefix + "BuyingTerm"] = doc.BuyingTerm ?? string.Empty;
        row[prefix + "QuatationNo"] = doc.QuatationNo ?? string.Empty;
        row[prefix + "SiRemark"] = doc.SiRemark ?? string.Empty;
        row[prefix + "Gross"] = doc.Gross;
        row[prefix + "Taxes"] = doc.Taxes;
        row[prefix + "Total"] = doc.Total;
    }
}
