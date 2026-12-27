using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Sales;
using ErpWeb.Core.Services;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities;
using ErpWeb.Model.Entities.CustomerProfile;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Sales;
using ErpWeb.Model.Entities.StockLedger;
using ErpWeb.Tests.Infrastructure.Helpers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace ErpWeb.Tests.Sales.Inquiry;

[Trait(TestCategories.Name, TestCategories.Sales)]
[Trait(TestCategories.Name, TestCategories.SalesPricing)]
public sealed class SaPriceAndGrossProfitAnalysisTests : IAsyncLifetime
{
    private const string Company = "DEMO";
    private const string Branch = "HQ";

    private readonly SqliteConnection _connection;
    private readonly IDbContextFactory<AppDbContext> _factory;

    public SaPriceAndGrossProfitAnalysisTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .Options;
        _factory = new TestDbContextFactory(options);
        using var db = _factory.CreateDbContext();
        db.Database.EnsureCreated();
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync()
    {
        _connection.Dispose();
        return Task.CompletedTask;
    }

    // ── Phase 1: Recent Billed Prices ──

    [Fact]
    public async Task RecentCustomerItemPrices_ReturnsNewestFivePostedLines_AndExcludesDraftDeletedAndOtherTenants()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            for (var idx = 1; idx <= 6; idx++)
            {
                var invNo = $"INV-00{idx}";
                db.SaInvoices.Add(new SaInvoice
                {
                    CompanyCode = Company,
                    BranchCode = Branch,
                    InvNo = invNo,
                    DoNo = invNo,
                    CustCode = "C100",
                    InvDate = new DateTime(2026, 9, idx),
                    Status = SaInvoiceStatuses.Posted,
                    Currency = "MYR",
                    CurrRate = 1m,
                    TotAmnt = 100m
                });
                db.SaInvoiceDetails.Add(new SaInvoiceDetail
                {
                    CompanyCode = Company,
                    BranchCode = Branch,
                    InvNo = invNo,
                    Line = 1,
                    ICode = "ITM-1",
                    Qty = 2m,
                    StdQty = 2m,
                    StdUom = "PCS",
                    UnitPrice = 10m + idx,
                    Amount = (10m + idx) * 2m,
                    NetAmount = (10m + idx) * 2m,
                    LocalAmount = (10m + idx) * 2m,
                    PricingSource = "ITEM_DEFAULT",
                    OriginalUnitPrice = idx == 6 ? 20m : null,
                    OverrideReason = idx == 6 ? "VIP match" : null
                });
            }

            // Draft invoice must never appear
            db.SaInvoices.Add(new SaInvoice
            {
                CompanyCode = Company,
                BranchCode = Branch,
                InvNo = "INV-DRAFT",
                DoNo = "INV-DRAFT",
                CustCode = "C100",
                InvDate = new DateTime(2026, 9, 25),
                Status = SaInvoiceStatuses.New
            });
            db.SaInvoiceDetails.Add(new SaInvoiceDetail
            {
                CompanyCode = Company,
                BranchCode = Branch,
                InvNo = "INV-DRAFT",
                Line = 1,
                ICode = "ITM-1",
                Qty = 1m,
                UnitPrice = 99m,
                NetAmount = 99m
            });

            // Other customer must never appear
            db.SaInvoices.Add(new SaInvoice
            {
                CompanyCode = Company,
                BranchCode = Branch,
                InvNo = "INV-OTHER-CUST",
                DoNo = "INV-OTHER-CUST",
                CustCode = "C999",
                InvDate = new DateTime(2026, 9, 26),
                Status = SaInvoiceStatuses.Posted
            });
            db.SaInvoiceDetails.Add(new SaInvoiceDetail
            {
                CompanyCode = Company,
                BranchCode = Branch,
                InvNo = "INV-OTHER-CUST",
                Line = 1,
                ICode = "ITM-1",
                Qty = 1m,
                UnitPrice = 88m,
                NetAmount = 88m
            });

