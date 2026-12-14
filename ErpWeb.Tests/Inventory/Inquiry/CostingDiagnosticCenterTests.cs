using ErpWeb.Core.Costing;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Sales;
using ErpWeb.Core.StockLedger;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Purchase;
using ErpWeb.Model.Entities.Sales;
using ErpWeb.Model.Entities.StockLedger;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Tests.Inventory.Inquiry;

[Trait(TestCategories.Name, TestCategories.Inventory)]
public sealed class CostingRepairOwnershipRulesTests
{
    [Fact]
    public void Sales_out_with_invoice_number_belongs_to_the_invoice()
    {
        var result = CostingRepairOwnershipRules.Resolve(Evidence(IvTrxTypes.SalesOut, invNo: "INV-1"));
        Assert.Equal(CostingRepairOwnerTypes.SalesInvoice, result.Owner!.OwnerType);
        Assert.Equal("INV-1", result.Owner.OwnerDocumentNo);
    }

    [Fact]
    public void Sales_out_with_delivery_order_belongs_to_the_delivery_order()
    {
        var result = CostingRepairOwnershipRules.Resolve(Evidence(IvTrxTypes.SalesOut, doNo: "DO-1", invNo: "INV-1"));
        Assert.Equal(CostingRepairOwnerTypes.SalesDeliveryOrder, result.Owner!.OwnerType);
    }

    [Fact]
    public void Force_closed_sales_out_is_not_a_rollback()
    {
        var result = CostingRepairOwnershipRules.Resolve(Evidence(IvTrxTypes.SalesOut, doNo: "DO-1", forceClosed: true));
        Assert.False(result.IsProven);
        Assert.Contains("Force Close", result.BlockingReason);
    }

    [Fact]
    public void Direct_customer_return_stays_on_inventory_and_credit_note_stock_moves_to_sales()
    {
        var direct = CostingRepairOwnershipRules.Resolve(Evidence(IvTrxTypes.CustomerReturn));
        var owned = CostingRepairOwnershipRules.Resolve(Evidence(
            IvTrxTypes.CustomerReturn, salesCreditNoteNo: "CN-9"));
        Assert.Equal(CostingRepairOwnerTypes.CustomerReturn, direct.Owner!.OwnerType);
        Assert.Equal(CostingRepairOwnerTypes.SalesCreditNote, owned.Owner!.OwnerType);
        Assert.Equal("CN-9", owned.Owner.OwnerDocumentNo);
    }

    [Fact]
    public void Direct_vendor_return_stays_on_inventory_and_purchase_credit_note_owns_its_batch()
    {
        var direct = CostingRepairOwnershipRules.Resolve(Evidence(IvTrxTypes.VendorReturn));
        var owned = CostingRepairOwnershipRules.Resolve(Evidence(
            IvTrxTypes.VendorReturn, purchaseCreditNoteNo: "PCN-4"));
        Assert.Equal(CostingRepairOwnerTypes.VendorReturn, direct.Owner!.OwnerType);
        Assert.Equal(CostingRepairOwnerTypes.PurchaseCreditNote, owned.Owner!.OwnerType);
    }

    [Fact]
    public void Goods_receipt_types_belong_only_to_purchase_receipt()
    {
        Assert.Equal(CostingRepairOwnerTypes.PurchaseGoodsReceipt,
            CostingRepairOwnershipRules.Resolve(Evidence(IvTrxTypes.GoodsReceive)).Owner!.OwnerType);
        Assert.Equal(CostingRepairOwnerTypes.PurchaseGoodsReceipt,
            CostingRepairOwnershipRules.Resolve(Evidence(IvTrxTypes.NonStockGoodsReceive)).Owner!.OwnerType);
    }

    [Fact]
    public void Production_without_a_link_and_unknown_types_cannot_be_repaired()
    {
        Assert.False(CostingRepairOwnershipRules.Resolve(Evidence(IvTrxTypes.IssueToProduction)).IsProven);
        Assert.False(CostingRepairOwnershipRules.Resolve(Evidence(IvTrxTypes.FinishedGoods)).IsProven);
        Assert.True(CostingRepairOwnershipRules.Resolve(
            Evidence(IvTrxTypes.IssueToProduction, productionLink: true)).IsProven);
        Assert.False(CostingRepairOwnershipRules.Resolve(Evidence("XX")).IsProven);
    }

    private static CostingRepairEvidence Evidence(
        string physical,
        string? doNo = null,
        string? invNo = null,
        bool forceClosed = false,
        string? salesCreditNoteNo = null,
        string? purchaseCreditNoteNo = null,
        bool productionLink = false) =>
        new("DEMO", "HQ", 1, physical, "10", "10", doNo, invNo, forceClosed,
            salesCreditNoteNo is not null, salesCreditNoteNo,
            purchaseCreditNoteNo is not null, purchaseCreditNoteNo, productionLink);
}

