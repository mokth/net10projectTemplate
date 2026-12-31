using System.Text.Json.Nodes;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Purchase;
using ErpWeb.Core.Quality;
using ErpWeb.Core.Security;
using ErpWeb.Core.Services;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Purchase;
using ErpWeb.Model.Entities.Quality;
using ErpWeb.Tests.Infrastructure.Helpers;
using Microsoft.Data.Sqlite;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace ErpWeb.Tests.Procurement.Inquiry;

[Trait(TestCategories.Name, TestCategories.Purchase)]
public sealed class PoSupplierPerformanceServiceTests
{
    private static readonly DateTime AsOf = new(2026, 12, 16);

    [Fact]
    public async Task Rfq_offer_amounts_use_saved_quantity_and_are_withheld_for_draft_or_mismatched_quantity()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var factory = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        await using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        var required = AsOf.AddDays(3);
        var rfq = new PoSourcingHdr
        {
            CompanyCode = "DEMO", BranchCode = "HQ", SourcingNo = "RFQ150", BaseCurrency = "MYR", RequestDate = AsOf,
            Status = PoSourcingStatuses.ReadyToCompare, RequiredDate = required, RowVersion = [1],
            Lines =
            [
                new PoSourcingLine
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", LineNo = 1, ICode = "COFFEE",
                    RequestedUom = "KG", StdUom = "KG", RequestedQty = 1000m, RequestedStdQty = 1000m
                }
            ]
        };
        db.PoSourcingHdrs.Add(rfq);
        await db.SaveChangesAsync();
        var line = Assert.Single(rfq.Lines);
        db.PoSourcingQuotes.AddRange(Quote("Higher", 12.50m, 2), Quote("Lower", 12.20m, 2), Quote("Late", 10m, 6));
        await db.SaveChangesAsync();

        var feature = new Mock<IPurchaseSourcingFeatureGuard>(MockBehavior.Strict);
        feature.Setup(guard => guard.IsEnabledAuthoritativeAsync(It.IsAny<AppDbContext>(), "DEMO", false,
            It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var denied = new HashSet<(string Menu, string Permission)>();
        var inquiry = CreateInquiry(factory, denied, sourcing: feature.Object);
        var query = new PoSupplierPerformanceQuery
        {
            Mode = PoSupplierPerformanceMode.ByItem, Origin = PoSupplierPerformanceOrigin.Rfq, ItemCode = "COFFEE",
            SourcingId = rfq.SourcingId, SourcingLineId = line.SourcingLineId
        };
        var result = await inquiry.CompareItemAsync(query);
        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(1000m, result.Data!.EffectiveScenario?.RequestedQty);
        var higher = Assert.Single(result.Data.Suppliers, supplier => supplier.Name == "Higher");
        var offers = Assert.Single(higher.Sections, section => section.Section == PoSupplierPerformanceSection.RfqOffers);
        Assert.Equal(12500m, Assert.Single(offers.Figures, figure => figure.Metric == PoSupplierPerformanceMetric.LandedTotal).Value);
        Assert.Equal(300m, Assert.Single(offers.Figures, figure => figure.Metric == PoSupplierPerformanceMetric.Savings).Value);

        var tampered = await inquiry.CompareItemAsync(query with { RequestedQty = 10m, RequestedUom = "KG" });
        Assert.True(tampered.Succeeded, tampered.Message);
        Assert.Null(tampered.Data!.EffectiveScenario);
        Assert.Empty(tampered.Data.Suppliers);
        var draft = await inquiry.CompareItemAsync(query with { SourcingId = null, SourcingLineId = null });
        Assert.True(draft.Succeeded, draft.Message);
        Assert.Empty(draft.Data!.Suppliers);
        denied.Add((MenuCodes.PurchaseSourcing, PermissionCodes.ViewCost));
        var restricted = await inquiry.CompareItemAsync(query);
        Assert.True(restricted.Succeeded, restricted.Message);
        Assert.Empty(restricted.Data!.Suppliers);
        Assert.Empty(await db.PoSourcingAwards.ToListAsync());

        PoSourcingQuote Quote(string name, decimal amount, int lead) => new()
        {
            CompanyCode = "DEMO", BranchCode = "HQ", SourcingId = rfq.SourcingId, SupplierQuoteRef = name,
            QuoteDate = AsOf, ExpiryDate = required, Currency = "MYR", ExchangeRateToBase = 1m,
            Supplier = new PoSourcingSupplier
            {
                CompanyCode = "DEMO", BranchCode = "HQ", SourcingId = rfq.SourcingId, SupplierName = name,
                ResponseStatus = PoSourcingSupplierResponseStatuses.Quoted
            },
            RowVersion = [1],
            Lines =
            [
                new PoSourcingQuoteLine
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", SourcingId = rfq.SourcingId, SourcingLineId = line.SourcingLineId,
                    QuotedUom = "KG", QuotedQty = 1000m, QuotedStdQty = 1000m, UnitPrice = amount, LeadTimeDays = lead
                }
            ]
        };
    }

    [Fact]
    public async Task Delivery_uses_the_latest_revision_and_never_attaches_receipts_to_renumbered_lines()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        var factory = new TestDbContextFactory(options);
        await using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        db.Add(new IvStockMaster { CompanyCode = "DEMO", ICode = "COFFEE", StdUom = "KG", StockControl = true, RowVersion = [1] });
        db.AddRange(
            Order("ACTIVE", 1, 1, PoOrderStatuses.New),
            Order("APPROVAL", 1, 1, PoOrderStatuses.New),
            Order("LEGACY", 1, 1, PoOrderStatuses.Open),
            Order("CANCEL", 1, 1, PoOrderStatuses.Closed, 10m),
            Order("CANCEL", 2, 1, PoOrderStatuses.Cancelled),
            Order("RENUMBER", 1, 1, PoOrderStatuses.Closed, 10m),
            Order("RENUMBER", 2, 2, PoOrderStatuses.Closed, 10m),
            Receipt("CANCEL", 1),
            Receipt("RENUMBER", 2));
        await db.SaveChangesAsync();

        var guard = new Mock<IProcurementApprovalGuard>(MockBehavior.Strict);
        guard.Setup(service => service.IsPoVisibleForGrAsync(It.IsAny<AppDbContext>(), "DEMO", "HQ",
                It.IsAny<string>(), 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync((AppDbContext _, string _, string _, string order, short _, CancellationToken _) => order == "ACTIVE");
        var inquiry = CreateInquiry(factory, [], approval: guard.Object);
        var query = new PoSupplierPerformanceQuery { Mode = PoSupplierPerformanceMode.ByItem, ItemCode = "COFFEE" };
        var response = await inquiry.CompareItemAsync(query);
        Assert.True(response.Succeeded, response.Message);
        var supplier = Assert.Single(response.Data!.Suppliers);
        var delivery = Assert.Single(supplier.Sections, section => section.Section == PoSupplierPerformanceSection.Delivery);
        Assert.Equal(PoSupplierPerformanceState.Incomplete, delivery.State);
        Assert.Equal(1m, Assert.Single(delivery.Figures, figure => figure.Metric == PoSupplierPerformanceMetric.DueLines).Value);
        var detail = await inquiry.GetDetailsAsync(query, response.Data.EvidenceToken, supplier.Key,
            PoSupplierPerformanceSection.Delivery, null, 0, 50);
        Assert.True(detail.Succeeded, detail.Message);
        Assert.DoesNotContain(detail.Data!.Rows, row => row.Release == 1 && row.DocumentNo is "CANCEL" or "RENUMBER");
        Assert.DoesNotContain(detail.Data.Rows, row => row.DocumentType == IvTrxTypes.GoodsReceive);
        Assert.Contains(detail.Data.Rows, row => row.DocumentNo == "RENUMBER" && row.Release == 2 &&
            row.Metrics.Contains(PoSupplierPerformanceMetric.Exceptions));
        guard.Verify(service => service.IsPoVisibleForGrAsync(It.IsAny<AppDbContext>(), "DEMO", "HQ",
            "APPROVAL", 1, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task Pre_receipt_rejection_is_quality_evidence_and_does_not_create_a_physical_return()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        var factory = new TestDbContextFactory(options);
        await using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        var qaCase = new QaCase
        {
            CompanyCode = "DEMO", BranchCode = "HQ", CaseNo = "QA-SUP", CaseDate = AsOf,
            SourceType = QaSourceTypes.IncomingPreGrn, SupplierCode = "SUP", SupplierName = "Supplier",
            Status = QaCaseStatuses.Closed, ReviewDecision = QaCaseStatuses.Approved, RowVersion = [1],
            Lines = [new QaCaseLine { LineNo = 1, ItemCode = "COFFEE", Uom = "KG", Qty = 100m, InspectedQty = 100m }]
        };
        db.QaCases.Add(qaCase);
        await db.SaveChangesAsync();
        var line = Assert.Single(qaCase.Lines);
        db.QaDispositionLines.AddRange(
            new QaDispositionLine { CaseId = qaCase.Uid, CaseLineId = line.Uid, Kind = QaDispositionKinds.Accept, Qty = 95m },
            new QaDispositionLine { CaseId = qaCase.Uid, CaseLineId = line.Uid, Kind = QaDispositionKinds.Reject, Qty = 5m });
        await db.SaveChangesAsync();

        var inquiry = CreateInquiry(factory, []);
        var response = await inquiry.GetSupplierAsync(new() { SupplierCode = "SUP" });
        Assert.True(response.Succeeded, response.Message);
        var supplier = Assert.Single(response.Data!.Suppliers);
        var quality = Assert.Single(supplier.Sections, section => section.Section == PoSupplierPerformanceSection.Quality);
        Assert.Equal(PoSupplierPerformanceState.Available, quality.State);
        Assert.Equal(95m, Assert.Single(quality.Figures, figure => figure.Metric == PoSupplierPerformanceMetric.QuantityAcceptance).Value);
        Assert.Equal(0m, Assert.Single(quality.Figures, figure => figure.Metric == PoSupplierPerformanceMetric.CleanCases).Value);
        Assert.Equal(PoSupplierPerformanceState.NoData,
            Assert.Single(supplier.Sections, section => section.Section == PoSupplierPerformanceSection.Returns).State);
        Assert.Empty(await db.IvTrxBatches.ToListAsync());
    }

    [Fact]
    public async Task Too_many_candidate_revisions_are_rejected_before_any_approval_lookup()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var factory = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        await using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        db.AddRange(Enumerable.Range(1, 251).Select(index => Order($"CAP{index:D4}", 1, 1, PoOrderStatuses.New)));
        await db.SaveChangesAsync();

        var approval = new Mock<IProcurementApprovalGuard>(MockBehavior.Strict);
        var inquiry = CreateInquiry(factory, [], approval: approval.Object);
        var result = await inquiry.CompareItemAsync(new() { ItemCode = "COFFEE" });
        Assert.Equal(IvMasterErrorCode.Validation, result.ErrorCode);
        Assert.Null(result.Data);
        approval.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Invoice_summary_detail_export_and_stale_detection_use_the_full_authorized_population()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        var factory = new TestDbContextFactory(options);
        await using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        db.Add(Invoice("INV001", "HQ", "BUYER-SUP", 501, 12m));
        var differentUnit = Invoice("INV002", "HQ", "BUYER-SUP", 1, 48m);
        var otherItem = Assert.Single(differentUnit.Details);
        otherItem.ICode = "FILTER";
        otherItem.StdUom = "EA";
        otherItem.SellingUom = "EA";
        db.Add(differentUnit);
        db.Add(Invoice("BRANCH-PRICE", "OTHER", "HIDDEN-SUP", 1, 100m));
        var archived = Invoice("ARCHIVE-PRICE", "HQ", "ARCHIVE-SUP", 1, 100m);
        archived.DeletedAtUtc = AsOf;
        db.Add(archived);
        await db.SaveChangesAsync();

        var denied = new HashSet<(string Menu, string Permission)>();
        var protection = new EphemeralDataProtectionProvider();
        var service = CreateInquiry(factory, denied, protection: protection);
        var request = new PoSupplierPerformanceQuery { Mode = PoSupplierPerformanceMode.ByItem, ItemCode = "COFFEE" };
        var summary = await service.CompareItemAsync(request);
        Assert.True(summary.Succeeded, summary.Message);
        var visible = Assert.Single(summary.Data!.Suppliers);
        Assert.Equal("BUYER-SUP", visible.SupplierCode);
        var invoiceSection = Assert.Single(visible.Sections, section => section.Section == PoSupplierPerformanceSection.InvoicePrices);
        Assert.Equal(501, invoiceSection.EvidenceCount);
        Assert.Equal(12m, Assert.Single(invoiceSection.Figures, figure => figure.Metric == PoSupplierPerformanceMetric.WeightedPrice).Value);
        var page = await service.GetDetailsAsync(request, summary.Data.EvidenceToken, visible.Key,
            PoSupplierPerformanceSection.InvoicePrices, PoSupplierPerformanceMetric.InvoiceSamples, 400, 200);
        Assert.True(page.Succeeded, page.Message);
        Assert.Equal(501, page.Data!.TotalCount);
        Assert.Equal(101, page.Data.Rows.Count);

        var bySupplier = new PoSupplierPerformanceQuery { SupplierCode = "BUYER-SUP" };
        var supplierSummary = await service.GetSupplierAsync(bySupplier);
        Assert.True(supplierSummary.Succeeded, supplierSummary.Message);
        var period = new DateTime(AsOf.Year, AsOf.Month, 1);
        var priceSeries = supplierSummary.Data!.Trends.Where(trend => trend.Section == PoSupplierPerformanceSection.InvoicePrices)
            .SelectMany(trend => trend.Figures).Where(figure => figure.Metric == PoSupplierPerformanceMetric.WeightedPrice).ToArray();
        Assert.Equal(2, priceSeries.Length);
        var coffee = Assert.Single(priceSeries, figure => figure.Unit == "MYR/KG · COFFEE");
        Assert.Equal(12m, coffee.Value);
        var monthPage = await service.GetDetailsAsync(bySupplier, supplierSummary.Data.EvidenceToken, visible.Key,
            PoSupplierPerformanceSection.InvoicePrices, PoSupplierPerformanceMetric.WeightedPrice, 400, 200, period, coffee.Unit);
        Assert.True(monthPage.Succeeded, monthPage.Message);
        Assert.Equal(501, monthPage.Data!.TotalCount);
        Assert.All(monthPage.Data.Rows, row => Assert.Equal("INV001", row.DocumentNo));

        var exportRequest = new PoSupplierPerformanceExportRequest(request, summary.Data.EvidenceToken,
            PoSupplierPerformanceFileType.Excel, [PoSupplierPerformanceSection.InvoicePrices]);
        var export = await service.GetExportAsync(exportRequest);
        Assert.True(export.Succeeded, export.Message);
        Assert.Equal(501, Assert.Single(export.Data!.Evidence).Rows.Count);
        Assert.True(await service.RevalidateExportAsync(exportRequest));

        var otherBuyer = CreateInquiry(factory, [], actor: 2, protection: protection);
        var otherBranch = CreateInquiry(factory, [], protection: protection, branch: "OTHER");
        var otherCompany = CreateInquiry(factory, [], protection: protection, company: "OTHER");
        foreach (var outsideScope in new[] { otherBuyer, otherBranch, otherCompany })
        {
            var rejected = await outsideScope.GetExportAsync(exportRequest);
            Assert.Equal(IvMasterErrorCode.AccessDenied, rejected.ErrorCode);
            Assert.Null(rejected.Data);
        }
        var originChanged = await service.GetExportAsync(exportRequest with
        {
            Query = request with { Origin = PoSupplierPerformanceOrigin.PurchaseOrder }
        });
        Assert.Equal(IvMasterErrorCode.AccessDenied, originChanged.ErrorCode);
        Assert.Null(originChanged.Data);

        var protector = protection.CreateProtector("ErpWeb.Purchase.SupplierPerformance.v1");
        var expired = JsonNode.Parse(protector.Unprotect(exportRequest.EvidenceToken))!.AsObject();
        expired["ExpiresAt"] = DateTimeOffset.UtcNow.AddMinutes(-1);
        foreach (var token in new[] { protector.Protect(expired.ToJsonString()), "x" + exportRequest.EvidenceToken })
        {
            var rejected = await service.GetExportAsync(exportRequest with { EvidenceToken = token });
            Assert.Equal(IvMasterErrorCode.Concurrency, rejected.ErrorCode);
            Assert.Null(rejected.Data);
        }

        denied.Add((MenuCodes.PurchaseSupplierTransaction, PermissionCodes.Print));
        var noPrint = await service.CompareItemAsync(request);
        Assert.Contains(PoSupplierPerformanceSection.InvoicePrices, noPrint.Data!.ExcelSections);
        Assert.Empty(noPrint.Data.PdfSections);
        var noPrintRequest = exportRequest with { EvidenceToken = noPrint.Data.EvidenceToken };
        Assert.True((await service.GetExportAsync(noPrintRequest)).Succeeded);
        var pdfDenied = await service.GetExportAsync(noPrintRequest with { Format = PoSupplierPerformanceFileType.Pdf });
        Assert.Equal(IvMasterErrorCode.AccessDenied, pdfDenied.ErrorCode);
        Assert.Null(pdfDenied.Data);
        denied.Clear();

        foreach (var deniedMenu in new[] { MenuCodes.PurchaseSupplierTransaction, MenuCodes.PurchasePriceAnalysis, MenuCodes.PurchasePriceHistory,
                     MenuCodes.PurchaseInvoice, MenuCodes.PurchaseCreditNote })
        {
            denied.Add((deniedMenu, PermissionCodes.Export));
            Assert.False(await service.RevalidateExportAsync(exportRequest));
            var noExport = await service.CompareItemAsync(request);
            Assert.DoesNotContain(PoSupplierPerformanceSection.InvoicePrices, noExport.Data!.ExcelSections);
            denied.Clear();
        }

        var altered = await db.PoInvoiceDetails.FirstAsync(line => line.DocNo == "INV001" && line.Line == 1);
        altered.NetAmount = 15m;
        await db.SaveChangesAsync();
        var stale = await service.GetExportAsync(exportRequest);
        Assert.Equal(IvMasterErrorCode.Concurrency, stale.ErrorCode);
        Assert.Null(stale.Data);

        denied.Add((MenuCodes.PurchaseCreditNote, PermissionCodes.ViewCost));
        Assert.False(await service.RevalidateExportAsync(exportRequest));
        var afterRevoke = await service.CompareItemAsync(request);
        Assert.True(afterRevoke.Succeeded, afterRevoke.Message);
        Assert.Empty(afterRevoke.Data!.Suppliers);
        Assert.DoesNotContain(PoSupplierPerformanceSection.InvoicePrices, afterRevoke.Data.ExcelSections);
    }

    private static PoSupplierPerformanceService CreateInquiry(
        TestDbContextFactory factory, HashSet<(string Menu, string Permission)> denied, int actor = 1,
        IProcurementApprovalGuard? approval = null, IPurchaseSourcingFeatureGuard? sourcing = null,
        IDataProtectionProvider? protection = null, string company = "DEMO", string branch = "HQ")
    {
        var access = new Mock<IAccessRightService>();
        access.Setup(service => service.RefreshPermissionsAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        access.Setup(service => service.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string menu, string permission, CancellationToken _) => !denied.Contains((menu, permission)));
        var dates = new Mock<ICurrentDateService>();
        dates.SetupGet(service => service.Today).Returns(AsOf);
        return new(factory, InventoryTenantTestHelper.CreateTenantContext(company, branch, "MAIN"), CreateUser(actor), access.Object,
            dates.Object, approval ?? DisabledProcurementApprovalGuard.Instance, sourcing ?? Mock.Of<IPurchaseSourcingFeatureGuard>(),
            Options.Create(new PoOrderOptions()), protection ?? new EphemeralDataProtectionProvider(), NullLogger<PoSupplierPerformanceService>.Instance);
    }

    private static PoInvoice Invoice(string docNo, string branch, string vendor, int count, decimal unitPrice) => new()
    {
        CompanyCode = "DEMO", BranchCode = branch, DocNo = docNo, VendorCode = vendor, VendorName = vendor, DocDate = AsOf,
        Currency = "MYR", CurrRate = 1m, Type = PoInvoiceTypes.Invoice, Status = PoInvoiceStatuses.Posted, RowVersion = [1],
        Details = Enumerable.Range(1, count).Select(line => new PoInvoiceDetail
        {
            CompanyCode = "DEMO", BranchCode = branch, DocNo = docNo, Line = (short)line, ICode = "COFFEE",
            Qty = 1m, StdQty = 1m, StdCustPsize = 1m, StdUom = "KG", SellingUom = "KG", NetAmount = unitPrice
        }).ToList()
    };

    private static PoOrder Order(string number, short release, short line, string status, decimal received = 0m) => new()
    {
        CompanyCode = "DEMO", BranchCode = "HQ", PoNo = number, PoRelNo = release, PoDate = AsOf.AddDays(-5),
        VendCode = "SUP", VendName = "Supplier", Status = status, RowVersion = [1],
        Details =
        [
            new PoOrderDetail
            {
                CompanyCode = "DEMO", BranchCode = "HQ", PoNo = number, PoRelNo = release, Line = line, ICode = "COFFEE",
                PoPurQty = 10m, PoQty = 10m, RecvQty = received, BalanceQty = 10m - received, PackSz = 1m,
                PurchaseUom = "KG", StdUom = "KG", EtaDate = AsOf.AddDays(-1)
            }
        ]
    };

    private static IvTrxBatch Receipt(string number, int batchNo) => new()
    {
        CompanyCode = "DEMO", BranchCode = "HQ", BatchNo = batchNo, TrxDtTime = AsOf.AddDays(-2),
        TrxType = IvTrxTypes.GoodsReceive, BatchStatus = IvBatchStatuses.Posted, PostedCount = 1,
        Details =
        [
            new IvTrxBatchDetail
            {
                CompanyCode = "DEMO", BranchCode = "HQ", BatchNo = batchNo, TrxType = IvTrxTypes.GoodsReceive, TrxLineNo = 1,
                ICode = "COFFEE", PoNo = number, PoRelNo = 1, PoLineNo = 1, ToPurQty = 10m, ToStdQty = 10m,
                ToPurUom = "KG", ToStdUom = "KG"
            }
        ]
    };

    [Fact]
    public async Task Existing_role_matrix_can_configure_distinct_buyer_export_and_print_rights()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        var factory = new TestDbContextFactory(options);
        await using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();

        var supplier = new Menu { MenuCode = MenuCodes.PurchaseSupplierTransaction, MenuName = "Supplier transactions", IsActive = true };
        var delivery = new Menu { MenuCode = MenuCodes.PurchaseDeliveryPerformance, MenuName = "Delivery", IsActive = true };
        var access = PermissionFor(PermissionCodes.Access, "Navigation");
        var export = PermissionFor(PermissionCodes.Export, "Action");
        var print = PermissionFor(PermissionCodes.Print, "Action");
        var buyer = new Role { CompanyCode = "DEMO", RoleCode = "BUYER", RoleName = "Buyer", IsActive = true };
        var restricted = new Role { CompanyCode = "DEMO", RoleCode = "LIMITED", RoleName = "Limited buyer", IsActive = true };
        db.AddRange(supplier, delivery, access, export, print, buyer, restricted, BuyerUser(1), BuyerUser(2));
        await db.SaveChangesAsync();
        db.AddRange(
            new UserRoleMapping { UserUid = 1, RoleId = buyer.RoleId },
            new UserRoleMapping { UserUid = 2, RoleId = restricted.RoleId });
        await db.SaveChangesAsync();

        var admin = CreateUser(3, admin: true);
        var roleAdmin = new RoleMenuPermissionAdminService(
            factory, admin, AccessFor(admin), NullLogger<RoleMenuPermissionAdminService>.Instance);
        var baseGrants = new[]
        {
            Allow(supplier, access),
            Allow(delivery, access),
            Allow(supplier, export),
            Allow(delivery, export)
        };
        var buyerResult = await roleAdmin.SaveMatrixAsync(buyer.RoleId, [.. baseGrants, Allow(supplier, print)]);
        var restrictedResult = await roleAdmin.SaveMatrixAsync(restricted.RoleId, baseGrants);
        Assert.True(buyerResult.Succeeded, buyerResult.ErrorMessage);
        Assert.True(restrictedResult.Succeeded, restrictedResult.ErrorMessage);

        var buyerAccess = AccessFor(CreateUser(1));
        var restrictedAccess = AccessFor(CreateUser(2));
        Assert.True(await buyerAccess.CanAsync(supplier.MenuCode, PermissionCodes.Export));
        Assert.True(await buyerAccess.CanAsync(supplier.MenuCode, PermissionCodes.Print));
        Assert.True(await buyerAccess.CanAsync(delivery.MenuCode, PermissionCodes.Export));
        Assert.True(await restrictedAccess.CanAsync(supplier.MenuCode, PermissionCodes.Export));
        Assert.False(await restrictedAccess.CanAsync(supplier.MenuCode, PermissionCodes.Print));

        var revocation = await roleAdmin.SaveMatrixAsync(buyer.RoleId,
        [
            new RolePermissionMatrixChange
            {
                MenuId = delivery.MenuId,
                PermissionId = export.PermissionId,
                IsAllowed = false
            }
        ]);
        Assert.True(revocation.Succeeded, revocation.ErrorMessage);
        await buyerAccess.RefreshPermissionsAsync();
        Assert.False(await buyerAccess.CanAsync(delivery.MenuCode, PermissionCodes.Export));

        AccessRightService AccessFor(ICurrentUserService actor) =>
            new(actor, factory, NullLogger<AccessRightService>.Instance);
    }

    private static RolePermissionMatrixChange Allow(Menu menu, Permission permission) =>
        new() { MenuId = menu.MenuId, PermissionId = permission.PermissionId, IsAllowed = true };

    private static Permission PermissionFor(string code, string type) =>
        new() { PermissionCode = code, PermissionName = code, PermissionType = type, IsActive = true };

    private static UserLogin BuyerUser(int uid) => new()
    {
        uid = uid,
        id = $"buyer{uid}",
        name = $"Buyer {uid}",
        password = "synthetic",
        CompanyCode = "DEMO",
        BranchCode = "HQ",
        LocationCode = "MAIN",
        active = true,
        userlevel = "BUYER"
    };

    private static ICurrentUserService CreateUser(int uid, bool admin = false)
    {
        var actor = new Mock<ICurrentUserService>();
        actor.SetupGet(x => x.IsAuthenticated).Returns(true);
        actor.SetupGet(x => x.SubjectUid).Returns(uid.ToString());
        actor.SetupGet(x => x.UserId).Returns($"u{uid}");
        actor.SetupGet(x => x.CompanyCode).Returns("DEMO");
        actor.Setup(x => x.IsInRole(AccessRightService.AdminRole)).Returns(admin);
        return actor.Object;
    }
}
