[CmdletBinding()]
param([ValidateSet('Root','Subpath')][string]$Mode='Root',[ValidateRange(1024,65535)][int]$Port=5118,[switch]$Browser,[switch]$OpenLocalBrowser)
$ErrorActionPreference='Stop'
if($OpenLocalBrowser -and -not $Browser){throw '-OpenLocalBrowser requires -Browser.'}
# Windows PowerShell 5.1 does not load System.Net.Http by default. Resolve it
# before starting the host so a missing dependency cannot leave a child running.
Add-Type -AssemblyName System.Net.Http
$repo=(Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
if ((& git -C $repo branch --show-current).Trim() -ne 'main') { throw 'Reporting Phase 3B.2A targets main only.' }
$dll=Join-Path $repo 'artifacts/reporting-gate0/designer-host/host-build-v2/ReportingDesignerHostProof.dll'
if (-not (Test-Path -LiteralPath $dll)) { throw 'Build the isolated host proof first.' }
$output=Join-Path $repo ('artifacts/reporting-gate0/designer-host/'+[Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $output | Out-Null
$oldAck=$env:DESIGNER_PROOF_ACK; $oldToken=$env:DESIGNER_PROOF_TOKEN; $oldPort=$env:DESIGNER_PROOF_PORT; $oldPath=$env:DESIGNER_PROOF_PATHBASE
$random=[byte[]]::new(32); $rng=[Security.Cryptography.RandomNumberGenerator]::Create(); $rng.GetBytes($random); $rng.Dispose()
$token=([BitConverter]::ToString($random)).Replace('-','')
$env:DESIGNER_PROOF_ACK='SYNTHETIC_TRUSTED_ONLY'; $env:DESIGNER_PROOF_TOKEN=$token; $env:DESIGNER_PROOF_PORT="$Port"; $env:DESIGNER_PROOF_PATHBASE=if($Mode -eq 'Subpath'){'/erpweb'}else{''}
$base="http://127.0.0.1:$Port$env:DESIGNER_PROOF_PATHBASE"
function Check($condition,[string]$label) { if(-not $condition){throw "FAIL: $label"}; "PASS: $label" | Tee-Object -FilePath (Join-Path $output 'smoke.log') -Append }
function Client {
    $h=[Net.Http.HttpClientHandler]::new();$h.UseProxy=$false;$h.AllowAutoRedirect=$false;$h.CookieContainer=[Net.CookieContainer]::new()
    $c=[Net.Http.HttpClient]::new($h);$c.Timeout=[TimeSpan]::FromSeconds(5);return $c
}
function Request($c,[string]$url,[string]$method='GET',$form=$null,$headers=$null) {
    $r=[Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::new($method),$url)
    if($null -ne $form){$d=[Collections.Generic.Dictionary[string,string]]::new();foreach($k in $form.Keys){$d.Add([string]$k,[string]$form[$k])};$r.Content=[Net.Http.FormUrlEncodedContent]::new($d)}
    if($null -ne $headers){foreach($k in $headers.Keys){$r.Headers.TryAddWithoutValidation([string]$k,[string]$headers[$k])|Out-Null}}
    try{$res=$c.SendAsync($r).GetAwaiter().GetResult();try{return @{Status=[int]$res.StatusCode;Text=$res.Content.ReadAsStringAsync().GetAwaiter().GetResult();Location=[string]$res.Headers.Location;ContentType=[string]$res.Content.Headers.ContentType}}finally{$res.Dispose()}}finally{$r.Dispose()}
}
try {
    # Use the same monitored process for both modes. Native stderr must not terminate
    # the browser launcher (Windows PowerShell can turn it into a terminating error).
    Write-Host "Proof host logs: $output"
    $proc=$null;$anonymous=$null;$signed=$null
    try {
        $anonymous=Client;$signed=Client
        $proc=Start-Process -FilePath (Get-Command dotnet -CommandType Application).Source -ArgumentList @('"'+$dll+'"') -WorkingDirectory $PSScriptRoot -WindowStyle Hidden -RedirectStandardOutput (Join-Path $output 'stdout.log') -RedirectStandardError (Join-Path $output 'stderr.log') -PassThru
        $ready=$false
        for($i=0;$i -lt 40;$i++){if($proc.HasExited){break};try{$login=Request $signed "$base/signin";if($login.Status -eq 200){$ready=$true;break}}catch{};Start-Sleep -Milliseconds 250}
        if(-not $ready -or $proc.HasExited){throw "Proof host did not start or exited. Review stdout.log and stderr.log in $output. Check for a port conflict on $Port."}
        Check ($ready) 'trusted host started'
        if($Browser){
            Write-Host 'Trusted synthetic browser only. Do not import reports, enter external URLs, send hostile payloads or use customer credentials.'
            Write-Host "Host PID: $($proc.Id). Keep this PowerShell window open. Ctrl+C to stop."
            Write-Host "Open in local Microsoft Edge or Chrome: $base/signin`nTemporary proof token: $token"
            if($OpenLocalBrowser){
                $edge=Join-Path ${env:ProgramFiles(x86)} 'Microsoft/Edge/Application/msedge.exe'
                $chrome=Join-Path $env:ProgramFiles 'Google/Chrome/Application/chrome.exe'
                if(Test-Path -LiteralPath $edge){Start-Process -FilePath $edge -ArgumentList @('--inprivate',"$base/signin")}
                elseif(Test-Path -LiteralPath $chrome){Start-Process -FilePath $chrome -ArgumentList @('--incognito',"$base/signin")}
                else{Write-Warning 'Local Edge/Chrome executable not found. Open the displayed URL in a private local browser window.'}
            }
            # Surface safe request/status lines in the owner's console; detailed
            # native diagnostics remain in the redirected log files.
            $shown=0
            while(-not $proc.WaitForExit(1000)){
                $statusLines=@(Get-Content -LiteralPath (Join-Path $output 'stdout.log') -ErrorAction SilentlyContinue | Where-Object {$_ -like 'PROOF HTTP *'})
                for($i=$shown;$i -lt $statusLines.Count;$i++){Write-Host $statusLines[$i]}
                $shown=$statusLines.Count
            }
            throw "Proof host stopped (exit code $($proc.ExitCode)). Review stdout.log and stderr.log in $output."
        }
        Check ((Request $anonymous "$base/designer").Status -eq 401) 'anonymous designer page refused'
        Check ((Request $anonymous "$base/DXXRD" 'POST' @{}).Status -eq 401) 'anonymous request to designer callback path refused at HTTP gate'
        Check ((Request $anonymous "$base/DXXRDV" 'POST' @{}).Status -eq 401) 'anonymous viewer callback path refused at HTTP gate'
        if($Mode -eq 'Subpath'){Check ((Request $anonymous "http://127.0.0.1:$Port/designer").Status -eq 404) 'outside PathBase refused'}
        Check ((Request $signed "$base/signin" 'POST' @{token=$token}).Status -eq 400) 'sign-in without antiforgery refused'
        $m=[regex]::Match($login.Text,"name='__RequestVerificationToken' value='([^']+)'");Check ($m.Success) 'sign-in antiforgery present'
        $af=[Net.WebUtility]::HtmlDecode($m.Groups[1].Value)
        Check ((Request $signed "$base/signin" 'POST' @{token=('0'*64);__RequestVerificationToken=$af}).Status -eq 401) 'invalid synthetic token refused'
        $form=@{token=$token;__RequestVerificationToken=$af}
        Check ((Request $signed "$base/signin" 'POST' $form @{Origin='null';'Sec-Fetch-Site'='same-origin'}).Status -eq 403) 'null origin refused even with valid token and antiforgery'
        Check ((Request $signed "$base/signin" 'POST' $form @{Origin='http://example.invalid';'Sec-Fetch-Site'='cross-site'}).Status -eq 403) 'cross-origin sign-in refused even with valid token and antiforgery'
        $signIn=Request $signed "$base/signin" 'POST' $form @{Origin="http://127.0.0.1:$Port";'Sec-Fetch-Site'='same-origin'}
        Check ($signIn.Status -eq 302 -and $signIn.Location -eq "$env:DESIGNER_PROOF_PATHBASE/designer") 'synthetic sign-in accepted with exact PathBase redirect'
        $redirect=[uri]::new([uri]"$base/signin",$signIn.Location).AbsoluteUri
        Check ($redirect -eq "$base/designer") 'sign-in redirect resolves to same loopback host'
        $page=Request $signed $redirect;Check ($page.Status -eq 200 -and $page.Text.Contains('blazor.web.js')) 'authorized Blazor designer shell served (not interactive acceptance)'
        Check ($page.Text.Contains("<base href=`"$base/`"")) 'Blazor base href matches host and PathBase'
        $js=Request $signed "$base/_framework/blazor.web.js";Check ($js.Status -eq 200 -and $js.ContentType -match 'javascript') 'authenticated Blazor boot script available under PathBase'
        Check ((Request $signed "$base/designer" 'GET' $null @{Origin='http://example.invalid'}).Status -eq 403) 'cross-origin HTTP request denied'
        $s=Request $signed "$base/session";Check ($s.Status -eq 200 -and ($s.Text|ConvertFrom-Json).active) 'live session guard accepted'
        $af2=($s.Text|ConvertFrom-Json).requestToken
        Check ((Request $signed "$base/revoke" 'POST' @{__RequestVerificationToken=$af2}).Status -eq 204) 'session revoked'
        Check ((Request $signed "$base/designer").Status -eq 401) 'post-revoke designer request refused'
        Check ((Request $signed "$base/DXXRD" 'POST' @{}).Status -eq 401) 'post-revoke callback path request refused'
        "PASS: HTTP shell/pre-middleware guard only; actual designer interaction and native commands NOT accepted. Evidence: $output"
    } finally {if($null -ne $anonymous){$anonymous.Dispose()};if($null -ne $signed){$signed.Dispose()};if($null -ne $proc){if(-not $proc.HasExited){Stop-Process -Id $proc.Id -ErrorAction SilentlyContinue; $proc.WaitForExit(5000)|Out-Null};$proc.Dispose()}}
} finally {$env:DESIGNER_PROOF_ACK=$oldAck;$env:DESIGNER_PROOF_TOKEN=$oldToken;$env:DESIGNER_PROOF_PORT=$oldPort;$env:DESIGNER_PROOF_PATHBASE=$oldPath}
