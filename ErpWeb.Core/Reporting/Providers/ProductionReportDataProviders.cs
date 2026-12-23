using ErpWeb.Core.Production;
using ErpWeb.Model.Data;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Reporting.Providers;

public sealed class PrWorkOrderReportDataProvider(IProductionWorkOrderService service, IDbContextFactory<AppDbContext> dbFactory) : IReportDataProvider
{
    public string Module => ReportModules.Production;
    public string DocType => ReportDocTypes.WorkOrder;

    public async Task<ReportDataResult> LoadAsync(ReportDataRequest request, CancellationToken ct = default)
    {
        var woNo = request.Key.DocumentNo?.Trim();
        if (string.IsNullOrWhiteSpace(woNo))
            return ReportDataResult.Fail(ReportFailureKind.InvalidRequest, "Work Order number is required.");

        var res = await service.GetAsync(woNo, ct);
        if (!res.Succeeded || res.Data is null)
            return ReportDataResult.Fail(ReportFailureKind.NotFound, res.Message ?? "Work Order not found.");

        var company = await ReportDataSetBuilder.LoadCompanyAsync(dbFactory, request.Actor.CompanyCode, ct);
        var ds = ReportDataSetBuilder.Build("WorkOrderReport", company, request.Actor.CompanyCode, request.Actor.BranchCode, $"{request.Actor.CompanyCode}|{request.Actor.BranchCode}|{woNo}", res.Data, res.Data.Materials);
        return ReportDataResult.Ok(ds, "work-order.pdf");
    }
}

public sealed class PrMaterialIssueReportDataProvider(IProductionMaterialIssueService service, IDbContextFactory<AppDbContext> dbFactory) : IReportDataProvider
{
    public string Module => ReportModules.Production;
    public string DocType => ReportDocTypes.MaterialIssue;

    public async Task<ReportDataResult> LoadAsync(ReportDataRequest request, CancellationToken ct = default)
    {
        if (!InventoryBatchParser.TryParseBatchNo(request.Key, out var batchNo))
            return ReportDataResult.Fail(ReportFailureKind.InvalidRequest, "Valid Material Issue batch number is required.");

        var res = await service.GetAsync(batchNo, ct);
        if (!res.Succeeded || res.Data is null)
            return ReportDataResult.Fail(ReportFailureKind.NotFound, res.Message ?? "Material Issue not found.");

        var company = await ReportDataSetBuilder.LoadCompanyAsync(dbFactory, request.Actor.CompanyCode, ct);
        var ds = ReportDataSetBuilder.Build("MaterialIssueReport", company, request.Actor.CompanyCode, request.Actor.BranchCode, $"{request.Actor.CompanyCode}|{request.Actor.BranchCode}|{batchNo}", res.Data, res.Data.Lines);
        return ReportDataResult.Ok(ds, "material-issue.pdf");
    }
}

public sealed class PrDailyProductionReportDataProvider(IProductionOutputService service, IDbContextFactory<AppDbContext> dbFactory) : IReportDataProvider
{
    public string Module => ReportModules.Production;
    public string DocType => ReportDocTypes.DailyProduction;

    public async Task<ReportDataResult> LoadAsync(ReportDataRequest request, CancellationToken ct = default)
    {
        if (request.Key.RecordId is not > 0)
            return ReportDataResult.Fail(ReportFailureKind.InvalidRequest, "Daily Production record identifier is required.");

        var res = await service.GetAsync(request.Key.RecordId.Value, ct);
        if (!res.Succeeded || res.Data is null)
            return ReportDataResult.Fail(ReportFailureKind.NotFound, res.Message ?? "Daily Production record not found.");

        var company = await ReportDataSetBuilder.LoadCompanyAsync(dbFactory, request.Actor.CompanyCode, ct);
        var ds = ReportDataSetBuilder.Build("DailyProductionReport", company, request.Actor.CompanyCode, request.Actor.BranchCode, $"{request.Actor.CompanyCode}|{request.Actor.BranchCode}|{request.Key.RecordId.Value}", res.Data, res.Data.Materials);
        return ReportDataResult.Ok(ds, "daily-production.pdf");
    }
}

public sealed class PrFinishedGoodReceiptReportDataProvider(IProductionFinishedGoodReceiptService service, IDbContextFactory<AppDbContext> dbFactory) : IReportDataProvider
{
    public string Module => ReportModules.Production;
    public string DocType => ReportDocTypes.FinishedGoodReceipt;

