[CmdletBinding()]
param(
    [string]$Dotnet = 'dotnet',
    # Native AOT needs the "Desktop development with C++" workload (MSVC linker). Use -NoAot to build
    # self-contained single-file executables instead (larger, slightly higher idle memory).
    [switch]$NoAot
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
[xml]$project = Get-Content (Join-Path $root 'Printly.Service\Printly.Service.csproj')
$version = $project.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
$publish = Join-Path $root 'publish'
$payload = Join-Path $publish "Printly-$version-win-x64"
if (Test-Path -LiteralPath $payload) { Remove-Item -LiteralPath $payload -Recurse -Force }

& $Dotnet test (Join-Path $root 'tests\Printly.Core.Tests\Printly.Core.Tests.csproj') -c Release
if ($LASTEXITCODE -ne 0) { throw 'Core tests failed' }

$common = @('-c', 'Release', '-r', 'win-x64', '-p:DebugType=None', '-p:DebugSymbols=false', '-o', $payload)
if ($NoAot) { $common += @('-p:PublishAot=false', '--self-contained', 'true', '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true', '-p:EnableCompressionInSingleFile=true') }
foreach ($app in 'Printly.Service', 'Printly.Tray') {
    & $Dotnet publish (Join-Path $root "$app\$app.csproj") @common
    if ($LASTEXITCODE -ne 0) { throw "$app publish failed (try -NoAot if the C++ build tools are not installed)" }
}
foreach ($file in 'install-firewall.ps1', 'remove-firewall.ps1', 'README.md', 'LICENSE', 'THIRD-PARTY-NOTICES.md') { Copy-Item (Join-Path $root $file) $payload -Force }
Copy-Item (Join-Path $root 'assets\printly.ico') $payload -Force
Get-ChildItem $payload -Filter *.pdb | Remove-Item -Force

$zip = Join-Path $publish "Printly-$version-payload.zip"
Compress-Archive -Path (Join-Path $payload '*') -DestinationPath $zip -Force
& $Dotnet publish (Join-Path $root 'Printly.Setup\Printly.Setup.csproj') -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false -o (Join-Path $publish 'setup')
if ($LASTEXITCODE -ne 0) { throw 'Setup build failed' }
Copy-Item (Join-Path $publish 'setup\Printly-Setup.exe') (Join-Path $publish "Printly-$version-Setup.exe") -Force
Write-Host "Built publish\Printly-$version-Setup.exe" -ForegroundColor Green
