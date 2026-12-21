using System.Security.Claims;
using DevExpress.XtraReports.UI;

namespace ReportingSpike;

// Synthetic data only. These types do not reference the ERP, EF, SQL, or its DTOs.
internal sealed record SpikeLine(string ItemCode, decimal Quantity, decimal UnitPrice, decimal NetAmount);
internal sealed record SpikeInvoice(string Number, string Customer, decimal Total, IReadOnlyList<SpikeLine> Lines);
internal sealed record SpikeIdentity(string Subject, string Company, string Branch, bool Print, bool Export, bool ForcePasswordChange,
    bool Access=true,bool ViewPrice=true,bool LiveCanViewPrice=true);

internal sealed class SpikeSessions(TimeProvider? time = null, int maxSessions = 100)
{
    private readonly TimeProvider _clock = time ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly Dictionary<string, (SpikeIdentity Identity, DateTimeOffset Expires)> _sessions = new();

    public static SpikeIdentity? FindIdentity(string? name) => name switch
    {
        "alice" => new("alice", "A", "01", true, true, false),
        "bob" => new("bob", "B", "01", true, true, false),
        "branch2" => new("branch2", "A", "02", true, true, false),
        "printonly" => new("printonly", "A", "01", true, false, false),
        "denied" => new("denied", "A", "01", false, false, false),
        "forced" => new("forced", "A", "01", true, true, true),
        "noaccess" => new("noaccess", "A", "01", true, true, false, Access:false),
        "noprice" => new("noprice", "A", "01", true, true, false, ViewPrice:false),
        "noflag" => new("noflag", "A", "01", true, true, false, LiveCanViewPrice:false),
        _ => null
    };

    public ClaimsPrincipal Create(SpikeIdentity identity)
    {
        var key = Guid.NewGuid().ToString("N");
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            foreach (var expired in _sessions.Where(x => x.Value.Expires <= now).Select(x => x.Key).ToArray())
                _sessions.Remove(expired);
            if (_sessions.Count >= maxSessions) throw new SpikeSessionLimitException();
            _sessions.Add(key, (identity, now.AddMinutes(15)));
        }
        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, identity.Subject),
            new Claim(ClaimTypes.Name, identity.Subject),
            new Claim("spike_session", key),
            new Claim("spike_company", identity.Company),
            new Claim("spike_branch", identity.Branch),
            new Claim("spike_print", identity.Print ? "1" : "0"),
            new Claim("spike_export", identity.Export ? "1" : "0"),
            new Claim("spike_forced", identity.ForcePasswordChange ? "1" : "0")
        };
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "SpikeCookie"));
    }

    public SpikeIdentity? Resolve(ClaimsPrincipal? user)
    {
        var key = user?.FindFirstValue("spike_session");
        if (user?.Identity?.IsAuthenticated != true || string.IsNullOrEmpty(key)) return null;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(key, out var session)) return null;
            if (session.Expires <= _clock.GetUtcNow())
            {
                _sessions.Remove(key);
                return null;
            }
            // Derive all rights/scope from this server-side session, not request parameters.
            return user.FindFirstValue(ClaimTypes.NameIdentifier) == session.Identity.Subject &&
                   user.FindFirstValue("spike_company") == session.Identity.Company &&
                   user.FindFirstValue("spike_branch") == session.Identity.Branch ? session.Identity : null;
        }
    }

    public bool CanRender(ClaimsPrincipal? user)
    {
        var identity = Resolve(user);
        // Owner-approved initial invoice policy, represented by synthetic flags only.
        return Allowed(identity);
    }

    private static bool Allowed(SpikeIdentity? identity)=>identity is { Access:true,Print:true,Export:true,ViewPrice:true,LiveCanViewPrice:true,ForcePasswordChange:false };

    // Simulated live role revocation while session is still valid. Not ERP role storage.
    internal void RevokePrintPermissionForProof(ClaimsPrincipal user)
    {
        var key=user.FindFirstValue("spike_session");
        if(key is not null)lock(_gate)
            if(_sessions.TryGetValue(key,out var entry))_sessions[key]=(entry.Identity with{Print=false},entry.Expires);
    }

    // Non-credential correlation marker: the browser can tell whether its
    // already-rendered document belongs to the currently authorized session.
    // The marker is never accepted as proof of identity or entitlement.
    public string? ViewStamp(ClaimsPrincipal? user) => CanRender(user)
        ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(user!.FindFirstValue("spike_session")!)))
        : null;

    public void Revoke(ClaimsPrincipal user)
    {
        var key = user.FindFirstValue("spike_session");
        if (key is not null) lock (_gate) _sessions.Remove(key);
    }

    public SpikeInvoice? Read(ClaimsPrincipal user, string documentNo)
    {
        var scope = Resolve(user);
        if (!Allowed(scope)) return null;
        // Same number exists in two companies, but values and recipient differ.
        // The caller cannot select company/branch. No raw editor DTO or cost fields exist.
        return (scope!.Company, scope.Branch, documentNo) switch
        {
            ("A", "01", "INV-001") or ("A", "01", "INV-A-ONLY") =>
                new(documentNo, "SYNTHETIC A", 21.20m, new[] { new SpikeLine("DEMO-A", 2m, 10m, 20m) }),
            ("B", "01", "INV-001") or ("B", "01", "INV-B-ONLY") =>
                new(documentNo, "SYNTHETIC B", 37m, new[] { new SpikeLine("DEMO-B", 1m, 37m, 37m) }),
            ("A", "02", "INV-001") =>
                new(documentNo, "SYNTHETIC A BRANCH 02", 5m, new[] { new SpikeLine("DEMO-C", 1m, 5m, 5m) }),
            _ => null
        };
    }
}

