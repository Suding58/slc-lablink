[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$lab = Join-Path $root 'lab-vm'
$server = Get-Content -LiteralPath (Join-Path $lab 'server.json') -Raw | ConvertFrom-Json
$previous = $env:CLASSROOM_CERT_PASSWORD
try {
    $env:CLASSROOM_CERT_PASSWORD = [IO.File]::ReadAllText((Join-Path $lab 'certificate-password.txt'))
    & (Join-Path $PSScriptRoot 'Start-LabServer.ps1') -Lab $lab -MediaAddress ([uri]$server.origin).Host
}
finally { $env:CLASSROOM_CERT_PASSWORD = $previous }
