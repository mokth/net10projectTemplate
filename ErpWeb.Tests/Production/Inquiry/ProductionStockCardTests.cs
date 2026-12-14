using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Production;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Production;
using ErpWeb.Model.Entities.StockLedger;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace ErpWeb.Tests.Production.Inquiry;
[Trait(TestCategories.Name, TestCategories.Production)]
public sealed class ProductionStockCardTests : IAsyncDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly IDbContextFactory<AppDbContext> _factory;

    public ProductionStockCardTests()
    {
        _connection.Open();
        _factory = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .Options);
        using var db = _factory.CreateDbContext();
        db.Database.EnsureCreated();
    }

    [Fact]
    public async Task Location_filter_includes_movements_recorded_with_a_location_id()
    {
        await SeedLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var location = new ProductionLocation
            {
                CompanyCode = "DEMO", BranchCode = "HQ", Code = "LINE-1", Description = "Line 1", IsActive = true
            };
            db.ProductionLocations.Add(location);
            await db.SaveChangesAsync();
            foreach (var movement in await db.ProductionBalLotMovements.ToListAsync())
            {
                movement.ProductionLocationId = location.Id;
                movement.ProductionLocationCode = null;
            }
            await db.SaveChangesAsync();
        }

        var service = CreateService();
        var query = new ProductionStockHistoryQuery
        {
            ItemCode = "RM-1", BaseUom = "EA", ProductionLocationCode = "LINE-1",
            From = new DateTime(2026, 10, 5), To = new DateTime(2026, 10, 16)
        };
        var card = await service.GetCardAsync(query);
        Assert.True(card.Succeeded, card.Message);
        Assert.Equal((50m, 20m, 30m, 40m),
            (card.Data!.OpeningQty, card.Data.PeriodInQty, card.Data.PeriodOutQty, card.Data.ClosingQty));
        Assert.All(card.Data.Rows, row => Assert.Equal("LINE-1", row.ProductionLocationCode));
        Assert.Contains("current production location", card.Data.CoverageWarning);
        var movementResult = await service.GetMovementsAsync(query);
        Assert.True(movementResult.Succeeded, movementResult.Message);
        Assert.Equal(2, movementResult.Data!.Rows.Count);
        Assert.Contains("current production location", movementResult.Data.CoverageWarning);
        query.AsOf = new DateTime(2026, 11, 1);
        var asOf = await service.GetAsOfAsync(query);
        Assert.True(asOf.Succeeded, asOf.Message);
        var row = Assert.Single(asOf.Data!.Rows);
        Assert.Equal(("LINE-1", 50m), (row.ProductionLocationCode, row.BaseQty));
        Assert.Contains("current production location", asOf.Data.CoverageWarning);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var first = await db.ProductionBalLotMovements.OrderBy(x => x.Uid).FirstAsync();
            first.ProductionLocationCode = "OLD-LINE";
            var second = await db.ProductionBalLotMovements.OrderBy(x => x.Uid).Skip(1).FirstAsync();
            second.ProductionLocationId = null;
            await db.SaveChangesAsync();
        }
        query.ProductionLocationCode = "OLD-LINE";
        query.From = new DateTime(2026, 10, 1);
        var historical = await service.GetMovementsAsync(query);
        Assert.True(historical.Succeeded, historical.Message);
        Assert.Equal("OLD-LINE", Assert.Single(historical.Data!.Rows).ProductionLocationCode);
        Assert.Contains("without a resolvable production location", historical.Data.CoverageWarning);
    }

    [Fact]
    public async Task Location_filter_does_not_resolve_another_branch_location()
    {
        await SeedLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var foreign = new ProductionLocation
            {
                CompanyCode = "DEMO", BranchCode = "BR2", Code = "OTHER-LINE", Description = "Other branch"
            };
            db.ProductionLocations.Add(foreign);
            await db.SaveChangesAsync();
            var movement = await db.ProductionBalLotMovements.OrderBy(x => x.Uid).FirstAsync();
            movement.ProductionLocationCode = null;
            movement.ProductionLocationId = foreign.Id;
            await db.SaveChangesAsync();
        }
        var result = await CreateService().GetMovementsAsync(new ProductionStockHistoryQuery
        {
            ItemCode = "RM-1", BaseUom = "EA", ProductionLocationCode = "OTHER-LINE"
        });
        Assert.True(result.Succeeded, result.Message);
        Assert.Empty(result.Data!.Rows);
        Assert.Contains("without a resolvable production location", result.Data.CoverageWarning);
    }

    [Fact]
    public async Task Card_computes_opening_period_in_out_and_closing()
    {
        await SeedLedgerAsync();
        var sut = CreateService();

        var result = await sut.GetCardAsync(new ProductionStockHistoryQuery
        {
            ItemCode = "RM-1",
            BaseUom = "EA",
            From = new DateTime(2026, 10, 5),
            To = new DateTime(2026, 10, 16),
        });

        Assert.True(result.Succeeded, result.Message);
        var card = result.Data!;
        Assert.Equal(ProductionStockCoverageCodes.V2, card.CoverageCode);
        Assert.Null(card.CoverageWarning);
        Assert.Equal(50m, card.OpeningQty);
        Assert.Equal(20m, card.PeriodInQty);
        Assert.Equal(30m, card.PeriodOutQty);
        Assert.Equal(40m, card.ClosingQty);
        Assert.Equal(5, card.Watermark);
        Assert.Equal(2, card.Rows.Count);
        Assert.Equal(70m, card.Rows[0].RunningQty);
        Assert.Equal(40m, card.Rows[1].RunningQty);
        Assert.Equal(new DateTime(2026, 10, 5), card.Rows[0].EffectiveAt);
        Assert.Equal(new DateTime(2026, 10, 10), card.Rows[1].EffectiveAt);
    }

    [Fact]
    public async Task As_of_before_reversal_keeps_the_original_receipt()
    {
        await SeedLedgerAsync();
        var sut = CreateService();

        var october = await sut.GetAsOfAsync(new ProductionStockHistoryQuery
        {
            ItemCode = "RM-1",
            BaseUom = "EA",
            AsOf = new DateTime(2026, 11, 1),
        });
        Assert.True(october.Succeeded, october.Message);
        Assert.Equal(50m, Assert.Single(october.Data!.Rows).BaseQty);

        var afterReversal = await sut.GetAsOfAsync(new ProductionStockHistoryQuery
        {
            ItemCode = "RM-1",
            BaseUom = "EA",
            AsOf = new DateTime(2026, 11, 6),
        });
        Assert.True(afterReversal.Succeeded, afterReversal.Message);
        Assert.Equal(40m, Assert.Single(afterReversal.Data!.Rows).BaseQty);
    }

    [Fact]
    public async Task No_active_epoch_returns_coverage_warning_and_empty_card()
    {
        var sut = CreateService();

        var result = await sut.GetCardAsync(new ProductionStockHistoryQuery
        {
            ItemCode = "RM-1",
            BaseUom = "EA",
            From = new DateTime(2026, 10, 1),
            To = new DateTime(2026, 11, 1),
        });

        Assert.True(result.Succeeded, result.Message);
        var card = result.Data!;
        Assert.Equal(ProductionStockCoverageCodes.NoActiveEpoch, card.CoverageCode);
        Assert.False(string.IsNullOrWhiteSpace(card.CoverageWarning));
        Assert.Equal(0m, card.OpeningQty);
        Assert.Equal(0m, card.ClosingQty);
        Assert.Empty(card.Rows);
        Assert.Equal(0, card.Watermark);
    }

    [Theory]
    [InlineData("inactive-movement")]
    [InlineData("no-active")]
    [InlineData("mismatched-movement")]
    [InlineData("multiple-active")]
    public async Task Production_history_refuses_ambiguous_sealed_epochs(string scenario)
    {
        await SeedLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var active = await db.StockLedgerEpochs.SingleAsync();
            if (scenario == "no-active")
            {
                active.Status = StockLedgerEpochStatuses.Retired;
                await db.SaveChangesAsync();
            }
            else
            {
                if (scenario == "multiple-active")
                {
                    // Simulate a missing deployment index only in this isolated SQLite database.
                    await db.Database.ExecuteSqlRawAsync("DROP INDEX IF EXISTS \"UQ_StockLedgerEpoch_ActiveBranch\";");
                }
                var other = new StockLedgerEpoch
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", EffectiveFrom = active.EffectiveFrom,
                    Version = 2, Status = scenario == "multiple-active"
                        ? StockLedgerEpochStatuses.Active : StockLedgerEpochStatuses.Retired,
                    MigrationBatchId = Guid.NewGuid(), ReconciliationManifestHash = new string('D', 64)
                };
                db.StockLedgerEpochs.Add(other);
                await db.SaveChangesAsync();
                if (scenario == "inactive-movement")
                {
                    var lotId = await db.ProductionBalLots.Select(x => x.Uid).SingleAsync();
                    await AddMovementAsync(db, other.Id, lotId, 6, new DateTime(2026, 10, 8),
                        ProductionBalLotMovementTypes.Issue, 5m, "ISSUE", "IP-OLD-EPOCH");
                }
                else if (scenario == "mismatched-movement")
                {
                    (await db.ProductionBalLotMovements.OrderBy(x => x.Uid).FirstAsync()).LedgerEpochId = other.Id;
                    await db.SaveChangesAsync();
                }
            }
        }

        var service = CreateService();
        var query = new ProductionStockHistoryQuery
        {
            ItemCode = "RM-1", BaseUom = "EA", From = new DateTime(2026, 10, 1),
            To = new DateTime(2026, 11, 1), AsOf = new DateTime(2026, 11, 1)
        };
        var card = await service.GetCardAsync(query);
        Assert.False(card.Succeeded);
        Assert.Null(card.Data);
        Assert.Contains("ledger", card.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        var movements = await service.GetMovementsAsync(query);
        Assert.False(movements.Succeeded);
        Assert.Null(movements.Data);
        var asOf = await service.GetAsOfAsync(query);
        Assert.False(asOf.Succeeded);
        Assert.Null(asOf.Data);
        var reconcile = await service.ReconcileAsync(query);
        Assert.False(reconcile.Succeeded);
        Assert.Null(reconcile.Data);
    }

    [Fact]
    public async Task Production_history_ignores_unsealed_movement_in_an_inactive_epoch()
    {
        await SeedLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var epoch = new StockLedgerEpoch
            {
                CompanyCode = "DEMO", BranchCode = "HQ", EffectiveFrom = new DateTime(2026, 10, 1),
                Version = 2, Status = StockLedgerEpochStatuses.Prepared,
                MigrationBatchId = Guid.NewGuid(), ReconciliationManifestHash = new string('E', 64)
            };
            db.StockLedgerEpochs.Add(epoch);
            await db.SaveChangesAsync();
            var lotId = await db.ProductionBalLots.Select(x => x.Uid).SingleAsync();
            var movementId = await AddMovementAsync(db, epoch.Id, lotId, 6, new DateTime(2026, 10, 8),
                ProductionBalLotMovementTypes.Issue, 5m, "ISSUE", "IP-UNSEALED");
            var postingId = (await db.ProductionBalLotMovements.SingleAsync(x => x.Uid == movementId)).StockPostingId;
            (await db.StockPostings.SingleAsync(x => x.Id == postingId)).SealedAtUtc = null;
            await db.SaveChangesAsync();
        }
        var result = await CreateService().GetCardAsync(new ProductionStockHistoryQuery
        {
            ItemCode = "RM-1", BaseUom = "EA", From = new DateTime(2026, 10, 5), To = new DateTime(2026, 10, 16)
        });
        Assert.True(result.Succeeded, result.Message);
        Assert.Equal((ProductionStockCoverageCodes.V2, 50m, 40m),
            (result.Data!.CoverageCode, result.Data.OpeningQty, result.Data.ClosingQty));
    }

    [Fact]
    public async Task Production_history_ignores_another_branch_inactive_history()
    {
        await SeedLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var epoch = new StockLedgerEpoch
            {
                CompanyCode = "DEMO", BranchCode = "BR2", EffectiveFrom = new DateTime(2026, 10, 1),
                Version = 2, Status = StockLedgerEpochStatuses.Retired,
                MigrationBatchId = Guid.NewGuid(), ReconciliationManifestHash = new string('F', 64)
            };
            var lot = new ProductionBalLot
            {
                CompanyCode = "DEMO", BranchCode = "BR2", Kind = ProductionBalLotKinds.MaterialIn,
                ItemCode = "RM-1", Qty = 5m, Uom = "EA", BaseQty = 5m, BaseUom = "EA",
                ConversionFactorToBase = 1m, WorkOrderId = 1, WorkOrderNo = "WO-OTHER",
                WarehouseCode = "WH1", LocationCode = "BIN1", LotNo = "LOT-2",
                BalanceStage = "MATERIAL", ProductionLocationId = 1, StockStatusCode = "AVAILABLE",
                PoolCode = "LOT-2", OriginType = "OPENING"
            };
            db.StockLedgerEpochs.Add(epoch);
            db.ProductionBalLots.Add(lot);
            await db.SaveChangesAsync();
            await AddMovementAsync(db, epoch.Id, lot.Uid, 1, new DateTime(2026, 10, 8),
                ProductionBalLotMovementTypes.Issue, 5m, "ISSUE", "IP-OTHER", branchCode: "BR2");
        }
        var result = await CreateService().GetCardAsync(new ProductionStockHistoryQuery
        {
            ItemCode = "RM-1", BaseUom = "EA", From = new DateTime(2026, 10, 5), To = new DateTime(2026, 10, 16)
        });
        Assert.True(result.Succeeded, result.Message);
        Assert.Equal((ProductionStockCoverageCodes.V2, 50m, 40m),
            (result.Data!.CoverageCode, result.Data.OpeningQty, result.Data.ClosingQty));
    }

    [Fact]
    public async Task Document_type_display_filter_does_not_change_opening()
    {
        await SeedLedgerAsync();
        var sut = CreateService();
        var query = new ProductionStockHistoryQuery
        {
            ItemCode = "RM-1",
            BaseUom = "EA",
            From = new DateTime(2026, 10, 5),
            To = new DateTime(2026, 10, 16),
        };

        var full = await sut.GetCardAsync(query);
        Assert.True(full.Succeeded, full.Message);
        query.SourceDocumentType = "OUTPUT";
        var filtered = await sut.GetCardAsync(query);

        Assert.True(filtered.Succeeded, filtered.Message);
        Assert.Equal(full.Data!.OpeningQty, filtered.Data!.OpeningQty);
        Assert.Equal(full.Data.ClosingQty, filtered.Data.ClosingQty);
        Assert.Equal(50m, filtered.Data.OpeningQty);
        Assert.Equal(40m, filtered.Data.ClosingQty);
        Assert.Single(filtered.Data.Rows);
        Assert.Equal("OUTPUT", filtered.Data.Rows[0].SourceDocumentType);
        Assert.Equal(40m, filtered.Data.Rows[0].RunningQty);
    }

    [Fact]
    public async Task History_before_cutover_returns_coverage_warning()
    {
        await SeedLedgerAsync();
        var sut = CreateService();

        var result = await sut.GetCardAsync(new ProductionStockHistoryQuery
        {
            ItemCode = "RM-1",
            BaseUom = "EA",
            From = new DateTime(2026, 9, 1),
            To = new DateTime(2026, 10, 16),
        });

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(ProductionStockCoverageCodes.HistoryBeforeCutover, result.Data!.CoverageCode);
        Assert.False(string.IsNullOrWhiteSpace(result.Data.CoverageWarning));
        Assert.Equal(0m, result.Data.OpeningQty);
        Assert.Equal(40m, result.Data.ClosingQty);
    }

    private ProductionStockHistoryService CreateService()
    {
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(
                MenuCodes.PlanningProductionBalance,
                PermissionCodes.Access,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var tenant = new Mock<IInventoryTenantContext>();
        tenant.Setup(x => x.TryBranchScope()).Returns(new InventoryTenantScope
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            LocationCode = "SITE",
            UserId = "tester",
        });
        return new ProductionStockHistoryService(_factory, tenant.Object, access.Object);
    }

    private async Task SeedLedgerAsync()
    {
        await using var db = await _factory.CreateDbContextAsync();
        await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF;");

        var epoch = new StockLedgerEpoch
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            EffectiveFrom = new DateTime(2026, 10, 1),
            Version = 2,
            Status = StockLedgerEpochStatuses.Active,
            MigrationBatchId = Guid.NewGuid(),
            ReconciliationManifestHash = new string('A', 64),
            ActivatedAtUtc = new DateTime(2026, 10, 1),
            ActivatedBy = "tester",
        };
        db.StockLedgerEpochs.Add(epoch);
        await db.SaveChangesAsync();

        var lot = new ProductionBalLot
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            Kind = ProductionBalLotKinds.MaterialIn,
            ItemCode = "RM-1",
            Qty = 40m,
            Uom = "EA",
            BaseQty = 40m,
            BaseUom = "EA",
            ConversionFactorToBase = 1m,
            WorkOrderId = 1,
            WorkOrderNo = "WO-A",
            WarehouseCode = "WH1",
            LocationCode = "BIN1",
            LotNo = "LOT-1",
            BalanceStage = "MATERIAL",
            ProductionLocationId = 1,
            StockStatusCode = "AVAILABLE",
            PoolCode = "LOT-1",
            OriginType = "OPENING",
        };
        db.ProductionBalLots.Add(lot);
        await db.SaveChangesAsync();

        await AddMovementAsync(db, epoch.Id, lot.Uid, 1, new DateTime(2026, 10, 1),
            ProductionBalLotMovementTypes.OpeningIn, 50m, "OPENING", "OPEN-1");
        await AddMovementAsync(db, epoch.Id, lot.Uid, 2, new DateTime(2026, 10, 5),
            ProductionBalLotMovementTypes.Issue, 20m, "ISSUE", "IP-1");
        await AddMovementAsync(db, epoch.Id, lot.Uid, 3, new DateTime(2026, 10, 10),
            ProductionBalLotMovementTypes.Consume, 30m, "OUTPUT", "OUT-1");
        var laterIssue = await AddMovementAsync(db, epoch.Id, lot.Uid, 4, new DateTime(2026, 10, 20),
            ProductionBalLotMovementTypes.Issue, 10m, "ISSUE", "IP-2");
        await AddMovementAsync(db, epoch.Id, lot.Uid, 5, new DateTime(2026, 11, 5),
            ProductionBalLotMovementTypes.IssueReversal, 10m, "ISSUE", "IP-2R", laterIssue);
    }

    private static async Task<long> AddMovementAsync(
        AppDbContext db,
        long epochId,
        long lotId,
        long sequence,
        DateTime effectiveAt,
        string movementType,
        decimal qty,
        string documentType,
        string documentNo,
        long? originalMovementId = null,
        string branchCode = "HQ")
    {
        var posting = new StockPosting
        {
            CompanyCode = "DEMO",
            BranchCode = branchCode,
            LedgerEpochId = epochId,
            PostingSequence = sequence,
            RequestId = Guid.NewGuid(),
            CommandType = documentType,
            RequestFingerprint = new string('B', 64),
            SourceModule = "PR",
            SourceDocumentType = documentType,
            SourceDocumentId = documentNo,
            SourceDocumentNo = documentNo,
            DocumentRevision = 1,
            PostingRole = "PRIMARY",
            SourceSnapshotJson = "{}",
            SourceSnapshotHash = new string('C', 64),
            SourceSnapshotSchemaVersion = 1,
            EffectiveAt = effectiveAt,
            BusinessDate = effectiveAt.Date,
            PeriodKey = effectiveAt.ToString("yyyy-MM"),
            PostedAtUtc = effectiveAt,
            PostedBy = "tester",
            SealedAtUtc = effectiveAt,
        };
        db.StockPostings.Add(posting);
        await db.SaveChangesAsync();

        var movement = new ProductionBalLotMovement
        {
            ProductionBalLotId = lotId,
            MovementType = movementType,
            Qty = qty,
            Uom = "EA",
            BaseQty = qty,
            BaseUom = "EA",
            WorkOrderId = 1,
            PostingLinkId = 1,
            OriginalMovementId = originalMovementId,
            LedgerVersion = 2,
            LedgerEpochId = epochId,
            StockPostingId = posting.Id,
            PostingLineNo = 1,
            CompanyCode = "DEMO",
            BranchCode = branchCode,
            ItemCode = "RM-1",
            BalanceStage = "MATERIAL",
            ProductionLocationCode = "LINE-1",
            LotIdentity = "LOT-1",
            StockStatusCode = "AVAILABLE",
            WorkOrderNo = "WO-A",
            ConversionFactorToBase = 1m,
            ValuationStatus = "UNVALUED",
            DocumentType = documentType,
            DocumentNo = documentNo,
            MovementDate = effectiveAt,
            CreatedDate = effectiveAt,
            CreatedBy = "tester",
        };
        db.ProductionBalLotMovements.Add(movement);
        await db.SaveChangesAsync();
        return movement.Uid;
    }

    public async ValueTask DisposeAsync() => await _connection.DisposeAsync();
}
