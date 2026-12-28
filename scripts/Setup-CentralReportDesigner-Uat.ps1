<#
.SYNOPSIS
One interactive local setup and launch for native DevExpress Report Designer UAT.
Applies only the existing guarded reporting scripts after explicit local confirmation.
No ERP posting/stock/costing data is edited and no users or roles are granted access.
#>
[CmdletBinding()]
param(
    [ValidateRange(1024,65535)][int]$Port = 5186,
    [switch]$NoBuild,
    [switch]$CorrectPoView
)
$ErrorActionPreference = 'Stop'
$server = '.\SQLEXPRESS'
$database = 'ERPWeb'
$sqlUser = 'sa'
$installer = Join-Path $PSScriptRoot 'Install-CentralReportDesigner.ps1'
$launcher = Join-Path $PSScriptRoot 'Start-CentralReportDesigner-Uat.ps1'
$rootUrl = "http://127.0.0.1:$Port"
$centreUrl = "$rootUrl/admin/report-centre"

# Don't start a duplicate app or mistake an unrelated listener for this UAT.
$client = New-Object System.Net.Sockets.TcpClient
$portInUse = $false
try { $client.Connect('127.0.0.1',$Port); $portInUse = $true } catch [System.Net.Sockets.SocketException] { }
finally { $client.Dispose() }
if ($portInUse) { throw "Port $Port is already in use. Stop the old UAT app or specify a different -Port." }

Write-Host "Local development target: $server / $database"
Write-Host 'Install only report layout/version/audit/default tables and nine reporting-only views.'
Write-Host 'Register Report Centre permission applicability after menu synchronization. No role grants.'
if ($CorrectPoView) { Write-Host 'Also apply the separately guarded released PO report-view aggregate correction.' }
else { Write-Host 'The existing PO report view is not changed.' }
if ((Read-Host 'Type ERPWeb to confirm this local reporting-only installation') -cne $database) {
    Write-Host 'Cancelled; no SQL or app changes.'
    return
}
$secret = Read-Host 'Local SQL password for sa (not saved)' -AsSecureString
$secret.MakeReadOnly()
$start = $null
try {
    # Use the same SQLCMD client as the guarded installer. This also avoids
    # Windows PowerShell's SqlConnectionStringBuilder dictionary adaptation.
    $sqlcmd = Get-Command sqlcmd.exe -ErrorAction Stop
    function Invoke-LocalSqlScalar([string]$Query) {
        $previousPassword = [Environment]::GetEnvironmentVariable('SQLCMDPASSWORD','Process')
        $buffer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secret)
        try {
            [Environment]::SetEnvironmentVariable('SQLCMDPASSWORD',[Runtime.InteropServices.Marshal]::PtrToStringBSTR($buffer),'Process')
            $result = & $sqlcmd.Source -S $server -d $database -U $sqlUser -C -b -r 1 -l 5 -h -1 -W -Q ('SET NOCOUNT ON; ' + $Query)
            if ($LASTEXITCODE -ne 0) { throw "SQLCMD failed on local $server / $database (exit $LASTEXITCODE)." }
            return (($result | ForEach-Object { [string]$_ }) -join [Environment]::NewLine).Trim()
        } finally {
            [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($buffer)
            [Environment]::SetEnvironmentVariable('SQLCMDPASSWORD',$previousPassword,'Process')
        }
    }
    if ((Invoke-LocalSqlScalar 'SELECT DB_NAME();') -cne $database) { throw 'Unexpected SQL database; no installation performed.' }
    Write-Host 'Connected to the intended local development database.'

    $installArgs = @{Server=$server;Database=$database;SqlUser=$sqlUser;SqlPassword=$secret;Apply=$true;ConfirmDatabase=$database}
    & $installer @installArgs -Phase Schema
    if ($CorrectPoView) { & $installer @installArgs -Phase PoView }

    function Test-CentreMenu {
        $query = @"
SELECT CONVERT(int, CASE WHEN EXISTS (
    SELECT 1 FROM dbo.Menu m
    JOIN dbo.MenuPermission mp ON mp.MenuId=m.MenuId AND mp.IsActive=1
    JOIN dbo.Permission p ON p.PermissionId=mp.PermissionId AND p.IsActive=1
    WHERE m.MenuCode=N'RPT_CENTRE' AND m.IsActive=1 AND p.PermissionCode=N'ACCESS'
) THEN 1 ELSE 0 END)
"@
        $value = Invoke-LocalSqlScalar $query
        if ($value -notin @('0','1')) { throw 'Unexpected menu preflight result.' }
        return ($value -eq '1')
    }
    $permissionsInstalled = $false
    if (Test-CentreMenu) {
        & $installer @installArgs -Phase Permissions
        $permissionsInstalled = $true
    }

    # Normal app startup performs its existing menu XML synchronization.
    # The launcher's normal local DefaultConnection must be usable by your Windows session.
    $logDirectory = Join-Path (Split-Path $PSScriptRoot -Parent) 'artifacts/report-designer-local'
    New-Item -ItemType Directory -Path $logDirectory -Force | Out-Null
    $launchLog = Join-Path $logDirectory ('launcher-' + [Guid]::NewGuid().ToString('N') + '.log')
    $arguments = "-NoProfile -ExecutionPolicy Bypass -File `"$launcher`" -Port $Port -LogPath `"$launchLog`""
    if ($NoBuild) { $arguments += ' -NoBuild' }
    Write-Host 'Starting ERP in a separate local console. Keep that window open during UAT.'
    $start = Start-Process -FilePath 'powershell.exe' -ArgumentList $arguments -WindowStyle Normal -PassThru
    $deadline = (Get-Date).AddMinutes(5)
    $ready = $false
    while ((Get-Date) -lt $deadline) {
        $start.Refresh()
        if ($start.HasExited) {
            throw "ERP launcher exited (code $($start.ExitCode)). See the preserved launcher log: $launchLog. Installed reporting objects remain in place. Restart using Start-CentralReportDesigner-Uat.cmd after correcting the reported error."
        }
        if (-not $permissionsInstalled -and (Test-CentreMenu)) {
            & $installer @installArgs -Phase Permissions
            $permissionsInstalled = $true
        }
        try {
            $response = Invoke-WebRequest -Uri $rootUrl -UseBasicParsing -TimeoutSec 3 -ErrorAction Stop
            $ready = ($response.StatusCode -ge 200 -and $response.StatusCode -lt 400)
        } catch { $ready = $false }
        if ($ready -and $permissionsInstalled) { break }
        Start-Sleep -Seconds 3
    }
    if (-not ($ready -and $permissionsInstalled)) {
        throw "ERP was not ready or the menu was not synchronized within five minutes. See the launcher log: $launchLog."
    }

    Write-Host 'Report schema and permission catalogue installed. Local ERP responded successfully.'
    Write-Host 'Sign in to ERP using the existing development login.'
    Write-Host 'Use Role Management to assign the required Report Centre permissions to your chosen UAT role; none have been granted automatically.'
    Write-Host "Opening $centreUrl"
    Start-Process $centreUrl
} finally {
    if ($secret) { $secret.Dispose() }
}

