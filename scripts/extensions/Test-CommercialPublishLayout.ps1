[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$StandardDirectory,
      [Parameter(Mandatory=$true)][string]$GroupDirectory,
      [Parameter(Mandatory=$true)][string]$ResultPath)
$ErrorActionPreference='Stop'
$standard=(Resolve-Path -LiteralPath $StandardDirectory).ProviderPath
$group=(Resolve-Path -LiteralPath $GroupDirectory).ProviderPath
if($standard -eq $group){throw 'Use separate standard and group directories.'}
$name='GroupABC.Customization'
$forbidden=@('GroupABC.Customization','ErpWeb.Extensions.SampleGroup','ErpWeb.Extensions.TestFixtures.Unsafe')
foreach($file in Get-ChildItem -LiteralPath $standard -Recurse -File){
 foreach($f in $forbidden){if($file.FullName.Contains($f)){throw "Forbidden standard artifact: $($file.Name)"}}
 if($file.Extension -in '.json','.css'){foreach($f in $forbidden){if([IO.File]::ReadAllText($file.FullName).Contains($f)){throw "Forbidden standard manifest reference: $f"}}}
}
foreach($file in Get-ChildItem -LiteralPath $group -Recurse -File){
 if($file.FullName.Contains('ErpWeb.Extensions.SampleGroup') -or $file.FullName.Contains('ErpWeb.Extensions.TestFixtures.Unsafe')){throw "Unexpected package in GroupABC: $($file.Name)"}
}
if(!(Test-Path (Join-Path $group "$name.dll"))){throw 'GroupABC assembly absent.'}
if(!([IO.File]::ReadAllText((Join-Path $group 'ErpWeb.deps.json')).Contains($name))){throw 'GroupABC missing from deps.'}
if(!(Test-Path (Join-Path $group 'wwwroot/_content/GroupABC.Customization/commercial-pages.css'))){throw 'GroupABC CSS absent.'}
$hashes=foreach($file in 'ErpWeb.Core.dll','ErpWeb.Model.dll','ErpWeb.UI.dll','ErpWeb.Extensions.Abstractions.dll','ErpWeb.Extensions.Host.dll'){
 $a=(Get-FileHash -LiteralPath (Join-Path $standard $file)).Hash
 $b=(Get-FileHash -LiteralPath (Join-Path $group $file)).Hash
 if($a -ne $b){throw "Shared binary differs: $file"}
 [ordered]@{assembly=$file;sha256=$a;identical=$true}
}
[ordered]@{standardContainsCustomerPackage=$false;groupContainsOnlyGroupABC=$true;groupStaticAsset=$true;sharedAssemblies=@($hashes);scope='Published file and manifest checks only.'} | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $ResultPath -Encoding utf8
Write-Host 'PASS - GroupABC publish isolation and shared assembly identity.'
