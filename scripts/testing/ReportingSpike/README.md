# Reporting Phase 0 - isolated synthetic proof

This net10.0 project is **not** an ERP component or deployable customer application. It must remain outside `ErpWeb.slnx`; no changes to production configuration or any database are required. It uses fake in-memory identities and documents, a loopback-only Development host, ephemeral keys, and exact DevExpress 26.1.4 dependencies. There is no designer, untrusted layout import, or SQL connection. Both synthetic PRINT and EXPORT rights are required pending owner policy approval.

From the repository root on `main`, using PowerShell 7 and the installed DevExpress 26.1.4 packages:

```powershell
$sources = @(
    'C:\Program Files\DevExpress 26.1\Components\System\Components\packages',
    'C:\Program Files\DevExpress 26.1\Components\Offline Packages',
    (Join-Path $env:USERPROFILE '.nuget\packages')
)
.\scripts\testing\Probe-ReportingPackages.ps1 -LocalSource $sources
dotnet restore .\scripts\testing\ReportingSpike\ReportingSpike.csproj `
    --packages .\artifacts\reporting-gate0\reporting-package-probe\packages `
    --source $sources[0] --source $sources[1] --source $sources[2] `
    --disable-parallel --verbosity minimal -p:NuGetAudit=false
dotnet build .\scripts\testing\ReportingSpike\ReportingSpike.csproj --no-restore
dotnet .\scripts\testing\ReportingSpike\bin\Debug\net10.0\ReportingSpike.dll --self-test
.\scripts\testing\ReportingSpike\Run-Smoke.ps1
```

The offline-only restore does not run a package vulnerability audit. The smoke script requires Poppler `pdftotext` to extract and validate actual PDF content and uses only `127.0.0.1:5097` by default (choose an unused loopback port with `-Port`). It starts and stops its own standalone process for each path; outputs are under the ignored `artifacts/reporting-gate0/spike/` directory.

**Limits:** HTTP smoke is not interactive browser or IIS proof; synthetic claims are not real ERP authorization; a successful package restore/PDF is not production license approval. A saved PDF cannot be remotely revoked after delivery. Resource quotas, report lifecycle, persistent template safety, real ERP snapshot and role tests, and owner policy decisions remain required. Do not enable the designer or any customer reporting endpoints based on these checks.

## Manual interactive browser evidence (development PC)

Run in a normal PowerShell session outside the restricted agent sandbox after the standalone restore. Stop any previously started instance before rebuilding:

```powershell
.\scripts\testing\ReportingSpike\Start-BrowserProof.ps1 -Mode Subpath -Build
```

Open the displayed URL. Choose `alice`, sign in and wait for the native viewer to fully render the page (check DEMO-A, quantity 2, 10.00 and supplied total 21.20). Check zoom, find, page navigation and PDF action; verify network console has no resource/circuit errors. Open `/spike/revoke` in a separate tab on the same origin/path, revoke, then return to the old report tab; check report unavailable within the revalidation interval and no further viewer operation sends data. Verify previously downloaded files are inherently not revocable. Use different browser profiles/private windows for `bob` and `branch2`; render the same number, verify different data and direct cross-scope 404; use the denied identities to verify 403. Repeat with `-Mode Root` after stopping the first host. Record evidence, including discrepancies. This does not create an IIS site. Do not expose the synthetic sign-in to LAN/customer users.

The latest smoke tests include authorized and denied Blazor SignalR **negotiation** (not a fully connected interactive circuit), stale-cookie replay, server-side claim tampering/expiry/capacity checks, and an app-controlled 2 MiB PDF response limit. Production quotas, cancellation, callbacks during a live circuit, and multi-user resource limits still need proof.

Initial live subpath Chrome test proved native render/search/zoom/download and sequential scope-specific reports, and revoked the existing viewer visually. It also logged a circuit exception during revocation; the old export-options tab and enhanced-navigation fallback were visible. The revised build uses the viewer's default report disposal ownership, hides the export-options tab through its native API, and disables enhanced navigation for the PDF link. Build, self-test and HTTP smoke passed, but live retest is required: no Export Options tab, no enhanced-nav warning on authorized PDF, no circuit exception when revoking, and no stale report/controls. The runner records server logs under `artifacts/reporting-gate0/browser/interactive-*.log` for diagnosis. Do not treat a hidden UI item as authorization.

The corrected `/erpweb` and root live retests on 19 December 2026 passed the reproduced scenario (see Gate 0 evidence sections 13–14): PDF download, hidden export-options tab, clean browser console and removal of the revoked report with no viewer-disposal/circuit exception in the captured server log. Actual IIS hosting checks remain required. Ephemeral keys intentionally invalidate previous test cookies/antiforgery tokens on restart; do not copy this key setup into ERP production.

## Actual local IIS proof (isolated site; administrator only)

Stop the prior standalone browser proof with Ctrl+C in its own console. Open **64-bit Windows PowerShell as Administrator** and change to the repository root. This runner requires existing IIS WAS/W3SVC services running, the ASP.NET Core Hosting Bundle (ANCM V2) already registered and machine-wide .NET 10. It does not install components, start stopped services, recycle existing pools, run `iisreset`, modify the ERP site, or use any database. A collision with any existing IIS binding or active listener on the chosen port stops setup. It only publishes the standalone synthetic project and configures a new GUID-named loopback-only IIS site and its own application pool(s). The `/erpweb` mode creates a real IIS child application with its own separate in-process pool, below an empty synthetic root (not the current ERP site).

```powershell
cd C:\wincom\net10projects
.\scripts\testing\ReportingSpike\Start-IisProof.ps1 -Mode Root -ApprovedLocalIis
```

When you see `IIS SIGN-IN READY: http://127.0.0.1:5099/spike/signin`, leave that console open and review the browser and logs. Repeat the rendering, PDF, denial, scope and second-tab revocation checks from the Kestrel proof. After review, press Enter in the same console and verify the printed cleanup message. Then run:

