[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Open PowerShell as Administrator, then run this script again.'
}

Get-NetFirewallRule -Name 'Printly-IPP-TCP-631', 'Printly-IPP-TCP-8631', 'Printly-IPP-TCP-8632', 'Printly-IPP-TCP-18631', 'Printly-Bonjour-UDP-5353' -ErrorAction SilentlyContinue |
    Remove-NetFirewallRule
Write-Host 'Printly firewall rules removed.' -ForegroundColor Green
