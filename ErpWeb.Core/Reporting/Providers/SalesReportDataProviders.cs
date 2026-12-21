using ErpWeb.Core.Sales;
using ErpWeb.Model.Data;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Reporting.Providers;

public sealed class SaQtReportDataProvider(ISaQtService service, IDbContextFactory<AppDbContext> dbFactory) : IReportDataProvider
{
    public string Module => ReportModules.Sales;
    public string DocType => ReportDocTypes.Quotation;

    public async Task<ReportDataResult> LoadAsync(ReportDataRequest request, CancellationToken ct = default)
    {
        var qtNo = request.Key.DocumentNo?.Trim();
        if (string.IsNullOrWhiteSpace(qtNo) || request.Key.Revision is null || request.Key.Revision < 0 || request.Key.Revision > short.MaxValue)
            return ReportDataResult.Fail(ReportFailureKind.InvalidRequest, "Quotation number and revision are required.");

        // Always use the exact-revision overload (never the number-only overload which runs ExpireLapsedAsync).
        var res = await service.GetAsync(qtNo, (short)request.Key.Revision.Value, ct);
        if (!res.Succeeded || res.Document is null)
            return ReportDataResult.Fail(res.ErrorKind == SaQtErrorKind.Authorization ? ReportFailureKind.Forbidden : ReportFailureKind.NotFound, res.ErrorMessage ?? "Quotation not found.");

        var company = await ReportDataSetBuilder.LoadCompanyAsync(dbFactory, request.Actor.CompanyCode, ct);
        var ds = ReportDataSetBuilder.Build("SalesQuotationReport", company, request.Actor.CompanyCode, request.Actor.BranchCode, $"{request.Actor.CompanyCode}|{request.Actor.BranchCode}|{qtNo}|{request.Key.Revision}", res.Document, res.Document.Lines);
        return ReportDataResult.Ok(ds, "sales-quotation.pdf");
    }
}

public sealed class SaSoReportDataProvider(ISaSoService service, IDbContextFactory<AppDbContext> dbFactory) : IReportDataProvider
{
    public string Module => ReportModules.Sales;
    public string DocType => ReportDocTypes.SalesOrder;

    public async Task<ReportDataResult> LoadAsync(ReportDataRequest request, CancellationToken ct = default)
    {
        var soNo = request.Key.DocumentNo?.Trim();
        if (string.IsNullOrWhiteSpace(soNo) || request.Key.Revision is null || request.Key.Revision < 0 || request.Key.Revision > short.MaxValue)
            return ReportDataResult.Fail(ReportFailureKind.InvalidRequest, "Sales Order number and revision are required.");

        var res = await service.GetAsync(soNo, (short)request.Key.Revision.Value, ct);
        if (!res.Succeeded || res.Document is null)
            return ReportDataResult.Fail(res.ErrorKind == SaSoErrorKind.Authorization ? ReportFailureKind.Forbidden : ReportFailureKind.NotFound, res.ErrorMessage ?? "Sales Order not found.");

        var company = await ReportDataSetBuilder.LoadCompanyAsync(dbFactory, request.Actor.CompanyCode, ct);
        var ds = ReportDataSetBuilder.Build("SalesOrderReport", company, request.Actor.CompanyCode, request.Actor.BranchCode, $"{request.Actor.CompanyCode}|{request.Actor.BranchCode}|{soNo}|{request.Key.Revision}", res.Document, res.Document.Lines);
        return ReportDataResult.Ok(ds, "sales-order.pdf");
    }
}

public sealed class SaDeliveryRequestReportDataProvider(ISaDeliveryRequestService service, IDbContextFactory<AppDbContext> dbFactory) : IReportDataProvider
{
    public string Module => ReportModules.Sales;
    public string DocType => ReportDocTypes.DeliveryRequest;

    public async Task<ReportDataResult> LoadAsync(ReportDataRequest request, CancellationToken ct = default)
    {
        if (request.Key.RecordId is not > 0)
            return ReportDataResult.Fail(ReportFailureKind.InvalidRequest, "Delivery Request record identifier is required.");

        var res = await service.GetAsync(request.Key.RecordId.Value, ct);
        if (!res.Succeeded || res.Data is null)
            return ReportDataResult.Fail(ReportFailureKind.NotFound, res.Message ?? "Delivery Request not found.");

        var company = await ReportDataSetBuilder.LoadCompanyAsync(dbFactory, request.Actor.CompanyCode, ct);
        var ds = ReportDataSetBuilder.Build("DeliveryRequestReport", company, request.Actor.CompanyCode, request.Actor.BranchCode, $"{request.Actor.CompanyCode}|{request.Actor.BranchCode}|{res.Data.Uid}", res.Data, res.Data.Sources);
        return ReportDataResult.Ok(ds, "delivery-request.pdf");
    }
}

