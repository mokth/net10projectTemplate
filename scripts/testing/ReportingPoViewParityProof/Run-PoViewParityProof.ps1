[CmdletBinding()]
param([switch]$RunSql, [switch]$UseSqlAuthentication, [switch]$RunLayoutSchema, [switch]$RunLayoutStore)

$ErrorActionPreference = 'Stop'
if ($UseSqlAuthentication -and -not $RunSql) { throw 'SQL authentication is only for the explicit disposable SQL proof.' }
if ($RunLayoutSchema -and -not $RunSql) { throw 'Layout schema proof requires the explicit disposable SQL mode.' }
if ($RunLayoutStore -and (-not $RunSql -or $RunLayoutSchema)) { throw 'The independent layout store proof requires -RunSql and does not repeat the PO/PDF run.' }
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
if ((& git -C $repo branch --show-current).Trim() -ne 'main') {
    throw 'This Phase 0 evidence runner targets main only.'
}
$project = Join-Path $PSScriptRoot 'ReportingPoViewParityProof.csproj'
$out = Join-Path $repo ('artifacts/reporting-phase0-current/po-sql-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $out | Out-Null
$cache = Join-Path $env:USERPROFILE '.nuget/packages'
$installed = 'C:\Program Files\DevExpress 26.1\Components\System\Components\Packages'
if (-not (Test-Path -LiteralPath $cache -PathType Container) -or
    -not (Test-Path -LiteralPath $installed -PathType Container)) {
    throw 'The existing offline ERP NuGet and DevExpress package sources are required.'
}
& dotnet restore $project --source $cache --source $installed --disable-parallel -p:NuGetAudit=false -v:minimal -m:1 2>&1 |
    Tee-Object -FilePath (Join-Path $out 'restore.log')
if ($LASTEXITCODE -ne 0) { throw "Restore failed. Evidence: $out" }
& dotnet build $project --no-restore -v:minimal -m:1 -nodeReuse:false -p:UseSharedCompilation=false 2>&1 |
    Tee-Object -FilePath (Join-Path $out 'build.log')
if ($LASTEXITCODE -ne 0) { throw "Build failed. Evidence: $out" }
$dll = Join-Path $PSScriptRoot 'bin/Debug/net10.0/ReportingPoViewParityProof.dll'
$mode = if ($RunSql) { '--disposable-sql' } else { '--offline' }
if ($RunSql) {
    if (-not $RunLayoutStore) { $extractor = Get-Command pdftotext -CommandType Application -ErrorAction Stop }
    Write-Host 'Creating and dropping ONLY a fresh random RptPoPhase0_* database on local SQLEXPRESS.'
    Write-Host 'No connection to ERPWeb, customer databases, production schema, or existing test databases.'
}
$oldAck = $env:ERPWEB_PO_REPORT_PROOF_ACK
$oldAuth = $env:ERPWEB_PO_REPORT_PROOF_SQL_AUTH
$oldPassword = $env:ERPWEB_PO_REPORT_PROOF_SQL_PASSWORD
$oldLayout = $env:ERPWEB_REPORT_LAYOUT_SCHEMA_PROOF
$oldStore = $env:ERPWEB_REPORT_LAYOUT_STORE_PROOF
try {
    if ($RunSql) { $env:ERPWEB_PO_REPORT_PROOF_ACK = 'CREATE_DROP_DISPOSABLE_ONLY' }
    $env:ERPWEB_PO_REPORT_PROOF_SQL_AUTH = if ($UseSqlAuthentication) { 'SA' } else { $null }
    $env:ERPWEB_REPORT_LAYOUT_SCHEMA_PROOF = if ($RunLayoutSchema) { 'RUN_SCRATCH_ONLY' } else { $null }
    $env:ERPWEB_REPORT_LAYOUT_STORE_PROOF = if ($RunLayoutStore) { 'RUN_SCRATCH_ONLY' } else { $null }
    if ($UseSqlAuthentication -and [string]::IsNullOrEmpty($oldPassword)) {
        $secret = Read-Host 'Local SQL Express sa password (not saved)' -AsSecureString
        $ptr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secret)
        try { $env:ERPWEB_PO_REPORT_PROOF_SQL_PASSWORD = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($ptr) }
        finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($ptr); $secret.Dispose() }
    }
    $oldAction = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Continue'
        & dotnet $dll $mode $repo $out 2>&1 | ForEach-Object { $_.ToString() } | Tee-Object -FilePath (Join-Path $out 'proof.log')
        $proofExit = $LASTEXITCODE
    } finally { $ErrorActionPreference = $oldAction }
    if ($proofExit -ne 0) { throw "Proof did not pass. Evidence: $out" }
}
finally {
    $env:ERPWEB_PO_REPORT_PROOF_ACK = $oldAck
    $env:ERPWEB_PO_REPORT_PROOF_SQL_AUTH = $oldAuth
    $env:ERPWEB_PO_REPORT_PROOF_SQL_PASSWORD = $oldPassword
    $env:ERPWEB_REPORT_LAYOUT_SCHEMA_PROOF = $oldLayout
    $env:ERPWEB_REPORT_LAYOUT_STORE_PROOF = $oldStore
}

