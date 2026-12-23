using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Quality;
using ErpWeb.Core.Security;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Production;
using ErpWeb.Model.Entities.Quality;
using ErpWeb.Tests.Infrastructure.Helpers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace ErpWeb.Tests.Quality;

[Trait(TestCategories.Name, TestCategories.Quality)]
public class QaNonGoodGrantTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection;
    private readonly IDbContextFactory<AppDbContext> _factory;
    private readonly Mock<IInventoryTenantContext> _tenant = new();
    private readonly Mock<IAccessRightService> _access = new();
    private InventoryTenantScope _scope = Scope("tester");

    public QaNonGoodGrantTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .Options;
        _factory = new TestDbContextFactory(options);
        using var db = _factory.CreateDbContext();
        db.Database.EnsureCreated();
        BindTenant();
        _access
            .Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    [Fact]
    public async Task Claim_is_noop_when_nongood_gate_is_off()
    {
        var output = Output(qty: 4m);
        await using var db = await _factory.CreateDbContextAsync();
        var error = await new QaNonGoodAuthorizationService().ClaimDailyProductionAsync(
            db, "DEMO", "HQ", output);
        Assert.Null(error);
        Assert.Equal(0, await db.QaNonGoodAllocations.CountAsync());
        Assert.Equal(0, await db.ProductionBalLots.CountAsync());
    }

    [Fact]
    public async Task Good_only_daily_production_is_exempt_when_nongood_gate_is_on()
    {
        await EnableNonGoodAsync();
        var goodOnly = new ProductionOutput
        {
            Uid = 99,
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            DocumentNo = "DP00000099",
            DocumentRevision = 1,
            GoodQty = 10m,
            ScrapQty = 0m,
            RejectQty = 0m,
            HoldQty = 0m,
            OutputItemCode = "FG1",
            OutputUom = "PCS",
            OutputLotNo = "L1"
        };
        await using var db = await _factory.CreateDbContextAsync();
        var error = await new QaNonGoodAuthorizationService().ClaimDailyProductionAsync(
            db, "DEMO", "HQ", goodOnly);
        Assert.Null(error);
        Assert.Equal(0, await db.QaNonGoodAllocations.CountAsync());
    }

    [Fact]
    public async Task Claim_fails_closed_when_gate_is_on_without_approved_grant()
    {
        await EnableNonGoodAsync();
        var output = Output(qty: 4m);
        await using var db = await _factory.CreateDbContextAsync();
        var error = await new QaNonGoodAuthorizationService().ClaimDailyProductionAsync(
            db, "DEMO", "HQ", output);
        Assert.NotNull(error);
        Assert.Contains("approved non-good quality inspection", error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, await db.QaNonGoodAllocations.CountAsync());
    }

    [Fact]
    public async Task Claim_authorizes_matching_revision_and_buckets_and_refuses_tampering()
    {
        await EnableNonGoodAsync();
        await SeedGrantAsync(accepted: 4m, scrapQty: 2m, rejectQty: 1m, holdQty: 1m, documentRevision: 1);

        var auth = new QaNonGoodAuthorizationService();

        // Wrong bucket split (same total 4, but Scrap=3, Reject=0, Hold=1) must fail closed.
        var tamperedBuckets = Output(qty: 4m);
        tamperedBuckets.ScrapQty = 3m;
        tamperedBuckets.RejectQty = 0m;
        tamperedBuckets.HoldQty = 1m;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var err = await auth.ClaimDailyProductionAsync(db, "DEMO", "HQ", tamperedBuckets);
            Assert.NotNull(err);
            Assert.Contains("no longer match", err, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, await db.QaNonGoodAllocations.CountAsync());
        }

        // Wrong DocumentRevision must fail closed.
        var wrongRev = Output(qty: 4m);
        wrongRev.DocumentRevision = 2;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var err = await auth.ClaimDailyProductionAsync(db, "DEMO", "HQ", wrongRev);
            Assert.NotNull(err);
            Assert.Contains("no longer match", err, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, await db.QaNonGoodAllocations.CountAsync());
        }

        // Exact match succeeds and emits counter-only allocation with zero WIP/stock mutation.
        var valid = Output(qty: 4m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Null(await auth.ClaimDailyProductionAsync(db, "DEMO", "HQ", valid));
            await db.SaveChangesAsync();
            var alloc = Assert.Single(await db.QaNonGoodAllocations.ToListAsync());
            Assert.Equal(4m, alloc.Qty);
            Assert.Equal(1, alloc.DocumentRevision);
            Assert.Equal(QaReceiptAllocationStatuses.Posted, alloc.Status);
            Assert.Equal(0, await db.ProductionBalLots.CountAsync());
            Assert.Equal(0, await db.IvBalLocs.CountAsync());
        }
    }

    [Fact]
    public async Task Approve_issues_nongood_grant_and_tracks_rework_against_existing_hold_without_double_counting()
    {
        await EnableNonGoodAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF;");
            db.ProductionOutputs.Add(new ProductionOutput
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                DocumentNo = "DP00000105",
                DocumentRevision = 1,
                Status = ProductionOutputStatuses.New,
                ProductionDate = DateTime.Today,
                GoodQty = 10m,
                ScrapQty = 1m,
                RejectQty = 0m,
                HoldQty = 4m,
                OutputUom = "PCS",
                OutputItemCode = "FG1",
                OutputLotNo = "L1",
                CreateRequestId = Guid.NewGuid().ToString("N"),
                CreateRequestFingerprint = "qa-rework-hold",
                CreatedBy = "tester",
                CreatedDate = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        long outputId;
        await using (var db = await _factory.CreateDbContextAsync())
            outputId = (await db.ProductionOutputs.SingleAsync(x => x.DocumentNo == "DP00000105")).Uid;

        var cases = new QaCaseService(_factory, _tenant.Object, _access.Object, new RunningNumberService());
        var saved = await cases.SaveDraftAsync(new QaCaseSaveCommand
        {
            CaseDate = DateTime.Today,
            SourceType = QaSourceTypes.ProductionOutputNonGood,
            SourceDocType = "WI",
            SourceDocNo = "DP00000105",
            SourceHeaderId = outputId,
            SourceDocumentRevision = 1,
            WorkOrderNo = "WO1",
            Lines = [new QaCaseLineSaveCommand { LineNo = 1, ItemCode = "FG1", Uom = "PCS", Qty = 5m, LotNo = "L1" }]
        });
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        var submitted = await cases.SubmitAsync(Review(saved.Case!));
        var started = await cases.StartInspectionAsync(Review(submitted.Case!));
        var inspected = await cases.SaveInspectionAsync(new QaInspectionSaveCommand
        {
            CaseNo = started.Case!.CaseNo,
            RowVersion = started.Case.RowVersion,
            Lines =
            [
                new QaInspectionLineCommand
                {
                    LineNo = 1,
                    Result = QaInspectionResults.Pass,
                    InspectedQty = 5m,
                    Dispositions = [new QaDispositionDto { Kind = QaDispositionKinds.Accept, Qty = 5m }]
                }
            ]
        });
        Assert.True(inspected.Succeeded, inspected.ErrorMessage);
        var review = await cases.SubmitForReviewAsync(Review(inspected.Case!));
        _scope = Scope("approver");
        BindTenant();
        var approved = await cases.ApproveAsync(Review(review.Case!));
        Assert.True(approved.Succeeded, approved.ErrorMessage);
        Assert.Equal(QaEligibilityNotes.NonGoodGrant, approved.Case!.EligibilityNote);
        Assert.Contains(approved.Case.Audit, x => x.EventType == QaAuditEvents.GrantIssued);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var grant = Assert.Single(await db.QaNonGoodGrants.ToListAsync());
            Assert.Equal(1, grant.DocumentRevision);
            Assert.Equal((1m, 0m, 4m), (grant.ScrapQty, grant.RejectQty, grant.HoldQty));
            Assert.Equal(5m, grant.AcceptedQty);
        }

        // Decision #5: Rework follow-up tracks against existing HoldQty (4) without double-counting.
        var rw1 = await cases.SaveActionAsync(new QaActionSaveCommand
        {
            CaseNo = approved.Case.CaseNo,
            RowVersion = approved.Case.RowVersion,
            LineNo = 1,
            ActionType = QaActionTypes.Rework,
            Qty = 3m,
            Reason = "Rework 3 held units"
        });
        Assert.True(rw1.Succeeded, rw1.ErrorMessage);

        var rwTooMuch = await cases.SaveActionAsync(new QaActionSaveCommand
        {
            CaseNo = rw1.Case!.CaseNo,
            RowVersion = rw1.Case.RowVersion,
            LineNo = 1,
            ActionType = QaActionTypes.Rework,
            Qty = 2m,
            Reason = "Would exceed 4 held units"
        });
        Assert.False(rwTooMuch.Succeeded);
        Assert.Contains("hold quantity", rwTooMuch.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        var rw2 = await cases.SaveActionAsync(new QaActionSaveCommand
        {
            CaseNo = rw1.Case.CaseNo,
            RowVersion = rw1.Case.RowVersion,
            LineNo = 1,
            ActionType = QaActionTypes.Rework,
            Qty = 1m,
            Reason = "Rework final 1 held unit"
        });
        Assert.True(rw2.Succeeded, rw2.ErrorMessage);

        await using var verify = await _factory.CreateDbContextAsync();
        var output = await verify.ProductionOutputs.SingleAsync(x => x.Uid == outputId);
        Assert.Equal((10m, 1m, 0m, 4m), (output.GoodQty, output.ScrapQty, output.RejectQty, output.HoldQty));
        Assert.Equal(0, await verify.ProductionBalLots.CountAsync());
        Assert.Equal(0, await verify.IvBalLocs.CountAsync());
    }

    [Fact]
    public async Task Restore_reverses_posted_allocation_even_when_gate_is_off()
    {
        await SeedGrantAsync(accepted: 4m);
        await using var db = await _factory.CreateDbContextAsync();
        var grant = await db.QaNonGoodGrants.SingleAsync();
        db.QaNonGoodAllocations.Add(new QaNonGoodAllocation
        {
            GrantId = grant.Uid,
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            Qty = 4m,
            Status = QaReceiptAllocationStatuses.Posted,
            ProductionOutputId = 99,
            PostedAtUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var auth = new QaNonGoodAuthorizationService();
        Assert.Null(await auth.RestoreDailyProductionAsync(db, "DEMO", "HQ", 99));
        await db.SaveChangesAsync();

        var allocation = Assert.Single(await db.QaNonGoodAllocations.ToListAsync());
        Assert.Equal(QaReceiptAllocationStatuses.Reversed, allocation.Status);
        Assert.NotNull(allocation.ReversedAtUtc);
        Assert.Equal(0, await db.ProductionBalLots.CountAsync());
    }

    [Fact]
    public async Task Approve_is_record_only_without_grant_valued_lots_or_cost()
    {
        var outputId = await SeedNonGoodOutputAsync(4m);
        var cases = new QaCaseService(_factory, _tenant.Object, _access.Object, new RunningNumberService());
        var saved = await cases.SaveDraftAsync(new QaCaseSaveCommand
        {
            CaseDate = DateTime.Today,
            SourceType = QaSourceTypes.ProductionOutputNonGood,
            SourceDocType = "WI",
            SourceDocNo = "DP00000099",
            SourceHeaderId = outputId,
            WorkOrderNo = "WO1",
            Lines =
            [
                new QaCaseLineSaveCommand
                {
                    LineNo = 1,
                    ItemCode = "FG1",
                    Uom = "PCS",
                    Qty = 4m
                }
            ]
        });
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        var submitted = await cases.SubmitAsync(Review(saved.Case!));
        var started = await cases.StartInspectionAsync(Review(submitted.Case!));
        var inspected = await cases.SaveInspectionAsync(new QaInspectionSaveCommand
        {
            CaseNo = started.Case!.CaseNo,
            RowVersion = started.Case.RowVersion,
            Lines =
            [
                new QaInspectionLineCommand
                {
                    LineNo = 1,
                    Result = QaInspectionResults.Pass,
                    InspectedQty = 4m,
                    Dispositions =
                    [
                        new QaDispositionDto { Kind = QaDispositionKinds.Accept, Qty = 4m }
                    ]
                }
            ]
        });
        Assert.True(inspected.Succeeded, inspected.ErrorMessage);
        var review = await cases.SubmitForReviewAsync(Review(inspected.Case!));
        _scope = Scope("approver");
        BindTenant();
        var approved = await cases.ApproveAsync(Review(review.Case!));
        Assert.True(approved.Succeeded, approved.ErrorMessage);
        Assert.DoesNotContain(approved.Case!.Audit, x => x.EventType == QaAuditEvents.GrantIssued);
        Assert.Equal(QaEligibilityNotes.NonGoodOutput, approved.Case.EligibilityNote);

        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(0, await db.QaNonGoodGrants.CountAsync());
        Assert.Equal(0, await db.QaNonGoodAllocations.CountAsync());
        Assert.Equal(0, await db.ProductionBalLots.CountAsync());
        Assert.Equal(0, await db.IvBalLocs.CountAsync());
        Assert.Equal(0, await db.IvTrxBatches.CountAsync());
        Assert.Equal(0, await db.StockPostings.CountAsync());
    }

    [Theory]
    [InlineData(new object[] { "unchanged", true })]
    [InlineData(new object[] { "revision", false })]
    [InlineData(new object[] { "lot", false })]
    [InlineData(new object[] { "disposition", true })]
    public async Task Record_only_approval_refuses_changed_revision_or_lot_but_currently_accepts_changed_disposition(string changed, bool expectedSuccess)
    {
        long outputId = await SeedNonGoodOutputAsync(4m);
        QaCaseService cases = new QaCaseService(_factory, _tenant.Object, _access.Object, new RunningNumberService());
        QaResult saved = await cases.SaveDraftAsync(new QaCaseSaveCommand
        {
            CaseDate = DateTime.Today,
            SourceType = "PRODUCTION_OUTPUT_NON_GOOD",
            SourceDocType = "WI",
            SourceDocNo = "DP00000099",
            SourceHeaderId = outputId,
            SourceDocumentRevision = 1,
            WorkOrderNo = "WO1",
            Lines = [new QaCaseLineSaveCommand
            {
                LineNo = 1,
                ItemCode = "FG1",
                Uom = "PCS",
                Qty = 4m,
                LotNo = "L1"
            }]
        });
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        QaResult submitted = await cases.SubmitAsync(Review(saved.Case));
        Assert.True(submitted.Succeeded, submitted.ErrorMessage);
        QaResult started = await cases.StartInspectionAsync(Review(submitted.Case));
        Assert.True(started.Succeeded, started.ErrorMessage);
        QaResult inspected = await cases.SaveInspectionAsync(new QaInspectionSaveCommand
        {
            CaseNo = started.Case.CaseNo,
            RowVersion = started.Case.RowVersion,
            Lines = [new QaInspectionLineCommand
            {
                LineNo = 1,
                Result = "PASS",
                InspectedQty = 4m,
                Dispositions = [new QaDispositionDto
                {
                    Kind = "ACCEPT",
                    Qty = 4m
                }]
            }]
        });
        Assert.True(inspected.Succeeded, inspected.ErrorMessage);
        QaResult review = await cases.SubmitForReviewAsync(Review(inspected.Case));
        Assert.True(review.Succeeded, review.ErrorMessage);
        await using (AppDbContext db = await _factory.CreateDbContextAsync())
        {
            ProductionOutput output = await db.ProductionOutputs.SingleAsync((ProductionOutput x) => x.Uid == outputId);
            if (changed == "revision")
            {
                output.DocumentRevision = 2;
            }
            if (changed == "lot")
            {
                output.OutputLotNo = "L2";
            }
            if (changed == "disposition")
            {
                output.ScrapQty = 0m;
                output.RejectQty = 4m;
            }
            await db.SaveChangesAsync();
        }
        _scope = Scope("approver");
        BindTenant();
        QaResult approval = await cases.ApproveAsync(Review(review.Case));
        Assert.Equal(expectedSuccess, approval.Succeeded);
        if (!expectedSuccess)
        {
            Assert.Equal((changed == "revision") ? QaSourceMessages.OutputChanged : QaSourceMessages.LotMismatch(1), approval.ErrorMessage);
        }
        await using AppDbContext verify = await _factory.CreateDbContextAsync();
        QaCase qaCase = await verify.QaCases.SingleAsync();
        Assert.Equal(expectedSuccess ? "APPROVED" : "PENDING_REVIEW", qaCase.Status);
        Assert.Equal(1, qaCase.SourceDocumentRevision);
        int expected = (expectedSuccess ? 1 : 0);
        Assert.Equal(expected, await verify.QaAuditEvents.CountAsync((QaAuditEvent x) => x.CaseId == qaCase.Uid && x.EventType == "APPROVED"));
        Assert.Equal(0, await verify.QaNonGoodGrants.CountAsync());
        Assert.Equal(0, await verify.QaNonGoodAllocations.CountAsync());
        Assert.Equal(0, await verify.ProductionBalLots.CountAsync());
        Assert.Equal(0, await verify.IvBalLocs.CountAsync());
        Assert.Equal(0, await verify.StockPostings.CountAsync());
    }

    [Theory]
    [InlineData(new object[] { "revision" })]
    [InlineData(new object[] { "lot" })]
    public async Task Inspection_refuses_changed_non_good_output_evidence(string changed)
    {
        long outputId = await SeedNonGoodOutputAsync(4m);
        QaCaseService cases = new QaCaseService(_factory, _tenant.Object, _access.Object, new RunningNumberService());
        QaResult saved = await cases.SaveDraftAsync(new QaCaseSaveCommand
        {
            CaseDate = DateTime.Today,
            SourceType = "PRODUCTION_OUTPUT_NON_GOOD",
            SourceHeaderId = outputId,
            SourceDocumentRevision = 1,
            Lines = [new QaCaseLineSaveCommand
            {
                LineNo = 1,
                ItemCode = "FG1",
                Uom = "PCS",
                Qty = 4m,
                LotNo = "L1"
            }]
        });
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        QaResult submitted = await cases.SubmitAsync(Review(saved.Case));
        Assert.True(submitted.Succeeded, submitted.ErrorMessage);
        QaResult started = await cases.StartInspectionAsync(Review(submitted.Case));
        Assert.True(started.Succeeded, started.ErrorMessage);
        await using (AppDbContext db = await _factory.CreateDbContextAsync())
        {
            ProductionOutput output = await db.ProductionOutputs.SingleAsync((ProductionOutput x) => x.Uid == outputId);
            if (changed == "revision")
            {
                output.DocumentRevision = 2;
            }
            if (changed == "lot")
            {
                output.OutputLotNo = "L2";
            }
            await db.SaveChangesAsync();
        }
        QaResult inspection = await cases.SaveInspectionAsync(new QaInspectionSaveCommand
        {
            CaseNo = started.Case.CaseNo,
            RowVersion = started.Case.RowVersion,
            Lines = [new QaInspectionLineCommand
            {
                LineNo = 1,
                Result = "PASS",
                InspectedQty = 4m,
                Dispositions = [new QaDispositionDto
                {
                    Kind = "ACCEPT",
                    Qty = 4m
                }]
            }]
        });
        Assert.False(inspection.Succeeded);
        Assert.Equal((changed == "revision") ? QaSourceMessages.OutputChanged : QaSourceMessages.LotMismatch(1), inspection.ErrorMessage);
        await using AppDbContext verify = await _factory.CreateDbContextAsync();
        Assert.Equal("IN_INSPECTION", (await verify.QaCases.SingleAsync()).Status);
        Assert.Empty(await verify.QaInspections.ToListAsync());
        Assert.Empty(await verify.QaNonGoodGrants.ToListAsync());
        Assert.Empty(await verify.StockPostings.ToListAsync());
    }

    private async Task EnableNonGoodAsync()
    {
        await using var db = await _factory.CreateDbContextAsync();
        db.QaPolicies.Add(new QaPolicy
        {
            CompanyCode = "DEMO",
            Version = 1,
            Enabled = true,
            NonGoodEnabled = true,
            IsPublished = true,
            CreatedDate = DateTime.UtcNow,
            CreatedBy = "tester"
        });
        await db.SaveChangesAsync();
    }

    private async Task SeedGrantAsync(
        decimal accepted,
        decimal scrapQty = 2m,
        decimal rejectQty = 1m,
        decimal holdQty = 1m,
        int documentRevision = 1)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var qaCase = new QaCase
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            CaseNo = "QC00000001",
            CaseDate = DateTime.Today,
            Status = QaCaseStatuses.Approved,
            SourceType = QaSourceTypes.ProductionOutputNonGood,
            SourceHeaderId = 99,
            SourceDocumentRevision = documentRevision,
            SourceDocNo = "DP00000099",
            EligibilityNote = QaEligibilityNotes.NonGoodGrant,
            CreatedDate = DateTime.UtcNow,
            CreatedBy = "tester"
        };
        var line = new QaCaseLine
        {
            LineNo = 1,
            ItemCode = "FG1",
            Uom = "PCS",
            Qty = accepted
        };
        qaCase.Lines.Add(line);
        qaCase.NonGoodGrants.Add(new QaNonGoodGrant
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            Case = qaCase,
            CaseLine = line,
            ProductionOutputId = 99,
            DocumentRevision = documentRevision,
            ScrapQty = scrapQty,
            RejectQty = rejectQty,
            HoldQty = holdQty,
            LineKey = 1,
            DocumentNo = "DP00000099",
            ItemCode = "FG1",
            Uom = "PCS",
            AcceptedQty = accepted,
            Status = QaReceiptGrantStatuses.Open,
            ApprovedAtUtc = DateTime.UtcNow
        });
        db.QaCases.Add(qaCase);
        await db.SaveChangesAsync();
    }

    private void BindTenant()
    {
        _tenant.Setup(x => x.TryCompanyScope()).Returns(_scope);
        _tenant.Setup(x => x.TryBranchScope()).Returns(_scope);
        _tenant.Setup(x => x.TryWriteScope()).Returns(_scope);
    }

    private static InventoryTenantScope Scope(string user) => new()
    {
        CompanyCode = "DEMO",
        BranchCode = "HQ",
        UserId = user
    };

    private static ProductionOutput Output(decimal qty) => new()
    {
        Uid = 99,
        CompanyCode = "DEMO",
        BranchCode = "HQ",
        DocumentNo = "DP00000099",
        DocumentRevision = 1,
        OutputItemCode = "FG1",
        OutputUom = "PCS",
        OutputLotNo = "L1",
        ScrapQty = qty >= 2m ? 2m : qty,
        RejectQty = qty >= 3m ? 1m : 0m,
        HoldQty = Math.Max(0m, qty - 3m)
    };

    private async Task<long> SeedNonGoodOutputAsync(decimal qty)
    {
        await using var db = await _factory.CreateDbContextAsync();
        await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF;");
        var output = new ProductionOutput
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            DocumentNo = "DP00000099",
            Status = ProductionOutputStatuses.Posted,
            ProductionDate = DateTime.Today,
            ScrapQty = qty,
            OutputUom = "PCS",
            OutputItemCode = "FG1",
            OutputLotNo = "L1",
            CreateRequestId = Guid.NewGuid().ToString("N"),
            CreateRequestFingerprint = "qa-nongood",
            CreatedBy = "tester",
            CreatedDate = DateTime.UtcNow
        };
        db.ProductionOutputs.Add(output);
        await db.SaveChangesAsync();
        return output.Uid;
    }

    private static QaReviewCommand Review(QaCaseDto value) => new()
    {
        CaseNo = value.CaseNo,
        RowVersion = value.RowVersion
    };
}
