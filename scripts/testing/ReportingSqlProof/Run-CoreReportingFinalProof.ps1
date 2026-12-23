[CmdletBinding()]
param([switch]$ApprovedLocalScratch)
$ErrorActionPreference='Stop'
$repo=(Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
if ((& git -C $repo branch --show-current).Trim() -ne 'main') { throw 'Core reporting acceptance targets main only.' }
$logRoot=Join-Path $repo 'artifacts/reporting-gate0'
$run=Join-Path $logRoot ('core-final-'+[Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $run | Out-Null
$out=Join-Path $run 'build'
$project=Join-Path $repo 'ErpWeb.Tests/ErpWeb.Tests.csproj'
$local=Join-Path $env:USERPROFILE '.nuget/packages'
$dx='C:\Program Files\DevExpress 26.1\Components\System\Components\Packages'
$probe=Join-Path $logRoot 'reporting-package-probe/packages'
if (!(Test-Path -LiteralPath $dx -PathType Container)) { throw 'Installed DevExpress package source missing.' }
$sources=@('--source',$local,'--source',$dx)
$variables=@('NUGET_FALLBACK_PACKAGES','ERP_REPORTING_PHASE1_SCRATCH','ERP_REPORTING_PHASE2_SCRATCH','ERP_REPORTING_PHASE2B_SCRATCH','ERP_REPORTING_PHASE2B2_SCRATCH','ERP_REPORTING_PHASE2B2_MANAGEMENT_SCRATCH')
$old=@{}
foreach($v in $variables){$old[$v]=[Environment]::GetEnvironmentVariable($v,'Process')}
function Invoke-ProofTest([string]$filter,[string]$name){
    $stdout=Join-Path $run ($name+'.stdout.log');$stderr=Join-Path $run ($name+'.stderr.log')
    $trxName=$name+'.trx';$trxPath=Join-Path $run $trxName
    $args=@('test',('"'+$project+'"'),'--artifacts-path',('"'+$out+'"'),'--no-build','--no-restore','--filter',('"'+$filter+'"'),'--logger','"console;verbosity=detailed"','--logger',('"trx;LogFileName='+$trxName+'"'),'--results-directory',('"'+$run+'"'))
    $proc=Start-Process -FilePath (Get-Command dotnet -CommandType Application).Source -ArgumentList $args -WindowStyle Hidden -Wait -PassThru -WorkingDirectory $repo -RedirectStandardOutput $stdout -RedirectStandardError $stderr
    try {
        Get-Content -LiteralPath $stdout | Out-Host
        Get-Content -LiteralPath $stderr | Out-Host
        if($proc.ExitCode -ne 0 -or !(Test-Path -LiteralPath $trxPath)){throw "Proof failed or blocked: $name; see $run"}
        [xml]$trx=Get-Content -LiteralPath $trxPath -Raw
        return $trx
    } finally {$proc.Dispose()}
}
try {
    # Always clear inherited SQL approval for the ordinary regression run.
    foreach($v in ($variables|Select-Object -Skip 1)){[Environment]::SetEnvironmentVariable($v,$null,'Process')}
    $env:NUGET_FALLBACK_PACKAGES=$local
    if(Test-Path -LiteralPath $probe -PathType Container){$sources+=@('--source',$probe);$env:NUGET_FALLBACK_PACKAGES+=";$probe"}
    Write-Host "Offline restore and isolated build: $run"
    & dotnet restore $project --artifacts-path $out --packages (Join-Path $logRoot 'phase1-packages') @sources --disable-parallel -p:NuGetAudit=false -v:minimal -m:1
    if($LASTEXITCODE -ne 0){throw 'Offline restore failed; no database attempted.'}
    & dotnet build $project --artifacts-path $out --no-restore -v:minimal -m:1 -nodeReuse:false -p:UseSharedCompilation=false
    if($LASTEXITCODE -ne 0){throw 'Build failed; no database attempted.'}
    $trx=Invoke-ProofTest 'FullyQualifiedName~Reporting|FullyQualifiedName~AccessRight' 'core-nonsql'
    $c=$trx.TestRun.ResultSummary.Counters
    # This VSTest adapter writes notExecuted=0 in summary counters even for skipped
    # cases. Verify the real individual result outcomes and names, not that counter.
    $skipped=@($trx.TestRun.Results.UnitTestResult|Where-Object {$_.outcome -eq 'NotExecuted'})
    $scratchSkipped=@($skipped|Where-Object {$_.testName -match 'ReportingPhase(1Sql|2RepxSql|2ViewSql)Tests\.'})
    if([int]$c.failed -ne 0 -or [int]$c.passed -lt 110 -or [int]$c.executed -ne [int]$c.passed -or $skipped.Count -ne 3 -or $scratchSkipped.Count -ne 3){throw 'Expected at least 110 passes and exactly three explicitly skipped scratch SQL cases; no acceptance.'}
    $production=@($trx.TestRun.Results.UnitTestResult|Where-Object {$_.testName -match 'ExplicitProductionCoreOptInMapsOnlyApprovedRoutesAndHasLiveKillSwitch' -and $_.outcome -eq 'Passed'})
    if($production.Count -ne 3){throw 'Production opt-in regression not fully executed.'}
    Write-Host "PASS: non-SQL regression. Passed=$($c.passed); SQL skipped=$($skipped.Count)."
    if(!$ApprovedLocalScratch){Write-Host "SQL acceptance NOT RUN. Evidence: $run";return}
    foreach($v in ($variables|Select-Object -Skip 1)){[Environment]::SetEnvironmentVariable($v,'APPROVED','Process')}
    $trx=Invoke-ProofTest 'FullyQualifiedName~ReportingPhase2RepxSqlTests|FullyQualifiedName~ReportingPhase2ViewSqlTests|FullyQualifiedName~ReportingPhase1SqlTests' 'core-sql'
    $c=$trx.TestRun.ResultSummary.Counters
    if([int]$c.executed -ne 3 -or [int]$c.passed -ne 3 -or [int]$c.failed -ne 0){throw 'Exactly three executed and passed SQL tests required.'}
    foreach($marker in @('PASS: actual management facade, exact scope/list','PASS: actual management document prefix lookup, exact company format version','PASS: scoped published format clone and literal footer lifecycle','PASS: scoped default-format diagnostics','PASS: actual SQL view + pinned REPX + controlled PDF','PASS: actual Phase 1 store lifecycle')){
        if(!(Select-String -LiteralPath (Join-Path $run 'core-sql.stdout.log') -SimpleMatch $marker -Quiet)){throw "SQL acceptance marker missing: $marker"}
    }
    Write-Host "PASS: all three disposable SQL proofs executed; evidence: $run. No production deployment authorized."
} finally {
    foreach($v in $variables){[Environment]::SetEnvironmentVariable($v,$old[$v],'Process')}
}
