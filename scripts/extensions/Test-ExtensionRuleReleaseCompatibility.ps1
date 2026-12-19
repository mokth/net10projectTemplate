[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$PreviousManifestPath,
    [Parameter(Mandatory=$true)][string]$CurrentManifestPath,
    [string]$ApprovedChangeRecordPath,
    [string]$PreviousSoFieldCataloguePath,
    [string]$CurrentSoFieldCataloguePath,
    [string]$PreviousPoFieldCataloguePath,
    [string]$CurrentPoFieldCataloguePath,
    [string]$ResultPath
)
# Offline metadata comparison only. Runtime registry independently verifies real compiled
# package, resources, allowlist and all catalogue contracts. This is not a signature service.
$ErrorActionPreference = 'Stop'
function Digest([string]$path) { (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToUpperInvariant() }
function Read-Json([string]$path, [long]$maxBytes) {
    $file = Get-Item -LiteralPath $path
    if ($file.PSIsContainer -or $file.Length -le 0 -or $file.Length -gt $maxBytes) { throw 'Invalid release artifact size.' }
    [IO.File]::ReadAllText($file.FullName)
}
function Positive-Version($value) {
    if ($null -eq $value -or "$value" -notmatch '^[1-9][0-9]*$' -or [decimal]$value -gt [int]::MaxValue) { throw 'Invalid behavior version.' }
    return [int]$value
}
function Put-Contract($entries, [string]$key, $version, $contract, [string]$assembly, [string]$kind) {
    if ($entries.ContainsKey($key)) { throw "Duplicate release identity: $key" }
    $entries[$key] = [ordered]@{ Version=$version; Contract=($contract | ConvertTo-Json -Compress -Depth 8); Assembly=$assembly; Kind=$kind }
}
function Read-Fields($entries, $package, [string]$kind, $digest, [string]$path) {
    if ($null -eq $digest) {
        if ($path) { throw "Unexpected $kind catalogue without a declared digest." }
        return
    }
    if ($digest -notmatch '^[0-9A-Fa-f]{64}$' -or -not $path) { throw "The exact reviewed $kind catalogue is required." }
    # Hash and parse the same byte snapshot, not a second read of a mutable file.
    $file = Get-Item -LiteralPath $path
    if ($file.PSIsContainer -or $file.Length -le 0 -or $file.Length -gt 65536) { throw "Invalid $kind catalogue size." }
    $bytes = [IO.File]::ReadAllBytes($file.FullName)
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $actual = ([BitConverter]::ToString($sha.ComputeHash($bytes))).Replace('-','') } finally { $sha.Dispose() }
    if ($actual -ne $digest) { throw "$kind catalogue digest mismatch." }
    $json = ([Text.UTF8Encoding]::new($false,$true).GetString($bytes)).TrimStart([char]0xFEFF).Trim()
    if (-not $json.StartsWith('[') -or -not $json.EndsWith(']')) { throw "$kind catalogue is not a JSON array." }
    $fields = @($json | ConvertFrom-Json)
    if ($fields.Count -lt 1 -or $fields.Count -gt 12) { throw "Invalid $kind catalogue count." }
    foreach ($f in $fields) {
        if ($null -eq $f -or $f.fieldId -cnotmatch '^[a-z][a-z0-9-]{0,59}$' -or $f.kind -cnotin @('Text','Boolean','Date','Decimal') -or
            [string]::IsNullOrWhiteSpace($f.label) -or $f.label.Length -gt 100) { throw "Invalid $kind field identity or kind." }
        $version = Positive-Version $f.behaviorVersion
        $length = if ($null -eq $f.maxLength) { 200 } else { [int]$f.maxLength }
        if ($length -lt 1 -or $length -gt 200 -or ($f.kind -ne 'Decimal' -and ($null -ne $f.minimum -or $null -ne $f.maximum))) { throw "Invalid $kind field bounds." }
        $contract = [ordered]@{ fieldId=$f.fieldId; label=$f.label; kind=$f.kind; behaviorVersion=$version; maxLength=$length; minimum=$f.minimum; maximum=$f.maximum }
        Put-Contract $entries "$($package.extensionId)/$kind/$($f.fieldId)" $version $contract $package.assemblySha256.ToUpperInvariant() $f.kind
    }
}
function Read-Release([string]$path, [string]$soPath, [string]$poPath) {
    $file=Get-Item -LiteralPath $path
    if ($file.PSIsContainer -or $file.Length -le 0 -or $file.Length -gt 1048576) { throw 'Invalid release manifest size.' }
    $bytes=[IO.File]::ReadAllBytes($file.FullName)
    $sha=[Security.Cryptography.SHA256]::Create()
    try { $hash=([BitConverter]::ToString($sha.ComputeHash($bytes))).Replace('-','') } finally { $sha.Dispose() }
    $manifest=([Text.UTF8Encoding]::new($false,$true).GetString($bytes)).TrimStart([char]0xFEFF) | ConvertFrom-Json
    if ($manifest.schemaVersion -notin @(1,2,3) -or $manifest.hostContractVersion -ne 1 -or
        $null -eq $manifest.packages -or $manifest.packages -isnot [array] -or $manifest.packages.Count -gt 1) { throw 'Unsupported release manifest contract.' }
    if ($manifest.packages.Count -eq 0 -and ($manifest.schemaVersion -ne 1 -or $soPath -or $poPath)) { throw 'Empty release must use schema 1 without catalogues.' }
    $entries = @{}
    $package = $null
    foreach ($p in $manifest.packages) {
        if ($p.extensionId -cnotmatch '^[a-z][a-z0-9-]*(\.[a-z][a-z0-9-]*)*$' -or $p.extensionId.Length -gt 80 -or
            $p.packageVersion -cnotmatch '^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$' -or $p.packageVersion.Length -gt 40 -or
            [string]::IsNullOrWhiteSpace($p.assemblyName) -or [string]::IsNullOrWhiteSpace($p.assemblyVersion) -or
            $p.assemblySha256 -notmatch '^[0-9A-Fa-f]{64}$' -or $p.hostContractVersion -ne 1) { throw 'Invalid package release fingerprint.' }
        if (($manifest.schemaVersion -eq 1 -and ($null -ne $p.fieldCatalogueSha256 -or $null -ne $p.poFieldCatalogueSha256)) -or
            ($manifest.schemaVersion -eq 2 -and ($null -eq $p.fieldCatalogueSha256 -or $null -ne $p.poFieldCatalogueSha256)) -or
            ($manifest.schemaVersion -eq 3 -and $null -eq $p.poFieldCatalogueSha256)) { throw 'Manifest schema and catalogue declarations do not match.' }
        $package=[ordered]@{ ExtensionId=$p.extensionId; PackageVersion=$p.packageVersion; AssemblyName=$p.assemblyName; AssemblyVersion=$p.assemblyVersion;
            AssemblySha256=$p.assemblySha256.ToUpperInvariant(); SoSha256=([string]$p.fieldCatalogueSha256).ToUpperInvariant(); PoSha256=([string]$p.poFieldCatalogueSha256).ToUpperInvariant() }
        foreach ($setting in $p.settings) {
            if ([string]::IsNullOrWhiteSpace($setting.key)) { throw 'Invalid release setting identity.' }
            $contract=[ordered]@{ key=$setting.key; label=$setting.label; kind=$setting.kind; defaultValue=$setting.defaultValue;
                maxLength=$(if ($null -eq $setting.maxLength) {200} else {[int]$setting.maxLength}); choices=@($setting.choices | Where-Object { $null -ne $_ }) }
            Put-Contract $entries "$($p.extensionId)/setting/$($setting.key)" 1 $contract '' 'Setting'
        }
        foreach ($r in $p.rules) {
            if ([string]::IsNullOrWhiteSpace($r.ruleId)) { throw 'Invalid release rule identity.' }
            $version=Positive-Version $r.behaviorVersion
            $contract=[ordered]@{ ruleId=$r.ruleId; label=$r.label; behaviorVersion=$version; documentKind=$r.documentKind; requiredHeaderField=$r.requiredHeaderField;
                priority=$(if ($null -eq $r.priority) {100} else {[int]$r.priority}) }
            Put-Contract $entries "$($p.extensionId)/rule/$($r.ruleId)" $version $contract $package.AssemblySha256 'Rule'
        }
        foreach ($page in $p.pages) {
            if ([string]::IsNullOrWhiteSpace($page.pageId)) { throw 'Invalid release page identity.' }
            $version=Positive-Version $page.behaviorVersion
            $contract=[ordered]@{ pageId=$page.pageId; menuCode=$page.menuCode; label=$page.label; behaviorVersion=$version; componentType=$page.componentType;
                sortOrder=$(if ($null -eq $page.sortOrder) {9000} else {[int]$page.sortOrder}); screenKind=$(if ($page.screenKind) {$page.screenKind} else {'PAGE'}) }
            Put-Contract $entries "$($p.extensionId)/page/$($page.pageId)" $version $contract $package.AssemblySha256 'Page'
        }
        Read-Fields $entries $p 'so-field' $p.fieldCatalogueSha256 $soPath
        Read-Fields $entries $p 'po-field' $p.poFieldCatalogueSha256 $poPath
    }
    return @{ Hash=$hash; Schema=$manifest.schemaVersion; Package=$package; Entries=$entries }
}
$previous = Read-Release $PreviousManifestPath $PreviousSoFieldCataloguePath $PreviousPoFieldCataloguePath
$current = Read-Release $CurrentManifestPath $CurrentSoFieldCataloguePath $CurrentPoFieldCataloguePath
$reviewRequired = @()
if ($null -ne $previous.Package) {
    if ($null -eq $current.Package -or $previous.Package.ExtensionId -cne $current.Package.ExtensionId) { $reviewRequired += 'Package removed or replaced' }
    elseif ($previous.Package.PackageVersion -ceq $current.Package.PackageVersion) {
        if ($previous.Package.SoSha256 -ne $current.Package.SoSha256 -or $previous.Package.PoSha256 -ne $current.Package.PoSha256) { throw 'Catalogue digest changed: a new package version is required.' }
        if ($previous.Package.AssemblySha256 -ne $current.Package.AssemblySha256 -or $previous.Package.AssemblyName -cne $current.Package.AssemblyName -or
            $previous.Package.AssemblyVersion -cne $current.Package.AssemblyVersion) { $reviewRequired += 'Package assembly identity changed at the same package version' }
    }
}
foreach ($key in ($previous.Entries.Keys | Sort-Object)) {
    if (-not $current.Entries.ContainsKey($key)) { $reviewRequired += "$key removed"; continue }
    $old=$previous.Entries[$key]; $new=$current.Entries[$key]
    if ($new.Version -lt $old.Version) { throw "$key behavior version cannot decrease in a forward release." }
    if ($key -match '/(so|po)-field/' -and $old.Kind -cne $new.Kind) { throw "$key field kind cannot change in place; use a new stable field identity." }
    if ($old.Version -eq $new.Version -and ($old.Contract -cne $new.Contract -or $old.Assembly -ne $new.Assembly)) {
        $reviewRequired += "$key changed at the same behavior version"
    }
}
if ($reviewRequired.Count -gt 0) {
    if (-not $ApprovedChangeRecordPath) { throw ('Release-owner review is required: ' + ($reviewRequired -join '; ')) }
    $review = (Read-Json $ApprovedChangeRecordPath 1048576) | ConvertFrom-Json
    if ([string]::IsNullOrWhiteSpace($review.reviewer) -or [string]::IsNullOrWhiteSpace($review.reason) -or $review.reason.Length -lt 20 -or
        $review.previousManifestSha256 -ne $previous.Hash -or $review.currentManifestSha256 -ne $current.Hash) {
        throw 'The release-owner review record does not match these exact release artifacts.'
    }
}
if ($ResultPath) {
    # Create-only result avoids accidentally overwriting any release input.
    $full=[IO.Path]::GetFullPath($ResultPath)
    $result=[ordered]@{ outcome='PASS'; scope='Offline metadata comparison only'; previousManifestSha256=$previous.Hash; currentManifestSha256=$current.Hash;
        previousSchema=$previous.Schema; currentSchema=$current.Schema; previousPackage=$previous.Package; currentPackage=$current.Package;
        previousContracts=$previous.Entries; currentContracts=$current.Entries; reviewedChanges=$reviewRequired }
    $stream=[IO.File]::Open($full,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
    try { $writer=[IO.StreamWriter]::new($stream,[Text.UTF8Encoding]::new($false)); try { $writer.Write(($result | ConvertTo-Json -Depth 12)) } finally { $writer.Dispose() } }
    finally { $stream.Dispose() }
}
Write-Output "PASS - extension release compatibility reviewed ($($reviewRequired.Count) recorded changes)."
