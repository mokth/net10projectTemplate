using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Purchase;
using ErpWeb.Core.Services;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Planning;
using ErpWeb.Model.Entities.Purchase;
using ErpWeb.Model.Entities.Sales;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace ErpWeb.Tests.Procurement.Inquiry;

[Trait(TestCategories.Name, TestCategories.Purchase)]
[Trait(TestCategories.Name, TestCategories.PurchaseOrder)]
public sealed class PoPriceIntelligenceTests : IAsyncLifetime
{
    private const string Company = "DEMO";
    private const string Branch = "HQ";
    private static readonly DateTime FixedToday = new(2026, 12, 26);

    private readonly SqliteConnection _connection;
    private readonly IDbContextFactory<AppDbContext> _factory;

    public PoPriceIntelligenceTests()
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

    [Fact]
    public void NormalizationCalc_FailsClosed_On_MissingUomConversion_And_ZeroFx()
    {
        // Different UOMs with no StdQty and no PackSize -> fail closed (null), never guess 1:1
        Assert.Null(PoPriceNormalizationCalc.ResolveEffectiveStdQty(
            qty: 5m, stdQty: 0m, packSize: 0m, purchaseUom: "CTN", stdUom: "EA"));

        // PackSize provided -> computes base quantity
        var stdQty = PoPriceNormalizationCalc.ResolveEffectiveStdQty(
            qty: 5m, stdQty: 0m, packSize: 12m, purchaseUom: "CTN", stdUom: "EA");
        Assert.Equal(60m, stdQty);

        // Zero or negative FX rate -> fail closed (null)
        Assert.Null(PoPriceNormalizationCalc.ComputeLocalUnitPrice(120m, 0m, 60m));
        Assert.Null(PoPriceNormalizationCalc.ComputeLocalUnitPrice(120m, -4.45m, 60m));

        // Valid USD -> MYR normalized per EA: (USD 120 * 4.50) / 60 EA = MYR 9.00 / EA
        Assert.Equal(9m, PoPriceNormalizationCalc.ComputeLocalUnitPrice(120m, 4.50m, 60m));
    }

    [Fact]
    public async Task BenchmarkService_DeniesCost_When_ViewCostPermissionMissing()
    {
        await SeedAsync(db =>
        {
            db.PoVendorByItems.Add(new PoVendorByItem
            {
                CompanyCode = Company,
                Vendor = "SUP1",
                ICode = "ITM1",
                Currency = "MYR",
                UnitPrice = 12.50m,
                PurUom = "EA",
                PackSize = 1m,
                RowVersion = [1]
            });
        });

        var sut = CreateBenchmarkSut(canViewCost: false);
        var single = await sut.GetItemBenchmarkAsync(MenuCodes.PurchaseOrder, new PoPriceBenchmarkRequest
        {
            ItemCode = "ITM1",
            VendorCode = "SUP1",
            Currency = "MYR"
        });
        Assert.True(single.CostHidden);
        Assert.Null(single.AgreedVendorPrice);
        Assert.Null(single.LastPaidSameVendor);

        var batch = await sut.EvaluatePoLinesAsync(
            MenuCodes.PurchaseOrder,
            "SUP1",
            "MYR",
            [new PoLinePriceCheckInput { LineNo = 1, ItemCode = "ITM1", PurchaseQty = 10m, StdQty = 10m, NetAmount = 150m }]);
        Assert.True(batch.CostHidden);
        Assert.Empty(batch.Lines);
    }

