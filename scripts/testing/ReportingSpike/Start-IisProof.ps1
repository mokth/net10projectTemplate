[CmdletBinding(DefaultParameterSetName = 'Run')]
param(
    [ValidateSet('Root', 'Subpath')][string]$Mode = 'Root',
    [ValidateRange(1024,65535)][int]$Port = 5099,
    [Parameter(Mandatory, ParameterSetName = 'Run')][switch]$ApprovedLocalIis,
    [Parameter(Mandatory, ParameterSetName = 'Prepare')][switch]$PrepareOnly
)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
if ((& git -C $repo branch --show-current).Trim() -ne 'main') { throw 'Reporting Phase 0 targets main only.' }
if (-not $PrepareOnly -and -not $ApprovedLocalIis) { throw 'Explicit approval for an isolated local IIS proof is required.' }

# A different name/path for every invocation. No reuse, force overwrite, or edits
# to existing IIS sites, apps, pools, runtime settings, firewall or ERP databases.
$name = 'RptGate0_' + [guid]::NewGuid().ToString('N')
$rootPool = $name + '_Root'
$appPool = if ($Mode -eq 'Subpath') { $name + '_App' } else { $rootPool }
$basePath = if ($Mode -eq 'Subpath') { '/erpweb' } else { '' }
$run = Join-Path $repo "artifacts/reporting-gate0/iis/$name"
$siteRoot = Join-Path $run 'site'
$publish = if ($Mode -eq 'Subpath') { Join-Path $siteRoot 'erpweb' } else { $siteRoot }
$logs = Join-Path $run 'logs'
$url = "http://127.0.0.1:$Port$basePath/spike/signin"
$dotnet = Join-Path $env:ProgramFiles 'dotnet/dotnet.exe'
if (-not (Test-Path -LiteralPath $dotnet -PathType Leaf)) { throw 'Machine-wide x64 .NET installation not found.' }
$runtime = & $dotnet --list-runtimes
if ($LASTEXITCODE -ne 0 -or -not ($runtime -match '^Microsoft\.AspNetCore\.App 10\.')) { throw 'Machine-wide ASP.NET Core 10 runtime not found.' }

