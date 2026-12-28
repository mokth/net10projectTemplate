using System.Text.RegularExpressions;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Purchase;
using ErpWeb.Core.Services;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Purchase;
using ErpWeb.Model.Entities.Sales;
using ErpWeb.Model.Repositories.Purchase;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace ErpWeb.Tests.Procurement.Transaction;

/// <summary>
/// Real SQL Server contention tests for CJ5 / MySST Schedule C quota locks (UPDLOCK, HOLDLOCK)
/// and DBA DDL/menu script idempotency.
/// </summary>
[Trait(TestCategories.Name, TestCategories.Purchase)]
[Trait(TestCategories.Name, TestCategories.PurchaseOrder)]
[Trait(TestCategories.Name, TestCategories.SqlServer)]
public sealed class PoCjSqlServerConcurrencyTests
{
    private static readonly DateTime FixedToday = new(2026, 9, 12);

    private static string? GetSqlServerConnectionString() => LegacySqlScratchConnection.Get();

    private static bool IsSqlServerAvailable() => PoOrderSqlServerConcurrencyTests.IsSqlServerAvailable();

    private static IDbContextFactory<AppDbContext> CreateFactory()
    {
        var cs = GetSqlServerConnectionString()
            ?? throw new InvalidOperationException("SQL Server connection string is required.");
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(cs).Options;
        return new TestDbContextFactory(options);
    }

    [LegacySqlScratchFact]
    public async Task SqlServer_concurrent_SaveNew_competing_for_last_100_CJ5_quota_at_most_one_80_succeeds()
    {
        if (!IsSqlServerAvailable())
            throw new InvalidOperationException("The configured SQL scratch database is unavailable.");

        var factory = CreateFactory();
        var fixture = await SeedCjFixtureAsync(factory, approvedQty: 100m);

        var sutA = CreatePoSut(factory);
        var sutB = CreatePoSut(factory);

        var results = await Task.WhenAll(
            sutA.SaveNewAsync(BuildCjPoRequest(fixture, qty: 80m)),
            sutB.SaveNewAsync(BuildCjPoRequest(fixture, qty: 80m)));

        var succeeded = results.Count(r => r.Succeeded);
        Assert.Equal(1, succeeded);
        Assert.Contains(results, r => !r.Succeeded);

        await using var db = factory.CreateDbContext();
        var dtl = await db.PoCjDetails.AsNoTracking()
            .SingleAsync(x => x.CompanyCode == "DEMO" && x.BranchCode == "HQ" && x.CjNo == fixture.CjNo && x.RelNo == 1);
        var hdr = await db.PoCjs.AsNoTracking()
            .SingleAsync(x => x.CompanyCode == "DEMO" && x.BranchCode == "HQ" && x.CjNo == fixture.CjNo && x.RelNo == 1);

        Assert.Equal(20m, dtl.CjdBalQty);
        Assert.Equal(20m, hdr.CjBalQty);
    }

