namespace ReportingSpike;

internal static class SpikeSelfTest
{
    public static void Run()
    {
        var sessions = new SpikeSessions();
        var alice = sessions.Create(SpikeSessions.FindIdentity("alice")!);
        var bob = sessions.Create(SpikeSessions.FindIdentity("bob")!);
        var branch = sessions.Create(SpikeSessions.FindIdentity("branch2")!);
        var denied = sessions.Create(SpikeSessions.FindIdentity("denied")!);
        var printOnly = sessions.Create(SpikeSessions.FindIdentity("printonly")!);
        var forced = sessions.Create(SpikeSessions.FindIdentity("forced")!);
        var a = sessions.Read(alice, "INV-001");
        var b = sessions.Read(bob, "INV-001");
        Check(a?.Customer == "SYNTHETIC A" && a.Total == 21.20m, "Company A source snapshot");
        Check(b?.Customer == "SYNTHETIC B" && b.Total == 37m, "Same key, isolated company B");
        Check(sessions.Read(branch, "INV-001")?.Customer == "SYNTHETIC A BRANCH 02", "Branch isolation");
        Check(sessions.Read(alice, "INV-B-ONLY") is null && sessions.Read(bob, "INV-A-ONLY") is null, "Cross-company document denial");
        Check(sessions.Read(branch, "INV-A-ONLY") is null, "Cross-branch document denial");
        Check(sessions.Read(denied, "INV-001") is null && sessions.Read(printOnly, "INV-001") is null, "Missing action denial");
        Check(sessions.Read(forced, "INV-001") is null, "Forced-password-change denial");
        foreach(var missing in new[]{"noaccess","noprice","noflag"})
        {
            var principal=sessions.Create(SpikeSessions.FindIdentity(missing)!);
            Check(!sessions.CanRender(principal)&&sessions.Read(principal,"INV-001") is null&&sessions.ViewStamp(principal) is null,"Owner-approved invoice permission denial: "+missing);
        }
        var liveRole=sessions.Create(SpikeSessions.FindIdentity("alice")!);
        Check(sessions.Read(liveRole,"INV-001") is not null,"Synthetic live role initially permits report");
        sessions.RevokePrintPermissionForProof(liveRole);
        Check(sessions.Resolve(liveRole) is not null&&!sessions.CanRender(liveRole)&&sessions.Read(liveRole,"INV-001") is null&&sessions.ViewStamp(liveRole) is null,"Live permission revocation denied despite valid session and stale PRINT claim");
        var forgedScope = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            alice.Claims.Select(c => c.Type == "spike_company" ? new System.Security.Claims.Claim(c.Type,"B") : c), "SpikeCookie"));
        Check(sessions.Read(forgedScope, "INV-001") is null, "Tampered company claim denied");
        var forgedRights = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            printOnly.Claims.Select(c => c.Type == "spike_export" ? new System.Security.Claims.Claim(c.Type,"1") : c), "SpikeCookie"));
        Check(!sessions.CanRender(forgedRights), "Forged export claim does not override server-side entitlement");
        var stamp = sessions.ViewStamp(alice);
        Check(stamp is { Length: 64 } && stamp == sessions.ViewStamp(alice) && stamp != sessions.ViewStamp(bob), "Stable non-credential marker differs by session");
        Check(stamp != sessions.ViewStamp(sessions.Create(SpikeSessions.FindIdentity("alice")!)), "New sign-in as same identity has different marker");
        Check(sessions.ViewStamp(printOnly) is null && sessions.ViewStamp(forgedScope) is null, "No marker for denied or tampered session");
        Check(typeof(SpikeLine).GetProperties().Select(x => x.Name).Order().SequenceEqual(
            new[] { "ItemCode", "NetAmount", "Quantity", "UnitPrice" }), "Explicit typed dataset schema");
        using (var report = SpikeReportFactory.Create(a!))
        using (var pdf = new MemoryStream())
        {
            report.ExportToPdf(pdf);
            Check(pdf.Length > 500 && pdf.ToArray().AsSpan(0, 5).SequenceEqual("%PDF-"u8), "Exact-version DevExpress PDF render");
            Console.WriteLine($"Synthetic PDF bytes: {pdf.Length}");
        }
        sessions.Revoke(alice);
        Check(!sessions.CanRender(alice) && sessions.Read(alice, "INV-001") is null, "Revoked session denial");
        Check(sessions.ViewStamp(alice) is null, "Revoked session marker unavailable");
        var clock = new ProofClock();
        var bounded = new SpikeSessions(clock, maxSessions: 1);
        var expiring = bounded.Create(SpikeSessions.FindIdentity("alice")!);
        var rejected = false;
        try { bounded.Create(SpikeSessions.FindIdentity("bob")!); } catch (SpikeSessionLimitException) { rejected = true; }
        Check(rejected, "Bounded active sessions reject overflow");
        clock.Now = clock.Now.AddMinutes(15);
        Check(!bounded.CanRender(expiring), "Expired session denied at exact TTL boundary");
        Check(bounded.CanRender(bounded.Create(SpikeSessions.FindIdentity("bob")!)), "Expired session capacity reclaimed");
        Console.WriteLine("Synthetic in-process checks passed; browser/IIS/SQL and designer are separate gates.");
    }

    private sealed class ProofClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026,12,19,0,0,0,TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException($"FAILED: {description}");
        Console.WriteLine($"PASS: {description}");
    }
}
