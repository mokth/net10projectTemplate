using ErpWeb.Core.Purchase;
using ErpWeb.Model.Data;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Reporting.Providers;

public sealed class PoPrReportDataProvider(IPoPrService service, IDbContextFactory<AppDbContext> dbFactory) : IReportDataProvider
{
    public string Module => ReportModules.Procurement;
    public string DocType => ReportDocTypes.PurchaseRequisition;

    public async Task<ReportDataResult> LoadAsync(ReportDataRequest request, CancellationToken ct = default)
    {
        var prNo = request.Key.DocumentNo?.Trim();
        if (string.IsNullOrWhiteSpace(prNo))
            return ReportDataResult.Fail(ReportFailureKind.InvalidRequest, "Purchase Requisition number is required.");

        var res = await service.GetAsync(prNo, ct);
        if (!res.Succeeded || res.Document is null)
            return ReportDataResult.Fail(res.ErrorKind == PoPrErrorKind.Authorization ? ReportFailureKind.Forbidden : ReportFailureKind.NotFound, res.ErrorMessage ?? "Purchase Requisition not found.");

        var company = await ReportDataSetBuilder.LoadCompanyAsync(dbFactory, request.Actor.CompanyCode, ct);
        var ds = ReportDataSetBuilder.Build("PurchaseRequisitionReport", company, request.Actor.CompanyCode, request.Actor.BranchCode, $"{request.Actor.CompanyCode}|{request.Actor.BranchCode}|{prNo}", res.Document, res.Document.Lines);
        return ReportDataResult.Ok(ds, "purchase-requisition.pdf");
    }
}

public sealed class PoInvoiceReportDataProvider(IPoInvoiceService service, IDbContextFactory<AppDbContext> dbFactory) : IReportDataProvider
{
    public string Module => ReportModules.Procurement;
    public string DocType => ReportDocTypes.PurchaseInvoice;

    public async Task<ReportDataResult> LoadAsync(ReportDataRequest request, CancellationToken ct = default)
    {
        var docNo = request.Key.DocumentNo?.Trim();
        if (string.IsNullOrWhiteSpace(docNo))
            return ReportDataResult.Fail(ReportFailureKind.InvalidRequest, "Purchase Invoice number is required.");

        var res = await service.GetAsync(docNo, ct);
        if (!res.Succeeded || res.Document is null)
            return ReportDataResult.Fail(res.ErrorKind == PoInvoiceErrorKind.Authorization ? ReportFailureKind.Forbidden : ReportFailureKind.NotFound, res.ErrorMessage ?? "Purchase Invoice not found.");

        var company = await ReportDataSetBuilder.LoadCompanyAsync(dbFactory, request.Actor.CompanyCode, ct);
        var ds = ReportDataSetBuilder.Build("PurchaseInvoiceReport", company, request.Actor.CompanyCode, request.Actor.BranchCode, $"{request.Actor.CompanyCode}|{request.Actor.BranchCode}|{docNo}", res.Document, res.Document.Lines);
        return ReportDataResult.Ok(ds, "purchase-invoice.pdf");
    }
}

public sealed class PoCreditNoteReportDataProvider(IPoCdnService service, IDbContextFactory<AppDbContext> dbFactory) : IReportDataProvider
{
    public string Module => ReportModules.Procurement;
    public string DocType => ReportDocTypes.PurchaseCreditNote;

    public async Task<ReportDataResult> LoadAsync(ReportDataRequest request, CancellationToken ct = default)
    {
        var docNo = request.Key.DocumentNo?.Trim();
        if (string.IsNullOrWhiteSpace(docNo))
            return ReportDataResult.Fail(ReportFailureKind.InvalidRequest, "Purchase Credit Note number is required.");

        var res = await service.GetAsync(docNo, ct);
        if (!res.Succeeded || res.Document is null)
            return ReportDataResult.Fail(res.ErrorKind == PoCdnErrorKind.Authorization ? ReportFailureKind.Forbidden : ReportFailureKind.NotFound, res.ErrorMessage ?? "Purchase Credit Note not found.");

        if (!string.Equals(PoCdnCalc.NormalizeType(res.Document.Type), PoCdnTypes.CreditNote, StringComparison.OrdinalIgnoreCase))
            return ReportDataResult.Fail(ReportFailureKind.Forbidden, "Document type mismatch.");

        var company = await ReportDataSetBuilder.LoadCompanyAsync(dbFactory, request.Actor.CompanyCode, ct);
        var ds = ReportDataSetBuilder.Build("PurchaseCreditNoteReport", company, request.Actor.CompanyCode, request.Actor.BranchCode, $"{request.Actor.CompanyCode}|{request.Actor.BranchCode}|{docNo}", res.Document, res.Document.Lines);
        return ReportDataResult.Ok(ds, "purchase-credit-note.pdf");
    }
}

