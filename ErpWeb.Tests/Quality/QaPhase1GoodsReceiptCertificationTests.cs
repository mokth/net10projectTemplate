using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Purchase;
using ErpWeb.Core.Quality;
using ErpWeb.Core.Services;
using ErpWeb.Core.StockLedger;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Purchase;
using ErpWeb.Model.Entities.Quality;
using ErpWeb.Model.Entities.StockLedger;
using ErpWeb.Model.Repositories.Inventory;
using ErpWeb.Tests.Infrastructure.Helpers;
using ErpWeb.Tests.Inventory.Transaction;
using ErpWeb.Tests.Procurement.Transaction;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ErpWeb.Tests.Quality;

[Trait(TestCategories.Name, TestCategories.Quality)]
public class QaPhase1GoodsReceiptCertificationTests
{
    private static readonly DateTime FixedToday = new(2026, 4, 15);

    [Theory]
    [InlineData(StockCostMethods.MovingAverage)]
    [InlineData(StockCostMethods.Fifo)]
    [InlineData(StockCostMethods.Standard)]
    public async Task Paired_costing_parity_qa_approved_grn_matches_qa_off_across_partial_rollback_repost_and_issue(
        string costMethod)
    {
        var baseline = await RunPairedGrnScenarioAsync(costMethod, enableQa: false);
        var withQa = await RunPairedGrnScenarioAsync(costMethod, enableQa: true);

        Assert.Equal(baseline.Balances, withQa.Balances);
        Assert.Equal(baseline.CostStates, withQa.CostStates);
        Assert.Equal(baseline.ValuationFacts, withQa.ValuationFacts);
        Assert.Equal(baseline.FifoLayers, withQa.FifoLayers);
        Assert.Equal(baseline.PoRecvByLine, withQa.PoRecvByLine);
        Assert.Null(baseline.SnapshotDiff);
        Assert.Null(withQa.SnapshotDiff);
        Assert.Equal(0, baseline.ActiveQaAllocations);
        Assert.True(withQa.ActiveQaAllocations >= 3);
    }

    [Fact]
    public async Task End_to_end_fractional_pack_size_partial_grns_reconcile_rounding_delta_and_reject_overclaim()
    {
        await using var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        IDbContextFactory<AppDbContext> factory = InventoryLedgerTestFixture.CreateSqliteFactory(conn);
        await using (var init = await factory.CreateDbContextAsync())
        {
            await init.Database.EnsureCreatedAsync();
            await SeedBaseWorldAsync(init, StockCostMethods.MovingAverage, enableQa: true);
            init.MsUoms.AddRange(
                new MsUom { CompanyCode = "DEMO", UomCode = "DRUM", IsActive = true },
                new MsUom { CompanyCode = "DEMO", UomCode = "TON", IsActive = true });
            init.IvStockMasters.Add(new IvStockMaster
            {
                CompanyCode = "DEMO",
                ICode = "CHEM1",
                IDesc = "Chemical Drum",
                IClassCode = "RAW",
                StdUom = "TON",
                PurUom = "DRUM",
                PurStdPackSize = 0.3333m,
                StockControl = true,
                IsActive = true
            });
            init.PoOrders.Add(new PoOrder
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                PoNo = "PO-CHEM",
                PoRelNo = 1,
                PoDate = FixedToday,
                Status = PoOrderStatuses.New,
                VendCode = "SUP1",
                VendName = "Supplier One",
                Details =
                [
                    new PoOrderDetail
                    {
                        CompanyCode = "DEMO",
                        BranchCode = "HQ",
                        PoNo = "PO-CHEM",
                        PoRelNo = 1,
                        Line = 1,
                        ICode = "CHEM1",
                        IDesc = "Chemical Drum",
                        PoPurQty = 2m,
                        PoQty = PoOrderCalc.ComputeStdQty(2m, 0.3333m),
                        BalanceQty = 2m,
                        PurchaseUom = "DRUM",
                        StdUom = "TON",
                        PackSz = 0.3333m,
                        PoUnitPrice = 100m,
                        NetAmount = 200m,
                        ToWarehouse = "MAIN"
                    }
                ]
            });
            await init.SaveChangesAsync();
            await InventoryLedgerTestFixture.SeedCostStateAsync(init, "CHEM1", 0m, 0m, StockCostMethods.MovingAverage);
        }

