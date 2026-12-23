[CmdletBinding()]
param([ValidateSet('Root','Subpath')][string]$Mode='Subpath',[ValidateRange(1024,65535)][int]$Port=5142)
$ErrorActionPreference='Stop'
$repo=(Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
if ((& git -C $repo branch --show-current).Trim() -ne 'main') { throw 'Reporting Phase 3B.2A targets main only.' }
$root=Join-Path $repo 'artifacts/reporting-gate0/designer-host'
$hostDll=Join-Path $root 'host-build-v2/ReportingDesignerHostProof.dll'
if(-not (Test-Path -LiteralPath $hostDll)){throw 'Build the isolated host proof first.'}
$project=Join-Path $PSScriptRoot 'ReportingDesignerBrowserProof.csproj'
$cache=Join-Path $env:USERPROFILE '.nuget/packages'
& dotnet restore $project --source $cache --disable-parallel -p:NuGetAudit=false -v:minimal
if($LASTEXITCODE -ne 0){throw 'Local Playwright restore failed.'}
& dotnet build $project --no-restore -v:minimal -m:1 -nodeReuse:false -p:UseSharedCompilation=false
if($LASTEXITCODE -ne 0){throw 'Browser proof build failed.'}
$path=Join-Path $root ('browser-'+$Mode.ToLowerInvariant()+'-'+[Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $path | Out-Null
# Windows PowerShell must not turn native stderr into a terminating pipeline error.
$old=$ErrorActionPreference
try {
    $ErrorActionPreference='Continue'
    & dotnet (Join-Path $PSScriptRoot 'bin/Debug/net10.0/ReportingDesignerBrowserProof.dll') $hostDll $Mode $Port $path 2>&1 | Tee-Object -FilePath (Join-Path $path 'proof.log')
    $code=$LASTEXITCODE
} finally {$ErrorActionPreference=$old}
if($code -ne 0){throw "Browser proof failed. Evidence: $path"}
Write-Host "PASS: trusted real-browser lifecycle only; native security and production acceptance remain blocked. Evidence: $path"