    [Fact]
    public async Task BenchmarkService_ResolvesBranchAgreedPrice_NetsCreditNote_And_ComputesBatchVariance()
    {
        await SeedAsync(db =>
        {
            // Company-wide agreed price = 15.00, Branch HQ agreed price = 14.00 with 5% price tolerance
            db.PoVendorByItems.AddRange(
                new PoVendorByItem
                {
                    CompanyCode = Company,
                    BranchCode = null,
                    Vendor = "SUP1",
                    ICode = "ITM1",
                    Currency = "MYR",
                    UnitPrice = 15m,
                    PurUom = "EA",
                    PackSize = 1m,
                    PriceTolerance = 10m,
                    Status = "ACTIVE",
                    RowVersion = [1]
                },
                new PoVendorByItem
                {
                    CompanyCode = Company,
                    BranchCode = Branch,
                    Vendor = "SUP1",
                    ICode = "ITM1",
                    Currency = "MYR",
                    UnitPrice = 14m,
                    PurUom = "EA",
                    PackSize = 1m,
                    PriceTolerance = 5m,
                    LeadTime = 7,
                    Status = "ACTIVE",
                    RowVersion = [2]
                });

            // SUP1 posted invoice: 10 EA @ gross net 150 (15/EA), with linked CN of 20 -> effective 130 (13.00/EA)
            db.PoInvoices.Add(Inv("PI-100", "2026-11-10", "SUP1", "MYR", 1m, 150m));
            db.PoInvoiceDetails.Add(InvLine("PI-100", 1, "ITM1", qty: 10m, stdQty: 10m, stdUom: "EA", net: 150m));

            var cn = Inv("CN-100", "2026-11-15", "SUP1", "MYR", 1m, 20m, type: PoInvoiceTypes.CreditNote);
            cn.InvNo = "PI-100";
            db.PoInvoices.Add(cn);
            var cnLine = InvLine("CN-100", 1, "ITM1", qty: 1m, stdQty: 1m, stdUom: "EA", net: 20m);
            cnLine.ReferencedInvoiceLineNo = 1;
            db.PoInvoiceDetails.Add(cnLine);

            // Cheaper overseas supplier SUP2 in USD: 100 EA for USD 280 @ 4.40 = MYR 1,232 -> MYR 12.32/EA
            db.PoInvoices.Add(Inv("PI-200", "2026-10-05", "SUP2", "USD", 4.40m, 280m));
            db.PoInvoiceDetails.Add(InvLine("PI-200", 1, "ITM1", qty: 10m, stdQty: 100m, stdUom: "EA", sellingUom: "CTN", packSize: 10m, net: 280m));
        });

        var sut = CreateBenchmarkSut(canViewCost: true);
        var bench = await sut.GetItemBenchmarkAsync(MenuCodes.PurchaseOrder, new PoPriceBenchmarkRequest
        {
            ItemCode = "ITM1",
            VendorCode = "SUP1",
            Currency = "MYR",
            PurchaseUom = "EA",
            StdUom = "EA"
        });

        Assert.False(bench.CostHidden);
        Assert.Equal(14m, bench.AgreedVendorPrice!.UnitPrice);
        Assert.Equal(5m, bench.AgreedVendorPrice.PriceTolerancePct);
        Assert.True(bench.LastPaidSameVendor!.HasCreditNoteAdjustment);
        Assert.Equal(13m, bench.LastPaidSameVendor.NetStdUnitPrice);
        Assert.Equal("SUP2", bench.LowestPaidAnyVendor12M!.VendorCode);
        Assert.Equal(12.32m, bench.LowestPaidAnyVendor12M.LocalNetStdUnitPrice);

        // Candidate PO: 20 EA @ RM 14.30/EA (Net = 286) vs LastPaidSameVendor RM 13.00/EA -> +10.00% (> 5% tolerance, +RM 26 impact)
        var eval = await sut.EvaluatePoLinesAsync(
            MenuCodes.PurchaseOrder,
            "SUP1",
            "MYR",
            [
                new PoLinePriceCheckInput
                {
                    LineNo = 1,
                    ItemCode = "ITM1",
                    PurchaseQty = 20m,
                    PurchaseUom = "EA",
                    PackSize = 1m,
                    StdQty = 20m,
                    StdUom = "EA",
                    UnitPrice = 14.30m,
                    NetAmount = 286m
                },
                new PoLinePriceCheckInput
                {
                    LineNo = 2,
                    ItemCode = "BRAND-NEW",
                    PurchaseQty = 5m,
                    PurchaseUom = "EA",
                    PackSize = 1m,
                    StdQty = 5m,
                    StdUom = "EA",
                    UnitPrice = 50m,
                    NetAmount = 250m
                }
            ]);

        Assert.Equal(2, eval.EvaluatedLineCount);
        Assert.Equal(1, eval.AboveReferenceCount);
        Assert.Equal(1, eval.ExceedsToleranceCount);
        Assert.Equal(1, eval.FirstBuyCount);
        Assert.Equal(26m, eval.EstimatedExtraSpendDocCurrency);
    }

