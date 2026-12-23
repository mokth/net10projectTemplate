[CmdletBinding()]
param([switch]$ApprovedLocalScratch)
$ErrorActionPreference = 'Stop'
if (-not $ApprovedLocalScratch) { throw 'Explicit approval is required for the creation and cleanup of three separately named synthetic local SQL Express databases.' }
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
if ((& git -C $repo branch --show-current).Trim() -ne 'main') { throw 'Reporting Phase 3A.4 targets main only.' }
$project = Join-Path $repo 'ErpWeb.Tests/ErpWeb.Tests.csproj'
$logDir = Join-Path $repo 'artifacts/reporting-gate0'
New-Item -ItemType Directory -Force -Path $logDir | Out-Null
# Restore through the locally installed DevExpress 26.1.4 package source and the existing
# NuGet cache. No credentials, online feeds, or ERP database connection strings are used.
$localPackages = Join-Path $env:USERPROFILE '.nuget/packages'
$devExpressPackages = 'C:\Program Files\DevExpress 26.1\Components\System\Components\Packages'
$proofPackages = Join-Path $logDir 'reporting-package-probe/packages'
if (-not (Test-Path -LiteralPath $devExpressPackages -PathType Container)) { throw 'Installed DevExpress 26.1 package source missing.' }
$sources = @('--source', $localPackages, '--source', $devExpressPackages)
$oldFallback = $env:NUGET_FALLBACK_PACKAGES
$oldApproval = $env:ERP_REPORTING_PHASE2_SCRATCH
$oldPhase1 = $env:ERP_REPORTING_PHASE1_SCRATCH
$oldRepx = $env:ERP_REPORTING_PHASE2B_SCRATCH
$oldRights = $env:ERP_REPORTING_PHASE2B2_SCRATCH
$oldManagement = $env:ERP_REPORTING_PHASE2B2_MANAGEMENT_SCRATCH
try {
    $env:NUGET_FALLBACK_PACKAGES = $localPackages
    if (Test-Path -LiteralPath $proofPackages -PathType Container) {
        $sources += @('--source', $proofPackages)
        $env:NUGET_FALLBACK_PACKAGES += ";$proofPackages"
    }
    & dotnet restore $project --packages (Join-Path $logDir 'phase1-packages') @sources --disable-parallel -p:NuGetAudit=false -v:minimal -m:1
    if ($LASTEXITCODE -ne 0) { throw 'Offline restore failed; no database connection attempted.' }
    & dotnet build $project --no-restore -v:minimal -m:1 -nodeReuse:false -p:UseSharedCompilation=false
    if ($LASTEXITCODE -ne 0) { throw 'Build failed; no database connection attempted.' }
    $env:ERP_REPORTING_PHASE2_SCRATCH = 'APPROVED'
    $env:ERP_REPORTING_PHASE1_SCRATCH = 'APPROVED'
    $env:ERP_REPORTING_PHASE2B_SCRATCH = 'APPROVED'
    $env:ERP_REPORTING_PHASE2B2_SCRATCH = 'APPROVED'
    $env:ERP_REPORTING_PHASE2B2_MANAGEMENT_SCRATCH = 'APPROVED'
    $stdout = Join-Path $logDir 'phase3a-default-diagnostic-sql-stdout.log'
    $stderr = Join-Path $logDir 'phase3a-default-diagnostic-sql-stderr.log'
    $trxName = "phase3a-default-diagnostic-sql-$([Guid]::NewGuid().ToString('N')).trx"
    $args = @('test', ('"' + $project + '"'), '--no-build', '--no-restore', '--filter', '"FullyQualifiedName~ReportingPhase2RepxSqlTests|FullyQualifiedName~ReportingPhase2ViewSqlTests|FullyQualifiedName~ReportingPhase1SqlTests"', '--logger', '"console;verbosity=detailed"', '--logger', ('"trx;LogFileName=' + $trxName + '"'), '--results-directory', ('"' + $logDir + '"'))
    $proc=Start-Process -FilePath (Get-Command dotnet -CommandType Application).Source -ArgumentList $args -WindowStyle Hidden -Wait -PassThru -WorkingDirectory $repo -RedirectStandardOutput $stdout -RedirectStandardError $stderr
    try {
        $exit=$proc.ExitCode
        @(Get-Content -LiteralPath $stdout; Get-Content -LiteralPath $stderr; "Phase 3A.4 management, applicability and release regression proof exit code: $exit") | Tee-Object -FilePath (Join-Path $logDir 'phase3a-default-diagnostic-sql-result.log')
        if ($exit -ne 0) { throw 'Phase 3A.4 management, applicability and release regression proof failed or blocked. Do not activate real reporting or mark management accepted.' }
        $trxPath = Join-Path $logDir $trxName
        if (-not (Test-Path -LiteralPath $trxPath -PathType Leaf)) { throw 'No fresh TRX evidence; SQL proof not accepted.' }
        [xml]$trx=Get-Content -LiteralPath $trxPath -Raw
        $counters=$trx.TestRun.ResultSummary.Counters
        if ([int]$counters.executed -ne 3 -or [int]$counters.passed -ne 3 -or [int]$counters.failed -ne 0) { throw 'Expected exactly three executed and passed SQL proofs; skipped tests are not acceptance.' }
        if (-not (Select-String -LiteralPath $stdout -SimpleMatch 'PASS: actual management facade, exact scope/list' -Quiet)) { throw 'Management-specific assertions did not produce their success marker; no acceptance.' }
        if (-not (Select-String -LiteralPath $stdout -SimpleMatch 'PASS: actual management document prefix lookup, exact company format version' -Quiet)) { throw 'Actual-management document preview assertions did not produce their success marker; no acceptance.' }
        if (-not (Select-String -LiteralPath $stdout -SimpleMatch 'PASS: scoped published format clone and literal footer lifecycle' -Quiet)) { throw 'Clone and footer assertions did not produce their success marker; no acceptance.' }
        if (-not (Select-String -LiteralPath $stdout -SimpleMatch 'PASS: scoped default-format diagnostics' -Quiet)) { throw 'Default-format diagnostics did not produce their success marker; no acceptance.' }
        "PASS: verified three executed SQL proofs; evidence: $trxPath"
    } finally { $proc.Dispose() }
} finally {
    $env:NUGET_FALLBACK_PACKAGES=$oldFallback
    $env:ERP_REPORTING_PHASE2_SCRATCH=$oldApproval
    $env:ERP_REPORTING_PHASE1_SCRATCH=$oldPhase1
    $env:ERP_REPORTING_PHASE2B_SCRATCH=$oldRepx
    $env:ERP_REPORTING_PHASE2B2_SCRATCH=$oldRights
    $env:ERP_REPORTING_PHASE2B2_MANAGEMENT_SCRATCH=$oldManagement
}







