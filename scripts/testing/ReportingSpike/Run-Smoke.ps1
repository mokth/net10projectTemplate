param([int]$Port = 5097, [switch]$BrowserRevision, [switch]$PolicyRevision)

$ErrorActionPreference = 'Stop'
$project = $PSScriptRoot
$repo = (Resolve-Path (Join-Path $project '../../..')).Path
if ((& git -C $repo branch --show-current).Trim() -ne 'main') { throw 'Reporting Phase 0 targets main only.' }
$dll = if ($BrowserRevision) { Join-Path $repo 'artifacts/reporting-gate0/spike-revision/ReportingSpike.dll' } else { Join-Path $project 'bin/Debug/net10.0/ReportingSpike.dll' }
if (-not (Test-Path -LiteralPath $dll)) { throw 'Build the standalone ReportingSpike project first.' }
$output = if ($PolicyRevision) { Join-Path $repo 'artifacts/reporting-gate0/spike-policy-smoke' } elseif ($BrowserRevision) { Join-Path $repo 'artifacts/reporting-gate0/spike-revision-smoke' } else { Join-Path $repo 'artifacts/reporting-gate0/spike' }
if($BrowserRevision -and $PolicyRevision){throw 'Choose one proof revision.'}
New-Item -ItemType Directory -Path $output -Force | Out-Null
$pdfText = Get-Command pdftotext -ErrorAction Stop

function Assert-Check($condition, [string]$message) {
    if (-not $condition) { throw "FAIL: $message" }
    Write-Host "PASS: $message"
}
function New-Client {
    $handler = [System.Net.Http.HttpClientHandler]::new()
    $handler.UseProxy = $false
    $handler.AllowAutoRedirect = $false
    $handler.CookieContainer = [System.Net.CookieContainer]::new()
    $client = [System.Net.Http.HttpClient]::new($handler)
    $client.Timeout = [TimeSpan]::FromSeconds(20)
    return @{ Client = $client; Handler = $handler }
}
function Send-Request($client, [string]$url, [string]$method = 'GET', $form = $null) {
    $request = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::new($method), $url)
    if ($null -ne $form) {
        $values = [System.Collections.Generic.Dictionary[string,string]]::new()
        foreach ($key in $form.Keys) { $values.Add($key, [string]$form[$key]) }
        $request.Content = [System.Net.Http.FormUrlEncodedContent]::new($values)
    }
    try {
        $response = $client.Client.SendAsync($request).GetAwaiter().GetResult()
        try {
            return @{ Status = [int]$response.StatusCode; Bytes = $response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult(); Text = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult(); Location = [string]$response.Headers.Location }
        } finally { $response.Dispose() }
    } finally { $request.Dispose() }
}
function Get-Token($response) {
    $match = [regex]::Match($response.Text, 'name="__RequestVerificationToken" value="([^"]+)"')
    if (-not $match.Success) { throw 'Antiforgery token missing.' }
    return [System.Net.WebUtility]::HtmlDecode($match.Groups[1].Value)
}
function Login([string]$identity, [string]$base) {
    $session = New-Client
    $form = Send-Request $session "$base/spike/signin"
    Assert-Check ($form.Status -eq 200) "$identity signin form"
    $response = Send-Request $session "$base/spike/signin" POST @{ identity = $identity; __RequestVerificationToken = (Get-Token $form) }
    Assert-Check ($response.Status -eq 302 -and $response.Location.EndsWith('/reports/INV-001')) "$identity sign-in"
    return $session
}
function Assert-Pdf($response, [string]$file, [string[]]$expected, [string[]]$excluded) {
    Assert-Check ($response.Status -eq 200 -and $response.Bytes.Length -gt 500 -and [Text.Encoding]::ASCII.GetString($response.Bytes, 0, 5) -eq '%PDF-') "$file PDF response"
    $path = Join-Path $output "$file.pdf"
    [IO.File]::WriteAllBytes($path, $response.Bytes)
    $lines = & $pdfText.Source -layout $path '-'
    if ($LASTEXITCODE -ne 0) { throw 'pdftotext failed.' }
    $contents = $lines -join "`n"
    foreach ($value in $expected) { Assert-Check ($contents.Contains($value)) "$file contains $value" }
    foreach ($value in $excluded) { Assert-Check (-not $contents.Contains($value)) "$file excludes $value" }
}

