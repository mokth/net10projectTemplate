[CmdletBinding()]
param()
$ErrorActionPreference='Stop'
$repo=(Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
if ((& git -C $repo branch --show-current).Trim() -ne 'main') { throw 'Reporting designer handoff proof targets main only.' }
$project=Join-Path $PSScriptRoot 'ReportingDesignerHandoffProof.csproj'
$evidence=Join-Path $repo ('artifacts/reporting-gate0/designer-handoff/'+[Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $evidence | Out-Null
$cache=Join-Path $env:USERPROFILE '.nuget/packages'
& dotnet restore $project --source $cache --disable-parallel -p:NuGetAudit=false -v:minimal
if($LASTEXITCODE -ne 0){throw 'Offline handoff restore failed.'}
& dotnet build $project --no-restore -v:minimal -m:1 -nodeReuse:false -p:UseSharedCompilation=false
if($LASTEXITCODE -ne 0){throw 'Handoff build failed.'}
$old=$ErrorActionPreference
try {
    $ErrorActionPreference='Continue'
    & dotnet (Join-Path $PSScriptRoot 'bin/Debug/net10.0/ReportingDesignerHandoffProof.dll') 2>&1 | Tee-Object -FilePath (Join-Path $evidence 'proof.log')
    $code=$LASTEXITCODE
} finally {$ErrorActionPreference=$old}
if($code -ne 0){throw "Disconnected handoff proof failed. Evidence: $evidence"}
Write-Host "PASS: disconnected synthetic handoff only; containment and production security NOT proven. Evidence: $evidence"