    public async Task<ReportDataResult> LoadAsync(ReportDataRequest request, CancellationToken ct = default)
    {
        if (request.Key.RecordId is not (> 0 and <= int.MaxValue))
            return ReportDataResult.Fail(ReportFailureKind.InvalidRequest, "Finished Good Receipt record identifier is required.");

        var id = (int)request.Key.RecordId.Value;
        var res = await service.GetAsync(id, ct);
        if (!res.Succeeded || res.Data is null)
            return ReportDataResult.Fail(ReportFailureKind.NotFound, res.Message ?? "Finished Good Receipt not found.");

        var company = await ReportDataSetBuilder.LoadCompanyAsync(dbFactory, request.Actor.CompanyCode, ct);
        var ds = ReportDataSetBuilder.Build("FinishedGoodReceiptReport", company, request.Actor.CompanyCode, request.Actor.BranchCode, $"{request.Actor.CompanyCode}|{request.Actor.BranchCode}|{id}", res.Data, res.Data.Lines);
        return ReportDataResult.Ok(ds, "finished-good-receipt.pdf");
    }
}

public sealed class PrWorkOrderTransferReportDataProvider(IProductionWorkOrderTransferService service, IDbContextFactory<AppDbContext> dbFactory) : IReportDataProvider
{
    public string Module => ReportModules.Production;
    public string DocType => ReportDocTypes.WorkOrderTransfer;

    public async Task<ReportDataResult> LoadAsync(ReportDataRequest request, CancellationToken ct = default)
    {
        if (request.Key.RecordId is not > 0)
            return ReportDataResult.Fail(ReportFailureKind.InvalidRequest, "Work Order Transfer record identifier is required.");

        var res = await service.GetAsync(request.Key.RecordId.Value, ct);
        if (!res.Succeeded || res.Data is null)
            return ReportDataResult.Fail(ReportFailureKind.NotFound, res.Message ?? "Work Order Transfer not found.");

        var company = await ReportDataSetBuilder.LoadCompanyAsync(dbFactory, request.Actor.CompanyCode, ct);
        var ds = ReportDataSetBuilder.BuildHeaderOnly("WorkOrderTransferReport", company, request.Actor.CompanyCode, request.Actor.BranchCode, $"{request.Actor.CompanyCode}|{request.Actor.BranchCode}|{request.Key.RecordId.Value}", res.Data);
        return ReportDataResult.Ok(ds, "work-order-transfer.pdf");
    }
}

public sealed class PrStockReturnReportDataProvider(IProductionStockReturnService service, IDbContextFactory<AppDbContext> dbFactory) : IReportDataProvider
{
    public string Module => ReportModules.Production;
    public string DocType => ReportDocTypes.ProductionStockReturn;

    public async Task<ReportDataResult> LoadAsync(ReportDataRequest request, CancellationToken ct = default)
    {
        if (request.Key.RecordId is not (> 0 and <= int.MaxValue))
            return ReportDataResult.Fail(ReportFailureKind.InvalidRequest, "Production Stock Return record identifier is required.");

        var id = (int)request.Key.RecordId.Value;
        var res = await service.GetAsync(id, ct);
        if (!res.Succeeded || res.Data is null)
            return ReportDataResult.Fail(ReportFailureKind.NotFound, res.Message ?? "Production Stock Return not found.");

        var company = await ReportDataSetBuilder.LoadCompanyAsync(dbFactory, request.Actor.CompanyCode, ct);
        var ds = ReportDataSetBuilder.Build("ProductionStockReturnReport", company, request.Actor.CompanyCode, request.Actor.BranchCode, $"{request.Actor.CompanyCode}|{request.Actor.BranchCode}|{id}", res.Data, res.Data.Lines);
        return ReportDataResult.Ok(ds, "production-stock-return.pdf");
    }
}

public sealed class PrStockAdjustmentReportDataProvider(IProductionStockAdjustmentService service, IDbContextFactory<AppDbContext> dbFactory) : IReportDataProvider
{
    public string Module => ReportModules.Production;
    public string DocType => ReportDocTypes.ProductionStockAdjustment;

    public async Task<ReportDataResult> LoadAsync(ReportDataRequest request, CancellationToken ct = default)
    {
        if (request.Key.RecordId is not (> 0 and <= int.MaxValue))
            return ReportDataResult.Fail(ReportFailureKind.InvalidRequest, "Production Stock Adjustment record identifier is required.");

        var id = (int)request.Key.RecordId.Value;
        var res = await service.GetAsync(id, ct);
        if (!res.Succeeded || res.Data is null)
            return ReportDataResult.Fail(ReportFailureKind.NotFound, res.Message ?? "Production Stock Adjustment not found.");

        var company = await ReportDataSetBuilder.LoadCompanyAsync(dbFactory, request.Actor.CompanyCode, ct);
        var ds = ReportDataSetBuilder.Build("ProductionStockAdjustmentReport", company, request.Actor.CompanyCode, request.Actor.BranchCode, $"{request.Actor.CompanyCode}|{request.Actor.BranchCode}|{id}", res.Data, res.Data.Lines);
        return ReportDataResult.Ok(ds, "production-stock-adjustment.pdf");
    }
}
