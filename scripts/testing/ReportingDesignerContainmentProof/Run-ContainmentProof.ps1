[CmdletBinding()]
param(
    [ValidateSet('SelfTest','Preflight','Containment')][string]$Mode='Preflight',
    [string]$ApprovedLocalImageId
)
$ErrorActionPreference='Stop'
$repo=(Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
if ((& git -C $repo branch --show-current).Trim() -ne 'main') { throw 'Reporting Phase 3B.2B targets main only.' }
$project=Join-Path $PSScriptRoot 'ReportingDesignerContainmentProof.csproj'
$runId=[Guid]::NewGuid().ToString('N')
$path=Join-Path $repo "artifacts/reporting-gate0/designer-containment/$runId"
New-Item -ItemType Directory -Force -Path $path | Out-Null
Write-Host "Containment evidence: $path"
function Record([string]$message){ $message | Tee-Object -FilePath (Join-Path $path 'status.log') -Append }
function Require([bool]$ok,[string]$message){if(-not $ok){throw $message}}
$cache=Join-Path $env:USERPROFILE '.nuget/packages'
& dotnet restore $project --source $cache --disable-parallel -p:NuGetAudit=false -v:minimal
Require ($LASTEXITCODE -eq 0) 'Offline probe restore failed.'
& dotnet build $project --no-restore -v:minimal -m:1 -nodeReuse:false -p:UseSharedCompilation=false
Require ($LASTEXITCODE -eq 0) 'Probe build failed.'
$dll=Join-Path $PSScriptRoot 'bin/Debug/net10.0/ReportingDesignerContainmentProof.dll'
& dotnet $dll self-test | Tee-Object -FilePath (Join-Path $path 'self-test.log')
Require ($LASTEXITCODE -eq 0) 'Containment policy self-test failed.'
if($Mode -eq 'SelfTest'){Record 'SELF-TEST ONLY: no actual containment accepted.';return}

# Do not start Docker Desktop, install WSL, change machine policy, pull an image,
# or contact a remote daemon. Only an already-running local Linux engine is eligible.
$docker=Get-Command docker.exe -CommandType Application -ErrorAction SilentlyContinue
if($null -eq $docker){Record 'BLOCKED: Docker CLI not installed.';throw 'No containment accepted.'}
function DockerResult([string[]]$arguments){
    $old=$ErrorActionPreference;$ErrorActionPreference='Continue'
    try{$out=@(& $docker.Source @arguments 2>&1 | ForEach-Object {$_.ToString()});return @{Code=$LASTEXITCODE;Lines=$out}}
    finally{$ErrorActionPreference=$old}
}
$ctxResult=DockerResult @('context','show')
if($ctxResult.Code -ne 0 -or $ctxResult.Lines.Count -ne 1 -or $ctxResult.Lines[0] -notmatch '^[a-zA-Z0-9_.-]+$'){
    Record 'BLOCKED: no valid local Docker context.';throw 'No containment accepted.'
}
$context=$ctxResult.Lines[0].Trim()
$endpoint=DockerResult @('context','inspect',$context,'--format','{{.Endpoints.docker.Host}}')
if($endpoint.Code -ne 0 -or $endpoint.Lines.Count -ne 1 -or $endpoint.Lines[0] -notin @('npipe:////./pipe/dockerDesktopLinuxEngine','npipe:////./pipe/docker_engine')){
    Record 'BLOCKED: Docker context is not an approved local named-pipe endpoint.';throw 'No containment accepted.'
}
$prefix=@('--context',$context)
function LocalDocker([string[]]$arguments){DockerResult ($prefix+$arguments)}
$server=LocalDocker @('version','--format','{{.Server.Os}}')
$server.Lines | Set-Content -LiteralPath (Join-Path $path 'engine-preflight.log')
if($server.Code -ne 0 -or $server.Lines.Count -ne 1 -or $server.Lines[0].Trim() -ne 'linux'){
    Record 'BLOCKED: local Linux Docker engine is not reachable or not Linux. No native or containment probe was run.'
    throw 'No containment accepted. Review engine-preflight.log.'
}
Record 'PASS: local Linux Docker engine reachable (not containment evidence).'
if($Mode -eq 'Preflight'){Record 'PREFLIGHT ONLY: no actual containment accepted.';return}
Require ($ApprovedLocalImageId -cmatch '^sha256:[0-9a-f]{64}$') 'Containment requires a reviewed, already-local immutable .NET 10 Linux runtime image ID.'
$image=LocalDocker @('image','inspect',$ApprovedLocalImageId,'--format','{{.Id}} {{.Os}}')
Require ($image.Code -eq 0 -and $image.Lines.Count -eq 1 -and $image.Lines[0].Trim() -ceq "$ApprovedLocalImageId linux") 'Approved image is absent or not Linux; no image will be pulled.'

# Stage only the no-dependency .NET probe and a synthetic marker. Never mount
# source, NuGet feeds, ERP settings, user directories, sockets or host data.
$stage=Join-Path $path 'probe-stage'
New-Item -ItemType Directory -Path $stage | Out-Null
foreach($name in @('ReportingDesignerContainmentProof.dll','ReportingDesignerContainmentProof.deps.json','ReportingDesignerContainmentProof.runtimeconfig.json')){
    Copy-Item -LiteralPath (Join-Path (Split-Path -Parent $dll) $name) -Destination $stage
}
'REPORTING_SYNTHETIC_READ_ONLY_CANARY' | Set-Content -LiteralPath (Join-Path $stage 'read-only-canary.txt') -Encoding ascii -NoNewline
$markerHash=(Get-FileHash -LiteralPath (Join-Path $stage 'read-only-canary.txt') -Algorithm SHA256).Hash
$id=$null;$attached=$null;$success=$false;$cleaned=$false
try {
    $create=LocalDocker @('create','--pull=never','--name',("wincom-rpt-containment-"+$runId),
        '--label',("wincom.reporting-proof="+$runId),'--network','none','--read-only','--user','65532:65532',
        '--cap-drop','ALL','--security-opt','no-new-privileges=true','--pids-limit','128',
        '--memory','512m','--memory-swap','512m','--cpus','1','--ipc','none','--cgroupns','private',
        '--tmpfs','/tmp:rw,noexec,nosuid,nodev,size=64m','--restart','no','--no-healthcheck',
        '--log-driver','local','--log-opt','max-size=1m','--log-opt','max-file=2',
        '--entrypoint','dotnet',$ApprovedLocalImageId,'/proof/ReportingDesignerContainmentProof.dll','probe')
    $create.Lines | Set-Content -LiteralPath (Join-Path $path 'create.log')
    # Capture only our returned container ID; never stop or remove a guessed name.
    $ids=@($create.Lines | Where-Object {$_ -cmatch '^[0-9a-f]{64}$'})
    if($ids.Count -eq 1){$id=$ids[0]}
    Require ($create.Code -eq 0 -and $null -ne $id) 'Container creation failed or did not return an exact ID.'
    $inspect=LocalDocker @('inspect','--type','container',$id)
    Require ($inspect.Code -eq 0) 'Could not inspect created container.'
    $inspectPath=Join-Path $path 'inspect-before.json'
    $inspect.Lines | Set-Content -LiteralPath $inspectPath -Encoding utf8
    & dotnet $dll validate $inspectPath $id $ApprovedLocalImageId | Tee-Object -FilePath (Join-Path $path 'policy.log')
    Require ($LASTEXITCODE -eq 0) 'Created container did not satisfy policy; it will NOT start.'
    # Copy into the stopped container layer. /proof is not a bind mount and is
    # covered by the read-only root filesystem on container startup.
    $copied=LocalDocker @('cp',$stage,"${id}:/proof")
    $copied.Lines | Set-Content -LiteralPath (Join-Path $path 'copy.log')
    Require ($copied.Code -eq 0) 'Staging into the stopped container failed; it will NOT start.'
    $attached=Start-Process -FilePath $docker.Source -ArgumentList @('--context',$context,'start','--attach',$id) `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $path 'probe-stdout.log') -RedirectStandardError (Join-Path $path 'probe-stderr.log') -PassThru
    Require ($attached.WaitForExit(30000)) 'Hard timeout reached; disposable container must be removed.'
    $attached.Refresh()
    Require ($attached.ExitCode -eq 0) 'Container probe process failed.'
    $after=LocalDocker @('inspect','--type','container',$id)
    Require ($after.Code -eq 0) 'Could not confirm container exit state.'
    $afterPath=Join-Path $path 'inspect-after.json'
    $after.Lines | Set-Content -LiteralPath $afterPath -Encoding utf8
    & dotnet $dll validate $afterPath $id $ApprovedLocalImageId
    Require ($LASTEXITCODE -eq 0) 'Post-run inspection failed containment policy.'
    $state=($after.Lines -join "`n" | ConvertFrom-Json)[0].State
    Require ($state.Status -eq 'exited' -and $state.ExitCode -eq 0 -and -not $state.OOMKilled -and -not $state.Running) 'Container did not complete cleanly.'
    $log=Get-Content -LiteralPath (Join-Path $path 'probe-stdout.log') -Raw
    Require ($log.Contains('PASS: in-container harmless containment probes')) 'Missing actual in-container probe completion marker.'
    Require ((Get-FileHash -LiteralPath (Join-Path $stage 'read-only-canary.txt') -Algorithm SHA256).Hash -eq $markerHash) 'Host staging marker changed.'
    $success=$true
} finally {
    if($null -ne $id){
        $remove=LocalDocker @('rm','--force',$id)
        $remove.Lines | Set-Content -LiteralPath (Join-Path $path 'cleanup.log')
        $cleaned=$remove.Code -eq 0 -and $remove.Lines -contains $id
        if(-not $cleaned){Record "BLOCKED: cleanup of exact disposable container $id was not confirmed."}
    }
    if($null -ne $attached){if(-not $attached.HasExited){Stop-Process -Id $attached.Id -ErrorAction SilentlyContinue};$attached.Dispose()}
}
Require ($success -and $cleaned) 'Actual harmless containment probe or cleanup not accepted.'
Record 'PASS: harmless containment baseline only. Native designer adversarial testing and ERP deployment remain NOT APPROVED.'
