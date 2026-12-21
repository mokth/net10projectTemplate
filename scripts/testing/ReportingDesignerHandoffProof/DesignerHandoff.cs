using System.Security.Cryptography;
using ErpWeb.Core.Reporting;

namespace ReportingDesignerHandoffProof;

// Disconnected synthetic protocol candidate. These values are produced by
// trusted server-side authority and worker transport, NOT deserialized from a
// browser or worker request as proof of identity. No production endpoint/DI.
// LoginBranch is separate from selected scope: a company-wide draft still
// belongs to a particular live authenticated branch/circuit context.
internal sealed record LiveLogin(ReportActor Actor, Guid AuthenticationSession, ReportScope LoginBranch);
internal sealed record DraftSelection(string Report, Guid TemplateId, string RowVersion, string Hash);
internal sealed record DraftSnapshot(ReportScope Owner, string Report, Guid TemplateId,
    string RowVersion, string Hash, byte[] Bytes);
internal sealed record DraftBinding(LiveLogin Login, DraftSelection Selection);
internal sealed record WorkerTicket(Guid LeaseId, Guid WorkerInstance, string Secret)
{
    public override string ToString()=>"WorkerTicket [redacted]";
}
// No user/company/branch/template ID, rowversion, credentials or document data
// are exposed to the worker through this launch message.
internal sealed record WorkerLaunch(WorkerTicket Ticket, string Report, byte[] LayoutBytes, DateTimeOffset ExpiresUtc);
internal sealed record QuarantineReceipt(Guid LeaseId, Guid CandidateId, string Hash, int ByteCount, int BandCount, int LabelCount);

// The real adapter must use ReportingManagementAuthority on every read/write,
// ReadManagementAsync for exact active draft, and SaveDraftAsync for transactional
// scoped CAS/audit. This proof only implements a synthetic in-memory adapter.
internal interface ITrustedDraftGateway
{
    DraftSnapshot ReadAuthorized(LiveLogin login, string report, Guid templateId);
    string SaveAuthorizedDraft(DraftBinding binding, byte[] bytes);
}

internal sealed class DesignerHandoff(ITrustedDraftGateway gateway, TimeProvider clock)
{
    internal const int MaxActiveLeases = 8;
    internal static readonly TimeSpan LeaseLifetime = TimeSpan.FromMinutes(2);
    private sealed class Lease(DraftBinding binding, WorkerTicket ticket, DateTimeOffset expires, long openedTimestamp)
    {
        internal DraftBinding Binding { get; } = binding;
        internal WorkerTicket Ticket { get; } = ticket;
        internal DateTimeOffset Expires { get; } = expires;
        internal long OpenedTimestamp { get; } = openedTimestamp;
        internal Candidate? Staged { get; set; }
    }
    private sealed record Candidate(Guid Id, string Hash, byte[] Bytes, int BandCount, int LabelCount);
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Lease> _leases = new();

    private static ReportRejectedException Denied() => new("Designer handoff unavailable");
    internal static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static bool Hex(string? value, int length) => value is not null && value.Length == length &&
        value.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');
    private static bool EqualHash(string? left, string? right) => Hex(left, 64) && Hex(right, 64) &&
        CryptographicOperations.FixedTimeEquals(Convert.FromHexString(left!), Convert.FromHexString(right!));

    private bool IsExpired(Lease lease)=>clock.GetUtcNow()>=lease.Expires || clock.GetElapsedTime(lease.OpenedTimestamp)>=LeaseLifetime;
    private void Sweep()
    {
        foreach(var id in _leases.Where(x=>IsExpired(x.Value)).Select(x=>x.Key).ToArray()) Remove(id);
    }
    private void Remove(Guid id)
    {
        if(_leases.Remove(id,out var lease) && lease.Staged is { } staged)
            CryptographicOperations.ZeroMemory(staged.Bytes);
    }
    private Lease Lookup(Guid leaseId)
    {
        Sweep();
        if(!_leases.TryGetValue(leaseId,out var lease)) throw Denied();
        return lease;
    }
    private void StillLive(Lease lease)
    {
        if(IsExpired(lease)){Remove(lease.Ticket.LeaseId);throw Denied();}
    }
    private byte[] RequireExact(DraftBinding binding)
    {
        var expected=binding.Selection;
        var current=gateway.ReadAuthorized(binding.Login,expected.Report,expected.TemplateId);
        if(current.Owner!=binding.Login.Actor.Scope || current.Report!=expected.Report || current.TemplateId!=expected.TemplateId)
            throw Denied();
        if(current.RowVersion!=expected.RowVersion || !EqualHash(current.Hash,expected.Hash))
            throw new ReportConflictException();
        if(current.Bytes is null || current.Bytes.Length is <1 or >RegisteredRepxLayout.MaximumBytes) throw Denied();
        var copy=current.Bytes.ToArray();
        _=RegisteredRepxLayout.ParseApproved(expected.Report,copy,expected.Hash);
        return copy;
    }
    private void Recheck(Lease lease)
    {
        try
        {
            StillLive(lease);
            var bytes=RequireExact(lease.Binding);
            CryptographicOperations.ZeroMemory(bytes);
            StillLive(lease);
        }
        catch { Remove(lease.Ticket.LeaseId); throw; }
    }

