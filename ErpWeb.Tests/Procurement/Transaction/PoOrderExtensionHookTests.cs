using ErpWeb.Core.Purchase;
using ErpWeb.Extensions.Abstractions;
using ErpWeb.Tests.Extensions;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Tests.Procurement.Transaction;

public partial class PoOrderServiceTests
{
    [Fact]
    public async Task Extension_PO_new_rejects_before_numbering_and_sees_canonical_remark()
    {
        var factory = new SaveHookFactory(_factory); var numbers = new SaveHookNumbering();
        var hook = new SaveHookDispatcher { OnPin = () => Assert.Equal(0, factory.Calls),
            OnValidate = () => Assert.NotNull(factory.Last!.Database.CurrentTransaction) };
        var request = Request(Line("A100", qty: 2m)); request.SiRemark = "  " + new string('P', 600) + "  ";
        var result = await CreateSut(numbering: numbers, extensions: hook, factory: factory).SaveNewAsync(request);
        Assert.False(result.Succeeded); Assert.Equal(1, hook.Pins); Assert.Equal(1, hook.Validations); Assert.Equal(0, numbers.Calls);
        Assert.Equal(new string('P', 500), hook.Document!.Header["SiRemark"]);
        await using var db = _factory.CreateDbContext(); Assert.Empty(await db.PoOrders.ToListAsync());
    }

    [Theory]
    [InlineData(false)][InlineData(true)]
    public async Task Extension_PO_edit_and_revise_preserve_original_revision_on_rejection(bool revise)
    {
        var save = await CreateSut().SaveNewAsync(Request(Line("A100", qty: 2m))); Assert.True(save.Succeeded, save.ErrorMessage);
        var request = Request(Line("A100", qty: 3m, line: 1), rowVersion: save.Document!.RowVersion);
        request.RevisionReason = "Extension test";
        var hook = new SaveHookDispatcher(); var sut = CreateSut(extensions: hook);
        var result = revise ? await sut.ReviseAsync(save.PoNo!, request) : await sut.UpdateAsync(save.PoNo!, request);
        Assert.False(result.Succeeded); Assert.Equal(1, hook.Validations);
        Assert.Equal(revise ? ExtensionSaveOperation.PurchaseOrderRevise : ExtensionSaveOperation.PurchaseOrderEdit, hook.Scope!.Operation);
        await using var db = _factory.CreateDbContext();
        var original = await db.PoOrders.Include(x => x.Details).SingleAsync();
        Assert.Equal(1, original.PoRelNo); Assert.Equal(2m, Assert.Single(original.Details).PoPurQty);
    }

    [Fact]
    public async Task Extension_PO_success_persists_only_the_validated_canonical_remark()
    {
        var hook = new SaveHookDispatcher { Reject = false };
        var request = Request(Line("A100", qty: 2m)); request.SiRemark = "  VALIDATED  ";
        hook.OnValidate = () => request.SiRemark = "MUTATED";
        var result = await CreateSut(extensions: hook).SaveNewAsync(request);
        Assert.True(result.Succeeded, result.ErrorMessage); Assert.Equal(1, hook.Validations);
        Assert.Equal("VALIDATED", result.Document!.SiRemark);
    }

    [Fact]
    public async Task Extension_sourced_PO_validates_once_after_source_lock_callback_before_numbering_or_link_commit()
    {
        var numbers = new SaveHookNumbering(); var sequence = new List<string>();
        var hook = new SaveHookDispatcher { OnPin = () => sequence.Add("pin"), OnValidate = () => sequence.Add("validate") };
        var source = new PoSourcingPoSaveHook
        {
            BeforeDocumentLocksAsync = (db, ct) => { sequence.Add("source-lock"); return Task.FromResult<string?>(null); },
            BeforeCommitAsync = (db, header, lines, ct) => { sequence.Add("source-commit"); return Task.FromResult<string?>(null); }
        };
        var result = await CreateSut(numbering: numbers, extensions: hook).SaveNewFromSourcingAsync(Request(Line("A100", qty:2m)), source);
        Assert.False(result.Succeeded); Assert.Equal(new[] { "pin", "source-lock", "validate" }, sequence);
        Assert.Equal(ExtensionSaveOperation.PurchaseOrderSourcing, hook.Scope!.Operation); Assert.Equal(0, numbers.Calls);
    }

    [Fact]
    public async Task Extension_PO_rejection_discards_only_temporary_attachment_rows()
    {
        var temp = PoOrderService.TempDocIdPrefix + Guid.NewGuid().ToString("D");
        await using (var db = _factory.CreateDbContext())
        {
            db.PoAttachFiles.AddRange(
                new() { CompanyCode="DEMO", BranchCode="HQ", DocId=temp, DocKey="PO", DocName="temporary.pdf", CreatedBy="user" },
                new() { CompanyCode="DEMO", BranchCode="HQ", DocId="PO-KEEP", DocKey="PO", DocName="permanent.pdf" });
            await db.SaveChangesAsync();
        }
        var request = Request(Line("A100",qty:2m)); request.TempDocId=temp;
        var result = await CreateSut(extensions:new SaveHookDispatcher()).SaveNewAsync(request);
        Assert.False(result.Succeeded);
        await using var verify = _factory.CreateDbContext();
        Assert.False(await verify.PoAttachFiles.AnyAsync(x=>x.DocId==temp));
        Assert.True(await verify.PoAttachFiles.AnyAsync(x=>x.DocId=="PO-KEEP"));
    }
}
