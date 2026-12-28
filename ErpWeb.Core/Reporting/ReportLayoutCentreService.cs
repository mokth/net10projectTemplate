using System.Security.Claims;
using System.Security.Cryptography;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Services;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace ErpWeb.Core.Reporting;

public sealed record ReportLayoutVersionSummary(Guid LayoutId, Guid VersionId, int Number, string Name, string Scope,
    string State, string SourceKind, string SourceKey, int OwnerUid, DateTime ModifiedUtc, byte[] RowVersion, byte[] LayoutHash)
{
    public string StateLabel => State switch { "D"=>"Draft", "P"=>"Published", "R"=>"Retired", "X"=>"Discarded", _=>"Unknown" };
    public string ScopeLabel => Scope=="C:"?"Company":Scope.StartsWith("B:",StringComparison.Ordinal)?"Branch "+Scope[2..]:"Unknown";
}
public sealed record ReportLayoutCentreResult(IReadOnlyList<ReportOptionDto> OriginalTemplates, IReadOnlyList<ReportLayoutVersionSummary> Versions,
    bool CanManage, bool CanPublish, bool CanRetire, bool CanCompany, int ActorUid, bool NativeDesignerAvailable, bool CanAssign = false, ReportDefaultSelection? BranchDefault = null, ReportDefaultSelection? CompanyDefault = null);
public sealed record ReportDefaultSelection(long EventId, Guid? VersionId);
public sealed record ReportLayoutPreview(Guid Receipt, byte[] PdfBytes, int PageCount);
public sealed record ReportPublishedLayout(ReportLayoutVersionSummary Version, ReportLayoutDocument Layout);

