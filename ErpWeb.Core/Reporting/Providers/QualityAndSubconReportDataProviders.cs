using ErpWeb.Core.Quality;
using ErpWeb.Core.Subcon;
using ErpWeb.Model.Data;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Reporting.Providers;

public sealed class QaQualityCaseReportDataProvider(IQaCaseService service, IDbContextFactory<AppDbContext> dbFactory) : IReportDataProvider
{
    public string Module => ReportModules.Qa;
    public string DocType => ReportDocTypes.QualityCase;

    public async Task<ReportDataResult> LoadAsync(ReportDataRequest request, CancellationToken ct = default)
    {
        var caseNo = request.Key.DocumentNo?.Trim();
        if (string.IsNullOrWhiteSpace(caseNo))
            return ReportDataResult.Fail(ReportFailureKind.InvalidRequest, "Quality Case number is required.");

        var res = await service.GetAsync(caseNo, ct);
        if (!res.Succeeded || res.Case is null)
            return ReportDataResult.Fail(ReportFailureKind.NotFound, res.ErrorMessage ?? "Quality Case not found.");

        var company = await ReportDataSetBuilder.LoadCompanyAsync(dbFactory, request.Actor.CompanyCode, ct);
        var ds = ReportDataSetBuilder.Build("QualityCaseReport", company, request.Actor.CompanyCode, request.Actor.BranchCode, $"{request.Actor.CompanyCode}|{request.Actor.BranchCode}|{caseNo}", res.Case, res.Case.Lines);
        return ReportDataResult.Ok(ds, "quality-case.pdf");
    }
}

public sealed class SubconSendOutReportDataProvider(ISubconApplicationService service, IDbContextFactory<AppDbContext> dbFactory) : IReportDataProvider
{
    public string Module => ReportModules.SubCon;
    public string DocType => ReportDocTypes.SendOut;

    public async Task<ReportDataResult> LoadAsync(ReportDataRequest request, CancellationToken ct = default)
    {
        var docNo = request.Key.DocumentNo?.Trim();
        if (string.IsNullOrWhiteSpace(docNo))
            return ReportDataResult.Fail(ReportFailureKind.InvalidRequest, "Subcon Send Out document number is required.");

        var res = await service.GetDispatchAsync(docNo, ct);
        if (!res.Succeeded || res.Dispatch is null)
            return ReportDataResult.Fail(ReportFailureKind.NotFound, res.ErrorMessage ?? "Subcon Send Out document not found.");

        var company = await ReportDataSetBuilder.LoadCompanyAsync(dbFactory, request.Actor.CompanyCode, ct);
        var ds = ReportDataSetBuilder.Build("SubconSendOutReport", company, request.Actor.CompanyCode, request.Actor.BranchCode, $"{request.Actor.CompanyCode}|{request.Actor.BranchCode}|{docNo}", res.Dispatch, res.Dispatch.Lines);
        return ReportDataResult.Ok(ds, "subcon-send-out.pdf");
    }
}

public sealed class SubconReceiveBackReportDataProvider(ISubconApplicationService service, IDbContextFactory<AppDbContext> dbFactory) : IReportDataProvider
{
    public string Module => ReportModules.SubCon;
    public string DocType => ReportDocTypes.ReceiveBack;

    public async Task<ReportDataResult> LoadAsync(ReportDataRequest request, CancellationToken ct = default)
    {
        var docNo = request.Key.DocumentNo?.Trim();
        if (string.IsNullOrWhiteSpace(docNo))
            return ReportDataResult.Fail(ReportFailureKind.InvalidRequest, "Subcon Receive Back document number is required.");

        var res = await service.GetReceiptAsync(docNo, ct);
        if (!res.Succeeded || res.Receipt is null)
            return ReportDataResult.Fail(ReportFailureKind.NotFound, res.ErrorMessage ?? "Subcon Receive Back document not found.");

        var company = await ReportDataSetBuilder.LoadCompanyAsync(dbFactory, request.Actor.CompanyCode, ct);
        var ds = ReportDataSetBuilder.Build("SubconReceiveBackReport", company, request.Actor.CompanyCode, request.Actor.BranchCode, $"{request.Actor.CompanyCode}|{request.Actor.BranchCode}|{docNo}", res.Receipt, res.Receipt.Lines);
        return ReportDataResult.Ok(ds, "subcon-receive-back.pdf");
    }
}
