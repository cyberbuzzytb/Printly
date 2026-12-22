# Fills in packaging/winget for one version. The result is what gets submitted to microsoft/winget-pkgs.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Installer,
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$Url = "https://github.com/cyberbuzzytb/Printly/releases/download/v$Version/Printly-$Version-Setup.exe",
    [string]$ReleaseDate = (Get-Date).ToUniversalTime().ToString('yyyy-MM-dd')
)
$ErrorActionPreference = 'Stop'
$templates = Join-Path (Split-Path -Parent $PSScriptRoot) 'packaging/winget'
$hash = (Get-FileHash -LiteralPath $Installer -Algorithm SHA256).Hash
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
foreach ($template in Get-ChildItem $templates -Filter *.yaml) {
    $text = (Get-Content $template.FullName -Raw -Encoding utf8).
        Replace('{{VERSION}}', $Version).Replace('{{URL}}', $Url).Replace('{{SHA256}}', $hash).Replace('{{DATE}}', $ReleaseDate)
    [IO.File]::WriteAllText((Join-Path (Resolve-Path $OutputDirectory) $template.Name), $text)
}
Write-Host "Wrote the winget package for Printly $Version to $OutputDirectory"