        // Approve QA case for 1.0 DRUM accepted (normalized base = 0.3333 TON) out of 2.0 DRUM delivered.
        var qaCase = await ApproveIncomingQaCaseAsync(factory, "DN-CHEM",
        [
            new QaCaseLineSaveCommand
            {
                LineNo = 1,
                ItemCode = "CHEM1",
                Uom = "DRUM",
                Qty = 1m,
                PoNo = "PO-CHEM",
                PoRelNo = 1,
                PoLineNo = 1
            }
        ],
        [
            new QaInspectionLineCommand
            {
                LineNo = 1,
                Result = QaInspectionResults.Pass,
                InspectedQty = 1m,
                Dispositions = [new QaDispositionDto { Kind = QaDispositionKinds.Accept, Qty = 1m }]
            }
        ]);

        var gr = CreateGrService(factory);
        IvGoodsReceiptSaveRequest MakeChemGr(decimal drums) => new()
        {
            TrxType = IvTrxTypes.GoodsReceive,
            TrxDate = FixedToday,
            RefNo = "DN-CHEM",
            QaCaseNo = qaCase.CaseNo,
            QaDeliveryInstanceId = qaCase.DeliveryInstanceId,
            Lines =
            [
                new IvGoodsReceiptLineRequest
                {
                    PoNo = "PO-CHEM",
                    PoRelNo = 1,
                    PoLineNo = 1,
                    ToWarehouse = "MAIN",
                    ToLocation = "BIN1",
                    ToRecvQty = drums,
                    IStatus = IvItemStatuses.Active
                }
            ]
        };

        var p1 = await gr.SaveNewAsync(MakeChemGr(0.5m));
        Assert.True(p1.Succeeded, p1.ErrorMessage);
        Assert.True((await gr.PostAsync([p1.BatchNo])).Succeeded);

        var p2 = await gr.SaveNewAsync(MakeChemGr(0.5m));
        Assert.True(p2.Succeeded, p2.ErrorMessage);
        Assert.True((await gr.PostAsync([p2.BatchNo])).Succeeded);

        // Overclaim by 0.001 DRUM (0.0003 TON) must be rejected by QA at post time.
        var over = await gr.SaveNewAsync(MakeChemGr(0.001m));
        Assert.True(over.Succeeded, over.ErrorMessage);
        var overPost = await gr.PostAsync([over.BatchNo]);
        Assert.False(overPost.Succeeded);
        Assert.Contains("short 0.001", overPost.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        await using (var db = await factory.CreateDbContextAsync())
        {
            var bal = await db.IvBalLocs.SingleAsync(x => x.ICode == "CHEM1");
            Assert.Equal(0.3334m, bal.StdQty);
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "CHEM1");
            Assert.Equal(0.3334m, state.OnHandBaseQty);
            Assert.Equal(100m, state.InventoryValue); // 0.5*100 + 0.5*100
            var allocs = await db.QaReceiptAllocations.OrderBy(x => x.BatchNo).ToListAsync();
            Assert.Equal(2, allocs.Count);
            Assert.Equal(0.3334m, allocs.Sum(x => x.Qty));
            Assert.Equal(0.0001m, allocs.Sum(x => x.RoundingDeltaQty));
            var snapDiff = await StockValuationSnapshotBuilder.AppendAsync(
                db, "DEMO", "HQ", new DateTime(2026, 4, 1), new DateTime(2026, 4, 30), "TEST", CancellationToken.None);
            Assert.Null(snapDiff);
        }

