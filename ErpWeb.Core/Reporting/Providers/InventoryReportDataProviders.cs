using System.Globalization;
using ErpWeb.Core.Inventory;
using ErpWeb.Model.Data;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Reporting.Providers;

internal static class InventoryBatchParser
{
    public static bool TryParseBatchNo(ReportDocumentKey key, out int batchNo)
    {
        if (!string.IsNullOrWhiteSpace(key.DocumentNo)
            && int.TryParse(key.DocumentNo.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out batchNo)
            && batchNo > 0)
        {
            return true;
        }

        if (key.RecordId is > 0 and <= int.MaxValue)
        {
            batchNo = (int)key.RecordId.Value;
            return true;
        }

        batchNo = 0;
        return false;
    }
}

public sealed class IvGoodsReceiptReportDataProvider(IIvGoodsReceiptService service, IDbContextFactory<AppDbContext> dbFactory) : IReportDataProvider
{
    public string Module => ReportModules.Inventory;
    public string DocType => ReportDocTypes.GoodsReceipt;

    public async Task<ReportDataResult> LoadAsync(ReportDataRequest request, CancellationToken ct = default)
    {
        if (!InventoryBatchParser.TryParseBatchNo(request.Key, out var batchNo))
            return ReportDataResult.Fail(ReportFailureKind.InvalidRequest, "Valid Goods Receipt batch number is required.");

        var res = await service.GetAsync(batchNo, ct);
        if (!res.Succeeded || res.Document is null)
            return ReportDataResult.Fail(ReportFailureKind.NotFound, res.ErrorMessage ?? "Goods Receipt not found.");

        var company = await ReportDataSetBuilder.LoadCompanyAsync(dbFactory, request.Actor.CompanyCode, ct);
        var ds = ReportDataSetBuilder.Build("GoodsReceiptReport", company, request.Actor.CompanyCode, request.Actor.BranchCode, $"{request.Actor.CompanyCode}|{request.Actor.BranchCode}|{batchNo}", res.Document, res.Document.Lines);
        return ReportDataResult.Ok(ds, "goods-receipt.pdf");
    }
}

public sealed class IvMiscIssueReportDataProvider(IIvMiscIssueService service, IDbContextFactory<AppDbContext> dbFactory) : IReportDataProvider
{
    public string Module => ReportModules.Inventory;
    public string DocType => ReportDocTypes.MiscIssue;

    public async Task<ReportDataResult> LoadAsync(ReportDataRequest request, CancellationToken ct = default)
    {
        if (!InventoryBatchParser.TryParseBatchNo(request.Key, out var batchNo))
            return ReportDataResult.Fail(ReportFailureKind.InvalidRequest, "Valid Miscellaneous Issue batch number is required.");

        var res = await service.GetAsync(batchNo, ct);
        if (!res.Succeeded || res.Document is null)
            return ReportDataResult.Fail(ReportFailureKind.NotFound, res.ErrorMessage ?? "Miscellaneous Issue not found.");

        var company = await ReportDataSetBuilder.LoadCompanyAsync(dbFactory, request.Actor.CompanyCode, ct);
        var ds = ReportDataSetBuilder.Build("MiscIssueReport", company, request.Actor.CompanyCode, request.Actor.BranchCode, $"{request.Actor.CompanyCode}|{request.Actor.BranchCode}|{batchNo}", res.Document, res.Document.Lines);
        return ReportDataResult.Ok(ds, "misc-issue.pdf");
    }
}

public sealed class IvMiscReceiptReportDataProvider(IIvMiscReceiptService service, IDbContextFactory<AppDbContext> dbFactory) : IReportDataProvider
{
    public string Module => ReportModules.Inventory;
    public string DocType => ReportDocTypes.MiscReceipt;

