[CmdletBinding()]
param([switch]$ApprovedLocalScratch, [switch]$SchemaCandidate, [switch]$RecoveryCandidate)
$ErrorActionPreference = 'Stop'
if (-not $ApprovedLocalScratch) { throw 'Specify -ApprovedLocalScratch only with approval to create/drop a uniquely named synthetic database on local SQLEXPRESS.' }
if ($SchemaCandidate -and $RecoveryCandidate) { throw 'Choose one mode. RecoveryCandidate includes the schema proof and uses the SQL Express default backup directory; specify only with explicit approval.' }
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
if ((& git -C $repo branch --show-current).Trim() -ne 'main') { throw 'Reporting Phase 0 targets main only.' }
$project = Join-Path $PSScriptRoot 'ReportingSqlProof.csproj'
$out = Join-Path $repo 'artifacts/reporting-gate0'
New-Item -ItemType Directory -Path $out -Force | Out-Null
& dotnet restore $project --source (Join-Path $env:USERPROFILE '.nuget/packages') --packages (Join-Path $out 'sql-proof-packages') --disable-parallel --verbosity minimal -p:NuGetAudit=false
if ($LASTEXITCODE -ne 0) { throw 'Offline SQL proof restore failed. No database connection attempted.' }
& dotnet build $project --no-restore --verbosity minimal -m:1 -nodeReuse:false -p:UseSharedCompilation=false
if ($LASTEXITCODE -ne 0) { throw 'SQL proof build failed. No database connection attempted.' }
# Windows PowerShell 5.1 can turn redirected native stderr into terminating NativeCommandError
# when ErrorActionPreference=Stop. Wait for the proof process to exit (including its finally
# cleanup) and only then collect both streams and evaluate its actual exit code.
$dll = Join-Path $PSScriptRoot 'bin/Debug/net10.0/ReportingSqlProof.dll'
$prefix = if ($RecoveryCandidate) { 'sql-proof-recovery-candidate' } elseif ($SchemaCandidate) { 'sql-proof-schema-candidate' } else { 'sql-proof' }
$stdout = Join-Path $out "$prefix-stdout.log"
$stderr = Join-Path $out "$prefix-stderr.log"
$log = Join-Path $out "$prefix-result.log"
$proofArgs = @('"' + $dll + '"', '--approved-local-scratch')
if ($SchemaCandidate) { $proofArgs += '--schema-candidate' }
if ($RecoveryCandidate) { $proofArgs += '--recovery-candidate-default-backup' }
$process = Start-Process -FilePath (Get-Command dotnet -CommandType Application -ErrorAction Stop).Source `
    -ArgumentList $proofArgs `
    -WorkingDirectory $PSScriptRoot -WindowStyle Hidden -Wait -PassThru `
    -RedirectStandardOutput $stdout -RedirectStandardError $stderr
try {
    $result = $process.ExitCode
    # stdout shows all reported checks and cleanup; stderr records failures separately.
    @(Get-Content -LiteralPath $stdout; Get-Content -LiteralPath $stderr; "SQL proof exit code: $result") |
        Tee-Object -FilePath $log
    if ($result -ne 0) { throw "SQL proof failed or was blocked; inspect $log. Do not proceed to Phase 1." }
} finally { $process.Dispose() }
