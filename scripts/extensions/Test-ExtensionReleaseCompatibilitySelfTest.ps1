[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$EvidenceDirectory)
$ErrorActionPreference='Stop'
$root=[IO.Path]::GetFullPath($EvidenceDirectory)
if (Test-Path -LiteralPath $root) { throw 'Choose a new evidence directory.' }
$null=New-Item -ItemType Directory -Path $root
$compare=Join-Path $PSScriptRoot 'Test-ExtensionRuleReleaseCompatibility.ps1'
function Write-Json([string]$name,$value) {
    $path=Join-Path $root $name
    [IO.File]::WriteAllText($path,($value|ConvertTo-Json -Depth 12),[Text.UTF8Encoding]::new($false))
    return $path
}
function Manifest([string]$name,[int]$schema,[string]$version,[int]$behavior,[string]$so,[string]$po,[string]$hash=('A'*64)) {
    $p=[ordered]@{ extensionId='wincom.test'; packageVersion=$version; assemblyName='Fixture'; assemblyVersion='1.0.0.0'; assemblySha256=$hash; hostContractVersion=1
        settings=@(); rules=@([ordered]@{ruleId='so.reference';label='Reference';behaviorVersion=$behavior;documentKind='SalesOrder';requiredHeaderField='Ref1'})
        pages=@([ordered]@{pageId='so-entry';menuCode='SA_SO';label='Entry';behaviorVersion=$behavior;componentType='Fixture.Entry';screenKind='ENTRY'}) }
    if ($so) {$p.fieldCatalogueSha256=(Get-FileHash -LiteralPath $so).Hash}
    if ($po) {$p.poFieldCatalogueSha256=(Get-FileHash -LiteralPath $po).Hash}
    Write-Json $name ([ordered]@{schemaVersion=$schema;hostContractVersion=1;packages=@($p)})
}
function Field([string]$name,[string]$kind,[int]$version,[string]$label='Reference') {
    # -InputObject style preserves a one-element array in Windows PowerShell too.
    $path=Join-Path $root $name
    [IO.File]::WriteAllText($path,(ConvertTo-Json -InputObject @([ordered]@{fieldId='reference';label=$label;kind=$kind;behaviorVersion=$version}) -Depth 8),[Text.UTF8Encoding]::new($false))
    return $path
}
$count=0
function Check([string]$name,[hashtable]$argsMap,[string]$expectedError='') {
    $errorText=''
    try { & $compare @argsMap | Out-Null } catch { $errorText=$_.Exception.Message }
    if ($expectedError) {
        if ($errorText -notlike "*$expectedError*") { throw "FAIL $name : expected '$expectedError', got '$errorText'." }
    } elseif ($errorText) { throw "FAIL $name : $errorText" }
    $script:count++
    Write-Output "PASS $name"
}
$so1=Field 'so1.json' 'Text' 1
$so2=Field 'so2.json' 'Text' 2
$po1=Field 'po1.json' 'Text' 1
$po2=Field 'po2.json' 'Text' 2
$poKind=Field 'po-kind.json' 'Boolean' 2
$poSame=Field 'po-same.json' 'Text' 1 'Changed label'
$m1=Manifest 'schema1.json' 1 '1.0.0' 1
$m2=Manifest 'schema2.json' 2 '1.1.0' 1 $so1
$m3=Manifest 'schema3.json' 3 '1.2.0' 2 $so1 $po1
$m4=Manifest 'schema3-next.json' 3 '1.3.0' 3 $so2 $po2 ('B'*64)
$mBad=Manifest 'schema3-kind-change.json' 3 '1.3.0' 3 $so2 $poKind
$mSame=Manifest 'schema3-same-version.json' 3 '1.2.0' 3 $so2 $po2
$mSameBehavior=Manifest 'schema3-same-behavior.json' 3 '1.3.0' 2 $so1 $poSame
$mMissing=Manifest 'schema3-no-po.json' 3 '1.3.0' 3 $so2
$review=Write-Json 'review.json' ([ordered]@{reviewer='Synthetic release owner';reason='Reviewed exact offline synthetic artifacts only.';previousManifestSha256=(Get-FileHash $m3).Hash;currentManifestSha256=(Get-FileHash $mSameBehavior).Hash})
$base=@{PreviousManifestPath=$m3;PreviousSoFieldCataloguePath=$so1;PreviousPoFieldCataloguePath=$po1}
Check 'schema1 unchanged' @{PreviousManifestPath=$m1;CurrentManifestPath=$m1}
Check 'schema1 to 2' @{PreviousManifestPath=$m1;CurrentManifestPath=$m2;CurrentSoFieldCataloguePath=$so1}
Check 'schema2 to 3' @{PreviousManifestPath=$m2;CurrentManifestPath=$m3;PreviousSoFieldCataloguePath=$so1;CurrentSoFieldCataloguePath=$so1;CurrentPoFieldCataloguePath=$po1}
Check 'schema3 both catalogues forward' ($base+@{CurrentManifestPath=$m4;CurrentSoFieldCataloguePath=$so2;CurrentPoFieldCataloguePath=$po2;ResultPath=(Join-Path $root 'compatibility-result.json')})
Check 'missing catalogue' ($base+@{CurrentManifestPath=$m3;CurrentSoFieldCataloguePath=$so1}) 'exact reviewed po-field catalogue'
Check 'wrong digest' ($base+@{CurrentManifestPath=$m3;CurrentSoFieldCataloguePath=$so2;CurrentPoFieldCataloguePath=$po1}) 'digest mismatch'
Check 'field kind reuse' ($base+@{CurrentManifestPath=$mBad;CurrentSoFieldCataloguePath=$so2;CurrentPoFieldCataloguePath=$poKind}) 'field kind cannot change'
Check 'same version digest change' ($base+@{CurrentManifestPath=$mSame;CurrentSoFieldCataloguePath=$so2;CurrentPoFieldCataloguePath=$po2}) 'new package version'
Check 'missing PO declaration' ($base+@{CurrentManifestPath=$mMissing;CurrentSoFieldCataloguePath=$so2}) 'schema and catalogue'
Check 'same behavior change requires review' ($base+@{CurrentManifestPath=$mSameBehavior;CurrentSoFieldCataloguePath=$so1;CurrentPoFieldCataloguePath=$poSame}) 'review is required'
Check 'exact reviewed behavior change' ($base+@{CurrentManifestPath=$mSameBehavior;CurrentSoFieldCataloguePath=$so1;CurrentPoFieldCataloguePath=$poSame;ApprovedChangeRecordPath=$review})
Check 'downgrade behavior' @{PreviousManifestPath=$m4;PreviousSoFieldCataloguePath=$so2;PreviousPoFieldCataloguePath=$po2;CurrentManifestPath=$m3;CurrentSoFieldCataloguePath=$so1;CurrentPoFieldCataloguePath=$po1} 'cannot decrease'
$stale=Write-Json 'stale-review.json' ([ordered]@{reviewer='Synthetic release owner';reason='Reviewed a different prior manifest.';previousManifestSha256=('A'*64);currentManifestSha256=(Get-FileHash $mSameBehavior).Hash})
Check 'stale review rejected' ($base+@{CurrentManifestPath=$mSameBehavior;CurrentSoFieldCataloguePath=$so1;CurrentPoFieldCataloguePath=$poSame;ApprovedChangeRecordPath=$stale}) 'does not match'
Write-Output "PASS $count compatibility checks. Synthetic fixtures only; no customer release approval."