internal sealed class SpikeSessionLimitException : Exception;

internal static class SpikeReportFactory
{
    public static XtraReport Create(SpikeInvoice data)
    {
        // Only trusted, in-code layout and a materialized typed snapshot. No REPX import,
        // ObjectDataSource reflection, SQL, script, connection, or remote resource.
        var report = new XtraReport { DataSource = data.Lines.ToArray(), DisplayName = "Synthetic invoice" };
        var header = new ReportHeaderBand { HeightF = 115 };
        header.Controls.Add(Label("SYNTHETIC INVOICE - NOT A LEGAL DOCUMENT", 0, 0, 620, 24));
        header.Controls.Add(Label($"Invoice: {data.Number}", 0, 28, 620, 22));
        header.Controls.Add(Label($"Customer: {data.Customer}", 0, 52, 620, 22));
        header.Controls.Add(Label("Item", 0, 84, 240, 22));
        header.Controls.Add(Label("Quantity", 245, 84, 90, 22));
        header.Controls.Add(Label("Unit price", 342, 84, 100, 22));
        header.Controls.Add(Label("Net amount", 450, 84, 140, 22));
        var detail = new DetailBand { HeightF = 24 };
        detail.Controls.Add(Field("ItemCode", 0, 240, null));
        detail.Controls.Add(Field("Quantity", 245, 90, "{0:0.####}"));
        detail.Controls.Add(Field("UnitPrice", 342, 100, "{0:0.00}"));
        detail.Controls.Add(Field("NetAmount", 450, 140, "{0:0.00}"));
        var footer = new ReportFooterBand { HeightF = 30 };
        footer.Controls.Add(Label($"Provided total: {data.Total:0.00} MYR", 0, 0, 620, 26));
        // Total is the supplied synthetic source value; not recomputed by the report.
        report.Bands.AddRange(new Band[] { header, detail, footer });
        return report;
    }

    private static XRLabel Label(string text, float x, float y, float width, float height) =>
        new() { Text = text, BoundsF = new System.Drawing.RectangleF(x, y, width, height) };

    private static XRLabel Field(string name, float x, float width, string? format)
    {
        var label = Label(string.Empty, x, 0, width, 22);
        label.ExpressionBindings.Add(new ExpressionBinding("BeforePrint", "Text", $"[{name}]"));
        if (format is not null) label.TextFormatString = format;
        return label;
    }
}
