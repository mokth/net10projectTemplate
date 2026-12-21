using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

// Trusted, disposable synthetic browser compatibility proof only. No ERP data,
// arbitrary imports, hostile native commands, files or data-source wizard.
if (args.Length != 4 || args[1] is not ("Root" or "Subpath") ||
    !int.TryParse(args[2], out var port) || port is < 1024 or > 65535)
    throw new ArgumentException("Expected host DLL, Root/Subpath, port, evidence directory.");
var host = Path.GetFullPath(args[0]);
var output = Path.GetFullPath(args[3]);
Directory.CreateDirectory(output);
var browserPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Google", "Chrome", "Application", "chrome.exe");
if (!File.Exists(browserPath))
    browserPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe");
if (!File.Exists(browserPath)) throw new FileNotFoundException("Installed local Chrome or Edge is required.");
var basePath = args[1] == "Subpath" ? "/erpweb" : "";
var origin = $"http://127.0.0.1:{port}";
var root = origin + basePath;
var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
var layouts = Path.Combine(Path.GetDirectoryName(host)!, "Layouts");
string[] Hashes() => Directory.GetFiles(layouts, "*", SearchOption.TopDirectoryOnly).Order()
    .Select(path => Path.GetFileName(path) + ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))).ToArray();
var before = Hashes();
if (before.Length < 3) throw new InvalidOperationException("Expected exact bundled fixtures and catalog.");
void Pass(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException("FAIL: " + message);
    Console.WriteLine("PASS: " + message);
}
using var process = new Process { StartInfo = new("dotnet") { UseShellExecute = false, CreateNoWindow = true,
    RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Path.GetDirectoryName(host)! } };