    // Start is server-only, after current login authority and an exact selected
    // saved draft have been checked. One active worker per login in this pilot.
    internal WorkerLaunch Open(LiveLogin login, DraftSelection selection)
    {
        ArgumentNullException.ThrowIfNull(login);ArgumentNullException.ThrowIfNull(selection);
        ReportCodes.Validate(selection.Report);
        if(login.Actor is null || login.Actor.Uid<=0 || login.Actor.Scope is null || login.AuthenticationSession==Guid.Empty ||
            login.LoginBranch is null || login.LoginBranch.Kind!="B" || login.LoginBranch.Company!=login.Actor.Scope.Company ||
            login.Actor.Scope.Kind=="B" && login.LoginBranch!=login.Actor.Scope ||
            selection.TemplateId==Guid.Empty || !Hex(selection.RowVersion,16) || !Hex(selection.Hash,64)) throw Denied();
        lock(_gate)
        {
            Sweep();
            if(_leases.Count>=MaxActiveLeases || _leases.Values.Any(x=>x.Binding.Login.AuthenticationSession==login.AuthenticationSession))
                throw Denied();
            var binding=new DraftBinding(login,selection);
            var bytes=RequireExact(binding);
            var ticket=new WorkerTicket(Guid.NewGuid(), Guid.NewGuid(), Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
            var expires=clock.GetUtcNow()+LeaseLifetime;
            _leases.Add(ticket.LeaseId,new Lease(binding,ticket,expires,clock.GetTimestamp()));
            return new(ticket,selection.Report,bytes,expires);
        }
    }

    // The supplied ticket must come from the server-authenticated transport; a
    // claimed worker identifier in a client payload is never identity evidence.
    // Bytes remain inert XML. The digest is only transport integrity, never
    // permission or approval to use the layout in production.
    internal QuarantineReceipt Quarantine(WorkerTicket transport, byte[] bytes, string claimedHash)
    {
        ArgumentNullException.ThrowIfNull(transport);
        lock(_gate)
        {
            var lease=Lookup(transport.LeaseId);
            if(transport.WorkerInstance!=lease.Ticket.WorkerInstance || !EqualHash(transport.Secret,lease.Ticket.Secret)) throw Denied();
            if(lease.Staged is not null) throw Denied();
            Recheck(lease);
            byte[]? snapshot=null;
            try
            {
                if(bytes is null || bytes.Length is <1 or >RegisteredRepxLayout.MaximumBytes || !Hex(claimedHash,64)) throw Denied();
                snapshot=bytes.ToArray();
                var computed=Hash(snapshot);
                if(!EqualHash(computed,claimedHash)) throw Denied();
                var layout=RegisteredRepxLayout.ParseApproved(lease.Binding.Selection.Report,snapshot,computed);
                StillLive(lease);
                var staged=new Candidate(Guid.NewGuid(),computed,snapshot,layout.Bands.Length,layout.Bands.Sum(b=>b.Labels.Length));
                lease.Staged=staged;
                snapshot=null; // ownership transferred to quarantined storage, no write
                return new(transport.LeaseId,staged.Id,staged.Hash,staged.Bytes.Length,staged.BandCount,staged.LabelCount);
            }
            catch { if(snapshot is not null)CryptographicOperations.ZeroMemory(snapshot); Remove(transport.LeaseId);throw; }
        }
    }

    // Separate explicit trusted management-user confirmation; no worker-facing
    // save/publish/assign API. Consume BEFORE calling the existing CAS adapter,
    // including unknown outcomes; reload rather than retrying the same receipt.
    internal string ConfirmDraft(LiveLogin login, QuarantineReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(login);ArgumentNullException.ThrowIfNull(receipt);
        lock(_gate)
        {
            var lease=Lookup(receipt.LeaseId);
            if(lease.Binding.Login!=login || lease.Staged is not { } staged ||
                staged.Id!=receipt.CandidateId || !EqualHash(staged.Hash,receipt.Hash) ||
                staged.Bytes.Length!=receipt.ByteCount || staged.BandCount!=receipt.BandCount || staged.LabelCount!=receipt.LabelCount) throw Denied();
            Recheck(lease);
            var exact=staged.Bytes.ToArray();
            var binding=lease.Binding;
            Remove(receipt.LeaseId);
            try
            {
                // Adapter must live-recheck permission and exact scope before
                // actual store SaveDraftAsync, which enforces CAS/audit itself.
                return gateway.SaveAuthorizedDraft(binding,exact);
            }
            finally { CryptographicOperations.ZeroMemory(exact); }
        }
    }

    // Trusted server event (logout/security invalidation). This in-memory
    // prototype serializes events with synchronous operations; production
    // async DB/circuit/worker cancellation still needs independent proof.
    internal void RevokeLogin(Guid authSession)
    {
        lock(_gate)
            foreach(var id in _leases.Where(x=>x.Value.Binding.Login.AuthenticationSession==authSession).Select(x=>x.Key).ToArray())Remove(id);
    }
    internal void Close(LiveLogin login, Guid leaseId)
    {
        lock(_gate)
        {
            var lease=Lookup(leaseId);
            if(lease.Binding.Login!=login)throw Denied();
            Remove(leaseId);
        }
    }
    internal int ActiveCount { get { lock(_gate){Sweep();return _leases.Count;} } }
}
