using ErpWeb.Core.Authentication;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Purchase;
using ErpWeb.Core.Security;
using ErpWeb.Core.Services;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Purchase;
using ErpWeb.Model.Entities.Sales;
using ErpWeb.Model.Repositories;
using ErpWeb.Model.Repositories.Purchase;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace ErpWeb.Tests.Procurement.Transaction;

[Trait(TestCategories.Name, TestCategories.Purchase)]
[Trait(TestCategories.Name, TestCategories.PurchasePr)]
public class ProcurementApprovalServiceTests : IAsyncLifetime
{
    private static readonly DateTime FixedToday = new(2026, 9, 12);

    private readonly SqliteConnection _connection;
    private readonly IDbContextFactory<AppDbContext> _factory;
    private readonly string _attachRoot;

    public ProcurementApprovalServiceTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .Options;
        _factory = new TestDbContextFactory(options);
        using var db = _factory.CreateDbContext();
        db.Database.EnsureCreated();
        _attachRoot = Path.Combine(Path.GetTempPath(), "po-approval-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_attachRoot);
    }

    public async Task InitializeAsync()
    {
        await using var db = await _factory.CreateDbContextAsync();
        db.IvWarehouses.Add(new IvWarehouse { CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "MAIN", IsActive = true });
        db.MsUoms.Add(new MsUom { CompanyCode = "DEMO", UomCode = "EA", IsActive = true });
        db.IvClasses.Add(new IvClass { CompanyCode = "DEMO", IClassCode = "RAW", IsActive = true });
        db.SaCurrencies.Add(new SaCurrency { CompanyCode = "DEMO", CurrCode = "MYR", CurrDesc = "Ringgit", IsActive = true });
        db.SaTaxGroups.Add(new SaTaxGroup
        {
            CompanyCode = "DEMO",
            TaxGrCode = "SR",
            TaxGrDesc = "Standard",
            Percentage = 6m,
            TaxGlCode = "GLTAX"
        });
        db.IvStockMasters.Add(new IvStockMaster
        {
            CompanyCode = "DEMO",
            ICode = "A100",
            IDesc = "Stock A",
            IClassCode = "RAW",
            StdUom = "EA",
            PurUom = "EA",
            PurStdPackSize = 1m,
            PurchasePrice = 25m,
            PurchaseTaxGroup = "SR",
            IsActive = true,
            DefWarehouse = "MAIN",
            RowVersion = Guid.NewGuid().ToByteArray()
        });
        db.PoSuppliers.Add(new PoSupplier
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            SuppCode = "SUP01",
            SuppName = "Alpha Supplier",
            Currency = "MYR",
            GlCode = "AP001",
            Country = "MY",
            IsActive = true,
            RowVersion = Guid.NewGuid().ToByteArray()
        });
        db.UserLogins.AddRange(
            User("user"),
            User("mgr"),
            User("mgr2"),
            User("admin"));
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        await _connection.DisposeAsync();
        if (Directory.Exists(_attachRoot))
        {
            Directory.Delete(_attachRoot, recursive: true);
        }
    }

    [Fact]
    public async Task Policy_off_allows_existing_PR_conversion()
    {
        var prs = CreatePr("user", TestDisabledProcurementApprovalGuard.Instance);
        var save = await prs.SaveNewAsync(PrRequest(PrLine("A100", 1m)));
        Assert.True(save.Succeeded, save.ErrorMessage);

        var orders = CreatePo("user", CreateApproval("user"));
        var po = await orders.SaveNewAsync(PoRequest(PoLine("A100", 1m, prNo: save.PrNo, prLine: 1)));
        Assert.True(po.Succeeded, po.ErrorMessage);
    }

    [Fact]
    public async Task Missing_currency_band_fails_closed()
    {
        var admin = CreateApproval("admin");
        var savedPolicy = await admin.SavePolicyAsync(new ProcurementApprovalPolicyDto
        {
            DocType = ProcurementApprovalDocTypes.Pr,
            Enabled = true,
            Bands =
            [
                new ProcurementApprovalBandDto
                {
                    Currency = "EUR",
                    MinInclusive = 0m,
                    NotRequired = true
                }
            ]
        });
        Assert.True(savedPolicy.Succeeded, savedPolicy.ErrorMessage);

        var approval = CreateApproval("user");
        var prs = CreatePr("user", approval);
        var save = await prs.SaveNewAsync(PrRequest(PrLine("A100", 1m)));
        Assert.True(save.Succeeded, save.ErrorMessage);

        var submit = await approval.SubmitAsync(new ProcurementApprovalSubmitRequest
        {
            DocType = ProcurementApprovalDocTypes.Pr,
            DocNo = save.PrNo!
        });
        Assert.False(submit.Succeeded);
        Assert.Contains("MYR", submit.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Pending_PR_blocks_conversion_and_material_edit()
    {
        await EnablePolicyAsync(notRequired: false, maxExclusive: null);
        var userApproval = CreateApproval("user");
        var prs = CreatePr("user", userApproval);
        var save = await prs.SaveNewAsync(PrRequest(PrLine("A100", 50m)));
        Assert.True(save.Succeeded, save.ErrorMessage);

        var submitted = await userApproval.SubmitAsync(new ProcurementApprovalSubmitRequest
        {
            DocType = ProcurementApprovalDocTypes.Pr,
            DocNo = save.PrNo!
        });
        Assert.True(submitted.Succeeded, submitted.ErrorMessage);
        Assert.Equal(ProcurementApprovalStatuses.Pending, submitted.Instance!.Status);

        var edit = await prs.UpdateAsync(
            save.PrNo!,
            PrRequest(PrLine("A100", 80m, line: 1), save.Document!.RowVersion));
        Assert.False(edit.Succeeded);
        Assert.Contains("approval", edit.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        var orders = CreatePo("user", userApproval);
        var po = await orders.SaveNewAsync(PoRequest(PoLine("A100", 1m, prNo: save.PrNo, prLine: 1)));
        Assert.False(po.Succeeded);
        Assert.Contains("waiting for approval", po.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Approved_PR_can_convert_and_self_approval_is_blocked()
    {
        await EnablePolicyAsync(notRequired: false, maxExclusive: null);
        var userApproval = CreateApproval("user");
        var prs = CreatePr("user", userApproval);
        var save = await prs.SaveNewAsync(PrRequest(PrLine("A100", 50m)));
        Assert.True(save.Succeeded, save.ErrorMessage);

        var submitted = await userApproval.SubmitAsync(new ProcurementApprovalSubmitRequest
        {
            DocType = ProcurementApprovalDocTypes.Pr,
            DocNo = save.PrNo!
        });
        Assert.True(submitted.Succeeded, submitted.ErrorMessage);

        var self = await userApproval.DecideAsync(new ProcurementApprovalDecisionRequest
        {
            InstanceId = submitted.Instance!.Uid,
            RowVersion = submitted.Instance.RowVersion,
            Decision = ProcurementApprovalDecisions.Approve
        });
        Assert.False(self.Succeeded);
        Assert.Contains("cannot approve", self.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        var mgrApproval = CreateApproval("mgr");
        var approved = await mgrApproval.DecideAsync(new ProcurementApprovalDecisionRequest
        {
            InstanceId = submitted.Instance.Uid,
            RowVersion = submitted.Instance.RowVersion,
            Decision = ProcurementApprovalDecisions.Approve
        });
        Assert.True(approved.Succeeded, approved.ErrorMessage);
        Assert.Equal(ProcurementApprovalStatuses.Approved, approved.Instance!.Status);

        var orders = CreatePo("user", userApproval);
        var po = await orders.SaveNewAsync(PoRequest(PoLine("A100", 1m, prNo: save.PrNo, prLine: 1)));
        Assert.True(po.Succeeded, po.ErrorMessage);
    }

    [Fact]
    public async Task NotRequired_band_records_evidence_and_allows_conversion()
    {
        await EnablePolicyAsync(notRequired: true, maxExclusive: null);
        var approval = CreateApproval("user");
        var prs = CreatePr("user", approval);
        var save = await prs.SaveNewAsync(PrRequest(PrLine("A100", 1m)));
        Assert.True(save.Succeeded, save.ErrorMessage);

        var submitted = await approval.SubmitAsync(new ProcurementApprovalSubmitRequest
        {
            DocType = ProcurementApprovalDocTypes.Pr,
            DocNo = save.PrNo!
        });
        Assert.True(submitted.Succeeded, submitted.ErrorMessage);
        Assert.Equal(ProcurementApprovalStatuses.NotRequired, submitted.Instance!.Status);

        var orders = CreatePo("user", approval);
        var po = await orders.SaveNewAsync(PoRequest(PoLine("A100", 1m, prNo: save.PrNo, prLine: 1)));
        Assert.True(po.Succeeded, po.ErrorMessage);
    }

    [Fact]
    public async Task Inbox_hides_amounts_without_VIEW_COST()
    {
        await EnablePolicyAsync(notRequired: false, maxExclusive: null);
        var userApproval = CreateApproval("user");
        var prs = CreatePr("user", userApproval);
        var save = await prs.SaveNewAsync(PrRequest(PrLine("A100", 50m)));
        Assert.True(save.Succeeded, save.ErrorMessage);
        var submitted = await userApproval.SubmitAsync(new ProcurementApprovalSubmitRequest
        {
            DocType = ProcurementApprovalDocTypes.Pr,
            DocNo = save.PrNo!
        });
        Assert.True(submitted.Succeeded, submitted.ErrorMessage);

        var hiddenAccess = Access(viewCost: false);
        var inbox = CreateApproval("mgr", hiddenAccess);
        var result = await inbox.GetInboxAsync(allPending: true, completed: false);
        Assert.True(result.Succeeded, result.ErrorMessage);
        var row = Assert.Single(result.Inbox!);
        Assert.True(row.AmountHidden);
        Assert.Null(row.Total);
    }

    [Fact]
    public async Task Inbox_submitted_by_me_lists_pending_requests_for_submitter()
    {
        await EnablePolicyAsync(notRequired: false, maxExclusive: null);
        var userApproval = CreateApproval("user");
        var prs = CreatePr("user", userApproval);
        var save = await prs.SaveNewAsync(PrRequest(PrLine("A100", 50m)));
        Assert.True(save.Succeeded, save.ErrorMessage);
        var submitted = await userApproval.SubmitAsync(new ProcurementApprovalSubmitRequest
        {
            DocType = ProcurementApprovalDocTypes.Pr,
            DocNo = save.PrNo!
        });
        Assert.True(submitted.Succeeded, submitted.ErrorMessage);

        var mgrInbox = CreateApproval("mgr");
        var mgrMine = await mgrInbox.GetInboxAsync(allPending: false, completed: false);
        Assert.True(mgrMine.Succeeded, mgrMine.ErrorMessage);
        Assert.Single(mgrMine.Inbox!);

        var submitterInbox = await userApproval.GetInboxAsync(allPending: false, completed: false, submittedByMe: true);
        Assert.True(submitterInbox.Succeeded, submitterInbox.ErrorMessage);
        var row = Assert.Single(submitterInbox.Inbox!);
        Assert.Equal(save.PrNo, row.DocNo);

        var submitterMine = await userApproval.GetInboxAsync(allPending: false, completed: false);
        Assert.True(submitterMine.Succeeded, submitterMine.ErrorMessage);
        Assert.Empty(submitterMine.Inbox!);
    }

    [Fact]
    public async Task Assignee_lookups_return_active_company_users_and_roles()
    {
        await using var db = await _factory.CreateDbContextAsync();
        db.Roles.AddRange(
            new Role { CompanyCode = "DEMO", RoleCode = "BUYER", RoleName = "Buyer", IsActive = true },
            new Role { CompanyCode = "OTHR", RoleCode = "BUYER", RoleName = "Other buyer", IsActive = true },
            new Role { CompanyCode = "DEMO", RoleCode = "OLD", RoleName = "Inactive", IsActive = false });
        db.UserLogins.Add(new UserLogin
        {
            id = "gone",
            name = "Gone User",
            password = "x",
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            LocationCode = "MAIN",
            active = false,
            CanViewPrice = true
        });
        await db.SaveChangesAsync();

        var result = await CreateApproval("admin").GetLookupsAsync();
        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Contains(result.Users!, u => u.Code == "admin");
        Assert.Contains(result.Users!, u => u.Code == "mgr" && u.DisplayText == "mgr");
        Assert.DoesNotContain(result.Users!, u => u.Code == "gone");
        Assert.Contains(result.Roles!, r => r.Code == "BUYER" && r.DisplayText == "BUYER - Buyer");
        Assert.DoesNotContain(result.Roles!, r => r.Code == "OLD");
        Assert.DoesNotContain(result.Roles!, r => string.Equals(r.Name, "Other buyer", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Disabling_policy_does_not_unlock_pending_cycle()
    {
        await EnablePolicyAsync(notRequired: false, maxExclusive: null);
        var userApproval = CreateApproval("user");
        var prs = CreatePr("user", userApproval);
        var save = await prs.SaveNewAsync(PrRequest(PrLine("A100", 50m)));
        Assert.True(save.Succeeded, save.ErrorMessage);
        var submitted = await userApproval.SubmitAsync(new ProcurementApprovalSubmitRequest
        {
            DocType = ProcurementApprovalDocTypes.Pr,
            DocNo = save.PrNo!
        });
        Assert.True(submitted.Succeeded, submitted.ErrorMessage);

        var admin = CreateApproval("admin");
        var current = await admin.GetPolicyAsync(ProcurementApprovalDocTypes.Pr);
        Assert.True(current.Succeeded, current.ErrorMessage);
        current.Policy!.Enabled = false;
        var saved = await admin.SavePolicyAsync(current.Policy);
        Assert.True(saved.Succeeded, saved.ErrorMessage);

        var orders = CreatePo("user", userApproval);
        var po = await orders.SaveNewAsync(PoRequest(PoLine("A100", 1m, prNo: save.PrNo, prLine: 1)));
        Assert.False(po.Succeeded);
        Assert.Contains("waiting for approval", po.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Reassign_swaps_current_approver_without_casting_a_vote()
    {
        await EnablePolicyAsync(notRequired: false, maxExclusive: null);
        var userApproval = CreateApproval("user");
        var prs = CreatePr("user", userApproval);
        var save = await prs.SaveNewAsync(PrRequest(PrLine("A100", 50m)));
        Assert.True(save.Succeeded, save.ErrorMessage);
        var submitted = await userApproval.SubmitAsync(new ProcurementApprovalSubmitRequest
        {
            DocType = ProcurementApprovalDocTypes.Pr,
            DocNo = save.PrNo!
        });
        Assert.True(submitted.Succeeded, submitted.ErrorMessage);

        var admin = CreateApproval("admin");
        var reassigned = await admin.ReassignAsync(new ProcurementApprovalReassignRequest
        {
            InstanceId = submitted.Instance!.Uid,
            RowVersion = submitted.Instance.RowVersion,
            LevelSequence = submitted.Instance.CurrentLevel,
            RemoveUserId = "mgr",
            AddUserId = "mgr2",
            Reason = "Cover while mgr is away"
        });
        Assert.True(reassigned.Succeeded, reassigned.ErrorMessage);
        Assert.Contains("mgr2", reassigned.Instance!.CurrentAssignees, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("mgr", reassigned.Instance.CurrentAssignees, StringComparer.OrdinalIgnoreCase);

        var denied = await CreateApproval("mgr").DecideAsync(new ProcurementApprovalDecisionRequest
        {
            InstanceId = submitted.Instance.Uid,
            RowVersion = reassigned.Instance.RowVersion,
            Decision = ProcurementApprovalDecisions.Approve
        });
        Assert.False(denied.Succeeded);
        Assert.Contains("not an assigned approver", denied.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        var approved = await CreateApproval("mgr2").DecideAsync(new ProcurementApprovalDecisionRequest
        {
            InstanceId = submitted.Instance.Uid,
            RowVersion = reassigned.Instance.RowVersion,
            Decision = ProcurementApprovalDecisions.Approve
        });
        Assert.True(approved.Succeeded, approved.ErrorMessage);
        Assert.Equal(ProcurementApprovalStatuses.Approved, approved.Instance!.Status);
    }

    [Fact]
    public async Task Duplicate_submit_is_idempotent()
    {
        await EnablePolicyAsync(notRequired: false, maxExclusive: null);
        var approval = CreateApproval("user");
        var prs = CreatePr("user", approval);
        var save = await prs.SaveNewAsync(PrRequest(PrLine("A100", 50m)));
        Assert.True(save.Succeeded, save.ErrorMessage);

        var first = await approval.SubmitAsync(new ProcurementApprovalSubmitRequest
        {
            DocType = ProcurementApprovalDocTypes.Pr,
            DocNo = save.PrNo!,
            IdempotencyKey = "k1"
        });
        var second = await approval.SubmitAsync(new ProcurementApprovalSubmitRequest
        {
            DocType = ProcurementApprovalDocTypes.Pr,
            DocNo = save.PrNo!,
            IdempotencyKey = "k1"
        });
        Assert.True(first.Succeeded, first.ErrorMessage);
        Assert.True(second.Succeeded, second.ErrorMessage);
        Assert.Equal(first.Instance!.Uid, second.Instance!.Uid);
        Assert.Equal(first.Instance.Cycle, second.Instance.Cycle);
    }

    [Fact]
    public async Task Approve_fails_closed_when_document_fingerprint_changed()
    {
        await EnablePolicyAsync(notRequired: false, maxExclusive: null);
        var userApproval = CreateApproval("user");
        var prs = CreatePr("user", userApproval);
        var save = await prs.SaveNewAsync(PrRequest(PrLine("A100", 50m)));
        Assert.True(save.Succeeded, save.ErrorMessage);
        var submitted = await userApproval.SubmitAsync(new ProcurementApprovalSubmitRequest
        {
            DocType = ProcurementApprovalDocTypes.Pr,
            DocNo = save.PrNo!
        });
        Assert.True(submitted.Succeeded, submitted.ErrorMessage);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var line = await db.PoPrDetails.SingleAsync(x => x.PrNo == save.PrNo);
            line.PurchaseQty = 80m;
            line.Qty = 80m;
            line.Amount = 2000m;
            await db.SaveChangesAsync();
        }

        var approved = await CreateApproval("mgr").DecideAsync(new ProcurementApprovalDecisionRequest
        {
            InstanceId = submitted.Instance!.Uid,
            RowVersion = submitted.Instance.RowVersion,
            Decision = ProcurementApprovalDecisions.Approve
        });
        Assert.False(approved.Succeeded);
        Assert.Contains("changed after it was submitted", approved.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Pr_picker_excludes_unapproved_documents_without_writing_cutover()
    {
        await EnablePolicyAsync(notRequired: false, maxExclusive: null);
        var userApproval = CreateApproval("user");
        var prs = CreatePr("user", userApproval);
        var blocked = await prs.SaveNewAsync(PrRequest(PrLine("A100", 50m)));
        Assert.True(blocked.Succeeded, blocked.ErrorMessage);
        var allowed = await prs.SaveNewAsync(PrRequest(PrLine("A100", 50m)));
        Assert.True(allowed.Succeeded, allowed.ErrorMessage);

        var submitted = await userApproval.SubmitAsync(new ProcurementApprovalSubmitRequest
        {
            DocType = ProcurementApprovalDocTypes.Pr,
            DocNo = allowed.PrNo!
        });
        Assert.True(submitted.Succeeded, submitted.ErrorMessage);
        var approved = await CreateApproval("mgr").DecideAsync(new ProcurementApprovalDecisionRequest
        {
            InstanceId = submitted.Instance!.Uid,
            RowVersion = submitted.Instance.RowVersion,
            Decision = ProcurementApprovalDecisions.Approve
        });
        Assert.True(approved.Succeeded, approved.ErrorMessage);

        var picker = await CreatePo("user", userApproval).SearchPrForPoAsync("SUP01", null);
        Assert.True(picker.Succeeded, picker.ErrorMessage);
        Assert.Contains(picker.PrRows!, x => x.PrNo == allowed.PrNo);
        Assert.DoesNotContain(picker.PrRows!, x => x.PrNo == blocked.PrNo);

        await using var db = await _factory.CreateDbContextAsync();
        Assert.Empty(await db.ProcurementApprovalCutoverExemptions.ToListAsync());
    }

    [Fact]
    public async Task Header_discount_rejects_PO_submit()
    {
        await EnablePolicyAsync(notRequired: false, maxExclusive: null, docType: ProcurementApprovalDocTypes.Po);
        var approval = CreateApproval("user");
        var orders = CreatePo("user", approval);
        var request = PoRequest(PoLine("A100", 50m));
        request.Discount = 10m;
        var save = await orders.SaveNewAsync(request);
        Assert.True(save.Succeeded, save.ErrorMessage);

        var submit = await approval.SubmitAsync(new ProcurementApprovalSubmitRequest
        {
            DocType = ProcurementApprovalDocTypes.Po,
            DocNo = save.Document!.PoNo,
            DocRev = save.Document.PoRelNo
        });
        Assert.False(submit.Succeeded);
        Assert.Contains("header discount", submit.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Cancelled_PR_cannot_be_submitted()
    {
        await EnablePolicyAsync(notRequired: false, maxExclusive: null);
        var approval = CreateApproval("user");
        var prs = CreatePr("user", approval);
        var save = await prs.SaveNewAsync(PrRequest(PrLine("A100", 50m)));
        Assert.True(save.Succeeded, save.ErrorMessage);

        var cancel = await prs.CancelAsync(new PoPrCancelRequest
        {
            PrNo = save.PrNo!,
            RowVersion = save.Document!.RowVersion,
            ApprReason = "Not needed"
        });
        Assert.True(cancel.Succeeded, cancel.ErrorMessage);

        var submit = await approval.SubmitAsync(new ProcurementApprovalSubmitRequest
        {
            DocType = ProcurementApprovalDocTypes.Pr,
            DocNo = save.PrNo!
        });
        Assert.False(submit.Succeeded);
        Assert.Contains("cancelled", submit.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Cancelled_PO_cannot_be_submitted()
    {
        await EnablePolicyAsync(notRequired: false, maxExclusive: null, docType: ProcurementApprovalDocTypes.Po);
        var approval = CreateApproval("user");
        var orders = CreatePo("user", approval);
        var save = await orders.SaveNewAsync(PoRequest(PoLine("A100", 50m)));
        Assert.True(save.Succeeded, save.ErrorMessage);

        var cancel = await orders.CancelAsync(new PoOrderKeyedRequest
        {
            PoNo = save.Document!.PoNo,
            RowVersion = save.Document.RowVersion
        });
        Assert.True(cancel.Succeeded, cancel.ErrorMessage);

        var submit = await approval.SubmitAsync(new ProcurementApprovalSubmitRequest
        {
            DocType = ProcurementApprovalDocTypes.Po,
            DocNo = save.Document.PoNo,
            DocRev = save.Document.PoRelNo
        });
        Assert.False(submit.Succeeded);
        Assert.Contains("cancelled", submit.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Closed_PO_cannot_be_submitted()
    {
        await EnablePolicyAsync(notRequired: false, maxExclusive: null, docType: ProcurementApprovalDocTypes.Po);
        var approval = CreateApproval("user");
        var orders = CreatePo("user", approval);
        var save = await orders.SaveNewAsync(PoRequest(PoLine("A100", 50m)));
        Assert.True(save.Succeeded, save.ErrorMessage);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var header = await db.PoOrders.SingleAsync(x => x.PoNo == save.Document!.PoNo && x.PoRelNo == save.Document.PoRelNo);
            header.Status = PoOrderStatuses.Closed;
            await db.SaveChangesAsync();
        }

        var submit = await approval.SubmitAsync(new ProcurementApprovalSubmitRequest
        {
            DocType = ProcurementApprovalDocTypes.Po,
            DocNo = save.Document!.PoNo,
            DocRev = save.Document.PoRelNo
        });
        Assert.False(submit.Succeeded);
        Assert.Contains("cannot be submitted", submit.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PO_submit_rejects_stale_revision_and_accepts_latest()
    {
        await EnablePolicyAsync(notRequired: false, maxExclusive: null, docType: ProcurementApprovalDocTypes.Po);
        var approval = CreateApproval("user");
        var orders = CreatePo("user", approval);
        var save = await orders.SaveNewAsync(PoRequest(PoLine("A100", 50m)));
        Assert.True(save.Succeeded, save.ErrorMessage);

        var current = await orders.GetAsync(save.Document!.PoNo);
        Assert.True(current.Succeeded, current.ErrorMessage);
        var reviseRequest = PoRequest(PoLine("A100", 50m, line: current.Document!.Lines[0].Line));
        reviseRequest.RowVersion = current.Document.RowVersion;
        reviseRequest.RevisionReason = "Price unchanged";
        var revise = await orders.ReviseAsync(save.Document.PoNo, reviseRequest);
        Assert.True(revise.Succeeded, revise.ErrorMessage);
        Assert.Equal((short)2, revise.Document!.PoRelNo);

        var stale = await approval.SubmitAsync(new ProcurementApprovalSubmitRequest
        {
            DocType = ProcurementApprovalDocTypes.Po,
            DocNo = save.Document.PoNo,
            DocRev = 1
        });
        Assert.False(stale.Succeeded);
        Assert.Contains("revised", stale.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        var latest = await approval.SubmitAsync(new ProcurementApprovalSubmitRequest
        {
            DocType = ProcurementApprovalDocTypes.Po,
            DocNo = save.Document.PoNo,
            DocRev = revise.Document.PoRelNo
        });
        Assert.True(latest.Succeeded, latest.ErrorMessage);
        Assert.Equal(revise.Document.PoRelNo, latest.Instance!.DocRev);
    }

    [Fact]
    public async Task Reassign_rejects_stale_rowversion()
    {
        await EnablePolicyAsync(notRequired: false, maxExclusive: null);
        var userApproval = CreateApproval("user");
        var prs = CreatePr("user", userApproval);
        var save = await prs.SaveNewAsync(PrRequest(PrLine("A100", 50m)));
        Assert.True(save.Succeeded, save.ErrorMessage);
        var submitted = await userApproval.SubmitAsync(new ProcurementApprovalSubmitRequest
        {
            DocType = ProcurementApprovalDocTypes.Pr,
            DocNo = save.PrNo!
        });
        Assert.True(submitted.Succeeded, submitted.ErrorMessage);

        var admin = CreateApproval("admin");
        var first = await admin.ReassignAsync(new ProcurementApprovalReassignRequest
        {
            InstanceId = submitted.Instance!.Uid,
            RowVersion = submitted.Instance.RowVersion,
            LevelSequence = submitted.Instance.CurrentLevel,
            RemoveUserId = "mgr",
            AddUserId = "mgr2",
            Reason = "First swap"
        });
        Assert.True(first.Succeeded, first.ErrorMessage);

        var stale = await admin.ReassignAsync(new ProcurementApprovalReassignRequest
        {
            InstanceId = submitted.Instance.Uid,
            RowVersion = submitted.Instance.RowVersion,
            LevelSequence = submitted.Instance.CurrentLevel,
            RemoveUserId = "mgr2",
            AddUserId = "mgr",
            Reason = "Stale swap"
        });
        Assert.False(stale.Succeeded);
        Assert.Contains("changed by another user", stale.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Reassign_rejects_other_branch()
    {
        await EnablePolicyAsync(notRequired: false, maxExclusive: null);
        var userApproval = CreateApproval("user");
        var prs = CreatePr("user", userApproval);
        var save = await prs.SaveNewAsync(PrRequest(PrLine("A100", 50m)));
        Assert.True(save.Succeeded, save.ErrorMessage);
        var submitted = await userApproval.SubmitAsync(new ProcurementApprovalSubmitRequest
        {
            DocType = ProcurementApprovalDocTypes.Pr,
            DocNo = save.PrNo!
        });
        Assert.True(submitted.Succeeded, submitted.ErrorMessage);

        var otherBranch = CreateApproval("admin", branch: "WH2");
        var reassigned = await otherBranch.ReassignAsync(new ProcurementApprovalReassignRequest
        {
            InstanceId = submitted.Instance!.Uid,
            RowVersion = submitted.Instance.RowVersion,
            LevelSequence = submitted.Instance.CurrentLevel,
            RemoveUserId = "mgr",
            AddUserId = "mgr2",
            Reason = "Cross-branch"
        });
        Assert.False(reassigned.Succeeded);
        Assert.Contains("not found", reassigned.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("REJECT")]
    [InlineData("RETURN")]
    [InlineData("WITHDRAW")]
    public async Task Attachment_delete_is_frozen_after_historical_cycle(string action)
    {
        await EnablePolicyAsync(notRequired: false, maxExclusive: null);
        var userApproval = CreateApproval("user");
        var prs = CreatePr("user", userApproval);
        var save = await prs.SaveNewAsync(PrRequest(PrLine("A100", 50m)));
        Assert.True(save.Succeeded, save.ErrorMessage);
        var submitted = await userApproval.SubmitAsync(new ProcurementApprovalSubmitRequest
        {
            DocType = ProcurementApprovalDocTypes.Pr,
            DocNo = save.PrNo!
        });
        Assert.True(submitted.Succeeded, submitted.ErrorMessage);

        if (action == "WITHDRAW")
        {
            var withdrawn = await userApproval.WithdrawAsync(new ProcurementApprovalDecisionRequest
            {
                InstanceId = submitted.Instance!.Uid,
                RowVersion = submitted.Instance.RowVersion,
                Reason = "Need to fix the file"
            });
            Assert.True(withdrawn.Succeeded, withdrawn.ErrorMessage);
        }
        else
        {
            var decided = await CreateApproval("mgr").DecideAsync(new ProcurementApprovalDecisionRequest
            {
                InstanceId = submitted.Instance!.Uid,
                RowVersion = submitted.Instance.RowVersion,
                Decision = action,
                Reason = "Historical freeze"
            });
            Assert.True(decided.Succeeded, decided.ErrorMessage);
        }

        await using var db = await _factory.CreateDbContextAsync();
        var deleting = await userApproval.AssertAttachmentMutationAsync(
            db, "DEMO", "HQ", ProcurementApprovalDocTypes.Pr, save.PrNo!, 0, deleting: true);
        Assert.Contains("cannot be deleted", deleting, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Attachment_delete_is_frozen_after_document_cancel()
    {
        await EnablePolicyAsync(notRequired: false, maxExclusive: null);
        var userApproval = CreateApproval("user");
        var prs = CreatePr("user", userApproval);
        var save = await prs.SaveNewAsync(PrRequest(PrLine("A100", 50m)));
        Assert.True(save.Succeeded, save.ErrorMessage);
        var submitted = await userApproval.SubmitAsync(new ProcurementApprovalSubmitRequest
        {
            DocType = ProcurementApprovalDocTypes.Pr,
            DocNo = save.PrNo!
        });
        Assert.True(submitted.Succeeded, submitted.ErrorMessage);

        var cancel = await prs.CancelAsync(new PoPrCancelRequest
        {
            PrNo = save.PrNo!,
            RowVersion = (await prs.GetAsync(save.PrNo!)).Document!.RowVersion,
            ApprReason = "Cancelled after submit"
        });
        Assert.True(cancel.Succeeded, cancel.ErrorMessage);

        await using var db = await _factory.CreateDbContextAsync();
        var deleting = await userApproval.AssertAttachmentMutationAsync(
            db, "DEMO", "HQ", ProcurementApprovalDocTypes.Pr, save.PrNo!, 0, deleting: true);
        Assert.Contains("cannot be deleted", deleting, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Stale_policy_save_is_rejected_and_prior_versions_remain()
    {
        await EnablePolicyAsync(notRequired: false, maxExclusive: null);
        var admin = CreateApproval("admin");
        var loaded = await admin.GetPolicyAsync(ProcurementApprovalDocTypes.Pr);
        Assert.True(loaded.Succeeded, loaded.ErrorMessage);
        var firstVersion = loaded.Policy!.Version;
        Assert.True(firstVersion > 0);

        loaded.Policy.Enabled = false;
        var published = await admin.SavePolicyAsync(loaded.Policy);
        Assert.True(published.Succeeded, published.ErrorMessage);
        Assert.Equal(firstVersion + 1, published.Policy!.Version);
        Assert.False(published.Policy.Enabled);

        loaded.Policy.Enabled = true;
        var stale = await admin.SavePolicyAsync(loaded.Policy);
        Assert.False(stale.Succeeded);
        Assert.Contains("changed by another user", stale.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        var latest = await admin.GetPolicyAsync(ProcurementApprovalDocTypes.Pr);
        Assert.True(latest.Succeeded, latest.ErrorMessage);
        latest.Policy!.Enabled = true;
        var fresh = await admin.SavePolicyAsync(latest.Policy);
        Assert.True(fresh.Succeeded, fresh.ErrorMessage);
        Assert.True(fresh.Policy!.Enabled);

        await using var db = await _factory.CreateDbContextAsync();
        var versions = await db.ProcurementApprovalPolicies.AsNoTracking()
            .Where(x => x.CompanyCode == "DEMO" && x.DocType == ProcurementApprovalDocTypes.Pr)
            .Select(x => new { x.Version, x.IsPublished, x.Enabled })
            .OrderBy(x => x.Version)
            .ToListAsync();
        Assert.True(versions.Count >= 3);
        Assert.Single(versions, x => x.IsPublished);
        Assert.Contains(versions, x => !x.IsPublished && x.Version == firstVersion);
        Assert.Equal(fresh.Policy.Version, versions.Single(x => x.IsPublished).Version);
    }

    [Fact]
    public async Task Approver_with_legacy_UserID_column_and_stale_cookie_can_approve_PR_and_PO()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var adminRow = await db.UserLogins.SingleAsync(x => x.CompanyCode == "DEMO" && x.id == "admin");
            adminRow.UserID = "ADM01";
            db.UserLogins.Add(new UserLogin
            {
                id = "mok",
                name = "Mok",
                password = "x",
                UserID = "ADM01",
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                LocationCode = "MAIN",
                active = true,
                CanViewPrice = true
            });
            await db.SaveChangesAsync();
        }

        // AuthService.CreatePrincipal must stamp user.id (not legacy CreatedBy UserID "ADM01").
        var auth = new AuthService(
            Mock.Of<IUserLoginRepository>(),
            _factory,
            Mock.Of<ICurrentUserService>(),
            Mock.Of<IPasswordPolicy>(),
            Mock.Of<IUserRoleSyncService>(),
            Mock.Of<ISecurityAuditWriter>(),
            NullLogger<AuthService>.Instance);
        var principal = auth.CreatePrincipal(new UserLogin
        {
            uid = 1,
            id = "admin",
            name = "Demo Admin",
            UserID = "ADM01",
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            LocationCode = "MAIN",
            userlevel = "SYSTEM_ADMIN"
        });
        Assert.Equal("admin", principal.FindFirst(AppClaimTypes.LoginId)?.Value);
        Assert.Equal("admin", principal.FindFirst(AppClaimTypes.UserId)?.Value);

        // Configure PR and PO policies assigning "admin" (userlogin.id).
        foreach (var docType in new[] { ProcurementApprovalDocTypes.Pr, ProcurementApprovalDocTypes.Po })
        {
            var savedPolicy = await CreateApproval("admin").SavePolicyAsync(new ProcurementApprovalPolicyDto
            {
                DocType = docType,
                Enabled = true,
                LegacyDraftMode = ProcurementApprovalLegacyModes.RequireGoingForward,
                Bands =
                [
                    new ProcurementApprovalBandDto
                    {
                        Currency = "MYR",
                        MinInclusive = 0m,
                        MaxExclusive = null,
                        NotRequired = false,
                        Levels =
                        [
                            new ProcurementApprovalLevelDto
                            {
                                Sequence = 1,
                                MatchMode = ProcurementApprovalMatchModes.Any,
                                Assignees =
                                [
                                    new ProcurementApprovalLevelAssigneeDto
                                    {
                                        Kind = ProcurementApprovalAssigneeKinds.User,
                                        RefCode = "admin"
                                    }
                                ]
                            }
                        ]
                    }
                ]
            });
            Assert.True(savedPolicy.Succeeded, savedPolicy.ErrorMessage);
        }

        // Simulate mok (who also had legacy UserID = "ADM01" in stale cookie) creating and submitting PR and PO.
        var mokApproval = CreateApprovalWithClaims(loginId: "mok", userId: "ADM01", subjectUid: "4");
        var prs = CreatePr("mok", mokApproval);
        var savedPr = await prs.SaveNewAsync(PrRequest(PrLine("A100", 10m)));
        Assert.True(savedPr.Succeeded, savedPr.ErrorMessage);
        var submittedPr = await mokApproval.SubmitAsync(new ProcurementApprovalSubmitRequest
        {
            DocType = ProcurementApprovalDocTypes.Pr,
            DocNo = savedPr.PrNo!
        });
        Assert.True(submittedPr.Succeeded, submittedPr.ErrorMessage);

        var pos = CreatePo("mok", mokApproval);
        var savedPo = await pos.SaveNewAsync(PoRequest(PoLine("A100", 10m)));
        Assert.True(savedPo.Succeeded, savedPo.ErrorMessage);
        var submittedPo = await mokApproval.SubmitAsync(new ProcurementApprovalSubmitRequest
        {
            DocType = ProcurementApprovalDocTypes.Po,
            DocNo = savedPo.PoNo!,
            DocRev = savedPo.PoRelNo
        });
        Assert.True(submittedPo.Succeeded, submittedPo.ErrorMessage);

        // Simulate admin holding a pre-fix cookie (LoginId = "admin", UserId = "ADM01").
        var adminStaleCookie = CreateApprovalWithClaims(loginId: "admin", userId: "ADM01", subjectUid: "1");

        var mine = await adminStaleCookie.GetInboxAsync(allPending: false, completed: false);
        Assert.True(mine.Succeeded, mine.ErrorMessage);
        Assert.Equal(2, mine.Inbox!.Count);

        var prDecision = await adminStaleCookie.DecideAsync(new ProcurementApprovalDecisionRequest
        {
            InstanceId = submittedPr.Instance!.Uid,
            RowVersion = submittedPr.Instance.RowVersion,
            Decision = ProcurementApprovalDecisions.Approve
        });
        Assert.True(prDecision.Succeeded, prDecision.ErrorMessage);
        Assert.Equal(ProcurementApprovalStatuses.Approved, prDecision.Instance!.Status);

        var poDecision = await adminStaleCookie.DecideAsync(new ProcurementApprovalDecisionRequest
        {
            InstanceId = submittedPo.Instance!.Uid,
            RowVersion = submittedPo.Instance.RowVersion,
            Decision = ProcurementApprovalDecisions.Approve
        });
        Assert.True(poDecision.Succeeded, poDecision.ErrorMessage);
        Assert.Equal(ProcurementApprovalStatuses.Approved, poDecision.Instance!.Status);
    }

    [Fact]
    public async Task Trimmed_SubmittedBy_still_blocks_self_approval()
    {
        await EnablePolicyAsync(notRequired: false, maxExclusive: null);
        var userApproval = CreateApproval("user");
        var prs = CreatePr("user", userApproval);
        var save = await prs.SaveNewAsync(PrRequest(PrLine("A100", 10m)));
        Assert.True(save.Succeeded, save.ErrorMessage);
        var submitted = await userApproval.SubmitAsync(new ProcurementApprovalSubmitRequest
        {
            DocType = ProcurementApprovalDocTypes.Pr,
            DocNo = save.PrNo!
        });
        Assert.True(submitted.Succeeded, submitted.ErrorMessage);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var inst = await db.ProcurementApprovalInstances.SingleAsync(x => x.Uid == submitted.Instance!.Uid);
            inst.SubmittedBy = "\tmgr";
            await db.SaveChangesAsync();
        }

        var selfAttempt = await CreateApproval("mgr").DecideAsync(new ProcurementApprovalDecisionRequest
        {
            InstanceId = submitted.Instance!.Uid,
            RowVersion = submitted.Instance.RowVersion,
            Decision = ProcurementApprovalDecisions.Approve
        });
        Assert.False(selfAttempt.Succeeded);
        Assert.Contains("cannot approve", selfAttempt.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PR_listing_shows_approval_status_filters_by_approval_and_locks_edit_when_pending_or_approved()
    {
        await EnablePolicyAsync(notRequired: false, maxExclusive: null, docType: ProcurementApprovalDocTypes.Pr);
        var userApproval = CreateApproval("user");
        var mgrApproval = CreateApproval("mgr");
        var prs = CreatePr("user", userApproval);

        var draft = await prs.SaveNewAsync(PrRequest(PrLine("A100", 10m)));
        var approved = await prs.SaveNewAsync(PrRequest(PrLine("A100", 20m)));
        var returned = await prs.SaveNewAsync(PrRequest(PrLine("A100", 30m)));
        Assert.True(draft.Succeeded && approved.Succeeded && returned.Succeeded);

        var subApproved = await userApproval.SubmitAsync(new ProcurementApprovalSubmitRequest
        {
            DocType = ProcurementApprovalDocTypes.Pr,
            DocNo = approved.PrNo!
        });
        Assert.True(subApproved.Succeeded, subApproved.ErrorMessage);

        // While pending, listing shows PENDING and locks edit.
        var whilePending = await prs.SearchAsync(new PoPrListQuery { SearchText = approved.PrNo });
        Assert.True(whilePending.Succeeded, whilePending.ErrorMessage);
        var pendingRow = Assert.Single(whilePending.ListPage!.Rows);
        Assert.Equal(ProcurementApprovalStatuses.Pending, pendingRow.ApprovalStatus);
        Assert.Equal("PENDING", pendingRow.ApprovalStatusDisplay);
        Assert.True(pendingRow.IsApprovalLocked);
        Assert.False(pendingRow.CanEdit);

        var decideApprove = await mgrApproval.DecideAsync(new ProcurementApprovalDecisionRequest
        {
            InstanceId = subApproved.Instance!.Uid,
            RowVersion = subApproved.Instance.RowVersion,
            Decision = ProcurementApprovalDecisions.Approve
        });
        Assert.True(decideApprove.Succeeded, decideApprove.ErrorMessage);

        var subReturned = await userApproval.SubmitAsync(new ProcurementApprovalSubmitRequest
        {
            DocType = ProcurementApprovalDocTypes.Pr,
            DocNo = returned.PrNo!
        });
        Assert.True(subReturned.Succeeded, subReturned.ErrorMessage);
        var decideReturn = await mgrApproval.DecideAsync(new ProcurementApprovalDecisionRequest
        {
            InstanceId = subReturned.Instance!.Uid,
            RowVersion = subReturned.Instance.RowVersion,
            Decision = ProcurementApprovalDecisions.Return,
            Reason = "Fix qty"
        });
        Assert.True(decideReturn.Succeeded, decideReturn.ErrorMessage);

        // Full listing reflects NOT SUBMITTED, APPROVED, RETURNED and edit flags.
        var all = await prs.SearchAsync(new PoPrListQuery { Take = 50 });
        Assert.True(all.Succeeded, all.ErrorMessage);
        var byNo = all.ListPage!.Rows.ToDictionary(x => x.PrNo, StringComparer.OrdinalIgnoreCase);

        Assert.Null(byNo[draft.PrNo!].ApprovalStatus);
        Assert.Equal("NOT SUBMITTED", byNo[draft.PrNo!].ApprovalStatusDisplay);
        Assert.False(byNo[draft.PrNo!].IsApprovalLocked);
        Assert.True(byNo[draft.PrNo!].CanEdit);

        Assert.Equal(ProcurementApprovalStatuses.Approved, byNo[approved.PrNo!].ApprovalStatus);
        Assert.Equal("APPROVED", byNo[approved.PrNo!].ApprovalStatusDisplay);
        Assert.True(byNo[approved.PrNo!].IsApprovalLocked);
        Assert.False(byNo[approved.PrNo!].CanEdit);

        Assert.Equal(ProcurementApprovalStatuses.Returned, byNo[returned.PrNo!].ApprovalStatus);
        Assert.Equal("RETURNED", byNo[returned.PrNo!].ApprovalStatusDisplay);
        Assert.False(byNo[returned.PrNo!].IsApprovalLocked);
        Assert.True(byNo[returned.PrNo!].CanEdit);

        // ApprovalStatus filter works accurately.
        var onlyApproved = await prs.SearchAsync(new PoPrListQuery
        {
            ApprovalStatus = ProcurementApprovalStatuses.Approved
        });
        Assert.True(onlyApproved.Succeeded, onlyApproved.ErrorMessage);
        Assert.Equal(approved.PrNo, Assert.Single(onlyApproved.ListPage!.Rows).PrNo);

        var onlyNotSubmitted = await prs.SearchAsync(new PoPrListQuery
        {
            ApprovalStatus = ProcurementApprovalListingHelper.NotSubmittedFilterKey
        });
        Assert.True(onlyNotSubmitted.Succeeded, onlyNotSubmitted.ErrorMessage);
        Assert.Equal(draft.PrNo, Assert.Single(onlyNotSubmitted.ListPage!.Rows).PrNo);
    }

    [Fact]
    public async Task PO_listing_shows_approval_status_filters_by_approval_and_locks_edit_and_revise_when_pending_or_approved()
    {
        await EnablePolicyAsync(notRequired: false, maxExclusive: null, docType: ProcurementApprovalDocTypes.Po);
        var userApproval = CreateApproval("user");
        var mgrApproval = CreateApproval("mgr");
        var orders = CreatePo("user", userApproval);

        var draft = await orders.SaveNewAsync(PoRequest(PoLine("A100", 10m)));
        var approved = await orders.SaveNewAsync(PoRequest(PoLine("A100", 20m)));
        Assert.True(draft.Succeeded && approved.Succeeded);

        var subApproved = await userApproval.SubmitAsync(new ProcurementApprovalSubmitRequest
        {
            DocType = ProcurementApprovalDocTypes.Po,
            DocNo = approved.Document!.PoNo,
            DocRev = approved.Document.PoRelNo
        });
        Assert.True(subApproved.Succeeded, subApproved.ErrorMessage);

        var whilePending = await orders.SearchAsync(new PoOrderListQuery { SearchText = approved.Document.PoNo });
        Assert.True(whilePending.Succeeded, whilePending.ErrorMessage);
        var pendingRow = Assert.Single(whilePending.ListPage!.Rows);
        Assert.Equal(ProcurementApprovalStatuses.Pending, pendingRow.ApprovalStatus);
        Assert.Equal("PENDING", pendingRow.ApprovalStatusDisplay);
        Assert.True(pendingRow.IsApprovalLocked);
        Assert.False(pendingRow.CanEdit);
        Assert.False(pendingRow.CanRevise);

        var decideApprove = await mgrApproval.DecideAsync(new ProcurementApprovalDecisionRequest
        {
            InstanceId = subApproved.Instance!.Uid,
            RowVersion = subApproved.Instance.RowVersion,
            Decision = ProcurementApprovalDecisions.Approve
        });
        Assert.True(decideApprove.Succeeded, decideApprove.ErrorMessage);

        var all = await orders.SearchAsync(new PoOrderListQuery { Take = 50 });
        Assert.True(all.Succeeded, all.ErrorMessage);
        var byNo = all.ListPage!.Rows.ToDictionary(x => x.PoNo, StringComparer.OrdinalIgnoreCase);

        Assert.Null(byNo[draft.Document!.PoNo].ApprovalStatus);
        Assert.Equal("NOT SUBMITTED", byNo[draft.Document.PoNo].ApprovalStatusDisplay);
        Assert.False(byNo[draft.Document.PoNo].IsApprovalLocked);
        Assert.True(byNo[draft.Document.PoNo].CanEdit);
        Assert.True(byNo[draft.Document.PoNo].CanRevise);

        Assert.Equal(ProcurementApprovalStatuses.Approved, byNo[approved.Document.PoNo].ApprovalStatus);
        Assert.Equal("APPROVED", byNo[approved.Document.PoNo].ApprovalStatusDisplay);
        Assert.True(byNo[approved.Document.PoNo].IsApprovalLocked);
        Assert.False(byNo[approved.Document.PoNo].CanEdit);
        Assert.False(byNo[approved.Document.PoNo].CanRevise);

        // Revise draft is also rejected when approved.
        var reviseDraft = await orders.GetReviseDraftAsync(approved.Document.PoNo);
        Assert.False(reviseDraft.Succeeded);
        Assert.Contains("APPROVED", reviseDraft.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        // Filter by ApprovalStatus returns only matching POs.
        var onlyApproved = await orders.SearchAsync(new PoOrderListQuery
        {
            ApprovalStatus = ProcurementApprovalStatuses.Approved
        });
        Assert.True(onlyApproved.Succeeded, onlyApproved.ErrorMessage);
        Assert.Equal(approved.Document.PoNo, Assert.Single(onlyApproved.ListPage!.Rows).PoNo);

        var onlyNotSubmitted = await orders.SearchAsync(new PoOrderListQuery
        {
            ApprovalStatus = ProcurementApprovalListingHelper.NotSubmittedFilterKey
        });
        Assert.True(onlyNotSubmitted.Succeeded, onlyNotSubmitted.ErrorMessage);
        Assert.Equal(draft.Document.PoNo, Assert.Single(onlyNotSubmitted.ListPage!.Rows).PoNo);

        // Central report designer pilot: approval and operational status are
        // independent. The exact approved revision remains a DRAFT until the
        // PO's real operational status changes. A different revision/branch
        // cannot supply the approval of this document.
        var exact = await orders.GetAsync(approved.Document.PoNo, approved.Document.PoRelNo);
        Assert.True(exact.Succeeded, exact.ErrorMessage);
        Assert.NotNull(exact.Document);
        Assert.Equal("NEW", exact.Document!.Status);
        var active = await userApproval.GetActiveAsync(ProcurementApprovalDocTypes.Po, approved.Document.PoNo, approved.Document.PoRelNo);
        Assert.NotNull(active);
        Assert.Equal(ProcurementApprovalStatuses.Approved, active!.Status);
        Assert.Null(await userApproval.GetActiveAsync(ProcurementApprovalDocTypes.Po, approved.Document.PoNo, (short)(approved.Document.PoRelNo + 1)));
        Assert.Null(await CreateApproval("user", branch: "OTHER").GetActiveAsync(ProcurementApprovalDocTypes.Po, approved.Document.PoNo, approved.Document.PoRelNo));
        Assert.Equal(ErpWeb.Core.Reporting.ReportLayoutPolicy.CopyMark.Draft,
            ErpWeb.Core.Reporting.ReportLayoutPolicy.GetCopyMark(ErpWeb.Core.Reporting.ReportModules.Procurement,
                ErpWeb.Core.Reporting.ReportDocTypes.PurchaseOrder, exact.Document.Status));
    }

    private async Task EnablePolicyAsync(bool notRequired, decimal? maxExclusive, string docType = ProcurementApprovalDocTypes.Pr)
    {
        var admin = CreateApproval("admin");
        var policy = new ProcurementApprovalPolicyDto
        {
            DocType = docType,
            Enabled = true,
            LegacyDraftMode = ProcurementApprovalLegacyModes.RequireGoingForward,
            Bands =
            [
                new ProcurementApprovalBandDto
                {
                    Currency = "MYR",
                    MinInclusive = 0m,
                    MaxExclusive = maxExclusive,
                    NotRequired = notRequired,
                    Levels = notRequired
                        ? []
                        :
                        [
                            new ProcurementApprovalLevelDto
                            {
                                Sequence = 1,
                                MatchMode = ProcurementApprovalMatchModes.Any,
                                Assignees =
                                [
                                    new ProcurementApprovalLevelAssigneeDto
                                    {
                                        Kind = ProcurementApprovalAssigneeKinds.User,
                                        RefCode = "mgr"
                                    }
                                ]
                            }
                        ]
                }
            ]
        };
        var saved = await admin.SavePolicyAsync(policy);
        Assert.True(saved.Succeeded, saved.ErrorMessage);
    }

    private PoPrService CreatePr(string userId, IProcurementApprovalGuard? approval = null)
    {
        approval ??= TestDisabledProcurementApprovalGuard.Instance;
        var tenant = InventoryTenantTestHelper.CreateTenantContext("DEMO", "HQ", "MAIN", userId);
        var attach = new PoPrAttachmentService(
            _factory,
            tenant,
            Access().Object,
            new FixedCurrentDateService(FixedToday),
            Options.Create(new AttachmentStorageOptions { RootPath = _attachRoot }),
            Options.Create(new PoPrOptions()),
            NullLogger<PoPrAttachmentService>.Instance,
            approval);
        return new PoPrService(
            _factory,
            tenant,
            Access().Object,
            new FakePoPrDocumentNumberingService(),
            new FixedCurrentDateService(FixedToday),
            new PoPrRepository(),
            Options.Create(new PoPrOptions()),
            attach,
            NullLogger<PoPrService>.Instance,
            approval);
    }

    private PoOrderService CreatePo(string userId, IProcurementApprovalGuard? approval = null)
    {
        approval ??= TestDisabledProcurementApprovalGuard.Instance;
        var tenant = InventoryTenantTestHelper.CreateTenantContext("DEMO", "HQ", "MAIN", userId);
        var attach = new PoOrderAttachmentService(
            _factory,
            tenant,
            Access().Object,
            new FixedCurrentDateService(FixedToday),
            Options.Create(new AttachmentStorageOptions { RootPath = _attachRoot }),
            Options.Create(new PoOrderOptions()),
            NullLogger<PoOrderAttachmentService>.Instance,
            approval);
        return new PoOrderService(ErpWeb.Extensions.Abstractions.KnownEmptyExtensionValidationDispatcher.Instance,
            _factory,
            tenant,
            Access().Object,
            new FakePoOrderDocumentNumberingService(),
            new FixedCurrentDateService(FixedToday),
            new PoOrderRepository(),
            Options.Create(new PoOrderOptions()),
            attach,
            NullLogger<PoOrderService>.Instance,
            approval);
    }

    private ProcurementApprovalService CreateApproval(
        string userId,
        Mock<IAccessRightService>? access = null,
        string branch = "HQ") =>
        new(
            _factory,
            InventoryTenantTestHelper.CreateTenantContext("DEMO", branch, "MAIN", userId),
            (access ?? Access()).Object);

    private ProcurementApprovalService CreateApprovalWithClaims(
        string loginId,
        string userId,
        string subjectUid,
        Mock<IAccessRightService>? access = null,
        string branch = "HQ")
    {
        var current = new Mock<ICurrentUserService>();
        current.SetupGet(x => x.IsAuthenticated).Returns(true);
        current.SetupGet(x => x.SubjectUid).Returns(subjectUid);
        current.SetupGet(x => x.LoginId).Returns(loginId);
        current.SetupGet(x => x.UserId).Returns(userId);
        current.SetupGet(x => x.CompanyCode).Returns("DEMO");
        current.SetupGet(x => x.BranchCode).Returns(branch);
        current.SetupGet(x => x.LocationCode).Returns("MAIN");
        var tenant = new InventoryTenantContext(new TenantScopeContext(current.Object));
        return new ProcurementApprovalService(_factory, tenant, (access ?? Access()).Object);
    }

    private static Mock<IAccessRightService> Access(bool viewCost = true)
    {
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(
                It.IsAny<string>(),
                It.Is<string>(p => string.Equals(p, PermissionCodes.ViewCost, StringComparison.OrdinalIgnoreCase)),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(viewCost);
        access.Setup(x => x.CanAsync(
                It.IsAny<string>(),
                It.Is<string>(p => !string.Equals(p, PermissionCodes.ViewCost, StringComparison.OrdinalIgnoreCase)),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        return access;
    }

    private static UserLogin User(string id) =>
        new()
        {
            id = id,
            name = id,
            password = "x",
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            LocationCode = "MAIN",
            active = true,
            CanViewPrice = true
        };

    private static PoPrSaveRequest PrRequest(PoPrLineDto line, byte[]? rowVersion = null) =>
        new()
        {
            CreateDt = FixedToday,
            Requester = "user",
            PrType = PoPrTypes.Purchasing,
            Remarks = "test",
            RowVersion = rowVersion,
            Lines = [line]
        };

    private static PoPrLineDto PrLine(string iCode, decimal qty, string currency = "MYR", short line = 0) =>
        new()
        {
            Line = line,
            ICode = iCode,
            PurchaseQty = qty,
            Qty = qty,
            PurchaseUom = "EA",
            StdUom = "EA",
            PackSz = 1m,
            Currency = currency,
            UnitPrice = 25m,
            Amount = qty * 25m,
            TaxAmount = 0m,
            TaxGroup = "SR",
            VendorCd = "SUP01",
            ToWarehouse = "MAIN"
        };

    private static PoOrderSaveRequest PoRequest(PoOrderLineDto line) =>
        new()
        {
            PoDate = FixedToday,
            VendCode = "SUP01",
            VendName = "Alpha Supplier",
            CurCode = "MYR",
            Lines = [line]
        };

    private static PoOrderLineDto PoLine(string iCode, decimal qty, string? prNo = null, short? prLine = null, short line = 0) =>
        new()
        {
            Line = line,
            ICode = iCode,
            PoPurQty = qty,
            PoQty = qty,
            PurchaseUom = "EA",
            StdUom = "EA",
            PackSz = 1m,
            CurCode = "MYR",
            PoUnitPrice = 25m,
            TaxGroup = "SR",
            ToWarehouse = "MAIN",
            PrNo = prNo,
            PrLineNo = prLine
        };
}