    [Fact]
    public async Task PriceAnalysis_CreepWatchlist_RanksByMyrSpendImpact_And_SupplierMatrixMarksLowest()
    {
        await SeedAsync(db =>
        {
            // Prior baseline (Oct 2026): ITM-CARTON bought 1,000 EA @ RM 1.00 = RM 1,000; ITM-PART bought 2 EA @ RM 50 = RM 100
            db.PoInvoices.Add(Inv("PI-OCT1", "2026-10-15", "SUP-A", "MYR", 1m, 1100m));
            db.PoInvoiceDetails.Add(InvLine("PI-OCT1", 1, "ITM-CARTON", qty: 1000m, stdQty: 1000m, stdUom: "EA", net: 1000m));
            db.PoInvoiceDetails.Add(InvLine("PI-OCT1", 2, "ITM-PART", qty: 2m, stdQty: 2m, stdUom: "EA", net: 100m));

            // Current period (Dec 2026):
            // ITM-CARTON rose +20% to RM 1.20 across 5,000 EA -> +RM 1,000.00 spend impact (Top #1)
            // ITM-PART rose +50% to RM 75.00 across 2 EA -> +RM 50.00 spend impact (#2)
            db.PoInvoices.Add(Inv("PI-DEC1", "2026-12-05", "SUP-A", "MYR", 1m, 6150m));
            db.PoInvoiceDetails.Add(InvLine("PI-DEC1", 1, "ITM-CARTON", qty: 5000m, stdQty: 5000m, stdUom: "EA", net: 6000m));
            db.PoInvoiceDetails.Add(InvLine("PI-DEC1", 2, "ITM-PART", qty: 2m, stdQty: 2m, stdUom: "EA", net: 150m));

            // Second supplier SUP-B supplied ITM-CARTON cheaper at RM 1.10
            db.PoInvoices.Add(Inv("PI-DEC2", "2026-12-12", "SUP-B", "MYR", 1m, 1100m));
            db.PoInvoiceDetails.Add(InvLine("PI-DEC2", 1, "ITM-CARTON", qty: 1000m, stdQty: 1000m, stdUom: "EA", net: 1100m));
        });

        var deniedSut = CreateInquirySut(canAccess: true, canViewCost: false);
        var denied = await deniedSut.GetPriceCreepWatchlistAsync(MenuCodes.PurchasePriceAnalysis, new PoInquiryQuery
        {
            DateFrom = new DateTime(2026, 12, 1),
            DateTo = new DateTime(2026, 12, 31),
            BaselineMonths = 3
        });
        Assert.False(denied.Succeeded);
        Assert.Equal(IvMasterErrorCode.AccessDenied, denied.ErrorCode);

        var sut = CreateInquirySut(canAccess: true, canViewCost: true);
        var query = new PoInquiryQuery
        {
            DateFrom = new DateTime(2026, 12, 1),
            DateTo = new DateTime(2026, 12, 31),
            BaselineMonths = 3,
            WorkbenchPreset = PoInquiryWorkbenchPresets.IncreasesOnly
        };

        var creep = await sut.GetPriceCreepWatchlistAsync(MenuCodes.PurchasePriceAnalysis, query);
        Assert.True(creep.Succeeded, creep.Message);
        Assert.Equal(2, creep.Data!.TotalCount);
        // Ranked by MYR Spend Impact descending, NOT raw percentage!
        Assert.Equal("ITM-CARTON", creep.Data.Rows[0].ICode);
        Assert.Equal(1100m, creep.Data.Rows[0].EstimatedSpendImpactMyr); // (1.183333 - 1.00) * 6000 = 1100.00
        Assert.Equal("ITM-PART", creep.Data.Rows[1].ICode);
        Assert.Equal(50m, creep.Data.Rows[1].EstimatedSpendImpactMyr);

        var matrix = await sut.GetSupplierPriceBenchmarkAsync(MenuCodes.PurchasePriceAnalysis, new PoInquiryQuery
        {
            DateFrom = new DateTime(2026, 1, 1),
            DateTo = new DateTime(2026, 12, 31),
            ItemCode = "ITM-CARTON"
        });
        Assert.True(matrix.Succeeded, matrix.Message);
        Assert.Equal(2, matrix.Data!.TotalCount);
        Assert.Equal("SUP-B", matrix.Data.Rows[0].VendorCode);
        Assert.True(matrix.Data.Rows[0].IsLowestAvgInItem);
        Assert.False(matrix.Data.Rows[1].IsLowestAvgInItem);
    }