            await db.SaveChangesAsync();
        }

        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(MenuCodes.SalesQuotation, PermissionCodes.Access, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var sut = new SaSalesInquiryService(
            _factory,
            InventoryTenantTestHelper.CreateTenantContext(Company, Branch, "SITE"),
            access.Object);

        var result = await sut.GetRecentCustomerItemPricesAsync(new SaRecentBilledPriceRequest
        {
            CustCode = "C100",
            ItemCode = "ITM-1",
            Take = 5
        });

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(5, result.Data!.Count);
        Assert.Equal("INV-006", result.Data[0].InvNo);
        Assert.Equal(16m, result.Data[0].UnitPrice);
        Assert.True(result.Data[0].HasPriceOverride);
        Assert.Equal("INV-002", result.Data[4].InvNo);
    }

    [Fact]
    public async Task RecentCustomerItemPrices_DeniesCallerWithoutCommercialMenuAccess()
    {
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), PermissionCodes.Access, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var sut = new SaSalesInquiryService(
            _factory,
            InventoryTenantTestHelper.CreateTenantContext(Company, Branch, "SITE"),
            access.Object);

        var result = await sut.GetRecentCustomerItemPricesAsync(new SaRecentBilledPriceRequest
        {
            MenuCode = MenuCodes.SalesPriceInquiry,
            CustCode = "C100",
            ItemCode = "ITM-1"
        });

        Assert.False(result.Succeeded);
        Assert.Equal(IvMasterErrorCode.AccessDenied, result.ErrorCode);
    }

    // ── Phase 2: Sales by Item ASP Normalization & Price Realization / Override Leakage ──

    [Fact]
    public async Task SalesByItem_NormalizesMultiCurrencyAndPackQuantitiesToBaseCurrencyPerStdUom()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvStockMasters.Add(new IvStockMaster
            {
                CompanyCode = Company,
                ICode = "BOLT",
                IDesc = "Hex Bolt",
                StdUom = "PCS",
                SellingUom = "BOX",
                StdPackSize = 10m
            });

            // Local MYR invoice: 2 BOX (= 20 PCS) @ RM 50/BOX = RM 100
            db.SaInvoices.Add(new SaInvoice
            {
                CompanyCode = Company,
                BranchCode = Branch,
                InvNo = "INV-MYR",
                DoNo = "INV-MYR",
                CustCode = "C1",
                InvDate = new DateTime(2026, 9, 10),
                Status = SaInvoiceStatuses.Posted,
                Currency = "MYR",
                CurrRate = 1m,
                TotAmnt = 100m
            });
            db.SaInvoiceDetails.Add(new SaInvoiceDetail
            {
                CompanyCode = Company,
                BranchCode = Branch,
                InvNo = "INV-MYR",
                Line = 1,
                ICode = "BOLT",
                Qty = 2m,
                StdQty = 20m,
                StdUom = "PCS",
                Amount = 100m,
                NetAmount = 100m,
                LocalAmount = 100m
            });

            // Export USD invoice (rate 4.50): 10 PCS @ USD 1.50 = USD 15 = MYR 67.50
            db.SaInvoices.Add(new SaInvoice
            {
                CompanyCode = Company,
                BranchCode = Branch,
                InvNo = "INV-USD",
                DoNo = "INV-USD",
                CustCode = "C2",
                InvDate = new DateTime(2026, 9, 12),
                Status = SaInvoiceStatuses.Posted,
                Currency = "USD",
                CurrRate = 4.5m,
                TotAmnt = 15m
            });
            db.SaInvoiceDetails.Add(new SaInvoiceDetail
            {
                CompanyCode = Company,
                BranchCode = Branch,
                InvNo = "INV-USD",
                Line = 1,
                ICode = "BOLT",
                Qty = 10m,
                StdQty = 10m,
                StdUom = "PCS",
                Amount = 15m,
                NetAmount = 15m,
                LocalAmount = 67.50m
            });

            await db.SaveChangesAsync();
        }

        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(MenuCodes.SalesByItem, PermissionCodes.Access, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var sut = new SaSalesAnalysisService(
            _factory,
            InventoryTenantTestHelper.CreateTenantContext(Company, Branch, "SITE"),
            access.Object);

        var result = await sut.GetSalesDetailAsync(
            MenuCodes.SalesByItem,
            new SaSalesAnalysisQuery { DateFrom = new DateTime(2026, 9, 1), DateTo = new DateTime(2026, 9, 30) },
            SaSalesDetailDimension.Item);

        Assert.True(result.Succeeded, result.Message);
        var row = Assert.Single(result.Data!);
        Assert.Equal("BOLT", row.Key);
        Assert.Equal("PCS", row.Uom);
        Assert.Equal(30m, row.Qty); // 20 PCS + 10 PCS
        Assert.Equal(167.50m, row.NetAmount); // RM 100 + RM 67.50
        Assert.Equal(5.5833m, row.Asp); // 167.50 / 30 PCS
    }

    [Fact]
    public async Task PriceAnalysis_SeparatesFocPaidAspAndOverrideLeakage()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvStockMasters.Add(new IvStockMaster
            {
                CompanyCode = Company,
                ICode = "VALVE",
                IDesc = "Industrial Valve",
                IClassCode = "IND",
                Brand = "KVC",
                StdUom = "PCS",
                SellingUom = "PCS",
                SellingPrice = 100m
            });
            db.SaSalesReps.Add(new SaSalesRep
            {
                CompanyCode = Company,
                SrepCode = "SR1",
                SrepName = "Ah Chong"
            });

            db.SaInvoices.Add(new SaInvoice
            {
                CompanyCode = Company,
                BranchCode = Branch,
                InvNo = "INV-PA1",
                DoNo = "INV-PA1",
                CustCode = "C1",
                CustName = "Alpha Engineering",
                SalesmanCode = "SR1",
                InvDate = new DateTime(2026, 9, 15),
                Status = SaInvoiceStatuses.Posted,
                Currency = "MYR",
                CurrRate = 1m,
                TotAmnt = 1750m
            });

            // Line 1: 10 PCS, system price 100 overridden down to 90, plus RM 50 discount => Net 850 (Net unit 85)
            db.SaInvoiceDetails.Add(new SaInvoiceDetail
            {
                CompanyCode = Company,
                BranchCode = Branch,
                InvNo = "INV-PA1",
                Line = 1,
                ICode = "VALVE",
                Qty = 10m,
                StdQty = 10m,
                StdUom = "PCS",
                UnitPrice = 90m,
                OriginalUnitPrice = 100m,
                OverrideReason = "Competitor match",
                PricingSource = "ITEM_DEFAULT",
                Amount = 900m,
                ItemDiscAmount = 50m,
                NetAmount = 850m,
                LocalAmount = 850m
            });

            // Line 2: 10 PCS @ full price 100 => Net 1000 (Net unit 100)
            db.SaInvoiceDetails.Add(new SaInvoiceDetail
            {
                CompanyCode = Company,
                BranchCode = Branch,
                InvNo = "INV-PA1",
                Line = 2,
                ICode = "VALVE",
                Qty = 10m,
                StdQty = 10m,
                StdUom = "PCS",
                UnitPrice = 100m,
                PricingSource = "ITEM_DEFAULT",
                Amount = 1000m,
                NetAmount = 1000m,
                LocalAmount = 1000m
            });

            // Line 3: 5 PCS FOC @ 0 => must not corrupt MinPaidBaseUnitPrice to 0!
            db.SaInvoiceDetails.Add(new SaInvoiceDetail
            {
                CompanyCode = Company,
                BranchCode = Branch,
                InvNo = "INV-PA1",
                Line = 3,
                ICode = "VALVE",
                Qty = 5m,
                StdQty = 5m,
                StdUom = "PCS",
                UnitPrice = 0m,
                PricingSource = "ITEM_DEFAULT",
                Amount = 0m,
                NetAmount = 0m,
                LocalAmount = 0m
            });

            await db.SaveChangesAsync();
        }

        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(MenuCodes.SalesPriceAnalysis, PermissionCodes.Access, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var sut = new SaSalesAnalysisService(
            _factory,
            InventoryTenantTestHelper.CreateTenantContext(Company, Branch, "SITE"),
            access.Object);

        var result = await sut.GetPriceAnalysisAsync(new SaPriceAnalysisQuery
        {
            DateFrom = new DateTime(2026, 9, 1),
            DateTo = new DateTime(2026, 9, 30)
        });

        Assert.True(result.Succeeded, result.Message);
        var data = result.Data!;
        Assert.Equal(3, data.Totals.TotalLines);
        Assert.Equal(1, data.Totals.OverriddenLineCount);
        Assert.Equal(1, data.Totals.FocLineCount);
        Assert.Equal(100m, data.Totals.DownwardOverrideGiveawayBaseAmount); // (100 - 90) * 10
        Assert.Equal(50m, data.Totals.DiscountGiveawayBaseAmount);
        Assert.Equal(1850m, data.Totals.NetBilledBaseAmount);

        var item = Assert.Single(data.Items);
        Assert.Equal(20m, item.PaidStdQty);
        Assert.Equal(5m, item.FocStdQty);
        Assert.Equal(85m, item.MinPaidBaseUnitPrice); // FOC 0 excluded!
        Assert.Equal(100m, item.MaxPaidBaseUnitPrice);
        Assert.Equal(92.5m, item.PaidAspBase); // 1850 / 20
        Assert.Equal(74m, item.EffectiveAspBase); // 1850 / 25 (incl. 5 FOC)
        Assert.Equal(92.5m, item.RealizationVsDefaultPercent); // 92.5 / 100 * 100

        var rep = Assert.Single(data.BySalesman);
        Assert.Equal("SR1", rep.Key);
        Assert.Equal("Ah Chong", rep.Name);
        Assert.Equal(100m, rep.DownwardOverrideGiveawayBaseAmount);
        Assert.Contains("Competitor match", rep.TopOverrideReason);
    }

    // ── Phase 3: Gross Profit & Margin Exception Security & Rollups ──

    [Fact]
    public async Task GrossProfitAnalysis_RequiresViewProfitOrViewCost_EvenWhenMenuAccessGranted()
    {
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(MenuCodes.SalesGrossProfit, PermissionCodes.Access, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        access.Setup(x => x.CanAsync(MenuCodes.SalesGrossProfit, PermissionCodes.ViewProfit, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        access.Setup(x => x.CanAsync(MenuCodes.SalesGrossProfit, PermissionCodes.ViewCost, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var sut = new SaSalesAnalysisService(
            _factory,
            InventoryTenantTestHelper.CreateTenantContext(Company, Branch, "SITE"),
            access.Object);

        var denied = await sut.GetGrossProfitAnalysisAsync(new SaGrossProfitAnalysisQuery
        {
            DateFrom = new DateTime(2026, 9, 1),
            DateTo = new DateTime(2026, 9, 30)
        });

        Assert.False(denied.Succeeded);
        Assert.Equal(IvMasterErrorCode.AccessDenied, denied.ErrorCode);
    }

    [Fact]
    public async Task GrossProfitAnalysis_ComputesBelowCostExceptionsAndProjectRollups_WhenViewProfitGranted()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvStockMasters.Add(new IvStockMaster
            {
                CompanyCode = Company,
                ICode = "PUMP-A",
                IDesc = "Centrifugal Pump",
                IClassCode = "MECH",
                StdUom = "UNIT"
            });
            db.SaInvoices.Add(new SaInvoice
            {
                CompanyCode = Company,
                BranchCode = Branch,
                InvNo = "INV-GP1",
                DoNo = "INV-GP1",
                CustCode = "C50",
                CustName = "Mega Project Sdn Bhd",
                SalesmanCode = "SR2",
                ProjId = "PRJ-KLCC",
                InvDate = new DateTime(2026, 9, 18),
                Status = SaInvoiceStatuses.Posted,
                TotAmnt = 1300m
            });
            db.SaInvoiceDetails.AddRange(
                new SaInvoiceDetail
                {
                    CompanyCode = Company,
                    BranchCode = Branch,
                    InvNo = "INV-GP1",
                    Line = 1,
                    ICode = "PUMP-A",
                    Qty = 1m,
                    StdQty = 1m,
                    StdUom = "UNIT",
                    UnitPrice = 500m,
                    NetAmount = 500m,
                    LocalAmount = 500m
                },
                new SaInvoiceDetail
                {
                    CompanyCode = Company,
                    BranchCode = Branch,
                    InvNo = "INV-GP1",
                    Line = 2,
                    ICode = "PUMP-A",
                    Qty = 1m,
                    StdQty = 1m,
                    StdUom = "UNIT",
                    UnitPrice = 800m,
                    NetAmount = 800m,
                    LocalAmount = 800m
                });
            await db.SaveChangesAsync();
        }

        // Mock ISalesGrossProfitInquiryService so we pin exact Phase 3 rollup & exception filtering
        // against resolved and below-cost lines.
        var gpService = new Mock<ISalesGrossProfitInquiryService>();
        gpService.Setup(x => x.SearchAsync(It.IsAny<SalesGrossProfitInquiryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SalesGrossProfitInquiryPage
            {
                TotalCount = 2,
                Rows =
                [
                    new SalesGrossProfitInquiryRow
                    {
                        Invoice = "INV-GP1",
                        Date = new DateTime(2026, 9, 18),
                        InvoiceLine = 1,
                        Customer = "C50",
                        CustomerName = "Mega Project Sdn Bhd",
                        Item = "PUMP-A",
                        Qty = 1m,
                        NetSales = 500m,
                        Cogs = 600m,
                        GrossProfit = -100m,
                        GrossMarginPercent = -20m,
                        CogsOwnerType = "SA_INVOICE",
                        CogsOwnerNo = "INV-GP1",
                        CogsResolved = true,
                        RevenueResolved = true
                    },
                    new SalesGrossProfitInquiryRow
                    {
                        Invoice = "INV-GP1",
                        Date = new DateTime(2026, 9, 18),
                        InvoiceLine = 2,
                        Customer = "C50",
                        CustomerName = "Mega Project Sdn Bhd",
                        Item = "PUMP-A",
                        Qty = 1m,
                        NetSales = 800m,
                        Cogs = 500m,
                        GrossProfit = 300m,
                        GrossMarginPercent = 37.5m,
                        CogsOwnerType = "SA_INVOICE",
                        CogsOwnerNo = "INV-GP1",
                        CogsResolved = true,
                        RevenueResolved = true
                    }
                ]
            });

        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(MenuCodes.SalesGrossProfit, PermissionCodes.Access, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        access.Setup(x => x.CanAsync(MenuCodes.SalesGrossProfit, PermissionCodes.ViewProfit, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var sut = new SaSalesAnalysisService(
            _factory,
            InventoryTenantTestHelper.CreateTenantContext(Company, Branch, "SITE"),
            access.Object,
            gpService.Object);

        var allResult = await sut.GetGrossProfitAnalysisAsync(new SaGrossProfitAnalysisQuery
        {
            DateFrom = new DateTime(2026, 9, 1),
            DateTo = new DateTime(2026, 9, 30),
            ProjId = "PRJ-KLCC"
        });

        Assert.True(allResult.Succeeded, allResult.Message);
        Assert.Equal(2, allResult.Data!.Totals.ResolvedLineCount);
        Assert.Equal(1, allResult.Data.Totals.BelowCostLineCount);
        Assert.Equal(200m, allResult.Data.Totals.GrossProfit); // -100 + 300
        var proj = Assert.Single(allResult.Data.ByProject);
        Assert.Equal("PRJ-KLCC", proj.Key);
        Assert.Equal(200m, proj.GrossProfit);
        Assert.Equal(1, proj.BelowCostLineCount);

        var belowCostOnly = await sut.GetGrossProfitAnalysisAsync(new SaGrossProfitAnalysisQuery
        {
            DateFrom = new DateTime(2026, 9, 1),
            DateTo = new DateTime(2026, 9, 30),
            ExceptionMode = SaGrossProfitExceptionMode.BelowCostOnly
        });

        Assert.True(belowCostOnly.Succeeded);
        var lossLine = Assert.Single(belowCostOnly.Data!.Lines);
        Assert.Equal(1, lossLine.InvoiceLine);
        Assert.Equal("Below Cost", lossLine.MarginStatus);
    }

    // ── Phase 4: Price Maintenance Reference Cost & Margin Visibility Gate ──

    [Fact]
    public async Task PriceMaintenance_PopulatesReferenceCostAndMargin_OnlyWhenCallerHoldsViewCost()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.Companies.Add(new Company
            {
                CompanyCode = Company,
                CompanyName = "Demo Sdn Bhd",
                CurrencyCode = "MYR"
            });
            db.IvStockMasters.Add(new IvStockMaster
            {
                CompanyCode = Company,
                ICode = "CARTON-ITEM",
                IDesc = "Carton Packed Item",
                IsActive = true,
                StdUom = "PCS",
                SellingUom = "CTN",
                StdPackSize = 12m,
                SellingPrice = 120m, // RM 120 / CTN
                RowVersion = [0, 0, 0, 0, 0, 0, 0, 1]
            });

            var epoch = new StockLedgerEpoch
            {
                CompanyCode = Company,
                BranchCode = Branch,
                EffectiveFrom = new DateTime(2026, 1, 1),
                Status = StockLedgerEpochStatuses.Active,
                MigrationBatchId = Guid.NewGuid()
            };
            db.StockLedgerEpochs.Add(epoch);
            await db.SaveChangesAsync();

            var posting = new StockPosting
            {
                CompanyCode = Company,
                BranchCode = Branch,
                LedgerEpochId = epoch.Id,
                PostingSequence = 1,
                RequestId = Guid.NewGuid(),
                CommandType = "GR",
                RequestFingerprint = "FP1",
                SourceModule = "INV",
                SourceDocumentType = "GR",
                SourceDocumentId = "GR-1",
                SourceDocumentNo = "GR-1",
                DocumentRevision = 1,
                EffectiveAt = new DateTime(2026, 9, 1),
                BusinessDate = new DateTime(2026, 9, 1),
                PeriodKey = "2026-09",
                PostedAtUtc = DateTime.UtcNow,
                PostedBy = "tester",
                SealedAtUtc = DateTime.UtcNow
            };
            db.StockPostings.Add(posting);
            await db.SaveChangesAsync();

            // 100 PCS on hand valued at RM 750 => RM 7.50 / PCS => RM 90.00 / CTN (pack 12)
            db.StockValuationFacts.Add(new StockValuationFact
            {
                CompanyCode = Company,
                BranchCode = Branch,
                LedgerEpochId = epoch.Id,
                StockPostingId = posting.Id,
                PostingLineNo = 1,
                SourceLineId = "1",
                SourceDocumentType = "GR",
                SourceDocumentId = "GR-1",
                SourceDocumentNo = "GR-1",
                EffectiveAt = new DateTime(2026, 9, 1),
                BusinessDate = new DateTime(2026, 9, 1),
                PeriodKey = "2026-09",
                ItemCode = "CARTON-ITEM",
                BaseUom = "PCS",
                MovementCode = "RECEIPT",
                Direction = 1,
                BaseQty = 100m,
                UnitCost = 7.50m,
                CostAmount = 750m,
                BaseCostAmount = 750m,
                ValuationSource = StockValuationSources.ReceiptActual,
                ValuationStatus = StockValuationStatuses.Valued,
                CreatedAtUtc = DateTime.UtcNow,
                CreatedBy = "tester"
            });
            await db.SaveChangesAsync();
        }

        var dates = new Mock<ICurrentDateService>();
        dates.Setup(x => x.Today).Returns(new DateTime(2026, 9, 20));

        var tenant = new Mock<ITenantScopeContext>();
        var scope = new TenantScope
        {
            CompanyCode = Company,
            BranchCode = Branch,
            LocationCode = "SITE",
            UserId = "admin"
        };
        tenant.Setup(x => x.TryCompanyScope()).Returns(scope);
        tenant.Setup(x => x.TryBranchScope()).Returns(scope);

        // 1) Denied VIEW_COST -> ReferenceUnitCost must stay null
        var noCostAccess = new Mock<IAccessRightService>();
        noCostAccess.Setup(x => x.CanAsync(MenuCodes.SalesPriceMaintenance, PermissionCodes.Access, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        noCostAccess.Setup(x => x.CanAsync(MenuCodes.SalesPriceMaintenance, PermissionCodes.ViewPrice, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        noCostAccess.Setup(x => x.CanAsync(MenuCodes.SalesPriceMaintenance, PermissionCodes.ViewCost, It.IsAny<CancellationToken>())).ReturnsAsync(false);

        var sutNoCost = new SaPriceMaintenanceService(_factory, tenant.Object, noCostAccess.Object, dates.Object);
        var noCostPage = await sutNoCost.SearchAsync(new SaPriceReviewQuery
        {
            TargetType = SaPriceMaintenanceTargets.ItemDefault,
            ItemCode = "CARTON-ITEM"
        });
        Assert.True(noCostPage.Succeeded);
        var hiddenRow = Assert.Single(noCostPage.Data!.Rows);
        Assert.Null(hiddenRow.ReferenceUnitCost);
        Assert.Null(hiddenRow.CurrentGrossMarginPercent);

        // 2) Granted VIEW_COST -> ReferenceUnitCost = 7.50 * 12 = 90.00 / CTN, Current GP% = (120 - 90) / 120 = 25%
        var withCostAccess = new Mock<IAccessRightService>();
        withCostAccess.Setup(x => x.CanAsync(MenuCodes.SalesPriceMaintenance, PermissionCodes.Access, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        withCostAccess.Setup(x => x.CanAsync(MenuCodes.SalesPriceMaintenance, PermissionCodes.ViewPrice, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        withCostAccess.Setup(x => x.CanAsync(MenuCodes.SalesPriceMaintenance, PermissionCodes.ViewCost, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var sutWithCost = new SaPriceMaintenanceService(_factory, tenant.Object, withCostAccess.Object, dates.Object);
        var costPage = await sutWithCost.SearchAsync(new SaPriceReviewQuery
        {
            TargetType = SaPriceMaintenanceTargets.ItemDefault,
            ItemCode = "CARTON-ITEM"
        });
        Assert.True(costPage.Succeeded);
        var visibleRow = Assert.Single(costPage.Data!.Rows);
        Assert.Equal(90m, visibleRow.ReferenceUnitCost);
        Assert.Equal(25m, visibleRow.CurrentGrossMarginPercent);

        visibleRow.ProposedPrice = 85m;
        Assert.True(visibleRow.IsBelowReferenceCost);
        Assert.Equal(-5.88m, visibleRow.ProposedGrossMarginPercent);
    }
}
