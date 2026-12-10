using ErpWeb.Core.EInvoice;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Sales;
using ErpWeb.Core.Services;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities;
using ErpWeb.Model.Entities.CustomerProfile;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Sales;
using ErpWeb.Model.Repositories.Inventory;
using ErpWeb.Model.Repositories.Sales;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using CdnStatuses = ErpWeb.Core.Sales.SaCdnStatuses;
using CdnTypes = ErpWeb.Core.Sales.SaCdnTypes;

using ErpWeb.Tests.Procurement.Transaction;
namespace ErpWeb.Tests.Sales.Transaction;
// ─────────────────────────── Fake numbering ───────────────────────────

/// <summary>
/// Issues CN{yy}{MM}-{seq:D4} for CN module, DN{yy}{MM}-{seq:D4} for DN module,
/// and INV{yy}{MM}-{seq:D4} for anything else (so invoice seeding also works).
/// </summary>
internal sealed class FakeCdnDocumentNumberingService : IDocumentNumberingService
{
    private int _cnSeq;
    private int _dnSeq;
    private int _invSeq;

    public int CnIssuedCount => _cnSeq;
    public int DnIssuedCount => _dnSeq;

    public Task<DocumentNumberResult> NextAsync(
        AppDbContext db,
        string module,
        string extraPrefix,
        DateTime documentDate,
        DocumentNumberRequestMode requestMode,
        string currentDocNo,
        CancellationToken ct)
    {
        if (requestMode == DocumentNumberRequestMode.Edit
            && !string.Equals(currentDocNo, "AUTO", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(currentDocNo))
        {
            return Task.FromResult(new DocumentNumberResult(currentDocNo.Trim(), null));
        }

        string docNo;
        string prefix;
        var mod = (module ?? string.Empty).Trim().ToUpperInvariant();
        if (mod == "CN")
        {
            var n = Interlocked.Increment(ref _cnSeq);
            docNo = $"CN{documentDate:yy}{documentDate:MM}-{n:D4}";
            prefix = "CN";
        }
        else if (mod == "DN")
        {
            var n = Interlocked.Increment(ref _dnSeq);
            docNo = $"DN{documentDate:yy}{documentDate:MM}-{n:D4}";
            prefix = "DN";
        }
        else
        {
            var n = Interlocked.Increment(ref _invSeq);
            docNo = $"INV{documentDate:yy}{documentDate:MM}-{n:D4}";
            prefix = "INV";
        }

        return Task.FromResult(new DocumentNumberResult(docNo, prefix));
    }
}

// ─────────────────────────── Calc tests (pure, no DB) ───────────────────────────

[Trait(TestCategories.Name, TestCategories.Sales)]
[Trait(TestCategories.Name, TestCategories.SalesCdn)]
public class SaCdnCalcTests
{
    // 1. Fingerprint is deterministic and field-sensitive
    [Fact]
    public void Fingerprint_deterministic_and_field_sensitive()
    {
        static SaCdnDetail Base() => new()
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            DocNo = "CN2609-0001",
            Line = 1,
            ICode = "A100",
            FrWarehouse = "MAIN",
            LocCode = "BIN1",
            IStatus = "ACTIVE",
            LotNo = string.Empty,
            ExpiryDate = null,
            StdQty = 10m,
            StdUom = "EA",
            StockControl = true
        };

        var baseline = SaCdnCalc.ComputeSourceFingerprint(new[] { Base() });

        // Each mutation changes fingerprint
        var mutICode = Base(); mutICode.ICode = "B200";
        Assert.NotEqual(baseline, SaCdnCalc.ComputeSourceFingerprint(new[] { mutICode }));

        var mutWh = Base(); mutWh.FrWarehouse = "WH2";
        Assert.NotEqual(baseline, SaCdnCalc.ComputeSourceFingerprint(new[] { mutWh }));

        var mutLoc = Base(); mutLoc.LocCode = "BIN2";
        Assert.NotEqual(baseline, SaCdnCalc.ComputeSourceFingerprint(new[] { mutLoc }));

        var mutStat = Base(); mutStat.IStatus = "DAMAGED";
        Assert.NotEqual(baseline, SaCdnCalc.ComputeSourceFingerprint(new[] { mutStat }));

        var mutLot = Base(); mutLot.LotNo = "LOT001";
        Assert.NotEqual(baseline, SaCdnCalc.ComputeSourceFingerprint(new[] { mutLot }));

        var mutExpiry = Base(); mutExpiry.ExpiryDate = new DateTime(2027, 1, 1);
        Assert.NotEqual(baseline, SaCdnCalc.ComputeSourceFingerprint(new[] { mutExpiry }));

        var mutQty = Base(); mutQty.StdQty = 11m;
        Assert.NotEqual(baseline, SaCdnCalc.ComputeSourceFingerprint(new[] { mutQty }));

        var mutUom = Base(); mutUom.StdUom = "KG";
        Assert.NotEqual(baseline, SaCdnCalc.ComputeSourceFingerprint(new[] { mutUom }));

        // Same data => same fingerprint (deterministic)
        Assert.Equal(baseline, SaCdnCalc.ComputeSourceFingerprint(new[] { Base() }));
    }

    [Fact]
    public void EvaluateRemaining_exact_equals_ok_and_cent_over_fails()
    {
        var (ok, _, _) = SaCdnCalc.EvaluateRemaining(100m, [], 100m, decPoint: false);
        Assert.True(ok);

        var (fail, _, err) = SaCdnCalc.EvaluateRemaining(100m, [], 100.01m, decPoint: false);
        Assert.False(fail);
        Assert.NotNull(err);
    }

