[CmdletBinding()]
param(
    [string]$ProgramPath,
    [switch]$AllPorts,
    [ValidateSet(631, 8631, 8632, 18631)]
    [int]$Port = 631,
    [string]$LogPath = (Join-Path $env:ProgramData 'Printly\firewall-setup.log')
)

$ErrorActionPreference = 'Stop'
try {
    $logDirectory = Split-Path -Parent $LogPath
    New-Item -ItemType Directory -Path $logDirectory -Force | Out-Null
    "$(Get-Date -Format o) Starting firewall setup. Port=$Port ProgramPath=$ProgramPath" | Set-Content -LiteralPath $LogPath

    $exe = if ([string]::IsNullOrWhiteSpace($ProgramPath)) { Join-Path $PSScriptRoot 'PrintlyService.exe' } else { $ProgramPath }
    if (-not (Test-Path -LiteralPath $exe)) {
        throw "PrintlyService.exe was not found at '$exe'."
    }
    $exe = (Resolve-Path -LiteralPath $exe).Path

    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'The administrator permission prompt was not accepted.'
    }

    $rules = @(
        @{ Name = "Printly-IPP-TCP-$Port"; DisplayName = "Printly IPP printing (TCP $Port)"; Protocol = 'TCP'; Port = $Port },
        @{ Name = 'Printly-Bonjour-UDP-5353'; DisplayName = 'Printly Bonjour discovery'; Protocol = 'UDP'; Port = 5353 }
    )

    if ($AllPorts) {
        $rules = @(@{ Name = 'Printly-Bonjour-UDP-5353'; DisplayName = 'Printly Bonjour discovery'; Protocol = 'UDP'; Port = 5353 })
        foreach ($candidate in @(631,8631,8632,18631)) {
            $rules += @{ Name = "Printly-IPP-TCP-$candidate"; DisplayName = "Printly IPP printing (TCP $candidate)"; Protocol = 'TCP'; Port = $candidate }
        }
    }

    Get-NetFirewallRule -Name 'Printly-IPP-TCP-631', 'Printly-IPP-TCP-8631', 'Printly-IPP-TCP-8632', 'Printly-IPP-TCP-18631' -ErrorAction SilentlyContinue |
        Remove-NetFirewallRule

    foreach ($rule in $rules) {
        Get-NetFirewallRule -Name $rule.Name -ErrorAction SilentlyContinue | Remove-NetFirewallRule
        $ruleParams = @{
            Name = $rule.Name
            DisplayName = $rule.DisplayName
            Enabled = 'True'
            # The LocalSubnet remote scope keeps this limited to nearby devices,
            # including when Windows has marked the home Wi-Fi as Public.
            Profile = 'Any'
            Direction = 'Inbound'
            Action = 'Allow'
            Protocol = $rule.Protocol
            LocalPort = $rule.Port
            RemoteAddress = 'LocalSubnet'
            Program = $exe
        }
        New-NetFirewallRule @ruleParams | Out-Null
    }

    "$(Get-Date -Format o) Firewall rules installed successfully." | Add-Content -LiteralPath $LogPath
    Write-Host 'Printly can now receive printer discovery and print jobs from nearby devices.' -ForegroundColor Green
    exit 0
}
catch {
    "$(Get-Date -Format o) ERROR: $($_.Exception.Message)" | Add-Content -LiteralPath $LogPath
    Write-Error $_
    exit 1
}
