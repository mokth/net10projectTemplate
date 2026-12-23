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
$sources = @('--source',$localPackages,'--source',$installed)
if (-not (Test-Path -LiteralPath $installed -PathType Container)) { throw 'Installed DevExpress 26.1 package source missing.' }
$oldFallback = $env:NUGET_FALLBACK_PACKAGES
try {
    $env:NUGET_FALLBACK_PACKAGES = $localPackages
    if (Test-Path -LiteralPath $probe -PathType Container) { $sources += @('--source',$probe); $env:NUGET_FALLBACK_PACKAGES += ";$probe" }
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
    # The PDF's actual extracted text, not merely the parsed object, must keep bracketed
    # literals inert (DevExpress Text normally supports embedded fields/mail merge).
    $pdfText = Get-Command pdftotext -CommandType Application -ErrorAction Stop
    foreach ($code in @('SA_INVOICE','PO_ORDER')) {
        $literal = (& $pdfText.Source -layout (Join-Path $output "$code-safe.pdf") '-') -join "`n"
        if ($LASTEXITCODE -ne 0 -or -not $literal.Contains("DESIGNER SECURITY PROOF & literal [Quantity] ' + [NetAmount] + ' [Header_PartyName]") -or -not $literal.Contains('Total: 42.40 MYR') -or -not $literal.Contains('SAMPLE ONLY - NOT A BUSINESS DOCUMENT')) { throw "Literal field substitution or missing mandatory document data: $code" }
        $edited = (& $pdfText.Source -layout (Join-Path $output "$code-native-caption.pdf") '-') -join "`n"
        if ($LASTEXITCODE -ne 0 -or -not $edited.Contains('Stock code') -or -not $edited.Contains('Total: 42.40 MYR') -or -not $edited.Contains('SAMPLE ONLY - NOT A BUSINESS DOCUMENT')) { throw "Native-caption PDF data mismatch: $code" }
        $repeated = (& $pdfText.Source -layout (Join-Path $output "$code-literal-multipage.pdf") '-') -join "`n"
        if ($LASTEXITCODE -ne 0 -or -not $repeated.Contains('Total: 954.00 MYR')) { throw "Multipage totals missing: $code" }
        $pages = @($repeated.Split([char]12) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
        if ($pages.Count -lt 2 -or @($pages | Where-Object { -not $_.Contains('Stock code [Quantity]') -or -not $_.Contains('SAMPLE ONLY - NOT A BUSINESS DOCUMENT') }).Count -ne 0) { throw "Repeated literal substituted or preview label missing: $code" }
    }
    'PASS: PDF extraction proves bracketed/quoted literals are inert, edited caption and authoritative totals intact.' | Tee-Object -FilePath (Join-Path $output 'proof.log') -Append
    "PASS: isolated boundary evidence: $output"
} finally { $env:NUGET_FALLBACK_PACKAGES=$oldFallback }
