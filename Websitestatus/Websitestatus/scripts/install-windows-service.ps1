param(
    [Parameter(Mandatory = $true)]
    [string] $ExecutablePath
)

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Run this script from an elevated PowerShell prompt."
}

$resolvedExecutable = (Resolve-Path -LiteralPath $ExecutablePath).Path
if ([IO.Path]::GetFileName($resolvedExecutable) -ne "Monitoring.Agent.exe") {
    throw "ExecutablePath must point to Monitoring.Agent.exe."
}

if (Get-Service -Name "Monitoring.Agent" -ErrorAction SilentlyContinue) {
    throw "The Monitoring.Agent service is already registered."
}

New-Service `
    -Name "Monitoring.Agent" `
    -DisplayName "Monitoring.Agent" `
    -BinaryPathName "`"$resolvedExecutable`"" `
    -StartupType Automatic | Out-Null

Start-Service -Name "Monitoring.Agent"
