[CmdletBinding()]
param(
    [string]$Server = 'mokth\SQLEXPRESS',
    [string]$SqlUser = 'sa',
    [switch]$SelfTest
)
$ErrorActionPreference = 'Stop'
$gate0Root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$gate0Project = Join-Path $PSScriptRoot 'sql-proofs\Gate0.SqlProofs.csproj'
$gate0Dll = Join-Path $PSScriptRoot 'sql-proofs\bin\Release\net10.0\Gate0.SqlProofs.dll'
$gate0Evidence = Join-Path $PSScriptRoot 'evidence'
$gate0Stamp = [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss') + '-' + [Guid]::NewGuid().ToString('N').Substring(0,8)
$gate0Result = Join-Path $gate0Evidence ("local-sql-result-" + $gate0Stamp + '.json')
$gate0Log = Join-Path $gate0Evidence ("local-sql-run-" + $gate0Stamp + '.log')
$gate0BuildLog = Join-Path $gate0Evidence ("local-sql-build-" + $gate0Stamp + '.log')
$gate0EnvironmentNames = @('GATE0_LOCAL_SERVER','GATE0_LOCAL_USER','GATE0_LOCAL_PASSWORD','GATE0_LOCAL_SOURCE_HEAD')
$gate0PreviousEnvironment = @{}
foreach ($gate0Name in $gate0EnvironmentNames) { $gate0PreviousEnvironment[$gate0Name] = [Environment]::GetEnvironmentVariable($gate0Name,'Process') }
$gate0Exit = 1
Push-Location $gate0Root
try {
    New-Item -ItemType Directory -Force -Path $gate0Evidence | Out-Null
    Write-Host 'Checking the source baseline...'
    & python (Join-Path $PSScriptRoot 'collect-source-evidence.py')
    if ($LASTEXITCODE -ne 0) { throw 'Production source differs from the reviewed Gate 0 baseline. No SQL tests were started.' }
    Write-Host 'Building the isolated SQL proof runner (no full regression suite)...'
    & dotnet build $gate0Project -c Release --no-restore -m:1 /nr:false -p:UseSharedCompilation=false -p:MSBuildEnableWorkloadResolver=false -v minimal *> $gate0BuildLog
    if ($LASTEXITCODE -ne 0) {
        Get-Content -LiteralPath $gate0BuildLog -Tail 15
        throw "Build failed. See $gate0BuildLog. No SQL tests were started."
    }
    if ($SelfTest) {
        & dotnet $gate0Dll --self-test
        $gate0Exit = $LASTEXITCODE
    } else {
        Write-Host ''
        Write-Host 'This runner creates a NEW Gate0_Extension_<random ID> database on your local SQL instance.'
        Write-Host 'It does not open or modify ERPWeb. It removes only its own scratch database and test files.'
        Write-Host 'A SQL login permitted to create/drop the scratch database is required.'
        $gate0Secret = Read-Host ("Password for SQL login '" + $SqlUser + "'") -AsSecureString
        $gate0Bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($gate0Secret)
        try { [Environment]::SetEnvironmentVariable('GATE0_LOCAL_PASSWORD',[Runtime.InteropServices.Marshal]::PtrToStringBSTR($gate0Bstr),'Process') }
        finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($gate0Bstr) }
        [Environment]::SetEnvironmentVariable('GATE0_LOCAL_SERVER',$Server,'Process')
        [Environment]::SetEnvironmentVariable('GATE0_LOCAL_USER',$SqlUser,'Process')
        $gate0Head = (& git rev-parse HEAD).Trim()
        [Environment]::SetEnvironmentVariable('GATE0_LOCAL_SOURCE_HEAD',$gate0Head,'Process')
        Write-Host 'Running bounded SQL proofs. Expected file-failure warnings are captured by the fixture.'
        # Windows PowerShell 5 can represent redirected native stderr as ErrorRecord. Do not
        # abort the child pipeline before its guarded database cleanup/final result completes.
        $ErrorActionPreference = 'Continue'
        & dotnet $gate0Dll --result $gate0Result 2>&1 | Tee-Object -FilePath $gate0Log
        $gate0Exit = $LASTEXITCODE
        $ErrorActionPreference = 'Stop'
        Write-Host ''
        Write-Host ("Result file: " + $gate0Result)
        Write-Host ("Run log: " + $gate0Log)
        if ($gate0Exit -eq 0) { Write-Host 'SQL proofs completed. Gate 0/IIS acceptance and later implementation gates still need review.' -ForegroundColor Green }
        else { Write-Host 'A proof or cleanup failed. Send the result JSON for review; do not rerun blindly if cleanup is incomplete.' -ForegroundColor Yellow }
    }
} catch {
    Write-Host $_.Exception.Message -ForegroundColor Red
    $gate0Exit = 1
} finally {
    foreach ($gate0Name in $gate0EnvironmentNames) { [Environment]::SetEnvironmentVariable($gate0Name,$gate0PreviousEnvironment[$gate0Name],'Process') }
    if ($null -ne $gate0Secret) { $gate0Secret.Dispose() }
    Pop-Location
}
exit $gate0Exit