    [Fact]
    public async Task VendorByItemMaster_EnforcesDuplicateAndViewCostRedaction()
    {
        var writer = CreateMasterSut(canViewCost: true);
        var created = await writer.SaveVendorByItemAsync(new PoVendorByItemEditVm
        {
            Vendor = "SUP-1",
            ICode = "STEEL-01",
            IDesc = "Mild Steel Plate",
            Currency = "MYR",
            UnitPrice = 48.50m,
            PurUom = "SHT",
            PackSize = 1m,
            PriceTolerance = 5m,
            Status = "ACTIVE"
        }, isNew: true);
        Assert.True(created.Succeeded, created.Message);

        var dup = await writer.SaveVendorByItemAsync(new PoVendorByItemEditVm
        {
            Vendor = "SUP-1",
            ICode = "STEEL-01",
            PurUom = "SHT",
            PackSize = 1m
        }, isNew: true);
        Assert.False(dup.Succeeded);
        Assert.Equal(IvMasterErrorCode.DuplicateKey, dup.ErrorCode);

        // User without VIEW_COST sees the supplier-item relationship and UOM/lead-time, but UnitPrice is redacted
        var noCostReader = CreateMasterSut(canViewCost: false);
        var page = await noCostReader.SearchVendorByItemsAsync(new PoVendorByItemQuery { SearchText = "STEEL" });
        Assert.True(page.Succeeded);
        var row = Assert.Single(page.Data!.Rows);
        Assert.True(row.CostHidden);
        Assert.Null(row.UnitPrice);
    }

