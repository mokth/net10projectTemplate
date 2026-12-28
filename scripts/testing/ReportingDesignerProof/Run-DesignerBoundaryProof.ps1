[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
if ((& git -C $repo branch --show-current).Trim() -ne 'main') { throw 'Reporting Phase 3B.1 targets main only.' }
$project = Join-Path $PSScriptRoot 'ReportingDesignerProof.csproj'
$root = Join-Path $repo 'artifacts/reporting-gate0/designer-boundary'
$output = Join-Path $root ([Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $output | Out-Null
$localPackages = Join-Path $env:USERPROFILE '.nuget/packages'
$installed = 'C:\Program Files\DevExpress 26.1\Components\System\Components\Packages'
$probe = Join-Path $repo 'artifacts/reporting-gate0/reporting-package-probe/packages'
$hostPackages = Join-Path $repo 'artifacts/reporting-gate0/designer-host/packages'
$sources = @('--source',$localPackages,'--source',$installed)
if (-not (Test-Path -LiteralPath $installed -PathType Container)) { throw 'Installed DevExpress 26.1 package source missing.' }
$oldFallback = $env:NUGET_FALLBACK_PACKAGES
try {
    $env:NUGET_FALLBACK_PACKAGES = $localPackages
    if (Test-Path -LiteralPath $probe -PathType Container) { $sources += @('--source',$probe); $env:NUGET_FALLBACK_PACKAGES += ";$probe" }
    if (Test-Path -LiteralPath $hostPackages -PathType Container) { $sources += @('--source',$hostPackages); $env:NUGET_FALLBACK_PACKAGES += ";$hostPackages" }
    & dotnet restore $project --packages (Join-Path $root 'packages') @sources --disable-parallel -p:NuGetAudit=false -v:minimal -m:1
    if ($LASTEXITCODE -ne 0) { throw 'Offline restore failed.' }
    $assets = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'obj/project.assets.json') -Raw | ConvertFrom-Json
    $versions = @($assets.libraries.PSObject.Properties.Name | Where-Object { $_ -like 'DevExpress.*/*' })
    if ('DevExpress.Blazor.Reporting.JSBasedControls/26.1.4' -notin $versions -or 'DevExpress.Reporting.Core/26.1.4' -notin $versions -or @($versions | Where-Object { $_ -notlike '*/26.1.4' }).Count -ne 0) { throw 'Missing or mixed DevExpress versions.' }
    & dotnet build $project --no-restore -v:minimal -m:1 -nodeReuse:false -p:UseSharedCompilation=false
    if ($LASTEXITCODE -ne 0) { throw 'Proof build failed.' }
    & dotnet (Join-Path $PSScriptRoot 'bin/Debug/net10.0/ReportingDesignerProof.dll') $output 2>&1 | Tee-Object -FilePath (Join-Path $output 'proof.log')
    if ($LASTEXITCODE -ne 0) { throw 'Designer boundary proof failed.' }
    if (-not (Select-String -LiteralPath (Join-Path $output 'proof.log') -SimpleMatch 'BOUNDARY PROOF PASS. ADVANCED NATIVE DESIGNER NOT ACCEPTED' -Quiet)) { throw 'Missing boundary proof marker.' }
    # Compare actual extracted text page-by-page to the independently built
    # current profile baseline. No native candidate XML is ever opened.
    $pdfText = Get-Command pdftotext -CommandType Application -ErrorAction Stop
    function ReadPages([string]$file) {
        $txt = [IO.Path]::ChangeExtension($file, '.txt')
        & $pdfText.Source -layout $file $txt
        if ($LASTEXITCODE -ne 0) { throw "PDF extraction failed: $file" }
        $raw = [IO.File]::ReadAllText($txt)
        return @($raw.Split([char]12) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    }
    function Normalize([string]$value) { return ([regex]::Replace($value, '\s+', ' ')).Trim() }
    foreach ($code in @('SA_INVOICE','PO_ORDER')) {
        foreach ($rows in @(2,70)) {
            $baseSuffix = if ($rows -eq 2) { 'baseline' } else { 'baseline-multipage' }
            $editSuffix = if ($rows -eq 2) { 'projected' } else { 'multipage' }
            $before = @(ReadPages (Join-Path $output "$code-$baseSuffix.pdf"))
            $after = @(ReadPages (Join-Path $output "$code-$editSuffix.pdf"))
            if ($before.Count -ne $after.Count -or ($rows -eq 2 -and $after.Count -ne 1) -or
                ($rows -eq 70 -and $after.Count -lt 2)) { throw "PDF page count mismatch: $code/$rows" }
            for ($i=0; $i -lt $after.Count; $i++) {
                if (-not $before[$i].Contains('Net Amount') -or -not $after[$i].Contains('Line Net') -or
                    (Normalize ($before[$i].Replace('Net Amount','Line Net'))) -cne (Normalize $after[$i]) -or
                    $after[$i] -notmatch ('Page\s+' + ($i+1) + '\s+of\s+' + $after.Count + '(?:\s|$)')) {
                    throw "Unexpected extracted page delta: $code/$rows/page $($i+1)"
                }
            }
            $text = $after -join "`n"
            $identity = if ($code -eq 'SA_INVOICE') { 'Invoice No:\s+INV-DEMO-001' } else { 'PO No:\s+PO-DEMO-001' }
            $gross = if ($rows -eq 2) { '100\.00' } else { '3,500\.00' }
            $tax = if ($rows -eq 2) { '6\.00' } else { '210\.00' }
            $total = if ($rows -eq 2) { '106\.00' } else { '3,710\.00' }
            foreach ($pattern in @($identity, 'Status:\s+SAMPLE', 'Currency:\s+MYR', "Gross:\s+$gross", "Tax:\s+$tax", "Total:\s+$total")) {
                if ($text -notmatch $pattern) { throw "Missing expected PDF value: $code/$rows" }
            }
            for ($i=1; $i -le $rows; $i++) {
                $line = '(?m)^\s*' + $i + '\s+DEMO-' + $i + '\s+Synthetic item ' + $i + '\s+PCS\s+2\s+25\.0000\s+50\.00\s*$'
                if ([regex]::Matches($text,$line).Count -ne 1) { throw "Missing or duplicate exact line $i in $code/$rows" }
            }
            "PASS: $code/$rows rows, $($after.Count) pages, all lines and exact expected totals; only intended caption differs in normalized extracted text." |
                Tee-Object -FilePath (Join-Path $output 'proof.log') -Append
        }
    }
    'PASS: current trusted-profile PDF text parity; no native browser saves, production PDF parity or actual containment accepted.' | Tee-Object -FilePath (Join-Path $output 'proof.log') -Append
    "PASS: isolated boundary evidence: $output"
} finally { $env:NUGET_FALLBACK_PACKAGES=$oldFallback }
