using ErpWeb.Core.Purchase;
using ErpWeb.Extensions.Abstractions;
using ErpWeb.Model.Entities.Purchase;
using ErpWeb.Tests.Extensions;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Tests.Procurement.Transaction;

public partial class PoOrderServiceTests
{
    [LocalExtensionSqlFact]
    public async Task ExtensionGate3Sql_PO_real_numbering_PR_rejection_sourcing_revision_and_physical_attachments()
    {
        await using var scratch = await ExtensionGate3SqlScratch.CreateAsync();
        await SeedExtensionCommercialMastersAsync(scratch);
        var pr = await SeedExtensionCommercialPrAsync(scratch, 10m, PoPrStatuses.New);
        var policy = new ExtensionGate3SqlPolicy(scratch); await policy.EnableAsync(ExtensionGate3SqlPolicy.PoRule);
        var numbers = new Gate3RealNumbering(InventoryTenantTestHelper.CreateTenantContext(location: "MAIN", userId: "user"));
        var sut = CreateSut(numbering: numbers, extensions: policy.Dispatcher, factory: scratch, dependencyFactory: scratch);
        var seq = await scratch.SequenceAsync("PO");
        var temp = PoOrderService.TempDocIdPrefix + Guid.NewGuid().ToString("D");
        string MakeFile(string id, string fn)
        {
            var folder = Path.Combine(_attachRoot, "DEMO", "HQ", "PO", id); Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, fn); File.WriteAllText(path, "Gate 3 isolated fixture"); return path;
        }
        var temporaryFile = MakeFile(temp, "temp.txt"); var permanentFile = MakeFile("PO-KEEP", "keep.txt");
        await using (var db = scratch.CreateDbContext())
        {
            db.PoAttachFiles.AddRange(new() { CompanyCode="DEMO", BranchCode="HQ", DocId=temp, DocKey="PO", DocName="temp.txt", DocPath="temp.txt", CreatedBy="user" },
                new() { CompanyCode="DEMO", BranchCode="HQ", DocId="PO-KEEP", DocKey="PO", DocName="keep.txt", DocPath="keep.txt", CreatedBy="user" });
            await db.SaveChangesAsync();
        }
        var rejectedRequest = Request(Line("A100", qty: 3m, prNo: pr, prLine: 1)); rejectedRequest.TempDocId = temp;
        var rejected = await sut.SaveNewAsync(rejectedRequest); Assert.False(rejected.Succeeded);
        Assert.Contains("Purchase order supplier remark required", rejected.ErrorMessage); policy.Dispatcher.AssertOne(ExtensionSaveOperation.PurchaseOrderCreate);
        Assert.Equal(0, numbers.Calls); Assert.Equal(seq, await scratch.SequenceAsync("PO"));
        Assert.False(File.Exists(temporaryFile)); Assert.True(File.Exists(permanentFile));
        await using (var db = scratch.CreateDbContext())
        {
            Assert.Empty(await db.PoOrders.ToListAsync()); Assert.Empty(await db.PoOrderDetails.ToListAsync());
            Assert.Equal(PoPrStatuses.New, (await db.PoPrs.SingleAsync()).Status);
            Assert.Equal("PO-KEEP", Assert.Single(await db.PoAttachFiles.ToListAsync()).DocId);
        }
        var beforeLock = 0; var beforeCommit = 0;
        var sourced = await sut.SaveNewFromSourcingAsync(Request(Line("A100", qty: 3m, prNo: pr, prLine: 1)), new PoSourcingPoSaveHook
        {
            BeforeDocumentLocksAsync = (db, ct) => { beforeLock++; Assert.NotNull(db.Database.CurrentTransaction); return Task.FromResult<string?>(null); },
            BeforeCommitAsync = (db, header, lines, ct) => { beforeCommit++; return Task.FromResult<string?>(null); }
        });
        Assert.False(sourced.Succeeded); Assert.Contains("Purchase order supplier remark required", sourced.ErrorMessage);
        Assert.Equal(1, beforeLock); Assert.Equal(0, beforeCommit); policy.Dispatcher.AssertOne(ExtensionSaveOperation.PurchaseOrderSourcing);
        Assert.Equal(0, numbers.Calls); Assert.Equal(seq, await scratch.SequenceAsync("PO"));
        var valid = Request(Line("A100", qty: 3m, prNo: pr, prLine: 1)); valid.SiRemark = "AGREED";
        numbers.FailAfterAllocation = true;
        var forced = await sut.SaveNewAsync(valid); Assert.False(forced.Succeeded); Assert.Equal(1, numbers.Calls); Assert.Equal(1, numbers.CompletedAllocations);
        policy.Dispatcher.AssertOne(ExtensionSaveOperation.PurchaseOrderCreate); Assert.Equal(seq, await scratch.SequenceAsync("PO"));
        await using (var db = scratch.CreateDbContext())
        {
            Assert.Empty(await db.PoOrders.ToListAsync()); Assert.Empty(await db.PoOrderDetails.ToListAsync());
            Assert.Equal(PoPrStatuses.New, (await db.PoPrs.SingleAsync()).Status);
        }
        numbers.FailAfterAllocation = false;
        var saved = await sut.SaveNewAsync(valid); Assert.True(saved.Succeeded, saved.ErrorMessage);
        policy.Dispatcher.AssertOne(ExtensionSaveOperation.PurchaseOrderCreate); Assert.Equal(seq + 1, await scratch.SequenceAsync("PO"));
        var savedFile = MakeFile(saved.PoNo!, "saved.txt");
        await using (var db = scratch.CreateDbContext())
        {
            db.PoAttachFiles.Add(new() { CompanyCode="DEMO", BranchCode="HQ", DocId=saved.PoNo!, DocKey="PO", DocName="saved.txt", DocPath="saved.txt", CreatedBy="user" });
            await db.SaveChangesAsync();
        }
        var edit = Request(Line("A100", qty: 4m, prNo: pr, prLine: 1, line: saved.Document!.Lines[0].Line), rowVersion: saved.Document.RowVersion);
        edit.RevisionReason = "Gate 3 proof";
        var updated = await sut.UpdateAsync(saved.PoNo!, edit); Assert.False(updated.Succeeded); Assert.Contains("Purchase order supplier remark required", updated.ErrorMessage);
        policy.Dispatcher.AssertOne(ExtensionSaveOperation.PurchaseOrderEdit);
        var revised = await sut.ReviseAsync(saved.PoNo!, edit); Assert.False(revised.Succeeded); Assert.Contains("Purchase order supplier remark required", revised.ErrorMessage);
        policy.Dispatcher.AssertOne(ExtensionSaveOperation.PurchaseOrderRevise);
        Assert.Equal(seq + 1, await scratch.SequenceAsync("PO"));
        await using var verify = scratch.CreateDbContext();
        var order = Assert.Single(await verify.PoOrders.Include(x => x.Details).ToListAsync()); Assert.Equal(1, order.PoRelNo); Assert.Equal("AGREED", order.SiRemark);
        Assert.Equal(3m, Assert.Single(order.Details).PoPurQty); Assert.Equal(pr, Assert.Single(order.Details).PrNo);
        var attachments = await verify.PoAttachFiles.ToListAsync();
        Assert.Equal(2, attachments.Count); Assert.Contains(attachments, x => x.DocId == "PO-KEEP" && x.DocPath == "keep.txt");
        Assert.Contains(attachments, x => x.DocId == saved.PoNo && x.DocPath == "saved.txt");
        Assert.True(File.Exists(permanentFile)); Assert.True(File.Exists(savedFile));
        Assert.Empty(await verify.StockPostings.ToListAsync()); Assert.Empty(await verify.IvBalLocs.ToListAsync()); Assert.Empty(await verify.WipItemBalLocs.ToListAsync());
    }
}
