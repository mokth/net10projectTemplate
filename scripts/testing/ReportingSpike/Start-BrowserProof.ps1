[CmdletBinding()]
param([ValidateSet('Root','Subpath')][string]$Mode = 'Subpath', [int]$Port = 5098, [switch]$Build)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
if ((& git -C $repo branch --show-current).Trim() -ne 'main') { throw 'Reporting Phase 0 targets main only.' }
if ($Build) {
    & dotnet build (Join-Path $PSScriptRoot 'ReportingSpike.csproj') --no-restore --verbosity minimal -m:1 -nodeReuse:false -p:UseSharedCompilation=false
    if ($LASTEXITCODE -ne 0) { throw 'ReportingSpike build failed. Stop the previous standalone host before retrying.' }
}
$dll = Join-Path $PSScriptRoot 'bin/Debug/net10.0/ReportingSpike.dll'
if (-not (Test-Path -LiteralPath $dll)) { throw 'Restore/build ReportingSpike according to README.md first.' }
$envBefore=$env:ASPNETCORE_ENVIRONMENT
$pathBefore=$env:SPIKE_PATHBASE
try {
    $env:ASPNETCORE_ENVIRONMENT='Development'
    $env:SPIKE_PATHBASE=if($Mode -eq 'Subpath') { '/erpweb' } else { '' }
    $url = "http://127.0.0.1:$Port$env:SPIKE_PATHBASE/spike/signin"
    $evidence = Join-Path $repo 'artifacts/reporting-gate0/browser'
    New-Item -ItemType Directory -Path $evidence -Force | Out-Null
    $log = Join-Path $evidence ("interactive-{0}-{1}.log" -f $Mode,(Get-Date -Format 'yyyyMMdd-HHmmss'))
    Write-Host "Synthetic identities only. Open $url in Chrome. Ctrl+C to stop."
    Write-Host "Synthetic server log: $log"
    Push-Location $PSScriptRoot
    # Normal user console: keep live output and save it. Native stderr must not
    # terminate the PowerShell pipeline before the host finishes shutting down.
    try {
        $ErrorActionPreference='Continue'
        & dotnet $dll --urls "http://127.0.0.1:$Port" 2>&1 | ForEach-Object { $_.ToString() } | Tee-Object -FilePath $log
    } finally { $ErrorActionPreference='Stop'; Pop-Location }
} finally {
    $env:ASPNETCORE_ENVIRONMENT=$envBefore
    $env:SPIKE_PATHBASE=$pathBefore
}
