using ErpWeb.Core.Numbering;
using ErpWeb.Extensions.Abstractions;
using ErpWeb.Model.Data;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Tests.Extensions;

internal sealed class SaveHookDispatcher : IExtensionValidationDispatcher
{
    public int Pins, Validations;
    public ExtensionExecutionScope? Scope;
    public ExtensionDocumentSnapshot? Document;
    public Action? OnPin;
    public Action? OnValidate;
    public bool Reject = true, Throw;
    public ValueTask<ExtensionRuleSetSnapshot> PinAsync(ExtensionExecutionScope scope, CancellationToken cancellationToken = default)
    {
        Pins++; Scope = scope; OnPin?.Invoke();
        return ValueTask.FromResult(new ExtensionRuleSetSnapshot(scope, [new("test.package", "test.rule", 1)]));
    }
    public ValueTask<ExtensionValidationResult> ValidateAsync(ExtensionRuleSetSnapshot rules, ExtensionDocumentSnapshot document,
        CancellationToken cancellationToken = default)
    {
        Validations++; Document = document; OnValidate?.Invoke();
        Assert.Equal(Scope, document.Scope);
        if (Throw) throw new InvalidOperationException("Fixture CPU rule fault");
        return ValueTask.FromResult(Reject ? new ExtensionValidationResult([new("Ref1", "Fixture server validation rejected the save.")]) : ExtensionValidationResult.Valid);
    }
}
internal sealed class SaveHookNumbering : IDocumentNumberingService
{
    public int Calls;
    public Task<DocumentNumberResult> NextAsync(AppDbContext db, string module, string extraPrefix, DateTime documentDate,
        DocumentNumberRequestMode requestMode, string currentDocNo, CancellationToken ct)
    { Calls++; return Task.FromResult(new DocumentNumberResult($"{module}-EXT-{Calls:D4}", module)); }
}
internal sealed class SaveHookFactory(IDbContextFactory<AppDbContext> inner) : IDbContextFactory<AppDbContext>
{
    public int Calls;
    public AppDbContext? Last;
    public AppDbContext CreateDbContext() { Calls++; return Last = inner.CreateDbContext(); }
}
