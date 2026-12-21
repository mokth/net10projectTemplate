[CmdletBinding()]
param([string]$Server = '.\SQLEXPRESS', [string]$UserId = 'sa', [ValidateSet("3","4","4A")][string]$Gate = "3")
$ErrorActionPreference = 'Stop'
$repoDirectory = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$runId = (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [Guid]::NewGuid().ToString('N').Substring(0,8)
$expected = if ($Gate -eq "3") { 4 } else { 1 }
$resultDirectory = Join-Path $PSScriptRoot ("evidence\gate$Gate-local-sql-$runId")
Push-Location -LiteralPath $repoDirectory
try {
    Write-Host "Building Gate $Gate extension SQL proofs (not the full suite)..."
    & dotnet build ErpWeb.Tests/ErpWeb.Tests.csproj -c Release -m:1 /nr:false -p:UseSharedCompilation=false -p:NuGetAudit=false -p:MSBuildEnableWorkloadResolver=false --ignore-failed-sources -v quiet
    if ($LASTEXITCODE -ne 0) { throw "Gate $Gate proof build failed." }
    Write-Host "$expected test(s) will create fresh, uniquely named Gate3_Extension_<GUID> databases on the local SQL instance."
    Write-Host 'No ERPWeb database or customer data is used. Tests remove only their verified owned scratch databases.'
    $securePassword = Read-Host "Password for SQL login '$UserId'" -AsSecureString
    $passwordPointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($securePassword)
    try {
        $connectionBuilder = New-Object System.Data.SqlClient.SqlConnectionStringBuilder
        $connectionBuilder.DataSource = $Server
        $connectionBuilder.InitialCatalog = 'master'
        $connectionBuilder.UserID = $UserId
        $connectionBuilder.Password = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($passwordPointer)
        $connectionBuilder.TrustServerCertificate = $true
        $connectionBuilder.ConnectTimeout = 10
        $env:ERP_EXTENSION_SQL_PROOF_CONNECTION = $connectionBuilder.ConnectionString
        & dotnet test ErpWeb.Tests/ErpWeb.Tests.csproj -c Release --no-build --no-restore --filter "FullyQualifiedName~ExtensionGate$($Gate)Sql" --logger "trx;LogFileName=gate$($Gate)-sql.trx" --results-directory $resultDirectory
        if ($LASTEXITCODE -ne 0) { throw "Gate $Gate SQL proof failed. Review the TRX; no acceptance is claimed." }
        $trxPath = Join-Path $resultDirectory "gate$($Gate)-sql.trx"
        if (!(Test-Path -LiteralPath $trxPath -PathType Leaf)) { throw "Gate $Gate TRX missing." }
        [xml]$trx = Get-Content -LiteralPath $trxPath -Raw
        $counters = $trx.TestRun.ResultSummary.Counters
        if ([int]$counters.total -ne $expected -or [int]$counters.passed -ne $expected -or [int]$counters.failed -ne 0 -or [int]$counters.notExecuted -ne 0) {
            throw "Gate $Gate expected exactly $expected actual pass(es), not skipped or undiscovered tests. Check $trxPath."
        }
        Write-Host "PASS - $expected Gate $Gate SQL proof test(s) executed; owned scratch cleanup completed. Evidence: $trxPath"
        Write-Host 'This is focused evidence, not browser/IIS, full regression, CJ or customer activation approval.'
    }
    finally {
        Remove-Item Env:\ERP_EXTENSION_SQL_PROOF_CONNECTION -ErrorAction SilentlyContinue
        if ($connectionBuilder) { $connectionBuilder.Clear() }
        [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($passwordPointer)
        $securePassword.Dispose()
    }
}
finally { Pop-Location }
