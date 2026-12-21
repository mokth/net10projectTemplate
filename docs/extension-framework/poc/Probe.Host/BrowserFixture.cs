using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Probe.Contracts;

namespace Probe.Host;

public sealed class FixtureAuthority(Entitlement initial) : IProbePolicy
{
    Entitlement value=initial;
    public bool Admin {get;private set;}
    bool unavailable;
    public long Version {get;private set;}=1;
    public event Action? Changed;
    public Entitlement Current => unavailable ? throw new InvalidOperationException("Fixture authority unavailable")
        : value with {MenuPermission=value.MenuPermission || Admin};
    public void Set(string mode)
    {
        switch(mode)
        {
            case "allow": value=new(true,"COMPA","MAIN",true,true,true);Admin=false;unavailable=false;break;
            case "revoke": value=value with {TrustedPackage=false};break;
            case "binding": value=value with {ActiveBinding=false};break;
            case "branch": value=value with {BranchDenied=true};break;
            case "menu": value=value with {MenuPermission=false};break;
            case "admin": Admin=true;break;
            case "outage": unavailable=true;break;
            default: throw new InvalidOperationException("Unknown fixture preset");
        }
        Version++;Changed?.Invoke();
    }
}
public sealed class FixtureAudit
{
    public int Attempts;
    public int Reads;
    public event Action? Changed;
    public void RecordAttempt(){Interlocked.Increment(ref Attempts);Changed?.Invoke();}
    public void RecordRead(){Interlocked.Increment(ref Reads);Changed?.Invoke();}
}
public sealed class FixtureBusiness(IProbePolicy policy,ReadCounter counter,FixtureAudit audit) : IProbeBusinessData
{
    public string Read(string company,string key)
    {
        audit.RecordAttempt();
        if(!policy.Current.Allows(company))throw new InvalidOperationException("Denied before business read");
        Interlocked.Increment(ref counter.Reads);audit.RecordRead();
        return "Fixture data "+key;
    }
}
public sealed class FixturePageCache : IProbePageCache,IDisposable
{
    readonly PersistentComponentState state;
    readonly Dictionary<string,string> values=[];
    readonly PersistingComponentStateSubscription subscription;
    public FixturePageCache(PersistentComponentState state)
    {
        this.state=state;
        subscription=state.RegisterOnPersisting(Persist,RenderMode.InteractiveServer);
    }
    public bool TryTake(string key,out string? data)=>state.TryTakeFromJson("gate0:"+key,out data);
    public void Record(string key,string data)=>values[key]=data;
    Task Persist(){foreach(var pair in values)state.PersistAsJson("gate0:"+pair.Key,pair.Value);return Task.CompletedTask;}
    public void Dispose()=>subscription.Dispose();
}
// One-phase HtmlRenderer tests deliberately use no prerender transfer.
public sealed class EmptyFixtureCache : IProbePageCache
{
    public bool TryTake(string key,out string? data){data=null;return false;}
    public void Record(string key,string data){}
}