if (-not $RunSql) {
    Write-Host "OFFLINE ONLY: no SQL or actual PDF acceptance. Evidence: $out"
    return
}
if ($RunLayoutStore) {
    $schema = Get-Content -LiteralPath (Join-Path $out 'layout-schema.json') -Raw | ConvertFrom-Json
    $store = Get-Content -LiteralPath (Join-Path $out 'layout-store.json') -Raw | ConvertFrom-Json
    if (@($schema.checks).Count -ne 17 -or @($store.checks).Count -lt 20) { throw "Incomplete layout store acceptance evidence. Evidence: $out" }
    Write-Host "PASS: disposable layout schema and actual version-store SQL proof. No production deployment. Evidence: $out"
    return
}
$parity = Get-Content -LiteralPath (Join-Path $out 'parity.json') -Raw | ConvertFrom-Json
if (-not $parity.unchangedPoRows -or @($parity.baseline).Count -ne 4 -or @($parity.corrected).Count -ne 4) {
    throw "Missing complete comparison evidence. Evidence: $out"
}
if (-not $parity.guardedUpgrade.driftRejected -or -not $parity.guardedUpgrade.reviewUnchanged -or
    -not $parity.guardedUpgrade.preservedViewObjectId -or -not $parity.guardedUpgrade.idempotent) {
    throw "Missing guarded upgrade acceptance evidence. Evidence: $out"
}
if ($RunLayoutSchema) {
    $layoutEvidence = Get-Content -LiteralPath (Join-Path $out 'layout-schema.json') -Raw | ConvertFrom-Json
    if (@($layoutEvidence.checks).Count -lt 15) { throw "Missing layout schema proof evidence. Evidence: $out" }
}
$culture = [Globalization.CultureInfo]::InvariantCulture
foreach ($case in @($parity.baseline) + @($parity.corrected)) {
    foreach ($variant in @('Provider','View')) {
        $file = if ($variant -eq 'Provider') { $case.ProviderFile } else { $case.ViewFile }
        if ($file -notmatch '^(released|candidate)-(inclusive-rev1|mixed-partial-rev2|other-branch|other-company)-(provider|view)\.pdf$') {
            throw 'Unexpected PDF proof filename.'
        }
        $pdf = Join-Path $out $file
        $txt = [IO.Path]::ChangeExtension($pdf, '.txt')
        & $extractor.Source -layout $pdf $txt
        if ($LASTEXITCODE -ne 0) { throw "PDF extraction failed: $file" }
        $text = Get-Content -LiteralPath $txt -Raw
        $totals = if ($variant -eq 'Provider') { $case.Provider } else { $case.View }
        $required = @(
            'PO No:\s+PO-PHASE0-DEMO',
            ('Revision:\s+' + [regex]::Escape([string]$case.Revision) + '(?:\s|$)'),
            'Currency:\s+MYR',
            ('Gross:\s+' + [regex]::Escape(([decimal]$totals.Gross).ToString('N2', $culture)) + '(?:\s|$)'),
            ('Tax:\s+' + [regex]::Escape(([decimal]$totals.Taxes).ToString('N2', $culture)) + '(?:\s|$)'),
            ('Total:\s+' + [regex]::Escape(([decimal]$totals.Total).ToString('N2', $culture)) + '(?:\s|$)'),
            'Page 1 of 1'
        )
        for ($i = 1; $i -le [int]$case.Lines; $i++) {
            $required += ('(?m)^\s*' + $i + '\s+ITEM' + $i + '\s+Synthetic item ' + $i + '\s+PCS\s+')
        }
        foreach ($pattern in $required) {
            if ($text -notmatch $pattern) { throw "PDF assertion failed: $file. Evidence: $out" }
        }
        "PASS: extracted exact PO identity, revision, line identities, totals, currency and page number: $file" |
            Tee-Object -FilePath (Join-Path $out 'pdf-assertions.log') -Append
    }
}
Write-Host "PASS: disposable SQL view correction, actual PO read service/provider and PDF text proof. No production deployment. Evidence: $out"