    public async Task<ReportDataResult> LoadAsync(ReportDataRequest request, CancellationToken ct = default)
    {
        if (!InventoryBatchParser.TryParseBatchNo(request.Key, out var batchNo))
            return ReportDataResult.Fail(ReportFailureKind.InvalidRequest, "Valid Miscellaneous Receipt batch number is required.");

        var res = await service.GetAsync(batchNo, ct);
        if (!res.Succeeded || res.Document is null)
            return ReportDataResult.Fail(ReportFailureKind.NotFound, res.ErrorMessage ?? "Miscellaneous Receipt not found.");

        var company = await ReportDataSetBuilder.LoadCompanyAsync(dbFactory, request.Actor.CompanyCode, ct);
        var ds = ReportDataSetBuilder.Build("MiscReceiptReport", company, request.Actor.CompanyCode, request.Actor.BranchCode, $"{request.Actor.CompanyCode}|{request.Actor.BranchCode}|{batchNo}", res.Document, res.Document.Lines);
        return ReportDataResult.Ok(ds, "misc-receipt.pdf");
    }
}

public sealed class IvScrapReportDataProvider(IIvScrapService service, IDbContextFactory<AppDbContext> dbFactory) : IReportDataProvider
{
    public string Module => ReportModules.Inventory;
    public string DocType => ReportDocTypes.Scrap;

    public async Task<ReportDataResult> LoadAsync(ReportDataRequest request, CancellationToken ct = default)
    {
        if (!InventoryBatchParser.TryParseBatchNo(request.Key, out var batchNo))
            return ReportDataResult.Fail(ReportFailureKind.InvalidRequest, "Valid Scrap batch number is required.");

        var res = await service.GetAsync(batchNo, ct);
        if (!res.Succeeded || res.Document is null)
            return ReportDataResult.Fail(ReportFailureKind.NotFound, res.ErrorMessage ?? "Scrap batch not found.");

        var company = await ReportDataSetBuilder.LoadCompanyAsync(dbFactory, request.Actor.CompanyCode, ct);
        var ds = ReportDataSetBuilder.Build("ScrapReport", company, request.Actor.CompanyCode, request.Actor.BranchCode, $"{request.Actor.CompanyCode}|{request.Actor.BranchCode}|{batchNo}", res.Document, res.Document.Lines);
        return ReportDataResult.Ok(ds, "scrap.pdf");
    }
}

public sealed class IvStockAdjustmentReportDataProvider(IIvStockAdjustmentService service, IDbContextFactory<AppDbContext> dbFactory) : IReportDataProvider
{
    public string Module => ReportModules.Inventory;
    public string DocType => ReportDocTypes.StockAdjustment;

    public async Task<ReportDataResult> LoadAsync(ReportDataRequest request, CancellationToken ct = default)
    {
        if (!InventoryBatchParser.TryParseBatchNo(request.Key, out var batchNo))
            return ReportDataResult.Fail(ReportFailureKind.InvalidRequest, "Valid Stock Adjustment batch number is required.");

        var res = await service.GetAsync(batchNo, ct);
        if (!res.Succeeded || res.Document is null)
            return ReportDataResult.Fail(ReportFailureKind.NotFound, res.ErrorMessage ?? "Stock Adjustment not found.");

        var company = await ReportDataSetBuilder.LoadCompanyAsync(dbFactory, request.Actor.CompanyCode, ct);
        var ds = ReportDataSetBuilder.Build("StockAdjustmentReport", company, request.Actor.CompanyCode, request.Actor.BranchCode, $"{request.Actor.CompanyCode}|{request.Actor.BranchCode}|{batchNo}", res.Document, res.Document.Lines);
        return ReportDataResult.Ok(ds, "stock-adjustment.pdf");
    }
}

public sealed class IvStockCountReportDataProvider(IIvStockCountService service, IDbContextFactory<AppDbContext> dbFactory) : IReportDataProvider
{
    public string Module => ReportModules.Inventory;
    public string DocType => ReportDocTypes.StockCount;

    public async Task<ReportDataResult> LoadAsync(ReportDataRequest request, CancellationToken ct = default)
    {
        var countNo = request.Key.DocumentNo?.Trim();
        if (string.IsNullOrWhiteSpace(countNo))
            return ReportDataResult.Fail(ReportFailureKind.InvalidRequest, "Stock Count number is required.");

        var res = await service.GetAsync(countNo, ct);
        if (!res.Succeeded || res.Document is null)
            return ReportDataResult.Fail(ReportFailureKind.NotFound, res.ErrorMessage ?? "Stock Count not found.");

        var company = await ReportDataSetBuilder.LoadCompanyAsync(dbFactory, request.Actor.CompanyCode, ct);
        var ds = ReportDataSetBuilder.Build("StockCountReport", company, request.Actor.CompanyCode, request.Actor.BranchCode, $"{request.Actor.CompanyCode}|{request.Actor.BranchCode}|{countNo}", res.Document, res.Document.Lines);
        return ReportDataResult.Ok(ds, "stock-count.pdf");
    }
}