public sealed class SaDoReportDataProvider(ISaDoService service, IDbContextFactory<AppDbContext> dbFactory) : IReportDataProvider
{
    public string Module => ReportModules.Sales;
    public string DocType => ReportDocTypes.DeliveryOrder;

    public async Task<ReportDataResult> LoadAsync(ReportDataRequest request, CancellationToken ct = default)
    {
        var doNo = request.Key.DocumentNo?.Trim();
        if (string.IsNullOrWhiteSpace(doNo))
            return ReportDataResult.Fail(ReportFailureKind.InvalidRequest, "Delivery Order number is required.");

        var res = await service.GetAsync(doNo, ct);
        if (!res.Succeeded || res.Document is null)
            return ReportDataResult.Fail(res.ErrorKind == SaDoErrorKind.Authorization ? ReportFailureKind.Forbidden : ReportFailureKind.NotFound, res.ErrorMessage ?? "Delivery Order not found.");

        var company = await ReportDataSetBuilder.LoadCompanyAsync(dbFactory, request.Actor.CompanyCode, ct);
        var ds = ReportDataSetBuilder.Build("DeliveryOrderReport", company, request.Actor.CompanyCode, request.Actor.BranchCode, $"{request.Actor.CompanyCode}|{request.Actor.BranchCode}|{doNo}", res.Document, res.Document.Lines);
        return ReportDataResult.Ok(ds, "delivery-order.pdf");
    }
}

public sealed class SaCreditNoteReportDataProvider(ISaCdnService service, IDbContextFactory<AppDbContext> dbFactory) : IReportDataProvider
{
    public string Module => ReportModules.Sales;
    public string DocType => ReportDocTypes.CreditNote;

    public async Task<ReportDataResult> LoadAsync(ReportDataRequest request, CancellationToken ct = default)
    {
        var docNo = request.Key.DocumentNo?.Trim();
        if (string.IsNullOrWhiteSpace(docNo))
            return ReportDataResult.Fail(ReportFailureKind.InvalidRequest, "Credit Note number is required.");

        var res = await service.GetAsync(docNo, ct);
        if (!res.Succeeded || res.Document is null)
            return ReportDataResult.Fail(res.ErrorKind == SaCdnErrorKind.Authorization ? ReportFailureKind.Forbidden : ReportFailureKind.NotFound, res.ErrorMessage ?? "Sales Credit Note not found.");

        if (!string.Equals(res.Document.Type, SaCdnTypes.CreditNote, StringComparison.OrdinalIgnoreCase))
            return ReportDataResult.Fail(ReportFailureKind.Forbidden, "Document type mismatch.");

        var company = await ReportDataSetBuilder.LoadCompanyAsync(dbFactory, request.Actor.CompanyCode, ct);
        var ds = ReportDataSetBuilder.Build("SalesCreditNoteReport", company, request.Actor.CompanyCode, request.Actor.BranchCode, $"{request.Actor.CompanyCode}|{request.Actor.BranchCode}|{docNo}", res.Document, res.Document.Lines);
        return ReportDataResult.Ok(ds, "sales-credit-note.pdf");
    }
}

public sealed class SaDebitNoteReportDataProvider(ISaCdnService service, IDbContextFactory<AppDbContext> dbFactory) : IReportDataProvider
{
    public string Module => ReportModules.Sales;
    public string DocType => ReportDocTypes.DebitNote;

    public async Task<ReportDataResult> LoadAsync(ReportDataRequest request, CancellationToken ct = default)
    {
        var docNo = request.Key.DocumentNo?.Trim();
        if (string.IsNullOrWhiteSpace(docNo))
            return ReportDataResult.Fail(ReportFailureKind.InvalidRequest, "Debit Note number is required.");

        var res = await service.GetAsync(docNo, ct);
        if (!res.Succeeded || res.Document is null)
            return ReportDataResult.Fail(res.ErrorKind == SaCdnErrorKind.Authorization ? ReportFailureKind.Forbidden : ReportFailureKind.NotFound, res.ErrorMessage ?? "Sales Debit Note not found.");

        if (!string.Equals(res.Document.Type, SaCdnTypes.DebitNote, StringComparison.OrdinalIgnoreCase))
            return ReportDataResult.Fail(ReportFailureKind.Forbidden, "Document type mismatch.");

        var company = await ReportDataSetBuilder.LoadCompanyAsync(dbFactory, request.Actor.CompanyCode, ct);
        var ds = ReportDataSetBuilder.Build("SalesDebitNoteReport", company, request.Actor.CompanyCode, request.Actor.BranchCode, $"{request.Actor.CompanyCode}|{request.Actor.BranchCode}|{docNo}", res.Document, res.Document.Lines);
        return ReportDataResult.Ok(ds, "sales-debit-note.pdf");
    }
}