process.StartInfo.ArgumentList.Add(host);
process.StartInfo.Environment["DESIGNER_PROOF_ACK"] = "SYNTHETIC_TRUSTED_ONLY";
process.StartInfo.Environment["DESIGNER_PROOF_TOKEN"] = token;
process.StartInfo.Environment["DESIGNER_PROOF_PATHBASE"] = basePath;
process.StartInfo.Environment["DESIGNER_PROOF_PORT"] = port.ToString();
process.Start();
var stdout = process.StandardOutput.ReadToEndAsync();
var stderr = process.StandardError.ReadToEndAsync();
var failed = false;
try
{
    using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(1) };
    var ready = false;
    for (var i = 0; i < 40 && !process.HasExited; i++)
    {
        try { using var probe = await client.GetAsync(root + "/signin"); if (probe.IsSuccessStatusCode) { ready = true; break; } }
        catch (HttpRequestException) { } catch (TaskCanceledException) { }
        await Task.Delay(250);
    }
    Pass(ready && !process.HasExited, "isolated host ready");
    using var playwright = await Playwright.CreateAsync();
    await using var browser = await playwright.Chromium.LaunchAsync(new() { ExecutablePath = browserPath,
        Headless = true, Timeout = 25000, Args = ["--disable-gpu"] });
    await using var context = await browser.NewContextAsync(new() { ViewportSize = new() { Width = 1440, Height = 1000 } });
    // The browser is not a security sandbox for the server. Keep this ordinary
    // UI proof on its own loopback origin; never browse external sites.
    await context.RouteAsync("**/*", route => new Uri(route.Request.Url).GetLeftPart(UriPartial.Authority) == origin
        ? route.ContinueAsync() : route.AbortAsync());
    var page = await context.NewPageAsync();
    page.SetDefaultTimeout(12000);
    ILocator ExactVisible(string text) => page.GetByText(text, new() { Exact = true }).And(page.Locator(":visible"));
    ILocator Toolbar(string text) => page.GetByText(new Regex("^" + Regex.Escape(text) + "$", RegexOptions.IgnoreCase)).And(page.Locator(":visible"));
    async Task Shot(string name) => await page.ScreenshotAsync(new() { Path = Path.Combine(output, name + ".png"), FullPage = true });
    async Task WaitBody(string text) => await page.WaitForFunctionAsync("text => document.body.innerText.includes(text)", text, new() { Timeout = 25000 });
    var response = await page.GotoAsync(root + "/signin");
    Pass(response?.Status == 200, "real browser sign-in page");
    await page.Locator("input[name=token]").FillAsync(token);
    await page.GetByRole(AriaRole.Button, new() { Name = "Open test designer" }).ClickAsync();
    await page.WaitForURLAsync(root + "/designer", new() { Timeout = 15000 });
    await ExactVisible("Net amount").WaitForAsync(new() { Timeout = 30000 });
    Pass(await ExactVisible("Net amount").CountAsync() == 1, "native invoice designer rendered trusted caption");
    await Shot("original");

    // DevExpress draws a pointer-event overlay in front of this text div, so
    // use its actual visible bounding box and a normal pointer double-click.
    var box = await ExactVisible("Net amount").BoundingBoxAsync() ?? throw new InvalidOperationException("Caption not visible.");
    await page.Mouse.DblClickAsync(box.X + box.Width / 2, box.Y + box.Height / 2);
    var inline = page.Locator("textarea:visible");
    await inline.WaitForAsync();
    Pass(await inline.InputValueAsync() == "Net amount", "native label selection and inline editor");
    await inline.PressAsync("Escape");
    var property = page.Locator("input[aria-label=Text]:visible");
    await property.ClickAsync();
    await property.PressAsync("Control+a");
    await property.PressSequentiallyAsync("Synthetic net amount");
    await property.PressAsync("Enter");
    await page.Locator("input[aria-label=Angle]:visible").ClickAsync();
    await ExactVisible("Synthetic net amount").WaitForAsync();
    Pass(await property.InputValueAsync() == "Synthetic net amount", "native property edit committed in memory");
    await Shot("edited");

    await Toolbar("Preview").ClickAsync();
    await WaitBody("Document is ready");
    // The status notification can precede the asynchronously painted page.
    // Wait for a visible, loaded page-sized image/canvas (not toolbar icons).
    await page.WaitForFunctionAsync("""
        () => Array.from(document.querySelectorAll('img, canvas, svg')).some(e => {
            const r = e.getBoundingClientRect();
            const style = getComputedStyle(e);
            return r.width > 300 && r.height > 300 && style.visibility !== 'hidden' &&
                (e.tagName !== 'IMG' || (e.complete && e.naturalWidth > 0));
        })
        """, null, new() { Timeout = 25000 });
    await page.GetByText("Loading...", new() { Exact = true }).And(page.Locator(":visible"))
        .WaitForAsync(new() { State = WaitForSelectorState.Hidden, Timeout = 25000 });
    Pass(await page.GetByRole(AriaRole.Button, new() { Name = "First Page", Exact = true }).CountAsync() > 0,
        "native Preview rendered a document with page navigation");
    await Shot("preview");
    await Toolbar("Design").ClickAsync();
    await ExactVisible("Synthetic net amount").WaitForAsync();
    // At 1440x1000 the visible hamburger button occupies this toolbar position.
    // Its rendered menu and exact command are checked before clicking Save.
    await page.Mouse.ClickAsync(40, 146);
    await ExactVisible("Save...").WaitForAsync();
    await Shot("menu");
    await ExactVisible("Save...").ClickAsync();
    await WaitBody("Invalid URL");
    Pass((await page.Locator("body").InnerTextAsync()).Contains("Sales Invoice V1*"), "native Save refused; edit remains unsaved");
    await Shot("save-denied");
    Pass(before.SequenceEqual(Hashes()), "bundled fixture hashes and file list unchanged after Save");

    // A fresh real browser context with no cookie may not access the designer.
    await using var anonymous = await browser.NewContextAsync();
    // Chromium converts HTTP 401 top-level navigation to its own error page;
    // use this independent browser context's HTTP client to assert exact status.
    var denied = await anonymous.APIRequest.GetAsync(root + "/designer");
    Pass(denied.Status == 401, "independent anonymous browser context HTTP denied");
    // Reopen a clean page in the authenticated context; no persisted edit may
    // appear. Then revoke through the host's explicit CSRF-protected endpoint.
    var reopened = await context.NewPageAsync();
    await reopened.GotoAsync(root + "/designer");
    await reopened.GetByText("Net amount", new() { Exact = true }).And(reopened.Locator(":visible")).WaitForAsync(new() { Timeout = 30000 });
    Pass(await reopened.GetByText("Synthetic net amount", new() { Exact = true }).And(reopened.Locator(":visible")).CountAsync() == 0,
        "fresh authenticated page reopens original layout, no persisted edit");
    await reopened.ScreenshotAsync(new() { Path = Path.Combine(output, "reopened.png"), FullPage = true });
    var revoke = await reopened.EvaluateAsync<int>("""
        async base => {
            const session = await fetch(base + '/session');
            if (!session.ok) return session.status;
            const data = await session.json();
            return (await fetch(base + '/revoke', { method: 'POST',
                body: new URLSearchParams({ __RequestVerificationToken: data.requestToken }) })).status;
        }
        """, basePath);
    Pass(revoke == 204, "real browser revocation accepted");
    var after = await reopened.EvaluateAsync<int>("async base => (await fetch(base + '/designer')).status", basePath);
    Pass(after == 401, "new browser HTTP request denied after revoke (not circuit revocation proof)");
    Pass(before.SequenceEqual(Hashes()), "exact fixture files still unchanged");
}
catch (Exception error)
{
    failed = true;
    Console.Error.WriteLine(error.ToString().Replace(token, "[redacted]", StringComparison.Ordinal));
}
finally
{
    if (!process.HasExited) process.Kill(entireProcessTree: true);
    await process.WaitForExitAsync();
    var log = (await stdout).Replace(token, "[redacted]", StringComparison.Ordinal);
    await File.WriteAllTextAsync(Path.Combine(output, "host-stdout.log"), log);
    await File.WriteAllTextAsync(Path.Combine(output, "host-stderr.log"), (await stderr).Replace(token, "[redacted]", StringComparison.Ordinal));
    if (!log.Contains("PROOF storage CanSetData denied", StringComparison.Ordinal))
    { failed = true; Console.Error.WriteLine("FAIL: actual storage denial was not observed."); }
    else Console.WriteLine("PASS: native Save reached actual read-only storage denial");
}
return failed ? 1 : 0;