public sealed class PoDebitNoteReportDataProvider(IPoCdnService service, IDbContextFactory<AppDbContext> dbFactory) : IReportDataProvider
{
    public string Module => ReportModules.Procurement;
    public string DocType => ReportDocTypes.PurchaseDebitNote;

    public async Task<ReportDataResult> LoadAsync(ReportDataRequest request, CancellationToken ct = default)
    {
        var docNo = request.Key.DocumentNo?.Trim();
        if (string.IsNullOrWhiteSpace(docNo))
            return ReportDataResult.Fail(ReportFailureKind.InvalidRequest, "Purchase Debit Note number is required.");

        var res = await service.GetAsync(docNo, ct);
        if (!res.Succeeded || res.Document is null)
            return ReportDataResult.Fail(res.ErrorKind == PoCdnErrorKind.Authorization ? ReportFailureKind.Forbidden : ReportFailureKind.NotFound, res.ErrorMessage ?? "Purchase Debit Note not found.");

        if (!string.Equals(PoCdnCalc.NormalizeType(res.Document.Type), PoCdnTypes.DebitNote, StringComparison.OrdinalIgnoreCase))
            return ReportDataResult.Fail(ReportFailureKind.Forbidden, "Document type mismatch.");

        var company = await ReportDataSetBuilder.LoadCompanyAsync(dbFactory, request.Actor.CompanyCode, ct);
        var ds = ReportDataSetBuilder.Build("PurchaseDebitNoteReport", company, request.Actor.CompanyCode, request.Actor.BranchCode, $"{request.Actor.CompanyCode}|{request.Actor.BranchCode}|{docNo}", res.Document, res.Document.Lines);
        return ReportDataResult.Ok(ds, "purchase-debit-note.pdf");
    }
}

public sealed class PoSbInvoiceReportDataProvider(IPoSbInvoiceService service, IDbContextFactory<AppDbContext> dbFactory) : IReportDataProvider
{
    public string Module => ReportModules.Procurement;
    public string DocType => ReportDocTypes.SelfBilledInvoice;

    public async Task<ReportDataResult> LoadAsync(ReportDataRequest request, CancellationToken ct = default)
    {
        var docNo = request.Key.DocumentNo?.Trim();
        if (string.IsNullOrWhiteSpace(docNo))
            return ReportDataResult.Fail(ReportFailureKind.InvalidRequest, "Self-Billed Invoice number is required.");

        var res = await service.GetAsync(docNo, ct);
        if (!res.Succeeded || res.Document is null)
            return ReportDataResult.Fail(res.ErrorKind == PoSbErrorKind.Authorization ? ReportFailureKind.Forbidden : ReportFailureKind.NotFound, string.IsNullOrWhiteSpace(res.Message) ? "Self-Billed Invoice not found." : res.Message);

        var company = await ReportDataSetBuilder.LoadCompanyAsync(dbFactory, request.Actor.CompanyCode, ct);
        var ds = ReportDataSetBuilder.Build("SelfBilledInvoiceReport", company, request.Actor.CompanyCode, request.Actor.BranchCode, $"{request.Actor.CompanyCode}|{request.Actor.BranchCode}|{docNo}", res.Document, res.Document.Lines);
        return ReportDataResult.Ok(ds, "self-billed-invoice.pdf");
    }
}

public sealed class PoSbCreditNoteReportDataProvider(IPoSbCdnService service, IDbContextFactory<AppDbContext> dbFactory) : IReportDataProvider
{
    public string Module => ReportModules.Procurement;
    public string DocType => ReportDocTypes.SelfBilledCreditNote;