/// <summary>Scoped authority/preview facade. The internal store never accepts a client-supplied actor.</summary>
public sealed class ReportLayoutCentreService(IDbContextFactory<AppDbContext> factory, IConfiguration configuration,
    IReportAuthorizationService authorization, IAccessRightService rights, IReportCatalogService catalog, IReportLayoutRenderer renderer,
    ICurrentUserService currentUser, NativeReportDesignerBridge nativeDesigner, IDynamicReportService dynamicReports)
{
    private readonly ReportLayoutStore _store=new(factory,configuration);
    private readonly Dictionary<Guid,Receipt> _receipts=[];
    private readonly object _receiptGate=new();
    private Guid? _nativeCircuitLease;
    private sealed record Receipt(ReportAuthorizedActor Actor,string Module,string DocType,ReportLayoutVersionSummary Version,
        ReportLayoutPayload Payload,DateTimeOffset Expires);

    public async Task<ReportLayoutCentreResult> LoadAsync(ClaimsPrincipal principal,string module,string docType,CancellationToken ct=default)
    {
        var actor=await AuthorizeCentre(principal,module,docType,PermissionCodes.ReportView,ct);
        var company=await Can(PermissionCodes.ReportCompany,ct);
        var manage=ReportLayoutPolicy.DesignerRequested(configuration)&&await Can(PermissionCodes.ReportManage,ct);
        var publish=manage&&await Can(PermissionCodes.ReportPublish,ct);
        var retire=ReportLayoutPolicy.DesignerRequested(configuration)&&await Can(PermissionCodes.ReportRetire,ct);
        IReadOnlyList<ReportOptionDto> sources=ReportLayoutCodec.IsDynamicDocType(docType)?
            [new ReportOptionDto{ReportName="Generated",DisplayName="Approved SQL view fields",Module=module,DocType=docType}]:
            ReportLayoutCodec.HasProtectedStarter(module,docType)?
            [new ReportOptionDto{ReportName="ProtectedStarter",DisplayName="Protected starter report",Module=module,DocType=docType}]:
            await catalog.GetAvailableReportsAsync(module,docType,actor.CompanyCode,ct);
        await using var db=await factory.CreateDbContextAsync(ct);
        var branch="B:"+actor.BranchCode;
        var rows=await Query(db,actor.CompanyCode,module,docType).Where(x=>x.F.ScopeKey==branch||(company&&x.F.ScopeKey=="C:"))
            .Where(x=>x.V.State!="D"||x.V.OwnerUid==actor.UserUid).OrderBy(x=>x.F.Name).ThenByDescending(x=>x.V.VersionNo)
            .Take(1000).Select(x=>new ReportLayoutVersionSummary(x.F.LayoutId,x.V.VersionId,x.V.VersionNo,x.F.Name,x.F.ScopeKey,x.V.State,
                x.V.SourceKind,x.V.SourceKey,x.V.OwnerUid,x.V.ModifiedUtc,x.V.RowVersion,x.V.LayoutHash)).ToListAsync(ct);
        var defaults=await ReadDefaults(db,actor,module,docType,ct);
        var assign=manage&&configuration.GetValue<bool>("Features:ReportDefaults")&&await Can(PermissionCodes.ReportAssign,ct);
        return new(sources,rows,manage,publish,retire,company,actor.UserUid,manage&&nativeDesigner.Enabled,assign,
            defaults.Branch,company?defaults.Company:null);
    }

    public async Task<ReportDesignerLaunch> OpenNativeAsync(ClaimsPrincipal principal,string module,string docType,Guid id,bool companyScope,CancellationToken ct=default)
    {
        var actor=await AuthorizeMutation(principal,module,docType,PermissionCodes.ReportManage,companyScope,ct);
        var row=await LoadExact(actor,module,docType,id,companyScope,ct);
        if(row.V.State!="D"||row.V.OwnerUid!=actor.UserUid) throw Denied();
        var launch=await nativeDesigner.OpenAsync(actor,Summary(row),await Decode(principal,row,module,docType,ct),module,docType,companyScope,ct);
        try
        {
            if(await AuthorizeMutation(principal,module,docType,PermissionCodes.ReportManage,companyScope,ct)!=actor) throw Denied();
            var current=await LoadExact(actor,module,docType,id,companyScope,ct);
            if(!current.V.RowVersion.SequenceEqual(row.V.RowVersion)||!current.V.LayoutHash.SequenceEqual(row.V.LayoutHash)) throw Denied();
            _nativeCircuitLease=launch.LeaseId;
            return launch;
        }
        catch { nativeDesigner.Close(launch.LeaseId,actor); throw; }
    }

    // DevExpress storage callbacks run in the ERP HTTP request scope. Repeat
    // the same live authorization and exact draft/rowversion checks as the UI.
    private async Task<(ReportAuthorizedActor Actor,ReportLayoutVersionSummary Version)> NativeStorageAccess(ClaimsPrincipal principal,Guid leaseId,CancellationToken ct)
    {
        var target=nativeDesigner.Context(leaseId,principal);
        var actor=await AuthorizeMutation(principal,target.Module,target.DocType,PermissionCodes.ReportManage,target.CompanyScope,ct);
        var row=await LoadExact(actor,target.Module,target.DocType,target.Version,target.CompanyScope,ct);
        if(row.V.State!="D"||row.V.OwnerUid!=actor.UserUid) throw Denied();
        return (actor,Summary(row));
    }

    public async Task<byte[]> ReadNativeStorageAsync(ClaimsPrincipal principal,Guid leaseId,CancellationToken ct=default)
    {
        var access=await NativeStorageAccess(principal,leaseId,ct);
        return nativeDesigner.Read(leaseId,access.Actor,access.Version);
    }

    public async Task StageNativeStorageAsync(ClaimsPrincipal principal,Guid leaseId,byte[] candidate,CancellationToken ct=default)
    {
        var access=await NativeStorageAccess(principal,leaseId,ct);
        nativeDesigner.Stage(leaseId,access.Actor,access.Version,candidate);
    }

    public async Task ValidateNativeStorageAsync(ClaimsPrincipal principal,Guid leaseId,byte[] candidate,CancellationToken ct=default)
    {
        var access=await NativeStorageAccess(principal,leaseId,ct);
        nativeDesigner.Validate(leaseId,access.Actor,access.Version,candidate);
    }

    public async Task<string?> ActiveNativeStorageAsync(ClaimsPrincipal principal,CancellationToken ct=default)
    {
        if(nativeDesigner.ActiveSession(principal) is not { } id) return null;
        var access=await NativeStorageAccess(principal,id,ct);
        _=nativeDesigner.Read(id,access.Actor,access.Version);
        return NativeReportDesignerBridge.ReportName(id);
    }

    public Task CloseNativeAsync(ClaimsPrincipal principal,Guid leaseId,CancellationToken ct=default)
    {
        if(_nativeCircuitLease==leaseId)
        {
            nativeDesigner.Close(leaseId,principal);
            _nativeCircuitLease=null;
        }
        return Task.CompletedTask;
    }

    public async Task<ReportLayoutPreview> ReviewNativeAsync(ClaimsPrincipal principal,string module,string docType,Guid id,
        bool companyScope,Guid leaseId,CancellationToken ct=default)
    {
        if (_nativeCircuitLease != leaseId) throw Denied();
        var actor=await AuthorizeMutation(principal,module,docType,PermissionCodes.ReportManage,companyScope,ct);
        var row=await LoadExact(actor,module,docType,id,companyScope,ct);
        if(row.V.State!="D"||row.V.OwnerUid!=actor.UserUid) throw Denied();
        var candidate=nativeDesigner.Take(actor,Summary(row),leaseId);
        _nativeCircuitLease=null;
        return await ConfirmPreview(principal,actor,module,docType,row,candidate,ct);
    }

    public async Task<Guid> CloneOriginalAsync(ClaimsPrincipal principal,string module,string docType,string reportName,bool companyTemplate,
        string newName,bool companyScope,Guid operation,CancellationToken ct=default)
    {
        var actor=await AuthorizeMutation(principal,module,docType,PermissionCodes.ReportManage,companyScope,ct);
        if(ReportLayoutCodec.IsDynamicDocType(docType))
        {
            if(reportName!="Generated"||companyTemplate) throw Denied();
            var profile=await LiveDynamic(principal,module,docType,ct);
            if(profile.Actor!=actor) throw Denied();
            var dynamicLayout=ReportLayoutCodec.CreateDynamic(module,docType,profile.Contract);
            var dynamicPayload=Payload(dynamicLayout,dynamicLayout.Target);
            var seed=new ReportLayoutFileSeed("Dynamic",docType[2..],Convert.FromHexString(profile.Contract.SourceStamp),dynamicPayload);
            var copy=await _store.CopyAsync(new(actor,companyScope),new(module,docType),new(operation,Guid.NewGuid(),null,newName,seed,null,null),ct);
            return copy.VersionId;
        }
        if(ReportLayoutCodec.HasProtectedStarter(module,docType))
        {
            if(companyTemplate||reportName!="ProtectedStarter") throw Denied();
            var starterBytes=ReportLayoutCodec.ProtectedStarterBytes(module,docType);
            var starterLayout=ReportLayoutCodec.ImportTrusted(ReportLayoutCodec.Target(module,docType),starterBytes);
            var starter=new ReportLayoutFileSeed("Standard","ProtectedStarter",SHA256.HashData(starterBytes),Payload(starterLayout,starterLayout.Target));
            var copy=await _store.CopyAsync(new(actor,companyScope),new(module,docType),new(operation,Guid.NewGuid(),null,newName,starter,null,null),ct);
            return copy.VersionId;
        }
        var template=await catalog.ResolveTemplateAsync(module,docType,actor.CompanyCode,reportName,companyTemplate,ct)
            ??throw new InvalidDataException("Original report is no longer available.");
        byte[] bytes;
        await using(var input=new FileStream(template.FilePath,FileMode.Open,FileAccess.Read,FileShare.Read,4096,true))
        {
            if(input.Length is <1 or >ReportLayoutCodec.MaxBytes) throw new InvalidDataException("Original report exceeds the supported file size.");
            bytes=new byte[(int)input.Length]; await input.ReadExactlyAsync(bytes,ct);
            if(input.ReadByte()!=-1) throw new InvalidDataException("Original report changed while it was read.");
        }
        var target=ReportLayoutCodec.Target(module,docType);
        var layout=ReportLayoutCodec.ImportTrusted(target,bytes);
        var payload=Payload(layout,target);
        var source=new ReportLayoutFileSeed(companyTemplate?"Company":"Standard",template.ReportName,SHA256.HashData(bytes),payload);
        var result=await _store.CopyAsync(new(actor,companyScope),new(module,docType),new(operation,Guid.NewGuid(),null,newName,source,null,null),ct);
        return result.VersionId;
    }

    public async Task<Guid> CloneVersionAsync(ClaimsPrincipal principal,string module,string docType,ReportLayoutVersionSummary row,
        bool restore,Guid operation,CancellationToken ct=default)
    {
        var company=row.Scope=="C:";
        var actor=await AuthorizeMutation(principal,module,docType,PermissionCodes.ReportManage,company,ct);
        // Re-read and validate the locally stored contract before cloning. User
        // layouts are never resolved into a path or vendor object.
        var source=await LoadExact(actor,module,docType,row.VersionId,company,ct);
        _=await Decode(principal,source,module,docType,ct);
        var result=await _store.CopyAsync(new(actor,company),new(module,docType),new(operation,Guid.NewGuid(),row.LayoutId,null,null,
            new(row.VersionId,row.RowVersion,row.LayoutHash,restore),null),ct);
        return result.VersionId;
    }

    public async Task<ReportLayoutPreview> PreviewAsync(ClaimsPrincipal principal,string module,string docType,Guid versionId,bool companyScope,CancellationToken ct=default)
    {
        var actor=await AuthorizeCentre(principal,module,docType,PermissionCodes.ReportView,ct);
        if(companyScope&&!await Can(PermissionCodes.ReportCompany,ct)) throw Denied();
        var row=await LoadExact(actor,module,docType,versionId,companyScope,ct);
        if(row.V.State=="X" || (row.V.State=="D"&&row.V.OwnerUid!=actor.UserUid)) throw Denied();
        var layout=await Decode(principal,row,module,docType,ct);
        return await ConfirmPreview(principal,actor,module,docType,row,layout,ct);
    }

    // The built-in visual editor handles typed layout values only. No report
    // XML, executable expressions, real document data or connection information.
    public async Task<ReportLayoutDocument> EditDraftAsync(ClaimsPrincipal principal,string module,string docType,
        ReportLayoutVersionSummary expected,CancellationToken ct=default)
    {
        var company=expected.Scope=="C:";
        var actor=await AuthorizeMutation(principal,module,docType,PermissionCodes.ReportManage,company,ct);
        var row=await LoadExact(actor,module,docType,expected.VersionId,company,ct);
        RequireEditableVersion(actor,row,expected);
        return await Decode(principal,row,module,docType,ct);
    }

    public async Task<ReportLayoutPreview> PreviewEditorAsync(ClaimsPrincipal principal,string module,string docType,
        ReportLayoutVersionSummary expected,ReportLayoutDocument candidate,CancellationToken ct=default)
    {
        var company=expected.Scope=="C:";
        var actor=await AuthorizeMutation(principal,module,docType,PermissionCodes.ReportManage,company,ct);
        var row=await LoadExact(actor,module,docType,expected.VersionId,company,ct);
        RequireEditableVersion(actor,row,expected);
        var current=await Decode(principal,row,module,docType,ct);
        var validated=ReportLayoutCodec.Validate(candidate,current.Target);
        if(!ReportLayoutCodec.ContractHash(validated).SequenceEqual(ReportLayoutCodec.ContractHash(current)))
            throw new InvalidDataException("The report field contract has changed. Reopen the draft.");
        return await ConfirmPreview(principal,actor,module,docType,row,validated,ct);
    }

    private static void RequireEditableVersion(ReportAuthorizedActor actor,Row row,ReportLayoutVersionSummary expected)
    {
        if(row.V.State!="D"||row.V.OwnerUid!=actor.UserUid||row.F.LayoutId!=expected.LayoutId||row.F.ScopeKey!=expected.Scope)
            throw Denied();
        if(!row.V.RowVersion.SequenceEqual(expected.RowVersion)||!row.V.LayoutHash.SequenceEqual(expected.LayoutHash))
            throw new InvalidDataException("The draft changed. Refresh the Report Centre and reopen it.");
    }
    private async Task<ReportLayoutPreview> ConfirmPreview(ClaimsPrincipal principal,ReportAuthorizedActor actor,string module,string docType,Row row,
        ReportLayoutDocument profile,CancellationToken ct)
    {
        await VerifyLiveContract(principal,module,docType,profile,ct);
        var payload=Payload(profile,profile.Target);
        using var sample=ReportLayoutCodec.CreateSample(profile);
        var output=await renderer.RenderLayoutPdfAsync(profile,sample,ReportLayoutRenderMark.Sample,ct);
        var liveActor=await AuthorizeCentre(principal,module,docType,PermissionCodes.ReportView,ct);
        if(liveActor!=actor || (row.F.ScopeKey=="C:"&&!await Can(PermissionCodes.ReportCompany,ct))) throw Denied();
        var current=await LoadExact(actor,module,docType,row.V.VersionId,row.F.ScopeKey=="C:",ct);
        if(!current.V.RowVersion.SequenceEqual(row.V.RowVersion)||!current.V.LayoutHash.SequenceEqual(row.V.LayoutHash)) throw new InvalidOperationException("Version changed during preview. Refresh and preview again.");
        var id=Guid.NewGuid();
        lock(_receiptGate)
        {
            foreach(var old in _receipts.Where(x=>x.Value.Expires<=DateTimeOffset.UtcNow).Select(x=>x.Key).ToArray()) _receipts.Remove(old);
            while(_receipts.Count>=4) _receipts.Remove(_receipts.OrderBy(x=>x.Value.Expires).First().Key);
            _receipts[id]=new(actor,module,docType,Summary(row),payload,DateTimeOffset.UtcNow.AddMinutes(5));
        }
        return new(id,output.PdfBytes,output.PageCount);
    }

    public async Task<Guid> SaveConfirmedAsync(ClaimsPrincipal principal,Guid receiptId,bool publish,Guid operation,CancellationToken ct=default)
    {
        Receipt receipt;
        lock(_receiptGate)
        {
            if(!_receipts.TryGetValue(receiptId,out receipt!)||receipt.Expires<=DateTimeOffset.UtcNow) throw new InvalidOperationException("Preview expired. Preview the draft again.");
        }
        var company=receipt.Version.Scope=="C:";
        var actor=await AuthorizeMutation(principal,receipt.Module,receipt.DocType,PermissionCodes.ReportManage,company,ct);
        if(actor!=receipt.Actor||receipt.Version.State!="D"||receipt.Version.OwnerUid!=actor.UserUid||
            (publish&&!await Can(PermissionCodes.ReportPublish,ct))) throw Denied();
        var receiptLayout=ReportLayoutCodec.Decode(receipt.Payload.Json,ReportLayoutCodec.Target(receipt.Module,receipt.DocType));
        await VerifyLiveContract(principal,receipt.Module,receipt.DocType,receiptLayout,ct);
        if(!receipt.Payload.ContractHash.SequenceEqual(ReportLayoutCodec.ContractHash(receiptLayout)))
            throw new InvalidOperationException("Field contract changed. Preview again.");
        var changed=!receipt.Version.LayoutHash.SequenceEqual(receipt.Payload.Hash);
        var action=publish?(changed?ReportLayoutMutationKind.SavePublish:ReportLayoutMutationKind.Publish):ReportLayoutMutationKind.Save;
        var confirmation=new ReportLayoutConfirmation(receipt.Version.VersionId,receipt.Version.RowVersion,receipt.Payload.Hash,receipt.Payload.ContractHash);
        var result=await _store.MutateAsync(new(actor,company),new(receipt.Module,receipt.DocType),
            new(operation,Guid.NewGuid(),receipt.Version.VersionId,receipt.Version.RowVersion,action,action==ReportLayoutMutationKind.Publish?null:receipt.Payload,confirmation),ct);
        lock(_receiptGate) _receipts.Remove(receiptId);
        return result.VersionId;
    }

    public async Task ChangeStateAsync(ClaimsPrincipal principal,string module,string docType,ReportLayoutVersionSummary version,bool retire,Guid operation,CancellationToken ct=default)
    {
        var company=version.Scope=="C:";
        var actor=await AuthorizeMutation(principal,module,docType,retire?PermissionCodes.ReportRetire:PermissionCodes.ReportManage,company,ct);
        await _store.MutateAsync(new(actor,company),new(module,docType),new(operation,Guid.NewGuid(),version.VersionId,version.RowVersion,
            retire?ReportLayoutMutationKind.Retire:ReportLayoutMutationKind.Discard,null,null),ct);
    }

    // Normal transaction clerks require their existing document PRINT/monetary
    // rights, not Centre management grants. Published options only, correct scope.
    public async Task<IReadOnlyList<ReportOptionDto>> PublishedOptionsAsync(ClaimsPrincipal principal,string module,string docType,CancellationToken ct=default)
    {
        if(!ReportLayoutPolicy.LayoutsEnabled(configuration)||!(ReportLayoutCodec.Supports(module,docType)||ReportLayoutCodec.SupportsDynamic(module,docType))) return [];
        ReportAuthorizedActor actor;
        try { actor=await AuthorizePrint(principal,module,docType,ct); }
        catch (UnauthorizedAccessException) { return []; }
        catch (InvalidDataException) { return []; }
        await using var db=await factory.CreateDbContextAsync(ct);
        var branch="B:"+actor.BranchCode;
        var contract=ReportLayoutCodec.IsDynamicDocType(docType)?ReportLayoutCodec.ContractHash(ReportLayoutCodec.CreateDynamic(module,docType,(await LiveDynamic(principal,module,docType,ct)).Contract)):ReportLayoutCodec.ContractHash(ReportLayoutCodec.Target(module,docType));
        var rows=await Query(db,actor.CompanyCode,module,docType).Where(x=>x.V.State=="P"&&(x.F.ScopeKey==branch||x.F.ScopeKey=="C:"))
            .OrderBy(x=>x.F.Name).ThenByDescending(x=>x.V.VersionNo).Take(1000)
            .Select(x=>new {x.F.Name,x.F.ScopeKey,x.V.VersionNo,x.V.VersionId,x.V.ContractHash}).ToListAsync(ct);
        var eligible=rows.Where(x=>x.ContractHash.SequenceEqual(contract)).ToArray();
        var defaults=await ReadDefaults(db,actor,module,docType,ct);
        var selected=eligible.FirstOrDefault(x=>x.VersionId==defaults.Branch?.VersionId&&x.ScopeKey==branch)
            ??eligible.FirstOrDefault(x=>x.VersionId==defaults.Company?.VersionId&&x.ScopeKey=="C:");
        return eligible.Select(x=>new ReportOptionDto{ReportName=x.Name, DisplayName=$"{x.Name} (v{x.VersionNo})"+(x.VersionId==selected?.VersionId?" - Default":""),
            IsDefault=x.VersionId==selected?.VersionId,
            Module=module, DocType=docType, IsCompanySpecific=true, CompanyCode=actor.CompanyCode, LayoutVersionId=x.VersionId, LayoutScopeLabel=x.ScopeKey=="C:"?"Company version":"Branch version"}).ToArray();
    }

    public async Task<ReportPublishedLayout> PublishedAsync(ClaimsPrincipal principal,string module,string docType,Guid id,CancellationToken ct=default)
    {
        if(!ReportLayoutPolicy.LayoutsEnabled(configuration)) throw Denied();
        var actor=await AuthorizePrint(principal,module,docType,ct);
        await using var db=await factory.CreateDbContextAsync(ct);
        var branch="B:"+actor.BranchCode;
        var row=await Query(db,actor.CompanyCode,module,docType).SingleOrDefaultAsync(x=>x.V.VersionId==id&&x.V.State=="P"&&(x.F.ScopeKey==branch||x.F.ScopeKey=="C:"),ct)
            ??throw new InvalidDataException("Published report version is no longer available.");
        return new(Summary(row),await Decode(principal,row,module,docType,ct));
    }

    public async Task AssignDefaultAsync(ClaimsPrincipal principal,string module,string docType,bool companyScope,
        ReportLayoutVersionSummary? version,long? previousEvent,Guid operation,CancellationToken ct=default)
    {
        var actor=await AuthorizeMutation(principal,module,docType,PermissionCodes.ReportAssign,companyScope,ct);
        if(!await Can(PermissionCodes.ReportManage,ct) || !configuration.GetValue<bool>("Features:ReportDefaults")) throw Denied();
        if(version is not null)
        {
            var row=await LoadExact(actor,module,docType,version.VersionId,companyScope,ct);
            if(row.V.State!="P") throw Denied();
            _=await Decode(principal,row,module,docType,ct);
        }
        await _store.AssignDefaultAsync(new(actor,companyScope),new(module,docType),version?.VersionId,version?.RowVersion,previousEvent,operation,ct);
    }

    private async Task<(ReportDefaultSelection? Branch,ReportDefaultSelection? Company)> ReadDefaults(
        AppDbContext db,ReportAuthorizedActor actor,string module,string target,CancellationToken ct)
    {
        if(!configuration.GetValue<bool>("Features:ReportDefaults")) return (null,null);
        var branch="B:"+actor.BranchCode;
        var kind=ReportLayoutCodec.IsDynamicDocType(target)?"D":"T"; var key=kind=="D"?target[2..]:target;
        var query=db.Set<AdReportLayoutDefaultEvent>().AsNoTracking().Where(x=>x.CompanyCode==actor.CompanyCode&&x.Kind==kind&&x.Module==module&&x.TargetKey==key);
        var b=await query.Where(x=>x.ScopeKey==branch).OrderByDescending(x=>x.EventId).Select(x=>new ReportDefaultSelection(x.EventId,x.VersionId)).FirstOrDefaultAsync(ct);
        var c=await query.Where(x=>x.ScopeKey=="C:").OrderByDescending(x=>x.EventId).Select(x=>new ReportDefaultSelection(x.EventId,x.VersionId)).FirstOrDefaultAsync(ct);
        return (b,c);
    }
    private static ReportLayoutPayload Payload(ReportLayoutDocument profile,string target)=>new(1,ReportLayoutCodec.Encode(profile,target),ReportLayoutCodec.ContractHash(profile),
        profile.Dynamic is null?null:Convert.FromHexString(profile.Dynamic.SourceStamp),profile.Dynamic is null?null:Convert.FromHexString(profile.Dynamic.PolicyHash));
    private async Task<ReportLayoutDocument> Decode(ClaimsPrincipal principal,Row row,string module,string docType,CancellationToken ct)
    {
        var target=ReportLayoutCodec.Target(module,docType);
        var payload=new ReportLayoutPayload(row.V.FormatVersion,row.V.LayoutJson,row.V.ContractHash,row.V.DynamicSourceStamp,row.V.PolicyHash).CheckedCopy();
        if(!payload.Hash.SequenceEqual(row.V.LayoutHash))
            throw new InvalidDataException("Layout contract or immutable content hash is not compatible.");
        var decoded=ReportLayoutCodec.Decode(payload.Json,target);
        await VerifyLiveContract(principal,module,docType,decoded,ct);
        var current=Payload(decoded,target);
        if(!payload.ContractHash.SequenceEqual(current.ContractHash) || !SameBytes(payload.DynamicSourceStamp,current.DynamicSourceStamp) || !SameBytes(payload.PolicyHash,current.PolicyHash)) throw new InvalidDataException("Layout contract changed.");
        if(ReportLayoutCodec.Encode(decoded,target)!=payload.Json) throw new InvalidDataException("Stored layout is not canonical.");
        return decoded;
    }
    private async Task<Row> LoadExact(ReportAuthorizedActor actor,string module,string docType,Guid version,bool company,CancellationToken ct)
    {
        await using var db=await factory.CreateDbContextAsync(ct);
        var scope=company?"C:":"B:"+actor.BranchCode;
        return await Query(db,actor.CompanyCode,module,docType).SingleOrDefaultAsync(x=>x.V.VersionId==version&&x.F.ScopeKey==scope,ct)
            ??throw new InvalidDataException("Report version not found in the current scope.");
    }
    private sealed class Row
    {
        public required AdReportLayout F { get; init; }
        public required AdReportLayoutVersion V { get; init; }
    }
    private static IQueryable<Row> Query(AppDbContext db,string company,string module,string target)
    {
        var kind=ReportLayoutCodec.IsDynamicDocType(target)?"D":"T"; var key=kind=="D"?target[2..]:target;
        return
        from f in db.Set<AdReportLayout>().AsNoTracking() join v in db.Set<AdReportLayoutVersion>().AsNoTracking()
            on new {f.CompanyCode,f.LayoutId} equals new {v.CompanyCode,v.LayoutId}
        where f.CompanyCode==company&&f.Kind==kind&&f.Module==module&&f.TargetKey==key select new Row { F=f, V=v };
    }
    private static ReportLayoutVersionSummary Summary(Row x)=>new(x.F.LayoutId,x.V.VersionId,x.V.VersionNo,x.F.Name,x.F.ScopeKey,x.V.State,x.V.SourceKind,x.V.SourceKey,x.V.OwnerUid,x.V.ModifiedUtc,x.V.RowVersion,x.V.LayoutHash);
    private async Task<ReportAuthorizedActor> AuthorizePrint(ClaimsPrincipal principal,string module,string docType,CancellationToken ct)
    {
        if(ReportLayoutCodec.IsDynamicDocType(docType)) return (await LiveDynamic(principal,module,docType,ct)).Actor;
        if(!ReportLayoutCodec.Supports(module,docType)||!ReportRegistry.TryResolve(module,docType,out var desc)) throw Denied();
        var result=await authorization.AuthorizePrintAsync(principal,desc,ct);
        if (!result.Succeeded || result.Actor is null || !await rights.CanAsync(desc.MenuCode,PermissionCodes.Export,ct)) throw Denied();
        // Monetary fields present in other shipped transaction templates must
        // not inherit the weaker legacy print permission for that document.
        var fieldNames=ReportLayoutCodec.Fields(ReportLayoutCodec.Target(desc.Module,desc.DocType)).Keys;
        var monetary=fieldNames.Any(f=>f.Contains("Price",StringComparison.OrdinalIgnoreCase)||f.Contains("Amount",StringComparison.OrdinalIgnoreCase)||
            f.Contains("Amnt",StringComparison.OrdinalIgnoreCase)||f.Contains("Tax",StringComparison.OrdinalIgnoreCase)||f.Contains("Cost",StringComparison.OrdinalIgnoreCase));
        if (desc.RequiredMonetaryPermission==PermissionCodes.ViewPrice || (monetary&&desc.Module==ReportModules.Sales))
        {
            if(!currentUser.CanViewPrice||!await rights.CanAsync(desc.MenuCode,PermissionCodes.ViewPrice,ct)) throw Denied();
        }
        if (desc.RequiredMonetaryPermission==PermissionCodes.ViewCost || (monetary&&desc.Module!=ReportModules.Sales))
            if(!await rights.CanAsync(desc.MenuCode,PermissionCodes.ViewCost,ct)) throw Denied();
        return result.Succeeded&&result.Actor is not null?result.Actor:throw Denied();
    }
    private async Task<ReportAuthorizedActor> AuthorizeCentre(ClaimsPrincipal principal,string module,string docType,string permission,CancellationToken ct)
    {
        if(!ReportLayoutPolicy.LayoutsEnabled(configuration)) throw Denied();
        var actor=await AuthorizePrint(principal,module,docType,ct);
        if(!await rights.CanAccessAsync(MenuCodes.ReportCentre,ct)||!await Can(PermissionCodes.ReportView,ct)||!await Can(permission,ct)) throw Denied();
        return actor;
    }
    private async Task<ReportAuthorizedActor> AuthorizeMutation(ClaimsPrincipal principal,string module,string docType,string permission,bool company,CancellationToken ct)
    {
        if(!ReportLayoutPolicy.DesignerRequested(configuration)) throw Denied();
        var actor=await AuthorizeCentre(principal,module,docType,permission,ct);
        if(company&&!await Can(PermissionCodes.ReportCompany,ct)) throw Denied();
        return actor;
    }
    public async Task<IReadOnlyList<DynamicReportSummaryDto>> DynamicTargetsAsync(ClaimsPrincipal principal,CancellationToken ct=default)
    {
        if(!ReportLayoutPolicy.LayoutsEnabled(configuration)||!await rights.CanAccessAsync(MenuCodes.ReportCentre,ct)||!await Can(PermissionCodes.ReportView,ct)) return [];
        var rows=new List<DynamicReportSummaryDto>();
        foreach(var module in DynamicReportModules.All)
        {
            var result=await dynamicReports.ListAsync(module.Module,principal,ct);
            if(result.Succeeded&&result.Data is not null) rows.AddRange(result.Data);
        }
        return rows;
    }
    private async Task<(ReportAuthorizedActor Actor,ReportDynamicContract Contract)> LiveDynamic(ClaimsPrincipal principal,string module,string docType,CancellationToken ct)
    {
        if(!ReportLayoutCodec.SupportsDynamic(module,docType)||!DynamicReportModules.TryResolve(module,out var m)||
           !await rights.CanAsync(m.ReaderMenuCode,PermissionCodes.Export,ct)) throw Denied();
        return await dynamicReports.GetLayoutContractAsync(module,docType[2..],principal,ct)??throw new InvalidDataException("Dynamic report or approved field catalogue is unavailable.");
    }
    private async Task VerifyLiveContract(ClaimsPrincipal principal,string module,string docType,ReportLayoutDocument profile,CancellationToken ct)
    {
        if(!ReportLayoutCodec.IsDynamicDocType(docType)) return;
        var current=ReportLayoutCodec.CreateDynamic(module,docType,(await LiveDynamic(principal,module,docType,ct)).Contract);
        if(!ReportLayoutCodec.ContractHash(current).SequenceEqual(ReportLayoutCodec.ContractHash(profile))) throw new InvalidDataException("Dynamic source or policy changed; create a new layout.");
    }
    private static bool SameBytes(byte[]? a,byte[]? b)=>a is null?b is null:b is not null&&a.SequenceEqual(b);
    private Task<bool> Can(string permission,CancellationToken ct)=>rights.CanAsync(MenuCodes.ReportCentre,permission,ct);
    private static UnauthorizedAccessException Denied()=>new("Report layout access is unavailable or not authorized.");
}
