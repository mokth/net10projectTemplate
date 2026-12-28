<#
.SYNOPSIS
Installs the Central Report Designer's reporting-only SQL objects on local SQL Express.
Without -Apply, only prints the installation steps. Does not grant any role permissions.
#>
[CmdletBinding()]
param(
    [ValidateSet('Schema','Permissions','PoView')]
    [string]$Phase = 'Schema',
    [ValidateSet('.\SQLEXPRESS','localhost\SQLEXPRESS','(local)\SQLEXPRESS')]
    [string]$Server = '.\SQLEXPRESS',
    [ValidatePattern('^[a-zA-Z0-9_ -]{1,128}$')]
    [string]$Database = 'ERPWeb',
    [string]$SqlUser,
    [System.Security.SecureString]$SqlPassword,
    [switch]$Apply,
    [string]$ConfirmDatabase
)
$ErrorActionPreference = 'Stop'
if ($Database -in @('master','model','msdb','tempdb')) { throw 'A system database is not an ERP target.' }
if ($SqlPassword -and -not $SqlUser) { throw 'A supplied SQL password requires -SqlUser.' }
$files = switch ($Phase) {
    'Schema' { 'create-report-layouts.sql'; 'create-report-layout-defaults.sql'; 'create-report-layout-additional-views.sql' }
    'Permissions' { 'create-report-layout-centre-applicability.sql' }
    'PoView' { 'upgrade-reporting-po-inclusive-tax.sql' }
}
Write-Host "Server: $Server | Database: $Database | Phase: $Phase"
$files | ForEach-Object { Write-Host "  $_" }
if (-not $Apply) {
    Write-Host 'Dry run: no SQL connection or changes. Add -Apply -ConfirmDatabase with the exact database name to install.'
    return
}
if ($ConfirmDatabase -cne $Database) { throw 'Specify -ConfirmDatabase with the exact intended database name.' }
$sqlcmd = Get-Command sqlcmd.exe -ErrorAction Stop
# Prepare only explicitly listed, guarded repository scripts before connecting.
$prepared = foreach ($file in $files) {
    $source = Get-Content -LiteralPath (Join-Path $PSScriptRoot $file) -Raw
    $dbPattern = '@ExpectedDatabase\s+sysname\s*=\s*NULL'
    $applyPattern = '@Apply\s+bit\s*=\s*0'
    if ([regex]::Matches($source,$dbPattern).Count -ne 1 -or [regex]::Matches($source,$applyPattern).Count -ne 1) {
        throw "The guard declarations changed in $file. Review manually."
    }
    $source = [regex]::Replace($source,$dbPattern,"@ExpectedDatabase sysname = N'$Database'")
    $source = [regex]::Replace($source,$applyPattern,'@Apply bit = 1')
    [pscustomobject]@{Name=$file; Sql=$source}
}
$previousPassword = [Environment]::GetEnvironmentVariable('SQLCMDPASSWORD','Process')
try {
    $auth = @('-E')
    if ($SqlUser) {
        $ownsSecret = -not $SqlPassword
        $secret = if ($SqlPassword) { $SqlPassword } else { Read-Host "Local SQL password for $SqlUser (not saved)" -AsSecureString }
        $buffer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secret)
        try {
            [Environment]::SetEnvironmentVariable('SQLCMDPASSWORD',[Runtime.InteropServices.Marshal]::PtrToStringBSTR($buffer),'Process')
        } finally {
            [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($buffer)
            if ($ownsSecret) { $secret.Dispose() }
        }
        $auth = @('-U',$SqlUser)
    }
    foreach ($item in $prepared) {
        $tmp = Join-Path ([IO.Path]::GetTempPath()) ("report-designer-"+[guid]::NewGuid().ToString('N')+'.sql')
        try {
            [IO.File]::WriteAllText($tmp,$item.Sql,[Text.UTF8Encoding]::new($true))
            Write-Host "Applying $($item.Name)..."
            & $sqlcmd.Source -S $Server -d $Database -C -b -r 1 @auth -i $tmp
            if ($LASTEXITCODE -ne 0) { throw "SQL script failed: $($item.Name). Earlier successful scripts remain installed; correct the reported problem and rerun." }
        } finally {
            if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp -Force }
        }
    }
    Write-Host "Completed $Phase. No automatic role grants or feature activation."
} finally {
    [Environment]::SetEnvironmentVariable('SQLCMDPASSWORD',$previousPassword,'Process')
}
