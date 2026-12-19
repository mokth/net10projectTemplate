[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$AssemblyPath,
    [Parameter(Mandatory=$true)][ValidatePattern('^[a-z][a-z0-9-]*(\.[a-z][a-z0-9-]*)*$')][ValidateLength(1,80)][string]$ExtensionId,
    [Parameter(Mandatory=$true)][ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$')][ValidateLength(1,40)][string]$PackageVersion,
    [Parameter(Mandatory=$true)][string]$OutputPath,
    [string]$SettingDefinitionsPath,
    [string]$RuleDefinitionsPath,
    [string]$PageDefinitionsPath,
    # Exact reviewed UTF-8 file embedded as ErpWeb.Extension.SoHeaderFields.json.
    # Host compares this digest to the actual assembly resource; no package execution here.
    [string]$SoFieldCataloguePath,
    [string]$PoFieldCataloguePath,
    [switch]$Force
)
$ErrorActionPreference = 'Stop'
$resolvedAssembly = (Resolve-Path -LiteralPath $AssemblyPath).ProviderPath
$resolvedOutput = [IO.Path]::GetFullPath($OutputPath)
if ($resolvedAssembly -eq $resolvedOutput) { throw 'Manifest cannot overwrite the assembly.' }
if ((Test-Path -LiteralPath $resolvedOutput) -and -not $Force) { throw 'Manifest already exists; review it before using -Force.' }

# Reads managed metadata only; does not load or execute the customer package.
$assemblyName = [Reflection.AssemblyName]::GetAssemblyName($resolvedAssembly)
$settingDefinitionsJson = '[]'
if ($SettingDefinitionsPath) {
    $settingDefinitionsJson = [IO.File]::ReadAllText((Resolve-Path -LiteralPath $SettingDefinitionsPath).ProviderPath).Trim()
    if (-not $settingDefinitionsJson.StartsWith('[') -or -not $settingDefinitionsJson.EndsWith(']')) {
        throw 'Setting definitions must be a JSON array.'
    }
    # Validate syntax, then preserve the original JSON. Windows PowerShell's nested
    # PSObject/array round-trip can wrap arrays and stringify values at its depth limit.
    $null = $settingDefinitionsJson | ConvertFrom-Json
}
$manifest = [ordered]@{
    schemaVersion = 1
    hostContractVersion = 1
    packages = @([ordered]@{
        extensionId = $ExtensionId
        packageVersion = $PackageVersion
        assemblyName = $assemblyName.Name
        assemblyVersion = $assemblyName.Version.ToString()
        assemblySha256 = (Get-FileHash -LiteralPath $resolvedAssembly -Algorithm SHA256).Hash
        hostContractVersion = 1
        settings = '__ERP_EXTENSION_SETTINGS_JSON__'
        rules = '__ERP_EXTENSION_RULES_JSON__'
        pages = '__ERP_EXTENSION_PAGES_JSON__'
    })
}
if ($SoFieldCataloguePath) {
    $catalogue = (Resolve-Path -LiteralPath $SoFieldCataloguePath).ProviderPath
    if ((Get-Item -LiteralPath $catalogue).Length -le 0 -or (Get-Item -LiteralPath $catalogue).Length -gt 65536) { throw 'Invalid SO field catalogue size.' }
    $manifest.schemaVersion = 2
    $manifest.packages[0].fieldCatalogueSha256 = (Get-FileHash -LiteralPath $catalogue -Algorithm SHA256).Hash
}
if ($PoFieldCataloguePath) {
    $catalogue = (Resolve-Path -LiteralPath $PoFieldCataloguePath).ProviderPath
    if ((Get-Item -LiteralPath $catalogue).Length -le 0 -or (Get-Item -LiteralPath $catalogue).Length -gt 65536) { throw 'Invalid PO field catalogue size.' }
    $manifest.schemaVersion = 3
    $manifest.packages[0].poFieldCatalogueSha256 = (Get-FileHash -LiteralPath $catalogue -Algorithm SHA256).Hash
}
$parentDirectory = [IO.Path]::GetDirectoryName($resolvedOutput)
if (-not (Test-Path -LiteralPath $parentDirectory -PathType Container)) { throw 'Create the trusted deployment manifest directory first.' }
$manifestJson = ($manifest | ConvertTo-Json -Depth 5).Replace('"__ERP_EXTENSION_SETTINGS_JSON__"', $settingDefinitionsJson)
$ruleDefinitionsJson = '[]'
if ($RuleDefinitionsPath) {
    $ruleDefinitionsJson = [IO.File]::ReadAllText((Resolve-Path -LiteralPath $RuleDefinitionsPath).ProviderPath).Trim()
    if (-not $ruleDefinitionsJson.StartsWith('[') -or -not $ruleDefinitionsJson.EndsWith(']')) { throw 'Rule definitions must be a JSON array.' }
    $null = $ruleDefinitionsJson | ConvertFrom-Json
}
$manifestJson = $manifestJson.Replace('"__ERP_EXTENSION_RULES_JSON__"', $ruleDefinitionsJson)
$pageDefinitionsJson = '[]'
if ($PageDefinitionsPath) {
    $pageDefinitionsJson = [IO.File]::ReadAllText((Resolve-Path -LiteralPath $PageDefinitionsPath).ProviderPath).Trim()
    if (-not $pageDefinitionsJson.StartsWith('[') -or -not $pageDefinitionsJson.EndsWith(']')) { throw 'Page definitions must be a JSON array.' }
    $null = $pageDefinitionsJson | ConvertFrom-Json
}
$manifestJson = $manifestJson.Replace('"__ERP_EXTENSION_PAGES_JSON__"', $pageDefinitionsJson)
[IO.File]::WriteAllText($resolvedOutput, $manifestJson, [Text.UTF8Encoding]::new($false))
Write-Output "Release manifest written: $resolvedOutput"
