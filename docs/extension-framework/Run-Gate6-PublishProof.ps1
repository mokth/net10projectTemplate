# Local output only. Run from repository root, not IIS or production.
$ErrorActionPreference='Stop'
$root=Join-Path (Get-Location).Path ('artifacts/extension-gate6-final-'+(Get-Date -Format 'yyyyMMdd-HHmmss'))
$null=New-Item -ItemType Directory -Path $root
$root | Set-Content docs/extension-framework/evidence/gate6-final-publish-root.txt
$source='C:\Users\User\.nuget\packages'
$shared=@('ErpWeb.Core.dll','ErpWeb.Model.dll','ErpWeb.UI.dll','ErpWeb.Extensions.Abstractions.dll','ErpWeb.Extensions.Host.dll')
$testBin='ErpWeb.Tests/bin/Release/net10.0'
function Invoke-Dotnet([string[]]$arguments) {
    & dotnet @arguments
    if ($LASTEXITCODE -ne 0) { throw ('dotnet failed: '+($arguments -join ' ')) }
}
try {
    foreach($graph in @(@{Name='standard';Property=''},@{Name='group';Property='GroupABC'})) {
        Invoke-Dotnet @('restore','ErpWeb/ErpWeb.csproj','-m:1','-nr:false','--disable-parallel',('-p:CustomerGroupPackage='+$graph.Property),'-p:NuGetAudit=false','--source',$source)
        Invoke-Dotnet @('publish','ErpWeb/ErpWeb.csproj','-c','Release','--no-restore','-m:1','-nr:false','-p:UseSharedCompilation=false',('-p:CustomerGroupPackage='+$graph.Property),'-o',(Join-Path $root $graph.Name))
    }
    & .\scripts\extensions\Test-CommercialPublishLayout.ps1 -StandardDirectory (Join-Path $root 'standard') -GroupDirectory (Join-Path $root 'group') -ResultPath (Join-Path $root 'layout-proof.json')
    $forbidden=@('ErpWeb.Extensions.TestFixtures.Fields','ErpWeb.Extensions.TestFixtures.PoFields','ErpWeb.Extensions.SampleGroup','ErpWeb.Extensions.TestFixtures.Unsafe')
    foreach($graph in 'standard','group'){
        foreach($file in Get-ChildItem -LiteralPath (Join-Path $root $graph) -File -Recurse) {
            foreach($name in $forbidden) {
                if ($file.FullName.Contains($name) -or ($file.Extension -in '.json','.css' -and [IO.File]::ReadAllText($file.FullName).Contains($name))) { throw "Synthetic fixture in $graph : $name" }
            }
        }
    }
    $hashes=foreach($name in $shared) {
        $test=(Get-FileHash -LiteralPath (Join-Path $testBin $name)).Hash
        $std=(Get-FileHash -LiteralPath (Join-Path (Join-Path $root 'standard') $name)).Hash
        $group=(Get-FileHash -LiteralPath (Join-Path (Join-Path $root 'group') $name)).Hash
        if ($test -ne $std -or $test -ne $group) { throw "Test/publish assembly mismatch: $name" }
        [ordered]@{assembly=$name;sha256=$test;identical=$true}
    }
    $hashes | ConvertTo-Json -Depth 4 | Set-Content (Join-Path $root 'test-shared-hashes.json')
    & .\scripts\extensions\New-ExtensionReleaseManifest.ps1 -AssemblyPath (Join-Path $root 'group/GroupABC.Customization.dll') -ExtensionId wincom.group-abc -PackageVersion 1.0.0 -PageDefinitionsPath .\GroupABC.Customization\pages.json -OutputPath (Join-Path $root 'manifest-proof.json')
    $manifest=Join-Path $root 'manifest-proof.json'
    & .\scripts\extensions\Test-ExtensionRuleReleaseCompatibility.ps1 -PreviousManifestPath $manifest -CurrentManifestPath $manifest -ResultPath (Join-Path $root 'manifest-compatibility-self.json')
    Write-Output 'PASS paired layout, test shared assembly hashes, fixture exclusion, actual schema-1 manifest comparison.'
} finally {
    Invoke-Dotnet @('restore','ErpWeb/ErpWeb.csproj','-m:1','-nr:false','--disable-parallel','-p:CustomerGroupPackage=','-p:NuGetAudit=false','--source',$source)
    Invoke-Dotnet @('build','ErpWeb/ErpWeb.csproj','-c','Release','--no-restore','-m:1','-nr:false','-p:UseSharedCompilation=false','-p:CustomerGroupPackage=')
    if ((Get-Content ErpWeb/bin/Release/net10.0/ErpWeb.deps.json -Raw) -match 'GroupABC.Customization|ErpWeb.Extensions.SampleGroup|ErpWeb.Extensions.TestFixtures') { throw 'Standard graph not restored.' }
    Write-Output 'PASS default Standard graph restored.'
}