$oldEnvironment = $env:ASPNETCORE_ENVIRONMENT
$oldPath = $env:SPIKE_PATHBASE
try {
    $env:ASPNETCORE_ENVIRONMENT = 'Development'
    foreach ($path in @('', '/erpweb')) {
        $env:SPIKE_PATHBASE = $path
        $label = if ($path) { 'subpath' } else { 'root' }
        $origin = "http://127.0.0.1:$Port"
        $base = "$origin$path"
        $proc = Start-Process -FilePath (Get-Command dotnet).Source -ArgumentList @('"' + $dll + '"', '--urls', $origin) -WorkingDirectory $project -WindowStyle Hidden -PassThru -RedirectStandardOutput (Join-Path $output "$label.stdout.log") -RedirectStandardError (Join-Path $output "$label.stderr.log")
        $clients = [System.Collections.Generic.List[object]]::new()
        try {
            $anon = New-Client; $clients.Add($anon)
            $started = $false
            $anon.Client.Timeout = [TimeSpan]::FromSeconds(2)
            for ($i = 0; $i -lt 15; $i++) {
                if ($proc.HasExited) { throw "Spike process exited: see $label logs." }
                try { $startupResponse = Send-Request $anon "$base/spike/signin"; $started = $startupResponse.Status -eq 200; if ($started) { break }; $startupError = "HTTP $($startupResponse.Status)" } catch { $startupError = $_.Exception.Message }
                Start-Sleep -Milliseconds 350
            }
            if (-not $started) { throw "FAIL: $label started ($startupError)" }
            Write-Host "PASS: $label started"
            if ($path) { Assert-Check ((Send-Request $anon "$origin/spike/signin").Status -eq 404) 'Missing path base denied' }
            Assert-Check ((Send-Request $anon "$base/spike/pdf/INV-001").Status -eq 401) 'Anonymous PDF denied'
            Assert-Check ((Send-Request $anon "$base/spike/session").Status -eq 401) 'Anonymous session guard denied'
            $unavailable = Send-Request $anon "$base/spike/unavailable"
            Assert-Check ($unavailable.Status -eq 200 -and $unavailable.Text.Contains('Report not available.') -and -not $unavailable.Text.Contains('Authorized synthetic PDF')) 'Safe unavailable page has no report'
            Assert-Check ((Send-Request $anon "$base/_blazor/negotiate?negotiateVersion=1" POST).Status -eq 401) 'Anonymous interactive hub negotiation denied'
            Assert-Check ((Send-Request $anon "$base/spike/signin" POST @{ identity = 'alice' }).Status -eq 400) 'Missing antiforgery token denied'
            $alice = Login 'alice' $base; $clients.Add($alice)
            $hub = Send-Request $alice "$base/_blazor/negotiate?negotiateVersion=1" POST
            Assert-Check ($hub.Status -eq 200 -and $hub.Text.Contains('connectionToken')) 'Authorized interactive hub negotiation'
            $bob = Login 'bob' $base; $clients.Add($bob)
            $branch = Login 'branch2' $base; $clients.Add($branch)
            Assert-Pdf (Send-Request $alice "$base/spike/pdf/INV-001") "$label-alice" @('SYNTHETIC A','DEMO-A','10.00','20.00','21.20') @('SYNTHETIC B','DEMO-B','DEMO-C')
            Assert-Pdf (Send-Request $bob "$base/spike/pdf/INV-001") "$label-bob" @('SYNTHETIC B','DEMO-B','37.00') @('SYNTHETIC A','DEMO-A','DEMO-C')
            Assert-Pdf (Send-Request $branch "$base/spike/pdf/INV-001") "$label-branch" @('SYNTHETIC A BRANCH 02','DEMO-C','5.00') @('DEMO-A','DEMO-B')
            Assert-Check ((Send-Request $alice "$base/spike/pdf/INV-B-ONLY").Status -eq 404) 'Alice cross-company denied'
            Assert-Check ((Send-Request $bob "$base/spike/pdf/INV-A-ONLY").Status -eq 404) 'Bob cross-company denied'
            Assert-Check ((Send-Request $branch "$base/spike/pdf/INV-A-ONLY").Status -eq 404) 'Cross-branch denied'
            $deniedIdentities = @('printonly','denied','forced')
            if($PolicyRevision){$deniedIdentities+=@('noaccess','noprice','noflag')}
            foreach ($identity in $deniedIdentities) {
                $client = Login $identity $base; $clients.Add($client)
                Assert-Check ((Send-Request $client "$base/spike/pdf/INV-001").Status -eq 403) "$identity direct PDF denied"
                Assert-Check ((Send-Request $client "$base/reports/INV-001").Status -eq 403) "$identity viewer denied"
                Assert-Check ((Send-Request $client "$base/_blazor/negotiate?negotiateVersion=1" POST).Status -eq 403) "$identity interactive hub negotiation denied"
            }
            $page = Send-Request $alice "$base/reports/INV-001"
            Assert-Check ($page.Status -eq 200 -and $page.Text.Contains('<base href="' + $base + '/"') -and $page.Text.Contains('Authorized synthetic PDF')) "$label native viewer initial HTML"
            $aliceSession = Send-Request $alice "$base/spike/session"
            $aliceStamp = ($aliceSession.Text | ConvertFrom-Json).viewStamp
            $bobStamp = ((Send-Request $bob "$base/spike/session").Text | ConvertFrom-Json).viewStamp
            Assert-Check ($aliceSession.Status -eq 200 -and $aliceStamp.Length -eq 64 -and $page.Text.Contains('data-spike-view-stamp="' + $aliceStamp + '"') -and $aliceStamp -ne $bobStamp) 'Report marker matches exact authorized session, not other scope'
            Assert-Check ((Send-Request $alice "$base/_framework/blazor.web.js").Status -eq 200) "$label Blazor resource"
            Assert-Check ((Send-Request $anon "$base/spike-view-guard.js").Status -eq 200 -and (Send-Request $anon "$base/spike-view-guard.css").Status -eq 200) "$label independent browser guard assets"
            Assert-Check ((Send-Request $alice "$base/spike/import" POST @{ layout = '<untrusted />' }).Status -in @(404,405)) 'No arbitrary layout import route'
            $savedCookie = $alice.Handler.CookieContainer.GetCookieHeader([uri]"$base/spike/session")
            $revocation = Send-Request $alice "$base/spike/revoke"
            Assert-Check ((Send-Request $alice "$base/spike/revoke" POST @{ __RequestVerificationToken = (Get-Token $revocation) }).Status -eq 204) 'Revoke session'
            $replay = New-Client; $clients.Add($replay)
            $replay.Client.DefaultRequestHeaders.TryAddWithoutValidation('Cookie', $savedCookie) | Out-Null
            Assert-Check ((Send-Request $replay "$base/spike/pdf/INV-001").Status -eq 401) 'Stale cookie replay denied'
            Assert-Check ((Send-Request $replay "$base/spike/session").Status -eq 401) 'Revoked cookie cannot verify stale viewer'
            Assert-Check ((Send-Request $replay "$base/_blazor/negotiate?negotiateVersion=1" POST).Status -eq 401) 'Revoked cookie cannot negotiate another interactive connection'
            Assert-Check ((Send-Request $bob "$base/spike/session").Status -eq 200) 'Other scope unaffected by revocation'
            if($PolicyRevision){
                $liveRole=Login 'alice' $base; $clients.Add($liveRole)
                $liveForm=Send-Request $liveRole "$base/spike/revoke"
                Assert-Check ((Send-Request $liveRole "$base/spike/revoke-print" POST @{}).Status -eq 400) 'Permission revocation requires antiforgery token'
                Assert-Check ((Send-Request $liveRole "$base/spike/revoke-print" POST @{__RequestVerificationToken=(Get-Token $liveForm)}).Status -eq 204) 'Synthetic PRINT permission removed without sign-out'
                Assert-Check ((Send-Request $liveRole "$base/spike/revoke").Status -eq 200) 'Authentication cookie remains valid after role change'
                Assert-Check ((Send-Request $liveRole "$base/spike/pdf/INV-001").Status -eq 403) 'Stale role cookie cannot download PDF'
                Assert-Check ((Send-Request $liveRole "$base/spike/session").Status -eq 403) 'Stale role cookie cannot verify viewer'
                Assert-Check ((Send-Request $liveRole "$base/_blazor/negotiate?negotiateVersion=1" POST).Status -eq 403) 'Stale role cookie cannot negotiate viewer'
                Assert-Check ((Send-Request $bob "$base/spike/session").Status -eq 200) 'Other scope unaffected by role revocation'
            }
        } finally {
            foreach ($client in $clients) { $client.Client.Dispose() }
            if (-not $proc.HasExited) { Stop-Process -Id $proc.Id -ErrorAction SilentlyContinue; $proc.WaitForExit(5000) | Out-Null }
            $proc.Dispose()
        }
    }
} finally {
    $env:ASPNETCORE_ENVIRONMENT = $oldEnvironment
    $env:SPIKE_PATHBASE = $oldPath
}
Write-Host 'PASS: standalone Kestrel root and subpath smoke checks. This is not browser, IIS, or real ERP acceptance.'
