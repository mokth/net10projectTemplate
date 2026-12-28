[CmdletBinding()]
param(
    [switch]$RunSql,
    [switch]$UseSqlAuthentication,
    [ValidatePattern('^sha256:[0-9a-f]{64}$')][string]$ApprovedLocalImageId
)

# Local operator entry point for the still-pending Phase 0 infrastructure
# checks. Never start services, install packages, pull images, change machine
# policy, access ERPWeb, or assert Phase 0 approval based on these checks.
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
if ((& git -C $repo branch --show-current).Trim() -ne 'main') { throw 'Phase 0 targets main only.' }
$output = Join-Path $repo ('artifacts/reporting-phase0-current/local-gates-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $output | Out-Null
$results = [ordered]@{
    scope = 'Local Phase 0 prerequisites only; never production approval'
    utc = [DateTimeOffset]::UtcNow.ToString('o')
    commit = (& git -C $repo rev-parse HEAD).Trim()
    sqlAuthentication = $(if ($UseSqlAuthentication) { 'LOCAL_SA' } else { 'WINDOWS' })
    sqlIdentity = 'NOT_RUN'
    disposableSqlPdf = 'NOT_RUN'
    container = 'NOT_RUN'
    nativeWorker = 'PENDING_ACTUAL_ISOLATED_NATIVE_ACCEPTANCE'
    ownerFieldStatusPolicy = 'REQUIRES_OWNER_CONFIRMATION'
    phase0Accepted = $false
}

function Invoke-Logged([string]$exe, [string[]]$arguments, [string]$log) {
    $old = $ErrorActionPreference
    try {
        # A child diagnostic on stderr must not abort the independent checks.
        $ErrorActionPreference = 'Continue'
        $lines = @(& $exe @arguments 2>&1 | ForEach-Object { $_.ToString() })
        $code = $LASTEXITCODE
        $lines | Set-Content -LiteralPath (Join-Path $output $log) -Encoding utf8
        $lines | Out-Host
        return @{ Code = $code; Lines = $lines }
    } finally { $ErrorActionPreference = $old }
}

Write-Host "Evidence: $output"
Write-Host 'Read-only SQL identity preflight (master only).'
$sqlPassword = $null
if ($UseSqlAuthentication) {
    $sqlPassword = $env:ERPWEB_PO_REPORT_PROOF_SQL_PASSWORD
    if ([string]::IsNullOrEmpty($sqlPassword)) {
        $secret = Read-Host 'Local SQL Express sa password (not saved)' -AsSecureString
        $ptr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secret)
        try { $sqlPassword = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($ptr) }
        finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($ptr); $secret.Dispose() }
    }
    if ([string]::IsNullOrEmpty($sqlPassword)) { throw 'A password is required for explicit local SQL authentication.' }
}
$sqlcmd = Get-Command sqlcmd -CommandType Application -ErrorAction SilentlyContinue
if ($null -eq $sqlcmd) {
    $results.sqlIdentity = 'BLOCKED_SQLCMD_NOT_FOUND'
} else {
    $query = "SET NOCOUNT ON; SELECT CONCAT(CONVERT(nvarchar(128), SERVERPROPERTY('MachineName')), '|', CONVERT(nvarchar(128), SERVERPROPERTY('InstanceName')), '|', CONVERT(int, SERVERPROPERTY('EngineEdition')), '|', DB_NAME());"
    $loginArgs = if ($UseSqlAuthentication) { @('-U','sa') } else { @('-E') }
    $oldSqlcmdPassword = $env:SQLCMDPASSWORD
    try {
        if ($UseSqlAuthentication) { $env:SQLCMDPASSWORD = $sqlPassword }
        $identity = Invoke-Logged $sqlcmd.Source (@('-S','.\SQLEXPRESS') + $loginArgs + @('-C','-d','master','-l','5','-b','-h','-1','-W','-Q',$query)) 'sql-identity.log'
    } finally { $env:SQLCMDPASSWORD = $oldSqlcmdPassword }
    # Refuse other instances/editions/hosts. The actual SQL proof repeats this
    # identity check immediately before creating its own disposable database.
    $expected = "$([Environment]::MachineName)|SQLEXPRESS|4|master"
    $actual = @($identity.Lines | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    if ($identity.Code -eq 0 -and $actual.Count -eq 1 -and $actual[0] -ieq $expected) {
        $results.sqlIdentity = 'PASS_LOCAL_SQL_EXPRESS_MASTER'
    } else { $results.sqlIdentity = 'BLOCKED_CONNECTION_OR_IDENTITY' }
}

$powerShell = Join-Path $env:SystemRoot 'System32/WindowsPowerShell/v1.0/powershell.exe'
if ($RunSql) {
    if ($results.sqlIdentity -ne 'PASS_LOCAL_SQL_EXPRESS_MASTER') {
        $results.disposableSqlPdf = 'BLOCKED_SQL_PREREQUISITE'
    } else {
        $sqlProof = Join-Path $PSScriptRoot 'ReportingPoViewParityProof/Run-PoViewParityProof.ps1'
        $proofArgs = @('-NoProfile','-ExecutionPolicy','Bypass','-File',$sqlProof,'-RunSql')
        $oldPassword = $env:ERPWEB_PO_REPORT_PROOF_SQL_PASSWORD
        try {
            if ($UseSqlAuthentication) {
                $proofArgs += '-UseSqlAuthentication'
                $env:ERPWEB_PO_REPORT_PROOF_SQL_PASSWORD = $sqlPassword
            }
            $proof = Invoke-Logged $powerShell $proofArgs 'disposable-sql-proof.log'
        } finally { $env:ERPWEB_PO_REPORT_PROOF_SQL_PASSWORD = $oldPassword }
        $marker = 'PASS: disposable SQL view correction, actual PO read service/provider and PDF text proof. No production deployment.'
        if ($proof.Code -eq 0 -and @($proof.Lines | Where-Object { $_.StartsWith($marker, [StringComparison]::Ordinal) }).Count -eq 1) {
            $results.disposableSqlPdf = 'PASS_DISPOSABLE_SQL_PDF_PROOF_REVIEW_EVIDENCE'
        } else { $results.disposableSqlPdf = 'BLOCKED_OR_FAILED_REVIEW_LOG' }
    }
} else { $results.disposableSqlPdf = 'PENDING_EXPLICIT_RUNSQL' }
$sqlPassword = $null

Write-Host 'Checking already available local Linux Docker engine; no engine startup or image pull.'
$containmentScript = Join-Path $PSScriptRoot 'ReportingDesignerContainmentProof/Run-ContainmentProof.ps1'
$containmentArgs = @('-NoProfile','-ExecutionPolicy','Bypass','-File',$containmentScript)
if ($ApprovedLocalImageId) {
    $containmentArgs += @('-Mode','Containment','-ApprovedLocalImageId',$ApprovedLocalImageId)
    $containmentMarker = 'PASS: harmless containment baseline only. Native designer adversarial testing and ERP deployment remain NOT APPROVED.'
    $containerPass = 'PASS_HARMLESS_BASELINE_ONLY_REVIEW_EVIDENCE'
} else {
    $containmentArgs += @('-Mode','Preflight')
    $containmentMarker = 'PREFLIGHT ONLY: no actual containment accepted.'
    $containerPass = 'PASS_ENGINE_PREFLIGHT_ONLY_NEED_APPROVED_IMAGE'
}
$container = Invoke-Logged $powerShell $containmentArgs 'container-preflight.log'
if ($container.Code -eq 0 -and @($container.Lines | Where-Object { $_.Trim() -ceq $containmentMarker }).Count -eq 1) {
    $results.container = $containerPass
} else { $results.container = 'BLOCKED_OR_FAILED_REVIEW_LOG' }

$results | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $output 'summary.json') -Encoding utf8
$results | Format-Table -AutoSize | Out-Host
Write-Host "Evidence: $output"
Write-Host 'NOT PHASE 0 ACCEPTANCE. Actual native worker security and owner policy remain separate gates.'
if ($results.sqlIdentity -ne 'PASS_LOCAL_SQL_EXPRESS_MASTER' -or
    ($RunSql -and $results.disposableSqlPdf -ne 'PASS_DISPOSABLE_SQL_PDF_PROOF_REVIEW_EVIDENCE') -or
    $results.container -eq 'BLOCKED_OR_FAILED_REVIEW_LOG') { exit 1 }
exit 0
