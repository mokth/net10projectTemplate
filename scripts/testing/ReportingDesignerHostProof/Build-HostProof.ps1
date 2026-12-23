[CmdletBinding()]
param()
$ErrorActionPreference='Stop'
$repo=(Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
if ((& git -C $repo branch --show-current).Trim() -ne 'main') { throw 'Reporting Phase 3B.2A targets main only.' }
$project=Join-Path $PSScriptRoot 'ReportingDesignerHostProof.csproj'
$root=Join-Path $repo 'artifacts/reporting-gate0/designer-host'
$local=Join-Path $env:USERPROFILE '.nuget/packages'
$installed='C:\Program Files\DevExpress 26.1\Components\System\Components\Packages'
if (-not (Test-Path -LiteralPath $installed -PathType Container)) { throw 'DevExpress 26.1 package source missing.' }
$sources=@('--source',$local,'--source',$installed)
$oldFallback=$env:NUGET_FALLBACK_PACKAGES
try {
    $env:NUGET_FALLBACK_PACKAGES=$local
    foreach($cache in @((Join-Path $repo 'artifacts/reporting-gate0/designer-boundary/packages'),(Join-Path $repo 'artifacts/reporting-gate0/reporting-package-probe/packages'))){
        if(Test-Path -LiteralPath $cache -PathType Container){$sources+=@('--source',$cache);$env:NUGET_FALLBACK_PACKAGES+=";$cache"}
    }
    & dotnet restore $project --packages (Join-Path $root 'packages') @sources --disable-parallel -p:NuGetAudit=false -v:minimal -m:1
    if($LASTEXITCODE -ne 0){throw 'Offline restore failed.'}
    $assets=Get-Content (Join-Path $PSScriptRoot 'obj/project.assets.json') -Raw | ConvertFrom-Json
    $versions=@($assets.libraries.PSObject.Properties.Name | Where-Object {$_ -like 'DevExpress.*/*'})
    if('DevExpress.Blazor.Reporting.JSBasedControls/26.1.4' -notin $versions -or 'DevExpress.AspNetCore.Reporting/26.1.4' -notin $versions -or @($versions | Where-Object {$_ -notlike '*/26.1.4'}).Count -ne 0){throw 'Missing or mixed DevExpress versions.'}
    & dotnet build $project --no-restore -o (Join-Path $root 'host-build-v2') -v:minimal -m:1 -nodeReuse:false -p:UseSharedCompilation=false
    if($LASTEXITCODE -ne 0){throw 'Isolated designer host build failed.'}
    'PASS: isolated designer host build, exact package graph. No ERP integration or security acceptance.'
} finally {$env:NUGET_FALLBACK_PACKAGES=$oldFallback}
