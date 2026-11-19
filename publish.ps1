[CmdletBinding()]
param(
    [string]$Runtime = 'win-x64',
    [string]$Output = (Join-Path $PSScriptRoot "publish\Printly-$Runtime")
)

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'Printly\Printly.csproj'
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw 'Install the .NET 9 SDK, then run this script from PowerShell.'
}

$publishRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'publish')).TrimEnd('\') + '\'
$resolvedOutput = [System.IO.Path]::GetFullPath($Output)
if (-not $resolvedOutput.StartsWith($publishRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "Output must be a child of $publishRoot"
}
if (Test-Path -LiteralPath $resolvedOutput) {
    Remove-Item -LiteralPath $resolvedOutput -Recurse -Force
}

dotnet publish $project -c Release -r $Runtime --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false -o $resolvedOutput
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE." }

Copy-Item (Join-Path $PSScriptRoot 'install-firewall.ps1') $resolvedOutput -Force
Copy-Item (Join-Path $PSScriptRoot 'remove-firewall.ps1') $resolvedOutput -Force
Copy-Item (Join-Path $PSScriptRoot 'README.md') $resolvedOutput -Force
Copy-Item (Join-Path $PSScriptRoot 'LICENSE') $resolvedOutput -Force
Copy-Item (Join-Path $PSScriptRoot 'THIRD-PARTY-NOTICES.md') $resolvedOutput -Force
Copy-Item (Join-Path $PSScriptRoot 'docs') $resolvedOutput -Recurse -Force
Write-Host "Published Printly to $resolvedOutput" -ForegroundColor Green
