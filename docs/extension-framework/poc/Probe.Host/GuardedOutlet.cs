using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Probe.Contracts;

namespace Probe.Host;

// Sealed host wrapper: pending/denied authority never instantiates a page child.
public sealed class GuardedOutlet : ComponentBase,IDisposable
{
    [Parameter,EditorRequired] public Microsoft.AspNetCore.Components.RouteData Route {get;set;}=default!;
    [Inject] public IProbePolicy Policy {get;set;}=default!;
    bool allowed,disposed;
    long generation;
    protected override void OnInitialized()=>Policy.Changed+=Changed;
    protected override Task OnParametersSetAsync()=>RefreshAsync();
    async Task RefreshAsync()
    {
        var ticket=++generation;
        allowed=false;
        if(disposed)return;
        StateHasChanged();
        var company=Route.PageType.Name switch {
            "CompanyA"=>"COMPA","RedirectProbe"=>"COMPA","CompanyB"=>"COMPB","CompanyC"=>"COMPC","Home"=>"STANDARD",_=>null};
        if(company=="STANDARD"){allowed=true;return;}
        if(company is null)return;
        try
        {
            var current=await Policy.ReadAsync();
            if(ticket==generation && !disposed)allowed=current.Allows(company);
        }
        catch(InvalidOperationException){if(ticket==generation)allowed=false;}
    }
    void Changed()=>_ = InvokeAsync(async()=>{await RefreshAsync();if(!disposed)StateHasChanged();});
    public void Dispose(){disposed=true;generation++;Policy.Changed-=Changed;}
    protected override void BuildRenderTree(RenderTreeBuilder b)
    {
        if(!allowed){b.AddContent(0,"Denied before data load");return;}
        b.OpenComponent(1,Route.PageType);
        b.AddMultipleAttributes(2,Route.RouteValues.Select(x=>new KeyValuePair<string,object>(x.Key,x.Value!)));
        b.CloseComponent();
    }
}