    public async Task<ReportDataResult> LoadAsync(ReportDataRequest request, CancellationToken ct = default)
    {
        var docNo = request.Key.DocumentNo?.Trim();
        if (string.IsNullOrWhiteSpace(docNo))
            return ReportDataResult.Fail(ReportFailureKind.InvalidRequest, "Self-Billed Credit Note number is required.");

        var res = await service.GetAsync(docNo, ct);
        if (!res.Succeeded || res.Document is null)
            return ReportDataResult.Fail(res.ErrorKind == PoSbErrorKind.Authorization ? ReportFailureKind.Forbidden : ReportFailureKind.NotFound, string.IsNullOrWhiteSpace(res.Message) ? "Self-Billed Credit Note not found." : res.Message);

        if (!string.Equals(PoSbCalc.NormalizeType(res.Document.Type), PoSbTypes.CreditNote, StringComparison.OrdinalIgnoreCase))
            return ReportDataResult.Fail(ReportFailureKind.Forbidden, "Document type mismatch.");

        var company = await ReportDataSetBuilder.LoadCompanyAsync(dbFactory, request.Actor.CompanyCode, ct);
        var ds = ReportDataSetBuilder.Build("SelfBilledCreditNoteReport", company, request.Actor.CompanyCode, request.Actor.BranchCode, $"{request.Actor.CompanyCode}|{request.Actor.BranchCode}|{docNo}", res.Document, res.Document.Lines);
        return ReportDataResult.Ok(ds, "self-billed-credit-note.pdf");
    }
}

public sealed class PoSbDebitNoteReportDataProvider(IPoSbCdnService service, IDbContextFactory<AppDbContext> dbFactory) : IReportDataProvider
{
    public string Module => ReportModules.Procurement;
    public string DocType => ReportDocTypes.SelfBilledDebitNote;

    public async Task<ReportDataResult> LoadAsync(ReportDataRequest request, CancellationToken ct = default)
    {
        var docNo = request.Key.DocumentNo?.Trim();
        if (string.IsNullOrWhiteSpace(docNo))
            return ReportDataResult.Fail(ReportFailureKind.InvalidRequest, "Self-Billed Debit Note number is required.");

        var res = await service.GetAsync(docNo, ct);
        if (!res.Succeeded || res.Document is null)
            return ReportDataResult.Fail(res.ErrorKind == PoSbErrorKind.Authorization ? ReportFailureKind.Forbidden : ReportFailureKind.NotFound, string.IsNullOrWhiteSpace(res.Message) ? "Self-Billed Debit Note not found." : res.Message);

        if (!string.Equals(PoSbCalc.NormalizeType(res.Document.Type), PoSbTypes.DebitNote, StringComparison.OrdinalIgnoreCase))
            return ReportDataResult.Fail(ReportFailureKind.Forbidden, "Document type mismatch.");

        var company = await ReportDataSetBuilder.LoadCompanyAsync(dbFactory, request.Actor.CompanyCode, ct);
        var ds = ReportDataSetBuilder.Build("SelfBilledDebitNoteReport", company, request.Actor.CompanyCode, request.Actor.BranchCode, $"{request.Actor.CompanyCode}|{request.Actor.BranchCode}|{docNo}", res.Document, res.Document.Lines);
        return ReportDataResult.Ok(ds, "self-billed-debit-note.pdf");
    }
}

public sealed class PoSourcingReportDataProvider(IPoSourcingService service, IDbContextFactory<AppDbContext> dbFactory) : IReportDataProvider
{
    public string Module => ReportModules.Procurement;
    public string DocType => ReportDocTypes.Sourcing;

    public async Task<ReportDataResult> LoadAsync(ReportDataRequest request, CancellationToken ct = default)
    {
        if (request.Key.RecordId is not > 0)
            return ReportDataResult.Fail(ReportFailureKind.InvalidRequest, "Sourcing record identifier is required.");

        var res = await service.GetAsync(request.Key.RecordId.Value, ct);
        if (!res.Succeeded || res.Document is null)
            return ReportDataResult.Fail(res.ErrorKind == PoSourcingErrorKind.Authorization ? ReportFailureKind.Forbidden : ReportFailureKind.NotFound, res.ErrorMessage ?? "Sourcing document not found.");

        var company = await ReportDataSetBuilder.LoadCompanyAsync(dbFactory, request.Actor.CompanyCode, ct);
        var ds = ReportDataSetBuilder.Build("PurchaseSourcingReport", company, request.Actor.CompanyCode, request.Actor.BranchCode, $"{request.Actor.CompanyCode}|{request.Actor.BranchCode}|{request.Key.RecordId.Value}", res.Document, res.Document.Lines);
        return ReportDataResult.Ok(ds, "purchase-sourcing.pdf");
    }
}
