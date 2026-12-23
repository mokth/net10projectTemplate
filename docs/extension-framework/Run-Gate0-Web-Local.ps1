[CmdletBinding()]
param()
$ErrorActionPreference='Stop'
$gate0WebRoot=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$gate0WebEvidence=Join-Path $PSScriptRoot 'evidence'
$gate0WebStamp=[DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss')
$gate0WebPublishLog=Join-Path $gate0WebEvidence ("local-web-publish-"+$gate0WebStamp+'.log')
$gate0WebExit=1
Push-Location $gate0WebRoot
try {
    Write-Host 'Checking the reviewed source baseline...'
    & python (Join-Path $PSScriptRoot 'collect-source-evidence.py')
    if($LASTEXITCODE -ne 0){throw 'Source baseline changed. Web fixture was not started.'}
    Write-Host 'Publishing isolated standard/group fixtures and running their focused checks...'
    Write-Host ('Publish log: '+$gate0WebPublishLog)
    & python (Join-Path $PSScriptRoot 'poc\run-proofs.py') *> $gate0WebPublishLog
    if($LASTEXITCODE -ne 0){Get-Content -LiteralPath $gate0WebPublishLog -Tail 18;throw 'Fixture publish/check failed. No long-running browser server started.'}
    Write-Host ''
    Write-Host 'Starting two temporary, loopback-only local-development fixture servers.'
    Write-Host 'No SQL, ERP services, ERPWeb data, IIS settings, or production code are used.'
    Write-Host 'Keep this window open while the agent checks the browser.'
    Write-Host 'The printed root and /erpweb URLs are the test targets.'
    Write-Host 'The agent can stop the servers via their owned stop marker. Ctrl+C also stops them.'
    Write-Host 'Automatic timeout: 20 minutes.'
    $ErrorActionPreference='Continue'
    & python (Join-Path $PSScriptRoot 'poc\serve-browser-fixture.py')
    $gate0WebExit=$LASTEXITCODE
    $ErrorActionPreference='Stop'
} catch {
    Write-Host $_.Exception.Message -ForegroundColor Red
    $gate0WebExit=1
} finally {Pop-Location}
exit $gate0WebExit