    [LegacySqlScratchFact]
    public async Task SqlServer_concurrent_PoSave_and_CjMaster_quota_reduction_never_overconsumes_or_deadlocks()
    {
        if (!IsSqlServerAvailable())
            throw new InvalidOperationException("The configured SQL scratch database is unavailable.");

        var factory = CreateFactory();
        var fixture = await SeedCjFixtureAsync(factory, approvedQty: 100m);

        var poSut = CreatePoSut(factory);
        var cjSut = CreateCjSut(factory);
        var loadedCj = await cjSut.GetAsync(fixture.CjNo, 1);
        Assert.True(loadedCj.Succeeded);

        var poTask = poSut.SaveNewAsync(BuildCjPoRequest(fixture, qty: 80m));
        var cjEditTask = cjSut.SaveAsync(new PoCjSaveRequest
        {
            CjNo = fixture.CjNo,
            RelNo = 1,
            ScheduleCode = PoCjScheduleCodes.C1,
            CjDtFrom = new DateTime(2026, 1, 1),
            CjDtTo = new DateTime(2026, 12, 31),
            IsActive = true,
            RowVersion = loadedCj.Value!.RowVersion,
            Lines = [new PoCjLineSaveRequest { Line = 1, ICode = fixture.ICode, CjdOrderQty = 50m }]
        }, isNew: false);

        await Task.WhenAll(poTask, cjEditTask);

        // At most one of (80 KG PO vs 50 KG quota reduction) can commit!
        Assert.False(poTask.Result.Succeeded && cjEditTask.Result.Succeeded,
            "Both 80-qty PO and 50-qty CJ5 reduction cannot both succeed.");

        await using var db = factory.CreateDbContext();
        var dtl = await db.PoCjDetails.AsNoTracking()
            .SingleAsync(x => x.CompanyCode == "DEMO" && x.BranchCode == "HQ" && x.CjNo == fixture.CjNo && x.RelNo == 1);
        var liveConsumed = await db.PoOrderDetails.AsNoTracking()
            .Where(d => d.CompanyCode == "DEMO" && d.BranchCode == "HQ" && d.CjNo == fixture.CjNo && d.CjRelNo == 1 && d.Order.Status != PoOrderStatuses.Cancelled)
            .SumAsync(d => (decimal?)d.PoQty) ?? 0m;

        Assert.True(liveConsumed <= dtl.CjdOrderQty);
        Assert.Equal(dtl.CjdOrderQty - liveConsumed, dtl.CjdBalQty);
        Assert.True(dtl.CjdBalQty >= 0m);
    }

    [LegacySqlScratchFact]
    public async Task SqlServer_concurrent_Reopen_and_SaveNew_competing_for_released_ForceClose_quota()
    {
        if (!IsSqlServerAvailable())
            throw new InvalidOperationException("The configured SQL scratch database is unavailable.");

        var factory = CreateFactory();
        var fixture = await SeedCjFixtureAsync(factory, approvedQty: 100m);

        var setupSut = CreatePoSut(factory);
        var po1 = await setupSut.SaveNewAsync(BuildCjPoRequest(fixture, qty: 60m));
        Assert.True(po1.Succeeded, po1.ErrorMessage);

        var closed = await setupSut.ForceCloseAsync(new PoOrderKeyedRequest
        {
            PoNo = po1.PoNo!,
            PoRelNo = 1,
            RowVersion = po1.Document!.RowVersion,
            CloseReason = "Temporary hold"
        });
        Assert.True(closed.Succeeded, closed.ErrorMessage);

        // Now all 100 quota is free; Reopen needs 60, concurrent PO2 needs 60 -> at most one succeeds!
        var sutReopen = CreatePoSut(factory);
        var sutNew = CreatePoSut(factory);
        var results = await Task.WhenAll(
            sutReopen.ReopenAsync(new PoOrderKeyedRequest
            {
                PoNo = po1.PoNo!,
                PoRelNo = 1,
                RowVersion = closed.Document!.RowVersion
            }),
            sutNew.SaveNewAsync(BuildCjPoRequest(fixture, qty: 60m)));

        Assert.Equal(1, results.Count(r => r.Succeeded));
        Assert.Contains(results, r => !r.Succeeded);

        await using var db = factory.CreateDbContext();
        var dtl = await db.PoCjDetails.AsNoTracking()
            .SingleAsync(x => x.CompanyCode == "DEMO" && x.BranchCode == "HQ" && x.CjNo == fixture.CjNo && x.RelNo == 1);
        Assert.Equal(40m, dtl.CjdBalQty);
    }