        // Rollback first partial receipt & repost -> rounding reconciliation and stock remain exact.
        var doc1 = await gr.GetAsync(p1.BatchNo);
        Assert.True(doc1.Succeeded, doc1.ErrorMessage);
        Assert.Equal(qaCase.CaseNo, doc1.Document!.QaCaseNo);
        Assert.True((await gr.RollbackAsync([new IvGoodsReceiptRollbackTarget(p1.BatchNo, doc1.Document.DocumentRevision, doc1.Document.PostingOperationId)])).Succeeded);
        Assert.True((await gr.PostAsync([p1.BatchNo])).Succeeded);

        await using (var db = await factory.CreateDbContextAsync())
        {
            var activeAllocs = await db.QaReceiptAllocations
                .Where(x => x.Status == QaReceiptAllocationStatuses.Posted)
                .ToListAsync();
            Assert.Equal(2, activeAllocs.Count);
            Assert.Equal(0.3334m, activeAllocs.Sum(x => x.Qty));
            Assert.Equal(0.0001m, activeAllocs.Sum(x => x.RoundingDeltaQty));
            Assert.Equal(0.3334m, (await db.IvBalLocs.SingleAsync(x => x.ICode == "CHEM1")).StdQty);
            Assert.Equal(100m, (await db.StockCostStates.SingleAsync(x => x.ItemCode == "CHEM1")).InventoryValue);
        }
    }

    [Fact]
    public async Task Post_rollback_draft_edit_violating_qa_lot_or_link_is_refused_atomically()
    {
        await using var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        IDbContextFactory<AppDbContext> factory = InventoryLedgerTestFixture.CreateSqliteFactory(conn);
        await using (var init = await factory.CreateDbContextAsync())
        {
            await init.Database.EnsureCreatedAsync();
            await SeedBaseWorldAsync(init, StockCostMethods.MovingAverage, enableQa: true);
            var item = await init.IvStockMasters.SingleAsync(x => x.ICode == "A100");
            item.LotControl = true;
            await init.SaveChangesAsync();
        }

        var qaCase = await ApproveIncomingQaCaseAsync(factory, "DN-LOT",
        [
            new QaCaseLineSaveCommand
            {
                LineNo = 1,
                ItemCode = "A100",
                Uom = "EA",
                Qty = 10m,
                LotNo = "LOT-OK",
                PoNo = "PO1",
                PoRelNo = 1,
                PoLineNo = 1
            }
        ],
        [
            new QaInspectionLineCommand
            {
                LineNo = 1,
                Result = QaInspectionResults.Pass,
                InspectedQty = 10m,
                Dispositions = [new QaDispositionDto { Kind = QaDispositionKinds.Accept, Qty = 10m }]
            }
        ]);

        var gr = CreateGrService(factory);
        var saved = await gr.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive,
            TrxDate = FixedToday,
            RefNo = "DN-LOT",
            QaCaseNo = qaCase.CaseNo,
            QaDeliveryInstanceId = qaCase.DeliveryInstanceId,
            Lines =
            [
                new IvGoodsReceiptLineRequest
                {
                    PoNo = "PO1",
                    PoRelNo = 1,
                    PoLineNo = 1,
                    ToWarehouse = "MAIN",
                    ToLocation = "BIN1",
                    ToLotNo = "LOT-OK",
                    ToRecvQty = 5m,
                    IStatus = IvItemStatuses.Active
                }
            ]
        });
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        Assert.True((await gr.PostAsync([saved.BatchNo])).Succeeded);
        Assert.True((await gr.RollbackAsync([saved.BatchNo])).Succeeded);

        // Edit rolled-back draft to an uninspected lot -> post must fail closed with zero mutations.
        var edited = await gr.UpdateAsync(saved.BatchNo, new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive,
            TrxDate = FixedToday,
            RefNo = "DN-LOT",
            QaCaseNo = qaCase.CaseNo,
            QaDeliveryInstanceId = qaCase.DeliveryInstanceId,
            Lines =
            [
                new IvGoodsReceiptLineRequest
                {
                    PoNo = "PO1",
                    PoRelNo = 1,
                    PoLineNo = 1,
                    ToWarehouse = "MAIN",
                    ToLocation = "BIN1",
                    ToLotNo = "LOT-TAMPERED",
                    ToRecvQty = 5m,
                    IStatus = IvItemStatuses.Active
                }
            ]
        });
        Assert.True(edited.Succeeded, edited.ErrorMessage);

        var repost = await gr.PostAsync([saved.BatchNo]);
        Assert.False(repost.Succeeded);
        Assert.Contains("lot", repost.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        await using var db = await factory.CreateDbContextAsync();
        Assert.Equal(0m, await db.IvBalLocs.SumAsync(x => x.StdQty));
        Assert.Equal(0m, (await db.PoOrderDetails.SingleAsync(x => x.PoNo == "PO1")).RecvQty);
        Assert.Equal(0, await db.QaReceiptAllocations.CountAsync(x => x.Status == QaReceiptAllocationStatuses.Posted));
    }

    [Fact]
    public async Task Injected_mid_posting_failure_after_qa_claim_rolls_back_all_tables_atomically()
    {
        await using var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        IDbContextFactory<AppDbContext> factory = InventoryLedgerTestFixture.CreateSqliteFactory(conn);
        await using (var init = await factory.CreateDbContextAsync())
        {
            await init.Database.EnsureCreatedAsync();
            await SeedBaseWorldAsync(init, StockCostMethods.MovingAverage, enableQa: true);
        }

        var qaCase = await ApproveIncomingQaCaseAsync(factory, "DN-FAIL",
        [
            new QaCaseLineSaveCommand
            {
                LineNo = 1,
                ItemCode = "A100",
                Uom = "EA",
                Qty = 10m,
                PoNo = "PO1",
                PoRelNo = 1,
                PoLineNo = 1
            }
        ],
        [
            new QaInspectionLineCommand
            {
                LineNo = 1,
                Result = QaInspectionResults.Pass,
                InspectedQty = 10m,
                Dispositions = [new QaDispositionDto { Kind = QaDispositionKinds.Accept, Qty = 10m }]
            }
        ]);

        var failingQa = new FailingAfterClaimQaReceipt(new QaReceiptAuthorizationService());
        var gr = CreateGrService(factory, qaReceipt: failingQa);
        var saved = await gr.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive,
            TrxDate = FixedToday,
            RefNo = "DN-FAIL",
            QaCaseNo = qaCase.CaseNo,
            QaDeliveryInstanceId = qaCase.DeliveryInstanceId,
            Lines =
            [
                new IvGoodsReceiptLineRequest
                {
                    PoNo = "PO1",
                    PoRelNo = 1,
                    PoLineNo = 1,
                    ToWarehouse = "MAIN",
                    ToLocation = "BIN1",
                    ToRecvQty = 5m,
                    IStatus = IvItemStatuses.Active
                }
            ]
        });
        Assert.True(saved.Succeeded, saved.ErrorMessage);

        var failedPost = await gr.PostAsync([saved.BatchNo]);
        Assert.False(failedPost.Succeeded);

        await using var db = await factory.CreateDbContextAsync();
        Assert.Equal(0, await db.QaReceiptAllocations.CountAsync());
        Assert.Equal(0, await db.IvBalLocs.CountAsync());
        Assert.Equal(0m, (await db.PoOrderDetails.SingleAsync(x => x.PoNo == "PO1")).RecvQty);
        Assert.Equal(0m, (await db.StockCostStates.SingleAsync(x => x.ItemCode == "A100")).OnHandBaseQty);
        Assert.Equal(IvBatchStatuses.New, (await db.IvTrxBatches.SingleAsync(x => x.BatchNo == saved.BatchNo)).BatchStatus);
    }

    private static async Task<ParityOutcome> RunPairedGrnScenarioAsync(string costMethod, bool enableQa)
    {
        await using var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        IDbContextFactory<AppDbContext> factory = InventoryLedgerTestFixture.CreateSqliteFactory(conn);
        await using (var init = await factory.CreateDbContextAsync())
        {
            await init.Database.EnsureCreatedAsync();
            await SeedBaseWorldAsync(init, costMethod, enableQa);
        }

        QaCaseDto? qaCase = null;
        if (enableQa)
        {
            qaCase = await ApproveIncomingQaCaseAsync(factory, "DN-PARITY",
            [
                new QaCaseLineSaveCommand
                {
                    LineNo = 1,
                    ItemCode = "A100",
                    Uom = "EA",
                    Qty = 10m,
                    PoNo = "PO1",
                    PoRelNo = 1,
                    PoLineNo = 1
                },
                new QaCaseLineSaveCommand
                {
                    LineNo = 2,
                    ItemCode = "B200",
                    Uom = "EA",
                    Qty = 6m,
                    PoNo = "PO2",
                    PoRelNo = 1,
                    PoLineNo = 1
                }
            ],
            [
                new QaInspectionLineCommand
                {
                    LineNo = 1,
                    Result = QaInspectionResults.Pass,
                    InspectedQty = 10m,
                    Dispositions = [new QaDispositionDto { Kind = QaDispositionKinds.Accept, Qty = 10m }]
                },
                new QaInspectionLineCommand
                {
                    LineNo = 2,
                    Result = QaInspectionResults.Pass,
                    InspectedQty = 6m,
                    Dispositions = [new QaDispositionDto { Kind = QaDispositionKinds.Accept, Qty = 6m }]
                }
            ]);
        }

        var gr = CreateGrService(factory);

        // Partial 1: multi-PO (PO1: 6 of A100, PO2: 4 of B200)
        var gr1 = await gr.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive,
            TrxDate = FixedToday,
            RefNo = "DN-PARITY",
            QaCaseNo = qaCase?.CaseNo,
            QaDeliveryInstanceId = qaCase?.DeliveryInstanceId,
            Lines =
            [
                new IvGoodsReceiptLineRequest { PoNo = "PO1", PoRelNo = 1, PoLineNo = 1, ToWarehouse = "MAIN", ToLocation = "BIN1", ToRecvQty = 6m, IStatus = IvItemStatuses.Active },
                new IvGoodsReceiptLineRequest { PoNo = "PO2", PoRelNo = 1, PoLineNo = 1, ToWarehouse = "MAIN", ToLocation = "BIN1", ToRecvQty = 4m, IStatus = IvItemStatuses.Active }
            ]
        });
        Assert.True(gr1.Succeeded, gr1.ErrorMessage);
        Assert.True((await gr.PostAsync([gr1.BatchNo])).Succeeded);

        // Partial 2: remainder of PO1 (4 of A100)
        var gr2 = await gr.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive,
            TrxDate = FixedToday,
            RefNo = "DN-PARITY",
            QaCaseNo = qaCase?.CaseNo,
            QaDeliveryInstanceId = qaCase?.DeliveryInstanceId,
            Lines =
            [
                new IvGoodsReceiptLineRequest { PoNo = "PO1", PoRelNo = 1, PoLineNo = 1, ToWarehouse = "MAIN", ToLocation = "BIN1", ToRecvQty = 4m, IStatus = IvItemStatuses.Active }
            ]
        });
        Assert.True(gr2.Succeeded, gr2.ErrorMessage);
        Assert.True((await gr.PostAsync([gr2.BatchNo])).Succeeded);

        // Rollback Partial 2, then repost Partial 2.
        var gr2Doc = await gr.GetAsync(gr2.BatchNo);
        Assert.True(gr2Doc.Succeeded, gr2Doc.ErrorMessage);
        Assert.True((await gr.RollbackAsync([
            new IvGoodsReceiptRollbackTarget(gr2.BatchNo, gr2Doc.Document!.DocumentRevision, gr2Doc.Document.PostingOperationId)])).Succeeded);
        Assert.True((await gr.PostAsync([gr2.BatchNo])).Succeeded);

        // Post an MI issue of 3 units of A100 to verify downstream COGS / FIFO layer consumption parity.
        int pileAId;
        await using (var db = await factory.CreateDbContextAsync())
        {
            pileAId = (await db.IvBalLocs.SingleAsync(x => x.ICode == "A100")).Id;
        }
        var mi = InventoryLedgerTestFixture.CreateMiscIssue(factory, FixedToday);
        var miDraft = await mi.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = FixedToday,
            Lines =
            [
                new IvMiscIssueLineRequest
                {
                    FromBalLocId = pileAId,
                    ICode = "A100",
                    FrWarehouse = "MAIN",
                    FrLocation = "BIN1",
                    FrLotNo = string.Empty,
                    Quantity = 3m,
                    Uom = "EA",
                    IClassCode = "RAW",
                    IStatus = IvItemStatuses.Active,
                    UnitPrice = 10m
                }
            ]
        });
        Assert.True(miDraft.Succeeded, miDraft.ErrorMessage);
        Assert.True((await mi.PostAsync([miDraft.BatchNo])).Succeeded);

        await using var verify = await factory.CreateDbContextAsync();
        var balances = await verify.IvBalLocs.AsNoTracking()
            .OrderBy(x => x.ICode)
            .Select(x => $"{x.ICode}:{x.StdQty:0.####}")
            .ToArrayAsync();
        var costStates = await verify.StockCostStates.AsNoTracking()
            .OrderBy(x => x.ItemCode)
            .Select(x => $"{x.ItemCode}:{x.OnHandBaseQty:0.####}:{x.InventoryValue:0.######}:{x.AverageUnitCost:0.######}")
            .ToArrayAsync();
        var facts = await verify.StockValuationFacts.AsNoTracking()
            .OrderBy(x => x.ItemCode).ThenBy(x => x.SourceDocumentType).ThenBy(x => x.Direction).ThenBy(x => x.BaseQty).ThenBy(x => x.CostAmount)
            .Select(x => $"{x.ItemCode}:{x.SourceDocumentType}:{x.Direction}:{x.BaseQty:0.####}:{x.CostAmount:0.######}:{x.ReversesValuationFactId != null}")
            .ToArrayAsync();
        var layers = await verify.StockFifoLayers.AsNoTracking()
            .OrderBy(x => x.ItemCode).ThenBy(x => x.Id)
            .Select(x => $"{x.ItemCode}:{x.OriginalQty:0.####}:{x.RemainingQty:0.####}:{x.RemainingValue:0.######}:{x.Status}")
            .ToArrayAsync();
        var poRecvs = await verify.PoOrderDetails.AsNoTracking()
            .OrderBy(x => x.PoNo).ThenBy(x => x.Line)
            .Select(x => $"{x.PoNo}/{x.Line}:{x.RecvQty:0.####}:{x.BalanceQty:0.####}")
            .ToArrayAsync();
        var diff = await StockValuationSnapshotBuilder.AppendAsync(
            verify, "DEMO", "HQ", new DateTime(2026, 4, 1), new DateTime(2026, 4, 30), "TEST", CancellationToken.None);
        var activeAllocs = await verify.QaReceiptAllocations
            .CountAsync(x => x.Status == QaReceiptAllocationStatuses.Posted);

        return new ParityOutcome(balances, costStates, facts, layers, poRecvs, diff, activeAllocs);
    }

    private static async Task SeedBaseWorldAsync(AppDbContext db, string costMethod, bool enableQa)
    {
        await InventoryLedgerTestFixture.SeedCompanyAsync(db);
        await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
        await InventoryLedgerTestFixture.SeedCostPolicyAsync(db, costMethod);

        db.MsUoms.Add(new MsUom { CompanyCode = "DEMO", UomCode = "EA", IsActive = true });
        db.IvClasses.Add(new IvClass { CompanyCode = "DEMO", IClassCode = "RAW", IsActive = true });
        db.IvStatuses.Add(new IvStatus { CompanyCode = "DEMO", IStatus = IvItemStatuses.Active, IsActive = true });
        db.IvWarehouses.Add(new IvWarehouse { CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "MAIN", IsActive = true, RowVersion = [1] });
        db.IvLocations.Add(new IvLocation { CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "MAIN", LocCode = "BIN1", IsActive = true, RowVersion = [1] });
        db.PoSuppliers.Add(new PoSupplier
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            SuppCode = "SUP1",
            SuppName = "Supplier One",
            Currency = "MYR",
            GlCode = "AP001",
            IsActive = true,
            RowVersion = Guid.NewGuid().ToByteArray()
        });

        db.IvStockMasters.AddRange(
            new IvStockMaster
            {
                CompanyCode = "DEMO",
                ICode = "A100",
                IDesc = "Item A",
                IClassCode = "RAW",
                StdUom = "EA",
                PurUom = "EA",
                PurStdPackSize = 1m,
                StockControl = true,
                IsActive = true
            },
            new IvStockMaster
            {
                CompanyCode = "DEMO",
                ICode = "B200",
                IDesc = "Item B",
                IClassCode = "RAW",
                StdUom = "EA",
                PurUom = "EA",
                PurStdPackSize = 1m,
                StockControl = true,
                IsActive = true
            });

        db.PoOrders.AddRange(
            new PoOrder
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                PoNo = "PO1",
                PoRelNo = 1,
                PoDate = FixedToday,
                Status = PoOrderStatuses.New,
                VendCode = "SUP1",
                VendName = "Supplier One",
                Details =
                [
                    new PoOrderDetail
                    {
                        CompanyCode = "DEMO",
                        BranchCode = "HQ",
                        PoNo = "PO1",
                        PoRelNo = 1,
                        Line = 1,
                        ICode = "A100",
                        IDesc = "Item A",
                        PoPurQty = 20m,
                        PoQty = 20m,
                        BalanceQty = 20m,
                        PurchaseUom = "EA",
                        StdUom = "EA",
                        PackSz = 1m,
                        PoUnitPrice = 10m,
                        NetAmount = 200m,
                        ToWarehouse = "MAIN"
                    }
                ]
            },
            new PoOrder
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                PoNo = "PO2",
                PoRelNo = 1,
                PoDate = FixedToday,
                Status = PoOrderStatuses.New,
                VendCode = "SUP1",
                VendName = "Supplier One",
                Details =
                [
                    new PoOrderDetail
                    {
                        CompanyCode = "DEMO",
                        BranchCode = "HQ",
                        PoNo = "PO2",
                        PoRelNo = 1,
                        Line = 1,
                        ICode = "B200",
                        IDesc = "Item B",
                        PoPurQty = 20m,
                        PoQty = 20m,
                        BalanceQty = 20m,
                        PurchaseUom = "EA",
                        StdUom = "EA",
                        PackSz = 1m,
                        PoUnitPrice = 25m,
                        NetAmount = 500m,
                        ToWarehouse = "MAIN"
                    }
                ]
            });

        if (enableQa)
        {
            db.QaPolicies.Add(new QaPolicy
            {
                CompanyCode = "DEMO",
                Version = 1,
                Enabled = true,
                IncomingInspectionEnabled = true,
                InspectorApproverSeparation = true,
                IsPublished = true,
                CreatedDate = DateTime.UtcNow,
                CreatedBy = "TEST"
            });
        }

        await db.SaveChangesAsync();

        if (costMethod == StockCostMethods.Standard)
        {
            await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "A100", 12m);
            await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "B200", 22m);
        }

        await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 0m, 0m, costMethod);
        await InventoryLedgerTestFixture.SeedCostStateAsync(db, "B200", 0m, 0m, costMethod);
    }

    private static async Task<QaCaseDto> ApproveIncomingQaCaseAsync(
        IDbContextFactory<AppDbContext> factory,
        string deliveryNote,
        IReadOnlyList<QaCaseLineSaveCommand> lines,
        IReadOnlyList<QaInspectionLineCommand> inspections)
    {
        var tenant = new Mock<IInventoryTenantContext>();
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        void SetUser(string user)
        {
            var scope = new InventoryTenantScope { CompanyCode = "DEMO", BranchCode = "HQ", UserId = user };
            tenant.Setup(x => x.TryCompanyScope()).Returns(scope);
            tenant.Setup(x => x.TryBranchScope()).Returns(scope);
            tenant.Setup(x => x.TryWriteScope()).Returns(scope);
        }

        var cases = new QaCaseService(
            factory,
            tenant.Object,
            access.Object,
            new RunningNumberService(),
            new BranchStockTransactionLock());

        SetUser("inspector");
        var draft = await cases.SaveDraftAsync(new QaCaseSaveCommand
        {
            CaseDate = FixedToday,
            SourceType = QaSourceTypes.IncomingPreGrn,
            SupplierCode = "SUP1",
            DeliveryNote = deliveryNote,
            PoNo = lines[0].PoNo,
            PoRelNo = lines[0].PoRelNo,
            Lines = lines
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        var submitted = await cases.SubmitAsync(new QaReviewCommand { CaseNo = draft.Case!.CaseNo, RowVersion = draft.Case.RowVersion });
        Assert.True(submitted.Succeeded, submitted.ErrorMessage);
        var started = await cases.StartInspectionAsync(new QaReviewCommand { CaseNo = submitted.Case!.CaseNo, RowVersion = submitted.Case.RowVersion });
        Assert.True(started.Succeeded, started.ErrorMessage);
        var inspected = await cases.SaveInspectionAsync(new QaInspectionSaveCommand
        {
            CaseNo = started.Case!.CaseNo,
            RowVersion = started.Case.RowVersion,
            Lines = inspections
        });
        Assert.True(inspected.Succeeded, inspected.ErrorMessage);
        var review = await cases.SubmitForReviewAsync(new QaReviewCommand { CaseNo = inspected.Case!.CaseNo, RowVersion = inspected.Case.RowVersion });
        Assert.True(review.Succeeded, review.ErrorMessage);

        SetUser("approver");
        var approved = await cases.ApproveAsync(new QaReviewCommand { CaseNo = review.Case!.CaseNo, RowVersion = review.Case.RowVersion });
        Assert.True(approved.Succeeded, approved.ErrorMessage);
        return approved.Case!;
    }

    private static IvGoodsReceiptService CreateGrService(
        IDbContextFactory<AppDbContext> factory,
        IQaReceiptAuthorization? qaReceipt = null)
    {
        var tenant = InventoryTenantTestHelper.CreateTenantContext(location: "MAIN");
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var posting = InventoryLedgerTestFixture.CreateInventoryPosting(
            factory,
            qaReceipt: qaReceipt ?? new QaReceiptAuthorizationService());
        return new IvGoodsReceiptService(
            factory,
            tenant,
            access.Object,
            new RunningNumberService(),
            new FixedCurrentDateService(FixedToday),
            new IvStockMasterRepository(factory),
            new IvStockCommonRepository(factory),
            new IvStockTransactionRepository(),
            new IvStockPostingRepository(),
            posting,
            NullLogger<IvGoodsReceiptService>.Instance,
            approval: TestDisabledProcurementApprovalGuard.Instance);
    }

    private sealed class FailingAfterClaimQaReceipt(IQaReceiptAuthorization inner) : IQaReceiptAuthorization
    {
        public async Task<string?> ClaimGoodsReceiptAsync(
            AppDbContext db,
            string companyCode,
            string branchCode,
            string trxType,
            IvTrxBatch batch,
            IReadOnlyList<IvTrxBatchDetail> details,
            CancellationToken cancellationToken = default)
        {
            var err = await inner.ClaimGoodsReceiptAsync(db, companyCode, branchCode, trxType, batch, details, cancellationToken);
            if (err is not null)
            {
                return err;
            }

            await db.SaveChangesAsync(cancellationToken);
            throw new InvalidOperationException("Simulated mid-posting failure after QA allocation write.");
        }

        public Task<string?> RestoreGoodsReceiptAsync(
            AppDbContext db,
            string companyCode,
            string branchCode,
            int batchNo,
            IReadOnlyList<IvTrxBatchDetail> details,
            CancellationToken cancellationToken = default) =>
            inner.RestoreGoodsReceiptAsync(db, companyCode, branchCode, batchNo, details, cancellationToken);
    }

    private sealed record ParityOutcome(
        string[] Balances,
        string[] CostStates,
        string[] ValuationFacts,
        string[] FifoLayers,
        string[] PoRecvByLine,
        string? SnapshotDiff,
        int ActiveQaAllocations);
}