public sealed class IvStockReturnReportDataProvider(IIvStockReturnService service, IDbContextFactory<AppDbContext> dbFactory) : IReportDataProvider
{
    public string Module => ReportModules.Inventory;
    public string DocType => ReportDocTypes.StockReturn;

    public async Task<ReportDataResult> LoadAsync(ReportDataRequest request, CancellationToken ct = default)
    {
        if (!InventoryBatchParser.TryParseBatchNo(request.Key, out var batchNo))
            return ReportDataResult.Fail(ReportFailureKind.InvalidRequest, "Valid Stock Return batch number is required.");

        var res = await service.GetAsync(batchNo, ct);
        if (!res.Succeeded || res.Document is null)
            return ReportDataResult.Fail(ReportFailureKind.NotFound, res.ErrorMessage ?? "Stock Return not found.");

        var company = await ReportDataSetBuilder.LoadCompanyAsync(dbFactory, request.Actor.CompanyCode, ct);
        var ds = ReportDataSetBuilder.Build("StockReturnReport", company, request.Actor.CompanyCode, request.Actor.BranchCode, $"{request.Actor.CompanyCode}|{request.Actor.BranchCode}|{batchNo}", res.Document, res.Document.Lines);
        return ReportDataResult.Ok(ds, "stock-return.pdf");
    }
}

public sealed class IvStockTransferReportDataProvider(IIvStockTransferService service, IDbContextFactory<AppDbContext> dbFactory) : IReportDataProvider
{
    public string Module => ReportModules.Inventory;
    public string DocType => ReportDocTypes.StockTransfer;

    public async Task<ReportDataResult> LoadAsync(ReportDataRequest request, CancellationToken ct = default)
    {
        if (!InventoryBatchParser.TryParseBatchNo(request.Key, out var batchNo))
            return ReportDataResult.Fail(ReportFailureKind.InvalidRequest, "Valid Stock Transfer batch number is required.");

        var res = await service.GetAsync(batchNo, ct);
        if (!res.Succeeded || res.Document is null)
            return ReportDataResult.Fail(ReportFailureKind.NotFound, res.ErrorMessage ?? "Stock Transfer not found.");

        var company = await ReportDataSetBuilder.LoadCompanyAsync(dbFactory, request.Actor.CompanyCode, ct);
        var ds = ReportDataSetBuilder.Build("StockTransferReport", company, request.Actor.CompanyCode, request.Actor.BranchCode, $"{request.Actor.CompanyCode}|{request.Actor.BranchCode}|{batchNo}", res.Document, res.Document.Lines);
        return ReportDataResult.Ok(ds, "stock-transfer.pdf");
    }
}

public sealed class IvVendorReturnReportDataProvider(IIvVendorReturnService service, IDbContextFactory<AppDbContext> dbFactory) : IReportDataProvider
{
    public string Module => ReportModules.Inventory;
    public string DocType => ReportDocTypes.VendorReturn;

    public async Task<ReportDataResult> LoadAsync(ReportDataRequest request, CancellationToken ct = default)
    {
        if (!InventoryBatchParser.TryParseBatchNo(request.Key, out var batchNo))
            return ReportDataResult.Fail(ReportFailureKind.InvalidRequest, "Valid Vendor Return batch number is required.");

        var res = await service.GetAsync(batchNo, ct);
        if (!res.Succeeded || res.Document is null)
            return ReportDataResult.Fail(ReportFailureKind.NotFound, res.ErrorMessage ?? "Vendor Return not found.");

        var company = await ReportDataSetBuilder.LoadCompanyAsync(dbFactory, request.Actor.CompanyCode, ct);
        var ds = ReportDataSetBuilder.Build("VendorReturnReport", company, request.Actor.CompanyCode, request.Actor.BranchCode, $"{request.Actor.CompanyCode}|{request.Actor.BranchCode}|{batchNo}", res.Document, res.Document.Lines);
        return ReportDataResult.Ok(ds, "vendor-return.pdf");
    }
}