    [Fact]
    public async Task CostInquiryAuthorized_RequiresBothAccessAndViewCost()
    {
        var accessNoCost = new Mock<IAccessRightService>();
        accessNoCost.Setup(x => x.CanAsync(MenuCodes.PurchaseCostVariance, PermissionCodes.Access, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        accessNoCost.Setup(x => x.CanAsync(MenuCodes.PurchaseCostVariance, PermissionCodes.ViewCost, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var deniedSvc = new PurchaseCostInquiryService(
            _factory,
            InventoryTenantTestHelper.CreateTenantContext(Company, Branch, "SITE"),
            accessNoCost.Object);

        var denied = await deniedSvc.SearchAuthorizedAsync(MenuCodes.PurchaseCostVariance, new PurchaseCostInquiryQuery());
        Assert.False(denied.Succeeded);
        Assert.Equal(IvMasterErrorCode.AccessDenied, denied.ErrorCode);

        var accessWithCost = new Mock<IAccessRightService>();
        accessWithCost.Setup(x => x.CanAsync(MenuCodes.PurchaseCostVariance, PermissionCodes.Access, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        accessWithCost.Setup(x => x.CanAsync(MenuCodes.PurchaseCostVariance, PermissionCodes.ViewCost, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var allowedSvc = new PurchaseCostInquiryService(
            _factory,
            InventoryTenantTestHelper.CreateTenantContext(Company, Branch, "SITE"),
            accessWithCost.Object);

        var ok = await allowedSvc.SearchAuthorizedAsync(MenuCodes.PurchaseCostVariance, new PurchaseCostInquiryQuery());
        Assert.True(ok.Succeeded, ok.Message);
    }

    [Fact]
    public async Task ContractToleranceBreach_DetectsOverrun_And_EscalatesNoApprovalBandOnSubmit()
    {
        await SeedAsync(db =>
        {
            db.PoVendorByItems.Add(new PoVendorByItem
            {
                CompanyCode = Company,
                BranchCode = Branch,
                Vendor = "SUP1",
                ICode = "ITM1",
                Currency = "MYR",
                UnitPrice = 10m,
                PurUom = "EA",
                PackSize = 1m,
                PriceTolerance = 5m,
                Status = "ACTIVE",
                RowVersion = [1]
            });

            // Active manager user for approval escalation
            db.UserLogins.Add(new UserLogin
            {
                id = "MGR1",
                name = "Manager One",
                password = "x",
                CompanyCode = Company,
                BranchCode = Branch,
                LocationCode = "SITE",
                active = true
            });

            // Policy: < MYR 5,000 is NotRequired; >= MYR 5,000 requires MGR1 approval.
            var policy = new ProcurementApprovalPolicy
            {
                CompanyCode = Company,
                DocType = ProcurementApprovalDocTypes.Po,
                Version = 1,
                Enabled = true,
                IsPublished = true,
                LegacyDraftMode = ProcurementApprovalLegacyModes.RequireGoingForward,
                EffectiveAtUtc = FixedToday.AddDays(-10),
                CreatedDate = FixedToday.AddDays(-10),
                CreatedBy = "ADMIN",
                RowVersion = [1]
            };
            policy.Bands.Add(new ProcurementApprovalBand
            {
                Currency = "MYR",
                MinInclusive = 0m,
                MaxExclusive = 5000m,
                NotRequired = true,
                Sequence = 0
            });
            var highBand = new ProcurementApprovalBand
            {
                Currency = "MYR",
                MinInclusive = 5000m,
                MaxExclusive = null,
                NotRequired = false,
                Sequence = 1
            };
            var lvl = new ProcurementApprovalLevel { Sequence = 1, MatchMode = ProcurementApprovalMatchModes.Any };
            lvl.Assignees.Add(new ProcurementApprovalLevelAssignee { Kind = ProcurementApprovalAssigneeKinds.User, RefCode = "MGR1" });
            highBand.Levels.Add(lvl);
            policy.Bands.Add(highBand);
            db.ProcurementApprovalPolicies.Add(policy);

            // Low-value PO (Total MYR 120 < 5,000) BUT unit price RM 12 > RM 10 + 5% tolerance!
            var po = new PoOrder
            {
                CompanyCode = Company,
                BranchCode = Branch,
                PoNo = "PO-ESC-1",
                PoRelNo = 1,
                PoDate = FixedToday,
                Status = PoOrderStatuses.New,
                VendCode = "SUP1",
                VendName = "Supplier One",
                CurCode = "MYR",
                CreatedBy = "BUYER1",
                CreatedDate = FixedToday,
                RowVersion = [1]
            };
            po.Details.Add(new PoOrderDetail
            {
                CompanyCode = Company,
                BranchCode = Branch,
                PoNo = "PO-ESC-1",
                PoRelNo = 1,
                Line = 1,
                ICode = "ITM1",
                IDesc = "Item One",
                PoPurQty = 10m,
                PoQty = 10m,
                PackSz = 1m,
                PurchaseUom = "EA",
                StdUom = "EA",
                PoUnitPrice = 12m,
                Amount = 120m,
                NetAmount = 120m,
                CurCode = "MYR",
                PriceOverrideReason = "Urgent spot buy"
            });
            db.PoOrders.Add(po);
        });

        // Verify fingerprint incorporates PriceOverrideReason
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var poEntity = await db.PoOrders.Include(x => x.Details).FirstAsync(x => x.PoNo == "PO-ESC-1");
            var fp1 = ProcurementApprovalFingerprint.ForPo(poEntity);
            poEntity.Details.First().PriceOverrideReason = "Different reason";
            var fp2 = ProcurementApprovalFingerprint.ForPo(poEntity);
            Assert.NotEqual(fp1, fp2);
        }

        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(MenuCodes.PurchaseOrder, PermissionCodes.Submit, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var approvalSvc = new ProcurementApprovalService(
            _factory,
            InventoryTenantTestHelper.CreateTenantContext(Company, Branch, "SITE", userId: "BUYER1"),
            access.Object);

        var submitted = await approvalSvc.SubmitAsync(new ProcurementApprovalSubmitRequest
        {
            DocType = ProcurementApprovalDocTypes.Po,
            DocNo = "PO-ESC-1",
            DocRev = 1
        });

        Assert.True(submitted.Succeeded, submitted.ErrorMessage);
        // Escalated from NotRequired band to Pending approval because of price tolerance breach!
        Assert.Equal(ProcurementApprovalStatuses.Pending, submitted.Instance!.Status);
        Assert.Contains("MGR1", submitted.Instance.CurrentAssignees);
    }

    [Fact]
    public async Task MarginErosionWatchlist_DetectsTradingLoss_And_RollsUpBomMaterialImpact()
    {
        await SeedAsync(db =>
        {
            db.IvStockMasters.AddRange(
                new IvStockMaster
                {
                    CompanyCode = Company,
                    ICode = "SKU-LOSS",
                    IDesc = "Resale Valve",
                    StdUom = "EA",
                    SellingPrice = 100m,
                    IsActive = true,
                    RowVersion = [1]
                },
                new IvStockMaster
                {
                    CompanyCode = Company,
                    ICode = "RM-RESIN",
                    IDesc = "ABS Resin",
                    StdUom = "KG",
                    PurchasePrice = 10m,
                    IsActive = true,
                    RowVersion = [1]
                },
                new IvStockMaster
                {
                    CompanyCode = Company,
                    ICode = "FG-BOX",
                    IDesc = "Moulded Enclosure",
                    StdUom = "EA",
                    SellingPrice = 40m,
                    IsActive = true,
                    RowVersion = [1]
                });

            // Prior baseline invoices (Aug 2026)
            db.PoInvoices.Add(Inv("PI-AUG", "2026-08-10", "SUP1", "MYR", 1m, 880m));
            db.PoInvoiceDetails.Add(InvLine("PI-AUG", 1, "SKU-LOSS", qty: 10m, stdQty: 10m, stdUom: "EA", net: 800m)); // RM 80/EA (20% margin)
            db.PoInvoiceDetails.Add(InvLine("PI-AUG", 2, "RM-RESIN", qty: 10m, stdQty: 10m, stdUom: "KG", net: 80m));  // RM 8/KG

            // Latest invoices (Dec 2026): SKU-LOSS jumped to RM 105 (negative margin vs RM 100 sell!), RM-RESIN jumped to RM 15/KG
            db.PoInvoices.Add(Inv("PI-DEC", "2026-12-10", "SUP1", "MYR", 1m, 1200m));
            db.PoInvoiceDetails.Add(InvLine("PI-DEC", 1, "SKU-LOSS", qty: 10m, stdQty: 10m, stdUom: "EA", net: 1050m)); // RM 105/EA
            db.PoInvoiceDetails.Add(InvLine("PI-DEC", 2, "RM-RESIN", qty: 10m, stdQty: 10m, stdUom: "KG", net: 150m));  // RM 15/KG

            // Active BOM for FG-BOX: requires 2 KG of RM-RESIN + 10% scrap = 2.2 KG per 1 EA FG
            var bom = new PrBomHdr
            {
                CompanyCode = Company,
                ProdCode = "FG-BOX",
                DefinitionCode = "STANDARD",
                Version = 1,
                Status = PrBomStatuses.Active,
                IsDefaultDefinition = true,
                BaseQty = 1m,
                BaseUom = "EA",
                RowVersion = [1]
            };
            bom.Lines.Add(new PrDefBOM
            {
                CompanyCode = Company,
                ProdCode = "FG-BOX",
                ICode = "RM-RESIN",
                StdQty = 2m,
                StdUom = "KG",
                ScrapPercent = 10m,
                SeqNo = 1,
                RowVersion = [1]
            });
            db.PrBomHdrs.Add(bom);
        });

        var sut = CreateInquirySut(canAccess: true, canViewCost: true);
        var q = new PoInquiryQuery
        {
            DateFrom = new DateTime(2026, 10, 1),
            DateTo = new DateTime(2026, 12, 31),
            BaselineMonths = 3,
            TargetMarginPct = 15m,
            AsOfDate = FixedToday,
            WorkbenchPreset = PoInquiryWorkbenchPresets.AtRiskMargin
        };

        var trading = await sut.GetTradingMarginErosionAsync(MenuCodes.PurchaseMarginErosion, q);
        Assert.True(trading.Succeeded, trading.Message);
        var lossRow = Assert.Single(trading.Data!.Rows);
        Assert.Equal("SKU-LOSS", lossRow.ICode);
        Assert.Equal(PoMarginAlertLevels.NegativeMargin, lossRow.AlertLevel);
        Assert.Equal(-5m, lossRow.CurrentGrossMarginPct);

        var bomImpact = await sut.GetBomMarginImpactAsync(MenuCodes.PurchaseMarginErosion, q);
        Assert.True(bomImpact.Succeeded, bomImpact.Message);
        var fgRow = Assert.Single(bomImpact.Data!.Rows);
        Assert.Equal("FG-BOX", fgRow.ProdCode);
        // 2.2 KG * RM 15 = RM 33.00 vs Prior 2.2 KG * RM 8 = RM 17.60 -> Delta +RM 15.40
        Assert.Equal(33m, fgRow.CurrentBomMaterialCostMyr);
        Assert.Equal(17.6m, fgRow.PriorBomMaterialCostMyr);
        Assert.Equal(15.4m, fgRow.BomCostDeltaMyr);
        Assert.Equal("RM-RESIN", fgRow.TopCostDriverItem);
        Assert.Equal(PoMarginAlertLevels.Eroded, fgRow.AlertLevel);
    }

    private PoPriceBenchmarkService CreateBenchmarkSut(bool canViewCost)
    {
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), PermissionCodes.ViewCost, It.IsAny<CancellationToken>()))
            .ReturnsAsync(canViewCost);
        return new PoPriceBenchmarkService(
            _factory,
            InventoryTenantTestHelper.CreateTenantContext(Company, Branch, "SITE"),
            access.Object,
            new FixedCurrentDateService(FixedToday));
    }

    private PoPurchaseInquiryService CreateInquirySut(bool canAccess, bool canViewCost)
    {
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), PermissionCodes.Access, It.IsAny<CancellationToken>()))
            .ReturnsAsync(canAccess);
        access.Setup(x => x.CanAsync(It.IsAny<string>(), PermissionCodes.ViewCost, It.IsAny<CancellationToken>()))
            .ReturnsAsync(canViewCost);
        return new PoPurchaseInquiryService(
            _factory,
            InventoryTenantTestHelper.CreateTenantContext(Company, Branch, "SITE"),
            access.Object);
    }

    private PoMasterRefService CreateMasterSut(bool canViewCost)
    {
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(MenuCodes.PurchaseVendorByItem, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string perm, CancellationToken _) =>
                perm != PermissionCodes.ViewCost || canViewCost);
        return new PoMasterRefService(
            _factory,
            InventoryTenantTestHelper.CreateTenantContext(Company, Branch, "SITE"),
            access.Object,
            new FixedCurrentDateService(FixedToday));
    }

    private async Task SeedAsync(Action<AppDbContext> seed)
    {
        await using var db = await _factory.CreateDbContextAsync();
        seed(db);
        await db.SaveChangesAsync();
    }

    private static PoInvoice Inv(
        string docNo,
        string docDate,
        string vendorCode,
        string currency,
        decimal currRate,
        decimal total,
        string type = PoInvoiceTypes.Invoice) => new()
    {
        CompanyCode = Company,
        BranchCode = Branch,
        DocNo = docNo,
        DocDate = DateTime.Parse(docDate),
        Status = PoInvoiceStatuses.Posted,
        Type = type,
        VendorCode = vendorCode,
        VendorName = "Supplier " + vendorCode,
        Currency = currency,
        CurrRate = currRate,
        GrossAmnt = total,
        Taxes = 0m,
        TotAmnt = total,
        RowVersion = [1]
    };

    private static PoInvoiceDetail InvLine(
        string docNo,
        short line,
        string iCode,
        decimal qty,
        decimal stdQty,
        string stdUom,
        decimal net,
        string? sellingUom = null,
        decimal packSize = 1m) => new()
    {
        CompanyCode = Company,
        BranchCode = Branch,
        DocNo = docNo,
        Line = line,
        ICode = iCode,
        IDesc = "Desc " + iCode,
        Qty = qty,
        SellingUom = sellingUom ?? stdUom,
        StdQty = stdQty,
        StdUom = stdUom,
        StdCustPsize = packSize,
        UnitPrice = qty > 0m ? net / qty : 0m,
        Amount = net,
        NetAmount = net,
        TaxAmt = 0m
    };
}