```powershell
.\scripts\testing\ReportingSpike\Start-IisProof.ps1 -Mode Subpath -ApprovedLocalIis
```

Use the printed `/erpweb/spike/signin` URL and repeat the checks. Use `-Port 5100` (or another verified free port) if 5099 is already occupied; never stop another site to make room. If PowerShell execution policy prevents the repo-owned script from running, use `powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\testing\ReportingSpike\Start-IisProof.ps1 -Mode Root -ApprovedLocalIis` from the same administrator console (process-only execution option, no machine policy change). A development-only mock sign-in is not customer authentication.

Only the generated names are created/removed; the runner verifies the site ID, binding, application paths and pool assignments before cleanup, and will not remove a pool referenced by another site. It grants the generated pool identity read access to the published files and write access only to the dedicated log directory. It retains scratch files/ANCM stdout logs under `artifacts/reporting-gate0/iis/RptGate0_<guid>/` for evidence. If the console is forcibly closed, automatic cleanup is not guaranteed: inspect the exact generated site and pool names printed by that invocation in IIS Manager; never remove a pre-existing site or pool. Do not run on a customer server. To validate publishing and the generated config without administrator privileges or any IIS/ACL changes, replace `-ApprovedLocalIis` with `-PrepareOnly`. Preparation is not runtime acceptance.

The first IIS root live run passed rendering, zoom, search, PDF and direct denial but Chrome fell back to Long Polling. During session revocation the disconnected Blazor UI left a stale report behind a reconnect overlay, although the server denied further negotiation and fresh access. The isolated prototype now hides the viewer until an independent authorization check matches the current rendered-session marker, periodically rechecks and navigates to a non-report page on failed verification. This is UI defense-in-depth, not server authorization or revocation of previously delivered data. The updated build and HTTP smoke pass; repeat the IIS root test and verify no stale visible report during revocation, including the fallback transport, before the subpath run. The reason WebSockets failed is not established; do not change global IIS/network settings for this test. The corrected actual IIS root retest passed during Long Polling (evidence section 17). Run the actual `/erpweb` child-application proof next; WebSocket transport remains separately unverified.

The actual IIS child /erpweb proof also passed rendering, PDF, sequential scope isolation, same-browser session replacement and explicit revocation (evidence section 18); WebSocket failure still requires diagnosis. Clean up the temporary site/pools by pressing Enter after review. Passing the functional fallback tests does not authorize Phase 1 or deployment.


The optional Windows WebSocket feature was disabled; after Mok enabled it, actual WebSocket-connected browser rendering/PDF and revocation passed at both IIS root and /erpweb (sections 19–20). No additional manual browser restart is needed for those reproduced scenarios. The complete Phase 0 gate still requires real ERP/source/DDL, resource/security and owner policy acceptance; do not deploy this prototype.

## Final owner-policy browser check
The owner subsequently confirmed monetary flags, state policy and license. The expanded standalone self-test, typed-settings PDF proof and policy HTTP smoke passed (baseline sections 25–26). For the remaining live role-only revocation check, start a fresh Subpath host with `-Build` and a free loopback port. In normal Chrome sign in as alice; in an independent Chrome Incognito window/profile sign in as bob. Both can render their own INV-001 and verify search, zoom, PDF. Keep Alice viewer open; in the normal profile second tab open `/erpweb/spike/revoke` and click **Revoke synthetic print permission only** (not session revoke); verify Alice viewer goes to unavailable within revalidation and no stale document, direct report/PDF denied while auth cookie remains valid. Bob remains authorized and shows only his fixture. This is not real ERP role data; native lifetime quotas and comprehensive feature-off Phase 1 acceptance still required. Stop this standalone test with Ctrl+C, not IIS reset.

Final live role-only revocation check passed (baseline section 27). If the numeric 127.0.0.1 origin has prior stale synthetic antiforgery cookies from ephemeral-host restarts and returns 400, use a fresh localhost origin or independent clean browser profile; do not disable antiforgery or clear unrelated browser data. Chrome and Edge on localhost both rendered independent reports; Alice role-only revoke gave guard/PDF/viewer 403 while the authenticated permission form remained available, Bob zoom/PDF succeeded. Native circuit lifetime/per-command acceptance remains separate; do not deploy the spike.
