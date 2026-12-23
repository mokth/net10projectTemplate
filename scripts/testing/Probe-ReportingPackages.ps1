[CmdletBinding()]
param(
    # Omit to use the workstation's configured, authorized NuGet feeds.
    [string[]] $LocalSource
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$branch = (& git -C $repo branch --show-current).Trim()
if ($LASTEXITCODE -ne 0 -or $branch -ne 'main') {
    throw 'Reporting Phase 0 targets main only.'
}

# This is a dependency probe only. It does not edit any ERP project or connect to a DB.
$probe = Join-Path $repo 'artifacts\reporting-gate0\reporting-package-probe'
New-Item -ItemType Directory -Force -Path $probe | Out-Null
$project = Join-Path $probe 'ReportingPackageProbe.csproj'
@'
<Project Sdk="Microsoft.NET.Sdk.Web">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <NuGetAudit>false</NuGetAudit>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="DevExpress.Blazor" Version="[26.1.4]" />
    <PackageReference Include="DevExpress.Blazor.Reporting.Viewer" Version="[26.1.4]" />
    <PackageReference Include="DevExpress.Blazor.Reporting.JSBasedControls" Version="[26.1.4]" />
  </ItemGroup>
</Project>
'@ | Set-Content -LiteralPath $project -Encoding utf8

$packages = Join-Path $probe 'packages'
$arguments = @('restore', $project, '--packages', $packages, '--disable-parallel', '--verbosity', 'minimal')
foreach ($source in $LocalSource) {
    if (-not (Test-Path -LiteralPath $source -PathType Container)) {
        throw 'LocalSource must be an existing package directory, not a URL or credential.'
    }
    $arguments += @('--source', (Resolve-Path -LiteralPath $source).Path)
}

Write-Host 'Probing exact DevExpress Reporting 26.1.4 dependencies (isolated, no ERP changes)...'
Push-Location $repo
try {
    # Suppress raw NuGet output because private package-source URLs can contain credentials.
    # Record only numeric diagnostic codes and exact package presence.
    $oldPreference = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $output = (& dotnet @arguments 2>&1 | Out-String)
        $restoreExit = $LASTEXITCODE
    }
    finally { $ErrorActionPreference = $oldPreference }
    $codes = [regex]::Matches($output, '\bNU\d{4}\b') | ForEach-Object Value | Sort-Object -Unique
    # NuGet may resolve packages from an installed read-only fallback folder rather than
    # copying them into --packages. Validate the actual restored assets graph and physical
    # package location, not just the isolated global-packages directory.
    $assetsPath = Join-Path $probe 'obj\project.assets.json'
    $viewer = $false
    $designer = $false
    $blazor = $false
    $mixed = $true
    if ($restoreExit -eq 0 -and (Test-Path -LiteralPath $assetsPath -PathType Leaf)) {
        $assets = Get-Content -LiteralPath $assetsPath -Raw | ConvertFrom-Json
        $folders = @($assets.packageFolders.PSObject.Properties.Name)
        function Test-ExactResolvedPackage([string] $id) {
            $entry = $assets.libraries.PSObject.Properties["$id/26.1.4"]
            if (-not $entry -or $entry.Value.type -ne 'package') { return $false }
            foreach ($folder in $folders) {
                $directory = Join-Path $folder $entry.Value.path
                $nuspec = Join-Path $directory ($id.ToLowerInvariant() + '.nuspec')
                if (Test-Path -LiteralPath $nuspec -PathType Leaf) { return $true }
            }
            return $false
        }
        $viewer = Test-ExactResolvedPackage 'DevExpress.Blazor.Reporting.Viewer'
        $designer = Test-ExactResolvedPackage 'DevExpress.Blazor.Reporting.JSBasedControls'
        $blazor = Test-ExactResolvedPackage 'DevExpress.Blazor'
        $mixed = @($assets.libraries.PSObject.Properties.Name | Where-Object {
            $_ -like 'DevExpress.*/*' -and $_ -notlike '*/26.1.4'
        }).Count -gt 0
    }
    $summary = @(
        "Restore exit code: $restoreExit"
        "NuGet diagnostic codes: $($codes -join ', ')"
        "Exact Blazor resolved and physically available: $blazor"
        "Exact native Reporting Viewer resolved and physically available: $viewer"
        "Exact JS reporting controls resolved and physically available: $designer"
        "Mixed DevExpress package version detected or graph not verified: $mixed"
        'This probe does NOT verify licensing, secure rendering, callbacks, SQL Server, or IIS.'
    )
    $summary | Set-Content -LiteralPath (Join-Path $probe 'restore-summary.txt') -Encoding utf8
    $summary | Write-Host
    if ($restoreExit -ne 0 -or -not $blazor -or -not $viewer -or -not $designer -or $mixed) { exit 1 }
    exit 0
}
finally { Pop-Location }