[Trait(TestCategories.Name, TestCategories.Inventory)]
public sealed partial class CostingDiagnosticCenterTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private IDbContextFactory<AppDbContext> _factory = null!;
    private long _epochId;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options;
        _factory = new LocalFactory(options);
        await using var db = await _factory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
        var epoch = new StockLedgerEpoch
        {
            CompanyCode = "DEMO", BranchCode = "HQ", EffectiveFrom = new DateTime(2026, 10, 1),
            Version = 2, Status = StockLedgerEpochStatuses.Active,
            MigrationBatchId = Guid.NewGuid(), ReconciliationManifestHash = new string('A', 64),
            ActivatedAtUtc = DateTime.UtcNow, ActivatedBy = "tester"
        };
        db.StockLedgerEpochs.Add(epoch);
        await db.SaveChangesAsync();
        _epochId = epoch.Id;
    }

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    [Fact]
    public async Task Healthy_moving_average_pool_has_no_critical_findings()
    {
        var postingId = await AddPostingAsync("MR", "1", isSealed: true);
        await AddFactAsync(postingId, direction: 1, qty: 10m, value: 25m);
        await AddStateAsync(10m, 25m, 2.5m);

        var page = await new CostingDiagnosticService(_factory, new Tenant(), new Access(viewCost: true))
            .SearchAsync(new CostingHealthQuery("ITEM-1"));

        Assert.False(page.Denied);
        Assert.Equal(CostingEpochCoverage.V2, page.EpochCoverage);
        Assert.DoesNotContain(page.Findings, x => x.Severity == CostingFindingSeverity.Critical);
    }

    [Fact]
    public async Task History_without_a_batch_row_is_a_missing_source()
    {
        await using var db = await _factory.CreateDbContextAsync();
        db.IvTrxHistories.Add(new IvTrxHistory
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            BatchNo = 88001,
            TrxType = "MR",
            BatchStatus = "POSTED",
            ICode = "ITEM-1",
            TrxDtTime = new DateTime(2026, 10, 1)
        });
        await db.SaveChangesAsync();

        var page = await new CostingDiagnosticService(_factory, new Tenant(), new Access(viewCost: true))
            .SearchAsync(new CostingHealthQuery());

        Assert.Contains(page.Findings, x => x.Code == CostingFindingCodes.SourceDocumentMissing
            && x.Severity == CostingFindingSeverity.Critical
            && x.SourceDocumentNo == "88001");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Missing_source_is_found_after_many_valid_batches(bool productionLink)
    {
        const int missingBatch = 88050;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            // These synthetic links test diagnostic filtering, not Production posting.
            if (productionLink)
                await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF;");
            for (var i = 0; i <= 50; i++)
            {
                var batchNo = 88000 + i;
                if (i < 50)
                    db.IvTrxBatches.Add(new IvTrxBatch
                    {
                        CompanyCode = "DEMO", BranchCode = "HQ", BatchNo = batchNo,
                        TrxType = "MR", BatchStatus = "POSTED", TrxDtTime = new DateTime(2026, 10, 1),
                        DeletedAtUtc = i == 0 ? new DateTime(2026, 10, 2) : null
                    });
                if (productionLink)
                    db.ProductionPostingLinks.Add(new ErpWeb.Model.Entities.Production.ProductionPostingLink
                    {
                        CompanyCode = "DEMO", BranchCode = "HQ", CommandType = "TEST",
                        PostingRequestId = $"req-{batchNo}", WorkOrderId = 1,
                        InventoryBatchNo = batchNo, Status = "SUCCEEDED", CreatedDate = DateTime.UtcNow, CreatedBy = "tester"
                    });
                else
                    db.IvTrxHistories.Add(new IvTrxHistory
                    {
                        CompanyCode = "DEMO", BranchCode = "HQ", BatchNo = batchNo,
                        TrxType = "MR", BatchStatus = "POSTED", ICode = "ITEM-1", TrxDtTime = new DateTime(2026, 10, 1)
                    });
            }
            // A batch with the same number in another branch does not satisfy this source.
            db.IvTrxBatches.Add(new IvTrxBatch
            {
                CompanyCode = "DEMO", BranchCode = "OTHER", BatchNo = missingBatch,
                TrxType = "MR", BatchStatus = "POSTED", TrxDtTime = new DateTime(2026, 10, 1)
            });
            await db.SaveChangesAsync();
        }

        var page = await new CostingDiagnosticService(_factory, new Tenant(), new Access(viewCost: true))
            .SearchAsync(new CostingHealthQuery(FindingCode: CostingFindingCodes.SourceDocumentMissing));

        var finding = Assert.Single(page.Findings);
        Assert.Equal(missingBatch.ToString(), finding.SourceDocumentNo);
        Assert.Equal(CostingFindingSeverity.Critical, finding.Severity);
    }

    [Fact]
    public async Task Archived_batch_with_history_is_not_a_missing_source()
    {
        await using var db = await _factory.CreateDbContextAsync();
        db.IvTrxBatches.Add(new IvTrxBatch
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            BatchNo = 88002,
            TrxType = "MR",
            BatchStatus = "NEW",
            TrxDtTime = new DateTime(2026, 10, 1),
            DeletedAtUtc = new DateTime(2026, 10, 2),
            DeletedBy = "tester",
            DeleteReason = "Deleted after rollback"
        });
        db.IvTrxHistories.Add(new IvTrxHistory
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            BatchNo = 88002,
            TrxType = "MR",
            BatchStatus = "POSTED",
            ICode = "ITEM-1",
            TrxDtTime = new DateTime(2026, 10, 1)
        });
        await db.SaveChangesAsync();

        var page = await new CostingDiagnosticService(_factory, new Tenant(), new Access(viewCost: true))
            .SearchAsync(new CostingHealthQuery());

        Assert.DoesNotContain(page.Findings, x => x.Code == CostingFindingCodes.SourceDocumentMissing
            && x.SourceDocumentNo == "88002");
    }

    [Fact]
    public async Task Missing_facts_unsealed_postings_and_broken_reversals_are_reported()
    {
        await AddPostingAsync("MR", "2", isSealed: false);
        await AddPostingAsync("MI", "3", isSealed: true);
        var unsealed = await AddPostingAsync("SP", "4", isSealed: false);
        var host = await AddPostingAsync("MR", "31", isSealed: false);
        var reversalHost = await AddPostingAsync("MR", "32", isSealed: true);
        await AddFactAsync(unsealed, direction: -1, qty: 1m, value: 1m);
        var original = await AddFactAsync(host, direction: 1, qty: 1m, value: 1m);
        await AddFactAsync(reversalHost, direction: -1, qty: 1m, value: 1m, reverses: original);

        var page = await new CostingDiagnosticService(_factory, new Tenant(), new Access(viewCost: true))
            .SearchAsync();

        Assert.Contains(page.Findings, x => x.Code == CostingFindingCodes.UnsealedPosting);
        Assert.Contains(page.Findings, x => x.Code == CostingFindingCodes.HistoryMissingValuation);
        Assert.Contains(page.Findings, x => x.Code == CostingFindingCodes.FactWithoutSealedPosting);
        Assert.Contains(page.Findings, x => x.Code == CostingFindingCodes.ReversalLineageBroken);
    }

    [Fact]
    public async Task Broken_reversals_are_detected_past_initial_valid_reversals_and_for_mismatched_lineage()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var seq = 2000L;
            var now = DateTime.UtcNow;
            var day = new DateTime(2026, 10, 2);
            for (var i = 0; i < 105; i++)
            {
                var origPost = new StockPosting
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = _epochId,
                    PostingSequence = ++seq, RequestId = Guid.NewGuid(), CommandType = "MR",
                    RequestFingerprint = new string('C', 64), SourceModule = "INVENTORY",
                    SourceDocumentType = "MR", SourceDocumentId = $"V{i}", SourceDocumentNo = $"V{i}",
                    DocumentRevision = 1, PostingRole = "PRIMARY", SourceSnapshotJson = "{}",
                    SourceSnapshotHash = new string('D', 64), EffectiveAt = day, BusinessDate = day,
                    PeriodKey = "2026-10", PostedAtUtc = now, PostedBy = "tester", SealedAtUtc = now
                };
                var revPost = new StockPosting
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = _epochId,
                    PostingSequence = ++seq, RequestId = Guid.NewGuid(), CommandType = "MR",
                    RequestFingerprint = new string('C', 64), SourceModule = "INVENTORY",
                    SourceDocumentType = "MR", SourceDocumentId = $"V{i}", SourceDocumentNo = $"V{i}",
                    DocumentRevision = 1, PostingRole = "REVERSAL", SourceSnapshotJson = "{}",
                    SourceSnapshotHash = new string('D', 64), EffectiveAt = day, BusinessDate = day,
                    PeriodKey = "2026-10", PostedAtUtc = now, PostedBy = "tester", SealedAtUtc = now
                };
                db.StockPostings.AddRange(origPost, revPost);
                await db.SaveChangesAsync();
                revPost.ReversesPostingId = origPost.Id;

                var origFact = new StockValuationFact
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = _epochId,
                    StockPostingId = origPost.Id, PostingLineNo = 1, SplitOrdinal = 0, SourceLineId = "1",
                    SourceDocumentType = "MR", SourceDocumentId = $"V{i}", SourceDocumentNo = $"V{i}",
                    EffectiveAt = day, BusinessDate = day, PeriodKey = "2026-10",
                    ItemCode = "ITEM-1", BaseUom = i == 0 ? "ea" : "EA", MovementCode = "MR",
                    Direction = 1, BaseQty = 2m, CostMethod = StockCostMethods.MovingAverage,
                    UnitCost = 5m, CostAmount = 10m, BaseCostAmount = 10m,
                    ValuationSource = StockValuationSources.MovingAverage,
                    ValuationStatus = StockValuationStatuses.Valued, CreatedAtUtc = now, CreatedBy = "tester"
                };
                db.StockValuationFacts.Add(origFact);
                await db.SaveChangesAsync();

                db.StockValuationFacts.Add(new StockValuationFact
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = _epochId,
                    StockPostingId = revPost.Id, PostingLineNo = 1, SplitOrdinal = 0, SourceLineId = "1",
                    SourceDocumentType = "MR", SourceDocumentId = $"V{i}", SourceDocumentNo = $"V{i}",
                    EffectiveAt = day, BusinessDate = day, PeriodKey = "2026-10",
                    ItemCode = "ITEM-1", BaseUom = "EA", MovementCode = "MR",
                    Direction = -1, BaseQty = 2m, CostMethod = StockCostMethods.MovingAverage,
                    UnitCost = 5m, CostAmount = 10m, BaseCostAmount = 10m,
                    ValuationSource = StockValuationSources.MovingAverage,
                    ValuationStatus = StockValuationStatuses.Reversed,
                    ReversesValuationFactId = origFact.Id, CreatedAtUtc = now, CreatedBy = "tester"
                });
            }
            await db.SaveChangesAsync();
        }

        // 1. Unsealed original after 105 valid reversals (dated later so chronological indexes cannot place it first).
        var brokenDay = new DateTime(2026, 10, 3);
        var unsealedHost = await AddPostingAsync("MR", "9001", isSealed: false, effective: brokenDay, sourceDocumentNo: "BROKEN-UNSEALED", sequence: 3001);
        var unsealedRev = await AddPostingAsync("MR", "9002", isSealed: true, effective: brokenDay, sourceDocumentNo: "BROKEN-UNSEALED", sequence: 3002, postingRole: "REVERSAL");
        var unsealedOrig = await AddFactAsync(unsealedHost, direction: 1, qty: 2m, value: 10m, effective: brokenDay, documentNo: "BROKEN-UNSEALED");
        await AddFactAsync(unsealedRev, direction: -1, qty: 2m, value: 10m, reverses: unsealedOrig, effective: brokenDay, documentNo: "BROKEN-UNSEALED");

        // 2. Mismatched CostAmount against a sealed original.
        var amtHost = await AddPostingAsync("MR", "9003", isSealed: true, sourceDocumentNo: "BROKEN-AMT", sequence: 3003);
        var amtRev = await AddPostingAsync("MR", "9004", isSealed: true, sourceDocumentNo: "BROKEN-AMT", sequence: 3004, postingRole: "REVERSAL");
        var amtOrig = await AddFactAsync(amtHost, direction: 1, qty: 2m, value: 10m, documentNo: "BROKEN-AMT");
        await AddFactAsync(amtRev, direction: -1, qty: 2m, value: 7m, reverses: amtOrig, documentNo: "BROKEN-AMT");

        // 3. Same-direction reversal against a sealed original.
        var signHost = await AddPostingAsync("MR", "9005", isSealed: true, sourceDocumentNo: "BROKEN-SIGN", sequence: 3005);
        var signRev = await AddPostingAsync("MR", "9006", isSealed: true, sourceDocumentNo: "BROKEN-SIGN", sequence: 3006, postingRole: "REVERSAL");
        var signOrig = await AddFactAsync(signHost, direction: 1, qty: 2m, value: 10m, documentNo: "BROKEN-SIGN");
        await AddFactAsync(signRev, direction: 1, qty: 2m, value: 10m, reverses: signOrig, documentNo: "BROKEN-SIGN");

        var page = await new CostingDiagnosticService(_factory, new Tenant(), new Access(viewCost: true))
            .SearchAsync(new CostingHealthQuery(FindingCode: CostingFindingCodes.ReversalLineageBroken));

        Assert.Equal(
            new[] { "BROKEN-AMT", "BROKEN-SIGN", "BROKEN-UNSEALED" },
            page.Findings.Select(x => x.SourceDocumentNo).OrderBy(x => x, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task Backdate_impact_finds_open_blocker_past_fifty_reversed_postings_and_signals_overflow()
    {
        var openPost = await AddPostingAsync("MR", "5000", isSealed: true,
            effective: new DateTime(2026, 10, 2), sourceDocumentNo: "MR-OPEN", sequence: 5000);
        await AddFactAsync(openPost, direction: 1, qty: 3m, value: 15m,
            effective: new DateTime(2026, 10, 2), documentNo: "MR-OPEN");

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var seq = 5100L;
            var now = DateTime.UtcNow;
            for (var i = 0; i < 50; i++)
            {
                var when = new DateTime(2026, 10, 3).AddMinutes(i);
                var primary = new StockPosting
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = _epochId,
                    PostingSequence = ++seq, RequestId = Guid.NewGuid(), CommandType = "MR",
                    RequestFingerprint = new string('C', 64), SourceModule = "INVENTORY",
                    SourceDocumentType = "MR", SourceDocumentId = $"REV-{i}", SourceDocumentNo = $"REV-{i}",
                    DocumentRevision = 1, PostingRole = "PRIMARY", SourceSnapshotJson = "{}",
                    SourceSnapshotHash = new string('D', 64), EffectiveAt = when, BusinessDate = when.Date,
                    PeriodKey = "2026-10", PostedAtUtc = now, PostedBy = "tester", SealedAtUtc = now
                };
                db.StockPostings.Add(primary);
                await db.SaveChangesAsync();

                db.StockPostings.Add(new StockPosting
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = _epochId,
                    PostingSequence = ++seq, RequestId = Guid.NewGuid(), CommandType = "MR",
                    RequestFingerprint = new string('C', 64), SourceModule = "INVENTORY",
                    SourceDocumentType = "MR", SourceDocumentId = $"REV-{i}", SourceDocumentNo = $"REV-{i}",
                    DocumentRevision = 1, PostingRole = "REVERSAL", ReversesPostingId = primary.Id,
                    SourceSnapshotJson = "{}", SourceSnapshotHash = new string('D', 64),
                    EffectiveAt = when, BusinessDate = when.Date, PeriodKey = "2026-10",
                    PostedAtUtc = now, PostedBy = "tester", SealedAtUtc = now
                });
                db.StockValuationFacts.Add(new StockValuationFact
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = _epochId,
                    StockPostingId = primary.Id, PostingLineNo = 1, SplitOrdinal = 0, SourceLineId = "1",
                    SourceDocumentType = "MR", SourceDocumentId = $"REV-{i}", SourceDocumentNo = $"REV-{i}",
                    EffectiveAt = when, BusinessDate = when.Date, PeriodKey = "2026-10",
                    ItemCode = "ITEM-1", BaseUom = "EA", MovementCode = "MR", Direction = 1, BaseQty = 1m,
                    CostMethod = StockCostMethods.MovingAverage, UnitCost = 5m, CostAmount = 5m, BaseCostAmount = 5m,
                    ValuationSource = StockValuationSources.MovingAverage,
                    ValuationStatus = StockValuationStatuses.Valued, CreatedAtUtc = now, CreatedBy = "tester"
                });
            }

            // Second item with 51 open later PRIMARY postings to verify overflow guidance.
            for (var i = 0; i < 51; i++)
            {
                var when = new DateTime(2026, 10, 3).AddMinutes(i);
                var primary = new StockPosting
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = _epochId,
                    PostingSequence = ++seq, RequestId = Guid.NewGuid(), CommandType = "MR",
                    RequestFingerprint = new string('C', 64), SourceModule = "INVENTORY",
                    SourceDocumentType = "MR", SourceDocumentId = $"MANY-{i}", SourceDocumentNo = $"MANY-{i}",
                    DocumentRevision = 1, PostingRole = "PRIMARY", SourceSnapshotJson = "{}",
                    SourceSnapshotHash = new string('D', 64), EffectiveAt = when, BusinessDate = when.Date,
                    PeriodKey = "2026-10", PostedAtUtc = now, PostedBy = "tester", SealedAtUtc = now
                };
                db.StockPostings.Add(primary);
                await db.SaveChangesAsync();
                db.StockValuationFacts.Add(new StockValuationFact
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = _epochId,
                    StockPostingId = primary.Id, PostingLineNo = 1, SplitOrdinal = 0, SourceLineId = "1",
                    SourceDocumentType = "MR", SourceDocumentId = $"MANY-{i}", SourceDocumentNo = $"MANY-{i}",
                    EffectiveAt = when, BusinessDate = when.Date, PeriodKey = "2026-10",
                    ItemCode = "ITEM-MANY", BaseUom = "EA", MovementCode = "MR", Direction = 1, BaseQty = 1m,
                    CostMethod = StockCostMethods.MovingAverage, UnitCost = 5m, CostAmount = 5m, BaseCostAmount = 5m,
                    ValuationSource = StockValuationSources.MovingAverage,
                    ValuationStatus = StockValuationStatuses.Valued, CreatedAtUtc = now, CreatedBy = "tester"
                });
            }
            await db.SaveChangesAsync();
        }

        var trace = new CostingTraceService(_factory, new Tenant(), new Access(viewCost: true));
        var impact = await trace.GetBackdateImpactAsync("ITEM-1", new DateTime(2026, 10, 1));
        var openBlocker = Assert.Single(impact.Blockers, x => !x.AlreadyReversed);
        Assert.Equal("MR-OPEN", openBlocker.SourceDocumentNo);
        Assert.Contains("1 later document(s)", impact.Guidance, StringComparison.Ordinal);

        var overflow = await trace.GetBackdateImpactAsync("ITEM-MANY", new DateTime(2026, 10, 1));
        Assert.Equal(50, overflow.Blockers.Count);
        Assert.All(overflow.Blockers, x => Assert.False(x.AlreadyReversed));
        Assert.Contains("50+", overflow.Guidance, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cost_state_mismatches_and_zero_quantity_residue_are_reported()
    {
        var postingId = await AddPostingAsync("MR", "5", isSealed: true);
        await AddFactAsync(postingId, direction: 1, qty: 4m, value: 8m);
        await AddStateAsync(9m, 3m, 1m);
        await AddStateAsync(0m, 1.5m, 0m, item: "ITEM-RESIDUE");

        var page = await new CostingDiagnosticService(_factory, new Tenant(), new Access(viewCost: false))
            .SearchAsync();

        var qty = Assert.Single(page.Findings, x => x.Code == CostingFindingCodes.CostStateQuantityMismatch);
        var value = Assert.Single(page.Findings, x => x.Code == CostingFindingCodes.CostStateValueMismatch && x.ItemCode == "ITEM-1");
        var average = Assert.Single(page.Findings, x => x.Code == CostingFindingCodes.CostStateAverageMismatch && x.ItemCode == "ITEM-1");
        Assert.Contains(page.Findings, x => x.Code == CostingFindingCodes.ZeroQuantityResidue);
        Assert.Null(value.ActualValue);
        Assert.Null(average.ActualValue);
        Assert.False(page.MonetaryValuesVisible);
        Assert.Equal(4m, qty.ExpectedQty);
        Assert.Equal(9m, qty.ActualQty);
    }

    [Fact]
    public async Task View_price_does_not_reveal_cost()
    {
        var postingId = await AddPostingAsync("MR", "6", isSealed: true);
        await AddFactAsync(postingId, direction: 1, qty: 2m, value: 9m);
        await AddStateAsync(2m, 4m, 2m);

        var page = await new CostingDiagnosticService(_factory, new Tenant(), new Access(viewCost: false, viewPrice: true))
            .SearchAsync(new CostingHealthQuery("ITEM-1"));

        Assert.False(page.MonetaryValuesVisible);
        Assert.All(page.Findings, x => Assert.Null(x.ActualValue));
        Assert.All(page.Findings, x => Assert.Null(x.ExpectedValue));
    }

    [Fact]
    public async Task Cross_epoch_facts_skip_the_cost_state_rebuild()
    {
        long retiredId;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var retired = new StockLedgerEpoch
            {
                CompanyCode = "DEMO", BranchCode = "HQ", EffectiveFrom = new DateTime(2026, 1, 1),
                Version = 2, Status = StockLedgerEpochStatuses.Retired,
                MigrationBatchId = Guid.NewGuid(), ReconciliationManifestHash = new string('B', 64)
            };
            db.StockLedgerEpochs.Add(retired);
            await db.SaveChangesAsync();
            retiredId = retired.Id;
        }

        var retiredPosting = await AddPostingAsync("MR", "7", isSealed: true, epochId: retiredId);
        var activePosting = await AddPostingAsync("MR", "8", isSealed: true);
        await AddFactAsync(retiredPosting, direction: 1, qty: 1m, value: 1m, epochId: retiredId);
        await AddFactAsync(activePosting, direction: 1, qty: 1m, value: 1m);
        await AddStateAsync(99m, 99m, 1m);

        var page = await new CostingDiagnosticService(_factory, new Tenant(), new Access(viewCost: true))
            .SearchAsync();

        Assert.Equal(CostingEpochCoverage.UnresolvedCrossEpoch, page.EpochCoverage);
        Assert.Contains(page.Findings, x => x.Code == CostingFindingCodes.EpochCoverage);
        Assert.DoesNotContain(page.Findings, x => x.Code == CostingFindingCodes.CostStateQuantityMismatch);
    }

    [Theory]
    [InlineData("invoice lookup")]
    [InlineData("gross profit")]
    [InlineData("cost proof")]
    public async Task Sales_cost_readers_refuse_sealed_facts_from_an_inactive_epoch(string reader)
    {
        long preparedId;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var prepared = new StockLedgerEpoch
            {
                CompanyCode = "DEMO", BranchCode = "HQ", EffectiveFrom = new DateTime(2026, 10, 1),
                Version = 2, Status = StockLedgerEpochStatuses.Prepared,
                MigrationBatchId = Guid.NewGuid(), ReconciliationManifestHash = new string('B', 64)
            };
            db.StockLedgerEpochs.Add(prepared);
            var invoice = new SaInvoice
            {
                CompanyCode = "DEMO", BranchCode = "HQ", InvNo = "INV-EPOCH", DoNo = "INV-EPOCH",
                CustCode = "CUST-1", InvDate = new DateTime(2026, 10, 3), Status = "POSTED", CurrRate = 1m
            };
            invoice.Details.Add(new SaInvoiceDetail
            {
                CompanyCode = "DEMO", BranchCode = "HQ", InvNo = "INV-EPOCH", Line = 1,
                ICode = "ITEM-1", Qty = 2m, StdQty = 2m, StdUom = "EA", StockControl = true,
                LinkDo = false, DoNo = string.Empty, SoNo = string.Empty, NetAmount = 20m, LocalAmount = 20m
            });
            invoice.Details.Add(new SaInvoiceDetail
            {
                CompanyCode = "DEMO", BranchCode = "HQ", InvNo = "INV-EPOCH", Line = 2,
                ICode = "SERVICE", Qty = 1m, StdQty = 1m, StdUom = "EA", StockControl = false,
                LinkDo = false, DoNo = string.Empty, SoNo = string.Empty, NetAmount = 8m, LocalAmount = 8m
            });
            db.SaInvoices.Add(invoice);
            await db.SaveChangesAsync();
            preparedId = prepared.Id;
        }
        var posting = await AddPostingAsync("SA_INVOICE", "INV-EPOCH", isSealed: true,
            epochId: preparedId, sourceDocumentNo: "INV-EPOCH", sequence: 201);
        await AddFactAsync(posting, direction: -1, qty: 2m, value: 6m, epochId: preparedId,
            documentType: "SA_INVOICE", documentNo: "INV-EPOCH", line: "1");

        if (reader == "invoice lookup")
        {
            var result = await new StockValuationQueryService(_factory, new Tenant()).GetInvoiceCogsAsync("INV-EPOCH");
            Assert.False(result.IsFullyResolved);
            Assert.Equal(0m, result.TotalCogs);
            Assert.False(Assert.Single(result.Lines).IsResolved);
        }
        else if (reader == "gross profit")
        {
            var page = await new SalesGrossProfitInquiryService(_factory, new Tenant())
                .SearchAsync(new SalesGrossProfitInquiryQuery { InvoiceNo = "INV-EPOCH" });
            var stockLine = Assert.Single(page.Rows, x => x.InvoiceLine == 1);
            Assert.False(stockLine.CogsResolved);
            Assert.Null(stockLine.Cogs);
            Assert.Null(stockLine.GrossProfit);
            var serviceLine = Assert.Single(page.Rows, x => x.InvoiceLine == 2);
            Assert.True(serviceLine.CogsResolved);
            Assert.Equal(0m, serviceLine.Cogs);
            Assert.Equal((1, 1), (page.Totals.ResolvedLineCount, page.Totals.UnresolvedLineCount));
        }
        else
        {
            var proof = await new CostingDiagnosticService(_factory, new Tenant(), new Access(viewCost: true))
                .ProveInvoiceCogsAsync("INV-EPOCH");
            Assert.False(proof.IsFullyProven);
            Assert.Contains("epoch", proof.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(proof.Lines);
        }
    }

    [Fact]
    public async Task Invoice_cogs_requires_exact_owner_line_and_quantity()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var invoice = new SaInvoice
            {
                CompanyCode = "DEMO", BranchCode = "HQ", InvNo = "INV-1", DoNo = "INV-1",
                CustCode = "CUST-1", InvDate = new DateTime(2026, 10, 3), Status = "POSTED"
            };
            invoice.Details.Add(new SaInvoiceDetail
            {
                CompanyCode = "DEMO", BranchCode = "HQ", InvNo = "INV-1", Line = 1,
                ICode = "ITEM-1", Qty = 2m, StdQty = 2m, StdUom = "EA", StockControl = true,
                LinkDo = false, DoNo = string.Empty, SoNo = string.Empty
            });
            invoice.Details.Add(new SaInvoiceDetail
            {
                CompanyCode = "DEMO", BranchCode = "HQ", InvNo = "INV-1", Line = 2,
                ICode = "ITEM-1", Qty = 5m, StdQty = 5m, StdUom = "EA", StockControl = true,
                LinkDo = true, DoNo = "DO-1", DoLine = 4, SoNo = string.Empty
            });
            db.SaInvoices.Add(invoice);
            await db.SaveChangesAsync();
        }

        var direct = await AddPostingAsync("SP", "9", isSealed: true);
        var delivery = await AddPostingAsync("SP", "10", isSealed: true);
        await AddFactAsync(direct, direction: -1, qty: 2m, value: 6m, documentType: "SA_INVOICE", documentNo: "INV-1", line: "1", split: 0);
        await AddFactAsync(delivery, direction: -1, qty: 1m, value: 3m, documentType: "SA_DO", documentNo: "DO-1", line: "4", split: 0);
        await AddFactAsync(direct, direction: -1, qty: 5m, value: 15m, documentType: "SA_INVOICE", documentNo: "INV-1", line: "9", split: 1);

        var proof = await new CostingDiagnosticService(_factory, new Tenant(), new Access(viewCost: true))
            .ProveInvoiceCogsAsync("INV-1");

        Assert.False(proof.IsFullyProven);
        Assert.True(Assert.Single(proof.Lines, x => x.InvoiceLine == 1).QuantityProven);
        var ambiguous = Assert.Single(proof.Lines, x => x.InvoiceLine == 2);
        Assert.False(ambiguous.QuantityProven);
        Assert.Equal("LEGACY_OR_AMBIGUOUS_COGS_LINEAGE", ambiguous.Lineage);
        Assert.Equal(1m, ambiguous.ActualQty);
        Assert.Contains(proof.Findings, x => x.Code == CostingFindingCodes.SalesCogsLineageIncomplete);
    }

    [Fact]
    public async Task Invoice_cogs_proof_pro_rates_partially_billed_linked_do_and_rejects_overbilled_do()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var inv1 = new SaInvoice
            {
                CompanyCode = "DEMO", BranchCode = "HQ", InvNo = "INV-P1", DoNo = "DO-P1",
                CustCode = "CUST-1", InvDate = new DateTime(2026, 10, 3), Status = "POSTED"
            };
            inv1.Details.Add(new SaInvoiceDetail
            {
                CompanyCode = "DEMO", BranchCode = "HQ", InvNo = "INV-P1", Line = 1,
                ICode = "ITEM-1", Qty = 4m, StdQty = 4m, StdUom = "EA", StockControl = true,
                LinkDo = true, DoNo = "DO-P1", DoLine = 1, SoNo = string.Empty
            });
            var inv2 = new SaInvoice
            {
                CompanyCode = "DEMO", BranchCode = "HQ", InvNo = "INV-P2", DoNo = "DO-P1",
                CustCode = "CUST-1", InvDate = new DateTime(2026, 10, 3), Status = "POSTED"
            };
            inv2.Details.Add(new SaInvoiceDetail
            {
                CompanyCode = "DEMO", BranchCode = "HQ", InvNo = "INV-P2", Line = 1,
                ICode = "ITEM-1", Qty = 6m, StdQty = 6m, StdUom = "EA", StockControl = true,
                LinkDo = true, DoNo = "DO-P1", DoLine = 1, SoNo = string.Empty
            });
            db.SaInvoices.AddRange(inv1, inv2);
            await db.SaveChangesAsync();
        }

        var delivery = await AddPostingAsync("SP", "99", isSealed: true);
        await AddFactAsync(delivery, direction: -1, qty: 10m, value: 30m, documentType: "SA_DO", documentNo: "DO-P1", line: "1", split: 0);

        var service = new CostingDiagnosticService(_factory, new Tenant(), new Access(viewCost: true));
        var missingDelivery = await service.ProveInvoiceCogsAsync("INV-P1");
        Assert.False(missingDelivery.IsFullyProven);
        Assert.Contains(missingDelivery.Findings, x => x.Code == CostingFindingCodes.SalesCogsLineageIncomplete);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var order = new SaDo
            {
                CompanyCode = "DEMO", BranchCode = "HQ", DoNo = "DO-P1",
                DoDate = new DateTime(2026, 10, 3), Status = "POSTED", CustCode = "CUST-1"
            };
            order.Details.Add(new SaDoDetail
            {
                CompanyCode = "DEMO", BranchCode = "HQ", DoNo = "DO-P1", Line = 1,
                ICode = "ITEM-1", Qty = 10m, StdQty = 10m, StockControl = true
            });
            db.SaDos.Add(order);
            await db.SaveChangesAsync();
        }
        var p1 = await service.ProveInvoiceCogsAsync("INV-P1");
        var p2 = await service.ProveInvoiceCogsAsync("INV-P2");
        Assert.True(p1.IsFullyProven);
        Assert.True(p2.IsFullyProven);
        Assert.Equal("PROVEN_PARTIAL_DO", Assert.Single(p1.Lines).Lineage);
        Assert.Equal(12m, Assert.Single(p1.Lines).Cogs);
        Assert.Equal(18m, Assert.Single(p2.Lines).Cogs);
        Assert.Empty(p1.Findings);
        Assert.Empty(p2.Findings);

        await using (var db = await _factory.CreateDbContextAsync())
            await db.SaDoDetails.Where(x => x.DoNo == "DO-P1" && x.Line == 1)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.StdQty, 11m));
        Assert.False((await service.ProveInvoiceCogsAsync("INV-P1")).IsFullyProven);
        await using (var db = await _factory.CreateDbContextAsync())
            await db.SaDoDetails.Where(x => x.DoNo == "DO-P1" && x.Line == 1)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.StdQty, 10m));

        // Over-billing the DO (4 + 6 + 2 = 12 > 10 shipped) must fail closed.
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var inv3 = new SaInvoice
            {
                CompanyCode = "DEMO", BranchCode = "HQ", InvNo = "INV-P3", DoNo = "DO-P1",
                CustCode = "CUST-1", InvDate = new DateTime(2026, 10, 3), Status = "POSTED"
            };
            inv3.Details.Add(new SaInvoiceDetail
            {
                CompanyCode = "DEMO", BranchCode = "HQ", InvNo = "INV-P3", Line = 1,
                ICode = "ITEM-1", Qty = 2m, StdQty = 2m, StdUom = "EA", StockControl = true,
                LinkDo = true, DoNo = "DO-P1", DoLine = 1, SoNo = string.Empty
            });
            db.SaInvoices.Add(inv3);
            await db.SaveChangesAsync();
        }

        var overbilled = await service.ProveInvoiceCogsAsync("INV-P1");
        Assert.False(overbilled.IsFullyProven);
        Assert.Equal("LEGACY_OR_AMBIGUOUS_COGS_LINEAGE", Assert.Single(overbilled.Lines).Lineage);
        Assert.Contains(overbilled.Findings, x => x.Code == CostingFindingCodes.SalesCogsLineageIncomplete);
    }

    [Fact]
    public async Task Invoice_cogs_proof_rejects_draft_and_archived_invoices()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var delivery = new SaDo
            {
                CompanyCode = "DEMO", BranchCode = "HQ", DoNo = "DO-ST1",
                DoDate = new DateTime(2026, 10, 3), Status = "POSTED", CustCode = "CUST-1"
            };
            delivery.Details.Add(new SaDoDetail
            {
                CompanyCode = "DEMO", BranchCode = "HQ", DoNo = "DO-ST1", Line = 1,
                ICode = "ITEM-1", Qty = 6m, StdQty = 6m, StockControl = true
            });
            var draft = new SaInvoice
            {
                CompanyCode = "DEMO", BranchCode = "HQ", InvNo = "INV-DRAFT", DoNo = "DO-ST1",
                CustCode = "CUST-1", InvDate = new DateTime(2026, 10, 3), Status = "NEW"
            };
            draft.Details.Add(new SaInvoiceDetail
            {
                CompanyCode = "DEMO", BranchCode = "HQ", InvNo = "INV-DRAFT", Line = 1,
                ICode = "ITEM-1", Qty = 2m, StdQty = 2m, StdUom = "EA", StockControl = true,
                LinkDo = true, DoNo = "DO-ST1", DoLine = 1, SoNo = string.Empty
            });
            var archived = new SaInvoice
            {
                CompanyCode = "DEMO", BranchCode = "HQ", InvNo = "INV-ARCH", DoNo = "DO-ST1",
                CustCode = "CUST-1", InvDate = new DateTime(2026, 10, 3), Status = "POSTED",
                DeletedAtUtc = new DateTime(2026, 10, 4, 0, 0, 0, DateTimeKind.Utc)
            };
            archived.Details.Add(new SaInvoiceDetail
            {
                CompanyCode = "DEMO", BranchCode = "HQ", InvNo = "INV-ARCH", Line = 1,
                ICode = "ITEM-1", Qty = 2m, StdQty = 2m, StdUom = "EA", StockControl = true,
                LinkDo = true, DoNo = "DO-ST1", DoLine = 1, SoNo = string.Empty
            });
            var nonStockDraft = new SaInvoice
            {
                CompanyCode = "DEMO", BranchCode = "HQ", InvNo = "INV-NS-DRAFT", DoNo = string.Empty,
                CustCode = "CUST-1", InvDate = new DateTime(2026, 10, 3), Status = "NEW"
            };
            db.SaDos.Add(delivery);
            db.SaInvoices.AddRange(draft, archived, nonStockDraft);
            await db.SaveChangesAsync();
        }

        var posting = await AddPostingAsync("SP", "105", isSealed: true);
        await AddFactAsync(posting, direction: -1, qty: 6m, value: 60m, documentType: "SA_DO", documentNo: "DO-ST1", line: "1", split: 0);

        var service = new CostingDiagnosticService(_factory, new Tenant(), new Access(viewCost: true));
        foreach (var invNo in new[] { "INV-DRAFT", "INV-ARCH" })
        {
            var proof = await service.ProveInvoiceCogsAsync(invNo);
            Assert.Null(proof.Error);
            Assert.False(proof.IsFullyProven, $"Unposted or archived invoice {invNo} must not pass COGS proof.");
            var line = Assert.Single(proof.Lines);
            Assert.False(line.QuantityProven);
            Assert.Equal(0m, line.Cogs);
            Assert.Equal("INVOICE_NOT_POSTED", line.Lineage);
            Assert.Contains(proof.Findings, x => x.Code == CostingFindingCodes.SalesCogsLineageIncomplete);
        }

        var nonStockProof = await service.ProveInvoiceCogsAsync("INV-NS-DRAFT");
        Assert.Null(nonStockProof.Error);
        Assert.False(nonStockProof.IsFullyProven, "A NEW invoice without stock lines must still fail active-invoice proof.");
        Assert.Contains(nonStockProof.Findings, x => x.Code == CostingFindingCodes.SalesCogsLineageIncomplete);
    }

    [Fact]
    public async Task Trace_keeps_the_branch_item_pool_and_uses_an_opening_anchor()
    {
        var first = await AddPostingAsync("MR", "11", isSealed: true, effective: new DateTime(2026, 10, 1));
        var second = await AddPostingAsync("MR", "12", isSealed: true, effective: new DateTime(2026, 10, 2));
        await AddFactAsync(first, direction: 1, qty: 10m, value: 20m, warehouse: "MAIN", effective: new DateTime(2026, 10, 1));
        await AddFactAsync(second, direction: 1, qty: 5m, value: 10m, warehouse: "OTHER", effective: new DateTime(2026, 10, 2));

        var page = await new CostingTraceService(_factory, new Tenant(), new Access(viewCost: true))
            .GetItemTimelineAsync(new CostingTraceQuery("ITEM-1", From: new DateTime(2026, 10, 2), WarehouseCode: "OTHER"));

        Assert.Equal(10m, page.Anchor.OpeningQty);
        Assert.Equal(20m, page.Anchor.OpeningValue);
        var line = Assert.Single(page.Lines);
        Assert.Equal("OTHER", line.WarehouseCode);
        Assert.Equal(15m, line.QuantityAfter);
        Assert.Equal(30m, line.InventoryValueAfter);
    }

    [Fact]
    public async Task Trace_orders_by_effective_date_so_out_of_sequence_facts_do_not_corrupt_anchor_or_window()
    {
        var oct20 = await AddPostingAsync("MR", "101", isSealed: true, effective: new DateTime(2026, 10, 20, 10, 0, 0));
        var oct25 = await AddPostingAsync("MR", "102", isSealed: true, effective: new DateTime(2026, 10, 25, 10, 0, 0));
        var oct05 = await AddPostingAsync("MR", "103", isSealed: true, effective: new DateTime(2026, 10, 5, 10, 0, 0));
        var oct15 = await AddPostingAsync("MR", "104", isSealed: true, effective: new DateTime(2026, 10, 15, 10, 0, 0));
        await AddFactAsync(oct20, direction: 1, qty: 10m, value: 100m, warehouse: "MAIN", effective: new DateTime(2026, 10, 20, 10, 0, 0));
        await AddFactAsync(oct25, direction: 1, qty: 2m, value: 20m, warehouse: "MAIN", effective: new DateTime(2026, 10, 25, 10, 0, 0));
        await AddFactAsync(oct05, direction: 1, qty: 5m, value: 50m, warehouse: "MAIN", effective: new DateTime(2026, 10, 5, 10, 0, 0));
        await AddFactAsync(oct15, direction: 1, qty: 4m, value: 40m, warehouse: "MAIN", effective: new DateTime(2026, 10, 15, 10, 0, 0));

        var service = new CostingTraceService(_factory, new Tenant(), new Access(viewCost: true));
        // Date-only To (midnight from DxDateEdit) includes same-day timed postings and excludes post-window Oct 25.
        var page = await service.GetItemTimelineAsync(new CostingTraceQuery(
            "ITEM-1", From: new DateTime(2026, 10, 10), To: new DateTime(2026, 10, 20)));

        Assert.Equal(5m, page.Anchor.OpeningQty);
        Assert.Equal(50m, page.Anchor.OpeningValue);
        Assert.Equal(10m, page.Anchor.OpeningAverage);
        Assert.Equal(2, page.Lines.Count);
        Assert.Equal(new DateTime(2026, 10, 15, 10, 0, 0), page.Lines[0].EffectiveAt);
        Assert.Equal(9m, page.Lines[0].QuantityAfter);
        Assert.Equal(90m, page.Lines[0].InventoryValueAfter);
        Assert.Equal(new DateTime(2026, 10, 20, 10, 0, 0), page.Lines[1].EffectiveAt);
        Assert.Equal(19m, page.Lines[1].QuantityAfter);
        Assert.Equal(190m, page.Lines[1].InventoryValueAfter);

        // An explicit non-midnight timestamp To remains an exact upper bound.
        var exact = await service.GetItemTimelineAsync(new CostingTraceQuery(
            "ITEM-1", From: new DateTime(2026, 10, 10), To: new DateTime(2026, 10, 20, 9, 0, 0)));
        var onlyOct15 = Assert.Single(exact.Lines);
        Assert.Equal(new DateTime(2026, 10, 15, 10, 0, 0), onlyOct15.EffectiveAt);
        Assert.Equal(9m, onlyOct15.QuantityAfter);
    }

    [Fact]
    public async Task Health_date_only_to_filter_includes_same_day_timed_postings_and_preserves_exact_timestamps()
    {
        await AddPostingAsync("MR", "201", isSealed: false, effective: new DateTime(2026, 10, 15, 14, 30, 0));
        await AddPostingAsync("MR", "202", isSealed: false, effective: new DateTime(2026, 10, 16, 8, 0, 0));

        var service = new CostingDiagnosticService(_factory, new Tenant(), new Access(viewCost: true));
        var sameDay = await service.SearchAsync(new CostingHealthQuery(
            From: new DateTime(2026, 10, 15),
            To: new DateTime(2026, 10, 15),
            FindingCode: CostingFindingCodes.UnsealedPosting));
        Assert.Equal("201", Assert.Single(sameDay.Findings).SourceDocumentNo);

        var exactBefore = await service.SearchAsync(new CostingHealthQuery(
            From: new DateTime(2026, 10, 15),
            To: new DateTime(2026, 10, 15, 12, 0, 0),
            FindingCode: CostingFindingCodes.UnsealedPosting));
        Assert.Empty(exactBefore.Findings);
    }

    [Fact]
    public async Task Resolver_routes_sales_returns_and_receipts_from_stored_evidence()
    {
        var invoice = await AddPostingAsync("SP", "21", isSealed: true);
        var delivery = await AddPostingAsync("SP", "22", isSealed: true);
        var directReturn = await AddPostingAsync("CR", "23", isSealed: true);
        var creditReturn = await AddPostingAsync("CR", "24", isSealed: true);
        var directVendor = await AddPostingAsync("VR", "25", isSealed: true);
        var purchaseReturn = await AddPostingAsync("VR", "26", isSealed: true);
        var receipt = await AddPostingAsync("GR", "27", isSealed: true);
        var nonStock = await AddPostingAsync("NG", "28", isSealed: true);
        var forceClosed = await AddPostingAsync("SP", "29", isSealed: true);
        var linkedIssue = await AddPostingAsync("IP", "30", isSealed: true, productionLink: true);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvTrxHistories.AddRange(
                History(21, IvTrxTypes.SalesOut, invNo: "INV-21"),
                History(22, IvTrxTypes.SalesOut, doNo: "DO-22", invNo: "INV-22"));
            db.IvTrxBatches.AddRange(
                Batch(23, IvTrxTypes.CustomerReturn, "ADJ-23"),
                Batch(24, IvTrxTypes.CustomerReturn, "CN/CN-24"),
                Batch(29, IvTrxTypes.SalesOut, "DO/DO-29", forceClosed: true));
            db.SaCdns.Add(new SaCdn
            {
                CompanyCode = "DEMO", BranchCode = "HQ", DocNo = "CN-24",
                DocDate = new DateTime(2026, 10, 2), Status = "POSTED", Type = "CN",
                CustCode = "CUST-1", ReturnStock = true, RowVersion = [1]
            });
            db.PoCdns.Add(new PoCdn
            {
                CompanyCode = "DEMO", BranchCode = "HQ", DocNo = "PCN-26",
                DocDate = new DateTime(2026, 10, 2), Status = "POSTED", Type = "PCN",
                VendorCode = "VEND-1", ReturnStock = true, VrBatchNo = 26, RowVersion = [1]
            });
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF;");
            db.ProductionPostingLinks.Add(new ErpWeb.Model.Entities.Production.ProductionPostingLink
            {
                CompanyCode = "DEMO", BranchCode = "HQ", CommandType = "MATERIAL_ISSUE_POST",
                PostingRequestId = "req-30", WorkOrderId = 1, ProductionDocumentType = "MATERIAL_ISSUE",
                ProductionDocumentNo = "MI-30", InventoryBatchNo = 30, Status = "Succeeded",
                CreatedDate = DateTime.UtcNow, CreatedBy = "tester"
            });
            await db.SaveChangesAsync();
        }

        var resolver = new CostingRepairOwnershipResolver(_factory, new Tenant());
        Assert.Equal(CostingRepairOwnerTypes.SalesInvoice, (await Resolve(resolver, invoice)).Owner!.OwnerType);
        Assert.Equal(CostingRepairOwnerTypes.SalesDeliveryOrder, (await Resolve(resolver, delivery)).Owner!.OwnerType);
        Assert.Equal(CostingRepairOwnerTypes.CustomerReturn, (await Resolve(resolver, directReturn)).Owner!.OwnerType);
        Assert.Equal(CostingRepairOwnerTypes.SalesCreditNote, (await Resolve(resolver, creditReturn)).Owner!.OwnerType);
        Assert.Equal(CostingRepairOwnerTypes.VendorReturn, (await Resolve(resolver, directVendor)).Owner!.OwnerType);
        Assert.Equal(CostingRepairOwnerTypes.PurchaseCreditNote, (await Resolve(resolver, purchaseReturn)).Owner!.OwnerType);
        Assert.Equal(CostingRepairOwnerTypes.PurchaseGoodsReceipt, (await Resolve(resolver, receipt)).Owner!.OwnerType);
        Assert.Equal(CostingRepairOwnerTypes.PurchaseGoodsReceipt, (await Resolve(resolver, nonStock)).Owner!.OwnerType);
        Assert.False((await Resolve(resolver, forceClosed)).IsProven);
        Assert.Equal(CostingRepairOwnerTypes.ProductionMaterialIssue, (await Resolve(resolver, linkedIssue)).Owner!.OwnerType);
    }

    [Fact]
    public async Task Stale_preview_does_not_call_the_module_adapter()
    {
        var postingId = await AddPostingAsync("MR", "40", isSealed: true);
        var adapter = new RecordingAdapter();
        var access = new Access(viewCost: true);
        var planner = new CostingRepairPlanner(
            _factory, new Tenant(), access, new CostingRepairOwnershipResolver(_factory, new Tenant()), [adapter]);
        var plan = await planner.PlanAsync(postingId);
        Assert.True(plan.CanRepair);

        var service = new CostingRepairService(
            _factory, new Tenant(), access, planner, [adapter]);
        var stale = await service.ExecuteReverseAsync(postingId, "not-the-preview", "operator reason");
        Assert.True(stale.Stale);
        Assert.Equal(0, adapter.Calls);

        var executed = await service.ExecuteReverseAsync(postingId, plan.PreviewHash, "operator reason");
        Assert.Equal("REPLAN_REQUIRED", executed.Status);
        Assert.Equal(1, adapter.Calls);
        await using var db = await _factory.CreateDbContextAsync();
        var events = await db.CostingRepairAuditEvents.OrderBy(x => x.Sequence).ToListAsync();
        Assert.Equal(["STEP_PREPARED", "STEP_FAILED"], events.Select(x => x.EventType).ToArray());
    }

    [Fact]
    public async Task Posting_repair_planner_refuses_ambiguous_or_inactive_ledger_epochs()
    {
        var postingId = await AddPostingAsync("MR", "41", isSealed: true);
        var adapter = new RecordingAdapter();
        var access = new Access(viewCost: true);
        var planner = new CostingRepairPlanner(
            _factory, new Tenant(), access, new CostingRepairOwnershipResolver(_factory, new Tenant()), [adapter]);

        long retiredId;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            // Empty retired epoch must not block a healthy active-epoch reversal plan.
            var retired = new StockLedgerEpoch
            {
                CompanyCode = "DEMO", BranchCode = "HQ", EffectiveFrom = new DateTime(2026, 9, 1),
                Version = 2, Status = StockLedgerEpochStatuses.Retired,
                MigrationBatchId = Guid.NewGuid(), ReconciliationManifestHash = new string('B', 64)
            };
            db.StockLedgerEpochs.Add(retired);
            await db.SaveChangesAsync();
            retiredId = retired.Id;
        }

        var healthyPlan = await planner.PlanAsync(postingId);
        Assert.True(healthyPlan.CanRepair);

        // Sealed valuation fact in the retired epoch -> cross-epoch ambiguity blocks plan and execution.
        var retiredPost = await AddPostingAsync("MR", "42", isSealed: true, epochId: retiredId, sequence: 42);
        await AddFactAsync(retiredPost, direction: 1, qty: 1m, value: 5m, epochId: retiredId);

        var crossPlan = await planner.PlanAsync(postingId);
        Assert.False(crossPlan.CanRepair);
        Assert.Contains("epoch", crossPlan.BlockingReason ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        var service = new CostingRepairService(_factory, new Tenant(), access, planner, [adapter]);
        var exec = await service.ExecuteReverseAsync(postingId, healthyPlan.PreviewHash, "operator reason");
        Assert.False(exec.Succeeded);
        Assert.Equal(0, adapter.Calls);

        // Retire the active epoch too (0 active epochs remain) -> still blocked.
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await db.StockLedgerEpochs.Where(x => x.Id == _epochId)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.Status, StockLedgerEpochStatuses.Retired));
        }
        var noActivePlan = await planner.PlanAsync(postingId);
        Assert.False(noActivePlan.CanRepair);
        Assert.Contains("epoch", noActivePlan.BlockingReason ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Production_preview_adapter_does_not_offer_execution()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF;");
            db.ProductionPostingLinks.Add(new ErpWeb.Model.Entities.Production.ProductionPostingLink
            {
                CompanyCode = "DEMO", BranchCode = "HQ", CommandType = "MATERIAL_ISSUE_POST",
                PostingRequestId = "req-41", WorkOrderId = 1, ProductionDocumentType = "MATERIAL_ISSUE",
                ProductionDocumentNo = "41", InventoryBatchNo = 41, Status = "Succeeded",
                CreatedDate = DateTime.UtcNow, CreatedBy = "tester"
            });
            await db.SaveChangesAsync();
        }
        var postingId = await AddPostingAsync("IP", "90041", isSealed: true, sourceDocumentNo: "41", sequence: 41);
        var planner = new CostingRepairPlanner(
            _factory, new Tenant(), new Access(viewCost: true),
            new CostingRepairOwnershipResolver(_factory, new Tenant()),
            [new ProductionMaterialIssueRepairAdapter()]);
        var plan = await planner.PlanAsync(postingId);
        Assert.False(plan.CanRepair);
        Assert.Contains("preview-only", plan.BlockingReason, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(StockLedgerEpochStatuses.Prepared)]
    [InlineData(StockLedgerEpochStatuses.Retired)]
    public async Task Replay_preflight_refuses_inactive_epoch_with_sealed_valuation_facts(string inactiveStatus)
    {
        var diagnostics = new CostingDiagnosticService(_factory, new Tenant(), new Access(viewCost: true));
        long inactiveId;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var inactive = new StockLedgerEpoch
            {
                CompanyCode = "DEMO", BranchCode = "HQ", EffectiveFrom = new DateTime(2026, 10, 1),
                Version = 2, Status = inactiveStatus, MigrationBatchId = Guid.NewGuid(),
                ReconciliationManifestHash = new string('B', 64)
            };
            db.StockLedgerEpochs.Add(inactive);
            await db.SaveChangesAsync();
            inactiveId = inactive.Id;
        }

        Assert.True((await diagnostics.CheckReplayReadinessAsync()).IsReadyForReplay);
        var posting = await AddPostingAsync("MR", "201", isSealed: true, epochId: inactiveId, sequence: 201);
        await AddFactAsync(posting, direction: 1, qty: 2m, value: 6m, epochId: inactiveId);

        var report = await diagnostics.CheckReplayReadinessAsync();
        Assert.False(report.IsReadyForReplay);
        Assert.Contains(report.Findings, finding => finding.Code == ReplayPreflightFindingCodes.UnresolvedCrossEpoch);
    }

    [Fact]
    public async Task Replay_preflight_blocks_legacy_counts_unsealed_postings_and_invalid_bases_and_passes_clean_v2_branch()
    {
        var diagnostics = new CostingDiagnosticService(_factory, new Tenant(), new Access(viewCost: true));
        var clean = await diagnostics.CheckReplayReadinessAsync();
        Assert.True(clean.IsReadyForReplay);
        Assert.Empty(clean.Findings);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF;");
            await db.Database.ExecuteSqlRawAsync("PRAGMA ignore_check_constraints = ON;");
            db.IvPeriodCloseHdrs.Add(new IvPeriodCloseHdr
            {
                CompanyCode = "DEMO", BranchCode = "HQ",
                PeriodFrom = new DateTime(2026, 9, 1), PeriodTo = new DateTime(2026, 9, 30),
                Status = IvPeriodCloseStatuses.Closed, ClosedBy = "tester", ClosedOn = new DateTime(2026, 9, 30)
            });
            var closedLegacy = new IvStockCountHdr
            {
                CompanyCode = "DEMO", BranchCode = "HQ", CountNo = "SC-CLOSED",
                CountDate = new DateTime(2026, 9, 15), Status = IvStockCountStatuses.Posted,
                CreatedBy = "tester", CreatedDate = DateTime.UtcNow, RowVersion = [1]
            };
            closedLegacy.Lines.Add(new IvStockCountLine
            {
                LineNumber = 1, BalLocId = 1, ICode = "ITEM1", WHCode = "MAIN", LocCode = "BIN1",
                IStatus = "ACTIVE", StdUom = "EA", SystemQty = 5m, PhysicalQty = 5m, RowVersion = [1]
            });

            var legacyZero = new IvStockCountHdr
            {
                CompanyCode = "DEMO", BranchCode = "HQ", CountNo = "SC-LEGACY-ZERO",
                CountDate = new DateTime(2026, 10, 5), Status = IvStockCountStatuses.Posted,
                PostedBatchNo = null, CreatedBy = "tester", CreatedDate = DateTime.UtcNow, RowVersion = [1]
            };
            legacyZero.Lines.Add(new IvStockCountLine
            {
                LineNumber = 1, BalLocId = 1, ICode = "ITEM1", WHCode = "MAIN", LocCode = "BIN1",
                IStatus = "ACTIVE", StdUom = "EA", SystemQty = 5m, PhysicalQty = 5m, RowVersion = [1]
            });

            var legacyVar = new IvStockCountHdr
            {
                CompanyCode = "DEMO", BranchCode = "HQ", CountNo = "SC-LEGACY-VAR",
                CountDate = new DateTime(2026, 10, 6), Status = IvStockCountStatuses.Posted,
                PostedBatchNo = 9001, CreatedBy = "tester", CreatedDate = DateTime.UtcNow, RowVersion = [1]
            };
            legacyVar.Lines.Add(new IvStockCountLine
            {
                LineNumber = 1, BalLocId = 1, ICode = "ITEM1", WHCode = "MAIN", LocCode = "BIN1",
                IStatus = "ACTIVE", StdUom = "EA", SystemQty = 5m, PhysicalQty = 6m, RowVersion = [1]
            });

            var expiredRev = new ItemStandardCostRevision
            {
                CompanyCode = "DEMO", BranchCode = "HQ", ItemCode = "ITEM1", Revision = 1,
                EffectiveFrom = new DateTime(2026, 10, 1), EffectiveTo = new DateTime(2026, 10, 10),
                TotalStandardCost = 4m, Status = ItemStandardCostRevisionStatuses.Approved,
                CreatedAtUtc = DateTime.UtcNow, CreatedBy = "tester"
            };
            db.ItemStandardCostRevisions.Add(expiredRev);
            var v2Bad = new IvStockCountHdr
            {
                CompanyCode = "DEMO", BranchCode = "HQ", CountNo = "SC-V2-BAD",
                CountDate = new DateTime(2026, 10, 10), Status = IvStockCountStatuses.RolledBack,
                CreatedBy = "tester", CreatedDate = DateTime.UtcNow, RowVersion = [1]
            };
            var v2Line = new IvStockCountLine
            {
                LineNumber = 1, BalLocId = 1, ICode = "ITEM1", WHCode = "MAIN", LocCode = "BIN1",
                IStatus = "ACTIVE", StdUom = "EA", SystemQty = 5m, PhysicalQty = 5m, RowVersion = [1]
            };
            v2Bad.Lines.Add(v2Line);
            db.IvStockCountHdrs.AddRange(closedLegacy, legacyZero, legacyVar, v2Bad);
            await db.SaveChangesAsync();

            var unsealedId = await AddPostingAsync("MR", "1", isSealed: false, sequence: 101);
            var anchorId = await AddPostingAsync("IV_STOCK_COUNT", "10", isSealed: true,
                effective: ErpWeb.Core.StockLedger.StockReplayEventKey.CountEndOfDay(new DateTime(2026, 10, 10)),
                sourceDocumentNo: "SC-V2-BAD", sequence: 102);
            Assert.True(unsealedId > 0);
            db.StockCountCostBases.Add(new StockCountCostBasis
            {
                CompanyCode = "DEMO", BranchCode = "HQ", StockCountLineId = v2Line.Id,
                FrozenFallbackUnitCost = 4m, CostBasisKind = StockCountCostBasisKinds.StandardRevision,
                StandardCostRevisionId = expiredRev.Id, CreatedAtUtc = DateTime.UtcNow
            });
            db.StockCountReplayGenerations.Add(new StockCountReplayGeneration
            {
                CompanyCode = "DEMO", BranchCode = "HQ", StockCountLineId = v2Line.Id,
                AnchorPostingId = anchorId, WritePostingId = anchorId,
                EffectiveAt = ErpWeb.Core.StockLedger.StockReplayEventKey.CountEndOfDay(new DateTime(2026, 10, 10)),
                AnchorPostingSequence = 102, SignedAdjustmentQty = 0m,
                IsRemoval = false, CreatedAtUtc = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var report = await diagnostics.CheckReplayReadinessAsync();
        Assert.False(report.IsReadyForReplay);
        Assert.DoesNotContain(report.Findings, f => f.CountNo == "SC-CLOSED");
        Assert.Contains(report.Findings, f => f.Code == ReplayPreflightFindingCodes.LegacyZeroCountUnordered && f.CountNo == "SC-LEGACY-ZERO");
        Assert.Contains(report.Findings, f => f.Code == ReplayPreflightFindingCodes.LegacyCountUnanchored && f.CountNo == "SC-LEGACY-VAR");
        Assert.Contains(report.Findings, f => f.Code == ReplayPreflightFindingCodes.UnsealedStockPosting);
        Assert.Contains(report.Findings, f => f.Code == ReplayPreflightFindingCodes.CountBasisInvalid && f.CountNo == "SC-V2-BAD");
        Assert.Contains(report.Findings, f => f.Code == ReplayPreflightFindingCodes.CountActiveStatusMismatch && f.CountNo == "SC-V2-BAD");
    }

    private static Task<CostingRepairOwnershipResult> Resolve(ICostingRepairOwnershipResolver resolver, long postingId) =>
        resolver.ResolveAsync(new CostingRepairNode(postingId, "ignored", "ignored", "ignored"));

    private async Task<long> AddPostingAsync(
        string type, string id, bool isSealed, long? epochId = null, DateTime? effective = null, bool productionLink = false,
        string? sourceDocumentNo = null, string? postingRole = null, long? reversesPostingId = null, long? sequence = null)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var when = effective ?? new DateTime(2026, 10, 2);
        var posting = new StockPosting
        {
            CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = epochId ?? _epochId,
            PostingSequence = sequence ?? long.Parse(id), RequestId = Guid.NewGuid(),
            CommandType = type, RequestFingerprint = new string('C', 64),
            SourceModule = "INVENTORY", SourceDocumentType = type, SourceDocumentId = id, SourceDocumentNo = sourceDocumentNo ?? id,
            DocumentRevision = 1, PostingRole = postingRole ?? "PRIMARY",
            SourceSnapshotJson = "{}", SourceSnapshotHash = new string('D', 64),
            EffectiveAt = when, BusinessDate = when.Date, PeriodKey = "2026-10",
            PostedAtUtc = DateTime.UtcNow, PostedBy = "tester",
            SealedAtUtc = isSealed ? DateTime.UtcNow : null,
            ProductionPostingLinkId = productionLink ? 9001 : null,
            ReversesPostingId = reversesPostingId
        };
        db.StockPostings.Add(posting);
        await db.SaveChangesAsync();
        return posting.Id;
    }

    private async Task<long> AddFactAsync(
        long postingId, int direction, decimal qty, decimal value,
        string? company = null, long? reverses = null, long? epochId = null,
        string? documentType = null, string? documentNo = null, string? line = null,
        string? warehouse = null, DateTime? effective = null, int split = 0, string? costMethod = null,
        int postingLineNo = 1, string item = "ITEM-1", string? valuationStatus = null, string baseUom = "EA")
    {
        await using var db = await _factory.CreateDbContextAsync();
        var posting = await db.StockPostings.SingleAsync(x => x.Id == postingId);
        var when = effective ?? posting.EffectiveAt;
        var fact = new StockValuationFact
        {
            CompanyCode = company ?? "DEMO", BranchCode = "HQ", LedgerEpochId = epochId ?? posting.LedgerEpochId,
            StockPostingId = postingId, PostingLineNo = postingLineNo, SplitOrdinal = split,
            SourceLineId = line ?? "1", SourceDocumentType = documentType ?? posting.SourceDocumentType,
            SourceDocumentId = documentNo ?? posting.SourceDocumentId,
            SourceDocumentNo = documentNo ?? posting.SourceDocumentNo, SourceDocumentLine = line,
            EffectiveAt = when, BusinessDate = when.Date, PeriodKey = "2026-10",
            ItemCode = item, WarehouseCode = warehouse, BaseUom = baseUom,
            MovementCode = posting.SourceDocumentType, Direction = direction, BaseQty = qty,
            CostMethod = costMethod ?? StockCostMethods.MovingAverage, UnitCost = qty == 0m ? 0m : value / qty,
            CostAmount = value, BaseCostAmount = value,
            ValuationSource = StockValuationSources.MovingAverage,
            ValuationStatus = valuationStatus ?? (reverses.HasValue ? StockValuationStatuses.Reversed : StockValuationStatuses.Valued),
            ReversesValuationFactId = reverses, CreatedAtUtc = DateTime.UtcNow, CreatedBy = "tester"
        };
        db.StockValuationFacts.Add(fact);
        await db.SaveChangesAsync();
        return fact.Id;
    }

    private async Task AddStateAsync(decimal qty, decimal value, decimal average, string item = "ITEM-1", string? costMethod = null)
    {
        await using var db = await _factory.CreateDbContextAsync();
        db.StockCostStates.Add(new StockCostState
        {
            CompanyCode = "DEMO", BranchCode = "HQ", ItemCode = item,
            CostMethod = costMethod ?? StockCostMethods.MovingAverage,
            OnHandBaseQty = qty, InventoryValue = value, AverageUnitCost = average, CurrentUnitCost = average,
            RowVersion = [1]
        });
        await db.SaveChangesAsync();
    }

    private static IvTrxHistory History(int batchNo, string type, string? doNo = null, string? invNo = null) => new()
    {
        CompanyCode = "DEMO", BranchCode = "HQ", BatchNo = batchNo, TrxLineNo = 1,
        TrxDtTime = new DateTime(2026, 10, 2), TrxType = type, BatchStatus = IvBatchStatuses.Posted,
        ICode = "ITEM-1", IStatus = "ACTIVE", DoNo = doNo, InvNo = invNo,
        CreatedDate = DateTime.UtcNow, CreatedBy = "tester"
    };

    private static IvTrxBatch Batch(int batchNo, string type, string? reference, bool forceClosed = false) => new()
    {
        CompanyCode = "DEMO", BranchCode = "HQ", BatchNo = batchNo,
        TrxDtTime = new DateTime(2026, 10, 2), TrxType = type, BatchStatus = IvBatchStatuses.Posted,
        RefNo = reference, ForceCloseDate = forceClosed ? new DateTime(2026, 10, 3) : null,
        CreatedDate = DateTime.UtcNow, CreatedBy = "tester"
    };

    private sealed class RecordingAdapter : ICostingRepairAdapter
    {
        public int Calls { get; private set; }
        public IReadOnlySet<string> OwnerTypes { get; } = new HashSet<string>(StringComparer.Ordinal)
        {
            CostingRepairOwnerTypes.MiscReceipt
        };

        public Task<CostingRepairCapability> CanHandleAsync(
            CostingRepairNode node, CostingRepairOwner owner, CancellationToken cancellationToken) =>
            Task.FromResult(new CostingRepairCapability(true, null));

        public Task<CostingRepairStepResult> ReverseAsync(
            CostingRepairNode node, CostingRepairOwner owner, CostingRepairExecutionContext context, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new CostingRepairStepResult(false, true, "STALE_PREVIEW", null));
        }

        public Task<CostingRepairStepResult> RepostAsync(
            CostingRepairNode node, CostingRepairOwner owner, CostingRepairExecutionContext context, CancellationToken cancellationToken) =>
            Task.FromResult(new CostingRepairStepResult(false, false, "not used", null));
    }

    private sealed class Access(bool viewCost, bool viewPrice = false, bool repairCost = true, bool rollback = true) : IAccessRightService
    {
        public Task<bool> CanAccessAsync(string menuCode, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task<bool> CanAsync(string menuCode, string permissionCode, CancellationToken cancellationToken = default)
        {
            if (permissionCode == PermissionCodes.ViewCost)
                return Task.FromResult(viewCost);
            if (permissionCode == PermissionCodes.ViewPrice)
                return Task.FromResult(viewPrice);
            if (permissionCode == PermissionCodes.RepairCost)
                return Task.FromResult(repairCost);
            if (permissionCode == PermissionCodes.Rollback)
                return Task.FromResult(rollback);
            return Task.FromResult(true);
        }

        public Task<IReadOnlySet<string>> GetPermissionsAsync(string menuCode, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());

        public Task<MenuAccessRight?> GetAccessAsync(string menuCode, CancellationToken cancellationToken = default) =>
            Task.FromResult<MenuAccessRight?>(null);

        public Task<IReadOnlyDictionary<string, MenuAccessRight>> GetAllAccessAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, MenuAccessRight>>(new Dictionary<string, MenuAccessRight>());

        public Task RefreshPermissionsAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class Tenant : IInventoryTenantContext
    {
        private static readonly InventoryTenantScope Scope = new()
        {
            CompanyCode = "DEMO", BranchCode = "HQ", LocationCode = "SITE", UserId = "tester"
        };

        public InventoryTenantScope? TryCompanyScope() => Scope;
        public InventoryTenantScope? TryBranchScope() => Scope;
        public InventoryTenantScope? TryWriteScope() => Scope;
    }

    private sealed class LocalFactory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(options);
    }
}