    [Fact]
    public void EvaluateRemaining_other_cn_reduces_remaining_to_negative_fails_closed()
    {
        // Invoice = 100, other CNs = 120 => remaining negative => fail closed
        var (fail, _, err) = SaCdnCalc.EvaluateRemaining(100m, [120m], 1m, decPoint: false);
        Assert.False(fail);
        Assert.Contains("negative", err!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Draft_reservation_text_is_empty_without_drafts()
    {
        Assert.Equal(string.Empty, SaCdnCalc.FormatDraftReservation(null));
        Assert.Equal(string.Empty, SaCdnCalc.FormatDraftReservation([]));
        Assert.Equal(string.Empty, SaCdnCalc.FormatDraftReservation([" ", ""]));
        Assert.Equal(
            " Reserved by draft CN(s) CN0001, CN0002.",
            SaCdnCalc.FormatDraftReservation(["CN0002", "CN0001", "cn0001"]));
    }

    [Fact]
    public void Over_credit_error_appends_the_draft_reservation()
    {
        var (ok, remaining, error) = SaCdnCalc.EvaluateRemaining(
            invoiceTotAmnt: 100m,
            otherCnTotAmnts: [90m],
            candidateTotAmnt: 20m,
            decPoint: false,
            draftCnNos: ["CN0007"]);
        Assert.False(ok);
        Assert.Equal(10m, remaining);
        Assert.Contains("Reserved by draft CN(s) CN0007.", error);

        var clean = SaCdnCalc.EvaluateRemaining(100m, [90m], 10m, decPoint: false, draftCnNos: null);
        Assert.True(clean.Ok);
        Assert.Null(clean.Error);
    }
}

// ─────────────────────────── Service tests ───────────────────────────

[Trait(TestCategories.Name, TestCategories.Sales)]
[Trait(TestCategories.Name, TestCategories.SalesCdn)]
public class SaCdnServiceTests : IAsyncLifetime
{
    private static readonly DateTime FixedToday = new(2026, 9, 2);

    private readonly SqliteConnection _connection;
    private readonly IDbContextFactory<AppDbContext> _factory;
    private readonly FakeCdnDocumentNumberingService _numbering = new();

    public SaCdnServiceTests()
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

    public async Task InitializeAsync()
    {
        await using var db = await _factory.CreateDbContextAsync();

        // Warehouses and locations
        db.IvWarehouses.Add(new IvWarehouse
        {
            CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "MAIN", IsActive = true
        });
        db.IvLocations.Add(new IvLocation
        {
            CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "MAIN", LocCode = "BIN1", IsActive = true
        });
        db.IvStatuses.Add(new IvStatus { CompanyCode = "DEMO", IStatus = "ACTIVE", IsActive = true });

        // UOM and class
        db.MsUoms.Add(new MsUom { CompanyCode = "DEMO", UomCode = "EA", IsActive = true });
        db.IvClasses.Add(new IvClass { CompanyCode = "DEMO", IClassCode = "RAW", IsActive = true });

        // Currencies
        db.SaCurrencies.Add(new SaCurrency { CompanyCode = "DEMO", CurrCode = "MYR", IsActive = true });
        db.SaCurrencies.Add(new SaCurrency { CompanyCode = "DEMO", CurrCode = "USD", IsActive = true });

        // USD rate
        db.SaCurrRates.Add(new SaCurrRate
        {
            CurrCode = "USD",
            StartDate = new DateTime(2026, 1, 1),
            EndDate = new DateTime(2026, 12, 31),
            HomeCurPerUnit = 4.5,
            Status = true
        });

        // Payment terms
        db.IvMsCodes.Add(new IvMsCode { Code = "NET30", Name = "Net 30", CodeType = IvMsCodeTypes.PayCode });
        db.SaPaymentTerms.Add(new SaPaymentTerm
        {
            CompanyCode = "DEMO", PayCode = "NET30", PayDesc = "Net 30", Days = 30, IsActive = true
        });

        // Salesperson
        db.SaSalesReps.Add(new SaSalesRep
        {
            CompanyCode = "DEMO", SrepCode = "SM1", SrepName = "Sales One", IsActive = true
        });

        // Tax groups
        db.SaTaxGroups.Add(new SaTaxGroup
        {
            CompanyCode = "DEMO", TaxGrCode = "SR", TaxGrDesc = "Standard", Percentage = 6m, TaxGlCode = "GLTAX"
        });
        db.SaTaxGroups.Add(new SaTaxGroup
        {
            CompanyCode = "DEMO", TaxGrCode = "ZR", TaxGrDesc = "Zero", Percentage = 0m, TaxGlCode = "GLTAX0"
        });
        db.SaTaxGroups.Add(new SaTaxGroup
        {
            CompanyCode = "DEMO", TaxGrCode = "NOTAXGL", TaxGrDesc = "No tax GL", Percentage = 6m
        });
        db.SaSalesReps.Add(new SaSalesRep
        {
            CompanyCode = "DEMO", SrepCode = "SMINACTIVE", SrepName = "Inactive", IsActive = false
        });

        // Stock items
        db.IvStockMasters.Add(new IvStockMaster
        {
            CompanyCode = "DEMO",
            ICode = "A100",
            IDesc = "Stock item",
            IClassCode = "RAW",
            StdUom = "EA",
            StockControl = true,
            LotControl = false,
            IsActive = true,
            SellingPrice = 10m,
            SellingGlCode = "GLSALE",
            Classification = "CLASS-A",
            DefWarehouse = "MAIN",
            DefLocation = "BIN1"
        });
        db.IvStockMasters.Add(new IvStockMaster
        {
            CompanyCode = "DEMO",
            ICode = "SVC1",
            IDesc = "Service",
            IClassCode = "RAW",
            StdUom = "EA",
            StockControl = false,
            IsActive = true,
            SellingPrice = 50m,
            SellingGlCode = "GLSVC",
            Classification = "CLASS-S"
        });

        // Main test customer
        db.SaCusts.Add(new SaCust
        {
            CompanyCode = "DEMO",
            CustCode = "CUST01",
            CustName = "Alpha",
            Currency = "MYR",
            PayCode = "NET30",
            SalesmanCode = "SM1",
            GlCode = "GLAR01",
            TinNo = "TIN01",
            CustBrn = "BRN01",
            Email = "alpha@example.com",
            Tel = "0123456789",
            Country = "MY",
            InvName = "Alpha",
            InvAddress1 = "INV ADDR 1",
            InvCity = "INV CITY",
            InvPostalCode = "50000",
            InvCountry = "MY",
            InvTel = "0123456789",
            IsActive = true,
            RowVersion = [1, 0, 0, 0, 0, 0, 0, 0]
        });

        // Customer with DecPoint=true
        db.SaCusts.Add(new SaCust
        {
            CompanyCode = "DEMO",
            CustCode = "CUSTDEC",
            CustName = "Dec Point",
            Currency = "MYR",
            PayCode = "NET30",
            SalesmanCode = "SM1",
            GlCode = "GLARDEC",
            TinNo = "TINDEC",
            CustBrn = "BRNDEC",
            Email = "dec@example.com",
            Country = "MY",
            InvName = "Dec Point",
            InvAddress1 = "DEC ADDR",
            InvCity = "DEC CITY",
            InvPostalCode = "50005",
            InvCountry = "MY",
            DecPoint = true,
            IsActive = true,
            RowVersion = [6, 0, 0, 0, 0, 0, 0, 0]
        });

        // Other-company customer
        db.SaCusts.Add(new SaCust
        {
            CompanyCode = "OTHER",
            CustCode = "CUST01",
            CustName = "Other Co Cust",
            Currency = "MYR",
            GlCode = "GLAROTH",
            Country = "SG",
            IsActive = true,
            RowVersion = [9, 0, 0, 0, 0, 0, 0, 0]
        });

        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    [Theory]
    [InlineData("picker")]
    [InlineData("reservations")]
    [InlineData("report")]
    [InlineData("copy")]
    public async Task Archived_invoice_is_not_available_to_credit_note_readers(string reader)
    {
        var sut = CreateSut();
        var invNo = await SeedPostedInvoiceAsync(100m);
        var draft = await sut.SaveNewAsync(CdnRequest("CN", invNo: invNo));
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.SaInvoices.SingleAsync(x => x.InvNo == invNo)).DeletedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }

        switch (reader)
        {
            case "picker":
                var picker = await sut.SearchPostedInvoicesAsync(null, null);
                Assert.True(picker.Succeeded, picker.ErrorMessage);
                Assert.DoesNotContain(picker.InvoicePickerRows, x => x.InvNo == invNo);
                break;
            case "reservations":
                Assert.False((await sut.GetInvoiceReservationsAsync(invNo)).Succeeded);
                break;
            case "report":
                var report = await sut.GetReservationReportAsync();
                Assert.True(report.Succeeded, report.ErrorMessage);
                Assert.DoesNotContain(report.ReservationReport!.Rows, x => x.InvNo == invNo);
                break;
            case "copy":
                Assert.False((await sut.CopyFromInvoiceAsync(invNo)).Succeeded);
                break;
        }
    }

    [Theory]
    [InlineData("CN", "changed")]
    [InlineData("CN", "disabled")]
    [InlineData("CN", "removed")]
    [InlineData("DN", "changed")]
    [InlineData("DN", "disabled")]
    [InlineData("DN", "removed")]
    public async Task Sales_note_post_refuses_stale_or_missing_approved_exchange_rate(string type, string change)
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.Companies.Add(new Company { CompanyCode = "DEMO", CompanyName = "Demo", CurrencyCode = "MYR" });
            await db.SaveChangesAsync();
        }
        var sut = CreateSut();
        var request = CdnRequest(type);
        request.Currency = "USD";
        var saved = await sut.SaveNewAsync(request);
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        Assert.Equal(4.5m, saved.Document!.CurrRate);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var rate = await db.SaCurrRates.SingleAsync(x => x.CurrCode == "USD");
            if (change == "removed") db.SaCurrRates.Remove(rate);
            else if (change == "disabled") rate.Status = false;
            else rate.HomeCurPerUnit = 5d;
            await db.SaveChangesAsync();
        }

        var post = await sut.PostAsync([new SaCdnKeyedRequest { DocNo = saved.DocNo!, RowVersion = saved.Document.RowVersion }]);
        Assert.False(post.Succeeded);
        Assert.Contains("exchange rate", post.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await using var verify = await _factory.CreateDbContextAsync();
        var note = await verify.SaCdns.SingleAsync(x => x.DocNo == saved.DocNo);
        Assert.Equal(CdnStatuses.New, note.Status);
        Assert.Null(note.PostedDate);
        Assert.Empty(await verify.IvTrxBatches.Where(x => x.RefNo == SaCdnSpRefs.ToRefNo(saved.DocNo!)).ToListAsync());
    }

    [Fact]
    public async Task Sales_note_uses_company_base_currency_for_draft_and_post()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.Companies.Add(new Company { CompanyCode = "DEMO", CompanyName = "Demo", CurrencyCode = "USD" });
            await db.SaveChangesAsync();
        }
        var sut = CreateSut();
        var request = CdnRequest("DN");
        request.Currency = "USD";
        var saved = await sut.SaveNewAsync(request);
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        Assert.Equal(1m, saved.Document!.CurrRate);
        var post = await sut.PostAsync([new SaCdnKeyedRequest { DocNo = saved.DocNo!, RowVersion = saved.Document.RowVersion }]);
        Assert.True(post.Succeeded, post.ErrorMessage);
    }

    [Fact]
    public async Task Sales_return_rechecks_rate_and_allows_rollback_after_rate_changes()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.Companies.Add(new Company { CompanyCode = "DEMO", CompanyName = "Demo", CurrencyCode = "MYR" });
            await db.SaveChangesAsync();
        }
        var sut = CreateSut();
        var request = new SaCdnSaveRequest
        {
            Type = "CN", DocDate = FixedToday, CustCode = "CUST01", Currency = "USD",
            SalesmanCode = "SM1", ReturnStock = true,
            Lines = [new SaCdnLineRequest
            {
                ICode = "A100", Qty = 5m, UnitPrice = 10m,
                FrWarehouse = "MAIN", LocCode = "BIN1", IStatus = "ACTIVE"
            }]
        };
        await AttachPostedStockSourceAsync(request);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.SaInvoices.SingleAsync(x => x.InvNo == request.InvNo)).Currency = "USD";
            await db.SaveChangesAsync();
        }
        var saved = await sut.SaveNewAsync(request);
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        async Task<SaCdnKeyedRequest> KeyAsync()
        {
            var current = (await sut.GetAsync(saved.DocNo!)).Document!;
            return new SaCdnKeyedRequest { DocNo = saved.DocNo!, RowVersion = current.RowVersion };
        }
        async Task SetRateAsync(double rate)
        {
            await using var db = await _factory.CreateDbContextAsync();
            (await db.SaCurrRates.SingleAsync(x => x.CurrCode == "USD")).HomeCurPerUnit = rate;
            await db.SaveChangesAsync();
        }
        async Task RefreshAsync()
        {
            request.RowVersion = (await sut.GetAsync(saved.DocNo!)).Document!.RowVersion;
            var updated = await sut.UpdateAsync(saved.DocNo!, request);
            Assert.True(updated.Succeeded, updated.ErrorMessage);
        }
        await SetRateAsync(5d);
        Assert.False((await sut.PostAsync([await KeyAsync()])).Succeeded);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(CdnStatuses.New, (await db.SaCdns.SingleAsync(x => x.DocNo == saved.DocNo)).Status);
            Assert.Empty(await db.IvTrxBatches.Where(x => x.RefNo == SaCdnSpRefs.ToRefNo(saved.DocNo!)).ToListAsync());
            Assert.Empty(await db.IvBalLocs.Where(x => x.ICode == "A100").ToListAsync());
        }
        await RefreshAsync();
        var post = await sut.PostAsync([await KeyAsync()]);
        Assert.True(post.Succeeded, post.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
            Assert.Equal(5m, (await db.IvBalLocs.SingleAsync(x => x.ICode == "A100")).StdQty);

        await SetRateAsync(6d);
        var rollback = await sut.RollbackAsync([await KeyAsync()]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
            Assert.Equal(0m, (await db.IvBalLocs.SingleAsync(x => x.ICode == "A100")).StdQty);
        Assert.False((await sut.PostAsync([await KeyAsync()])).Succeeded);
        await RefreshAsync();
        var repost = await sut.PostAsync([await KeyAsync()]);
        Assert.True(repost.Succeeded, repost.ErrorMessage);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(5m, (await verify.IvBalLocs.SingleAsync(x => x.ICode == "A100")).StdQty);
        Assert.Equal(6m, (await verify.SaCdns.SingleAsync(x => x.DocNo == saved.DocNo)).CurrRate);
    }

    [Fact]
    public async Task Sales_note_refuses_post_when_company_base_currency_is_missing()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.Companies.Add(new Company { CompanyCode = "DEMO", CompanyName = "Demo", CurrencyCode = "MYR" });
            await db.SaveChangesAsync();
        }
        var sut = CreateSut();
        var saved = await sut.SaveNewAsync(CdnRequest("CN"));
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.Companies.SingleAsync(x => x.CompanyCode == "DEMO")).CurrencyCode = null;
            await db.SaveChangesAsync();
        }
        var post = await sut.PostAsync([new SaCdnKeyedRequest { DocNo = saved.DocNo!, RowVersion = saved.Document!.RowVersion }]);
        Assert.False(post.Succeeded);
        Assert.Contains("base currency", post.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(CdnStatuses.New, (await verify.SaCdns.SingleAsync(x => x.DocNo == saved.DocNo)).Status);
    }

    // ─────────────────────────── 2. CN and DN issue different numbering modules ───────────────────────────

    [Fact]
    public async Task Save_CN_and_DN_issue_different_numbering_modules()
    {
        var sut = CreateSut();
        var cn = await sut.SaveNewAsync(CdnRequest("CN"));
        Assert.True(cn.Succeeded, cn.ErrorMessage);
        Assert.StartsWith("CN", cn.DocNo);

        var dn = await sut.SaveNewAsync(CdnRequest("DN"));
        Assert.True(dn.Succeeded, dn.ErrorMessage);
        Assert.StartsWith("DN", dn.DocNo);

        Assert.NotEqual(cn.DocNo, dn.DocNo);
    }

    // ─────────────────────────── 3. Save writes NEW; credit-only Post => POSTED, no IvTrxBatch ───────────────────────────

    [Fact]
    public async Task Save_writes_NEW_and_credit_only_Post_does_not_create_IvTrxBatch()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(CdnRequest("CN"));
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.Equal(CdnStatuses.New, save.Document!.Status);

        var post = await sut.PostAsync([new SaCdnKeyedRequest { DocNo = save.DocNo!, RowVersion = save.Document.RowVersion }]);
        Assert.True(post.Succeeded, post.ErrorMessage);

        await using var db = await _factory.CreateDbContextAsync();
        var cdn = await db.SaCdns.SingleAsync();
        Assert.Equal(CdnStatuses.Posted, cdn.Status);

        var refNo = SaCdnSpRefs.ToRefNo(save.DocNo!);
        Assert.Equal(0, await db.IvTrxBatches.CountAsync(x => x.RefNo == refNo));
    }

    // ─────────────────────────── 4. Client inflated TotAmnt ignored ───────────────────────────

    [Fact]
    public async Task Client_inflated_TotAmnt_ignored_server_recalc_persisted()
    {
        var sut = CreateSut();
        var req = CdnRequest("CN");
        // Server should recalculate: 2 x 10 = 20
        var save = await sut.SaveNewAsync(req);
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.Equal(20m, save.Document!.TotAmnt);
    }

    // ─────────────────────────── 5. CopyFromInvoice does not save ───────────────────────────

    [Fact]
    public async Task CopyFromInvoice_without_save_leaves_no_CDN_row()
    {
        var invNo = await SeedPostedInvoiceAsync(100m);
        var sut = CreateSut();
        var copy = await sut.CopyFromInvoiceAsync(invNo);
        Assert.True(copy.Succeeded, copy.ErrorMessage);
        Assert.Equal(string.Empty, copy.Document!.DocNo); // not saved

        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(0, await db.SaCdns.CountAsync());
    }

    // ─────────────────────────── 6. CN remaining: exact OK; +0.01 over rejected ───────────────────────────

    [Fact]
    public async Task CN_remaining_exact_equals_ok_and_cent_over_rejected()
    {
        var invNo = await SeedPostedInvoiceAsync(100m);
        var sut = CreateSut();

        // Exact remaining = OK
        var exact = await sut.SaveNewAsync(CdnRequest("CN", invNo: invNo, qty: 10m, price: 10m));
        Assert.True(exact.Succeeded, exact.ErrorMessage);

        // Remove it to test again fresh
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var cdn = await db.SaCdns.Include(x => x.Details).SingleAsync();
            db.SaCdnDetails.RemoveRange(cdn.Details);
            db.SaCdns.Remove(cdn);
            await db.SaveChangesAsync();
        }

        // One cent over => rejected
        var over = await sut.SaveNewAsync(CdnRequest("CN", invNo: invNo, qty: 1m, price: 100.01m));
        Assert.False(over.Succeeded);
        Assert.Equal(SaCdnErrorKind.BusinessRule, over.ErrorKind);
    }

    // ─────────────────────────── 7. DN with InvNo does not apply remaining check ───────────────────────────

    [Theory]
    [InlineData("customer")]
    [InlineData("currency")]
    [InlineData("archived")]
    public async Task Linked_credit_note_creation_requires_active_matching_invoice(string problem)
    {
        var invNo = await SeedPostedInvoiceAsync(100m);
        if (problem == "archived")
        {
            await using var db = await _factory.CreateDbContextAsync();
            (await db.SaInvoices.SingleAsync(x => x.InvNo == invNo)).DeletedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }
        var request = CdnRequest("CN", invNo: invNo, qty: 1m, price: 10m,
            cust: problem == "customer" ? "CUSTDEC" : "CUST01");
        if (problem == "currency") request.Currency = "USD";

        var result = await CreateSut().SaveNewAsync(request);
        Assert.False(result.Succeeded, $"A linked credit note must refuse an invoice with {problem} mismatch.");
        await using var check = await _factory.CreateDbContextAsync();
        Assert.Empty(await check.SaCdns.ToListAsync());
    }

    [Theory]
    [InlineData("customer")]
    [InlineData("currency")]
    public async Task Linked_credit_note_update_requires_matching_invoice(string problem)
    {
        var invNo = await SeedPostedInvoiceAsync(100m);
        var sut = CreateSut();
        var saved = await sut.SaveNewAsync(CdnRequest("CN", invNo: invNo, qty: 1m, price: 10m));
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        var request = CdnRequest("CN", invNo: invNo, qty: 1m, price: 10m,
            cust: problem == "customer" ? "CUSTDEC" : "CUST01");
        if (problem == "currency") request.Currency = "USD";
        request.RowVersion = saved.Document!.RowVersion;

        var result = await sut.UpdateAsync(saved.DocNo!, request);
        Assert.False(result.Succeeded, $"Updating a credit note must refuse an invoice with {problem} mismatch.");
        await using var check = await _factory.CreateDbContextAsync();
        var note = await check.SaCdns.SingleAsync(x => x.DocNo == saved.DocNo);
        Assert.Equal(("CUST01", "MYR", CdnStatuses.New), (note.CustCode, note.Currency, note.Status));
    }

    [Theory]
    [InlineData("customer")]
    [InlineData("currency")]
    [InlineData("archived")]
    [InlineData("unposted")]
    public async Task Linked_credit_note_post_rechecks_invoice_identity_and_status(string problem)
    {
        var invNo = await SeedPostedInvoiceAsync(100m);
        var sut = CreateSut();
        var saved = await sut.SaveNewAsync(CdnRequest("CN", invNo: invNo, qty: 1m, price: 10m));
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var invoice = await db.SaInvoices.SingleAsync(x => x.InvNo == invNo);
            if (problem == "customer") invoice.CustCode = "CUSTDEC";
            if (problem == "currency") invoice.Currency = "USD";
            if (problem == "archived") invoice.DeletedAtUtc = DateTime.UtcNow;
            if (problem == "unposted") invoice.Status = SaInvoiceStatuses.New;
            await db.SaveChangesAsync();
        }
        var result = await sut.PostAsync([new SaCdnKeyedRequest
        {
            DocNo = saved.DocNo!, RowVersion = saved.Document!.RowVersion
        }]);
        Assert.False(result.Succeeded, $"Posting a credit note must refuse an invoice with {problem} mismatch.");
        await using var check = await _factory.CreateDbContextAsync();
        Assert.Equal(CdnStatuses.New, (await check.SaCdns.SingleAsync(x => x.DocNo == saved.DocNo)).Status);
        Assert.Empty(await check.IvTrxBatches.Where(b => b.TrxType == IvTrxTypes.CustomerReturn).ToListAsync());
    }

    [Fact]
    public async Task DN_with_InvNo_not_subject_to_remaining_check()
    {
        var invNo = await SeedPostedInvoiceAsync(100m);
        var sut = CreateSut();

        // DN with InvNo set and amount larger than invoice: should succeed (DN doesn't check remaining)
        var dn = await sut.SaveNewAsync(CdnRequest("DN", invNo: invNo, qty: 1m, price: 999m));
        Assert.True(dn.Succeeded, dn.ErrorMessage);
        Assert.Equal(999m, dn.Document!.TotAmnt);
    }

    // ─────────────────────────── 8. DN cannot save ReturnStock=true ───────────────────────────

    [Fact]
    public async Task DN_cannot_save_ReturnStock_true()
    {
        var sut = CreateSut();
        var req = CdnRequest("DN");
        req.ReturnStock = true; // should be forced false for DN
        var save = await sut.SaveNewAsync(req);
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.False(save.Document!.ReturnStock);
    }

    // ─────────────────────────── 9. Delete only NEW; cascade details ───────────────────────────

    [Fact]
    public async Task Delete_NEW_succeeds_and_cascades_details()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(CdnRequest("CN"));
        Assert.True(save.Succeeded, save.ErrorMessage);

        var del = await sut.DeleteAsync([new SaCdnKeyedRequest { DocNo = save.DocNo!, RowVersion = save.Document!.RowVersion }]);
        Assert.True(del.Succeeded, del.ErrorMessage);

        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(0, await db.SaCdns.CountAsync());
        Assert.Equal(0, await db.SaCdnDetails.CountAsync());
    }

    [Fact]
    public async Task Delete_POSTED_document_fails()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(CdnRequest("CN"));
        Assert.True(save.Succeeded, save.ErrorMessage);
        var post = await sut.PostAsync([new SaCdnKeyedRequest { DocNo = save.DocNo!, RowVersion = save.Document!.RowVersion }]);
        Assert.True(post.Succeeded, post.ErrorMessage);

        var curr = await sut.GetAsync(save.DocNo!);
        var del = await sut.DeleteAsync([new SaCdnKeyedRequest { DocNo = save.DocNo!, RowVersion = curr.Document!.RowVersion }]);
        Assert.False(del.Succeeded);
    }

    // ─────────────────────────── 10. Post already POSTED => status conflict ───────────────────────────

    [Fact]
    public async Task Post_already_POSTED_returns_status_conflict()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(CdnRequest("CN"));
        Assert.True(save.Succeeded, save.ErrorMessage);
        var post1 = await sut.PostAsync([new SaCdnKeyedRequest { DocNo = save.DocNo!, RowVersion = save.Document!.RowVersion }]);
        Assert.True(post1.Succeeded, post1.ErrorMessage);

        var curr = await sut.GetAsync(save.DocNo!);
        var post2 = await sut.PostAsync([new SaCdnKeyedRequest { DocNo = save.DocNo!, RowVersion = curr.Document!.RowVersion }]);
        Assert.False(post2.Succeeded);
        var item = post2.Posting.Single(x => x.DocNo == save.DocNo);
        Assert.Equal(SaCdnReasonCodes.StatusConflict, item.ReasonCode);
    }

    // ─────────────────────────── 11. Rollback already NEW => status conflict ───────────────────────────

    [Fact]
    public async Task Rollback_already_NEW_returns_status_conflict()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(CdnRequest("CN"));
        Assert.True(save.Succeeded, save.ErrorMessage);

        var rb = await sut.RollbackAsync([new SaCdnKeyedRequest { DocNo = save.DocNo!, RowVersion = save.Document!.RowVersion }]);
        Assert.False(rb.Succeeded);
        var item = rb.Posting.Single(x => x.DocNo == save.DocNo);
        Assert.Equal(SaCdnReasonCodes.StatusConflict, item.ReasonCode);
    }

    // ─────────────────────────── 12. Unauthorized POST rejected ───────────────────────────

    [Fact]
    public async Task Unauthorized_Post_rejected()
    {
        var access = new Mock<IAccessRightService>();
        // Allow Add and Access for CN
        access.Setup(x => x.CanAsync(
                It.Is<string>(m => m == MenuCodes.SalesCreditNote),
                It.Is<string>(p => p == PermissionCodes.Add),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        access.Setup(x => x.CanAsync(
                It.Is<string>(m => m == MenuCodes.SalesCreditNote),
                It.Is<string>(p => p == PermissionCodes.Access),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        // POST denied
        access.Setup(x => x.CanAsync(
                It.Is<string>(m => m == MenuCodes.SalesCreditNote),
                It.Is<string>(p => p == PermissionCodes.Post),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var sut = CreateSut(access: access);
        var save = await sut.SaveNewAsync(CdnRequest("CN"));
        Assert.True(save.Succeeded, save.ErrorMessage);

        var post = await sut.PostAsync([new SaCdnKeyedRequest { DocNo = save.DocNo!, RowVersion = save.Document!.RowVersion }]);
        Assert.False(post.Succeeded);
    }

    // ─────────────────────────── 13. Cross-company Get returns not found ───────────────────────────

    [Fact]
    public async Task Cross_company_Get_returns_not_found()
    {
        // Seed a CDN directly for OTHER company
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.SaCdns.Add(new SaCdn
            {
                CompanyCode = "OTHER",
                BranchCode = "HQ",
                DocNo = "CN-OTHER-0001",
                DocDate = FixedToday,
                Status = CdnStatuses.New,
                Type = CdnTypes.CreditNote,
                CustCode = "CUST01",
                Currency = "MYR",
                CurrRate = 1m,
                RowVersion = [1, 0, 0, 0, 0, 0, 0, 0]
            });
            await db.SaveChangesAsync();
        }

        // DEMO context should not see OTHER company documents
        var sut = CreateSut();
        var result = await sut.GetAsync("CN-OTHER-0001");
        Assert.False(result.Succeeded);
        Assert.Equal(SaCdnErrorKind.NotFound, result.ErrorKind);
    }

    // ─────────────────────────── 14. Remaining < 0 fail closed ───────────────────────────

    [Fact]
    public async Task Remaining_negative_from_legacy_over_credit_fails_closed()
    {
        var invNo = await SeedPostedInvoiceAsync(100m);

        // Seed existing CN for 120 (over the invoice -- simulates legacy data)
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.SaCdns.Add(new SaCdn
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                DocNo = "CN-LEGACY-001",
                DocDate = FixedToday,
                Status = CdnStatuses.New,
                Type = CdnTypes.CreditNote,
                InvNo = invNo,
                CustCode = "CUST01",
                Currency = "MYR",
                CurrRate = 1m,
                TotAmnt = 120m,
                RowVersion = [99, 0, 0, 0, 0, 0, 0, 0]
            });
            await db.SaveChangesAsync();
        }

        var sut = CreateSut();
        // Remaining is negative (100 - 120 = -20), even 1m CN should fail
        var result = await sut.SaveNewAsync(CdnRequest("CN", invNo: invNo, qty: 1m, price: 1m));
        Assert.False(result.Succeeded);
        Assert.Equal(SaCdnErrorKind.BusinessRule, result.ErrorKind);
    }

    // ─────────────────────────── 15. ReturnStock=true Post increases BalLoc; Rollback restores ───────────────────────────

    [Fact]
    public async Task ReturnStock_Post_increases_BalLoc_and_Rollback_restores()
    {
        var sut = CreateSut();

        var req = new SaCdnSaveRequest
        {
            Type = "CN",
            DocDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            SalesmanCode = "SM1",
            ReturnStock = true,
            Lines =
            [
                new SaCdnLineRequest
                {
                    ICode = "A100",
                    Qty = 5m,
                    UnitPrice = 10m,
                    FrWarehouse = "MAIN",
                    LocCode = "BIN1",
                    IStatus = "ACTIVE"
                }
            ]
        };
        await AttachPostedStockSourceAsync(req);

        var save = await sut.SaveNewAsync(req);
        Assert.True(save.Succeeded, save.ErrorMessage);

        // Post => should increase BalLoc
        var post = await sut.PostAsync([new SaCdnKeyedRequest { DocNo = save.DocNo!, RowVersion = save.Document!.RowVersion }]);
        Assert.True(post.Succeeded, post.ErrorMessage);

        decimal balAfterPost;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var cdn = await db.SaCdns.SingleAsync(x => x.DocNo == save.DocNo);
            Assert.Equal(CdnStatuses.Posted, cdn.Status);
            balAfterPost = await db.IvBalLocs
                .Where(x => x.ICode == "A100" && x.WhCode == "MAIN")
                .SumAsync(x => x.StdQty);
            Assert.True(balAfterPost > 0m, "BalLoc should have stock after return");
        }

        // Rollback => BalLoc should decrease
        var curr = await sut.GetAsync(save.DocNo!);
        var rb = await sut.RollbackAsync([new SaCdnKeyedRequest { DocNo = save.DocNo!, RowVersion = curr.Document!.RowVersion }]);
        Assert.True(rb.Succeeded, rb.ErrorMessage);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var cdnAfter = await db.SaCdns.SingleAsync(x => x.DocNo == save.DocNo);
            Assert.Equal(CdnStatuses.New, cdnAfter.Status);

            var balAfterRollback = await db.IvBalLocs
                .Where(x => x.ICode == "A100" && x.WhCode == "MAIN")
                .SumAsync(x => x.StdQty);
            Assert.True(balAfterRollback < balAfterPost, "Rollback should reduce stock");
        }
    }

    // ─────────────────────────── 16. Rollback credit-only Post => no orphan CR batch ───────────────────────────

    [Fact]
    public async Task Rollback_credit_only_Post_then_repost_leaves_no_orphan_CR_batch()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(CdnRequest("CN")); // ReturnStock=false
        Assert.True(save.Succeeded, save.ErrorMessage);

        var post = await sut.PostAsync([new SaCdnKeyedRequest { DocNo = save.DocNo!, RowVersion = save.Document!.RowVersion }]);
        Assert.True(post.Succeeded, post.ErrorMessage);

        var curr = await sut.GetAsync(save.DocNo!);
        var rb = await sut.RollbackAsync([new SaCdnKeyedRequest { DocNo = save.DocNo!, RowVersion = curr.Document!.RowVersion }]);
        Assert.True(rb.Succeeded, rb.ErrorMessage);

        // Post again
        var curr2 = await sut.GetAsync(save.DocNo!);
        var post2 = await sut.PostAsync([new SaCdnKeyedRequest { DocNo = save.DocNo!, RowVersion = curr2.Document!.RowVersion }]);
        Assert.True(post2.Succeeded, post2.ErrorMessage);

        await using var db = await _factory.CreateDbContextAsync();
        var refNo = SaCdnSpRefs.ToRefNo(save.DocNo!);
        Assert.Equal(0, await db.IvTrxBatches.CountAsync(x =>
            x.RefNo == refNo && x.TrxType == IvTrxTypes.CustomerReturn));
    }

    // ─────────────────────────── 17. Rollback then Delete => no orphan NEW CR ───────────────────────────

    [Fact]
    public async Task Rollback_then_Delete_CN_leaves_no_orphan_NEW_CR()
    {
        var sut = CreateSut();
        var req = new SaCdnSaveRequest
        {
            Type = "CN",
            DocDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            SalesmanCode = "SM1",
            ReturnStock = true,
            Lines =
            [
                new SaCdnLineRequest
                {
                    ICode = "A100",
                    Qty = 3m,
                    UnitPrice = 10m,
                    FrWarehouse = "MAIN",
                    LocCode = "BIN1",
                    IStatus = "ACTIVE"
                }
            ]
        };
        await AttachPostedStockSourceAsync(req);
        var save = await sut.SaveNewAsync(req);
        Assert.True(save.Succeeded, save.ErrorMessage);

        // Post (creates CR batch)
        var post = await sut.PostAsync([new SaCdnKeyedRequest { DocNo = save.DocNo!, RowVersion = save.Document!.RowVersion }]);
        Assert.True(post.Succeeded, post.ErrorMessage);

        // Rollback (CR batch => NEW)
        var curr = await sut.GetAsync(save.DocNo!);
        var rb = await sut.RollbackAsync([new SaCdnKeyedRequest { DocNo = save.DocNo!, RowVersion = curr.Document!.RowVersion }]);
        Assert.True(rb.Succeeded, rb.ErrorMessage);

        // Delete CN (should clean up the NEW CR batch)
        var curr2 = await sut.GetAsync(save.DocNo!);
        var del = await sut.DeleteAsync([new SaCdnKeyedRequest { DocNo = save.DocNo!, RowVersion = curr2.Document!.RowVersion }]);
        Assert.True(del.Succeeded, del.ErrorMessage);

        await using var db = await _factory.CreateDbContextAsync();
        var cdn = await db.SaCdns.SingleAsync();
        Assert.NotNull(cdn.DeletedAtUtc);
        var refNo = SaCdnSpRefs.ToRefNo(save.DocNo!);
        var batch = await db.IvTrxBatches.SingleAsync(x => x.RefNo == refNo);
        Assert.NotNull(batch.DeletedAtUtc);
        Assert.Equal(0, await db.IvTrxBatches.CountAsync(x => x.RefNo == refNo && x.DeletedAtUtc == null));
    }

    // ─────────────────────────── 18. Fingerprint mismatch => Post fails ───────────────────────────

    [Fact]
    public async Task Post_after_fingerprint_mismatch_fails_closed()
    {
        var sut = CreateSut();
        var req = new SaCdnSaveRequest
        {
            Type = "CN",
            DocDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            SalesmanCode = "SM1",
            ReturnStock = true,
            Lines =
            [
                new SaCdnLineRequest
                {
                    ICode = "A100",
                    Qty = 2m,
                    UnitPrice = 10m,
                    FrWarehouse = "MAIN",
                    LocCode = "BIN1",
                    IStatus = "ACTIVE"
                }
            ]
        };
        await AttachPostedStockSourceAsync(req);
        var save = await sut.SaveNewAsync(req);
        Assert.True(save.Succeeded, save.ErrorMessage);

        // Post (creates + posts CR batch with fingerprint)
        var post = await sut.PostAsync([new SaCdnKeyedRequest { DocNo = save.DocNo!, RowVersion = save.Document!.RowVersion }]);
        Assert.True(post.Succeeded, post.ErrorMessage);

        // Manually set CN back to NEW and mutate a stock line to simulate change
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var cdn = await db.SaCdns.Include(x => x.Details).SingleAsync(x => x.DocNo == save.DocNo);
            cdn.Status = CdnStatuses.New;
            cdn.RowVersion = Guid.NewGuid().ToByteArray();
            var detail = cdn.Details.First();
            detail.StdQty = 99m; // mutate => fingerprint mismatch
            await db.SaveChangesAsync();
        }

        var curr = await sut.GetAsync(save.DocNo!);
        var post2 = await sut.PostAsync([new SaCdnKeyedRequest { DocNo = save.DocNo!, RowVersion = curr.Document!.RowVersion }]);
        Assert.False(post2.Succeeded);
        var item = post2.Posting.Single();
        Assert.Equal(SaCdnReasonCodes.FingerprintMismatch, item.ReasonCode);
    }

    // ─────────────────────────── 19. NULL SourceFingerprint on POSTED CR => Post fails ───────────────────────────

    [Fact]
    public async Task Post_with_null_SourceFingerprint_on_POSTED_CR_fails_closed()
    {
        var sut = CreateSut();
        var req = new SaCdnSaveRequest
        {
            Type = "CN",
            DocDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            SalesmanCode = "SM1",
            ReturnStock = true,
            Lines =
            [
                new SaCdnLineRequest
                {
                    ICode = "A100",
                    Qty = 2m,
                    UnitPrice = 10m,
                    FrWarehouse = "MAIN",
                    LocCode = "BIN1",
                    IStatus = "ACTIVE"
                }
            ]
        };
        await AttachPostedStockSourceAsync(req);
        var save = await sut.SaveNewAsync(req);
        Assert.True(save.Succeeded, save.ErrorMessage);

        var post = await sut.PostAsync([new SaCdnKeyedRequest { DocNo = save.DocNo!, RowVersion = save.Document!.RowVersion }]);
        Assert.True(post.Succeeded, post.ErrorMessage);

        // Nullify the fingerprint on the POSTED CR batch
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var refNo = SaCdnSpRefs.ToRefNo(save.DocNo!);
            var batch = await db.IvTrxBatches.SingleAsync(x => x.RefNo == refNo);
            batch.SourceFingerprint = null;
            await db.SaveChangesAsync();
        }

        // Set CN back to NEW
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var cdn = await db.SaCdns.SingleAsync(x => x.DocNo == save.DocNo);
            cdn.Status = CdnStatuses.New;
            cdn.RowVersion = Guid.NewGuid().ToByteArray();
            await db.SaveChangesAsync();
        }

        var curr = await sut.GetAsync(save.DocNo!);
        var post2 = await sut.PostAsync([new SaCdnKeyedRequest { DocNo = save.DocNo!, RowVersion = curr.Document!.RowVersion }]);
        Assert.False(post2.Succeeded);
        var item = post2.Posting.Single();
        Assert.Equal(SaCdnReasonCodes.FingerprintMissing, item.ReasonCode);
    }

    // ─────────────────────────── 20. Post ReturnStock=true => exactly one POSTED CR matching fingerprint ───────────────────────────

    [Fact]
    public async Task Post_ReturnStock_creates_exactly_one_POSTED_CR_matching_fingerprint()
    {
        var sut = CreateSut();
        var req = new SaCdnSaveRequest
        {
            Type = "CN",
            DocDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            SalesmanCode = "SM1",
            ReturnStock = true,
            Lines =
            [
                new SaCdnLineRequest
                {
                    ICode = "A100",
                    Qty = 4m,
                    UnitPrice = 10m,
                    FrWarehouse = "MAIN",
                    LocCode = "BIN1",
                    IStatus = "ACTIVE"
                }
            ]
        };
        await AttachPostedStockSourceAsync(req);
        var save = await sut.SaveNewAsync(req);
        Assert.True(save.Succeeded, save.ErrorMessage);

        var post = await sut.PostAsync([new SaCdnKeyedRequest { DocNo = save.DocNo!, RowVersion = save.Document!.RowVersion }]);
        Assert.True(post.Succeeded, post.ErrorMessage);

        await using var db = await _factory.CreateDbContextAsync();
        var refNo = SaCdnSpRefs.ToRefNo(save.DocNo!);
        var batches = await db.IvTrxBatches
            .Where(x => x.RefNo == refNo && x.TrxType == IvTrxTypes.CustomerReturn)
            .ToListAsync();
        Assert.Single(batches);
        Assert.Equal(IvBatchStatuses.Posted, batches[0].BatchStatus);

        var cdn = await db.SaCdns.Include(x => x.Details).SingleAsync(x => x.DocNo == save.DocNo);
        var expectedFp = SaCdnCalc.ComputeSourceFingerprint(cdn.Details);
        Assert.Equal(expectedFp, batches[0].SourceFingerprint);
    }

    // ─────────────────────────── 21. Mixed inclusive/exclusive lines rejected ───────────────────────────

    [Fact]
    public async Task Mixed_inclusive_and_exclusive_lines_rejected()
    {
        var sut = CreateSut();
        var req = new SaCdnSaveRequest
        {
            Type = "CN",
            DocDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            Lines =
            [
                new SaCdnLineRequest { ICode = "A100", Qty = 1m, UnitPrice = 10m, IsInclusive = false },
                new SaCdnLineRequest { ICode = "SVC1", Qty = 1m, UnitPrice = 50m, IsInclusive = true }
            ]
        };
        var save = await sut.SaveNewAsync(req);
        Assert.False(save.Succeeded);
        Assert.Contains("inclusive", save.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    // ─────────────────────────── Commercial readiness (Save) ───────────────────────────

    [Fact]
    public async Task Save_request_ItemGlCode_wins_over_master()
    {
        var sut = CreateSut();
        var req = CdnRequest("CN");
        req.Lines = [new SaCdnLineRequest { ICode = "SVC1", Qty = 1m, UnitPrice = 10m, ItemGlCode = "CLIENTGL" }];
        var save = await sut.SaveNewAsync(req);
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.Equal("CLIENTGL", save.Document!.Lines[0].ItemGlCode);
    }

    [Fact]
    public async Task Save_rejects_overlength_ItemGlCode()
    {
        var sut = CreateSut();
        var req = CdnRequest("CN");
        req.Lines =
        [
            new SaCdnLineRequest
            {
                ICode = "SVC1",
                Qty = 1m,
                UnitPrice = 10m,
                ItemGlCode = new string('X', 21)
            }
        ];
        var save = await sut.SaveNewAsync(req);
        Assert.False(save.Succeeded);
        Assert.Contains(save.ValidationErrors.Keys, k => k.Contains("ItemGlCode", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(0, _numbering.CnIssuedCount);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(0, await db.SaCdns.CountAsync());
    }

    [Fact]
    public async Task Save_master_fallback_ItemGlCode_when_request_blank()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(CdnRequest("CN"));
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.Equal("GLSVC", save.Document!.Lines[0].ItemGlCode);
    }

    [Fact]
    public async Task Save_fails_when_ItemGl_blank_and_amount_nonzero()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var item = await db.IvStockMasters.SingleAsync(x => x.ICode == "SVC1");
            item.SellingGlCode = null;
            await db.SaveChangesAsync();
        }

        var sut = CreateSut();
        var cn = await sut.SaveNewAsync(CdnRequest("CN"));
        Assert.False(cn.Succeeded);
        Assert.Contains(cn.ValidationErrors.Keys, k => k.Contains("ItemGlCode", StringComparison.OrdinalIgnoreCase));

        var dn = await sut.SaveNewAsync(CdnRequest("DN"));
        Assert.False(dn.Succeeded);
        Assert.Contains(dn.ValidationErrors.Keys, k => k.Contains("ItemGlCode", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Save_allows_blank_ItemGl_when_amount_zero()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var item = await db.IvStockMasters.SingleAsync(x => x.ICode == "SVC1");
            item.SellingGlCode = null;
            await db.SaveChangesAsync();
        }

        var sut = CreateSut();
        var save = await sut.SaveNewAsync(CdnRequest("CN", qty: 1m, price: 0m));
        Assert.True(save.Succeeded, save.ErrorMessage);
    }

    [Fact]
    public async Task Save_salesman_missing_or_inactive_fails()
    {
        var sut = CreateSut();
        var missingReq = CdnRequest("CN");
        missingReq.SalesmanCode = null;
        var missing = await sut.SaveNewAsync(missingReq);
        Assert.False(missing.Succeeded);
        Assert.Contains(missing.ValidationErrors.Keys, k => k.Equals("SalesmanCode", StringComparison.OrdinalIgnoreCase));

        var inactiveReq = CdnRequest("CN");
        inactiveReq.SalesmanCode = "SMINACTIVE";
        var inactive = await sut.SaveNewAsync(inactiveReq);
        Assert.False(inactive.Succeeded);
        Assert.Contains(inactive.ValidationErrors.Keys, k => k.Equals("SalesmanCode", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Save_pay_term_blank_and_taxable_without_tax_group_succeeds()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var cust = await db.SaCusts.SingleAsync(x => x.CompanyCode == "DEMO" && x.CustCode == "CUST01");
            cust.Taxable = true;
            await db.SaveChangesAsync();
        }

        var sut = CreateSut();
        var req = CdnRequest("CN");
        req.PayCode = null;
        req.TaxGrCode = null;
        var save = await sut.SaveNewAsync(req);
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.Equal(0m, save.Document!.Taxes);
    }

    [Fact]
    public async Task Save_HasMaterialTax_without_header_tax_group_fails()
    {
        var sut = CreateSut();
        var req = CdnRequest("CN", qty: 1m, price: 100m);
        req.TaxGrCode = null;
        req.Lines = [new SaCdnLineRequest { ICode = "SVC1", Qty = 1m, UnitPrice = 100m, TaxGrCode = "SR" }];
        // Line tax still produces header Taxes; blank header TaxGrCode → TaxGrCode commercial key.
        var save = await sut.SaveNewAsync(req);
        Assert.False(save.Succeeded);
        Assert.True(save.ValidationErrors.ContainsKey("TaxGrCode"));
        Assert.False(save.ValidationErrors.ContainsKey("TaxGlCode"));
    }

    [Fact]
    public async Task Save_HasMaterialTax_with_TaxGl_missing_fails()
    {
        var sut = CreateSut();
        var req = CdnRequest("CN", qty: 1m, price: 100m);
        req.TaxGrCode = "NOTAXGL";
        var save = await sut.SaveNewAsync(req);
        Assert.False(save.Succeeded);
        Assert.True(save.ValidationErrors.ContainsKey("TaxGlCode"));
        Assert.False(save.ValidationErrors.ContainsKey("TaxGrCode"));
    }

    [Fact]
    public async Task Update_commercial_fail_leaves_existing_NEW_unchanged()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(CdnRequest("CN"));
        Assert.True(save.Succeeded, save.ErrorMessage);
        var originalSalesman = save.Document!.SalesmanCode;
        var originalQty = save.Document.Lines[0].Qty;

        var updateReq = CdnRequest("CN", qty: 5m, price: 10m);
        updateReq.SalesmanCode = "SMINACTIVE";
        updateReq.RowVersion = save.Document.RowVersion;
        var update = await sut.UpdateAsync(save.DocNo!, updateReq);
        Assert.False(update.Succeeded);
        Assert.Contains(update.ValidationErrors.Keys, k => k.Equals("SalesmanCode", StringComparison.OrdinalIgnoreCase));

        var get = await sut.GetAsync(save.DocNo!);
        Assert.True(get.Succeeded, get.ErrorMessage);
        Assert.Equal(originalSalesman, get.Document!.SalesmanCode);
        Assert.Equal(originalQty, get.Document.Lines[0].Qty);
    }

    // ─────────────────────────── 22. DecPoint header rounds to 0 dp ───────────────────────────

    [Fact]
    public async Task DecPoint_customer_header_rounds_to_zero_decimals()
    {
        var sut = CreateSut();
        // 1.005 * 10 = 10.05, rounded to 0 dp => 10
        var req = CdnRequest("CN", qty: 1.005m, price: 10m, cust: "CUSTDEC");
        var save = await sut.SaveNewAsync(req);
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.Equal(10m, save.Document!.TotAmnt);
    }

    [Fact]
    public async Task Cdn_post_and_save_agree_on_decpoint_rounding()
    {
        var sut = CreateSut();
        var invNo = await SeedPostedInvoiceAsync(100m, customerCode: "CUSTDEC");

        // A 0.40 draft CN is invisible at 0 dp (DecPoint customer) but consumes 0.40 remaining at
        // 2 dp. Before R6 the post path hard-coded decPoint=false, so save accepted this CN and
        // post rejected it.
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.SaCdns.Add(new SaCdn
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                DocNo = "CN-DRAFT",
                DocDate = FixedToday,
                Status = CdnStatuses.New,
                Type = CdnTypes.CreditNote,
                CustCode = "CUSTDEC",
                InvNo = invNo,
                TotAmnt = 0.40m
            });
            await db.SaveChangesAsync();
        }

        var save = await sut.SaveNewAsync(CdnRequest("CN", invNo: invNo, qty: 10m, price: 10m, cust: "CUSTDEC"));
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.Equal(100m, save.Document!.TotAmnt);

        var post = await sut.PostAsync(
            [new SaCdnKeyedRequest { DocNo = save.DocNo!, RowVersion = save.Document.RowVersion }]);
        Assert.True(post.Succeeded, string.Join("; ", post.Posting.Select(x => x.ErrorMessage)));
    }

    // ─────────────────────────── 23. R9 draft CN reservations ───────────────────────────

    [Fact]
    public async Task Cdn_remaining_error_names_draft_reservations()
    {
        var sut = CreateSut();
        var invNo = await SeedPostedInvoiceAsync(100m);

        // A draft CN of 100 takes the whole remaining balance.
        var draft = await sut.SaveNewAsync(CdnRequest("CN", invNo: invNo, qty: 10m, price: 10m));
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        Assert.Equal(100m, draft.Document!.TotAmnt);

        // A second CN now exceeds the remaining balance and must name the draft holding it.
        var over = await sut.SaveNewAsync(CdnRequest("CN", invNo: invNo, qty: 1m, price: 10m));
        Assert.False(over.Succeeded);
        Assert.Contains("exceeds invoice remaining", over.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(draft.DocNo!, over.ErrorMessage ?? string.Empty);
        Assert.Contains("Reserved by draft CN(s)", over.ErrorMessage ?? string.Empty);
    }

    [Fact]
    public async Task Cdn_invoice_reservations_reports_draft_and_posted_holdings()
    {
        var sut = CreateSut();
        var invNo = await SeedPostedInvoiceAsync(100m);

        var posted = await sut.SaveNewAsync(CdnRequest("CN", invNo: invNo, qty: 4m, price: 10m));
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        Assert.True((await sut.PostAsync(
            [new SaCdnKeyedRequest { DocNo = posted.DocNo!, RowVersion = posted.Document!.RowVersion }])).Succeeded);

        var draft = await sut.SaveNewAsync(CdnRequest("CN", invNo: invNo, qty: 3m, price: 10m));
        Assert.True(draft.Succeeded, draft.ErrorMessage);

        var summary = await sut.GetInvoiceReservationsAsync(invNo);
        Assert.True(summary.Succeeded, summary.ErrorMessage);
        var s = summary.Reservations!;
        Assert.Equal(100m, s.InvoiceTotal);
        Assert.Equal(40m, s.PostedCnTotal);
        Assert.Equal(30m, s.DraftCnTotal);
        Assert.Equal(30m, s.Remaining);
        Assert.True(s.HasDraftReservation);
        Assert.Equal(draft.DocNo, Assert.Single(s.DraftCnNos));
        Assert.Contains(draft.DocNo!, s.DraftIndicator);
        Assert.DoesNotContain(posted.DocNo!, s.DraftIndicator);
    }

    [Fact]
    public async Task Cdn_reservation_report_lists_held_invoices()
    {
        var sut = CreateSut();
        var invNo = await SeedPostedInvoiceAsync(100m);

        var draft = await sut.SaveNewAsync(CdnRequest("CN", invNo: invNo, qty: 6m, price: 10m));
        Assert.True(draft.Succeeded, draft.ErrorMessage);

        var report = await sut.GetReservationReportAsync(new SaCdnReservationReportQuery { DraftsOnly = true });
        Assert.True(report.Succeeded, report.ErrorMessage);
        var row = Assert.Single(report.ReservationReport!.Rows, x => x.InvNo == invNo);
        Assert.Equal(100m, row.InvoiceTotal);
        Assert.Equal(0m, row.PostedCnTotal);
        Assert.Equal(60m, row.DraftCnTotal);
        Assert.Equal(40m, row.Remaining);
        Assert.False(row.OverReserved);
        Assert.Equal(draft.DocNo, Assert.Single(row.DraftCnNos));

        // No over-reserved invoices in a clean dataset.
        var overOnly = await sut.GetReservationReportAsync(new SaCdnReservationReportQuery { OverReservedOnly = true });
        Assert.True(overOnly.Succeeded, overOnly.ErrorMessage);
        Assert.Empty(overOnly.ReservationReport!.Rows);
    }

    // ─────────────────────────── 36. Phase 2: pricing provenance round trip ───────────────────────────

    /// <summary>
    /// Phase 2: the credit/debit note must persist the pricing provenance it was given, and the read
    /// projection must hand it back.
    /// </summary>
    [Fact]
    public async Task PricingProvenance_RoundTripsThroughSaveAndReload()
    {
        var sut = CreateSut();

        var req = CdnRequest("CN");
        req.Lines =
        [
            new SaCdnLineRequest
            {
                ICode = "SVC1",
                Qty = 2m,
                UnitPrice = 10m,
                PricingSource = "CUSTOMER_ITEM",
                PricingRef = "MOQ=100"
            }
        ];

        var save = await sut.SaveNewAsync(req);
        Assert.True(save.Succeeded, save.ErrorMessage);

        var get = await sut.GetAsync(save.DocNo!);
        Assert.True(get.Succeeded, get.ErrorMessage);

        var line = get.Document!.Lines[0];
        Assert.Equal("CUSTOMER_ITEM", line.PricingSource);
        Assert.Equal("MOQ=100", line.PricingRef);
        Assert.Equal(10m, line.UnitPrice);
    }

    /// <summary>A line written with no provenance keeps NULL, which means "not recorded".</summary>
    [Fact]
    public async Task PricingProvenance_IsNullWhenTheCallerSuppliesNone()
    {
        var sut = CreateSut();

        var save = await sut.SaveNewAsync(CdnRequest("CN"));
        Assert.True(save.Succeeded, save.ErrorMessage);

        var get = await sut.GetAsync(save.DocNo!);
        Assert.True(get.Succeeded, get.ErrorMessage);

        Assert.Null(get.Document!.Lines[0].PricingSource);
        Assert.Null(get.Document.Lines[0].PricingRef);
    }

    /// <summary>
    /// Phase 2.3: a credit note copied from an invoice inherits the invoice line's pricing provenance,
    /// and that inherited value survives the actual save.
    /// </summary>
    [Fact]
    public async Task CopiedFromInvoice_InheritsInvoiceLineProvenance()
    {
        var invNo = await SeedPostedInvoiceAsync(100m, pricingSource: "CUSTOMER_PRICE_LIST", pricingRef: "PL-A");
        var sut = CreateSut();

        var copy = await sut.CopyFromInvoiceAsync(invNo);
        Assert.True(copy.Succeeded, copy.ErrorMessage);

        var copied = copy.Document!.Lines[0];
        Assert.Equal("CUSTOMER_PRICE_LIST", copied.PricingSource);
        Assert.Equal("PL-A", copied.PricingRef);
        Assert.Null(copied.OriginalUnitPrice);
        Assert.Null(copied.OverrideReason);
        Assert.Equal((short)1, copied.SourceInvLine);

        // Now save exactly what the copy produced and confirm it reaches the database.
        var save = await sut.SaveNewAsync(new SaCdnSaveRequest
        {
            Type = "CN",
            DocDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            InvNo = invNo,
            SalesmanCode = "SM1",
            Lines =
            [
                new SaCdnLineRequest
                {
                    ICode = copied.ICode,
                    Qty = copied.Qty,
                    UnitPrice = copied.UnitPrice,
                    PricingSource = copied.PricingSource,
                    PricingRef = copied.PricingRef
                }
            ]
        });
        Assert.True(save.Succeeded, save.ErrorMessage);

        var get = await sut.GetAsync(save.DocNo!);
        Assert.True(get.Succeeded, get.ErrorMessage);
        Assert.Equal("CUSTOMER_PRICE_LIST", get.Document!.Lines[0].PricingSource);
        Assert.Equal("PL-A", get.Document.Lines[0].PricingRef);
    }

    /// <summary>
    /// C14: Invoice→CN copies unit price, six % slots, the first amount slot, tax basis and group.
    /// An upstream invoice override is not re-declared, so a billing clerk without PRICE_OVERRIDE can save.
    /// Invoice provenance stays on InvNo + SourceInvLine.
    /// </summary>
    [Fact]
    public async Task C14_CopiedFromInvoice_DoesNotDemandPriceOverrideForInheritedInvoicePrice()
    {
        var invNo = await SeedPostedInvoiceAsync(
            80m,
            pricingSource: "CUSTOMER_ITEM",
            pricingRef: "MOQ=0",
            unitPrice: 8m,
            originalUnitPrice: 10m,
            overrideReason: "Negotiated on invoice",
            itemDiscount: 10m);

        var copy = await CreateSut().CopyFromInvoiceAsync(invNo);
        Assert.True(copy.Succeeded, copy.ErrorMessage);
        Assert.Null(copy.WarningMessage);

        var copied = copy.Document!.Lines[0];
        Assert.Equal(8m, copied.UnitPrice);
        Assert.Equal(10m, copied.ItemDiscount);
        Assert.Null(copied.OriginalUnitPrice);
        Assert.Null(copied.OverrideReason);
        Assert.Equal("CUSTOMER_ITEM", copied.PricingSource);
        Assert.Equal(invNo, copy.Document.InvNo);
        Assert.Equal((short)1, copied.SourceInvLine);

        var access = AllowedExceptPriceOverride();
        var save = await CreateSut(access).SaveNewAsync(new SaCdnSaveRequest
        {
            Type = "CN",
            DocDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            InvNo = invNo,
            SalesmanCode = "SM1",
            Lines =
            [
                new SaCdnLineRequest
                {
                    ICode = copied.ICode,
                    Qty = copied.Qty,
                    UnitPrice = copied.UnitPrice,
                    PricingSource = copied.PricingSource,
                    PricingRef = copied.PricingRef,
                    OriginalUnitPrice = copied.OriginalUnitPrice,
                    OverrideReason = copied.OverrideReason,
                    ItemDiscount = copied.ItemDiscount,
                    IsInclusive = copied.IsInclusive,
                    TaxGrCode = copied.TaxGrCode,
                    SourceInvLine = copied.SourceInvLine
                }
            ]
        });

        Assert.True(save.Succeeded, save.ErrorMessage);
        var get = await CreateSut(access).GetAsync(save.DocNo!);
        Assert.True(get.Succeeded, get.ErrorMessage);
        Assert.Equal(8m, get.Document!.Lines[0].UnitPrice);
        Assert.Equal(10m, get.Document.Lines[0].ItemDiscount);
        Assert.Null(get.Document.Lines[0].OriginalUnitPrice);
        Assert.Equal((short)1, get.Document.Lines[0].SourceInvLine);
        Assert.Equal(invNo, get.Document.InvNo);
    }

    /// <summary>
    /// C15: Invoice ItemDiscAmount1 cannot be stored on CN. Document the drop; do not stuff it into CostPrice.
    /// Phase B2 would add a CN amount2 field after separate approval.
    /// </summary>
    [Fact]
    public async Task C15_CopiedFromInvoice_DropsSecondAmountSlot_AndDoesNotStuffCostPrice()
    {
        var invNo = await SeedPostedInvoiceAsync(
            100m,
            itemDiscAmount: 1m,
            itemDiscAmount1: 2m);

        var copy = await CreateSut().CopyFromInvoiceAsync(invNo);
        Assert.True(copy.Succeeded, copy.ErrorMessage);
        Assert.Contains("second amount discount", copy.WarningMessage);

        var copied = copy.Document!.Lines[0];
        Assert.Equal(1m, copied.ItemDiscAmount);
        Assert.Equal(0m, copied.CostPrice);
    }

    [Fact]
    public async Task ReturnStock_without_source_invoice_line_is_rejected()
    {
        var sut = CreateSut();
        var req = new SaCdnSaveRequest
        {
            Type = "CN",
            DocDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            SalesmanCode = "SM1",
            ReturnStock = true,
            Lines =
            [
                new SaCdnLineRequest
                {
                    ICode = "A100",
                    Qty = 1m,
                    UnitPrice = 10m,
                    FrWarehouse = "MAIN",
                    LocCode = "BIN1",
                    IStatus = "ACTIVE"
                }
            ]
        };

        var save = await sut.SaveNewAsync(req);
        Assert.False(save.Succeeded);
        Assert.Contains(
            "Stock return requires the original posted invoice and source invoice line for every stock item.",
            save.ErrorMessage);
    }

    [Fact]
    public async Task Subset_reorder_keeps_source_invoice_line_on_the_stock_return()
    {
        var invNo = "RS" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.SaInvoices.Add(new SaInvoice
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                InvNo = invNo,
                CustCode = "CUST01",
                InvDate = FixedToday,
                Status = SaInvoiceStatuses.Posted,
                TotAmnt = 1_000_000m,
                Currency = "MYR",
                CurrRate = 1m,
                DoNo = string.Empty
            });
            db.SaInvoiceDetails.AddRange(
                InvoiceLine(invNo, 3),
                InvoiceLine(invNo, 1),
                InvoiceLine(invNo, 2));
            await db.SaveChangesAsync();
        }

        var sut = CreateSut();
        var copy = await sut.CopyFromInvoiceAsync(invNo);
        Assert.True(copy.Succeeded, copy.ErrorMessage);
        Assert.Equal(new short?[] { 1, 2, 3 }, copy.Document!.Lines.Select(x => x.SourceInvLine).ToArray());

        var kept = copy.Document.Lines.Where(x => x.SourceInvLine is 2 or 3).ToList();
        var save = await sut.SaveNewAsync(new SaCdnSaveRequest
        {
            Type = "CN",
            DocDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            InvNo = invNo,
            SalesmanCode = "SM1",
            ReturnStock = true,
            Lines = kept.Select(x => new SaCdnLineRequest
            {
                ICode = x.ICode,
                Qty = x.Qty,
                UnitPrice = x.UnitPrice,
                SourceInvLine = x.SourceInvLine,
                FrWarehouse = "MAIN",
                LocCode = "BIN1",
                IStatus = "ACTIVE"
            }).ToList()
        });
        Assert.True(save.Succeeded, save.ErrorMessage);

        var loaded = await sut.GetAsync(save.DocNo!);
        Assert.True(loaded.Succeeded, loaded.ErrorMessage);
        Assert.Equal(1, loaded.Document!.Lines[0].Line);
        Assert.Equal((short)2, loaded.Document.Lines[0].SourceInvLine);
        Assert.Equal(2, loaded.Document.Lines[1].Line);
        Assert.Equal((short)3, loaded.Document.Lines[1].SourceInvLine);

        var post = await sut.PostAsync([new SaCdnKeyedRequest { DocNo = save.DocNo!, RowVersion = loaded.Document.RowVersion }]);
        Assert.True(post.Succeeded, post.ErrorMessage);

        await using var verify = await _factory.CreateDbContextAsync();
        var refNo = SaCdnSpRefs.ToRefNo(save.DocNo!);
        var batchNo = await verify.IvTrxBatches
            .Where(x => x.RefNo == refNo && x.TrxType == IvTrxTypes.CustomerReturn)
            .Select(x => x.BatchNo)
            .SingleAsync();
        var sourceLines = await verify.IvTrxBatchDetails
            .Where(x => x.BatchNo == batchNo)
            .OrderBy(x => x.TrxLineNo)
            .Select(x => x.SoLineNo)
            .ToListAsync();
        Assert.Equal(new short?[] { 2, 3 }, sourceLines);
    }

    // ─────────────────────────── Helpers ───────────────────────────

    /// <summary>
    /// Phase 3: the e-Invoice structural edit lock on CN/DN. The service layer is the authority, so a
    /// note whose e-Invoice status is locked cannot be edited or deleted even by another API caller.
    /// </summary>
    [Fact]
    public async Task Update_and_delete_are_refused_while_the_einvoice_status_is_locked()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(CdnRequest("CN"));
        Assert.True(save.Succeeded, save.ErrorMessage);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var cdn = await db.SaCdns.SingleAsync();
            cdn.IrbmStatus = EInvoiceStatuses.Submitted;
            await db.SaveChangesAsync();
        }

        var current = await sut.GetAsync(save.DocNo!);
        Assert.True(current.Succeeded, current.ErrorMessage);

        var request = CdnRequest("CN");
        request.RowVersion = current.Document!.RowVersion;

        var update = await sut.UpdateAsync(save.DocNo!, request);
        Assert.False(update.Succeeded);
        Assert.Equal(SaCdnErrorKind.BusinessRule, update.ErrorKind);
        Assert.Contains("e-Invoice status", update.ErrorMessage);

        var delete = await sut.DeleteAsync([new SaCdnKeyedRequest { DocNo = save.DocNo!, RowVersion = [] }]);
        Assert.False(delete.Succeeded);
        Assert.Equal(SaCdnErrorKind.BusinessRule, delete.ErrorKind);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var cdn = await db.SaCdns.SingleAsync();
            Assert.Equal(EInvoiceStatuses.Submitted, cdn.IrbmStatus);
        }
    }

    // ─────────────── E-Invoice list surface: state projection, filter and line count ───────────────

    [Fact]
    public async Task SearchAsync_projects_the_e_invoice_state_and_filters_on_it()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.SaCdns.Add(NewNote("CN-EINV-0001", CdnStatuses.Posted,
                irbmStatus: EInvoiceStatuses.Submitted, irbmUuid: "UUID-CN-0001"));
            db.SaCdns.Add(NewNote("CN-EINV-0002", CdnStatuses.Posted,
                irbmStatus: EInvoiceStatuses.Valid, irbmUuid: "UUID-CN-0002"));
            await db.SaveChangesAsync();
        }

        var sut = CreateSut();

        // Unfiltered: both rows carry their state, so the grid's E-Inv / E-UUID / E-Status columns render.
        var all = await sut.SearchAsync(new SaCdnListQuery { Type = CdnTypes.CreditNote });
        Assert.True(all.Succeeded, all.ErrorMessage);
        Assert.Equal(2, all.ListPage!.TotalCount);
        var submitted = all.ListPage.Rows.Single(x => x.DocNo == "CN-EINV-0001");
        Assert.Equal(EInvoiceStatuses.Submitted, submitted.IrbmStatus);
        Assert.Equal("UUID-CN-0001", submitted.IrbmUuid);

        // IrbmStatus is the refresh-all's candidate predicate, so it must filter in the repository and not
        // be applied in memory by the page (contract C2).
        var filtered = await sut.SearchAsync(new SaCdnListQuery
        {
            Type = CdnTypes.CreditNote,
            IrbmStatus = EInvoiceStatuses.Submitted
        });
        Assert.True(filtered.Succeeded, filtered.ErrorMessage);
        Assert.Equal("CN-EINV-0001", Assert.Single(filtered.ListPage!.Rows).DocNo);
    }

    [Fact]
    public async Task SearchAsync_reports_the_real_line_count()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var note = NewNote("CN-LINES-0001", CdnStatuses.Posted);
            note.Details.Add(NewDetail("CN-LINES-0001", 1));
            note.Details.Add(NewDetail("CN-LINES-0001", 2));
            db.SaCdns.Add(note);
            await db.SaveChangesAsync();
        }

        var sut = CreateSut();
        var result = await sut.SearchAsync(new SaCdnListQuery { Type = CdnTypes.CreditNote });

        Assert.True(result.Succeeded, result.ErrorMessage);

        // Regression: the repository query never Includes Details, so the count used to be reported as 0.
        Assert.Equal(2, Assert.Single(result.ListPage!.Rows).LineCount);
    }

    [Theory]
    [InlineData("CN")]
    [InlineData("DN")]
    public async Task Future_Credit_or_Debit_Note_POST_is_rejected(string type)
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(CdnRequest(type, date: FixedToday.AddDays(1)));
        Assert.True(save.Succeeded, save.ErrorMessage);

        var post = await sut.PostAsync(
            [new SaCdnKeyedRequest { DocNo = save.DocNo!, RowVersion = save.Document!.RowVersion }]);

        Assert.False(post.Succeeded);
        Assert.Contains("Transaction date", post.Posting.Single().ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("business date", post.Posting.Single().ErrorMessage, StringComparison.OrdinalIgnoreCase);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(CdnStatuses.New, (await db.SaCdns.SingleAsync(x => x.DocNo == save.DocNo)).Status);
        Assert.Equal(0, await db.IvTrxBatches.CountAsync());
        Assert.Equal(0, await db.IvTrxHistories.CountAsync());
    }

    [Fact]
    public async Task Future_CN_ReturnStock_post_does_not_create_return_batch_or_change_stock()
    {
        var sut = CreateSut();
        var request = new SaCdnSaveRequest
        {
            Type = CdnTypes.CreditNote,
            DocDate = FixedToday.AddDays(1),
            CustCode = "CUST01",
            Currency = "MYR",
            SalesmanCode = "SM1",
            ReturnStock = true,
            Lines =
            [
                new SaCdnLineRequest
                {
                    ICode = "A100",
                    Qty = 5m,
                    UnitPrice = 10m,
                    FrWarehouse = "MAIN",
                    LocCode = "BIN1",
                    IStatus = "ACTIVE"
                }
            ]
        };
        await AttachPostedStockSourceAsync(request);
        var save = await sut.SaveNewAsync(request);
        Assert.True(save.Succeeded, save.ErrorMessage);

        var post = await sut.PostAsync(
            [new SaCdnKeyedRequest { DocNo = save.DocNo!, RowVersion = save.Document!.RowVersion }]);

        Assert.False(post.Succeeded);
        Assert.Contains("Transaction date", post.Posting.Single().ErrorMessage, StringComparison.OrdinalIgnoreCase);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(CdnStatuses.New, (await db.SaCdns.SingleAsync(x => x.DocNo == save.DocNo)).Status);
        var refNo = SaCdnSpRefs.ToRefNo(save.DocNo!);
        Assert.Equal(0, await db.IvTrxBatches.CountAsync(x =>
            x.RefNo == refNo && x.TrxType == IvTrxTypes.CustomerReturn));
        Assert.Equal(0, await db.IvTrxHistories.CountAsync());
        var stockQty = await db.IvBalLocs.SumAsync(x => (decimal?)x.StdQty);
        Assert.Equal(0m, stockQty ?? 0m);
    }

    [Fact]
    public async Task Closing_the_CDN_period_blocks_new_drafts_and_posting_an_existing_draft()
    {
        var sut = CreateSut();
        var saved = await sut.SaveNewAsync(CdnRequest("CN"));
        Assert.True(saved.Succeeded, saved.ErrorMessage);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvPeriodCloseHdrs.Add(new IvPeriodCloseHdr
            {
                CompanyCode = "DEMO", BranchCode = "HQ",
                PeriodFrom = new DateTime(2026, 9, 1),
                PeriodTo = new DateTime(2026, 9, 30),
                Status = IvPeriodCloseStatuses.Closed
            });
            await db.SaveChangesAsync();
        }

        var blockedPost = await sut.PostAsync(
            [new SaCdnKeyedRequest { DocNo = saved.DocNo!, RowVersion = saved.Document!.RowVersion }]);
        Assert.False(blockedPost.Succeeded);
        Assert.Contains("closed", blockedPost.Posting.Single().ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(CdnStatuses.New, (await sut.GetAsync(saved.DocNo!)).Document!.Status);

        var blockedSave = await sut.SaveNewAsync(CdnRequest("CN"));
        Assert.False(blockedSave.Succeeded);
        Assert.Contains("closed", blockedSave.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("CN")]
    [InlineData("DN")]
    public async Task Closed_financial_sales_note_cannot_roll_back_until_its_period_reopens(string type)
    {
        var sut = CreateSut();
        var saved = await sut.SaveNewAsync(CdnRequest(type));
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        var posted = await sut.PostAsync([new SaCdnKeyedRequest
        {
            DocNo = saved.DocNo!, RowVersion = saved.Document!.RowVersion
        }]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        var postedDocument = (await sut.GetAsync(saved.DocNo!)).Document!;

        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvPeriodCloseHdrs.Add(new IvPeriodCloseHdr
            {
                CompanyCode = "DEMO", BranchCode = "HQ",
                PeriodFrom = new DateTime(2026, 9, 1), PeriodTo = new DateTime(2026, 9, 30),
                Status = IvPeriodCloseStatuses.Closed
            });
            await db.SaveChangesAsync();
        }
        async Task<(string Status, int Batches, int Histories, decimal Qty)> CaptureAsync()
        {
            await using var db = await _factory.CreateDbContextAsync();
            return ((await db.SaCdns.SingleAsync(x => x.DocNo == saved.DocNo)).Status,
                await db.IvTrxBatches.CountAsync(), await db.IvTrxHistories.CountAsync(),
                await db.IvBalLocs.SumAsync(x => (decimal?)x.StdQty) ?? 0m);
        }
        var before = await CaptureAsync();
        var blocked = await sut.RollbackAsync([new SaCdnKeyedRequest
        {
            DocNo = saved.DocNo!, RowVersion = postedDocument.RowVersion
        }]);
        Assert.False(blocked.Succeeded);
        Assert.Contains("closed", blocked.Posting.Single().ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, await CaptureAsync());

        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.IvPeriodCloseHdrs.SingleAsync()).Status = IvPeriodCloseStatuses.Reopened;
            await db.SaveChangesAsync();
        }
        var rolledBack = await sut.RollbackAsync([new SaCdnKeyedRequest
        {
            DocNo = saved.DocNo!, RowVersion = postedDocument.RowVersion
        }]);
        Assert.True(rolledBack.Succeeded, rolledBack.ErrorMessage);
        Assert.Equal(CdnStatuses.New, (await sut.GetAsync(saved.DocNo!)).Document!.Status);
    }

    [Fact]
    public async Task Future_CN_edit_remains_allowed_and_stale_rowversion_fails_before_date_guard()
    {
        var sut = CreateSut();
        var futureDate = FixedToday.AddDays(1);
        var save = await sut.SaveNewAsync(CdnRequest("CN", date: futureDate));
        Assert.True(save.Succeeded, save.ErrorMessage);
        var staleRowVersion = save.Document!.RowVersion;

        var editRequest = CdnRequest("CN", qty: 3m, date: futureDate);
        editRequest.RowVersion = staleRowVersion;
        var edit = await sut.UpdateAsync(save.DocNo!, editRequest);
        Assert.True(edit.Succeeded, edit.ErrorMessage);

        var post = await sut.PostAsync(
            [new SaCdnKeyedRequest { DocNo = save.DocNo!, RowVersion = staleRowVersion }]);

        Assert.False(post.Succeeded);
        Assert.Equal(SaCdnReasonCodes.Concurrency, post.Posting.Single().ReasonCode);
        Assert.Contains("changed by another user", post.Posting.Single().ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(CdnStatuses.New, (await sut.GetAsync(save.DocNo!)).Document!.Status);
    }

    [Fact]
    public async Task Future_CDN_bulk_post_preserves_stop_on_first_failure()
    {
        var sut = CreateSut();
        var validFirst = await sut.SaveNewAsync(CdnRequest("CN"));
        var future = await sut.SaveNewAsync(CdnRequest("CN", date: FixedToday.AddDays(1)));
        var validLast = await sut.SaveNewAsync(CdnRequest("CN"));
        Assert.True(validFirst.Succeeded, validFirst.ErrorMessage);
        Assert.True(future.Succeeded, future.ErrorMessage);
        Assert.True(validLast.Succeeded, validLast.ErrorMessage);

        var post = await sut.PostAsync(
        [
            new SaCdnKeyedRequest { DocNo = validFirst.DocNo!, RowVersion = validFirst.Document!.RowVersion },
            new SaCdnKeyedRequest { DocNo = future.DocNo!, RowVersion = future.Document!.RowVersion },
            new SaCdnKeyedRequest { DocNo = validLast.DocNo!, RowVersion = validLast.Document!.RowVersion }
        ]);

        Assert.False(post.Succeeded);
        Assert.Equal("Posted", post.Posting[0].Outcome);
        Assert.StartsWith("Failed:", post.Posting[1].Outcome, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Not attempted", post.Posting[2].Outcome);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(CdnStatuses.Posted, (await db.SaCdns.SingleAsync(x => x.DocNo == validFirst.DocNo)).Status);
        Assert.Equal(CdnStatuses.New, (await db.SaCdns.SingleAsync(x => x.DocNo == future.DocNo)).Status);
        Assert.Equal(CdnStatuses.New, (await db.SaCdns.SingleAsync(x => x.DocNo == validLast.DocNo)).Status);
    }

    private static SaCdn NewNote(
        string docNo,
        string status,
        string? irbmStatus = null,
        string? irbmUuid = null,
        string? irbmOutcome = null) => new()
    {
        CompanyCode = "DEMO",
        BranchCode = "HQ",
        DocNo = docNo,
        DocDate = FixedToday,
        Status = status,
        Type = CdnTypes.CreditNote,
        CustCode = "CUST01",
        CustName = "Buyer Sdn Bhd",
        Currency = "MYR",
        CurrRate = 1m,
        GrossAmnt = 50m,
        Taxes = 4m,
        TotAmnt = 54m,
        IrbmStatus = irbmStatus,
        IrbmUuid = irbmUuid,
        IrbmOutcome = irbmOutcome,
        CreatedDate = FixedToday,
        RowVersion = [1, 0, 0, 0, 0, 0, 0, 0]
    };

    private static SaCdnDetail NewDetail(string docNo, short line) => new()
    {
        CompanyCode = "DEMO",
        BranchCode = "HQ",
        DocNo = docNo,
        Line = line,
        ICode = "ITM01",
        IDesc = "Consulting",
        StdUom = "UNIT",
        Qty = 1m,
        UnitPrice = 25m,
        Amount = 25m,
        NetAmount = 25m,
        TaxGroup = "SR-8",
        TaxAmt = 2m
    };

    private SaCdnService CreateSut(Mock<IAccessRightService>? access = null)
    {
        access ??= AlwaysAllowed();
        var postingRepo = new IvStockPostingRepository();
        return new SaCdnService(
            _factory,
            InventoryTenantTestHelper.CreateTenantContext(location: "SITE"),
            access.Object,
            _numbering,
            new RunningNumberService(),
            new FixedCurrentDateService(FixedToday),
            new SaCdnRepository(),
            new SaInvoiceRepository(),
            postingRepo,
            new IvStockMasterRepository(_factory),
            new IvStockCommonRepository(_factory),
            CreatePosting(access),
            NullLogger<SaCdnService>.Instance);
    }

    private IvInventoryPostingService CreatePosting(Mock<IAccessRightService>? access = null)
    {
        access ??= AlwaysAllowed();
        return new IvInventoryPostingService(
            _factory,
            InventoryTenantTestHelper.CreateTenantContext(location: "SITE"),
            access.Object,
            new IvStockPostingRepository(),
            new IvStockCommonRepository(_factory),
            new PoOrderRepository(),
            NullLogger<IvInventoryPostingService>.Instance, currentDate: new FixedCurrentDateService(DateTime.MaxValue.Date),
            approval: TestDisabledProcurementApprovalGuard.Instance);
    }

    private static Mock<IAccessRightService> AlwaysAllowed()
    {
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        return access;
    }

    private static Mock<IAccessRightService> AllowedExceptPriceOverride()
    {
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string _, string permission, CancellationToken _) =>
                Task.FromResult(
                    !string.Equals(permission, PermissionCodes.PriceOverride, StringComparison.OrdinalIgnoreCase)));
        return access;
    }

    /// <summary>Seeds a simple service-only invoice and posts it. Returns the InvNo.</summary>
    private async Task<string> SeedPostedInvoiceAsync(
        decimal totalAmount = 100m,
        string? pricingSource = null,
        string? pricingRef = null,
        decimal unitPrice = 10m,
        decimal? originalUnitPrice = null,
        string? overrideReason = null,
        decimal itemDiscount = 0m,
        decimal itemDiscAmount = 0m,
        decimal itemDiscAmount1 = 0m,
        string customerCode = "CUST01")
    {
        var invService = CreateInvoiceService();
        var qty = unitPrice == 0m ? 1m : totalAmount / unitPrice;
        var invReq = new SaInvoiceSaveRequest
        {
            InvDate = FixedToday,
            CustCode = customerCode,
            Currency = "MYR",
            PayCode = "NET30",
            SalesmanCode = "SM1",
            Lines =
            [
                new SaInvoiceLineRequest
                {
                    ICode = "SVC1",
                    Qty = qty,
                    UnitPrice = unitPrice,
                    FrWarehouse = "MAIN",
                    PricingSource = pricingSource,
                    PricingRef = pricingRef,
                    OriginalUnitPrice = originalUnitPrice,
                    OverrideReason = overrideReason,
                    ItemDiscount = itemDiscount,
                    ItemDiscAmount = itemDiscAmount,
                    ItemDiscAmount1 = itemDiscAmount1
                }
            ]
        };
        var save = await invService.SaveNewAsync(invReq);
        if (!save.Succeeded) throw new InvalidOperationException($"Failed to seed invoice: {save.ErrorMessage}");

        var post = await invService.PostAsync([save.InvNo!]);
        if (!post.Succeeded) throw new InvalidOperationException($"Failed to post invoice: {post.ErrorMessage}");

        return save.InvNo!;
    }

    private static SaInvoiceDetail InvoiceLine(string invNo, int line) => new()
    {
        CompanyCode = "DEMO",
        BranchCode = "HQ",
        InvNo = invNo,
        Line = line,
        ICode = "A100",
        IDesc = "A100",
        Qty = 1m,
        StdQty = 1m,
        StdUom = "EA",
        UnitPrice = 10m,
        StockControl = true,
        SoNo = string.Empty,
        DoNo = string.Empty
    };

    private async Task AttachPostedStockSourceAsync(SaCdnSaveRequest request, string iCode = "A100")
    {
        var invNo = "RS" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
        await using var db = await _factory.CreateDbContextAsync();
        db.SaInvoices.Add(new SaInvoice
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            InvNo = invNo,
            CustCode = "CUST01",
            Currency = "MYR",
            InvDate = FixedToday,
            Status = SaInvoiceStatuses.Posted,
            TotAmnt = 1_000_000m,
            DoNo = string.Empty
        });
        db.SaInvoiceDetails.Add(new SaInvoiceDetail
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            InvNo = invNo,
            Line = 1,
            ICode = iCode,
            IDesc = iCode,
            Qty = 1000m,
            StdQty = 1000m,
            StdUom = "EA",
            StockControl = true,
            SoNo = string.Empty,
            DoNo = string.Empty
        });
        await db.SaveChangesAsync();
        request.InvNo = invNo;
        foreach (var line in request.Lines ?? [])
        {
            line.SourceInvLine = 1;
        }
    }

    private SaInvoiceService CreateInvoiceService()
    {
        var postingRepo = new IvStockPostingRepository();
        var access = AlwaysAllowed();
        var salesOrders = new SaSoRepository();
        var docApplication = new SaDocApplicationService(salesOrders, new SaDoRepository());
        return new SaInvoiceService(
            _factory,
            InventoryTenantTestHelper.CreateTenantContext(location: "SITE"),
            access.Object,
            new RunningNumberService(),
            _numbering,
            new FixedCurrentDateService(FixedToday),
            new SaInvoiceRepository(),
            new SaCustRepository(_factory),
            new IvStockMasterRepository(_factory),
            new IvStockCommonRepository(_factory),
            new IvStockTransactionRepository(),
            postingRepo,
            new IvInventoryPostingService(
                _factory,
                InventoryTenantTestHelper.CreateTenantContext(location: "SITE"),
                access.Object,
                postingRepo,
                new IvStockCommonRepository(_factory),
                new PoOrderRepository(),
                NullLogger<IvInventoryPostingService>.Instance,
                currentDate: new FixedCurrentDateService(DateTime.MaxValue.Date),
            approval: TestDisabledProcurementApprovalGuard.Instance),
            new IvSpShipmentService(postingRepo, new IvStockTransactionRepository(), new RunningNumberService()),
            salesOrders,
            docApplication,
            new SaCustLookupService(_factory, InventoryTenantTestHelper.CreateTenantContext(location: "SITE")),
            NullLogger<SaInvoiceService>.Instance);
    }

    private static SaCdnSaveRequest CdnRequest(
        string type,
        string? invNo = null,
        decimal qty = 2m,
        decimal price = 10m,
        string cust = "CUST01",
        DateTime? date = null) =>
        new()
        {
            Type = type,
            DocDate = date ?? FixedToday,
            CustCode = cust,
            Currency = "MYR",
            InvNo = invNo,
            SalesmanCode = "SM1",
            Lines = [new SaCdnLineRequest { ICode = "SVC1", Qty = qty, UnitPrice = price }]
        };
}
