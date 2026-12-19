[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$StandardDirectory,
    [Parameter(Mandatory=$true)][string]$GroupDirectory,
    [Parameter(Mandatory=$true)][string]$ResultPath
)
$ErrorActionPreference = 'Stop'
$standard = (Resolve-Path -LiteralPath $StandardDirectory).ProviderPath
$group = (Resolve-Path -LiteralPath $GroupDirectory).ProviderPath
if ($standard -eq $group) { throw 'Publish outputs must be separate directories.' }
$sampleName = 'ErpWeb.Extensions.SampleGroup'
$unsafeName = 'ErpWeb.Extensions.TestFixtures.Unsafe'
foreach ($directory in @($standard, $group)) {
    foreach ($name in @('ErpWeb.Extensions.Host.dll','ErpWeb.Extensions.Abstractions.dll','ErpWeb.deps.json')) {
        if (-not (Test-Path -LiteralPath (Join-Path $directory $name))) { throw "Missing published file: $name" }
    }
    if (Get-ChildItem -LiteralPath $directory -Recurse -File | Where-Object Name -Like "$unsafeName*") {
        throw 'Unsafe metadata fixture was included in the application publish output.'
    }
}
if (Get-ChildItem -LiteralPath $standard -Recurse -File | Where-Object { $_.FullName -like "*$sampleName*" -or $_.Name -like 'foundation-probe*' }) {
    throw 'Standard publish contains sample customer code/assets.'
}
foreach ($file in Get-ChildItem -LiteralPath $standard -Recurse -File | Where-Object Extension -In @('.json','.css')) {
    if ([IO.File]::ReadAllText($file.FullName).Contains($sampleName)) {
        throw 'Standard dependency/static asset manifests contain the sample customer package.'
    }
}
if (-not (Test-Path -LiteralPath (Join-Path $group "$sampleName.dll"))) { throw 'Group package DLL is absent.' }
if (-not ([IO.File]::ReadAllText((Join-Path $group 'ErpWeb.deps.json')).Contains($sampleName))) { throw 'Group dependency manifest is missing the sample package.' }
if (-not (Get-ChildItem -LiteralPath $group -Recurse -File | Where-Object Name -EQ 'foundation-probe.css')) { throw 'Group static asset is absent.' }
if (-not (Get-ChildItem -LiteralPath $group -Recurse -File | Where-Object Name -Like "$sampleName*.css")) { throw 'Group scoped CSS bundle is absent.' }
$hashes = @()
foreach ($name in @('ErpWeb.Core.dll','ErpWeb.Model.dll','ErpWeb.UI.dll','ErpWeb.Extensions.Abstractions.dll','ErpWeb.Extensions.Host.dll')) {
    $standardHash = (Get-FileHash -LiteralPath (Join-Path $standard $name) -Algorithm SHA256).Hash
    $groupHash = (Get-FileHash -LiteralPath (Join-Path $group $name) -Algorithm SHA256).Hash
    if ($standardHash -ne $groupHash) { throw "Shared assembly differs between publish modes: $name" }
    $hashes += [ordered]@{ assembly = $name; sha256 = $standardHash; identical = $true }
}
$result = [ordered]@{
    standardContainsCustomerPackage = $false
    groupContainsSamplePackageAndAssets = $true
    unsafeFixturePublished = $false
    sharedAssemblies = $hashes
    sampleAssemblySha256 = (Get-FileHash -LiteralPath (Join-Path $group "$sampleName.dll") -Algorithm SHA256).Hash
    scope = 'Published filesystem/dependency/static-asset checks only; no browser, database or IIS execution.'
}
[IO.File]::WriteAllText([IO.Path]::GetFullPath($ResultPath), ($result | ConvertTo-Json -Depth 5), [Text.UTF8Encoding]::new($false))
Write-Output 'PASS - standard/group publish isolation, sample assets, shared assembly identity and unsafe fixture exclusion.'
