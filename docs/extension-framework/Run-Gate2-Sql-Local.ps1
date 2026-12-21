[CmdletBinding()]
param([string]$Server = '.\SQLEXPRESS', [string]$UserId = 'sa')
$ErrorActionPreference = 'Stop'
$repoDirectory = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
Push-Location -LiteralPath $repoDirectory
try {
    Write-Host 'Building the focused extension SQL proof (no full regression suite)...'
    & dotnet build ErpWeb.Tests/ErpWeb.Tests.csproj -c Release -m:1 /nr:false -p:UseSharedCompilation=false -p:NuGetAudit=false -p:MSBuildEnableWorkloadResolver=false --ignore-failed-sources -v quiet
    if ($LASTEXITCODE -ne 0) { throw 'SQL proof build failed.' }
    Write-Host 'This proof creates only a NEW Gate2_Extension_<random ID> local scratch database.'
    Write-Host 'It does not open or modify ERPWeb. It removes only its verified owned scratch database.'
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
        & dotnet test ErpWeb.Tests/ErpWeb.Tests.csproj -c Release --no-build --no-restore --filter FullyQualifiedName~ExtensionSqlServerProofTests --logger 'trx;LogFileName=local-sql.trx' --results-directory docs/extension-framework/evidence/gate2-local-sql
        $proofExit = $LASTEXITCODE
        if ($proofExit -ne 0) { throw 'The SQL proof failed. Review the test result; no SQL acceptance is claimed.' }
        Write-Host 'PASS - local SQL proof completed; verified scratch database cleanup completed.'
    }
    finally {
        Remove-Item Env:\ERP_EXTENSION_SQL_PROOF_CONNECTION -ErrorAction SilentlyContinue
        if ($connectionBuilder) { $connectionBuilder.Clear() }
        [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($passwordPointer)
        $securePassword.Dispose()
    }
}
finally { Pop-Location }