    [LegacySqlScratchFact]
    public async Task SqlServer_cj5_ddl_and_menu_scripts_apply_twice_idempotently()
    {
        if (!IsSqlServerAvailable())
            throw new InvalidOperationException("The configured SQL scratch database is unavailable.");

        var factory = CreateFactory();
        await using var db = factory.CreateDbContext();
        await EnsureScratchDatabaseInitializedAsync(db);

        await db.Database.ExecuteSqlRawAsync(@"
            IF NOT EXISTS (SELECT 1 FROM dbo.Menu WHERE MenuCode = N'PURCHASE')
                INSERT INTO dbo.Menu (MenuCode, MenuName, ParentMenuId, Route, SortOrder, AlwaysVisible, IsActive, CreatedDate, CreatedBy)
                VALUES (N'PURCHASE', N'Purchase', NULL, NULL, 30, 0, 1, SYSUTCDATETIME(), N'SEED');
            DECLARE @pid int = (SELECT MenuId FROM dbo.Menu WHERE MenuCode = N'PURCHASE');
            IF NOT EXISTS (SELECT 1 FROM dbo.Menu WHERE MenuCode = N'PO_MASTER')
                INSERT INTO dbo.Menu (MenuCode, MenuName, ParentMenuId, Route, SortOrder, AlwaysVisible, IsActive, CreatedDate, CreatedBy)
                VALUES (N'PO_MASTER', N'Masters', @pid, NULL, 1, 0, 1, SYSUTCDATETIME(), N'SEED');
            IF NOT EXISTS (SELECT 1 FROM dbo.Menu WHERE MenuCode = N'PO_INQUIRY')
                INSERT INTO dbo.Menu (MenuCode, MenuName, ParentMenuId, Route, SortOrder, AlwaysVisible, IsActive, CreatedDate, CreatedBy)
                VALUES (N'PO_INQUIRY', N'Inquiry', @pid, NULL, 3, 0, 1, SYSUTCDATETIME(), N'SEED');
        ");

        var repoRoot = FindRepoRoot();
        var scripts = new[]
        {
            Path.Combine(repoRoot, "scripts", "create-po-cj.sql"),
            Path.Combine(repoRoot, "scripts", "alter-po-cj-mysst.sql"),
            Path.Combine(repoRoot, "scripts", "init-po-cj-menu.sql")
        };

        for (var pass = 1; pass <= 2; pass++)
        {
            foreach (var scriptPath in scripts)
            {
                Assert.True(File.Exists(scriptPath), $"Missing SQL script: {scriptPath}");
                var content = await File.ReadAllTextAsync(scriptPath);
                var batches = Regex.Split(content, @"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase)
                    .Select(b => b.Trim())
                    .Where(b => !string.IsNullOrWhiteSpace(b));
                foreach (var batch in batches)
                {
                    await db.Database.ExecuteSqlRawAsync(batch);
                }
            }
        }

        Assert.True(await db.Menus.AsNoTracking().AnyAsync(m => m.MenuCode == MenuCodes.PurchaseCj));
        Assert.True(await db.Menus.AsNoTracking().AnyAsync(m => m.MenuCode == MenuCodes.PurchaseCjReport));
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "ErpWeb.slnx")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repository root containing ErpWeb.slnx.");
    }

    private sealed record CjFixture(string ICode, string CjNo);

    private static async Task EnsureScratchDatabaseInitializedAsync(AppDbContext db)
    {
        var hasPoOrders = false;
        await using (var cmd = db.Database.GetDbConnection().CreateCommand())
        {
            if (cmd.Connection!.State != System.Data.ConnectionState.Open)
            {
                await cmd.Connection.OpenAsync();
            }
            cmd.CommandText = "SELECT CASE WHEN OBJECT_ID(N'dbo.POOrder', N'U') IS NOT NULL THEN 1 ELSE 0 END;";
            var scalar = await cmd.ExecuteScalarAsync();
            hasPoOrders = Convert.ToInt32(scalar) == 1;
        }

        if (!hasPoOrders)
        {
            await db.Database.EnsureCreatedAsync();
        }

        await EnsureCjSchemaOnScratchAsync(db);
    }

    private static async Task EnsureCjSchemaOnScratchAsync(AppDbContext db)
    {
        var batches = new[]
        {
            @"IF OBJECT_ID(N'dbo.POCJ', N'U') IS NULL
              BEGIN
                  CREATE TABLE dbo.POCJ (
                      CompanyCode nvarchar(10) NOT NULL,
                      BranchCode nvarchar(10) NOT NULL,
                      CJNo nvarchar(50) NOT NULL,
                      RelNo int NOT NULL,
                      ScheduleCode nvarchar(10) NOT NULL CONSTRAINT DF_POCJ_ScheduleCode DEFAULT (N'C1'),
                      CJDtFrom datetime2 NULL,
                      CJDtTo datetime2 NULL,
                      CJOrderQty decimal(18,4) NOT NULL CONSTRAINT DF_POCJ_CJOrderQty DEFAULT (0),
                      CJBalQty decimal(18,4) NOT NULL CONSTRAINT DF_POCJ_CJBalQty DEFAULT (0),
                      ICode nvarchar(30) NULL,
                      IDesc nvarchar(200) NULL,
                      Active bit NOT NULL CONSTRAINT DF_POCJ_Active DEFAULT (1),
                      Remark nvarchar(500) NULL,
                      LocationCode nvarchar(10) NULL,
                      Created datetime2 NULL,
                      UserID nvarchar(20) NULL,
                      Updated datetime2 NULL,
                      UpdatedUID nvarchar(20) NULL,
                      RowVersion rowversion NOT NULL,
                      CONSTRAINT PK_POCJ PRIMARY KEY CLUSTERED (CompanyCode, BranchCode, CJNo, RelNo)
                  );
              END",
            @"IF OBJECT_ID(N'dbo.POCJDetail', N'U') IS NULL
              BEGIN
                  CREATE TABLE dbo.POCJDetail (
                      CompanyCode nvarchar(10) NOT NULL,
                      BranchCode nvarchar(10) NOT NULL,
                      CJNo nvarchar(50) NOT NULL,
                      RelNo int NOT NULL,
                      Line int NOT NULL,
                      ICode nvarchar(30) NULL,
                      IDesc nvarchar(200) NULL,
                      HsCode nvarchar(20) NULL,
                      ApprovedUom nvarchar(10) NULL,
                      CJDOrderQty decimal(18,4) NOT NULL CONSTRAINT DF_POCJDetail_CJDOrderQty DEFAULT (0),
                      CJDBalQty decimal(18,4) NOT NULL CONSTRAINT DF_POCJDetail_CJDBalQty DEFAULT (0),
                      CONSTRAINT PK_POCJDetail PRIMARY KEY CLUSTERED (CompanyCode, BranchCode, CJNo, RelNo, Line),
                      CONSTRAINT FK_POCJDetail_POCJ FOREIGN KEY (CompanyCode, BranchCode, CJNo, RelNo)
                          REFERENCES dbo.POCJ (CompanyCode, BranchCode, CJNo, RelNo) ON DELETE CASCADE
                  );
              END",
            @"IF COL_LENGTH(N'dbo.POCJ', N'ScheduleCode') IS NULL
                  ALTER TABLE dbo.POCJ ADD ScheduleCode nvarchar(10) NOT NULL CONSTRAINT DF_POCJ_ScheduleCode_Alt DEFAULT (N'C1');
              IF COL_LENGTH(N'dbo.POCJDetail', N'HsCode') IS NULL
                  ALTER TABLE dbo.POCJDetail ADD HsCode nvarchar(20) NULL;
              IF COL_LENGTH(N'dbo.POCJDetail', N'ApprovedUom') IS NULL
                  ALTER TABLE dbo.POCJDetail ADD ApprovedUom nvarchar(10) NULL;
              IF COL_LENGTH(N'dbo.IvStockMaster', N'CjItem') IS NULL
                  ALTER TABLE dbo.IvStockMaster ADD CjItem bit NOT NULL CONSTRAINT DF_IvStockMaster_CjItem_Alt DEFAULT (0);
              IF COL_LENGTH(N'dbo.IvStockMaster', N'HsCode') IS NULL
                  ALTER TABLE dbo.IvStockMaster ADD HsCode nvarchar(20) NULL;
              IF OBJECT_ID(N'dbo.POVendorByItem', N'U') IS NOT NULL AND COL_LENGTH(N'dbo.POVendorByItem', N'CJItem') IS NULL
                  ALTER TABLE dbo.POVendorByItem ADD CJItem bit NULL;
              IF OBJECT_ID(N'dbo.IvTrxBatch', N'U') IS NOT NULL AND COL_LENGTH(N'dbo.IvTrxBatch', N'CustomsDocNo') IS NULL
                  ALTER TABLE dbo.IvTrxBatch ADD CustomsDocNo nvarchar(50) NULL;
              IF OBJECT_ID(N'dbo.POInvoice', N'U') IS NOT NULL AND COL_LENGTH(N'dbo.POInvoice', N'CustomsDocNo') IS NULL
                  ALTER TABLE dbo.POInvoice ADD CustomsDocNo nvarchar(50) NULL;"
        };

        foreach (var sql in batches)
        {
            await db.Database.ExecuteSqlRawAsync(sql);
        }
    }

    private static async Task<CjFixture> SeedCjFixtureAsync(
        IDbContextFactory<AppDbContext> factory,
        decimal approvedQty)
    {
        await using var db = factory.CreateDbContext();
        await EnsureScratchDatabaseInitializedAsync(db);

        if (!await db.MsUoms.AnyAsync(x => x.CompanyCode == "DEMO" && x.UomCode == "KG"))
        {
            db.MsUoms.Add(new MsUom { CompanyCode = "DEMO", UomCode = "KG", UomDesc = "Kilogram", IsActive = true });
        }

        if (!await db.IvClasses.AnyAsync(x => x.CompanyCode == "DEMO" && x.IClassCode == "RAW"))
        {
            db.IvClasses.Add(new IvClass { CompanyCode = "DEMO", IClassCode = "RAW", IDesc = "Raw Material", IsActive = true });
        }

        if (!await db.SaCurrencies.AnyAsync(x => x.CompanyCode == "DEMO" && x.CurrCode == "MYR"))
        {
            db.SaCurrencies.Add(new SaCurrency { CompanyCode = "DEMO", CurrCode = "MYR", CurrDesc = "Malaysian Ringgit", IsActive = true });
        }

        if (!await db.SaTaxGroups.AnyAsync(x => x.CompanyCode == "DEMO" && x.TaxGrCode == "EXEMPT"))
        {
            db.SaTaxGroups.Add(new SaTaxGroup
            {
                CompanyCode = "DEMO",
                TaxGrCode = "EXEMPT",
                TaxGrDesc = "SST Exempt",
                Percentage = 0m,
                TaxGlCode = "GLTAX"
            });
        }

        if (!await db.PoSuppliers.AnyAsync(x => x.CompanyCode == "DEMO" && x.BranchCode == "HQ" && x.SuppCode == "SUP01"))
        {
            db.PoSuppliers.Add(new PoSupplier
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                SuppCode = "SUP01",
                SuppName = "Alpha Supplier",
                Currency = "MYR",
                GlCode = "AP001",
                IsActive = true
            });
        }

        if (!await db.IvWarehouses.AnyAsync(x => x.CompanyCode == "DEMO" && x.BranchCode == "HQ" && x.WarehouseCode == "MAIN"))
        {
            db.IvWarehouses.Add(new IvWarehouse
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                WarehouseCode = "MAIN",
                IsActive = true
            });
        }