function Assert-PortAvailable($manager) {
    $existing = @($manager.Sites | ForEach-Object { $_.Bindings } | Where-Object { $_.BindingInformation -match (':' + $Port + ':') })
    if ($existing.Count -ne 0) { throw "IIS already has a binding on port $Port. Choose an unused port; no site will be changed." }
    if ([System.Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners() | Where-Object { $_.Port -eq $Port }) {
        throw "TCP port $Port already has a listener. Choose an unused port."
    }
}

if (-not $PrepareOnly) {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    if (-not ([Security.Principal.WindowsPrincipal]::new($identity)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Run this script in an Administrator Windows PowerShell (64-bit) window. No IIS changes made.'
    }
    if (-not [Environment]::Is64BitProcess) { throw 'Use 64-bit Windows PowerShell.' }
    foreach ($svc in @('WAS','W3SVC')) {
        if ((Get-Service -Name $svc).Status -ne 'Running') { throw "$svc is not running. No service will be started or reconfigured." }
    }
    $assembly = Join-Path $env:windir 'System32/inetsrv/Microsoft.Web.Administration.dll'
    if (-not (Test-Path -LiteralPath $assembly -PathType Leaf)) { throw 'IIS administration assembly not installed.' }
    Add-Type -Path $assembly
    $preflight = [Microsoft.Web.Administration.ServerManager]::new()
    try {
        $modules = $preflight.GetApplicationHostConfiguration().GetSection('system.webServer/globalModules').GetCollection()
        if (-not ($modules | Where-Object { $_.GetAttributeValue('name') -eq 'AspNetCoreModuleV2' })) {
            throw 'ASP.NET Core Hosting Bundle ANCM V2 is not registered. No installation or global IIS change was attempted.'
        }
        Assert-PortAvailable $preflight
    } finally { $preflight.Dispose() }
}

if (Test-Path -LiteralPath $run) { throw "Scratch path collision: $run" }
New-Item -ItemType Directory -Path $publish, $logs | Out-Null
& $dotnet publish (Join-Path $PSScriptRoot 'ReportingSpike.csproj') --no-restore --configuration Debug --self-contained false --output $publish --verbosity minimal -m:1 -nodeReuse:false -p:UseSharedCompilation=false
if ($LASTEXITCODE -ne 0) { throw 'Standalone publish failed. No IIS changes made.' }
foreach ($file in @('ReportingSpike.dll','ReportingSpike.runtimeconfig.json','web.config','wwwroot/_framework/blazor.web.js')) {
    if (-not (Test-Path -LiteralPath (Join-Path $publish $file) -PathType Leaf)) { throw "Missing published file: $file" }
}
if (-not (Test-Path -LiteralPath (Join-Path $publish 'wwwroot/_content/DevExpress.Blazor.Reporting.Viewer') -PathType Container)) { throw 'Missing published native viewer assets.' }

# Modify only the fresh generated web.config, never the real ERP configuration.
$configPath = Join-Path $publish 'web.config'
[xml]$config = Get-Content -LiteralPath $configPath -Raw
$ancm = $config.SelectSingleNode('/configuration/location/system.webServer/aspNetCore')
if (-not $ancm -or $ancm.GetAttribute('hostingModel') -ne 'inprocess') { throw 'Expected generated in-process ANCM web.config.' }
$ancm.SetAttribute('processPath', $dotnet)
$ancm.SetAttribute('stdoutLogEnabled', 'true')
$ancm.SetAttribute('stdoutLogFile', (Join-Path $logs 'stdout'))
$vars = $ancm.SelectSingleNode('environmentVariables')
if (-not $vars) { $vars = $config.CreateElement('environmentVariables'); [void]$ancm.AppendChild($vars) }
foreach ($setting in @(@('ASPNETCORE_ENVIRONMENT','Development'),@('DOTNET_ENVIRONMENT','Development'),@('SPIKE_PATHBASE',$basePath))) {
    $entry = $vars.SelectSingleNode("environmentVariable[@name='$($setting[0])']")
    if (-not $entry) { $entry = $config.CreateElement('environmentVariable'); [void]$vars.AppendChild($entry) }
    $entry.SetAttribute('name', $setting[0]); $entry.SetAttribute('value', $setting[1])
}
$config.Save($configPath)
Write-Host "Published synthetic $Mode proof: $publish"
if ($PrepareOnly) { Write-Host 'PREPARED ONLY: no IIS configuration or ACL change. Not an IIS runtime pass.'; return }

function New-ProofPool($manager, [string]$poolName) {
    $pool = $manager.ApplicationPools.Add($poolName)
    $pool.ManagedRuntimeVersion = ''
    $pool.Enable32BitAppOnWin64 = $false
    $pool.ProcessModel.IdentityType = [Microsoft.Web.Administration.ProcessModelIdentityType]::ApplicationPoolIdentity
    return $pool
}
function Grant-ProofAccess([string]$path, [string]$poolName, [string]$rights) {
    # The exact generated directories only; never grant IIS_IUSRS or Everyone.
    & icacls.exe $path /grant:r "IIS AppPool\${poolName}:$rights" /Q
    if ($LASTEXITCODE -ne 0) { throw "Failed to grant scoped test-pool access to $path" }
}
function Test-ProofSite($site, $expectedId) {
    if (-not $site -or $site.Id -ne $expectedId -or $site.Bindings.Count -ne 1 -or
        $site.Bindings[0].BindingInformation -ne "127.0.0.1:${Port}:" -or $site.Bindings[0].Protocol -ne 'http') { return $false }
    $rootApp = $site.Applications['/']
    if (-not $rootApp -or $rootApp.ApplicationPoolName -ne $rootPool -or $rootApp.VirtualDirectories.Count -ne 1 -or
        $rootApp.VirtualDirectories['/'].PhysicalPath -ne $siteRoot) { return $false }
    if ($Mode -eq 'Root') { return ($site.Applications.Count -eq 1) }
    $child = $site.Applications['/erpweb']
    return ($site.Applications.Count -eq 2 -and $child -and $child.ApplicationPoolName -eq $appPool -and
        $child.VirtualDirectories.Count -eq 1 -and $child.VirtualDirectories['/'].PhysicalPath -eq $publish)
}

$creationAttempted = $false
$createdSiteId = $null
Write-Host "Temporary IIS site: $name; pool(s): $rootPool, $appPool"
Write-Host "Evidence and published files: $run"
try {
    $manager = [Microsoft.Web.Administration.ServerManager]::new()
    try {
        Assert-PortAvailable $manager
        if ($manager.Sites[$name] -or $manager.ApplicationPools[$rootPool] -or $manager.ApplicationPools[$appPool]) { throw 'IIS object name collision.' }
        [void](New-ProofPool $manager $rootPool)
        if ($appPool -ne $rootPool) { [void](New-ProofPool $manager $appPool) }
        $site = $manager.Sites.Add($name, 'http', "127.0.0.1:${Port}:", $siteRoot)
        $createdSiteId = $site.Id
        $site.ServerAutoStart = $false
        $site.Applications['/'].ApplicationPoolName = $rootPool
        if ($Mode -eq 'Subpath') {
            $app = $site.Applications.Add('/erpweb', $publish)
            $app.ApplicationPoolName = $appPool
        }
        $creationAttempted = $true
        $manager.CommitChanges()
    } finally { $manager.Dispose() }

    if ($Mode -eq 'Subpath') { Grant-ProofAccess $siteRoot $rootPool '(RX)' }
    Grant-ProofAccess $publish $appPool '(OI)(CI)(RX)'
    Grant-ProofAccess $logs $appPool '(OI)(CI)(M)'
    $manager = [Microsoft.Web.Administration.ServerManager]::new()
    try {
        $site = $manager.Sites[$name]
        if (-not (Test-ProofSite $site $createdSiteId)) { throw 'Unexpected IIS binding/object; refusing to start.' }
        if ($site.State -ne 'Started') { [void]$site.Start() }
    } finally { $manager.Dispose() }

    $ready = $false
    $lastError = ''
    for ($i = 0; $i -lt 20 -and -not $ready; $i++) {
        try {
            $response = Invoke-WebRequest -Uri $url -UseBasicParsing -TimeoutSec 5 -MaximumRedirection 0
            $ready = $response.StatusCode -eq 200 -and $response.Content -match 'Development-only synthetic reporting sign-in'
        } catch { $lastError = $_.Exception.Message }
        if (-not $ready) { Start-Sleep -Seconds 1 }
    }
    if (-not $ready) { throw "IIS synthetic sign-in readiness failed: $lastError. Review logs at $logs." }
    Write-Host "IIS SIGN-IN READY: $url"
    Write-Host "Synthetic identities only. IIS stdout logs: $logs"
    Write-Host 'Leave this window open during Chrome verification. Press Enter after the test is complete to remove the temporary IIS site and pool(s).'
    [void](Read-Host 'Press Enter to clean up')
} finally {
    if ($creationAttempted) {
        $cleanup = [Microsoft.Web.Administration.ServerManager]::new()
        try {
            $site = $cleanup.Sites[$name]
            if ($site) {
                # Recheck identity and root path before removing. Never delete an
                # object that another administrator has replaced or repurposed.
                if (-not (Test-ProofSite $site $createdSiteId)) { throw 'Site identity, binding or applications changed; automatic cleanup refused.' }
                if ($site.State -ne 'Stopped') { [void]$site.Stop() }
                $cleanup.Sites.Remove($site)
            }
            foreach ($poolName in @($rootPool,$appPool) | Select-Object -Unique) {
                if ($cleanup.Sites | ForEach-Object { $_.Applications } | Where-Object { $_.ApplicationPoolName -eq $poolName }) { throw "Pool $poolName is referenced by another IIS app; automatic cleanup refused." }
                $pool = $cleanup.ApplicationPools[$poolName]
                if ($pool) { $cleanup.ApplicationPools.Remove($pool) }
            }
            $cleanup.CommitChanges()
            Write-Host "Cleaned temporary IIS site and pool(s): $name. Evidence retained: $run"
        } catch {
            Write-Warning "Automatic cleanup failed: $($_.Exception.Message). Inspect only site $name and pool(s) $rootPool / $appPool in IIS Manager. Do not touch other sites."
            throw
        } finally { $cleanup.Dispose() }
    }
}
