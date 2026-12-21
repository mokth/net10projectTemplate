using Microsoft.AspNetCore.Components;

namespace Probe.Contracts;

public interface IProbePolicy
{
    Entitlement Current { get; }
    event Action? Changed;
    async Task<Entitlement> ReadAsync(CancellationToken cancellationToken=default)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        return Current;
    }
}
public interface IProbePageCache
{
    bool TryTake(string key, out string? data);
    void Record(string key, string data);
}
public interface IProbeBusinessData { string Read(string company, string key); }

// Throwaway fixture page lifecycle. No ERP types or services.
public abstract class ProbeEntryBase : ComponentBase
{
    [Inject] protected IProbePolicy Policy { get; set; } = default!;
    [Inject] protected IProbePageCache Cache { get; set; } = default!;
    [Inject] protected IProbeBusinessData Business { get; set; } = default!;
    [Parameter] public string? DocumentKey { get; set; }
    protected abstract string Company { get; }
    protected string? Data { get; private set; }
    protected bool Restored { get; private set; }
    protected bool Denied { get; private set; }
    string? loadedKey;
    protected override void OnParametersSet()
    {
        try
        {
            // Authority is always checked before reusing state or setting a loaded-key.
            if (!Policy.Current.Allows(Company)) { Denied=true;Data=null;return; }
            Denied=false;
            var key=Company+":"+(DocumentKey ?? "default");
            if (loadedKey==key) return;
            if (Cache.TryTake(key,out var data)) {Data=data;Restored=true;}
            else {Data=Business.Read(Company,key);Restored=false;}
            Cache.Record(key,Data!);
            loadedKey=key;
        }
        catch(InvalidOperationException) {Denied=true;Data=null;}
    }
}