        if (!await db.AdSmNumDates.AnyAsync(x =>
                x.CompanyCode == "DEMO" && x.BranchCode == "HQ" && x.NumCd == "PO" && x.Year == 2026 && x.Month == 9))
        {
            db.AdSmNumDates.Add(new AdSmNumDate
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                LocationCode = "MAIN",
                Year = 2026,
                Month = 9,
                NumCd = "PO",
                NumDes = "Purchase Order",
                Prefix = "PO",
                TotLength = 4,
                NumberingDelimeter = "-",
                Seq = 1
            });
        }

        if (!await db.AdSmNums.AnyAsync(x => x.CompanyCode == "DEMO" && x.BranchCode == "HQ" && x.NumCd == "PO"))
        {
            db.AdSmNums.Add(new AdSmNum
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                LocationCode = "MAIN",
                NumCd = "PO",
                NumDes = "Purchase Order",
                Prefix = "PO",
                TotLength = 10,
                Seq = 1
            });
        }

        var iCode = "CJ" + Guid.NewGuid().ToString("N")[..7].ToUpperInvariant();
        db.IvStockMasters.Add(new IvStockMaster
        {
            CompanyCode = "DEMO",
            ICode = iCode,
            IDesc = "CJ5 concurrency RM",
            IClassCode = "RAW",
            StdUom = "KG",
            PurUom = "KG",
            PurStdPackSize = 1m,
            PurchasePrice = 10m,
            PurchaseTaxGroup = "EXEMPT",
            IsActive = true,
            DefWarehouse = "MAIN",
            StockControl = true,
            CjItem = true
        });

        await db.SaveChangesAsync();

        var cjNo = "C1-" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
        var cjSut = CreateCjSut(factory);
        var savedCj = await cjSut.SaveAsync(new PoCjSaveRequest
        {
            CjNo = cjNo,
            RelNo = 1,
            ScheduleCode = PoCjScheduleCodes.C1,
            CjDtFrom = new DateTime(2026, 1, 1),
            CjDtTo = new DateTime(2026, 12, 31),
            IsActive = true,
            Lines = [new PoCjLineSaveRequest { ICode = iCode, CjdOrderQty = approvedQty }]
        }, isNew: true);
        Assert.True(savedCj.Succeeded, savedCj.ErrorMessage);

        return new CjFixture(iCode, cjNo);
    }

    private static PoOrderSaveRequest BuildCjPoRequest(CjFixture fixture, decimal qty) =>
        new()
        {
            PoDate = FixedToday,
            VendCode = "SUP01",
            VendName = "Alpha Supplier",
            CurCode = "MYR",
            Lines =
            [
                new PoOrderLineDto
                {
                    ICode = fixture.ICode,
                    PoPurQty = qty,
                    PoQty = qty,
                    PurchaseUom = "KG",
                    StdUom = "KG",
                    PackSz = 1m,
                    PoUnitPrice = 10m,
                    CurCode = "MYR",
                    TaxGroup = "EXEMPT",
                    CjNo = fixture.CjNo,
                    CjRelNo = 1,
                    ToWarehouse = "MAIN"
                }
            ]
        };

    private static Mock<IAccessRightService> FullAccess()
    {
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        return access;
    }

    private static PoCjService CreateCjSut(IDbContextFactory<AppDbContext> factory)
    {
        var tenant = InventoryTenantTestHelper.CreateTenantContext("DEMO", "HQ", "MAIN", "user");
        return new PoCjService(
            factory,
            tenant,
            FullAccess().Object,
            new FixedCurrentDateService(FixedToday),
            new PoOrderRepository(),
            NullLogger<PoCjService>.Instance);
    }

    private static PoOrderService CreatePoSut(IDbContextFactory<AppDbContext> factory)
    {
        var tenant = InventoryTenantTestHelper.CreateTenantContext("DEMO", "HQ", "MAIN", "user");
        var attachRoot = Path.Combine(Path.GetTempPath(), "poorder-cjsql-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(attachRoot);
        var attachments = new PoOrderAttachmentService(
            factory,
            tenant,
            FullAccess().Object,
            new FixedCurrentDateService(FixedToday),
            Options.Create(new AttachmentStorageOptions { RootPath = attachRoot }),
            Options.Create(new PoOrderOptions()),
            NullLogger<PoOrderAttachmentService>.Instance,
            TestDisabledProcurementApprovalGuard.Instance);

        return new PoOrderService(
            ErpWeb.Extensions.Abstractions.KnownEmptyExtensionValidationDispatcher.Instance,
            factory,
            tenant,
            FullAccess().Object,
            new DocumentNumberingService(tenant),
            new FixedCurrentDateService(FixedToday),
            new PoOrderRepository(),
            Options.Create(new PoOrderOptions()),
            attachments,
            NullLogger<PoOrderService>.Instance,
            TestDisabledProcurementApprovalGuard.Instance);
    }
}
