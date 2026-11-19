[CmdletBinding()]
param([string]$Dotnet = 'dotnet')
$ErrorActionPreference='Stop'
$root=Split-Path -Parent $PSScriptRoot
[xml]$project=Get-Content (Join-Path $root 'Printly\Printly.csproj')
$version=$project.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
$env:PATH=(Split-Path -Parent (Get-Command $Dotnet).Source)+';'+$env:PATH
& (Join-Path $root 'publish.ps1') -Output (Join-Path $root "publish\Printly-$version-win-x64")
Compress-Archive -Path (Join-Path $root "publish\Printly-$version-win-x64\*") -DestinationPath (Join-Path $root "publish\Printly-$version-payload.zip") -Force
& $Dotnet publish (Join-Path $root 'Printly.Setup\Printly.Setup.csproj') -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false -o (Join-Path $root 'publish\setup')
if($LASTEXITCODE -ne 0){throw 'Setup build failed'}
Copy-Item (Join-Path $root 'publish\setup\Printly-Setup.exe') (Join-Path $root "publish\Printly-$version-Setup.exe") -Force
Write-Host "Built Printly-$version-Setup.exe"
