<# Commit the Central Report Designer changes only. Run locally in Windows PowerShell. #>
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
Push-Location -LiteralPath $repo
try {
    if ((& git branch --show-current).Trim() -cne 'main') { throw 'Expected local main branch. No changes staged.' }
    & git diff --cached --quiet
    if ($LASTEXITCODE -ne 0) { throw 'The Git index is not empty. Commit or unstage your existing selection first.' }
    $paths = @(
        'ErpWeb.Core/ErpWeb.Core.csproj','ErpWeb.Core/Reporting','ErpWeb.Core/Menus/NavigationService.cs','ErpWeb.Core/Menus/PermissionCodes.cs',
        'ErpWeb.Model/Configurations/AdReportLayoutConfiguration.cs','ErpWeb.Model/Entities/AdReportLayout.cs',
        'ErpWeb.Report/Reporting','ErpWeb.Tests/Reporting/ReportLayoutPolicyTests.cs',
        'ErpWeb.UI/ErpWeb.UI.csproj','ErpWeb.UI/Components/Reporting','ErpWeb/ErpWeb.csproj','ErpWeb/Reporting',
        'ErpWeb/appsettings.json','ErpWeb/wwwroot/js/dynamic-report-print.js','ErpWeb/wwwroot/js/report-centre.js','ErpWeb/wwwroot/js/report-layout-editor.js',
        'docs/reporting/CENTRAL_REPORT_DESIGNER_INSTALL.md','docs/reporting/CENTRAL_REPORT_DESIGNER_PHASE0_STATUS.md','docs/reporting/CENTRAL_REPORT_DESIGNER_UI_UAT.md',
        'scripts/Install-CentralReportDesigner.ps1','scripts/Setup-CentralReportDesigner-Uat.cmd','scripts/Setup-CentralReportDesigner-Uat.ps1',
        'scripts/Start-CentralReportDesigner-Uat.cmd','scripts/Start-CentralReportDesigner-Uat.ps1',
        'scripts/create-report-layout-additional-views.sql','scripts/create-report-layout-centre-applicability.sql',
        'scripts/create-report-layout-defaults.sql','scripts/create-report-layouts.sql','scripts/upgrade-reporting-po-inclusive-tax.sql',
        'scripts/testing/ReportingDesignerBrowserProof','scripts/testing/ReportingDesignerHandoffProof','scripts/testing/ReportingDesignerHostProof',
        'scripts/testing/ReportingDesignerProof','scripts/testing/ReportingPoViewParityProof','scripts/testing/Run-CentralDesignerPhase0Local.ps1'
    )
    # Three shared files also contain unrelated Sales/Procurement changes.
    # Stage only their distinctive reporting hunk, without editing the worktree.
    $shared = @(
        @{ Path='ErpWeb.Core/Menus/MenuCodes.cs'; Pattern='^\+.*ReportCentre\s*=' },
        @{ Path='ErpWeb/Menus/menus.xml'; Pattern='^\+.*Code="RPT_CENTRE"' },
        @{ Path='ErpWeb/Program.cs'; Pattern='^\+.*UseEmbeddedReportDesigner\(' }
    )
    $patches = @()
    foreach ($item in $shared) {
        # Preserve carriage returns in tracked CRLF content; PowerShell's
        # normal native-command pipeline strips them and breaks git apply.
        $info = [Diagnostics.ProcessStartInfo]::new('git', ('diff --no-ext-diff --no-color -- ' + $item.Path))
        $info.UseShellExecute = $false
        $info.RedirectStandardOutput = $true
        $info.StandardOutputEncoding = [Text.Encoding]::UTF8
        $info.WorkingDirectory = $repo
        $process = [Diagnostics.Process]::Start($info)
        try {
            $raw = $process.StandardOutput.ReadToEnd()
            $process.WaitForExit()
            if ($process.ExitCode -ne 0) { throw "Cannot inspect $($item.Path)." }
        } finally { $process.Dispose() }
        $lines = @($raw.TrimEnd("`n") -split "`n")
        $header = @(); $hunks = @(); $current = $null
        foreach ($line in $lines) {
            if ($line -match '^@@ ') {
                if ($null -ne $current) { $hunks += ,$current }
                $current = @($line)
            } elseif ($null -ne $current) { $current += $line }
            else { $header += $line }
        }
        if ($null -ne $current) { $hunks += ,$current }
        $matching = @($hunks | Where-Object { @($_ | Where-Object { $_ -match $item.Pattern }).Count -gt 0 })
        if ($matching.Count -ne 1) { throw "Expected exactly one reporting hunk in $($item.Path); review the changes manually." }
        $patches += ,(@($header) + @($matching[0]))
    }
    $patchFile = Join-Path $env:TEMP ('report-centre-commit-' + [Guid]::NewGuid().ToString('N') + '.patch')
    try {
        $patchText = (($patches | ForEach-Object { $_ }) -join "`n") + "`n"
        [IO.File]::WriteAllText($patchFile,$patchText,[Text.UTF8Encoding]::new($false))
        & git apply --cached --check $patchFile
        if ($LASTEXITCODE -ne 0) { throw 'Reporting hunks do not apply cleanly. No changes staged.' }
        & git add -- @paths
        if ($LASTEXITCODE -ne 0) { throw 'Could not stage the reporting files.' }
        & git apply --cached $patchFile
        if ($LASTEXITCODE -ne 0) { throw 'Could not stage shared reporting hunks. Review the current staged changes.' }
        & git diff --cached --stat
        & git commit -m 'feat(reporting): embed native DevExpress Report Centre in ERP'
        if ($LASTEXITCODE -ne 0) { throw 'Git commit failed; review the staged reporting files.' }
        & git log -1 --oneline
        Write-Host 'Local main commit created. Other changes remain uncommitted. Nothing pushed.'
    } finally { if (Test-Path -LiteralPath $patchFile) { Remove-Item -LiteralPath $patchFile } }
} finally { Pop-Location }
