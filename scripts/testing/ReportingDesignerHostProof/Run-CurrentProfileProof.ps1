[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
if ((& git -C $repo branch --show-current).Trim() -ne 'main') { throw 'Phase 0 proof targets main only.' }
$extractor = Get-Command pdftotext -CommandType Application -ErrorAction Stop
$project = Join-Path $PSScriptRoot 'ReportingDesignerHostProof.csproj'
$assetsPath = Join-Path $PSScriptRoot 'obj/project.assets.json'
if (-not (Test-Path -LiteralPath $assetsPath)) { throw 'Restore the offline proof package graph with Build-HostProof.ps1 first.' }
$assets = Get-Content -LiteralPath $assetsPath -Raw | ConvertFrom-Json
$dx = @($assets.libraries.PSObject.Properties.Name | Where-Object { $_ -like 'DevExpress.*/*' })
if ('DevExpress.Blazor.Reporting.JSBasedControls/26.1.4' -notin $dx -or
    'DevExpress.AspNetCore.Reporting/26.1.4' -notin $dx -or
    @($dx | Where-Object { $_ -notlike '*/26.1.4' }).Count -ne 0) {
    throw 'Missing or mixed DevExpress proof versions.'
}
$out = Join-Path $repo ('artifacts/reporting-phase0-current/profile-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $out | Out-Null
& dotnet build $project --no-restore -v:minimal -m:1 -nodeReuse:false -p:UseSharedCompilation=false 2>&1 |
    Tee-Object -FilePath (Join-Path $out 'build.log')
if ($LASTEXITCODE -ne 0) { throw "Profile proof build failed. Evidence: $out" }
$dll = Join-Path $PSScriptRoot 'bin/Debug/net10.0/ReportingDesignerHostProof.dll'
& dotnet $dll --verify-profile $out 2>&1 | Tee-Object -FilePath (Join-Path $out 'profile.log')
if ($LASTEXITCODE -ne 0) { throw "Inert/native proof failed. Evidence: $out" }
foreach ($target in @('SA_INVOICE','PO_ORDER')) {
    $pdf = Join-Path $out "$target-synthetic.pdf"
    $txt = Join-Path $out "$target-synthetic.txt"
    & $extractor.Source -layout $pdf $txt
    if ($LASTEXITCODE -ne 0) { throw "PDF extraction failed: $target" }
    $text = Get-Content -LiteralPath $txt -Raw
    $expectedDocument = if ($target -eq 'SA_INVOICE') { 'Invoice No:\s+INV-DEMO-001' } else { 'PO No:\s+PO-DEMO-001' }
    $required = @(
        $expectedDocument,
        'DEMO COMPANY',
        '(?m)^\s*1\s+DEMO-1\s+Synthetic item 1\s+PCS\s+2\s+25\.0000\s+50\.00\s*$',
        '(?m)^\s*2\s+DEMO-2\s+Synthetic item 2\s+PCS\s+2\s+25\.0000\s+50\.00\s*$',
        'Currency:\s+MYR',
        'Gross:\s+100\.00',
        'Tax:\s+6\.00',
        'Total:\s+106\.00',
        'Page 1 of 1'
    )
    foreach ($pattern in $required) {
        if ($text -notmatch $pattern) { throw "Missing expected synthetic PDF text for $target. Evidence: $out" }
    }
    "PASS: $target synthetic PDF extracted identity, both line values, currency, totals and page number" |
        Tee-Object -FilePath (Join-Path $out 'pdf-assertions.log') -Append
}
Write-Host "PASS: trusted synthetic profile/PDF proof only. SQL, actual user saves and isolation remain unproven. Evidence: $out"
