<#
.SYNOPSIS
Optional local ERP UAT launcher. Native Report Designer is embedded in ErpWeb.
No SQL setup, role grants, or additional application is required.
#>
[CmdletBinding()]
param([ValidateRange(1024,65535)][int]$Port=5186,[switch]$NoBuild,[string]$LogPath)
$ErrorActionPreference='Stop'
$repo=(Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$projectDirectory=Join-Path $repo 'ErpWeb'
$project=Join-Path $projectDirectory 'ErpWeb.csproj'
$logs=Join-Path $repo 'artifacts/report-designer-local'
New-Item -ItemType Directory -Path $logs -Force | Out-Null
if(-not $LogPath){$LogPath=Join-Path $logs ('launcher-'+[Guid]::NewGuid().ToString('N')+'.log')}
Start-Transcript -Path $LogPath -Force | Out-Null
$previous=@{}
try {
    $connection=$null
    foreach($file in 'appsettings.json','appsettings.Development.json'){
        $path=Join-Path $projectDirectory $file
        if(Test-Path -LiteralPath $path){$settings=Get-Content -LiteralPath $path -Raw|ConvertFrom-Json;if($settings.ConnectionStrings.DefaultConnection){$connection=[string]$settings.ConnectionStrings.DefaultConnection}}
    }
    if($env:ConnectionStrings__DefaultConnection){$connection=$env:ConnectionStrings__DefaultConnection}
    $path=Join-Path $projectDirectory 'appsettings.local.json'
    if(Test-Path -LiteralPath $path){
        $local=Get-Content -LiteralPath $path -Raw|ConvertFrom-Json
        if($local.ConnectionStrings.DefaultConnection){$connection=[string]$local.ConnectionStrings.DefaultConnection}
        if($local.Urls -or $local.Kestrel.Endpoints){throw 'Review local URL/endpoint overrides before using this loopback launcher.'}
    }
    if(-not $connection){throw 'DefaultConnection is missing.'}
    $db=[System.Data.SqlClient.SqlConnectionStringBuilder]::new($connection)
    if($db['Initial Catalog'] -cne 'ERPWeb' -or $db['Data Source'] -notin @('.\SQLEXPRESS','localhost\SQLEXPRESS','(local)\SQLEXPRESS')){throw 'The local UAT launcher only accepts SQLEXPRESS / ERPWeb.'}
    if(-not $NoBuild){& dotnet build $project -m:1 -v quiet;if($LASTEXITCODE -ne 0){throw 'ERP build failed.'}}
    $origin="http://127.0.0.1:$Port"
    $overrides=@{ASPNETCORE_ENVIRONMENT='Development';DOTNET_ENVIRONMENT='Development';Features__ReportLayouts='true';Features__ReportDesigner='true';Features__ReportDefaults='true';ASPNETCORE_URLS=$origin}
    foreach($name in $overrides.Keys){$previous[$name]=[Environment]::GetEnvironmentVariable($name,'Process');[Environment]::SetEnvironmentVariable($name,$overrides[$name],'Process')}
    Write-Host "Starting ERP with embedded native designer: $origin/admin/report-centre"
    Push-Location -LiteralPath $projectDirectory
    try {& dotnet run --project $project --no-launch-profile --no-restore --no-build -- --urls $origin;if($LASTEXITCODE -ne 0){throw "ERP exited with code $LASTEXITCODE."}} finally {Pop-Location}
} catch {Write-Host "Launcher failed: $($_.Exception.Message)" -ForegroundColor Red;Write-Host "Launcher log: $LogPath";throw} finally {
    foreach($name in $previous.Keys){[Environment]::SetEnvironmentVariable($name,$previous[$name],'Process')}
    Stop-Transcript|Out-Null
}
