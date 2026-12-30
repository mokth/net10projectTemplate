[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$server = '.\SQLEXPRESS'
$database = 'ERPWEB_Subcon_Test_POReference'
$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
$project = Join-Path $repo 'ErpWeb.Tests\ErpWeb.Tests.csproj'
$results = Join-Path $PSScriptRoot 'test-results'
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$trx = "subcon-po-reference-sqlserver-acceptance-$stamp.trx"
$exitCode = 1
$credential = $null
$securePassword = $null
$builder = $null
$master = $null
$probe = $null

if (-not (Test-Path -LiteralPath $project)) {
    throw "Test project not found in the feature worktree: $project"
}

try {
    Write-Host "SQL Server: $server"
    Write-Host "Disposable catalog: $database"
    Write-Host "No customer database or migration script will be used."
    $securePassword = Read-Host 'Enter the local SQLEXPRESS sa password' -AsSecureString
    if (-not $securePassword -or $securePassword.Length -eq 0) { throw 'SQL authentication cancelled or no password entered.' }
    $credential = [System.Management.Automation.PSCredential]::new('sa', $securePassword)

    $builder = New-Object System.Data.SqlClient.SqlConnectionStringBuilder
    $builder['Data Source'] = $server
    $builder['Initial Catalog'] = 'master'
    $builder['User ID'] = $credential.UserName
    $builder['Password'] = $credential.GetNetworkCredential().Password
    $builder['Integrated Security'] = $false
    $builder['TrustServerCertificate'] = $true
    $builder['Connect Timeout'] = 10
    $builder['Application Name'] = 'Wincom Subcon disposable acceptance tests'

    # Use master only to verify the local instance and create the dedicated test catalog if absent.
    $master = [System.Data.SqlClient.SqlConnection]::new($builder.get_ConnectionString())
    $master.Open()
    $cmd = $master.CreateCommand()
    try {
        $cmd.CommandText = "SELECT CONVERT(nvarchar(128), SERVERPROPERTY('InstanceName'))"
        $actualInstance = [string]$cmd.ExecuteScalar()
        if ($actualInstance -ne 'SQLEXPRESS') {
            throw 'The connection did not resolve to the expected local SQLEXPRESS instance.'
        }
        $cmd.CommandText = "SELECT DB_ID(@name)"
        [void]$cmd.Parameters.AddWithValue('@name', $database)
        $databaseId = $cmd.ExecuteScalar()
        if ($null -eq $databaseId -or $databaseId -is [DBNull]) {
            Write-Host 'Creating the empty dedicated test catalog...'
            $cmd.Parameters.Clear()
            # Fixed, explicitly named disposable catalog. Never drop, replace, restore or migrate a database.
            $cmd.CommandText = 'CREATE DATABASE [ERPWEB_Subcon_Test_POReference]'
            $cmd.CommandTimeout = 60
            [void]$cmd.ExecuteNonQuery()
        } else {
            Write-Host 'Dedicated test catalog already exists; it will not be recreated.'
        }
    } finally {
        $cmd.Dispose()
        $master.Dispose()
        $master = $null
    }

    $builder['Initial Catalog'] = $database
    $probe = [System.Data.SqlClient.SqlConnection]::new($builder.get_ConnectionString())
    $probe.Open()
    $cmd = $probe.CreateCommand()
    try {
        $cmd.CommandText = 'SELECT DB_NAME()'
        $actualDatabase = [string]$cmd.ExecuteScalar()
        if ($actualDatabase -ne $database) { throw 'Connected database is not the dedicated test catalog.' }
        Write-Host "Verified actual database: $actualDatabase"
    } finally {
        $cmd.Dispose()
        $probe.Dispose()
        $probe = $null
    }

    $env:ConnectionStrings__SqlServerTestConnection = $builder.get_ConnectionString()
    $env:ERPWEB_REQUIRE_SQLSERVER_TESTS = '1'
    New-Item -ItemType Directory -Path $results -Force | Out-Null
    Push-Location -LiteralPath $repo
    try {
        Write-Host 'Building the current test project...'
        & dotnet build $project --no-restore -m:1 --nologo -v:q
        if ($LASTEXITCODE -ne 0) { throw 'Test project build failed.' }

        Write-Host 'Executing the mandatory SQL Server concurrency suite...'
        & dotnet test $project --no-build --filter 'Category=Subcon&Category=SqlServer' -m:1 --nologo --logger 'console;verbosity=minimal' --logger "trx;LogFileName=$trx" --results-directory $results
        $exitCode = $LASTEXITCODE
        Write-Host "TRX evidence: $(Join-Path $results $trx)"
        if ($exitCode -ne 0) { throw 'SQL Server concurrency suite failed. Review the TRX evidence.' }
        Write-Host 'SQL Server test suite passed. Final implementation review and Git integration remain separate.'
    } finally {
        Pop-Location
    }
} catch {
    Write-Error -ErrorAction Continue $_.Exception.Message
    $exitCode = 1
} finally {
    if ($master) { $master.Dispose() }
    if ($probe) { $probe.Dispose() }
    Remove-Item Env:\ConnectionStrings__SqlServerTestConnection -ErrorAction SilentlyContinue
    Remove-Item Env:\ERPWEB_REQUIRE_SQLSERVER_TESTS -ErrorAction SilentlyContinue
    if ($builder) { $builder.Clear() }
    $credential = $null
    if ($securePassword) { $securePassword.Dispose() }
}
exit $exitCode
