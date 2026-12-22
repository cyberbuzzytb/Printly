# Installs, upgrades and removes Printly with the real winget client, from the package in packaging/winget.
# Changes this PC: only run it on a throwaway machine such as a GitHub Actions runner.
param(
    [Parameter(Mandatory)][string]$Installer,
    # The last version whose installer could only be used by clicking; people upgrade from it.
    [string]$OldInstallerUrl = 'https://github.com/cyberbuzzytb/Printly/releases/download/v0.7.0/Printly-0.7.0-Setup.exe'
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$Installer = (Resolve-Path $Installer).Path
$version = [regex]::Match((Split-Path $Installer -Leaf), 'Printly-(.+)-Setup\.exe').Groups[1].Value
$key = 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\Printly'
$run = 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Run'
$desktop = Join-Path $env:PUBLIC 'Desktop\Printly.lnk'
$program = Join-Path $env:ProgramFiles 'Printly'
$settings = Join-Path $env:ProgramData 'Printly\settings.json'
$setupLog = Join-Path $env:ProgramData 'Printly\setup.log'

function Check([string]$what, [bool]$ok) {
    if (-not $ok) { throw "FAILED: $what" }
    Write-Host "ok - $what"
}
function WaitFor([string]$what, [scriptblock]$test) {
    $until = (Get-Date).AddSeconds(90)
    while (-not (& $test)) { if ((Get-Date) -gt $until) { throw "FAILED: timed out waiting for: $what" }; Start-Sleep 1 }
    Write-Host "ok - $what"
}
# Runs a program and fails, saying what is on the screen, if it is still waiting for something after three minutes.
function RunFor3Minutes([string]$program, [string[]]$arguments) {
    Write-Host "> $(Split-Path $program -Leaf) $arguments"
    $process = Start-Process $program -ArgumentList $arguments -PassThru -NoNewWindow
    $null = $process.Handle   # without this, ExitCode stays empty
    if (-not $process.WaitForExit(180000)) {
        Get-Process | Where-Object { $_.MainWindowTitle -or $_.Name -match 'Printly|winget|consent' } | Format-Table Id, Name, SessionId, MainWindowTitle -AutoSize | Out-Host
        Stop-Process -Id $process.Id -Force
        throw "$(Split-Path $program -Leaf) $arguments did not finish"
    }
    return $process.ExitCode
}
function RunWinget {
    $code = RunFor3Minutes 'winget.exe' ($args + '--disable-interactivity')
    if ($code -ne 0) { throw "winget $($args[0]) failed: 0x$('{0:X8}' -f $code)" }
}
function CheckInstalled {
    Check "version $version is registered" ((Get-ItemProperty $key).DisplayVersion -eq $version)
    Check 'the service is running' ((Get-Service Printly).Status -eq 'Running')
    Check 'the firewall rules exist' (@(Get-NetFirewallRule -Name 'Printly-*' -ErrorAction SilentlyContinue).Count -eq 5)
    $file = (Get-Item (Join-Path $program 'PrintlyService.exe')).VersionInfo.FileVersion
    Check "the service program is $version" ($file.StartsWith($version))
}
function CheckRemoved {
    Check 'it is gone from the installed apps' (-not (Test-Path $key))
    WaitFor 'the service is gone' { -not (Get-Service Printly -ErrorAction SilentlyContinue) }
    WaitFor 'the program folder is gone' { -not (Test-Path $program) }
    Check 'the firewall rules are gone' (@(Get-NetFirewallRule -Name 'Printly-*' -ErrorAction SilentlyContinue).Count -eq 0)
    Check 'the tray no longer starts at sign-in' (-not (Get-ItemProperty $run).PSObject.Properties['Printly'])
    Check 'the settings are kept' (Test-Path $settings)
}

$web = $null
try {
    & winget.exe --version
    & winget.exe settings --enable LocalManifestFiles | Out-Host

    # winget marks installers from its official list as trusted, but not those of a local package. Windows would
    # then ask whether to run the file, which nobody can answer here, so treat it like the official list does.
    $env:SEE_MASK_NOZONECHECKS = '1'

    # winget downloads the installer itself, so serve the one that was just built.
    $web = Start-Process python -ArgumentList '-m', 'http.server', '8099', '--bind', '127.0.0.1', '--directory', "`"$(Split-Path $Installer)`"" -PassThru -WindowStyle Hidden
    $package = Join-Path ([IO.Path]::GetTempPath()) 'printly-winget'
    & "$PSScriptRoot/../../scripts/make-winget-manifest.ps1" -Installer $Installer -Version $version -OutputDirectory $package -Url "http://127.0.0.1:8099/$(Split-Path $Installer -Leaf)"
    # An older winget only warns that it doesn't know the newer schema's address; any other warning counts.
    $result = & winget.exe validate --manifest $package --disable-interactivity
    $result | Out-Host
    $problems = $result | Where-Object { $_ -match 'Manifest (Warning|Error)' -and $_ -notmatch 'schema header URL' }
    Check 'the package is valid' ($LASTEXITCODE -in 0, 0x8A150028 -and -not $problems)
    WaitFor 'the local web server answers' { try { (Invoke-WebRequest "http://127.0.0.1:8099/" -UseBasicParsing).StatusCode -eq 200 } catch { $false } }

    Write-Host "`n== Upgrade from the click-through installer"
    $old = Join-Path ([IO.Path]::GetTempPath()) 'Printly-old-Setup.exe'
    Invoke-WebRequest $OldInstallerUrl -OutFile $old
    $window = Start-Process $old -ArgumentList '--install' -PassThru
    WaitFor 'the old version is installed' { (Test-Path $key) -and (Get-ItemProperty $key).EstimatedSize }
    Start-Sleep 3
    Stop-Process -Id $window.Id -Force
    WaitFor 'the old version wrote its settings' { Test-Path $settings }
    Remove-Item $desktop
    $before = Get-Content $settings -Raw
    RunWinget install --manifest $package --silent --accept-package-agreements --accept-source-agreements
    CheckInstalled
    Check 'the settings did not change' ((Get-Content $settings -Raw) -eq $before)
    Check 'the removed desktop shortcut stays removed' (-not (Test-Path $desktop))
    Check 'the tray still starts at sign-in' ([bool](Get-ItemProperty $run).PSObject.Properties['Printly'])
    & winget.exe list --name Printly --disable-interactivity --accept-source-agreements | Out-Host

    Write-Host "`n== Remove"
    RunWinget uninstall --manifest $package --silent
    CheckRemoved

    Write-Host "`n== First install"
    RunWinget install --manifest $package --accept-package-agreements --accept-source-agreements
    CheckInstalled
    Check 'the desktop shortcut exists' (Test-Path $desktop)
    # winget does not install the Visual C++ runtime for us, so nothing may need it.
    $needsRuntime = Get-ChildItem $program -Include *.exe, *.dll -Recurse | Where-Object {
        [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($_.FullName)) -match '(?i)(vcruntime|msvcp)\d+[_\d]*\.dll'
    }
    Check "no program file needs the Visual C++ runtime ($($needsRuntime.Name -join ', '))" (-not $needsRuntime)
    RunWinget uninstall --manifest $package
    CheckRemoved

    Write-Host "`n== A failed install says so"
    New-Item -ItemType File $program | Out-Null   # a file where the program folder belongs
    $failed = Start-Process $Installer -ArgumentList '--silent' -PassThru -Wait
    Remove-Item $program
    Check 'the exit code is not 0' ($failed.ExitCode -ne 0)
    Write-Host "`nEverything passed."
}
finally {
    if ($web) { Stop-Process -Id $web.Id -Force -ErrorAction SilentlyContinue }
    if (Test-Path $setupLog) { Write-Host "`n--- setup.log"; Get-Content $setupLog | Out-Host }
}
